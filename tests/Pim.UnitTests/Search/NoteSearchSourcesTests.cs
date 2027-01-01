using System.Net;
using System.Net.Http.Json;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Ai;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Module.Calendar.Entities;
using Pim.UnitTests.Api;
using Pim.UnitTests.Notes;
using Xunit;

namespace Pim.UnitTests.Search;

public sealed class NoteSearchSourcesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "pim-note-search-sources", Guid.NewGuid().ToString("N"));
    private static readonly byte[] PhotoPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGP8oKHBwMDAxMDAwMDAAAAP8gFEwVJxKAAAAABJRU5ErkJggg==");
    private static readonly byte[] InkPng = NoteDerivedFixture.CreateRgbaPng(
        320, 200, 255, 255, 255, 255);

    [Fact]
    public async Task NoteFieldsScopeAppliesBeforeMatchingAndKeepsTheRealDisplayTitle()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-scope-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var note = await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "范围标题", 1_700_000_000_000L, 1_700_000_000_000L,
            Guid.NewGuid(), Guid.NewGuid(), null, 1,
            [Markdown("正文词")],
            Summary: "总结词", Overview: "概览词", Tags: ["标签词"]));

        var body = await SearchAsync(client,
            "q=%E6%AD%A3%E6%96%87%E8%AF%8D&scope=note&noteFields=body");
        var bodyItem = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal("范围标题", bodyItem.GetProperty("title").GetString());
        Assert.Equal("body",
            Assert.Single(bodyItem.GetProperty("matchedFields").EnumerateArray()).GetString());
        var bodyLocation = Assert.Single(bodyItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal("body", bodyLocation.GetProperty("field").GetString());
        Assert.Equal("正文", bodyLocation.GetProperty("label").GetString());
        Assert.Equal(1, bodyLocation.GetProperty("index").GetInt32());
        Assert.Equal(note.NoteId.ToString("D"), bodyItem.GetProperty("id").GetString());

        // Range selection is applied before matching: a summary term cannot satisfy an
        // all-contains query when only body is selected, but the same note can satisfy it
        // once the summary range is selected too.
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E6%AD%A3%E6%96%87%E8%AF%8D%20%E6%80%BB%E7%BB%93%E8%AF%8D&scope=note&match=all&noteFields=body"));
        Assert.Equal(1, await SearchTotalAsync(client,
            "q=%E6%AD%A3%E6%96%87%E8%AF%8D%20%E6%80%BB%E7%BB%93%E8%AF%8D&scope=note&match=all&noteFields=body%2Csummary"));

        // Explicit empty scope is not "all"; omitted scope still selects every confirmed class.
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E6%AD%A3%E6%96%87%E8%AF%8D&scope=note&noteFields="));
        Assert.Equal(1, await SearchTotalAsync(client,
            "q=%E6%AD%A3%E6%96%87%E8%AF%8D&scope=note"));
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E6%AD%A3%E6%96%87%E8%AF%8D&scope=note&noteFields=title"));

        // Other domains ignore note field selection, while removed legacy parameters are rejected.
        await SeedTaskAsync(factory, owner.UserId, "正文词任务");
        var taskData = await SearchAsync(client,
            "q=%E6%AD%A3%E6%96%87%E8%AF%8D&scope=task&noteFields=body");
        Assert.Contains(taskData.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("domain").GetString() == "task");
        using var legacy = await client.GetAsync(
            "/api/v1/search?q=%E6%AD%A3%E6%96%87%E8%AF%8D&type=note&limit=10");
        Assert.Equal(HttpStatusCode.BadRequest, legacy.StatusCode);
        Assert.Equal(40001, (await AuthRegistrationTestHost.ReadErrorAsync(legacy)).Code);

        using var invalid = await client.GetAsync("/api/v1/search?q=x&noteFields=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(40001, (await AuthRegistrationTestHost.ReadErrorAsync(invalid)).Code);
    }

    [Fact]
    public async Task LegacyTranscriptHitCarriesTaskVersionAndZeroBasedSegmentIdentity()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-transcript-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var note = await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "转写标题", 1_700_000_000_000L, 1_700_000_000_000L,
            Guid.NewGuid(), Guid.NewGuid(), null, 1, [Markdown("没有转写词的正文")]));
        var taskId = await SeedLegacyTranscriptAsync(factory, owner.UserId, note.VersionId,
            segmentIndex: 1, text: "合成转写词Q3");

        var data = await SearchAsync(client,
            "q=%E5%90%88%E6%88%90%E8%BD%AC%E5%86%99%E8%AF%8DQ3&scope=note&noteFields=transcript");
        var item = Assert.Single(data.GetProperty("items").EnumerateArray());
        Assert.Equal("转写标题", item.GetProperty("title").GetString());
        var location = Assert.Single(item.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal("transcript", location.GetProperty("field").GetString());
        Assert.Equal(2, location.GetProperty("index").GetInt32());
        Assert.Equal(1, location.GetProperty("segmentIndex").GetInt32());
        Assert.Equal(taskId, location.GetProperty("taskId").GetGuid());
        Assert.Equal(note.VersionId, location.GetProperty("versionId").GetGuid());
        Assert.Equal(JsonValueKind.Null, location.GetProperty("evidenceId").ValueKind);
        Assert.Contains("合成转写词Q3", location.GetProperty("excerpt").GetString());

        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E5%90%88%E6%88%90%E8%BD%AC%E5%86%99%E8%AF%8DQ3&scope=note&noteFields=body"));
    }

    [Fact]
    public async Task TranscriptFromAnOlderVersionDoesNotBleedIntoTheCurrentVersion()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-transcript-version-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var noteId = Guid.NewGuid();
        var firstVersion = Guid.NewGuid();
        var first = await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "旧版标题", 1_700_000_000_000L, 1_700_000_000_000L,
            noteId, firstVersion, null, 1, [Markdown("旧版正文")]));
        await SeedLegacyTranscriptAsync(factory, owner.UserId, first.VersionId,
            segmentIndex: 1, text: "只在旧版存在的转写词Q7");

        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "新版标题", 1_700_000_000_000L, 1_700_000_100_000L,
            noteId, Guid.NewGuid(), firstVersion, 2, [Markdown("新版正文")]));

        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E5%8F%AA%E5%9C%A8%E6%97%A7%E7%89%88%E5%AD%98%E5%9C%A8%E7%9A%84%E8%BD%AC%E5%86%99%E8%AF%8DQ7&scope=note&noteFields=transcript"));
        Assert.Equal(1, await SearchTotalAsync(client,
            "q=%E6%96%B0%E7%89%88%E6%AD%A3%E6%96%87&scope=note&noteFields=body"));
    }

    [Fact]
    public async Task PendingConflictIsSearchableAsASeparateVersionAndNeverSplitsAllMatch()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-conflict-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var noteId = Guid.NewGuid();
        var currentVersion = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "冲突笔记", 1_700_000_000_000L, 1_700_000_000_000L,
            noteId, currentVersion, null, 1, [Markdown("周六复核")], Summary: "学习率"));
        var pendingVersion = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "冲突笔记", 1_700_000_000_000L, 1_700_000_100_000L,
            noteId, pendingVersion, Guid.NewGuid(), 2,
            [Markdown("周五复核 实验数据")], Summary: "学习率"));

        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E5%91%A8%E4%BA%94%20%E5%91%A8%E5%85%AD&scope=note&match=all&noteFields=body"));
        var any = await SearchAsync(client,
            "q=%E5%91%A8%E4%BA%94%20%E5%91%A8%E5%85%AD&scope=note&match=any&noteFields=body");
        var anyItem = Assert.Single(any.GetProperty("items").EnumerateArray());
        Assert.True(anyItem.GetProperty("hasConflict").GetBoolean());
        Assert.Equal("server", anyItem.GetProperty("sourceState").GetString());
        var anyLocations = anyItem.GetProperty("fieldLocations").EnumerateArray().ToArray();
        Assert.Equal(2, anyLocations.Length);
        Assert.Contains(anyLocations, item =>
            item.GetProperty("versionId").GetGuid() == pendingVersion &&
            item.GetProperty("pending").GetBoolean());
        Assert.Contains(anyLocations, item =>
            item.GetProperty("versionId").GetGuid() == currentVersion &&
            !item.GetProperty("pending").GetBoolean());

        var pending = await SearchAsync(client,
            "q=%E5%91%A8%E4%BA%94&scope=note&noteFields=body");
        var pendingItem = Assert.Single(pending.GetProperty("items").EnumerateArray());
        Assert.True(pendingItem.GetProperty("hasConflict").GetBoolean());
        var pendingLocation = Assert.Single(
            pendingItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.True(pendingLocation.GetProperty("pending").GetBoolean());
        Assert.Equal(pendingVersion, pendingLocation.GetProperty("versionId").GetGuid());

        var cloud = await SearchAsync(client,
            "q=%E5%91%A8%E5%85%AD&scope=note&noteFields=body");
        var cloudItem = Assert.Single(cloud.GetProperty("items").EnumerateArray());
        Assert.True(cloudItem.GetProperty("hasConflict").GetBoolean());
        var cloudLocation = Assert.Single(
            cloudItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.False(cloudLocation.GetProperty("pending").GetBoolean());
        Assert.Equal(currentVersion, cloudLocation.GetProperty("versionId").GetGuid());

        Assert.Equal(1, await SearchTotalAsync(client,
            "q=%E5%91%A8%E4%BA%94%20%E5%AD%A6%E4%B9%A0%E7%8E%87&scope=note&match=all&noteFields=body%2Csummary"));

        var materials = factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await materials.PromoteAsync(owner.UserId, pendingVersion, currentVersion);

        var promoted = await SearchAsync(client,
            "q=%E5%91%A8%E4%BA%94&scope=note&noteFields=body");
        var promotedItem = Assert.Single(promoted.GetProperty("items").EnumerateArray());
        Assert.False(promotedItem.GetProperty("hasConflict").GetBoolean());
        var promotedLocation = Assert.Single(
            promotedItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.False(promotedLocation.GetProperty("pending").GetBoolean());
        Assert.Equal(pendingVersion, promotedLocation.GetProperty("versionId").GetGuid());
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E5%91%A8%E5%85%AD&scope=note&noteFields=body"));
        Assert.Equal(1, await SearchTotalAsync(client,
            "q=%E5%AE%9E%E9%AA%8C%E6%95%B0%E6%8D%AE&scope=note&noteFields=body"));
        var stale = await Assert.ThrowsAsync<DomainException>(() =>
            materials.PromoteAsync(owner.UserId, currentVersion, currentVersion));
        Assert.Equal(40901, stale.ErrorCode);
        Assert.Equal(1, await SearchTotalAsync(client,
            "q=%E5%91%A8%E4%BA%94&scope=note&noteFields=body"));
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E5%91%A8%E5%85%AD&scope=note&noteFields=body"));

        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-conflict-other-" + Guid.NewGuid().ToString("N"));
        using var otherClient = AuthRegistrationTestHost.Authed(factory, other.AccessToken);
        Assert.Equal(0, await SearchTotalAsync(otherClient,
            "q=%E5%91%A8%E4%BA%94&scope=note&noteFields=body"));
    }

    [Fact]
    public async Task SharedConflictPositionIsReportedOnlyAsTheCurrentOrdinarySource()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-shared-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var noteId = Guid.NewGuid();
        var currentVersion = Guid.NewGuid();
        const string sharedText = "共有兼容文字";
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "共享位置笔记", 1_700_000_000_000L, 1_700_000_000_000L,
            noteId, currentVersion, null, 1,
            [Markdown(sharedText), Markdown(sharedText + " 第二段"), Markdown("云端独有")]));
        var pendingVersion = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "共享位置笔记", 1_700_000_000_000L, 1_700_000_100_000L,
            noteId, pendingVersion, Guid.NewGuid(), 2,
            [Markdown(sharedText), Markdown(sharedText + " 第二段"), Markdown("候选独有")]));

        // Both versions contain the same block at the same position. The current ordinary
        // source owns that position; the candidate must not add a second pending copy.
        var shared = await SearchAsync(client, "q=" + Uri.EscapeDataString(sharedText) +
            "&scope=note&noteFields=body");
        var sharedItem = Assert.Single(shared.GetProperty("items").EnumerateArray());
        Assert.True(sharedItem.GetProperty("hasConflict").GetBoolean());
        var sharedLocation = Assert.Single(
            sharedItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal(currentVersion, sharedLocation.GetProperty("versionId").GetGuid());
        Assert.False(sharedLocation.GetProperty("pending").GetBoolean());
        Assert.Equal(1, sharedLocation.GetProperty("index").GetInt32());

        // Candidate-only text keeps its real pending identity.
        var pending = await SearchAsync(client, "q=" +
            Uri.EscapeDataString("候选独有") + "&scope=note&noteFields=body");
        var pendingLocation = Assert.Single(Assert.Single(
            pending.GetProperty("items").EnumerateArray())
            .GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal(pendingVersion, pendingLocation.GetProperty("versionId").GetGuid());
        Assert.True(pendingLocation.GetProperty("pending").GetBoolean());

        // `any(shared, candidate-only)` must keep the current shared position and still expose
        // the candidate-only block that follows two shared blocks in the same body label.
        var any = await SearchAsync(client, "q=" +
            Uri.EscapeDataString(sharedText + " 候选独有") +
            "&scope=note&match=any&noteFields=body");
        var anyLocations = Assert.Single(any.GetProperty("items").EnumerateArray())
            .GetProperty("fieldLocations").EnumerateArray().ToArray();
        Assert.Equal(2, anyLocations.Length);
        Assert.Contains(anyLocations, item =>
            item.GetProperty("versionId").GetGuid() == currentVersion &&
            !item.GetProperty("pending").GetBoolean() &&
            item.GetProperty("index").GetInt32() == 1);
        Assert.Contains(anyLocations, item =>
            item.GetProperty("versionId").GetGuid() == pendingVersion &&
            item.GetProperty("pending").GetBoolean() &&
            item.GetProperty("index").GetInt32() == 3);
    }

    [Fact]
    public async Task SameOrdinaryPositionWithDifferentFullTextKeepsOnlyCurrentLocation()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-excerpt-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var noteId = Guid.NewGuid();
        var currentVersion = Guid.NewGuid();
        const string term = "摘录词";
        var sharedPrefix = term + new string('共', 100);
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "同摘录笔记", 1_700_000_000_000L, 1_700_000_000_000L,
            noteId, currentVersion, null, 1,
            [Markdown(sharedPrefix + "当前尾部")]));
        var pendingVersion = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "同摘录笔记", 1_700_000_000_000L, 1_700_000_100_000L,
            noteId, pendingVersion, Guid.NewGuid(), 2,
            [Markdown(sharedPrefix + "候选尾部")]));

        var shared = await SearchAsync(client, "q=" + Uri.EscapeDataString(term) +
            "&scope=note&noteFields=body");
        var sharedItem = Assert.Single(shared.GetProperty("items").EnumerateArray());
        Assert.Equal("server", sharedItem.GetProperty("sourceState").GetString());
        var location = Assert.Single(sharedItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal(currentVersion, location.GetProperty("versionId").GetGuid());
        Assert.False(location.GetProperty("pending").GetBoolean());
        Assert.Equal(1, location.GetProperty("index").GetInt32());
    }

    [Fact]
    public async Task ConfirmingCloudResolvesOnlyViewedCandidateAndKeepsEveryOriginalPackage()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-resolve-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var noteId = Guid.NewGuid();
        var currentVersion = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "云端确认笔记", 1_700_000_000_000L, 1_700_000_000_000L,
            noteId, currentVersion, null, 1,
            [Markdown("周六复核 实验数据")], Summary: "学习率"));
        var firstPending = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "云端确认笔记", 1_700_000_000_000L, 1_700_000_100_000L,
            noteId, firstPending, Guid.NewGuid(), 2,
            [Markdown("周五复核 实验数据")], Summary: "学习率"));
        var secondPending = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "云端确认笔记", 1_700_000_000_000L, 1_700_000_200_000L,
            noteId, secondPending, Guid.NewGuid(), 3,
            [Markdown("周一复核 实验数据")], Summary: "学习率"));

        var beforeFirst = await SearchAsync(client,
            "q=%E5%91%A8%E4%BA%94&scope=note&noteFields=body");
        var beforeFirstLocation = Assert.Single(Assert.Single(
            beforeFirst.GetProperty("items").EnumerateArray())
            .GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal(firstPending, beforeFirstLocation.GetProperty("versionId").GetGuid());
        Assert.True(beforeFirstLocation.GetProperty("pending").GetBoolean());
        var beforeSecond = await SearchAsync(client,
            "q=%E5%91%A8%E4%B8%80&scope=note&noteFields=body");
        var beforeSecondLocation = Assert.Single(Assert.Single(
            beforeSecond.GetProperty("items").EnumerateArray())
            .GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal(secondPending, beforeSecondLocation.GetProperty("versionId").GetGuid());
        Assert.True(beforeSecondLocation.GetProperty("pending").GetBoolean());

        using var missingExpected = await client.PostAsJsonAsync(
            $"/api/v1/native-notes/versions/{firstPending:D}/resolve-conflict", new { });
        Assert.Equal(HttpStatusCode.BadRequest, missingExpected.StatusCode);
        Assert.Equal(40001, (await AuthRegistrationTestHost.ReadErrorAsync(missingExpected)).Code);

        using var resolvedResponse = await client.PostAsJsonAsync(
            $"/api/v1/native-notes/versions/{firstPending:D}/resolve-conflict",
            new { expectedCurrentVersionId = currentVersion });
        Assert.Equal(HttpStatusCode.OK, resolvedResponse.StatusCode);
        var resolved = (await AuthRegistrationTestHost.ReadJsonAsync(resolvedResponse))
            .GetProperty("data");
        Assert.Equal(firstPending, resolved.GetProperty("versionId").GetGuid());
        Assert.Equal(currentVersion, resolved.GetProperty("currentVersionId").GetGuid());
        Assert.Equal("Uploaded", resolved.GetProperty("phase").GetString());
        Assert.False(resolved.GetProperty("isCurrent").GetBoolean());
        Assert.False(resolved.GetProperty("hasConflict").GetBoolean());
        var list = (await AuthRegistrationTestHost.ReadJsonAsync(
            await client.GetAsync("/api/v1/native-notes?limit=20"))).GetProperty("data");
        var conflictItem = Assert.Single(list.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("noteId").GetGuid() == noteId);
        Assert.True(conflictItem.GetProperty("hasConflict").GetBoolean());
        Assert.Equal(currentVersion, conflictItem.GetProperty("currentVersionId").GetGuid());

        // Confirming one candidate must not merge its content into current or close another
        // candidate that was submitted concurrently.
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E5%91%A8%E4%BA%94&scope=note&noteFields=body"));
        var cloud = await SearchAsync(client,
            "q=%E5%91%A8%E5%85%AD&scope=note&noteFields=body");
        var cloudItem = Assert.Single(cloud.GetProperty("items").EnumerateArray());
        var cloudLocation = Assert.Single(
            cloudItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal(currentVersion, cloudLocation.GetProperty("versionId").GetGuid());
        Assert.False(cloudLocation.GetProperty("pending").GetBoolean());
        var stillPending = await SearchAsync(client,
            "q=%E5%91%A8%E4%B8%80&scope=note&noteFields=body");
        var stillPendingLocation = Assert.Single(Assert.Single(
            stillPending.GetProperty("items").EnumerateArray())
            .GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal(secondPending, stillPendingLocation.GetProperty("versionId").GetGuid());
        Assert.True(stillPendingLocation.GetProperty("pending").GetBoolean());

        // Every confirmed candidate package stays readable by its original version id, including
        // its bundle, even though it is no longer a search source.
        using var candidate = await client.GetAsync(
            $"/api/v1/native-notes/versions/{firstPending:D}");
        Assert.Equal(HttpStatusCode.OK, candidate.StatusCode);
        var candidateData = (await AuthRegistrationTestHost.ReadJsonAsync(candidate))
            .GetProperty("data");
        Assert.Equal("Uploaded", candidateData.GetProperty("upload").GetProperty("phase")
            .GetString());
        Assert.False(candidateData.GetProperty("upload").GetProperty("hasConflict").GetBoolean());
        Assert.Equal(firstPending, candidateData.GetProperty("upload").GetProperty("versionId")
            .GetGuid());
        var candidateBody = NoteBodyText(candidateData.GetProperty("inputJson").GetString()!);
        Assert.Contains("周五复核", candidateBody, StringComparison.Ordinal);
        Assert.Contains("实验数据", candidateBody, StringComparison.Ordinal);
        Assert.DoesNotContain("周六复核", candidateBody, StringComparison.Ordinal);
        var candidateBundleBody = NoteBodyText(await ReadBundleEntryAsync(
            client, firstPending, "material-version.json"));
        Assert.Contains("周五复核", candidateBundleBody, StringComparison.Ordinal);
        Assert.Contains("实验数据", candidateBundleBody, StringComparison.Ordinal);

        // The cloud package is a distinct original package and must still read back unchanged.
        var cloudPackage = (await AuthRegistrationTestHost.ReadJsonAsync(
            await client.GetAsync($"/api/v1/native-notes/versions/{currentVersion:D}")))
            .GetProperty("data");
        Assert.Equal(currentVersion, cloudPackage.GetProperty("upload").GetProperty("versionId")
            .GetGuid());
        var cloudBody = NoteBodyText(cloudPackage.GetProperty("inputJson").GetString()!);
        Assert.Contains("周六复核", cloudBody, StringComparison.Ordinal);
        Assert.Contains("实验数据", cloudBody, StringComparison.Ordinal);
        Assert.DoesNotContain("周五复核", cloudBody, StringComparison.Ordinal);
        var cloudBundleBody = NoteBodyText(await ReadBundleEntryAsync(
            client, currentVersion, "material-version.json"));
        Assert.Contains("周六复核", cloudBundleBody, StringComparison.Ordinal);
        Assert.Contains("实验数据", cloudBundleBody, StringComparison.Ordinal);

        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-resolve-other-" + Guid.NewGuid().ToString("N"));
        using var otherClient = AuthRegistrationTestHost.Authed(factory, other.AccessToken);
        using var otherResolve = await otherClient.PostAsJsonAsync(
            $"/api/v1/native-notes/versions/{secondPending:D}/resolve-conflict",
            new { expectedCurrentVersionId = currentVersion });
        Assert.Equal(HttpStatusCode.NotFound, otherResolve.StatusCode);

        using var secondResolved = await client.PostAsJsonAsync(
            $"/api/v1/native-notes/versions/{secondPending:D}/resolve-conflict",
            new { expectedCurrentVersionId = currentVersion });
        Assert.Equal(HttpStatusCode.OK, secondResolved.StatusCode);
        var afterSecond = (await AuthRegistrationTestHost.ReadJsonAsync(
            await client.GetAsync("/api/v1/native-notes?limit=20"))).GetProperty("data");
        var resolvedItem = Assert.Single(afterSecond.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("noteId").GetGuid() == noteId);
        Assert.False(resolvedItem.GetProperty("hasConflict").GetBoolean());
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E5%91%A8%E4%B8%80&scope=note&noteFields=body"));

        // Content shared by both versions remains visible from the ordinary current source only.
        var shared = await SearchAsync(client,
            "q=%E5%AE%9E%E9%AA%8C%E6%95%B0%E6%8D%AE&scope=note&noteFields=body");
        var sharedItem = Assert.Single(shared.GetProperty("items").EnumerateArray());
        var sharedLocation = Assert.Single(
            sharedItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal(currentVersion, sharedLocation.GetProperty("versionId").GetGuid());
        Assert.False(sharedLocation.GetProperty("pending").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(
            $"/api/v1/native-notes/versions/{firstPending:D}/bundle")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(
            $"/api/v1/native-notes/versions/{secondPending:D}/bundle")).StatusCode);

        // A candidate still pending after the cloud advances must reject the stale expectation
        // without deleting either package.
        var staleCandidate = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "云端确认笔记", 1_700_000_000_000L, 1_700_000_300_000L,
            noteId, staleCandidate, Guid.NewGuid(), 4,
            [Markdown("周二复核")], Summary: "学习率"));
        var newerCurrent = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "云端确认笔记", 1_700_000_000_000L, 1_700_000_400_000L,
            noteId, newerCurrent, currentVersion, 5,
            [Markdown("周日更新")], Summary: "学习率"));
        using var stale = await client.PostAsJsonAsync(
            $"/api/v1/native-notes/versions/{staleCandidate:D}/resolve-conflict",
            new { expectedCurrentVersionId = currentVersion });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(40901, (await AuthRegistrationTestHost.ReadErrorAsync(stale)).Code);
        var current = (await AuthRegistrationTestHost.ReadJsonAsync(
            await client.GetAsync($"/api/v1/native-notes/{noteId:D}/current")))
            .GetProperty("data");
        Assert.Equal(newerCurrent, current.GetProperty("upload").GetProperty("versionId")
            .GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(
            $"/api/v1/native-notes/versions/{staleCandidate:D}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(
            $"/api/v1/native-notes/versions/{newerCurrent:D}")).StatusCode);
        var staleSource = await SearchAsync(client,
            "q=%E5%91%A8%E4%BA%8C&scope=note&noteFields=body");
        var staleLocation = Assert.Single(Assert.Single(
            staleSource.GetProperty("items").EnumerateArray())
            .GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal(staleCandidate, staleLocation.GetProperty("versionId").GetGuid());
        Assert.True(staleLocation.GetProperty("pending").GetBoolean());
    }

    [Fact]
    public async Task ConfirmingCloudKeepsCandidateOnlyCompatibleEditsInANewCurrentVersion()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-compatible-merge-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var noteId = Guid.NewGuid();
        var dateBlock = Guid.NewGuid();
        var materialBlock = Guid.NewGuid();
        var addedBlock = Guid.NewGuid();
        var baseVersion = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "兼容合流笔记", 1_700_000_000_000L, 1_700_000_000_000L,
            noteId, baseVersion, null, 1,
            [MarkdownBlock(dateBlock, "共同日期 11月10日"),
             MarkdownBlock(materialBlock, "原始材料")]));
        var currentVersion = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "兼容合流笔记", 1_700_000_000_000L, 1_700_000_100_000L,
            noteId, currentVersion, baseVersion, 2,
            [MarkdownBlock(dateBlock, "共同日期 11月20日"),
             MarkdownBlock(materialBlock, "原始材料")]));
        var candidate = Guid.NewGuid();
        await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "兼容合流笔记", 1_700_000_000_000L, 1_700_000_200_000L,
            noteId, candidate, baseVersion, 3,
            [MarkdownBlock(dateBlock, "共同日期 11月21日"),
             MarkdownBlock(materialBlock, "候选兼容修改 K8"),
             MarkdownBlock(addedBlock, "候选补充 K9")]));

        using var resolvedResponse = await client.PostAsJsonAsync(
            $"/api/v1/native-notes/versions/{candidate:D}/resolve-conflict",
            new { expectedCurrentVersionId = currentVersion });
        Assert.Equal(HttpStatusCode.OK, resolvedResponse.StatusCode);
        var resolved = (await AuthRegistrationTestHost.ReadJsonAsync(resolvedResponse))
            .GetProperty("data");
        var mergedVersion = resolved.GetProperty("currentVersionId").GetGuid();
        Assert.Equal(candidate, resolved.GetProperty("versionId").GetGuid());
        Assert.NotEqual(currentVersion, mergedVersion);
        Assert.NotEqual(candidate, mergedVersion);
        Assert.False(resolved.GetProperty("isCurrent").GetBoolean());
        Assert.False(resolved.GetProperty("hasConflict").GetBoolean());

        var current = (await AuthRegistrationTestHost.ReadJsonAsync(
            await client.GetAsync($"/api/v1/native-notes/{noteId:D}/current")))
            .GetProperty("data");
        Assert.Equal(mergedVersion, current.GetProperty("upload").GetProperty("versionId")
            .GetGuid());
        var mergedBody = NoteBodyText(current.GetProperty("inputJson").GetString()!);
        Assert.Contains("共同日期 11月20日", mergedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("11月21日", mergedBody, StringComparison.Ordinal);
        Assert.Contains("候选兼容修改 K8", mergedBody, StringComparison.Ordinal);
        Assert.Contains("候选补充 K9", mergedBody, StringComparison.Ordinal);

        // The confirmed candidate is closed, so its conflicting date word no longer has a source.
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=" + Uri.EscapeDataString("11月21日") + "&scope=note&noteFields=body"));
        foreach (var term in new[] { "K8", "K9", "11月20日" })
        {
            var result = await SearchAsync(client,
                "q=" + Uri.EscapeDataString(term) + "&scope=note&noteFields=body");
            var item = Assert.Single(result.GetProperty("items").EnumerateArray());
            var location = Assert.Single(item.GetProperty("fieldLocations").EnumerateArray());
            Assert.Equal(mergedVersion, location.GetProperty("versionId").GetGuid());
            Assert.False(location.GetProperty("pending").GetBoolean());
        }

        // Every original package remains byte-for-byte readable, and the merged package contains
        // only the compatible candidate edits.
        var candidatePackage = (await AuthRegistrationTestHost.ReadJsonAsync(
            await client.GetAsync($"/api/v1/native-notes/versions/{candidate:D}")))
            .GetProperty("data");
        var candidateBody = NoteBodyText(candidatePackage.GetProperty("inputJson").GetString()!);
        Assert.Contains("11月21日", candidateBody, StringComparison.Ordinal);
        Assert.Contains("K9", candidateBody, StringComparison.Ordinal);
        var cloudPackage = (await AuthRegistrationTestHost.ReadJsonAsync(
            await client.GetAsync($"/api/v1/native-notes/versions/{currentVersion:D}")))
            .GetProperty("data");
        var cloudBody = NoteBodyText(cloudPackage.GetProperty("inputJson").GetString()!);
        Assert.Contains("11月20日", cloudBody, StringComparison.Ordinal);
        Assert.DoesNotContain("K8", cloudBody, StringComparison.Ordinal);
        var mergedBundleBody = NoteBodyText(await ReadBundleEntryAsync(
            client, mergedVersion, "material-version.json"));
        Assert.Contains("11月20日", mergedBundleBody, StringComparison.Ordinal);
        Assert.Contains("K8", mergedBundleBody, StringComparison.Ordinal);
        Assert.Contains("K9", mergedBundleBody, StringComparison.Ordinal);
        Assert.DoesNotContain("11月21日", mergedBundleBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecognizedPhotoAndHandwritingTextBelongsToTheOriginalNoteMaterial()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-vision-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var photoId = Guid.NewGuid();
        var inkId = Guid.NewGuid();
        var note = await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "材料笔记", 1_700_000_000_000L, 1_700_000_000_000L,
            Guid.NewGuid(), Guid.NewGuid(), null, 1,
            [Markdown("学习率"), Photo(photoId, Guid.NewGuid()), Ink(inkId)],
            Summary: "学习率"));
        var taskId = await SeedVisionEvidenceAsync(factory, owner.UserId, note.NoteId,
            note.VersionId);

        var image = await SearchAsync(client,
            "q=R27&scope=note&noteFields=body");
        var imageItem = Assert.Single(image.GetProperty("items").EnumerateArray());
        var imageLocation = Assert.Single(imageItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal("image", imageLocation.GetProperty("field").GetString());
        Assert.Equal("图片文字", imageLocation.GetProperty("label").GetString());
        Assert.Equal($"image:{photoId:D}", imageLocation.GetProperty("sourceId").GetString());
        Assert.Equal(note.VersionId, imageLocation.GetProperty("versionId").GetGuid());
        Assert.Equal(taskId, imageLocation.GetProperty("taskId").GetGuid());
        Assert.Contains("R27", imageLocation.GetProperty("excerpt").GetString());
        Assert.DoesNotContain("林岚", imageLocation.GetProperty("excerpt").GetString());

        var ink = await SearchAsync(client,
            "q=%E6%9E%97%E5%B2%9A&scope=note&noteFields=body");
        var inkItem = Assert.Single(ink.GetProperty("items").EnumerateArray());
        var inkLocation = Assert.Single(inkItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal("handwriting", inkLocation.GetProperty("field").GetString());
        Assert.Equal("手写文字", inkLocation.GetProperty("label").GetString());
        Assert.Equal($"handwriting:{inkId:D}", inkLocation.GetProperty("sourceId").GetString());
        Assert.Equal(note.VersionId, inkLocation.GetProperty("versionId").GetGuid());
        Assert.Equal(taskId, inkLocation.GetProperty("taskId").GetGuid());
        Assert.Contains("林岚", inkLocation.GetProperty("excerpt").GetString());
        Assert.DoesNotContain("R27", inkLocation.GetProperty("excerpt").GetString());

        Assert.Equal(0, await SearchTotalAsync(client,
            "q=R27&scope=note&noteFields=summary"));
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E6%9E%97%E5%B2%9A&scope=note&noteFields=summary"));
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=R27&scope=note&noteFields="));
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E6%9E%97%E5%B2%9A&scope=note&noteFields="));
        var both = await SearchAsync(client,
            "q=R27%20%E6%9E%97%E5%B2%9A&scope=note&match=all&noteFields=body");
        var bothItem = Assert.Single(both.GetProperty("items").EnumerateArray());
        var bothLocations = bothItem.GetProperty("fieldLocations").EnumerateArray().ToArray();
        Assert.Equal(2, bothLocations.Length);
        Assert.Contains(bothLocations, location =>
            location.GetProperty("field").GetString() == "image" &&
            location.GetProperty("sourceId").GetString() == $"image:{photoId:D}" &&
            location.GetProperty("excerpt").GetString()!.Contains("R27", StringComparison.Ordinal) &&
            !location.GetProperty("excerpt").GetString()!.Contains("林岚", StringComparison.Ordinal));
        Assert.Contains(bothLocations, location =>
            location.GetProperty("field").GetString() == "handwriting" &&
            location.GetProperty("sourceId").GetString() == $"handwriting:{inkId:D}" &&
            location.GetProperty("excerpt").GetString()!.Contains("林岚", StringComparison.Ordinal) &&
            !location.GetProperty("excerpt").GetString()!.Contains("R27", StringComparison.Ordinal));
        Assert.Equal(1, await SearchTotalAsync(client,
            "q=R27%20%E5%AD%A6%E4%B9%A0%E7%8E%87&scope=note&match=all&noteFields=body%2Csummary"));

        var other = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-vision-other-" + Guid.NewGuid().ToString("N"));
        using var otherClient = AuthRegistrationTestHost.Authed(factory, other.AccessToken);
        Assert.Equal(0, await SearchTotalAsync(otherClient,
            "q=R27&scope=note&noteFields=body"));
        Assert.Equal(0, await SearchTotalAsync(otherClient,
            "q=%E6%9E%97%E5%B2%9A&scope=note&noteFields=body"));
    }

    [Fact]
    public async Task MaterialOnlyPhotoIsListedAndSearchableWithoutBodyLink()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-material-only-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var photoBlockId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var note = await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "独立照片材料", 1_700_000_000_000L, 1_700_000_000_000L,
            Guid.NewGuid(), Guid.NewGuid(), null, 1,
            [Markdown("学习率"), MaterialOnlyPhoto(photoBlockId, assetId)]));

        using var versionResponse = await client.GetAsync(
            $"/api/v1/native-notes/versions/{note.VersionId:D}");
        Assert.Equal(HttpStatusCode.OK, versionResponse.StatusCode);
        var version = (await AuthRegistrationTestHost.ReadJsonAsync(versionResponse))
            .GetProperty("data");
        Assert.Contains("\"placement\":\"materialOnly\"",
            version.GetProperty("inputJson").GetString(), StringComparison.Ordinal);
        using var manifest = JsonDocument.Parse(version.GetProperty("manifestJson").GetString()!);
        var files = manifest.RootElement.GetProperty("files").EnumerateArray()
            .Select((file, index) => (Index: index, File: file.Clone()))
            .ToArray();
        var photo = Assert.Single(files, item =>
            item.File.GetProperty("kind").GetString() == "Photo");
        Assert.Equal(photoBlockId.ToString("D"),
            photo.File.GetProperty("blockId").GetString());
        Assert.Equal($"assets/{assetId:D}.png", photo.File.GetProperty("path").GetString());
        var markdownFile = Assert.Single(files, item =>
            item.File.GetProperty("kind").GetString() == "Markdown");
        using var markdownResponse = await client.GetAsync(
            $"/api/v1/native-notes/versions/{note.VersionId:D}/files/{markdownFile.Index}");
        Assert.Equal(HttpStatusCode.OK, markdownResponse.StatusCode);
        var markdown = Encoding.UTF8.GetString(
            await markdownResponse.Content.ReadAsByteArrayAsync());
        Assert.Contains("学习率", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("![照片]", markdown, StringComparison.Ordinal);
        using var photoResponse = await client.GetAsync(
            $"/api/v1/native-notes/versions/{note.VersionId:D}/files/{photo.Index}");
        Assert.Equal(HttpStatusCode.OK, photoResponse.StatusCode);
        Assert.Equal(PhotoBytes(assetId),
            await photoResponse.Content.ReadAsByteArrayAsync());

        var taskId = await SeedVisionEvidenceAsync(factory, owner.UserId, note.NoteId,
            note.VersionId);
        var result = await SearchAsync(client,
            "q=R27&scope=note&noteFields=body");
        var item = Assert.Single(result.GetProperty("items").EnumerateArray());
        var location = Assert.Single(item.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal("image", location.GetProperty("field").GetString());
        Assert.Equal("图片文字", location.GetProperty("label").GetString());
        Assert.Equal($"image:{photoBlockId:D}", location.GetProperty("sourceId").GetString());
        Assert.Equal(note.VersionId, location.GetProperty("versionId").GetGuid());
        Assert.Equal(taskId, location.GetProperty("taskId").GetGuid());
        Assert.Contains("R27", location.GetProperty("excerpt").GetString());
        Assert.False(location.GetProperty("pending").GetBoolean());
    }

    [Fact]
    public async Task AmbiguousMultiImageTextDoesNotCreateMisattributedCardPositions()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-vision-ambiguous-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var note = await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "混合材料", 1_700_000_000_000L, 1_700_000_000_000L,
            Guid.NewGuid(), Guid.NewGuid(), null, 1,
            [Markdown("学习率"), Photo(Guid.NewGuid(), Guid.NewGuid()), Ink(Guid.NewGuid())]));
        await SeedVisionEvidenceAsync(factory, owner.UserId, note.NoteId, note.VersionId,
            "这批图片和手写混有编号 R27 与姓名林岚，但回执没有逐图标题。");

        Assert.Equal(0, await SearchTotalAsync(client,
            "q=R27&scope=note&noteFields=body"));
        Assert.Equal(0, await SearchTotalAsync(client,
            "q=%E6%9E%97%E5%B2%9A&scope=note&noteFields=body"));
        var body = await SearchAsync(client,
            "q=%E5%AD%A6%E4%B9%A0%E7%8E%87&scope=note&noteFields=body");
        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.DoesNotContain(item.GetProperty("fieldLocations").EnumerateArray(),
            location => location.GetProperty("field").GetString() is "image" or "handwriting");
    }

    [Fact]
    public async Task SingleImageResponseWithoutAHeadingMayFallBackToTheWholeText()
    {
        using var factory = CreateHost();
        var owner = await AuthRegistrationTestHost.SeedAndLoginAsync(
            factory, "note-search-vision-single-" + Guid.NewGuid().ToString("N"));
        using var client = AuthRegistrationTestHost.Authed(factory, owner.AccessToken);
        var photoId = Guid.NewGuid();
        var note = await WriteNoteAsync(factory, owner.UserId, new NoteWrite(
            "单图材料", 1_700_000_000_000L, 1_700_000_000_000L,
            Guid.NewGuid(), Guid.NewGuid(), null, 1,
            [Markdown("学习率"), Photo(photoId, Guid.NewGuid())]));
        await SeedVisionEvidenceAsync(factory, owner.UserId, note.NoteId, note.VersionId,
            "单张图片里只有编号 R27。");

        var result = await SearchAsync(client,
            "q=R27&scope=note&noteFields=body");
        var item = Assert.Single(result.GetProperty("items").EnumerateArray());
        var location = Assert.Single(item.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal("image", location.GetProperty("field").GetString());
        Assert.Equal($"image:{photoId:D}", location.GetProperty("sourceId").GetString());
        Assert.Contains("R27", location.GetProperty("excerpt").GetString());
    }

    private static async Task<Guid> SeedLegacyTranscriptAsync(
        WebApplicationFactory<Program> factory, Guid owner, Guid versionId,
        int segmentIndex, string text)
    {
        var materials = factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var version = await materials.GetAsync(owner, versionId);
        var asrTasks = factory.Services.GetRequiredService<NoteAsrTaskStore>();
        var taskId = Guid.NewGuid();
        var steps = Enumerable.Range(0, 2).Select(index => new NoteAsrStep
        {
            Index = index,
            RecordingId = Guid.NewGuid(),
            RecordingSegment = 1,
            ChunkIndex = 1,
            FileIndex = 2 + index,
            Path = $"recordings/transcript-{index}.wav",
            Sha256 = new string('a', 64),
            SourceOffset = index * 16_000L,
            Samples = 16_000,
            Attempts = [new NoteAsrAttempt()]
        }).ToList();
        var state = await asrTasks.CreateAsync(owner,
            new StartNoteAsrRequest(taskId, owner, versionId, null, "auto"),
            version, steps, default);
        var logId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AiRequestLogs.Add(new AiRequestLogEntity
            {
                Id = logId,
                UserId = owner,
                Module = "notes",
                Purpose = "ai.asr-call",
                SourceObjectType = "native-note-asr-task",
                SourceObjectId = taskId.ToString("D"),
                ClientRequestId = state.Steps[segmentIndex].Current.RequestId,
                Status = "succeeded",
                ResponseText = text,
                Provider = "local"
            });
            await db.SaveChangesAsync();
        }
        await asrTasks.UpdateAsync(owner, taskId, current =>
        {
            current.Steps[segmentIndex].Current.Status = "Succeeded";
            current.Steps[segmentIndex].Current.LogId = logId;
        }, default);
        return taskId;
    }

    private static async Task<Guid> SeedVisionEvidenceAsync(
        WebApplicationFactory<Program> factory, Guid owner, Guid noteId, Guid versionId,
        string? responseText = null)
    {
        var materials = factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        var version = await materials.GetAsync(owner, versionId);
        using var manifestDocument = JsonDocument.Parse(version.ManifestJson);
        var files = manifestDocument.RootElement.GetProperty("files").EnumerateArray()
            .Select((file, index) => new
            {
                Path = file.GetProperty("path").GetString()!,
                Index = index,
                Sha256 = file.GetProperty("sha256").GetString()!,
                SizeBytes = file.GetProperty("sizeBytes").GetInt64()
            })
            .ToDictionary(file => file.Path, StringComparer.Ordinal);
        using var inputDocument = JsonDocument.Parse(version.InputJson);
        var note = inputDocument.RootElement.GetProperty("note");
        var images = new List<NoteDerivedImageInput>();
        foreach (var block in note.GetProperty("blocks").EnumerateArray())
        {
            var kind = block.GetProperty("kind").GetString();
            if (kind is not ("photo" or "ink")) continue;
            var blockId = block.GetProperty("id").GetString()!;
            var path = kind == "photo"
                ? $"assets/{block.GetProperty("assetId").GetGuid():D}.png"
                : $"assets/{blockId}-{Hash(block.GetProperty("ink").GetRawText())}.png";
            var file = files[path];
            var contentType = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                ? "image/jpeg"
                : "image/png";
            var sourceKind = kind == "photo" ? "Photo" : "InkPreview";
            var bytes = await materials.ReadImageBytesAsync(owner, versionId, file.Index, default);
            var inkJson = kind == "ink" ? block.GetProperty("ink").GetRawText() : null;
            var adaptation = NoteDerivedImageAdapter.Build(sourceKind, contentType, bytes,
                inkJson, NoteDerivedFixture.SyntheticCapabilities);
            var views = adaptation.Views.Select(view => view.View).ToArray();
            images.Add(new NoteDerivedImageInput(images.Count, file.Index, path, sourceKind,
                file.Sha256, file.SizeBytes, contentType, blockId,
                InkRevisionSha256: inkJson is null ? null : Hash(Encoding.UTF8.GetBytes(inkJson)))
            {
                WidthPixels = adaptation.WidthPixels,
                HeightPixels = adaptation.HeightPixels,
                EncodedOrigin = adaptation.EncodedOrigin,
                Views = views,
                View = views.Single()
            });
        }
        var inputSha = Hash(version.InputJson);
        var manifestSha = Hash(version.ManifestJson);
        var snapshot = new NoteDerivedInputSnapshot(owner, noteId, versionId, null, null,
            inputSha, manifestSha, note.GetProperty("title").GetString() ?? "未命名笔记", "",
            [], [], images, [])
        { InputCapabilities = NoteDerivedFixture.SyntheticCapabilities };
        var coverage = new NoteDerivedCoverageDto(0, 0, 0,
            images.Count(image => image.Kind == "Photo"), 0,
            images.Count(image => image.Kind == "InkPreview"), 0, 1, 0, false, []);
        var plan = new NoteDerivedPlan(NoteDerivedLimits.PlanVersion, snapshot,
            [new NoteDerivedPlanStep("image-batch:0001", NoteDerivedStepKind.ImageEvidence,
                [], images, 100)], coverage);
        var taskId = Guid.NewGuid();
        var derived = factory.Services.GetRequiredService<NoteDerivedStore>();
        var state = await derived.CreateTaskAsync(owner,
            new StartNoteDerivedTaskRequest(taskId, owner, versionId, null,
                new NoteDerivedGenerationConsent(Guid.NewGuid(), Guid.NewGuid(),
                    "http://test.local", true)),
            plan, "search-vision:" + taskId.ToString("N"), default);

        var response = new StringBuilder();
        if (responseText is null)
        {
            foreach (var image in images.OrderBy(image => image.Ordinal))
            {
                response.AppendLine(NoteDerivedPrompts.ImageName(image));
                response.AppendLine(image.Kind == "Photo"
                    ? "图片里只有编号 R27。"
                    : "手写里只有姓名林岚。");
            }
        }
        else
        {
            response.Append(responseText);
        }
        var text = response.ToString();
        var logId = Guid.NewGuid();
        var imageRows = images.Select((image, index) => new AiCallImageEntity
        {
            Id = Guid.NewGuid(),
            LogId = logId,
            Index = index,
            Name = NoteDerivedPrompts.ImageName(image),
            ContentType = image.View!.ContentType,
            SizeBytes = image.View.SizeBytes,
            Sha256 = image.View.Sha256,
            ObjectKey = "test-object",
            ProviderKey = "test-provider"
        }).ToList();
        var manifestHash = AiVisionMaterialService.MaterialBindingHash(inputSha, imageRows);
        var providerRequestBody = JsonSerializer.Serialize(new
        {
            prompt = NoteDerivedPrompts.ImageEvidence("image-batch:0001", images),
            images = imageRows.Select(image => new
            {
                image.Name,
                image.ContentType,
                image.SizeBytes,
                image.Sha256
            })
        });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
            db.AiRequestLogs.Add(new AiRequestLogEntity
            {
                Id = logId,
                UserId = owner,
                Module = "notes",
                Purpose = NoteDerivedPrompts.VisionPurpose,
                SourceObjectType = NoteDerivedPrompts.SourceObjectType,
                SourceObjectId = taskId.ToString("D"),
                ClientRequestId = state.Steps.Single().Current.RequestId,
                Status = "succeeded",
                ResponseText = text,
                OutputHash = Hash(text),
                InputHash = inputSha,
                MetadataJson = JsonSerializer.Serialize(new
                {
                    providerAttempted = true,
                    requestBodyCaptured = true,
                    responseBodyComplete = true,
                    imageInputsStored = true,
                    providerRequestBodyBytes = Encoding.UTF8.GetByteCount(providerRequestBody),
                    providerRequestBodySha256 = Hash(providerRequestBody),
                    providerRequestImageManifestSha256 = manifestHash,
                    visionMaterialManifestHash = manifestHash
                }),
                Provider = "local"
            });
            db.AiCallImages.AddRange(imageRows);
            await db.SaveChangesAsync();
        }
        await derived.UpdateTaskAsync(owner, taskId, current =>
        {
            var step = current.Steps.Single();
            step.Current.Status = "Succeeded";
            step.Current.LogId = logId;
            step.Current.ResultSha256 = Hash(text);
        }, default);
        return taskId;
    }

    private static async Task<(Guid NoteId, Guid VersionId)> WriteNoteAsync(
        WebApplicationFactory<Program> factory, Guid owner, NoteWrite write)
    {
        var noteJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = write.NoteId.ToString("D"),
            title = write.Title,
            revision = write.Revision,
            createdAtMillis = write.CreatedAtMillis,
            blocks = write.Blocks,
            summary = write.Summary,
            overview = write.Overview,
            tags = write.Tags
        });
        var markdown = MarkdownFor(write.Blocks);
        var inputJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = write.VersionId.ToString("D"),
            createdAtMillis = write.VersionCreatedAtMillis,
            note = JsonSerializer.Deserialize<JsonElement>(noteJson),
            recordings = Array.Empty<object>()
        });
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var markdownBytes = Encoding.UTF8.GetBytes(markdown);
        var files = new List<(string Path, string Kind, string Sha256, long SizeBytes,
            string? BlockId, byte[] Bytes)>
        {
            ("note.json", "Document", Hash(noteBytes), noteBytes.Length, null, noteBytes),
            ("document.md", "Markdown", Hash(markdownBytes), markdownBytes.Length, null,
                markdownBytes)
        };
        foreach (var block in write.Blocks)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(block));
            var root = document.RootElement;
            var kind = root.GetProperty("kind").GetString();
            var blockId = root.GetProperty("id").GetString()!;
            if (kind == "photo")
            {
                var assetId = root.GetProperty("assetId").GetGuid();
                var extension = root.GetProperty("mimeType").GetString() switch
                {
                    "image/jpeg" => "jpg",
                    "image/webp" => "webp",
                    _ => "png"
                };
                var bytes = PhotoBytes(assetId);
                files.Add(($"assets/{assetId:D}.{extension}", "Photo", Hash(bytes), bytes.Length,
                    blockId, bytes));
            }
            else if (kind == "ink")
            {
                var ink = root.GetProperty("ink").GetRawText();
                var bytes = InkBytes(Guid.Parse(blockId));
                files.Add(($"assets/{blockId}-{Hash(ink)}.png", "InkPreview", Hash(bytes),
                    bytes.Length, blockId, bytes));
            }
        }
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            versionId = write.VersionId.ToString("D"),
            noteId = write.NoteId.ToString("D"),
            revision = write.Revision,
            inputSha256 = Hash(inputJson),
            files = files.Select(file => new
            {
                path = file.Path,
                kind = file.Kind,
                sha256 = file.Sha256,
                sizeBytes = file.SizeBytes,
                blockId = file.BlockId
            }).ToArray()
        });

        var store = factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await store.BeginAsync(owner, new BeginNoteMaterialUploadRequest(
            write.VersionId, write.NoteId, write.BaseVersionId, inputJson, manifestJson, true));
        for (var index = 0; index < files.Count; index++)
        {
            var file = files[index];
            await store.UploadPartAsync(owner, write.VersionId, index, 0, file.Sha256,
                new MemoryStream(file.Bytes), default);
        }
        var completed = await store.CompleteAsync(owner, write.VersionId);
        Assert.Contains(completed.Phase, new[] { "Uploaded", "Conflict" });
        return (write.NoteId, write.VersionId);
    }

    private static string MarkdownFor(object[] blocks)
    {
        var parts = new List<string>();
        foreach (var block in blocks)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(block));
            var root = document.RootElement;
            var kind = root.GetProperty("kind").GetString();
            if (kind == "markdown")
            {
                parts.Add(root.GetProperty("text").GetString() ?? "");
                continue;
            }
            if (kind == "photo")
            {
                var placement = root.TryGetProperty("placement", out var placementNode)
                    ? placementNode.GetString()
                    : "inline";
                var extension = root.GetProperty("mimeType").GetString() switch
                {
                    "image/jpeg" => "jpg",
                    "image/webp" => "webp",
                    _ => "png"
                };
                if (placement == "inline")
                    parts.Add($"![照片](assets/{root.GetProperty("assetId").GetString()}.{extension})");
                continue;
            }
            if (kind == "ink")
            {
                var blockId = root.GetProperty("id").GetString();
                var ink = root.GetProperty("ink").GetRawText();
                parts.Add($"![手写卡片](assets/{blockId}-{Hash(ink)}.png)\n" +
                    "<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->");
            }
        }
        return string.Join("\n\n", parts);
    }

    private static object Markdown(string text) =>
        new { id = Guid.NewGuid().ToString("D"), kind = "markdown", text };

    private static object MarkdownBlock(Guid id, string text) =>
        new { id = id.ToString("D"), kind = "markdown", text };

    private static object Photo(Guid id, Guid assetId) =>
        new
        {
            id = id.ToString("D"),
            kind = "photo",
            assetId,
            mimeType = "image/png",
            sha256 = Hash(PhotoBytes(assetId))
        };

    private static object MaterialOnlyPhoto(Guid id, Guid assetId) =>
        new
        {
            id = id.ToString("D"),
            kind = "photo",
            assetId,
            mimeType = "image/png",
            sha256 = Hash(PhotoBytes(assetId)),
            placement = "materialOnly"
        };

    private static object Ink(Guid id) =>
        new
        {
            id = id.ToString("D"),
            kind = "ink",
            ink = new
            {
                width = 320,
                height = 200,
                strokes = new[]
                {
                    new { points = new[] { new { x = 10, y = 10 }, new { x = 20, y = 20 } } }
                }
            }
        };

    private static byte[] PhotoBytes(Guid _) => PhotoPng;

    private static byte[] InkBytes(Guid _) => InkPng;

    private static string NoteBodyText(string inputJson)
    {
        using var document = JsonDocument.Parse(inputJson);
        return string.Join("\n", document.RootElement.GetProperty("note")
            .GetProperty("blocks").EnumerateArray()
            .Where(block => block.GetProperty("kind").GetString() == "markdown")
            .Select(block => block.GetProperty("text").GetString() ?? ""));
    }

    private static async Task<string> ReadBundleEntryAsync(HttpClient client, Guid versionId,
        string entryName)
    {
        using var response = await client.GetAsync(
            $"/api/v1/native-notes/versions/{versionId:D}/bundle");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        using var archive = new ZipArchive(await response.Content.ReadAsStreamAsync(),
            ZipArchiveMode.Read);
        var entry = Assert.Single(archive.Entries,
            item => item.FullName == entryName);
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static async Task SeedTaskAsync(
        WebApplicationFactory<Program> factory, Guid owner, string title)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PimDbContext>();
        db.Set<TaskEntity>().Add(new TaskEntity
        {
            UserId = owner,
            Title = title,
            Due = DateTimeOffset.Parse("2026-12-01T09:00:00Z")
        });
        await db.SaveChangesAsync();
    }

    private static async Task<JsonElement> SearchAsync(HttpClient client, string query)
    {
        using var response = await client.GetAsync("/api/v1/search?" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await AuthRegistrationTestHost.ReadJsonAsync(response)).GetProperty("data");
    }

    private static async Task<int> SearchTotalAsync(HttpClient client, string query) =>
        (await SearchAsync(client, query)).GetProperty("totalCount").GetInt32();

    private WebApplicationFactory<Program> CreateHost()
        => AuthRegistrationTestHost.Create(AuthRegistrationTestHost.NewDbName("note-search-sources"))
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("NativeNotes:StorageRoot", Path.Combine(_root, "materials"));
                builder.UseSetting("ManagedStorage:Root", Path.Combine(_root, "managed"));
                builder.UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys"));
                builder.UseSetting("Database:Migrations:FailFast", "false");
            });

    private static string Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));

    private static string Hash(byte[] value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed record NoteWrite(
        string Title,
        long CreatedAtMillis,
        long VersionCreatedAtMillis,
        Guid NoteId,
        Guid VersionId,
        Guid? BaseVersionId,
        long Revision,
        object[] Blocks,
        string? Summary = null,
        string? Overview = null,
        string[]? Tags = null);
}
