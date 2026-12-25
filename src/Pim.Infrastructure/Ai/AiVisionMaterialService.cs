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

namespace Pim.Infrastructure.Ai;

public sealed record AiVisionInput(string Name, string ContentType, byte[] Bytes, string Sha256)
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
        if (request.ImageCount is < 1 or > MaxImages || request.Images is null || request.Images.Count != request.ImageCount)
            throw Invalid("请选择1至4张图片，图片清单须与选择数量一致");
        var result = new List<AiVisionInput>(); var total = 0;
        foreach (var image in request.Images)
        {
            if (image is null || string.IsNullOrWhiteSpace(image.Name) || image.Name.Length > 200 || image.Name.Any(char.IsControl) ||
                image.ContentType is not ("image/png" or "image/jpeg") || image.Base64 is null ||
                image.Base64.Length > (MaxImageBytes + 2) / 3 * 4)
                throw Invalid("图片名称、类型或大小无效；当前支持PNG/JPEG，单张最多4MiB");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(image.Base64); }
            catch (FormatException) { throw Invalid("图片内容不是有效Base64"); }
            if (bytes.Length is < 1 or > MaxImageBytes || ImageFileSignature.Detect(bytes) != image.ContentType)
                throw Invalid("图片文件签名与类型不符，或单张超过4MiB");
            total = checked(total + bytes.Length);
            if (total > MaxTotalBytes) throw Invalid("本次图片合计最多8MiB，请减少图片或调整文件大小");
            var name = image.Name.Replace('\\', '/').Split('/').Last();
            if (string.IsNullOrWhiteSpace(name)) throw Invalid("图片名称无效");
            result.Add(new(name, image.ContentType, bytes, Hash(bytes)));
        }
        return result;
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
        IReadOnlyList<AiVisionInput> input, CancellationToken ct, string? preparationOwnerToken = null)
    {
        if (rows.Count != input.Count) throw Invalid("图片材料清单数量不一致");
        ValidateInput(rows, input);
        foreach (var logId in rows.Select(x => x.LogId).Distinct()) await RequireLogOwnerAsync(owner, logId, ct);
        var persisted = new List<(AiCallImageEntity Row, FileAttachmentRef Reference)>();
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
                    if (row.ObjectKey is null || string.IsNullOrWhiteSpace(row.ProviderKey) || row.ProviderId is null)
                        throw Invalid("图片材料存在不完整的持久化引用");
                    continue;
                }

                using var content = new MemoryStream(image.Bytes, writable: false);
                var extension = image.ContentType == "image/png" ? "png" : "jpg";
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
                if (reference.ProviderId is null || string.IsNullOrWhiteSpace(reference.ProviderKey) ||
                    string.IsNullOrWhiteSpace(reference.ObjectKey))
                {
                    try { await files.DeleteAsync(owner, reference, CancellationToken.None); } catch { }
                    throw Invalid("图片材料存储返回了不完整的账号或对象引用");
                }
                row.ProviderId = reference.ProviderId; row.ProviderKey = reference.ProviderKey; row.ObjectKey = reference.ObjectKey;
                persisted.Add((row, reference));
                // A process restart must leave each completed object reference available for
                // bounded cleanup of an interrupted preparing request.
                await db.SaveChangesAsync(ct);
                if (leaseLost) throw new VisionPreparationLeaseLostException();
            }
        }
        catch
        {
            foreach (var item in persisted.AsEnumerable().Reverse())
            {
                try
                {
                    await files.DeleteAsync(owner, item.Reference, CancellationToken.None);
                    item.Row.ProviderId = null; item.Row.ProviderKey = null; item.Row.ObjectKey = null;
                }
                catch
                {
                    // Keep a durable reference when deletion failed so a later cleanup can retry.
                }
            }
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
        CancellationToken ct)
    {
        if (rows.Count is < 1 or > MaxImages ||
            !rows.Select((row, index) => row.LogId == logId && row.Index == index).All(x => x))
            throw Changed();
        if (rows.Any(row => row.ObjectKey is null || string.IsNullOrWhiteSpace(row.ProviderKey) ||
            row.ProviderId is null || row.ContentType is not ("image/png" or "image/jpeg") ||
            row.SizeBytes is < 1 or > MaxImageBytes || !IsSha256(row.Sha256)))
            throw Changed();
        if (rows.Sum(row => row.SizeBytes) > MaxTotalBytes) throw Changed();

        foreach (var row in rows)
        {
            try
            {
                await files.ValidateReferenceAsync(owner,
                    new FileAttachmentRef(row.ObjectKey!, row.ProviderKey!, row.ProviderId), ct);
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
        {
            if (row.ObjectKey is null || string.IsNullOrWhiteSpace(row.ProviderKey) || row.ProviderId is null)
                continue;
            var reference = new FileAttachmentRef(row.ObjectKey, row.ProviderKey, row.ProviderId);
            try
            {
                await files.ValidateReferenceAsync(owner, reference, ct);
                await files.DeleteAsync(owner, reference, ct);
                row.ProviderId = null; row.ProviderKey = null; row.ObjectKey = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Keep this reference for a later bounded retry. Continue with the other images.
            }
        }
        if (rows.Count > 0) await db.SaveChangesAsync(ct);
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
        if (row?.ObjectKey is null || row.ProviderId is null || string.IsNullOrWhiteSpace(row.ProviderKey) ||
            row.ContentType is not ("image/png" or "image/jpeg") || row.SizeBytes is < 1 or > MaxImageBytes ||
            !IsSha256(row.Sha256)) throw Missing();
        var reference = new FileAttachmentRef(row.ObjectKey, row.ProviderKey!, row.ProviderId);
        await files.ValidateReferenceAsync(owner, reference, ct);
        await using var content = await files.OpenReadAsync(owner, reference, ct);
        using var buffer = new MemoryStream(); var chunk = new byte[81920];
        while (true)
        {
            var read = await content.ReadAsync(chunk, ct); if (read == 0) break;
            if (buffer.Length + read > MaxImageBytes) throw Changed();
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

    private static void ValidateInput(IReadOnlyList<AiCallImageEntity> rows, IReadOnlyList<AiVisionInput> input)
    {
        if (rows.Count is < 1 or > MaxImages || input.Count is < 1 or > MaxImages ||
            rows.Count != input.Count || rows.Sum(x => x.SizeBytes) > MaxTotalBytes)
            throw Invalid("图片材料清单数量或合计大小无效");
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index]; var image = input[index];
            if (row.Index != index || row.Name != image.Name || row.ContentType != image.ContentType ||
                row.SizeBytes != image.Bytes.Length || row.SizeBytes is < 1 or > MaxImageBytes ||
                image.ContentType is not ("image/png" or "image/jpeg") ||
                ImageFileSignature.Detect(image.Bytes) != image.ContentType ||
                !string.Equals(row.Sha256, Hash(image.Bytes), StringComparison.OrdinalIgnoreCase))
                throw Invalid("图片材料清单与实际内容不一致");
        }
    }
    private static DomainException Invalid(string message) => new(40001, message);
    private static DomainException Missing() => new(40401, "图片未保存或记录不存在");
    private static DomainException Changed() => new(40901, "文件中的图片已改变，无法作为本次实际输入显示；原调用文字记录保留");
}

internal sealed class VisionPreparationLeaseLostException : Exception
{
}
