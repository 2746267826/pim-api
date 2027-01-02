using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Secrets;
using Xunit;

namespace Pim.UnitTests.Ai;

public sealed class AiSdkTextCallTests : IDisposable
{
    private const string Key = "isolated-fixture-key";
    private readonly DbContextOptions<PimDbContext> _options = new DbContextOptionsBuilder<PimDbContext>()
        .UseInMemoryDatabase("ai-sdk-" + Guid.NewGuid()).Options;
    private readonly PimDbContext _db;
    private readonly ISecretProtector _secrets = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
    private readonly Owner _owner = new();
    private readonly Wire _wire = new();
    private readonly AiTextCallGate _gate = new();
    private AiModelSettingsService Settings => new(_db, _secrets);
    private AiUsageLimitService UsageLimits => new(_db, _owner);
    private AiTextCallService Caller => new(_db, _secrets, new AiProfileChatClientFactory(_wire), _owner, _gate);
    private AiTextCallService LimitedCaller => new(_db, _secrets, new AiProfileChatClientFactory(_wire),
        _owner, _gate, usageLimits: UsageLimits);
    private AiTextCallService RecoveryCaller => new(_db, _secrets, new AiProfileChatClientFactory(_wire),
        _owner, _gate, dispatchScheduler: new AiProviderDispatchScheduler(_options, _owner));

    public AiSdkTextCallTests() => _db = new(_options);
    private async Task<AiModelDto> Model(int timeout = 60, AiModelCapability[]? capabilities = null,
        bool withProviderConnection = false)
    {
        var settings = withProviderConnection
            ? new AiModelSettingsService(_db, _secrets, usageLimits: UsageLimits)
            : Settings;
        return await settings.SaveAsync(null, new("模型" + Guid.NewGuid().ToString("N"),
            "https://fixture.invalid/v1", "fixture-model", true,
            capabilities ?? [AiModelCapability.Text], timeout, 123, Key), default);
    }
    private async Task Enable(AiModelDto model)
    {
        var current = await Settings.GetSettingsAsync(default);
        await Settings.SaveSettingsAsync(new(current.Revision, true, model.Id, null, null), default);
    }
    private async Task EnsureOwnerAsync()
    {
        var owner = _owner.UserId!.Value;
        if (await _db.Users.AsNoTracking().AnyAsync(x => x.Id == owner)) return;
        _db.Users.Add(new UserEntity { Id = owner, Username = "synthetic-audio-owner",
            Email = "synthetic-audio@example.invalid", Role = "admin" });
        await _db.SaveChangesAsync();
    }
    private AiTextCallRequest Request(string prompt = "你好\npassword=ordinary-user-data", Guid? model = null) =>
        new(Guid.NewGuid(), _owner.UserId!.Value, prompt, "请完整回答\n不要丢弃上下文", model);

    [Fact]
    public async Task SettingsEncryptKeysRetainBlankEditSecretsAndRejectStaleOrReferencedMutations()
    {
        var model = await Model(capabilities: [AiModelCapability.Text, AiModelCapability.Vision]);
        var row = await _db.AiModelProfiles.AsNoTracking().SingleAsync();
        Assert.NotEqual(Key, row.ApiKeySecret); Assert.Equal(Key, _secrets.Unprotect(row.ApiKeySecret));
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(model)); Assert.True(model.HasApiKey);
        var updated = await Settings.SaveAsync(model.Id, new("改名", model.BaseUrl, model.Model, true,
            model.Capabilities, 10, 456, null, model.Revision), default);
        Assert.NotEqual(model.Revision, updated.Revision);
        Assert.Equal(Key, _secrets.Unprotect((await _db.AiModelProfiles.AsNoTracking().SingleAsync()).ApiKeySecret));
        var stale = await Assert.ThrowsAsync<DomainException>(() => Settings.SaveAsync(model.Id,
            new("旧稿", model.BaseUrl, model.Model, true, model.Capabilities, 10, 123, null, model.Revision), default));
        Assert.Equal(40901, stale.ErrorCode);
        var config = await Settings.GetSettingsAsync(default);
        config = await Settings.SaveSettingsAsync(new(config.Revision, true, model.Id, model.Id, null), default);
        await Assert.ThrowsAsync<DomainException>(() => Settings.DeleteAsync(model.Id, updated.Revision, default));
        await Assert.ThrowsAsync<DomainException>(() => Settings.SaveSettingsAsync(new(Guid.Empty, false, null, null, null), default));
        await Settings.SaveSettingsAsync(new(config.Revision, false, null, null, null), default);
        await Settings.DeleteAsync(model.Id, updated.Revision, default);
        Assert.Empty(await Settings.ListAsync(default));
    }

    [Fact]
    public async Task SdkCanBeTurnedOffAfterItsDefaultProfileIsDisabled()
    {
        var model = await Model(); await Enable(model);
        await Settings.SaveAsync(model.Id, new(model.Name, model.BaseUrl, model.Model, false,
            model.Capabilities, model.TimeoutSeconds, model.MaxOutputTokens, null, model.Revision), default);
        var config = await Settings.GetSettingsAsync(default);

        var disabled = await Settings.SaveSettingsAsync(new(config.Revision, false, model.Id, null, null), default);

        Assert.False(disabled.Enabled); Assert.Equal(model.Id, disabled.TextModelId);
        var blocked = await Caller.CallAsync(Request(), default);
        Assert.Equal(AiRequestStatus.Blocked, blocked.Status); Assert.Equal(0, _wire.Calls);
        await Assert.ThrowsAsync<DomainException>(() => Settings.SaveSettingsAsync(
            new(disabled.Revision, true, model.Id, null, null), default));
    }

    [Fact]
    public async Task PurposeDefaultsPreserveOmittedFieldsAndClearOnEmptyGuid()
    {
        var model = await Model(capabilities: [AiModelCapability.Text, AiModelCapability.AudioUnderstanding]);
        var config = await Settings.GetSettingsAsync(default);
        config = await Settings.SaveSettingsAsync(new(config.Revision, true, model.Id, null, null)
        {
            NoteOrganizationModelId = model.Id,
            NoteTodoModelId = model.Id
        }, default);
        Assert.Equal(model.Id, config.NoteOrganizationModelId);
        Assert.Equal(model.Id, config.NoteTodoModelId);

        var preserved = await Settings.SaveSettingsAsync(
            new(config.Revision, true, model.Id, null, null), default);

        Assert.Equal(model.Id, preserved.NoteOrganizationModelId);
        Assert.Equal(model.Id, preserved.NoteTodoModelId);
        Assert.Null(preserved.CalendarPlanningModelId);

        var cleared = await Settings.SaveSettingsAsync(new(preserved.Revision, true, model.Id, null, null)
        {
            NoteOrganizationModelId = Guid.Empty,
            NoteTodoModelId = null,
            CalendarPlanningModelId = Guid.Empty
        }, default);

        Assert.Null(cleared.NoteOrganizationModelId);
        Assert.Null(cleared.NoteTodoModelId);
        Assert.Null(cleared.CalendarPlanningModelId);
    }

    [Fact]
    public async Task NoteOrganizationDefaultRequiresTextAndAudioUnderstanding()
    {
        var textOnly = await Model();
        var config = await Settings.GetSettingsAsync(default);

        var rejected = await Assert.ThrowsAsync<DomainException>(() => Settings.SaveSettingsAsync(
            new(config.Revision, true, textOnly.Id, null, null)
            { NoteOrganizationModelId = textOnly.Id }, default));

        Assert.Equal(40001, rejected.ErrorCode);
        var audioUnderstanding = await Model(capabilities: [AiModelCapability.Text, AiModelCapability.AudioUnderstanding]);
        config = await Settings.GetSettingsAsync(default);
        var saved = await Settings.SaveSettingsAsync(
            new(config.Revision, true, textOnly.Id, null, null)
            { NoteOrganizationModelId = audioUnderstanding.Id }, default);

        Assert.Equal(audioUnderstanding.Id, saved.NoteOrganizationModelId);
    }

    [Fact]
    public async Task EditingNoteOrganizationDefaultCannotRemoveAudioUnderstanding()
    {
        var model = await Model(capabilities: [AiModelCapability.Text, AiModelCapability.AudioUnderstanding]);
        var config = await Settings.GetSettingsAsync(default);
        await Settings.SaveSettingsAsync(new(config.Revision, true, model.Id, null, null)
        { NoteOrganizationModelId = model.Id }, default);

        var current = await _db.AiModelProfiles.AsNoTracking().SingleAsync(x => x.Id == model.Id);
        var rejected = await Assert.ThrowsAsync<DomainException>(() => Settings.SaveAsync(model.Id,
            new(model.Name, model.BaseUrl, model.Model, true, [AiModelCapability.Text], model.TimeoutSeconds,
                model.MaxOutputTokens, null, current.Revision), default));

        Assert.Equal(40001, rejected.ErrorCode);
    }

    [Fact]
    public async Task LegacyNoteOrganizationDefaultCanBeReadAndClearedWhileUnrelatedSettingsRemainEditable()
    {
        var textOnly = await Model();
        var config = await Settings.GetSettingsAsync(default);
        config = await Settings.SaveSettingsAsync(new(config.Revision, true, textOnly.Id, null, null), default);
        var runtime = await _db.AiModelRuntime.SingleAsync();
        runtime.NoteOrganizationModelId = textOnly.Id;
        await _db.SaveChangesAsync();

        var legacy = await Settings.GetSettingsAsync(default);
        Assert.Equal(textOnly.Id, legacy.NoteOrganizationModelId);

        var unrelatedSave = await Settings.SaveSettingsAsync(
            new(legacy.Revision, true, textOnly.Id, null, null), default);
        Assert.Equal(textOnly.Id, unrelatedSave.NoteOrganizationModelId);

        var cleared = await Settings.SaveSettingsAsync(new(unrelatedSave.Revision, true, textOnly.Id, null, null)
        { NoteOrganizationModelId = Guid.Empty }, default);
        Assert.Null(cleared.NoteOrganizationModelId);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:pass@example.com/v1")]
    [InlineData("https://example.com/v1?api_key=credential")]
    [InlineData("https://example.com/v1#fragment")]
    public void EndpointsNeverAcceptCredentialUrlsOrNonHttpSchemes(string url) =>
        Assert.Throws<DomainException>(() => AiModelSettingsService.Endpoint(url));

    [Fact]
    public async Task RealSdkSerializesExactMessagesAndReplyUsageThenReplaysWithoutAnotherProviderAttempt()
    {
        var model = await Model(); await Enable(model); var request = Request();
        var result = await Caller.CallAsync(request, default);
        Assert.Equal(AiRequestStatus.Succeeded, result.Status); Assert.Equal(Wire.Reply, result.ResponseText);
        Assert.Equal(1, _wire.Calls);
        using var sent = JsonDocument.Parse(_wire.Requests.Single());
        Assert.Equal("fixture-model", sent.RootElement.GetProperty("model").GetString());
        var sentMessages = sent.RootElement.GetProperty("messages");
        Assert.Equal(request.SystemPrompt, sentMessages[0].GetProperty("content").GetString());
        Assert.Equal(request.Prompt, sentMessages[1].GetProperty("content").GetString());
        Assert.EndsWith("/v1/chat/completions", _wire.LastUrl);
        Assert.Equal("Bearer " + Key, _wire.Authorization);
        var log = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        using var saved = JsonDocument.Parse(log.RequestMessagesJson);
        Assert.Equal(request.Prompt, saved.RootElement[1].GetProperty("content").GetString());
        Assert.Equal(request.SystemPrompt, saved.RootElement[0].GetProperty("content").GetString());
        Assert.Contains("password=ordinary-user-data", log.ResponseText);
        Assert.Equal(7, log.PromptTokens); Assert.Equal(11, log.CompletionTokens); Assert.Equal(18, log.TotalTokens);
        Assert.Equal(model.Id, log.ModelProfileId); Assert.Equal(model.Revision, log.ModelRevision);
        Assert.False(log.ContentRedacted); Assert.Null(log.EstimatedCost); Assert.Null(log.Currency);
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(log));
        var replayed = await Caller.CallAsync(request, default);
        Assert.True(replayed.Replayed); Assert.Equal(result.LogId, replayed.LogId); Assert.Equal(1, _wire.Calls);
        var conflict = await Assert.ThrowsAsync<DomainException>(() => Caller.CallAsync(request with { Prompt = "另一份输入" }, default));
        Assert.Equal(40901, conflict.ErrorCode); Assert.Equal(1, _wire.Calls);
        Assert.Equal(result.LogId, (await Caller.GetAsync(request.ClientRequestId, default)).LogId);
    }

    [Fact]
    public async Task UsageLimitReachedStillAllowsTextProvider()
    {
        var settings = new AiModelSettingsService(_db, _secrets, usageLimits: UsageLimits);
        var model = await settings.SaveAsync(null, new("限额文字模型", "https://fixture.invalid/v1",
            "fixture-model", true, [AiModelCapability.Text], 60, 123, Key), default);
        var profile = await _db.AiModelProfiles.AsNoTracking().SingleAsync(x => x.Id == model.Id);
        var limit = await UsageLimits.GetRuleAsync(profile.ProviderConnectionId!.Value, default);
        await UsageLimits.SaveRuleAsync(profile.ProviderConnectionId.Value,
            new(limit.Revision, true, AiUsageLimitPeriods.Month, 80, 100, null, null,
                "Asia/Shanghai"), default);
        _db.AiRequestLogs.Add(new Pim.Infrastructure.Data.Entities.AiRequestLogEntity
        {
            UserId = _owner.UserId,
            Purpose = "ai.text-call",
            ProviderConnectionId = profile.ProviderConnectionId,
            Status = "succeeded",
            StartedAt = DateTimeOffset.UtcNow,
            InitiatedAt = DateTimeOffset.UtcNow,
            CorrelationId = Guid.NewGuid().ToString("N"),
            MetadataJson = """{"providerAttempted":true}""",
            TotalTokens = 100
        });
        await _db.SaveChangesAsync();
        var current = await settings.GetSettingsAsync(default);
        await settings.SaveSettingsAsync(new(current.Revision, true, model.Id, null, null), default);

        var result = await LimitedCaller.CallAsync(Request(model: model.Id), default);

        Assert.Equal(AiRequestStatus.Succeeded, result.Status);
        Assert.Equal(1, _wire.Calls);
        Assert.Equal(model.Id, (await _db.AiRequestLogs.AsNoTracking()
            .SingleAsync(x => x.Id == result.LogId)).ModelProfileId);
        Assert.Equal(AiUsageLimitLevels.Reached,
            Assert.Single(await UsageLimits.ListRemindersAsync(profile.ProviderConnectionId, false, 50, default)).Level);
    }

    [Fact]
    public async Task CredentialEchoIsMarkedAndHiddenWhileOrdinaryUserContentStaysIntact()
    {
        var model = await Model(); await Enable(model);
        _wire.ResponseText = Wire.Reply + " " + Key;
        var result = await Caller.CallAsync(Request("ordinary password=123; " + Key), default);
        var row = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.True(row.ContentRedacted); Assert.DoesNotContain(Key, JsonSerializer.Serialize(row));
        Assert.Contains("password=123", row.RequestMessagesJson);
        Assert.Contains("[REDACTED_CREDENTIAL]", result.ResponseText);
        using var valid = JsonDocument.Parse(row.ResponseRawJson);
        Assert.Equal("[REDACTED_CREDENTIAL]", valid.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()!.Split(' ')[^1]);
    }

    [Fact]
    public async Task Upstream429HasOneAttemptAndKeepsActualErrorBodyWithoutCredentials()
    {
        var model = await Model(); await Enable(model); _wire.Status = HttpStatusCode.TooManyRequests;
        _wire.Error = JsonSerializer.Serialize(new { error = new { message = "busy; " + Key, code = "rate_limit" } });
        var result = await Caller.CallAsync(Request(), default);
        Assert.Equal(AiRequestStatus.Failed, result.Status); Assert.Equal(1, _wire.Calls);
        var row = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal("upstream_http_429", row.ErrorCode); Assert.Contains("rate_limit", row.ResponseRawJson);
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(row));
    }

    [Fact]
    public async Task InvalidJsonReplyIsRetainedAndOversizedResponseFailsExplicitly()
    {
        var model = await Model(); await Enable(model);
        _wire.RawBody = "not-json:这是实际错误回复";
        Assert.Equal(AiRequestStatus.Failed, (await Caller.CallAsync(Request(), default)).Status);
        var first = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        using var body = JsonDocument.Parse(first.ResponseRawJson);
        Assert.Equal(_wire.RawBody, body.RootElement.GetProperty("body").GetString());
        _wire.RawBody = new string('x', AiTextResponseLimitHandler.MaxBytes + 1);
        var tooLarge = await Caller.CallAsync(Request(), default);
        var stored = await _db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == tooLarge.LogId);
        Assert.Equal(AiRequestStatus.Failed, tooLarge.Status); Assert.Equal("response_too_large", stored.ErrorCode);
        using var partial = JsonDocument.Parse(stored.ResponseRawJson);
        Assert.Equal(AiTextResponseLimitHandler.MaxBytes,
            partial.RootElement.GetProperty("body").GetString()!.Length);
        using var metadata = JsonDocument.Parse(stored.MetadataJson);
        Assert.False(metadata.RootElement.GetProperty("responseBodyComplete").GetBoolean());
        Assert.True(metadata.RootElement.GetProperty("responseTooLarge").GetBoolean());
    }

    [Fact]
    public async Task TruncatedOrMissingFinishReasonIsNotReportedAsCompleteAndMissingUsageRemainsUnknown()
    {
        var model = await Model(); await Enable(model); _wire.Finish = "length"; _wire.IncludeUsage = false;
        var result = await Caller.CallAsync(Request(), default);
        Assert.Equal(AiRequestStatus.Incomplete, result.Status); Assert.Equal(Wire.Reply, result.ResponseText);
        var row = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.Equal("length", row.FinishReason); Assert.Null(row.PromptTokens); Assert.Null(row.TotalTokens);
        var usage = await new AiUsageService(_db).GetUsageSummaryAsync(null, null);
        Assert.Equal(1, usage.FailureCount); Assert.Equal(1, usage.UnknownTokenUsageCount);
        Assert.Equal(0, usage.KnownCostRequestCount);
    }

    [Fact]
    public async Task CancellationAndTimeoutPersistDifferentOutcomes()
    {
        var model = await Model(1); await Enable(model); _wire.WaitForCancellation = true;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        Assert.Equal(AiRequestStatus.Incomplete, (await Caller.CallAsync(Request(), cancel.Token)).Status);
        Assert.Equal(AiRequestStatus.TimedOut, (await Caller.CallAsync(Request(), default)).Status);
        var rows = await _db.AiRequestLogs.AsNoTracking().ToListAsync();
        Assert.Contains(rows, r => r.Status == "incomplete"); Assert.Contains(rows, r => r.Status == "timed_out");
        Assert.All(rows, r => Assert.NotNull(r.FinishedAt));
    }

    [Fact]
    public async Task AudioContextSendsExactSliceAndStoresOnlyServerReferences()
    {
        var model = await Model(capabilities: [AiModelCapability.Text,
            AiModelCapability.AudioUnderstanding]); await Enable(model); await EnsureOwnerAsync();
        var bytes = Wave(160);
        var sourceSha = Digest([9, 8, 7]);
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var audio = new AiAudioContextInput("recording-fixture.wav", "audio/wav",
            sourceSha, Digest(bytes), bytes.Length, _owner.UserId!.Value, noteId, versionId,
            Guid.NewGuid(), 1, 1, 5, 0, 160, "recordings/fixture.wav", bytes);
        var request = new AiTextCallRequest(Guid.NewGuid(), _owner.UserId!.Value,
            "整理固定材料\napi_key=" + Key, ModelId: model.Id);
        var consent = new AiVisionDestinationConsent(model.Id, model.Revision, model.BaseUrl, true);

        var result = await Caller.CallWithAudioForOwnerAsync(_owner.UserId!.Value, request, [audio],
            consent, "native-note-derived-task", "synthetic-task",
            "note.derived.record-synthesis", default);

        Assert.Equal(AiRequestStatus.Succeeded, result.Status);
        Assert.Equal(1, _wire.Calls);
        using var sent = JsonDocument.Parse(_wire.Requests.Single());
        var content = sent.RootElement.GetProperty("messages")[
            sent.RootElement.GetProperty("messages").GetArrayLength() - 1].GetProperty("content");
        var input = content.EnumerateArray().Single(x => x.GetProperty("type").GetString() == "input_audio")
            .GetProperty("input_audio");
        var data = input.GetProperty("data").GetString();
        Assert.True(data == Convert.ToBase64String(bytes) ||
            data == "data:audio/wav;base64," + Convert.ToBase64String(bytes));

        var log = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.DoesNotContain(Convert.ToBase64String(bytes), log.RequestMessagesJson);
        Assert.Contains("pim-ai-audio:00001", log.RequestMessagesJson);
        Assert.True(log.ContentRedacted);
        Assert.DoesNotContain(Key, log.RequestMessagesJson);
        using var metadata = JsonDocument.Parse(log.MetadataJson);
        Assert.Equal(1, metadata.RootElement.GetProperty("audioInputsReferenced").GetInt32());
        Assert.Equal(sourceSha, metadata.RootElement.GetProperty("audioInputsSha256")[0].GetString());
        Assert.Equal("sha256-reference", metadata.RootElement.GetProperty("audioEncoding").GetString());
        Assert.Equal(_owner.UserId!.Value,
            metadata.RootElement.GetProperty("audioContextOwnerId").GetGuid());
        Assert.Equal(noteId, metadata.RootElement.GetProperty("audioContextNoteId").GetGuid());
        Assert.Equal(versionId,
            metadata.RootElement.GetProperty("audioContextSourceVersionId").GetGuid());

        var replay = await Caller.CallWithAudioForOwnerAsync(_owner.UserId!.Value, request, [audio],
            consent, "native-note-derived-task", "synthetic-task",
            "note.derived.record-synthesis", default);
        Assert.True(replay.Replayed);
        Assert.Equal(1, _wire.Calls);
        var changed = audio with
        {
            Bytes = Wave(161),
            SizeBytes = Wave(161).Length,
            Sha256 = Digest(Wave(161))
        };
        var conflict = await Assert.ThrowsAsync<DomainException>(() =>
            Caller.CallWithAudioForOwnerAsync(_owner.UserId!.Value, request, [changed], consent,
                "native-note-derived-task", "synthetic-task",
                "note.derived.record-synthesis", default));
        Assert.Equal(40901, conflict.ErrorCode);
        Assert.Equal(1, _wire.Calls);
    }

    [Fact]
    public async Task AudioEstimateIsAddedToSharedContextBeforeProviderDispatch()
    {
        var model = await Model(capabilities: [AiModelCapability.Text,
            AiModelCapability.AudioUnderstanding], withProviderConnection: true);
        await Enable(model);
        await EnsureOwnerAsync();
        var bytes = Wave(160);
        var audio = new AiAudioContextInput("recording-fixture.wav", "audio/wav",
            Digest([1, 2, 3]), Digest(bytes), bytes.Length, _owner.UserId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, 1, 0, 0, 160,
            "recordings/fixture.wav", bytes);
        const string prompt = "tiny";
        var request = new AiTextCallRequest(Guid.NewGuid(), _owner.UserId!.Value,
            prompt, ModelId: model.Id);
        var consent = new AiVisionDestinationConsent(model.Id, model.Revision,
            model.BaseUrl, true);
        var capabilities = new AiModelInputCapabilityDto("documented", [], null,
            ["audio/wav"], 50_000_000, 2 * 1024 * 1024, 64 * 1024 * 1024,
            Encoding.UTF8.GetByteCount(prompt) + model.MaxOutputTokens,
            model.MaxOutputTokens, "max_completion_tokens",
            AiModelTextTokenEstimator.SyntheticUtf8ByteCountVersion, [],
            AudioTokenEstimatorId: AiModelAudioTokenEstimator.SyntheticKilobyteCountVersion,
            EffectiveOutputTokens: model.MaxOutputTokens, AudioInputTransport: "base64");

        var result = await RecoveryCaller.CallWithAudioForOwnerAsync(_owner.UserId!.Value,
            request, [audio], consent, "native-note-derived-task", "synthetic-task",
            "note.derived.record-synthesis", default, inputCapabilities: capabilities);

        Assert.Equal(AiRequestStatus.Blocked, result.Status);
        Assert.Equal(0, _wire.Calls);
        Assert.Contains("录音估值", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProfileBudgetAllowsAudioBodyAboveLegacyEightAndTwelveMiBCeilings()
    {
        var model = await Model(capabilities: [AiModelCapability.Text,
            AiModelCapability.AudioUnderstanding], withProviderConnection: true);
        await Enable(model);
        await EnsureOwnerAsync();
        var bytes = Wave(7_000_000);
        var audio = new AiAudioContextInput("recording-fixture.wav", "audio/wav",
            Digest([1, 2, 3]), Digest(bytes), bytes.Length, _owner.UserId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, 1, 0, 0, 7_000_000,
            "recordings/fixture.wav", bytes);
        var request = new AiTextCallRequest(Guid.NewGuid(), _owner.UserId!.Value,
            "Read the complete recording", ModelId: model.Id);
        var consent = new AiVisionDestinationConsent(model.Id, model.Revision,
            model.BaseUrl, true);
        var capabilities = new AiModelInputCapabilityDto("documented", [], null,
            ["audio/wav"], 50_000_000, null, 64L * 1024 * 1024,
            1_000_000, 128_000, "max_completion_tokens",
            AiModelTextTokenEstimator.SyntheticUtf8ByteCountVersion, [],
            AudioTokenEstimatorId: AiModelAudioTokenEstimator.SyntheticKilobyteCountVersion,
            EffectiveOutputTokens: model.MaxOutputTokens, AudioInputTransport: "base64");

        var result = await RecoveryCaller.CallWithAudioForOwnerAsync(_owner.UserId!.Value, request,
            [audio], consent, "native-note-derived-task", "synthetic-task",
            "note.derived.record-synthesis", default, inputCapabilities: capabilities);

        Assert.Equal(AiRequestStatus.Succeeded, result.Status);
        Assert.Equal(1, _wire.Calls);
        var row = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        using var metadata = JsonDocument.Parse(row.MetadataJson);
        var bodyBytes = metadata.RootElement.GetProperty("providerRequestBodyBytes").GetInt64();
        Assert.True(bodyBytes > AiTextResponseLimitHandler.MaxRequestBodyBytes);
        Assert.True(bodyBytes <= capabilities.ApplicationRequestBodyCeilingBytes);
        Assert.Equal(bodyBytes, Encoding.UTF8.GetByteCount(_wire.Requests.Single()));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            _wire.Requests.Single()))).ToLowerInvariant(),
            metadata.RootElement.GetProperty("providerRequestBodySha256").GetString());
        Assert.True(metadata.RootElement.GetProperty("providerAttempted").GetBoolean());
    }

    [Fact]
    public async Task AudioContextAuditRedactsCredentialsWhenConfigurationBlocksSend()
    {
        var model = await Model(capabilities: [AiModelCapability.Text,
            AiModelCapability.AudioUnderstanding]); await Enable(model); await EnsureOwnerAsync();
        var current = await Settings.GetSettingsAsync(default);
        await Settings.SaveSettingsAsync(new(current.Revision, false, model.Id, null, null), default);
        var bytes = Wave(160);
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var audio = new AiAudioContextInput("recording-fixture.wav", "audio/wav",
            Digest([1, 2, 3]), Digest(bytes), bytes.Length, _owner.UserId!.Value, noteId, versionId,
            Guid.NewGuid(), 1, 1, 5, 0, 160, "recordings/fixture.wav", bytes);
        var request = new AiTextCallRequest(Guid.NewGuid(), _owner.UserId!.Value,
            "整理固定材料\napi_key=" + Key, ModelId: model.Id);
        var consent = new AiVisionDestinationConsent(model.Id, model.Revision, model.BaseUrl, true);

        var result = await Caller.CallWithAudioForOwnerAsync(_owner.UserId!.Value, request, [audio],
            consent, "native-note-derived-task", "synthetic-task",
            "note.derived.record-synthesis", default);

        Assert.Equal(AiRequestStatus.Blocked, result.Status);
        Assert.Equal(0, _wire.Calls);
        var log = await _db.AiRequestLogs.AsNoTracking().SingleAsync();
        Assert.True(log.ContentRedacted);
        Assert.Contains("pim-ai-audio:00001", log.RequestMessagesJson);
        Assert.DoesNotContain(Key, log.RequestMessagesJson);
    }

    [Fact]
    public async Task RestartRecoveryRebuildsQueuedNoteAudioWithFixedPromptAndExactSource()
    {
        var queued = await CreateQueuedAudioCallAsync();

        await RecoveryCaller.RecoverQueuedAsync(queued.LogId, default, [queued.Audio],
            queued.Prompt, queued.InputHash);

        var recovered = await _db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == queued.LogId);
        Assert.Equal("succeeded", recovered.Status);
        Assert.Equal(2, _wire.Calls);
        Assert.Contains(queued.Prompt, _wire.Requests[1], StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(queued.Audio.Bytes), _wire.Requests[1],
            StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(queued.Audio.Bytes), recovered.RequestMessagesJson,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestartRecoveryClosesQueuedNoteAudioOnFingerprintMismatchWithoutResending()
    {
        var queued = await CreateQueuedAudioCallAsync();

        await RecoveryCaller.RecoverQueuedAsync(queued.LogId, default, [queued.Audio],
            queued.Prompt, "different-frozen-input");

        var recovered = await _db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == queued.LogId);
        Assert.Equal("failed", recovered.Status);
        Assert.Equal("recovery_audio_source_mismatch", recovered.ErrorCode);
        Assert.Equal(1, _wire.Calls);
    }

    [Theory]
    [InlineData(true, "none")]
    [InlineData(false, "active")]
    public async Task RestartRecoveryDoesNotResendAudioAfterProviderAttemptOrActiveLease(
        bool providerAttempted, string leaseState)
    {
        var queued = await CreateQueuedAudioCallAsync();
        var row = await _db.AiRequestLogs.SingleAsync(x => x.Id == queued.LogId);
        row.MetadataJson = AiCallRecovery.SetProviderAttemptedMetadata(row.MetadataJson,
            providerAttempted);
        if (leaseState == "active")
            _db.AiProviderDispatchLeases.Add(new AiProviderDispatchLeaseEntity
            {
                ConnectionId = row.ProviderConnectionId!.Value,
                RequestLogId = row.Id,
                RequestKey = row.Id.ToString("N"),
                DispatchGroup = "note-derived-recovery",
                Kind = AiProviderDispatchKinds.Standard,
                Status = "running",
                SchedulingRevision = Guid.NewGuid(),
                LeaseDurationSeconds = 60,
                LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1)
            });
        await _db.SaveChangesAsync();

        await RecoveryCaller.RecoverQueuedAsync(queued.LogId, default, [queued.Audio],
            queued.Prompt, queued.InputHash);

        var recovered = await _db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == queued.LogId);
        Assert.Equal(1, _wire.Calls);
        Assert.Equal(providerAttempted ? "incomplete" : "queued", recovered.Status);
        if (providerAttempted) Assert.Equal("outcome_unknown", recovered.ErrorCode);
    }

    private async Task<QueuedAudioCall> CreateQueuedAudioCallAsync()
    {
        var model = await Model(capabilities: [AiModelCapability.Text,
            AiModelCapability.AudioUnderstanding], withProviderConnection: true);
        await Enable(model);
        await EnsureOwnerAsync();
        var bytes = Wave(160);
        const string prompt = "恢复时必须使用固定原始正文";
        const string inputHash = "fixed-note-audio-input";
        var audio = new AiAudioContextInput("recording-fixture.wav", "audio/wav",
            Digest([4, 2, 1]), Digest(bytes), bytes.Length, _owner.UserId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, 1, 5, 0, 160,
            "recordings/recording-fixture.wav", bytes);
        var capabilities = new AiModelInputCapabilityDto("documented", [], null,
            ["audio/wav"], 50_000_000, null, 64L * 1024 * 1024,
            1_000_000, 128_000, "max_completion_tokens",
            AiModelTextTokenEstimator.SyntheticUtf8ByteCountVersion, [],
            AudioTokenEstimatorId: AiModelAudioTokenEstimator.SyntheticKilobyteCountVersion,
            EffectiveOutputTokens: model.MaxOutputTokens, AudioInputTransport: "base64");
        var consent = new AiVisionDestinationConsent(model.Id, model.Revision,
            model.BaseUrl, true);
        var result = await RecoveryCaller.CallWithAudioForOwnerAsync(_owner.UserId!.Value,
            new(Guid.NewGuid(), _owner.UserId!.Value, prompt, ModelId: model.Id), [audio],
            consent, "native-note-derived-task", "synthetic-task",
            "note.derived.record-synthesis", default, inputCapabilities: capabilities,
            inputFingerprintOverride: inputHash);
        Assert.Equal(AiRequestStatus.Succeeded, result.Status);

        var log = await _db.AiRequestLogs.SingleAsync(x => x.Id == result.LogId);
        log.Status = "queued";
        log.InitiatedAt = null;
        log.FinishedAt = null;
        log.DurationMs = null;
        log.ErrorCode = null;
        log.ErrorMessage = null;
        log.FinishReason = null;
        log.PromptTokens = null;
        log.CompletionTokens = null;
        log.TotalTokens = null;
        log.ResponseRawJson = "{}";
        log.ResponseText = null;
        log.ParsedOutputJson = null;
        log.ContentRedacted = true;
        var metadata = JsonNode.Parse(log.MetadataJson ?? "{}")?.AsObject() ?? new JsonObject();
        metadata["providerAttempted"] = false;
        metadata["requestBodyCaptured"] = false;
        metadata.Remove("providerRequestBodyBytes");
        metadata.Remove("providerRequestBodySha256");
        metadata.Remove("providerRequestImageManifestSha256");
        log.MetadataJson = metadata.ToJsonString();
        _db.AiProviderDispatchLeases.RemoveRange(await _db.AiProviderDispatchLeases
            .Where(x => x.RequestLogId == log.Id).ToArrayAsync());
        await _db.SaveChangesAsync();
        return new(log.Id, audio, prompt, inputHash);
    }

    private sealed record QueuedAudioCall(Guid LogId, AiAudioContextInput Audio,
        string Prompt, string InputHash);

    [Fact]
    public async Task DisabledCapabilitiesAndChangedActorNeverSendModelRequests()
    {
        var model = await Model();
        Assert.Equal(AiRequestStatus.Blocked, (await Caller.CallAsync(Request(), default)).Status);
        var vision = await Model(capabilities: [AiModelCapability.Vision]); await Enable(model);
        Assert.Equal(AiRequestStatus.Blocked, (await Caller.CallAsync(Request(model: vision.Id), default)).Status);
        var error = await Assert.ThrowsAsync<DomainException>(() => Caller.CallAsync(Request() with { ExpectedUserId = Guid.NewGuid() }, default));
        Assert.Equal(40301, error.ErrorCode); Assert.Equal(0, _wire.Calls);
    }

    [Fact]
    public async Task ExpiredInFlightRecordBecomesUnconfirmedWithoutReexecuting()
    {
        var request = Request();
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new { request.ModelId, request.SystemPrompt, request.Prompt }, new JsonSerializerOptions(JsonSerializerDefaults.Web))))).ToLowerInvariant();
        _db.AiRequestLogs.Add(new AiRequestLogEntity { UserId = _owner.UserId, ClientRequestId = request.ClientRequestId,
            InputHash = fingerprint, Status = "running", StartedAt = DateTimeOffset.UtcNow.AddHours(-1), ExecutionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
        await _db.SaveChangesAsync();
        var result = await Caller.CallAsync(request, default);
        Assert.Equal(AiRequestStatus.Incomplete, result.Status); Assert.True(result.Replayed); Assert.Equal(0, _wire.Calls);
        Assert.Equal("outcome_unknown", (await _db.AiRequestLogs.AsNoTracking().SingleAsync()).ErrorCode);
    }

    [Fact]
    public async Task RestartRecoveryResumesDurableQueuedTextAndReleasesItsLease()
    {
        var model = await Model(withProviderConnection: true);
        await Enable(model);
        await EnsureOwnerAsync();
        var profile = await _db.AiModelProfiles.AsNoTracking().SingleAsync(x => x.Id == model.Id);
        var logId = Guid.NewGuid();
        _db.AiRequestLogs.Add(new AiRequestLogEntity
        {
            Id = logId, UserId = _owner.UserId, ModelProfileId = profile.Id,
            ProviderConnectionId = profile.ProviderConnectionId, Model = profile.Model,
            ModelRevision = profile.Revision, ModelEndpoint = profile.BaseUrl,
            Purpose = "ai.text-call", SourceObjectType = "ai-model", SourceObjectId = profile.Id.ToString(),
            Provider = "openai-compatible", CorrelationId = Guid.NewGuid().ToString("N"),
            Status = "queued", StartedAt = DateTimeOffset.UtcNow, AttemptNumber = 1, MaxAttempts = 1,
            InputHash = "recovery", RequestMessagesJson = JsonSerializer.Serialize(new[]
            {
                new { role = "system", content = "保持上下文" },
                new { role = "user", content = "进程重启后继续" }
            }),
            RequestPayloadJson = "{}",
            MetadataJson = "{\"recordFormat\":\"sdk-text-v1\",\"providerAttempted\":false}"
        });
        await _db.SaveChangesAsync();

        await RecoveryCaller.RecoverQueuedAsync(logId, default);

        var log = await _db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == logId);
        Assert.Equal("succeeded", log.Status);
        Assert.Equal(1, _wire.Calls);
        Assert.Contains("进程重启后继续", _wire.Requests.Single(), StringComparison.Ordinal);
        Assert.Equal("released", await _db.AiProviderDispatchLeases
            .Where(x => x.RequestLogId == logId).Select(x => x.Status).SingleAsync());
    }

    [Fact]
    public async Task RestartRecoveryClosesAmbiguousQueuedTextWithoutCallingProvider()
    {
        var model = await Model(withProviderConnection: true);
        await EnsureOwnerAsync();
        var profile = await _db.AiModelProfiles.AsNoTracking().SingleAsync(x => x.Id == model.Id);
        var logId = Guid.NewGuid();
        _db.AiRequestLogs.Add(new AiRequestLogEntity
        {
            Id = logId, UserId = _owner.UserId, ModelProfileId = profile.Id,
            ProviderConnectionId = profile.ProviderConnectionId, Model = profile.Model,
            ModelRevision = profile.Revision, ModelEndpoint = profile.BaseUrl,
            Purpose = "ai.text-call", SourceObjectType = "ai-model", SourceObjectId = profile.Id.ToString(),
            Provider = "openai-compatible", CorrelationId = Guid.NewGuid().ToString("N"),
            Status = "queued", StartedAt = DateTimeOffset.UtcNow, AttemptNumber = 1, MaxAttempts = 1,
            InputHash = "recovery-ambiguous", RequestMessagesJson = "[{\"role\":\"user\",\"content\":\"不确定\"}]",
            RequestPayloadJson = "{}",
            MetadataJson = "{\"recordFormat\":\"sdk-text-v1\",\"providerAttempted\":null}"
        });
        await _db.SaveChangesAsync();

        await RecoveryCaller.RecoverQueuedAsync(logId, default);

        var log = await _db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == logId);
        Assert.Equal("incomplete", log.Status);
        Assert.Equal("outcome_unknown", log.ErrorCode);
        Assert.Equal(0, _wire.Calls);
        Assert.Empty(await _db.AiProviderDispatchLeases.Where(x => x.RequestLogId == logId).ToListAsync());
    }

    [Theory]
    [InlineData("cancelled", "cancelled", "cancelled")]
    [InlineData("running", "incomplete", "outcome_unknown")]
    [InlineData("released", "incomplete", "outcome_unknown")]
    [InlineData("unknown", "incomplete", "outcome_unknown")]
    public async Task RestartRecoveryNeverResendsWithACompletedOrActiveLease(
        string leaseStatus, string expectedStatus, string expectedCode)
    {
        var model = await Model(withProviderConnection: true);
        await EnsureOwnerAsync();
        var profile = await _db.AiModelProfiles.AsNoTracking().SingleAsync(x => x.Id == model.Id);
        var logId = Guid.NewGuid();
        _db.AiRequestLogs.Add(new AiRequestLogEntity
        {
            Id = logId, UserId = _owner.UserId, ModelProfileId = profile.Id,
            ProviderConnectionId = profile.ProviderConnectionId, Model = profile.Model,
            ModelRevision = profile.Revision, ModelEndpoint = profile.BaseUrl,
            Purpose = "ai.text-call", SourceObjectType = "ai-model", SourceObjectId = profile.Id.ToString(),
            Provider = "openai-compatible", CorrelationId = Guid.NewGuid().ToString("N"),
            Status = "queued", StartedAt = DateTimeOffset.UtcNow, AttemptNumber = 1, MaxAttempts = 1,
            InputHash = "recovery-lease-" + leaseStatus,
            RequestMessagesJson = JsonSerializer.Serialize(new[]
            {
                new { role = "user", content = "不重复发送" }
            }),
            RequestPayloadJson = "{}",
            MetadataJson = JsonSerializer.Serialize(new { recordFormat = "sdk-text-v1", providerAttempted = false })
        });
        _db.AiProviderDispatchLeases.Add(new AiProviderDispatchLeaseEntity
        {
            ConnectionId = profile.ProviderConnectionId!.Value, RequestLogId = logId,
            RequestKey = logId.ToString("N"), DispatchGroup = "ai-model:" + profile.Id,
            Kind = AiProviderDispatchKinds.Standard, Status = leaseStatus,
            SchedulingRevision = Guid.NewGuid(), LeaseDurationSeconds = 60
        });
        await _db.SaveChangesAsync();

        await RecoveryCaller.RecoverQueuedAsync(logId, default);

        var log = await _db.AiRequestLogs.AsNoTracking().SingleAsync(x => x.Id == logId);
        Assert.Equal(expectedStatus, log.Status);
        Assert.Equal(expectedCode, log.ErrorCode);
        Assert.Contains($"\"providerAttempted\":{(expectedStatus == "cancelled" ? "false" : "true")}",
            log.MetadataJson);
        Assert.Equal(0, _wire.Calls);
        var expectedLeaseStatus = leaseStatus == "running" ? "unknown" : leaseStatus;
        Assert.Equal(expectedLeaseStatus, await _db.AiProviderDispatchLeases
            .Where(x => x.RequestLogId == logId).Select(x => x.Status).SingleAsync());
    }

    [Fact]
    public async Task PromotionRejectsAStaleRowWhenItsConnectionDiffersFromTheCurrentRequest()
    {
        var requestConnection = Guid.NewGuid();
        var staleConnection = Guid.NewGuid();
        var logId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var revision = Guid.NewGuid();
        var ownerToken = "recovery-owner";
        var now = DateTimeOffset.UtcNow;
        var metadata = AiCallRecovery.SetDispatchClaimMetadata(
            "{\"recordFormat\":\"sdk-text-v1\",\"providerAttempted\":false}",
            ownerToken, "recovery", now.AddMinutes(1));
        _db.AiRequestLogs.Add(new AiRequestLogEntity
        {
            Id = logId, ProviderConnectionId = requestConnection, Status = "queued",
            StartedAt = now.AddMinutes(-1), SourceObjectType = "ai-model",
            Purpose = "ai.text-call", MetadataJson = metadata, InputHash = "promotion-mismatch"
        });
        _db.AiProviderDispatchLeases.Add(new AiProviderDispatchLeaseEntity
        {
            Id = leaseId, ConnectionId = staleConnection, RequestLogId = logId,
            RequestKey = logId.ToString("N"), DispatchGroup = "ordinary",
            Kind = AiProviderDispatchKinds.Standard, Status = "running",
            SchedulingRevision = revision, LeaseDurationSeconds = 60,
            LeaseExpiresAt = now.AddMinutes(1)
        });
        await _db.SaveChangesAsync();

        var staleRow = new AiRequestLogEntity
        {
            Id = logId, ProviderConnectionId = staleConnection, Status = "queued",
            SourceObjectType = "ai-model", Purpose = "ai.text-call", MetadataJson = metadata
        };
        var lease = new AiProviderDispatchLease(leaseId, staleConnection,
            AiProviderDispatchKinds.Standard, revision);

        var promoted = await RecoveryCaller.TryPromoteQueuedAsync(staleRow, lease, ownerToken,
            "recovery", now.AddMinutes(1), default);

        Assert.False(promoted);
        Assert.Equal("queued", await _db.AiRequestLogs.Where(x => x.Id == logId)
            .Select(x => x.Status).SingleAsync());
    }

    public void Dispose() { _db.Dispose(); _wire.Dispose(); }
    private sealed class Owner : ICurrentUserService { public Guid? UserId { get; } = Guid.NewGuid(); public string Role => "admin"; }

    private static byte[] Wave(int samples)
    {
        var bytes = new byte[44 + samples * 2];
        "RIFF"u8.CopyTo(bytes);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BitConverter.TryWriteBytes(bytes.AsSpan(16), 16);
        BitConverter.TryWriteBytes(bytes.AsSpan(20), (short)1);
        BitConverter.TryWriteBytes(bytes.AsSpan(22), (short)1);
        BitConverter.TryWriteBytes(bytes.AsSpan(24), 16_000);
        BitConverter.TryWriteBytes(bytes.AsSpan(28), 32_000);
        BitConverter.TryWriteBytes(bytes.AsSpan(32), (short)2);
        BitConverter.TryWriteBytes(bytes.AsSpan(34), (short)16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BitConverter.TryWriteBytes(bytes.AsSpan(40), samples * 2);
        return bytes;
    }

    private static string Digest(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class Wire : HttpMessageHandler, IHttpClientFactory
    {
        public const string Reply = "完整回复\npassword=ordinary-user-data";
        public int Calls; public string? LastUrl; public string? Authorization;
        public List<string> Requests { get; } = [];
        public string ResponseText { get; set; } = Reply;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Error { get; set; } = "{}";
        public string? Finish { get; set; } = "stop";
        public bool IncludeUsage { get; set; } = true;
        public bool WaitForCancellation { get; set; }
        public string? RawBody { get; set; }
        public HttpClient CreateClient(string name) => new(new AiTextResponseLimitHandler { InnerHandler = this }, false) { Timeout = Timeout.InfiniteTimeSpan };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++; LastUrl = request.RequestUri!.ToString(); Authorization = request.Headers.Authorization?.ToString();
            Requests.Add(await request.Content!.ReadAsStringAsync(ct));
            if (WaitForCancellation) await Task.Delay(Timeout.Infinite, ct);
            var body = RawBody ?? (Status != HttpStatusCode.OK ? Error : JsonSerializer.Serialize(new
            {
                id = "chatcmpl-fixture", created = 1780000000, model = "fixture-model", @object = "chat.completion",
                choices = new[] { new { index = 0, finish_reason = Finish, message = new { role = "assistant", content = ResponseText } } },
                usage = IncludeUsage ? new { prompt_tokens = 7, completion_tokens = 11, total_tokens = 18 } : null
            }));
            return new(Status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
