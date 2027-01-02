using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Core.Storage;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Storage;
using Pim.Infrastructure.Auth;
using SkiaSharp;

namespace Pim.Infrastructure.Ai;

public sealed record AiVisionInput(string Name, string ContentType, byte[] Bytes, string Sha256,
    string? ImageTokenEstimatorId = null, long? EstimatedImageTokens = null,
    int? WidthPixels = null, int? HeightPixels = null)
{
    public override string ToString() => $"AiVisionInput {{ Name = {Name}, Bytes = {Bytes.Length}, Sha256 = {Sha256} }}";
}

public sealed class AiVisionMaterialService(PimDbContext db, IFileAttachmentStore files, ICurrentUserService currentUser,
    DbContextOptions<PimDbContext>? isolatedOptions = null, TimeProvider? clock = null)
{
    public const int MaxImages = 4;
    public const int MaxImageBytes = 4 * 1024 * 1024;
    public const int MaxTotalBytes = 8 * 1024 * 1024;
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public static IReadOnlyList<AiVisionInput> Decode(AiVisionCallRequest request)
    {
        return DecodeCore(request, ["image/png", "image/jpeg"],
            MaxImageBytes, MaxTotalBytes, MaxImages,
            "请选择1至4张PNG/JPEG图片，单张最多4MiB，本次合计最多8MiB", null);
    }

    public static IReadOnlyList<AiVisionInput> Decode(AiVisionCallRequest request,
        AiModelInputCapabilityDto capabilities)
    {
        if (capabilities.Status != "documented")
            throw Invalid("所选模型的图片输入能力未知，本次保留旧整理结果");
        if (capabilities.ImageMediaTypes.Count == 0 ||
            capabilities.MaxBase64ImagePayloadBytes is not > 0 ||
            capabilities.ApplicationRequestBodyCeilingBytes is not > 0)
            throw Invalid("所选模型的图片格式、Base64 或 PIM 请求资源预算未知，本次保留旧整理结果");

        var maxEncodedRequestBytes = Math.Min(capabilities.ApplicationRequestBodyCeilingBytes,
            Math.Min(capabilities.ProviderRequestBodyMaxBytes ?? long.MaxValue,
                AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes));
        return DecodeCore(request, capabilities.ImageMediaTypes,
            capabilities.MaxBase64ImagePayloadBytes.Value,
            maxEncodedRequestBytes, maxImages: null,
            "图片格式或实际Base64膨胀后的图片预算超过所选模型能力", capabilities);
    }

    private static IReadOnlyList<AiVisionInput> DecodeCore(AiVisionCallRequest request,
        IReadOnlyCollection<string> supportedMediaTypes, long maxBase64PayloadBytes,
        long maxEncodedRequestBytes, int? maxImages, string budgetMessage,
        AiModelInputCapabilityDto? capabilities)
    {
        if (request.ImageCount < 1 || request.Images is null ||
            request.Images.Count != request.ImageCount ||
            maxImages is { } countLimit && request.ImageCount > countLimit)
            throw Invalid(maxImages is null
                ? "图片数量须与完整图片清单一致，且至少包含一张图片"
                : "请选择1至4张图片，图片清单须与选择数量一致");

        var result = new List<AiVisionInput>(request.Images.Count);
        long encodedTotal = 0;
        foreach (var image in request.Images)
        {
            if (image is null || string.IsNullOrWhiteSpace(image.Name) || image.Name.Length > 200 || image.Name.Any(char.IsControl) ||
                !supportedMediaTypes.Contains(image.ContentType, StringComparer.Ordinal) || image.Base64 is null ||
                image.Base64.Length > maxBase64PayloadBytes)
                throw Invalid(budgetMessage);
            byte[] bytes;
            try { bytes = Convert.FromBase64String(image.Base64); }
            catch (FormatException) { throw Invalid("图片内容不是有效Base64"); }
            var expectedEncodedBytes = Base64PayloadByteCount(bytes.LongLength);
            if (bytes.Length < 1 || expectedEncodedBytes > maxBase64PayloadBytes ||
                maxImages is not null && bytes.LongLength > MaxImageBytes ||
                ImageFileSignature.Detect(bytes) != image.ContentType)
                throw Invalid(maxImages is null
                    ? budgetMessage
                    : "图片文件签名与类型不符，或单张超过4MiB");
            encodedTotal = checked(encodedTotal + expectedEncodedBytes);
            // This is a lower bound. The serialized SDK envelope is checked again by the HTTP
            // handler against the exact provider body before dispatch.
            if (maxImages is null && encodedTotal > maxEncodedRequestBytes)
                throw Invalid("图片Base64总量已超过服务端实际请求资源上限，本次未发送模型");
            if (maxImages is not null && bytes.LongLength > MaxTotalBytes - result.Sum(item => (long)item.Bytes.Length))
                throw Invalid("本次图片合计最多8MiB，请减少图片或调整文件大小");
            var name = image.Name.Replace('\\', '/').Split('/').Last();
            if (string.IsNullOrWhiteSpace(name)) throw Invalid("图片名称无效");
            var estimate = capabilities is null ? null : EstimateImageTokens(bytes, capabilities);
            result.Add(new(name, image.ContentType, bytes, Hash(bytes),
                estimate?.EstimatorId, estimate?.Tokens, estimate?.Width, estimate?.Height));
        }
        return result;
    }

    private static ImageTokenEstimate? EstimateImageTokens(byte[] bytes,
        AiModelInputCapabilityDto capabilities)
    {
        if (string.IsNullOrWhiteSpace(capabilities.ImageTokenEstimatorId) ||
            capabilities.MaxImagePixels is not > 0)
            return null;
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            throw Invalid("实际视觉输入无法解码并核对像素预算");
        var swapsDimensions = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or
            SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or
            SKEncodedOrigin.LeftBottom;
        var width = swapsDimensions ? codec.Info.Height : codec.Info.Width;
        var height = swapsDimensions ? codec.Info.Width : codec.Info.Height;
        if ((long)width * height > capabilities.MaxImagePixels.Value)
            throw Invalid("实际视觉输入超过所选模型图片像素预算");
        try
        {
            var estimate = AiModelImageTokenEstimator.Estimate(
                capabilities.ImageTokenEstimatorId, width, height);
            return new(capabilities.ImageTokenEstimatorId, estimate, width, height);
        }
        catch (ArgumentException error)
        {
            throw Invalid("所选模型图片 token 估值器没有可执行版本：" + error.Message);
        }
    }

    public static long Base64PayloadByteCount(long byteCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
        return checked(((byteCount + 2) / 3) * 4);
    }

    public static List<AiCallImageEntity> Describe(Guid logId, IReadOnlyList<AiVisionInput> input) =>
        input.Select((image, index) => new AiCallImageEntity { LogId = logId, Index = index, Name = image.Name,
            ContentType = image.ContentType, SizeBytes = image.Bytes.Length, Sha256 = image.Sha256 }).ToList();

    internal static string MaterialBindingHash(string inputHash, IReadOnlyList<AiCallImageEntity> rows) =>
        Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            inputHash,
            images = rows.OrderBy(x => x.Index).Select(x => new
            {
                x.LogId, x.Id, x.Index, x.Name, x.ContentType, x.SizeBytes, x.Sha256
            })
        })));

    public async Task StoreAsync(Guid owner, IReadOnlyList<AiCallImageEntity> rows, IReadOnlyList<AiVisionInput> input, CancellationToken ct)
    {
        if (owner != currentUser.UserId) throw new DomainException(40301, "图片只能存入当前调用账号的文件来源");
        await StoreForOwnerAsync(owner, rows, input, ct);
    }

    internal async Task StoreForOwnerAsync(Guid owner, IReadOnlyList<AiCallImageEntity> rows,
        IReadOnlyList<AiVisionInput> input, CancellationToken ct, string? preparationOwnerToken = null,
        AiModelInputCapabilityDto? capabilities = null)
    {
        if (rows.Count != input.Count) throw Invalid("图片材料清单数量不一致");
        ValidateInput(rows, input, capabilities);
        foreach (var logId in rows.Select(x => x.LogId).Distinct()) await RequireLogOwnerAsync(owner, logId, ct);
        var persisted = new List<AiCallImageEntity>();
        CancellationTokenSource? ownershipLost = null;
        CancellationTokenSource? uploadCancellation = null;
        CancellationTokenSource? heartbeatStop = null;
        Task? heartbeat = null;
        if (preparationOwnerToken is not null && rows.Count > 0)
        {
            // The lease belongs to the whole material batch. A per-file heartbeat leaves a
            // stale-sweeper window while the next file or the per-object database save is in
            // progress, so keep one owner-token heartbeat alive until the final CAS transition.
            ownershipLost = new CancellationTokenSource();
            uploadCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, ownershipLost.Token);
            heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            heartbeat = MaintainPreparingHeartbeatAsync(owner, rows[0].LogId, preparationOwnerToken,
                ownershipLost, heartbeatStop.Token);
        }
        try
        {
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index]; var image = input[index];
                if (preparationOwnerToken is not null &&
                    (ownershipLost?.IsCancellationRequested == true ||
                     await RenewPreparingLeaseAsync(owner, row.LogId, preparationOwnerToken, ct) is null))
                    throw new VisionPreparationLeaseLostException();
                if (row.ObjectKey is not null || row.ProviderKey is not null || row.ProviderId is not null)
                {
                    var existing = OriginalReference(row) ?? throw Invalid("图片材料存在不完整的持久化引用");
                    await files.ValidateReferenceAsync(owner, existing, ct);
                    continue;
                }

                using var content = new MemoryStream(image.Bytes, writable: false);
                var extension = image.ContentType switch
                {
                    "image/png" => "png",
                    "image/jpeg" => "jpg",
                    "image/webp" => "webp",
                    "image/gif" => "gif",
                    "image/bmp" => "bmp",
                    _ => throw Invalid("图片类型不受支持")
                };
                FileAttachmentRef reference;
                try
                {
                    reference = await files.StoreAsync(owner,
                        $"ai-calls/{row.LogId:D}/{row.Id:D}.{extension}", content, image.ContentType,
                        image.Bytes.Length, uploadCancellation?.Token ?? ct);
                }
                catch (OperationCanceledException) when
                    (ownershipLost?.IsCancellationRequested == true && !ct.IsCancellationRequested)
                {
                    throw new VisionPreparationLeaseLostException();
                }
                var leaseLost = ownershipLost?.IsCancellationRequested == true;
                if (!leaseLost && preparationOwnerToken is not null)
                {
                    try
                    {
                        // The object exists now. Revalidate the owner immediately before
                        // recording its durable reference, then save this object independently
                        // of the rest of the batch.
                        leaseLost = await RenewPreparingLeaseAsync(owner, row.LogId, preparationOwnerToken,
                            CancellationToken.None) is null;
                    }
                    catch
                    {
                        leaseLost = true;
                    }
                }
                // Keep any known handle for reconciliation. An incomplete binding must never
                // be passed to the legacy cross-account lookup, even during rollback.
                row.ProviderId = reference.ProviderId;
                row.ProviderKey = reference.ProviderKey;
                row.ObjectKey = reference.ObjectKey;
                if (OriginalReference(row) is null)
                    throw Invalid("图片材料存储返回了不完整的账号或对象引用");
                persisted.Add(row);
                // A process restart must leave each completed object reference available for
                // bounded cleanup of an interrupted preparing request.
                await db.SaveChangesAsync(ct);
                if (leaseLost) throw new VisionPreparationLeaseLostException();
            }
        }
        catch
        {
            foreach (var row in persisted.AsEnumerable().Reverse())
                await TryCleanupImageAsync(owner, row, CancellationToken.None);
            try { await db.SaveChangesAsync(CancellationToken.None); } catch { }
            throw;
        }
        finally
        {
            if (heartbeatStop is not null)
            {
                heartbeatStop.Cancel();
                if (heartbeat is not null)
                {
                    try { await heartbeat; }
                    catch (OperationCanceledException) when (heartbeatStop.IsCancellationRequested) { }
                }
            }
            heartbeatStop?.Dispose();
            uploadCancellation?.Dispose();
            ownershipLost?.Dispose();
        }
    }

    internal async Task ValidateForRecoveryAsync(Guid owner, Guid logId, IReadOnlyList<AiCallImageEntity> rows,
        CancellationToken ct, AiModelInputCapabilityDto? capabilities = null)
    {
        if (capabilities is not null &&
            (capabilities.Status != "documented" ||
             capabilities.ApplicationRequestBodyCeilingBytes is not > 0 ||
             capabilities.MaxBase64ImagePayloadBytes is not > 0 ||
             capabilities.ImageMediaTypes.Count == 0))
            throw Changed();
        if (rows.Count < 1 ||
            !rows.Select((row, index) => row.LogId == logId && row.Index == index).All(x => x))
            throw Changed();
        if (rows.Any(row => !IsSupportedImageType(row.ContentType) ||
            row.SizeBytes is < 1 or > AiTextResponseLimitHandler.HardMaxBytes ||
            capabilities is not null && !SupportsImage(capabilities, row.ContentType) ||
            capabilities?.MaxBase64ImagePayloadBytes is { } max &&
                Base64PayloadByteCount(row.SizeBytes) > max || !IsSha256(row.Sha256)))
            throw Changed();
        if (rows.Sum(row => Base64PayloadByteCount(row.SizeBytes)) >
            (capabilities is null
                ? AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes
                :
                Math.Min(capabilities.ApplicationRequestBodyCeilingBytes,
                    Math.Min(capabilities.ProviderRequestBodyMaxBytes ?? long.MaxValue,
                        AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes))))
            throw Changed();

        foreach (var row in rows)
        {
            var reference = OriginalReference(row) ?? throw Changed();
            try
            {
                await files.ValidateReferenceAsync(owner, reference, ct);
            }
            catch (Exception error) when (error is DomainException or InvalidOperationException)
            {
                throw Changed();
            }
        }
    }

    private async Task<string?> RenewPreparingLeaseAsync(Guid owner, Guid logId, string ownerToken,
        CancellationToken ct)
    {
        await using var heartbeatDb = CreateHeartbeatContext();
        return await AiCallRecovery.RenewPreparingLeaseAsync(heartbeatDb, owner, logId, ownerToken, Now, ct);
    }

    private async Task MaintainPreparingHeartbeatAsync(Guid owner, Guid logId, string ownerToken,
        CancellationTokenSource ownershipLost, CancellationToken ct)
    {
        try
        {
            await using var heartbeatDb = CreateHeartbeatContext();
            while (true)
            {
                await Task.Delay(AiCallRecovery.PreparationHeartbeatInterval, ct);
                var metadata = await AiCallRecovery.RenewPreparingLeaseAsync(heartbeatDb, owner, logId,
                    ownerToken, Now, ct);
                if (metadata is null)
                {
                    ownershipLost.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch
        {
            ownershipLost.Cancel();
        }
    }

    private PimDbContext CreateHeartbeatContext()
    {
        var options = isolatedOptions ?? (DbContextOptions<PimDbContext>)db.GetService<IDbContextOptions>();
        return new PimDbContext(options);
    }

    internal async Task CleanupUnsentForOwnerAsync(Guid owner, Guid logId, CancellationToken ct)
    {
        await RequireLogOwnerAsync(owner, logId, ct);
        var rows = await db.AiCallImages.Where(x => x.LogId == logId)
            .OrderByDescending(x => x.Index).ToListAsync(ct);
        foreach (var row in rows)
            await TryCleanupImageAsync(owner, row, ct);
        if (rows.Count > 0) await db.SaveChangesAsync(ct);
    }

    private static FileAttachmentRef? OriginalReference(AiCallImageEntity row)
    {
        if (row.ProviderId is not { } accountId || accountId == Guid.Empty ||
            string.IsNullOrWhiteSpace(row.ProviderKey) || string.IsNullOrWhiteSpace(row.ObjectKey))
            return null;
        return new FileAttachmentRef(row.ObjectKey, row.ProviderKey, accountId) { RequireExactAccount = true };
    }

    private async Task TryCleanupImageAsync(Guid owner, AiCallImageEntity row, CancellationToken ct)
    {
        if (OriginalReference(row) is not { } reference) return;
        try
        {
            await files.ValidateReferenceAsync(owner, reference, ct);
            await files.DeleteAsync(owner, reference, ct);
            row.ProviderId = null;
            row.ProviderKey = null;
            row.ObjectKey = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Preserve the complete handle for a later bounded retry, including on rollback.
        }
    }

    public async Task<IReadOnlyList<AiCallImageDto>> ListAsync(Guid logId, CancellationToken ct)
    {
        await RequireOwnerAsync(logId, ct);
        return await db.AiCallImages.AsNoTracking().Where(x => x.LogId == logId).OrderBy(x => x.Index)
            .Select(x => new AiCallImageDto(x.Id, x.Index, x.Name, x.ContentType, x.SizeBytes, x.Sha256, x.ObjectKey != null)).ToListAsync(ct);
    }

    public async Task<(byte[] Bytes, string ContentType)> ReadAsync(Guid logId, Guid imageId, CancellationToken ct)
    {
        var owner = await RequireOwnerAsync(logId, ct);
        return await ReadForOwnerAsync(owner, logId, imageId, ct);
    }

    internal async Task<(byte[] Bytes, string ContentType)> ReadForOwnerAsync(
        Guid owner, Guid logId, Guid imageId, CancellationToken ct)
    {
        await RequireLogOwnerAsync(owner, logId, ct);
        var row = await db.AiCallImages.AsNoTracking().SingleOrDefaultAsync(x => x.Id == imageId && x.LogId == logId, ct);
        if (row is null || OriginalReference(row) is not { } reference ||
            !IsSupportedImageType(row.ContentType) ||
            row.SizeBytes is < 1 or > AiTextResponseLimitHandler.HardMaxBytes ||
            !IsSha256(row.Sha256)) throw Missing();
        await files.ValidateReferenceAsync(owner, reference, ct);
        await using var content = await files.OpenReadAsync(owner, reference, ct);
        using var buffer = new MemoryStream(); var chunk = new byte[81920];
        while (true)
        {
            var read = await content.ReadAsync(chunk, ct); if (read == 0) break;
            if (buffer.Length + read > AiTextResponseLimitHandler.HardMaxBytes) throw Changed();
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        var bytes = buffer.ToArray();
        if (bytes.Length != row.SizeBytes || ImageFileSignature.Detect(bytes) != row.ContentType ||
            !string.Equals(Hash(bytes), row.Sha256, StringComparison.OrdinalIgnoreCase)) throw Changed();
        return (bytes, row.ContentType);
    }

    private async Task<Guid> RequireOwnerAsync(Guid logId, CancellationToken ct)
    {
        var user = currentUser.UserId ?? throw new DomainException(40301, "请先登录调用发起账号");
        await RequireLogOwnerAsync(user, logId, ct);
        return user;
    }
    private async Task RequireLogOwnerAsync(Guid owner, Guid logId, CancellationToken ct)
    {
        if (!await db.AiRequestLogs.AsNoTracking().AnyAsync(x => x.Id == logId && x.UserId == owner, ct)) throw Missing();
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static bool IsSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        try { _ = Convert.FromHexString(value); return true; }
        catch (FormatException) { return false; }
    }

    internal static void ValidateInput(IReadOnlyList<AiCallImageEntity> rows,
        IReadOnlyList<AiVisionInput> input, AiModelInputCapabilityDto? capabilities = null)
    {
        if (rows.Count < 1 || input.Count < 1 || rows.Count != input.Count)
            throw Invalid("图片材料清单数量或合计大小无效");
        if (capabilities is null && (rows.Count > MaxImages ||
            rows.Any(row => row.SizeBytes is < 1 or > MaxImageBytes) ||
            rows.Sum(row => row.SizeBytes) > MaxTotalBytes))
            throw Invalid("图片材料清单数量或合计大小无效");

        long encodedTotal = 0;
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index]; var image = input[index];
            if (row.Index != index || row.Name != image.Name || row.ContentType != image.ContentType ||
                row.SizeBytes != image.Bytes.Length || row.SizeBytes < 1 ||
                row.SizeBytes > AiTextResponseLimitHandler.HardMaxBytes ||
                !IsSupportedImageType(image.ContentType) ||
                capabilities is not null && !SupportsImage(capabilities, image.ContentType) ||
                capabilities?.MaxBase64ImagePayloadBytes is { } max &&
                    Base64PayloadByteCount(row.SizeBytes) > max ||
                ImageFileSignature.Detect(image.Bytes) != image.ContentType ||
                !string.Equals(row.Sha256, Hash(image.Bytes), StringComparison.OrdinalIgnoreCase))
                throw Invalid("图片材料清单与实际内容不一致");
            encodedTotal = checked(encodedTotal + Base64PayloadByteCount(row.SizeBytes));
        }
        var requestBodyCeiling = capabilities is null
            ? AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes
            : Math.Min(capabilities.ApplicationRequestBodyCeilingBytes,
                Math.Min(capabilities.ProviderRequestBodyMaxBytes ?? long.MaxValue,
                    AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes));
        if (encodedTotal > requestBodyCeiling)
            throw Invalid("图片Base64总量超过请求资源预算");
    }

    internal static bool SupportsImage(AiModelInputCapabilityDto capabilities, string contentType) =>
        capabilities.Status == "documented" &&
        capabilities.ImageMediaTypes.Contains(contentType, StringComparer.Ordinal);

    private static bool IsSupportedImageType(string contentType) =>
        contentType is "image/png" or "image/jpeg" or "image/webp" or "image/gif" or "image/bmp";
    private static DomainException Invalid(string message) => new(40001, message);

    private sealed record ImageTokenEstimate(string EstimatorId, long Tokens, int Width, int Height);
    private static DomainException Missing() => new(40401, "图片未保存或记录不存在");
    private static DomainException Changed() => new(40901, "文件中的图片已改变，无法作为本次实际输入显示；原调用文字记录保留");
}

internal sealed class VisionPreparationLeaseLostException : Exception
{
}
