import { ApiError, apiGet, apiPost, type BrowserRequestSession, type FetchOptions } from '@/api/client'
import type { components as FileComponents } from '@/api/generated/files'
import type { components as NativeNoteComponents } from '@/api/generated/native-notes'
import type { components } from '@/api/generated/workspace'

export type UnifiedRecycleBinItem = components['schemas']['UnifiedRecycleBinItemDto']
export type UnifiedRecycleBinPage = components['schemas']['UnifiedRecycleBinPageDto']
export type UnifiedRecycleBinRestoreItem = components['schemas']['UnifiedRecycleBinRestoreItem']
export type UnifiedRecycleBinRestoreResult = components['schemas']['UnifiedRecycleBinRestoreResultDto']
export type UnifiedRecycleBinRestoreResponse = components['schemas']['UnifiedRecycleBinRestoreResponse']
export type RecycleBinPurgeRequest = components['schemas']['RecycleBinPurgeRequest']
export type RecycleBinItemResult = components['schemas']['RecycleBinItemResultDto']
export type RecycleBinBatchReceipt = components['schemas']['RecycleBinBatchReceiptDto']
export type NativeNoteDetail = NativeNoteComponents['schemas']['NativeNoteMcpDetailDto']
export type NativeNoteRestoreRetryState = {
  note: NativeNoteDetail
  operation: NativeNoteComponents['schemas']['NativeNoteMcpOperationStatusDto']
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
    apiGet<NativeNoteComponents['schemas']['NativeNoteMcpOperationStatusDto']>(
      `/api/v1/native-notes/mcp/notes/${encodedNoteId}/operations/${encodedRequestId}`,
    ),
  ])
  return { note, operation }
}

export function recycleBinKey(item: Pick<UnifiedRecycleBinItem, 'domain' | 'type' | 'id'>): string {
  return item.domain + ':' + item.type + ':' + item.id
}
