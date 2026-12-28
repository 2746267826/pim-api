import { ApiError, apiGet, apiPost, type BrowserRequestSession, type FetchOptions } from '@/api/client'
import type { components as FileComponents } from '@/api/generated/files'
import type { components } from '@/api/generated/workspace'

export type UnifiedRecycleBinItem = components['schemas']['UnifiedRecycleBinItemDto']
export type UnifiedRecycleBinPage = components['schemas']['UnifiedRecycleBinPageDto']
export type UnifiedRecycleBinRestoreItem = components['schemas']['UnifiedRecycleBinRestoreItem'] & {
  expectedDeletedAt?: string
  confirmRootFallback?: boolean
  confirmTagReuse?: boolean
  expectedRestoredName?: string | null
  expectedExistingTagId?: string | null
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
export type NativeNoteTagRestorePreview = {
  tagId: string
  name: string
  associatedNoteCount: number
  remainingNoteCount: number
  recycledNoteCount: number
  additionalAssociationCount: number
  existingTagId: string | null
  existingTagName: string | null
  requiresReuseConfirmation: boolean
}
export type UnifiedRecycleBinRestoreResult = components['schemas']['UnifiedRecycleBinRestoreResultDto']
export type UnifiedRecycleBinRestoreResponse = components['schemas']['UnifiedRecycleBinRestoreResponse']
export type RecycleBinPurgeRequest = components['schemas']['RecycleBinPurgeRequest']
export type RecycleBinItemResult = components['schemas']['RecycleBinItemResultDto']
export type RecycleBinBatchReceipt = components['schemas']['RecycleBinBatchReceiptDto']
// The detail and operation routes are intentionally excluded from Swagger. Keep only the
// response fields the recycle-bin reader and retry flow consume here.
export type NativeNoteDetail = {
  noteId: string
  title: string
  status: string
  revision: string
  currentVersionId?: string | null
  current?: NativeNoteMaterialVersion | null
  versions: NativeNoteMaterialVersion[]
  processing?: { asr: { state: string } } | null
  derivedArtifacts: NativeNoteResultArtifact[]
}
export type NativeNoteMaterialVersion = {
  noteId: string
  versionId: string
  phase: string
  isCurrent: boolean
  hasConflict: boolean
}
export type NativeNoteResultVersion = {
  versionId: string
  author: string
  sourceVersionId: string
  contentSha256: string
  isHead: boolean
  hasConflict: boolean
}
export type NativeNoteResultArtifact = {
  artifactId: string
  kind: string
  headVersionId?: string | null
  versions: NativeNoteResultVersion[]
}
export type NativeNoteRestoreRetryState = {
  note: NativeNoteDetail
  operation: { operation: string; state: string }
}

export function getUnifiedRecycleBin(
  domain: string,
  search: string,
  page: number,
  signal?: AbortSignal,
  browserSession?: BrowserRequestSession,
): Promise<UnifiedRecycleBinPage> {
  const params = new URLSearchParams({ domain, page: String(page), pageSize: '50' })
  if (search.trim()) params.set('search', search.trim())
  return apiGet<UnifiedRecycleBinPage>('/api/v1/recycle-bin?' + params.toString(), {
    signal, browserSession, cache: 'no-store',
  })
}

export function restoreUnifiedRecycleBin(
  items: UnifiedRecycleBinRestoreItem[],
): Promise<UnifiedRecycleBinRestoreResponse> {
  return apiPost<UnifiedRecycleBinRestoreResponse>('/api/v1/recycle-bin/restore', { items })
}

export function getNativeNoteFolderRestorePreview(
  folderId: string,
  expectedDeletedAt: string,
  signal?: AbortSignal,
  browserSession?: BrowserRequestSession,
): Promise<NativeNoteFolderRestorePreview> {
  const query = new URLSearchParams({ expectedDeletedAt })
  return apiGet<NativeNoteFolderRestorePreview>(
    '/api/v1/native-notes/folders/' + encodeURIComponent(folderId) +
      '/restore-preview?' + query.toString(),
    { signal, browserSession, cache: 'no-store' },
  )
}

export function getNativeNoteTagRestorePreview(
  tagId: string,
  expectedDeletedAt: string,
  signal?: AbortSignal,
  browserSession?: BrowserRequestSession,
): Promise<NativeNoteTagRestorePreview> {
  const query = new URLSearchParams({ expectedDeletedAt })
  return apiGet<NativeNoteTagRestorePreview>(
    '/api/v1/native-notes/tags/' + encodeURIComponent(tagId) +
      '/restore-preview?' + query.toString(),
    { signal, browserSession, cache: 'no-store' },
  )
}

export function purgeUnifiedRecycleBin(
  request: RecycleBinPurgeRequest,
): Promise<RecycleBinBatchReceipt> {
  return apiPost<RecycleBinBatchReceipt>('/api/v1/recycle-bin/purge', request)
}

/** The active item endpoint follows renames and moves. A missing row cannot prove a purge. */
export async function getSyncedFile(id: string, signal?: AbortSignal) {
  try {
    return await apiGet<FileComponents['schemas']['FileItemDto']>(
      '/api/v1/files/items/' + encodeURIComponent(id), { signal },
    )
  } catch (error) {
    if (error instanceof ApiError && error.code === 5300) return null
    throw error
  }
}

export function getNativeNoteDetail(
  noteId: string,
  includeResults: boolean,
  options: Pick<FetchOptions, 'signal' | 'browserSession' | 'assertActive'> = {},
): Promise<NativeNoteDetail> {
  return apiGet<NativeNoteDetail>(
    `/api/v1/native-notes/mcp/notes/${encodeURIComponent(noteId)}?includeResults=${includeResults}&versionLimit=1`,
    { ...options, cache: 'no-store' },
  )
}

export async function getNativeNoteRestoreRetryState(
  noteId: string,
  requestId: string,
): Promise<NativeNoteRestoreRetryState> {
  const encodedNoteId = encodeURIComponent(noteId)
  const encodedRequestId = encodeURIComponent(requestId)
  const [note, operation] = await Promise.all([
    getNativeNoteDetail(noteId, false),
    apiGet<{ operation: string; state: string }>(
      `/api/v1/native-notes/mcp/notes/${encodedNoteId}/operations/${encodedRequestId}`,
    ),
  ])
  return { note, operation }
}

export function recycleBinKey(item: Pick<UnifiedRecycleBinItem, 'domain' | 'type' | 'id'>): string {
  return item.domain + ':' + item.type + ':' + item.id
}
