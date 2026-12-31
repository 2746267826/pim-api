/*
 * PW-19：calendar 域的契约形状测试（真实 method/path/query）。
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { clearTokens } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import { calendarsApi, checklistApi, eventsApi, tasksApi } from './api'
import { TASK_STATUS } from './types'

const BASE = 'https://192.0.2.10:5858'
let calls: { url: string; method: string; body: unknown }[] = []

function envelope(data: unknown): Response {
  return new Response(JSON.stringify({ code: 0, message: 'ok', data }), {
    status: 200,
    headers: { 'content-type': 'application/json' },
  })
}

beforeEach(() => {
  calls = []
  setApiBase(BASE)
  clearTokens()
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      calls.push({
        url: String(input),
        method: init?.method ?? 'GET',
        body: typeof init?.body === 'string' ? JSON.parse(init.body) : null,
      })
      return envelope({ items: [], totalCount: 0, id: 'x' })
    }),
  )
})

afterEach(() => {
  vi.unstubAllGlobals()
  setApiBase('')
  clearTokens()
})

describe('calendar 域真实请求形状', () => {
  it('calendarsApi.list：GET /api/v1/calendar/calendars，kind 走查询串', async () => {
    await calendarsApi.list('calendar')
    expect(calls.at(-1)!.url).toBe(`${BASE}/api/v1/calendar/calendars?kind=calendar`)
    await calendarsApi.list()
    expect(calls.at(-1)!.url).toBe(`${BASE}/api/v1/calendar/calendars`)
  })

  it('calendarsApi.setMutePolicy：PUT 到 /calendars/{id}/mute-policy，body 只有 isMuted', async () => {
    await calendarsApi.setMutePolicy('cal-9', false)
    const call = calls.at(-1)!
    expect(call.url).toBe(`${BASE}/api/v1/calendar/calendars/cal-9/mute-policy`)
    expect(call.method).toBe('PUT')
    expect(call.body).toEqual({ isMuted: false })
  })

  it('eventsApi.listPaged：必须带 start/end 与 page/pageSize', async () => {
    await eventsApi.listPaged({ start: '2026-10-01T00:00:00Z', end: '2026-10-02T00:00:00Z' })
    const q = new URL(calls.at(-1)!.url).searchParams
    expect(calls.at(-1)!.url.startsWith(`${BASE}/api/v1/calendar/events?`)).toBe(true)
    expect(q.get('start')).toBe('2026-10-01T00:00:00Z')
    expect(q.get('end')).toBe('2026-10-02T00:00:00Z')
    expect(q.get('page')).toBe('1')
    expect(q.get('pageSize')).toBe('100')
    expect(q.has('calendarId')).toBe(false)

    await eventsApi.listPaged({
      start: '2026-10-01T00:00:00Z', end: '2026-10-02T00:00:00Z', calendarId: 'cal-1', page: 6,
    })
    const filtered = new URL(calls.at(-1)!.url).searchParams
    expect(filtered.get('calendarId')).toBe('cal-1')
    expect(filtered.get('page')).toBe('6')
  })

  it('eventsApi.get / tasksApi.get：搜索深链接使用稳定的对象详情端点', async () => {
    await eventsApi.get('ev-1')
    expect(calls.at(-1)).toMatchObject({
      method: 'GET',
      url: `${BASE}/api/v1/calendar/events/ev-1`,
    })

    await tasksApi.get('task-1')
    expect(calls.at(-1)).toMatchObject({
      method: 'GET',
      url: `${BASE}/api/v1/calendar/tasks/task-1`,
    })
  })

  it('eventsApi.get：重复日程详情请求携带原始 occurrence 身份', async () => {
    const recurrenceId = '2026-12-02T10:00:00.0000000+00:00'
    await eventsApi.get('series-1', undefined, recurrenceId)
    const url = new URL(calls.at(-1)!.url)
    expect(url.pathname).toBe('/api/v1/calendar/events/series-1')
    expect(url.searchParams.get('occurrence')).toBe(recurrenceId)
  })

  it('checklistApi.list：读取任务详情的清单项', async () => {
    await checklistApi.list('task-1')
    expect(calls.at(-1)).toMatchObject({
      method: 'GET',
      url: `${BASE}/api/v1/calendar/tasks/task-1/checklist`,
    })
  })

  it('eventsApi.update：PUT 到带 id 的路径，scope 走查询串且正文是调用方对象', async () => {
    // 契约的 UpdateEventRequest 要求 title/calendarId/dtStart/dtEnd 必填，
    // 这里给一个契约合法的完整草稿，断言仍检查「正文原样透传」。
    const draft = {
      title: 'x',
      calendarId: '00000000-0000-0000-0000-0000000000aa',
      dtStart: '2026-10-01T00:00:00Z',
      dtEnd: '2026-10-01T01:00:00Z',
      description: null,
    }
    await eventsApi.update('ev-1', draft, { scope: 'series' })
    expect(calls.at(-1)).toMatchObject({
      method: 'PUT',
      url: `${BASE}/api/v1/calendar/events/ev-1?scope=series`,
      body: draft,
    })
  })

  it('eventsApi.remove：DELETE 到契约路径', async () => {
    await eventsApi.remove('ev-1')
    expect(calls.at(-1)).toMatchObject({
      method: 'DELETE',
      url: `${BASE}/api/v1/calendar/events/ev-1`,
    })
  })

  it('tasksApi.listPaged：多选状态展开为重复 status 参数，任务本与快捷筛选同传，空数组不发送状态', async () => {
    await tasksApi.listPaged({
      status: [TASK_STATUS.needsAction, TASK_STATUS.inProcess, TASK_STATUS.needsAction],
      taskBookId: 'book-1',
      inbox: true,
      page: 1,
      pageSize: 50,
    })
    const selected = new URL(calls.at(-1)!.url).searchParams
    expect(selected.getAll('status')).toEqual([
      TASK_STATUS.needsAction,
      TASK_STATUS.inProcess,
      TASK_STATUS.needsAction,
    ])
    expect(selected.get('taskBookId')).toBe('book-1')
    expect(selected.get('inbox')).toBe('true')
    expect(selected.get('page')).toBe('1')
    expect(selected.get('pageSize')).toBe('50')

    await tasksApi.listPaged({ status: [], page: 1 })
    const unfiltered = new URL(calls.at(-1)!.url).searchParams
    expect(unfiltered.has('status')).toBe(false)
    expect(unfiltered.get('page')).toBe('1')
  })

  it('任务列表同时传递标题、状态、未指定任务本、业务日、优先级和排序', async () => {
    await tasksApi.listPaged({
      search: 'A&B + C',
      status: [TASK_STATUS.needsAction, TASK_STATUS.inProcess],
      withoutTaskBook: true,
      dueToday: true,
      plannedToday: true,
      priority: 9,
      sortBy: 'priority',
      page: 3,
      pageSize: 50,
    })
    const url = new URL(calls.at(-1)!.url)
    expect(url.pathname).toBe('/api/v1/calendar/tasks')
    expect(url.searchParams.getAll('status')).toEqual(['NEEDS-ACTION', 'IN-PROCESS'])
    url.searchParams.delete('status')
    expect(Object.fromEntries(url.searchParams)).toEqual({
      search: 'A&B + C', withoutTaskBook: 'true', dueToday: 'true', plannedToday: 'true',
      priority: '9', sortBy: 'priority', page: '3', pageSize: '50',
    })
  })

  it('保留旧数组入口和显式时间范围，不向旧请求补排序或业务日条件', async () => {
    await tasksApi.listAll()
    expect(calls.at(-1)!.url).toBe(`${BASE}/api/v1/calendar/tasks`)
    await tasksApi.listAll({ inbox: false })
    expect(calls.at(-1)!.url).toBe(`${BASE}/api/v1/calendar/tasks?inbox=false`)
    const range = { plannedFrom: '2026-12-17T12:00:00Z', dueTo: '2026-12-18T12:00:00Z' }
    await tasksApi.listPaged({ ...range, calendarId: 'calendar-1', page: 2 })
    expect(Object.fromEntries(new URL(calls.at(-1)!.url).searchParams)).toEqual({
      ...range, calendarId: 'calendar-1', page: '2',
    })
  })
})
