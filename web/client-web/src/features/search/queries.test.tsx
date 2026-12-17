// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, renderHook, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { ApiError } from '@/api/client'
import type { GlobalSearchParams, GlobalSearchResult, SearchGroup } from './types'
import { searchKeys, useGlobalSearch, useSearchIdentity } from './queries'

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
      message: code === '4001' ? '搜索结果已变化' : '笔记服务暂时不可用',
      correlationId: `corr-${code}`,
      retryable: code !== '4001',
    },
  }
}

function healthyGroup(domain: SearchGroup['domain']): SearchGroup {
  return { domain, label: domain === 'note' ? '笔记' : domain === 'task' ? '任务' : '日程', totalCount: 45, items: [] }
}

afterEach(() => {
  cleanup()
  vi.clearAllMocks()
  authState.userId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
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

  it('keeps page-number-only requests when an older API omits the revision', async () => {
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
    await act(async () => {
      await hook.result.current.fetchNextPage()
    })

    expect(searchApiMock.query.mock.calls[1]?.[0]).not.toHaveProperty('resultSetRevision')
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
        failedNoteGroup('4001'),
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
