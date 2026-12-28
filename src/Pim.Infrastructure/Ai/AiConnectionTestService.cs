using System.ClientModel;
using System.ClientModel.Primitives;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Ai.Asr;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Secrets;
using Pim.Infrastructure.Storage;
using static Pim.Infrastructure.Ai.AiCallAudit;

namespace Pim.Infrastructure.Ai;

public interface IAiConnectionTestService
{
    Task<AiConnectionTestResultDto> TestAsync(Guid modelId, AiConnectionTestRequest request,
        CancellationToken ct);
    Task<AiConnectionTestResultDto?> GetLatestAsync(Guid modelId, Guid revision,
        AiModelCapability capability, CancellationToken ct, Guid? clientRequestId = null,
        AiConnectionTestExecutionMode? executionMode = null);
    Task<IReadOnlyList<AiConnectionTestSummaryDto>> ListLatestAsync(CancellationToken ct);
}

/// <summary>
/// One minimal, real provider request against an already-saved model revision. A 2xx response is
/// only accepted after the provider protocol parser returns a readable result; local mocks or a
/// saved key echo never count as a successful provider connection.
/// </summary>
public sealed class AiConnectionTestService(
    PimDbContext db,
    ISecretProtector secrets,
    IAiProfileChatClientFactory clients,
    ICurrentUserService currentUser,
    AiAsrPresetRegistry presets,
    AiTextCallGate gate,
    AiUsageLimitService? usageLimits = null,
    AiProviderDispatchScheduler? dispatchScheduler = null,
    IMimoBatchClientFactory? batchClients = null,
    ManagedBinaryStore? responseContentStore = null,
    NoteMaterialUploadStore? noteMaterials = null,
    AiAsrMaterialService? callAudioMaterials = null) : IAiConnectionTestService
{
    private const int ChatTestOutputTokens = 16;
    private const int AsrTestOutputTokens = 128;
    private const int AudioUnderstandingTestOutputTokens = 32;
    private const int PreviewChars = 240;
    private const string PurposeKey = "ai.connection-test";
    private const string AudioUnderstandingQuestion =
        "Which two objects are mentioned, and where is the kite relative to the cup? Reply briefly.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private IMimoBatchClientFactory? BatchClients { get; } = batchClients;
    private NoteMaterialUploadStore AudioMaterials { get; } = noteMaterials ??
        new NoteMaterialUploadStore(Options.Create(new NoteMaterialUploadOptions()));
    private AiAsrMaterialService? CallAudioMaterials { get; } = callAudioMaterials;

    public async Task<AiConnectionTestResultDto> TestAsync(Guid modelId, AiConnectionTestRequest request,
        CancellationToken ct)
    {
        var owner = currentUser.UserId ?? throw new DomainException(1002, "请先登录");
        if (request.ClientRequestId == Guid.Empty)
            throw Invalid("测试请求标识无效");
        if (!Enum.IsDefined(request.Capability))
            throw Invalid("测试能力无效");

        var profile = await db.AiModelProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == modelId, ct)
            ?? throw new DomainException(40401, "模型配置不存在");
        if (profile.Revision != request.ExpectedRevision)
            throw new DomainException(40901, "模型配置已被修改，测试请求未发送；请刷新核对后再测试");

        var probe = ProbeName(request.Capability, request.ExecutionMode);
        var fingerprint = Hash(JsonSerializer.Serialize(new
        {
            kind = PurposeKey,
            modelId = profile.Id,
            revision = profile.Revision,
            capability = request.Capability,
            executionMode = request.ExecutionMode
        }, Json));
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var existing = await FindAsync(owner, request.ClientRequestId, ct);
        if (existing is not null) return Replay(existing, fingerprint);

        var runtimeEnabled = await db.AiModelRuntime.AsNoTracking().AnyAsync(x => x.Enabled, ct);
        var (configurationError, capabilityMismatch) = Preflight(profile, runtimeEnabled, request.Capability,
            request.ExecutionMode);
        var started = DateTimeOffset.UtcNow;
        var row = new AiRequestLogEntity
        {
            UserId = owner,
            ClientRequestId = request.ClientRequestId,
            InputHash = fingerprint,
            Module = "system",
            Purpose = PurposeKey,
            SourceObjectType = "ai-model",
            SourceObjectId = profile.Id.ToString(),
            Provider = profile.AsrPresetId is { Length: > 0 } preset ? preset : "openai-compatible",
            Model = profile.Model,
            ModelProfileId = profile.Id,
            ModelProfileName = profile.Name,
            ProviderConnectionId = profile.ProviderConnectionId,
            ModelRevision = profile.Revision,
            ModelEndpoint = profile.BaseUrl,
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = configurationError is null
                ? request.ExecutionMode == AiConnectionTestExecutionMode.Batch ? "preparing" : "running"
                : "blocked",
            AttemptNumber = 1,
            MaxAttempts = 1,
            StartedAt = started,
            FinishedAt = configurationError is null ? null : started,
            ExecutionExpiresAt = request.ExecutionMode == AiConnectionTestExecutionMode.Batch
                ? started.AddHours(24) : started.AddSeconds(profile.TimeoutSeconds + 60),
            RequestMessagesJson = RequestSnapshot(request.Capability, request.ExecutionMode),
            RequestPayloadJson = JsonSerializer.Serialize(new
            {
                probe,
                capability = request.Capability.ToString(),
                model = profile.Model,
                maxOutputTokens = request.Capability == AiModelCapability.Transcription
                    ? AsrTestOutputTokens : ChatTestOutputTokens,
                timeoutSeconds = profile.TimeoutSeconds,
                executionMode = request.ExecutionMode.ToString()
            }, Json),
            ErrorCode = configurationError is null ? null
                : capabilityMismatch ? "capability_mismatch" : "configuration_unavailable",
            ErrorMessage = configurationError,
            MetadataJson = JsonSerializer.Serialize(new
            {
                probe,
                capability = request.Capability.ToString(),
                executionMode = request.ExecutionMode.ToString(),
                providerAttempted = false,
                method = "saved-model-connection-test"
            }, Json)
        };

        db.AiRequestLogs.Add(row);
        try
        {
            // Durable idempotency placeholder wins before any credential is decrypted or network starts.
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.Entry(row).State = EntityState.Detached;
            var winner = await FindAsync(owner, request.ClientRequestId, ct);
            if (winner is null) throw;
            return Replay(winner, fingerprint);
        }

        if (configurationError is not null)
            return await FinishAsync(row, profile, probe, request.Capability,
                    capabilityMismatch ? AiConnectionTestStatus.CapabilityMismatch : AiConnectionTestStatus.Blocked,
                null, row.ErrorCode, configurationError, providerAttempted: false, executionMode: request.ExecutionMode);

        string key;
        try
        {
            key = secrets.Unprotect(profile.ApiKeySecret);
            if (string.IsNullOrEmpty(key))
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Blocked, null, "configuration_unavailable",
                    "模型凭据不可用，请重新保存后再测试", providerAttempted: false,
                    executionMode: request.ExecutionMode);
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return await FinishAsync(row, profile, probe, request.Capability,
                AiConnectionTestStatus.Blocked, null, "configuration_unavailable",
                "模型凭据无法读取，请重新保存后再测试", providerAttempted: false,
                executionMode: request.ExecutionMode);
        }

        if (request.ExecutionMode == AiConnectionTestExecutionMode.Batch)
            return await TestBatchAsync(row, profile, request.Capability, probe, key, ct);

        var isVision = request.Capability == AiModelCapability.Vision;
        var isAsr = request.Capability == AiModelCapability.Transcription;
        var isAudioUnderstanding = request.Capability == AiModelCapability.AudioUnderstanding;
        AiProviderDispatchLease? dispatchLease = null;
        var gateEntered = false;
        if (profile.ProviderConnectionId is { } connectionId && dispatchScheduler is not null)
        {
            try
            {
                dispatchLease = await dispatchScheduler.AcquireAsync(connectionId, row.Id,
                    request.ClientRequestId.ToString("N"), "connection-test",
                    AiProviderDispatchKinds.Standard, TimeSpan.FromSeconds(profile.TimeoutSeconds + 60),
                    ct, cancelQueuedOnCancellation: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Cancelled, null, "cancelled_before_send",
                    "测试在等待服务连接额度时已取消；未发送服务商请求。", providerAttempted: false);
            }
            catch (DomainException)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Blocked, null, "provider_dispatch_unavailable",
                    "无法取得服务连接额度，本次未发送服务商请求；请核对连接设置后再测试。",
                    providerAttempted: false);
            }
        }
        else if (gate.TryEnter(vision: isVision, asr: isAsr))
        {
            gateEntered = true;
        }
        else
        {
            return await FinishAsync(row, profile, probe, request.Capability,
                AiConnectionTestStatus.Blocked, null, "busy",
                "当前并发已达上限，本次测试未发送服务商；请稍后明确重试", providerAttempted: false);
        }

        var providerAttempted = false;
        try
        {
            using var callerScope = AiProviderCircuitBreaker.EnterCallerScope(ct);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(profile.TimeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct);
            using var wire = new AiTextWireCapture()
            {
                BeforeFirstSend = async () =>
                {
                    var current = await db.AiModelProfiles.AsNoTracking()
                        .Where(x => x.Id == modelId)
                        .Select(x => new { x.Revision, x.ProviderConnectionId, x.Enabled })
                        .SingleOrDefaultAsync(linked.Token);
                    var runtimeEnabled = await db.AiModelRuntime.AsNoTracking()
                        .AnyAsync(x => x.Enabled, linked.Token);
                    if (current is null || current.Revision != profile.Revision ||
                        current.ProviderConnectionId != profile.ProviderConnectionId || !current.Enabled || !runtimeEnabled)
                        throw new AiProviderSendRejectedException();
                    await AiPricingService.MarkSentAsync(db, row, DateTimeOffset.UtcNow, linked.Token);
                }
            };
            AiResponseContentAudit.Configure(wire, responseContentStore, owner, row.Id, key);
            try
            {
                if (isAsr)
                {
                    var asrPreset = presets.Resolve(profile.AsrPresetId);
                    asrPreset.ValidateModel(profile.Model);
                    var endpoint = asrPreset.NormalizeEndpoint(profile.BaseUrl);
                    var audio = await PrepareAsrProbeAudioAsync(asrPreset.Descriptor, linked.Token);
                    var storedAudio = await StoreProbeAudioAsync(owner, row.Id, audio, linked.Token);
                    wire.SetAudio([AudioContextInput(owner, row.Id, audio.Source,
                        storedAudio.Provider, audio.Provider)]);
                    row.RequestMessagesJson = ProbeAudioSnapshot(storedAudio.Source,
                        storedAudio.Provider, audio.Provider);
                    var connection = new AiModelConnection(endpoint, profile.Model, key,
                        profile.TimeoutSeconds, AsrTestOutputTokens);
                    wire.SetAsrAudit(body =>
                    {
                        var audited = asrPreset.AuditRequest(body, connection, audio.Provider,
                            storedAudio.Provider.Id, "auto");
                        var safe = SafeJson(audited, key, out var redacted);
                        row.ContentRedacted = row.ContentRedacted == true || redacted;
                        return safe;
                    });
                    var result = await asrPreset.TranscribeAsync(connection, audio.Provider, "auto", linked.Token);
                    providerAttempted |= wire.ProviderAttempted;
                    row.FinishReason = result.FinishReason;
                    var completed = HasSuccessfulFinishReason(result.FinishReason);
                    var accepted = completed && TranscriptMatches(result.Text);
                    row.ResponseText = Safe(result.Text, key, out var asrRedacted);
                    row.ResponseRawJson = SafeJson(ValidJson(result.RawJson), key, out var asrRawRedacted);
                    row.ContentRedacted = row.ContentRedacted == true || asrRedacted || asrRawRedacted;
                    row.PromptTokens = Count(result.InputTokens);
                    row.CompletionTokens = Count(result.OutputTokens);
                    row.TotalTokens = Count(result.TotalTokens);
                    return accepted
                        ? await FinishAsync(row, profile, probe, request.Capability,
                            AiConnectionTestStatus.Succeeded,
                            Preview(row.ResponseText), null,
                            "语音转写测试成功：服务商返回了与内置语音样例匹配的可读转写。",
                            providerAttempted, key)
                        : await FinishAsync(row, profile, probe, request.Capability,
                            AiConnectionTestStatus.Failed, Preview(row.ResponseText),
                            completed ? "asr_probe_mismatch" : "incomplete_response",
                            completed
                                ? "服务商已响应，但转写未包含内置语音样例的可核对文字；本次不计为通过，请核对ASR预设、模型、语言与账号权限。"
                                : "服务商回复未以正常结束原因完成；本次不计为通过，请核对服务商响应后再测试。",
                            providerAttempted, key);
                }

                if (isVision)
                    wire.SetImages([new AiVisionAuditImage(row.Id,
                        "data:image/png;base64," + Convert.ToBase64String(ConnectionTestMedia.Png))]);
                if (isAudioUnderstanding)
                {
                    var source = ConnectionTestMedia.AudioUnderstandingInput(row.Id, owner);
                    var audio = new ProbeAudio(
                        new AiAsrInput("j08-audio-understanding-sample.ogg", "ogg",
                            source.Bytes, source.Sha256),
                        new AiAsrInput("j08-audio-understanding-sample.ogg", "ogg",
                            source.Bytes, source.Sha256));
                    var storedAudio = await StoreProbeAudioAsync(owner, row.Id, audio, linked.Token);
                    wire.SetAudio([AudioContextInput(owner, row.Id, audio.Source,
                        storedAudio.Provider, audio.Provider)]);
                    row.RequestMessagesJson = ProbeAudioSnapshot(storedAudio.Source,
                        storedAudio.Provider, audio.Provider);
                }
                using var client = clients.Create(new AiModelConnection(profile.BaseUrl, profile.Model, key,
                    profile.TimeoutSeconds, isAudioUnderstanding
                        ? AudioUnderstandingTestOutputTokens : ChatTestOutputTokens));
                var message = isVision
                    ? new ChatMessage(ChatRole.User,
                    [
                        new TextContent("Describe the dominant color and shape of this image in a short phrase."),
                        new DataContent(ConnectionTestMedia.Png, "image/png")
                    ])
                    : isAudioUnderstanding
                        ? new ChatMessage(ChatRole.User,
                        [
                            new TextContent(AudioUnderstandingQuestion),
                            new DataContent(ConnectionTestMedia.AudioUnderstanding, "audio/ogg")
                        ])
                        : new ChatMessage(ChatRole.User, "Reply with only OK.");
                string? responseText;
                string raw;
                string? finishReason;
                int? inputTokens;
                int? outputTokens;
                int? totalTokens;
                if (isAudioUnderstanding)
                {
                    if (client.RawClient is null) throw new InvalidOperationException("SDK原始聊天客户端不可用");
                    var payload = JsonSerializer.Serialize(new
                    {
                        model = profile.Model,
                        max_completion_tokens = AudioUnderstandingTestOutputTokens,
                        messages = new[]
                        {
                            new
                            {
                                role = "user",
                                content = new object[]
                                {
                                    new { type = "text", text = AudioUnderstandingQuestion },
                                    new
                                    {
                                        type = "input_audio",
                                        input_audio = new
                                        {
                                            data = MimoAudioFormats.DataUrl("ogg", ConnectionTestMedia.AudioUnderstanding),
                                            format = "ogg"
                                        }
                                    }
                                }
                            }
                        },
                        stream = false
                    });
                    using var content = BinaryContent.Create(BinaryData.FromString(payload));
                    var response = await client.RawClient.CompleteChatAsync(content,
                        new RequestOptions { CancellationToken = linked.Token });
                    raw = response.GetRawResponse().Content.ToString();
                    (responseText, finishReason, inputTokens, outputTokens, totalTokens) =
                        ReadRawChatCompletion(raw);
                }
                else
                {
                    providerAttempted = true;
                    var response = await client.Client.GetResponseAsync([message],
                        new ChatOptions { MaxOutputTokens = ChatTestOutputTokens }, linked.Token);
                    responseText = response.Text;
                    finishReason = response.FinishReason?.Value;
                    inputTokens = Count(response.Usage?.InputTokenCount);
                    outputTokens = Count(response.Usage?.OutputTokenCount);
                    totalTokens = Count(response.Usage?.TotalTokenCount);
                    raw = response.RawRepresentation is OpenAI.Chat.ChatCompletion completion
                        ? System.ClientModel.Primitives.ModelReaderWriter.Write(completion).ToString()
                        : JsonSerializer.Serialize(new
                        {
                            response.ResponseId, response.ModelId, response.FinishReason,
                            response.Messages, response.Usage
                        }, Json);
                }
                providerAttempted |= wire.ProviderAttempted;
                row.ResponseText = Safe(responseText, key, out var replyRedacted);
                row.ResponseRawJson = SafeJson(raw, key, out var rawRedacted);
                row.ContentRedacted = row.ContentRedacted == true || replyRedacted || rawRedacted;
                if (wire.ResponseBody is { } responseBody)
                {
                    row.ResponseRawJson = SafeJson(ValidJson(responseBody), key, out var wireRedacted);
                    row.ContentRedacted = row.ContentRedacted == true || wireRedacted;
                }
                row.FinishReason = finishReason;
                row.PromptTokens = inputTokens;
                row.CompletionTokens = outputTokens;
                row.TotalTokens = totalTokens;
                if (!HasSuccessfulFinishReason(finishReason))
                    return await FinishAsync(row, profile, probe, request.Capability,
                        AiConnectionTestStatus.Failed, Preview(row.ResponseText), "incomplete_response",
                        "服务商回复未以正常结束原因完成；本次不计为通过，请核对服务商响应后再测试。",
                        providerAttempted, key);
                if (isAudioUnderstanding)
                {
                    if (!HasRequiredAudioUsageEvidence(profile.BaseUrl, raw))
                        return await FinishAsync(row, profile, probe, request.Capability,
                            AiConnectionTestStatus.Failed, Preview(row.ResponseText), "audio_input_not_confirmed",
                            "MiMo 响应未提供已处理音频的用量证据；本次不计为通过。",
                            providerAttempted, key);
                    var understood = AudioUnderstandingMatches(row.ResponseText);
                    return understood
                        ? await FinishAsync(row, profile, probe, request.Capability,
                            AiConnectionTestStatus.Succeeded, Preview(row.ResponseText), null,
                            "音频理解测试成功：服务商核对了内置语音中的物体及其位置关系。",
                            providerAttempted, key)
                        : await FinishAsync(row, profile, probe, request.Capability,
                            AiConnectionTestStatus.Failed, Preview(row.ResponseText),
                            "audio_understanding_probe_mismatch",
                            "服务商已响应，但未能核对内置语音中的两个物体及其位置关系；本次不计为通过。",
                            providerAttempted, key);
                }
                if (isVision && !VisionResponseMatches(row.ResponseText))
                    return await FinishAsync(row, profile, probe, request.Capability,
                        AiConnectionTestStatus.Failed, Preview(row.ResponseText), "vision_probe_mismatch",
                        "服务商已响应，但没有核对内置图片中的红色正方形；本次不计为通过。",
                        providerAttempted, key);

                return string.IsNullOrWhiteSpace(row.ResponseText)
                    ? await FinishAsync(row, profile, probe, request.Capability,
                        AiConnectionTestStatus.Failed, null, "empty_response",
                        "服务商已响应，但没有返回可读文本；请核对模型能力、内容过滤和服务商状态。",
                        providerAttempted, key)
                    : await FinishAsync(row, profile, probe, request.Capability,
                        AiConnectionTestStatus.Succeeded, Preview(row.ResponseText), null,
                        isVision
                            ? "连接与最小图片探测成功：服务商正确识别了内置图片中的红色正方形，不代表真实图片识别质量。"
                            : "文本测试成功：服务商已返回最小真实响应。",
                        providerAttempted, key);
            }
            catch (AiProviderSendRejectedException)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Blocked, null, "configuration_changed_before_send",
                    "排队期间模型或服务连接设置已变化，本次未发送服务商请求；请刷新配置后明确重新测试。",
                    providerAttempted: false, secret: key);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.TimedOut, null, "timeout",
                    $"测试超时：{profile.TimeoutSeconds} 秒内未收到服务商响应；结果未确认，服务商仍可能计费。",
                    providerAttempted || wire.ProviderAttempted, key);
            }
            catch (OperationCanceledException)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Cancelled, null, "cancelled",
                    "测试已取消；如果服务商已收到请求，仍可能产生费用。",
                    providerAttempted || wire.ProviderAttempted, key);
            }
            catch (ClientResultException error)
            {
                PersistRawResponse(row, wire, key);
                var invalidProtocol = error.Status is >= 200 and <= 299;
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Failed, null,
                    invalidProtocol ? "invalid_response" : HttpErrorCode(error.Status),
                    invalidProtocol
                        ? "服务商返回了无法解析的协议响应；本次不计为通过，请核对模型标识、API根地址与协议。"
                        : HttpErrorMessage(error.Status),
                    providerAttempted || wire.ProviderAttempted, secret: key);
            }
            catch (AiAsrProviderHttpException error)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Failed, null, HttpErrorCode(error.StatusCode),
                    HttpErrorMessage(error.StatusCode), providerAttempted || wire.ProviderAttempted, key);
            }
            catch (DomainException error) when (error.ErrorCode == 50206)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Failed, null, "connection_failed",
                    "MiMo多模态连接异常，结果未确认；请核对API地址、TLS/网络与访问权限，本次未自动重试。",
                    providerAttempted || wire.ProviderAttempted, key);
            }
            catch (DomainException error) when (error.ErrorCode is 50401 or 50402)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.TimedOut, null, "timeout", error.Message,
                    providerAttempted || wire.ProviderAttempted, key);
            }
            catch (DomainException error) when (error.ErrorCode == 40001)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Failed, null, "asr_configuration_invalid", error.Message,
                    providerAttempted: false, secret: key);
            }
            catch (AiProviderCircuitOpenException error)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Blocked, null, "circuit_open", error.Message,
                    providerAttempted: false, secret: key);
            }
            catch (HttpRequestException)
            {
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Failed, null, "connection_failed",
                    "无法连接服务商；请核对API地址、TLS/网络、模型标识和访问权限。",
                    providerAttempted || wire.ProviderAttempted, key);
            }
            catch (Exception)
            {
                PersistRawResponse(row, wire, key);
                return await FinishAsync(row, profile, probe, request.Capability,
                    AiConnectionTestStatus.Failed, null, "invalid_response",
                    "服务商响应无法解析或测试请求未被接受；请核对协议、模型能力和API根地址。",
                    providerAttempted || wire.ProviderAttempted, key);
            }
        }
        finally
        {
            if (dispatchLease is not null) await dispatchScheduler!.ReleaseAsync(dispatchLease);
            if (gateEntered) gate.Exit(vision: isVision, asr: isAsr);
        }
    }

    private static (string? Error, bool CapabilityMismatch) Preflight(AiModelProfileEntity profile,
        bool runtimeEnabled, AiModelCapability capability, AiConnectionTestExecutionMode executionMode)
    {
        if (!runtimeEnabled)
            return ("SDK直连尚未启用，请先在模型设置中启用", false);
        if (!profile.Enabled)
            return ("模型配置已停用，请先启用后再测试", false);
        if (!AiModelCapabilityFlags.Has(profile.Capabilities, capability))
            return ($"当前配置未声明“{CapabilityName(capability)}”能力，未发送服务商请求，也未产生测试费用。", true);
        if (profile.AsrPresetId is not null && profile.Capabilities != AiModelCapabilityFlags.Transcription)
            return ("ASR配置不得与文字/视觉能力混用，请另建独立配置", false);
        if (capability == AiModelCapability.Transcription &&
            profile.Capabilities != AiModelCapabilityFlags.Transcription)
            return ("语音转写测试必须使用独立的 ASR 配置，不能与文字/视觉能力混用", false);
        if (capability != AiModelCapability.Transcription &&
            AiModelCapabilityFlags.Has(profile.Capabilities, AiModelCapability.Transcription))
            return ("语音转写配置不能用于文字或视觉测试", false);
        if (capability == AiModelCapability.Transcription && string.IsNullOrWhiteSpace(profile.AsrPresetId))
            return ("ASR配置缺少接入预设，请编辑并重新保存后再测试", false);
        if (executionMode == AiConnectionTestExecutionMode.Batch && capability != AiModelCapability.Transcription)
            return ("Batch 测试仅适用于语音转写能力", true);
        if (executionMode == AiConnectionTestExecutionMode.Batch &&
            (profile.AsrPresetId != MimoMultimodalPreset.PresetId ||
             string.IsNullOrWhiteSpace(profile.AsrBatchBaseUrl)))
            return ("当前配置未设置可用的 MiMo Batch 地址，未发送服务商请求", false);
        return (null, false);
    }

    private async Task<AiConnectionTestResultDto> TestBatchAsync(AiRequestLogEntity row,
        AiModelProfileEntity profile, AiModelCapability capability, string probe, string secret,
        CancellationToken ct)
    {
        if (BatchClients is null || string.IsNullOrWhiteSpace(profile.AsrBatchBaseUrl))
            return await FinishAsync(row, profile, probe, capability, AiConnectionTestStatus.Blocked,
                null, "batch_unavailable", "Batch 客户端或地址不可用，本次未发送服务商请求。", false,
                executionMode: AiConnectionTestExecutionMode.Batch);

        Uri batchAddress;
        try { batchAddress = new Uri(profile.AsrBatchBaseUrl, UriKind.Absolute); }
        catch (UriFormatException)
        {
            return await FinishAsync(row, profile, probe, capability, AiConnectionTestStatus.Blocked,
                null, "configuration_unavailable", "Batch 地址无效，本次未发送服务商请求。", false,
                executionMode: AiConnectionTestExecutionMode.Batch);
        }

        AiProviderDispatchLease? dispatchLease = null;
        var gateEntered = false;
        var createDispatchStarted = false;
        string? uploadedFileId = null;
        var requestKey = row.ClientRequestId!.Value.ToString("N");
        try
        {
            if (profile.ProviderConnectionId is { } connectionId && dispatchScheduler is not null)
            {
                try
                {
                    dispatchLease = await dispatchScheduler.AcquireAsync(connectionId, row.Id, requestKey,
                        "connection-test", AiProviderDispatchKinds.Batch,
                        TimeSpan.FromSeconds(Math.Min(3600, profile.TimeoutSeconds + 300)), ct,
                        cancelQueuedOnCancellation: true, holdUntilReleased: true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return await FinishAsync(row, profile, probe, capability, AiConnectionTestStatus.Cancelled,
                        null, "cancelled_before_send", "测试在等待 Batch 调度额度时已取消；未发送服务商请求。", false,
                        executionMode: AiConnectionTestExecutionMode.Batch);
                }
                catch (DomainException)
                {
                    return await FinishAsync(row, profile, probe, capability, AiConnectionTestStatus.Blocked,
                        null, "provider_dispatch_unavailable", "无法取得 Batch 服务连接额度，本次未发送服务商请求。", false,
                        executionMode: AiConnectionTestExecutionMode.Batch);
                }
            }
            else if (gate.TryEnter(asr: true))
            {
                gateEntered = true;
            }
            else
            {
                return await FinishAsync(row, profile, probe, capability, AiConnectionTestStatus.Blocked,
                    null, "busy", "当前 ASR 并发已达上限，本次未发送服务商请求。", false,
                    executionMode: AiConnectionTestExecutionMode.Batch);
            }

            var prompt = AiAsrPromptTemplate.Normalize(profile.AsrPrompt).Snapshot("auto").Text;
            var batchName = BatchName(row.Id);
            var preset = presets.Resolve(profile.AsrPresetId);
            preset.ValidateModel(profile.Model);
            var audio = await PrepareAsrProbeAudioAsync(preset.Descriptor, ct);
            var storedAudio = await StoreProbeAudioAsync(row.UserId!.Value, row.Id, audio, ct);
            var requestBody = BuildBatchRequest(profile.Model, prompt, audio.Provider);
            var line = JsonSerializer.Serialize(new
            {
                custom_id = "connection-test",
                method = "POST",
                url = MimoBatchDefaults.ChatCompletionsEndpoint,
                body = requestBody
            }, Json);
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            row.RequestPayloadJson = BuildBatchAuditRequest(row.Id, profile.Model, prompt,
                audio.Provider, storedAudio.Provider.Id);
            row.RequestMessagesJson = ProbeAudioSnapshot(storedAudio.Source,
                storedAudio.Provider, audio.Provider);
            SetBatchMetadata(row, BatchMetadata(row, profile, "uploading", false, null, null,
                null, null, false, 0, retainCredentialSnapshot: true));
            await db.SaveChangesAsync(ct);

            using var clientLease = BatchClients.Create(batchAddress, secret);
            await using (var content = new MemoryStream(bytes, writable: false))
            {
                var uploaded = await clientLease.Client.UploadJsonlAsync(content, bytes.Length,
                    $"{batchName}.jsonl", ct);
                uploadedFileId = uploaded.FileId;
                var created = await clientLease.Client.CreateBatchAsync(uploaded.FileId,
                    MimoBatchDefaults.ChatCompletionsEndpoint, batchName,
                    MimoBatchDefaults.CompletionWindow, containsAudio: true, ct, beforeDispatch: async () =>
                    {
                        var current = await db.AiModelProfiles.AsNoTracking()
                            .Where(item => item.Id == profile.Id)
                            .Select(item => new
                            {
                                item.Revision,
                                item.ProviderConnectionId,
                                item.Enabled,
                                item.AsrBatchBaseUrl,
                                item.ApiKeySecret
                            })
                            .SingleOrDefaultAsync(CancellationToken.None);
                        var runtimeEnabled = await db.AiModelRuntime.AsNoTracking()
                            .AnyAsync(item => item.Enabled, CancellationToken.None);
                        if (current is null || current.Revision != profile.Revision ||
                            current.ProviderConnectionId != profile.ProviderConnectionId || !current.Enabled ||
                            !runtimeEnabled || !string.Equals(current.AsrBatchBaseUrl, profile.AsrBatchBaseUrl,
                                StringComparison.Ordinal) ||
                            !string.Equals(current.ApiKeySecret, profile.ApiKeySecret, StringComparison.Ordinal))
                            throw new AiProviderSendRejectedException();

                        row.Status = "running";
                        row.InitiatedAt = DateTimeOffset.UtcNow;
                        row.BillingJson = await AiPricingService.FreezeAsync(db, profile.Id, true,
                            CancellationToken.None);
                        SetBatchMetadata(row, BatchMetadata(row, profile, "creating", true, null,
                            uploaded.FileId, null, null, false, 0, retainCredentialSnapshot: true));
                        await db.SaveChangesAsync(CancellationToken.None);
                        createDispatchStarted = true;
                    });
                if (created is MimoBatchCreateOutcome.Unknown unknown)
                {
                    return await FinishBatchUnknownAsync(row, profile, probe, unknown.Reason,
                        uploaded.FileId, dispatchLease, requestKey);
                }

                var batch = created is MimoBatchCreateOutcome.Known known
                    ? known.Batch
                    : throw new InvalidOperationException("Batch创建结果类型无效");
                row.Status = "running";
                row.ErrorCode = "batch_accepted";
                row.ErrorMessage = "Batch 已受理，等待最终结果；请稍后用同一请求标识核对。";
                SetBatchMetadata(row, BatchMetadata(row, profile, "accepted", true, batch.BatchId,
                    uploaded.FileId, batch.OutputFileId, batch.ErrorFileId, false, 0, batch.StatusRaw,
                    retainCredentialSnapshot: true));
                await db.SaveChangesAsync(CancellationToken.None);
            }

            return ResultFromRow(row, AiConnectionTestExecutionMode.Batch);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!createDispatchStarted)
                return await FinishBatchKnownOutcomeAsync(row, profile, probe,
                    AiConnectionTestStatus.Cancelled, "batch_cancelled_before_create",
                    "Batch 输入上传或排队阶段已取消，未创建模型请求。", false, uploadedFileId,
                    dispatchLease, requestKey, secret);
            return await FinishBatchUnknownAsync(row, profile, probe, "create_cancelled_unverified",
                uploadedFileId, dispatchLease, requestKey);
        }
        catch (AiProviderSendRejectedException)
        {
            return await FinishBatchKnownOutcomeAsync(row, profile, probe, AiConnectionTestStatus.Blocked,
                "configuration_changed_before_send",
                "模型或 Batch 配置在提交前发生变化，本次未创建模型请求。请刷新并重新测试。",
                false, uploadedFileId, dispatchLease, requestKey, secret);
        }
        catch (MimoBatchException error) when (IsBatchUncertain(error))
        {
            if (!createDispatchStarted)
                return await FinishBatchKnownOutcomeAsync(row, profile, probe,
                    AiConnectionTestStatus.Failed, "batch_upload_failed",
                    "Batch 输入文件上传失败，模型请求尚未创建。", false, uploadedFileId,
                    dispatchLease, requestKey, secret);
            return await FinishBatchUnknownAsync(row, profile, probe, "create_response_unverified",
                uploadedFileId, dispatchLease, requestKey);
        }
        catch (MimoBatchException error)
        {
            return await FinishBatchKnownOutcomeAsync(row, profile, probe, AiConnectionTestStatus.Failed,
                createDispatchStarted ? "batch_submit_rejected" : "batch_upload_failed",
                createDispatchStarted ? AiRedactor.RedactPlainText(error.Message)
                    : "Batch 输入文件上传失败，模型请求尚未创建。",
                createDispatchStarted, uploadedFileId, dispatchLease, requestKey, secret);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException)
        {
            if (!createDispatchStarted)
                return await FinishBatchKnownOutcomeAsync(row, profile, probe,
                    AiConnectionTestStatus.Failed, "batch_upload_failed",
                    "Batch 输入文件上传失败，模型请求尚未创建。", false, uploadedFileId,
                    dispatchLease, requestKey, secret);
            return await FinishBatchUnknownAsync(row, profile, probe, "create_transport_unverified",
                uploadedFileId, dispatchLease, requestKey);
        }
        finally
        {
            if (gateEntered) gate.Exit(asr: true);
        }
    }

    private async Task<AiRequestLogEntity?> PollBatchAsync(Guid logId, CancellationToken ct)
    {
        var row = await db.AiRequestLogs.SingleOrDefaultAsync(x => x.Id == logId, ct);
        if (row is null) return null;
        var metadata = BatchMetadataOf(row.MetadataJson);
        var mayPollRecoveredHandle = row.Status == "incomplete" &&
            !string.IsNullOrWhiteSpace(metadata.BatchId) && metadata.SubmissionState != "terminal";
        if (row.Status is not ("running" or "preparing") && !mayPollRecoveredHandle) return row;
        if (string.IsNullOrWhiteSpace(metadata.BatchId) || BatchClients is null) return row;
        var profile = row.ModelProfileId is { } modelId
            ? await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == modelId, ct)
            : null;
        var batchBaseUrl = metadata.BatchBaseUrl ?? profile?.AsrBatchBaseUrl;
        var credentialSecretProtected = metadata.CredentialSecretProtected ?? profile?.ApiKeySecret;
        if (string.IsNullOrWhiteSpace(batchBaseUrl) || string.IsNullOrWhiteSpace(credentialSecretProtected)) return row;
        string secret;
        try { secret = secrets.Unprotect(credentialSecretProtected); }
        catch (Exception error) when (error is CryptographicException or FormatException)
        { return row; }
        if (string.IsNullOrWhiteSpace(secret)) return row;
        if (!Uri.TryCreate(batchBaseUrl, UriKind.Absolute, out var batchAddress)) return row;
        using var clientLease = BatchClients.Create(batchAddress, secret);
        try
        {
            var batch = await clientLease.Client.GetBatchAsync(metadata.BatchId, ct);
            SetBatchMetadata(row, BatchMetadata(row, profile, "polled", true, batch.BatchId,
                metadata.InputFileId, batch.OutputFileId ?? metadata.OutputFileId,
                batch.ErrorFileId ?? metadata.ErrorFileId, false, metadata.MalformedLines, batch.StatusRaw,
                metadata, retainCredentialSnapshot: true));
            if (!batch.IsTerminal)
            {
                row.Status = "running";
                row.ErrorCode = "batch_accepted";
                row.ErrorMessage = "Batch 已受理，等待最终结果；请稍后用同一请求标识核对。";
                row.FinishedAt = null;
                row.DurationMs = null;
                row.ExecutionExpiresAt = DateTimeOffset.UtcNow.AddHours(24);
                await db.SaveChangesAsync(ct);
                return row;
            }
            var output = batch.OutputFileId is { Length: > 0 }
                ? await clientLease.Client.DownloadOutputAsync(batch.OutputFileId, ct) : null;
            var errors = batch.ErrorFileId is { Length: > 0 }
                ? await clientLease.Client.DownloadErrorAsync(batch.ErrorFileId, ct) : null;
            var reconciliation = MimoBatchResultParser.Reconcile(["connection-test"], output, errors,
                credential: secret);
            var item = reconciliation.Items.Single(x => x.CustomId == "connection-test");
            var latestMetadata = await db.AiRequestLogs.AsNoTracking()
                .Where(saved => saved.Id == row.Id)
                .Select(saved => saved.MetadataJson)
                .SingleAsync(CancellationToken.None);
            var contentPurged = AiRequestContentPurger.IsPurged(latestMetadata);
            if (contentPurged) row.MetadataJson = latestMetadata;
            row.FinishedAt = DateTimeOffset.UtcNow;
            row.DurationMs = row.InitiatedAt is { } initiated
                ? Math.Max(0, (long)(row.FinishedAt.Value - initiated).TotalMilliseconds) : null;
            var ambiguous = reconciliation.MalformedLines > 0 || item.Disposition is
                MimoBatchItemDisposition.Missing or MimoBatchItemDisposition.Duplicate or
                MimoBatchItemDisposition.UnknownCustomId;
            var accepted = item.Disposition == MimoBatchItemDisposition.AsrSucceeded &&
                TranscriptMatches(item.Content);
            row.Status = ambiguous ? "incomplete" : accepted ? "succeeded" : "failed";
            row.ErrorCode = accepted ? null : ambiguous ? "batch_result_ambiguous" :
                item.ErrorCode ?? (item.Disposition == MimoBatchItemDisposition.AsrSucceeded
                    ? "asr_probe_mismatch" : "provider_error");
            var safeErrorMessage = Safe(item.ErrorMessage ??
                (item.Disposition == MimoBatchItemDisposition.AsrSucceeded
                    ? "服务商返回的转写未包含内置语音样例的可核对文字。"
                    : "Batch 结果未通过连接探测核对。"), secret, out var errorRedacted);
            row.ErrorMessage = accepted || contentPurged ? null : safeErrorMessage;
            if (!contentPurged)
            {
                row.ResponseText = Safe(item.Content, secret, out var textRedacted);
                row.ResponseRawJson = SafeJson(item.RawJsonl ?? item.RawBody ?? "{}", secret, out var rawRedacted);
                row.ContentRedacted = row.ContentRedacted == true || item.ContentRedacted || errorRedacted ||
                    textRedacted || rawRedacted;
                row.OutputChars = row.ResponseText?.Length ?? 0;
                row.OutputHash = Hash(row.ResponseText ?? row.ResponseRawJson);
            }
            SetBatchMetadata(row, BatchMetadata(row, profile, "terminal", true, batch.BatchId,
                metadata.InputFileId, batch.OutputFileId, batch.ErrorFileId, !ambiguous,
                reconciliation.MalformedLines, batch.StatusRaw, metadata, retainCredentialSnapshot: false));
            AiRequestBilling.Record(row, item.RawBody ?? item.FailureUsageJson);
            await db.SaveChangesAsync(CancellationToken.None);
            var connectionId = metadata.DispatchConnectionId ?? row.ProviderConnectionId;
            if (connectionId is { } savedConnectionId && dispatchScheduler is not null)
                await dispatchScheduler.ReleaseAsync(savedConnectionId,
                    metadata.DispatchRequestKey ?? row.ClientRequestId!.Value.ToString("N"),
                    AiProviderDispatchKinds.Batch, CancellationToken.None);
            if (usageLimits is not null) await usageLimits.EvaluateReceiptAsync(row);
            return row;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or MimoBatchException or JsonException)
        {
            return row;
        }
    }

    private async Task<AiConnectionTestResultDto> FinishBatchKnownOutcomeAsync(
        AiRequestLogEntity row, AiModelProfileEntity profile, string probe, AiConnectionTestStatus status,
        string errorCode, string errorMessage, bool providerAttempted, string? inputFileId,
        AiProviderDispatchLease? dispatchLease, string requestKey, string? secret = null)
    {
        var result = await FinishAsync(row, profile, probe, AiModelCapability.Transcription, status, null,
            errorCode, errorMessage, providerAttempted, secret, AiConnectionTestExecutionMode.Batch);
        SetBatchMetadata(row, BatchMetadata(row, profile,
            providerAttempted ? "rejected" : "not_submitted", providerAttempted, null, inputFileId,
            null, null, true, 0, retainCredentialSnapshot: false));
        await db.SaveChangesAsync(CancellationToken.None);
        if (dispatchLease is not null)
            await dispatchScheduler!.ReleaseAsync(profile.ProviderConnectionId!.Value, requestKey,
                AiProviderDispatchKinds.Batch, CancellationToken.None);
        return result;
    }

    private async Task<AiConnectionTestResultDto> FinishBatchUnknownAsync(
        AiRequestLogEntity row, AiModelProfileEntity profile, string probe, string reason,
        string? inputFileId, AiProviderDispatchLease? dispatchLease, string requestKey)
    {
        row.Status = "incomplete";
        row.ErrorCode = "batch_submit_unknown";
        row.ErrorMessage = $"Batch 创建结果未确认（{AiRedactor.RedactPlainText(reason)}）；请核对原请求，不要自动重发。";
        row.FinishedAt = DateTimeOffset.UtcNow;
        row.DurationMs = row.InitiatedAt is { } initiatedAt
            ? Math.Max(0, (long)(row.FinishedAt.Value - initiatedAt).TotalMilliseconds)
            : null;
        var snapshot = BatchMetadataOf(row.MetadataJson);
        SetBatchMetadata(row, BatchMetadata(row, profile, "unknown", true, null, inputFileId,
            null, null, false, 0, reason, snapshot, retainCredentialSnapshot: true));
        await db.SaveChangesAsync(CancellationToken.None);
        if (dispatchLease is not null)
            await dispatchScheduler!.MarkUnknownAsync(profile.ProviderConnectionId!.Value, requestKey,
                AiProviderDispatchKinds.Batch, CancellationToken.None);
        return ResultFromRow(row, AiConnectionTestExecutionMode.Batch);
    }

    private static object BuildBatchRequest(string model, string prompt, AiAsrInput audio) =>
        new
        {
            model,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "input_audio", input_audio = new
                        { data = MimoAudioFormats.DataUrl(audio.Format, audio.Bytes), format = audio.Format } },
                        new { type = "text", text = prompt }
                    }
                }
            },
            max_completion_tokens = AsrTestOutputTokens,
            stream = false
        };

    private static string BuildBatchAuditRequest(Guid logId, string model, string prompt,
        AiAsrInput audio, Guid audioId) =>
        JsonSerializer.Serialize(new
        {
            custom_id = "connection-test",
            method = "POST",
            url = MimoBatchDefaults.ChatCompletionsEndpoint,
            body = new
            {
                model,
                messages = BatchAuditMessageParts(audio, audioId, prompt),
                max_completion_tokens = AsrTestOutputTokens,
                stream = false
            }
        }, Json);

    private static string BatchName(Guid logId) => $"pim-connection-test-{logId:N}";

    private static object[] BatchAuditMessageParts(AiAsrInput audio, Guid audioId, string prompt) =>
    [
        new
        {
            role = "user",
            content = new object[]
            {
                new
                {
                    type = "input_audio",
                    input_audio = new
                    {
                        data = $"pim-ai-audio:{audioId:D}",
                        format = audio.Format,
                        sha256 = audio.Sha256,
                        bytes = audio.Bytes.Length
                    }
                },
                new { type = "text", text = prompt }
            }
        }
    ];

    private async Task<ProbeAudio> PrepareAsrProbeAudioAsync(AiAsrPresetDto preset, CancellationToken ct)
    {
        var source = new AiAsrInput("j08-connection-test-speech.ogg", "ogg",
            ConnectionTestMedia.SpeechSample, ConnectionTestMedia.SpeechSampleSha256);
        if (preset.Formats.Contains(source.Format, StringComparer.Ordinal))
            return new(source, source);

        if (!preset.Formats.Contains("wav", StringComparer.Ordinal))
            throw new DomainException(40001,
                "此 ASR 预设不支持 Ogg，也未声明可安全使用的 WAV 音频格式，未发送测试请求");

        var decoded = await AudioMaterials.DecodeConnectionTestOpusToWavAsync(source.Bytes,
            NoteAudioFormats.MaxOpusSamplesPerChunk, ct);
        if (decoded.Length > preset.MaxAudioBytes)
            throw new DomainException(40001,
                "Ogg 测试样例解码后的 WAV 超出此 ASR 预设的单文件上限，未发送测试请求");

        var provider = new AiAsrInput("j08-connection-test-speech.wav", "wav", decoded,
            Convert.ToHexString(SHA256.HashData(decoded)).ToLowerInvariant());
        return new(source, provider);
    }

    private async Task<StoredProbeAudio> StoreProbeAudioAsync(Guid owner, Guid logId,
        ProbeAudio audio, CancellationToken ct)
    {
        var provider = AiAsrMaterialService.Describe(logId, audio.Provider);
        db.AiCallAudio.Add(provider);
        await db.SaveChangesAsync(ct);
        if (CallAudioMaterials is not null)
            await CallAudioMaterials.StoreForOwnerAsync(owner, provider, audio.Provider, ct);
        return new(audio.Source, provider);
    }

    private static AiAudioContextInput AudioContextInput(Guid owner, Guid logId, AiAsrInput source,
        AiCallAudioEntity storedProvider, AiAsrInput provider) =>
        new(provider.Name, provider.ContentType, source.Sha256, provider.Sha256,
            provider.Bytes.LongLength, owner, logId, logId, storedProvider.Id,
            0, 0, 0, 0, 0, "connection-test", provider.Bytes);

    private static string ProbeAudioSnapshot(AiAsrInput source, AiCallAudioEntity storedProvider,
        AiAsrInput provider) => JsonSerializer.Serialize(new
        {
            recordFormat = "connection-test-audio-v1",
            source = new
            {
                name = source.Name,
                format = source.Format,
                sha256 = source.Sha256,
                bytes = source.Bytes.Length
            },
            provider = new
            {
                audioId = storedProvider.Id,
                name = provider.Name,
                format = provider.Format,
                sha256 = provider.Sha256,
                bytes = provider.Bytes.Length,
                data = $"pim-ai-audio:{storedProvider.Id:D}"
            }
        }, Json);

    private static JsonElement? ReadProbeAudioSnapshot(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            using var document = JsonDocument.Parse(value);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("recordFormat", out var recordFormat) &&
                recordFormat.ValueKind == JsonValueKind.String &&
                recordFormat.GetString() == "connection-test-audio-v1"
                    ? root.Clone()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string BatchMetadata(AiRequestLogEntity row, AiModelProfileEntity? profile,
        string submissionState, bool providerAttempted, string? batchId, string? inputFileId,
        string? outputFileId, string? errorFileId, bool outcomeKnown, int malformedLines,
        string? statusRaw = null, ConnectionTestBatchMetadata? snapshot = null,
        bool retainCredentialSnapshot = false) => JsonSerializer.Serialize(new
        {
            probe = "asr-batch-single-audio",
            capability = AiModelCapability.Transcription.ToString(),
            executionMode = AiConnectionTestExecutionMode.Batch.ToString(),
            providerAttempted,
            requestBodyCaptured = true,
            responseBodyComplete = outcomeKnown,
            method = "saved-model-connection-test",
            batchId,
            inputFileId,
            outputFileId,
            errorFileId,
            batchName = snapshot?.BatchName ?? BatchName(row.Id),
            batchBaseUrl = snapshot?.BatchBaseUrl ?? profile?.AsrBatchBaseUrl,
            credentialSecretProtected = retainCredentialSnapshot
                ? snapshot?.CredentialSecretProtected ?? profile?.ApiKeySecret
                : null,
            dispatchConnectionId = snapshot?.DispatchConnectionId ?? profile?.ProviderConnectionId ??
                row.ProviderConnectionId,
            dispatchRequestKey = row.ClientRequestId?.ToString("N"),
            submissionState,
            statusRaw,
            outcomeKnown,
            malformedLines
        }, Json);

    private static void SetBatchMetadata(AiRequestLogEntity row, string metadata) =>
        row.MetadataJson = AiRequestContentPurger.PreservePurgeMarker(row.MetadataJson, metadata);

    private static ConnectionTestBatchMetadata BatchMetadataOf(string json)
    {
        try { return JsonSerializer.Deserialize<ConnectionTestBatchMetadata>(json, Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    private static AiConnectionTestResultDto ResultFromRow(AiRequestLogEntity row,
        AiConnectionTestExecutionMode mode) => new(
        row.ClientRequestId!.Value, row.ModelProfileId!.Value, row.ModelRevision ?? Guid.Empty,
        AiModelCapability.Transcription,
        StatusOf(row.Status, row.ErrorCode), "asr-batch-single-audio", Preview(row.ResponseText),
        row.ErrorCode, row.ErrorMessage, row.Id, row.DurationMs ?? 0, false,
        row.FinishedAt ?? row.StartedAt, Metadata(row.MetadataJson).ProviderAttempted, mode);

    private sealed record ConnectionTestBatchMetadata(string? BatchId = null, string? InputFileId = null,
        string? OutputFileId = null, string? ErrorFileId = null, string? BatchBaseUrl = null,
        string? CredentialSecretProtected = null,
        string? BatchName = null,
        Guid? DispatchConnectionId = null, string? DispatchRequestKey = null,
        string? SubmissionState = null, string? StatusRaw = null, bool OutcomeKnown = false,
        int MalformedLines = 0);

    private static bool IsBatchUncertain(MimoBatchException error)
    {
        if (error.ErrorCode != 50205) return false;
        var marker = "返回HTTP ";
        var start = error.Message.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return true;
        start += marker.Length;
        var status = 0;
        var hasStatus = start + 3 <= error.Message.Length &&
            int.TryParse(error.Message.AsSpan(start, 3), out status);
        return !hasStatus || status is 408 or >= 500;
    }

    private async Task<AiConnectionTestResultDto> FinishAsync(AiRequestLogEntity row,
        AiModelProfileEntity profile, string probe, AiModelCapability capability,
        AiConnectionTestStatus status, string? preview, string? errorCode, string? errorMessage,
        bool providerAttempted, string? secret = null,
        AiConnectionTestExecutionMode executionMode = AiConnectionTestExecutionMode.Normal)
    {
        var probeAudioSnapshot = ReadProbeAudioSnapshot(row.RequestMessagesJson);
        row.Status = status switch
        {
            AiConnectionTestStatus.Succeeded => "succeeded",
            AiConnectionTestStatus.TimedOut => "timed_out",
            AiConnectionTestStatus.Cancelled => "cancelled",
            AiConnectionTestStatus.Blocked or AiConnectionTestStatus.CapabilityMismatch => "blocked",
            _ => "failed"
        };
        row.ErrorCode = status == AiConnectionTestStatus.Succeeded ? null : errorCode;
        if (status == AiConnectionTestStatus.Succeeded)
            row.ErrorMessage = null;
        else
        {
            var redacted = AiRedactor.RedactPlainText(errorMessage);
            row.ErrorMessage = string.IsNullOrEmpty(secret) ? redacted : Safe(redacted, secret, out _);
        }
        row.FinishedAt = DateTimeOffset.UtcNow;
        row.DurationMs = row.InitiatedAt is { } initiatedAt
            ? Math.Max(0, (long)(row.FinishedAt.Value - initiatedAt).TotalMilliseconds)
            : null;
        row.OutputChars = row.ResponseText?.Length ?? 0;
        row.OutputHash = Hash(row.ResponseText ?? row.ResponseRawJson);
        var wire = AiTextWireCapture.Current;
        if (wire?.ResponseTooLarge == true)
        {
            status = AiConnectionTestStatus.Failed;
            preview = null;
            errorCode = "response_too_large";
            errorMessage = $"服务商响应超过 {wire.ResponseLimitBytes} 字节的单次审计上限；已接收部分状态已记录";
            row.Status = "failed";
            row.ErrorCode = errorCode;
            row.ErrorMessage = errorMessage;
        }
        if (wire?.ResponseBody is { } responseBody)
        {
            row.ResponseRawJson = SafeJson(ValidJson(responseBody), secret, out var responseRedacted);
            row.ContentRedacted = row.ContentRedacted == true || responseRedacted;
        }
        if (providerAttempted)
            AiRequestBilling.Record(row, AiTextWireCapture.Current?.ResponseBody ?? row.ResponseRawJson);
        AiResponseContentAudit.ApplyToLog(row, wire);
        var capturedRequest = wire?.RequestBody;
        if (!string.IsNullOrWhiteSpace(capturedRequest))
        {
            row.RequestPayloadJson = SafeJson(capturedRequest, secret, out var requestRedacted);
            row.ContentRedacted = row.ContentRedacted == true || requestRedacted;
            row.RequestMessagesJson = "[]";
            try
            {
                using var requestDocument = JsonDocument.Parse(row.RequestPayloadJson);
                if (requestDocument.RootElement.ValueKind == JsonValueKind.Object &&
                    requestDocument.RootElement.TryGetProperty("messages", out var messages))
                    row.RequestMessagesJson = messages.GetRawText();
            }
            catch (JsonException)
            {
                // Retain the raw audited payload if a custom provider adapter returns non-JSON.
            }
        }
        row.MetadataJson = JsonSerializer.Serialize(new
        {
            probe,
            capability = capability.ToString(),
            executionMode = executionMode.ToString(),
            providerAttempted,
            requestBodyCaptured = !string.IsNullOrWhiteSpace(capturedRequest),
            responseBodyComplete = wire?.ResponseBodyComplete == true,
            responseLimitBytes = wire?.ResponseLimitBytes,
            responseTooLarge = wire?.ResponseTooLarge == true,
            responseStorageFailure = wire?.ResponseStorageFailed == true,
            responseStorageFailureKind = wire?.ResponseStorageFailureKind,
            responseContent = AiResponseContentAudit.Reference(wire, row.Id),
            responseContentRedacted = wire?.ResponseContentRedacted == true,
            connectionTestAudio = probeAudioSnapshot,
            method = "saved-model-connection-test",
            responsePreviewChars = preview?.Length ?? 0
        }, Json);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await db.SaveChangesAsync(budget.Token);
        }
        catch (Exception error) when (error is DbUpdateException or OperationCanceledException)
        {
            throw new DomainException(50301, "测试已受理但结果记录未能确认保存；请先核对记录，不要自动重复调用");
        }
        if (usageLimits is not null) await usageLimits.EvaluateReceiptAsync(row);
        return new AiConnectionTestResultDto(row.ClientRequestId!.Value, profile.Id, profile.Revision,
            capability, status, probe, preview, row.ErrorCode, row.ErrorMessage, row.Id,
            row.DurationMs ?? 0, false, row.FinishedAt.Value, providerAttempted, executionMode);
    }

    private AiConnectionTestResultDto Replay(AiRequestLogEntity row, string fingerprint)
    {
        if (row.Purpose != PurposeKey || row.InputHash != fingerprint)
            throw new DomainException(40901, "同一测试请求标识已绑定另一份模型或能力，原记录保留");
        var providerAttempted = false;
        var probe = "text-minimal";
        var capability = AiModelCapability.Text;
        var executionMode = AiConnectionTestExecutionMode.Normal;
        try
        {
            using var metadata = JsonDocument.Parse(row.MetadataJson);
            if (metadata.RootElement.TryGetProperty("providerAttempted", out var attempted))
                providerAttempted = attempted.ValueKind == JsonValueKind.True;
            if (metadata.RootElement.TryGetProperty("probe", out var value) && value.ValueKind == JsonValueKind.String)
                probe = value.GetString() ?? probe;
            if (metadata.RootElement.TryGetProperty("capability", out var capabilityValue) &&
                capabilityValue.ValueKind == JsonValueKind.String &&
                Enum.TryParse<AiModelCapability>(capabilityValue.GetString(), out var parsed) &&
                Enum.IsDefined(parsed))
                capability = parsed;
            if (metadata.RootElement.TryGetProperty("executionMode", out var modeValue) &&
                modeValue.ValueKind == JsonValueKind.String &&
                Enum.TryParse<AiConnectionTestExecutionMode>(modeValue.GetString(), out var mode) &&
                Enum.IsDefined(mode))
                executionMode = mode;
        }
        catch (JsonException) { }
        var status = StatusOf(row.Status, row.ErrorCode);
        return new AiConnectionTestResultDto(row.ClientRequestId!.Value, row.ModelProfileId!.Value,
            row.ModelRevision ?? Guid.Empty, capability, status, probe, Preview(row.ResponseText),
            row.ErrorCode, row.ErrorMessage, row.Id, row.DurationMs ?? 0, true,
            row.FinishedAt ?? row.StartedAt, providerAttempted, executionMode);
    }

    public async Task<AiConnectionTestResultDto?> GetLatestAsync(Guid modelId, Guid revision,
        AiModelCapability capability, CancellationToken ct, Guid? clientRequestId = null,
        AiConnectionTestExecutionMode? executionMode = null)
    {
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var query = db.AiRequestLogs.AsNoTracking()
            .Where(x => x.Purpose == PurposeKey && x.ModelProfileId == modelId &&
                x.ModelRevision == revision && x.ClientRequestId != null);
        if (clientRequestId is { } requestId)
            query = query.Where(x => x.ClientRequestId == requestId);
        var rows = await query
            .OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.Id)
            .Take(64).ToListAsync(ct);
        foreach (var row in rows)
        {
            var currentRow = row;
            var metadata = Metadata(row.MetadataJson);
            if (metadata.Capability != capability ||
                executionMode is { } requestedMode && metadata.ExecutionMode != requestedMode) continue;
            if (metadata.ExecutionMode == AiConnectionTestExecutionMode.Batch &&
                (currentRow.Status is "running" or "preparing" ||
                 currentRow.Status == "incomplete" && BatchMetadataOf(currentRow.MetadataJson) is
                     { BatchId: { Length: > 0 }, SubmissionState: not "terminal" }))
            {
                await PollBatchAsync(currentRow.Id, ct);
                currentRow = await db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == currentRow.Id, ct);
            }
            return ToResult(currentRow);
        }
        return null;
    }

    public async Task<IReadOnlyList<AiConnectionTestSummaryDto>> ListLatestAsync(CancellationToken ct)
    {
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var rows = await db.AiRequestLogs.AsNoTracking()
            .Where(x => x.Purpose == PurposeKey && x.ModelProfileId != null &&
                x.ModelRevision != null && x.ClientRequestId != null)
            .OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.Id)
            .Take(2048)
            .Select(x => new
            {
                x.Id, x.ModelProfileId, x.ModelRevision, x.Status, x.ErrorCode,
                x.StartedAt, x.FinishedAt, x.DurationMs, x.MetadataJson, x.ClientRequestId
            })
            .ToListAsync(ct);
        var seen = new HashSet<(Guid, AiModelCapability, AiConnectionTestExecutionMode)>();
        var result = new List<AiConnectionTestSummaryDto>();
        foreach (var row in rows)
        {
            var metadata = Metadata(row.MetadataJson);
            if (!Enum.IsDefined(metadata.Capability)) continue;
            if (!seen.Add((row.ModelProfileId!.Value, metadata.Capability, metadata.ExecutionMode))) continue;
            result.Add(new(row.ModelProfileId.Value, row.ModelRevision!.Value, metadata.Capability,
                StatusOf(row.Status, row.ErrorCode), row.FinishedAt ?? row.StartedAt,
                metadata.ProviderAttempted, row.Id, metadata.ExecutionMode));
        }
        return result;
    }

    private static AiConnectionTestResultDto ToResult(AiRequestLogEntity row)
    {
        var metadata = Metadata(row.MetadataJson);
        return new(row.ClientRequestId!.Value, row.ModelProfileId!.Value,
            row.ModelRevision ?? Guid.Empty, metadata.Capability, StatusOf(row.Status, row.ErrorCode),
            metadata.Probe, Preview(row.ResponseText), row.ErrorCode, row.ErrorMessage, row.Id,
            row.DurationMs ?? 0, true, row.FinishedAt ?? row.StartedAt, metadata.ProviderAttempted,
            metadata.ExecutionMode);
    }

    private static (AiModelCapability Capability, string Probe, bool ProviderAttempted,
        AiConnectionTestExecutionMode ExecutionMode) Metadata(string json)
    {
        var capability = AiModelCapability.Text;
        var probe = "text-minimal";
        var attempted = false;
        var executionMode = AiConnectionTestExecutionMode.Normal;
        try
        {
            using var metadata = JsonDocument.Parse(json);
            if (metadata.RootElement.TryGetProperty("capability", out var value) &&
                value.ValueKind == JsonValueKind.String &&
                Enum.TryParse<AiModelCapability>(value.GetString(), out var parsed) &&
                Enum.IsDefined(parsed))
                capability = parsed;
            if (metadata.RootElement.TryGetProperty("probe", out var probeValue) &&
                probeValue.ValueKind == JsonValueKind.String)
                probe = probeValue.GetString() ?? probe;
            if (metadata.RootElement.TryGetProperty("providerAttempted", out var attemptedValue))
                attempted = attemptedValue.ValueKind == JsonValueKind.True;
            if (metadata.RootElement.TryGetProperty("executionMode", out var modeValue) &&
                modeValue.ValueKind == JsonValueKind.String &&
                Enum.TryParse<AiConnectionTestExecutionMode>(modeValue.GetString(), out var parsedMode) &&
                Enum.IsDefined(parsedMode))
                executionMode = parsedMode;
        }
        catch (JsonException) { }
        return (capability, probe, attempted, executionMode);
    }

    private static AiConnectionTestStatus StatusOf(string status, string? errorCode) => status switch
    {
        "succeeded" => AiConnectionTestStatus.Succeeded,
        "timed_out" => AiConnectionTestStatus.TimedOut,
        "blocked" when errorCode == "capability_mismatch" => AiConnectionTestStatus.CapabilityMismatch,
        "blocked" => AiConnectionTestStatus.Blocked,
        "running" or "preparing" => AiConnectionTestStatus.Running,
        "cancelled" => AiConnectionTestStatus.Cancelled,
        "incomplete" => AiConnectionTestStatus.Unknown,
        _ => AiConnectionTestStatus.Failed
    };

    private Task<AiRequestLogEntity?> FindAsync(Guid owner, Guid requestId, CancellationToken ct) =>
        db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == owner &&
            x.ClientRequestId == requestId, ct);

    private static string ProbeName(AiModelCapability capability,
        AiConnectionTestExecutionMode executionMode = AiConnectionTestExecutionMode.Normal) =>
        executionMode == AiConnectionTestExecutionMode.Batch && capability == AiModelCapability.Transcription
            ? "asr-batch-single-audio" : capability switch
    {
        AiModelCapability.Text => "text-minimal",
        AiModelCapability.Vision => "vision-32x32-png",
        AiModelCapability.Transcription => "asr-speech-adaptive",
        AiModelCapability.AudioUnderstanding => "audio-understanding-ogg",
        _ => "unknown"
    };

    private static string CapabilityName(AiModelCapability capability) => capability switch
    {
        AiModelCapability.Text => "文本",
        AiModelCapability.Vision => "视觉",
        AiModelCapability.Transcription => "语音转写",
        AiModelCapability.AudioUnderstanding => "音频理解",
        _ => "未知"
    };

    private static string RequestSnapshot(AiModelCapability capability,
        AiConnectionTestExecutionMode executionMode = AiConnectionTestExecutionMode.Normal) =>
        executionMode == AiConnectionTestExecutionMode.Batch && capability == AiModelCapability.Transcription
            ? JsonSerializer.Serialize(new[]
            {
                new
                {
                    custom_id = "connection-test",
                    method = "POST",
                    url = MimoBatchDefaults.ChatCompletionsEndpoint,
                    body = new
                    {
                        model = "saved-model",
                        audio = "pim-connection-test-audio",
                        format = "ogg",
                        prompt = "saved-ASR-prompt",
                        maxCompletionTokens = AsrTestOutputTokens
                    }
                }
            }, Json) : capability switch
    {
        AiModelCapability.Text => JsonSerializer.Serialize(new[]
        {
            new { role = "user", content = "Reply with only OK." }
        }, Json),
        AiModelCapability.Vision => JsonSerializer.Serialize(new[]
        {
            new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = "Describe the dominant color and shape of this image in a short phrase." },
                    new { type = "image_url", image_url = new { url = "pim-connection-test:red-32x32-png" } }
                }
            }
        }, Json),
        AiModelCapability.Transcription => JsonSerializer.Serialize(new[]
        {
            new
            {
                kind = "connection-test-audio",
                name = "j08-connection-test-speech.ogg",
                format = "ogg",
                sha256 = ConnectionTestMedia.SpeechSampleSha256,
                bytes = ConnectionTestMedia.SpeechSample.Length
            }
        }, Json),
        AiModelCapability.AudioUnderstanding => JsonSerializer.Serialize(new[]
        {
            new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = AudioUnderstandingQuestion },
                    new { type = "input_audio", input_audio = new
                    { data = "pim-connection-test-audio", format = "ogg" } }
                }
            }
        }, Json),
        _ => "[]"
    };

    private static bool AudioUnderstandingMatches(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = string.Concat(text.ToLowerInvariant().Where(char.IsLetterOrDigit));
        var englishObjects = normalized.Contains("redkite", StringComparison.Ordinal) &&
            normalized.Contains("bluecup", StringComparison.Ordinal);
        var chineseObjects = normalized.Contains("风筝", StringComparison.Ordinal) &&
            normalized.Contains("杯", StringComparison.Ordinal) &&
            (normalized.Contains("红", StringComparison.Ordinal) ||
             normalized.Contains("红色", StringComparison.Ordinal)) &&
            (normalized.Contains("蓝", StringComparison.Ordinal) ||
             normalized.Contains("蓝色", StringComparison.Ordinal));
        var describesRelation = normalized.Contains("beside", StringComparison.Ordinal) ||
            normalized.Contains("nextto", StringComparison.Ordinal) ||
            normalized.Contains("adjacent", StringComparison.Ordinal) ||
            normalized.Contains("near", StringComparison.Ordinal) ||
            normalized.Contains("旁", StringComparison.Ordinal) ||
            normalized.Contains("挨着", StringComparison.Ordinal) ||
            normalized.Contains("靠着", StringComparison.Ordinal);
        return (englishObjects || chineseObjects) && describesRelation;
    }

    private static bool TranscriptMatches(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = text.ToLowerInvariant();
        return (normalized.Contains("connect", StringComparison.Ordinal) &&
                    normalized.Contains("test", StringComparison.Ordinal)) ||
                (normalized.Contains("连接", StringComparison.Ordinal) &&
                    normalized.Contains("测试", StringComparison.Ordinal));
    }

    internal static bool HasSuccessfulFinishReason(string? finishReason) =>
        string.Equals(finishReason, "stop", StringComparison.OrdinalIgnoreCase);

    internal static bool VisionResponseMatches(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var normalized = text.ToLowerInvariant();
        var describesRed = normalized.Contains("red", StringComparison.Ordinal) ||
            normalized.Contains("红", StringComparison.Ordinal);
        var describesSquare = normalized.Contains("square", StringComparison.Ordinal) ||
            normalized.Contains("方形", StringComparison.Ordinal) ||
            normalized.Contains("方块", StringComparison.Ordinal);
        var rejectsRed = normalized.Contains("not red", StringComparison.Ordinal) ||
            normalized.Contains("not a red", StringComparison.Ordinal) ||
            normalized.Contains("isn't red", StringComparison.Ordinal) ||
            normalized.Contains("不是红", StringComparison.Ordinal) ||
            normalized.Contains("并非红", StringComparison.Ordinal);
        var rejectsSquare = normalized.Contains("not square", StringComparison.Ordinal) ||
            normalized.Contains("not a square", StringComparison.Ordinal) ||
            normalized.Contains("isn't a square", StringComparison.Ordinal) ||
            normalized.Contains("不是正方形", StringComparison.Ordinal) ||
            normalized.Contains("不是方块", StringComparison.Ordinal) ||
            normalized.Contains("并非正方形", StringComparison.Ordinal) ||
            normalized.Contains("并非方块", StringComparison.Ordinal);
        return describesRed && describesSquare && !rejectsRed && !rejectsSquare;
    }

    internal static bool HasRequiredAudioUsageEvidence(string baseUrl, string responseJson)
    {
        // MiMo's multimodal contract exposes input processing through the canonical audio token
        // field. Other OpenAI-compatible providers do not all report that vendor-specific field.
        if (!IsMimoEndpoint(baseUrl)) return true;
        try
        {
            using var document = JsonDocument.Parse(responseJson);
            return MimoMultimodalResponseParser.Inspect(document.RootElement).AudioTokens is > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsMimoEndpoint(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
        (string.Equals(uri.IdnHost, "xiaomimimo.com", StringComparison.OrdinalIgnoreCase) ||
         uri.IdnHost.EndsWith(".xiaomimimo.com", StringComparison.OrdinalIgnoreCase));

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string? Preview(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= PreviewChars ? trimmed : trimmed[..PreviewChars];
    }

    private static (string? Text, string? FinishReason, int? InputTokens, int? OutputTokens, int? TotalTokens)
        ReadRawChatCompletion(string raw)
    {
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return (null, null, null, null, null);
        var choice = root.TryGetProperty("choices", out var choices) &&
                     choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
            ? choices[0] : default;
        var message = choice.ValueKind == JsonValueKind.Object &&
                      choice.TryGetProperty("message", out var messageValue)
            ? messageValue : default;
        var text = message.ValueKind == JsonValueKind.Object &&
                   message.TryGetProperty("content", out var content) &&
                   content.ValueKind == JsonValueKind.String
            ? content.GetString() : null;
        var finish = choice.ValueKind == JsonValueKind.Object &&
                     choice.TryGetProperty("finish_reason", out var finishValue) &&
                     finishValue.ValueKind == JsonValueKind.String
            ? finishValue.GetString() : null;
        var usage = root.TryGetProperty("usage", out var usageValue) &&
                    usageValue.ValueKind == JsonValueKind.Object
            ? usageValue : default;
        return (text, finish, ReadInt(usage, "prompt_tokens"),
            ReadInt(usage, "completion_tokens"), ReadInt(usage, "total_tokens"));
    }

    private static int? ReadInt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : null;

    private static void PersistRawResponse(AiRequestLogEntity row, AiTextWireCapture wire, string? key)
    {
        if (string.IsNullOrEmpty(wire.ResponseBody)) return;
        row.ResponseRawJson = SafeJson(ValidJson(wire.ResponseBody), key, out var redacted);
        row.ContentRedacted = row.ContentRedacted == true || redacted;
    }

    private static string HttpErrorCode(int status) => status switch
    {
        401 or 403 => "auth_failed",
        404 => "model_not_found",
        429 => "rate_limited",
        400 or 422 => "provider_rejected",
        >= 500 and <= 599 => "provider_unavailable",
        _ => "provider_http_error"
    };

    private static string HttpErrorMessage(int status) => status switch
    {
        401 or 403 => $"服务商鉴权失败（HTTP {status}），请核对 API Key 与模型权限。",
        404 => "服务商未找到模型或接口（HTTP 404），请核对模型标识与 API 根地址。",
        429 => "服务商限流（HTTP 429），请稍后明确重试。",
        400 or 422 => $"服务商拒绝了测试请求（HTTP {status}），请核对模型能力、地址与协议。",
        >= 500 and <= 599 => $"服务商暂时不可用（HTTP {status}），请稍后明确重试。",
        _ => $"服务商返回 HTTP {status}。"
    };

    private static DomainException Invalid(string message) => new(40001, message);

    private sealed record ProbeAudio(AiAsrInput Source, AiAsrInput Provider);

    private sealed record StoredProbeAudio(AiAsrInput Source, AiCallAudioEntity Provider);

    internal static class ConnectionTestMedia
    {
        // 32x32 opaque red PNG; a synthetic fixture, never user material.
        internal static readonly byte[] Png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAKklEQVR42mO4o6FBU8QwasGoBaMWjFowasGoBaMWjFowasGoBaMWDBULAIahsD0l4r5QAAAAAElFTkSuQmCC");
        internal static readonly byte[] SpeechSample = ReadResource(
            "Pim.Infrastructure.Ai.Resources.j08-connection-test-speech.ogg");
        internal static readonly string SpeechSampleSha256 =
            Convert.ToHexString(SHA256.HashData(SpeechSample)).ToLowerInvariant();
        internal static readonly byte[] AudioUnderstanding = ReadAudioUnderstanding();
        internal static readonly string AudioUnderstandingSha256 =
            Convert.ToHexString(SHA256.HashData(AudioUnderstanding)).ToLowerInvariant();

        internal static AiAudioContextInput AudioUnderstandingInput(Guid requestId, Guid ownerId) => new(
            "j08-audio-understanding-sample.ogg", "audio/ogg", AudioUnderstandingSha256,
            AudioUnderstandingSha256, AudioUnderstanding.LongLength, ownerId, requestId, requestId,
            requestId, 0, 0, 0, 0, 0, "connection-test", AudioUnderstanding);

        private static byte[] ReadAudioUnderstanding()
            => ReadResource("Pim.Infrastructure.Ai.Resources.j08-audio-understanding-sample.ogg");

        private static byte[] ReadResource(string name)
        {
            using var stream = typeof(AiConnectionTestService).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"J08 sample resource is missing: {name}");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
    }
}
