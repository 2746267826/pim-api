import { useMemo } from 'react'
import { useInfiniteQuery } from '@tanstack/react-query'
import { useAuth } from '@/features/auth/auth-context'
import { useApiBaseBinding } from '@/lib/use-api-base-binding'
import { searchApi } from './api'
import {
  buildLocalNoteSearch,
  mergePendingDraftsIntoServerResult,
} from './local-note-search'
import type { GlobalSearchParams, GlobalSearchResult } from './types'

export type SearchSource = 'server' | 'cache'

export const searchKeys = {
  global: (
    ownerId: string,
    serverBinding: string,
    params: GlobalSearchParams,
    source: SearchSource = 'server',
  ) =>
    ['search', 'global', ownerId, serverBinding, {
      q: params.q,
      scope: params.scope,
      match: params.match,
      sort: params.sort,
      pageSize: params.pageSize ?? 20,
      noteFields: params.noteFields,
    }, source] as const,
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
  const configuredBinding = useApiBaseBinding()
  const serverBinding = configuredBinding
    || (typeof window === 'undefined' ? '' : window.location.origin)

  return useMemo(
    () => ({ ownerId: user?.id ?? '', serverBinding }),
    [serverBinding, user?.id],
  )
}

export function useGlobalSearch(params: GlobalSearchParams, identity: SearchIdentity) {
  return useGlobalSearchWithSource(params, identity, 'server')
}

function isNetworkFailure(error: unknown): boolean {
  return error instanceof TypeError ||
    (error instanceof Error && /network|fetch|load failed/i.test(`${error.name} ${error.message}`))
}

function requestParams(pageParam: SearchPageParam, params: GlobalSearchParams): GlobalSearchParams {
  return {
    ...params,
    page: pageParam.page,
    // The first page starts a result window; later pages must quote the
    // revision returned by the pages already loaded. Older APIs omit it.
    ...(pageParam.revision ? { resultSetRevision: pageParam.revision } : {}),
  }
}

export function useGlobalSearchWithSource(
  params: GlobalSearchParams,
  identity: SearchIdentity,
  source: SearchSource,
) {
  return useInfiniteQuery({
    queryKey: searchKeys.global(identity.ownerId, identity.serverBinding, params, source),
    networkMode: source === 'cache' ? 'always' : 'online',
    queryFn: async ({ pageParam, signal }) => {
      const request = requestParams(pageParam, params)
      if (source === 'cache') return buildLocalNoteSearch(identity, request)
      try {
        const serverResult = await searchApi.query(request, { signal })
        return mergePendingDraftsIntoServerResult(identity, request, serverResult)
      } catch (error) {
        // A browser-level network failure means the server was never reached.
        // Return the scoped local view instead of pretending it is a cloud miss.
        if (!signal.aborted && isNetworkFailure(error)) {
          return buildLocalNoteSearch(identity, request)
        }
        throw error
      }
    },
    initialPageParam: { page: 1, revision: null } as SearchPageParam,
    getNextPageParam: (last, allPages): SearchPageParam | undefined => last.page < last.totalPages
      ? {
        page: last.page + 1,
        revision: last.resultSetRevision ?? latestResultSetRevision(allPages),
      }
      : undefined,
    // A reader may confirm or adopt a conflict and then return to the same
    // query string. Always re-read so the hit is judged against final content
    // rather than the pre-confirmation result set.
    refetchOnMount: 'always',
    enabled: identity.ownerId.length > 0 && params.q.trim().length > 0,
  })
}
