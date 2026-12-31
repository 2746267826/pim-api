import { apiDelete, apiGet, apiPost, apiPut, type FetchOptions } from '@/api/client'
import type { components } from '@/api/generated/calendar'
import { normalizeHabitCadence } from '@/lib/enums'
import type { PagedResult } from '@/api/types'
import type {
  CalendarBook,
  CalendarDeletePreview,
  CalendarMutePolicyResult,
  CalendarOperationResult,
  EventResponse,
  LayerItem,
  TaskBook,
  TaskChecklistItem,
  TaskExecutionSegment,
  TaskResponse,
  TaskTimerState,
  TasksPagedParams,
} from './types'

/* ── 日历本 / 任务本 ─────────────────────────────────────── */

export const calendarsApi = {
  list: (kind?: 'calendar' | 'task') =>
    apiGet<CalendarBook[]>(`/api/v1/calendar/calendars${kind ? `?kind=${kind}` : ''}`),
  create: (body: components['schemas']['CreateCalendarRequest']) =>
    apiPost<CalendarBook>('/api/v1/calendar/calendars', body),
  rename: (id: string, body: components['schemas']['CreateCalendarRequest']) =>
    apiPut<CalendarBook>(`/api/v1/calendar/calendars/${id}`, body),
  deletePreview: (id: string) =>
    apiPost<CalendarDeletePreview>(`/api/v1/calendar/calendars/${id}/delete-preview`, {}),
  remove: (id: string) => apiDelete<CalendarOperationResult>(`/api/v1/calendar/calendars/${id}`),
  /**
   * 工单 04 E1.3：把该日历本下的日程统一设为静音开/关 —— 服务端同时写该本默认，
   * 之后从 Outlook 同步进来的日程自动套用。只动 PIM 原生列，不写回 Outlook。
   */
  setMutePolicy: (id: string, isMuted: boolean) =>
    apiPut<CalendarMutePolicyResult>(`/api/v1/calendar/calendars/${id}/mute-policy`, { isMuted }),
}

export const taskBooksApi = {
  list: () => apiGet<TaskBook[]>('/api/v1/calendar/task-books'),
}

/** 项目报告的项目来源（api#462）：与任务本同源 /api/v1/calendar/projects */
export const domainProjectsApi = {
  list: () => apiGet<import('./types').DomainProject[]>('/api/v1/calendar/projects'),
}

/* ── 日程事件 ─────────────────────────────────────────────── */

export const eventsApi = {
  get: (id: string, options?: FetchOptions, occurrence?: string) => {
    const query = new URLSearchParams()
    if (occurrence) query.set('occurrence', occurrence)
    const queryString = query.toString()
    const suffix = queryString ? `?${queryString}` : ''
    return apiGet<EventResponse>(`/api/v1/calendar/events/${id}${suffix}`, options)
  },
  listPaged: (
    params: { start: string; end: string; calendarId?: string; page?: number; pageSize?: number },
    options?: FetchOptions,
  ) => {
    const q = new URLSearchParams({
      start: params.start,
      end: params.end,
      page: String(params.page ?? 1),
      pageSize: String(params.pageSize ?? 100),
    })
    if (params.calendarId) q.set('calendarId', params.calendarId)
    return apiGet<PagedResult<EventResponse>>(`/api/v1/calendar/events?${q}`, options)
  },
  create: (body: components['schemas']['CreateEventRequest']) =>
    apiPost<EventResponse>('/api/v1/calendar/events', body),
  update: (
    id: string,
    body: components['schemas']['UpdateEventRequest'],
    scope?: { scope?: 'this' | 'series'; recurrenceId?: string; originalEventId?: string },
  ) => {
    const q = new URLSearchParams()
    if (scope?.scope) q.set('scope', scope.scope)
    if (scope?.recurrenceId) q.set('recurrenceId', scope.recurrenceId)
    if (scope?.originalEventId) q.set('originalEventId', scope.originalEventId)
    const suffix = q.toString() ? `?${q}` : ''
    return apiPut<EventResponse>(`/api/v1/calendar/events/${id}${suffix}`, body)
  },
  remove: (
    id: string,
    scope?: { scope?: 'this' | 'series'; recurrenceId?: string; originalEventId?: string },
  ) => {
    const q = new URLSearchParams()
    if (scope?.scope) q.set('scope', scope.scope)
    if (scope?.recurrenceId) q.set('recurrenceId', scope.recurrenceId)
    if (scope?.originalEventId) q.set('originalEventId', scope.originalEventId)
    const suffix = q.toString() ? `?${q}` : ''
    return apiDelete<components['schemas']['OutlookWriteResult']>(
      `/api/v1/calendar/events/${id}${suffix}`,
    )
  },
  batchDelete: (ids: string[]) =>
    apiPost<CalendarOperationResult>('/api/v1/calendar/events/batch-delete', { ids }),
}

/* ── 任务 ─────────────────────────────────────────────────── */
/* 双态端点：带筛选/分页参数 → PagedResult；全缺省 → 旧版全量数组 */

function buildTasksQuery(params: TasksPagedParams): string {
  const q = new URLSearchParams()
  if (params.inbox !== undefined) q.set('inbox', String(params.inbox))
  if (params.search) q.set('search', params.search)
  if (params.calendarId) q.set('calendarId', params.calendarId)
  if (params.taskBookId) q.set('taskBookId', params.taskBookId)
  if (params.withoutTaskBook !== undefined) q.set('withoutTaskBook', String(params.withoutTaskBook))
  for (const status of params.status ?? []) q.append('status', status)
  if (params.priority !== undefined) q.set('priority', String(params.priority))
  if (params.plannedFrom) q.set('plannedFrom', params.plannedFrom)
  if (params.plannedTo) q.set('plannedTo', params.plannedTo)
  if (params.dueFrom) q.set('dueFrom', params.dueFrom)
  if (params.dueTo) q.set('dueTo', params.dueTo)
  if (params.dueToday !== undefined) q.set('dueToday', String(params.dueToday))
  if (params.plannedToday !== undefined) q.set('plannedToday', String(params.plannedToday))
  if (params.sortBy) q.set('sortBy', params.sortBy)
  if (params.page) q.set('page', String(params.page))
  if (params.pageSize) q.set('pageSize', String(params.pageSize))
  return q.toString()
}

export const tasksApi = {
  get: (id: string, options?: FetchOptions) =>
    apiGet<TaskResponse>(`/api/v1/calendar/tasks/${id}`, options),
  listPaged: (params: TasksPagedParams, options?: FetchOptions) => {
    const q = buildTasksQuery(params)
    return apiGet<PagedResult<TaskResponse>>(`/api/v1/calendar/tasks${q ? `?${q}` : ''}`, options)
  },
  /** 旧版全量（收件箱侧板用全量+客户端过滤） */
  listAll: (params: { inbox?: boolean } = {}) => {
    const q = params.inbox !== undefined ? `?inbox=${params.inbox}` : ''
    return apiGet<TaskResponse[]>(`/api/v1/calendar/tasks${q}`)
  },
  create: (body: components['schemas']['CreateTaskRequest']) =>
    apiPost<TaskResponse>('/api/v1/calendar/tasks', body),
  update: (id: string, body: components['schemas']['UpdateTaskRequest']) =>
    apiPut<TaskResponse>(`/api/v1/calendar/tasks/${id}`, body),
  remove: (id: string) =>
    apiDelete<CalendarOperationResult>(`/api/v1/calendar/tasks/${id}`),
  batchDelete: (ids: string[]) =>
    apiPost<CalendarOperationResult>('/api/v1/calendar/tasks/batch-delete', { ids }),
  /** 拖放排期（收件箱任务拖到日历时间槽） */
  plan: (id: string, body: components['schemas']['PlanTaskRequest']) =>
    apiPost<TaskResponse>(`/api/v1/calendar/tasks/${id}/plan`, body),
}

/* ── 任务清单 / 时间段 ────────────────────────────────────── */

export const checklistApi = {
  list: (taskId: string, options?: FetchOptions) =>
    apiGet<TaskChecklistItem[]>(`/api/v1/calendar/tasks/${taskId}/checklist`, options),
  add: (taskId: string, body: components['schemas']['AddTaskChecklistItemRequest']) =>
    apiPost<TaskChecklistItem>(`/api/v1/calendar/tasks/${taskId}/checklist`, body),
  update: (taskId: string, itemId: string, body: components['schemas']['UpdateTaskChecklistItemRequest']) =>
    apiPut<TaskChecklistItem>(`/api/v1/calendar/tasks/${taskId}/checklist/${itemId}`, body),
  remove: (taskId: string, itemId: string) =>
    apiDelete<string>(`/api/v1/calendar/tasks/${taskId}/checklist/${itemId}`),
}

export const segmentsApi = {
  list: (taskId: string) =>
    apiGet<TaskExecutionSegment[]>(`/api/v1/calendar/tasks/${taskId}/segments`),
  add: (taskId: string, body: components['schemas']['CreateTaskExecutionSegmentRequest']) =>
    apiPost<TaskExecutionSegment>(`/api/v1/calendar/tasks/${taskId}/segments`, body),
  /** 补上缺失的 DELETE（工单 03 D2.2）：只删段，不动任务 */
  remove: (taskId: string, segmentId: string) =>
    apiDelete<string>(`/api/v1/calendar/tasks/${taskId}/segments/${segmentId}`),
}

/**
 * 任务计时（工单 03 D2.1）：开始 / 暂停 / 结束 + 查询累计时长。
 * 服务端语义：开始新建一条「开放段」（endsAt = null），暂停/结束把它闭合；
 * 因此暂停区间不会被计入累计时长（暂停时没有开放段）。
 */
export const taskTimerApi = {
  state: (taskId: string) =>
    apiGet<TaskTimerState>(`/api/v1/calendar/tasks/${taskId}/timer`),
  start: (taskId: string) =>
    apiPost<TaskExecutionSegment>(`/api/v1/calendar/tasks/${taskId}/timer/start`, {}),
  pause: (taskId: string) =>
    apiPost<TaskExecutionSegment>(`/api/v1/calendar/tasks/${taskId}/timer/pause`, {}),
  stop: (taskId: string) =>
    apiPost<TaskExecutionSegment>(`/api/v1/calendar/tasks/${taskId}/timer/stop`, {}),
}

/* ── 图层（工作台/日历统一查询） ──────────────────────────── */

export const layersApi = {
  list: (params: {
    start: string
    end: string
    layers?: string
    outlookOnly?: boolean
  }) => {
    const q = new URLSearchParams({ start: params.start, end: params.end })
    if (params.layers) q.set('layers', params.layers)
    if (params.outlookOnly) q.set('outlookOnly', 'true')
    return apiGet<{ start: string; end: string; items: LayerItem[] }>(
      `/api/v1/calendar/layers?${q}`,
    )
  },
}

/* ── 排程引擎（收件箱"一键重排"：纯内存计算，返回建议槽位） ── */

export interface ScheduleSlot {
  taskId: string
  title: string
  start: string
  end: string
}

export const scheduleApi = {
  /** 排程引擎：响应 data 是 ScheduleSolution[]（数组，非对象） */
  run: (taskIds: string[]) =>
    apiPost<{ algorithmName: string; slots: ScheduleSlot[]; metrics: Record<string, unknown> }[]>(
      '/api/v1/calendar/schedule',
      { taskIds },
    ),
}

/* ── 提醒 ─────────────────────────────────────────────────── */

export const remindersApi = {
  list: (options?: FetchOptions) =>
    apiGet<import('./types').ReminderResponse[]>('/api/v1/calendar/reminders', options),
  snooze: (id: string, scheduledAt?: string, options?: FetchOptions) =>
    apiPost<import('./types').ReminderResponse>(
      `/api/v1/calendar/reminders/${id}/snooze${scheduledAt ? `?scheduledAt=${encodeURIComponent(scheduledAt)}` : ''}`,
      {},
      options,
    ),
  dismiss: (id: string, options?: FetchOptions) =>
    apiPost<import('./types').ReminderResponse>(`/api/v1/calendar/reminders/${id}/dismiss`, {}, options),
  restore: (id: string, options?: FetchOptions) =>
    apiPost<import('./types').ReminderResponse>(`/api/v1/calendar/reminders/${id}/restore`, {}, options),
  action: (id: string, action: string, options?: FetchOptions) =>
    apiPost<import('./types').ReminderActionResponse>(`/api/v1/calendar/reminders/${id}/actions/${action}`, {}, options),
  deliveryLog: (options?: FetchOptions) =>
    apiGet<import('./types').ReminderDelivery[]>('/api/v1/calendar/reminders/delivery-log', options),
}

/* ── 报告 ─────────────────────────────────────────────────── */

export const reportsApi = {
  list: () => apiGet<import('./types').ReportArtifact[]>('/api/v1/calendar/reports'),
  generate: (body: components['schemas']['GenerateReportRequest']) =>
    apiPost<import('./types').ReportArtifact>('/api/v1/calendar/reports/generate', body),
  requestSuggestionAction: (suggestionId: string) =>
    apiPost<unknown>(`/api/v1/calendar/reports/suggestions/${suggestionId}/request-action`, {}),
}

/* ── 习惯 ─────────────────────────────────────────────────── */

export const habitsApi = {
  list: async () => {
    const list = await apiGet<import('./types').HabitRoutine[]>('/api/v1/calendar/habits')
    // 后端 HabitCadence 按数字序列化（Daily=0/Weekly=1/Monthly=2/Custom=3），归一为字符串
    return list.map((h) => ({ ...h, cadence: normalizeHabitCadence(h.cadence) }))
  },
  get: async (id: string) => {
    const h = await apiGet<import('./types').HabitRoutine>(`/api/v1/calendar/habits/${id}`)
    return { ...h, cadence: normalizeHabitCadence(h.cadence) }
  },
  create: (body: components['schemas']['CreateHabitRequest']) =>
    apiPost<import('./types').HabitRoutine>('/api/v1/calendar/habits', body),
  /** 部分更新语义：null/缺省字段保持原值；description 空串=清空；ruleJson 空白=落 "{}" */
  update: (id: string, body: components['schemas']['UpdateHabitRequest']) =>
    apiPut<import('./types').HabitRoutine>(`/api/v1/calendar/habits/${id}`, body),
  /** 软删除（幂等）：历史 occurrence 一并软删，日历图层 habits 同步消失 */
  remove: (id: string) => apiDelete<{ id: string }>(`/api/v1/calendar/habits/${id}`),
  /** 归档：只改 status=Archived，历史 occurrence 保留可审计 */
  archive: (id: string) => apiPost<import('./types').HabitRoutine>(`/api/v1/calendar/habits/${id}/archive`, {}),
}

/* ── AI 排程建议（工作台） ─────────────────────────────────── */

export const aiPlaceholdersApi = {
  list: (status = 'Suggested') =>
    apiGet<import('./types').AiPlanPlaceholder[]>(`/api/v1/calendar/ai-placeholders?status=${status}`),
  generate: (horizonDays: number) =>
    apiPost<import('./types').GenerateAiPlanResponse>('/api/v1/calendar/ai-placeholders/generate', { horizonDays }),
  confirm: (id: string) => apiPost<unknown>(`/api/v1/calendar/ai-placeholders/${id}/confirm`, {}),
  dismiss: (id: string) =>
    apiPost<import('./types').AiPlanPlaceholder>(`/api/v1/calendar/ai-placeholders/${id}/dismiss`, {}),
}

/* ── Outlook 状态（工作台状态卡） ──────────────────────────── */

export const outlookApi = {
  settings: () => apiGet<import('./types').OutlookSettings>('/api/v1/calendar/outlook/settings'),
  batches: (page = 1, pageSize = 20) =>
    apiGet<{ items: import('./types').OutlookSyncBatch[]; total: number; page: number; pageSize: number }>(
      `/api/v1/calendar/outlook/sync/batches?page=${page}&pageSize=${pageSize}`,
    ),
}

/* ── 数据中心（跨对象治理） ───────────────────────────────── */

export const dataCenterApi = {
  query: (body: components['schemas']['DataCenterQueryRequest'], opts?: FetchOptions) =>
    apiPost<import('./types').DataCenterQueryResponse>('/api/v1/calendar/data-center/query', body, opts),
  auditExport: (params?: { start?: string; end?: string }, opts?: FetchOptions) => {
    const q = new URLSearchParams()
    if (params?.start) q.set('start', params.start)
    if (params?.end) q.set('end', params.end)
    return apiGet<{ fileName: string; contentType: string; content: string }>(
      `/api/v1/calendar/data-center/audit/export${q.toString() ? `?${q}` : ''}`,
      opts,
    )
  },
  restorePreview: (body: components['schemas']['DataCenterRestoreRequest'], opts?: FetchOptions) =>
    apiPost<import('./types').RestorePreviewResponse>('/api/v1/calendar/data-center/restore/preview', body, opts),
  batchPreview: (body: components['schemas']['DataCenterBatchOperationRequest']) =>
    apiPost<{
      riskLevel: string
      requiresStrictConfirmation: boolean
      summary: string
      affectedObjectTypes: string[]
      affectedCount: number
    }>('/api/v1/calendar/data-center/batch/preview', body),
}
