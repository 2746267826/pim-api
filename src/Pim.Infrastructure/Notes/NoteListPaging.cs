using System.Globalization;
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
/// <item>a page returns an opaque cursor naming the exact row it ended on;</item>
/// <item>the next page is "rows strictly after that cursor", so a batch can never repeat a row;</item>
/// <item>a row that moved above the cursor is not replayed mid-pass; the documented recovery is
/// an explicit restart from the first page, which is a new round with its own cursor.</item>
/// </list>
/// </summary>
internal static class NoteListPaging
{
    internal const string RecentEdited = "recent_edited";
    internal const string RecentCreated = "recent_created";
    internal const int MinLimit = 1;
    internal const int MaxLimit = 50;
    private const string CursorVersion = "v1";

    /// <summary>Comparison key of one row in the selected order.</summary>
    internal readonly record struct Key(long Primary, long Secondary, Guid NoteId);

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
    /// Slices one page. Pass either <paramref name="offset"/> (first page of a round, or legacy
    /// offset calls) or <paramref name="cursor"/> (continuation of the same round), never both.
    /// </summary>
    internal static Window<T> Read<T>(string order, Guid userId,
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
            if (!TryDecodeCursor(cursor, userId, out var cursorOrder, out var after))
                throw new DomainException(40001, "分页游标无效或不属于当前账号，请从第一页重新开始");
            if (!string.Equals(cursorOrder, NormalizeOrder(order), StringComparison.Ordinal))
                throw new DomainException(40001, "排序方式与分页游标不一致，请从第一页重新开始");
            start = FirstAfter(ordered, after);
        }

        var items = ordered.Skip(start).Take(limit).Select(row => row.Value).ToArray();
        var hasMore = start + items.Length < ordered.Count;
        var nextCursor = hasMore
            ? EncodeCursor(NormalizeOrder(order), userId, ordered[start + items.Length - 1].Key)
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

    private static string EncodeCursor(string order, Guid userId, Key key)
    {
        var payload = string.Join('|',
            CursorVersion,
            order,
            key.Primary.ToString(CultureInfo.InvariantCulture),
            key.Secondary.ToString(CultureInfo.InvariantCulture),
            key.NoteId.ToString("D"),
            userId.ToString("D"));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static bool TryDecodeCursor(string cursor, Guid userId, out string order, out Key key)
    {
        order = string.Empty;
        key = default;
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
        if (parts.Length != 6 ||
            !string.Equals(parts[0], CursorVersion, StringComparison.Ordinal) ||
            !string.Equals(parts[1], RecentEdited, StringComparison.Ordinal) &&
            !string.Equals(parts[1], RecentCreated, StringComparison.Ordinal) ||
            !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var primary) ||
            !long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var secondary) ||
            !Guid.TryParseExact(parts[4], "D", out var noteId) ||
            !Guid.TryParseExact(parts[5], "D", out var owner) ||
            owner != userId)
            return false;

        order = parts[1];
        key = new Key(primary, secondary, noteId);
        return true;
    }

    private sealed class KeyComparer : IComparer<Key>
    {
        internal static readonly KeyComparer Instance = new();

        public int Compare(Key left, Key right)
        {
            var primary = right.Primary.CompareTo(left.Primary);
            if (primary != 0) return primary;
            var secondary = right.Secondary.CompareTo(left.Secondary);
            if (secondary != 0) return secondary;
            return left.NoteId.CompareTo(right.NoteId);
        }
    }
}
