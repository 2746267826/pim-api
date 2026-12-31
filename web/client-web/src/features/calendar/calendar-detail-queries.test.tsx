// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, renderHook, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { setApiBase } from '@/lib/apiBase'
import { useEventDetail, useEvents, useEventsInfinite, useTaskDetail } from './queries'

const api = vi.hoisted(() => ({
  getEvent: vi.fn(),
  listEvents: vi.fn(),
  getTask: vi.fn(),
}))

vi.mock('@/features/auth/auth-context', () => ({
  useAuth: () => ({ user: { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa' } }),
}))
vi.mock('./api', () => ({
  calendarsApi: {},
  checklistApi: {},
  domainProjectsApi: {},
  eventsApi: { get: api.getEvent, listPaged: api.listEvents },
  layersApi: {},
  reportsApi: {},
  segmentsApi: {},
  taskBooksApi: {},
  taskTimerApi: {},
  tasksApi: { get: api.getTask },
}))

function wrapper(client: QueryClient) {
  return ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={client}>{children}</QueryClientProvider>
  )
}

beforeEach(() => {
  vi.clearAllMocks()
  api.listEvents.mockReset()
  api.getEvent.mockResolvedValue({ id: 'event-1', title: '日程' })
  api.getTask.mockResolvedValue({ id: 'task-1', title: '任务' })
})

afterEach(() => {
  cleanup()
  setApiBase('')
})

describe('calendar detail query identity', () => {
  it('日历网格按窗口装入所有发生项，最后一页超过 500 条边界', async () => {
    const start = '2026-01-01T00:00:00Z'
    const end = '2026-01-22T00:00:00Z'
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    api.listEvents.mockImplementation(async ({ page, pageSize }: { page: number; pageSize: number }) => {
      const offset = (page - 1) * pageSize
      const items = Array.from({ length: Math.min(pageSize, 504 - offset) }, (_, i) => ({
        id: 'occurrence-' + (offset + i),
      }))
      return { page, pageSize, totalCount: 504, totalPages: 6, items }
    })

    const grid = renderHook(() => useEvents(start, end, true, 'cal-1'), { wrapper: wrapper(client) })
    await waitFor(() => expect(grid.result.current.isSuccess).toBe(true))

    expect(api.listEvents).toHaveBeenCalledTimes(6)
    expect(api.listEvents.mock.calls.map(([params]) => params)).toEqual(
      Array.from({ length: 6 }, (_, i) => ({ start, end, calendarId: 'cal-1', page: i + 1, pageSize: 100 })),
    )
    const ids = grid.result.current.data?.items.map((event) => event.id) ?? []
    expect(new Set(ids).size).toBe(504)
    expect(ids.at(-1)).toBe('occurrence-503')
    grid.unmount()
    client.clear()
  })

  it('跨页出现重复发生项时拒绝把不完整的窗口当作成功', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    api.listEvents.mockResolvedValueOnce({
      items: Array.from({ length: 100 }, (_, i) => ({ id: 'occurrence-' + i })),
      totalCount: 101, page: 1, totalPages: 2, pageSize: 100,
    }).mockResolvedValueOnce({
      items: [{ id: 'occurrence-99' }], totalCount: 101, page: 2, totalPages: 2, pageSize: 100,
    })
    const grid = renderHook(() => useEvents('2026-01-01', '2026-01-06'), { wrapper: wrapper(client) })
    await waitFor(() => expect(grid.result.current.isError).toBe(true))
    expect(grid.result.current.data).toBeUndefined()
    expect(grid.result.current.error?.message).toContain('分页结果不完整')
    grid.unmount()
    client.clear()
  })

  it('连续列表换日历本后从该本第一页开始，后续页沿用筛选', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    api.listEvents.mockImplementation(async ({ page, calendarId }: { page: number; calendarId: string }) => ({
      items: [{ id: calendarId + '-' + page }], page, pageSize: 1, totalCount: 2, totalPages: 2,
    }))
    const list = renderHook(
      (calendarId: string) => useEventsInfinite('2026-01-01', '2026-01-06', true, calendarId),
      { wrapper: wrapper(client), initialProps: 'first' },
    )
    await waitFor(() => expect(list.result.current.hasNextPage).toBe(true))
    await act(async () => { await list.result.current.fetchNextPage() })
    await waitFor(() => expect(list.result.current.hasNextPage).toBe(false))
    list.rerender('second')
    await waitFor(() => expect(list.result.current.data?.pages[0].items[0].id).toBe('second-1'))
    expect(api.listEvents.mock.calls.map(([params]) => [params.calendarId, params.page])).toEqual([
      ['first', 1], ['first', 2], ['second', 1],
    ])
    list.unmount()
    client.clear()
  })

  it('does not reuse a detail response after the server address changes', async () => {
    setApiBase('https://192.0.2.10:5858')
    const client = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 60_000 } },
    })
    const event = renderHook(() => useEventDetail('event-1'), {
      wrapper: wrapper(client),
    })
    const task = renderHook(() => useTaskDetail('task-1'), {
      wrapper: wrapper(client),
    })

    await waitFor(() => expect(api.getEvent).toHaveBeenCalledTimes(1))
    await waitFor(() => expect(api.getTask).toHaveBeenCalledTimes(1))

    setApiBase('https://198.51.100.20:5858')

    await waitFor(() => expect(api.getEvent).toHaveBeenCalledTimes(2))
    await waitFor(() => expect(api.getTask).toHaveBeenCalledTimes(2))
    expect(client.getQueryCache().findAll({ queryKey: ['calendar', 'events', 'detail'] }))
      .toHaveLength(2)
    expect(client.getQueryCache().findAll({ queryKey: ['calendar', 'tasks', 'detail'] }))
      .toHaveLength(2)
    event.unmount()
    task.unmount()
  })

  it('event detail query identity and API call include the selected recurrence occurrence', async () => {
    const firstOccurrenceId = '2026-12-02T10:00:00.0000000+00:00'
    const secondOccurrenceId = '2026-12-03T10:00:00.0000000+00:00'
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const firstDetail = renderHook(() => useEventDetail('series-1', firstOccurrenceId), {
      wrapper: wrapper(client),
    })
    const secondDetail = renderHook(() => useEventDetail('series-1', secondOccurrenceId), {
      wrapper: wrapper(client),
    })

    await waitFor(() => expect(firstDetail.result.current.isSuccess).toBe(true))
    await waitFor(() => expect(secondDetail.result.current.isSuccess).toBe(true))
    expect(api.getEvent).toHaveBeenCalledWith(
      'series-1',
      expect.objectContaining({ signal: expect.anything() }),
      firstOccurrenceId,
    )
    expect(api.getEvent).toHaveBeenCalledWith(
      'series-1',
      expect.objectContaining({ signal: expect.anything() }),
      secondOccurrenceId,
    )
    expect(client.getQueryCache().findAll({ queryKey: ['calendar', 'events', 'detail'] }))
      .toHaveLength(2)
    firstDetail.unmount()
    secondDetail.unmount()
    client.clear()
  })
})
