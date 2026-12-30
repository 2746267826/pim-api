import { useMemo } from 'react'
import { useInfiniteQuery } from '@tanstack/react-query'
import { useAuth } from '@/features/auth/auth-context'
import { ApiError } from '@/api/client'
import { useApiBaseBinding } from '@/lib/use-api-base-binding'
import { resolveApiBaseBinding } from '@/lib/apiBase'
import { searchApi } from './api'
import { buildLocalCalendarGroups, sortSearchResultsForParams } from './local-calendar-search'
import {
  buildLocalNoteSearch,
  mergePendingDraftsIntoServerPages,
  readPendingNoteDrafts,
} from './local-note-search'
import type { GlobalSearchParams, GlobalSearchResult, SearchGroup, SearchResult } from './types'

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
  /** Result snapshot token used by every server continuation page. */
  revision: string | null
}

interface LocalSearchSnapshot {
  revision: string
  serverResultSetRevision: string | null
  createdAt: number
  generatedAt: string
  fingerprint: string
  totalCount: number
  totalPages: number
  items: GlobalSearchResult['items']
  groups: SearchGroup[]
  localCache: GlobalSearchResult['localCache']
}

interface StoredLocalSearchSnapshot {
  key: string
  snapshot: LocalSearchSnapshot
}

const LOCAL_SEARCH_SNAPSHOT_LIFETIME_MS = 30 * 60 * 1000
const MAX_LOCAL_SEARCH_SNAPSHOTS = 32
const latestLocalSearchSnapshots = new Map<string, LocalSearchSnapshot>()
const localSearchSnapshotsByRevision = new Map<string, StoredLocalSearchSnapshot>()
let nextLocalSnapshotRevision = 0

let nextSearchPageRequestId = 0

function beginSearchPageRequest(): string {
  nextSearchPageRequestId += 1
  return `search-page-${nextSearchPageRequestId}`
}

export function useSearchIdentity(): SearchIdentity {
  const { user } = useAuth()
  const configuredBinding = useApiBaseBinding()
  const serverBinding = resolveApiBaseBinding(configuredBinding)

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
  if (pageParam.page > 1 && pageParam.revision === null) {
    throw new Error('搜索续页缺少 resultSetRevision')
  }
  return {
    ...params,
    page: pageParam.page,
    // The first page starts a result window; later pages must quote the
    // revision returned by the pages already loaded.
    ...(pageParam.revision ? { resultSetRevision: pageParam.revision } : {}),
  }
}

function firstPageParams(params: GlobalSearchParams): GlobalSearchParams {
  const {
    resultSetRevision: _resultSetRevision,
    previousResultSetRevision: _previousResultSetRevision,
    previousLoadedCount: _previousLoadedCount,
    ...baseParams
  } = params
  return { ...baseParams, page: 1 }
}

function localSnapshotKey(identity: SearchIdentity, params: GlobalSearchParams): string {
  return JSON.stringify([
    identity.ownerId,
    identity.serverBinding,
    params.q,
    params.scope,
    params.match,
    params.sort,
    params.pageSize ?? 20,
    params.noteFields ?? null,
  ])
}

function localSnapshotRevisionKey(key: string, revision: string): string {
  return JSON.stringify([key, revision])
}

function storeLocalSearchSnapshot(key: string, snapshot: LocalSearchSnapshot): void {
  latestLocalSearchSnapshots.set(key, snapshot)
  const revisionKey = localSnapshotRevisionKey(key, snapshot.revision)
  localSearchSnapshotsByRevision.delete(revisionKey)
  localSearchSnapshotsByRevision.set(revisionKey, { key, snapshot })
  while (localSearchSnapshotsByRevision.size > MAX_LOCAL_SEARCH_SNAPSHOTS) {
    const oldestKey = localSearchSnapshotsByRevision.keys().next().value
    if (!oldestKey) break
    const oldest = localSearchSnapshotsByRevision.get(oldestKey)
    localSearchSnapshotsByRevision.delete(oldestKey)
    if (oldest && latestLocalSearchSnapshots.get(oldest.key)?.revision === oldest.snapshot.revision) {
      latestLocalSearchSnapshots.delete(oldest.key)
    }
  }
}

function pageFromSnapshot(
  snapshot: LocalSearchSnapshot,
  params: GlobalSearchParams,
): GlobalSearchResult {
  const pageSize = params.pageSize ?? 20
  const page = Math.max(1, params.page)
  const start = (page - 1) * pageSize
  const items = snapshot.items.slice(start, start + pageSize)
  const groups = snapshot.groups.map((group) => ({
    ...group,
    items: items.filter((item) => item.domain === group.domain),
  }))
  return {
    items,
    page,
    pageSize,
    totalCount: snapshot.totalCount,
    totalPages: snapshot.totalPages,
    query: params.q,
    scope: params.scope,
    match: params.match,
    sort: params.sort,
    groups,
    generatedAt: snapshot.generatedAt,
    localCache: snapshot.localCache,
    resultSetRevision: snapshot.revision,
    serverResultSetRevision: snapshot.serverResultSetRevision,
  }
}

function buildLocalSearch(identity: SearchIdentity, params: GlobalSearchParams): GlobalSearchResult {
  const key = localSnapshotKey(identity, params)
  let snapshot: LocalSearchSnapshot | undefined
  if (params.page === 1) {
    const notes = params.scope === 'task' || params.scope === 'event'
      ? null
      : buildLocalNoteSearch(identity, {
        ...params,
        scope: 'note',
        page: 1,
        pageSize: 10_000,
      })
    const noteCache = notes?.localCache ?? {
      mode: 'offline' as const,
      cachedNotes: 0,
      pendingNotes: 0,
      fields: [],
      cachedTasks: 0,
      cachedEvents: 0,
      availableDomains: [],
      unavailableDomains: [],
    }
    const noteResults = notes?.groups.flatMap((group) => group.items) ?? []
    const built = buildLocalCalendarGroups(
      identity,
      { ...params, page: 1, pageSize: 10_000 },
      noteResults,
      noteCache.cachedNotes + noteCache.pendingNotes > 0,
      noteCache,
    )
    const pageSize = params.pageSize ?? 20
    const totalCount = built.groups.reduce((count, group) => count + group.totalCount, 0)
    const fingerprint = JSON.stringify({
      totalCount,
      items: built.items,
      groups: built.groups,
      localCache: built.localCache,
    })
    const existing = latestLocalSearchSnapshots.get(key)
    const canReuse = existing?.fingerprint === fingerprint &&
      Date.now() - existing.createdAt <= LOCAL_SEARCH_SNAPSHOT_LIFETIME_MS
    if (canReuse) {
      snapshot = existing
    } else {
      nextLocalSnapshotRevision += 1
      snapshot = {
        revision: `local-search-${nextLocalSnapshotRevision}`,
        serverResultSetRevision: null,
        createdAt: Date.now(),
        generatedAt: new Date().toISOString(),
        fingerprint,
        totalCount,
        totalPages: totalCount === 0 ? 0 : Math.ceil(totalCount / pageSize),
        items: built.items,
        groups: built.groups,
        localCache: built.localCache,
      }
    }
    storeLocalSearchSnapshot(key, snapshot)
  } else {
    const candidate = localSearchSnapshotsByRevision.get(
      localSnapshotRevisionKey(key, params.resultSetRevision ?? ''),
    )?.snapshot
    if (!candidate || candidate.revision !== params.resultSetRevision ||
        Date.now() - candidate.createdAt > LOCAL_SEARCH_SNAPSHOT_LIFETIME_MS) {
      throw new ApiError('本机搜索结果已变化，请从第一页重新搜索', 40901, 409)
    }
    snapshot = candidate
  }
  if (!snapshot) throw new Error('本机搜索快照未建立')
  return pageFromSnapshot(snapshot, params)
}

export function refreshCachedSearchPages(
  identity: SearchIdentity,
  params: GlobalSearchParams,
  requestedPageCount: number,
  previouslyLoadedItems: readonly SearchResult[],
): GlobalSearchResult[] {
  const first = buildLocalSearch(identity, {
    ...params,
    page: 1,
    resultSetRevision: undefined,
  })
  const snapshot = latestLocalSearchSnapshots.get(localSnapshotKey(identity, params))
  if (!snapshot || snapshot.revision !== first.resultSetRevision) {
    throw new ApiError('本机搜索快照刷新失败，请重试', 40901, 409)
  }

  const pageSize = params.pageSize ?? 20
  const newPositions = new Map(snapshot.items.map((item, index) => [resultIdentity(item), index]))
  const retainedThroughPage = previouslyLoadedItems.reduce((lastPage, item) => {
    const index = newPositions.get(resultIdentity(item))
    return index === undefined ? lastPage : Math.max(lastPage, Math.floor(index / pageSize) + 1)
  }, 1)
  const pageCount = Math.max(1, Math.min(
    Math.max(requestedPageCount, retainedThroughPage), Math.max(1, snapshot.totalPages)))
  return Array.from({ length: pageCount }, (_, index) =>
    buildLocalSearch(identity, {
      ...params,
      page: index + 1,
      resultSetRevision: first.resultSetRevision,
    }))
}

function resultIdentity(item: GlobalSearchResult['items'][number]): string {
  return [item.domain, item.type, item.id, item.eventOccurrence?.recurrenceId ?? ''].join('|')
}

function mergeCompletePages(pages: readonly GlobalSearchResult[]): SearchGroup[] {
  const merged = new Map<string, SearchGroup>()
  const seen = new Map<string, Set<string>>()
  for (const page of pages) {
    for (const group of page.groups) {
      let target = merged.get(group.domain)
      if (!target) {
        target = { ...group, items: [] }
        merged.set(group.domain, target)
        seen.set(group.domain, new Set())
      }
      target.label = group.label
      if (!group.failure) target.totalCount = group.totalCount
      target.failure ??= group.failure
      const identities = seen.get(group.domain)!
      for (const item of group.items) {
        const key = resultIdentity(item)
        if (identities.has(key)) continue
        identities.add(key)
        target.items.push(item)
      }
    }
  }
  return [...merged.values()]
}

async function completeExistingSearchSnapshot(
  identity: SearchIdentity,
  params: GlobalSearchParams,
  existingPages: readonly GlobalSearchResult[],
  signal: AbortSignal,
): Promise<GlobalSearchResult[]> {
  const first = existingPages.find((page) => page.page === 1)
  if (!first) throw new Error('当前搜索快照缺少第一页')
  if (first.resultSetRevision?.startsWith('local-search-')) {
    const key = localSnapshotKey(identity, params)
    const snapshot = localSearchSnapshotsByRevision.get(
      localSnapshotRevisionKey(key, first.resultSetRevision),
    )?.snapshot
    if (!snapshot || snapshot.revision !== first.resultSetRevision ||
        Date.now() - snapshot.createdAt > LOCAL_SEARCH_SNAPSHOT_LIFETIME_MS) {
      throw new ApiError('本机搜索结果已变化，请从第一页重新搜索', 40901, 409)
    }
    const pageCount = Math.max(1, snapshot.totalPages)
    return Array.from({ length: pageCount }, (_, index) =>
      pageFromSnapshot(snapshot, { ...params, page: index + 1 }))
  }
  if (first.totalPages > 1 && !first.resultSetRevision) {
    throw new Error('当前搜索快照缺少 resultSetRevision')
  }

  const pages = new Map(existingPages.map((page) => [page.page, page]))
  for (let page = 2; page <= first.totalPages; page += 1) {
    if (pages.has(page)) continue
    const result = await searchApi.query({
      ...params,
      page,
      resultSetRevision: first.resultSetRevision,
      refresh: 'none',
    }, { signal })
    if (result.resultSetRevision !== first.resultSetRevision) {
      throw new ApiError('搜索内容在读取分页快照期间发生变化，请重试', 40901, 409)
    }
    pages.set(page, result)
  }
  return [...pages.values()].sort((left, right) => left.page - right.page)
}

export function completeSearchWindow(
  identity: SearchIdentity,
  params: GlobalSearchParams,
  existingPages: readonly GlobalSearchResult[],
  signal: AbortSignal,
): Promise<GlobalSearchResult[]> {
  return completeExistingSearchSnapshot(identity, params, existingPages, signal)
}

/**
 * Replaces one domain from a freshly indexed snapshot while retaining the other
 * domains from the complete pre-retry snapshot. Pages are rebuilt after the
 * unified sort so every visible page keeps the confirmed global ordering.
 */
export async function refreshOnlySearchDomain(
  identity: SearchIdentity,
  params: GlobalSearchParams,
  domain: SearchGroup['domain'],
  existingPages: readonly GlobalSearchResult[],
  signal: AbortSignal,
  requestId: string,
): Promise<GlobalSearchResult[]> {
  const previousPages = await completeExistingSearchSnapshot(identity, params, existingPages, signal)
  const refreshedPages = await fetchGlobalSearchPages(
    identity,
    { ...params, scope: domain, page: 1, resultSetRevision: undefined, refresh: 'none' },
    signal,
    Number.MAX_SAFE_INTEGER,
  )
  const previousGroups = mergeCompletePages(previousPages)
  const refreshedGroups = mergeCompletePages(refreshedPages)
  const updatedGroup = refreshedGroups.find((group) => group.domain === domain)
  if (!updatedGroup) throw new Error('重建响应缺少对应领域状态')
  const groups = previousGroups.map((group) => group.domain === domain ? updatedGroup : group)
  const items = sortSearchResultsForParams(params, groups.flatMap((group) => group.items))
  const totalCount = groups.reduce((count, group) => count + group.totalCount, 0)
  const pageSize = params.pageSize ?? 20
  const totalPages = totalCount === 0 ? 0 : Math.ceil(totalCount / pageSize)
  const pageCount = Math.max(1, totalPages)
  const generatedAt = refreshedPages[0]?.generatedAt ?? previousPages[0]?.generatedAt ?? new Date().toISOString()
  const revision = `client-retry-${requestId}`

  return Array.from({ length: pageCount }, (_, index) => {
    const page = index + 1
    const pageItems = items.slice(index * pageSize, (index + 1) * pageSize)
    return {
      items: pageItems,
      page,
      pageSize,
      totalCount,
      totalPages,
      query: params.q,
      scope: params.scope,
      match: params.match,
      sort: params.sort,
      groups: groups.map((group) => ({
        ...group,
        items: pageItems.filter((item) => item.domain === group.domain),
      })),
      generatedAt,
      resultSetRevision: revision,
      clientPageRequestId: `${requestId}-${page}`,
    }
  })
}

/**
 * Reads one server content snapshot and, when local note drafts exist, merges
 * them before applying the client page boundary. This keeps a draft from moving
 * between pages or disappearing when its accepted server row was on another page.
 */
export async function fetchGlobalSearchPages(
  identity: SearchIdentity,
  params: GlobalSearchParams,
  signal: AbortSignal,
  requestedPageCount: number,
  previousWindow?: {
    revision: string
    loadedItemCount: number
    loadedItems: readonly SearchResult[]
  },
): Promise<GlobalSearchResult[]> {
  const firstParams = firstPageParams(params)
  const drafts = params.scope === 'task' || params.scope === 'event'
    ? []
    : readPendingNoteDrafts(identity)
  if (drafts.length > 0) {
    const serverPageSize = 100
    const first = await searchApi.query(
      { ...firstParams, pageSize: serverPageSize }, { signal })
    if (first.totalPages > 1 && !first.resultSetRevision) {
      throw new Error('搜索响应缺少 resultSetRevision')
    }
    const serverPages = [first]
    for (let page = 2; page <= first.totalPages; page += 1) {
      const next = await searchApi.query({
        ...firstParams,
        page,
        pageSize: serverPageSize,
        resultSetRevision: first.resultSetRevision,
        refresh: 'none',
      }, { signal })
      if (next.resultSetRevision !== first.resultSetRevision) {
        throw new ApiError('搜索内容在读取分页快照期间发生变化，请重试', 40901, 409)
      }
      serverPages.push(next)
    }

    const merged = mergePendingDraftsIntoServerPages(
      identity, { ...firstParams, pageSize: serverPageSize }, serverPages, drafts)
    const key = localSnapshotKey(identity, params)
    const pageSize = params.pageSize ?? 20
    const fingerprint = JSON.stringify({
      totalCount: merged.totalCount,
      items: merged.items,
      groups: merged.groups,
    })
    const existing = latestLocalSearchSnapshots.get(key)
    const canReuse = existing?.fingerprint === fingerprint &&
      Date.now() - existing.createdAt <= LOCAL_SEARCH_SNAPSHOT_LIFETIME_MS
    let snapshot = canReuse ? existing : undefined
    if (!snapshot) {
      nextLocalSnapshotRevision += 1
      snapshot = {
        revision: `local-search-${nextLocalSnapshotRevision}`,
        serverResultSetRevision: first.resultSetRevision ?? null,
        createdAt: Date.now(),
        generatedAt: merged.generatedAt,
        fingerprint,
        totalCount: merged.totalCount,
        totalPages: merged.totalCount === 0 ? 0 : Math.ceil(merged.totalCount / pageSize),
        items: merged.items,
        groups: merged.groups,
        localCache: merged.localCache,
      }
    } else {
      snapshot.serverResultSetRevision = first.resultSetRevision ?? null
      snapshot.createdAt = Date.now()
      snapshot.generatedAt = merged.generatedAt
    }
    storeLocalSearchSnapshot(key, snapshot)
    const newPositions = new Map(snapshot.items.map((item, index) => [resultIdentity(item), index]))
    const retainedThroughPage = (previousWindow?.loadedItems ?? []).reduce((lastPage, item) => {
      const index = newPositions.get(resultIdentity(item))
      return index === undefined ? lastPage : Math.max(lastPage, Math.floor(index / pageSize) + 1)
    }, 1)
    const pageCount = Math.max(1, Math.min(
      Math.max(requestedPageCount, retainedThroughPage), Math.max(1, snapshot.totalPages)))
    return Array.from({ length: pageCount }, (_, index) =>
      pageFromSnapshot(snapshot!, { ...params, page: index + 1 }))
  }

  const pageSize = params.pageSize ?? 20
  const first = await searchApi.query({
    ...firstParams,
    pageSize,
    ...(previousWindow ? {
      previousResultSetRevision: previousWindow.revision,
      previousLoadedCount: previousWindow.loadedItemCount,
    } : {}),
  }, { signal })
  const pages = [first]
  const retainedThroughPage = first.retainedThroughPage ?? 1
  const lastPage = Math.max(1, Math.min(
    Math.max(requestedPageCount, retainedThroughPage), first.totalPages || 1))
  for (let page = 2; page <= lastPage; page += 1) {
    if (!first.resultSetRevision) {
      throw new Error('搜索续页缺少 resultSetRevision')
    }
    const next = await searchApi.query({
      ...firstParams,
      page,
      pageSize,
      resultSetRevision: first.resultSetRevision,
      refresh: 'none',
    }, { signal })
    if (next.resultSetRevision !== first.resultSetRevision) {
      throw new ApiError('搜索内容在读取分页快照期间发生变化，请重试', 40901, 409)
    }
    pages.push(next)
  }
  return pages.map((page) => ({
    ...page,
    serverResultSetRevision: page.resultSetRevision ?? null,
  }))
}

export function useGlobalSearchWithSource(
  params: GlobalSearchParams,
  identity: SearchIdentity,
  source: SearchSource,
) {
  return useInfiniteQuery({
    queryKey: searchKeys.global(identity.ownerId, identity.serverBinding, params, source),
    // The query function owns offline fallback and must run even when TanStack
    // Query considers the browser offline. Server failures are converted to a
    // first-page local snapshot there, while append failures remain errors.
    networkMode: 'always',
    queryFn: async ({ pageParam, signal }) => {
      const clientPageRequestId = beginSearchPageRequest()
      const request = requestParams(pageParam, params)
      const pageSource = source === 'cache' ||
        pageParam.revision?.startsWith('local-search-') === true
        ? 'cache'
        : 'server'
      if (pageSource === 'cache') {
        return {
          ...buildLocalSearch(identity, request),
          clientPageRequestId,
        }
      }
      try {
        if (pageParam.page > 1) {
          const continued = await searchApi.query(
            { ...request, refresh: 'none' },
            { signal },
          )
          const expiredDomainFailure = continued.groups.some((group) =>
            group.failure?.code === '40901')
          if (continued.resultSetRevision !== pageParam.revision && !expiredDomainFailure) {
            throw new ApiError('搜索内容在读取分页快照期间发生变化，请重试', 40901, 409)
          }
          return {
            ...continued,
            clientPageRequestId,
          }
        }
        const [merged] = await fetchGlobalSearchPages(identity, request, signal, 1)
        if (!merged) throw new Error('搜索响应为空')
        return {
          ...merged,
          clientPageRequestId,
        }
      } catch (error) {
        // A browser-level network failure means the server was never reached.
        // Return the scoped local view instead of pretending it is a cloud miss.
        // Local cache may stand in for a first page while offline, but it is not a
        // cursor continuation. An append-page failure must stay an append failure so
        // cached rows can never be stitched onto already loaded server pages.
        if (!signal.aborted && pageParam.page === 1 && isCacheFallbackFailure(error)) {
          const fallback = buildLocalSearch(identity, request)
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
    getNextPageParam: (last): SearchPageParam | undefined => {
      const calculatedTotalPages = last.pageSize > 0
        ? Math.ceil(last.totalCount / last.pageSize)
        : 0
      const totalPages = Math.max(last.totalPages, calculatedTotalPages)
      if (last.page >= totalPages) return undefined
      const revision = last.resultSetRevision ?? last.serverResultSetRevision
      if (!revision) return undefined
      return {
        page: last.page + 1,
        revision,
      }
    },
    // Search-window refreshes rebuild the loaded prefix under one fresh result
    // revision in the page. A generic infinite-query refetch would replay later
    // pages with their old revisions and could leave the visible set stale.
    refetchOnMount: false,
    refetchInterval: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    enabled: identity.ownerId.length > 0 && params.q.trim().length > 0,
  })
}
