// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, renderHook, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { ApiError } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import { cacheTasks, replaceCachedTasks } from './local-calendar-search'
import type { GlobalSearchParams, GlobalSearchResult, SearchGroup } from './types'
import {
  fetchGlobalSearchPages,
  refreshOnlySearchDomain,
  searchKeys,
  useGlobalSearch,
  useGlobalSearchWithSource,
  useSearchIdentity,
} from './queries'
import type { TaskResponse } from '@/features/calendar/types'

const authState = vi.hoisted(() => ({ userId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa' }))
const searchApiMock = vi.hoisted(() => ({ query: vi.fn() }))

vi.mock('@/features/auth/auth-context', () => ({
  useAuth: () => ({ user: { id: authState.userId } }),
}))
vi.mock('./api', () => ({ searchApi: searchApiMock }))

const params: GlobalSearchParams = {
  q: '研究',
  scope: 'all',
  match: 'all',
  sort: 'relevance',
  page: 1,
  pageSize: 20,
}

function result(query: string): GlobalSearchResult {
  return {
    items: [],
    page: 1,
    pageSize: 20,
    totalCount: 0,
    totalPages: 0,
    query,
    scope: 'all',
    match: 'all',
    sort: 'relevance',
    groups: [],
    generatedAt: '2026-11-25T00:00:00Z',
  }
}

function pagedResult(query: string, page: number, totalPages: number, revision?: string): GlobalSearchResult {
  return {
    ...result(query),
    page,
    totalPages,
    ...(revision ? { resultSetRevision: revision } : {}),
  }
}


function groupedResult(
  pageNumber: number,
  totalPages: number,
  groups: SearchGroup[],
  revision?: string,
): GlobalSearchResult {
  return {
    ...result(`第${pageNumber}页`),
    page: pageNumber,
    totalPages,
    totalCount: 45,
    groups,
    items: groups.flatMap((group) => group.items),
    ...(revision ? { resultSetRevision: revision } : {}),
  }
}

function failedNoteGroup(code: string): SearchGroup {
  return {
    domain: 'note',
    label: '笔记',
    totalCount: 0,
    items: [],
    failure: {
      code,
      message: code === '40901' ? '搜索结果已变化' : '笔记服务暂时不可用',
      correlationId: `corr-${code}`,
      retryable: code !== '40901',
    },
  }
}

function healthyGroup(domain: SearchGroup['domain']): SearchGroup {
  return { domain, label: domain === 'note' ? '笔记' : domain === 'task' ? '任务' : '日程', totalCount: 45, items: [] }
}

afterEach(() => {
  cleanup()
  vi.resetAllMocks()
  localStorage.clear()
  setApiBase('')
  authState.userId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
})

describe('refreshed search pagination', () => {
  it('loads through the new page containing every previously loaded match', async () => {
    const revision = 'a'.repeat(64)
    const refreshedRevision = 'b'.repeat(64)
    const refreshedPage = (page: number): GlobalSearchResult => ({
      ...groupedResult(page, 5, [
        { ...healthyGroup('note'), items: [] },
        { ...healthyGroup('task'), items: [] },
        { ...healthyGroup('event'), items: [] },
      ], refreshedRevision),
      totalCount: 100,
      retainedThroughPage: page === 1 ? 4 : null,
    })
    searchApiMock.query
      .mockResolvedValueOnce(refreshedPage(1))
      .mockResolvedValueOnce(refreshedPage(2))
      .mockResolvedValueOnce(refreshedPage(3))
      .mockResolvedValueOnce(refreshedPage(4))

    const loaded = await fetchGlobalSearchPages(
      { ownerId: authState.userId, serverBinding: 'https://pim.example' },
      { ...params, refresh: 'auto' },
      new AbortController().signal,
      2,
      { revision, loadedItemCount: 40, loadedItems: [] },
    )

    expect(loaded.map((page) => page.page)).toEqual([1, 2, 3, 4])
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 3, 4])
    expect(searchApiMock.query.mock.calls[0]?.[0]).toMatchObject({
      previousResultSetRevision: revision,
      previousLoadedCount: 40,
    })
    expect(searchApiMock.query.mock.calls.slice(1).every((call) =>
      call[0].previousResultSetRevision === undefined && call[0].previousLoadedCount === undefined))
      .toBe(true)
    expect(searchApiMock.query.mock.calls.slice(1).every((call) =>
      call[0].resultSetRevision === refreshedRevision))
      .toBe(true)
  })
})

describe('offline unified search pagination', () => {
  it('keeps a network-fallback continuation on the local snapshot', async () => {
    const ownerId = authState.userId
    const serverBinding = 'https://pim-cache.example'
    setApiBase(serverBinding)
    const tasks = Array.from({ length: 25 }, (_, index) => ({
      id: `task-${index.toString().padStart(2, '0')}`,
      title: `研究任务 ${index}`,
      description: null,
      taskBookId: null,
      due: null,
      dtStart: null,
      plannedEnd: null,
      createdAt: '2026-11-25T00:00:00Z',
      updatedAt: '2026-11-25T00:00:00Z',
    }) as TaskResponse)
    cacheTasks({ ownerId, serverBinding }, tasks)
    searchApiMock.query.mockRejectedValueOnce(new ApiError('连接中断', -1, 0))

    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    const hook = renderHook(() => {
      const identity = useSearchIdentity()
      return useGlobalSearch(params, identity)
    }, { wrapper })

    await waitFor(() => expect(hook.result.current.data?.pages[0]?.items).toHaveLength(20))
    const revision = hook.result.current.data?.pages[0]?.resultSetRevision
    expect(revision).toMatch(/^local-search-/)
    expect(hook.result.current.data?.pages[0]?.localCache).toBeDefined()

    replaceCachedTasks({ ownerId, serverBinding }, [])
    const refreshedClient = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
    const refreshedWrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={refreshedClient}>{children}</QueryClientProvider>
    )
    const refreshedHook = renderHook(
      () => useGlobalSearchWithSource(params, { ownerId, serverBinding }, 'cache'),
      { wrapper: refreshedWrapper },
    )
    await waitFor(() => expect(refreshedHook.result.current.data?.pages[0]?.resultSetRevision)
      .toMatch(/^local-search-/))
    expect(refreshedHook.result.current.data?.pages[0]?.resultSetRevision).not.toBe(revision)

    await act(async () => { await hook.result.current.fetchNextPage() })
    await waitFor(() => expect(hook.result.current.data?.pages).toHaveLength(2))

    expect(searchApiMock.query).toHaveBeenCalledTimes(1)
    expect(searchApiMock.query).toHaveBeenCalledWith(
      expect.objectContaining({ page: 1 }),
      expect.anything(),
    )
    expect(hook.result.current.data?.pages[1]?.resultSetRevision).toBe(revision)
    expect(hook.result.current.data?.pages[1]?.items.map((item) => item.id)).toEqual([
      'task-20', 'task-21', 'task-22', 'task-23', 'task-24',
    ])
    refreshedHook.unmount()
    refreshedClient.clear()
    hook.unmount()
    client.clear()
  })

  it('reuses a local revision when a refreshed snapshot has identical content', async () => {
    const ownerId = authState.userId
    const serverBinding = 'https://pim-cache.example'
    setApiBase(serverBinding)
    cacheTasks({ ownerId, serverBinding }, [{
      id: 'task-stable',
      title: '研究任务',
      description: null,
      taskBookId: null,
      due: null,
      dtStart: null,
      plannedEnd: null,
      createdAt: '2026-11-25T00:00:00Z',
      updatedAt: '2026-11-25T00:00:00Z',
    } as TaskResponse])

    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    const hook = renderHook(() => {
      const identity = useSearchIdentity()
      return useGlobalSearchWithSource(params, identity, 'cache')
    }, { wrapper })

    await waitFor(() => expect(hook.result.current.data?.pages[0]?.items).toHaveLength(1))
    const revision = hook.result.current.data?.pages[0]?.resultSetRevision
    await act(async () => { await hook.result.current.refetch() })

    expect(hook.result.current.data?.pages[0]?.resultSetRevision).toBe(revision)
    hook.unmount()
    client.clear()
  })

  it('keeps later pages bound to the first local content snapshot', async () => {
    const ownerId = authState.userId
    const serverBinding = 'https://pim-cache.example'
    setApiBase(serverBinding)
    const tasks = Array.from({ length: 25 }, (_, index) => ({
      id: `task-${index.toString().padStart(2, '0')}`,
      title: `研究任务 ${index}`,
      description: null,
      taskBookId: null,
      due: null,
      dtStart: null,
      plannedEnd: null,
      createdAt: '2026-11-25T00:00:00Z',
      updatedAt: '2026-11-25T00:00:00Z',
    }) as TaskResponse)
    cacheTasks({ ownerId, serverBinding }, tasks)

    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    const hook = renderHook(() => {
      const identity = useSearchIdentity()
      return useGlobalSearchWithSource(params, identity, 'cache')
    }, { wrapper })

    await waitFor(() => expect(hook.result.current.data?.pages[0]?.items).toHaveLength(20))
    const revision = hook.result.current.data?.pages[0]?.resultSetRevision
    expect(revision).toMatch(/^local-search-/)
    expect(hook.result.current.data?.pages[0]?.totalCount).toBe(25)

    replaceCachedTasks({ ownerId, serverBinding }, [])
    await act(async () => { await hook.result.current.fetchNextPage() })
    await waitFor(() => expect(hook.result.current.data?.pages).toHaveLength(2))

    expect(hook.result.current.data?.pages[1]?.resultSetRevision).toBe(revision)
    expect(hook.result.current.data?.pages[1]?.items.map((item) => item.id)).toEqual([
      'task-20', 'task-21', 'task-22', 'task-23', 'task-24',
    ])
    expect(searchApiMock.query).not.toHaveBeenCalled()
    hook.unmount()
    client.clear()
  })
})

describe('useGlobalSearch identity fence', () => {
  it('uses a separate cache key per account so a switch cannot show the old account result', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 60_000 } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    let resolveSecond!: (value: GlobalSearchResult) => void
    searchApiMock.query
      .mockResolvedValueOnce(result('账号 A'))
      .mockImplementationOnce(() => new Promise((resolve) => {
        resolveSecond = resolve
      }))

    const hook = renderHook(() => {
      const identity = useSearchIdentity()
      return useGlobalSearch(params, identity)
    }, { wrapper })

    await waitFor(() => expect(hook.result.current.data?.pages[0]?.query).toBe('账号 A'))
    authState.userId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    hook.rerender()

    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))
    expect(hook.result.current.data).toBeUndefined()

    resolveSecond(result('账号 B'))
    await waitFor(() => expect(hook.result.current.data?.pages[0]?.query).toBe('账号 B'))
    expect(client.getQueryCache().findAll({ queryKey: ['search', 'global'] }))
      .toHaveLength(2)
  })

  it('starts from server page 1 even when the URL restores a deeper page', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    searchApiMock.query.mockResolvedValue(result('第一页'))

    const hook = renderHook(() => {
      const identity = useSearchIdentity()
      return useGlobalSearch({ ...params, page: 3 }, identity)
    }, { wrapper })

    await waitFor(() => expect(hook.result.current.data?.pages[0]?.query).toBe('第一页'))
    expect(searchApiMock.query).toHaveBeenCalledWith(
      expect.objectContaining({ page: 1 }),
      expect.anything(),
    )
  })

  it('quotes the first page result-set revision on the next page only', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    searchApiMock.query
      .mockResolvedValueOnce(pagedResult('第一页', 1, 2, 'rs-first'))
      .mockResolvedValueOnce(pagedResult('第二页', 2, 2, 'rs-first'))

    const hook = renderHook(() => {
      const identity = useSearchIdentity()
      return useGlobalSearch(params, identity)
    }, { wrapper })

    await waitFor(() => expect(hook.result.current.data?.pages[0]?.query).toBe('第一页'))
    await act(async () => {
      await hook.result.current.fetchNextPage()
    })

    expect(searchApiMock.query.mock.calls[0]?.[0]).not.toHaveProperty('resultSetRevision')
    expect(searchApiMock.query).toHaveBeenNthCalledWith(
      2,
      expect.objectContaining({ page: 2, resultSetRevision: 'rs-first' }),
      expect.anything(),
    )
  })

  it('does not continue a server snapshot when its first page omits the revision', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    searchApiMock.query
      .mockResolvedValueOnce(pagedResult('第一页', 1, 2))
      .mockResolvedValueOnce(pagedResult('第二页', 2, 2))

    const hook = renderHook(() => {
      const identity = useSearchIdentity()
      return useGlobalSearch(params, identity)
    }, { wrapper })

    await waitFor(() => expect(hook.result.current.data?.pages[0]?.query).toBe('第一页'))
    expect(hook.result.current.hasNextPage).toBe(false)
    await act(async () => {
      await hook.result.current.fetchNextPage()
    })

    expect(searchApiMock.query).toHaveBeenCalledTimes(1)
  })

  it('does not turn a failed append page into a local cache continuation', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    searchApiMock.query
      .mockResolvedValueOnce(pagedResult('第一页', 1, 2, 'rs-append'))
      .mockRejectedValueOnce(new ApiError('连接中断', -1, 0))

    const hook = renderHook(() => {
      const identity = useSearchIdentity()
      return useGlobalSearch({ ...params, q: '本机缓存不能当续页' }, identity)
    }, { wrapper })

    await waitFor(() => expect(hook.result.current.data?.pages).toHaveLength(1))
    await act(async () => {
      await hook.result.current.fetchNextPage()
    })

    // The manual fetch resolution can land between observer notifications; re-render reads the
    // same query state the page consumes instead of asserting the pre-fetch hook snapshot.
    hook.rerender()
    await waitFor(() => expect(hook.result.current.isFetchNextPageError).toBe(true))
    expect(hook.result.current.data?.pages).toHaveLength(1)
    expect(hook.result.current.data?.pages[0]?.localCache).toBeUndefined()
  })
  it('stops a three-page refresh batch at an explicitly expired grouped page', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    const revisionA = 'a'.repeat(64)
    const healthy = () => [healthyGroup('note'), healthyGroup('task'), healthyGroup('event')]
    searchApiMock.query
      .mockResolvedValueOnce(groupedResult(1, 3, healthy(), revisionA))
      .mockResolvedValueOnce(groupedResult(2, 3, healthy(), revisionA))
      .mockResolvedValueOnce(groupedResult(3, 3, healthy(), revisionA))
      .mockResolvedValueOnce(groupedResult(1, 3, healthy(), revisionA))
      .mockResolvedValueOnce(groupedResult(2, 3, [
        failedNoteGroup('40901'),
        healthyGroup('task'),
        healthyGroup('event'),
      ]))
      .mockResolvedValue(groupedResult(3, 3, healthy(), revisionA))

    const hook = renderHook(() => {
      const identity = useSearchIdentity()
      return useGlobalSearch(params, identity)
    }, { wrapper })

    await waitFor(() => expect(hook.result.current.data?.pages).toHaveLength(1))
    await act(async () => { await hook.result.current.fetchNextPage() })
    await waitFor(() => expect(hook.result.current.data?.pages).toHaveLength(2))
    await act(async () => { await hook.result.current.fetchNextPage() })
    await waitFor(() => expect(hook.result.current.data?.pages).toHaveLength(3))
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 3])

    const key = searchKeys.global(authState.userId, client.getQueryCache().findAll({ queryKey: ['search', 'global'] })[0]!.queryKey[3] as string, params, 'server')
    searchApiMock.query.mockClear()
    await act(async () => {
      await client.refetchQueries({ queryKey: key, exact: true })
    })

    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2])
    hook.rerender()
    await waitFor(() => expect(hook.result.current.hasNextPage).toBe(false))
  })

  it('stops a two-page refresh batch while a domain failure has no complete revision', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    )
    const revisionR = '9'.repeat(64)
    const healthy = () => [healthyGroup('note'), healthyGroup('task'), healthyGroup('event')]
    searchApiMock.query
      .mockResolvedValueOnce(groupedResult(1, 3, healthy(), revisionR))
      .mockResolvedValueOnce(groupedResult(2, 3, healthy(), revisionR))
      .mockResolvedValueOnce(groupedResult(1, 2, [
        failedNoteGroup('50001'),
        healthyGroup('task'),
        healthyGroup('event'),
      ]))
      .mockResolvedValue(groupedResult(2, 3, healthy(), revisionR))

    const hook = renderHook(() => {
      const identity = useSearchIdentity()
      return useGlobalSearch(params, identity)
    }, { wrapper })

    await waitFor(() => expect(hook.result.current.data?.pages).toHaveLength(1))
    await act(async () => { await hook.result.current.fetchNextPage() })
    await waitFor(() => expect(hook.result.current.data?.pages).toHaveLength(2))
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2])

    const key = searchKeys.global(authState.userId, client.getQueryCache().findAll({ queryKey: ['search', 'global'] })[0]!.queryKey[3] as string, params, 'server')
    searchApiMock.query.mockClear()
    await act(async () => {
      await client.refetchQueries({ queryKey: key, exact: true })
    })

    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1])
    hook.rerender()
    await waitFor(() => expect(hook.result.current.hasNextPage).toBe(false))
  })

})

describe('domain retry pagination', () => {
  it('drops pages beyond the refreshed unified result count', async () => {
    const identity = {
      ownerId: authState.userId,
      serverBinding: 'https://pim-cache.example',
    }
    const revision = 'g'.repeat(64)
    const previousGroups: SearchGroup[] = [
      { domain: 'note', label: '笔记', totalCount: 40, items: [] },
      { domain: 'task', label: '任务', totalCount: 20, items: [] },
      { domain: 'event', label: '日程', totalCount: 0, items: [] },
    ]
    const previousPages = [1, 2, 3].map((page) => ({
      ...groupedResult(page, 3, previousGroups, revision),
      totalCount: 60,
    }))
    searchApiMock.query.mockResolvedValueOnce(groupedResult(1, 1, [
      { domain: 'note', label: '笔记', totalCount: 1, items: [] },
    ], 'h'.repeat(64)))

    const refreshed = await refreshOnlySearchDomain(
      identity, params, 'note', previousPages, new AbortController().signal, 'retry-smaller-result-set')

    expect(refreshed.map((page) => page.page)).toEqual([1, 2])
    expect(refreshed.map((page) => page.totalCount)).toEqual([21, 21])
  })
})
