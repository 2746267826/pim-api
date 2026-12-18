import { useEffect, useMemo, useRef, useState } from 'react'
import { useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import { Plus, Trash2 } from 'lucide-react'
import { ApiError, apiPost } from '@/api/client'
import type { components } from '@/api/generated/calendar'
import { isOutlookEvent, type CalendarBook, type EventResponse } from '../types'
import { isRepeatedEvent, readEventRrule } from '../rrule'
import { useDeleteEvent, useSaveEvent } from '../queries'
import { InlineAlert, Button, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, Input, Label, Segmented, Select, Switch, Textarea } from '@/components/ui'
import {
  addDateDays,
  CALENDAR_DISPLAY_TIME_ZONE,
  chooseWallTimeCandidate,
  findFoldChoice,
  formatAbsoluteInstant,
  formatInstantInZone,
  isValidTimeZoneId,
  offsetLabel,
  resolveWallTime,
} from '../event-timezone'

/** 与后端 CreateEventRequest 对齐的全部可写字段（05/calendar.md §日程事件） */
const schema = z.object({
  title: z.string().min(1, '请输入标题').max(255, '最多 255 字符'),
  calendarId: z.string().min(1, '请选择日历本'),
  isAllDay: z.boolean(),
  dtStart: z.string(),
  dtEnd: z.string(),
  allDayStartDate: z.string(),
  allDayEndDate: z.string(),
  timeZoneId: z.string().max(100, '时区不能超过 100 个字符'),
  location: z.string().max(500, '最多 500 字符'),
  description: z.string(),
  rrule: z.string(),
  // 提醒
  isReminderOn: z.boolean(),
  reminderMinutesBeforeStart: z.string(),
  // Outlook 统一字段
  showAs: z.enum(['', 'busy', 'free', 'tentative', 'oof', 'workingElsewhere']),
  importance: z.enum(['', 'low', 'normal', 'high']),
  sensitivity: z.enum(['', 'normal', 'personal', 'private', 'confidential']),
  categories: z.string(),
  /**
   * 工单 04：日程期间是否静音（三态）。
   * 'follow' = 未指定 → 生效值取所属日历本的默认静音；'mute' 静音；'unmute' 不静音。
   * 用非空值表示「未指定」：分段控件的空串等于「没选中」，会把三态压成两态。
   */
  isMuted: z.enum(['follow', 'mute', 'unmute']),
  // 联机会议
  isOnlineMeeting: z.boolean(),
  onlineMeetingProvider: z.string(),
  onlineMeetingUrl: z.string(),
  // 外部链接
  externalLink: z.string(),
  // 组织者
  organizerName: z.string(),
  organizerEmail: z.string(),
})

export interface EventEditorProps {
  open: boolean
  onOpenChange: (open: boolean) => void
  calendars: CalendarBook[]
  /** 新建：日历拖选预填的时段 */
  initial?: { start: Date; end: Date; allDay?: boolean } | null
  /** 编辑：事件对象 */
  event?: EventResponse | null
}

const RECURRENCE_OPTIONS = [
  { value: '', label: '不重复' },
  { value: 'FREQ=DAILY', label: '每天' },
  { value: 'FREQ=WEEKLY', label: '每周' },
  { value: 'FREQ=MONTHLY', label: '每月' },
] as const

const REMINDER_OPTIONS = [
  { value: '', label: '不提醒' },
  { value: '0', label: '准时' },
  { value: '5', label: '提前 5 分钟' },
  { value: '15', label: '提前 15 分钟' },
  { value: '30', label: '提前 30 分钟' },
  { value: '60', label: '提前 1 小时' },
  { value: '1440', label: '提前 1 天' },
]

/** 工单 04：三态静音选项（'' = 未指定，跟随日历本默认） */
const MUTE_OPTIONS = [
  { value: 'follow', label: '跟随默认', title: '未指定：生效值取所属日历本的默认静音设定' },
  { value: 'mute', label: '静音', title: '该日程期间静音' },
  { value: 'unmute', label: '不静音', title: '该日程期间不改变静音状态' },
]

const SHOW_AS_OPTIONS = [
  { value: '', label: '默认（忙碌）' },
  { value: 'busy', label: '忙碌' },
  { value: 'free', label: '空闲' },
  { value: 'tentative', label: '暂定' },
  { value: 'oof', label: '外出' },
  { value: 'workingElsewhere', label: '异地办公' },
]

const IMPORTANCE_OPTIONS = [
  { value: '', label: '普通' },
  { value: 'low', label: '低' },
  { value: 'normal', label: '中' },
  { value: 'high', label: '高' },
]

const SENSITIVITY_OPTIONS = [
  { value: '', label: '普通' },
  { value: 'normal', label: '公开' },
  { value: 'personal', label: '个人' },
  { value: 'private', label: '私密' },
  { value: 'confidential', label: '机密' },
]

interface AttendeeRow {
  name: string
  email: string
  type: 'required' | 'optional'
}

/** 日程编辑弹窗：基本信息平铺，提醒/闲忙/会议/参会人收进"更多设置" */
export function EventEditorDialog({ open, onOpenChange, calendars, initial, event }: EventEditorProps) {
  const isEdit = event != null
  const isOutlook = event != null && isOutlookEvent(event)
  const hasRecurrence = event != null && (isRepeatedEvent(event) || Boolean(event.seriesMasterId))
  const originalRule = readEventRrule(event)
  const recurrenceOptions: Array<{ value: string; label: string }> = [...RECURRENCE_OPTIONS]
  if (originalRule && !recurrenceOptions.some((option) => option.value === originalRule))
    recurrenceOptions.push({ value: originalRule, label: '原有重复规则' })
  const save = useSaveEvent()
  const remove = useDeleteEvent()

  const [scope, setScope] = useState<'this' | 'series'>('this')
  const [error, setError] = useState<string | null>(null)
  const [conflict, setConflict] = useState<{ serverTitle?: string; message: string } | null>(null)
  const [attendees, setAttendees] = useState<AttendeeRow[]>([])
  const [showMore, setShowMore] = useState(false)
  const [startFold, setStartFold] = useState<string | null>(null)
  const [endFold, setEndFold] = useState<string | null>(null)
  const timeBaseline = useRef<{
    zoneInput: string
    start: string
    end: string
    startInstant: string
    endInstant: string
    startFold: string | null
    endFold: string | null
  } | null>(null)
  const lastValidTimeZone = useRef(CALENDAR_DISPLAY_TIME_ZONE)

  const form = useForm<z.infer<typeof schema>>({
    resolver: zodResolver(schema),
    defaultValues: {
      title: '', calendarId: '', isAllDay: false, dtStart: '', dtEnd: '',
      allDayStartDate: '', allDayEndDate: '', timeZoneId: CALENDAR_DISPLAY_TIME_ZONE,
      location: '', description: '', rrule: '',
      isReminderOn: false, reminderMinutesBeforeStart: '',
      showAs: '', importance: '', sensitivity: '', categories: '',
      isMuted: 'follow',
      isOnlineMeeting: false, onlineMeetingProvider: '', onlineMeetingUrl: '',
      externalLink: '', organizerName: '', organizerEmail: '',
    },
  })

  /* 不可编辑日历（含只读 Outlook 绑定）在新建与编辑时都不可选 */
  const editableCalendars = useMemo(() => calendars.filter((c) => c.canEdit), [calendars])

  useEffect(() => {
    if (!open) return
    setError(null)
    setConflict(null)
    setScope('this')
    setShowMore(false)
    setStartFold(null)
    setEndFold(null)
    if (event) {
      const zoneInput = event.timeZoneId ?? ''
      const interpretationZone = event.timeZoneId ?? event.displayTimeZoneId ?? CALENDAR_DISPLAY_TIME_ZONE
      const startValue = (event.localStart ?? event.displayLocalStart ?? formatInstantInZone(event.dtStart, interpretationZone)).slice(0, 16)
      const endValue = (event.localEnd ?? event.displayLocalEnd ?? formatInstantInZone(event.dtEnd, interpretationZone)).slice(0, 16)
      form.reset({
        title: event.title,
        calendarId: event.calendarId,
        isAllDay: event.isAllDay,
        dtStart: startValue,
        dtEnd: endValue,
        allDayStartDate: event.allDayStartDate ?? '',
        allDayEndDate: event.allDayEndDateExclusive ? addDateDays(event.allDayEndDateExclusive, -1) : '',
        timeZoneId: zoneInput,
        location: event.location ?? '',
        description: event.description ?? '',
        rrule: originalRule ?? '',
        isReminderOn: event.isReminderOn ?? false,
        reminderMinutesBeforeStart: event.reminderMinutesBeforeStart != null ? String(event.reminderMinutesBeforeStart) : '',
        showAs: (event.showAs as z.infer<typeof schema>['showAs']) ?? '',
        importance: (event.importance as z.infer<typeof schema>['importance']) ?? '',
        sensitivity: (event.sensitivity as z.infer<typeof schema>['sensitivity']) ?? '',
        categories: (event.categories ?? []).join(', '),
        isMuted: event.isMuted === true ? 'mute' : event.isMuted === false ? 'unmute' : 'follow',
        isOnlineMeeting: event.isOnlineMeeting ?? false,
        onlineMeetingProvider: event.onlineMeetingProvider ?? '',
        onlineMeetingUrl: event.onlineMeetingUrl ?? '',
        externalLink: event.externalLink ?? '',
        organizerName: event.organizer?.name ?? '',
        organizerEmail: event.organizer?.email ?? '',
      })
      lastValidTimeZone.current = isValidTimeZoneId(interpretationZone)
        ? interpretationZone
        : CALENDAR_DISPLAY_TIME_ZONE
      const startFoldValue = findFoldChoice(startValue, lastValidTimeZone.current, event.dtStart)
      const endFoldValue = findFoldChoice(endValue, lastValidTimeZone.current, event.dtEnd)
      timeBaseline.current = {
        zoneInput,
        start: startValue,
        end: endValue,
        startInstant: event.dtStart,
        endInstant: event.dtEnd,
        startFold: startFoldValue,
        endFold: endFoldValue,
      }
      setStartFold(startFoldValue)
      setEndFold(endFoldValue)
      setAttendees((event.attendees ?? []).map((a) => ({ name: a.name ?? '', email: a.email ?? '', type: a.type === 'optional' ? 'optional' : 'required' })))
      const hasMore = Boolean(event.isMuted != null || event.isReminderOn || event.showAs || event.importance || event.sensitivity || (event.categories?.length ?? 0) > 0 || event.isOnlineMeeting || event.externalLink || (event.attendees?.length ?? 0) > 0)
      setShowMore(hasMore)
    } else if (initial) {
      const def = calendars.find((c) => c.isDefault && c.kind === 'calendar') ?? calendars.find((c) => c.kind === 'calendar')
      const startValue = formatInstantInZone(initial.start.toISOString(), CALENDAR_DISPLAY_TIME_ZONE)
      const endValue = formatInstantInZone(initial.end.toISOString(), CALENDAR_DISPLAY_TIME_ZONE)
      form.reset({
        title: '', calendarId: def?.id ?? '',
        isAllDay: initial.allDay ?? false,
        dtStart: startValue,
        dtEnd: endValue,
        allDayStartDate: initial.allDay ? initial.start.toISOString().slice(0, 10) : '',
        allDayEndDate: initial.allDay ? addDateDays(initial.end.toISOString().slice(0, 10), -1) : '',
        timeZoneId: CALENDAR_DISPLAY_TIME_ZONE,
        location: '', description: '', rrule: '',
        isReminderOn: false, reminderMinutesBeforeStart: '',
        showAs: '', importance: '', sensitivity: '', categories: '',
        isMuted: 'follow',
        isOnlineMeeting: false, onlineMeetingProvider: '', onlineMeetingUrl: '',
        externalLink: '', organizerName: '', organizerEmail: '',
      })
      timeBaseline.current = {
        zoneInput: CALENDAR_DISPLAY_TIME_ZONE,
        start: startValue,
        end: endValue,
        startInstant: initial.start.toISOString(),
        endInstant: initial.end.toISOString(),
        startFold: null,
        endFold: null,
      }
      lastValidTimeZone.current = CALENDAR_DISPLAY_TIME_ZONE
      setAttendees([])
    }
  }, [open, event, initial, calendars, form, originalRule])

  function resolveCurrentWallTime(value: string, side: 'start' | 'end'): string {
    const baseline = timeBaseline.current
    if (baseline && value === baseline[side]) {
      const selectedFold = side === 'start' ? startFold : endFold
      if (selectedFold === (side === 'start' ? baseline.startFold : baseline.endFold))
        return side === 'start' ? baseline.startInstant : baseline.endInstant
    }

    const resolution = resolveWallTime(value, lastValidTimeZone.current)
    if (resolution.status === 'gap')
      throw new Error('当前输入处于夏令时跳时缺口，请先修正时间。')
    if (resolution.status === 'invalid')
      throw new Error('当前时间无法按已有时区解析，请先选择有效时区。')
    const selected = chooseWallTimeCandidate(resolution, side === 'start' ? startFold : endFold)
    if (!selected) throw new Error('无法解析当前时间。')
    return selected.instant
  }

  function handleTimeZoneChange(rawValue: string) {
    const nextZone = rawValue.trim() || event?.displayTimeZoneId || CALENDAR_DISPLAY_TIME_ZONE
    const current = form.getValues()
    if (!isValidTimeZoneId(nextZone)) {
      form.setValue('timeZoneId', rawValue, { shouldDirty: true })
      form.setError('timeZoneId', { type: 'validate', message: '请输入有效的 IANA 时区 ID。' })
      return
    }

    try {
      const startInstant = resolveCurrentWallTime(current.dtStart, 'start')
      const endInstant = resolveCurrentWallTime(current.dtEnd, 'end')
      const startValue = formatInstantInZone(startInstant, nextZone)
      const endValue = formatInstantInZone(endInstant, nextZone)
      const nextStartFold = findFoldChoice(startValue, nextZone, startInstant)
      const nextEndFold = findFoldChoice(endValue, nextZone, endInstant)
      form.setValue('timeZoneId', rawValue, { shouldDirty: true })
      form.setValue('dtStart', startValue, { shouldDirty: true })
      form.setValue('dtEnd', endValue, { shouldDirty: true })
      timeBaseline.current = {
        zoneInput: rawValue.trim(),
        start: startValue,
        end: endValue,
        startInstant,
        endInstant,
        startFold: nextStartFold,
        endFold: nextEndFold,
      }
      lastValidTimeZone.current = nextZone
      setStartFold(nextStartFold)
      setEndFold(nextEndFold)
      form.clearErrors(['timeZoneId', 'dtStart', 'dtEnd'])
    } catch (reason) {
      form.setError('timeZoneId', {
        type: 'validate',
        message: reason instanceof Error ? reason.message : '无法保留原有绝对时刻。',
      })
    }
  }

  function previewInstant(
    value: string,
    side: 'start' | 'end',
    resolution: ReturnType<typeof resolveWallTime>,
    fold: string | null,
  ): string | null {
    const baseline = timeBaseline.current
    const zone = form.getValues('timeZoneId').trim()
    if (baseline && value === baseline[side] && zone === baseline.zoneInput.trim()
      && (side === 'start' ? startFold : endFold) === (side === 'start' ? baseline.startFold : baseline.endFold))
      return side === 'start' ? baseline.startInstant : baseline.endInstant
    if (!isValidTimeZoneId(zone)) return null
    return chooseWallTimeCandidate(resolution, fold)?.instant ?? null
  }

  async function submit(values: z.infer<typeof schema>) {
    setError(null)
    setConflict(null)
    let dtStart: string
    let dtEnd: string
    let allDayStartDate: string | null = null
    let allDayEndDateExclusive: string | null = null
    const zone = values.timeZoneId.trim()
    // The wall-clock baseline moves on every zone switch. Only the persisted event
    // tells us whether to send a new zone, omit the field or explicitly clear it.
    const zoneUnchanged = event != null && zone === (event.timeZoneId ?? '')
    if (zone && !zoneUnchanged && !isValidTimeZoneId(zone)) {
      setError('请输入有效的 IANA 时区 ID。')
      return
    }
    if (values.isAllDay) {
      const legacyAllDayMetadataOnly = isEdit
        && event?.isAllDay === true
        && !event.allDayStartDate
        && !event.allDayEndDateExclusive
        && !values.allDayStartDate
        && !values.allDayEndDate
        && zoneUnchanged

      if (legacyAllDayMetadataOnly) {
        dtStart = event!.dtStart
        dtEnd = event!.dtEnd
      } else {
        if (!/^\d{4}-\d{2}-\d{2}$/.test(values.allDayStartDate)
          || !/^\d{4}-\d{2}-\d{2}$/.test(values.allDayEndDate)
          || addDateDays(values.allDayStartDate, 0) !== values.allDayStartDate
          || addDateDays(values.allDayEndDate, 0) !== values.allDayEndDate) {
          setError('请选择全天开始日期和结束日期。')
          return
        }
        allDayStartDate = values.allDayStartDate
        allDayEndDateExclusive = addDateDays(values.allDayEndDate, 1)
        if (!allDayEndDateExclusive || allDayEndDateExclusive <= values.allDayStartDate) {
          setError('全天结束日期必须晚于开始日期。')
          return
        }
        dtStart = event?.dtStart ?? `${values.allDayStartDate}T00:00:00.000Z`
        dtEnd = event?.dtEnd ?? `${allDayEndDateExclusive}T00:00:00.000Z`
      }
    } else {
      const baseline = timeBaseline.current
      const preserveUntouched = baseline
        && values.dtStart === baseline.start
        && values.dtEnd === baseline.end
        && zone === baseline.zoneInput
        && startFold === baseline.startFold
        && endFold === baseline.endFold
      if (preserveUntouched) {
        dtStart = baseline.startInstant
        dtEnd = baseline.endInstant
      } else {
        if (!isValidTimeZoneId(zone)) {
          setError('修改时间前，请先选择有效的 IANA 时区。')
          return
        }
        const startResult = resolveWallTime(values.dtStart, zone)
        const endResult = resolveWallTime(values.dtEnd, zone)
        if (startResult.status === 'gap' || endResult.status === 'gap') {
          setError('所选时间处于夏令时跳时缺口，请改选一个有效时刻。')
          return
        }
        if (startResult.status === 'invalid' || endResult.status === 'invalid') {
          setError('时间格式或时区无效。')
          return
        }
        const startInstant = previewInstant(values.dtStart, 'start', startResult, startFold)
        const endInstant = previewInstant(values.dtEnd, 'end', endResult, endFold)
        if (!startInstant || !endInstant) {
          setError('请选择回拨时段中实际发生的开始和结束时刻。')
          return
        }
        dtStart = startInstant
        dtEnd = endInstant
      }
    }
    if (Date.parse(dtEnd) <= Date.parse(dtStart) && !values.isAllDay) {
      setError('结束时间必须晚于开始时间')
      return
    }
    /* 参会人门禁：契约 EventAttendeeDto.email 必填且非 nullable。
     * 「有效行」沿用既有语义（姓名或邮箱任一非空；全空占位行仍然忽略）。
     * 任一有效行缺邮箱就整体阻止提交——既不放行违规报文体，也不静默过滤该行；
     * 提示用户补邮箱后，所有有效行按原顺序 / 原 name / 原 type 原样发出。 */
    const attendeeRows = attendees.filter((a) => a.name || a.email)
    const missingEmail = attendeeRows.find((a) => !a.email)
    if (missingEmail) {
      setError(`参会人「${missingEmail.name || '未填姓名'}」缺少邮箱，请补充邮箱后再保存。`)
      return
    }
    const categories = values.categories.split(/[,，]/).map((s) => s.trim()).filter(Boolean)
    /* 未填组织者时整个 organizer 键省略（后端 NormalizeOrganizer(null) → null，
     * 缺键与显式 null 的服务端可观察状态相同；属工程等价，非产品决定）。 */
    const organizer = values.organizerName || values.organizerEmail
      ? { name: values.organizerName || undefined, email: values.organizerEmail || undefined }
      : undefined
    const body: components['schemas']['CreateEventRequest'] = {
      calendarId: values.calendarId,
      title: values.title,
      description: values.description || null,
      location: values.location || null,
      dtStart,
      dtEnd,
      isAllDay: values.isAllDay,
      allDayStartDate,
      allDayEndDateExclusive,
      ...(zoneUnchanged ? {} : { timeZoneId: zone || null }),
      rRule: values.rrule || null,
      // 后端只接受 'html'（'text' 报 2009 DescriptionFormat 值无效）；纯文本描述可省略该字段
      descriptionFormat: values.description ? 'html' : null,
      isReminderOn: values.isReminderOn,
      reminderMinutesBeforeStart: values.reminderMinutesBeforeStart ? Number(values.reminderMinutesBeforeStart) : null,
      showAs: values.showAs || null,
      importance: values.importance || null,
      sensitivity: values.sensitivity || null,
      categories: categories.length > 0 ? categories : null,
      /* 三态：follow 发 null（未指定 → 跟随日历本默认）；后端把 null 与 true/false 一视同仁地整体替换 */
      isMuted: values.isMuted === 'follow' ? null : values.isMuted === 'mute',
      isOnlineMeeting: values.isOnlineMeeting,
      onlineMeetingProvider: values.onlineMeetingProvider || null,
      onlineMeetingUrl: values.onlineMeetingUrl || null,
      externalLink: values.externalLink || null,
      ...(organizer ? { organizer } : {}),
      attendees: attendeeRows.map((a) => ({ name: a.name || undefined, email: a.email, type: a.type })),
    }
    // 目标日历是否为 Outlook 绑定（新建时也需判定：直接 POST 会被后端拒 02009）
    const targetCalendar = calendars.find((c) => c.id === values.calendarId)
    const targetIsOutlook = targetCalendar?.outlookCalendarBindingId != null || targetCalendar?.source === 'outlook'
    try {
      if (!isEdit && targetIsOutlook) {
        const result = await apiPost<{ status: string; event: EventResponse | null; errorCode: string | null; errorMessage: string | null }>(
          '/api/v1/calendar/outlook/events/writeback',
          {
            operation: 'create',
            calendarBindingId: targetCalendar?.outlookCalendarBindingId,
            draft: { ...body, uid: crypto.randomUUID() },
            scope: 'instance',
            clientOperationId: crypto.randomUUID(),
          },
          { allowStatuses: [409, 412] },
        )
        if (result.status === 'conflict') {
          setConflict({ message: result.errorMessage ?? '创建冲突：服务器已有同源事件。' })
          return
        }
        if (result.status === 'reauth-required') {
          setError('Outlook 连接需要重新授权（设置 → Microsoft 账户）')
          return
        }
        if (result.status === 'error') {
          setError(result.errorMessage ?? 'Outlook 写回失败')
          return
        }
        onOpenChange(false)
        return
      }
      if (isEdit && event) {
        if (isOutlook) {
          const result = await apiPost<{ status: string; latestEvent: EventResponse | null; errorCode: string | null; errorMessage: string | null }>(
            '/api/v1/calendar/outlook/events/writeback',
            {
              operation: 'update',
              calendarBindingId: event.outlookCalendarBindingId,
              eventId: event.id,
              draft: { timeZoneId: event.timeZoneId ?? event.sourceTimeZoneId, ...body, uid: event.uid },
              scope: hasRecurrence ? (scope === 'this' ? 'instance' : 'series') : 'instance',
              clientOperationId: crypto.randomUUID(),
              expectedEtag: event.outlookEtag ?? undefined,
              originalEventId: event.originalEventId ?? undefined,
              recurrenceId: event.recurrenceId ?? undefined,
            },
            { allowStatuses: [409, 412] },
          )
          if (result.status === 'conflict') {
            setConflict({
              serverTitle: result.latestEvent?.title,
              message: result.errorMessage ?? '服务器上已有更新版本（HTTP 409/412 冲突），请刷新后重试。',
            })
            return
          }
          if (result.status === 'reauth-required') {
            setError('Outlook 连接需要重新授权（设置 → Microsoft 账户）')
            return
          }
          if (result.status === 'error') {
            setError(result.errorMessage ?? 'Outlook 写回失败')
            return
          }
        } else {
          await save.mutateAsync({
            id: event.id,
            body,
            scope: hasRecurrence ? { scope, recurrenceId: event.recurrenceId ?? undefined, originalEventId: event.originalEventId ?? undefined } : undefined,
          })
        }
      } else {
        await save.mutateAsync({ body })
      }
      onOpenChange(false)
    } catch (err) {
      setError(err instanceof ApiError ? err.message : '保存失败，请稍后重试')
    }
  }

  async function onDelete() {
    if (!event) return
    setError(null)
    try {
      if (isOutlook) {
        const result = await apiPost<{ status: string; errorMessage: string | null }>(
          '/api/v1/calendar/outlook/events/writeback',
          {
            operation: 'delete',
            calendarBindingId: event.outlookCalendarBindingId,
            eventId: event.id,
            scope: hasRecurrence ? (scope === 'this' ? 'instance' : 'series') : 'instance',
            clientOperationId: crypto.randomUUID(),
            originalEventId: event.originalEventId ?? undefined,
            recurrenceId: event.recurrenceId ?? undefined,
          },
          { allowStatuses: [409, 412] },
        )
        if (result.status === 'conflict') {
          setConflict({ message: result.errorMessage ?? '删除冲突：服务器上已有更新版本。' })
          return
        }
        if (result.status === 'reauth-required') {
          setError('Outlook 连接需要重新授权（设置 → Microsoft 账户）')
          return
        }
      } else {
        await remove.mutateAsync({
          id: event.id,
          scope: hasRecurrence ? { scope, recurrenceId: event.recurrenceId ?? undefined, originalEventId: event.originalEventId ?? undefined } : undefined,
        })
      }
      onOpenChange(false)
    } catch (err) {
      setError(err instanceof ApiError ? err.message : '删除失败，请稍后重试')
    }
  }

  const busy = save.isPending || remove.isPending
  const values = form.watch()
  const startTimeField = form.register('dtStart')
  const endTimeField = form.register('dtEnd')
  const startWallResolution = resolveWallTime(values.dtStart, lastValidTimeZone.current)
  const endWallResolution = resolveWallTime(values.dtEnd, lastValidTimeZone.current)
  const startInstantPreview = previewInstant(values.dtStart, 'start', startWallResolution, startFold)
  const endInstantPreview = previewInstant(values.dtEnd, 'end', endWallResolution, endFold)
  /* 工单 04：「未指定」的生效值取自所选日历本的默认静音，界面必须说清当前会按什么执行 */
  const selectedCalendar = calendars.find((c) => c.id === values.calendarId)
  const selectedCalendarName = selectedCalendar?.name ?? '当前日历本'
  const selectedCalendarDefaultMuted = selectedCalendar?.defaultMuted ?? false

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="max-w-[560px]">
        <DialogHeader
          title={isEdit ? '编辑日程' : '新建日程'}
          description={event?.isCancelled ? '该日程已取消' : undefined}
        />
        <DialogBody className="space-y-4">
          {isOutlook && (
            <InlineAlert tone="info">
              Outlook 镜像事件：保存/删除将通过写回流程同步到 Microsoft 日历。
            </InlineAlert>
          )}
          {conflict && (
            <InlineAlert tone="crit" title="写回冲突">
              {conflict.message}
              {conflict.serverTitle && <> 服务器当前标题：「{conflict.serverTitle}」。</>}
            </InlineAlert>
          )}
          {error && <InlineAlert tone="crit">{error}</InlineAlert>}

          {hasRecurrence && isEdit && (
            <div>
              <Label>重复范围</Label>
              <Segmented
                value={scope}
                onValueChange={setScope}
                options={[
                  { value: 'this', label: '仅本次' },
                  { value: 'series', label: '整个系列' },
                ]}
              />
            </div>
          )}

          <div>
            <Label htmlFor="event-title">标题 *</Label>
            <Input id="event-title" {...form.register('title')} />
            {form.formState.errors.title && (
              <p className="mt-1 text-xs text-crit">{form.formState.errors.title.message}</p>
            )}
          </div>

          <div className="grid grid-cols-2 gap-3">
            <div>
              <Label htmlFor="event-calendar">日历本 *</Label>
              <Select
                id="event-calendar"
                value={values.calendarId || undefined}
                onValueChange={(v) => form.setValue('calendarId', v)}
                options={editableCalendars.map((c) => ({ value: c.id, label: c.name, disabled: !c.canEdit }))}
                placeholder="选择日历本"
              />
            </div>
            <div>
              <Label htmlFor="event-rrule">重复</Label>
              <Select
                id="event-rrule"
                value={values.rrule || ''}
                onValueChange={(v) => form.setValue('rrule', v)}
                options={recurrenceOptions}
              />
            </div>
          </div>

          <div>
            <Label htmlFor="event-timezone">事件时区（IANA）</Label>
            <Input
              id="event-timezone"
              autoComplete="off"
              placeholder="Asia/Shanghai"
              {...form.register('timeZoneId')}
              onChange={(change) => handleTimeZoneChange(change.target.value)}
            />
            {event?.sourceTimeZoneId && event.sourceTimeZoneId !== event.timeZoneId && (
              <p className="mt-1 text-[11px] text-text-4">来源时区：{event.sourceTimeZoneId}</p>
            )}
            {!values.timeZoneId.trim() && (
              <p className="mt-1 text-[11px] text-warn">
                时区未知，按 {event?.displayTimeZoneId ?? CALENDAR_DISPLAY_TIME_ZONE} 显示。改时间前请先选择有效时区。
              </p>
            )}
            {form.formState.errors.timeZoneId && (
              <p className="mt-1 text-xs text-crit">{form.formState.errors.timeZoneId.message}</p>
            )}
          </div>
          <div className="flex items-center gap-2">
            <Switch
              id="event-allday"
              checked={values.isAllDay}
              onCheckedChange={(checked) => form.setValue('isAllDay', checked)}
            />
            <Label htmlFor="event-allday" className="mb-0">全天</Label>
          </div>

          {values.isAllDay ? (
            <div className="grid grid-cols-2 items-end gap-3">
              <div>
                <Label htmlFor="event-all-day-start">开始日期 *</Label>
                <Input id="event-all-day-start" type="date" {...form.register('allDayStartDate')} />
              </div>
              <div>
                <Label htmlFor="event-all-day-end">结束日期（含）*</Label>
                <Input id="event-all-day-end" type="date" {...form.register('allDayEndDate')} />
              </div>
            </div>
          ) : (
            <div className="grid grid-cols-2 items-end gap-3">
              <div>
                <Label htmlFor="event-start">开始（{lastValidTimeZone.current}）*</Label>
                <Input
                  id="event-start"
                  type="datetime-local"
                  {...startTimeField}
                  onChange={(change) => {
                    void startTimeField.onChange(change)
                    setStartFold(null)
                  }}
                />
                {startWallResolution.status === 'gap' && <p className="mt-1 text-xs text-crit">该本地时间不存在</p>}
                {startWallResolution.status === 'ambiguous' && (
                  <div className="mt-1">
                    <Label htmlFor="event-start-fold">开始时刻</Label>
                    <Select
                      id="event-start-fold"
                      value={startFold ?? ''}
                      onValueChange={setStartFold}
                      placeholder="选择实际发生时刻"
                      options={startWallResolution.candidates.map((candidate, index) => ({
                        value: candidate.instant,
                        label: `${offsetLabel(candidate.offsetMinutes)}（${index === 0 ? '较早一次' : '较晚一次'}）`,
                      }))}
                    />
                  </div>
                )}
                {startInstantPreview && (
                  <p className="mt-1 text-[11px] leading-4 text-text-4">
                    北京 {formatInstantInZone(startInstantPreview, CALENDAR_DISPLAY_TIME_ZONE).replace('T', ' ')} · 绝对时刻 {formatAbsoluteInstant(startInstantPreview)}
                  </p>
                )}
              </div>
              <div>
                <Label htmlFor="event-end">结束（{lastValidTimeZone.current}）*</Label>
                <Input
                  id="event-end"
                  type="datetime-local"
                  {...endTimeField}
                  onChange={(change) => {
                    void endTimeField.onChange(change)
                    setEndFold(null)
                  }}
                />
                {endWallResolution.status === 'gap' && <p className="mt-1 text-xs text-crit">该本地时间不存在</p>}
                {endWallResolution.status === 'ambiguous' && (
                  <div className="mt-1">
                    <Label htmlFor="event-end-fold">结束时刻</Label>
                    <Select
                      id="event-end-fold"
                      value={endFold ?? ''}
                      onValueChange={setEndFold}
                      placeholder="选择实际发生时刻"
                      options={endWallResolution.candidates.map((candidate, index) => ({
                        value: candidate.instant,
                        label: `${offsetLabel(candidate.offsetMinutes)}（${index === 0 ? '较早一次' : '较晚一次'}）`,
                      }))}
                    />
                  </div>
                )}
                {endInstantPreview && (
                  <p className="mt-1 text-[11px] leading-4 text-text-4">
                    北京 {formatInstantInZone(endInstantPreview, CALENDAR_DISPLAY_TIME_ZONE).replace('T', ' ')} · 绝对时刻 {formatAbsoluteInstant(endInstantPreview)}
                  </p>
                )}
              </div>
            </div>
          )}

          <div>
            <Label htmlFor="event-location">地点</Label>
            <Input id="event-location" {...form.register('location')} />
          </div>
          <div>
            <Label htmlFor="event-desc">描述</Label>
            <Textarea id="event-desc" rows={3} {...form.register('description')} />
          </div>

          {/* ── 更多设置 ── */}
          <button
            type="button"
            onClick={() => setShowMore((s) => !s)}
            className="flex w-full items-center gap-2 text-[13px] font-medium text-text-3 transition-colors hover:text-text-1 outline-none"
          >
            <span className="h-px flex-1 bg-divider" />
            {showMore ? '收起更多设置' : '提醒、闲忙、会议、参会人…'}
            <span className="h-px flex-1 bg-divider" />
          </button>

          {showMore && (
            <div className="space-y-4 rounded-ctl border border-border bg-surface p-3.5">
              <div className="grid grid-cols-2 items-end gap-3">
                <div>
                  <Label htmlFor="event-reminder">提醒</Label>
                  <Select
                    id="event-reminder"
                    value={values.isReminderOn ? values.reminderMinutesBeforeStart || '0' : ''}
                    onValueChange={(v) => {
                      form.setValue('isReminderOn', v !== '')
                      form.setValue('reminderMinutesBeforeStart', v)
                    }}
                    options={REMINDER_OPTIONS}
                  />
                </div>
                <div>
                  <Label htmlFor="event-showas">忙闲（showAs）</Label>
                  <Select
                    id="event-showas"
                    value={values.showAs || ''}
                    onValueChange={(v) => form.setValue('showAs', v as z.infer<typeof schema>['showAs'])}
                    options={SHOW_AS_OPTIONS}
                  />
                </div>
              </div>

              <div>
                <Label>期间静音</Label>
                <Segmented
                  value={values.isMuted}
                  onValueChange={(v) => form.setValue('isMuted', v as z.infer<typeof schema>['isMuted'])}
                  options={MUTE_OPTIONS}
                />
                <p className="mt-1 text-[11px] text-text-4" data-testid="event-mute-hint">
                  {values.isMuted === 'follow'
                    ? `未指定：按日历本「${selectedCalendarName}」的默认（${selectedCalendarDefaultMuted ? '静音' : '不静音'}）执行`
                    : values.isMuted === 'mute'
                      ? '该日程期间将手机静音（有勿扰权限的手机生效）'
                      : '该日程期间不改变手机静音状态'}
                </p>
              </div>

              <div className="grid grid-cols-3 gap-3">
                <div>
                  <Label htmlFor="event-importance">重要级</Label>
                  <Select
                    id="event-importance"
                    value={values.importance || ''}
                    onValueChange={(v) => form.setValue('importance', v as z.infer<typeof schema>['importance'])}
                    options={IMPORTANCE_OPTIONS}
                  />
                </div>
                <div>
                  <Label htmlFor="event-sensitivity">隐私</Label>
                  <Select
                    id="event-sensitivity"
                    value={values.sensitivity || ''}
                    onValueChange={(v) => form.setValue('sensitivity', v as z.infer<typeof schema>['sensitivity'])}
                    options={SENSITIVITY_OPTIONS}
                  />
                </div>
                <div>
                  <Label htmlFor="event-categories">分类</Label>
                  <Input id="event-categories" placeholder="逗号分隔" {...form.register('categories')} />
                </div>
              </div>

              <div className="space-y-2">
                <div className="flex items-center gap-2">
                  <Switch id="event-meeting" checked={values.isOnlineMeeting} onCheckedChange={(v) => form.setValue('isOnlineMeeting', v)} />
                  <Label htmlFor="event-meeting" className="mb-0">联机会议</Label>
                </div>
                {values.isOnlineMeeting && (
                  <div className="grid grid-cols-2 gap-3">
                    <div>
                      <Label htmlFor="event-meeting-provider">提供方</Label>
                      <Input id="event-meeting-provider" placeholder="teams" {...form.register('onlineMeetingProvider')} />
                    </div>
                    <div>
                      <Label htmlFor="event-meeting-url">会议链接</Label>
                      <Input id="event-meeting-url" placeholder="https://…" {...form.register('onlineMeetingUrl')} />
                    </div>
                  </div>
                )}
              </div>

              <div>
                <Label htmlFor="event-external">外部链接</Label>
                <Input id="event-external" placeholder="https://…" {...form.register('externalLink')} />
              </div>

              <div className="grid grid-cols-2 gap-3">
                <div>
                  <Label htmlFor="event-organizer-name">组织者姓名</Label>
                  <Input id="event-organizer-name" {...form.register('organizerName')} />
                </div>
                <div>
                  <Label htmlFor="event-organizer-email">组织者邮箱</Label>
                  <Input id="event-organizer-email" type="email" {...form.register('organizerEmail')} />
                </div>
              </div>

              {/* 参会人 */}
              <div>
                <div className="mb-1.5 flex items-center justify-between">
                  <Label className="mb-0">参会人（{attendees.length}）</Label>
                  <Button
                    variant="ghost"
                    size="sm"
                    onClick={() => setAttendees((a) => [...a, { name: '', email: '', type: 'required' }])}
                  >
                    <Plus className="size-4" aria-hidden /> 添加
                  </Button>
                </div>
                {attendees.length === 0 && <p className="text-xs text-text-4">未添加参会人</p>}
                <div className="space-y-1.5">
                  {attendees.map((a, i) => (
                    <div key={i} className="flex items-center gap-1.5">
                      <Input
                        className="h-8 w-24"
                        placeholder="姓名"
                        value={a.name}
                        onChange={(e) => setAttendees((arr) => arr.map((x, j) => (j === i ? { ...x, name: e.target.value } : x)))}
                      />
                      <Input
                        className="h-8 flex-1"
                        placeholder="邮箱"
                        value={a.email}
                        onChange={(e) => setAttendees((arr) => arr.map((x, j) => (j === i ? { ...x, email: e.target.value } : x)))}
                      />
                      <Select
                        className="h-8 w-24"
                        value={a.type}
                        onValueChange={(v) => setAttendees((arr) => arr.map((x, j) => (j === i ? { ...x, type: v as AttendeeRow['type'] } : x)))}
                        options={[
                          { value: 'required', label: '必选' },
                          { value: 'optional', label: '可选' },
                        ]}
                        ariaLabel="参会人类型"
                      />
                      <button
                        type="button"
                        aria-label="移除参会人"
                        onClick={() => setAttendees((arr) => arr.filter((_, j) => j !== i))}
                        className="rounded-ctl p-1 text-text-4 transition-colors hover:text-crit outline-none"
                      >
                        <Trash2 className="size-3.5" aria-hidden />
                      </button>
                    </div>
                  ))}
                </div>
              </div>
            </div>
          )}
        </DialogBody>
        <DialogFooter>
          {isEdit && (
            <Button
              variant="danger-soft"
              className="mr-auto"
              loading={remove.isPending}
              onClick={() => void onDelete()}
            >
              <Trash2 className="size-4" aria-hidden /> 删除
            </Button>
          )}
          <Button variant="secondary" onClick={() => onOpenChange(false)} disabled={busy}>
            取消
          </Button>
          <Button variant="primary" loading={save.isPending} onClick={() => void form.handleSubmit(submit)()}>
            保存
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}
