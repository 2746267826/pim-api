using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Secrets;
using Pim.Infrastructure.Ai.Asr;

namespace Pim.Infrastructure.Ai;

public sealed class AiModelSettingsService(PimDbContext db, ISecretProtector secrets,
    AiAsrPresetRegistry? asrPresets = null, AiUsageLimitService? usageLimits = null)
{
    private const int NoteOrganizationRequiredCapabilities =
        AiModelCapabilityFlags.Text | AiModelCapabilityFlags.AudioUnderstanding;

    public async Task<IReadOnlyList<AiModelDto>> ListAsync(CancellationToken ct) =>
        (await db.AiModelProfiles.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct)).Select(Map).ToArray();

    public async Task<AiModelDto> SaveAsync(Guid? id, SaveAiModelRequest request, CancellationToken ct)
    {
        var name = Clean(request.Name, 120, "名称");
        var model = Clean(request.Model, 128, "模型标识");
        var endpoint = Endpoint(request.BaseUrl);
        var capabilities = ToFlags(request.Capabilities);
        var presetId = string.IsNullOrWhiteSpace(request.AsrPresetId) ? null : request.AsrPresetId.Trim();
        var batchBaseUrl = string.IsNullOrWhiteSpace(request.AsrBatchBaseUrl) ? null : Endpoint(request.AsrBatchBaseUrl);
        ValidateSecureDestination(endpoint, "API地址");
        if (batchBaseUrl is not null) ValidateSecureDestination(batchBaseUrl, "Batch地址");
        var prompt = request.AsrPrompt is null ? null : AiAsrPromptTemplate.Normalize(request.AsrPrompt);
        if (request.TimeoutSeconds is < 1 or > 600 || request.MaxOutputTokens is < 1 or > 131072)
            throw Invalid("超时须为1–600秒，输出上限须为1–131072 token");
        var key = request.ApiKey?.Trim();
        if (key is not null && (key.Length is < 1 or > 4096 || key.Any(c => c < 33 || c > 126)))
            throw Invalid("API Key格式无效，请填写非空可打印字符");
        if (request.ProviderConnectionId is { } requestedConnection &&
            !await db.AiProviderConnections.AnyAsync(x => x.Id == requestedConnection, ct))
            throw Invalid("AI服务连接不存在");
        AiModelProfileEntity row;
        if (id is { } existingId)
        {
            row = await db.AiModelProfiles.SingleOrDefaultAsync(x => x.Id == existingId, ct)
                ?? throw new DomainException(40401, "模型配置不存在");
            if (request.ExpectedRevision != row.Revision) throw Conflict();
            var config = await db.AiModelRuntime.AsNoTracking().SingleOrDefaultAsync(ct);
            if (config is not null && (config.TextModelId == row.Id &&
                    !AiModelCapabilityFlags.Has(capabilities, AiModelCapability.Text) ||
                config.VisionModelId == row.Id &&
                    !AiModelCapabilityFlags.Has(capabilities, AiModelCapability.Vision) ||
                config.TranscriptionModelId == row.Id &&
                    !AiModelCapabilityFlags.Has(capabilities, AiModelCapability.Transcription) ||
                config.NoteOrganizationModelId == row.Id &&
                    (capabilities & NoteOrganizationRequiredCapabilities) != NoteOrganizationRequiredCapabilities ||
                config.NoteTodoModelId == row.Id &&
                    !AiModelCapabilityFlags.Has(capabilities, AiModelCapability.Text) ||
                config.CalendarPlanningModelId == row.Id &&
                    !AiModelCapabilityFlags.Has(capabilities, AiModelCapability.Text)))
                throw Invalid("请先清空或切换对应默认模型，再移除此能力");
        }
        else
        {
            if (await db.AiModelProfiles.CountAsync(ct) >= 64) throw Invalid("最多保存64个模型配置");
            if (string.IsNullOrEmpty(key)) throw Invalid("新模型需要API Key；无鉴权本地服务可填写非空占位值");
            row = new();
        }
        if (row.AsrPresetId is not null && capabilities != AiModelCapabilityFlags.Transcription)
            throw Invalid("ASR独立配置不可改为文本/视觉配置，请另建模型以隔离凭据");
        var isAsr = capabilities == AiModelCapabilityFlags.Transcription;
        if (isAsr && presetId is null) presetId = row.AsrPresetId;
        if (isAsr && id is null && presetId is null) throw Invalid("新建ASR配置需要选择接入预设");
        if (batchBaseUrl is not null)
        {
            if (!isAsr || presetId != "mimo-multimodal")
                throw Invalid("Batch 地址仅用于独立的 MiMo 多模态 ASR 配置");
            if (!IsTrustedMimoBatchEndpoint(batchBaseUrl))
                throw Invalid("MiMo Batch 地址须使用受信任的 batch-api-<region>.xiaomimimo.com HTTPS 服务");
        }
        if (request.AsrPrompt is not null && !isAsr)
            throw Invalid("自定义转写提示词只能保存到独立ASR配置");
        if (request.AsrPrompt is not null && prompt!.Text != AiAsrPromptTemplate.DefaultText &&
            presetId != "mimo-multimodal")
            throw Invalid("仅 MiMo 多模态预设支持可修改转写提示词；旧ASR保持固定协议");
        if (presetId is not null)
        {
            if (!isAsr) throw Invalid("ASR预设需使用独立语音转写配置，不可混用文本/视觉凭据");
            if (id is not null && row.AsrPresetId != presetId && key is null)
                throw Invalid("切换ASR厂商预设需要重新填写凭据，不能自动沿用旧密钥");
            var preset = asrPresets?.Resolve(presetId) ?? throw Invalid("ASR预设不可用");
            preset.ValidateModel(model); endpoint = preset.NormalizeEndpoint(endpoint);
        }
        ValidateSecureDestination(endpoint, "API地址");
        if (id is not null && !string.Equals(row.BaseUrl, endpoint, StringComparison.Ordinal) && key is null)
            throw Invalid("API地址已变化，必须重新填写API Key；不会沿用旧地址的凭据");
        if (id is not null && !string.Equals(row.AsrBatchBaseUrl, batchBaseUrl, StringComparison.Ordinal) && key is null)
            throw Invalid("Batch地址已变化，必须重新填写API Key；不会沿用旧地址的凭据");
        var normalized = name.ToUpperInvariant();
        string effectiveKey;
        try { effectiveKey = key ?? secrets.Unprotect(row.ApiKeySecret); }
        catch (System.Security.Cryptography.CryptographicException) { throw Invalid("原凭据无法读取，请填写新API Key再保存"); }
        var credentialValues = new HashSet<string>(StringComparer.Ordinal) { effectiveKey };
        if (key is not null && !string.IsNullOrEmpty(row.ApiKeySecret))
        {
            try
            {
                var previousKey = secrets.Unprotect(row.ApiKeySecret);
                if (!string.IsNullOrEmpty(previousKey)) credentialValues.Add(previousKey);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                // A newly supplied key can repair an unreadable saved secret.
            }
        }
        if (new[] { endpoint, batchBaseUrl }.Where(value => value is not null)
            .Any(address => credentialValues.Any(secret => ContainsSecret(address!, secret))))
            throw Invalid("API地址或Batch地址不能夹带密钥，请将凭据仅填写在API Key字段");
        if (await db.AiModelProfiles.AnyAsync(x => x.NormalizedName == normalized && x.Id != row.Id, ct))
            throw new DomainException(40901, "已有同名模型配置");
        AiProviderConnectionEntity? dedicatedConnection = null;
        row.Name = name; row.NormalizedName = normalized; row.BaseUrl = endpoint; row.Model = model;
        row.Enabled = request.Enabled; row.Capabilities = capabilities; row.TimeoutSeconds = request.TimeoutSeconds;
        if (request.ProviderConnectionId is { } connectionId)
            row.ProviderConnectionId = connectionId;
        else if (id is null && row.ProviderConnectionId is null && usageLimits is not null)
        {
            dedicatedConnection = await usageLimits.CreateDedicatedConnectionForModelAsync(name, row.Id, ct);
            row.ProviderConnectionId = dedicatedConnection.Id;
        }
        row.AsrPresetId = presetId;
        row.AsrBatchBaseUrl = batchBaseUrl;
        if (request.AsrPrompt is not null)
            row.AsrPrompt = prompt!.Text == AiAsrPromptTemplate.DefaultText ? null : prompt.Text;
        row.MaxOutputTokens = request.MaxOutputTokens; row.Revision = Guid.NewGuid(); row.UpdatedAt = DateTimeOffset.UtcNow;
        if (key is not null) row.ApiKeySecret = secrets.Protect(key);
        if (id is null) db.AiModelProfiles.Add(row);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            DetachAfterFailedSave(row, dedicatedConnection);
            throw Conflict();
        }
        catch (DbUpdateException error) when (IsConflict(error))
        {
            DetachAfterFailedSave(row, dedicatedConnection);
            throw Conflict();
        }
        return Map(row);
    }

    public async Task DeleteAsync(Guid id, Guid revision, CancellationToken ct)
    {
        var row = await db.AiModelProfiles.SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new DomainException(40401, "模型配置不存在");
        if (row.Revision != revision) throw Conflict();
        if (await db.AiModelRuntime.AnyAsync(x => x.TextModelId == id || x.VisionModelId == id ||
                x.TranscriptionModelId == id || x.NoteOrganizationModelId == id || x.NoteTodoModelId == id ||
                x.CalendarPlanningModelId == id, ct))
            throw new DomainException(40901, "请先清空或切换默认模型；已有调用记录不会随配置删除");
        db.AiModelProfiles.Remove(row);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw Conflict(); }
        catch (DbUpdateException error) when (IsConflict(error)) { throw Conflict(); }
    }

    public async Task<AiModelSettingsDto> GetSettingsAsync(CancellationToken ct)
    {
        var row = await db.AiModelRuntime.AsNoTracking().SingleOrDefaultAsync(ct);
        return row is null ? new(Guid.Empty, false, null, null, null) : Map(row);
    }

    public async Task<AiModelSettingsDto> SaveSettingsAsync(SaveAiModelSettingsRequest request, CancellationToken ct)
    {
        if (request.CallContentRetentionDays is { } retentionDays &&
            retentionDays is not (0 or 7 or 30 or 90))
            throw Invalid("调用内容保留期限只能选择 7、30、90 天或仅手动清理");
        var row = await db.AiModelRuntime.SingleOrDefaultAsync(ct);
        if ((row?.Revision ?? Guid.Empty) != request.ExpectedRevision) throw Conflict();
        var textModelId = ClearEmpty(request.TextModelId);
        var visionModelId = ClearEmpty(request.VisionModelId);
        var transcriptionModelId = ClearEmpty(request.TranscriptionModelId);
        var purposes = new
        {
            NoteOrganization = request.HasNoteOrganizationModelId
                ? ClearEmpty(request.NoteOrganizationModelId)
                : row?.NoteOrganizationModelId,
            NoteTodo = request.HasNoteTodoModelId
                ? ClearEmpty(request.NoteTodoModelId)
                : row?.NoteTodoModelId,
            CalendarPlanning = request.HasCalendarPlanningModelId
                ? ClearEmpty(request.CalendarPlanningModelId)
                : row?.CalendarPlanningModelId
        };
        foreach (var (id, flag, validate) in new[]
                 {
                     (textModelId, AiModelCapabilityFlags.Text, true),
                     (visionModelId, AiModelCapabilityFlags.Vision, true),
                     (transcriptionModelId, AiModelCapabilityFlags.Transcription, true),
                     (purposes.NoteOrganization, NoteOrganizationRequiredCapabilities, request.HasNoteOrganizationModelId),
                     (purposes.NoteTodo, AiModelCapabilityFlags.Text, request.HasNoteTodoModelId),
                     (purposes.CalendarPlanning, AiModelCapabilityFlags.Text, request.HasCalendarPlanningModelId)
                 })
        {
            if (id is null || !validate) continue;
            var profile = await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (profile is null || request.Enabled && !profile.Enabled ||
                (profile.Capabilities & flag) != flag)
                throw Invalid("默认模型不存在、未启用或未声明对应能力");
            if (flag == AiModelCapabilityFlags.Transcription && string.IsNullOrWhiteSpace(profile.AsrPresetId))
                throw Invalid("默认语音转写模型必须绑定可用的ASR预设");
        }
        if (row is null) { row = new(); db.AiModelRuntime.Add(row); }
        row.Enabled = request.Enabled; row.TextModelId = textModelId;
        row.VisionModelId = visionModelId; row.TranscriptionModelId = transcriptionModelId;
        row.NoteOrganizationModelId = purposes.NoteOrganization;
        row.NoteTodoModelId = purposes.NoteTodo;
        row.CalendarPlanningModelId = purposes.CalendarPlanning;
        if (request.CallContentRetentionDays is { } configuredRetentionDays)
            row.CallContentRetentionDays = configuredRetentionDays;
        row.Revision = Guid.NewGuid();
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw Conflict(); }
        catch (DbUpdateException error) when (IsConflict(error)) { throw Conflict(); }
        return Map(row);
    }

    public static string Endpoint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw Invalid("API地址须为HTTP(S)绝对地址，包含实际API前缀（如/v1），不得夹带凭据、查询或片段");
        return uri.AbsoluteUri.TrimEnd('/') + "/";
    }

    private static void ValidateSecureDestination(string endpoint, string field)
    {
        var uri = new Uri(endpoint);
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            throw Invalid($"{field}必须使用HTTPS；仅本机回环地址允许HTTP");
    }

    private static bool IsTrustedMimoBatchEndpoint(string endpoint)
    {
        var uri = new Uri(endpoint);
        const string suffix = ".xiaomimimo.com";
        const string prefix = "batch-api-";
        var host = uri.IdnHost;
        if (!uri.IsDefaultPort || !host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
            !host.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var regionLength = host.Length - prefix.Length - suffix.Length;
        if (regionLength <= 0) return false;
        var region = host.Substring(prefix.Length, regionLength);
        return region.Length > 0 &&
               region.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');
    }

    private static bool ContainsSecret(string endpoint, string secret) =>
        Uri.UnescapeDataString(endpoint).Contains(secret, StringComparison.Ordinal);

    private static string Clean(string? value, int max, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > max || value.Any(char.IsControl))
            throw Invalid(field + "为空、过长或含控制字符");
        return value.Trim();
    }
    private static int ToFlags(IReadOnlyList<AiModelCapability>? values)
    {
        if (values is null || values.Count is < 1 or > 4 || values.Distinct().Count() != values.Count || values.Any(v => !Enum.IsDefined(v)))
            throw Invalid("请选择至少一种有效模型能力");
        return values.Aggregate(0, (result, item) => result | AiModelCapabilityFlags.ToFlag(item));
    }
    public static AiModelDto Map(AiModelProfileEntity row) => new(row.Id, row.Revision, row.Name, row.BaseUrl,
        row.Model, row.Enabled, Enum.GetValues<AiModelCapability>()
            .Where(v => AiModelCapabilityFlags.Has(row.Capabilities, v)).ToArray(),
        row.ApiKeySecret.Length != 0, row.TimeoutSeconds, row.MaxOutputTokens, row.CreatedAt, row.UpdatedAt,
        row.AsrPresetId, row.AsrBatchBaseUrl, row.AsrPrompt,
        row.Capabilities == AiModelCapabilityFlags.Transcription
            ? AiAsrPromptTemplate.Normalize(row.AsrPrompt).Revision
            : null,
        row.ProviderConnectionId, AiModelInputCapabilityCatalog.Describe(row));
    private static AiModelSettingsDto Map(AiModelRuntimeEntity row) => new(row.Revision, row.Enabled,
        row.TextModelId, row.VisionModelId, row.TranscriptionModelId, row.NoteOrganizationModelId,
        row.NoteTodoModelId, row.CalendarPlanningModelId, row.CallContentRetentionDays);
    private static Guid? ClearEmpty(Guid? id) => id == Guid.Empty ? null : id;
    private static DomainException Invalid(string message) => new(40001, message);
    private void DetachAfterFailedSave(AiModelProfileEntity row, AiProviderConnectionEntity? dedicatedConnection)
    {
        db.Entry(row).State = EntityState.Detached;
        if (dedicatedConnection is null) return;
        foreach (var entry in db.ChangeTracker.Entries<AiUsageLimitRuleEntity>()
                     .Where(x => x.State == EntityState.Added &&
                                 x.Entity.ConnectionId == dedicatedConnection.Id).ToArray())
            entry.State = EntityState.Detached;
        db.Entry(dedicatedConnection).State = EntityState.Detached;
    }

    private static bool IsConflict(DbUpdateException error) => error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation };
    private static DomainException Conflict() => new(40901, "配置已被修改、名称重复或仍被引用，请刷新核对后再保存");
}
