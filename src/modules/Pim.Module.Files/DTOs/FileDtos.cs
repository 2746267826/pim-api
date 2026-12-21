using Pim.Core.Common;
using Pim.Infrastructure.Storage;

namespace Pim.Module.Files.DTOs;

/// <summary>
/// 一个网盘**账号**的对外视图（工单 05 / F2）。
///
/// F3 的一次破坏性契约变更：Nextcloud 时代的 <c>baseUrl</c> / <c>internalBaseUrl</c> /
/// <c>username</c> 三个字段随「删列」一并从响应里去掉 —— 留着就是死字段的残留引用。
/// 下游（pim-web）需同批适配，合并顺序 api → web。
/// </summary>
public sealed record FileProviderDto(
    Guid Id,
    string Provider,
    string Status,
    DateTimeOffset? LastSyncAt,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? ClientId = null,
    string? DriveId = null,
    string? AccountId = null,
    string? AccountName = null,
    string SyncStatus = "idle",
    long SyncedItemCount = 0,
    DateTimeOffset? DeltaResetAt = null,
    DateTimeOffset? TokenExpiresAt = null,
    /// <summary>
    /// #353：当前已索引的条目总量（未删除）。与 <see cref="SyncedItemCount"/>
    /// （最近一次运行的应用数）语义不同，用于横幅的组合口径展示。
    /// </summary>
    long TotalIndexedCount = 0,
    /// <summary>是否是附件/闪念图片的默认落点账号（F2 补充设计）。</summary>
    bool IsDefault = false);

/// <summary>
/// 内置存储的受限容量快照。
///
/// The measurement deliberately exposes only the existing ManagedBinaryStore
/// snapshot. It is not a complete account or physical-volume usage report.
/// </summary>
public sealed record ManagedStorageCapacityDto(
    Guid ProviderId,
    string MeasurementScope,
    long UsedBytes,
    long QuotaBytes,
    long QuotaRemainingBytes,
    int ObjectCount,
    int ObjectQuota,
    int ObjectQuotaRemaining,
    DateTimeOffset RefreshedAt,
    IReadOnlyList<string> ExcludedScopes)
{
    public static ManagedStorageCapacityDto From(Guid providerId, ManagedBinaryUsage usage)
        => new(
            providerId,
            ManagedBinaryUsage.ManagedBlobObjectsScope,
            usage.UsedBytes,
            usage.QuotaBytes,
            usage.QuotaRemainingBytes,
            usage.ObjectCount,
            usage.ObjectQuota,
            usage.ObjectQuotaRemaining,
            usage.RefreshedAt,
            [
                "legacy-note-parts",
                "unreceived-reservations",
                "directory-and-database-metadata",
                "server-share-copies",
                "physical-volume-availability",
            ]);
}

public sealed record FileItemDto(
    Guid Id,
    Guid ProviderId,
    string ExternalFileId,
    string? ParentExternalFileId,
    string Path,
    string Name,
    string ItemType,
    string? MimeType,
    long? Size,
    string? Etag,
    string? ContentHash,
    Guid? CurrentVersionId,
    string? Permissions,
    bool IsDeleted,
    DateTimeOffset? DeletedAt,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    DateTimeOffset SyncedAt,
    string IndexStatus,
    FileAiResultDto? Ai);

public sealed record FileVersionDto(
    Guid Id,
    Guid FileItemId,
    string ExternalVersionId,
    string? Etag,
    long? Size,
    DateTimeOffset ModifiedAt,
    string Source,
    bool IsCurrent,
    DateTimeOffset SyncedAt);

public sealed record FileAiResultDto(
    Guid Id,
    Guid FileItemId,
    Guid VersionId,
    string Summary,
    IReadOnlyList<string> Tags,
    string? Language,
    string? Sensitivity,
    DateTimeOffset GeneratedAt,
    string? Model,
    Guid? AiRequestLogId,
    IReadOnlyList<Guid> EvidenceChunkIds);

public sealed record FileSuggestionDto(
    Guid Id,
    Guid FileItemId,
    string SuggestionType,
    string Title,
    string Reason,
    decimal Confidence,
    string PayloadJson,
    string Status,
    Guid? AiRequestLogId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// 目录列表查询（REQ-2/3/8/9）。
/// <paramref name="Q"/> 为当前文件夹内的名称过滤；<paramref name="Sort"/> 取
/// <c>name</c>/<c>modified</c>/<c>size</c>，<paramref name="Order"/> 取 <c>asc</c>/<c>desc</c>，
/// <paramref name="Type"/> 取 <c>folder</c>/<c>file</c>（省略表示全部）。
/// 取值非法时回落到默认（名称升序、全部类型），不抛错——前端本地缓存可能带着旧值。
/// </summary>
public sealed record FileListQuery(
    string? Path,
    string? Q = null,
    string? Sort = null,
    string? Order = null,
    string? Type = null,
    Guid? ExpectedFolderId = null);
public sealed record FileSearchQuery(string? Q, string? Mode);
/// <summary>
/// 元数据搜索结果（REQ-8 / P7）。
/// <paramref name="TotalCount"/>/<paramref name="TotalPages"/> 是**新增的可选字段**：
/// 老调用方（含 MCP <c>search_files</c>）只会多拿到信息，不会少拿到字段。
/// </summary>
public sealed record FileSearchResultDto(
    IReadOnlyList<FileItemDto> Items,
    IReadOnlyList<FileChunkSearchHitDto> Chunks,
    int TotalCount = 0,
    int TotalPages = 0);
public sealed record FileChunkSearchHitDto(Guid ChunkId, Guid FileItemId, Guid VersionId, string Text, decimal Score);
public sealed record MoveFileRequest(string DestinationPath);
/// <summary>REQ-15：在当前目录新建文件夹。F2：必须指明落在哪个账号。</summary>
public sealed record CreateFolderRequest(string Path, Guid ProviderId);
public sealed record CreateShareRequest(string PermissionType, int? ExpiresInDays);

/// <summary>REQ-14：创建上传会话（只创建会话，不搬字节）。F2：必须指明落在哪个账号。</summary>
public sealed record CreateUploadSessionRequest(string Path, string FileName, Guid ProviderId);

/// <summary>REQ-14：上传会话信息。uploadUrl 已预授权，分片 PUT 不得带 Authorization。</summary>
public sealed record UploadSessionDto(
    string UploadUrl,
    DateTimeOffset? ExpirationDateTime,
    string Path,
    string FileName);

/// <summary>REQ-14：上传完成登记（内容已在网盘侧）。F2：必须指明落在哪个账号。</summary>
public sealed record CompleteUploadRequest(
    string Path,
    string FileName,
    Guid ProviderId,
    string? UploadedItemId = null);

/// <summary>REQ-25：手动同步已入队的即时反馈（不再等待同步跑完）。</summary>
public sealed record ProviderSyncStartedDto(bool Started, string Message);

/// <summary>REQ-25：同步状态（顶部横幅的数据源）。</summary>
/// <param name="SyncStatus">同步状态：syncing / idle / error。</param>
/// <param name="LastError">最近一次失败原因（成功时为 null）。</param>
/// <param name="LastSyncAt">上次同步完成时间。</param>
/// <param name="SyncedItemCount">
/// **最近一次同步运行**中应用（新增/更新）的项目数；每次运行覆盖写入，
/// 无增量变更的日常同步即为 0。#353：界面不得把它当作累计总量展示。
/// </param>
/// <param name="TotalIndexedCount">
/// #353：当前已索引的条目总量（未删除）。用于与「本次变更数」区分展示 ——
/// 组合口径「上次同步时间 + 本次变更数 + 已索引总量」，避免「已同步 0 项」被误读为同步失败。
/// </param>
public sealed record ProviderSyncStatusDto(
    string SyncStatus,
    string? LastError,
    DateTimeOffset? LastSyncAt,
    long SyncedItemCount,
    long TotalIndexedCount = 0);
public sealed record RenameFileRequest(string Name);
public sealed record FileOpenLinkDto(string Url, string Mode);
public sealed record FileIndexJobDto(Guid Id, Guid FileItemId, Guid? VersionId, string Status, string Stage, int AttemptCount, string? LastError);
public sealed record FileSuggestionStatusRequest(string Status);
public sealed record FileItemDtoPagedResult(
    IReadOnlyList<FileItemDto> Items, int Page, int PageSize, int TotalCount, int TotalPages, Guid? FolderId)
    : PagedResult<FileItemDto>(Items, Page, PageSize, TotalCount, TotalPages);
public sealed record FileListResponse(FileItemDtoPagedResult Result);
