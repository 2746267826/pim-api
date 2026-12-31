using System.ClientModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Ai.Asr.Mimo;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Secrets;
using Pim.Infrastructure.Storage;
using static Pim.Infrastructure.Ai.AiCallAudit;

namespace Pim.Infrastructure.Ai.Asr;

public sealed class AiAsrCallService(PimDbContext db, ISecretProtector secrets, ICurrentUserService currentUser,
    AiTextCallGate gate, AiAsrPresetRegistry presets, AiAsrMaterialService materials,
    IRemoteAudioFetcher? remoteAudio = null, AiUsageLimitService? usageLimits = null,
    AiProviderDispatchScheduler? dispatchScheduler = null,
    ManagedBinaryStore? responseContentStore = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<AiTextCallResultDto> CallAsync(AiAsrCallRequest request, CancellationToken ct)
    {
        var owner = currentUser.UserId ?? throw new DomainException(1002, "请先登录");
        return await CallForOwnerAsync(owner, request, null, ct);
    }

    public async Task<AiAsrUrlCallResultDto> CallUrlAsync(AiAsrUrlCallRequest request, CancellationToken ct)
    {
        var owner = currentUser.UserId ?? throw new DomainException(1002, "请先登录");
        return await CallUrlForOwnerAsync(owner, request, ct);
    }

    private async Task<AiAsrUrlCallResultDto> CallUrlForOwnerAsync(Guid owner,
        AiAsrUrlCallRequest request, CancellationToken ct)
    {
        if (request.ExpectedUserId != owner)
            throw new DomainException(40301, "会话已改变，URL音频未读取，请重新核对账号");
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == owner && x.IsActive, ct))
            throw new DomainException(40301, "发起账号已停用，URL音频未读取");
        if (request.ClientRequestId == Guid.Empty || request.Audio is null ||
            request.Consent?.Confirmed != true || !request.Audio.SourceConfirmed ||
            !request.Audio.ProviderFetchConfirmed)
            throw new DomainException(40001,
                "请确认公开URL音频、第三方再次读取、ASR预设、模型和目标地址");
        if (!Uri.TryCreate(request.Audio.Url, UriKind.Absolute, out var sourceUrl) ||
            sourceUrl.OriginalString.Length > SecureRemoteAudioFetcher.MaxUrlChars ||
            !sourceUrl.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            sourceUrl.UserInfo.Length != 0 || sourceUrl.Fragment.Length != 0)
            throw new DomainException(40001, "URL音频只允许不超过8192字符的公开HTTPS地址");
        var requestedName = request.Audio.Name;
        if (requestedName is null || string.IsNullOrWhiteSpace(requestedName) ||
            requestedName.Length > 200 || requestedName.Any(char.IsControl))
            throw new DomainException(40001, "URL音频名称无效");
        var expectedSha256 = NormalizeExpectedSha256(request.Audio.ExpectedSha256);

        var runtime = await db.AiModelRuntime.AsNoTracking().SingleOrDefaultAsync(ct);
        var modelId = request.ModelId ?? runtime?.TranscriptionModelId;
        var profile = modelId is { } id
            ? await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            : null;
        if (profile is null) throw new DomainException(40001, "请选择带有预设的ASR模型");
        var preset = presets.Resolve(profile.AsrPresetId);
        var description = preset.Descriptor;
        if (description.Id != MimoMultimodalPreset.PresetId)
            throw new DomainException(40001, "URL音频模式仅支持MiMo多模态预设");
        preset.ValidateModel(profile.Model);
        var endpoint = preset.NormalizeEndpoint(profile.BaseUrl);
        var operation = AiAsrPresetRegistry.OperationEndpoint(endpoint, description);
        if (request.Consent.ModelId != profile.Id ||
            request.Consent.ModelRevision != profile.Revision ||
            request.Consent.PresetId != description.Id ||
            request.Consent.PresetVersion != description.Version ||
            request.Consent.Endpoint != operation)
            throw new DomainException(40901,
                "ASR预设、模型或目标地址已变化，URL音频未读取，请刷新并重新核对");
        if (request.Language is null || !description.Languages.Contains(request.Language))
            throw new DomainException(40001, "语言不符合所选ASR预设");
        if (request.Audio.Format is null ||
            !description.Formats.Contains(request.Audio.Format, StringComparer.Ordinal))
            throw new DomainException(40001, "URL音频格式不符合所选ASR预设");
        var safeName = "remote-audio." + request.Audio.Format;
        var expectedPrompt = AiAsrPromptTemplate.Normalize(profile.AsrPrompt).Snapshot(request.Language);
        var prompt = request.Prompt ?? expectedPrompt;
        if (prompt.Text != expectedPrompt.Text || prompt.Language != expectedPrompt.Language ||
            prompt.Sha256 != expectedPrompt.Sha256 || prompt.Revision != expectedPrompt.Revision ||
            prompt.TemplateSha256 != expectedPrompt.TemplateSha256 ||
            prompt.TemplateRevision != expectedPrompt.TemplateRevision)
            throw new DomainException(40901,
                "ASR提示词修订已变化，URL音频未读取，请刷新后重新核对");
        var fetcher = remoteAudio ?? new SecureRemoteAudioFetcher();

        var sourceHash = Hash(sourceUrl.OriginalString);
        var fingerprint = Hash(JsonSerializer.Serialize(new
        {
            kind = "asr-url",
            request.ModelId,
            request.Language,
            request.Consent,
            prompt.Revision,
            promptSha256 = prompt.Sha256,
            name = safeName,
            format = request.Audio.Format,
            sourceHash,
            expectedSha256,
            sourceConfirmed = request.Audio.SourceConfirmed,
            providerFetchConfirmed = request.Audio.ProviderFetchConfirmed
        }, Json));

        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var old = await FindAsync(owner, request.ClientRequestId, ct);
        if (old is not null) return await UrlReplayAsync(owner, old, fingerprint, ct);

        string? key = null;
        string? configurationError = null;
        if (runtime?.Enabled != true || !profile.Enabled ||
            (profile.Capabilities & AiModelCapabilityFlags.Transcription) == 0)
        {
            configurationError = "SDK未启用，或该配置不是已启用的MiMo多模态ASR模型";
        }
        else
        {
            try
            {
                key = secrets.Unprotect(profile.ApiKeySecret);
                if (string.IsNullOrEmpty(key))
                    configurationError = "ASR凭据不可用，请重新保存";
            }
            catch (Exception error) when (error is CryptographicException or FormatException)
            {
                configurationError = "ASR凭据无法读取，请重新保存";
            }
        }

        var providerBudget = TimeSpan.FromSeconds(Math.Max(1, profile.TimeoutSeconds));
        var operationBudget = SecureRemoteAudioFetcher.DefaultOperationBudget + providerBudget;
        var leaseBudget = operationBudget + TimeSpan.FromSeconds(60);
        var now = DateTimeOffset.UtcNow;
        var row = new AiRequestLogEntity
        {
            UserId = owner,
            ClientRequestId = request.ClientRequestId,
            InputHash = fingerprint,
            Module = "system",
            Purpose = "ai.asr-url-call",
            SourceObjectType = "ai-model-public-url",
            SourceObjectId = profile.Id.ToString(),
            Provider = description.Id,
            Model = profile.Model,
            ModelProfileId = profile.Id,
            ModelProfileName = profile.Name,
            ProviderConnectionId = profile.ProviderConnectionId,
            ModelRevision = profile.Revision,
            ModelEndpoint = operation,
            CorrelationId = Guid.NewGuid().ToString("N"),
            Status = configurationError is null
                ? profile.ProviderConnectionId is not null && dispatchScheduler is not null ? "queued" : "running"
                : "blocked",
            StartedAt = now,
            FinishedAt = configurationError is null ? null : now,
            ExecutionExpiresAt = configurationError is null &&
                (profile.ProviderConnectionId is null || dispatchScheduler is null) ? now + leaseBudget : null,
            AttemptNumber = 1,
            MaxAttempts = 1,
            ErrorCode = configurationError is null ? null : "configuration_unavailable",
            ErrorMessage = configurationError
        };
        row.RequestMessagesJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                kind = "public-url-audio-preflight-pending",
                name = safeName,
                request.Audio.Format,
                sourceReadConfirmed = request.Audio.SourceConfirmed,
                providerFetchConfirmed = request.Audio.ProviderFetchConfirmed
            }
        }, Json);
        row.RequestPayloadJson = JsonSerializer.Serialize(new
        {
            recordFormat = "sdk-asr-url-v1",
            presetId = description.Id,
            presetVersion = description.Version,
            model = profile.Model,
            endpoint = operation,
            language = request.Language,
            promptRevision = prompt.Revision,
            promptSha256 = prompt.Sha256,
            sourceTransport = "public-https-provider-fetch"
        }, Json);
        row.MetadataJson = UrlMetadata(null, false, null, false, false, null, false);
        db.AiRequestLogs.Add(row);
        try
        {
            // Durable owner/idempotency placeholder: no DNS or HTTP starts before this save wins.
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.Entry(row).State = EntityState.Detached;
            var winner = await FindAsync(owner, request.ClientRequestId, ct);
            if (winner is null) throw;
            return await UrlReplayAsync(owner, winner, fingerprint, ct);
        }

        if (configurationError is not null) return UrlResult(row, false);
        var gateEntered = false;
        AiProviderDispatchLease? dispatchLease = null;
        if (profile.ProviderConnectionId is { } connectionId && dispatchScheduler is not null)
        {
            dispatchLease = await dispatchScheduler.AcquireAsync(connectionId, row.Id, row.Id.ToString("N"),
                row.SourceObjectType + ":" + row.SourceObjectId, AiProviderDispatchKinds.Standard,
                TimeSpan.FromSeconds(profile.TimeoutSeconds + 60), ct);
            row.Status = "running";
            row.ExecutionExpiresAt = DateTimeOffset.UtcNow.AddSeconds(profile.TimeoutSeconds + 60);
            await db.SaveChangesAsync(ct);
        }
        else if (!gate.TryEnter(asr: true))
        {
            row.Status = "blocked";
            row.ErrorCode = "busy";
            row.ErrorMessage = "ASR并发已达上限，请稍后明确新建URL调用";
            return await FinishUrlAsync(row);
        }
        if (dispatchLease is null) gateEntered = true;

        AiAsrInput? audio = null;
        AiCallAudioEntity? storedAudio = null;
        var providerPhase = false;
        var circuitBlocked = false;
        var callerCancelled = false;
        var abortSource = "none";
        var outcomeKnown = false;
        int? upstreamStatus = null;
        using var callerScope = AiProviderCircuitBreaker.EnterCallerScope(ct);
        using var total = new CancellationTokenSource(operationBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(total.Token, ct);
        using var wire = new AiTextWireCapture
        {
            BeforeFirstSend = () => AiPricingService.MarkSentAsync(db, row, DateTimeOffset.UtcNow, linked.Token)
        };
        AiResponseContentAudit.Configure(wire, responseContentStore, owner, row.Id, key, sourceUrl.AbsoluteUri);
        string? providerReceipt = null;
        double? reportedSeconds = null;
        try
        {
            var download = await fetcher.FetchAsync(sourceUrl,
                new RemoteAudioExpectation(request.Audio.Format, expectedSha256), linked.Token);
            var fetched = AiAsrMaterialService.AcceptRemote(safeName, request.Audio.Format,
                sourceUrl, download, description.Formats);
            audio = fetched;
            storedAudio = AiAsrMaterialService.Describe(row.Id, fetched);
            row.RequestMessagesJson = JsonSerializer.Serialize(new[]
            {
                new
                {
                    kind = "public-url-audio-preflight",
                    origin = download.Provenance.Origin,
                    fetched.Format,
                    fetched.Sha256,
                    sizeBytes = fetched.Bytes.Length,
                    fetchedAt = download.Provenance.FetchedAt,
                    language = request.Language,
                    integrity = "url-preflight-not-provider-verified"
                }
            }, Json);
            db.AiCallAudio.Add(storedAudio);
            await db.SaveChangesAsync(linked.Token);
            await materials.StoreForOwnerAsync(owner, storedAudio, fetched, linked.Token);

            var connection = new AiModelConnection(endpoint, profile.Model, key!, profile.TimeoutSeconds,
                profile.MaxOutputTokens);
            wire.SetAsrAudit(bytes =>
            {
                var audited = preset.AuditRequest(bytes, connection, fetched, storedAudio.Id,
                    request.Language, prompt);
                if (Uri.TryCreate(fetched.RemoteUrl, UriKind.Absolute, out var remoteUri))
                    audited = audited.Replace($"pim-ai-audio:{storedAudio.Id:D}",
                        remoteUri.GetLeftPart(UriPartial.Path), StringComparison.Ordinal);
                var safe = SafeJson(audited, key, out var requestCredentialRedacted);
                row.ContentRedacted = row.ContentRedacted == true || requestCredentialRedacted;
                return safe;
            }, fetched.IsRemote ? 512 * 1024 : RequestBudgetBytes(description.MaxAudioBytes));
            providerPhase = true;
            var response = await preset.TranscribeAsync(connection, fetched, request.Language, linked.Token, prompt);
            providerReceipt = response.RawJson;
            row.ResponseText = AiResponseContentAudit.SanitizeRemoteText(response.Text, audio?.RemoteUrl, key,
                transcriptText: true, out var responseTextRedacted);
            row.ContentRedacted = row.ContentRedacted == true || responseTextRedacted;
            row.FinishReason = SafeUrlFinishReason(response.FinishReason);
            row.PromptTokens = Count(response.InputTokens);
            row.CompletionTokens = Count(response.OutputTokens);
            row.TotalTokens = Count(response.TotalTokens);
            reportedSeconds = response.ReportedSeconds;
            if (row.FinishReason == "stop" && response.HasTranscript)
            {
                row.Status = "succeeded";
                outcomeKnown = true;
            }
            else
            {
                row.Status = "incomplete";
                row.ErrorCode = row.FinishReason is "length" or "max_tokens"
                    ? "output_limit_reached" : "incomplete_output";
                row.ErrorMessage = row.ErrorCode == "output_limit_reached"
                    ? "ASR输出达到配置上限，转写可能被截断"
                    : "ASR未正常完成或缺少转写字段，请核对回复与结束原因";
                abortSource = row.ErrorCode == "output_limit_reached" ? "output_limit" : "provider_incomplete";
                outcomeKnown = true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            callerCancelled = true;
            row.Status = request.ExplicitCancel
                ? providerPhase ? "incomplete" : "cancelled"
                : providerPhase ? "incomplete" : "failed";
            row.ErrorCode = request.ExplicitCancel
                ? providerPhase ? "user_cancelled_outcome_unknown" : "user_cancelled_before_send"
                : providerPhase ? "caller_disconnect_outcome_unknown" : "caller_disconnect_before_send";
            row.ErrorMessage = request.ExplicitCancel
                ? providerPhase
                    ? "用户已明确取消，但服务商可能已开始处理，结果UNKNOWN；请核对调用记录"
                    : "用户已在发送服务商前取消，本次未调用provider"
                : providerPhase
                    ? "URL ASR调用连接已断开，但服务商可能已开始处理，结果UNKNOWN；改用异步ASR任务可避免网关等待"
                    : "URL音频预检连接已断开，本次未调用provider";
            abortSource = request.ExplicitCancel ? "user_cancelled" : "caller_disconnect";
            outcomeKnown = !providerPhase;
        }
        catch (OperationCanceledException)
        {
            row.Status = "timed_out";
            row.ErrorCode = providerPhase ? "provider_timeout_unknown" : "url_preflight_timeout";
            row.ErrorMessage = providerPhase
                ? "URL ASR上游超时，结果UNKNOWN，未自动重试"
                : "URL音频预检超时，本次未调用provider";
            abortSource = providerPhase ? "provider_timeout" : "worker_timeout";
            outcomeKnown = !providerPhase;
            if (providerPhase) upstreamStatus = 504;
        }
        catch (AiAsrProviderHttpException error)
        {
            var timedOut = providerPhase && IsTimeoutStatus(error.StatusCode);
            row.Status = timedOut ? "timed_out" : "failed";
            row.ErrorCode = timedOut
                ? "provider_timeout_unknown"
                : "upstream_http_" + error.StatusCode;
            row.ErrorMessage = timedOut
                ? "URL ASR上游请求超时，结果UNKNOWN，未自动重试"
                : "ASR服务返回HTTP " + error.StatusCode + "，本次未自动重试";
            abortSource = timedOut ? "provider_timeout" : "upstream_http";
            outcomeKnown = !timedOut && IsDefinitiveClientStatus(error.StatusCode);
            upstreamStatus = error.StatusCode;
        }
        catch (ClientResultException error)
        {
            var timedOut = providerPhase && IsTimeoutStatus(error.Status);
            row.Status = timedOut ? "timed_out" : "failed";
            row.ErrorCode = timedOut
                ? "provider_timeout_unknown"
                : "upstream_http_" + error.Status;
            row.ErrorMessage = timedOut
                ? "URL ASR上游请求超时，结果UNKNOWN，未自动重试"
                : "ASR服务返回HTTP " + error.Status + "，本次未自动重试";
            abortSource = timedOut ? "provider_timeout" : "upstream_http";
            outcomeKnown = !timedOut && IsDefinitiveClientStatus(error.Status);
            upstreamStatus = error.Status;
        }
        catch (DomainException error)
        {
            var providerTimedOut = providerPhase && error.ErrorCode == 50401;
            row.Status = providerTimedOut ? "timed_out" : "failed";
            row.ErrorCode = providerTimedOut
                ? "provider_timeout_unknown"
                : providerPhase ? $"provider_{error.ErrorCode}" : $"url_preflight_{error.ErrorCode}";
            row.ErrorMessage = providerPhase
                ? "URL ASR上游请求或响应失败，结果UNKNOWN，本次未自动重试"
                : Safe(Clip(error.Message, 2000), key, out _);
            abortSource = providerTimedOut ? "provider_timeout" : providerPhase ? "provider_error" : "url_preflight";
            outcomeKnown = !providerPhase;
            if (providerTimedOut) upstreamStatus = 504;
        }
        catch (AiProviderCircuitOpenException error)
        {
            circuitBlocked = true;
            row.Status = "blocked";
            row.ErrorCode = "circuit_open";
            row.ErrorMessage = error.Message;
            abortSource = "circuit_breaker";
            outcomeKnown = true;
        }
        catch (Exception)
        {
            row.Status = "failed";
            row.ErrorCode = providerPhase ? "provider_error" : "url_preflight_error";
            row.ErrorMessage = providerPhase
                ? "URL ASR连接或响应异常，结果UNKNOWN，本次未自动重试"
                : "URL音频预检失败，本次未调用provider";
            abortSource = providerPhase ? "provider_error" : "url_preflight";
            outcomeKnown = !providerPhase;
        }
        finally
        {
            try
            {
                // URL mode persists the provider structure after replacing the remote URL and
                // query values. Authentication headers are never part of this captured body.
                if (wire.RequestRejected)
                {
                    row.Status = "failed";
                    row.ErrorCode = "asr_request_mismatch";
                    row.ErrorMessage = "SDK请求与固定URL音频/模型/语言不一致，本次未发送";
                    abortSource = "request_rejected";
                    outcomeKnown = true;
                }
                if (wire.ResponseTooLarge)
                {
                    row.Status = "failed";
                    row.ErrorCode = "response_too_large";
                    row.ErrorMessage = $"ASR响应超过 {wire.ResponseLimitBytes} 字节的单次审计上限；已接收部分状态已记录";
                    abortSource = "response_too_large";
                    outcomeKnown = false;
                }
                if (wire.ProviderAttempted || providerReceipt is not null)
                    AiRequestBilling.Record(row, providerReceipt ?? wire.ResponseBody,
                        audio is null ? null : MimoMultimodalResponseParser.EstimateAudioSeconds(audio));
                row.ErrorMessage = AiResponseContentAudit.SanitizeRemoteText(row.ErrorMessage, audio?.RemoteUrl, key,
                    transcriptText: false, out _);
                if (wire.ResponseBody is { } providerBody)
                {
                    var safeProviderBody = SanitizeRemotePayload(ValidJson(providerBody), audio, key, out var responseRedacted);
                    row.ResponseRawJson = safeProviderBody;
                    row.ContentRedacted = row.ContentRedacted == true || responseRedacted;
                }
                else
                {
                    row.ResponseRawJson = UrlResponseAudit(row);
                }
                if (wire.RequestBody is { } providerRequest)
                {
                    var safeProviderRequest = SanitizeRemotePayload(providerRequest, audio, key, out var requestRedacted);
                    row.RequestPayloadJson = safeProviderRequest;
                    row.ContentRedacted = row.ContentRedacted == true || requestRedacted;
                    try
                    {
                        using var requestDocument = JsonDocument.Parse(safeProviderRequest);
                        row.RequestMessagesJson = requestDocument.RootElement.ValueKind == JsonValueKind.Object &&
                            requestDocument.RootElement.TryGetProperty("messages", out var messages)
                            ? messages.GetRawText() : row.RequestMessagesJson;
                    }
                    catch (JsonException)
                    {
                        // Keep the audited wire payload even if a vendor adapter emits non-JSON.
                    }
                }
                AiResponseContentAudit.ApplyToLog(row, wire);
                row.MetadataJson = UrlMetadata(audio, storedAudio?.ObjectKey is not null,
                    !circuitBlocked && !wire.RequestRejected && (wire.ProviderAttempted || providerPhase),
                    wire.RequestBody is not null,
                    wire.ResponseBodyComplete, reportedSeconds, wire.ResponseTooLarge,
                    abortSource, outcomeKnown, upstreamStatus, wire);
            }
            finally
            {
                if (dispatchLease is not null) await dispatchScheduler!.ReleaseAsync(dispatchLease);
                if (gateEntered) gate.Exit(asr: true);
            }
        }
        var result = await FinishUrlAsync(row);
        if (callerCancelled) ct.ThrowIfCancellationRequested();
        return result;

        string UrlMetadata(AiAsrInput? fetched, bool audioStored, bool? attempted,
            bool requestCaptured, bool responseComplete, double? seconds, bool tooLarge,
            string currentAbortSource = "none", bool currentOutcomeKnown = false,
            int? currentUpstreamStatus = null, AiTextWireCapture? wire = null) =>
            JsonSerializer.Serialize(new
            {
                recordFormat = "sdk-asr-url-v1",
                asrPresetId = description.Id,
                asrPresetVersion = description.Version,
                language = request.Language,
                promptRevision = prompt.Revision,
                promptSha256 = prompt.Sha256,
                promptTemplateRevision = prompt.TemplateRevision,
                promptTemplateSha256 = prompt.TemplateSha256,
                audioEncoding = "provider-public-url",
                audioStored,
                sourceOrigin = fetched?.RemoteOrigin,
                urlPreflightSha256 = fetched?.Sha256,
                urlPreflightVerified = fetched is not null,
                providerFetchVerified = false,
                urlIntegrityWarning = "url-preflight-not-provider-verified",
                providerAttempted = attempted,
                requestBodyCaptured = requestCaptured,
                responseBodyComplete = responseComplete,
                responseLimitBytes = wire?.ResponseLimitBytes,
                reportedAudioSeconds = seconds,
                responseTooLarge = tooLarge,
                responseStorageFailure = wire?.ResponseStorageFailed == true,
                responseStorageFailureKind = wire?.ResponseStorageFailureKind,
                responseContent = AiResponseContentAudit.Reference(wire, row.Id),
                responseContentRedacted = wire?.ResponseContentRedacted == true,
                abortSource = currentAbortSource,
                outcomeKnown = currentOutcomeKnown,
                gatewayStatus = (int?)null,
                upstreamStatus = currentUpstreamStatus,
                transportRetries = 0,
                sourceConfirmed = request.Audio.SourceConfirmed,
                providerFetchConfirmed = request.Audio.ProviderFetchConfirmed,
                destinationConsent = request.Consent
            }, Json);
    }

    public async Task<AiAsrUrlCallResultDto> GetUrlAsync(Guid requestId, CancellationToken ct)
    {
        var owner = currentUser.UserId ?? throw new DomainException(1002, "请先登录");
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var row = await FindAsync(owner, requestId, ct);
        if (row is null || row.Purpose != "ai.asr-url-call")
            throw new DomainException(40401, "尚未找到本次URL ASR记录");
        var observation = await PreferredObservationAsync(owner, row.Id, ct);
        return UrlResult(row, true, observation);
    }

    // Only the durable task runner supplies this identity, read from its persisted owner-bound intent.
    internal async Task<AiTextCallResultDto> CallForOwnerAsync(Guid owner, AiAsrCallRequest request,
        Guid? taskId, CancellationToken ct,
        Func<CancellationToken, Func<Task<HttpResponseMessage>>, Task<HttpResponseMessage>>?
            beforeProviderDispatch = null,
        NoteAsrAudioCallProvenance? noteAudioProvenance = null)
    {
        if (request.ExpectedUserId != owner) throw new DomainException(40301, "会话已改变，音频未发送，请重新核对账号");
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == owner && x.IsActive, ct))
            throw new DomainException(40301, "发起账号已停用，ASR未发送");
        if (request.ClientRequestId == Guid.Empty || request.Consent?.Confirmed != true)
            throw new DomainException(40001, "请核对本次音频、ASR预设、模型和目标地址，并明确同意发送");
        var runtime = await db.AiModelRuntime.AsNoTracking().SingleOrDefaultAsync(ct);
        var modelId = request.ModelId ?? runtime?.TranscriptionModelId;
        var profile = modelId is { } id ? await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) : null;
        var preset = presets.Resolve(profile?.AsrPresetId); var description = preset.Descriptor;
        if (profile is null) throw new DomainException(40001, "请选择带有预设的ASR模型");
        preset.ValidateModel(profile.Model);
        var endpoint = preset.NormalizeEndpoint(profile.BaseUrl);
        var operation = AiAsrPresetRegistry.OperationEndpoint(endpoint, description);
        if (request.Consent.ModelId != profile.Id || request.Consent.ModelRevision != profile.Revision ||
            request.Consent.PresetId != description.Id || request.Consent.PresetVersion != description.Version ||
            request.Consent.Endpoint != operation)
            throw new DomainException(40901, "ASR预设、模型或目标地址已变化，音频未发送，请刷新并重新核对");
        if (request.Language is null || !description.Languages.Contains(request.Language))
            throw new DomainException(40001, "语言不符合所选ASR预设");
        var expectedPrompt = AiAsrPromptTemplate.Normalize(profile.AsrPrompt).Snapshot(request.Language);
        var prompt = request.Prompt ?? expectedPrompt;
        if (prompt.Text != expectedPrompt.Text || prompt.Language != expectedPrompt.Language ||
            prompt.Sha256 != expectedPrompt.Sha256 || prompt.Revision != expectedPrompt.Revision ||
            prompt.TemplateSha256 != expectedPrompt.TemplateSha256 ||
            prompt.TemplateRevision != expectedPrompt.TemplateRevision)
            throw new DomainException(40901, "ASR提示词修订已变化，音频未发送，请刷新后重新核对");
        var audio = AiAsrMaterialService.Decode(request.Audio, description.Formats, description.MaxAudioBytes);
        if (noteAudioProvenance is not null &&
            (taskId is null || noteAudioProvenance.ProviderAudioFormat != audio.Format ||
             noteAudioProvenance.ProviderAudioSha256 != audio.Sha256))
            throw new DomainException(40901, "笔记 ASR 输入与固定音频审计格式或摘要不一致");
        var fingerprintInput = new { kind = "asr", request.ModelId, request.Language, request.Consent,
            prompt.Revision, promptSha256 = prompt.Sha256, audio.Name, audio.Format, audio.Sha256,
            size = audio.Bytes.Length };
        var fingerprintJson = noteAudioProvenance is null
            ? JsonSerializer.Serialize(fingerprintInput, Json)
            : JsonSerializer.Serialize(new { request = fingerprintInput, noteAudioProvenance }, Json);
        var fingerprint = Hash(fingerprintJson);
        await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var old = await FindAsync(owner, request.ClientRequestId, ct);
        AiRequestLogEntity? queuedReplay = null;
        if (old is { Status: "queued" } && taskId is { } queuedTaskId)
        {
            if (old.InputHash != fingerprint || old.Purpose != "ai.asr-call" ||
                old.SourceObjectType != "native-note-asr-task" ||
                old.SourceObjectId != queuedTaskId.ToString() ||
                dispatchScheduler is null || profile.ProviderConnectionId is null ||
                old.ProviderConnectionId != profile.ProviderConnectionId)
                throw new DomainException(40901, "排队中的ASR调用身份或固定输入已变化，未发送服务商");

            queuedReplay = await db.AiRequestLogs.SingleAsync(x =>
                x.Id == old.Id && x.UserId == owner, ct);
        }
        else if (old is not null) return await ReplayAsync(owner, old, fingerprint, ct);
        string? key = null; string? configurationError = null;
        if (runtime?.Enabled != true || !profile.Enabled ||
            (profile.Capabilities & AiModelCapabilityFlags.Transcription) == 0)
            configurationError = "SDK未启用，或该配置不是已启用的独立ASR模型";
        else
        {
            try { key = secrets.Unprotect(profile.ApiKeySecret); if (string.IsNullOrEmpty(key)) configurationError = "ASR凭据不可用，请重新保存"; }
            catch (Exception error) when (error is CryptographicException or FormatException) { configurationError = "ASR凭据无法读取，请重新保存"; }
        }
        var gateEntered = false;
        AiProviderDispatchLease? dispatchLease = null;
        var ownsDispatchLease = false;
        Guid? responseLogId = null;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var row = queuedReplay ?? new AiRequestLogEntity { UserId = owner, ClientRequestId = request.ClientRequestId, InputHash = fingerprint,
                Module = taskId is null ? "system" : "notes", Purpose = "ai.asr-call",
                SourceObjectType = taskId is null ? "ai-model" : "native-note-asr-task", SourceObjectId = (taskId ?? profile.Id).ToString(),
                Provider = description.Id, Model = profile.Model, ModelProfileId = profile.Id, ModelProfileName = profile.Name,
                ProviderConnectionId = profile.ProviderConnectionId,
                ModelRevision = profile.Revision, ModelEndpoint = operation, CorrelationId = Guid.NewGuid().ToString("N"),
                Status = configurationError is null
                    ? profile.ProviderConnectionId is not null && dispatchScheduler is not null ? "queued" : "running"
                    : "blocked", StartedAt = now,
                FinishedAt = configurationError is null ? null : now,
                ExecutionExpiresAt = configurationError is null &&
                    (profile.ProviderConnectionId is null || dispatchScheduler is null)
                    ? now.AddSeconds(profile.TimeoutSeconds + 60) : null,
                AttemptNumber = 1, MaxAttempts = 1,
                ErrorCode = configurationError is null ? null : "configuration_unavailable", ErrorMessage = configurationError };
            responseLogId = row.Id;
            AiCallAudioEntity storedAudio;
            if (queuedReplay is not null)
            {
                storedAudio = await db.AiCallAudio.SingleOrDefaultAsync(x => x.LogId == row.Id, ct)
                    ?? throw new DomainException(40901, "排队中的ASR调用缺少固定音频记录，未发送服务商");
                if (storedAudio.Format != audio.Format || storedAudio.SizeBytes != audio.Bytes.Length ||
                    storedAudio.Sha256 != audio.Sha256)
                    throw new DomainException(40901, "排队中的ASR调用音频快照已变化，未发送服务商");
            }
            else
            {
                storedAudio = AiAsrMaterialService.Describe(row.Id, audio);
                row.RequestMessagesJson = JsonSerializer.Serialize(new[] { new { kind = "audio-input", reference = $"pim-ai-audio:{storedAudio.Id:D}",
                    audio.Format, audio.Sha256, sizeBytes = audio.Bytes.Length, language = request.Language } }, Json);
                row.RequestPayloadJson = JsonSerializer.Serialize(new { recordFormat = "sdk-asr-v1", presetId = description.Id, presetVersion = description.Version,
                    model = profile.Model, endpoint = operation, language = request.Language,
                    promptRevision = prompt.Revision, promptSha256 = prompt.Sha256,
                    promptTemplateRevision = prompt.TemplateRevision, stream = false,
                    noteAudioProvenance }, Json);
                row.MetadataJson = Metadata(false, configurationError is null ? null : false, false, false, null, false);
                db.AiRequestLogs.Add(row); db.AiCallAudio.Add(storedAudio);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    db.Entry(row).State = EntityState.Detached; db.Entry(storedAudio).State = EntityState.Detached;
                    var winner = await FindAsync(owner, request.ClientRequestId, ct); if (winner is null) throw;
                    return await ReplayAsync(owner, winner, fingerprint, ct);
                }
            }
            if (configurationError is not null)
            {
                if (queuedReplay is not null && queuedReplay.ProviderConnectionId is { } queuedConnectionId)
                {
                    await dispatchScheduler!.CancelQueuedAsync(queuedConnectionId, queuedReplay.Id.ToString("N"));
                    row.Status = "blocked";
                    row.ErrorCode = "configuration_unavailable";
                    row.ErrorMessage = configurationError;
                    row.FinishedAt = DateTimeOffset.UtcNow;
                    row.MetadataJson = Metadata(false, false, false, false, null, false);
                    return await FinishAsync(row);
                }
                return Result(row, false);
            }
            if (profile.ProviderConnectionId is { } connectionId && dispatchScheduler is not null)
            {
                dispatchLease = await dispatchScheduler.AcquireAsync(connectionId, row.Id, row.Id.ToString("N"),
                    row.SourceObjectType + ":" + row.SourceObjectId, AiProviderDispatchKinds.Standard,
                    TimeSpan.FromSeconds(profile.TimeoutSeconds + 60), ct,
                    cancelQueuedOnCancellation: taskId is null);
                if (taskId is null)
                {
                    row.Status = "running";
                    row.ExecutionExpiresAt = DateTimeOffset.UtcNow.AddSeconds(profile.TimeoutSeconds + 60);
                    await db.SaveChangesAsync(ct);
                }
                else
                {
                    var startedAt = DateTimeOffset.UtcNow;
                    var claimed = 0;
                    if (db.Database.IsRelational())
                    {
                        claimed = await db.AiRequestLogs.Where(x => x.Id == row.Id && x.UserId == owner &&
                                x.Purpose == "ai.asr-call" && x.Status == "queued")
                            .ExecuteUpdateAsync(update => update
                                .SetProperty(x => x.Status, "running")
                                .SetProperty(x => x.ExecutionExpiresAt,
                                    startedAt.AddSeconds(profile.TimeoutSeconds + 60)), ct);
                    }
                    else if (row.Status == "queued")
                    {
                        claimed = 1;
                    }
                    if (claimed != 1)
                    {
                        var current = await FindAsync(owner, request.ClientRequestId, ct)
                            ?? throw new DomainException(40901, "ASR调用状态已变化，未发送服务商");
                        return await ReplayAsync(owner, current, fingerprint, ct);
                    }
                    row.Status = "running";
                    row.ExecutionExpiresAt = startedAt.AddSeconds(profile.TimeoutSeconds + 60);
                    if (!db.Database.IsRelational()) await db.SaveChangesAsync(ct);
                }
                ownsDispatchLease = true;
            }
            else if (!gate.TryEnter(asr: true))
            {
                row.Status = "blocked"; row.ErrorCode = "busy";
                row.ErrorMessage = "ASR并发已达上限，请稍后明确新建调用";
                row.MetadataJson = Metadata(false, false, false, false, null, false);
                return await FinishAsync(row);
            }
            if (dispatchLease is null) gateEntered = true;
            using var callerScope = AiProviderCircuitBreaker.EnterCallerScope(ct);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(profile.TimeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct);
            using var wire = new AiTextWireCapture(beforeProviderDispatch: beforeProviderDispatch)
            {
                BeforeFirstSend = () => AiPricingService.MarkSentAsync(db, row, DateTimeOffset.UtcNow, linked.Token)
            };
            AiResponseContentAudit.Configure(wire, responseContentStore, owner, row.Id, key);
            var prepared = false;
            var abortSource = "none";
            var outcomeKnown = false;
            int? upstreamStatus = null;
            double? reportedSeconds = null;
            string? parsedResponse = null;
            AiTextCallResultDto? result = null;
            try
            {
                if (noteAudioProvenance is null)
                    await materials.StoreForOwnerAsync(owner, storedAudio, audio, linked.Token);
                prepared = true;
                var connection = new AiModelConnection(endpoint, profile.Model, key!, profile.TimeoutSeconds,
                    profile.MaxOutputTokens);
                wire.SetAsrAudit(bytes => preset.AuditRequest(bytes, connection, audio, storedAudio.Id,
                        request.Language, prompt),
                    RequestBudgetBytes(description.MaxAudioBytes));
                var response = await preset.TranscribeAsync(connection, audio, request.Language, linked.Token, prompt);
                row.ResponseText = Safe(response.Text, key, out var redacted);
                parsedResponse = SafeJson(ValidJson(response.RawJson), key, out var rawRedacted);
                row.ResponseRawJson = parsedResponse;
                row.ContentRedacted = redacted || rawRedacted; row.FinishReason = response.FinishReason;
                row.PromptTokens = Count(response.InputTokens); row.CompletionTokens = Count(response.OutputTokens); row.TotalTokens = Count(response.TotalTokens);
                reportedSeconds = response.ReportedSeconds;
                if (response.FinishReason == "stop" && response.HasTranscript)
                {
                    row.Status = "succeeded";
                    outcomeKnown = true;
                }
                else
                {
                    row.Status = "incomplete";
                    row.ErrorCode = response.FinishReason is "length" or "max_tokens"
                        ? "output_limit_reached" : "incomplete_output";
                    row.ErrorMessage = row.ErrorCode == "output_limit_reached"
                        ? "ASR输出达到配置上限，转写可能被截断"
                        : "ASR未正常完成或缺少转写字段，请核对回复与结束原因";
                    abortSource = row.ErrorCode == "output_limit_reached" ? "output_limit" : "provider_incomplete";
                    outcomeKnown = true;
                }
            }

            catch (AiProviderSendRejectedException)
            {
                row.Status = "blocked";
                row.ErrorCode = "send_rejected";
                row.ErrorMessage = "处理状态已变化，本次未启动转写请求";
                abortSource = "request_rejected";
                outcomeKnown = true;
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    row.Status = request.ExplicitCancel
                        ? prepared ? "incomplete" : "cancelled"
                        : prepared ? "incomplete" : "failed";
                    row.ErrorCode = request.ExplicitCancel
                        ? prepared ? "user_cancelled_outcome_unknown" : "user_cancelled_before_send"
                        : prepared ? "caller_disconnect_outcome_unknown" : "caller_disconnect_before_send";
                    row.ErrorMessage = request.ExplicitCancel
                        ? prepared
                            ? "用户已明确取消，但服务商可能已开始处理，结果UNKNOWN；请核对调用记录"
                            : "用户已在发送服务商前取消，本次未调用模型"
                        : prepared
                            ? "调用连接已断开，但服务商可能已开始处理，结果UNKNOWN；改用异步ASR任务可避免网关等待"
                            : "调用连接在发送服务商前断开，本次未调用模型";
                    abortSource = request.ExplicitCancel ? "user_cancelled" : "caller_disconnect";
                    outcomeKnown = !prepared;
                }
                else
                {
                    row.Status = "timed_out";
                    row.ErrorCode = prepared ? "provider_timeout_outcome_unknown" : "worker_timeout_before_send";
                    row.ErrorMessage = prepared
                        ? "ASR上游请求超时，结果UNKNOWN，未自动重试"
                        : "音频保存超过执行时限，本次未调用模型";
                    abortSource = prepared ? "provider_timeout" : "worker_timeout";
                    outcomeKnown = !prepared;
                    if (prepared) upstreamStatus = 504;
                }
            }
            catch (AiAsrProviderHttpException error)
            {
                var timedOut = prepared && IsTimeoutStatus(error.StatusCode);
                row.Status = timedOut ? "timed_out" : "failed";
                row.ErrorCode = timedOut
                    ? "provider_timeout_outcome_unknown"
                    : "upstream_http_" + error.StatusCode;
                row.ErrorMessage = timedOut
                    ? "ASR上游请求超时，结果UNKNOWN，未自动重试"
                    : "ASR服务返回HTTP " + error.StatusCode + "，本次未自动重试";
                abortSource = timedOut ? "provider_timeout" : "upstream_http";
                outcomeKnown = !timedOut && IsDefinitiveClientStatus(error.StatusCode);
                upstreamStatus = error.StatusCode;
            }
            catch (ClientResultException error)
            {
                var timedOut = prepared && IsTimeoutStatus(error.Status);
                row.Status = timedOut ? "timed_out" : "failed";
                row.ErrorCode = timedOut
                    ? "provider_timeout_outcome_unknown"
                    : "upstream_http_" + error.Status;
                row.ErrorMessage = timedOut
                    ? "ASR上游请求超时，结果UNKNOWN，未自动重试"
                    : "ASR服务返回HTTP " + error.Status + "，本次未自动重试";
                abortSource = timedOut ? "provider_timeout" : "upstream_http";
                outcomeKnown = !timedOut && IsDefinitiveClientStatus(error.Status);
                upstreamStatus = error.Status;
            }
            catch (DomainException error)
            {
                var providerTimedOut = prepared && error.ErrorCode == 50401;
                row.Status = providerTimedOut ? "timed_out" : "failed";
                row.ErrorCode = providerTimedOut
                    ? "provider_timeout_outcome_unknown"
                    : prepared ? $"provider_{error.ErrorCode}" : "audio_prepare_failed";
                row.ErrorMessage = providerTimedOut
                    ? "ASR上游请求超时，结果UNKNOWN，未自动重试"
                    : prepared ? Safe(Clip(error.Message, 2000), key, out _)
                        : "音频未能保存，本次未发送模型，请检查文件来源";
                abortSource = providerTimedOut ? "provider_timeout" : prepared ? "provider_error" : "audio_storage";
                outcomeKnown = !prepared;
                if (providerTimedOut) upstreamStatus = 504;
            }
            catch (AiProviderCircuitOpenException error)
            {
                row.Status = "blocked";
                row.ErrorCode = "circuit_open";
                row.ErrorMessage = error.Message;
                abortSource = "circuit_breaker";
                outcomeKnown = true;
            }
            catch (Exception)
            {
                row.Status = "failed";
                row.ErrorCode = prepared ? "provider_error" : "audio_prepare_failed";
                row.ErrorMessage = prepared
                    ? "ASR连接或响应异常，结果未确认；本次未自动重试，请核对调用记录"
                    : "音频未能保存，本次未发送模型，请检查文件来源";
                abortSource = prepared ? "provider_error" : "audio_storage";
                outcomeKnown = !prepared;
            }
            finally
            {
                if (wire.RequestBody is { } sent)
                {
                    row.RequestPayloadJson = SafeJson(sent, key, out var redacted);
                    var messageRedacted = false;
                    try
                    {
                        using var json = JsonDocument.Parse(sent);
                        if (json.RootElement.ValueKind == JsonValueKind.Object &&
                            json.RootElement.TryGetProperty("messages", out var messages))
                            row.RequestMessagesJson = SafeJson(messages.GetRawText(), key, out messageRedacted);
                    }
                    catch (JsonException)
                    {
                        // Retain the full audited request if an adapter emits non-JSON.
                    }
                    row.ContentRedacted = row.ContentRedacted == true || redacted || messageRedacted;
                }
                if (wire.ResponseBody is { } received || parsedResponse is not null)
                {
                    string? wireJson = null;
                    if (wire.ResponseBody is { } responseBody)
                    {
                        wireJson = SafeJson(ValidJson(responseBody), key, out var responseRedacted);
                        row.ContentRedacted = row.ContentRedacted == true || responseRedacted;
                    }
                    row.ResponseRawJson = ComposeResponseAudit(parsedResponse, wireJson);
                }
                if (wire.RequestRejected)
                {
                    row.Status = "failed";
                    row.ErrorCode = "asr_request_mismatch";
                    row.ErrorMessage = "SDK请求与固定音频/模型/语言不一致，本次未发送";
                    abortSource = "request_rejected";
                    outcomeKnown = true;
                }
                if (wire.ResponseTooLarge)
                {
                    row.Status = "failed";
                    row.ErrorCode = "response_too_large";
                    row.ErrorMessage = $"ASR响应超过 {wire.ResponseLimitBytes} 字节的单次审计上限；已接收部分状态已记录";
                    abortSource = "response_too_large";
                    outcomeKnown = false;
                }
                if (wire.ProviderAttempted || parsedResponse is not null)
                    AiRequestBilling.Record(row, row.ResponseRawJson, MimoMultimodalResponseParser.EstimateAudioSeconds(audio));
                AiResponseContentAudit.ApplyToLog(row, wire);
                row.MetadataJson = Metadata(storedAudio.ObjectKey is not null, wire.ProviderAttempted || parsedResponse is not null, wire.RequestBody is not null,
                    wire.ResponseBodyComplete, reportedSeconds, wire.ResponseTooLarge,
                    abortSource, outcomeKnown, upstreamStatus, wire);
                result = await FinishAsync(row);
            }
            return result!;
        }
        finally
        {
            if (dispatchLease is not null && ownsDispatchLease)
                await dispatchScheduler!.ReleaseAsync(dispatchLease);
            if (gateEntered) gate.Exit(asr: true);
        }

        string Metadata(bool audioStored, bool? attempted, bool requestCaptured, bool responseComplete, double? seconds,
            bool tooLarge, string currentAbortSource = "none", bool currentOutcomeKnown = false,
            int? currentUpstreamStatus = null, AiTextWireCapture? wire = null) => JsonSerializer.Serialize(new {
            recordFormat = "sdk-asr-v1", asrPresetId = description.Id, asrPresetVersion = description.Version, language = request.Language,
            promptRevision = prompt.Revision, promptSha256 = prompt.Sha256,
            promptTemplateRevision = prompt.TemplateRevision, promptTemplateSha256 = prompt.TemplateSha256,
            audioEncoding = "sha256-reference", audioStored, providerAttempted = attempted,
            requestBodyCaptured = requestCaptured, responseBodyComplete = responseComplete,
            responseLimitBytes = wire?.ResponseLimitBytes, reportedAudioSeconds = seconds,
            responseTooLarge = tooLarge, responseStorageFailure = wire?.ResponseStorageFailed == true,
            responseStorageFailureKind = wire?.ResponseStorageFailureKind,
            responseContent = AiResponseContentAudit.Reference(wire, responseLogId ?? Guid.Empty),
            responseContentRedacted = wire?.ResponseContentRedacted == true,
            transportRetries = 0, destinationConsent = request.Consent,
            abortSource = currentAbortSource, outcomeKnown = currentOutcomeKnown,
            gatewayStatus = (int?)null, upstreamStatus = currentUpstreamStatus }, Json);
    }

    internal async Task CancelQueuedForOwnerAsync(Guid owner, Guid taskId, Guid requestId,
        CancellationToken ct)
    {
        if (dispatchScheduler is null) return;
        var row = await db.AiRequestLogs.AsNoTracking().SingleOrDefaultAsync(x =>
            x.UserId == owner && x.ClientRequestId == requestId && x.Purpose == "ai.asr-call" &&
            x.SourceObjectType == "native-note-asr-task" && x.SourceObjectId == taskId.ToString(), ct);
        if (row is not { Status: "queued", ProviderConnectionId: { } connectionId }) return;
        await dispatchScheduler.CancelQueuedAsync(connectionId, row.Id.ToString("N"));
    }

    private static long RequestBudgetBytes(int maxDecodedBytes) =>
        checked(4L * ((maxDecodedBytes + 2L) / 3L) + 1024L * 1024);

    private static bool IsTimeoutStatus(int status) => status is 408 or 504 or 524;

    private static bool IsDefinitiveClientStatus(int status) =>
        status is >= 400 and < 500 && !IsTimeoutStatus(status) && status != 429;

    internal static string ComposeResponseAudit(string? parsedJson, string? wireJson)
    {
        JsonNode? parsed = null;
        JsonNode? wire = null;
        try { parsed = parsedJson is null ? null : JsonNode.Parse(parsedJson); }
        catch (JsonException) { parsed = JsonValue.Create(parsedJson); }
        try { wire = wireJson is null ? null : JsonNode.Parse(wireJson); }
        catch (JsonException) { wire = JsonValue.Create(wireJson); }
        var same = parsed is not null && wire is not null && JsonNode.DeepEquals(parsed, wire);
        var upstreamIncluded = parsed is JsonObject obj && obj.ContainsKey("upstream");
        var sources = new JsonObject
        {
            ["parsed"] = parsedJson is null ? "none" : "preset-parser",
            ["raw"] = wireJson is null ? "none"
                : same ? "same-as-parsed"
                : upstreamIncluded ? "parsed.upstream"
                : "http-wire"
        };
        return JsonSerializer.Serialize(new
        {
            recordFormat = "asr-call-response-v1",
            parsed,
            raw = same || upstreamIncluded ? null : wire,
            sources
        }, Json);
    }

    private static string Clip(string value, int max) =>
        value.Length <= max ? value : value[..max];
    public async Task<AiTextCallResultDto> GetAsync(Guid requestId, CancellationToken ct)
    {
        var owner = currentUser.UserId ?? throw new DomainException(1002, "请先登录"); await AiCallRecovery.RecoverExpiredAsync(db, ct);
        var row = await FindAsync(owner, requestId, ct);
        if (row is null || row.Purpose != "ai.asr-call") throw new DomainException(40401, "尚未找到本次ASR记录");
        return Result(row, true, await PreferredObservationAsync(owner, row.Id, ct));
    }
    private Task<AiAsrTransportObservationEntity?> PreferredObservationAsync(Guid owner, Guid logId,
        CancellationToken ct) => db.AiAsrTransportObservations.AsNoTracking()
        .Where(x => x.OwnerId == owner && x.LogId == logId)
        .OrderByDescending(x => x.Source == "client_http_response")
        .ThenByDescending(x => x.ObservedAt)
        .FirstOrDefaultAsync(ct);
    private Task<AiRequestLogEntity?> FindAsync(Guid owner, Guid id, CancellationToken ct) => db.AiRequestLogs.AsNoTracking()
        .SingleOrDefaultAsync(x => x.UserId == owner && x.ClientRequestId == id, ct);
    private async Task<AiTextCallResultDto> ReplayAsync(Guid owner, AiRequestLogEntity row,
        string fingerprint, CancellationToken ct)
    {
        if (row.InputHash != fingerprint || row.Purpose != "ai.asr-call")
            throw new DomainException(40901, "请求标识已绑定另一份输入，原记录保留");
        return Result(row, true, await PreferredObservationAsync(owner, row.Id, ct));
    }
    private async Task<AiAsrUrlCallResultDto> UrlReplayAsync(Guid owner, AiRequestLogEntity row,
        string fingerprint, CancellationToken ct)
    {
        if (row.InputHash != fingerprint || row.Purpose != "ai.asr-url-call")
            throw new DomainException(40901, "请求标识已绑定另一份输入，原记录保留");
        return UrlResult(row, true, await PreferredObservationAsync(owner, row.Id, ct));
    }
    private static AiAsrUrlCallResultDto UrlResult(AiRequestLogEntity row, bool replayed,
        AiAsrTransportObservationEntity? observation = null)
    {
        var result = Result(row, replayed, observation);
        string? origin = null;
        string? sha256 = null;
        var warning = "url-preflight-not-provider-verified";
        try
        {
            using var json = JsonDocument.Parse(row.MetadataJson);
            var root = json.RootElement;
            if (root.TryGetProperty("sourceOrigin", out var originValue) &&
                originValue.ValueKind == JsonValueKind.String)
                origin = originValue.GetString();
            if (root.TryGetProperty("urlPreflightSha256", out var shaValue) &&
                shaValue.ValueKind == JsonValueKind.String)
                sha256 = shaValue.GetString();
            if (root.TryGetProperty("urlIntegrityWarning", out var warningValue) &&
                warningValue.ValueKind == JsonValueKind.String)
                warning = warningValue.GetString() ?? warning;
        }
        catch (JsonException) { }
        return new(result.LogId, result.Status, result.ResponseText, result.ErrorMessage,
            result.Replayed, origin, sha256, sha256 is not null, false, warning,
            result.Diagnostics);
    }
    private async Task<AiAsrUrlCallResultDto> FinishUrlAsync(AiRequestLogEntity row)
    {
        var now = DateTimeOffset.UtcNow;
        row.FinishedAt = now;
        row.DurationMs = (long)(row.FinishedAt.Value - row.StartedAt).TotalMilliseconds;
        row.OutputChars = row.ResponseText?.Length ?? 0;
        row.OutputHash = Hash(row.ResponseText ?? row.ResponseRawJson);
        var activeStatus = db.Entry(row).OriginalValues.GetValue<string>(nameof(AiRequestLogEntity.Status));
        var activeExpiry = db.Entry(row).OriginalValues.GetValue<DateTimeOffset?>(
            nameof(AiRequestLogEntity.ExecutionExpiresAt));
        if (db.Database.IsRelational())
        {
            // CAS on the exact durable placeholder. Recovery may have changed running -> incomplete
            // while this request was waiting for the provider; a late response must not overwrite it.
            await db.AiRequestLogs
                .Where(x => x.Id == row.Id && x.UserId == row.UserId &&
                    x.ClientRequestId == row.ClientRequestId && x.InputHash == row.InputHash &&
                    x.Status == "running" && x.ExecutionExpiresAt > now)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(x => x.Status, row.Status)
                    .SetProperty(x => x.ResponseText, row.ResponseText)
                    .SetProperty(x => x.ResponseRawJson, row.ResponseRawJson)
                    .SetProperty(x => x.ContentRedacted, row.ContentRedacted)
                    .SetProperty(x => x.FinishReason, row.FinishReason)
                    .SetProperty(x => x.PromptTokens, row.PromptTokens)
                    .SetProperty(x => x.CompletionTokens, row.CompletionTokens)
                    .SetProperty(x => x.TotalTokens, row.TotalTokens)
                    .SetProperty(x => x.BillingJson, row.BillingJson)
                    .SetProperty(x => x.ReminderPendingId, row.ReminderPendingId)
                    .SetProperty(x => x.ErrorCode, row.ErrorCode)
                    .SetProperty(x => x.ErrorMessage, row.ErrorMessage)
                    .SetProperty(x => x.FinishedAt, row.FinishedAt)
                    .SetProperty(x => x.DurationMs, row.DurationMs)
                    .SetProperty(x => x.OutputChars, row.OutputChars)
                    .SetProperty(x => x.OutputHash, row.OutputHash)
                    .SetProperty(x => x.MetadataJson, row.MetadataJson));
            db.Entry(row).State = EntityState.Detached;
            var current = await db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == row.Id);
            await EvaluateReminderAsync(current);
            return UrlResult(current, false);
        }
        if (activeStatus != "running" || activeExpiry is null || activeExpiry <= now)
        {
            db.Entry(row).State = EntityState.Detached;
            var current = await db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == row.Id);
            await EvaluateReminderAsync(current);
            return UrlResult(current, false);
        }
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await db.SaveChangesAsync(budget.Token); }
        catch (Exception error) when (error is DbUpdateException or OperationCanceledException)
        {
            throw new DomainException(50301, "URL ASR结果记录未能确认保存；请先核对记录，不要自动重发");
        }
        await EvaluateReminderAsync(row);
        return UrlResult(row, false);
    }

    private async Task EvaluateReminderAsync(AiRequestLogEntity row)
    {
        if (usageLimits is not null) await usageLimits.EvaluateReceiptAsync(row);
    }
    private static string SanitizeRemotePayload(string value, AiAsrInput? audio, string? credential, out bool redacted)
    {
        var safeValue = SafeJson(value, credential, out var credentialRedacted);
        redacted = credentialRedacted;
        if (audio?.RemoteUrl is not { } remoteUrl ||
            !Uri.TryCreate(remoteUrl, UriKind.Absolute, out _)) return safeValue;
        var safePayload = AiResponseContentAudit.SanitizeRemoteJsonPayload(safeValue, remoteUrl,
            out var remoteRedacted);
        redacted |= remoteRedacted;
        return safePayload;
    }
    private string UrlResponseAudit(AiRequestLogEntity row) => JsonSerializer.Serialize(new
    {
        recordFormat = "sdk-asr-url-response-v1",
        text = row.ResponseText,
        finishReason = row.FinishReason,
        usage = new
        {
            promptTokens = row.PromptTokens,
            completionTokens = row.CompletionTokens,
            totalTokens = row.TotalTokens
        },
        status = row.Status,
        errorCode = row.ErrorCode,
        providerWireBodyPersisted = false
    }, Json);
    private static string? NormalizeExpectedSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim().ToLowerInvariant();
        if (!AiAsrUrlAudioRequest.IsSha256(normalized))
            throw new DomainException(40001, "URL音频期望SHA-256必须是64位十六进制");
        return normalized;
    }
    private static string SafeUrlFinishReason(string? value) => value switch
    {
        "stop" => "stop",
        MimoMultimodalResponseParser.EmptyFinishReason => MimoMultimodalResponseParser.EmptyFinishReason,
        MimoMultimodalResponseParser.RepetitionFinishReason => MimoMultimodalResponseParser.RepetitionFinishReason,
        MimoMultimodalResponseParser.TruncationFinishReason => MimoMultimodalResponseParser.TruncationFinishReason,
        MimoMultimodalResponseParser.MissingFinishReason => MimoMultimodalResponseParser.MissingFinishReason,
        _ => "incomplete"
    };
    private async Task<AiTextCallResultDto> FinishAsync(AiRequestLogEntity row)
    {
        row.FinishedAt = DateTimeOffset.UtcNow; row.DurationMs = (long)(row.FinishedAt.Value - row.StartedAt).TotalMilliseconds;
        row.OutputChars = row.ResponseText?.Length ?? 0; row.OutputHash = Hash(row.ResponseText ?? row.ResponseRawJson);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await db.SaveChangesAsync(budget.Token); }
        catch (Exception error) when (error is DbUpdateException or OperationCanceledException)
        { throw new DomainException(50301, "ASR结果记录未能确认保存；请先核对记录，不要自动重发"); }
        await EvaluateReminderAsync(row);
        return Result(row, false);
    }
}
