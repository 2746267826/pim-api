import { apiGet, type FetchOptions } from '@/api/client'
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
    if (params.noteFields !== undefined) {
      query.set('noteFields', params.noteFields.join(','))
    }
    return apiGet<GlobalSearchResult>(`/api/v1/search?${query}`, options)
  },
}
