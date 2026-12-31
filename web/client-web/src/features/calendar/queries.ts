import { type InfiniteData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { deferredIntervalMs, standardIntervalMs } from '@/lib/polling'
import { useApiBaseBinding } from '@/lib/use-api-base-binding'
import { resolveApiBaseBinding } from '@/lib/apiBase'
import { useAuth } from '@/features/auth/auth-context'
import { calendarsApi, checklistApi, domainProjectsApi, eventsApi, layersApi, remindersApi, reportsApi, segmentsApi, taskBooksApi, taskTimerApi, tasksApi } from './api'
import {
  cacheEvents,
  cacheTaskChecklistItem,
  cacheTaskBooks,
  cacheTaskChecklist,
  cacheTasks,
  removeCachedEvents,
  removeCachedTasks,
  replaceCachedEventWindow,
  replaceCachedTasks,
  removeCachedTaskChecklistItem,
  type LocalCalendarSearchScope,
} from '@/features/search/local-calendar-search'
import type { components } from '@/api/generated/calendar'
import type { PagedResult, TaskResponse, TasksPagedParams } from './types'
import { TASK_STATUS } from './types'

/* ── queryKey 工厂（CONVENTIONS §4：禁止散写字符串数组） ───── */

export const calendarKeys = {
  calendars: (kind?: string) => ['calendar', 'calendars', kind ?? 'all'] as const,
  taskBooks: ['calendar', 'task-books'] as const,
  events: (ownerId: string, serverBinding: string, start: string, end: string, calendarId?: string) =>
    ['calendar', 'events', 'window', ownerId, serverBinding, start, end, calendarId ?? 'all'] as const,
  eventDetail: (ownerId: string, serverBinding: string, eventId: string) =>
    ['calendar', 'events', 'detail', ownerId, serverBinding, eventId] as const,
  tasks: (params: TasksPagedParams) => ['calendar', 'tasks', 'paged', params] as const,
  taskDetail: (ownerId: string, serverBinding: string, taskId: string) =>
    ['calendar', 'tasks', 'detail', ownerId, serverBinding, taskId] as const,
  taskChecklist: (ownerId: string, serverBinding: string, taskId: string) =>
    ['calendar', 'tasks', 'checklist', ownerId, serverBinding, taskId] as const,
  tasksAll: ['calendar', 'tasks', 'all'] as const,
  layers: (start: string, end: string, layers: string, outlookOnly: boolean) =>
    ['calendar', 'layers', start, end, layers, outlookOnly] as const,
  segments: (taskId: string) => ['calendar', 'task-segments', taskId] as const,
  timer: (taskId: string) => ['calendar', 'task-timer', taskId] as const,
}

/** 今日页依赖日历数据：变更后一并失效 */
const DEPENDENT_PREFIXES = [['today']] as const

function useCalendarSearchScope(): LocalCalendarSearchScope {
  const { user } = useAuth()
  const serverBinding = resolveApiBaseBinding(useApiBaseBinding())
  return { ownerId: user?.id ?? '', serverBinding }
}

function refreshGlobalSearch() {
  window.dispatchEvent(new Event('pim:global-search:refresh'))
}

function invalidateCalendar(qc: ReturnType<typeof useQueryClient>, extra: readonly (readonly string[])[] = []) {
  for (const key of [
    calendarKeys.calendars(),
    calendarKeys.taskBooks,
    calendarKeys.tasksAll,
    ['calendar', 'events'],
    ['calendar', 'events', 'detail'],
    ['calendar', 'tasks', 'paged'],
    ['calendar', 'tasks', 'detail'],
    ['calendar', 'tasks', 'checklist'],
    ['calendar', 'layers'],
    ['calendar', 'task-segments'],
    ['calendar', 'task-timer'],
    ...DEPENDENT_PREFIXES,
    ...extra,
  ]) {
    void qc.invalidateQueries({ queryKey: [...key] })
  }
  refreshGlobalSearch()
}

/* ── 查询 hooks ───────────────────────────────────────────── */

export function useCalendars(kind?: 'calendar' | 'task') {
  return useQuery({
    queryKey: calendarKeys.calendars(kind),
    queryFn: () => calendarsApi.list(kind),
  })
}

export function useTaskBooks() {
  const scope = useCalendarSearchScope()
  return useQuery({
    queryKey: [...calendarKeys.taskBooks, scope.ownerId, scope.serverBinding],
    queryFn: async () => {
      const taskBooks = await taskBooksApi.list()
      cacheTaskBooks(scope, taskBooks)
      return taskBooks
    },
    staleTime: 60_000,
  })
}

/** 网格需要整个窗口。等所有页到齐再替换缓存，避免切换日期后显示旧窗口的尾页。 */
export function useEvents(start: string, end: string, enabled = true, calendarId?: string) {
  const scope = useCalendarSearchScope()
  return useQuery({
    queryKey: calendarKeys.events(scope.ownerId, scope.serverBinding, start, end, calendarId),
    queryFn: async ({ signal }) => {
      const params = { start, end, calendarId, pageSize: 100 }
      const first = await eventsApi.listPaged({ ...params, page: 1 }, { signal })
      const items = [...first.items]
      for (let page = 2; page <= first.totalPages; page++) {
        const next = await eventsApi.listPaged({ ...params, page }, { signal })
        if (next.page !== page || next.totalCount !== first.totalCount || next.totalPages !== first.totalPages)
          throw new Error('加载期间日程有变化，请刷新日历。')
        items.push(...next.items)
      }
      if (items.length !== first.totalCount || new Set(items.map((event) => event.id)).size !== items.length)
        throw new Error('日程分页结果不完整，请刷新日历。')
      replaceCachedEventWindow(scope, `${start}|${end}|${calendarId ?? 'all'}`, items)
      return { items, totalCount: first.totalCount }
    },
    enabled: enabled && scope.ownerId.length > 0,
    refetchInterval: () => deferredIntervalMs(),
  })
}

export function useEventDetail(eventId: string | null, occurrenceId: string | null = null) {
  const scope = useCalendarSearchScope()
  return useQuery({
    queryKey: [...calendarKeys.eventDetail(scope.ownerId, scope.serverBinding, eventId ?? ''), occurrenceId ?? 'series'],
    queryFn: async ({ signal }) => {
      const event = await eventsApi.get(eventId!, { signal }, occurrenceId ?? undefined)
      cacheEvents(scope, [event])
      return event
    },
    enabled: scope.ownerId.length > 0 && eventId != null,
    retry: false,
  })
}

/** 连续列表在服务端按日历本筛选后分页，首屏和后续页使用同一窗口。 */
export function useEventsInfinite(start: string, end: string, enabled = true, calendarId?: string) {
  const scope = useCalendarSearchScope()
  return useInfiniteQuery({
    queryKey: [...calendarKeys.events(scope.ownerId, scope.serverBinding, start, end, calendarId), 'infinite'],
    queryFn: async ({ pageParam, signal }) => {
      const result = await eventsApi.listPaged(
        { start, end, calendarId, page: pageParam, pageSize: 100 }, { signal },
      )
      cacheEvents(scope, result.items)
      return result
    },
    initialPageParam: 1,
    getNextPageParam: (last) => last.page < last.totalPages ? last.page + 1 : undefined,
    enabled: enabled && scope.ownerId.length > 0,
  })
}

/** 收件箱侧板（旧版全量分支 + 客户端过滤；标准轮询） */
export function useInboxTasks() {
  const scope = useCalendarSearchScope()
  return useQuery({
    queryKey: [...calendarKeys.tasksAll, scope.ownerId, scope.serverBinding],
    queryFn: async () => {
      const tasks = await tasksApi.listAll()
      replaceCachedTasks(scope, tasks)
      return tasks
    },
    refetchInterval: () => standardIntervalMs(),
  })
}

export function useLayers(
  start: string,
  end: string,
  layers: string,
  outlookOnly: boolean,
  enabled = true,
) {
  return useQuery({
    queryKey: calendarKeys.layers(start, end, layers, outlookOnly),
    queryFn: () => layersApi.list({ start, end, layers, outlookOnly }),
    enabled,
    refetchInterval: () => deferredIntervalMs(),
  })
}

export function useTaskSegments(taskId: string | null) {
  return useQuery({
    queryKey: calendarKeys.segments(taskId ?? ''),
    queryFn: () => segmentsApi.list(taskId!),
    enabled: taskId != null,
  })
}

/**
 * 任务计时状态（工单 03 D2.1）。正在计时时按秒轮询，让「当前累计时长」自己走；
 * 没有在跑的段时停掉轮询（数据只在动作后变化）。
 */
export function useTaskTimer(taskId: string | null, running: boolean) {
  return useQuery({
    queryKey: calendarKeys.timer(taskId ?? ''),
    queryFn: () => taskTimerApi.state(taskId!),
    enabled: taskId != null,
    refetchInterval: running ? 1_000 : false,
  })
}

function useTaskListKey(
  params: TasksPagedParams,
  scope: LocalCalendarSearchScope,
  businessDay?: string,
) {
  return [...calendarKeys.tasks(params), scope.ownerId, scope.serverBinding, businessDay] as const
}

export function useTasksPaged(params: TasksPagedParams, businessDay?: string) {
  const scope = useCalendarSearchScope()
  return useQuery({
    queryKey: useTaskListKey(params, scope, businessDay),
    queryFn: async ({ signal }) => {
      const result = await tasksApi.listPaged(params, { signal })
      cacheTasks(scope, result.items)
      return result
    },
  })
}

function collectTaskPages({ pages }: InfiniteData<PagedResult<TaskResponse>>) {
  // 保留服务端顺序。翻页间数据变化导致 ID 重复时，用新值更新原位置。
  const byId = new Map<string, TaskResponse>()
  for (const page of pages) {
    for (const task of page.items) byId.set(task.id, task)
  }
  return { items: [...byId.values()], totalCount: pages.at(-1)?.totalCount ?? 0 }
}

export function useTasksInfinite(params: Omit<TasksPagedParams, 'page'>, businessDay?: string) {
  const scope = useCalendarSearchScope()
  const key = useTaskListKey(params, scope, businessDay)
  return useInfiniteQuery({
    queryKey: [...key, 'infinite'],
    queryFn: async ({ pageParam, signal }) => {
      const result = await tasksApi.listPaged({ ...params, page: pageParam }, { signal })
      cacheTasks(scope, result.items)
      return result
    },
    initialPageParam: 1,
    getNextPageParam: (last) => last.page * last.pageSize < last.totalCount ? last.page + 1 : undefined,
    select: collectTaskPages,
    // 切换条件时丢弃旧范围，详情和编辑弹窗持续挂载当前列表。
    gcTime: 0,
  })
}

export function useTaskDetail(taskId: string | null) {
  const scope = useCalendarSearchScope()
  return useQuery({
    queryKey: calendarKeys.taskDetail(scope.ownerId, scope.serverBinding, taskId ?? ''),
    queryFn: async ({ signal }) => {
      const task = await tasksApi.get(taskId!, { signal })
      cacheTasks(scope, [task])
      return task
    },
    enabled: scope.ownerId.length > 0 && taskId != null,
    retry: false,
  })
}

export function useTaskChecklist(taskId: string | null, enabled = true) {
  const scope = useCalendarSearchScope()
  return useQuery({
    queryKey: calendarKeys.taskChecklist(scope.ownerId, scope.serverBinding, taskId ?? ''),
    queryFn: async ({ signal }) => {
      const checklist = await checklistApi.list(taskId!, { signal })
      cacheTaskChecklist(scope, taskId!, checklist)
      return checklist
    },
    enabled: enabled && scope.ownerId.length > 0 && taskId != null,
  })
}

/* ── 变更 hooks ───────────────────────────────────────────── */

export function useCreateCalendar() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: calendarsApi.create,
    onSuccess: () => invalidateCalendar(qc),
  })
}

export function useRenameCalendar() {
  const qc = useQueryClient()
  return useMutation({
    /* 契约 CreateCalendarRequest.name 必填（minLength 1）；调用方（日历本重命名）已保证非空 */
    mutationFn: ({ id, body }: { id: string; body: components['schemas']['CreateCalendarRequest'] }) =>
      calendarsApi.rename(id, body),
    onSuccess: () => invalidateCalendar(qc),
  })
}

export function useDeleteCalendar() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id }: { id: string }) => calendarsApi.remove(id),
    onSuccess: () => invalidateCalendar(qc),
  })
}

/**
 * 工单 04 E1.3：日历本静音策略批量设定。
 *
 * 一次调用改两类数据（该本默认 + 该本既有日程的显式值），因此日程列表也要一起失效。
 */
export function useSetCalendarMutePolicy() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, isMuted }: { id: string; isMuted: boolean }) =>
      calendarsApi.setMutePolicy(id, isMuted),
    onSuccess: () => invalidateCalendar(qc),
  })
}

export function useSaveEvent() {
  const qc = useQueryClient()
  const scope = useCalendarSearchScope()
  return useMutation({
    /* 请求体用契约类型而非 Record<string, unknown>：编译器才能校验必填集
     * （Create/Update 的 isAllDay 可空性不同，Create 可赋给 Update，故取 Create）。 */
    mutationFn: async (input: {
      id?: string
      body: components['schemas']['CreateEventRequest']
      scope?: { scope?: 'this' | 'series'; recurrenceId?: string; originalEventId?: string }
    }) => (input.id ? eventsApi.update(input.id, input.body, input.scope) : eventsApi.create(input.body)),
    onSuccess: (event, input) => {
      if (input.id !== undefined) {
        removeCachedEvents(scope, { id: input.id, scope: input.scope })
      }
      cacheEvents(scope, [event])
      invalidateCalendar(qc)
    },
  })
}

export function useDeleteEvent() {
  const qc = useQueryClient()
  const scope = useCalendarSearchScope()
  return useMutation({
    mutationFn: (input: {
      id: string
      scope?: { scope?: 'this' | 'series'; recurrenceId?: string; originalEventId?: string }
    }) => eventsApi.remove(input.id, input.scope),
    onSuccess: (_result, input) => {
      removeCachedEvents(scope, input)
      invalidateCalendar(qc)
    },
  })
}

export function useSaveTask() {
  const qc = useQueryClient()
  const scope = useCalendarSearchScope()
  return useMutation({
    mutationFn: async (input:
      | { id: string; body: components['schemas']['UpdateTaskRequest'] }
      | { id?: undefined; body: components['schemas']['CreateTaskRequest'] }
    ) => (input.id !== undefined ? tasksApi.update(input.id, input.body) : tasksApi.create(input.body)),
    onSuccess: (task) => {
      cacheTasks(scope, [task])
      invalidateCalendar(qc)
    },
  })
}

export function useDeleteTask() {
  const qc = useQueryClient()
  const scope = useCalendarSearchScope()
  return useMutation({
    mutationFn: (id: string) => tasksApi.remove(id),
    onSuccess: (_result, id) => {
      removeCachedTasks(scope, [id])
      invalidateCalendar(qc)
    },
  })
}

export function useBatchDeleteTasks() {
  const qc = useQueryClient()
  const scope = useCalendarSearchScope()
  return useMutation({
    mutationFn: (ids: string[]) => tasksApi.batchDelete(ids),
    onSuccess: (_result, ids) => {
      removeCachedTasks(scope, ids)
      invalidateCalendar(qc)
    },
  })
}

/** 拖放排期：成功后任务与图层全部失效 */
export function usePlanTask() {
  const qc = useQueryClient()
  const scope = useCalendarSearchScope()
  return useMutation({
    mutationFn: ({
      id,
      body,
    }: {
      id: string
      body: { plannedStart: string; plannedEnd?: string; estimatedDuration?: string }
    }) => tasksApi.plan(id, body),
    onSuccess: (task) => {
      cacheTasks(scope, [task])
      invalidateCalendar(qc)
    },
  })
}

/**
 * 完成状态切换：服务端任务更新是三态语义（字段缺失=保留原值，api#465），
 * 这里只发 status/percentComplete；快照里的 title/description/日期等不必回写，
 * 避免把缓存外的并发编辑覆盖成旧值。
 */
export function useToggleTaskComplete() {
  const qc = useQueryClient()
  const scope = useCalendarSearchScope()
  return useMutation({
    mutationFn: ({ task, completed }: { task: TaskResponse; completed: boolean }) =>
      tasksApi.update(task.id, {
        status: completed ? TASK_STATUS.completed : TASK_STATUS.needsAction,
        percentComplete: completed ? 100 : 0,
      }),
    onSuccess: (updated) => {
      cacheTasks(scope, [updated])
      invalidateCalendar(qc)
    },
  })
}

export function useChecklistMutations() {
  const qc = useQueryClient()
  const scope = useCalendarSearchScope()
  const invalidate = (taskId: string) => {
    void qc.invalidateQueries({
      queryKey: calendarKeys.taskChecklist(scope.ownerId, scope.serverBinding, taskId),
    })
    void qc.invalidateQueries({ queryKey: calendarKeys.segments(taskId) })
    refreshGlobalSearch()
  }
  return {
    add: useMutation({
      mutationFn: ({ taskId, body }: { taskId: string; body: { title: string; sortOrder?: number } }) =>
        checklistApi.add(taskId, body),
      onSuccess: (item, v) => {
        cacheTaskChecklistItem(scope, v.taskId, item)
        invalidate(v.taskId)
      },
    }),
    update: useMutation({
      mutationFn: ({ taskId, itemId, body }: { taskId: string; itemId: string; body: { title?: string; isDone?: boolean } }) =>
        checklistApi.update(taskId, itemId, body),
      onSuccess: (item, v) => {
        cacheTaskChecklistItem(scope, v.taskId, item)
        invalidate(v.taskId)
      },
    }),
    remove: useMutation({
      mutationFn: ({ taskId, itemId }: { taskId: string; itemId: string }) =>
        checklistApi.remove(taskId, itemId),
      onSuccess: (_result, v) => {
        removeCachedTaskChecklistItem(scope, v.taskId, v.itemId)
        invalidate(v.taskId)
      },
    }),
  }
}

export function useAddSegment() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({
      taskId,
      body,
    }: {
      taskId: string
      body: { startsAt: string; endsAt: string; status: string; source: string }
    }) => segmentsApi.add(taskId, body),
    onSuccess: () => invalidateCalendar(qc),
  })
}

/** 删除手工计划的时间段（工单 03 D2.2 补齐的 DELETE）。正在计时的段服务端会拒绝删除。 */
export function useDeleteSegment() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ taskId, segmentId }: { taskId: string; segmentId: string }) =>
      segmentsApi.remove(taskId, segmentId),
    onSuccess: () => invalidateCalendar(qc),
  })
}

/**
 * 计时动作（开始 / 暂停 / 结束）。
 * 计时段落落库后任务状态会跟着变成 IN-PROCESS，所以三个动作都做整片日历失效，
 * 让任务行上的状态徽标与列表同步刷新。
 */
export function useTaskTimerActions() {
  const qc = useQueryClient()
  const invalidate = () => invalidateCalendar(qc)
  return {
    start: useMutation({ mutationFn: (taskId: string) => taskTimerApi.start(taskId), onSuccess: invalidate }),
    pause: useMutation({ mutationFn: (taskId: string) => taskTimerApi.pause(taskId), onSuccess: invalidate }),
    stop: useMutation({ mutationFn: (taskId: string) => taskTimerApi.stop(taskId), onSuccess: invalidate }),
  }
}

/* ── P2：提醒 / 报告 / 习惯 / AI 建议 / Outlook / 数据中心 ── */

export const calendarExtraKeys = {
  reminders: ['calendar', 'reminders'] as const,
  reminderList: (ownerId: string, serverBinding: string) =>
    [...calendarExtraKeys.reminders, ownerId, serverBinding] as const,
  deliveryLog: (ownerId: string, serverBinding: string) =>
    [...calendarExtraKeys.reminderList(ownerId, serverBinding), 'delivery-log'] as const,
  reports: ['calendar', 'reports'] as const,
  domainProjects: ['calendar', 'domain-projects'] as const,
  habits: ['calendar', 'habits'] as const,
  aiSuggestions: ['calendar', 'ai-placeholders', 'suggested'] as const,
  outlookSettings: ['calendar', 'outlook', 'settings'] as const,
  outlookBatches: ['calendar', 'outlook', 'batches'] as const,
  dataCenterScope: (ownerId: string, serverBinding: string) =>
    ['calendar', 'data-center', ownerId, serverBinding] as const,
  dataCenter: (ownerId: string, serverBinding: string, params: Record<string, unknown>) =>
    [...calendarExtraKeys.dataCenterScope(ownerId, serverBinding), params] as const,
}

function useReminderSession() {
  const { user, browserSession } = useAuth()
  const enabled = user != null && browserSession != null
  return {
    ownerId: enabled ? user.id : '',
    server: browserSession?.server ?? '',
    enabled,
    options: { browserSession: browserSession ?? undefined },
  }
}

export function useReminders() {
  const { ownerId, server, enabled, options } = useReminderSession()
  return useQuery({
    queryKey: calendarExtraKeys.reminderList(ownerId, server),
    queryFn: ({ signal }) => remindersApi.list({ ...options, signal, cache: 'no-store' }),
    enabled,
    refetchOnMount: 'always',
    refetchInterval: () => standardIntervalMs(),
  })
}

export function useDeliveryLog(enabled: boolean) {
  const session = useReminderSession()
  return useQuery({
    queryKey: calendarExtraKeys.deliveryLog(session.ownerId, session.server),
    queryFn: ({ signal }) => remindersApi.deliveryLog({ ...session.options, signal, cache: 'no-store' }),
    enabled: enabled && session.enabled,
  })
}

export function useReports() {
  return useQuery({ queryKey: calendarExtraKeys.reports, queryFn: () => reportsApi.list() })
}

/** 项目报告项目选择（api#462）：真实项目列表；失败由页面明确呈现，不静默 */
export function useDomainProjects() {
  return useQuery({ queryKey: calendarExtraKeys.domainProjects, queryFn: () => domainProjectsApi.list() })
}

export function useHabits() {
  return useQuery({ queryKey: calendarExtraKeys.habits, queryFn: () => import('./api').then((m) => m.habitsApi.list()) })
}

export function useAiSuggestions() {
  return useQuery({
    queryKey: calendarExtraKeys.aiSuggestions,
    queryFn: () => import('./api').then((m) => m.aiPlaceholdersApi.list()),
    refetchInterval: () => standardIntervalMs(),
  })
}

export function useOutlookSettings() {
  return useQuery({
    queryKey: calendarExtraKeys.outlookSettings,
    queryFn: () => import('./api').then((m) => m.outlookApi.settings()),
    refetchInterval: () => standardIntervalMs(),
    meta: { silent: true },
  })
}

export function useAiActions() {
  const qc = useQueryClient()
  const invalidate = () => {
    void qc.invalidateQueries({ queryKey: ['calendar', 'ai-placeholders'] })
    void qc.invalidateQueries({ queryKey: ['today'] })
    void qc.invalidateQueries({ queryKey: ['operations', 'confirmations'] })
  }
  return {
    generate: useMutation({
      mutationFn: (horizonDays: number) => import('./api').then((m) => m.aiPlaceholdersApi.generate(horizonDays)),
      onSuccess: invalidate,
    }),
    confirm: useMutation({
      mutationFn: (id: string) => import('./api').then((m) => m.aiPlaceholdersApi.confirm(id)),
      onSuccess: invalidate,
    }),
    dismiss: useMutation({
      mutationFn: (id: string) => import('./api').then((m) => m.aiPlaceholdersApi.dismiss(id)),
      onSuccess: invalidate,
    }),
  }
}

export function useReminderActions() {
  const qc = useQueryClient()
  const { ownerId, server, enabled, options } = useReminderSession()
  const requestOptions = {
    ...options,
    assertActive: () => {
      if (!enabled) throw new DOMException('请求所属会话已结束', 'AbortError')
    },
  }
  const invalidate = () => {
    void qc.invalidateQueries({ queryKey: calendarExtraKeys.reminderList(ownerId, server) })
    void qc.invalidateQueries({ queryKey: ['today'] })
  }
  return {
    snooze: useMutation({
      mutationFn: ({ id, at }: { id: string; at?: string }) => remindersApi.snooze(id, at, requestOptions),
      onSuccess: invalidate,
    }),
    dismiss: useMutation({
      mutationFn: (id: string) => remindersApi.dismiss(id, requestOptions),
      onSuccess: invalidate,
    }),
    restore: useMutation({
      mutationFn: (id: string) => remindersApi.restore(id, requestOptions),
      onSuccess: invalidate,
    }),
    action: useMutation({
      mutationFn: ({ id, action }: { id: string; action: string }) => remindersApi.action(id, action, requestOptions),
      onSuccess: invalidate,
    }),
  }
}

export function useCreateHabit() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: { title: string; cadence?: string }) => import('./api').then((m) => m.habitsApi.create(body)),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['calendar', 'habits'] }),
  })
}

/*
 * 习惯管理（PR #356）：编辑 / 归档 / 删除。
 * 归档与删除都会让该习惯的 occurrence 从日历 habits 图层与今日分区消失，
 * 因此除 habits 列表外一并失效图层与今日聚合。
 */
export function useUpdateHabit() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ id, body }: { id: string; body: import('./types').UpdateHabitRequest }) =>
      import('./api').then((m) => m.habitsApi.update(id, body)),
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: ['calendar', 'habits'] })
      void qc.invalidateQueries({ queryKey: ['calendar', 'layers'] })
      void qc.invalidateQueries({ queryKey: ['today'] })
    },
  })
}

export function useArchiveHabit() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => import('./api').then((m) => m.habitsApi.archive(id)),
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: ['calendar', 'habits'] })
      void qc.invalidateQueries({ queryKey: ['calendar', 'layers'] })
      void qc.invalidateQueries({ queryKey: ['today'] })
    },
  })
}

export function useDeleteHabit() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => import('./api').then((m) => m.habitsApi.remove(id)),
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: ['calendar', 'habits'] })
      void qc.invalidateQueries({ queryKey: ['calendar', 'layers'] })
      void qc.invalidateQueries({ queryKey: ['today'] })
    },
  })
}

export function useGenerateReport() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: components['schemas']['GenerateReportRequest']) =>
      reportsApi.generate(body),
    onSuccess: (report) => {
      // 先把真实返回 upsert 进列表缓存：即使随后 refetch 失败，刚生成的报告也能打开
      qc.setQueryData<import('./types').ReportArtifact[]>(calendarExtraKeys.reports, (prev) => {
        const list = prev ?? []
        return [report, ...list.filter((r) => r.id !== report.id)]
      })
      void qc.invalidateQueries({ queryKey: ['calendar', 'reports'] })
    },
  })
}

export function useDataCenterQuery(
  ownerId: string,
  serverBinding: string,
  params: components['schemas']['DataCenterQueryRequest'],
  assertActive?: () => void,
) {
  return useQuery({
    queryKey: calendarExtraKeys.dataCenter(ownerId, serverBinding, params),
    queryFn: ({ signal }) =>
      import('./api').then((m) => m.dataCenterApi.query(params, { signal, assertActive })),
    enabled: Boolean(ownerId),
  })
}
