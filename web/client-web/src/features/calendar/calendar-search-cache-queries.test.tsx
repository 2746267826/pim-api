// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, renderHook, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { setApiBase } from '@/lib/apiBase'
import { buildLocalCalendarGroups, readCachedCalendarCounts } from '@/features/search/local-calendar-search'
import type { GlobalSearchParams } from '@/features/search/types'
import type { EventResponse, TaskBook, TaskChecklistItem, TaskResponse } from './types'
import { useChecklistMutations, useEvents, useInboxTasks, useTaskBooks, useTaskChecklist } from './queries'

const api = vi.hoisted(() => ({
  listEvents: vi.fn(),
  listTasks: vi.fn(),
  listTaskBooks: vi.fn(),
  listChecklist: vi.fn(),
  addChecklist: vi.fn(),
  updateChecklist: vi.fn(),
  removeChecklist: vi.fn(),
}))

vi.mock('@/features/auth/auth-context', () => ({
  useAuth: () => ({ user: { id: 'owner-cache-test' } }),
}))
vi.mock('./api', () => ({
  calendarsApi: {},
  checklistApi: {
    list: api.listChecklist,
    add: api.addChecklist,
    update: api.updateChecklist,
    remove: api.removeChecklist,
  },
  domainProjectsApi: {},
  eventsApi: { listPaged: api.listEvents },
  layersApi: {},
  remindersApi: {},
  reportsApi: {},
  segmentsApi: {},
  taskBooksApi: { list: api.listTaskBooks },
  taskTimerApi: {},
  tasksApi: { listAll: api.listTasks },
}))

const SCOPE = { ownerId: 'owner-cache-test', serverBinding: 'https://calendar-cache.example' }

function wrapper(client: QueryClient) {
  return ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={client}>{children}</QueryClientProvider>
  )
}

function task(): TaskResponse {
  return {
    id: 'task-1',
    title: '任务标题',
    description: '任务描述',
    taskBookId: 'book-1',
    due: null,
    dtStart: null,
    plannedEnd: null,
    createdAt: '2026-11-20T00:00:00Z',
    updatedAt: '2026-11-25T00:00:00Z',
  } as TaskResponse
}

function event(): EventResponse {
  return {
    id: 'event-1',
    calendarId: 'calendar-1',
    uid: 'event-uid-1',
    title: '日程标题',
    description: '日程描述',
    location: '会议地点',
    dtStart: '2026-11-25T09:00:00Z',
    dtEnd: '2026-11-25T10:00:00Z',
    status: 'confirmed',
    source: 'local',
    originalEventId: null,
    isAllDay: false,
    timeZoneId: null,
    sourceTimeZoneId: null,
    sourceUid: null,
    recurrenceId: null,
    descriptionFormat: null,
    showAs: null,
    importance: null,
    sensitivity: null,
    categories: null,
    isReminderOn: null,
    reminderMinutesBeforeStart: null,
    organizer: null,
    attendees: [],
    isOnlineMeeting: false,
    onlineMeetingProvider: null,
    onlineMeetingUrl: null,
    externalLink: null,
    isSeriesMaster: false,
    isException: false,
    seriesMasterId: null,
    isCancelled: false,
    outlookCalendarBindingId: null,
    outlookEventId: null,
    outlookEtag: null,
    outlookEventType: null,
    isMuted: null,
    createdAt: '2026-11-20T00:00:00Z',
    updatedAt: '2026-11-25T00:00:00Z',
  } satisfies EventResponse
}

beforeEach(() => {
  vi.clearAllMocks()
  localStorage.clear()
  setApiBase(SCOPE.serverBinding)
  api.listTasks.mockResolvedValue([task()])
  api.listTaskBooks.mockResolvedValue([{
    id: 'book-1',
    domainProjectId: null,
    name: '任务本名称',
    kind: 'task',
    status: 'active',
    taskCount: 1,
  } satisfies TaskBook])
  api.listEvents.mockResolvedValue({
    items: [event()],
    page: 1,
    pageSize: 100,
    totalCount: 1,
    totalPages: 1,
  })
  api.listChecklist.mockResolvedValue([{
    id: 'check-1',
    taskId: 'task-1',
    title: '清单命中词',
    sortOrder: 1,
    isDone: false,
  } satisfies TaskChecklistItem])
})

afterEach(() => {
  cleanup()
  setApiBase('')
})

describe('calendar query search cache integration', () => {
  it('stores successfully loaded task books, tasks, checklists and event windows for the same identity', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const hooks = renderHook(() => ({
      books: useTaskBooks(),
      inbox: useInboxTasks(),
      events: useEvents('2026-11-24T00:00:00Z', '2026-11-26T00:00:00Z'),
      checklist: useTaskChecklist('task-1'),
    }), { wrapper: wrapper(client) })

    await waitFor(() => {
      expect(hooks.result.current.books.isSuccess).toBe(true)
      expect(hooks.result.current.inbox.isSuccess).toBe(true)
      expect(hooks.result.current.events.isSuccess).toBe(true)
      expect(hooks.result.current.checklist.isSuccess).toBe(true)
    })

    expect(readCachedCalendarCounts(SCOPE)).toMatchObject({
      tasks: 1,
      events: 1,
      hasTaskSnapshot: true,
      hasEventSnapshot: true,
    })
    const taskParams: GlobalSearchParams = {
      q: '任务本名称 清单命中词',
      scope: 'task',
      match: 'all',
      sort: 'relevance',
      page: 1,
      pageSize: 20,
    }
    const cachedTaskSearch = buildLocalCalendarGroups(
      SCOPE, taskParams, [], false, { cachedNotes: 0, pendingNotes: 0, fields: [] },
    )
    expect(cachedTaskSearch.items[0]).toMatchObject({
      id: 'task-1',
      matchedFields: ['checklist', 'taskBook'],
      sourceState: 'device_cache',
    })

    const eventParams: GlobalSearchParams = {
      ...taskParams,
      q: '会议地点',
      scope: 'event',
    }
    const cachedEventSearch = buildLocalCalendarGroups(
      SCOPE, eventParams, [], false, { cachedNotes: 0, pendingNotes: 0, fields: [] },
    )
    expect(cachedEventSearch.items[0]).toMatchObject({
      id: 'event-1',
      matchedFields: ['location'],
    })
    hooks.unmount()
    client.clear()
  })

  it('refreshes the open global search after checklist text changes', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const refresh = vi.fn()
    window.addEventListener('pim:global-search:refresh', refresh)
    api.addChecklist.mockResolvedValue({
      id: 'check-2', taskId: 'task-1', title: '新增清单词', sortOrder: 2, isDone: false,
    } satisfies TaskChecklistItem)
    api.updateChecklist.mockResolvedValue({
      id: 'check-1', taskId: 'task-1', title: '更新清单词', sortOrder: 1, isDone: false,
    } satisfies TaskChecklistItem)
    api.removeChecklist.mockResolvedValue(undefined)

    try {
      const { result } = renderHook(() => useChecklistMutations(), { wrapper: wrapper(client) })
      await act(async () => {
        await result.current.add.mutateAsync({ taskId: 'task-1', body: { title: '新增清单词' } })
        await result.current.update.mutateAsync({
          taskId: 'task-1', itemId: 'check-1', body: { title: '更新清单词' },
        })
        await result.current.remove.mutateAsync({ taskId: 'task-1', itemId: 'check-2' })
      })

      expect(refresh).toHaveBeenCalledTimes(3)
    } finally {
      window.removeEventListener('pim:global-search:refresh', refresh)
      client.clear()
    }
  })
})
