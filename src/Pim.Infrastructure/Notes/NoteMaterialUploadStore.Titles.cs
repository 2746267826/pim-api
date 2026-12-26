using Pim.Core.Exceptions;
using Pim.Core.Notes;

namespace Pim.Infrastructure.Notes;

public sealed partial class NoteMaterialUploadStore
{
    public async Task<NoteTitleDto> GetTitleAsync(Guid userId, Guid noteId,
        CancellationToken ct = default)
    {
        if (noteId == Guid.Empty) throw new DomainException(40001, "笔记标识无效");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireActive(ledger, noteId, "读取笔记标题");
        var currentVersionId = Current(ledger, noteId)
            ?? throw new DomainException(40401, "当前完整笔记不存在");
        var currentVersion = await RequestAsync(userId, currentVersionId, ct);
        var materialTitle = ReadTitle(currentVersion.InputJson);
        var state = ledger.Titles.GetValueOrDefault(Key(noteId));
        if (state is null)
            return new(Guid.Empty, materialTitle, false);
        var modified = state.ModelBaselineTitle is { } baseline
            ? !string.Equals(state.Title, baseline, StringComparison.Ordinal)
            : !string.Equals(state.Title, "未命名笔记", StringComparison.Ordinal);
        return new(state.Revision, state.Title, modified, state.SuggestedTitle,
            state.SuggestedSourceVersionId);
    }

    public async Task<NoteTitleDto> SaveTitleAsync(Guid userId, Guid noteId,
        SaveNoteTitleRequest request, CancellationToken ct = default)
    {
        var title = NormalizeTitle(request.Title);
        if (noteId == Guid.Empty) throw new DomainException(40001, "笔记标识无效");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireActive(ledger, noteId, "保存笔记标题");
        if (IsInDeletedFolder(ledger, noteId))
            throw new DomainException(40901, "笔记所在文件夹正在回收，请稍后重试");
        var currentVersionId = Current(ledger, noteId)
            ?? throw new DomainException(40401, "当前完整笔记不存在");
        var currentVersion = await RequestAsync(userId, currentVersionId, ct);
        var noteKey = Key(noteId);
        var current = ledger.Titles.GetValueOrDefault(noteKey);
        var currentTitle = current?.Title ?? ReadTitle(currentVersion.InputJson);
        var currentRevision = current?.Revision ?? Guid.Empty;
        if (request.ExpectedRevision != currentRevision)
            throw new DomainException(40901, "笔记标题已在另一端更新，请刷新后重试");
        if (string.Equals(currentTitle, title, StringComparison.Ordinal))
            return DescribeTitle(current, currentTitle);

        current ??= new StoredTitleState(ReadTitle(currentVersion.InputJson), currentTitle,
            null, null, null, Guid.NewGuid());
        current = current with { Title = title, Revision = Guid.NewGuid() };
        ledger.Titles[noteKey] = current;
        await SaveLedgerAsync(userId, ledger, ct);
        return DescribeTitle(current, title);
    }

    public async Task<NoteTitleMutationDto> ApplyTitleSuggestionAsync(Guid userId, Guid noteId,
        ApplyNoteTitleSuggestionRequest request, CancellationToken ct = default)
    {
        var title = NormalizeTitle(request.Title);
        if (noteId == Guid.Empty || request.SourceVersionId == Guid.Empty)
            throw new DomainException(40001, "笔记或标题来源标识无效");
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        await PruneAsync(userId, ledger, ct);
        RequireActive(ledger, noteId, "采用模型标题");
        var noteKey = Key(noteId);
        var current = ledger.Titles.GetValueOrDefault(noteKey)
            ?? throw new DomainException(40401, "当前笔记没有可采用的模型标题");
        if (current.Revision != request.ExpectedRevision ||
            current.SuggestedSourceVersionId != request.SourceVersionId ||
            !string.Equals(current.SuggestedTitle, title, StringComparison.Ordinal))
            throw new DomainException(40901, "标题建议或当前标题已变化，请刷新后重新比较");
        if (!string.Equals(current.Title, title, StringComparison.Ordinal))
            current = current with { Title = title, Revision = Guid.NewGuid() };
        current = current with { ModelBaselineTitle = title };
        ledger.Titles[noteKey] = current;
        await SaveLedgerAsync(userId, ledger, ct);
        return new(DescribeTitle(current, current.Title), true);
    }

    internal async Task<bool> ApplyGeneratedTitleSuggestionAsync(Guid userId, Guid noteId,
        Guid sourceVersionId, string suggestion, CancellationToken ct = default)
    {
        string title;
        try { title = NormalizeTitle(suggestion); }
        catch (DomainException) { return false; }
        if (noteId == Guid.Empty || sourceVersionId == Guid.Empty) return false;
        await using var lease = await LockAsync(userId, ct);
        var ledger = await LoadLedgerAsync(userId, ct);
        if (NoteStatus(ledger, noteId) != "Active" || IsInDeletedFolder(ledger, noteId)) return false;
        var currentVersionId = Current(ledger, noteId);
        var currentRequest = currentVersionId is { } id
            ? await RequestAsync(userId, id, ct)
            : null;
        if (currentRequest is null) return false;
        var noteKey = Key(noteId);
        var current = ledger.Titles.GetValueOrDefault(noteKey);
        var originalTitle = current?.Title ?? ReadTitle(currentRequest.InputJson);
        current ??= new StoredTitleState(originalTitle, originalTitle, null, null, null,
            Guid.NewGuid());
        var wasManuallyModified = current.ModelBaselineTitle is { } baseline
            ? !string.Equals(current.Title, baseline, StringComparison.Ordinal)
            : !string.Equals(current.Title, "未命名笔记", StringComparison.Ordinal);
        var sameAsCurrent = string.Equals(current.Title, title, StringComparison.Ordinal);
        var apply = currentVersionId == sourceVersionId && (!wasManuallyModified || sameAsCurrent);
        current = current with
        {
            SuggestedTitle = title,
            SuggestedSourceVersionId = sourceVersionId,
            Title = apply ? title : current.Title,
            ModelBaselineTitle = apply ? title : current.ModelBaselineTitle,
            Revision = Guid.NewGuid()
        };
        ledger.Titles[noteKey] = current;
        await SaveLedgerAsync(userId, ledger, ct);
        return apply;
    }

    private static NoteTitleDto DescribeTitle(StoredTitleState? state, string fallback) =>
        state is null
            ? new(Guid.Empty, fallback, false)
            : new(state.Revision, state.Title,
                state.ModelBaselineTitle is { } baseline
                    ? !string.Equals(state.Title, baseline, StringComparison.Ordinal)
                    : !string.Equals(state.Title, "未命名笔记", StringComparison.Ordinal),
                state.SuggestedTitle, state.SuggestedSourceVersionId);

    private static string NormalizeTitle(string? value)
    {
        var title = value?.Trim() ?? string.Empty;
        if (title.Length == 0 || title.Length > 500 || title.Any(char.IsControl))
            throw new DomainException(40001, "标题不能为空且不能超过500个字符");
        return title;
    }

    private sealed record StoredTitleState(
        string InitialTitle,
        string Title,
        string? ModelBaselineTitle,
        string? SuggestedTitle,
        Guid? SuggestedSourceVersionId,
        Guid Revision);
}
