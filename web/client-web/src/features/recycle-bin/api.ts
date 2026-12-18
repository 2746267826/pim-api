import { apiGet, apiPost } from '@/api/client'
import type { components as NativeNoteComponents } from '@/api/generated/native-notes'
import type { components } from '@/api/generated/workspace'

export type UnifiedRecycleBinItem = components['schemas']['UnifiedRecycleBinItemDto']
export type UnifiedRecycleBinPage = components['schemas']['UnifiedRecycleBinPageDto']
export type UnifiedRecycleBinRestoreItem = components['schemas']['UnifiedRecycleBinRestoreItem']
export type UnifiedRecycleBinRestoreResult = components['schemas']['UnifiedRecycleBinRestoreResultDto']
export type UnifiedRecycleBinRestoreResponse = components['schemas']['UnifiedRecycleBinRestoreResponse']
export type RecycleBinPurgeRequest = {
  items: Array<{ domain: string; id: string; expectedDeletedAt: string }>
  operationId: string
}
export type RecycleBinItemResult = {
  domain: string
  id: string
  title: string
  status: string
  message?: string | null
}
export type RecycleBinBatchReceipt = {
  receiptId: string
  operationId?: string | null
  action: string
  succeeded: number
  failed: number
  sourcePending: number
  items: RecycleBinItemResult[]
}
export type NativeNoteRestoreRetryState = {
  note: NativeNoteComponents['schemas']['NativeNoteMcpDetailDto']
  operation: NativeNoteComponents['schemas']['NativeNoteMcpOperationStatusDto']
}

export function getUnifiedRecycleBin(
  domain: string,
  search: string,
  page: number,
  signal?: AbortSignal,
): Promise<UnifiedRecycleBinPage> {
  const params = new URLSearchParams({ domain, page: String(page), pageSize: '50' })
  if (search.trim()) params.set('search', search.trim())
  return apiGet<UnifiedRecycleBinPage>('/api/v1/recycle-bin?' + params.toString(), { signal })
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

export async function getNativeNoteRestoreRetryState(
  noteId: string,
  requestId: string,
): Promise<NativeNoteRestoreRetryState> {
  const encodedNoteId = encodeURIComponent(noteId)
  const encodedRequestId = encodeURIComponent(requestId)
  const [note, operation] = await Promise.all([
    apiGet<NativeNoteComponents['schemas']['NativeNoteMcpDetailDto']>(
      `/api/v1/native-notes/mcp/notes/${encodedNoteId}?includeResults=false&versionLimit=1`,
    ),
    apiGet<NativeNoteComponents['schemas']['NativeNoteMcpOperationStatusDto']>(
      `/api/v1/native-notes/mcp/notes/${encodedNoteId}/operations/${encodedRequestId}`,
    ),
  ])
  return { note, operation }
}

export function recycleBinKey(item: Pick<UnifiedRecycleBinItem, 'domain' | 'type' | 'id'>): string {
  return item.domain + ':' + item.type + ':' + item.id
}
