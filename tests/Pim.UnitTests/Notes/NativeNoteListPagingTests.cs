using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Xunit;

namespace Pim.UnitTests.Notes;

/// <summary>
/// A02 列表跨页与 A04-03 两序的页间连续性。
///
/// 独立的业务断言文件：只调用真实 <see cref="NoteMaterialUploadStore"/>（真实清单校验、分片、
/// 发布、ledger 持久化）与独立分页实现 <see cref="NoteListPaging"/>，不修改原岗的共享存储文件。
/// 页间写入走端点实际调用的 <see cref="NoteMaterialUploadStore.ListNativeNotesAsync"/>，两种排序
/// 同时经该公共路径与独立实现各核一遍。
/// 夹具的笔记创建时间、可信内容保存时钟与包根各自独立，因此同一组身份在基线（包根当编辑时间）
/// 与 e139（内容保存时钟）语义下都得到同一顺序；时钟越界按未知处理的规则不参与本组断言。
/// </summary>
public sealed class NativeNoteListPagingTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "pim-note-paging-tests", Guid.NewGuid().ToString("N"));
    private readonly Guid _jia = Guid.NewGuid();
    private readonly Guid _yi = Guid.NewGuid();
    private readonly NoteMaterialUploadOptions _options;

    // 隔离工件 15427219407（run 46522650101 / API job 142215269735）里 listPaging 的完整身份。
    private static readonly Guid ArtifactA = Guid.Parse("0b44b189-16a3-4fcc-bf70-128ee8fb6af0");
    private static readonly Guid ArtifactB = Guid.Parse("8d22727d-e41c-443a-9cb9-c181baab62b4");
    private static readonly Guid ArtifactC = Guid.Parse("441d9a4b-47d4-4b83-849f-55cf9b8e7f21");
    private static readonly Guid ArtifactD = Guid.Parse("c1c2f448-fc4f-4a14-af5a-afa30f7faa04");

    public NativeNoteListPagingTests() => _options = new()
    {
        StorageRoot = _root,
        MaxVersionBytes = 32 * 1024 * 1024,
        MaxUserReservedBytes = 64 * 1024 * 1024
    };

    [Fact]
    public async Task Offset_paging_repeats_the_last_row_and_drops_the_edited_note()
    {
        // 复现隔离工件 15427219407 的 listPaging：编辑序 A > B > C > D，limit=2 先取 [A,B]，
        // 页间把 D 更新到首位，再用 offset=2 续读。offset 契约本身无法保持连续。
        // 走端点实际调用的公共路径 ListNativeNotesAsync，夹具日期回落到服务端容差内。
        var store = Store();
        var a = await SeedAsync(store, _jia, "跨页·A", Jan(4), Sep(4), ArtifactA);
        var b = await SeedAsync(store, _jia, "跨页·B", Jan(3), Sep(3), ArtifactB);
        var c = await SeedAsync(store, _jia, "跨页·C", Jan(2), Sep(2), ArtifactC);
        var d = await SeedAsync(store, _jia, "跨页·D", Jan(1), Sep(1), ArtifactD);

        var page1 = await store.ListNativeNotesAsync(_jia, 0, 2, NativeNoteSort.RecentEdited, Summary);
        Assert.Equal(new[] { "跨页·A", "跨页·B" }, page1.Items.Select(item => item.Title).ToArray());
        Assert.Equal(4, page1.Total);
        Assert.Equal(new[] { ArtifactA, ArtifactB }, page1.Items.Select(item => item.NoteId).ToArray());
        Assert.Equal(new[] { Jan(4), Jan(3) }, page1.Items
            .Select(item => item.CreatedAt.ToUnixTimeMilliseconds()).ToArray());

        var dEdited = await EditAsync(store, _jia, d, "## 跨页·D\n\n页间更新。", Promoted());
        var page2 = await store.ListNativeNotesAsync(_jia, 2, 2, NativeNoteSort.RecentEdited, Summary);

        Assert.Equal(new[] { "跨页·B", "跨页·C" }, page2.Items.Select(item => item.Title).ToArray());
        var firstPageIds = page1.Items.Select(item => item.NoteId).ToArray();
        var secondPageIds = page2.Items.Select(item => item.NoteId).ToArray();
        Assert.Equal(new[] { b.NoteId }, secondPageIds.Intersect(firstPageIds).ToArray());
        Assert.DoesNotContain(dEdited.NoteId, firstPageIds.Concat(secondPageIds));

        // 记录完整两页 ID：首页 A/B，次页 B/C，合计只覆盖 3 篇且缺 D。
        Assert.Equal(3, firstPageIds.Concat(secondPageIds).Distinct().Count());
        Assert.Contains(c.NoteId, secondPageIds);

        // 显式重新开始：写后回到第一页，新的整组结果把 D 放在首位。
        var restart = await store.ListNativeNotesAsync(_jia, 0, 2, NativeNoteSort.RecentEdited, Summary);
        Assert.Equal(new[] { "跨页·D", "跨页·A" }, restart.Items.Select(item => item.Title).ToArray());
        Assert.Equal(new[] { dEdited.NoteId, a.NoteId }, restart.Items.Select(item => item.NoteId).ToArray());
    }

    [Fact]
    public async Task Public_list_orders_both_sorts_by_note_creation_and_trusted_edit_clock()
    {
        // 端点实际调用的公共路径：DTO 的 CreatedAt 必须是笔记自己的创建时间，不是服务端受理时钟；
        // 两种排序各两页的身份与独立实现一致，甲二「编辑时间未知」读回为 null。
        var store = Store();
        var jia1 = await SeedAsync(store, _jia, "甲一", Sep(1), Sep(18));
        var jia2 = await SeedUnknownEditAsync(store, _jia, "甲二", Sep(14));
        var jia3 = await SeedAsync(store, _jia, "甲三", Sep(5), Sep(12));

        var edited1 = await store.ListNativeNotesAsync(_jia, 0, 2, NativeNoteSort.RecentEdited, Summary);
        var edited2 = await store.ListNativeNotesAsync(_jia, 2, 2, NativeNoteSort.RecentEdited, Summary);
        Assert.Equal(new[] { "甲一", "甲二" }, edited1.Items.Select(item => item.Title).ToArray());
        Assert.Equal(new[] { "甲三" }, edited2.Items.Select(item => item.Title).ToArray());
        Assert.Equal(new[] { jia1.NoteId, jia2.NoteId, jia3.NoteId },
            edited1.Items.Concat(edited2.Items).Select(item => item.NoteId).ToArray());
        Assert.Equal(new[] { Sep(1), Sep(14), Sep(5) }, edited1.Items.Concat(edited2.Items)
            .Select(item => item.CreatedAt.ToUnixTimeMilliseconds()).ToArray());
        Assert.Null(edited1.Items.Single(item => item.NoteId == jia2.NoteId).LastModifiedAt);

        var created1 = await store.ListNativeNotesAsync(_jia, 0, 2, NativeNoteSort.RecentCreated, Summary);
        var created2 = await store.ListNativeNotesAsync(_jia, 2, 2, NativeNoteSort.RecentCreated, Summary);
        Assert.Equal(new[] { "甲二", "甲三" }, created1.Items.Select(item => item.Title).ToArray());
        Assert.Equal(new[] { "甲一" }, created2.Items.Select(item => item.Title).ToArray());
        Assert.Equal(new[] { jia2.NoteId, jia3.NoteId, jia1.NoteId },
            created1.Items.Concat(created2.Items).Select(item => item.NoteId).ToArray());
    }

    [Fact]
    public async Task Concurrent_public_reads_and_page_turn_writes_keep_pages_consistent()
    {
        // 公共列表读取会解析并持久化内容时钟，必须与页间写入共用账号事务锁；并发下每页仍应是
        // 一个自洽快照：Total 不变、页内不重、身份只来自已发布版本，且 CreatedAt 不被受理时钟污染。
        var store = Store();
        var a = await SeedAsync(store, _jia, "并发·A", Jan(4), Sep(4));
        var b = await SeedAsync(store, _jia, "并发·B", Jan(3), Sep(3));
        var c = await SeedAsync(store, _jia, "并发·C", Jan(2), Sep(2));
        var d = await SeedAsync(store, _jia, "并发·D", Jan(1), Sep(1));
        var versions = new HashSet<Guid> { a.VersionId, b.VersionId, c.VersionId, d.VersionId };
        var created = new Dictionary<Guid, long>
        {
            [a.NoteId] = Jan(4), [b.NoteId] = Jan(3), [c.NoteId] = Jan(2), [d.NoteId] = Jan(1)
        };

        var reads = Enumerable.Range(0, 6)
            .Select(_ => store.ListNativeNotesAsync(_jia, 0, 3, NativeNoteSort.RecentEdited, Summary))
            .ToArray();
        var write = EditAsync(store, _jia, d, "## 并发·D\n\n页间并发更新。", Promoted());
        await Task.WhenAll(reads.Cast<Task>().Append(write));
        var dEdited = await write;
        versions.Add(dEdited.VersionId);

        foreach (var read in reads)
        {
            var page = await read;
            Assert.Equal(4, page.Total);
            Assert.Equal(3, page.Items.Count);
            Assert.Equal(3, page.Items.Select(item => item.NoteId).Distinct().Count());
            Assert.All(page.Items, item => Assert.Contains(item.CurrentVersionId, versions));
            Assert.All(page.Items, item =>
                Assert.Equal(created[item.NoteId], item.CreatedAt.ToUnixTimeMilliseconds()));
        }

        // 写入完成后再开新一轮：D 已按可信内容时钟进入首位，旧一轮的页不重放它。
        var restart = await store.ListNativeNotesAsync(_jia, 0, 3, NativeNoteSort.RecentEdited, Summary);
        Assert.Equal(new[] { dEdited.NoteId, a.NoteId, b.NoteId },
            restart.Items.Select(item => item.NoteId).ToArray());
    }

    [Fact]
    public async Task Cursor_continuation_never_repeats_and_restart_is_a_fresh_round()
    {
        var store = Store();
        var a = await SeedAsync(store, _jia, "跨页·A", Jan(4), Sep(4));
        var b = await SeedAsync(store, _jia, "跨页·B", Jan(3), Sep(3));
        var c = await SeedAsync(store, _jia, "跨页·C", Jan(2), Sep(2));
        var d = await SeedAsync(store, _jia, "跨页·D", Jan(1), Sep(1));

        var firstRound = await ListAsync(store, _jia);
        var page1 = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, firstRound, 0, 2, null);
        Assert.Equal(new[] { "跨页·A", "跨页·B" }, Titles(page1.Items));
        Assert.Equal(4, page1.Total);
        Assert.NotNull(page1.NextCursor);

        var dEdited = await EditAsync(store, _jia, d, "## 跨页·D\n\n页间更新。", Promoted());
        var afterWrite = await ListAsync(store, _jia);

        // 游标续读按「严格在该行之后」取页：B 不会重复，移到 B 之前的 D 也不会在本轮重放。
        var page2 = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, afterWrite, 0, 2, page1.NextCursor);
        Assert.Equal(new[] { "跨页·C" }, Titles(page2.Items));
        Assert.Null(page2.NextCursor);
        Assert.Empty(page2.Items.Select(item => item.NoteId)
            .Intersect(page1.Items.Select(item => item.NoteId)));
        Assert.DoesNotContain(page2.Items, item => item.NoteId == dEdited.NoteId);

        // 显式重新开始 = 新一轮：两页完整、互不重复，并包含刚被编辑的 D。
        var restart1 = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, afterWrite, 0, 2, null);
        var restart2 = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, afterWrite, 0, 2,
            restart1.NextCursor);
        Assert.Equal(new[] { "跨页·D", "跨页·A" }, Titles(restart1.Items));
        Assert.Equal(new[] { "跨页·B", "跨页·C" }, Titles(restart2.Items));
        Assert.Null(restart2.NextCursor);
        var restartIds = restart1.Items.Concat(restart2.Items).Select(item => item.NoteId).ToArray();
        Assert.Equal(new[] { dEdited.NoteId, a.NoteId, b.NoteId, c.NoteId }, restartIds);
        Assert.Equal(restartIds.Length, restartIds.Distinct().Count());
    }

    [Fact]
    public async Task First_and_last_page_boundaries_carry_the_full_count()
    {
        var store = Store();
        var seeded = new[]
        {
            await SeedAsync(store, _jia, "页界·A", Jan(15), Sep(5)),
            await SeedAsync(store, _jia, "页界·B", Jan(14), Sep(4)),
            await SeedAsync(store, _jia, "页界·C", Jan(13), Sep(3)),
            await SeedAsync(store, _jia, "页界·D", Jan(12), Sep(2)),
            await SeedAsync(store, _jia, "页界·E", Jan(11), Sep(1))
        };
        var rows = await ListAsync(store, _jia);

        var page1 = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 0, 2, null);
        var page2 = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 0, 2, page1.NextCursor);
        var page3 = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 0, 2, page2.NextCursor);
        Assert.Equal(new[] { "页界·A", "页界·B" }, Titles(page1.Items));
        Assert.Equal(new[] { "页界·C", "页界·D" }, Titles(page2.Items));
        Assert.Equal(new[] { "页界·E" }, Titles(page3.Items));
        Assert.Null(page3.NextCursor);
        Assert.All(new[] { page1, page2, page3 }, page => Assert.Equal(5, page.Total));
        var paged = page1.Items.Concat(page2.Items).Concat(page3.Items)
            .Select(item => item.NoteId).ToArray();
        Assert.Equal(seeded.Select(note => note.NoteId).ToArray(), paged);
        Assert.Equal(paged.Length, paged.Distinct().Count());

        // 末页恰好用完、越界第一页、越界 offset 都返回空页且保留总数。
        var exactLast = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 5, 2, null);
        Assert.Empty(exactLast.Items);
        Assert.Null(exactLast.NextCursor);
        Assert.Equal(5, exactLast.Total);
        var storeBeyond = await store.ListForProcessingAsync(_jia, 5, 2);
        Assert.Empty(storeBeyond.Items);
        Assert.Equal(5, storeBeyond.Total);

        // 单页上限与零页大小在独立实现和真实存储两侧都拒绝。
        await AssertCode(40001, () => Task.FromResult(
            NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 0, 0, null)));
        await AssertCode(40001, () => Task.FromResult(
            NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 0, 51, null)));
        await AssertCode(40001, () => store.ListForProcessingAsync(_jia, 0, 51));
    }

    [Fact]
    public async Task Ties_break_by_note_id_and_stay_disjoint_across_pages()
    {
        var store = Store();
        var seeded = new[]
        {
            await SeedAsync(store, _jia, "平局·甲", Jan(2), Feb(1)),
            await SeedAsync(store, _jia, "平局·乙", Jan(2), Feb(1)),
            await SeedAsync(store, _jia, "平局·丙", Jan(2), Feb(1))
        };
        var expected = seeded.Select(note => note.NoteId).OrderBy(id => id).ToArray();

        var rows = await ListAsync(store, _jia);
        // 静止集合上，主键与次键全相同也必须由 noteId 给出唯一稳定顺序。
        Assert.Equal(expected, NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 0, 50, null)
            .Items.Select(item => item.NoteId).ToArray());
        var ids = new List<Guid>();
        string? cursor = null;
        for (var index = 0; index < seeded.Length; index++)
        {
            var slice = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 0, 1, cursor);
            Assert.Single(slice.Items);
            ids.Add(slice.Items[0].NoteId);
            cursor = slice.NextCursor;
        }
        Assert.Null(cursor);
        Assert.Equal(expected, ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());

        var again = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 0, 50, null);
        Assert.Equal(expected, again.Items.Select(item => item.NoteId).ToArray());
    }

    [Fact]
    public async Task Cursor_is_bound_to_the_account_and_pages_stay_isolated()
    {
        var store = Store();
        var jia = new[]
        {
            await SeedAsync(store, _jia, "甲·一", Jan(2), Sep(2)),
            await SeedAsync(store, _jia, "甲·二", Jan(1), Sep(1))
        };
        var yi = new[]
        {
            await SeedAsync(store, _yi, "乙·一", Jan(2), Sep(2)),
            await SeedAsync(store, _yi, "乙·二", Jan(1), Sep(1))
        };

        var jiaRows = await ListAsync(store, _jia);
        var yiRows = await ListAsync(store, _yi);
        Assert.Equal(jia.Select(note => note.NoteId).OrderBy(id => id).ToArray(),
            jiaRows.Select(item => item.Value.NoteId).OrderBy(id => id).ToArray());
        Assert.Equal(yi.Select(note => note.NoteId).OrderBy(id => id).ToArray(),
            yiRows.Select(item => item.Value.NoteId).OrderBy(id => id).ToArray());
        Assert.Empty(jiaRows.Select(item => item.Value.NoteId)
            .Intersect(yiRows.Select(item => item.Value.NoteId)));

        var jiaFirst = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, jiaRows, 0, 1, null);
        Assert.NotNull(jiaFirst.NextCursor);
        // 甲的游标不能在乙的账号下续读或泄漏甲的行身份。
        await AssertCode(40001, () => Task.FromResult(
            NoteListPaging.Read(NoteListPaging.RecentEdited, _yi, yiRows, 0, 1, jiaFirst.NextCursor)));
    }

    [Fact]
    public void Three_notes_two_orders_two_pages_use_note_creation_and_trusted_edit_clock()
    {
        // 验收 v2 §10 的甲一/甲二/甲三：编辑序 甲一(9-18)、甲二(未知→9-14创建)、甲三(9-12)；
        // 创建序 甲二(9-14)、甲三(9-5)、甲一(9-1)。服务端受理时刻不参与任何一键。
        var jia1 = Guid.NewGuid();
        var jia2 = Guid.NewGuid();
        var jia3 = Guid.NewGuid();
        var editedRows = new List<(Titled, NoteListPaging.Key)>
        {
            (new("甲一", jia1), NoteListPaging.KeyFor(NoteListPaging.RecentEdited, Sep(1), Sep(18), jia1)),
            (new("甲二", jia2), NoteListPaging.KeyFor(NoteListPaging.RecentEdited, Sep(14), null, jia2)),
            (new("甲三", jia3), NoteListPaging.KeyFor(NoteListPaging.RecentEdited, Sep(5), Sep(12), jia3))
        };
        var edited1 = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, editedRows, 0, 2, null);
        var edited2 = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, editedRows, 0, 2,
            edited1.NextCursor);
        Assert.Equal(new[] { "甲一", "甲二" }, edited1.Items.Select(row => row.Title));
        Assert.Equal(new[] { "甲三" }, edited2.Items.Select(row => row.Title));
        Assert.Equal(new[] { jia1, jia2, jia3 }, edited1.Items.Concat(edited2.Items)
            .Select(row => row.NoteId));

        var createdRows = new List<(Titled, NoteListPaging.Key)>
        {
            (new("甲一", jia1), NoteListPaging.KeyFor(NoteListPaging.RecentCreated, Sep(1), Sep(18), jia1)),
            (new("甲二", jia2), NoteListPaging.KeyFor(NoteListPaging.RecentCreated, Sep(14), null, jia2)),
            (new("甲三", jia3), NoteListPaging.KeyFor(NoteListPaging.RecentCreated, Sep(5), Sep(12), jia3))
        };
        var created1 = NoteListPaging.Read(NoteListPaging.RecentCreated, _jia, createdRows, 0, 2, null);
        var created2 = NoteListPaging.Read(NoteListPaging.RecentCreated, _jia, createdRows, 0, 2,
            created1.NextCursor);
        Assert.Equal(new[] { "甲二", "甲三" }, created1.Items.Select(row => row.Title));
        Assert.Equal(new[] { "甲一" }, created2.Items.Select(row => row.Title));
        Assert.Equal(new[] { jia2, jia3, jia1 }, created1.Items.Concat(created2.Items)
            .Select(row => row.NoteId));
    }

    [Fact]
    public void Invalid_mixed_or_cross_order_cursors_are_rejected()
    {
        var rows = new[]
        {
            ("甲一", NoteListPaging.KeyFor(NoteListPaging.RecentEdited, Sep(1), Sep(18), Guid.NewGuid())),
            ("甲二", NoteListPaging.KeyFor(NoteListPaging.RecentEdited, Sep(14), null, Guid.NewGuid())),
            ("甲三", NoteListPaging.KeyFor(NoteListPaging.RecentEdited, Sep(5), Sep(12), Guid.NewGuid()))
        };
        var first = NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 0, 1, null);
        Assert.NotNull(first.NextCursor);

        Assert.Equal(NoteListPaging.RecentEdited, NoteListPaging.NormalizeOrder(null));
        Assert.Equal(NoteListPaging.RecentCreated, NoteListPaging.NormalizeOrder("recent_created"));
        AssertCodeSync(40001, () => NoteListPaging.NormalizeOrder("created"));
        AssertCodeSync(40001, () => NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 0, 1, "not-a-cursor"));
        AssertCodeSync(40001, () => NoteListPaging.Read(NoteListPaging.RecentCreated, _jia, rows, 0, 1,
            first.NextCursor));
        AssertCodeSync(40001, () => NoteListPaging.Read(NoteListPaging.RecentEdited, _jia, rows, 2, 1,
            first.NextCursor));
    }

    private NoteMaterialUploadStore Store() => new(Options.Create(_options));

    private static async Task<SeededNote> SeedAsync(NoteMaterialUploadStore store, Guid user,
        string title, long createdMillis, long editedMillis, Guid? noteId = null)
    {
        var id = noteId ?? Guid.NewGuid();
        var fixture = BuildVersion(id, Guid.NewGuid(), null, editedMillis, createdMillis, 1, title,
            $"## {title}\n\n首版正文。");
        await PublishAsync(store, user, fixture);
        return new SeededNote(id, fixture.Request.VersionId, title, createdMillis, editedMillis);
    }

    /// <summary>
    /// 首次上传前正文已编辑（revision ≥ 1）、但没有基版本且候选时刻早于创建时间：
    /// 服务端只认「无法证明的内容保存时刻 = 未知」，不得回落到受理时钟。
    /// </summary>
    private static async Task<SeededNote> SeedUnknownEditAsync(NoteMaterialUploadStore store, Guid user,
        string title, long createdMillis)
    {
        var noteId = Guid.NewGuid();
        var fixture = BuildVersion(noteId, Guid.NewGuid(), null, createdMillis - 1, createdMillis, 1,
            title, $"## {title}\n\n首次上传前已编辑。");
        await PublishAsync(store, user, fixture);
        return new SeededNote(noteId, fixture.Request.VersionId, title, createdMillis, createdMillis - 1);
    }

    private static Task<NativeNoteProcessingSummaryDto> Summary(Guid userId, Guid noteId,
        Guid versionId, CancellationToken ct) =>
        Task.FromResult(new NativeNoteProcessingSummaryDto("Uploaded", DateTimeOffset.UnixEpoch,
            NoteProcessingState.PendingProcessing, NoteProcessingChainState.NotApplicable,
            NoteProcessingChainState.NotApplicable, null, null));

    private static async Task<SeededNote> EditAsync(NoteMaterialUploadStore store, Guid user,
        SeededNote previous, string text, long editedMillis)
    {
        var fixture = BuildVersion(previous.NoteId, Guid.NewGuid(), previous.VersionId, editedMillis,
            previous.CreatedAtMillis, 2, previous.Title, text);
        await PublishAsync(store, user, fixture);
        return previous with { VersionId = fixture.Request.VersionId, EditedAtMillis = editedMillis };
    }

    private static async Task PublishAsync(NoteMaterialUploadStore store, Guid user, Fixture fixture)
    {
        await store.BeginAsync(user, fixture.Request);
        for (var file = 0; file < fixture.Content.Count; file++)
        {
            var bytes = fixture.Content[file];
            var partCount = (bytes.Length + NoteMaterialUploadOptions.PartSizeBytes - 1)
                / NoteMaterialUploadOptions.PartSizeBytes;
            for (var part = 0; part < partCount; part++)
            {
                var start = part * NoteMaterialUploadOptions.PartSizeBytes;
                var chunk = bytes.AsSpan(start,
                    Math.Min(NoteMaterialUploadOptions.PartSizeBytes, bytes.Length - start)).ToArray();
                await store.UploadPartAsync(user, fixture.Request.VersionId, file, part, Hash(chunk),
                    new MemoryStream(chunk));
            }
        }
        await store.CompleteAsync(user, fixture.Request.VersionId);
    }

    private static async Task<List<(NoteMaterialUploadStore.NativeNoteListEntry Value, NoteListPaging.Key Key)>>
        ListAsync(NoteMaterialUploadStore store, Guid user)
    {
        var page = await store.ListForProcessingAsync(user, 0, 50);
        return page.Items.Select(item => (Value: item,
            Key: NoteListPaging.KeyFor(NoteListPaging.RecentEdited,
                item.CreatedAt.ToUnixTimeMilliseconds(),
                item.LastModifiedAt is { } last ? last.ToUnixTimeMilliseconds() : null,
                item.NoteId))).ToList();
    }

    private static string[] Titles(IEnumerable<NoteMaterialUploadStore.NativeNoteListEntry> items) =>
        items.Select(item => item.Title).ToArray();

    private static async Task AssertCode(int code, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<DomainException>(action);
        Assert.Equal(code, error.ErrorCode);
    }

    private static void AssertCodeSync(int code, Action action)
    {
        var error = Assert.Throws<DomainException>(action);
        Assert.Equal(code, error.ErrorCode);
    }

    private static long Jan(int day) =>
        new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static long Feb(int day) =>
        new DateTimeOffset(2026, 2, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    /// <summary>
    /// 页间写入用的“最新编辑”时刻，晚于所有夹具编辑时间，且仍在服务端受理时钟的容差内，
    /// 以免把“时钟越界按未知处理”的规则混进页间连续性断言。
    /// </summary>
    private static long Promoted() =>
        new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static long Sep(int day) =>
        new DateTimeOffset(2026, 9, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>
    /// 按真实材料协议构造最小版本：note.json + document.md，并同时写入包根与可信内容保存时钟。
    /// 同一夹具在基线（包根当编辑时间）与 e139 内容时钟实现下都得到同一顺序。
    /// </summary>
    private static Fixture BuildVersion(Guid noteId, Guid versionId, Guid? baseVersionId,
        long rootMillis, long noteCreatedMillis, int revision, string title, string text)
    {
        var note = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["id"] = noteId.ToString("D"),
            ["title"] = title,
            ["revision"] = revision,
            ["createdAtMillis"] = noteCreatedMillis,
            ["updatedAtMillis"] = rootMillis,
            ["blocks"] = new object[]
            {
                new { id = Guid.NewGuid().ToString("D"), kind = "markdown", text }
            }
        };
        var noteJson = JsonSerializer.Serialize(note, Json);
        var noteBytes = Encoding.UTF8.GetBytes(noteJson);
        var markdownBytes = Encoding.UTF8.GetBytes(text);
        var input = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["id"] = versionId.ToString("D"),
            ["createdAtMillis"] = rootMillis,
            ["note"] = JsonSerializer.Deserialize<JsonElement>(noteJson),
            ["recordings"] = Array.Empty<object>()
        };
        var inputJson = JsonSerializer.Serialize(input, Json);
        var files = new object[]
        {
            new
            {
                path = "note.json", kind = "Document", sha256 = Hash(noteBytes),
                sizeBytes = noteBytes.Length
            },
            new
            {
                path = "document.md", kind = "Markdown", sha256 = Hash(markdownBytes),
                sizeBytes = markdownBytes.Length
            }
        };
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            versionId = versionId.ToString("D"),
            noteId = noteId.ToString("D"),
            revision,
            inputSha256 = Hash(Encoding.UTF8.GetBytes(inputJson)),
            files
        }, Json);
        return new Fixture(
            new BeginNoteMaterialUploadRequest(versionId, noteId, baseVersionId, inputJson, manifestJson, true),
            new List<byte[]> { noteBytes, markdownBytes });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed record Fixture(BeginNoteMaterialUploadRequest Request, List<byte[]> Content);

    private sealed record SeededNote(Guid NoteId, Guid VersionId, string Title,
        long CreatedAtMillis, long EditedAtMillis);

    private sealed record Titled(string Title, Guid NoteId);

}
