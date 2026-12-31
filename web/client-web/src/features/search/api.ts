import { apiGet, apiPost, type FetchOptions } from '@/api/client'
import type { components } from '@/api/generated/workspace'
import type { GlobalSearchParams, GlobalSearchResult } from './types'

export const searchApi = {
  query: (params: GlobalSearchParams, options?: FetchOptions) => {
    const query = new URLSearchParams({
      q: params.q,
      scope: params.scope,
      match: params.match,
      sort: params.sort,
      page: String(params.page),
      pageSize: String(params.pageSize ?? 20),
    })
    if (params.resultSetRevision) {
      query.set('resultSetRevision', params.resultSetRevision)
    }
    if (params.previousResultSetRevision) {
      query.set('previousResultSetRevision', params.previousResultSetRevision)
    }
    if (params.previousLoadedCount !== undefined) {
      query.set('previousLoadedCount', String(params.previousLoadedCount))
    }
    if (params.refresh) query.set('refresh', params.refresh)
    if (params.noteFields !== undefined) {
      query.set('noteFields', params.noteFields.join(','))
    }
    return apiGet<GlobalSearchResult>(`/api/v1/search?${query}`, options)
  },
  reindex: (domain: components['schemas']['SearchReindexRequest']['domain'],
    mode: components['schemas']['SearchReindexRequest']['mode'], options?: FetchOptions) =>
    apiPost<components['schemas']['SearchReindexResult']>(
      '/api/v1/search/reindex', { domain, mode }, options),
}
