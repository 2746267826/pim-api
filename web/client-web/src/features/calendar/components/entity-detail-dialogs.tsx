import { type ReactNode, useEffect, useState } from 'react'
import { CalendarClock, Pause, Pencil, Play, Square, Timer } from 'lucide-react'
import {
  Button,
  Dialog,
  DialogBody,
  DialogContent,
  DialogHeader,
  InlineAlert,
  StatusBadge,
} from '@/components/ui'
import { formatTime, durationToMinutes, formatDuration } from '@/lib/datetime'
import { htmlToPlainText } from '@/lib/text'
import { cn } from '@/lib/utils'
import { TASK_STATUS, TASK_STATUS_LABEL } from '../types'
import {
  useTaskChecklist,
  useTaskSegments,
  useTaskTimer,
  useTaskTimerActions,
} from '../queries'
import { currentRunSeconds, formatClock, runningSegment } from '../timer'
import type { EventResponse, TaskResponse } from '../types'
import { readEventRrule } from '../rrule'
import { DueText } from './due-text'
import { CALENDAR_DISPLAY_TIME_ZONE } from '../event-timezone'

/*
 * 日程 / 任务详情弹窗（先看后改）：
 * 点击卡片不再直接进入编辑，而是先展示全部字段的只读视图，用户确认后再点「编辑」。
 * 字段清单对齐编辑表单（规格 02 §calendar：事件卡徽标位含闲忙/地点/来源/描述/重复/重要/提醒）。
 */

/* ── 通用行 ─────────────────────────────────────────────────── */

function Row({
  label,
  children,
  searchField,
  searchIndex,
  searchSourceId,
  searchTarget = false,
}: {
  label: string
  children: ReactNode
  searchField?: string
  searchIndex?: number | null
  searchSourceId?: string | null
  searchTarget?: boolean
}) {
  if (children == null || children === '' || children === false) return null
  return (
    <div
      data-search-field={searchField}
      data-search-index={searchIndex ?? undefined}
      data-search-source-id={searchSourceId ?? undefined}
      tabIndex={searchTarget ? -1 : undefined}
      className={cn(
        'flex gap-3 border-b border-divider py-2 last:border-b-0',
        searchTarget && 'rounded-sm bg-primary/10 ring-1 ring-primary/40',
      )}
    >
      <span className="w-20 shrink-0 pt-0.5 text-xs text-text-3">{label}</span>
      <span className="min-w-0 flex-1 text-[13px] break-words text-text-1">{children}</span>
    </div>
  )
}

function useSearchFieldFocus(
  domain: 'event' | 'task',
  entityId: string | null,
  field: string | null | undefined,
  index: number | null | undefined,
  focusRevision?: number,
  sourceId?: string | null,
) {
  const targetField = domain === 'event' && field === 'recurrence' ? 'occurrence' : field

  useEffect(() => {
    if (!entityId || !targetField) return
    const detail = [...document.querySelectorAll<HTMLElement>('[data-search-detail]')]
      .find((element) => element.dataset.searchDetail === domain)
    if (!detail) return
    const candidates = [...detail.querySelectorAll<HTMLElement>('[data-search-field]')]
      .filter((element) => element.dataset.searchField === targetField)
    const target = sourceId
      ? candidates.find((element) => element.dataset.searchSourceId === sourceId)
        ?? candidates.find((element) => element.dataset.searchIndex == null &&
          element.dataset.searchSourceId == null)
      : index == null
        ? candidates.find((element) => element.dataset.searchIndex == null) ?? candidates[0]
        : candidates.find((element) => element.dataset.searchIndex === String(index)) ?? candidates[0]
    if (!target) return
    target.scrollIntoView?.({ block: 'center', behavior: 'smooth' })
    target.focus({ preventScroll: true })
  }, [domain, entityId, focusRevision, index, sourceId, targetField])

  return (searchField: string, searchIndex?: number | null, searchSourceId?: string | null) =>
    targetField === searchField
    && (sourceId
      ? searchSourceId === sourceId
      : index == null ? searchIndex == null : searchIndex === index)
}

function focusInitialSearchTarget(event: Event) {
  event.preventDefault()
  const content = event.currentTarget
  if (!(content instanceof HTMLElement)) return
  content.querySelector<HTMLElement>('[data-search-field][tabindex="-1"]')
    ?.focus({ preventScroll: true })
}

function compareChecklistIds(left: string, right: string): number {
  // Match the provider's .NET Guid.CompareTo ordering after SortOrder.
  const leftFirst = Number.parseInt(left.slice(0, 8), 16) | 0
  const rightFirst = Number.parseInt(right.slice(0, 8), 16) | 0
  if (leftFirst !== rightFirst) return leftFirst - rightFirst

  const leftSecond = Number.parseInt(left.slice(9, 13), 16) << 16 >> 16
  const rightSecond = Number.parseInt(right.slice(9, 13), 16) << 16 >> 16
  if (leftSecond !== rightSecond) return leftSecond - rightSecond

  const leftThird = Number.parseInt(left.slice(14, 18), 16) << 16 >> 16
  const rightThird = Number.parseInt(right.slice(14, 18), 16) << 16 >> 16
  if (leftThird !== rightThird) return leftThird - rightThird

  const leftTail = left.slice(19).replaceAll('-', '')
  const rightTail = right.slice(19).replaceAll('-', '')
  for (let offset = 0; offset < leftTail.length; offset += 2) {
    const difference = Number.parseInt(leftTail.slice(offset, offset + 2), 16)
      - Number.parseInt(rightTail.slice(offset, offset + 2), 16)
    if (difference !== 0) return difference
  }
  return 0
}

/** 空值占位（用于「必须可见但可能为空」的字段） */
function Empty() {
  return <span className="text-text-4">—</span>
}

/* ── 常量映射 ───────────────────────────────────────────────── */

const SHOW_AS_LABEL: Record<string, string> = {
  free: '空闲',
  tentative: '暂定',
  busy: '忙碌',
  oof: '外出',
  workingElsewhere: '异地工作',
  unknown: '未知',
}

const IMPORTANCE_LABEL: Record<string, string> = {
  low: '低',
  normal: '普通',
  high: '高',
}

const SENSITIVITY_LABEL: Record<string, string> = {
  normal: '普通',
  personal: '个人',
  private: '私密',
  confidential: '机密',
}

const STATUS_LABEL: Record<string, string> = {
  CONFIRMED: '已确认',
  TENTATIVE: '暂定',
  CANCELLED: '已取消',
}

const PRIORITY_LABEL: Record<number, string> = {
  1: '最低',
  3: '低',
  5: '普通',
  7: '高',
  9: '最高',
}

/** 重复规则的可读摘要（仅常见 FREQ/INTERVAL/COUNT/UNTIL 组合） */
export function formatRrule(rrule: string | null | undefined): string | null {
  if (!rrule) return null
  const freq = /FREQ=([A-Z]+)/.exec(rrule)?.[1]
  const interval = Number(/INTERVAL=(\d+)/.exec(rrule)?.[1] ?? 1)
  const count = /COUNT=(\d+)/.exec(rrule)?.[1]
  const until = /UNTIL=([0-9TZ]+)/.exec(rrule)?.[1]
  const freqLabel: Record<string, string> = {
    DAILY: '天',
    WEEKLY: '周',
    MONTHLY: '月',
    YEARLY: '年',
  }
  const byDay = /BYDAY=([A-Z,]+)/.exec(rrule)?.[1]
  const DAY_LABEL: Record<string, string> = {
    MO: '一', TU: '二', WE: '三', TH: '四', FR: '五', SA: '六', SU: '日',
  }
  if (!freq || !freqLabel[freq]) return rrule
  let text = interval > 1 ? `每 ${interval} ${freqLabel[freq]}` : `每${freqLabel[freq]}`
  if (byDay) {
    text += ` 周${byDay.split(',').map((d) => DAY_LABEL[d] ?? d).join('、')}`
  }
  if (count) text += `，共 ${count} 次`
  else if (until) text += `，至 ${until.slice(0, 10)}`
  return text
}

/* ── 日程详情 ───────────────────────────────────────────────── */

export function EventDetailDialog({
  event,
  calendarName,
  searchField,
  searchIndex,
  searchSourceId,
  onClose,
  onEdit,
}: {
  event: EventResponse | null
  calendarName?: string
  searchField?: string | null
  searchIndex?: number | null
  searchSourceId?: string | null
  onClose: () => void
  onEdit: (event: EventResponse) => void
}) {
  const isSearchTarget = useSearchFieldFocus(
    'event', event?.id ?? null, searchField, searchIndex, undefined, searchSourceId,
  )
  if (!event) return null
  const durationMin =
    event.dtStart && event.dtEnd
      ? Math.max(0, Math.round((new Date(event.dtEnd).getTime() - new Date(event.dtStart).getTime()) / 60_000))
      : null
  const attendees = event.attendees ?? []

  return (
    <Dialog open onOpenChange={(o) => !o && onClose()}>
      <DialogContent
        className="max-w-[600px]"
        onOpenAutoFocus={searchField ? focusInitialSearchTarget : undefined}
      >
        <DialogHeader title="日程详情" description={calendarName} />
        <DialogBody data-search-detail="event" className="max-h-[62dvh] overflow-y-auto">
          {/* 标题与状态 */}
          <div className="mb-1 flex flex-wrap items-center gap-2">
            <h3
              data-search-field="title"
              tabIndex={isSearchTarget('title') ? -1 : undefined}
              className={cn(
                'text-[15px] font-semibold',
                event.isCancelled ? 'text-text-4 line-through' : 'text-text-1',
                isSearchTarget('title') && 'rounded-sm bg-primary/10 ring-1 ring-primary/40',
              )}
            >
              {event.title}
            </h3>
            <StatusBadge tone={event.isCancelled ? 'neutral' : event.status === 'CONFIRMED' ? 'ok' : 'warn'} dot={false}>
              {STATUS_LABEL[event.status] ?? event.status}
            </StatusBadge>
            {event.isSeriesMaster && <StatusBadge tone="info" dot={false}>重复系列</StatusBadge>}
            {event.isException && <StatusBadge tone="warn" dot={false}>例外</StatusBadge>}
            {event.source === 'outlook' && <StatusBadge tone="info" dot={false}>Outlook</StatusBadge>}
          </div>

          <div className="mt-2">
            {event.isAllDay ? (
              <Row label="事件当地日期" searchField="occurrence" searchTarget={isSearchTarget('occurrence')}>
                {event.allDayStartDate && event.allDayEndDateExclusive
                  ? `${event.allDayStartDate} 至 ${event.allDayEndDateExclusive}（结束日期不含）· 全天`
                  : '全天日期未知；未从绝对时刻推断'}
              </Row>
            ) : (
              <>
                <Row label="事件当地时间" searchField="occurrence" searchTarget={isSearchTarget('occurrence')}>
                  {event.timeZoneResolution === 'resolved' && event.timeZoneId && event.localStart && event.localEnd
                    ? `${event.timeZoneId} · ${event.localStart.replace('T', ' ')}–${event.localEnd.replace('T', ' ')}`
                    : `时区未知；按 ${event.displayTimeZoneId ?? CALENDAR_DISPLAY_TIME_ZONE} 显示 ${event.displayLocalStart?.replace('T', ' ') ?? '—'}–${event.displayLocalEnd?.replace('T', ' ') ?? '—'}`}
                </Row>
                <Row label="北京时间">
                  {event.displayLocalStart && event.displayLocalEnd
                    ? `${event.displayLocalStart.replace('T', ' ')}–${event.displayLocalEnd.replace('T', ' ')}`
                    : <Empty />}
                </Row>
              </>
            )}
            <Row label="绝对时刻" searchField="occurrence" searchTarget={isSearchTarget('occurrence')}>
              {event.dtStart} – {event.dtEnd}
            </Row>
            <Row label="时区判定">
              {event.timeZoneResolution === 'resolved'
                ? '已解析'
                : event.timeZoneResolution === 'sourceOnly'
                  ? '仅保留来源值，无法映射'
                  : '时区未知'}
            </Row>
            <Row label="时区来源">
              {[event.timeZoneId && `IANA：${event.timeZoneId}`, event.sourceTimeZoneId && `原始来源：${event.sourceTimeZoneId}`]
                .filter(Boolean).join(' · ') || <Empty />}
            </Row>
            <Row label="时长">
              {durationMin != null ? formatDuration(durationMin * 60) : <Empty />}
            </Row>
            <Row label="日历本">
              {calendarName ?? <Empty />}
            </Row>
            <Row label="地点" searchField="location" searchTarget={isSearchTarget('location')}>
              {event.location || <Empty />}
            </Row>
            <Row label="闲忙">{SHOW_AS_LABEL[event.showAs ?? ''] ?? event.showAs ?? <Empty />}</Row>
            <Row label="重要度">{IMPORTANCE_LABEL[event.importance ?? ''] ?? event.importance ?? <Empty />}</Row>
            <Row label="敏感度">{SENSITIVITY_LABEL[event.sensitivity ?? ''] ?? event.sensitivity ?? <Empty />}</Row>
            <Row label="重复" searchField="recurrence">
              {formatRrule(readEventRrule(event)) ?? <Empty />}
            </Row>
            <Row label="提醒">
              {event.isReminderOn ? (
                <span className="flex items-center gap-1.5">
                  <CalendarClock className="size-3.5 text-text-3" aria-hidden />
                  {event.reminderMinutesBeforeStart != null ? `提前 ${event.reminderMinutesBeforeStart} 分钟` : '已开启'}
                </span>
              ) : (
                <Empty />
              )}
            </Row>
            <Row label="分类">
              {event.categories && event.categories.length > 0 ? (
                <span className="flex flex-wrap gap-1">
                  {event.categories.map((c) => (
                    <span key={c} className="rounded-badge bg-surface-2 px-1.5 py-0.5 text-[11px] text-text-2">{c}</span>
                  ))}
                </span>
              ) : (
                <Empty />
              )}
            </Row>
            <Row label="组织者">
              {event.organizer ? [event.organizer.name, event.organizer.email].filter(Boolean).join(' · ') : <Empty />}
            </Row>
            <Row label="参会人" searchField="participants" searchTarget={isSearchTarget('participants')}>
              {attendees.length > 0 ? (
                <ul className="space-y-0.5">
                  {attendees.map((a, i) => (
                    <li key={i} className="truncate">
                      {[a.name, a.email].filter(Boolean).join(' · ')}
                      {a.type === 'optional' && <span className="ml-1 text-text-4">（可选）</span>}
                    </li>
                  ))}
                </ul>
              ) : (
                <Empty />
              )}
            </Row>
            <Row label="在线会议" searchField="meetingLink" searchTarget={isSearchTarget('meetingLink')}>
              {event.isOnlineMeeting ? (
                event.onlineMeetingUrl ? (
                  <a href={event.onlineMeetingUrl} target="_blank" rel="noreferrer" className="text-primary hover:underline">
                    {event.onlineMeetingProvider ?? '加入会议'}
                  </a>
                ) : (
                  event.onlineMeetingProvider ?? '是'
                )
              ) : (
                <Empty />
              )}
            </Row>
            <Row label="外部链接">
              {event.externalLink ? (
                <a href={event.externalLink} target="_blank" rel="noreferrer" className="break-all text-primary hover:underline">
                  {event.externalLink}
                </a>
              ) : (
                <Empty />
              )}
            </Row>
            <Row label="描述" searchField="description" searchTarget={isSearchTarget('description')}>
              {event.description ? (
                <span className="whitespace-pre-wrap">{htmlToPlainText(event.description)}</span>
              ) : (
                <Empty />
              )}
            </Row>
            <Row label="来源">{event.source === 'outlook' ? 'Outlook 同步' : '本地创建'}</Row>
            <Row label="UID">
              <span className="mono text-[11px] break-all text-text-3">{event.uid}</span>
            </Row>
          </div>
        </DialogBody>

        <div className="flex items-center gap-2 border-t border-divider px-4 py-3">
          <Button variant="ghost" size="sm" onClick={onClose}>关闭</Button>
          <Button
            variant="secondary"
            size="sm"
            className="ml-auto"
            onClick={() => onEdit(event)}
          >
            <Pencil className="size-3.5" aria-hidden /> 编辑
          </Button>
        </div>
      </DialogContent>
    </Dialog>
  )
}

/**
 * 详情弹窗内的计时区（pim-web#29）：与任务计时面板同一批 hooks 与服务端口径，
 * 仅提供开始/继续、暂停、结束与累计时长；逐段管理与计划段仍走既有计时面板。
 */
function TaskTimerSection({ taskId, readOnly = false }: { taskId: string; readOnly?: boolean }) {
  const segmentsQuery = useTaskSegments(taskId)
  const segments = segmentsQuery.data ?? []
  const running = runningSegment(segments)
  const timerQuery = useTaskTimer(taskId, running != null)
  const timer = timerQuery.data
  const actions = useTaskTimerActions()
  const [errorFor, setErrorFor] = useState<{ taskId: string; message: string } | null>(null)
  const error = errorFor?.taskId === taskId ? errorFor.message : null

  // 加载中/读取失败都算未知：既不把 0 当真实累计，也不允许凭空开段。
  // segments 与 timer 任一未读回都不能当「无开放段」处理 —— 否则服务端已有
  // 开放段时会放行重复开始；任一读取失败要显式提示，不能伪装成成功或 0。
  const segmentsUnread = segmentsQuery.isPending || segmentsQuery.isError
  const timerUnread = timerQuery.isPending || timerQuery.isError
  const dataUnread = segmentsUnread || timerUnread
  const queryError = timerQuery.isError || segmentsQuery.isError
  const queryErrorText = queryError
    ? (timerQuery.error ?? segmentsQuery.error) instanceof Error
      ? ((timerQuery.error ?? segmentsQuery.error) as Error).message
      : '计时数据暂不可用'
    : null

  async function act(run: () => Promise<unknown>) {
    setErrorFor(null)
    try {
      await run()
    } catch (err) {
      setErrorFor({ taskId, message: err instanceof Error ? err.message : '操作失败' })
    }
  }

  const busy = actions.start.isPending || actions.pause.isPending || actions.stop.isPending
  // 与计时面板一致：累计值以服务端为准，当前一轮由累计 − 已闭合段反推。
  // 本轮时长依赖完整段列表；段未读回时不显示，免得把整个累计误当成本轮。
  const totalSeconds = timer?.accumulatedSeconds ?? 0
  const currentRun = currentRunSeconds(segments, totalSeconds)

  return (
    <section aria-label="任务计时" className="mb-3 rounded-ctl border border-border bg-surface p-3">
      {(error || queryErrorText) && <InlineAlert tone="crit">{error ?? queryErrorText}</InlineAlert>}
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="min-w-0">
          <div className="flex items-center gap-1.5 text-[11px] text-text-3">
            <Timer className="size-3.5" aria-hidden />
            已累计实际执行（计划段不计）
          </div>
          <div className="tnum text-[22px] leading-tight font-semibold text-text-1">
            {dataUnread ? <span className="text-text-4">暂不可用</span> : formatClock(totalSeconds)}
          </div>
          {running && !dataUnread && <span className="tnum text-[11px] text-text-3">本轮 {formatClock(currentRun)}</span>}
        </div>
        {readOnly ? (
          <p className="self-center text-[11px] text-text-4">已结束的任务不可再计时</p>
        ) : (
          <div className="flex flex-wrap items-center gap-1.5">
            <Button
              variant="primary"
              size="sm"
              disabled={dataUnread || busy || running != null}
              loading={actions.start.isPending}
              onClick={() => void act(() => actions.start.mutateAsync(taskId))}
            >
              <Play className="size-3.5" aria-hidden /> {segments.length > 0 ? '继续计时' : '开始计时'}
            </Button>
            <Button
              variant="secondary"
              size="sm"
              disabled={dataUnread || busy || running == null}
              loading={actions.pause.isPending}
              onClick={() => void act(() => actions.pause.mutateAsync(taskId))}
            >
              <Pause className="size-3.5" aria-hidden /> 暂停
            </Button>
            <Button
              variant="secondary"
              size="sm"
              disabled={dataUnread || busy || running == null}
              loading={actions.stop.isPending}
              onClick={() => void act(() => actions.stop.mutateAsync(taskId))}
            >
              <Square className="size-3.5" aria-hidden /> 结束
            </Button>
          </div>
        )}
      </div>
    </section>
  )
}

/* ── 任务详情 ───────────────────────────────────────────────── */

export function TaskDetailDialog({
  task,
  taskBookName,
  searchField,
  searchIndex,
  searchSourceId,
  onClose,
  onEdit,
}: {
  task: TaskResponse | null
  taskBookName?: string
  searchField?: string | null
  searchIndex?: number | null
  searchSourceId?: string | null
  onClose: () => void
  onEdit: (task: TaskResponse) => void
}) {
  const checklistQuery = useTaskChecklist(task?.id ?? null, searchField === 'checklist')
  const checklist = [...(checklistQuery.data ?? task?.checklistItems ?? [])]
    .sort((left, right) =>
      left.sortOrder - right.sortOrder || compareChecklistIds(left.id, right.id),
    )
  const checklistTargetMissing = searchField === 'checklist'
    && (searchSourceId
      ? !checklist.some((item) => item.id === searchSourceId)
      : searchIndex != null && !checklist.some((_, index) => index + 1 === searchIndex))
  const isSearchTarget = useSearchFieldFocus(
    'task', task?.id ?? null, searchField, searchIndex, checklistQuery.dataUpdatedAt,
    searchSourceId,
  )
  if (!task) return null
  const done = task.status === TASK_STATUS.completed || task.status === TASK_STATUS.cancelled
  const doneCount = checklist.filter((c) => c.isDone).length

  return (
    <Dialog open onOpenChange={(o) => !o && onClose()}>
      <DialogContent
        className="max-w-[600px]"
        onOpenAutoFocus={searchField ? focusInitialSearchTarget : undefined}
      >
        <DialogHeader title="任务详情" description={taskBookName} />
        <DialogBody data-search-detail="task" className="max-h-[62dvh] overflow-y-auto">
          <div className="mb-1 flex flex-wrap items-center gap-2">
            <h3
              data-search-field="title"
              tabIndex={isSearchTarget('title') ? -1 : undefined}
              className={cn(
                'text-[15px] font-semibold',
                task.status === TASK_STATUS.completed ? 'text-text-4 line-through' : 'text-text-1',
                isSearchTarget('title') && 'rounded-sm bg-primary/10 ring-1 ring-primary/40',
              )}
            >
              {task.title}
            </h3>
            <StatusBadge
              tone={
                // 回退到既有口径（工单未要求圆点，且「进行中」不能与「已完成」同色）：
                // 完成=绿、取消=灰、其余（含进行中）=蓝
                task.status === TASK_STATUS.completed
                  ? 'ok'
                  : task.status === TASK_STATUS.cancelled
                    ? 'neutral'
                    : 'info'
              }
              dot={false}
            >
              {TASK_STATUS_LABEL[task.status] ?? task.status}
            </StatusBadge>
            {task.isInbox && <StatusBadge tone="warn" dot={false}>收集箱</StatusBadge>}
          </div>

          <div className="mt-2">
            <TaskTimerSection taskId={task.id} readOnly={done} />
            <Row label="状态">{TASK_STATUS_LABEL[task.status] ?? task.status}</Row>
            <Row label="优先级">{PRIORITY_LABEL[task.priority] ?? String(task.priority)}</Row>
            <Row label="完成度">{task.percentComplete}%</Row>
            <Row label="任务本" searchField="taskBook" searchTarget={isSearchTarget('taskBook')}>
              {taskBookName ?? <Empty />}
            </Row>
            <Row label="截止" searchField="due" searchTarget={isSearchTarget('due')}>
              {task.due ? <DueText due={task.due} inactive={done} /> : <Empty />}
            </Row>
            <Row label="计划开始" searchField="schedule" searchTarget={isSearchTarget('schedule')}>
              {task.dtStart ? formatTime(task.dtStart) : <Empty />}
            </Row>
            <Row label="计划结束" searchField="schedule" searchTarget={isSearchTarget('schedule')}>
              {task.plannedEnd ? formatTime(task.plannedEnd) : <Empty />}
            </Row>
            <Row label="预计时长">
              {task.estimatedDuration ? formatDuration((durationToMinutes(task.estimatedDuration) ?? 0) * 60) : <Empty />}
            </Row>
            <Row label="最小时段">
              {task.minimumSegment ? formatDuration((durationToMinutes(task.minimumSegment) ?? 0) * 60) : <Empty />}
            </Row>
            <Row
              label="清单"
              searchField="checklist"
              searchTarget={isSearchTarget('checklist') || checklistTargetMissing}
            >
              {checklist.length > 0 ? (
                <ul className="space-y-0.5">
                  {checklist.map((c, index) => (
                    <li
                      key={c.id}
                      data-search-field="checklist"
                      data-search-index={index + 1}
                      data-search-source-id={c.id}
                      tabIndex={isSearchTarget('checklist', index + 1, c.id) ? -1 : undefined}
                      className={cn(
                        'flex items-start gap-1.5',
                        c.isDone && 'text-text-4 line-through',
                        isSearchTarget('checklist', index + 1, c.id) && 'rounded-sm bg-primary/10 ring-1 ring-primary/40',
                      )}
                    >
                      <span aria-hidden>{c.isDone ? '✓' : '○'}</span>
                      <span className="min-w-0 flex-1">{c.title}</span>
                    </li>
                  ))}
                  <li className="pt-0.5 text-[11px] text-text-4">已完成 {doneCount}/{checklist.length}</li>
                </ul>
              ) : (
                <Empty />
              )}
            </Row>
            <Row label="描述" searchField="description" searchTarget={isSearchTarget('description')}>
              {task.description ? (
                <span className="whitespace-pre-wrap">{htmlToPlainText(task.description)}</span>
              ) : (
                <Empty />
              )}
            </Row>
            <Row label="UID">
              <span className="mono text-[11px] break-all text-text-3">{task.uid}</span>
            </Row>
          </div>
        </DialogBody>

        <div className="flex items-center gap-2 border-t border-divider px-4 py-3">
          <Button variant="ghost" size="sm" onClick={onClose}>关闭</Button>
          <Button variant="secondary" size="sm" className="ml-auto" onClick={() => onEdit(task)}>
            <Pencil className="size-3.5" aria-hidden /> 编辑
          </Button>
        </div>
      </DialogContent>
    </Dialog>
  )
}
