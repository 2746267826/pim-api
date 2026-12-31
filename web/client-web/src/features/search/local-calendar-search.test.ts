// @vitest-environment jsdom
import { beforeEach, describe, expect, it } from 'vitest'
import type { EventResponse, TaskBook, TaskResponse } from '@/features/calendar/types'
import type { GlobalSearchParams, SearchResult } from './types'
import {
  buildLocalCalendarGroups,
  cacheTaskBooks,
  removeCachedEvents,
  removeCachedTasks,
  cacheTasks,
  readCachedCalendarCounts,
  replaceCachedEventWindow,
} from './local-calendar-search'

const SCOPE = { ownerId: 'owner-a', serverBinding: 'https://pim-a.example' }
const OTHER_ACCOUNT = { ownerId: 'owner-b', serverBinding: SCOPE.serverBinding }
const OTHER_SERVER = { ownerId: SCOPE.ownerId, serverBinding: 'https://pim-b.example' }

function params(query: string, patch: Partial<GlobalSearchParams> = {}): GlobalSearchParams {
  return {
    q: query,
    scope: 'all',
    match: 'all',
    sort: 'relevance',
    page: 1,
    pageSize: 20,
    ...patch,
  }
}

function task(id: string, patch: Partial<TaskResponse> = {}): TaskResponse {
  return {
    id,
    title: patch.title ?? `任务 ${id}`,
    description: patch.description ?? null,
    estimatedDuration: patch.estimatedDuration ?? null,
    minimumSegment: patch.minimumSegment ?? null,
    taskBookId: patch.taskBookId ?? null,
    due: patch.due ?? null,
    dtStart: patch.dtStart ?? null,
    plannedEnd: patch.plannedEnd ?? null,
    createdAt: patch.createdAt ?? '2026-11-01T00:00:00Z',
    updatedAt: patch.updatedAt ?? '2026-11-01T00:00:00Z',
  } as TaskResponse
}

function event(id: string, patch: Partial<EventResponse> = {}): EventResponse {
  return {
    id,
    title: patch.title ?? `日程 ${id}`,
    description: patch.description ?? null,
    location: patch.location ?? null,
    dtStart: patch.dtStart ?? '2026-11-01T09:00:00Z',
    dtEnd: patch.dtEnd ?? '2026-11-01T10:00:00Z',
    rRule: patch.rRule ?? null,
    recurrenceId: patch.recurrenceId ?? null,
    seriesMasterId: patch.seriesMasterId ?? null,
    isSeriesMaster: patch.isSeriesMaster ?? false,
    isException: patch.isException ?? false,
    isOnlineMeeting: patch.isOnlineMeeting ?? false,
    attendees: patch.attendees ?? [],
    onlineMeetingProvider: patch.onlineMeetingProvider ?? null,
    createdAt: patch.createdAt ?? '2026-11-01T00:00:00Z',
    updatedAt: patch.updatedAt ?? '2026-11-01T00:00:00Z',
  } as EventResponse
}

function noteHit(id: string, updatedAt: string): SearchResult {
  return {
    moduleName: 'notes',
    type: 'note',
    id,
    title: `笔记 ${id}`,
    snippet: '共同关键词',
    url: `/native-notes?note=${id}`,
    domain: 'note',
    score: 40,
    matchedFields: ['body'],
    fieldLocations: [{ field: 'body', label: '正文', index: 1 }],
    sourceState: 'device_cache',
    updatedAt,
    createdAt: '2026-11-01T00:00:00Z',
    sortKey: `note|${id}`,
  }
}

beforeEach(() => {
  localStorage.clear()
})

describe('local calendar search cache', () => {
  it('searches cached task fields across the same task and keeps account/server caches separate', () => {
    cacheTaskBooks(SCOPE, [{
      id: 'book-1',
      domainProjectId: null,
      name: '研究任务本',
      kind: 'task',
      status: 'active',
      taskCount: 1,
    } satisfies TaskBook])
    cacheTasks(SCOPE, [task('task-1', {
      description: '安排关键词在描述中',
      taskBookId: 'book-1',
    })])

    const built = buildLocalCalendarGroups(
      SCOPE,
      params('安排关键词 研究任务本', { scope: 'task' }),
      [],
      false,
      { cachedNotes: 0, pendingNotes: 0, fields: [] },
    )

    expect(built.items).toHaveLength(1)
    expect(built.items[0]).toMatchObject({
      id: 'task-1',
      domain: 'task',
      sourceState: 'device_cache',
      matchedFields: ['description', 'taskBook'],
    })
    expect(built.items[0]?.fieldLocations).toEqual(expect.arrayContaining([
      expect.objectContaining({ field: 'description', label: '描述' }),
      expect.objectContaining({ field: 'taskBook', label: '任务本' }),
    ]))
    expect(readCachedCalendarCounts(SCOPE).tasks).toBe(1)
    expect(readCachedCalendarCounts(OTHER_ACCOUNT).tasks).toBe(0)
    expect(readCachedCalendarCounts(OTHER_SERVER).tasks).toBe(0)
  })

  it('searches the task arrangement summary durations and only indexes online meeting providers for meetings', () => {
    cacheTasks(SCOPE, [task('task-duration', {
      estimatedDuration: '01:30:00',
      minimumSegment: '00:15:00',
    })])
    replaceCachedEventWindow(SCOPE, 'meeting-window', [
      event('not-a-meeting', {
        title: '普通日程',
        onlineMeetingProvider: 'teams',
        isOnlineMeeting: false,
      }),
      event('meeting', {
        title: '在线会议',
        onlineMeetingProvider: 'teams',
        isOnlineMeeting: true,
      }),
    ])

    const duration = buildLocalCalendarGroups(
      SCOPE, params('1 小时 30 分', { scope: 'task' }), [], false,
      { cachedNotes: 0, pendingNotes: 0, fields: [] },
    )
    expect(duration.items).toMatchObject([{
      id: 'task-duration',
      matchedFields: ['schedule'],
    }])

    const meeting = buildLocalCalendarGroups(
      SCOPE, params('Microsoft Teams', { scope: 'event' }), [], false,
      { cachedNotes: 0, pendingNotes: 0, fields: [] },
    )
    expect(meeting.items.map((item) => item.id)).toEqual(['meeting'])
    expect(meeting.items[0]?.fieldLocations).toContainEqual(
      expect.objectContaining({ field: 'meetingLink', label: '会议链接' }),
    )
  })

  it('applies one stable cross-domain page boundary after sorting all cached results', () => {
    cacheTasks(SCOPE, [task('task-1', {
      description: '共同关键词',
      updatedAt: '2026-11-30T00:00:00Z',
    })])
    replaceCachedEventWindow(SCOPE, 'calendar-window', [event('event-1', {
      title: '共同关键词日程',
      updatedAt: '2026-11-29T00:00:00Z',
    })])

    const built = buildLocalCalendarGroups(
      SCOPE,
      params('共同关键词', { sort: 'recent_edited', page: 2, pageSize: 1 }),
      [{ ...noteHit('note-1', '2026-11-28T00:00:00Z'), updatedAt: null, createdAt: '2026-12-31T00:00:00Z' }],
      true,
      { cachedNotes: 1, pendingNotes: 0, fields: ['title', 'body'] },
    )

    expect(built.items.map((item) => item.domain)).toEqual(['event'])
    expect(built.groups.map((group) => [group.domain, group.totalCount, group.items.length]))
      .toEqual([['note', 1, 0], ['task', 1, 0], ['event', 1, 1]])
    expect(built.items[0]?.sortKey).toContain('event|event|event-1')
  })

  it('reports cache availability separately for every requested domain', () => {
    cacheTasks(SCOPE, [task('task-1', { title: '匹配任务' })])

    const built = buildLocalCalendarGroups(
      SCOPE,
      params('匹配任务'),
      [],
      false,
      { cachedNotes: 0, pendingNotes: 0, fields: [] },
    )

    expect(built.groups.map((group) => group.domain)).toEqual(['note', 'task', 'event'])
    expect(built.groups.find((group) => group.domain === 'note')?.failure).toMatchObject({
      code: 'OFFLINE_CACHE_UNAVAILABLE',
      retryable: false,
    })
    expect(built.groups.find((group) => group.domain === 'event')?.failure).toMatchObject({
      code: 'OFFLINE_CACHE_UNAVAILABLE',
      retryable: false,
    })
    expect(built.localCache).toMatchObject({
      cachedTasks: 1,
      cachedEvents: 0,
      availableDomains: ['task'],
      unavailableDomains: ['note', 'event'],
    })
  })

  it('keeps a recurring event result keyed and linked to its exact occurrence', () => {
    const recurrenceId = '2026-12-02T10:00:00.0000000+00:00'
    replaceCachedEventWindow(SCOPE, 'recurring-window', [event('occurrence-row', {
      title: '系列发生项',
      location: '研究地点',
      recurrenceId,
      seriesMasterId: 'series-master',
      isException: true,
    })])

    const built = buildLocalCalendarGroups(
      SCOPE,
      params('研究地点', { scope: 'event' }),
      [],
      false,
      { cachedNotes: 0, pendingNotes: 0, fields: [] },
    )

    expect(built.items[0]).toMatchObject({
      id: 'series-master',
      url: `/calendar?event=series-master&occurrence=${encodeURIComponent(recurrenceId)}`,
      eventOccurrence: {
        eventId: 'series-master',
        recurrenceId,
        seriesMasterId: 'series-master',
      },
      matchedFields: ['location'],
    })
  })

  it('removes deleted tasks and a deleted recurring occurrence from the offline cache', () => {
    cacheTasks(SCOPE, [task('deleted-task', { title: '待删除任务词' })])
    const recurrenceId = '2026-12-02T10:00:00.0000000+00:00'
    const otherRecurrenceId = '2026-12-09T10:00:00.0000000+00:00'
    replaceCachedEventWindow(SCOPE, 'series-window', [
      event('series-master', {
        title: '重复事项词',
        isSeriesMaster: true,
        rRule: 'FREQ=WEEKLY',
        dtStart: recurrenceId,
      }),
      event('series-occurrence-two', {
        title: '重复事项词',
        seriesMasterId: 'series-master',
        recurrenceId: otherRecurrenceId,
        isException: true,
        dtStart: otherRecurrenceId,
      }),
    ])

    removeCachedTasks(SCOPE, ['deleted-task'])
    removeCachedEvents(SCOPE, {
      id: 'series-master',
      scope: { scope: 'this', recurrenceId },
    })

    const built = buildLocalCalendarGroups(
      SCOPE,
      params('待删除任务词 重复事项词', { scope: 'event', match: 'any' }),
      [],
      false,
      { cachedNotes: 0, pendingNotes: 0, fields: [] },
    )
    expect(built.items.map((item) => item.eventOccurrence?.recurrenceId))
      .toEqual([otherRecurrenceId])
    expect(built.items[0]?.eventOccurrence?.eventId).toBe('series-master')
    expect(readCachedCalendarCounts(SCOPE).tasks).toBe(0)
  })

  it('assigns the master event start as offline occurrence identity when no expanded row was cached', () => {
    const occurrenceStart = '2026-12-02T10:00:00.0000000+00:00'
    replaceCachedEventWindow(SCOPE, 'master-only', [event('series-master', {
      title: '周期标题',
      rRule: 'FREQ=WEEKLY',
      isSeriesMaster: true,
      dtStart: occurrenceStart,
    })])

    const built = buildLocalCalendarGroups(
      SCOPE,
      params('周期标题', { scope: 'event' }),
      [],
      false,
      { cachedNotes: 0, pendingNotes: 0, fields: [] },
    )

    expect(built.items[0]).toMatchObject({
      id: 'series-master',
      eventOccurrence: {
        eventId: 'series-master',
        recurrenceId: occurrenceStart,
        seriesMasterId: 'series-master',
      },
      url: `/calendar?event=series-master&occurrence=${encodeURIComponent(occurrenceStart)}`,
    })
  })
})
