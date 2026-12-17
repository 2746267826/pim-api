import { apiGet, apiPost } from '@/api/client'

// The public aggregate DTOs are generated from Test Swagger in CI. These source-facing
// aliases keep the feature readable while the first CI export updates workspace.ts.
export interface UnifiedRecycleBinItem {
  domain: string
  type: string
  id: string
  title: string
  recycledAt: string | null
  location: string | null
  source: string
  affectedCount: number
  revision: string | null
  sourceAccount: string | null
  restoreScope: string | null
}

export interface UnifiedRecycleBinPage {
  page: number
  pageSize: number
  totalCount: number
  items: UnifiedRecycleBinItem[]
}

export interface UnifiedRecycleBinRestoreItem {
  domain: string
  type: string
  id: string
  expectedRevision?: string
  requestId?: string
  restoreAsCopy?: boolean
}

export interface UnifiedRecycleBinRestoreResult {
  domain: string
  type: string
  id: string
  status: string
  message: string
  replayed: boolean
  restoreScope: string | null
}

export interface UnifiedRecycleBinRestoreResponse {
  results: UnifiedRecycleBinRestoreResult[]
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

export function recycleBinKey(item: Pick<UnifiedRecycleBinItem, 'domain' | 'type' | 'id'>): string {
  return item.domain + ':' + item.type + ':' + item.id
}
