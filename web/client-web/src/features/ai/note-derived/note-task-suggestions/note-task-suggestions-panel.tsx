import { useEffect, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { ClipboardCheck, ListChecks, RefreshCw, Search, ShieldCheck } from 'lucide-react'
import { Link } from 'react-router'
import { calendarsApi, taskBooksApi } from '@/features/calendar/api'
import type { CalendarBook, TaskBook } from '@/features/calendar/types'
import {
  Button,
  Card,
  Dialog,
  DialogBody,
  DialogContent,
  DialogFooter,
  DialogHeader,
  EmptyState,
  InlineAlert,
  Input,
  Label,
  Select,
  Skeleton,
  StatusBadge,
  Textarea,
  TwoStepButton,
} from '@/components/ui'
import type { Tone } from '@/components/ui'
import { noteDerivedApi } from '../api'
import { createAiRequestId } from '../../request-id'
import { ApiError } from '@/api/client'
import {
  noteTaskSuggestionsApi,
  type NoteTaskSuggestion,
  type NoteTaskSuggestionDerivedImport,
  type ImportNoteDerivedRecommendations,
  type UpdateNoteTaskSuggestion,
} from './api'
import {
  clearConfirmIntent,
  clearRecommendationImportIntent,
  loadConfirmIntent,
  loadExtractionId,
  loadRecommendationImportIntent,
  resetConfirmIntent,
  saveConfirmIntent,
  saveRecommendationImportIntent,
  saveExtractionId,
  type ConfirmIntentState,
  type RecommendationImportIntentState,
  type SuggestionResolutionAction,
} from './intent-storage'
import {
  formatEventRange,
  fromEventTimeZoneInput,
  isIanaTimeZone,
  toEventTimeZoneInput,
} from './event-time'
import { fromLocalInputValue, toLocalInputValue } from '@/lib/datetime'

const statusNames: Record<string, string> = {
  Draft: '待确认',
  Confirmed: '已加入',
  Dismissed: '已忽略',
}
const objectStateNames: Record<string, string> = {
  Active: '已加入',
  Completed: '已完成',
  Cancelled: '已取消',
  Deleted: '已删除',
  Missing: '待核对',
}
const statusName = (suggestion: NoteTaskSuggestion) => suggestion.status === 'Confirmed'
  ? objectStateNames[suggestion.linkedObject?.state ?? ''] ??
    (suggestion.kind === 'Event' ? '已加入日程' : '已加入任务')
  : statusNames[suggestion.status] ?? suggestion.status
const extractionNames: Record<string, string> = {
  Queued: '导入排队中',
  Running: '正在导入',
  Succeeded: '导入完成',
  Failed: '导入失败',
}
const priorityOptions = [
  { value: '1', label: '低' },
  { value: '5', label: '中' },
  { value: '9', label: '高' },
]

const statusTone = (suggestion: NoteTaskSuggestion): Tone => {
  if (suggestion.status === 'Dismissed') return 'neutral'
  if (suggestion.status !== 'Confirmed') return 'warn'
  return suggestion.linkedObject?.state === 'Deleted' || suggestion.linkedObject?.state === 'Missing'
    ? 'warn'
    : suggestion.linkedObject?.state === 'Cancelled' ? 'neutral' : 'ok'
}
const extractionTone = (status: string): Tone => status === 'Succeeded' ? 'ok'
  : status === 'Failed' ? 'crit' : status === 'Draft' ? 'warn' : 'info'
const errorText = (error: unknown) => error instanceof Error ? error.message : '请求失败，请刷新核对'
const failureText = (error: unknown, showTechnicalDetails: boolean, fallback: string) =>
  showTechnicalDetails && error instanceof Error && error.message.trim() ? error.message : fallback
const extractionLabel = (status: string, showTechnicalDetails: boolean) =>
  extractionNames[status] ?? (showTechnicalDetails ? status : '导入状态待核对')
const suggestionStatusLabel = (suggestion: NoteTaskSuggestion) => statusName(suggestion)
const suggestionFields = (suggestion: NoteTaskSuggestion) => {
  const timeZoneId = suggestion.timeZoneId?.trim() ?? ''
  return {
    title: suggestion.title,
    description: suggestion.description ?? '',
    priority: String(suggestion.priority),
    due: toLocalInputValue(suggestion.due),
    taskBookId: suggestion.taskBookId ?? '',
    timeZoneId,
    start: toEventTimeZoneInput(suggestion.start, timeZoneId),
    end: toEventTimeZoneInput(suggestion.end, timeZoneId),
    calendarId: suggestion.calendarId ?? '',
  }
}

/**
 * Owner-scoped lifecycle for recommendations already saved on a derived note version.
 */
export function NoteTaskSuggestionsPanel({
  userId,
  serverBinding,
  noteId,
  artifactId,
  versionId,
  showTechnicalDetails = true,
  className,
  onTaskCreated,
}: {
  userId: string
  serverBinding: string
  noteId: string
  artifactId: string
  versionId: string
  showTechnicalDetails?: boolean
  className?: string
  onTaskCreated?: (suggestion: NoteTaskSuggestion) => void
}) {
  const qc = useQueryClient()
  const [intentState, setIntentState] = useState<RecommendationImportIntentState>({ kind: 'none' })
  const [extractionId, setExtractionId] = useState(() => loadExtractionId(userId, serverBinding, versionId))
  const [busy, setBusy] = useState('')
  const [notice, setNotice] = useState('')
  const [error, setError] = useState('')

  const version = useQuery({
    queryKey: ['note-derived', userId, serverBinding, 'task-suggestion-source', artifactId, versionId],
    queryFn: ({ signal }) => noteDerivedApi.version(artifactId, versionId, signal),
  })
  const calendars = useQuery({
    queryKey: ['note-task-suggestions', userId, serverBinding, 'event-calendars'],
    queryFn: () => calendarsApi.list('calendar'),
  })
  const taskBooks = useQuery({
    queryKey: ['note-task-suggestions', userId, serverBinding, 'task-books'],
    queryFn: taskBooksApi.list,
  })
  const suggestions = useQuery({
    queryKey: ['note-task-suggestions', userId, serverBinding, noteId],
    queryFn: ({ signal }) => noteTaskSuggestionsApi.list(noteId, signal),
    refetchInterval: (query) =>
      query.state.data?.items.some((item) => item.status === 'Draft') ? 15_000 : false,
  })
  const extraction = useQuery({
    queryKey: ['note-task-suggestion-extraction', userId, serverBinding, extractionId],
    queryFn: ({ signal }) => noteTaskSuggestionsApi.derivedRecommendationImport(extractionId, signal),
    enabled: Boolean(extractionId),
    refetchInterval: (query) =>
      query.state.data?.status === 'Queued' || query.state.data?.status === 'Running' ? 3_000 : false,
  })

  const versionItems = suggestions.data?.items
    .filter((item) => item.versionId === versionId)
    .sort((left, right) => left.ordinal - right.ordinal) ?? []
  const taskItems = versionItems.filter((item) => item.kind === 'Task')
  const eventItems = versionItems.filter((item) => item.kind === 'Event')
  const draftCount = versionItems.filter((item) => item.status === 'Draft').length
  const visibleItems = versionItems.filter((item) => item.status !== 'Dismissed')
  const dismissedItems = versionItems.filter((item) => item.status === 'Dismissed')
  const activeExtraction = extraction.data &&
    (extraction.data.status === 'Queued' || extraction.data.status === 'Running')
  const intent = intentState.kind === 'ready' ? intentState.value : null
  const intentBlocked = intentState.kind === 'blocked' ? intentState.message : ''

  useEffect(() => {
    setIntentState({ kind: 'none' })
    setExtractionId(loadExtractionId(userId, serverBinding, versionId))
    setBusy('')
    setNotice('')
    setError('')
  }, [userId, serverBinding, versionId])

  useEffect(() => {
    if (!version.data) return
    setIntentState(loadRecommendationImportIntent(
      userId, serverBinding, noteId, artifactId, versionId, version.data.contentSha256))
  }, [artifactId, noteId, serverBinding, userId, version.data, versionId])

  const extractionStatus = extraction.data?.status
  useEffect(() => {
    if (extractionStatus !== 'Succeeded') return
    const count = extraction.data?.suggestionCount ?? 0
    setNotice(count > 0
      ? `已从固定版本导入 ${count} 条建议。请逐条核对后再创建任务或日程。`
      : '导入完成；本次没有新增建议。固定版本中已导入的推荐不会重复生成，请直接核对列表。')
    void qc.invalidateQueries({ queryKey: ['note-task-suggestions', userId, serverBinding, noteId] })
  }, [extraction.data?.suggestionCount, extractionStatus, noteId, qc, serverBinding, showTechnicalDetails, userId])

  const sourceReady = Boolean(version.data)
  const hasStructuredRecommendations = version.data?.recommendations != null
  const canImport = Boolean(
    sourceReady && hasStructuredRecommendations && !busy &&
    !activeExtraction && !intentBlocked,
  )

  function freezeImport(): ImportNoteDerivedRecommendations | null {
    if (!version.data || !hasStructuredRecommendations) return null
    return {
      requestId: createAiRequestId(),
      expectedUserId: userId,
      noteId,
      artifactId,
      versionId,
      expectedContentSha256: version.data.contentSha256,
    }
  }

  async function submitImport(body: ImportNoteDerivedRecommendations) {
    setBusy('import')
    setNotice('')
    setError('')
    try {
      const created = await noteTaskSuggestionsApi.importDerivedRecommendations(body)
      if (version.data) {
        clearRecommendationImportIntent(userId, serverBinding, noteId, artifactId, versionId,
          version.data.contentSha256, body.requestId)
      }
      saveExtractionId(userId, serverBinding, versionId, created.id)
      setIntentState({ kind: 'none' })
      setExtractionId(created.id)
      setNotice('已受理当前固定派生版本中保存的结构化推荐；不会再次调用模型。页面会核对并导入这些建议。')
    } catch (failure) {
      setError(`${failureText(failure, showTechnicalDetails, '导入提交未确认，请刷新核对')}。已冻结请求标识；重试会沿用原导入请求。`)
    } finally {
      setBusy('')
    }
  }

  async function beginImport() {
    if (busy || activeExtraction || intentBlocked) return
    const frozen = intent ?? freezeImport()
    if (!frozen) return
    if (!intent) {
      const storageError = saveRecommendationImportIntent(userId, serverBinding, versionId, frozen)
      if (storageError) {
        setError(storageError)
        return
      }
      setIntentState({ kind: 'ready', value: frozen })
    }
    await submitImport(frozen)
  }

  async function refreshAll() {
    await Promise.all([
      suggestions.refetch(),
      extractionId ? extraction.refetch() : Promise.resolve(),
    ])
  }

  return <Card className={['space-y-4 p-5', className].filter(Boolean).join(' ')}>
    <div className="flex flex-wrap items-start justify-between gap-3">
      <div className="flex items-start gap-3">
        <span className="grid size-8 shrink-0 place-items-center rounded-full bg-primary/10 text-primary">
          <ListChecks className="size-4" aria-hidden />
        </span>
        <div>
          <h2 className="text-sm font-semibold text-text-1">总结中的任务与日程建议</h2>
          <p className="mt-1 max-w-2xl text-xs leading-5 text-text-3">
            当前固定派生版本的结构化推荐会作为待确认候选显示。候选不会自动创建任务或日程。
          </p>
        </div>
      </div>
      <Button size="sm" variant="ghost" loading={suggestions.isFetching || extraction.isFetching}
        onClick={() => void refreshAll()}>
        <RefreshCw className="size-4" aria-hidden />刷新建议
      </Button>
    </div>

    <div className="rounded-ctl border border-info-border bg-info-soft px-3 py-2.5 text-xs leading-5 text-text-2">
      <div className="flex items-start gap-2">
        <ShieldCheck className="mt-0.5 size-4 shrink-0 text-info" aria-hidden />
        <p>直接导入当前固定派生版本已保存的结构化推荐，不会再次调用模型。确认候选后才会创建或关联任务与日程。</p>
      </div>
    </div>

    {(version.isError || suggestions.isError || calendars.isError || taskBooks.isError) &&
      <InlineAlert tone="crit" title="任务建议数据未完整加载">
        {failureText(version.error ?? suggestions.error ?? calendars.error ?? taskBooks.error, showTechnicalDetails, '请刷新核对')}。已加载内容保持不变，不会自动创建对象。
      </InlineAlert>}
    {error && <InlineAlert tone="crit" title="建议操作未确认">{error}</InlineAlert>}
    {notice && <InlineAlert tone="ok" title="任务与日程建议">{notice}</InlineAlert>}
    {intentBlocked && <InlineAlert tone="warn" title="导入入口已锁定">{intentBlocked}</InlineAlert>}
    <div className="rounded-ctl border border-info-border bg-info-soft px-3 py-2.5 text-xs leading-5 text-text-2">
      <p>每条建议显示其保存的来源短句。只有来源和行动引用都能在固定原始材料中唯一核验时，才会跨版本沿用同一事项身份。</p>
    </div>

    {version.data?.recommendations && version.data.recommendations.length > 0 && <section
      aria-label="固定派生版本推荐来源" className="space-y-2 rounded-ctl border border-border px-3 py-2.5">
      <h3 className="text-xs font-semibold text-text-1">固定版本的推荐与来源</h3>
      <ol className="space-y-2">{version.data.recommendations.map((recommendation, index) => <li
        key={`${index}/${recommendation.kind}/${recommendation.title}`}
        className="rounded-ctl bg-surface px-3 py-2">
        <div className="flex flex-wrap items-center gap-2">
          <StatusBadge tone="neutral" size="xs">{recommendation.kind === 'Event' ? '日程' : '任务'}</StatusBadge>
          <span className="text-xs font-medium text-text-1">{recommendation.title}</span>
        </div>
        {recommendation.sourceReference
          ? <p className="mt-1 border-l-2 border-border pl-2 text-xs leading-5 text-text-3">
              来源短句：{recommendation.sourceReference}
            </p>
          : <p className="mt-1 text-xs text-text-3">未提供来源短句，需人工核对。</p>}
      </li>)}</ol>
    </section>}

    <div className="flex flex-wrap items-center justify-between gap-3 rounded-ctl border border-border p-3">
      <div className="min-w-0 space-y-1 text-xs text-text-2">
        {version.isPending
          ? <Skeleton className="h-8 w-56" />
          : !sourceReady
            ? <span>当前派生版本暂时无法读取。</span>
            : !hasStructuredRecommendations
              ? <span>当前版本没有保存结构化推荐。请打开包含推荐事项的整理版本。</span>
              : <span>本版本已保存 {version.data?.recommendations?.length ?? 0} 条结构化推荐。</span>}
      </div>
      <Button variant="primary" loading={busy === 'import'}
        disabled={intent
          ? Boolean(activeExtraction) || Boolean(intentBlocked)
          : !canImport}
        onClick={() => void beginImport()}>
        <ClipboardCheck className="size-4" aria-hidden />
        {intent ? '按原导入标识重试' : activeExtraction ? '导入处理中' : '导入此版本的结构化建议'}
      </Button>
    </div>

    {extraction.data && <ExtractionState extraction={extraction.data} showTechnicalDetails={showTechnicalDetails} />}
    {extraction.isError && <InlineAlert tone="warn" title="导入状态读取失败">
      {failureText(extraction.error, showTechnicalDetails, '导入状态暂时无法读取，请刷新核对')}。现有建议仍可读取；不会自动重复导入。
    </InlineAlert>}

    <div className="space-y-3 border-t border-border pt-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div>
          <h3 className="text-sm font-semibold text-text-1">{showTechnicalDetails ? '本版本建议' : '任务与日程建议'}</h3>
          <p className="mt-1 text-xs text-text-3">
            共 {versionItems.length} 条，其中任务 {taskItems.length} 条、日程 {eventItems.length} 条；
            待处理建议 {draftCount} 条，已加入与忽略记录保留历史。
          </p>
        </div>
        <StatusBadge tone={draftCount ? 'warn' : 'neutral'}>{draftCount} 条待确认</StatusBadge>
      </div>
      {suggestions.isPending
        ? <Skeleton className="h-24" />
        : !visibleItems.length && !dismissedItems.length
          ? <EmptyState size="sm" title="还没有任务或日程建议" description="导入当前固定派生版本的结构化推荐后，核对候选并选择创建或关联。" />
          : <div className="space-y-3">
            {visibleItems.map((suggestion) => (
              <SuggestionRow
                key={`${userId}/${serverBinding}/${suggestion.id}/${suggestion.revision}`}
                suggestion={suggestion} userId={userId} serverBinding={serverBinding}
                showTechnicalDetails={showTechnicalDetails}
                calendars={calendars.data ?? []}
                taskBooks={taskBooks.data ?? []}
                onChanged={async (message, created) => {
                  setNotice(message)
                  if (created) onTaskCreated?.(created)
                  await suggestions.refetch()
                }} />
            ))}
            {dismissedItems.length > 0 && <details className="rounded-ctl border border-border px-3 py-2">
              <summary className="cursor-pointer text-xs font-medium text-text-2">已忽略 {dismissedItems.length} 项</summary>
              <div className="mt-3 space-y-3">{dismissedItems.map((suggestion) => (
                <SuggestionRow
                  key={`${userId}/${serverBinding}/${suggestion.id}/${suggestion.revision}`}
                  suggestion={suggestion} userId={userId} serverBinding={serverBinding}
                  showTechnicalDetails={showTechnicalDetails}
                  calendars={calendars.data ?? []}
                  taskBooks={taskBooks.data ?? []}
                  onChanged={async (message, created) => {
                    setNotice(message)
                    if (created) onTaskCreated?.(created)
                    await suggestions.refetch()
                  }} />
              ))}</div>
            </details>}
          </div>}
    </div>
  </Card>
}

function ExtractionState({ extraction, showTechnicalDetails }: {
  extraction: NoteTaskSuggestionDerivedImport
  showTechnicalDetails: boolean
}) {
  return <div className="flex flex-wrap items-center justify-between gap-2 rounded-ctl border border-border bg-surface px-3 py-2.5 text-xs text-text-2">
    <span>
      <span className="font-medium">导入记录</span> · 已核对 {extraction.attemptCount} 次
    </span>
    <span className="flex items-center gap-2">
      <StatusBadge tone={extractionTone(extraction.status)}>{extractionLabel(extraction.status, showTechnicalDetails)}</StatusBadge>
    </span>
    {extraction.errorMessage && (
      <span className="w-full text-crit">
        {showTechnicalDetails
          ? extraction.errorMessage
          : '导入未完整完成，请刷新核对；现有建议仍可读取，不会自动重复导入。'}
      </span>
    )}
  </div>
}

function LinkedObjectDetails({
  suggestion,
  object,
  calendars,
  taskBooks,
  targetId: providedTargetId,
}: {
  suggestion: NoteTaskSuggestion
  object: NonNullable<NoteTaskSuggestion['linkedObject']>
  calendars: CalendarBook[]
  taskBooks: TaskBook[]
  targetId?: string
}) {
  const isTask = suggestion.kind === 'Task'
  const targetId = providedTargetId ?? (isTask ? suggestion.taskId : suggestion.eventId)
  const objectTone: Tone = object.state === 'Deleted' || object.state === 'Missing'
    ? 'warn' : object.state === 'Cancelled' ? 'neutral' : 'ok'
  const targetPath = targetId && object.state !== 'Deleted' && object.state !== 'Missing'
    ? isTask ? `/tasks?task=${encodeURIComponent(targetId)}` : `/calendar?event=${encodeURIComponent(targetId)}`
    : null
  const bookName = isTask
    ? object.taskBookId
      ? taskBooks.find((book) => book.id === object.taskBookId)?.name ?? '其他任务本'
      : '收件箱任务'
    : object.calendarId
      ? calendars.find((book) => book.id === object.calendarId)?.name ?? '其他日历'
      : '默认日历'
  const schedule = isTask
    ? object.start || object.end
      ? [object.start, object.end].filter(Boolean).map((value) => toLocalInputValue(value).replace('T', ' ')).join('–')
      : ''
    : object.start || object.end
      ? formatEventRange(object.start, object.end, object.timeZoneId)
      : ''

  return <div className="mt-2 rounded-ctl border border-border bg-surface px-3 py-2 text-xs text-text-2">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <span className="font-medium">当前对象：{object.title ?? '对象内容待核对'}</span>
      <StatusBadge tone={objectTone} size="xs">{objectStateNames[object.state] ?? '状态待核对'}</StatusBadge>
      {targetPath && <Link className="text-primary underline-offset-2 hover:underline" to={targetPath}>打开{isTask ? '任务' : '日程'}</Link>}
    </div>
    {object.description && <p className="mt-1 whitespace-pre-wrap leading-5">{object.description}</p>}
    <div className="mt-1 flex flex-wrap gap-x-3 gap-y-1 text-text-3">
      {schedule && <span>{isTask ? '排期' : '时间'}：{schedule}</span>}
      {isTask && object.due && <span>截止：{toLocalInputValue(object.due).replace('T', ' ')}</span>}
      {isTask && object.priority !== null && object.priority !== undefined &&
        <span>优先级：{priorityLabel(object.priority)}</span>}
      {!isTask && object.isAllDay && <span>全天</span>}
      {!isTask && object.location && <span>地点：{object.location}</span>}
      <span>{isTask ? '任务归属' : '日历'}：{bookName}</span>
      {isTask && object.completedAt && <span>完成于：{toLocalInputValue(object.completedAt).replace('T', ' ')}</span>}
    </div>
  </div>
}

function SuggestionRow({
  suggestion,
  userId,
  serverBinding,
  showTechnicalDetails,
  calendars,
  taskBooks,
  onChanged,
}: {
  suggestion: NoteTaskSuggestion
  userId: string
  serverBinding: string
  showTechnicalDetails: boolean
  calendars: CalendarBook[]
  taskBooks: TaskBook[]
  onChanged: (message: string, created?: NoteTaskSuggestion) => Promise<void>
}) {
  const isTask = suggestion.kind === 'Task'
  const suggestionDestination = isTask
    ? suggestion.taskBookId
      ? taskBooks.find((book) => book.id === suggestion.taskBookId)?.name ?? '其他任务本'
      : '收件箱'
    : suggestion.calendarId
      ? calendars.find((calendar) => calendar.id === suggestion.calendarId)?.name ?? '其他日历'
      : '默认日历'
  const initialTimeZoneId = suggestion.timeZoneId?.trim() ?? ''
  const [editing, setEditing] = useState(false)
  const [duplicateCandidate, setDuplicateCandidate] = useState<
    NonNullable<NoteTaskSuggestion['possibleDuplicates']>[number] | null
  >(null)
  const [recreateOpen, setRecreateOpen] = useState(false)
  const [linkOpen, setLinkOpen] = useState(false)
  const [linkQuery, setLinkQuery] = useState('')
  const [title, setTitle] = useState(suggestion.title)
  const [description, setDescription] = useState(suggestion.description ?? '')
  const [priority, setPriority] = useState(String(suggestion.priority))
  const [due, setDue] = useState(toLocalInputValue(suggestion.due))
  const [taskBookId, setTaskBookId] = useState(suggestion.taskBookId ?? '')
  const [timeZoneId, setTimeZoneId] = useState(initialTimeZoneId)
  const [start, setStart] = useState(() =>
    toEventTimeZoneInput(suggestion.start, initialTimeZoneId))
  const [end, setEnd] = useState(() =>
    toEventTimeZoneInput(suggestion.end, initialTimeZoneId))
  const [calendarId, setCalendarId] = useState(suggestion.calendarId ?? '')
  const [busy, setBusy] = useState('')
  const [error, setError] = useState('')
  const [confirmIntent, setConfirmIntent] = useState<ConfirmIntentState>(() =>
    loadConfirmIntent(userId, serverBinding, suggestion.id, suggestion.revision))
  const frozenConfirm = confirmIntent.kind === 'ready' && confirmIntent.value.revision === suggestion.revision
    ? confirmIntent.value : null
  const confirmBlocked = confirmIntent.kind === 'blocked' ? confirmIntent.message : ''
  const confirmLocked = Boolean(frozenConfirm) || Boolean(confirmBlocked)
  const draft = suggestion.status === 'Draft'
  const requiresExplicitChoice = !suggestion.stableItemKey ||
    (suggestion.possibleDuplicates?.length ?? 0) > 0
  const linkCandidates = useQuery({
    queryKey: ['note-task-suggestion-link-candidates', userId, serverBinding, suggestion.id, linkQuery],
    queryFn: ({ signal }) => noteTaskSuggestionsApi.linkCandidates(
      suggestion.id, linkQuery.trim(), signal),
    enabled: linkOpen && linkQuery.trim().length >= 2,
  })
  const validTimeZone = isIanaTimeZone(timeZoneId)
  const completeEventRange = Boolean(start && end)
  const storedEventRange = Boolean(suggestion.start && suggestion.end)
  const eventReady = isTask ||
    (validTimeZone && completeEventRange) ||
    (!timeZoneId.trim() && storedEventRange)
  const eventHint = !isTask && draft
    ? !timeZoneId.trim()
      ? storedEventRange
        ? '日程未提供 IANA 时区，将按服务端已保存的绝对时间创建；如需按当地时间修改，请先补全时区与起止时间。'
        : '日程缺少 IANA 时区且时间不完整。请先编辑补全时区与开始、结束时间，再确认创建。'
      : !validTimeZone
        ? '日程时区无效。请编辑为有效的 IANA 时区后再确认创建。'
        : !completeEventRange
          ? '日程开始和结束时间必须同时完整，才能确认创建。'
          : ''
    : ''
  const calendarOptions = [
    { value: '', label: '默认日历（未指定）' },
    ...calendars.map((calendar) => ({
      value: calendar.id,
      label: calendar.isDefault ? `${calendar.name}（默认）` : calendar.name,
      disabled: calendar.canEdit === false || Boolean(calendar.outlookCalendarBindingId),
    })),
  ]

  function openLinkDialog() {
    setLinkQuery(suggestion.title.slice(0, 100))
    setLinkOpen(true)
    setError('')
  }

  function restoreServerFields() {
    const fields = suggestionFields(suggestion)
    setTitle(fields.title)
    setDescription(fields.description)
    setPriority(fields.priority)
    setDue(fields.due)
    setTaskBookId(fields.taskBookId)
    setTimeZoneId(fields.timeZoneId)
    setStart(fields.start)
    setEnd(fields.end)
    setCalendarId(fields.calendarId)
  }

  function closeEditor() {
    if (busy) return
    restoreServerFields()
    setEditing(false)
    setError('')
  }

  useEffect(() => {
    const zone = suggestion.timeZoneId?.trim() ?? ''
    setTitle(suggestion.title)
    setDescription(suggestion.description ?? '')
    setPriority(String(suggestion.priority))
    setDue(toLocalInputValue(suggestion.due))
    setTaskBookId(suggestion.taskBookId ?? '')
    setTimeZoneId(zone)
    setStart(toEventTimeZoneInput(suggestion.start, zone))
    setEnd(toEventTimeZoneInput(suggestion.end, zone))
    setCalendarId(suggestion.calendarId ?? '')
    setEditing(false)
    setError('')
  }, [
    suggestion.calendarId,
    suggestion.description,
    suggestion.due,
    suggestion.end,
    suggestion.priority,
    suggestion.revision,
    suggestion.start,
    suggestion.taskBookId,
    suggestion.timeZoneId,
    suggestion.title,
  ])

  function changeTimeZone(value: string) {
    setTimeZoneId(value)
    const zone = value.trim()
    if (!isIanaTimeZone(zone)) return
    if (!start && suggestion.start)
      setStart(toEventTimeZoneInput(suggestion.start, zone))
    if (!end && suggestion.end)
      setEnd(toEventTimeZoneInput(suggestion.end, zone))
  }

  async function save() {
    if (!title.trim()) {
      setError('建议标题不能为空。')
      return
    }
    let body: UpdateNoteTaskSuggestion
    if (isTask) {
      body = {
        expectedRevision: suggestion.revision,
        title: title.trim(),
        description: description.trim() || null,
        priority: Number(priority),
        due: fromLocalInputValue(due),
        taskBookId: taskBookId || null,
        calendarId: calendarId || null,
        start: null,
        end: null,
        timeZoneId: null,
      }
    } else {
      const zone = timeZoneId.trim()
      if (!isIanaTimeZone(zone)) {
        setError(zone ? '日程时区必须是有效的 IANA 时区。' : '请先填写日程的 IANA 时区。')
        return
      }
      if (!start || !end) {
        setError('日程必须同时填写开始和结束时间。')
        return
      }
      let startIso: string | null
      let endIso: string | null
      try {
        startIso = fromEventTimeZoneInput(start, zone)
        endIso = fromEventTimeZoneInput(end, zone)
      } catch (failure) {
        setError(errorText(failure))
        return
      }
      if (!startIso || !endIso) {
        setError('日程必须同时填写开始和结束时间。')
        return
      }
      if (Date.parse(endIso) <= Date.parse(startIso)) {
        setError('日程结束时间必须晚于开始时间。')
        return
      }
      body = {
        expectedRevision: suggestion.revision,
        title: title.trim(),
        description: description.trim() || null,
        priority: Number(priority),
        due: null,
        taskBookId: null,
        calendarId: calendarId || null,
        start: startIso,
        end: endIso,
        timeZoneId: zone,
      }
    }
    setBusy('save')
    setError('')
    try {
      await noteTaskSuggestionsApi.update(suggestion.id, body)
      if (confirmIntent.kind === 'ready') {
        clearConfirmIntent(userId, serverBinding, suggestion.id, confirmIntent.value.requestId)
      }
      setConfirmIntent({ kind: 'none' })
      setEditing(false)
      await onChanged(`建议已保存；请核对后再确认创建${isTask ? '任务' : '日程'}。`)
    } catch (failure) {
      setError(`${failureText(failure, showTechnicalDetails, '保存未确认，请刷新核对')}。服务器记录未在本机改写，请刷新后重新核对修订。`)
    } finally {
      setBusy('')
    }
  }

  async function dismiss() {
    setBusy('dismiss')
    setError('')
    try {
      await noteTaskSuggestionsApi.dismiss(suggestion.id, { expectedRevision: suggestion.revision })
      await onChanged('建议已忽略；不会创建任务或日程，历史记录保留。')
    } catch (failure) {
      setError(`${failureText(failure, showTechnicalDetails, '忽略未确认，请刷新核对')}。页面不会把失败当成功；请刷新核对当前状态。`)
    } finally {
      setBusy('')
    }
  }

  async function restore() {
    setBusy('restore')
    setError('')
    try {
      await noteTaskSuggestionsApi.restore(suggestion.id, { expectedRevision: suggestion.revision })
      await onChanged('已恢复该建议；相同稳定事项的忽略状态已解除。')
    } catch (failure) {
      setError(`${failureText(failure, showTechnicalDetails, '恢复未确认，请刷新核对')}。请刷新后核对该事项的最新状态。`)
    } finally {
      setBusy('')
    }
  }

  async function reconcileConfirm() {
    if (busy) return
    setBusy('reconcile')
    setError('')
    let current: NoteTaskSuggestion
    try {
      current = await noteTaskSuggestionsApi.get(suggestion.id)
    } catch (failure) {
      setError(`${failureText(failure, showTechnicalDetails, '服务器状态暂时无法核对，请刷新后再试')}。未核对到服务器当前状态，本机确认记录保持锁定。`)
      setBusy('')
      return
    }

    const pendingIntent = confirmIntent.kind === 'ready' ? confirmIntent.value : null
    resetConfirmIntent(userId, serverBinding, suggestion.id)
    setConfirmIntent({ kind: 'none' })
    let message: string
    let created: NoteTaskSuggestion | undefined
    if (current.status === 'Confirmed') {
      const currentTargetId = current.kind === 'Task' ? current.taskId : current.eventId
      if (pendingIntent?.action === 'LinkExisting' && currentTargetId === pendingIntent.targetId) {
        message = `服务器显示已关联${isTask ? '任务' : '日程'}；本机冻结请求已清理。`
      } else if (pendingIntent?.action === 'Recreate' &&
          currentTargetId && currentTargetId !== pendingIntent.previousTargetId) {
        message = `服务器显示已重新添加${isTask ? '任务' : '日程'}；原对象记录仍保留。`
        created = current
      } else if (pendingIntent?.action === 'LinkExisting' || pendingIntent?.action === 'Recreate') {
        message = '服务器显示关联已变化；本机冻结请求已清理，请核对当前对象。'
      } else {
        message = pendingIntent?.action === 'CreateSeparate'
          ? `服务器显示已另建${isTask ? '任务' : '日程'}；本机冻结请求已清理。`
          : `服务器显示已加入${isTask ? '任务' : '日程'}；本机冻结请求已清理。`
        created = current
      }
    } else if (current.status === 'Dismissed') {
      message = '服务器显示该建议已忽略；本机冻结的确认请求已清理。'
    } else if (current.revision !== suggestion.revision) {
      message = '服务器上的建议内容已更新；本机旧确认记录已清理，请核对最新内容后重新编辑或忽略。'
    } else {
      message = '服务器仍为待确认，原确认请求没有创建任务或日程；本机冻结记录已清理，可安全重新编辑或忽略。'
    }
    try {
      await onChanged(message, created)
    } catch {
      setError('服务器状态已核对且本机确认记录已清理，但建议列表刷新失败；请点击“刷新建议”后再操作。')
    } finally {
      setBusy('')
    }
  }

  async function resolveSuggestion(
    action: SuggestionResolutionAction,
    targetId?: string,
    previousTargetId?: string,
  ) {
    if (confirmIntent.kind === 'blocked') {
      setError(confirmIntent.message)
      return
    }
    let resolutionIntent = frozenConfirm
    if (!resolutionIntent) {
      const requestId = createAiRequestId()
      const storageError = saveConfirmIntent(
        userId, serverBinding, suggestion.id, suggestion.revision, requestId,
        action, targetId, previousTargetId)
      if (storageError) {
        setError(storageError)
        return
      }
      resolutionIntent = {
        requestId,
        revision: suggestion.revision,
        action,
        ...(action === 'LinkExisting' ? { targetId } : {}),
        ...(action === 'Recreate' ? { previousTargetId } : {}),
      }
      setConfirmIntent({
        kind: 'ready',
        value: resolutionIntent,
      })
    }
    setBusy('confirm')
    setError('')
    try {
      const request = {
        requestId: resolutionIntent.requestId,
        expectedRevision: resolutionIntent.revision,
      }
      const confirmed = resolutionIntent.action === 'LinkExisting'
        ? await noteTaskSuggestionsApi.linkExisting(suggestion.id, {
            ...request,
            targetId: resolutionIntent.targetId!,
          })
        : resolutionIntent.action === 'Recreate'
          ? await noteTaskSuggestionsApi.recreate(suggestion.id, {
              ...request,
              expectedPreviousTargetId: resolutionIntent.previousTargetId!,
            })
          : await noteTaskSuggestionsApi.confirm(suggestion.id, {
              ...request,
              ...(resolutionIntent.action === 'CreateSeparate' ? { createSeparate: true } : {}),
            })
      clearConfirmIntent(userId, serverBinding, suggestion.id, resolutionIntent.requestId)
      setConfirmIntent({ kind: 'none' })
      setDuplicateCandidate(null)
      setRecreateOpen(false)
      setLinkOpen(false)
      const message = resolutionIntent.action === 'LinkExisting'
        ? `已关联现有${isTask ? '任务' : '日程'}；卡片现在读取该对象的当前内容。`
        : resolutionIntent.action === 'Recreate'
          ? `已重新添加${isTask ? '任务' : '日程'}；原对象记录和关联历史仍保留。`
          : resolutionIntent.action === 'CreateSeparate'
            ? `已按你的选择另建${isTask ? '任务' : '日程'}。`
            : isTask
              ? confirmed.taskBookId
                ? '已在所选任务本中加入任务。'
                : '已加入收件箱任务。'
              : confirmed.calendarId
                ? '已在目标日历加入日程。'
                : '已在默认日历加入日程。'
      await onChanged(message, resolutionIntent.action === 'LinkExisting' ? undefined : confirmed)
    } catch (failure) {
      setError(failure instanceof ApiError && failure.status === 409
        ? showTechnicalDetails
          ? `${errorText(failure)}。服务器拒绝了本次操作；请核对服务器当前状态后再决定下一步。`
          : '服务器拒绝了本次操作，请先核对服务器当前状态。'
        : `${failureText(failure, showTechnicalDetails, '确认状态未确认，请刷新核对')}。${showTechnicalDetails
          ? '操作请求标识已冻结；重试会沿用同一请求和目标。'
          : '本次操作状态已保留；重试会沿用原请求。'}`)
    } finally {
      setBusy('')
    }
  }

  const confirmed = suggestion.status === 'Confirmed'
  const dismissed = suggestion.status === 'Dismissed'
  const targetState = suggestion.linkedObject?.state

  return <div className="rounded-ctl border border-border p-3">
    <div className="flex flex-wrap items-start justify-between gap-2">
      <div className="min-w-0 flex-1">
        {editing
          ? <Dialog open={editing} onOpenChange={(open) => { if (!open) closeEditor() }}>
              <DialogContent className="max-w-[760px]">
                <DialogHeader title={isTask ? '编辑任务建议' : '编辑日程建议'}
                  description="保存后请核对字段，再决定是否加入任务或日程。" />
                <DialogBody className="space-y-3">
                  <div className="space-y-3">
                    <div>
                      <Label htmlFor={`task-suggestion-title-${suggestion.id}`}>
                        {isTask ? '任务标题' : '日程标题'}
                      </Label>
                      <Input id={`task-suggestion-title-${suggestion.id}`} value={title}
                        maxLength={255} onChange={(event) => setTitle(event.target.value)} />
                    </div>
                    <div>
                      <Label htmlFor={`task-suggestion-description-${suggestion.id}`}>
                        {isTask ? '任务说明' : '日程说明'}
                      </Label>
                      <Textarea id={`task-suggestion-description-${suggestion.id}`} value={description}
                        maxLength={20000} onChange={(event) => setDescription(event.target.value)} />
                    </div>
                    <div className="grid gap-3 sm:grid-cols-2">
                      <div>
                        <Label htmlFor={`task-suggestion-priority-${suggestion.id}`}>优先级</Label>
                        <Select id={`task-suggestion-priority-${suggestion.id}`} ariaLabel="优先级"
                          value={priority} onValueChange={setPriority} options={priorityOptions} className="w-full" />
                      </div>
                      {isTask
                        ? <div>
                            <Label htmlFor={`task-suggestion-due-${suggestion.id}`}>截止时间（可选）</Label>
                            <Input id={`task-suggestion-due-${suggestion.id}`} type="datetime-local"
                              value={due} onChange={(event) => setDue(event.target.value)} />
                          </div>
                        : <div>
                            <Label htmlFor={`task-suggestion-timezone-${suggestion.id}`}>IANA 时区</Label>
                            <Input id={`task-suggestion-timezone-${suggestion.id}`} value={timeZoneId}
                              maxLength={100} placeholder="例如 Asia/Shanghai"
                              aria-invalid={!validTimeZone}
                              onChange={(event) => changeTimeZone(event.target.value)} />
                            <p className="mt-1 text-[11px] leading-5 text-text-4">
                              {!timeZoneId.trim()
                                ? '缺少时区时不会推断或使用浏览器时区。'
                                : !validTimeZone
                                  ? '时区无效，需要填写 IANA 名称。'
                                  : '开始和结束时间按该时区解释。'}
                            </p>
                          </div>}
                    </div>
                    {isTask
                      ? <div className="grid gap-3 sm:grid-cols-2">
                          <div>
                            <Label htmlFor={`task-suggestion-book-${suggestion.id}`}>任务归属</Label>
                            <Select id={`task-suggestion-book-${suggestion.id}`} ariaLabel="任务归属"
                              value={taskBookId} onValueChange={setTaskBookId}
                              options={[
                                { value: '', label: '收件箱' },
                                ...taskBooks.map((book) => ({ value: book.id, label: book.name })),
                              ]} className="w-full" />
                          </div>
                          <div>
                            <Label htmlFor={`task-suggestion-calendar-${suggestion.id}`}>目标日历（可选）</Label>
                            <Select id={`task-suggestion-calendar-${suggestion.id}`} ariaLabel="目标日历"
                              value={calendarId} onValueChange={setCalendarId}
                              options={calendarOptions} className="w-full" />
                          </div>
                        </div>
                      : <div className="grid gap-3 sm:grid-cols-3">
                          <div>
                            <Label htmlFor={`task-suggestion-start-${suggestion.id}`}>开始时间</Label>
                            <Input id={`task-suggestion-start-${suggestion.id}`} type="datetime-local"
                              value={start} onChange={(event) => setStart(event.target.value)} />
                          </div>
                          <div>
                            <Label htmlFor={`task-suggestion-end-${suggestion.id}`}>结束时间</Label>
                            <Input id={`task-suggestion-end-${suggestion.id}`} type="datetime-local"
                              value={end} onChange={(event) => setEnd(event.target.value)} />
                          </div>
                          <div>
                            <Label htmlFor={`task-suggestion-calendar-${suggestion.id}`}>目标日历</Label>
                            <Select id={`task-suggestion-calendar-${suggestion.id}`} ariaLabel="目标日历"
                              value={calendarId} onValueChange={setCalendarId}
                              options={calendarOptions} className="w-full" />
                          </div>
                        </div>}
                  </div>
                  {error && <InlineAlert tone="crit" title="保存未确认">{error}</InlineAlert>}
                </DialogBody>
                <DialogFooter>
                  <Button size="sm" variant="ghost" disabled={Boolean(busy)} onClick={closeEditor}>取消</Button>
                  <Button size="sm" variant="primary" loading={busy === 'save'} onClick={() => void save()}>
                    {showTechnicalDetails ? '保存修订' : '保存修改'}
                  </Button>
                </DialogFooter>
              </DialogContent>
            </Dialog>
          : <>
              <div className="flex flex-wrap items-center gap-2">
                <span className="text-sm font-medium text-text-1">{suggestion.title}</span>
                <StatusBadge tone={statusTone(suggestion)}>{suggestionStatusLabel(suggestion)}</StatusBadge>
                <StatusBadge tone="neutral" size="xs">{isTask ? '任务' : '日程'}</StatusBadge>
                <StatusBadge tone="neutral" size="xs">优先级 {priorityLabel(suggestion.priority)}</StatusBadge>
                {suggestion.due && <span className="text-xs text-text-3">截止 {toLocalInputValue(suggestion.due).replace('T', ' ')}</span>}
              </div>
              {suggestion.description && <p className="mt-1 whitespace-pre-wrap text-xs leading-5 text-text-2">{suggestion.description}</p>}
              {!isTask && <p className="mt-1 text-xs text-text-3">
                日程时间：{formatEventRange(
                  suggestion.start, suggestion.end, suggestion.timeZoneId)}
              </p>}
              {suggestion.sourceReference && <p className="mt-2 border-l-2 border-border pl-2 text-xs leading-5 text-text-3">
                来源短句：{suggestion.sourceReference}
              </p>}
              {suggestion.actionReference && <p className="mt-1 border-l-2 border-border pl-2 text-xs leading-5 text-text-3">
                行动引用：{suggestion.actionReference}
              </p>}
              <div className="mt-2 flex flex-wrap gap-x-3 gap-y-1 text-[11px] text-text-4">
                <span>{suggestion.stableItemKey
                  ? '来源与行动引用唯一核验，可跨版本关联'
                  : suggestion.sourceReference
                    ? '来源或行动引用未唯一核验，需人工核对'
                    : '未提供来源短句，无法自动跨版本关联'}</span>
                {showTechnicalDetails && suggestion.stableItemKey && <span>稳定事项键：{suggestion.stableItemKey}</span>}
                {showTechnicalDetails && suggestion.resolution && <span>处理方式：{suggestion.resolution}</span>}
              </div>
            </>}
      </div>
      {!editing && draft && <div className="flex flex-wrap gap-2">
        {confirmLocked && <Button size="sm" variant="ghost"
          disabled={Boolean(busy)} loading={busy === 'reconcile'}
          onClick={() => void reconcileConfirm()}>核对服务器状态</Button>}
        <Button size="sm"
          onClick={() => {
            restoreServerFields()
            setEditing(true)
          }}
          disabled={Boolean(busy) || confirmLocked}>编辑</Button>
        <TwoStepButton size="sm" variant="danger-soft" disabled={Boolean(busy) || confirmLocked}
          onConfirm={dismiss} armLabel="再次点击确认忽略">忽略</TwoStepButton>
        {frozenConfirm
          ? <TwoStepButton size="sm" variant="primary" disabled={Boolean(busy) || Boolean(confirmBlocked)}
              onConfirm={() => resolveSuggestion(
                frozenConfirm.action, frozenConfirm.targetId, frozenConfirm.previousTargetId)}
              armLabel="按原请求再次确认">重试未确认的操作</TwoStepButton>
          : <>
              {!requiresExplicitChoice && <TwoStepButton size="sm" variant="primary"
                  disabled={Boolean(busy) || Boolean(confirmBlocked) || !eventReady}
                  onConfirm={() => resolveSuggestion('Create')}
                  armLabel={isTask ? '再次点击确认加入任务' : '再次点击确认加入日程'}>
                  {isTask ? '确认加入任务' : '确认加入日程'}
                </TwoStepButton>}
              <Button size="sm" variant="secondary" disabled={Boolean(busy) || Boolean(confirmBlocked)}
                onClick={openLinkDialog}><Search className="size-4" aria-hidden />关联已有</Button>
              <TwoStepButton size="sm" variant="ghost"
                disabled={Boolean(busy) || Boolean(confirmBlocked) || !eventReady}
                onConfirm={() => resolveSuggestion('CreateSeparate')}
                armLabel={isTask ? '再次点击明确另建任务' : '再次点击明确另建日程'}>
                明确另建
              </TwoStepButton>
            </>}
      </div>}
      {!editing && dismissed && <div className="flex flex-wrap gap-2">
        <TwoStepButton size="sm" variant="ghost" disabled={Boolean(busy)}
          onConfirm={restore} armLabel="再次点击恢复建议">恢复</TwoStepButton>
      </div>}
      {!editing && confirmed && targetState === 'Deleted' && <div className="flex flex-wrap gap-2">
        {confirmLocked && <Button size="sm" variant="ghost" disabled={Boolean(busy)}
          loading={busy === 'reconcile'} onClick={() => void reconcileConfirm()}>核对服务器状态</Button>}
        <Button size="sm" variant="primary" disabled={Boolean(busy) || Boolean(confirmBlocked) ||
          Boolean(frozenConfirm && frozenConfirm.action !== 'Recreate')}
          onClick={() => setRecreateOpen(true)}>{frozenConfirm ? '重试未确认的操作' : '重新添加'}</Button>
      </div>}
    </div>
    {!editing && draft && (suggestion.possibleDuplicates?.length ?? 0) > 0 && <div className="mt-3 space-y-2 rounded-ctl border border-warn-border bg-warn-soft p-3">
      <p className="text-xs font-medium text-text-1">发现可能重复的已加入事项。请核对后关联已有对象，或明确选择另建。</p>
      {suggestion.possibleDuplicates?.map((candidate) => <div key={`${candidate.suggestionId}/${candidate.targetId}`} className="flex flex-wrap items-center justify-between gap-2 rounded-ctl border border-border bg-surface px-3 py-2">
        <div className="min-w-0">
          <p className="text-xs font-medium text-text-1">{candidate.linkedObject.title ?? '对象内容待核对'}</p>
          <p className="mt-1 text-[11px] text-text-3">{candidate.resolution === 'Linked' ? '之前关联的对象' : '之前创建的对象'}{candidate.confirmedAt ? ` · ${toLocalInputValue(candidate.confirmedAt).replace('T', ' ')}` : ''}</p>
        </div>
        <Button size="sm" variant="secondary" disabled={Boolean(busy) || Boolean(confirmBlocked)}
          onClick={() => setDuplicateCandidate(candidate)}>核对可能重复</Button>
      </div>)}
    </div>}
    {!editing && confirmed && suggestion.linkedObject && <LinkedObjectDetails
      suggestion={suggestion} object={suggestion.linkedObject} calendars={calendars} taskBooks={taskBooks} />}
    {!editing && confirmed && (suggestion.linkHistory?.length ?? 0) > 0 && <details className="mt-3 rounded-ctl border border-border px-3 py-2">
      <summary className="cursor-pointer text-xs font-medium text-text-2">关联历史（{suggestion.linkHistory?.length}）</summary>
      <ol className="mt-2 space-y-2">{suggestion.linkHistory?.map((link, index) => <li key={`${link.targetId}/${link.linkedAt}/${index}`} className="flex flex-wrap items-center justify-between gap-x-3 gap-y-1 text-xs text-text-3">
        <span>{link.isCurrent ? '当前关联' : '历史关联'} · {link.kind === 'Task' ? '任务' : '日程'} · {link.resolution === 'Linked' ? '关联已有' : '新建'} · {toLocalInputValue(link.linkedAt).replace('T', ' ')}</span>
        {showTechnicalDetails && <span>{link.targetId}</span>}
      </li>)}</ol>
    </details>}
    {!editing && eventHint && <InlineAlert tone="warn" className="mt-3">{eventHint}</InlineAlert>}
    {confirmBlocked && <InlineAlert tone="warn" className="mt-3">{confirmBlocked}</InlineAlert>}
    {!editing && !duplicateCandidate && !recreateOpen && error && <InlineAlert tone="crit" className="mt-3">{error}</InlineAlert>}
    <Dialog open={linkOpen} onOpenChange={(open) => {
      if (!open && !busy) {
        setLinkOpen(false)
        setError('')
      }
    }}>
      {linkOpen && <DialogContent className="max-w-[720px]">
        <DialogHeader title={isTask ? '关联已有任务' : '关联已有日程'}
          description="关联只记录事项来源，不会修改已有对象的内容。" />
        <DialogBody className="space-y-3">
          <div className="space-y-1">
            <Label htmlFor={`suggestion-link-query-${suggestion.id}`}>搜索标题或说明</Label>
            <Input id={`suggestion-link-query-${suggestion.id}`} value={linkQuery}
              maxLength={100} onChange={(event) => setLinkQuery(event.target.value)} />
          </div>
          {linkQuery.trim().length < 2
            ? <p className="text-xs text-text-3">请输入至少 2 个字进行搜索。</p>
            : linkCandidates.isPending
              ? <Skeleton className="h-20" />
              : linkCandidates.isError
                ? <InlineAlert tone="crit" title="现有对象未能读取">
                    {failureText(linkCandidates.error, showTechnicalDetails, '请刷新后重新搜索。')}
                  </InlineAlert>
                : !linkCandidates.data?.items.length
                  ? <EmptyState size="sm" title="没有匹配的现有对象" description="修改搜索词后重试，或返回明确选择另建。" />
                  : <ul className="max-h-80 space-y-2 overflow-y-auto">
                      {linkCandidates.data.items.map((candidate) => <li key={candidate.targetId}
                        className="flex flex-wrap items-center justify-between gap-3 rounded-ctl border border-border bg-surface px-3 py-2">
                        <div className="min-w-0 flex-1">
                          <div className="flex flex-wrap items-center gap-2">
                            <span className="text-sm font-medium text-text-1">
                              {candidate.linkedObject.title ?? '对象内容待核对'}
                            </span>
                            <StatusBadge tone={candidate.linkedObject.state === 'Deleted' ||
                              candidate.linkedObject.state === 'Missing' ? 'warn' : 'neutral'} size="xs">
                              {objectStateNames[candidate.linkedObject.state] ?? candidate.linkedObject.state}
                            </StatusBadge>
                          </div>
                          {candidate.linkedObject.description && <p className="mt-1 whitespace-pre-wrap text-xs text-text-3">
                            {candidate.linkedObject.description}
                          </p>}
                          {candidate.kind === 'Task' && candidate.linkedObject.due &&
                            <p className="mt-1 text-xs text-text-3">
                              截止：{toLocalInputValue(candidate.linkedObject.due).replace('T', ' ')}
                            </p>}
                          {candidate.kind === 'Event' &&
                            <p className="mt-1 text-xs text-text-3">日程时间：{formatEventRange(
                              candidate.linkedObject.start, candidate.linkedObject.end,
                              candidate.linkedObject.timeZoneId)}</p>}
                        </div>
                        <Button size="sm" variant="secondary" disabled={Boolean(busy) || Boolean(confirmBlocked) ||
                          candidate.linkedObject.state === 'Deleted' || candidate.linkedObject.state === 'Missing'}
                          onClick={() => void resolveSuggestion('LinkExisting', candidate.targetId)}>
                          关联此对象
                        </Button>
                      </li>)}
                    </ul>}
          {confirmBlocked && <InlineAlert tone="warn">{confirmBlocked}</InlineAlert>}
          {error && <InlineAlert tone="crit" title="关联未确认">{error}</InlineAlert>}
        </DialogBody>
        <DialogFooter>
          {confirmLocked && <Button size="sm" variant="ghost" disabled={Boolean(busy)}
            loading={busy === 'reconcile'} onClick={() => void reconcileConfirm()}>核对服务器状态</Button>}
          <Button size="sm" variant="ghost" disabled={Boolean(busy)}
            onClick={() => { setLinkOpen(false); setError('') }}>取消</Button>
        </DialogFooter>
      </DialogContent>}
    </Dialog>
    <Dialog open={Boolean(duplicateCandidate)} onOpenChange={(open) => {
      if (!open && !busy) {
        setDuplicateCandidate(null)
        setError('')
      }
    }}>
      {duplicateCandidate && <DialogContent className="max-w-[820px]">
        <DialogHeader title="核对可能重复事项"
          description="关联已有只记录事项来源，不会修改已有任务或日程的字段。" />
        <DialogBody className="space-y-3">
          <div className="grid gap-3 md:grid-cols-2">
            <section className="rounded-ctl border border-border p-3">
              <h3 className="text-xs font-semibold text-text-1">本次建议</h3>
              <p className="mt-2 text-sm font-medium text-text-1">{suggestion.title}</p>
              {suggestion.description && <p className="mt-1 whitespace-pre-wrap text-xs leading-5 text-text-2">{suggestion.description}</p>}
              {!isTask && <p className="mt-2 text-xs text-text-3">日程时间：{formatEventRange(
                suggestion.start, suggestion.end, suggestion.timeZoneId)}</p>}
              {isTask && suggestion.due && <p className="mt-2 text-xs text-text-3">截止：{toLocalInputValue(suggestion.due).replace('T', ' ')}</p>}
              <p className="mt-2 text-xs text-text-3">优先级：{priorityLabel(suggestion.priority)}</p>
              <p className="text-xs text-text-3">{isTask ? '任务归属' : '目标日历'}：{suggestionDestination}</p>
              {suggestion.sourceReference && <p className="mt-2 border-l-2 border-border pl-2 text-xs leading-5 text-text-3">
                来源短句：{suggestion.sourceReference}
              </p>}
              {suggestion.actionReference && <p className="mt-1 border-l-2 border-border pl-2 text-xs leading-5 text-text-3">
                行动引用：{suggestion.actionReference}
              </p>}
            </section>
            <section className="rounded-ctl border border-border p-3">
              <h3 className="text-xs font-semibold text-text-1">已加入的对象</h3>
              <p className="mt-1 text-[11px] text-text-3">{duplicateCandidate.resolution === 'Linked' ? '之前关联的对象' : '之前创建的对象'}{duplicateCandidate.confirmedAt ? ` · ${toLocalInputValue(duplicateCandidate.confirmedAt).replace('T', ' ')}` : ''}</p>
              <LinkedObjectDetails
                suggestion={{ ...suggestion, kind: duplicateCandidate.kind,
                  taskId: duplicateCandidate.kind === 'Task' ? duplicateCandidate.targetId : null,
                  eventId: duplicateCandidate.kind === 'Event' ? duplicateCandidate.targetId : null }}
                object={duplicateCandidate.linkedObject} calendars={calendars} taskBooks={taskBooks}
                targetId={duplicateCandidate.targetId} />
            </section>
          </div>
          {confirmBlocked && <InlineAlert tone="warn">{confirmBlocked}</InlineAlert>}
          {frozenConfirm && <InlineAlert tone="warn">上一操作已固定请求身份和目标。重试会沿用原操作，或先核对服务器状态。</InlineAlert>}
          {duplicateCandidate.linkedObject.state === 'Deleted' && <InlineAlert tone="warn">
            此关联对象已删除。你可以保留历史并明确重新添加一个替代对象。
          </InlineAlert>}
          {error && <InlineAlert tone="crit" title="操作未确认">{error}</InlineAlert>}
        </DialogBody>
        <DialogFooter>
          <Button size="sm" variant="ghost" disabled={Boolean(busy)}
            onClick={() => { setDuplicateCandidate(null); setError('') }}>取消</Button>
          {confirmLocked && <Button size="sm" variant="ghost" disabled={Boolean(busy)}
            loading={busy === 'reconcile'} onClick={() => void reconcileConfirm()}>核对服务器状态</Button>}
          {frozenConfirm && <TwoStepButton size="sm" variant="primary" disabled={Boolean(busy) || Boolean(confirmBlocked)}
            onConfirm={() => resolveSuggestion(
              frozenConfirm.action, frozenConfirm.targetId, frozenConfirm.previousTargetId)}
            armLabel="按原请求再次确认">重试原操作</TwoStepButton>}
          {!confirmLocked && <>
            <Button size="sm" variant="secondary" disabled={Boolean(busy) ||
              duplicateCandidate.linkedObject.state === 'Deleted' || duplicateCandidate.linkedObject.state === 'Missing'}
              onClick={() => void resolveSuggestion('LinkExisting', duplicateCandidate.targetId)}>关联已有</Button>
            {duplicateCandidate.linkedObject.state === 'Deleted' && <Button size="sm" variant="primary"
              disabled={Boolean(busy) || Boolean(confirmBlocked) || !eventReady}
              onClick={() => void resolveSuggestion('Recreate', undefined, duplicateCandidate.targetId)}>
              确认重新添加
            </Button>}
            <Button size="sm" variant="primary" disabled={Boolean(busy) || !eventReady}
              onClick={() => void resolveSuggestion('CreateSeparate')}>明确另建一条</Button>
          </>}
        </DialogFooter>
      </DialogContent>}
    </Dialog>
    <Dialog open={recreateOpen} onOpenChange={(open) => {
      if (!open && !busy) {
        setRecreateOpen(false)
        setError('')
      }
    }}>
      <DialogContent>
        <DialogHeader title={isTask ? '重新添加任务' : '重新添加日程'}
          description="将使用当前建议字段新建对象，原对象的删除记录与关联历史会保留。" />
        <DialogBody className="space-y-3">
          {suggestion.linkedObject && <LinkedObjectDetails suggestion={suggestion}
            object={suggestion.linkedObject} calendars={calendars} taskBooks={taskBooks} />}
          <div className="rounded-ctl border border-border p-3">
            <p className="text-xs font-semibold text-text-1">将要重新添加</p>
            <p className="mt-1 text-sm font-medium text-text-1">{suggestion.title}</p>
            {suggestion.description && <p className="mt-1 whitespace-pre-wrap text-xs leading-5 text-text-2">{suggestion.description}</p>}
            {!isTask && <p className="mt-2 text-xs text-text-3">日程时间：{formatEventRange(
              suggestion.start, suggestion.end, suggestion.timeZoneId)}</p>}
          </div>
          {confirmBlocked && <InlineAlert tone="warn">{confirmBlocked}</InlineAlert>}
          {frozenConfirm && <InlineAlert tone="warn">上次重新添加的请求身份已固定，重试会沿用同一请求和原目标。</InlineAlert>}
          {error && <InlineAlert tone="crit" title="重新添加未确认">{error}</InlineAlert>}
        </DialogBody>
        <DialogFooter>
          <Button size="sm" variant="ghost" disabled={Boolean(busy)}
            onClick={() => { setRecreateOpen(false); setError('') }}>取消</Button>
          {confirmLocked && <Button size="sm" variant="ghost" disabled={Boolean(busy)}
            loading={busy === 'reconcile'} onClick={() => void reconcileConfirm()}>核对服务器状态</Button>}
          <Button size="sm" variant="primary" disabled={Boolean(busy) || Boolean(confirmBlocked) || !eventReady}
            loading={busy === 'confirm' && frozenConfirm?.action === 'Recreate'}
            onClick={() => void resolveSuggestion('Recreate', undefined,
              isTask ? suggestion.taskId ?? undefined : suggestion.eventId ?? undefined)}>
            {frozenConfirm ? '按原请求重试' : '确认重新添加'}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </div>
}

function priorityLabel(value: number) {
  return value === 1 ? '低' : value === 9 ? '高' : '中'
}
