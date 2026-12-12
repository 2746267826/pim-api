import { useMemo } from 'react'
import { useInfiniteQuery } from '@tanstack/react-query'
import { useAuth } from '@/features/auth/auth-context'
import { ApiError } from '@/api/client'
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

let nextSearchPageRequestId = 0

function beginSearchPageRequest(): string {
  nextSearchPageRequestId += 1
  return `search-page-${nextSearchPageRequestId}`
}

const EXPIRED_GROUP_CODES = new Set(['4001', '40901'])

/**
 * Whether this refresh batch must stop before the next page. An explicitly
 * expired group failure ends the batch, and a still-failing domain without a
 * complete revision also ends it: continuing would stitch a later slice of a
 * recovered result set onto a partial prefix. Windows without any failure
 * keep the legacy revisionless paging protocol.
 */
function shouldHoldNextPage(pages: readonly GlobalSearchResult[]): boolean {
  // A page that first revealed the complete revision on append ends this
  // batch: continuing would fetch later slices of the new result set while
  // the stale revisionless prefix is still the visible window, and a later
  // page failure would discard the whole batch (and the reopen marker).
  if (pages.some((page) => page.firstRevisionOnAppend)) return true
  const revision = latestResultSetRevision(pages)
  for (const page of pages) {
    for (const group of page.groups) {
      if (!group.failure) continue
      if (EXPIRED_GROUP_CODES.has(group.failure.code)) return true
      if (!revision) return true
    }
  }
  return false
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

function isCacheFallbackFailure(error: unknown): boolean {
  // status 0 covers the client-side timeout and the "server never answered"
  // envelope created by the transport; a real HTTP response is not a fallback.
  return (error instanceof ApiError && error.status === 0) || isNetworkFailure(error)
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
      const clientPageRequestId = beginSearchPageRequest()
      const request = requestParams(pageParam, params)
      if (source === 'cache') {
        return {
          ...await buildLocalNoteSearch(identity, request),
          clientPageRequestId,
        }
      }
      try {
        const serverResult = await searchApi.query(request, { signal })
        const merged = mergePendingDraftsIntoServerResult(identity, request, serverResult)
        return {
          ...merged,
          clientPageRequestId,
          // An appended page that first reveals a complete revision cannot be
          // stitched onto an earlier revisionless prefix; mark it so the page
          // can reopen a fresh window. First pages and pages that already
          // quoted a revision are unaffected.
          ...(pageParam.page > 1 && !pageParam.revision && merged.resultSetRevision
            ? { firstRevisionOnAppend: true }
            : {}),
        }
      } catch (error) {
        // A browser-level network failure means the server was never reached.
        // Return the scoped local view instead of pretending it is a cloud miss.
        // Local cache may stand in for a first page while offline, but it is not a
        // cursor continuation. An append-page failure must stay an append failure so
        // cached rows can never be stitched onto already loaded server pages.
        if (!signal.aborted && pageParam.page === 1 && isCacheFallbackFailure(error)) {
          const fallback = buildLocalNoteSearch(identity, request)
          return {
            ...fallback,
            clientPageRequestId,
            localCache: fallback.localCache
              ? {
                ...fallback.localCache,
                diagnosticId: error instanceof ApiError ? error.correlationId : null,
              }
              : fallback.localCache,
          }
        }
        throw error
      }
    },
    initialPageParam: { page: 1, revision: null } as SearchPageParam,
    getNextPageParam: (last, allPages): SearchPageParam | undefined => {
      if (last.page >= last.totalPages) return undefined
      if (shouldHoldNextPage(allPages)) return undefined
      return {
        page: last.page + 1,
        revision: last.resultSetRevision ?? latestResultSetRevision(allPages),
      }
    },
    // A reader may confirm or adopt a conflict and then return to the same
    // query string. Always re-read so the hit is judged against final content
    // rather than the pre-confirmation result set.
    refetchOnMount: 'always',
    // Keep an open search window current while it is visible. TanStack Query
    // pauses this interval in background tabs; the refetch signal aborts any
    // late in-flight page so an old revision cannot overwrite the new result.
    refetchInterval: source === 'server' ? 5_000 : false,
    refetchIntervalInBackground: false,
    refetchOnWindowFocus: true,
    refetchOnReconnect: true,
    enabled: identity.ownerId.length > 0 && params.q.trim().length > 0,
  })
}
