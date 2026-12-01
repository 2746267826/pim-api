import { useMemo } from 'react'
import { useInfiniteQuery } from '@tanstack/react-query'
import { useAuth } from '@/features/auth/auth-context'
import { useApiBaseBinding } from '@/lib/use-api-base-binding'
import { searchApi } from './api'
import type { GlobalSearchParams, GlobalSearchResult } from './types'

export const searchKeys = {
  global: (ownerId: string, serverBinding: string, params: GlobalSearchParams) =>
    ['search', 'global', ownerId, serverBinding, {
      q: params.q,
      scope: params.scope,
      match: params.match,
      sort: params.sort,
      pageSize: params.pageSize ?? 20,
    }] as const,
}

export interface SearchIdentity {
  ownerId: string
  serverBinding: string
}

export interface SearchPageParam {
  page: number
  /** Last revision observed for this result window; null until the API provides one. */
  revision: string | null
}

function latestResultSetRevision(pages: readonly GlobalSearchResult[]): string | null {
  for (let index = pages.length - 1; index >= 0; index -= 1) {
    const revision = pages[index]?.resultSetRevision
    if (revision) return revision
  }
  return null
}

export function useSearchIdentity(): SearchIdentity {
  const { user } = useAuth()
  const serverBinding = useApiBaseBinding()

  return useMemo(
    () => ({ ownerId: user?.id ?? '', serverBinding }),
    [serverBinding, user?.id],
  )
}

export function useGlobalSearch(params: GlobalSearchParams, identity: SearchIdentity) {
  return useInfiniteQuery({
    queryKey: searchKeys.global(identity.ownerId, identity.serverBinding, params),
    queryFn: ({ pageParam, signal }) => searchApi.query({
      ...params,
      page: pageParam.page,
      // The first page starts a result window; later pages must quote the
      // revision returned by the pages already loaded. Older APIs omit it.
      ...(pageParam.revision ? { resultSetRevision: pageParam.revision } : {}),
    }, { signal }),
    initialPageParam: { page: 1, revision: null } as SearchPageParam,
    getNextPageParam: (last, allPages): SearchPageParam | undefined => last.page < last.totalPages
      ? {
        page: last.page + 1,
        revision: last.resultSetRevision ?? latestResultSetRevision(allPages),
      }
      : undefined,
    enabled: identity.ownerId.length > 0 && params.q.trim().length > 0,
  })
}
