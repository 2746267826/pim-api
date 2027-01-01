using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Secrets;
using Pim.Infrastructure.Storage;
using static Pim.Infrastructure.Ai.AiCallAudit;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using ChatFinishReason = Microsoft.Extensions.AI.ChatFinishReason;

namespace Pim.Infrastructure.Ai;

public sealed class AiTextCallService(PimDbContext db, ISecretProtector secrets, IAiProfileChatClientFactory clients,
    ICurrentUserService currentUser, AiTextCallGate gate, AiVisionMaterialService? visionMaterials = null,
    AiUsageLimitService? usageLimits = null, TimeProvider? clock = null,
    AiProviderDispatchScheduler? dispatchScheduler = null,
    DbContextOptions<PimDbContext>? isolatedOptions = null,
    ManagedBinaryStore? responseContentStore = null) : IAiPurposeTextCallService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> PromotionLocks = new();
    internal const int MaxAudioContextBytes = 8 * 1024 * 1024;
    private sealed record OwnerCallScope(string SourceObjectType, string SourceObjectId, string Purpose);
    private sealed class AiModelRuntimeDisabledException : Exception { }
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public async Task<AiTextCallResultDto> GetAsync(Guid clientRequestId, CancellationToken ct)
    {
        var user = currentUser.UserId ?? throw new DomainException(1002, "请先登录");
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var row = await FindAsync(user, clientRequestId, ct) ?? throw new DomainException(40401, "尚未找到本次调用记录");
        return Result(row, true);
    }

    public Task<AiTextCallResultDto> CallAsync(AiTextCallRequest request, CancellationToken ct)
    {
        var owner = currentUser.UserId ?? throw new DomainException(1002, "请先登录");
        return CallCoreAsync(owner, request, null, null, null, null, null, ct, null);
    }

    /// <summary>
    /// Server-initiated text call for a configured purpose. The client cannot choose another
    /// purpose default; an unset purpose falls back to the legacy text/vision defaults.
    /// </summary>
    public Task<AiTextCallResultDto> CallForPurposeAsync(AiPurpose purpose, AiTextCallRequest request,
        CancellationToken ct)
    {
        var owner = currentUser.UserId ?? throw new DomainException(1002, "请先登录");
        if (request.ExpectedUserId != owner)
            throw new DomainException(40301, "会话已改变，本次未发送模型");
        return CallCoreAsync(owner, request, null, null, null, null, purpose, ct, null);
    }

    public Task<AiTextCallResultDto> CallVisionAsync(AiVisionCallRequest request, CancellationToken ct)
    {
        if (request.ExpectedUserId != currentUser.UserId) throw new DomainException(40301, "会话已改变，图片未发送；请重新核对账号");
        if (request.Consent?.Confirmed != true)
            throw new DomainException(40001, "请先核对本次图片、模型与目标地址，并明确同意发送图片");
        return CallCoreAsync(currentUser.UserId!.Value,
            new(request.ClientRequestId, request.ExpectedUserId, request.Prompt, request.SystemPrompt, request.ModelId),
            AiVisionMaterialService.Decode(request), null, request.Consent, null, null, ct, null);
    }

    // Background callers must supply the durable owner from their persisted task. This never impersonates an HTTP user.
    internal async Task<AiTextCallResultDto> CallForOwnerAsync(Guid owner, AiTextCallRequest request,
        AiVisionDestinationConsent destination, string sourceObjectType, string sourceObjectId, string purpose,
        CancellationToken ct,
        Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
            beforeProviderDispatch = null, AiModelInputCapabilityDto? inputCapabilities = null,
        string? inputFingerprintOverride = null)
    {
        var scope = RequireOwnerCallScope(sourceObjectType, sourceObjectId, purpose);
        await RequireActiveOwnerAsync(owner, ct);
        return await CallCoreAsync(owner, request, null, null, destination, scope, null, ct,
            beforeProviderDispatch, inputCapabilities, inputFingerprintOverride);
    }

    /// <summary>
    /// Generation-model call with the exact raw audio slices admitted by the note task. The
    /// caller must have already fixed owner, note/version, recording, file and hash identity.
    /// </summary>
    internal async Task<AiTextCallResultDto> CallWithAudioForOwnerAsync(Guid owner, AiTextCallRequest request,
        IReadOnlyList<AiAudioContextInput> audio, AiVisionDestinationConsent destination,
        string sourceObjectType, string sourceObjectId, string purpose, CancellationToken ct,
        Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
            beforeProviderDispatch = null, AiModelInputCapabilityDto? inputCapabilities = null,
        string? inputFingerprintOverride = null)
    {
        var scope = RequireOwnerCallScope(sourceObjectType, sourceObjectId, purpose);
        await RequireActiveOwnerAsync(owner, ct);
        ValidateAudioContext(owner, audio, inputCapabilities);
        return await CallCoreAsync(owner, request, null, audio, destination, scope, null, ct,
            beforeProviderDispatch, inputCapabilities, inputFingerprintOverride);
    }

    internal async Task<AiTextCallResultDto> CallVisionForOwnerAsync(Guid owner, AiVisionCallRequest request,
        string sourceObjectType, string sourceObjectId, string purpose, CancellationToken ct,
        Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
            beforeProviderDispatch = null,
        AiModelInputCapabilityDto? inputCapabilities = null,
        string? inputFingerprintOverride = null)
    {
        var scope = RequireOwnerCallScope(sourceObjectType, sourceObjectId, purpose);
        await RequireActiveOwnerAsync(owner, ct);
        if (request.ExpectedUserId != owner) throw new DomainException(40301, "会话已改变，图片未发送；请重新核对账号");
        if (request.Consent?.Confirmed != true)
            throw new DomainException(40001, "请先核对本次图片、模型与目标地址，并明确同意发送图片");
        var images = inputCapabilities is null
            ? AiVisionMaterialService.Decode(request)
            : AiVisionMaterialService.Decode(request, inputCapabilities);
        return await CallCoreAsync(owner,
            new(request.ClientRequestId, request.ExpectedUserId, request.Prompt, request.SystemPrompt, request.ModelId),
            images, null, request.Consent, scope, null, ct,
            beforeProviderDispatch, inputCapabilities, inputFingerprintOverride);
    }

    internal async Task<AiTextCallResultDto> CallVisionWithAudioForOwnerAsync(Guid owner,
        AiVisionCallRequest request, IReadOnlyList<AiAudioContextInput> audio,
        string sourceObjectType, string sourceObjectId, string purpose, CancellationToken ct,
        Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
            beforeProviderDispatch = null,
        AiModelInputCapabilityDto? inputCapabilities = null,
        string? inputFingerprintOverride = null)
    {
        var scope = RequireOwnerCallScope(sourceObjectType, sourceObjectId, purpose);
        await RequireActiveOwnerAsync(owner, ct);
        if (request.ExpectedUserId != owner)
            throw new DomainException(40301, "会话已改变，材料未发送；请重新核对账号");
        if (request.Consent?.Confirmed != true)
            throw new DomainException(40001, "请先核对本次材料、模型与目标地址，并明确同意发送");
        ValidateAudioContext(owner, audio, inputCapabilities);
        var images = inputCapabilities is null
            ? AiVisionMaterialService.Decode(request)
            : AiVisionMaterialService.Decode(request, inputCapabilities);
        return await CallCoreAsync(owner,
            new(request.ClientRequestId, request.ExpectedUserId, request.Prompt,
                request.SystemPrompt, request.ModelId),
            images, audio, request.Consent, scope, null, ct, beforeProviderDispatch,
            inputCapabilities, inputFingerprintOverride);
    }

    private async Task<AiTextCallResultDto> CallCoreAsync(Guid userId, AiTextCallRequest request,
        IReadOnlyList<AiVisionInput>? images, IReadOnlyList<AiAudioContextInput>? audio,
        AiVisionDestinationConsent? consent, OwnerCallScope? scope, AiPurpose? purpose,
        CancellationToken ct,
        Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
            beforeProviderDispatch,
        AiModelInputCapabilityDto? visionInputCapabilities = null,
        string? inputFingerprintOverride = null)
    {
        var vision = images is not null;
        var audioMode = audio is not null;
        var recordFormat = audioMode
            ? vision ? "sdk-multimodal-v1" : "sdk-audio-v1"
            : vision ? "sdk-vision-v1" : "sdk-text-v1";
        if (request.ExpectedUserId != userId) throw new DomainException(40301, "会话已改变，输入未发送；请重新核对账号后再调用");
        if (request.ClientRequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Prompt) ||
            request.Prompt.Length + (request.SystemPrompt?.Length ?? 0) > 200_000 || request.SystemPrompt?.Length > 32_000)
            throw new DomainException(40001, "需要有效请求标识和正文；系统提示最多32000字符，总输入最多200000字符");
        var fingerprint = inputFingerprintOverride ??
            Fingerprint(request, images, audio, consent, scope, purpose);
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var old = await FindAsync(userId, request.ClientRequestId, ct);
        if (old is not null) return Replay(old, fingerprint);

        var config = await db.AiModelRuntime.AsNoTracking().SingleOrDefaultAsync(ct);
        var selected = request.ModelId ?? (purpose is { } purposeValue
            ? AiPurposeModelResolver.ResolveId(config, purposeValue)
            : vision ? config?.VisionModelId : config?.TextModelId);
        var profile = selected is { } id ? await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) : null;
        // Consent is an assertion against server configuration, never a client-controlled routing override.
        // No file upload or model transport occurs if the displayed model/address/revision has changed.
        if ((vision || audioMode || scope is not null) && (consent?.Confirmed != true || profile is null || consent.ModelId != profile.Id ||
            consent.ModelRevision != profile.Revision || !string.Equals(consent.Endpoint, profile.BaseUrl, StringComparison.Ordinal)))
            throw new DomainException(40901, scope is null
                ? "模型或目标地址已变化；图片未发送，请刷新并重新核对同意"
                : "模型或目标地址已变化；材料未发送，请刷新并重新核对同意");
        var messages = new List<ChatMessage>();
        if (!string.IsNullOrEmpty(request.SystemPrompt)) messages.Add(new(ChatRole.System, request.SystemPrompt));
        messages.Add(new(ChatRole.User, request.Prompt));
        if (audioMode)
            foreach (var item in audio!)
                messages[^1].Contents.Add(new DataContent(item.Bytes, item.ContentType));
        var finalMessages = messages.Select(m => new { role = m.Role.Value, content = m.Text }).ToArray();
        string? key = null; string? configurationError = null;
        if (config?.Enabled != true) configurationError = "SDK直连尚未启用，请在模型设置中启用";
        else if (profile is null) configurationError = purpose is { } missingPurpose
            ? $"未配置{AiPurposeModelResolver.DisplayName(missingPurpose)}默认模型"
            : audioMode ? "未选择有效音频上下文模型"
                : vision ? "未选择有效视觉模型" : "未选择有效文本模型";
        else if (!profile.Enabled ||
            !AiModelCapabilityFlags.Has(profile.Capabilities,
                vision ? AiModelCapability.Vision : AiModelCapability.Text) ||
            audioMode && !AiModelCapabilityFlags.Has(profile.Capabilities,
                AiModelCapability.AudioUnderstanding))
            configurationError = "模型未启用或未声明对应能力";
        else if (visionInputCapabilities is not null &&
            (visionInputCapabilities.Status != "documented" ||
             visionInputCapabilities.ApplicationRequestBodyCeilingBytes is not > 0 ||
             visionInputCapabilities.ContextWindowTokens is not > 0 ||
             visionInputCapabilities.ProviderMaxOutputTokens is not > 0 ||
             string.IsNullOrWhiteSpace(visionInputCapabilities.DocumentedOutputLimitParameter) ||
             string.IsNullOrWhiteSpace(visionInputCapabilities.TextTokenEstimatorId) ||
             profile.MaxOutputTokens > visionInputCapabilities.ProviderMaxOutputTokens))
            configurationError = "所选模型的 PIM 请求资源、上下文、输出参数或校准 tokenizer 预算未知；旧整理结果保持可读";
        else if (visionInputCapabilities is not null && scope is not null &&
            (profile?.ProviderConnectionId is null || dispatchScheduler is null))
            configurationError = "H04 请求缺少持久化 Provider 调度连接，不能安全排队或恢复；本次未发送模型";
        else if (audioMode && visionInputCapabilities is not null &&
            visionInputCapabilities.AudioInputTransport != "base64")
            configurationError = "所选模型未证明支持本地音频 Base64 上传；原始录音未发送";
        else if (visionInputCapabilities is not null && profile is not null &&
            !FitsDocumentedContextBudget(request, images, audio, profile,
                visionInputCapabilities, out var contextBudgetIssue))
            configurationError = contextBudgetIssue;
        else if (vision && visionMaterials is null) configurationError = "图片材料存储尚不可用";
        else
        {
            try { key = secrets.Unprotect(profile.ApiKeySecret); if (string.IsNullOrEmpty(key)) configurationError = "模型凭据不可用，请重新保存"; }
            catch (Exception error) when (error is CryptographicException or FormatException) { configurationError = "模型凭据无法读取，请重新保存"; }
        }
        var capturedMessages = SafeJson(JsonSerializer.Serialize(finalMessages, Json), key, out var requestRedacted);
        var started = Now;
        var scheduledProvider = profile?.ProviderConnectionId is not null && dispatchScheduler is not null;
        var preparingVision = vision && configurationError is null;
        var row = new AiRequestLogEntity
        {
            UserId = userId, ClientRequestId = request.ClientRequestId, InputHash = fingerprint,
            Module = purpose is AiPurpose.CalendarPlanning ? "calendar"
                : purpose is AiPurpose.NoteOrganization or AiPurpose.NoteTodo ? "notes"
                : scope is null ? "system" : "notes",
            Purpose = scope?.Purpose ?? (purpose is { } logPurpose
                ? AiPurposeModelResolver.LogPurpose(logPurpose)
                : vision ? "ai.vision-call" : "ai.text-call"),
            SourceObjectType = scope?.SourceObjectType ?? (purpose is null ? "ai-model" : "user"),
            SourceObjectId = scope?.SourceObjectId ?? (purpose is null
                ? selected?.ToString() ?? "default" : userId.ToString()),
            Provider = "openai-compatible",
            Model = profile?.Model ?? "未选择", ModelProfileId = profile?.Id, ModelProfileName = profile?.Name,
            ProviderConnectionId = profile?.ProviderConnectionId,
            ModelRevision = profile?.Revision, ModelEndpoint = profile?.BaseUrl,
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = configurationError is not null ? "blocked" : preparingVision ? "preparing"
                : scheduledProvider ? "queued" : "running",
            AttemptNumber = 1, MaxAttempts = 1, StartedAt = started,
            ExecutionExpiresAt = configurationError is null && preparingVision
                ? started.Add(AiCallRecovery.PreparationLeaseDuration)
                : configurationError is null && !scheduledProvider
                    ? started.AddSeconds((profile?.TimeoutSeconds ?? 60) + 60) : null,
            RequestMessagesJson = capturedMessages, InputChars = request.Prompt.Length + (request.SystemPrompt?.Length ?? 0),
            RequestPayloadJson = JsonSerializer.Serialize(new { model = profile?.Model,
                maxOutputTokens = profile?.MaxOutputTokens, stream = false, recordFormat,
                audioContextSegments = audio?.Count }, Json),
            ContentRedacted = requestRedacted, ErrorMessage = configurationError,
            ErrorCode = configurationError is null ? null : "configuration_unavailable",
            FinishedAt = configurationError is null ? null : started,
            MetadataJson = JsonSerializer.Serialize(new { recordFormat, transportRetries = 0, requestBodyCaptured = false,
                providerAttempted = false,
                preparationOwnerToken = preparingVision ? Guid.NewGuid().ToString("N") : null,
                preparationHeartbeatAt = preparingVision ? started.ToString("O") : null,
                inputCapabilities = scope is null ? null : visionInputCapabilities,
                imageEncoding = vision ? "sha256-reference" : null,
                audioEncoding = audioMode ? "sha256-reference" : null,
                audioInputsReferenced = audio?.Count ?? 0,
                audioInputsSha256 = audio?.Select(x => x.SourceSha256).ToArray() ?? [],
                audioBindingSha256 = audio is null ? null : AudioBindingHash(audio),
                audioContextOwnerId = audio?.FirstOrDefault()?.OwnerId,
                audioContextNoteId = audio?.FirstOrDefault()?.NoteId,
                audioContextSourceVersionId = audio?.FirstOrDefault()?.SourceVersionId,
                destinationConsent = consent }, Json)
        };
        var imageRows = vision ? AiVisionMaterialService.Describe(row.Id, images!) : [];
        if (vision)
        {
            row.MetadataJson = SetVisionMaterialBindingMetadata(row.MetadataJson,
                AiVisionMaterialService.MaterialBindingHash(row.InputHash, imageRows));
            db.AiCallImages.AddRange(imageRows);
        }
        if (vision || audioMode)
        {
            var auditKey = key;
            if (auditKey is null && profile is not null && audioMode)
            {
                try { auditKey = secrets.Unprotect(profile.ApiKeySecret); }
                catch (Exception error) when (error is CryptographicException or FormatException) { }
            }
            var content = new List<object> { new { type = "text", text = request.Prompt } };
            if (vision)
                content.AddRange(imageRows.Select(x => (object)new
                {
                    type = "image_url",
                    image_url = new { url = $"pim-ai-image:{x.Id:D}" }
                }));
            if (audioMode)
                content.AddRange(audio!.Select((_, index) => (object)new
                {
                    type = "input_audio",
                    input_audio = new { data = $"pim-ai-audio:{index + 1:D5}", format = "wav" }
                }));
            var snapshot = new List<object>();
            if (!string.IsNullOrEmpty(request.SystemPrompt))
                snapshot.Add(new { role = "system", content = request.SystemPrompt });
            snapshot.Add(new { role = "user", content });
            row.RequestMessagesJson = SafeJson(JsonSerializer.Serialize(snapshot, Json), auditKey,
                out var mediaRedacted);
            row.ContentRedacted = row.ContentRedacted == true || mediaRedacted;
        }
        db.AiRequestLogs.Add(row);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.Entry(row).State = EntityState.Detached;
            foreach (var image in imageRows) db.Entry(image).State = EntityState.Detached;
            var winner = await FindAsync(userId, request.ClientRequestId, ct);
            if (winner is null) throw;
            return Replay(winner, fingerprint);
        }
        if (configurationError is not null) return Result(row, false);
        if (vision)
        {
            var preparationOwnerToken = AiCallRecovery.TryGetPreparationOwnerToken(row, out var token) ? token : null;
            try
            {
                await visionMaterials!.StoreForOwnerAsync(userId, imageRows, images!, ct,
                    preparationOwnerToken, visionInputCapabilities);
                if (!await CompleteVisionPreparationAsync(row, preparationOwnerToken, scheduledProvider,
                        profile?.TimeoutSeconds ?? 60, ct))
                    throw new VisionPreparationLeaseLostException();
            }
            catch (VisionPreparationLeaseLostException)
            {
                var current = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.Id,
                    CancellationToken.None);
                if (current is not null && current.Status == "failed" && current.ErrorCode == "preparing_interrupted")
                    await CleanupVisionAfterPreparationFailureAsync(userId, row.Id);
                return Result(current ?? row, true);
            }
            catch (OperationCanceledException)
            {
                if (!await FinalizePreparationFailureAsync(row, preparationOwnerToken, "cancelled",
                        "cancelled", "图片材料保存前调用已取消，模型请求尚未发送", CancellationToken.None))
                {
                    var current = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.Id,
                        CancellationToken.None);
                    return Result(current ?? row, true);
                }
                await CleanupVisionAfterPreparationFailureAsync(userId, row.Id);
                return await FinishAsync(row);
            }
            catch (Exception)
            {
                if (!await FinalizePreparationFailureAsync(row, preparationOwnerToken, "failed",
                        "image_prepare_failed", "图片材料未能完整持久化，模型请求尚未发送；请核对文件来源和调用记录",
                        CancellationToken.None))
                {
                    var current = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.Id,
                        CancellationToken.None);
                    return Result(current ?? row, true);
                }
                await CleanupVisionAfterPreparationFailureAsync(userId, row.Id);
                return await FinishAsync(row);
            }
        }
        var activeProfile = profile!;

        return await ExecuteProviderAsync(row, activeProfile, key!, messages, images, imageRows,
            audio, consent, recordFormat, vision, audioMode, ct, beforeProviderDispatch,
            recovery: false, cancelQueuedOnCancellation: true,
            visionInputCapabilities: visionInputCapabilities);
    }

    /// <summary>
    /// Resumes one durable ordinary text or vision request after a process restart. The request
    /// must still prove that no provider attempt happened and may only have a queued standard
    /// lease. A running, terminal, or ambiguous lease is closed as an unknown outcome.
    /// </summary>
    internal async Task RecoverQueuedAsync(Guid logId, CancellationToken ct,
        IReadOnlyList<AiAudioContextInput>? noteDerivedAudio = null,
        string? noteDerivedPrompt = null, string? expectedInputHash = null)
    {
        var row = await db.AiRequestLogs.SingleOrDefaultAsync(x => x.Id == logId, ct);
        if (row is null || row.Status != "queued") return;
        var noteDerivedAudioRequest = IsRecoverableNoteDerivedAudio(row);
        if (!AiCallRecovery.IsNormalTextOrVision(row) && !noteDerivedAudioRequest) return;
        if (row.ProviderConnectionId is not { } connectionId)
        {
            await CloseQueuedRecoveryAsync(row, "failed", "recovery_not_schedulable",
                "普通Provider请求缺少持久化Provider连接，未发送模型；请明确发起新调用", false, ct);
            return;
        }
        var lease = await db.AiProviderDispatchLeases.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ConnectionId == connectionId && x.RequestLogId == row.Id, ct);
        var disposition = noteDerivedAudioRequest
            ? ClassifyQueuedNoteDerivedAudio(row, lease, Now)
            : AiCallRecovery.ClassifyQueuedNormalRequest(row, lease, Now);
        if (disposition == AiCallRecovery.NormalRequestRecoveryDisposition.Ignore) return;
        if (disposition == AiCallRecovery.NormalRequestRecoveryDisposition.Cancel)
        {
            await CloseQueuedRecoveryAsync(row, "cancelled", "cancelled",
                "调用在进程恢复前已取消，模型请求尚未发送", false, ct);
            return;
        }
        if (disposition == AiCallRecovery.NormalRequestRecoveryDisposition.Unknown)
        {
            await CloseQueuedRecoveryAsync(row, "incomplete", "outcome_unknown",
                AiCallRecovery.WorkerLostOutcomeUnknownMessage, true, ct);
            return;
        }
        if (row.ContentRedacted == true && !noteDerivedAudioRequest)
        {
            await CloseQueuedRecoveryAsync(row, "failed", "recovery_payload_redacted",
                "持久化输入已脱敏，无法安全重建原始普通Provider请求；请明确发起新调用", false, ct);
            return;
        }
        if (noteDerivedAudioRequest && (noteDerivedAudio is null || noteDerivedPrompt is null ||
            expectedInputHash is null || row.InputHash != expectedInputHash ||
            !PersistedAudioBindingMatches(row.MetadataJson, noteDerivedAudio)))
        {
            await CloseQueuedRecoveryAsync(row, "failed", "recovery_audio_source_mismatch",
                "固定任务中的原始录音无法与 queued 调用的逐片来源绑定完全核对；未重发", false, ct);
            return;
        }
        if (dispatchScheduler is null)
        {
            await CloseQueuedRecoveryAsync(row, "failed", "recovery_not_schedulable",
                "普通Provider请求缺少持久化调度器，未发送模型", false, ct);
            return;
        }
        if (row.UserId is not { } owner ||
            !await db.Users.AsNoTracking().AnyAsync(x => x.Id == owner && x.IsActive, ct))
        {
            await CloseQueuedRecoveryAsync(row, "failed", "owner_inactive",
                "发起账号已停用，普通Provider请求未发送模型", false, ct);
            return;
        }
        if (!await db.AiModelRuntime.AsNoTracking().AnyAsync(x => x.Enabled, ct))
        {
            await CloseQueuedRecoveryAsync(row, "failed", "runtime_disabled",
                "SDK直连当前已停用，普通Provider请求未发送模型；请明确发起新调用", false, ct);
            return;
        }

        var profile = row.ModelProfileId is { } profileId
            ? await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == profileId, ct)
            : null;
        var recordFormat = RecordFormat(row.MetadataJson);
        var vision = recordFormat is "sdk-vision-v1" or "sdk-multimodal-v1";
        var audioMode = recordFormat is "sdk-audio-v1" or "sdk-multimodal-v1";
        if (profile is null || !profile.Enabled || profile.ProviderConnectionId != connectionId ||
            row.ModelRevision != profile.Revision || !string.Equals(row.Model, profile.Model, StringComparison.Ordinal) ||
            !string.Equals(row.ModelEndpoint, profile.BaseUrl, StringComparison.Ordinal) ||
            !AiModelCapabilityFlags.Has(profile.Capabilities,
                vision ? AiModelCapability.Vision : AiModelCapability.Text) ||
            audioMode && !AiModelCapabilityFlags.Has(profile.Capabilities,
                AiModelCapability.AudioUnderstanding))
        {
            await CloseQueuedRecoveryAsync(row, "failed", "configuration_changed",
                "模型配置或授权已变化，普通Provider请求未发送模型；请明确发起新调用", false, ct);
            return;
        }

        string key;
        try
        {
            key = secrets.Unprotect(profile.ApiKeySecret);
            if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("empty credential");
        }
        catch (Exception error) when (error is CryptographicException or FormatException or InvalidOperationException)
        {
            await CloseQueuedRecoveryAsync(row, "failed", "configuration_unavailable",
                "模型凭据无法恢复，普通Provider请求未发送模型；请重新保存配置后发起新调用", false, ct);
            return;
        }

        try
        {
            var inputCapabilities = ReadInputCapabilities(row.MetadataJson);
            var recovered = await RebuildRecoveryInputAsync(row, vision, owner, ct, inputCapabilities,
                audioMode ? noteDerivedAudio : null,
                noteDerivedAudioRequest ? noteDerivedPrompt : null);
            await ExecuteProviderAsync(row, profile, key, recovered.Messages, recovered.Images,
                recovered.ImageRows, recovered.Audio, null, recordFormat, vision, audioMode, ct, null,
                recovery: true, cancelQueuedOnCancellation: false,
                visionInputCapabilities: inputCapabilities);
        }
        catch (Exception error) when (error is InvalidDataException or DomainException or IOException or
            JsonException or InvalidOperationException or KeyNotFoundException)
        {
            await CloseQueuedRecoveryAsync(row, "failed", vision ? "image_prepare_failed" : "recovery_payload_invalid",
                vision ? "图片材料未能从持久化来源恢复，普通Provider请求未发送模型" :
                    "普通Provider请求的持久化输入无法恢复，未发送模型", false, ct);
        }
    }

    internal async Task CloseMalformedQueuedAsync(Guid logId, CancellationToken ct)
    {
        var row = await db.AiRequestLogs.SingleOrDefaultAsync(x => x.Id == logId, ct);
        if (row is null || !AiCallRecovery.IsMalformedGenericQueued(row)) return;
        await CloseQueuedRecoveryAsync(row, "failed", "recovery_metadata_invalid",
            "普通Provider请求的持久化元数据损坏，未发送模型；请明确发起新调用", false, ct);
    }

    private static bool FitsDocumentedContextBudget(AiTextCallRequest request,
        IReadOnlyList<AiVisionInput>? images, IReadOnlyList<AiAudioContextInput>? audio,
        AiModelProfileEntity profile, AiModelInputCapabilityDto capabilities,
        out string issue)
    {
        if (!AiModelTextTokenEstimator.TryEstimate(capabilities.TextTokenEstimatorId,
                request.SystemPrompt is { Length: > 0 }
                    ? request.SystemPrompt + "\n" + request.Prompt
                    : request.Prompt, out var textTokens))
        {
            issue = "所选 hosted API 没有可执行且经校准的文本 token estimator；提交前上下文预算未知";
            return false;
        }
        long audioTokens = 0;
        if (audio is { Count: > 0 })
        {
            var maxAudioBase64PayloadBytes = capabilities.MaxBase64AudioPayloadBytes;
            var audioInputs = audio.Select(item => new AiAudioTokenEstimateInput(
                item.Bytes.LongLength, item.Samples, NoteAudioFormats.RecordingSampleRateHz))
                .ToArray();
            if (!AiModelAudioTokenEstimator.TryEstimate(capabilities.AudioTokenEstimatorId,
                    audioInputs, out audioTokens))
            {
                issue = "所选模型没有可执行的音频 token estimator；提交前上下文预算无法核对";
                return false;
            }
            if (capabilities.AudioMediaTypes.Count == 0 ||
                maxAudioBase64PayloadBytes is not > 0 ||
                audio.Any(item => !capabilities.AudioMediaTypes.Contains(item.ContentType,
                        StringComparer.Ordinal) ||
                    AiVisionMaterialService.Base64PayloadByteCount(item.Bytes.LongLength) >
                        maxAudioBase64PayloadBytes.Value))
            {
                issue = "实际录音格式或 Base64 膨胀后超出所选模型已知预算；未发送";
                return false;
            }
        }
        if (images is not null && images.Any(image =>
                image.ImageTokenEstimatorId != capabilities.ImageTokenEstimatorId ||
                image.EstimatedImageTokens is null))
        {
            issue = "实际视觉输入缺少与所选模型匹配的图片 token 估值回执";
            return false;
        }

        try
        {
            var imageTokens = images?.Sum(image => image.EstimatedImageTokens ?? 0) ?? 0;
            var outputTokens = capabilities.EffectiveOutputTokens ?? profile.MaxOutputTokens;
            if (capabilities.ContextWindowTokens is { } context &&
                checked(textTokens + imageTokens + audioTokens + outputTokens) <= context)
            {
                issue = string.Empty;
                return true;
            }
        }
        catch (OverflowException)
        {
        }

        issue = "文本、图片、录音估值与预留输出 token 合计超过所选模型 context window；未发送";
        return false;
    }

    private async Task<RecoveredProviderInput> RebuildRecoveryInputAsync(
        AiRequestLogEntity row, bool vision, Guid owner, CancellationToken ct,
        AiModelInputCapabilityDto? inputCapabilities,
        IReadOnlyList<AiAudioContextInput>? audio = null, string? fixedPrompt = null)
    {
        if (vision && visionMaterials is null)
            throw new InvalidDataException("vision material service unavailable");
        var imageRows = vision
            ? await db.AiCallImages.AsNoTracking().Where(x => x.LogId == row.Id)
                .OrderBy(x => x.Index).ToListAsync(ct)
            : [];
        if (vision && (imageRows.Count < 1 || inputCapabilities is null &&
            (imageRows.Count > AiVisionMaterialService.MaxImages ||
            !imageRows.Select((image, index) => image.Index == index).All(x => x) ||
            imageRows.Any(x => x.ObjectKey is null || string.IsNullOrWhiteSpace(x.ProviderKey) ||
                x.ProviderId is null || x.ContentType is not ("image/png" or "image/jpeg") ||
                x.SizeBytes is < 1 or > AiVisionMaterialService.MaxImageBytes ||
                !AiVisionMaterialService.IsSha256(x.Sha256)) ||
            imageRows.Sum(x => x.SizeBytes) > AiVisionMaterialService.MaxTotalBytes)))
            throw new InvalidDataException("vision materials are not fully stored");
        var inputs = new Dictionary<Guid, AiVisionInput>();
        if (vision)
        {
            await visionMaterials!.ValidateForRecoveryAsync(owner, row.Id, imageRows, ct, inputCapabilities);
            VerifyVisionMaterialBinding(row, imageRows);
            foreach (var image in imageRows)
            {
                var read = await visionMaterials.ReadForOwnerAsync(owner, row.Id, image.Id, ct);
                inputs.Add(image.Id, new AiVisionInput(image.Name, read.ContentType, read.Bytes, image.Sha256));
            }
        }
        return new(ParsePersistedMessages(row.RequestMessagesJson, inputs,
                imageRows.Select(x => x.Id).ToArray(), audio, fixedPrompt),
            vision ? imageRows.Select(x => inputs[x.Id]).ToArray() : null, imageRows, audio);
    }

    private async Task CloseQueuedRecoveryAsync(AiRequestLogEntity row, string status,
        string errorCode, string errorMessage, bool providerAttempted, CancellationToken ct)
    {
        var connectionId = row.ProviderConnectionId;
        async Task<bool> CloseAsync()
        {
            var now = Now;
            var current = await db.AiRequestLogs.SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (current is null || current.Status != "queued" || current.ProviderConnectionId != connectionId ||
                !AiCallRecovery.IsNormalTextOrVision(current) &&
                !IsRecoverableNoteDerivedAudio(current) &&
                !AiCallRecovery.IsMalformedGenericQueued(current))
                return false;
            if (AiCallRecovery.TryGetDispatchClaim(current, out _, out var claimExpires) && claimExpires > now)
                return false;
            if (connectionId is { } providerConnectionId)
            {
                var activeLease = await db.AiProviderDispatchLeases.AsNoTracking().AnyAsync(x =>
                    x.ConnectionId == providerConnectionId && x.RequestLogId == row.Id &&
                    x.Kind == AiProviderDispatchKinds.Standard && x.Status == "running" &&
                    x.LeaseExpiresAt != null && x.LeaseExpiresAt > now, ct);
                if (activeLease) return false;
            }

            var actualAttempted = providerAttempted || AiCallRecovery.ProviderAttemptDefinitelyTrue(current);
            var finalStatus = actualAttempted ? "incomplete" : status;
            var finalCode = actualAttempted ? "outcome_unknown" : errorCode;
            var finalMessage = actualAttempted ? AiCallRecovery.WorkerLostOutcomeUnknownMessage : errorMessage;
            var expectedMetadata = current.MetadataJson;
            var expectedAttemptNumber = current.AttemptNumber;
            var expectedExecutionExpiresAt = current.ExecutionExpiresAt;
            var metadata = AiCallRecovery.SetProviderAttemptedMetadata(
                AiCallRecovery.ClearPreparationLeaseMetadata(AiCallRecovery.ClearDispatchClaimMetadata(expectedMetadata)),
                actualAttempted);
            int updated;
            if (db.Database.IsRelational())
            {
                updated = await db.AiRequestLogs
                    .Where(x => x.Id == current.Id && x.Status == "queued" && x.ProviderConnectionId == connectionId &&
                        x.AttemptNumber == expectedAttemptNumber &&
                        x.ExecutionExpiresAt == expectedExecutionExpiresAt &&
                        x.SourceObjectType == current.SourceObjectType && x.Purpose == current.Purpose &&
                        x.InitiatedAt == current.InitiatedAt && x.MetadataJson == expectedMetadata)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(x => x.Status, finalStatus)
                        .SetProperty(x => x.ErrorCode, finalCode)
                        .SetProperty(x => x.ErrorMessage, finalMessage)
                        .SetProperty(x => x.FinishedAt, now)
                        .SetProperty(x => x.ExecutionExpiresAt, (DateTimeOffset?)null)
                        .SetProperty(x => x.MetadataJson, metadata), ct);
            }
            else
            {
                current.Status = finalStatus;
                current.ErrorCode = finalCode;
                current.ErrorMessage = finalMessage;
                current.FinishedAt = now;
                current.ExecutionExpiresAt = null;
                current.MetadataJson = metadata;
                await db.SaveChangesAsync(ct);
                updated = 1;
            }
            if (updated != 1) return false;
            row.Status = finalStatus;
            row.ErrorCode = finalCode;
            row.ErrorMessage = finalMessage;
            row.FinishedAt = now;
            row.ExecutionExpiresAt = null;
            row.MetadataJson = metadata;
            if (connectionId.HasValue)
                await AiCallRecovery.SettleStandardLeasesAsync(db, row.Id, connectionId.Value, now, actualAttempted, ct);
            return true;
        }
        if (connectionId.HasValue)
            await AiCallRecovery.WithDispatchLockAsync(db, connectionId.Value, CloseAsync, ct);
        else
            await AiCallRecovery.WithRequestLockAsync(row.Id, CloseAsync, ct);
    }

    internal async Task<bool> TryPromoteQueuedAsync(AiRequestLogEntity row, AiProviderDispatchLease dispatchLease,
        string dispatchOwnerToken, string dispatchOwnerKind, DateTimeOffset executionExpiresAt, CancellationToken ct)
    {
        if (dispatchLease.Kind != AiProviderDispatchKinds.Standard ||
            row.ProviderConnectionId != dispatchLease.ConnectionId) return false;
        var mutex = PromotionLocks.GetOrAdd(row.Id, static _ => new SemaphoreSlim(1, 1));
        await mutex.WaitAsync(ct);
        try
        {
            var requiresGenericClaim = AiCallRecovery.IsStandardTextOrVision(row);
            var promoted = await AiCallRecovery.WithDispatchLockAsync(db, dispatchLease.ConnectionId, async () =>
            {
                var now = Now;
                var expectedAttemptNumber = row.AttemptNumber;
                var expectedExecutionExpiresAt = row.ExecutionExpiresAt;
                var expectedMetadata = row.MetadataJson;
                var promotedMetadata = AiCallRecovery.ClearDispatchClaimMetadata(row.MetadataJson);
                int updated;
                if (db.Database.IsRelational() && requiresGenericClaim)
                {
                    updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE ai_request_logs
                        SET status = 'running', execution_expires_at = {executionExpiresAt},
                            error_code = NULL, error_message = NULL, finished_at = NULL,
                            metadata_json = CAST({promotedMetadata} AS jsonb)
                        WHERE id = {row.Id}
                          AND status = 'queued'
                          AND attempt_number = {expectedAttemptNumber}
                          AND execution_expires_at IS NOT DISTINCT FROM {expectedExecutionExpiresAt}
                          AND initiated_at IS NULL
                          AND provider_connection_id = {dispatchLease.ConnectionId}
                          AND metadata_json = CAST({expectedMetadata} AS jsonb)
                          AND metadata_json ->> 'providerAttempted' = 'false'
                          AND metadata_json ->> 'dispatchOwnerToken' = {dispatchOwnerToken}
                          AND metadata_json ->> 'dispatchOwnerKind' = {dispatchOwnerKind}
                          AND (metadata_json ->> 'dispatchOwnerExpiresAt')::timestamptz > clock_timestamp()
                          AND source_object_type = {row.SourceObjectType}
                          AND purpose = {row.Purpose}
                          AND EXISTS (
                              SELECT 1 FROM ai_provider_dispatch_leases lease
                              WHERE lease.id = {dispatchLease.Id}
                                AND lease.connection_id = {dispatchLease.ConnectionId}
                                AND lease.request_log_id = {row.Id}
                                AND lease.kind = 'standard'
                                AND lease.status = 'running'
                                AND lease.scheduling_revision = {dispatchLease.SchedulingRevision}
                                AND lease.lease_expires_at > clock_timestamp())
                        """, ct);
                }
                else if (db.Database.IsRelational())
                {
                    updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE ai_request_logs
                        SET status = 'running', execution_expires_at = {executionExpiresAt},
                            error_code = NULL, error_message = NULL, finished_at = NULL
                        WHERE id = {row.Id}
                          AND status = 'queued'
                          AND attempt_number = {expectedAttemptNumber}
                          AND execution_expires_at IS NOT DISTINCT FROM {expectedExecutionExpiresAt}
                          AND initiated_at IS NULL
                          AND provider_connection_id = {dispatchLease.ConnectionId}
                          AND metadata_json = CAST({expectedMetadata} AS jsonb)
                          AND metadata_json ->> 'providerAttempted' = 'false'
                          AND source_object_type = {row.SourceObjectType}
                          AND purpose = {row.Purpose}
                          AND EXISTS (
                              SELECT 1 FROM ai_provider_dispatch_leases lease
                              WHERE lease.id = {dispatchLease.Id}
                                AND lease.connection_id = {dispatchLease.ConnectionId}
                                AND lease.request_log_id = {row.Id}
                                AND lease.kind = 'standard'
                                AND lease.status = 'running'
                                AND lease.scheduling_revision = {dispatchLease.SchedulingRevision}
                                AND lease.lease_expires_at > clock_timestamp())
                        """, ct);
                }
                else
                {
                    var current = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
                    var lease = await db.AiProviderDispatchLeases.SingleOrDefaultAsync(x => x.Id == dispatchLease.Id, ct);
                    if (current is null || lease is null || current.Status != "queued" ||
                        current.AttemptNumber != expectedAttemptNumber ||
                        current.ExecutionExpiresAt != expectedExecutionExpiresAt || current.MetadataJson != expectedMetadata ||
                        current.ProviderConnectionId != dispatchLease.ConnectionId || current.InitiatedAt is not null ||
                        !AiCallRecovery.ProviderAttemptDefinitelyFalse(current) ||
                        current.SourceObjectType != row.SourceObjectType || current.Purpose != row.Purpose ||
                        lease.ConnectionId != dispatchLease.ConnectionId || lease.RequestLogId != row.Id ||
                        lease.Kind != AiProviderDispatchKinds.Standard || lease.Status != "running" ||
                        lease.SchedulingRevision != dispatchLease.SchedulingRevision ||
                        lease.LeaseExpiresAt is not { } expires || expires <= now)
                        return false;
                    if (requiresGenericClaim &&
                        (!AiCallRecovery.TryGetDispatchClaim(current, out var claimOwner, out var claimKind, out var claimExpires) ||
                         !string.Equals(claimOwner, dispatchOwnerToken, StringComparison.Ordinal) ||
                         !string.Equals(claimKind, dispatchOwnerKind, StringComparison.Ordinal) ||
                         claimExpires <= now))
                        return false;
                    var tracked = db.AiRequestLogs.Local.SingleOrDefault(x => x.Id == current.Id);
                    if (tracked is not null)
                    {
                        await db.Entry(tracked).ReloadAsync(ct);
                        if (db.Entry(tracked).State == EntityState.Detached) return false;
                    }
                    tracked = db.AiRequestLogs.Local.SingleOrDefault(x => x.Id == current.Id);
                    if (tracked is not null && (tracked.Status != "queued" ||
                        tracked.AttemptNumber != expectedAttemptNumber ||
                        tracked.ExecutionExpiresAt != expectedExecutionExpiresAt || tracked.MetadataJson != expectedMetadata ||
                        tracked.ProviderConnectionId != dispatchLease.ConnectionId || tracked.InitiatedAt is not null))
                        return false;
                    var target = tracked ?? current;
                    target.Status = "running";
                    target.ExecutionExpiresAt = executionExpiresAt;
                    target.ErrorCode = null;
                    target.ErrorMessage = null;
                    target.FinishedAt = null;
                    target.MetadataJson = promotedMetadata;
                    if (tracked is null) db.AiRequestLogs.Update(target);
                    await db.SaveChangesAsync(ct);
                    updated = 1;
                }
                if (updated != 1)
                    return false;
                row.Status = "running";
                row.ExecutionExpiresAt = executionExpiresAt;
                row.ErrorCode = null;
                row.ErrorMessage = null;
                row.FinishedAt = null;
                row.MetadataJson = promotedMetadata;
                return true;
            }, ct);
            if (promoted && db.Entry(row).State == EntityState.Detached) db.Attach(row);
            return promoted;
        }
        finally
        {
            mutex.Release();
        }
    }

    private static string? RecordFormat(string? metadata)
    {
        try
        {
            using var document = JsonDocument.Parse(metadata ?? "{}");
            return document.RootElement.TryGetProperty("recordFormat", out var format) &&
                format.ValueKind == JsonValueKind.String ? format.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsRecoverableNoteDerivedAudio(AiRequestLogEntity row) =>
        row.SourceObjectType == NoteDerivedPrompts.SourceObjectType &&
        (row.Purpose is NoteDerivedPrompts.AudioBatchPurpose or NoteDerivedPrompts.RecordPurpose) &&
        (RecordFormat(row.MetadataJson) is "sdk-audio-v1" or "sdk-multimodal-v1");

    private static AiCallRecovery.NormalRequestRecoveryDisposition ClassifyQueuedNoteDerivedAudio(
        AiRequestLogEntity row, AiProviderDispatchLeaseEntity? lease, DateTimeOffset now)
    {
        if (row.Status != "queued" || !IsRecoverableNoteDerivedAudio(row))
            return AiCallRecovery.NormalRequestRecoveryDisposition.Ignore;
        if (!AiCallRecovery.ProviderAttemptDefinitelyFalse(row))
            return AiCallRecovery.NormalRequestRecoveryDisposition.Unknown;
        if (AiCallRecovery.TryGetDispatchClaim(row, out _, out var claimExpires) && claimExpires > now)
            return AiCallRecovery.NormalRequestRecoveryDisposition.Ignore;
        if (lease is null) return AiCallRecovery.NormalRequestRecoveryDisposition.Resume;
        if (lease.Kind != AiProviderDispatchKinds.Standard)
            return AiCallRecovery.NormalRequestRecoveryDisposition.Unknown;
        return lease.Status switch
        {
            "queued" => AiCallRecovery.NormalRequestRecoveryDisposition.Resume,
            "cancelled" => AiCallRecovery.NormalRequestRecoveryDisposition.Cancel,
            "running" when lease.LeaseExpiresAt is { } expires && expires > now
                => AiCallRecovery.NormalRequestRecoveryDisposition.Ignore,
            _ => AiCallRecovery.NormalRequestRecoveryDisposition.Unknown
        };
    }

    private static string AudioBindingHash(IReadOnlyList<AiAudioContextInput> audio) =>
        Hash(JsonSerializer.Serialize(AudioFingerprint(audio), Json));

    private static bool PersistedAudioBindingMatches(string? metadata,
        IReadOnlyList<AiAudioContextInput> audio)
    {
        if (audio.Count is < 1 or > 5_000 || audio.Any(item =>
                item.SizeBytes != item.Bytes.LongLength ||
                !string.Equals(item.Sha256, Digest(item.Bytes), StringComparison.Ordinal)))
            return false;
        try
        {
            using var document = JsonDocument.Parse(metadata ?? "{}");
            var root = document.RootElement;
            if (!root.TryGetProperty("audioEncoding", out var encoding) ||
                encoding.ValueKind != JsonValueKind.String || encoding.GetString() != "sha256-reference" ||
                !root.TryGetProperty("audioInputsReferenced", out var referenced) ||
                referenced.ValueKind != JsonValueKind.Number || !referenced.TryGetInt32(out var count) ||
                count != audio.Count ||
                !root.TryGetProperty("audioInputsSha256", out var hashes) ||
                hashes.ValueKind != JsonValueKind.Array || hashes.GetArrayLength() != audio.Count ||
                !root.TryGetProperty("audioBindingSha256", out var binding) ||
                binding.ValueKind != JsonValueKind.String ||
                !string.Equals(binding.GetString(), AudioBindingHash(audio), StringComparison.Ordinal))
                return false;
            var expectedHashes = audio.Select(item => item.SourceSha256).ToArray();
            if (!hashes.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) ||
                !hashes.EnumerateArray().Select(item => item.GetString())
                    .SequenceEqual(expectedHashes, StringComparer.Ordinal))
                return false;
            var first = audio[0];
            return root.TryGetProperty("audioContextOwnerId", out var owner) &&
                owner.ValueKind == JsonValueKind.String && owner.TryGetGuid(out var ownerId) &&
                ownerId == first.OwnerId &&
                root.TryGetProperty("audioContextNoteId", out var note) &&
                note.ValueKind == JsonValueKind.String && note.TryGetGuid(out var noteId) &&
                noteId == first.NoteId &&
                root.TryGetProperty("audioContextSourceVersionId", out var version) &&
                version.ValueKind == JsonValueKind.String && version.TryGetGuid(out var versionId) &&
                versionId == first.SourceVersionId &&
                audio.All(item => item.OwnerId == first.OwnerId && item.NoteId == first.NoteId &&
                    item.SourceVersionId == first.SourceVersionId);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static AiModelInputCapabilityDto? ReadInputCapabilities(string? metadata)
    {
        try
        {
            using var document = JsonDocument.Parse(metadata ?? "{}");
            if (!document.RootElement.TryGetProperty("inputCapabilities", out var capabilities) ||
                capabilities.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return null;
            if (capabilities.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("persisted input capability snapshot is not an object");
            return JsonSerializer.Deserialize<AiModelInputCapabilityDto>(capabilities.GetRawText(), Json)
                ?? throw new InvalidDataException("persisted input capability snapshot is empty");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("persisted model input capability snapshot is invalid", error);
        }
    }

    private static List<ChatMessage> ParsePersistedMessages(string json,
        IReadOnlyDictionary<Guid, AiVisionInput>? images, IReadOnlyList<Guid>? expectedImageIds = null,
        IReadOnlyList<AiAudioContextInput>? audio = null, string? fixedPrompt = null)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("persisted messages are not an array");
        var messages = new List<ChatMessage>();
        var usedImages = new HashSet<Guid>();
        var usedImageOrder = new List<Guid>();
        var usedAudioOrder = new List<int>();
        var fixedPromptParts = 0;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("role", out var roleValue) || roleValue.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("persisted message role is missing");
            var role = roleValue.GetString() switch
            {
                "system" => ChatRole.System,
                "user" => ChatRole.User,
                "assistant" => ChatRole.Assistant,
                _ => throw new InvalidDataException("persisted message role is invalid")
            };
            if (!item.TryGetProperty("content", out var content))
                throw new InvalidDataException("persisted message content is missing");
            if (content.ValueKind == JsonValueKind.String)
            {
                var messageText = content.GetString() ?? string.Empty;
                if (fixedPrompt is not null && role == ChatRole.User)
                {
                    messageText = fixedPrompt;
                    fixedPromptParts++;
                }
                messages.Add(new ChatMessage(role, messageText));
                continue;
            }
            if (content.ValueKind != JsonValueKind.Array || images is null && audio is null)
                throw new InvalidDataException("persisted multimodal content is invalid");
            var parts = new List<Microsoft.Extensions.AI.AIContent>();
            foreach (var part in content.EnumerateArray())
            {
                if (!part.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("persisted content part type is missing");
                switch (type.GetString())
                {
                    case "text":
                        var textValue = part.GetProperty("text").GetString() ?? string.Empty;
                        if (fixedPrompt is not null && role == ChatRole.User)
                        {
                            textValue = fixedPrompt;
                            fixedPromptParts++;
                        }
                        parts.Add(new TextContent(textValue));
                        break;
                    case "image_url":
                        var url = part.GetProperty("image_url").GetProperty("url").GetString();
                        const string prefix = "pim-ai-image:";
                        if (images is null || url is null || !url.StartsWith(prefix, StringComparison.Ordinal) ||
                            !Guid.TryParse(url[prefix.Length..], out var imageId) ||
                            !images.TryGetValue(imageId, out var image) || !usedImages.Add(imageId))
                            throw new InvalidDataException("persisted image reference is invalid");
                        usedImageOrder.Add(imageId);
                        parts.Add(new DataContent(image.Bytes, image.ContentType));
                        break;
                    case "input_audio":
                        var audioReference = part.GetProperty("input_audio").GetProperty("data").GetString();
                        const string audioPrefix = "pim-ai-audio:";
                        if (audioReference is null ||
                            !audioReference.StartsWith(audioPrefix, StringComparison.Ordinal) ||
                            !int.TryParse(audioReference[audioPrefix.Length..], out var audioIndex) ||
                            audio is null || audioIndex < 1 || audioIndex > audio.Count ||
                            usedAudioOrder.Contains(audioIndex - 1))
                            throw new InvalidDataException("persisted audio reference is invalid");
                        usedAudioOrder.Add(audioIndex - 1);
                        var audioInput = audio[audioIndex - 1];
                        parts.Add(new DataContent(audioInput.Bytes, audioInput.ContentType));
                        break;
                    default:
                        throw new InvalidDataException("persisted content part is unsupported");
                }
            }
            messages.Add(new ChatMessage(role, parts));
        }
        if (messages.Count == 0 || images is not null &&
            (expectedImageIds is null || !usedImageOrder.SequenceEqual(expectedImageIds)) ||
            audio is not null && !usedAudioOrder.SequenceEqual(Enumerable.Range(0, audio.Count)) ||
            fixedPrompt is not null && fixedPromptParts != 1)
            throw new InvalidDataException("persisted messages do not cover the fixed input");
        return messages;
    }

    private sealed record RecoveredProviderInput(
        List<ChatMessage> Messages, IReadOnlyList<AiVisionInput>? Images,
        IReadOnlyList<AiCallImageEntity> ImageRows, IReadOnlyList<AiAudioContextInput>? Audio);

    private async Task<AiTextCallResultDto> ExecuteProviderAsync(
        AiRequestLogEntity row, AiModelProfileEntity activeProfile, string key,
        List<ChatMessage> messages, IReadOnlyList<AiVisionInput>? images,
        IReadOnlyList<AiCallImageEntity> imageRows, IReadOnlyList<AiAudioContextInput>? audio,
        AiVisionDestinationConsent? consent, string recordFormat, bool vision, bool audioMode,
        CancellationToken ct,
        Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
            beforeProviderDispatch,
        bool recovery, bool cancelQueuedOnCancellation,
        AiModelInputCapabilityDto? visionInputCapabilities = null)
    {
        var owner = row.UserId ?? throw new InvalidOperationException(
            "A persisted AI request must have an owner before provider execution");
        var gateEntered = false;
        AiProviderDispatchLease? dispatchLease = null;
        CancellationTokenSource? dispatchClaimStop = null;
        Task? dispatchClaimHeartbeat = null;
        try
        {
            if (activeProfile.ProviderConnectionId is { } connectionId && dispatchScheduler is not null)
            {
                // AcquireAsync admits the provider slot. The request row has a separate
                // conditional claim so a duplicate recovery worker cannot send the same log.
                var dispatchOwnerToken = Guid.NewGuid().ToString("N");
                var dispatchOwnerKind = recovery ? "recovery" : "foreground";
                var usesGenericClaim = AiCallRecovery.IsStandardTextOrVision(row);
                if (!await AiCallRecovery.TryClaimDispatchAsync(db, row, dispatchOwnerToken, dispatchOwnerKind, Now, ct))
                {
                    var current = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
                    return Result(current ?? row, true);
                }
                if (usesGenericClaim)
                {
                    dispatchClaimStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    dispatchClaimHeartbeat = MaintainDispatchClaimAsync(row.Id, connectionId, dispatchOwnerToken,
                        dispatchClaimStop);
                }
                AiProviderDispatchLease acquiredLease;
                try
                {
                    acquiredLease = await dispatchScheduler.AcquireAsync(connectionId, row.Id, row.Id.ToString("N"),
                        row.SourceObjectType + ":" + row.SourceObjectId, AiProviderDispatchKinds.Standard,
                        TimeSpan.FromSeconds(activeProfile.TimeoutSeconds + 60), dispatchClaimStop?.Token ?? ct,
                        cancelQueuedOnCancellation);
                    dispatchLease = acquiredLease;
                }
                finally
                {
                    await StopDispatchClaimAsync(dispatchClaimStop, dispatchClaimHeartbeat);
                    dispatchClaimStop = null; dispatchClaimHeartbeat = null;
                }
                await db.Entry(row).ReloadAsync(ct);
                if (!await TryPromoteQueuedAsync(row, acquiredLease, dispatchOwnerToken, dispatchOwnerKind,
                    Now.AddSeconds(activeProfile.TimeoutSeconds + 60), ct))
                {
                    // AcquireAsync can return a running lease that another live request owner
                    // is about to promote. Release only while holding the same connection lock
                    // and after confirming this request claim still belongs to this owner.
                    await AiCallRecovery.ReleaseUnpromotedDispatchAsync(db, row, acquiredLease,
                        dispatchOwnerToken, dispatchOwnerKind, Now, CancellationToken.None);
                    dispatchLease = null;
                    var current = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
                    return Result(current ?? row, true);
                }
            }
            else if (!gate.TryEnter(vision))
            {
                row.Status = "blocked";
                row.ErrorCode = "busy";
                row.ErrorMessage = "同时最多4个SDK调用，其中视觉最多2个，请稍后发起新调用";
                MarkProviderNotAttempted(row);
                return await FinishAsync(row);
            }
            if (dispatchLease is null) gateEntered = true;

            using var callerScope = AiProviderCircuitBreaker.EnterCallerScope(ct);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(activeProfile.TimeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct);
            var requestPayloadCaptured = false;
            AiTextWireCapture? activeWire = null;
            Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
                guardedBeforeProviderDispatch = null;
            if (beforeProviderDispatch is not null)
                guardedBeforeProviderDispatch = async (transportToken, dispatch) =>
                {
                    await EnsureSdkRuntimeEnabledAsync(transportToken);
                    return await beforeProviderDispatch(transportToken, async () =>
                    {
                        if (activeWire is not null)
                            requestPayloadCaptured = await CaptureRequestBeforeSendAsync(
                                row, activeWire, key, transportToken) || requestPayloadCaptured;
                        return await dispatch();
                    });
                };
            var requestBodyCeiling = visionInputCapabilities is null
                ? AiTextResponseLimitHandler.DefaultMaxRequestBodyBytes
                : Math.Min(visionInputCapabilities.ApplicationRequestBodyCeilingBytes,
                    AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes);
            using var wire = new AiTextWireCapture(audio: audio,
                beforeProviderDispatch: guardedBeforeProviderDispatch,
                maxRequestBytes: requestBodyCeiling,
                useExplicitRequestBodyBudget: visionInputCapabilities is not null);
            if (visionInputCapabilities is not null)
                wire.SetProviderRequestBodyLimit(visionInputCapabilities.ProviderRequestBodyMaxBytes);
            AiResponseContentAudit.Configure(wire, responseContentStore, owner, row.Id, key);
            activeWire = wire;
            // The note task's custom dispatch path persists the same marker under its owner lease.
            if (beforeProviderDispatch is null)
                wire.SetBeforeFirstSend(async () =>
                {
                    await EnsureSdkRuntimeEnabledAsync(linked.Token);
                    requestPayloadCaptured = await CaptureRequestBeforeSendAsync(
                        row, wire, key, linked.Token) || requestPayloadCaptured;
                    await AiPricingService.MarkSentAsync(db, row, Now, linked.Token);
                });
            var materialsReady = !vision;
            bool? outcomeKnown = null;
            try
            {
                if (vision)
                {
                    materialsReady = true;
                    if (visionInputCapabilities is not null)
                        wire.SetImageInputCapabilities(visionInputCapabilities.ImageMediaTypes,
                            visionInputCapabilities.MaxBase64ImagePayloadBytes);
                    wire.SetImages(imageRows.Select((x, index) => new AiVisionAuditImage(x.Id,
                        $"data:{images![index].ContentType};base64,{Convert.ToBase64String(images[index].Bytes)}")).ToArray());
                    wire.SetImageMaterialManifestHash(AiVisionMaterialService.MaterialBindingHash(
                        row.InputHash, imageRows));
                    if (!recovery)
                        foreach (var image in images!) messages[^1].Contents.Add(new DataContent(image.Bytes, image.ContentType));
                }
                if (audioMode && visionInputCapabilities is not null)
                    wire.SetAudioInputCapabilities(visionInputCapabilities.AudioMediaTypes,
                        visionInputCapabilities.MaxBase64AudioPayloadBytes);
                if (visionInputCapabilities is not null)
                    wire.SetDocumentedOutputLimitParameter(
                        visionInputCapabilities.DocumentedOutputLimitParameter!,
                        activeProfile.MaxOutputTokens);
                using var client = clients.Create(new(activeProfile.BaseUrl, activeProfile.Model, key,
                    activeProfile.TimeoutSeconds, activeProfile.MaxOutputTokens));
                var response = await client.Client.GetResponseAsync(messages,
                    new ChatOptions { MaxOutputTokens = activeProfile.MaxOutputTokens }, linked.Token);
                row.ResponseText = Safe(response.Text, key, out var replyRedacted);
                var raw = response.RawRepresentation is ChatCompletion completion ? ModelReaderWriter.Write(completion).ToString()
                    : JsonSerializer.Serialize(new { response.ResponseId, response.ModelId, response.FinishReason, response.Messages, response.Usage }, Json);
                row.ResponseRawJson = SafeJson(raw, key, out var rawRedacted);
                row.ContentRedacted = row.ContentRedacted == true || replyRedacted || rawRedacted;
                row.FinishReason = response.FinishReason?.Value;
                row.PromptTokens = Count(response.Usage?.InputTokenCount); row.CompletionTokens = Count(response.Usage?.OutputTokenCount);
                row.TotalTokens = Count(response.Usage?.TotalTokenCount);
                outcomeKnown = true;
                // Missing usage/cost stays unknown; no invented token counts, prices or currency.
                if (response.FinishReason == ChatFinishReason.Stop && !string.IsNullOrEmpty(response.Text)) row.Status = "succeeded";
                else
                { row.Status = "incomplete"; row.ErrorCode = "incomplete_output"; row.ErrorMessage = "模型未正常结束或未返回文本，请核对实际回复和结束原因"; }
            }
            catch (AiModelRuntimeDisabledException)
            {
                wire.DiscardRequestBody();
                row.Status = "failed";
                row.ErrorCode = "runtime_disabled";
                row.ErrorMessage = "SDK直连在等待Provider额度期间已停用，本次未发送模型请求";
                row.MetadataJson = AiCallRecovery.SetProviderAttemptedMetadata(row.MetadataJson, false);
            }
            catch (AiProviderSendRejectedException)
            {
                wire.DiscardRequestBody();
                row.Status = "cancelled";
                row.ErrorCode = "cancelled";
                row.ErrorMessage = "处理状态已变化，本次未启动供应商请求";
            }
            catch (OperationCanceledException)
            {
                var providerMayHaveReceivedRequest = wire.ProviderAttempted;
                if (!providerMayHaveReceivedRequest) wire.DiscardRequestBody();
                outcomeKnown = !providerMayHaveReceivedRequest;
                row.Status = ct.IsCancellationRequested && !providerMayHaveReceivedRequest
                    ? "cancelled" : ct.IsCancellationRequested ? "incomplete" : "timed_out";
                row.ErrorCode = row.Status == "incomplete" ? "provider_outcome_unknown" : row.Status;
                if (providerMayHaveReceivedRequest)
                    row.ErrorMessage = "请求已进入供应商调用，取消后结果无法确认；请核对调用记录后再决定是否重试";
                else if (ct.IsCancellationRequested)
                    row.ErrorMessage = "调用在供应商请求前被取消，模型请求尚未发送";
                else
                    row.ErrorMessage = "模型请求在发送前超时，本次未发送供应商请求";
                if (!materialsReady && vision) row.ErrorMessage = "图片材料保存已取消或超时，本次未发送模型";
            }
            catch (ClientResultException error)
            {
                outcomeKnown = true;
                row.Status = "failed"; row.ErrorCode = "upstream_http_" + error.Status;
                row.ErrorMessage = "模型服务返回HTTP " + error.Status + "，请核对配置或稍后发起新调用";
                var body = error.GetRawResponse()?.Content?.ToString();
                if (!string.IsNullOrEmpty(body))
                {
                    row.ResponseRawJson = SafeJson(ValidJson(body), key, out var redacted);
                    row.ContentRedacted = row.ContentRedacted == true || redacted;
                }
            }
            catch (AiProviderCircuitOpenException error)
            {
                outcomeKnown = false;
                row.Status = "blocked";
                row.ErrorCode = "circuit_open";
                row.ErrorMessage = error.Message;
            }
            catch (Exception)
            {
                outcomeKnown = wire.ProviderAttempted ? null : true;
                row.Status = "failed"; row.ErrorCode = materialsReady ? "provider_error" : "image_prepare_failed";
                row.ErrorMessage = materialsReady ? "模型连接、格式或响应大小异常；本次未自动重试，请核对调用记录" : "图片材料未能完整保存，本次未发送模型，请核对文件来源和调用记录";
            }
            finally
            {
                if (wire.RequestBody is { } sent)
                {
                    row.RequestPayloadJson = SafeJson(sent, key, out var redacted);
                    var messagesRedacted = false;
                    try
                    {
                        using var parsed = JsonDocument.Parse(sent);
                        if (parsed.RootElement.ValueKind == JsonValueKind.Object &&
                            parsed.RootElement.TryGetProperty("messages", out var actual))
                            row.RequestMessagesJson = SafeJson(actual.GetRawText(), key, out messagesRedacted);
                    }
                    catch (JsonException)
                    {
                        // Retain the full audited request if an adapter emits non-JSON.
                    }
                    row.ContentRedacted = row.ContentRedacted == true || redacted || messagesRedacted;
                }
                if (wire.ResponseBody is { } received)
                {
                    row.ResponseRawJson = SafeJson(ValidJson(received), key, out var redacted);
                    row.ContentRedacted = row.ContentRedacted == true || redacted;
                }
                if (wire.ResponseTooLarge)
                {
                    row.Status = "failed";
                    row.ErrorCode = "response_too_large";
                    row.ErrorMessage = $"响应超过 {wire.ResponseLimitBytes} 字节的单次审计上限；已接收部分状态已记录";
                }
                AiResponseContentAudit.ApplyToLog(row, wire);
                if (wire.RequestRejected)
                {
                    row.Status = "failed";
                    row.ErrorCode = wire.RequestRejectionCode ??
                        (audioMode ? "audio_manifest_mismatch" : "image_manifest_mismatch");
                    row.ErrorMessage = wire.RequestRejectionMessage ??
                        (audioMode ? "SDK音频清单与固定材料不一致，本次未发送模型" :
                            "SDK图片清单与固定材料不一致，本次未发送模型");
                }
                if (wire.ProviderAttempted) AiRequestBilling.Record(row, wire.ResponseBody ?? row.ResponseRawJson);
                row.MetadataJson = JsonSerializer.Serialize(new { recordFormat, transportRetries = 0,
                    requestBodyCaptured = wire.RequestBody is not null || requestPayloadCaptured,
                    responseBodyComplete = wire.ResponseBodyComplete,
                    providerRequestBodyBytes = wire.ProviderRequestBodyBytes,
                    providerRequestBodySha256 = wire.ProviderRequestBodySha256,
                    providerRequestImageManifestSha256 = wire.ImageMaterialManifestSha256,
                    responseLimitBytes = wire.ResponseLimitBytes,
                    responseTooLarge = wire.ResponseTooLarge,
                    responseStorageFailure = wire.ResponseStorageFailed,
                    responseStorageFailureKind = wire.ResponseStorageFailureKind,
                    responseContent = AiResponseContentAudit.Reference(wire, row.Id),
                    responseContentRedacted = wire.ResponseContentRedacted,
                    providerAttempted = wire.ProviderAttempted,
                    outcomeKnown,
                    imageEncoding = vision ? "sha256-reference" : null, destinationConsent = consent,
                    imageInputsStored = vision ? imageRows.All(x => x.ObjectKey is not null) : (bool?)null,
                    imageTokenEstimates = images?.Select(image => new
                    {
                        image.Name,
                        image.ContentType,
                        image.Sha256,
                        sizeBytes = image.Bytes.LongLength,
                        image.ImageTokenEstimatorId,
                        image.EstimatedImageTokens,
                        image.WidthPixels,
                        image.HeightPixels
                    }).ToArray(),
                    inputCapabilities = visionInputCapabilities,
                    audioEncoding = audioMode ? "sha256-reference" : null,
                    audioInputsReferenced = audio?.Count ?? 0,
                    audioInputsSha256 = audio?.Select(x => x.SourceSha256).ToArray() ?? [],
                    audioBindingSha256 = audio is null ? null : AudioBindingHash(audio),
                    audioContextOwnerId = audio?.FirstOrDefault()?.OwnerId,
                    audioContextNoteId = audio?.FirstOrDefault()?.NoteId,
                    audioContextSourceVersionId = audio?.FirstOrDefault()?.SourceVersionId,
                    visionMaterialManifestHash = vision ? AiVisionMaterialService.MaterialBindingHash(
                        row.InputHash, imageRows) : null }, Json);
            }
            return await FinishAsync(row);
        }
        finally
        {
            await StopDispatchClaimAsync(dispatchClaimStop, dispatchClaimHeartbeat);
            if (dispatchLease is not null)
                await dispatchScheduler!.ReleaseAsync(dispatchLease);
            if (gateEntered) gate.Exit(vision);
        }
    }

    private async Task<bool> CompleteVisionPreparationAsync(AiRequestLogEntity row, string? ownerToken,
        bool scheduledProvider, int timeoutSeconds, CancellationToken ct)
    {
        if (ownerToken is null || row.UserId is not { } owner) return false;
        async Task<bool> TransitionAsync()
        {
            var now = Now;
            var current = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (current is null || current.UserId != owner || current.Status != "preparing" ||
                !AiCallRecovery.IsPreparationOwner(current, ownerToken) ||
                !AiCallRecovery.ProviderAttemptDefinitelyFalse(current) ||
                current.ExecutionExpiresAt is not { } preparationExpiry || preparationExpiry <= now) return false;
            var expectedMetadata = current.MetadataJson;
            var metadata = AiCallRecovery.ClearPreparationLeaseMetadata(expectedMetadata);
            var executionExpiresAt = scheduledProvider
                ? (DateTimeOffset?)null
                : now.AddSeconds(timeoutSeconds + 60);
            int updated;
            if (db.Database.IsRelational())
            {
                var nextStatus = scheduledProvider ? "queued" : "running";
                updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE ai_request_logs
                    SET status = {nextStatus}, execution_expires_at = {executionExpiresAt}, metadata_json = CAST({metadata} AS jsonb)
                    WHERE id = {current.Id}
                      AND user_id = {owner}
                      AND status = 'preparing'
                      AND initiated_at IS NULL
                      AND provider_connection_id IS NOT DISTINCT FROM {current.ProviderConnectionId}
                      AND metadata_json = CAST({expectedMetadata} AS jsonb)
                      AND execution_expires_at = {preparationExpiry}
                      AND execution_expires_at > clock_timestamp()
                    """, ct);
            }
            else
            {
                var tracked = db.AiRequestLogs.Local.SingleOrDefault(x => x.Id == current.Id);
                if (tracked is not null)
                {
                    await db.Entry(tracked).ReloadAsync(ct);
                    if (db.Entry(tracked).State == EntityState.Detached) return false;
                }
                tracked = db.AiRequestLogs.Local.SingleOrDefault(x => x.Id == current.Id);
                if (tracked is not null && (tracked.UserId != owner || tracked.Status != "preparing" ||
                    tracked.InitiatedAt is not null || tracked.ProviderConnectionId != current.ProviderConnectionId ||
                    tracked.MetadataJson != expectedMetadata || tracked.ExecutionExpiresAt is not { } currentExpiry ||
                    currentExpiry <= now)) return false;
                var target = tracked ?? current;
                target.Status = scheduledProvider ? "queued" : "running";
                target.ExecutionExpiresAt = executionExpiresAt; target.MetadataJson = metadata;
                if (tracked is null) db.AiRequestLogs.Update(target);
                await db.SaveChangesAsync(ct); updated = 1;
            }
            if (updated != 1) return false;
            row.Status = scheduledProvider ? "queued" : "running";
            row.ExecutionExpiresAt = executionExpiresAt; row.MetadataJson = metadata;
            return true;
        }
        return scheduledProvider && row.ProviderConnectionId is { } connectionId
            ? await AiCallRecovery.WithDispatchLockAsync(db, connectionId, TransitionAsync, ct)
            : await AiCallRecovery.WithRequestLockAsync(row.Id, TransitionAsync, ct);
    }

    private async Task<bool> FinalizePreparationFailureAsync(AiRequestLogEntity row, string? ownerToken,
        string status, string errorCode, string errorMessage, CancellationToken ct)
    {
        if (ownerToken is null || row.UserId is not { } owner) return false;
        async Task<bool> TransitionAsync()
        {
            var now = Now;
            var current = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (current is null || current.UserId != owner || current.Status != "preparing" ||
                !AiCallRecovery.IsPreparationOwner(current, ownerToken) ||
                !AiCallRecovery.PreparationDefinitelyNotAttempted(current) ||
                current.ExecutionExpiresAt is not { } preparationExpiry || preparationExpiry <= now) return false;
            var expectedMetadata = current.MetadataJson;
            var metadata = AiCallRecovery.SetProviderAttemptedMetadata(
                AiCallRecovery.ClearPreparationLeaseMetadata(AiCallRecovery.ClearDispatchClaimMetadata(expectedMetadata)), false);
            int updated;
            if (db.Database.IsRelational())
            {
                updated = await db.AiRequestLogs.Where(x => x.Id == current.Id && x.UserId == owner &&
                        x.Status == "preparing" && x.InitiatedAt == null &&
                        x.ProviderConnectionId == current.ProviderConnectionId &&
                        x.MetadataJson == expectedMetadata &&
                        x.ExecutionExpiresAt == preparationExpiry && x.ExecutionExpiresAt > now)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(x => x.Status, status)
                        .SetProperty(x => x.ErrorCode, errorCode)
                        .SetProperty(x => x.ErrorMessage, errorMessage)
                        .SetProperty(x => x.FinishedAt, Now)
                        .SetProperty(x => x.ExecutionExpiresAt, (DateTimeOffset?)null)
                        .SetProperty(x => x.MetadataJson, metadata), ct);
            }
            else
            {
                var tracked = db.AiRequestLogs.Local.SingleOrDefault(x => x.Id == current.Id);
                if (tracked is not null)
                {
                    await db.Entry(tracked).ReloadAsync(ct);
                    if (db.Entry(tracked).State == EntityState.Detached) return false;
                }
                tracked = db.AiRequestLogs.Local.SingleOrDefault(x => x.Id == current.Id);
                if (tracked is not null && (tracked.UserId != owner || tracked.Status != "preparing" ||
                    tracked.InitiatedAt is not null || tracked.ProviderConnectionId != current.ProviderConnectionId ||
                    tracked.MetadataJson != expectedMetadata || tracked.ExecutionExpiresAt != preparationExpiry ||
                    tracked.ExecutionExpiresAt is not { } trackedExpiry || trackedExpiry <= now)) return false;
                var target = tracked ?? current;
                target.Status = status; target.ErrorCode = errorCode; target.ErrorMessage = errorMessage;
                target.FinishedAt = Now; target.ExecutionExpiresAt = null; target.MetadataJson = metadata;
                if (tracked is null) db.AiRequestLogs.Update(target);
                await db.SaveChangesAsync(ct); updated = 1;
            }
            if (updated != 1) return false;
            row.Status = status; row.ErrorCode = errorCode; row.ErrorMessage = errorMessage;
            row.FinishedAt = Now; row.ExecutionExpiresAt = null; row.MetadataJson = metadata;
            return true;
        }
        return dispatchScheduler is not null && row.ProviderConnectionId is { } connectionId
            ? await AiCallRecovery.WithDispatchLockAsync(db, connectionId, TransitionAsync, ct)
            : await TransitionAsync();
    }

    private async Task MaintainDispatchClaimAsync(Guid logId, Guid connectionId, string ownerToken,
        CancellationTokenSource claimStop)
    {
        try
        {
            var options = isolatedOptions ??
                (DbContextOptions<PimDbContext>)db.GetService<IDbContextOptions>();
            await using var heartbeatDb = new PimDbContext(options);
            while (true)
            {
                await Task.Delay(AiCallRecovery.DispatchClaimHeartbeatInterval, claimStop.Token);
                if (await AiCallRecovery.RenewDispatchClaimAsync(heartbeatDb, logId, connectionId, ownerToken, Now,
                        claimStop.Token) is null)
                {
                    claimStop.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (claimStop.IsCancellationRequested)
        {
        }
        catch
        {
            claimStop.Cancel();
        }
    }

    private async Task EnsureSdkRuntimeEnabledAsync(CancellationToken ct)
    {
        if (!await db.AiModelRuntime.AsNoTracking().AnyAsync(x => x.Enabled, ct))
            throw new AiModelRuntimeDisabledException();
    }

    private static async Task StopDispatchClaimAsync(CancellationTokenSource? claimStop, Task? heartbeat)
    {
        if (claimStop is null) return;
        claimStop.Cancel();
        if (heartbeat is not null)
        {
            try { await heartbeat; }
            catch (OperationCanceledException) when (claimStop.IsCancellationRequested) { }
        }
        claimStop.Dispose();
    }

    private async Task<AiTextCallResultDto> FinishAsync(AiRequestLogEntity row)
    {
        row.FinishedAt = Now; row.DurationMs = (long)(row.FinishedAt.Value - row.StartedAt).TotalMilliseconds;
        row.OutputChars = row.ResponseText?.Length ?? 0; row.OutputHash = Hash(row.ResponseText ?? row.ResponseRawJson);
        // Persist cancellation/error outcomes even after the browser request was aborted.
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await db.SaveChangesAsync(budget.Token); }
        catch (Exception error) when (error is DbUpdateException or OperationCanceledException)
        { throw new DomainException(50301, "请求已受理但结果记录未能确认保存；请先核对记录，不要自动重复调用"); }
        if (usageLimits is not null) await usageLimits.EvaluateReceiptAsync(row);
        return Result(row, false);
    }

    private async Task<bool> CaptureRequestBeforeSendAsync(AiRequestLogEntity row,
        AiTextWireCapture wire, string key, CancellationToken ct)
    {
        var capturedRequest = wire.RequestBody;
        if (string.IsNullOrWhiteSpace(capturedRequest)) return false;

        var requestPayload = SafeJson(capturedRequest, key, out var payloadRedacted);
        var requestMessages = "[]";
        var messagesRedacted = false;
        try
        {
            using var requestDocument = JsonDocument.Parse(capturedRequest);
            if (requestDocument.RootElement.ValueKind == JsonValueKind.Object &&
                requestDocument.RootElement.TryGetProperty("messages", out var messages))
                requestMessages = SafeJson(messages.GetRawText(), key, out messagesRedacted);
        }
        catch (JsonException)
        {
            // The full audited request remains available when a provider adapter emits non-JSON.
        }

        var redacted = row.ContentRedacted == true || payloadRedacted || messagesRedacted;
        if (wire.ProviderRequestBodyBytes is null ||
            string.IsNullOrWhiteSpace(wire.ProviderRequestBodySha256))
            throw new InvalidDataException("实际 SDK 请求体未通过图片/音频来源清单核验");
        var metadata = SetRequestBodyCapturedMetadata(row.MetadataJson, true, wire);
        if (db.Database.IsRelational())
        {
            var query = db.AiRequestLogs.Where(x => x.Id == row.Id &&
                (x.Status == "running" || x.Status == "cancelling"));
            if (row.UserId is { } owner) query = query.Where(x => x.UserId == owner);
            var updated = await query.ExecuteUpdateAsync(update => update
                .SetProperty(x => x.RequestPayloadJson, requestPayload)
                .SetProperty(x => x.RequestMessagesJson, requestMessages)
                .SetProperty(x => x.ContentRedacted, redacted)
                .SetProperty(x => x.MetadataJson, metadata), ct);
            if (updated != 1) throw new AiProviderSendRejectedException();
        }
        else
        {
            var current = db.AiRequestLogs.Local.FirstOrDefault(x => x.Id == row.Id)
                ?? await db.AiRequestLogs.SingleOrDefaultAsync(x => x.Id == row.Id, ct);
            if (current is null || current.Status is not ("running" or "cancelling") ||
                row.UserId is { } owner && current.UserId != owner)
                throw new AiProviderSendRejectedException();
            current.RequestPayloadJson = requestPayload;
            current.RequestMessagesJson = requestMessages;
            current.ContentRedacted = redacted;
            current.MetadataJson = metadata;
            await db.SaveChangesAsync(ct);
        }

        row.RequestPayloadJson = requestPayload;
        row.RequestMessagesJson = requestMessages;
        row.ContentRedacted = redacted;
        row.MetadataJson = metadata;
        return true;
    }

    private static string SetRequestBodyCapturedMetadata(string? metadata, bool captured,
        AiTextWireCapture wire)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(string.IsNullOrWhiteSpace(metadata) ? "{}" : metadata)
                as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            root = new JsonObject();
        }
        root["requestBodyCaptured"] = captured;
        root["providerRequestBodyBytes"] = wire.ProviderRequestBodyBytes;
        root["providerRequestBodySha256"] = wire.ProviderRequestBodySha256;
        root["providerRequestImageManifestSha256"] = wire.ImageMaterialManifestSha256;
        return root.ToJsonString(Json);
    }

    private static void MarkProviderNotAttempted(AiRequestLogEntity row)
    {
        var metadata = JsonNode.Parse(row.MetadataJson ?? "{}")?.AsObject() ?? new JsonObject();
        metadata["requestBodyCaptured"] = false;
        metadata["providerAttempted"] = false;
        row.MetadataJson = metadata.ToJsonString(Json);
    }

    private static string SetVisionMaterialBindingMetadata(string metadata, string bindingHash)
    {
        var root = JsonNode.Parse(string.IsNullOrWhiteSpace(metadata) ? "{}" : metadata) as JsonObject ?? new JsonObject();
        root["visionMaterialManifestHash"] = bindingHash;
        return root.ToJsonString(Json);
    }

    private static void VerifyVisionMaterialBinding(AiRequestLogEntity row, IReadOnlyList<AiCallImageEntity> imageRows)
    {
        if (string.IsNullOrWhiteSpace(row.InputHash))
            throw new InvalidDataException("vision input hash is missing");
        try
        {
            using var document = JsonDocument.Parse(row.MetadataJson ?? "{}");
            if (!document.RootElement.TryGetProperty("visionMaterialManifestHash", out var binding) ||
                binding.ValueKind != JsonValueKind.String ||
                !string.Equals(binding.GetString(),
                    AiVisionMaterialService.MaterialBindingHash(row.InputHash, imageRows),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("vision material manifest is not bound to the input hash");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("vision request metadata is invalid");
        }
    }

    private async Task CleanupVisionAfterPreparationFailureAsync(Guid owner, Guid logId)
    {
        if (visionMaterials is null) return;
        try
        {
            await visionMaterials.CleanupUnsentForOwnerAsync(owner, logId, CancellationToken.None);
        }
        catch
        {
            // Persisted references remain available for a later bounded cleanup pass.
        }
    }

    private Task<AiRequestLogEntity?> FindAsync(Guid user, Guid request, CancellationToken ct) =>
        db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == user && x.ClientRequestId == request, ct);

    private static string Fingerprint(AiTextCallRequest request, IReadOnlyList<AiVisionInput>? images,
        IReadOnlyList<AiAudioContextInput>? audio, AiVisionDestinationConsent? consent, OwnerCallScope? scope,
        AiPurpose? purpose)
    {
        var vision = images is not null;
        var audioMode = audio is not null;
        if (scope is null)
        {
            // Existing HTTP text/vision/audio request IDs keep their original fingerprint shape.
            if (purpose is null)
            {
                if (vision && audioMode)
                    return Hash(JsonSerializer.Serialize(new
                    {
                        kind = "multimodal",
                        request.ModelId,
                        request.SystemPrompt,
                        request.Prompt,
                        consent,
                        images = images!.Select(x => new
                        {
                            x.Name,
                            x.ContentType,
                            x.Sha256,
                            size = x.Bytes.Length
                        }),
                        audio = AudioFingerprint(audio!)
                    }, Json));
                return Hash(audioMode ? JsonSerializer.Serialize(new { kind = "audio", request.ModelId, request.SystemPrompt,
                    request.Prompt, consent, audio = AudioFingerprint(audio!) }, Json)
                    : vision ? JsonSerializer.Serialize(new { kind = "vision", request.ModelId, request.SystemPrompt, request.Prompt,
                        consent, images = images!.Select(x => new { x.Name, x.ContentType, x.Sha256, size = x.Bytes.Length }) }, Json)
                    : JsonSerializer.Serialize(new { request.ModelId, request.SystemPrompt, request.Prompt }, Json));
            }
            return Hash(JsonSerializer.Serialize(new { kind = "purpose", purpose, request.ModelId,
                request.SystemPrompt, request.Prompt }, Json));
        }
        if (vision && audioMode)
            return Hash(JsonSerializer.Serialize(new
            {
                kind = "multimodal",
                sourceObjectType = scope.SourceObjectType,
                sourceObjectId = scope.SourceObjectId,
                purpose = scope.Purpose,
                request.ModelId,
                request.SystemPrompt,
                request.Prompt,
                consent,
                images = images!.Select(x => new
                {
                    x.Name,
                    x.ContentType,
                    x.Sha256,
                    size = x.Bytes.Length
                }),
                audio = AudioFingerprint(audio!)
            }, Json));
        return Hash(audioMode ? JsonSerializer.Serialize(new { kind = "audio", sourceObjectType = scope.SourceObjectType,
            sourceObjectId = scope.SourceObjectId, purpose = scope.Purpose, request.ModelId, request.SystemPrompt,
            request.Prompt, consent, audio = AudioFingerprint(audio!) }, Json)
            : vision ? JsonSerializer.Serialize(new { kind = "vision", sourceObjectType = scope.SourceObjectType,
            sourceObjectId = scope.SourceObjectId, purpose = scope.Purpose, request.ModelId, request.SystemPrompt, request.Prompt,
            consent, images = images!.Select(x => new { x.Name, x.ContentType, x.Sha256, size = x.Bytes.Length }) }, Json)
            : JsonSerializer.Serialize(new { kind = "text", sourceObjectType = scope.SourceObjectType,
                sourceObjectId = scope.SourceObjectId, purpose = scope.Purpose, request.ModelId, request.SystemPrompt,
                request.Prompt, consent }, Json));
    }

    internal static object[] AudioFingerprint(IReadOnlyList<AiAudioContextInput> audio) =>
        audio.Select(AudioFingerprintItem).ToArray();

    private static object AudioFingerprintItem(AiAudioContextInput item) =>
        item.SourceSpans is { Count: > 0 }
            ? new
            {
                item.Name,
                item.ContentType,
                item.SourceSha256,
                item.Sha256,
                size = item.SizeBytes,
                item.OwnerId,
                item.NoteId,
                item.SourceVersionId,
                item.RecordingId,
                item.RecordingSegment,
                item.ChunkIndex,
                item.FileIndex,
                item.SourceOffsetSamples,
                item.Samples,
                item.SourcePath,
                item.RecordingOffsetSamples,
                item.TimelineOffsetSamples,
                item.SourceSpans
            }
            : new
            {
                item.Name,
                item.ContentType,
                item.SourceSha256,
                item.Sha256,
                size = item.SizeBytes,
                item.OwnerId,
                item.NoteId,
                item.SourceVersionId,
                item.RecordingId,
                item.RecordingSegment,
                item.ChunkIndex,
                item.FileIndex,
                item.SourceOffsetSamples,
                item.Samples,
                item.SourcePath
            };

    private static void ValidateAudioContext(Guid owner, IReadOnlyList<AiAudioContextInput> audio,
        AiModelInputCapabilityDto? inputCapabilities = null)
    {
        if (audio.Count == 0 || audio.Count > 5_000)
            throw new DomainException(40001, "原始录音上下文片段数量无效");
        if (audio[0].NoteId == Guid.Empty || audio[0].SourceVersionId == Guid.Empty ||
            audio.Any(x => x.OwnerId != owner || x.NoteId != audio[0].NoteId ||
                x.SourceVersionId != audio[0].SourceVersionId))
            throw new DomainException(40001, "原始录音上下文没有绑定同一账号、笔记和固定材料版本；未发送模型");
        var totalByteCeiling = inputCapabilities is { Status: "documented" }
            ? Math.Min(inputCapabilities.ApplicationRequestBodyCeilingBytes,
                AiTextResponseLimitHandler.PimRequestBodyResourceLimitBytes)
            : MaxAudioContextBytes;
        long total = 0;
        foreach (var item in audio)
        {
            if (string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 200 ||
                item.Name.Any(char.IsControl) || item.Name.Contains('/') || item.Name.Contains('\\') ||
                item.ContentType != "audio/wav" || item.SizeBytes <= 0 ||
                item.Bytes.Length != item.SizeBytes || item.Samples <= 0 ||
                item.OwnerId == Guid.Empty || item.NoteId == Guid.Empty ||
                item.SourceVersionId == Guid.Empty ||
                item.RecordingId == Guid.Empty || item.RecordingSegment <= 0 ||
                item.ChunkIndex <= 0 || item.FileIndex < 0 || item.SourceOffsetSamples < 0 ||
                item.RecordingOffsetSamples < 0 || item.TimelineOffsetSamples < 0 ||
                string.IsNullOrWhiteSpace(item.SourcePath) ||
                !IsDigest(item.SourceSha256) ||
                !IsDigest(item.Sha256) ||
                !string.Equals(item.Sha256, Digest(item.Bytes), StringComparison.Ordinal))
                throw new DomainException(40001, "原始录音上下文身份或摘要无效；未发送模型");
            if (item.SourceSpans is { } sourceSpans && !ValidSourceSpans(item, sourceSpans))
                throw new DomainException(40001, "原始录音上下文的跨文件样本来源无效；未发送模型");
            total = checked(total + item.SizeBytes);
            if (total > totalByteCeiling)
                throw new DomainException(41301,
                    inputCapabilities is { Status: "documented" }
                        ? "原始录音上下文超过所选 profile 的 PIM 请求资源 ceiling；未发送模型"
                        : "原始录音上下文超过单次调用字节上限；未发送模型");
        }
    }

    private static bool ValidSourceSpans(AiAudioContextInput audio,
        IReadOnlyList<Pim.Core.Notes.NoteAsrSourceSpanDto> sourceSpans)
    {
        if (sourceSpans.Count == 0) return false;
        long coveredUntil = 0;
        foreach (var span in sourceSpans)
        {
            if (span.SourceFileIndex < 0 || span.RecordingSegment <= 0 || span.ChunkIndex <= 0 ||
                span.SourceOffsetSamples < 0 || span.StepOffsetSamples != coveredUntil ||
                span.Samples <= 0 || span.Samples > audio.Samples - coveredUntil ||
                !IsDigest(span.SourceSha256) || span.SourceFormat is not ("wav" or "opus"))
                return false;
            coveredUntil = checked(coveredUntil + span.Samples);
        }
        var first = sourceSpans[0];
        return coveredUntil == audio.Samples &&
            first.SourceFileIndex == audio.FileIndex && first.SourcePath == audio.SourcePath &&
            first.SourceSha256 == audio.SourceSha256 &&
            first.SourceOffsetSamples == audio.SourceOffsetSamples &&
            first.RecordingOffsetSamples == audio.RecordingOffsetSamples &&
            first.TimelineOffsetSamples == audio.TimelineOffsetSamples;
    }

    private async Task RequireActiveOwnerAsync(Guid owner, CancellationToken ct)
    {
        if (owner == Guid.Empty || !await db.Users.AsNoTracking().AnyAsync(x => x.Id == owner && x.IsActive, ct))
            throw new DomainException(40301, "发起账号已停用，派生任务未发送");
    }

    private static OwnerCallScope RequireOwnerCallScope(string sourceObjectType, string sourceObjectId, string purpose)
    {
        if (string.IsNullOrWhiteSpace(sourceObjectType) || sourceObjectType.Length > 128 || sourceObjectType.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(sourceObjectId) || sourceObjectId.Length > 256 || sourceObjectId.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(purpose) || purpose.Length > 128 || purpose.Any(char.IsControl))
            throw new DomainException(40001, "派生调用来源或用途无效");
        return new(sourceObjectType, sourceObjectId, purpose);
    }

    private static AiTextCallResultDto Replay(AiRequestLogEntity row, string fingerprint)
    {
        if (row.InputHash != fingerprint) throw new DomainException(40901, "同一请求标识已绑定另一份输入，原记录保留");
        return Result(row, true);
    }

    private static string Digest(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool IsDigest(string value) =>
        value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

}
