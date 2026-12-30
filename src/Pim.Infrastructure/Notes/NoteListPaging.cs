using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Pim.Core.Exceptions;

namespace Pim.Infrastructure.Notes;

/// <summary>
/// Deterministic continuation for the native-note list.
///
/// Offset/limit cannot continue a page sequence while the ordered set changes. Editing a note
/// that is still on a later page moves it above the offset, so the next offset repeats the last
/// row of the previous page and drops the edited note. The isolated acceptance artifact
/// 15427219407 recorded exactly that: page one [A,B], edit D, page two [B,C] with duplicate B and
/// missing D.
///
/// This type defines the contract that makes continuation verifiable:
/// <list type="bullet">
/// <item>the full match set is ordered by primary descending, secondary descending, note id
/// ascending, so the order is total and ties never swap between pages or rounds;</item>
/// <item>a page returns an opaque cursor naming the exact row it ended on <em>and</em> the
/// deterministic fingerprint of the visible set that issued it (note id + current version id);</item>
/// <item>a valid cursor continues strictly after its row while the fingerprint still matches, so
/// same-version re-uploads or processing that do not move the current version can continue;</item>
/// <item>once the set or any current version changed, continuation returns HTTP 409 with the
/// existing business code 40901 and "笔记列表已更新，请从第一页重新开始" (plus the diagnostic
/// correlation id) instead of silently skipping or repeating rows;</item>
/// <item>malformed cursors, another account, another order or a cursor combined with a non-zero
/// offset stay HTTP 400 / 40001; a valid v1 cursor (previous release format) has no fingerprint
/// and is also answered with the explicit 409/40901 restart;</item>
/// <item>recovery is an explicit restart from the first page, which is a new round with its own
/// cursor; legacy offset-only calls keep working and the last page carries an explicit null.</item>
/// </list>
/// </summary>
internal static class NoteListPaging
{
    internal const string RecentEdited = "recent_edited";
    internal const string RecentCreated = "recent_created";
    internal const int MinLimit = 1;
    internal const int MaxLimit = 50;
    private const string CursorVersion = "v2";

    /// <summary>Comparison key of one row in the selected order.</summary>
    internal readonly record struct Key(long Primary, long Secondary, Guid NoteId, bool IsPinned = false);

    /// <summary>One page plus the cursor that continues the same round.</summary>
    internal sealed record Window<T>(IReadOnlyList<T> Items, int Total, string? NextCursor);

    internal static string NormalizeOrder(string? order)
    {
        if (string.IsNullOrWhiteSpace(order) || string.Equals(order, RecentEdited, StringComparison.Ordinal))
            return RecentEdited;
        if (string.Equals(order, RecentCreated, StringComparison.Ordinal))
            return RecentCreated;
        throw new DomainException(40001, "sort 只支持 recent_edited 或 recent_created");
    }

    /// <summary>
    /// Builds the comparison key from the note's own creation time and the trusted content save
    /// clock. The server accept time is deliberately not an input: it is not a creation or edit
    /// time and using it reorders rows after a re-upload without the note changing.
    /// </summary>
    internal static Key KeyFor(string order, long noteCreatedAtMillis, long? contentSavedAtMillis, Guid noteId)
    {
        var normalized = NormalizeOrder(order);
        return normalized switch
        {
            RecentCreated => new(noteCreatedAtMillis, contentSavedAtMillis ?? long.MinValue, noteId),
            _ => new(contentSavedAtMillis ?? noteCreatedAtMillis, noteCreatedAtMillis, noteId)
        };
    }

    internal static List<(T Value, Key Key)> Sort<T>(IEnumerable<(T Value, Key Key)> rows) =>
        rows.OrderBy(row => row.Key, KeyComparer.Instance).ToList();

    /// <summary>
    /// Deterministic identity of the visible set: note id plus its current version id, sorted by
    /// note id. A continuation cursor carries the fingerprint of the set it was issued on, so a
    /// page turn that adds, removes or re-versions a row returns an explicit restart instead of
    /// silently skipping or repeating rows. Re-uploading or processing without moving the current
    /// version pointer keeps the same fingerprint and can continue.
    /// </summary>
    internal static string Fingerprint(IEnumerable<(Guid NoteId, Guid VersionId)> rows,
        IReadOnlySet<Guid>? pinned = null)
    {
        var builder = new StringBuilder();
        foreach (var row in rows.OrderBy(row => row.NoteId))
        {
            // Keep the old fingerprint for an unmarked library. A pin changes the page boundary.
            if (pinned?.Contains(row.NoteId) == true) builder.Append('*');
            builder.Append(row.NoteId.ToString("D")).Append(':')
                .Append(row.VersionId.ToString("D")).Append(';');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant()[..32];
    }

    private static string Fingerprint(IEnumerable<Guid> noteIds) =>
        Fingerprint(noteIds.Select(noteId => (NoteId: noteId, VersionId: noteId)));

    /// <summary>
    /// Slices one page. Pass either <paramref name="offset"/> (first page of a round, or legacy
    /// offset calls) or <paramref name="cursor"/> (continuation of the same round), never both.
    /// </summary>
    internal static Window<T> Read<T>(string order, Guid userId,
        IEnumerable<(T Value, Key Key)> rows, int offset, int limit, string? cursor)
        => Read(order, userId, Fingerprint(rows.Select(row => row.Key.NoteId)),
            rows, offset, limit, cursor);

    internal static Window<T> Read<T>(string order, Guid userId, string fingerprint,
        IEnumerable<(T Value, Key Key)> rows, int offset, int limit, string? cursor)
    {
        if (limit is < MinLimit or > MaxLimit)
            throw new DomainException(40001, $"笔记分页范围无效，单页最多{MaxLimit}篇");
        if (offset < 0)
            throw new DomainException(40001, "笔记分页范围无效，起始位置不能为负数");

        var ordered = Sort(rows);
        var start = offset;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (offset != 0)
                throw new DomainException(40001, "续读分页时 offset 必须为 0，请从第一页重新开始");
            if (!TryDecodeCursor(cursor, userId, out var cursorOrder, out var after,
                    out var cursorFingerprint, out var legacyCursor))
                throw new DomainException(40001, "分页游标无效或不属于当前账号，请从第一页重新开始");
            if (!string.Equals(cursorOrder, NormalizeOrder(order), StringComparison.Ordinal))
                throw new DomainException(40001, "排序方式与分页游标不一致，请从第一页重新开始");
            // v1 游标没有集合指纹，无法证明续读仍落在同一可见集合上，只能明确重开。
            if (legacyCursor)
                throw new DomainException(40901, "笔记列表已更新，请从第一页重新开始");
            if (!string.Equals(cursorFingerprint, fingerprint, StringComparison.Ordinal))
                throw new DomainException(40901, "笔记列表已更新，请从第一页重新开始");
            // The verified fingerprint also binds pin membership. Recover it by stable id so
            // pre-marker v2 cursors and existing consumers can keep the same wire format.
            var anchor = ordered.FindIndex(row => row.Key.NoteId == after.NoteId);
            if (anchor < 0) throw new DomainException(40901, "笔记列表已更新，请从第一页重新开始");
            start = FirstAfter(ordered, after with { IsPinned = ordered[anchor].Key.IsPinned });
        }

        var items = ordered.Skip(start).Take(limit).Select(row => row.Value).ToArray();
        var hasMore = start + items.Length < ordered.Count;
        var nextCursor = hasMore
            ? EncodeCursor(NormalizeOrder(order), fingerprint, userId,
                ordered[start + items.Length - 1].Key)
            : null;
        return new(items, ordered.Count, nextCursor);
    }

    private static int FirstAfter<T>(IReadOnlyList<(T Value, Key Key)> rows, Key after)
    {
        var low = 0;
        var high = rows.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (KeyComparer.Instance.Compare(rows[middle].Key, after) <= 0) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static string EncodeCursor(string order, string fingerprint, Guid userId, Key key)
    {
        var payload = string.Join('|',
            CursorVersion,
            order,
            key.Primary.ToString(CultureInfo.InvariantCulture),
            key.Secondary.ToString(CultureInfo.InvariantCulture),
            key.NoteId.ToString("D"),
            userId.ToString("D"),
            fingerprint);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static bool TryDecodeCursor(string cursor, Guid userId, out string order, out Key key,
        out string fingerprint, out bool legacy)
    {
        order = string.Empty;
        key = default;
        fingerprint = string.Empty;
        legacy = false;
        string text;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            text = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            return false;
        }

        var parts = text.Split('|');
        // v1（上一版有效格式）在账号与排序校验通过后按「明确重开」处理；
        // v2 额外绑定签发时的可见集合指纹。
        if (parts.Length is not (6 or 7) ||
            !string.Equals(parts[0], parts.Length == 7 ? CursorVersion : "v1", StringComparison.Ordinal) ||
            !string.Equals(parts[1], RecentEdited, StringComparison.Ordinal) &&
            !string.Equals(parts[1], RecentCreated, StringComparison.Ordinal) ||
            !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var primary) ||
            !long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var secondary) ||
            !Guid.TryParseExact(parts[4], "D", out var noteId) ||
            !Guid.TryParseExact(parts[5], "D", out var owner) ||
            owner != userId)
            return false;
        if (parts.Length == 7)
        {
            if (parts[6].Length != 32 ||
                !parts[6].All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
            fingerprint = parts[6];
        }
        legacy = parts.Length == 6;

        order = parts[1];
        key = new Key(primary, secondary, noteId);
        return true;
    }

    private sealed class KeyComparer : IComparer<Key>
    {
        internal static readonly KeyComparer Instance = new();

        public int Compare(Key left, Key right)
        {
            var pinned = right.IsPinned.CompareTo(left.IsPinned);
            if (pinned != 0) return pinned;
            var primary = right.Primary.CompareTo(left.Primary);
            if (primary != 0) return primary;
            var secondary = right.Secondary.CompareTo(left.Secondary);
            if (secondary != 0) return secondary;
            return left.NoteId.CompareTo(right.NoteId);
        }
    }
}
