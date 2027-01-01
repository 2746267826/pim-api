using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Ai;
using Pim.Core.Common;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Storage;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Notes;

public sealed class NoteDerivedEndpointsTests : IDisposable
{
    private const string Tasks = "/api/v1/native-notes/derived-tasks";
    private const string Artifacts = "/api/v1/native-notes/derived-artifacts";
    private static string OrganizationPreferences(Guid noteId) =>
        $"/api/v1/native-notes/{noteId:D}/organization-preferences";
    private static string Title(Guid noteId) => $"/api/v1/native-notes/{noteId:D}/title";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pim-note-derived-http",
        Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _factory;

    public NoteDerivedEndpointsTests() => _factory = AuthRegistrationTestHost.Create(
            AuthRegistrationTestHost.NewDbName("note-derived"))
        .WithSyntheticAiInputCapabilities()
        .WithWebHostBuilder(builder => builder.UseEnvironment("Test")
            .UseSetting("NativeNotes:StorageRoot", Path.Combine(_root, "materials"))
            .UseSetting("ManagedStorage:Root", Path.Combine(_root, "managed-storage"))
            .UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys")));

    [Fact]
    public async Task AnonymousIsRejected_AndAuthenticatedUserSeesOnlyOwnTaskSummaries()
    {
        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Tasks + "/limits")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Tasks + "/sources")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync(Tasks + "/" + Guid.NewGuid() + "/receipt")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Artifacts + "?noteId=" + Guid.NewGuid())).StatusCode);

        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory, "derived-owner-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var limits = await Data<NoteDerivedLimitsDto>(await client.GetAsync(Tasks + "/limits"));
        Assert.Equal(32, limits.MaxImages);
        Assert.Equal(4, limits.MaxImagesPerVisionCall);
        Assert.Equal(4 * 1024 * 1024, limits.MaxImageBytes);
        Assert.Equal(8 * 1024 * 1024, limits.MaxVisionCallBytes);
        Assert.Equal(8, limits.MaxVisionCalls);
        Assert.Equal(50_000, limits.MaxEvidenceCharsPerStep);
        Assert.Equal(64L * 1024 * 1024, limits.ApplicationRequestBodyCeilingBytes);
        Assert.Equal(80, limits.MaxEvidenceSteps);
        Assert.True(limits.VisionBudgetsAreModelSpecific);
        Assert.True(limits.RequiresCalibratedTextTokenEstimator);
        Assert.Equal(200_000, limits.MaxSynthesisInputChars);
        var sources = await Data<NoteAsrSourcesDto>(await client.GetAsync(Tasks + "/sources"));
        Assert.Equal(0, sources.Total);
    }

    [Fact]
    public async Task OrganizationPreferencesAreNoteScopedAndUseRevisionCompareAndSwap()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-organization-owner-" + Guid.NewGuid().ToString("N"));
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-organization-other-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var otherClient = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false, withVisuals: false);
        await NoteDerivedFixture.UploadAsync(
            _factory.Services.GetRequiredService<NoteMaterialUploadStore>(), owner.UserId, material);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _factory.CreateClient().GetAsync(OrganizationPreferences(material.NoteId))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await otherClient.GetAsync(OrganizationPreferences(material.NoteId))).StatusCode);
        var defaults = await Data<NoteOrganizationPreferencesDto>(
            await client.GetAsync(OrganizationPreferences(material.NoteId)));
        Assert.Equal(NoteOrganizationMode.Auto, defaults.Mode);
        Assert.Equal(Guid.Empty, defaults.Revision);

        var saved = await Data<NoteOrganizationPreferencesDto>(await client.PutAsJsonAsync(
            OrganizationPreferences(material.NoteId),
            new SaveNoteOrganizationPreferencesRequest(defaults.Revision,
                NoteOrganizationMode.Meeting, "区分已定事项与待确认问题\\n保留来源")));
        Assert.NotEqual(Guid.Empty, saved.Revision);
        Assert.Equal(NoteOrganizationMode.Meeting, saved.Mode);
        Assert.Equal("区分已定事项与待确认问题\\n保留来源", saved.Instruction);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(
            OrganizationPreferences(material.NoteId),
            new SaveNoteOrganizationPreferencesRequest(defaults.Revision,
                NoteOrganizationMode.General, string.Empty))).StatusCode);
        var reloaded = await Data<NoteOrganizationPreferencesDto>(
            await client.GetAsync(OrganizationPreferences(material.NoteId)));
        Assert.Equal(saved, reloaded);
    }

    [Fact]
    public async Task TitleSaveUsesRevisionAndProtectsHumanValueFromModelSuggestion()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-title-owner-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false, withVisuals: false);
        await NoteDerivedFixture.UploadAsync(
            _factory.Services.GetRequiredService<NoteMaterialUploadStore>(), owner.UserId, material);

        var initial = await Data<NoteTitleDto>(await client.GetAsync(Title(material.NoteId)));
        Assert.Equal("Derived fixture", initial.Title);
        var saved = await Data<NoteTitleDto>(await client.PutAsJsonAsync(Title(material.NoteId),
            new SaveNoteTitleRequest(initial.Revision, "用户手工标题")));
        Assert.True(saved.IsModelModified);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(Title(material.NoteId),
            new SaveNoteTitleRequest(initial.Revision, "过时写入"))).StatusCode);

        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var applied = await materials.ApplyGeneratedTitleSuggestionAsync(owner.UserId,
            material.NoteId, material.VersionId, "模型标题");
        Assert.False(applied);
        var suggested = await Data<NoteTitleDto>(await client.GetAsync(Title(material.NoteId)));
        Assert.Equal("用户手工标题", suggested.Title);
        Assert.Equal("模型标题", suggested.SuggestedTitle);
        Assert.True(suggested.IsModelModified);

        var accepted = await Data<NoteTitleMutationDto>(await client.PostAsJsonAsync(
            $"{Title(material.NoteId)}/apply-suggestion",
            new ApplyNoteTitleSuggestionRequest(suggested.Revision, material.VersionId,
                "模型标题")));
        Assert.True(accepted.Applied);
        Assert.Equal("模型标题", accepted.Current.Title);
        Assert.False(accepted.Current.IsModelModified);
    }

    [Fact]
    public async Task ReceiptIsOwnerScopedAndDoesNotEchoSourceText()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-receipt-owner-" + Guid.NewGuid().ToString("N"), "admin");
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-receipt-other-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var otherClient = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        var noteId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var sourceVersionId = Guid.NewGuid();
        const string privateText = "仅用于 receipt 的合成私密正文";
        var input = new NoteDerivedInputSnapshot(owner.UserId, noteId, sourceVersionId, null, null,
            "input-sha", "manifest-sha", "合成笔记", privateText,
            [new(0, Guid.NewGuid(), privateText)], [], [], []);
        var plan = new NoteDerivedPlan(NoteDerivedLimits.PlanVersion, input,
            [new(NoteDerivedPrompts.RecordKey, NoteDerivedStepKind.RecordSynthesis,
                [], [], privateText.Length)],
            new NoteDerivedCoverageDto(1, 0, 0, 0, 0, 0, 0, 0, 0, false, []));
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        await store.CreateTaskAsync(owner.UserId,
            new(taskId, owner.UserId, sourceVersionId, null,
                new(Guid.NewGuid(), Guid.NewGuid(), "https://synthetic.invalid/v1/", true)),
            plan, "receipt-owner-task", default);

        var response = await client.GetAsync($"{Tasks}/{taskId}/receipt");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(privateText, json, StringComparison.Ordinal);
        var receipt = JsonSerializer.Deserialize<ApiResponse<NoteDerivedTaskReceiptDto>>(json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Data!;
        Assert.False(receipt.Complete);
        Assert.Equal(taskId, receipt.TaskId);
        var source = Assert.Single(receipt.Sources);
        Assert.Equal(NoteDerivedSourceKind.TextBlock, source.Kind);
        Assert.Equal(64, source.TextSha256!.Length);
        Assert.Equal(privateText.Length, source.TextCharacters);

        Assert.Equal(HttpStatusCode.NotFound,
            (await otherClient.GetAsync($"{Tasks}/{taskId}/receipt")).StatusCode);
    }

    [Fact]
    public async Task OrdinaryUserTaskDetailOnlyIncludesIssueDiagnosticsWhenRequested_AdminKeepsRawDiagnostics()
    {
        var admin = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-diagnostics-admin-" + Guid.NewGuid().ToString("N"), "admin");
        var ordinary = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-diagnostics-user-" + Guid.NewGuid().ToString("N"));
        using var adminClient = AuthRegistrationTestHost.Authed(_factory, admin.AccessToken);
        using var ordinaryClient = AuthRegistrationTestHost.Authed(_factory, ordinary.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();

        var ordinaryTaskId = Guid.NewGuid();
        var ordinaryNoteId = Guid.NewGuid();
        var ordinaryVersionId = Guid.NewGuid();
        await store.CreateTaskAsync(ordinary.UserId,
            new(ordinaryTaskId, ordinary.UserId, ordinaryVersionId, null,
                new(Guid.NewGuid(), Guid.NewGuid(), "https://synthetic.invalid/v1/", true)),
            Plan(ordinary.UserId, ordinaryNoteId, ordinaryVersionId, 1), "ordinary-diagnostics", default);
        var adminTaskId = Guid.NewGuid();
        var adminNoteId = Guid.NewGuid();
        var adminVersionId = Guid.NewGuid();
        await store.CreateTaskAsync(admin.UserId,
            new(adminTaskId, admin.UserId, adminVersionId, null,
                new(Guid.NewGuid(), Guid.NewGuid(), "https://synthetic.invalid/v1/", true)),
            Plan(admin.UserId, adminNoteId, adminVersionId, 1), "admin-diagnostics", default);

        foreach (var (owner, taskId) in new[] { (ordinary.UserId, ordinaryTaskId), (admin.UserId, adminTaskId) })
        {
            await store.UpdateTaskAsync(owner, taskId, state =>
            {
                state.Issues.Add(new NoteDerivedIssueDto("markdown_unreadable",
                    "读取 /data/private/secret.md 失败 sha256=" + new string('a', 64) + " Bearer private-token-123456",
                    "private/secret.md", Guid.NewGuid().ToString("D"), "image-batch:0001"));
                var attempt = state.Steps[0].Attempts[0];
                attempt.RequestId = Guid.NewGuid();
                attempt.LogId = Guid.NewGuid();
                attempt.ErrorCode = "provider_error";
                attempt.ErrorMessage = "https://internal.example/v1 返回 500";
            }, default);
        }

        var ordinaryTask = await Data<NoteDerivedTaskDto>(
            await ordinaryClient.GetAsync($"{Tasks}/{ordinaryTaskId}"));
        Assert.Equal("input-sha", ordinaryTask.InputSha256);
        Assert.Equal("manifest-sha", ordinaryTask.ManifestSha256);
        Assert.Equal(string.Empty, ordinaryTask.PlanVersion);
        Assert.NotEmpty(ordinaryTask.Issues);
        Assert.All(ordinaryTask.Issues, issue =>
        {
            Assert.Equal(NoteResponsePrivacy.GenericIssueCode, issue.Code);
            Assert.Equal(NoteResponsePrivacy.GenericIssueMessage, issue.Message);
            Assert.Null(issue.SourcePath);
            Assert.Null(issue.BlockId);
            Assert.Null(issue.StepKey);
        });
        using var diagnosticsRequest = new HttpRequestMessage(
            HttpMethod.Get, $"{Tasks}/{ordinaryTaskId}");
        diagnosticsRequest.Headers.Add("X-Pim-Web-Issue-Diagnostics", "1");
        var ordinaryWebTask = await Data<NoteDerivedTaskDto>(await ordinaryClient.SendAsync(diagnosticsRequest));
        var ordinaryIssue = Assert.Single(ordinaryWebTask.Issues, issue =>
            issue.Code == "markdown_unreadable");
        Assert.Equal("markdown_unreadable", ordinaryIssue.Code);
        Assert.Contains("/data/private/secret.md", ordinaryIssue.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", ordinaryIssue.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-token-123456", ordinaryIssue.Message, StringComparison.Ordinal);
        Assert.Equal("private/secret.md", ordinaryIssue.SourcePath);
        Assert.NotNull(ordinaryIssue.BlockId);
        Assert.Equal("image-batch:0001", ordinaryIssue.StepKey);
        Assert.NotEmpty(ordinaryWebTask.Coverage.Issues);
        Assert.All(ordinaryWebTask.Coverage.Issues, issue =>
            Assert.Equal(NoteResponsePrivacy.GenericIssueCode, issue.Code));
        var listedOrdinaryTask = Assert.Single(
            await Data<NoteDerivedTaskDto[]>(await ordinaryClient.GetAsync(Tasks)),
            item => item.TaskId == ordinaryTaskId);
        Assert.NotEmpty(listedOrdinaryTask.Issues);
        Assert.All(listedOrdinaryTask.Issues, issue =>
        {
            Assert.Equal(NoteResponsePrivacy.GenericIssueCode, issue.Code);
            Assert.Null(issue.SourcePath);
            Assert.Null(issue.BlockId);
            Assert.Null(issue.StepKey);
        });
        var ordinaryAttempt = Assert.Single(ordinaryWebTask.Steps[0].Attempts);
        Assert.Equal(Guid.Empty, ordinaryAttempt.RequestId);
        Assert.Null(ordinaryAttempt.LogId);
        Assert.Null(ordinaryAttempt.ErrorCode);
        Assert.Null(ordinaryAttempt.ErrorMessage);
        var ordinarySteps = await Data<NoteDerivedStepsDto>(
            await ordinaryClient.GetAsync($"{Tasks}/{ordinaryTaskId}/steps"));
        Assert.All(ordinarySteps.Items.SelectMany(step => step.Attempts), attempt =>
        {
            Assert.Equal(Guid.Empty, attempt.RequestId);
            Assert.Null(attempt.LogId);
            Assert.Null(attempt.ErrorCode);
            Assert.Null(attempt.ErrorMessage);
        });

        var ordinaryReceipt = await Data<NoteDerivedTaskReceiptDto>(
            await ordinaryClient.GetAsync($"{Tasks}/{ordinaryTaskId}/receipt"));
        Assert.Equal(string.Empty, ordinaryReceipt.InputSha256);
        Assert.Equal(string.Empty, ordinaryReceipt.ManifestSha256);
        var ordinarySource = Assert.Single(ordinaryReceipt.Sources);
        Assert.StartsWith("text:", ordinarySource.SourceId, StringComparison.Ordinal);
        Assert.Null(ordinarySource.SourcePath);
        Assert.Null(ordinarySource.SourceSha256);
        Assert.Null(ordinarySource.TextSha256);
        Assert.Empty(ordinarySource.Bindings);
        var ordinaryReceiptStep = Assert.Single(ordinaryReceipt.Steps);
        Assert.Equal("image-batch:0001", ordinaryReceiptStep.StepKey);
        var ordinaryBatch = Assert.Single(ordinaryReceipt.Batches);
        Assert.Equal("image-batch:0001", ordinaryBatch.StepKey);
        Assert.Empty(ordinaryBatch.SourceIds);

        var adminTask = await Data<NoteDerivedTaskDto>(
            await adminClient.GetAsync($"{Tasks}/{adminTaskId}"));
        Assert.Equal("input-sha", adminTask.InputSha256);
        Assert.Equal("manifest-sha", adminTask.ManifestSha256);
        var adminIssue = Assert.Single(adminTask.Issues, issue => issue.SourcePath == "private/secret.md");
        Assert.Equal("markdown_unreadable", adminIssue.Code);
        Assert.Equal("private/secret.md", adminIssue.SourcePath);
        Assert.NotNull(adminIssue.BlockId);
        Assert.Equal("image-batch:0001", adminIssue.StepKey);
        var adminAttempt = Assert.Single(adminTask.Steps[0].Attempts);
        Assert.NotEqual(Guid.Empty, adminAttempt.RequestId);
        Assert.NotNull(adminAttempt.LogId);
        Assert.Equal("provider_error", adminAttempt.ErrorCode);
        Assert.Equal("https://internal.example/v1 返回 500", adminAttempt.ErrorMessage);
        var adminSteps = await Data<NoteDerivedStepsDto>(
            await adminClient.GetAsync($"{Tasks}/{adminTaskId}/steps"));
        var adminStepAttempt = Assert.Single(adminSteps.Items.SelectMany(step => step.Attempts));
        Assert.NotEqual(Guid.Empty, adminStepAttempt.RequestId);
        Assert.NotNull(adminStepAttempt.LogId);
        Assert.Equal("provider_error", adminStepAttempt.ErrorCode);
        Assert.Equal("https://internal.example/v1 返回 500", adminStepAttempt.ErrorMessage);

        var adminReceipt = await Data<NoteDerivedTaskReceiptDto>(
            await adminClient.GetAsync($"{Tasks}/{adminTaskId}/receipt"));
        Assert.Equal("input-sha", adminReceipt.InputSha256);
        Assert.Equal("manifest-sha", adminReceipt.ManifestSha256);
        Assert.NotEmpty(adminReceipt.Sources);
    }

    [Fact]
    public async Task OrdinaryUserArtifactVersionKeepsSyncFieldsAndHidesDiagnostics()
    {
        var admin = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-artifact-admin-" + Guid.NewGuid().ToString("N"), "admin");
        var ordinary = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-artifact-user-" + Guid.NewGuid().ToString("N"));
        using var adminClient = AuthRegistrationTestHost.Authed(_factory, admin.AccessToken);
        using var ordinaryClient = AuthRegistrationTestHost.Authed(_factory, ordinary.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();

        var ordinaryNoteId = Guid.NewGuid();
        var ordinaryArtifact = await store.EnsureArtifactAsync(ordinary.UserId, ordinaryNoteId,
            NoteDerivedArtifactKind.CompleteRecord, default);
        var ordinaryVersionId = Guid.NewGuid();
        var ordinaryGenerationTaskId = Guid.NewGuid();
        await store.AppendGeneratedAsync(ordinary.UserId, ordinaryArtifact.ArtifactId,
            DiagnosticDraft(ordinaryArtifact, ordinaryVersionId, ordinaryGenerationTaskId, "普通用户正文"),
            default);

        var adminNoteId = Guid.NewGuid();
        var adminArtifact = await store.EnsureArtifactAsync(admin.UserId, adminNoteId,
            NoteDerivedArtifactKind.CompleteRecord, default);
        var adminVersionId = Guid.NewGuid();
        var adminGenerationTaskId = Guid.NewGuid();
        await store.AppendGeneratedAsync(admin.UserId, adminArtifact.ArtifactId,
            DiagnosticDraft(adminArtifact, adminVersionId, adminGenerationTaskId, "管理员正文"), default);

        using var ordinaryArtifactResponse =
            await ordinaryClient.GetAsync($"{Artifacts}/{ordinaryArtifact.ArtifactId}");
        var ordinaryArtifactJson = await ordinaryArtifactResponse.Content.ReadAsStringAsync();
        var ordinaryArtifactData = JsonSerializer.Deserialize<ApiResponse<NoteDerivedArtifactDto>>(
            ordinaryArtifactJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Data!;
        Assert.Equal(NoteDerivedArtifactKind.CompleteRecord, ordinaryArtifactData.Kind);
        var ordinarySummary = Assert.Single(ordinaryArtifactData.Versions);
        Assert.Equal(ordinaryVersionId, ordinarySummary.VersionId);
        Assert.Equal(ordinaryGenerationTaskId, ordinarySummary.GenerationTaskId);

        using var ordinaryVersionResponse =
            await ordinaryClient.GetAsync($"{Artifacts}/{ordinaryArtifact.ArtifactId}/versions/{ordinaryVersionId}");
        var ordinaryVersionJson = await ordinaryVersionResponse.Content.ReadAsStringAsync();
        var ordinaryVersion = JsonSerializer.Deserialize<ApiResponse<NoteDerivedVersionDto>>(
            ordinaryVersionJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Data!;
        Assert.Equal(ordinaryVersionId, ordinaryVersion.VersionId);
        Assert.Equal(ordinaryArtifact.ArtifactId, ordinaryVersion.ArtifactId);
        Assert.Equal(ordinaryGenerationTaskId, ordinaryVersion.GenerationTaskId);
        Assert.Equal("input-sha", ordinaryVersion.InputSha256);
        Assert.Equal("manifest-sha", ordinaryVersion.ManifestSha256);
        Assert.Equal("普通用户正文", ordinaryVersion.ContentMarkdown);
        Assert.Equal(string.Empty, ordinaryVersion.PlanVersion);
        Assert.Equal(string.Empty, ordinaryVersion.PromptVersion);
        Assert.Null(ordinaryVersion.AiCallLogId);
        Assert.Null(ordinaryVersion.ModelProfileId);
        Assert.Null(ordinaryVersion.ModelRevision);
        Assert.Null(ordinaryVersion.ModelEndpoint);
        var ordinaryIssue = Assert.Single(ordinaryVersion.Coverage!.Issues);
        Assert.Equal(NoteResponsePrivacy.GenericIssueCode, ordinaryIssue.Code);
        Assert.Null(ordinaryIssue.SourcePath);
        Assert.DoesNotContain("https://internal.example/v1/", ordinaryVersionJson, StringComparison.Ordinal);
        Assert.DoesNotContain("private/secret.md", ordinaryVersionJson, StringComparison.Ordinal);
        Assert.DoesNotContain("provider_error", ordinaryVersionJson, StringComparison.Ordinal);

        var adminArtifactData = await Data<NoteDerivedArtifactDto>(
            await adminClient.GetAsync($"{Artifacts}/{adminArtifact.ArtifactId}"));
        Assert.Equal(adminGenerationTaskId, Assert.Single(adminArtifactData.Versions).GenerationTaskId);
        var adminVersion = await Data<NoteDerivedVersionDto>(
            await adminClient.GetAsync($"{Artifacts}/{adminArtifact.ArtifactId}/versions/{adminVersionId}"));
        Assert.Equal("plan-v1", adminVersion.PlanVersion);
        Assert.Equal("prompt-v1", adminVersion.PromptVersion);
        Assert.NotNull(adminVersion.AiCallLogId);
        Assert.NotNull(adminVersion.ModelProfileId);
        Assert.NotNull(adminVersion.ModelRevision);
        Assert.Equal("https://internal.example/v1/", adminVersion.ModelEndpoint);
        Assert.Equal("provider_error", Assert.Single(adminVersion.Coverage!.Issues).Code);
    }

    [Fact]
    public async Task NativeNotesMalformedJsonIsSanitizedForOrdinaryUser_AdminKeepsDetail()
    {
        var admin = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-bad-json-admin-" + Guid.NewGuid().ToString("N"), "admin");
        var ordinary = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-bad-json-user-" + Guid.NewGuid().ToString("N"));
        using var adminClient = AuthRegistrationTestHost.Authed(_factory, admin.AccessToken);
        using var ordinaryClient = AuthRegistrationTestHost.Authed(_factory, ordinary.AccessToken);

        using var ordinaryResponse = await ordinaryClient.PostAsync(Tasks,
            new StringContent("{", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, ordinaryResponse.StatusCode);
        Assert.Equal("请求参数格式无效",
            (await AuthRegistrationTestHost.ReadErrorAsync(ordinaryResponse)).Message);

        using var adminResponse = await adminClient.PostAsync(Tasks,
            new StringContent("{", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, adminResponse.StatusCode);
        var adminMessage = (await AuthRegistrationTestHost.ReadErrorAsync(adminResponse)).Message;
        Assert.NotNull(adminMessage);
        Assert.StartsWith("请求参数格式无效: ", adminMessage);
        Assert.NotEqual("请求参数格式无效", adminMessage);
    }

    [Fact]
    public async Task CompletedHistoryWithUnverifiableCallsReadsBackAsGapWithoutRecharging()
    {
        var admin = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-history-admin-" + Guid.NewGuid().ToString("N"), "admin");
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-history-owner-" + Guid.NewGuid().ToString("N"), "admin");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var model = await CreateModelAsync(admin.AccessToken);
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, owner.UserId, material);
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material));
        var taskId = Guid.NewGuid();
        await store.CreateTaskAsync(owner.UserId,
            new(taskId, owner.UserId, material.VersionId, null,
                new(model.Id, model.Revision, model.BaseUrl, true)),
            plan, "history-gap-task", default);
        await store.UpdateTaskAsync(owner.UserId, taskId, state =>
        {
            foreach (var step in state.Steps)
            {
                step.Current.Status = "Succeeded";
                step.Current.LogId = Guid.NewGuid();
                step.Current.ResultSha256 = new string('a', 64);
            }
            state.Coverage = state.Coverage with { Complete = true };
        }, default);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        var callsBefore = await db.AiRequestLogs.CountAsync(x => x.UserId == owner.UserId);
        var task = await Data<NoteDerivedTaskDto>(await client.GetAsync($"{Tasks}/{taskId}"));
        var callsAfter = await db.AiRequestLogs.CountAsync(x => x.UserId == owner.UserId);

        Assert.False(task.Coverage.Complete);
        Assert.Contains(task.Issues, x => x.Code == "receipt_incomplete");
        Assert.Equal(callsBefore, callsAfter);
    }

    [Fact]
    public async Task TaskAndStepEndpointsExposeBoundedCurrentAttempts_WithoutGuessingStepKeys()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-steps-" + Guid.NewGuid().ToString("N"), "admin");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var noteId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var sourceVersionId = Guid.NewGuid();
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        var plan = Plan(owner.UserId, noteId, sourceVersionId, 12);
        await store.CreateTaskAsync(owner.UserId,
            new(taskId, owner.UserId, sourceVersionId, null,
                new(Guid.NewGuid(), Guid.NewGuid(), "https://synthetic.invalid/v1/", true)),
            plan, "task-fingerprint", default);

        var task = await Data<NoteDerivedTaskDto>(await client.GetAsync($"{Tasks}/{taskId}"));
        Assert.Equal(10, task.Steps.Count);
        Assert.Equal("Queued", task.Phase);

        var steps = await Data<NoteDerivedStepsDto>(await client.GetAsync(
            $"{Tasks}/{taskId}/steps?offset=0&limit=20"));
        Assert.Equal(12, steps.Total);
        Assert.Equal(12, steps.Items.Count);
        Assert.Single(steps.Items[0].Attempts);
        Assert.NotEqual(Guid.Empty, steps.Items[0].Attempts[0].RequestId);

        var stopped = await Data<NoteDerivedTaskDto>(await client.PostAsync(
            $"{Tasks}/{taskId}/stop", null));
        Assert.True(stopped.StopRequested);
        Assert.Equal("Stopped", stopped.Phase);
        Assert.All(stopped.Steps, step => Assert.Equal("Cancelled", step.Status));
        var repeatedStop = await Data<NoteDerivedTaskDto>(await client.PostAsync(
            $"{Tasks}/{taskId}/stop", null));
        Assert.Equal(stopped.Revision, repeatedStop.Revision);
    }

    [Fact]
    public async Task ZeroRecordingMaterialAppearsInSourcesAndStartsWithoutAsrTask()
    {
        var admin = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-admin-" + Guid.NewGuid().ToString("N"), "admin");
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-zero-audio-" + Guid.NewGuid().ToString("N"), "admin");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var model = await CreateModelAsync(admin.AccessToken);

        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, owner.UserId, material);
        var sources = await Data<NoteAsrSourcesDto>(await client.GetAsync(Tasks + "/sources"));
        var source = Assert.Single(sources.Items);
        Assert.Equal(material.VersionId, source.VersionId);
        Assert.Equal(0, source.Recordings);

        var taskId = Guid.NewGuid();
        var startResponse = await client.PostAsJsonAsync(Tasks,
            new StartNoteDerivedTaskRequest(taskId, owner.UserId, material.VersionId, null,
                new(model.Id, model.Revision, model.BaseUrl, true)));
        Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);
        var startJson = await startResponse.Content.ReadAsStringAsync();
        using (var document = JsonDocument.Parse(startJson))
        {
            var data = document.RootElement.GetProperty("data");
            Assert.True(data.TryGetProperty("steps", out var steps));
            Assert.True(steps[0].TryGetProperty("attempts", out var attempts));
            Assert.True(attempts[0].TryGetProperty("requestId", out _));
            Assert.True(data.TryGetProperty("coverage", out _));
        }
        var started = JsonSerializer.Deserialize<ApiResponse<NoteDerivedTaskDto>>(startJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Data!;
        Assert.Equal(taskId, started.TaskId);
        Assert.Null(started.AsrTaskId);
        Assert.Equal("Queued", started.Phase);
        Assert.Equal(3, started.Steps.Count);
        Assert.DoesNotContain(started.Issues, issue => issue.Code == "asr_required");

        var recordArtifact = started.Artifacts.Single(x =>
            x.Kind == NoteDerivedArtifactKind.CompleteRecord);
        var recordLocator = Locator(owner.UserId, recordArtifact.ArtifactId);
        File.Delete(recordLocator);
        var replay = await Data<NoteDerivedTaskDto>(await client.PostAsJsonAsync(Tasks,
            new StartNoteDerivedTaskRequest(taskId, owner.UserId, material.VersionId, null,
                new(model.Id, model.Revision, model.BaseUrl, true))));
        Assert.Equal(started.Revision, replay.Revision);
        Assert.True(File.Exists(recordLocator));

        var analysisArtifact = started.Artifacts.Single(x =>
            x.Kind == NoteDerivedArtifactKind.IndependentAnalysis);
        var analysisLocator = Locator(owner.UserId, analysisArtifact.ArtifactId);
        File.Delete(analysisLocator);
        _ = await Data<NoteDerivedTaskDto>(await client.GetAsync($"{Tasks}/{taskId}"));
        Assert.True(File.Exists(analysisLocator));
    }

    [Fact]
    public async Task AsrTaskMissingOneRebuiltSliceCreatesStructuredBlockedTask()
    {
        var admin = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-admin-missing-slice-" + Guid.NewGuid().ToString("N"), "admin");
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-missing-slice-" + Guid.NewGuid().ToString("N"), "admin");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var model = await CreateModelAsync(admin.AccessToken);
        var material = NoteDerivedFixture.CreateMaterial(audioSamples: 16_000 * 121);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, owner.UserId, material);
        var version = await materials.GetAsync(owner.UserId, material.VersionId, default);
        var expected = NoteAsrPlan.Build(version);
        Assert.Equal(3, expected.Count);

        var asrTaskId = Guid.NewGuid();
        var asrStore = _factory.Services.GetRequiredService<NoteAsrTaskStore>();
        await asrStore.CreateAsync(owner.UserId,
            new StartNoteAsrRequest(asrTaskId, owner.UserId, material.VersionId,
                new(Guid.NewGuid(), Guid.NewGuid(), "https://synthetic.invalid/v1/chat/completions",
                    "mimo-asr", "1", true)),
            version, expected.Take(2).ToList(), default);
        await asrStore.UpdateAsync(owner.UserId, asrTaskId, state =>
        {
            foreach (var step in state.Steps)
            {
                step.Current.Status = "Succeeded";
                step.Current.LogId = Guid.NewGuid();
            }
        }, default);

        var started = await Data<NoteDerivedTaskDto>(await client.PostAsJsonAsync(Tasks,
            new StartNoteDerivedTaskRequest(Guid.NewGuid(), owner.UserId, material.VersionId, asrTaskId,
                new(model.Id, model.Revision, model.BaseUrl, true))));
        Assert.Equal("Blocked", started.Phase);
        Assert.Contains(started.Issues, issue => issue.Code == "asr_segment_set_mismatch");
        Assert.False(started.Coverage.Complete);
        Assert.All(started.Steps, step => Assert.Equal("Queued", step.Status));
    }

    [Fact]
    public async Task TamperedDocumentMarkdownBlocksTaskBeforeAnyModelSend()
    {
        var admin = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-admin-markdown-" + Guid.NewGuid().ToString("N"), "admin");
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-markdown-" + Guid.NewGuid().ToString("N"), "admin");
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var model = await CreateModelAsync(admin.AccessToken);
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, owner.UserId, material);

        var binaries = _factory.Services.GetRequiredService<ManagedBinaryStore>();
        var markdownPart = binaries.ObjectPath(owner.UserId, ManagedBinaryStore.NoteParts,
            material.VersionId, NoteMaterialManifestValidator.Hash("1/0"));
        var bytes = await File.ReadAllBytesAsync(markdownPart);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(markdownPart, bytes);

        var started = await Data<NoteDerivedTaskDto>(await client.PostAsJsonAsync(Tasks,
            new StartNoteDerivedTaskRequest(Guid.NewGuid(), owner.UserId, material.VersionId, null,
                new(model.Id, model.Revision, model.BaseUrl, true))));
        Assert.Equal("Blocked", started.Phase);
        Assert.Contains(started.Issues, issue => issue.Code == "markdown_unreadable");
        Assert.False(started.Coverage.Complete);
    }

    [Fact]
    public async Task ManualCasConflictReturnsImmutableCandidate_AndOtherOwnerGetsNotFound()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-manual-" + Guid.NewGuid().ToString("N"));
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-other-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var otherClient = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        var artifact = await store.EnsureArtifactAsync(owner.UserId, Guid.NewGuid(),
            NoteDerivedArtifactKind.CompleteRecord, default);
        var generatedId = Guid.NewGuid();
        await store.AppendGeneratedAsync(owner.UserId, artifact.ArtifactId,
            Draft(owner.UserId, artifact, generatedId, "生成完整记录"), default);
        var generated = await store.GetArtifactAsync(owner.UserId, artifact.ArtifactId, default);
        var selected = await store.SelectHeadAsync(owner.UserId, artifact.ArtifactId,
            new(generated.HeadRevision, generatedId), default);

        var first = new SaveNoteDerivedManualRevisionRequest(
            Guid.NewGuid(), selected.Revision, selected.HeadVersionId, "人工稿 A");
        var matched = await Data<NoteDerivedMutationDto>(await client.PostAsJsonAsync(
            $"{Artifacts}/{artifact.ArtifactId}/manual-revisions", first));
        Assert.False(matched.HasConflict);
        Assert.True(matched.IsHead);
        Assert.Equal(first.RevisionId, matched.Artifact.HeadVersionId);

        var stale = new SaveNoteDerivedManualRevisionRequest(
            Guid.NewGuid(), selected.Revision, selected.HeadVersionId, "并发人工稿 B");
        var conflicted = await Data<NoteDerivedMutationDto>(await client.PostAsJsonAsync(
            $"{Artifacts}/{artifact.ArtifactId}/manual-revisions", stale));
        Assert.True(conflicted.HasConflict);
        Assert.False(conflicted.IsHead);
        Assert.Equal(first.RevisionId, conflicted.Artifact.HeadVersionId);
        var candidate = await Data<NoteDerivedVersionDto>(await client.GetAsync(
            $"{Artifacts}/{artifact.ArtifactId}/versions/{stale.RevisionId}"));
        Assert.Equal("并发人工稿 B", candidate.ContentMarkdown);
        Assert.True(candidate.HasConflict);

        var selectedB = await Data<NoteDerivedArtifactDto>(await client.PostAsJsonAsync(
            $"{Artifacts}/{artifact.ArtifactId}/select",
            new SelectNoteDerivedVersionRequest(conflicted.Artifact.Revision, stale.RevisionId)));
        Assert.Equal(stale.RevisionId, selectedB.HeadVersionId);

        // Replaying an earlier RevisionId must return its original result, not move the human head back.
        var replayedA = await Data<NoteDerivedMutationDto>(await client.PostAsJsonAsync(
            $"{Artifacts}/{artifact.ArtifactId}/manual-revisions", first));
        Assert.False(replayedA.HasConflict);
        Assert.False(replayedA.IsHead);
        Assert.Equal(stale.RevisionId, replayedA.Artifact.HeadVersionId);
        var replayedB = await Data<NoteDerivedMutationDto>(await client.PostAsJsonAsync(
            $"{Artifacts}/{artifact.ArtifactId}/manual-revisions", stale));
        Assert.True(replayedB.HasConflict);
        Assert.True(replayedB.IsHead);
        Assert.Equal(stale.RevisionId, replayedB.Artifact.HeadVersionId);

        var staleSelect = await client.PostAsJsonAsync($"{Artifacts}/{artifact.ArtifactId}/select",
            new SelectNoteDerivedVersionRequest(conflicted.Artifact.Revision, first.RevisionId));
        Assert.Equal(HttpStatusCode.Conflict, staleSelect.StatusCode);
        Assert.Equal(40901, (await AuthRegistrationTestHost.ReadErrorAsync(staleSelect)).Code);

        Assert.Equal(HttpStatusCode.NotFound,
            (await otherClient.GetAsync($"{Artifacts}/{artifact.ArtifactId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await otherClient.GetAsync($"{Artifacts}/{artifact.ArtifactId}/versions/{stale.RevisionId}")).StatusCode);
    }

    [Fact]
    public async Task VersionEndpointPreservesStructuredEmptyAndLegacyNullRecommendations()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-recommendation-version-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();

        var structured = await store.EnsureArtifactAsync(owner.UserId, Guid.NewGuid(),
            NoteDerivedArtifactKind.CompleteRecord, default);
        var structuredVersionId = Guid.NewGuid();
        await store.AppendGeneratedAsync(owner.UserId, structured.ArtifactId,
            Draft(owner.UserId, structured, structuredVersionId, "结构化正文") with
            {
                Recommendations = []
            }, default);
        var structuredVersion = await Data<NoteDerivedVersionDto>(await client.GetAsync(
            $"{Artifacts}/{structured.ArtifactId}/versions/{structuredVersionId}"));

        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<NoteDerivedTaskSuggestionDraft>>(
            structuredVersion.Recommendations));
        Assert.Equal("结构化正文", structuredVersion.ContentMarkdown);

        var legacy = await store.EnsureArtifactAsync(owner.UserId, Guid.NewGuid(),
            NoteDerivedArtifactKind.CompleteRecord, default);
        var legacyVersionId = Guid.NewGuid();
        await store.AppendGeneratedAsync(owner.UserId, legacy.ArtifactId,
            Draft(owner.UserId, legacy, legacyVersionId, "旧式 Markdown 正文"), default);
        var legacyVersion = await Data<NoteDerivedVersionDto>(await client.GetAsync(
            $"{Artifacts}/{legacy.ArtifactId}/versions/{legacyVersionId}"));

        Assert.Null(legacyVersion.Recommendations);
        Assert.Equal("旧式 Markdown 正文", legacyVersion.ContentMarkdown);
    }

    [Fact]
    public async Task DisabledOrdinaryAccountCannotReadOrMutateDerivedResources()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-disabled-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var noteId = Guid.NewGuid();
        var sourceVersionId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        await store.CreateTaskAsync(owner.UserId,
            new(taskId, owner.UserId, sourceVersionId, null,
                new(Guid.NewGuid(), Guid.NewGuid(), "https://synthetic.invalid/v1/", true)),
            Plan(owner.UserId, noteId, sourceVersionId, 1), "disabled-task", default);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            var user = await db.Users.SingleAsync(x => x.Id == owner.UserId);
            user.IsActive = false;
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{Tasks}/{taskId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.GetAsync($"{Artifacts}?noteId={noteId}")).StatusCode);
    }

    [Fact]
    public async Task SoftDeleteMovesNoteToRecycleBinAndLeavesOwnerMaterialsAndTasksReadable()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-delete-owner-" + Guid.NewGuid().ToString("N"));
        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-delete-other-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        using var otherClient = AuthRegistrationTestHost.Authed(_factory, other.AccessToken);
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, owner.UserId, material);
        var store = _factory.Services.GetRequiredService<NoteDerivedStore>();
        var plan = new NoteDerivedPlanner().Build(NoteDerivedFixture.Snapshot(material));
        var taskId = Guid.NewGuid();
        var state = await store.CreateTaskAsync(owner.UserId,
            new(taskId, owner.UserId, material.VersionId, null,
                new(Guid.NewGuid(), Guid.NewGuid(), "https://synthetic.invalid/v1/", true)),
            plan, "delete-owner-task", default);

        var held = store.TryRunLease(owner.UserId, taskId);
        Assert.NotNull(held);
        using (held)
        {
            var deleted = await client.DeleteAsync($"/api/v1/native-notes/{material.NoteId}");
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            var deletion = (await deleted.Content.ReadFromJsonAsync<ApiResponse<NativeNoteDeletedItem>>())!.Data!;
            Assert.Equal(material.NoteId, deletion.NoteId);
            Assert.Equal(material.VersionId, deletion.CurrentVersionId);
        }

        var otherUnavailable = await otherClient.DeleteAsync($"/api/v1/native-notes/{material.NoteId}");
        Assert.Equal(HttpStatusCode.NotFound, otherUnavailable.StatusCode);
        Assert.Equal(40401, (await AuthRegistrationTestHost.ReadErrorAsync(otherUnavailable)).Code);
        var activeLookup = await client.GetAsync($"/api/v1/native-notes/{material.NoteId}/current");
        Assert.Equal(HttpStatusCode.Conflict, activeLookup.StatusCode);
        Assert.Equal(40901, (await AuthRegistrationTestHost.ReadErrorAsync(activeLookup)).Code);
        Assert.NotNull(await materials.GetDeletedAsync(owner.UserId, material.NoteId, default));
        Assert.Equal(taskId, (await store.ReadTaskAsync(owner.UserId, taskId, default)).Request.TaskId);
        Assert.Equal(material.VersionId,
            (await materials.GetForReadOnlyAsync(owner.UserId, material.VersionId, default)).Upload.VersionId);
        var artifacts = await store.ListArtifactsAsync(owner.UserId, material.NoteId, default);
        Assert.Equal(2, artifacts.Count);
        Assert.Contains(artifacts, artifact => artifact.ArtifactId == state.CompleteRecordArtifactId);
        Assert.Contains(artifacts, artifact => artifact.ArtifactId == state.IndependentAnalysisArtifactId);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{Tasks}/{taskId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await otherClient.GetAsync($"{Tasks}/{taskId}")).StatusCode);
    }

    [Fact]
    public async Task SoftDeletedNote_KeepsMaterialsReadOnly_AndRejectsNewAsrDerivedAndProcessingStarts()
    {
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(_factory,
            "derived-deleted-start-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(_factory, owner.AccessToken);
        var material = NoteDerivedFixture.CreateMaterial(withAudio: false);
        var materials = _factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await NoteDerivedFixture.UploadAsync(materials, owner.UserId, material);

        var deleted = await client.DeleteAsync($"/api/v1/native-notes/{material.NoteId}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        var materialRead = await client.GetAsync($"/api/v1/native-notes/versions/{material.VersionId}");
        Assert.Equal(HttpStatusCode.OK, materialRead.StatusCode);
        var activeRead = await client.GetAsync($"/api/v1/native-notes/{material.NoteId}/current");
        Assert.Equal(HttpStatusCode.Conflict, activeRead.StatusCode);

        var asr = await client.PostAsJsonAsync("/api/v1/native-notes/asr-tasks/",
            new StartNoteAsrRequest(Guid.NewGuid(), owner.UserId, material.VersionId, null));
        Assert.Equal(HttpStatusCode.Conflict, asr.StatusCode);
        Assert.Equal(40901, (await AuthRegistrationTestHost.ReadErrorAsync(asr)).Code);

        var derived = await client.PostAsJsonAsync(Tasks,
            new StartNoteDerivedTaskRequest(Guid.NewGuid(), owner.UserId, material.VersionId, null,
                new NoteDerivedGenerationConsent(Guid.NewGuid(), Guid.NewGuid(),
                    "https://synthetic.invalid/v1/", true)));
        Assert.Equal(HttpStatusCode.Conflict, derived.StatusCode);
        Assert.Equal(40901, (await AuthRegistrationTestHost.ReadErrorAsync(derived)).Code);

        var processing = await client.PostAsJsonAsync("/api/v1/native-notes/processing/start",
            new StartNoteProcessingRequest(material.NoteId, material.VersionId,
                new NoteProcessingConsent(
                    NoteProcessingAuthorizationPurpose.NativeNoteProcessing,
                    NoteProcessingAuthorizationPurpose.MaterialScope,
                    NoteProcessingAuthorizationRules.CostNotice,
                    PossibleChargeAcknowledged: true,
                    Confirmed: true,
                    AuthorizationRevision: Guid.NewGuid())));
        Assert.Equal(HttpStatusCode.Conflict, processing.StatusCode);
        Assert.Equal(40901, (await AuthRegistrationTestHost.ReadErrorAsync(processing)).Code);
    }

    private static NoteDerivedPlan Plan(Guid owner, Guid noteId, Guid sourceVersionId, int stepCount)
    {
        var input = new NoteDerivedInputSnapshot(owner, noteId, sourceVersionId, null, null,
            "input-sha", "manifest-sha", "合成笔记", "正文",
            [new(0, Guid.NewGuid(), "正文")], [], [], []);
        var coverage = new NoteDerivedCoverageDto(1, 0, 0, 0, 0, 0, 0, 0, 0, true, []);
        var steps = Enumerable.Range(0, stepCount).Select(index => new NoteDerivedPlanStep(
            $"image-batch:{index + 1:D4}", NoteDerivedStepKind.ImageEvidence, [], [], 1)).ToArray();
        return new(NoteDerivedLimits.PlanVersion, input, steps, coverage);
    }

    private static NoteDerivedVersionDraft Draft(Guid owner, NoteDerivedArtifactState artifact,
        Guid versionId, string content) => new(
        versionId,
        artifact.Kind,
        null,
        null,
        artifact.NoteId,
        null,
        content,
        "input-sha",
        "manifest-sha",
        NoteDerivedLimits.PlanVersion,
        "prompt-v1",
        Guid.NewGuid(),
        Guid.NewGuid(),
        Guid.NewGuid(),
        "https://synthetic.invalid/v1/",
        new NoteDerivedCoverageDto(1, 0, 0, 1, 1, 1, 1, 1, 1, true, []));

    private static NoteDerivedVersionDraft DiagnosticDraft(NoteDerivedArtifactState artifact,
        Guid versionId, Guid generationTaskId, string content) => new(
        versionId,
        artifact.Kind,
        null,
        null,
        artifact.NoteId,
        generationTaskId,
        content,
        "input-sha",
        "manifest-sha",
        "plan-v1",
        "prompt-v1",
        Guid.NewGuid(),
        Guid.NewGuid(),
        Guid.NewGuid(),
        "https://internal.example/v1/",
        new NoteDerivedCoverageDto(1, 0, 0, 0, 0, 0, 0, 0, 0, false,
            [new NoteDerivedIssueDto("provider_error",
                "读取 /data/private/secret.md 失败 sha256=" + new string('a', 64),
                "private/secret.md", Guid.NewGuid().ToString("D"), "image-batch:0001")]));

    private async Task<AiModelDto> CreateModelAsync(string adminAccessToken)
    {
        using var adminClient = AuthRegistrationTestHost.Authed(_factory, adminAccessToken);
        var model = await Data<AiModelDto>(await adminClient.PostAsJsonAsync("/api/v1/ai/models",
            new SaveAiModelRequest("派生本机模型-" + Guid.NewGuid().ToString("N"),
                "https://synthetic.invalid/v1", "fixture-derived", true,
                [AiModelCapability.Text, AiModelCapability.Vision], 30, 1024, "synthetic-derived-key")));
        var settings = await Data<AiModelSettingsDto>(
            await adminClient.GetAsync("/api/v1/ai/model-settings"));
        _ = await Data<AiModelSettingsDto>(await adminClient.PutAsJsonAsync(
            "/api/v1/ai/model-settings", new SaveAiModelSettingsRequest(
                settings.Revision, true, model.Id, model.Id, null)));
        return model;
    }

    private string Locator(Guid owner, Guid artifactId) => Path.Combine(
        _root, "materials", "derived", owner.ToString("D"), "artifact-index",
        artifactId.ToString("D") + ".json");

    private static async Task<T> Data<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ApiResponse<T>>())!.Data!;
    }

    public void Dispose()
    {
        _factory.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
