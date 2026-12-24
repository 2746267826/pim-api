using Microsoft.AspNetCore.Mvc;
using Pim.Api.DTOs;
using Pim.Api.Services;
using Pim.Core.Common;
using Pim.Core.Exceptions;
using Pim.Core.Notes;
using Pim.Infrastructure.Notes;
using Pim.Infrastructure.Auth;
using Pim.Module.Calendar.DTOs;
using Pim.Module.Calendar.Services;
using Pim.Module.Files.Providers.Local;
using Pim.Module.Files.Services;

namespace Pim.Api.Endpoints;

public static class RecycleBinEndpoints
{
    public const string Root = "/api/v1/recycle-bin";

    public static IEndpointRouteBuilder MapRecycleBinEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Root)
            .RequireAuthorization()
            .WithTags("Unified recycle bin");

        group.MapGet("", async (
            [FromQuery] string? domain,
            [FromQuery] string? search,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            UnifiedRecycleBinService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<UnifiedRecycleBinPageDto>.Ok(
                await service.ListAsync(domain, search, page ?? 1, pageSize ?? 50, ct))))
            .Produces<ApiResponse<UnifiedRecycleBinPageDto>>()
            .Produces(401).Produces<ApiResponse<string>>(400);

        group.MapPost("/restore", async (
            UnifiedRecycleBinRestoreRequest request,
            UnifiedRecycleBinService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<UnifiedRecycleBinRestoreResponse>.Ok(
                await service.RestoreAsync(request, ct))))
            .Produces<ApiResponse<UnifiedRecycleBinRestoreResponse>>()
            .Produces(400).Produces(401);

        group.MapPost("/purge", async (
            RecycleBinPurgeRequest request,
            RecycleBinPurgeService service,
            CancellationToken ct) =>
            Results.Ok(ApiResponse<RecycleBinBatchReceiptDto>.Ok(
                await service.PurgeAsync(request, ct))))
            .Produces<ApiResponse<RecycleBinBatchReceiptDto>>()
            .Produces(400).Produces(401).Produces(409);

        return endpoints;
    }
}

public sealed class UnifiedRecycleBinService(
    NativeNoteMcpService nativeNotes,
    CalendarRecycleBinService calendar,
    FileOperationService fileOperations,
    FileWriteService files,
    ILogger<UnifiedRecycleBinService> logger,
    NativeNoteRecycleService noteRecycle,
    NoteMaterialUploadStore materials,
    ICurrentUserService currentUser)
{
    private const int MaxPageSize = 100;
    private const int NotePageSize = 50;
    private Guid UserId => currentUser.UserId ?? throw new DomainException(40101, "请先登录");

    public async Task<UnifiedRecycleBinPageDto> ListAsync(string? domain, string? search,
        int page, int pageSize, CancellationToken ct)
    {
        if (page < 1 || pageSize is < 1 or > MaxPageSize)
            throw new DomainException(40001, "回收站分页范围无效，每页最多100项");

        var normalizedDomain = NormalizeDomain(domain);
        var items = new List<UnifiedRecycleBinItemDto>();
        if (normalizedDomain is null or "notes")
            items.AddRange(await ListNotesAsync(ct));
        if (normalizedDomain is null or "files")
            items.AddRange(await ListFilesAsync(ct));
        if (normalizedDomain is null or "tasks" or "calendar")
            items.AddRange(await ListCalendarAsync(normalizedDomain, ct));

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            items = items.Where(item =>
                    item.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || (item.Location?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
        }

        return UnifiedRecycleBinPaging.CreatePage(items, page, pageSize);
    }

    public async Task<UnifiedRecycleBinRestoreResponse> RestoreAsync(
        UnifiedRecycleBinRestoreRequest request, CancellationToken ct)
    {
        if (request.Items is null || request.Items.Count is < 1 or > MaxPageSize
            || request.Items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Domain)
                || string.IsNullOrWhiteSpace(item.Type) || item.Id == Guid.Empty
                || (item.Domain.Equals("notes", StringComparison.OrdinalIgnoreCase)
                    && item.Type.Equals("note", StringComparison.OrdinalIgnoreCase)
                    && (!item.RequestId.HasValue || item.RequestId == Guid.Empty
                        || !item.ExpectedRevision.HasValue || item.ExpectedRevision == Guid.Empty))
                || (item.Domain.Equals("notes", StringComparison.OrdinalIgnoreCase)
                    && (item.Type.Equals("tag", StringComparison.OrdinalIgnoreCase)
                        || item.Type.Equals("folder", StringComparison.OrdinalIgnoreCase))
                    && !item.ExpectedDeletedAt.HasValue)
                || (item.Domain.Equals("calendar", StringComparison.OrdinalIgnoreCase)
                    || item.Domain.Equals("tasks", StringComparison.OrdinalIgnoreCase))
                    && (!item.RequestId.HasValue || item.RequestId == Guid.Empty)))
            throw new DomainException(40001, "恢复操作需包含1至100个有效回收项");

        var identities = request.Items.Select(item =>
            $"{item.Domain.Trim().ToLowerInvariant()}:{item.Type.Trim().ToLowerInvariant()}:{item.Id:D}").ToArray();
        if (identities.Distinct(StringComparer.Ordinal).Count() != identities.Length)
            throw new DomainException(40001, "同一批恢复请求不能重复包含相同回收项");

        var executionOrder = request.Items
            .Select((item, index) => (Item: item, Index: index))
            .OrderBy(entry => IsFolderRestore(entry.Item) ? 0 : 1)
            .ThenBy(entry => entry.Index)
            .ToArray();
        var results = new UnifiedRecycleBinRestoreResultDto[request.Items.Count];
        var folderRestoredNoteIds = new HashSet<Guid>();
        foreach (var (item, index) in executionOrder)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                results[index] = await RestoreOneAsync(item, folderRestoredNoteIds, ct);
            }
            catch (NativeNoteMcpOperationException error)
            {
                var status = error.Receipt.Status.Equals("failed", StringComparison.OrdinalIgnoreCase)
                    ? "failed"
                    : "unknown";
                logger.LogWarning(
                    "Recycle-bin note restore ended in {OperationStatus} with code {ErrorCode}: {FailureReason}",
                    status, error.ErrorCode, SafeFailureReason(error.Message, error.ErrorCode));
                results[index] = new UnifiedRecycleBinRestoreResultDto(
                    item.Domain, item.Type, item.Id, status, error.Message);
            }
            catch (DomainException error)
            {
                var status = error.ErrorCode switch
                {
                    // 5340 is raised by the local Files restore path when the
                    // PIM-owned remote item is gone. Cloud-provider items
                    // return source_pending before entering this path.
                    5340 => "failed",
                    5341 or 5342 => "not_verified",
                    2020 => "conflict",
                    _ => "failed",
                };
                logger.LogWarning(
                    "Recycle-bin restore failed for {Domain}/{ItemType} with code {ErrorCode}: {FailureReason}",
                    item.Domain, item.Type, error.ErrorCode,
                    SafeFailureReason(error.Message, error.ErrorCode));
                results[index] = new UnifiedRecycleBinRestoreResultDto(
                    item.Domain, item.Type, item.Id,
                    status, error.Message);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogError(
                    "Recycle-bin restore failed for {Domain}/{ItemType} ({FailureType}): {FailureReason}",
                    item.Domain, item.Type, error.GetType().Name,
                    SafeFailureReason(error.Message, 500));
                results[index] = new UnifiedRecycleBinRestoreResultDto(
                    item.Domain, item.Type, item.Id, "failed", "恢复失败，请稍后重试");
            }
        }

        return new UnifiedRecycleBinRestoreResponse(results);
    }

    private static bool IsFolderRestore(UnifiedRecycleBinRestoreItem item) =>
        item.Domain.Equals("notes", StringComparison.OrdinalIgnoreCase) &&
        item.Type.Equals("folder", StringComparison.OrdinalIgnoreCase);

    private async Task<UnifiedRecycleBinRestoreResultDto> RestoreOneAsync(
        UnifiedRecycleBinRestoreItem item, HashSet<Guid> folderRestoredNoteIds,
        CancellationToken ct)
    {
        var domain = item.Domain.Trim().ToLowerInvariant();
        var type = item.Type.Trim().ToLowerInvariant();
        switch (domain)
        {
            case "notes" when type == "tag":
                var restoredTag = await materials.RestoreTagAsync(UserId, item.Id,
                    item.ExpectedDeletedAt, ct, item.ConfirmTagReuse,
                    item.ExpectedExistingTagId);
                return new(domain, type, item.Id, "succeeded",
                    $"标签已恢复，补回{restoredTag.AssociatedNoteCount}篇笔记的关系");

            case "notes" when type == "folder":
                var restoredFolder = await noteRecycle.RestoreFolderAsync(UserId,
                    item.Id, item.ExpectedDeletedAt!.Value, item.ConfirmRootFallback, ct,
                    item.ExpectedRestoredName);
                folderRestoredNoteIds.UnionWith(
                    await noteRecycle.GetFolderNoteIdsAsync(UserId, item.Id, ct));
                return new(domain, type, item.Id, "succeeded",
                    $"文件夹“{restoredFolder.Name}”及其子目录已恢复");

            case "notes" when type == "note":
                if (item.RequestId is not { } requestId || requestId == Guid.Empty)
                    throw new DomainException(40001, "恢复笔记需要稳定的 requestId");
                if (item.ExpectedRevision is not { } revision || revision == Guid.Empty)
                    throw new DomainException(40001, "恢复笔记需要回收站列表中的版本令牌，请刷新后重试");
                // Folder restore already restored these notes and advanced their lifecycle
                // revision. Return the per-item success directly instead of replaying the
                // native-note operation with the stale recycle-bin revision token.
                if (folderRestoredNoteIds.Contains(item.Id))
                    return new(domain, type, item.Id, "succeeded",
                        "笔记已随文件夹恢复到笔记库", true);

                var note = await nativeNotes.RestoreAsync(item.Id,
                    new NativeNoteMcpRecycleRequest(requestId, revision), ct);
                return new(domain, type, item.Id, "succeeded", note.Receipt.Message,
                    note.Receipt.Replayed);

            case "files" when type is "file" or "folder":
                var fileState = await fileOperations.GetRecycleBinRestoreStateAsync(item.Id, ct);
                var isPimLocal = string.Equals(
                    fileState.Provider, LocalFileProvider.Key, StringComparison.OrdinalIgnoreCase);
                var restoreScope = isPimLocal
                    ? "pim-local-storage"
                    : "pim-soft-delete-only";
                if (!fileState.IsDeleted)
                {
                    if (isPimLocal)
                    {
                        return new(domain, type, item.Id, "succeeded",
                            "该项已在 PIM 内置存储恢复，可能由其他操作一并恢复", false, restoreScope);
                    }

                    return new(domain, type, item.Id, "source_pending",
                        "该项已不在 PIM 侧回收站；OneDrive/Google Drive 来源状态仍需在来源网盘确认",
                        false, restoreScope);
                }

                if (!isPimLocal)
                {
                    return new(domain, type, item.Id, "source_pending",
                        "该项只代表 PIM 侧软删除；OneDrive/Google Drive 来源状态与恢复结果需在来源网盘确认",
                        false, restoreScope);
                }

                try
                {
                    await files.RestoreAsync(item.Id, ct);
                }
                catch (DomainException error) when (error.ErrorCode == 5339)
                {
                    var currentState = await fileOperations.GetRecycleBinRestoreStateAsync(item.Id, ct);
                    if (currentState.IsDeleted) throw;
                }
                return new(domain, type, item.Id, "succeeded", "已从 PIM 内置存储恢复", false, restoreScope);

            case "tasks" when type is "task" or "task-book":
            case "calendar" when type is "event" or "calendar":
                var restored = await calendar.RestoreAsync(type, item.Id,
                    new CalendarRestoreRequest(item.RestoreAsCopy), ct, item.RequestId);
                return new(domain, type, item.Id, "succeeded", restored.Message);

            default:
                throw new DomainException(40001, "回收项领域或类型无效");
        }
    }

    private async Task<IReadOnlyList<UnifiedRecycleBinItemDto>> ListNotesAsync(
        CancellationToken ct)
    {
        await noteRecycle.ResumePendingFolderDeletesAsync(UserId, ct);
        var items = new List<UnifiedRecycleBinItemDto>();
        var offset = 0;
        int total;
        do
        {
            var page = await nativeNotes.ListAsync("Recycled", offset, NotePageSize, ct);
            total = page.Total;
            items.AddRange(page.Items.Select(note => new UnifiedRecycleBinItemDto(
                "notes", "note", note.NoteId, note.Title,
                note.RecycledAt, null, "native", 1, note.Revision,
                ExpectedDeletedAt: note.RecycledAt)));
            offset += page.Items.Count;
        } while (offset < total);

        items.AddRange((await materials.ListDeletedTagsAsync(UserId, ct))
            .Select(tag => new UnifiedRecycleBinItemDto(
                "notes", "tag", tag.TagId, tag.Name, tag.DeletedAt, null,
                "native", tag.AssociatedNoteCount, null,
                ExpectedDeletedAt: tag.DeletedAt)));
        items.AddRange((await materials.ListDeletedFoldersAsync(UserId, ct))
            .Select(folder => new UnifiedRecycleBinItemDto(
                "notes", "folder", folder.FolderId, folder.Name, folder.DeletedAt,
                null, "native", folder.FolderCount + folder.NoteCount, null,
                ExpectedDeletedAt: folder.DeletedAt)));

        return items;
    }

    private async Task<IReadOnlyList<UnifiedRecycleBinItemDto>> ListFilesAsync(
        CancellationToken ct)
    {
        var items = await fileOperations.ListRecycleBinItemsAsync(ct);
        return items.Select(item => new UnifiedRecycleBinItemDto(
            "files", item.Type, item.Id, item.Title, item.RecycledAt, item.Path,
            item.Provider, item.AffectedCount, null, item.AccountName, item.RestoreScope,
            item.ProviderId, item.ExpectedDeletedAt)).ToArray();
    }

    private async Task<IReadOnlyList<UnifiedRecycleBinItemDto>> ListCalendarAsync(
        string? domain, CancellationToken ct)
    {
        var calendarItems = await calendar.ListSnapshotAsync("all", null, null, null, ct);

        // A sync can remove several books in one operation. Only a book absorbs
        // its own members; independently listed series and batch items count once.
        var bookCounts = calendarItems
            .Where(item => (item.Type is "calendar" or "task-book")
                && item.DeletedByOperationId.HasValue)
            .ToDictionary(item => (item.Type, item.Id, item.DeletedByOperationId), _ => 1);
        var visible = new List<CalendarRecycleBinItem>(calendarItems.Count);
        foreach (var item in calendarItems)
        {
            if (item.BookId is { } bookId)
            {
                var parent = (item.Type == "task" ? "task-book" : "calendar", bookId, item.DeletedByOperationId);
                if (bookCounts.TryGetValue(parent, out var count))
                {
                    bookCounts[parent] = count + 1;
                    continue;
                }
            }
            visible.Add(item);
        }
        return visible
            .Select(item =>
            {
                var itemDomain = item.Type switch
                {
                    "task" or "task-book" => "tasks",
                    _ => "calendar",
                };
                if (domain is not null && domain != itemDomain) return null;
                var affectedCount = bookCounts.GetValueOrDefault((item.Type, item.Id, item.DeletedByOperationId), 1);
                return new UnifiedRecycleBinItemDto(
                    itemDomain, item.Type, item.Id, item.Title, item.DeletedAt,
                    item.BookName, item.Source, affectedCount, null,
                    ExpectedDeletedAt: item.DeletedAt);
            })
            .Where(item => item is not null)
            .Select(item => item!)
            .ToArray();
    }

    private static string? NormalizeDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Equals("all", StringComparison.OrdinalIgnoreCase))
            return null;
        var normalized = domain.Trim().ToLowerInvariant();
        if (normalized is "notes" or "files" or "tasks" or "calendar") return normalized;
        throw new DomainException(40001, "domain 只支持 notes、files、tasks、calendar 或 all");
    }

    private static string SafeFailureReason(string? message, int errorCode)
    {
        var sanitized = string.IsNullOrWhiteSpace(message)
            ? "未提供具体原因"
            : NoteErrorSanitizer.SanitizeOperationMessage(message, errorCode);
        var compact = string.Join(' ', sanitized.Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= 256 ? compact : compact[..256];
    }
}

public sealed record UnifiedRecycleBinPageDto(
    int Page,
    int PageSize,
    int TotalCount,
    IReadOnlyList<UnifiedRecycleBinItemDto> Items);

public sealed record UnifiedRecycleBinItemDto(
    string Domain,
    string Type,
    Guid Id,
    string Title,
    DateTimeOffset? RecycledAt,
    string? Location,
    string Source,
    int AffectedCount,
    Guid? Revision,
    string? SourceAccount = null,
    string? RestoreScope = null,
    Guid? ProviderId = null,
    DateTimeOffset? ExpectedDeletedAt = null);

public sealed record UnifiedRecycleBinRestoreRequest(
    IReadOnlyList<UnifiedRecycleBinRestoreItem> Items);

public sealed record UnifiedRecycleBinRestoreItem(
    string Domain,
    string Type,
    Guid Id,
    Guid? ExpectedRevision = null,
    Guid? RequestId = null,
    bool RestoreAsCopy = false,
    DateTimeOffset? ExpectedDeletedAt = null,
    bool ConfirmRootFallback = false,
    bool ConfirmTagReuse = false,
    string? ExpectedRestoredName = null,
    Guid? ExpectedExistingTagId = null);

public sealed record UnifiedRecycleBinRestoreResponse(
    IReadOnlyList<UnifiedRecycleBinRestoreResultDto> Results);

public sealed record UnifiedRecycleBinRestoreResultDto(
    string Domain,
    string Type,
    Guid Id,
    string Status,
    string Message,
    bool Replayed = false,
    string? RestoreScope = null);

internal static class UnifiedRecycleBinPaging
{
    internal static UnifiedRecycleBinPageDto CreatePage(
        IEnumerable<UnifiedRecycleBinItemDto> items, int page, int pageSize)
    {
        var ordered = items
            .OrderByDescending(item => item.RecycledAt ?? DateTimeOffset.MinValue)
            .ThenBy(item => item.Domain, StringComparer.Ordinal)
            .ThenBy(item => item.Id)
            .ThenBy(item => item.Type, StringComparer.Ordinal)
            .ToArray();
        var offset = (long)(page - 1) * pageSize;
        var pageItems = offset >= ordered.LongLength
            ? Array.Empty<UnifiedRecycleBinItemDto>()
            : ordered.Skip((int)offset).Take(pageSize).ToArray();
        return new UnifiedRecycleBinPageDto(
            page,
            pageSize,
            ordered.Length,
            pageItems);
    }
}
