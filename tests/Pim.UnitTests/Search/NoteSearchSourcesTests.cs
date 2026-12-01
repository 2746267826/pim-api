using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pim.Core.Notes;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Module.Calendar.Entities;
using Pim.UnitTests.Api;
using Xunit;

namespace Pim.UnitTests.Search;

public sealed class NoteSearchSourcesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "pim-note-search-sources", Guid.NewGuid().ToString("N"));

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
        Assert.Equal("正文",
            Assert.Single(bodyItem.GetProperty("matchedFields").EnumerateArray()).GetString());
        var bodyLocation = Assert.Single(bodyItem.GetProperty("fieldLocations").EnumerateArray());
        Assert.Equal("body", bodyLocation.GetProperty("field").GetString());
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

        // Other domains and the legacy type/limit call keep working with the new parameter.
        await SeedTaskAsync(factory, owner.UserId, "正文词任务");
        var taskData = await SearchAsync(client,
            "q=%E6%AD%A3%E6%96%87%E8%AF%8D&scope=task&noteFields=body");
        Assert.Contains(taskData.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("domain").GetString() == "task");
        var legacy = await SearchAsync(client,
            "q=%E6%AD%A3%E6%96%87%E8%AF%8D&type=note&limit=10");
        Assert.Contains(legacy.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("domain").GetString() == "note");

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
        var files = new List<(string Path, string Kind, string Sha256, long SizeBytes)>
        {
            ("note.json", "Document", Hash(noteBytes), noteBytes.Length),
            ("document.md", "Markdown", Hash(markdownBytes), markdownBytes.Length)
        };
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
                sizeBytes = file.SizeBytes
            }).ToArray()
        });

        var store = factory.Services.GetRequiredService<NoteMaterialUploadStore>();
        await store.BeginAsync(owner, new BeginNoteMaterialUploadRequest(
            write.VersionId, write.NoteId, write.BaseVersionId, inputJson, manifestJson, true));
        await store.UploadPartAsync(owner, write.VersionId, 0, 0, Hash(noteBytes),
            new MemoryStream(noteBytes), default);
        await store.UploadPartAsync(owner, write.VersionId, 1, 0, Hash(markdownBytes),
            new MemoryStream(markdownBytes), default);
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
                var extension = root.GetProperty("mimeType").GetString() switch
                {
                    "image/jpeg" => "jpg",
                    "image/webp" => "webp",
                    _ => "png"
                };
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
