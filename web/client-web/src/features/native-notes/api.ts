import {
  apiDelete,
  apiGet,
  apiPatch,
  apiPost,
  apiPut,
  apiPutBinary,
  fetchBlob,
  fetchBoundedDownload,
  MAX_BOUNDED_DOWNLOAD_BYTES,
  type BrowserRequestSession,
} from '@/api/client'
import type { components, paths } from '@/api/generated/native-notes'
import type { NoteMaterialUpload, NoteMaterialVersion } from './material-model'

export type NativeNoteSummary = components['schemas']['NativeNoteSummaryDto']
export type NativeNoteEditHistory = components['schemas']['NoteAsrTranscriptHistoryDto']
export type NativeNoteEditHistoryOperation = components['schemas']['NoteAsrTranscriptHistoryOperationRequest']
// 契约已导出可空 nextCursor：新服务端显式返回 null 结束本轮，
// 旧服务端完全没有该字段，客户端据此区分「末页」与「尚未部署游标」。
export type NativeNotePage = components['schemas']['NativeNotePageDto']
export type NativeNoteDirectoryPage = components['schemas']['NativeNoteDirectoryPageDto']
export type NativeNoteDirectoryItem = components['schemas']['NativeNoteDirectoryItemDto']
export type NativeNoteOrganization = components['schemas']['NativeNoteOrganizationDto']
export type NativeNoteMarkersRequest = components['schemas']['SetNativeNoteMarkersRequest']
export type NativeNoteRecordingLeaseRequest = components['schemas']['SetNativeNoteRecordingLeaseRequest']
export type NativeNoteRecordingLease = components['schemas']['NativeNoteRecordingLeaseDto']
export type NativeNoteRecordingMarker = components['schemas']['NativeNoteRecordingMarkerDto']
export type NativeNoteRecordingMarkers = components['schemas']['NativeNoteRecordingMarkersDto']
export type NativeNoteRecordingMarkerRequest = components['schemas']['CreateNativeNoteRecordingMarkerRequest']
export type NativeNoteRecordingMarkerUpdate = components['schemas']['UpdateNativeNoteRecordingMarkerRequest']
export type NativeNoteBulkItem = components['schemas']['NativeNoteBulkItem']
export type NativeNoteBulkScopeRequest = components['schemas']['NativeNoteBulkScopeRequest']
export type NativeNoteBulkScope = components['schemas']['NativeNoteBulkScopeDto']
export type NativeNoteBulkPreviewRequest = components['schemas']['NativeNoteBulkPreviewRequest']
export type NativeNoteBulkPreview = components['schemas']['NativeNoteBulkPreviewDto']
export type NativeNoteBulkExecuteRequest = components['schemas']['NativeNoteBulkExecuteRequest']
export type NativeNoteBulkReceipt = components['schemas']['NativeNoteBulkReceiptDto']
export type NativeNoteMemberResolutionRequest = {
  memberId: string
  useCandidate: boolean
}
export type NativeNoteFolder = components['schemas']['NativeNoteFolderDto']
export type NativeNoteFolderAssignment = components['schemas']['NativeNoteFolderAssignmentDto']
export type NativeNoteTag = {
  tagId: string
  name: string
  noteCount: number
  createdAt: string
  updatedAt: string
  recycledNoteCount: number
}
export type NativeNoteTagRenamePreview = {
  sourceTagId: string
  sourceName: string
  targetTagId: string | null
  targetName: string | null
  sourceNoteCount: number
  sourceRecycledNoteCount: number
  targetNoteCount: number
  targetRecycledNoteCount: number
  requiresMergeConfirmation: boolean
  previewToken: string
}
export type NativeNoteTagSummary = { tagId: string; name: string }
export type NativeNoteTagAssignment = { noteId: string; tags: NativeNoteTagSummary[] }
export type NativeNoteDirectoryItemWithTags = NativeNoteDirectoryItem & {
  tags?: NativeNoteTagSummary[] | null
}
export type NativeNoteTagBrowsePage = Omit<NativeNoteDirectoryPage, 'items'> & {
  tag: NativeNoteTag
  items: NativeNoteDirectoryItemWithTags[]
}
export type NativeNoteFolderDeletePreview = {
  folderId: string
  name: string
  path: Array<{ folderId: string; name: string }>
  folderCount: number
  noteCount: number
  previewToken: string
}
export type NativeNoteFolderRestorePreview = {
  folderId: string
  name: string
  targetParentFolderId: string | null
  targetPath: Array<{ folderId: string; name: string }>
  folderCount: number
  noteCount: number
  parentMissing: boolean
  nameWillChange: boolean
  proposedName: string | null
}
export type NativeNoteFolderRecycle = {
  folderId: string
  name: string
  deletedAt: string
  folderCount: number
  noteCount: number
  changed: boolean
  pending?: boolean
}
export type NativeNoteVersion = components['schemas']['NoteMaterialVersionDto']
export type NativeNoteUpload = components['schemas']['NoteMaterialUploadDto']
export type NativeNoteMembers = components['schemas']['NativeNoteMembersDto']
export type BeginNoteMemberSync = components['schemas']['BeginNoteMemberSyncRequest']
export type NativeNoteUploadSource = components['schemas']['NoteAsrSourceDto']
export type NativeNoteUploadSourcePage = components['schemas']['NoteAsrSourcesSnapshotDto']
export type NoteProcessingStatus = components['schemas']['NoteProcessingStatusDto']
export type NoteAsrTask = components['schemas']['NoteAsrTaskDto']
export type NoteAsrSegments = components['schemas']['NoteAsrSegmentsDto']
export type NoteLibrarySource = NativeNoteDirectoryItem
export type NoteLibrarySources = NativeNoteDirectoryPage
export type NoteMaterialLimits = components['schemas']['NoteMaterialUploadLimitsDto']
type BundlePath = paths['/api/v1/native-notes/versions/{versionId}/bundle']['get']['parameters']['path']
type BundleContentType = keyof paths['/api/v1/native-notes/versions/{versionId}/bundle']['get']['responses'][200]['content']

export interface NativeNotesRequestContext {
  /** Aborted when the workspace closes or its owner/server identity changes. */
  signal?: AbortSignal
  /** Read at request time so a bound client always sees the current workspace session. */
  getSignal?: () => AbortSignal | undefined
  /** Called at each request boundary, including a 401 refresh replay. */
  assertActive: () => void
  /**
   * The browser identity confirmed by /auth/me. While a replacement identity is
   * pending this is null, so the old workspace cannot fall back to new
   * credentials or a new API base.
   */
  getBrowserSession?: () => BrowserRequestSession | null | undefined
  /** Browser requests must carry a confirmed session when the caller enables this fence. */
  requireBrowserSession?: boolean
}

function createNativeNotesApi(context: NativeNotesRequestContext) {
  function requestSessionEnded(): Error {
    const error = new Error('请求所属会话已结束')
    error.name = 'AbortError'
    return error
  }

  function confirmedBrowserSession(): BrowserRequestSession | undefined {
    const session = context.getBrowserSession?.() ?? undefined
    if (context.requireBrowserSession && (!session || !session.isCurrent())) {
      throw requestSessionEnded()
    }
    return session
  }

  function assertRequestActive(): void {
    context.assertActive()
    confirmedBrowserSession()
  }

  function scoped<T>(
    querySignal: AbortSignal | undefined,
    action: (options: {
      signal?: AbortSignal
      assertActive: () => void
      browserSession?: BrowserRequestSession
    }) => Promise<T>,
  ): Promise<T> {
    assertRequestActive()
    const browserSession = confirmedBrowserSession()
    const merged = mergeAbortSignals(context.getSignal?.() ?? context.signal, querySignal)
    return action({ signal: merged.signal, assertActive: context.assertActive, browserSession })
      .then((value) => {
        // A late success must not be written under the old owner/server key.
        assertRequestActive()
        return value
      })
      .finally(merged.dispose)
  }

  return {
    limits: (signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NoteMaterialLimits>('/api/v1/native-notes/upload-limits', options)),

    notes: (
      offset: number,
      limit = 50,
      order: 'recent_edited' | 'recent_created' = 'recent_edited',
      cursor: string | null = null,
      signal?: AbortSignal,
    ) => {
      const params = new URLSearchParams({
        offset: String(offset),
        limit: String(limit),
        sort: order,
      })
      if (cursor) params.set('cursor', cursor)
      return scoped(signal, (options) =>
        apiGet<NativeNotePage>(`/api/v1/native-notes?${params.toString()}`, options))
    },

    directory: (
      folderId: string | null,
      includeDescendants: boolean,
      offset: number,
      limit = 50,
      order: 'recent_edited' | 'recent_created' = 'recent_edited',
      cursor: string | null = null,
      signal?: AbortSignal,
    ) => scoped(signal, (options) => {
      const query = new URLSearchParams({
        includeDescendants: String(includeDescendants),
        offset: String(offset),
        limit: String(limit),
        sort: order,
      })
      if (folderId) query.set('folderId', folderId)
      if (cursor) query.set('cursor', cursor)
      return apiGet<NativeNoteDirectoryPage>(
        `/api/v1/native-notes/directory?${query.toString()}`,
        options,
      )
    }),

    favorites: (
      offset: number,
      limit = 50,
      order: 'recent_edited' | 'recent_created' = 'recent_edited',
      cursor: string | null = null,
      signal?: AbortSignal,
    ) => scoped(signal, (options) => {
      const query = new URLSearchParams({
        offset: String(offset),
        limit: String(limit),
        sort: order,
      })
      if (cursor) query.set('cursor', cursor)
      return apiGet<NativeNoteDirectoryPage>(
        `/api/v1/native-notes/favorites?${query.toString()}`,
        options,
      )
    }),

    organization: (noteId: string, signal?: AbortSignal) =>
      scoped(signal, (options) => apiGet<NativeNoteOrganization>(
        `/api/v1/native-notes/${encodeURIComponent(noteId)}/organization`, options,
      )),

    setMarkers: (
      noteId: string,
      body: NativeNoteMarkersRequest,
      signal?: AbortSignal,
    ) => scoped(signal, (options) => apiPut<NativeNoteOrganization>(
      `/api/v1/native-notes/${encodeURIComponent(noteId)}/markers`, body, options,
    )),

    recordingLease: (
      noteId: string,
      body: NativeNoteRecordingLeaseRequest,
      signal?: AbortSignal,
    ) => scoped(signal, (options) => apiPut<NativeNoteRecordingLease>(
      `/api/v1/native-notes/${encodeURIComponent(noteId)}/recording-lease`, body, options,
    )),

    recordingMarkers: (noteId: string, recordingId: string, signal?: AbortSignal) =>
      scoped(signal, (options) => apiGet<NativeNoteRecordingMarkers>(
        `/api/v1/native-notes/${encodeURIComponent(noteId)}/recordings/${encodeURIComponent(recordingId)}/markers`,
        options,
      )),

    createRecordingMarker: (
      noteId: string,
      recordingId: string,
      body: NativeNoteRecordingMarkerRequest,
      signal?: AbortSignal,
    ) => scoped(signal, (options) => apiPost<NativeNoteRecordingMarker>(
      `/api/v1/native-notes/${encodeURIComponent(noteId)}/recordings/${encodeURIComponent(recordingId)}/markers`,
      body,
      options,
    )),

    updateRecordingMarker: (
      noteId: string,
      recordingId: string,
      markerId: string,
      body: NativeNoteRecordingMarkerUpdate,
      signal?: AbortSignal,
    ) => scoped(signal, (options) => apiPut<NativeNoteRecordingMarker>(
      `/api/v1/native-notes/${encodeURIComponent(noteId)}/recordings/${encodeURIComponent(recordingId)}/markers/${encodeURIComponent(markerId)}`,
      body,
      options,
    )),

    deleteRecordingMarker: (noteId: string, recordingId: string, markerId: string, signal?: AbortSignal) =>
      scoped(signal, (options) => apiDelete<string>(
        `/api/v1/native-notes/${encodeURIComponent(noteId)}/recordings/${encodeURIComponent(recordingId)}/markers/${encodeURIComponent(markerId)}`,
        options,
      )),

    bulkScope: (body: NativeNoteBulkScopeRequest, signal?: AbortSignal) =>
      scoped(signal, (options) => apiPost<NativeNoteBulkScope>(
        '/api/v1/native-notes/bulk/scope', body, options,
      )),

    bulkPreview: (body: NativeNoteBulkPreviewRequest, signal?: AbortSignal) =>
      scoped(signal, (options) => apiPost<NativeNoteBulkPreview>(
        '/api/v1/native-notes/bulk/preview', body, options,
      )),

    bulkExecute: (body: NativeNoteBulkExecuteRequest, signal?: AbortSignal) =>
      scoped(signal, (options) => apiPost<NativeNoteBulkReceipt>(
        '/api/v1/native-notes/bulk/execute', body, options,
      )),

    bulkReceipt: (operationId: string, attemptId: string, signal?: AbortSignal) =>
      scoped(signal, (options) => apiGet<NativeNoteBulkReceipt>(
        `/api/v1/native-notes/bulk/${encodeURIComponent(operationId)}/${encodeURIComponent(attemptId)}`,
        options,
      )),

    closeBulkAttempt: (operationId: string, attemptId: string, signal?: AbortSignal) =>
      scoped(signal, (options) => apiPost<NativeNoteBulkReceipt>(
        `/api/v1/native-notes/bulk/${encodeURIComponent(operationId)}/${encodeURIComponent(attemptId)}/close`,
        {},
        options,
      )),

    folders: (signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NativeNoteFolder[]>('/api/v1/native-notes/folders', options)),

    createFolder: (
      body: components['schemas']['CreateNativeNoteFolderRequest'],
      signal?: AbortSignal,
    ) =>
      scoped(signal, (options) =>
        apiPost<NativeNoteFolder>('/api/v1/native-notes/folders', body, options)),

    renameFolder: (
      folderId: string,
      body: components['schemas']['RenameNativeNoteFolderRequest'],
      signal?: AbortSignal,
    ) =>
      scoped(signal, (options) =>
        apiPatch<NativeNoteFolder>(
          `/api/v1/native-notes/folders/${encodeURIComponent(folderId)}`,
          body,
          options,
        )),

    moveFolder: (
      folderId: string,
      parentFolderId: string | null,
      signal?: AbortSignal,
    ) =>
      scoped(signal, (options) =>
        apiPost<NativeNoteFolder>(
          `/api/v1/native-notes/folders/${encodeURIComponent(folderId)}/move`,
          { parentFolderId },
          options,
        )),

    moveNote: (noteId: string, folderId: string | null, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiPut<NativeNoteFolderAssignment>(
          `/api/v1/native-notes/${encodeURIComponent(noteId)}/folder`,
          { folderId },
          options,
        )),

    tags: (signal?: AbortSignal) =>
      scoped(signal, (options) => apiGet<NativeNoteTag[]>("/api/v1/native-notes/tags", options)),

    noteTags: (noteId: string, signal?: AbortSignal) =>
      scoped(signal, (options) => apiGet<NativeNoteTagAssignment>(
        "/api/v1/native-notes/" + encodeURIComponent(noteId) + "/tags", options,
      )),

    setNoteTags: (noteId: string, names: string[], signal?: AbortSignal) =>
      scoped(signal, (options) => apiPut<NativeNoteTagAssignment>(
        "/api/v1/native-notes/" + encodeURIComponent(noteId) + "/tags", { names }, options,
      )),

    tagRenamePreview: (tagId: string, name: string, signal?: AbortSignal) => {
      const query = new URLSearchParams({ name })
      return scoped(signal, (options) => apiGet<NativeNoteTagRenamePreview>(
        "/api/v1/native-notes/tags/" + encodeURIComponent(tagId) +
          "/rename-preview?" + query.toString(), options,
      ))
    },

    renameTag: (
      tagId: string,
      name: string,
      mergeExisting = false,
      expectedTargetTagId?: string,
      expectedPreviewToken?: string,
      signal?: AbortSignal,
    ) =>
      scoped(signal, (options) => apiPatch<NativeNoteTag>(
        "/api/v1/native-notes/tags/" + encodeURIComponent(tagId),
        { name, mergeExisting, expectedTargetTagId, expectedPreviewToken }, options,
      )),

    deleteTag: (tagId: string, signal?: AbortSignal) =>
      scoped(signal, (options) => apiDelete<{
        tagId: string
        name: string
        deletedAt: string
        associatedNoteCount: number
        changed: boolean
      }>("/api/v1/native-notes/tags/" + encodeURIComponent(tagId), options)),

    taggedNotes: (
      tagId: string,
      offset: number,
      limit = 50,
      order: "recent_edited" | "recent_created" = "recent_edited",
      cursor: string | null = null,
      signal?: AbortSignal,
    ) => scoped(signal, (options) => {
      const query = new URLSearchParams({ offset: String(offset), limit: String(limit), sort: order })
      if (cursor) query.set("cursor", cursor)
      const path = "/api/v1/native-notes/tags/" + encodeURIComponent(tagId) +
        "/directory?" + query.toString()
      return apiGet<Omit<NativeNoteTagBrowsePage, 'folder' | 'path' | 'folders'>>(path, options)
        .then((page) => ({ ...page, path: [], folders: [] }))
    }),

    folderDeletePreview: (folderId: string, signal?: AbortSignal) =>
      scoped(signal, (options) => apiGet<NativeNoteFolderDeletePreview>(
        "/api/v1/native-notes/folders/" + encodeURIComponent(folderId) + "/delete-preview",
        options,
      )),

    deleteFolder: (folderId: string, previewToken: string, signal?: AbortSignal) =>
      scoped(signal, (options) => apiDelete<NativeNoteFolderRecycle>(
        "/api/v1/native-notes/folders/" + encodeURIComponent(folderId) +
          "?expectedPreviewToken=" + encodeURIComponent(previewToken), options,
      )),

    folderRestorePreview: (
      folderId: string,
      expectedDeletedAt: string,
      signal?: AbortSignal,
    ) => scoped(signal, (options) => {
      const query = new URLSearchParams({ expectedDeletedAt })
      return apiGet<NativeNoteFolderRestorePreview>(
        "/api/v1/native-notes/folders/" + encodeURIComponent(folderId) +
          "/restore-preview?" + query.toString(), options,
      )
    }),

    current: (noteId: string, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NativeNoteVersion>(
          `/api/v1/native-notes/${encodeURIComponent(noteId)}/current`,
          options,
        )),

    editHistory: (noteId: string, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NativeNoteEditHistory>(
          '/api/v1/native-notes/' + encodeURIComponent(noteId) + '/edit-history',
          options,
        )),

    undoEditHistory: (noteId: string, body: NativeNoteEditHistoryOperation) =>
      scoped(undefined, (options) =>
        apiPost<NativeNoteEditHistory>(
          '/api/v1/native-notes/' + encodeURIComponent(noteId) + '/edit-history/undo',
          body,
          options,
        )),

    redoEditHistory: (noteId: string, body: NativeNoteEditHistoryOperation) =>
      scoped(undefined, (options) =>
        apiPost<NativeNoteEditHistory>(
          '/api/v1/native-notes/' + encodeURIComponent(noteId) + '/edit-history/redo',
          body,
          options,
        )),

    processingStatus: (noteId: string, versionId: string, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NoteProcessingStatus>(
          `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`,
          options,
        )),

    asrTasks: (signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NoteAsrTask[]>('/api/v1/native-notes/asr-tasks', options)),

    asrTask: (taskId: string, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NoteAsrTask>(
          `/api/v1/native-notes/asr-tasks/${encodeURIComponent(taskId)}`,
          options,
        )),

    asrSegments: (taskId: string, offset: number, limit = 20, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NoteAsrSegments>(
          `/api/v1/native-notes/asr-tasks/${encodeURIComponent(taskId)}/segments?offset=${offset}&limit=${limit}`,
          options,
        )),

    version: (versionId: string, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NoteMaterialVersion>(
          `/api/v1/native-notes/versions/${encodeURIComponent(versionId)}`,
          options,
        )),

    members: (noteId: string, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NativeNoteMembers>(
          `/api/v1/native-notes/${encodeURIComponent(noteId)}/members`,
          options,
        )),

    beginMemberSync: (noteId: string, body: BeginNoteMemberSync, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiPost<NoteMaterialUpload>(
          `/api/v1/native-notes/${encodeURIComponent(noteId)}/member-sync`,
          body,
          options,
        )),

    beginRecordingSegment: (
      noteId: string,
      recordingId: string,
      segmentIndex: number,
      chunkIndex: number,
      body: BeginNoteMemberSync,
      signal?: AbortSignal,
    ) => scoped(signal, (options) =>
      apiPost<NoteMaterialUpload>(
        `/api/v1/native-notes/${encodeURIComponent(noteId)}/recordings/${encodeURIComponent(recordingId)}/segments/${segmentIndex}/chunks/${chunkIndex}/uploads`,
        body,
        options,
      )),

    uploadMemberPart: (
      versionId: string,
      fileIndex: number,
      partIndex: number,
      body: Blob,
      sha256: string,
      signal?: AbortSignal,
    ) => scoped(signal, (options) =>
      apiPutBinary<string>(
        `/api/v1/native-notes/member-sync/${encodeURIComponent(versionId)}/members/${fileIndex}/parts/${partIndex}?sha256=${encodeURIComponent(sha256)}`,
        body,
        'application/octet-stream',
        options,
      )),

    completeMemberSync: (versionId: string, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiPost<NoteMaterialUpload>(
          `/api/v1/native-notes/member-sync/${encodeURIComponent(versionId)}/complete`,
          {},
          options,
        )),

    versions: (noteId: string, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiGet<NativeNoteUpload[]>(
          `/api/v1/native-notes/${encodeURIComponent(noteId)}/versions`,
          options,
        )),

    uploadSources: (
      offset: number,
      limit = 50,
      includeUploading = true,
      signal?: AbortSignal,
    ) => scoped(signal, (options) => {
      const query = new URLSearchParams({
        offset: String(offset),
        limit: String(limit),
        includeUploading: String(includeUploading),
      })
      return apiGet<NativeNoteUploadSourcePage>(
        `/api/v1/native-notes/asr-tasks/sources?${query.toString()}`,
        options,
      )
    }),

    begin: (body: components['schemas']['BeginNoteMaterialUploadRequest'], signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiPost<NoteMaterialUpload>('/api/v1/native-notes/versions', body, options)),

    clone: (
      sourceVersionId: string,
      body: components['schemas']['CloneNoteMaterialVersionRequest'],
      signal?: AbortSignal,
    ) =>
      scoped(signal, (options) =>
        apiPost<NoteMaterialUpload>(
          `/api/v1/native-notes/versions/${encodeURIComponent(sourceVersionId)}/clone`,
          body,
          options,
        )),

    uploadPart: (
      versionId: string,
      fileIndex: number,
      partIndex: number,
      body: Blob,
      sha256: string,
      signal?: AbortSignal,
    ) => scoped(signal, (options) =>
      apiPutBinary<string>(
        `/api/v1/native-notes/versions/${encodeURIComponent(versionId)}/files/${fileIndex}/parts/${partIndex}?sha256=${encodeURIComponent(sha256)}`,
        body,
        'application/octet-stream',
        options,
      )),

    complete: (versionId: string, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiPost<NoteMaterialUpload>(
          `/api/v1/native-notes/versions/${encodeURIComponent(versionId)}/complete`,
          {},
          options,
        )),

    fail: (versionId: string, reason: string, signal?: AbortSignal) =>
      scoped(signal, (options) =>
        apiPost<NoteMaterialUpload>(
          `/api/v1/native-notes/versions/${encodeURIComponent(versionId)}/fail`,
          { reason },
          options,
        )),

    promote: (
      versionId: string,
      expectedCurrentVersionId: string | null,
      operationId: string,
      signal?: AbortSignal,
    ) =>
      scoped(signal, (options) =>
        apiPost<NoteMaterialUpload>(
          `/api/v1/native-notes/versions/${encodeURIComponent(versionId)}/promote`,
          {
            expectedCurrentVersionId,
            operationId,
          } satisfies components['schemas']['PromoteNoteMaterialVersionRequest'],
          options,
        )),

    resolveConflict: (
      versionId: string,
      expectedCurrentVersionId: string,
      operationId: string,
      memberResolutions?: NativeNoteMemberResolutionRequest[],
      signal?: AbortSignal,
    ) =>
      scoped(signal, (options) =>
        apiPost<NoteMaterialUpload>(
          `/api/v1/native-notes/versions/${encodeURIComponent(versionId)}/resolve-conflict`,
          {
            expectedCurrentVersionId,
            operationId,
            ...(memberResolutions?.length ? { memberResolutions } : {}),
          } satisfies components['schemas']['ResolveNoteMaterialConflictRequest'],
          options,
        )),

    fileBytes: (versionId: string, fileIndex: number, signal?: AbortSignal) =>
      scoped(signal, async (options) => {
        const blob = await fetchBlob(
          `/api/v1/native-notes/versions/${encodeURIComponent(versionId)}/files/${fileIndex}`,
          options.signal,
          { refreshOn401: true, assertActive: options.assertActive },
        )
        context.assertActive()
        return new Uint8Array(await blob.arrayBuffer())
      }),

    downloadBundle: (versionId: string, signal?: AbortSignal) =>
      scoped(signal, (options) => {
        const pathParams: BundlePath = { versionId }
        const contentType: BundleContentType = 'application/zip'
        const filename = `${pathParams.versionId.toLowerCase()}.pimnote.zip`
        return fetchBoundedDownload(
          `/api/v1/native-notes/versions/${encodeURIComponent(pathParams.versionId)}/bundle`,
          options.signal,
          {
            refreshOn401: true,
            assertActive: options.assertActive,
            expectedFilename: filename,
            expectedContentType: contentType,
            maxBytes: MAX_BOUNDED_DOWNLOAD_BYTES,
          },
        )
      }),

    downloadCompleteBundle: (versionId: string, signal?: AbortSignal) =>
      scoped(signal, (options) => fetchBoundedDownload(
        "/api/v1/native-notes/versions/" + encodeURIComponent(versionId) + "/complete-bundle",
        options.signal,
        {
          refreshOn401: true,
          assertActive: options.assertActive,
          expectedFilename: versionId.toLowerCase() + ".pimnote.complete.zip",
          expectedContentType: "application/zip",
          maxBytes: MAX_BOUNDED_DOWNLOAD_BYTES,
        },
      )),
  }
}

const nativeNotesApi = createNativeNotesApi({ assertActive: () => undefined })
export type NativeNotesClient = typeof nativeNotesApi

export function bindNativeNotesApi(context: NativeNotesRequestContext): NativeNotesClient {
  return createNativeNotesApi(context)
}

function mergeAbortSignals(
  first?: AbortSignal,
  second?: AbortSignal,
): { signal?: AbortSignal; dispose: () => void } {
  const signals = [first, second].filter((signal): signal is AbortSignal => Boolean(signal))
  if (!signals.length) return { signal: undefined, dispose: () => undefined }
  const alreadyAborted = signals.find((signal) => signal.aborted)
  if (alreadyAborted) return { signal: alreadyAborted, dispose: () => undefined }
  if (signals.length === 1) return { signal: signals[0], dispose: () => undefined }

  const controller = new AbortController()
  const relay = (event: Event) => {
    const source = event.currentTarget as AbortSignal
    dispose()
    controller.abort(source.reason)
  }
  const dispose = () => {
    for (const signal of signals) signal.removeEventListener('abort', relay)
  }
  for (const signal of signals) signal.addEventListener('abort', relay, { once: true })
  return { signal: controller.signal, dispose }
}
