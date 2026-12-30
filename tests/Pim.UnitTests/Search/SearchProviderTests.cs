using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pim.Api.Search;
using Pim.Core.Modules;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;
using Pim.Infrastructure.Notes;
using Pim.Module.Calendar.Entities;
using Pim.Module.Calendar.Search;
using Xunit;

namespace Pim.UnitTests.Search;

public sealed class SearchProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "pim-search-provider-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task CalendarProvidersSearchApprovedFieldsAndKeepOwnersIsolated()
    {
        await using var db = CreateDb();
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var calendar = new CalendarEntity { UserId = owner, Name = "工作" };
        var otherCalendar = new CalendarEntity { UserId = other, Name = "他人" };
        var taskBook = new TaskBookEntity { UserId = owner, Name = "研究任务本" };
        var task = new TaskEntity
        {
            Id = Guid.NewGuid(),
            UserId = owner,
            Title = "课程作业",
            Description = "补充课堂笔记",
            Due = DateTimeOffset.Parse("2026-12-01T09:00:00Z"),
            DtStart = DateTimeOffset.Parse("2026-12-02T09:00:00Z"),
            PlannedEnd = DateTimeOffset.Parse("2026-12-02T10:00:00Z"),
            EstimatedDuration = TimeSpan.FromMinutes(90),
            MinimumSegment = TimeSpan.FromMinutes(15),
            TaskBook = taskBook
        };
        var otherTask = new TaskEntity
        {
            UserId = other,
            Title = "课程作业",
            Description = "另一个账号"
        };
        var checklist = new TaskChecklistItemEntity
        {
            TaskId = task.Id,
            UserId = owner,
            Title = "核对清单关键词"
        };
        var deletedChecklist = new TaskChecklistItemEntity
        {
            TaskId = task.Id,
            UserId = owner,
            Title = "已删除清单专属词",
            DeletedAt = DateTimeOffset.UtcNow
        };
        var deletedTask = new TaskEntity
        {
            UserId = owner,
            Title = "已删除任务专属词",
            DeletedAt = DateTimeOffset.UtcNow
        };
        var deletedTaskBook = new TaskBookEntity
        {
            UserId = owner,
            Name = "已删除任务本专属词",
            DeletedAt = DateTimeOffset.UtcNow
        };
        var otherTaskBook = new TaskBookEntity
        {
            UserId = other,
            Name = "其他账号任务本专属词"
        };
        var taskInDeletedTaskBook = new TaskEntity
        {
            UserId = owner,
            Title = "仍有效的任务",
            TaskBook = deletedTaskBook
        };
        var taskWithOtherAccountBook = new TaskEntity
        {
            UserId = owner,
            Title = "另一个有效任务",
            TaskBook = otherTaskBook
        };
        var ev = new EventEntity
        {
            Calendar = calendar,
            CalendarId = calendar.Id,
            Title = "课程评审",
            Description = "地点讨论",
            Location = "教学楼 A",
            AttendeesJson = """[{"name":"张老师","email":"teacher@example.invalid"}]""",
            IsOnlineMeeting = true,
            OnlineMeetingProvider = "teams",
            OnlineMeetingUrl = "https://meeting.example.invalid/q08",
            RRule = "FREQ=WEEKLY;COUNT=2",
            DtStart = DateTimeOffset.Parse("2026-12-01T10:00:00Z"),
            DtEnd = DateTimeOffset.Parse("2026-12-01T11:00:00Z")
        };
        var otherEvent = new EventEntity
        {
            Calendar = otherCalendar,
            CalendarId = otherCalendar.Id,
            Title = "课程评审",
            DtStart = DateTimeOffset.Parse("2026-12-01T10:00:00Z"),
            DtEnd = DateTimeOffset.Parse("2026-12-01T11:00:00Z")
        };
        var deletedEvent = new EventEntity
        {
            Calendar = calendar,
            CalendarId = calendar.Id,
            Title = "已删除日程专属词",
            DtStart = DateTimeOffset.Parse("2026-12-01T10:00:00Z"),
            DtEnd = DateTimeOffset.Parse("2026-12-01T11:00:00Z"),
            DeletedAt = DateTimeOffset.UtcNow
        };
        var deletedCalendar = new CalendarEntity
        {
            UserId = owner,
            Name = "已删除日历",
            DeletedAt = DateTimeOffset.UtcNow
        };
        var eventInDeletedCalendar = new EventEntity
        {
            Calendar = deletedCalendar,
            CalendarId = deletedCalendar.Id,
            Title = "已删除日历日程专属词",
            DtStart = DateTimeOffset.Parse("2026-12-01T10:00:00Z"),
            DtEnd = DateTimeOffset.Parse("2026-12-01T11:00:00Z")
        };
        db.AddRange(calendar, otherCalendar, taskBook, deletedTaskBook, otherTaskBook, task,
            taskInDeletedTaskBook, taskWithOtherAccountBook, otherTask, deletedTask, checklist,
            deletedChecklist, ev, otherEvent, deletedEvent, deletedCalendar,
            eventInDeletedCalendar);
        await db.SaveChangesAsync();
        var user = new FixedCurrentUserService(owner);
        var query = new SearchProviderQuery("课程", ["课程"], SearchMatchMode.All);

        var taskProvider = new TaskSearchProvider(db, user);
        var eventProvider = new EventSearchProvider(db, user);
        var taskResult = await SearchIndexAsync(taskProvider, owner, query);
        var eventResult = await SearchIndexAsync(eventProvider, owner, query);

        Assert.Equal(task.Id.ToString("D"), Assert.Single(taskResult).Id);
        Assert.Equal(2, eventResult.Count);
        Assert.All(eventResult, item =>
        {
            Assert.Equal(ev.Id.ToString("D"), item.Id);
            Assert.Equal(ev.Id, item.EventOccurrence?.EventId);
            Assert.False(string.IsNullOrWhiteSpace(item.EventOccurrence?.RecurrenceId));
        });
        Assert.Equal($"/tasks?task={task.Id:D}", taskResult[0].Url);
        Assert.StartsWith($"/calendar?event={ev.Id:D}&occurrence=", eventResult[0].Url);
        Assert.Equal(2, eventResult.Select(item => item.EventOccurrence!.RecurrenceId)
            .Distinct(StringComparer.Ordinal).Count());

        Assert.Empty(await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("已删除任务专属词", ["已删除任务专属词"], SearchMatchMode.All)));
        Assert.Empty(await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("已删除清单专属词", ["已删除清单专属词"], SearchMatchMode.All)));
        Assert.Empty(await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("已删除任务本专属词", ["已删除任务本专属词"], SearchMatchMode.All)));
        Assert.Empty(await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("其他账号任务本专属词", ["其他账号任务本专属词"], SearchMatchMode.All)));
        Assert.Single(await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("仍有效的任务", ["仍有效的任务"], SearchMatchMode.All)));
        Assert.Empty(await SearchIndexAsync(eventProvider, owner,
            new SearchProviderQuery("已删除日程专属词", ["已删除日程专属词"], SearchMatchMode.All)));
        Assert.Empty(await SearchIndexAsync(eventProvider, owner,
            new SearchProviderQuery("已删除日历日程专属词", ["已删除日历日程专属词"], SearchMatchMode.All)));

        var checklistResult = await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("清单关键词", ["清单关键词"], SearchMatchMode.All));
        AssertLocation(Assert.Single(checklistResult), "checklist", "清单");

        var eventFieldResult = await SearchIndexAsync(eventProvider, owner,
            new SearchProviderQuery("张老师", ["张老师"], SearchMatchMode.All));
        Assert.Equal(2, eventFieldResult.Count);
        Assert.All(eventFieldResult, result => AssertLocation(result, "participants", "参与人"));

        var taskBookResult = await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("研究任务本", ["研究任务本"], SearchMatchMode.All));
        AssertLocation(Assert.Single(taskBookResult), "taskBook", "任务本");

        var dueResult = await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("2026-12-01", ["2026-12-01"], SearchMatchMode.All));
        AssertLocation(Assert.Single(dueResult), "due", "截止时间");

        var scheduleResult = await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("2026-12-02 09:00", ["2026-12-02", "09:00"],
                SearchMatchMode.All));
        AssertLocation(Assert.Single(scheduleResult), "schedule", "安排");
        var durationResult = await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("1 小时 30 分", ["1", "小时", "30", "分"],
                SearchMatchMode.All));
        AssertLocation(Assert.Single(durationResult), "schedule", "安排");

        var anyResult = await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("补充 不存在", ["补充", "不存在"], SearchMatchMode.Any));
        AssertLocation(Assert.Single(anyResult), "description", "描述");
        var allResult = await SearchIndexAsync(taskProvider, owner,
            new SearchProviderQuery("补充 不存在", ["补充", "不存在"], SearchMatchMode.All));
        Assert.Empty(allResult);

        var locationResult = await SearchIndexAsync(eventProvider, owner,
            new SearchProviderQuery("教学楼 A", ["教学楼 A"], SearchMatchMode.All));
        Assert.Equal(2, locationResult.Count);
        Assert.All(locationResult, result => AssertLocation(result, "location", "地点"));

        var meetingResult = await SearchIndexAsync(eventProvider, owner,
            new SearchProviderQuery("Microsoft Teams", ["Microsoft Teams"], SearchMatchMode.All));
        Assert.Equal(2, meetingResult.Count);
        Assert.All(meetingResult, result => AssertLocation(result, "meetingLink", "会议链接"));
        var staleMeeting = new EventEntity
        {
            Calendar = calendar,
            CalendarId = calendar.Id,
            Title = "没有会议的日程",
            IsOnlineMeeting = false,
            OnlineMeetingProvider = "teams",
            DtStart = DateTimeOffset.Parse("2026-12-01T10:00:00Z"),
            DtEnd = DateTimeOffset.Parse("2026-12-01T11:00:00Z")
        };
        db.Add(staleMeeting);
        await db.SaveChangesAsync();
        var staleMeetingResult = await SearchIndexAsync(eventProvider, owner,
            new SearchProviderQuery("Microsoft Teams", ["Microsoft Teams"], SearchMatchMode.All));
        Assert.Equal(2, staleMeetingResult.Count);
        var meetingUrlResult = await SearchIndexAsync(eventProvider, owner,
            new SearchProviderQuery("q08", ["q08"], SearchMatchMode.All));
        Assert.Empty(meetingUrlResult);

        var recurrenceResult = await SearchIndexAsync(eventProvider, owner,
            new SearchProviderQuery("2026-12-01", ["2026-12-01"], SearchMatchMode.All));
        AssertLocation(Assert.Single(recurrenceResult), "recurrence", "重复日程");
    }

    [Fact]
    public async Task EventIndexBoundsLongAndHighFrequencySeriesToDisplayWindows()
    {
        await using var db = CreateDb();
        var owner = Guid.NewGuid();
        var calendar = new CalendarEntity { UserId = owner, Name = "重复搜索日历" };
        var now = DateTimeOffset.UtcNow;
        db.Set<EventEntity>().AddRange(
            new EventEntity
            {
                Calendar = calendar,
                CalendarId = calendar.Id,
                Title = "长期每日系列",
                IsSeriesMaster = true,
                RRule = "FREQ=DAILY;COUNT=500000",
                DtStart = now.AddDays(-20),
                DtEnd = now.AddDays(-20).AddHours(1)
            },
            new EventEntity
            {
                Calendar = calendar,
                CalendarId = calendar.Id,
                Title = "高频秒级系列",
                IsSeriesMaster = true,
                RRule = "FREQ=SECONDLY;COUNT=100000",
                DtStart = now.AddMinutes(-5),
                DtEnd = now.AddMinutes(-4)
            });
        await db.SaveChangesAsync();

        var provider = new EventSearchProvider(db, new FixedCurrentUserService(owner));
        var documents = await provider.BuildIndexAsync(owner, default);

        Assert.InRange(documents.Count, 1, 5_000);
        Assert.All(documents, document =>
        {
            Assert.Equal("event", document.Domain);
            Assert.NotNull(document.EventOccurrence?.RecurrenceId);
        });
    }

    [Fact]
    public async Task NoteProviderSearchesCurrentBodyDerivedAndTranscriptOnlyForOwner()
    {
        await using var db = CreateDb();
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = _root });
        var materials = new NoteMaterialUploadStore(options);
        var derivedStore = new NoteDerivedStore(options);
        var asrStore = new NoteAsrTaskStore(options);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var ownNote = await CreateNoteAsync(materials, owner, "研究方法", "课堂材料正文");
        await CreateNoteAsync(materials, other, "研究方法", "其他账号正文");
        await CreateNoteAsync(materials, owner, "字段完整性", "普通正文",
            summary: "总结检索词", overview: "概览检索词", tags: ["标签检索词"]);
        var recordVersion = Guid.NewGuid();
        var recordArtifact = await derivedStore.EnsureArtifactAsync(owner, ownNote.NoteId,
            Pim.Core.Notes.NoteDerivedArtifactKind.CompleteRecord, default);
        await derivedStore.AppendGeneratedAsync(owner, recordArtifact.ArtifactId,
            new NoteDerivedVersionDraft(recordVersion,
                Pim.Core.Notes.NoteDerivedArtifactKind.CompleteRecord, null, null,
                ownNote.VersionId, null, "批次B 完整记录", "input", "manifest",
                "note-derived-v1", "prompt-v1", null, null, null, null, null), default);
        var generated = await derivedStore.GetArtifactAsync(owner, recordArtifact.ArtifactId, default);
        await derivedStore.SelectHeadAsync(owner, recordArtifact.ArtifactId,
            new Pim.Core.Notes.SelectNoteDerivedVersionRequest(generated.HeadRevision, recordVersion), default);
        var taskId = Guid.NewGuid();
        var version = await materials.GetAsync(owner, ownNote.VersionId);
        var task = await asrStore.CreateAsync(owner,
            new Pim.Core.Notes.StartNoteAsrRequest(taskId, owner, ownNote.VersionId, null, "auto"),
            version,
            [
                new NoteAsrStep
                {
                    Index = 0,
                    RecordingId = Guid.NewGuid(),
                    RecordingSegment = 1,
                    ChunkIndex = 1,
                    FileIndex = 2,
                    Path = "recordings/transcript.wav",
                    Sha256 = new string('a', 64),
                    Samples = 16_000,
                    Attempts = [new NoteAsrAttempt()]
                }
            ], default);
        var logId = Guid.NewGuid();
        db.AiRequestLogs.Add(new AiRequestLogEntity
        {
            Id = logId,
            UserId = owner,
            Module = "notes",
            Purpose = "ai.asr-call",
            SourceObjectType = "native-note-asr-task",
            SourceObjectId = taskId.ToString("D"),
            ClientRequestId = task.Steps[0].Current.RequestId,
            Status = "succeeded",
            ResponseText = "课堂转写文字",
            Provider = "local"
        });
        db.NoteAsrSegmentEvidence.Add(new NoteAsrSegmentEvidenceEntity
        {
            OwnerId = owner,
            VersionId = ownNote.VersionId,
            TaskId = Guid.NewGuid(),
            AttemptId = Guid.NewGuid(),
            Route = "local",
            SourceSha256 = new string('a', 64),
            ResultText = "未受理的转写证据",
            ResultSha256 = new string('b', 64)
        });
        await db.SaveChangesAsync();
        await asrStore.UpdateAsync(owner, taskId, state =>
        {
            state.Steps[0].Current.Status = "Succeeded";
            state.Steps[0].Current.LogId = logId;
        }, default);
        var provider = new NoteSearchProvider(db, new FixedCurrentUserService(owner),
            materials, derivedStore, asrStore, NullLogger<NoteSearchProvider>.Instance);

        var body = await SearchIndexAsync(provider, owner,
            new SearchProviderQuery("课堂材料", ["课堂材料"], SearchMatchMode.All));
        var bodyHit = Assert.Single(body);
        Assert.Equal(ownNote.NoteId.ToString("D"), bodyHit.Id);
        Assert.Equal($"/native-notes?note={ownNote.NoteId:D}", bodyHit.Url);
        AssertLocation(bodyHit, "body", "正文");

        var derived = await SearchIndexAsync(provider, owner,
            new SearchProviderQuery("批次B", ["批次B"], SearchMatchMode.All));
        AssertLocation(Assert.Single(derived), "summary", "完整记录");

        var transcript = await SearchIndexAsync(provider, owner,
            new SearchProviderQuery("课堂转写", ["课堂转写"], SearchMatchMode.All));
        var transcriptHit = Assert.Single(transcript);
        AssertLocation(transcriptHit, "transcript", "转写");
        var transcriptLocation = Assert.Single(transcriptHit.FieldLocations!);
        Assert.Equal(taskId, transcriptLocation.TaskId);
        Assert.Equal(ownNote.VersionId, transcriptLocation.VersionId);
        Assert.Equal(0, transcriptLocation.SegmentIndex);
        var unaccepted = await SearchIndexAsync(provider, owner,
            new SearchProviderQuery("未受理的转写证据", ["未受理的转写证据"], SearchMatchMode.All));
        Assert.Empty(unaccepted);

        var summary = await SearchIndexAsync(provider, owner,
            new SearchProviderQuery("总结检索词", ["总结检索词"], SearchMatchMode.All));
        AssertLocation(Assert.Single(summary), "summary", "总结");

        var overview = await SearchIndexAsync(provider, owner,
            new SearchProviderQuery("概览检索词", ["概览检索词"], SearchMatchMode.All));
        AssertLocation(Assert.Single(overview), "overview", "概览");

        var tags = await SearchIndexAsync(provider, owner,
            new SearchProviderQuery("标签检索词", ["标签检索词"], SearchMatchMode.All));
        AssertLocation(Assert.Single(tags), "tags", "标签");

        var crossFieldAll = await SearchIndexAsync(provider, owner,
            new SearchProviderQuery("总结检索词 标签检索词",
                ["总结检索词", "标签检索词"], SearchMatchMode.All));
        Assert.Single(crossFieldAll);

        var otherProvider = new NoteSearchProvider(db, new FixedCurrentUserService(other),
            materials, derivedStore, asrStore, NullLogger<NoteSearchProvider>.Instance);
        var otherResult = await SearchIndexAsync(otherProvider, other,
            new SearchProviderQuery("课堂材料", ["课堂材料"], SearchMatchMode.All));
        Assert.Empty(otherResult);
    }

    [Fact]
    public async Task NoteProviderReportsTrustedContentSaveClockAndUnknownEditTime()
    {
        // e139：列表与笔记搜索使用同一可信内容保存时钟；只有创建时间的旧记录编辑时间未知。
        // 三篇都是服务端第一次受理（baseVersionId=null），其中两篇此前已离线编辑
        // （revision>=1）：有可信保存时钟的取该值，旧形状缺值的为未知。
        await using var db = CreateDb();
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = _root });
        var materials = new NoteMaterialUploadStore(options);
        var derivedStore = new NoteDerivedStore(options);
        var asrStore = new NoteAsrTaskStore(options);
        var owner = Guid.NewGuid();
        var block = Guid.NewGuid().ToString("D");
        var known = await CreateClockedNoteAsync(materials, owner, "甲一", "同一关键词 甲一",
            CreatedAt(2026, 9, 1), EditedAt(2026, 9, 18), EditedAt(2026, 9, 18), 1, block);
        await CreateClockedNoteAsync(materials, owner, "甲二", "同一关键词 甲二",
            CreatedAt(2026, 9, 14), null, CreatedAt(2026, 9, 15), 1, block);
        var repackaged = await CreateClockedNoteAsync(materials, owner, "甲三", "同一关键词 甲三",
            CreatedAt(2026, 9, 5), EditedAt(2026, 9, 12), EditedAt(2026, 9, 12), 1, block);
        await RepackageAsync(materials, owner, repackaged, "同一关键词 甲三",
            CreatedAt(2026, 9, 5), EditedAt(2026, 9, 12), EditedAt(2026, 9, 20), 1, block);
        var provider = new NoteSearchProvider(db, new FixedCurrentUserService(owner),
            materials, derivedStore, asrStore, NullLogger<NoteSearchProvider>.Instance);

        var result = await SearchIndexAsync(provider, owner,
            new SearchProviderQuery("同一关键词", ["同一关键词"], SearchMatchMode.All));

        Assert.Equal(3, result.Count);
        var byTitle = result.ToDictionary(item => item.Title);
        Assert.Equal(EditedAt(2026, 9, 18), byTitle["甲一"].UpdatedAt);
        Assert.Equal(CreatedAt(2026, 9, 1), byTitle["甲一"].CreatedAt);
        Assert.Null(byTitle["甲二"].UpdatedAt);
        Assert.Equal(CreatedAt(2026, 9, 14), byTitle["甲二"].CreatedAt);
        Assert.Equal(EditedAt(2026, 9, 12), byTitle["甲三"].UpdatedAt);
        Assert.Equal(CreatedAt(2026, 9, 5), byTitle["甲三"].CreatedAt);
    }

    [Fact]
    public async Task NoteIndexBuildFailsWhenAnOwnedAsrCheckpointCannotBeRead()
    {
        await using var db = CreateDb();
        var options = Options.Create(new NoteMaterialUploadOptions { StorageRoot = _root });
        var materials = new NoteMaterialUploadStore(options);
        var derivedStore = new NoteDerivedStore(options);
        var asrStore = new NoteAsrTaskStore(options);
        var owner = Guid.NewGuid();
        await CreateNoteAsync(materials, owner, "可搜索笔记", "保留最后成功索引");

        var taskId = Guid.NewGuid();
        var taskFolder = Path.Combine(_root, "asr-tasks", owner.ToString("D"));
        Directory.CreateDirectory(taskFolder);
        await File.WriteAllTextAsync(Path.Combine(taskFolder, taskId.ToString("D") + ".json"), "{");

        var provider = new NoteSearchProvider(db, new FixedCurrentUserService(owner),
            materials, derivedStore, asrStore, NullLogger<NoteSearchProvider>.Instance);

        await Assert.ThrowsAsync<JsonException>(() => provider.BuildIndexAsync(owner, default));
    }

    private static DateTimeOffset CreatedAt(int year, int month, int day) =>
        new(year, month, day, 0, 0, 0, TimeSpan.Zero);

    private static async Task<IReadOnlyList<SearchResult>> SearchIndexAsync(
        ISearchIndexProvider provider,
        Guid ownerId,
        SearchProviderQuery query)
    {
        var documents = await provider.BuildIndexAsync(ownerId, default);
        return SearchIndexQueryEngine.Search(documents, query.Terms, query.Match, query.NoteFields);
    }

    private static void AssertLocation(SearchResult result, string field, string label)
    {
        Assert.Contains(field, result.MatchedFields!);
        Assert.Contains(result.FieldLocations!, location =>
            location.Field == field && location.Label == label);
    }

    private static DateTimeOffset EditedAt(int year, int month, int day) =>
        new(year, month, day, 2, 0, 0, TimeSpan.Zero);

    private static async Task<(Guid NoteId, Guid VersionId)> CreateClockedNoteAsync(
        NoteMaterialUploadStore store, Guid owner, string title, string body,
        DateTimeOffset createdAt, DateTimeOffset? editedAt, DateTimeOffset rootAt,
        int revision, string blockId)
    {
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        await UploadClockedVersionAsync(store, owner, noteId, versionId, null, title, body,
            createdAt, editedAt, rootAt, revision, blockId);
        return (noteId, versionId);
    }

    private static async Task RepackageAsync(NoteMaterialUploadStore store, Guid owner,
        (Guid NoteId, Guid VersionId) note, string body, DateTimeOffset createdAt,
        DateTimeOffset? editedAt, DateTimeOffset rootAt, int revision, string blockId) =>
        await UploadClockedVersionAsync(store, owner, note.NoteId, Guid.NewGuid(), note.VersionId,
            "甲三", body, createdAt, editedAt, rootAt, revision, blockId);

    private static async Task UploadClockedVersionAsync(NoteMaterialUploadStore store, Guid owner,
        Guid noteId, Guid versionId, Guid? baseVersionId, string title, string body,
        DateTimeOffset createdAt, DateTimeOffset? editedAt, DateTimeOffset rootAt, int revision,
        string blockId)
    {
        var note = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["id"] = noteId.ToString("D"), ["title"] = title,
            ["revision"] = revision, ["createdAtMillis"] = createdAt.ToUnixTimeMilliseconds(),
            ["blocks"] = new[]
            {
                new { id = blockId, kind = "markdown", text = body }
            }
        };
        if (editedAt is { } edited) note["updatedAtMillis"] = edited.ToUnixTimeMilliseconds();
        var noteJson = JsonSerializer.Serialize(note);
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var markdownBytes = Encoding.UTF8.GetBytes(body);
        var inputJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, id = versionId.ToString("D"),
            createdAtMillis = rootAt.ToUnixTimeMilliseconds(),
            note = JsonSerializer.Deserialize<JsonElement>(noteJson),
            recordings = Array.Empty<object>()
        });
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, versionId = versionId.ToString("D"), noteId = noteId.ToString("D"),
            revision, inputSha256 = Hash(inputJson),
            files = new[]
            {
                new { path = "note.json", kind = "Document", sha256 = Hash(noteJson),
                    sizeBytes = noteBytes.Length },
                new { path = "document.md", kind = "Markdown", sha256 = Hash(body),
                    sizeBytes = markdownBytes.Length }
            }
        });
        var request = new Pim.Core.Notes.BeginNoteMaterialUploadRequest(
            versionId, noteId, baseVersionId, inputJson, manifestJson, true);
        await store.BeginAsync(owner, request);
        await UploadAsync(store, owner, versionId, 0, noteBytes);
        await UploadAsync(store, owner, versionId, 1, markdownBytes);
        await store.CompleteAsync(owner, versionId);
    }

    private static PimDbContext CreateDb()
    {
        PimDbContext.RegisterModuleAssembly(typeof(EventEntity).Assembly);
        var options = new DbContextOptionsBuilder<PimDbContext>()
            .UseInMemoryDatabase($"search-provider-{Guid.NewGuid()}")
            .Options;
        return new PimDbContext(options);
    }

    private static async Task<(Guid NoteId, Guid VersionId)> CreateNoteAsync(
        NoteMaterialUploadStore store, Guid owner, string title, string body,
        string? summary = null, string? overview = null, string[]? tags = null)
    {
        var noteId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var noteJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = noteId.ToString("D"),
            title,
            revision = 1,
            createdAtMillis = 1_700_000_000_000L,
            summary,
            overview,
            tags = tags ?? [],
            blocks = new[]
            {
                new { id = Guid.NewGuid().ToString("D"), kind = "markdown", text = body }
            }
        });
        var inputJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = versionId.ToString("D"),
            createdAtMillis = 1_700_000_000_000L,
            note = JsonSerializer.Deserialize<JsonElement>(noteJson),
            recordings = Array.Empty<object>()
        });
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var markdownBytes = Encoding.UTF8.GetBytes(body);
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            versionId = versionId.ToString("D"),
            noteId = noteId.ToString("D"),
            revision = 1,
            inputSha256 = Hash(inputJson),
            files = new[]
            {
                new { path = "note.json", kind = "Document", sha256 = Hash(noteJson), sizeBytes = noteBytes.Length },
                new { path = "document.md", kind = "Markdown", sha256 = Hash(body), sizeBytes = markdownBytes.Length }
            }
        });
        var request = new Pim.Core.Notes.BeginNoteMaterialUploadRequest(
            versionId, noteId, null, inputJson, manifestJson, true);
        await store.BeginAsync(owner, request);
        await UploadAsync(store, owner, versionId, 0, noteBytes);
        await UploadAsync(store, owner, versionId, 1, markdownBytes);
        await store.CompleteAsync(owner, versionId);
        return (noteId, versionId);
    }

    private static async Task UploadAsync(NoteMaterialUploadStore store, Guid owner,
        Guid versionId, int index, byte[] bytes)
    {
        await store.UploadPartAsync(owner, versionId, index, 0, Hash(bytes),
            new MemoryStream(bytes), default);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Hash(byte[] value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FixedCurrentUserService(Guid userId) : ICurrentUserService
    {
        public Guid? UserId { get; } = userId;
        public string? Role => "user";
    }
}
