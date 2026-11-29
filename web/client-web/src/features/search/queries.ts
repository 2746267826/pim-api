import { useMemo } from 'react'
import { useInfiniteQuery } from '@tanstack/react-query'
import { useAuth } from '@/features/auth/auth-context'
import { useApiBaseBinding } from '@/lib/use-api-base-binding'
import { searchApi } from './api'
import type { GlobalSearchParams } from './types'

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
    queryFn: ({ pageParam, signal }) =>
      searchApi.query({ ...params, page: pageParam }, { signal }),
    initialPageParam: 1,
    getNextPageParam: (last) =>
      last.page < last.totalPages ? last.page + 1 : undefined,
    enabled: identity.ownerId.length > 0 && params.q.trim().length > 0,
  })
}
