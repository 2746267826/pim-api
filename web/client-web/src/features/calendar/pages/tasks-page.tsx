import { useEffect, useMemo, useRef, useState } from 'react'
import { useSearchParams } from 'react-router'
import { useQueries } from '@tanstack/react-query'
import { AnimatePresence, motion } from 'motion/react'
import { Plus, Search, Timer } from 'lucide-react'
import {
  useBatchDeleteTasks,
  useCalendars,
  useTaskBooks,
  useTaskDetail,
  useTasksInfinite,
  useTasksPaged,
  useToggleTaskComplete,
} from '../queries'
import { tasksApi } from '../api'
import { TaskEditorDialog } from '../components/task-editor-dialog'
import { TaskSegmentsDialog } from '../components/task-segments-dialog'
import { TaskDetailDialog } from '../components/entity-detail-dialogs'
import { DueText } from '../components/due-text'
import { TaskStatusFilter } from '../components/task-status-filter'
import { isKnownTaskStatus, TASK_STATUS } from '../types'
import type { TaskBookChoice, TaskListSort, TaskResponse, TasksPagedParams, TaskStatus } from '../types'
import { parseSearchFieldTarget } from '../../search/note-result-target'
import { useDueNow } from '../due-urgency'
import { todayBusinessDay } from '@/lib/businessDay'
import { formatDurationC, formatTime } from '@/lib/datetime'
import { getString, setString, STORAGE_KEYS } from '@/lib/storage'
import { celebrateOnce } from '@/lib/celebrate'
import { CountUp } from '@/components/motion/primitives'
import { Button, Card, Checkbox, Chip, EmptyState, InlineAlert, Input, PageHeader, Select, Skeleton, StatusBadge } from '@/components/ui'
import { notifyError } from '@/lib/notify'
import { cn } from '@/lib/utils'

const OPEN_STATUSES: TaskStatus[] = [TASK_STATUS.needsAction, TASK_STATUS.inProcess]
const UNASSIGNED = 'unassigned'
const QUICK_OPTIONS = [
  { key: 'inbox', value: true, label: '收集箱' },
  { key: 'dueToday', value: true, label: '今日截止' },
  { key: 'plannedToday', value: true, label: '今日已安排' },
  { key: 'priority', value: 9, label: '高优先' },
] as const
type QuickFilters = Pick<TasksPagedParams, (typeof QUICK_OPTIONS)[number]['key']>

function readSort(): TaskListSort {
  return getString(STORAGE_KEYS.calendarTaskSort) === 'priority' ? 'priority' : 'due'
}

const PRIORITY_BADGE: Record<number, { label: string; tone: 'crit' | 'warn' | 'neutral' }> = {
  9: { label: '高', tone: 'crit' },
  5: { label: '中', tone: 'warn' },
  1: { label: '低', tone: 'neutral' },
}

export function TasksPage() {
  const [params, setParams] = useSearchParams()
  const taskBookId = params.get('taskBookId') || undefined
  const withoutTaskBook = !taskBookId && params.get('withoutTaskBook') === 'true'
  const bookFilter = withoutTaskBook ? UNASSIGNED : taskBookId ?? ''
  const taskId = params.get('task')
  const searchFieldTarget = parseSearchFieldTarget(params)

  const [quick, setQuick] = useState<QuickFilters>({})
  const [statuses, setStatuses] = useState<TaskStatus[]>(OPEN_STATUSES)
  const [search, setSearch] = useState('')
  const [sortBy, setSortBy] = useState<TaskListSort>(readSort)
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [editorTask, setEditorTask] = useState<TaskResponse | null | undefined>(undefined)
  const [editorOpen, setEditorOpen] = useState(false)
  const [detailTask, setDetailTask] = useState<TaskResponse | null>(null)
  const [segmentsTask, setSegmentsTask] = useState<TaskResponse | null>(null)

  const booksQuery = useTaskBooks()
  const legacyQuery = useCalendars('task')
  const books = useMemo(() => {
    const byId = new Map<string, TaskBookChoice>()
    for (const book of booksQuery.data ?? []) byId.set(book.id, book)
    for (const book of legacyQuery.data ?? []) {
      if (!byId.has(book.id)) byId.set(book.id, { id: book.id, name: `${book.name}（旧任务簿）`, legacy: true })
    }
    return byId
  }, [booksQuery.data, legacyQuery.data])
  const bookChoices = [...books.values()]

  // 日期只用于刷新缓存，业务日的边界和计划段相交由服务端判定。
  const today = todayBusinessDay(new Date(useDueNow()))
  const filterDay = quick.dueToday || quick.plannedToday ? today : undefined
  const query = useMemo<TasksPagedParams>(
    () => ({
      ...quick,
      taskBookId,
      withoutTaskBook: withoutTaskBook || undefined,
      status: statuses.length > 0 ? statuses : undefined,
      search: search || undefined,
      sortBy,
      pageSize: 50,
    }),
    [quick, taskBookId, withoutTaskBook, statuses, search, sortBy],
  )
  const tasksQuery = useTasksInfinite(query, filterDay)
  const taskDetailQuery = useTaskDetail(taskId)
  const data = tasksQuery.data
  const isLoading = tasksQuery.isLoading
  const batchDelete = useBatchDeleteTasks()
  const toggleComplete = useToggleTaskComplete()

  const tasks = data?.items ?? []
  // 计时动作会让服务端任务状态变化：详情用列表里的实时对象，避免弹窗里停留陈旧快照
  const liveDetailTask = detailTask ? tasks.find((t) => t.id === detailTask.id) ?? detailTask : null
  const selectedIds = tasks.filter((task) => selected.has(task.id)).map((task) => task.id)

  useEffect(() => {
    setSelected(new Set())
  }, [query, filterDay])

  useEffect(() => {
    setDetailTask(taskDetailQuery.data ?? null)
  }, [taskDetailQuery.data, taskId])

  useEffect(() => {
    if (!taskId || !taskDetailQuery.isError) return
    notifyError(
      taskDetailQuery.error instanceof Error
        ? taskDetailQuery.error.message
        : '任务不存在或当前账号无权访问',
    )
  }, [taskDetailQuery.error, taskDetailQuery.isError, taskId])

  /*
   * 庆祝时刻：完成一个任务后，若「今日到期」集合从有未完成变为 0，
   * 放一次会话级 confetti（celebrateOnce 内部去重 + reduced-motion 短路）。
   * 今日集合走独立分页查询（key 在 ['calendar','tasks','paged'] 前缀下，
   * 会被 useToggleTaskComplete 的失效联动自动刷新）。
   */
  const duePulse = useTasksPaged({ dueToday: true, status: OPEN_STATUSES, page: 1, pageSize: 1 }, today)
  const pendingDue = duePulse.data?.totalCount
  const justCompletedRef = useRef(false)
  const prevPendingRef = useRef<number | null>(null)
  useEffect(() => {
    if (pendingDue == null) return
    const prev = prevPendingRef.current
    prevPendingRef.current = pendingDue
    if (justCompletedRef.current && prev !== null && prev > 0 && pendingDue === 0) {
      justCompletedRef.current = false
      celebrateOnce(`tasks-all-done-${today}`)
    }
  }, [pendingDue, today])

  function setTaskBook(id: string) {
    if (id === bookFilter) return
    setParams((p) => {
      const np = new URLSearchParams(p)
      np.delete('taskBookId')
      np.delete('withoutTaskBook')
      if (id === UNASSIGNED) np.set('withoutTaskBook', 'true')
      else if (id) np.set('taskBookId', id)
      return np
    })
  }

  function bookName(task: TaskResponse) {
    if (task.taskBookId) return books.get(task.taskBookId)?.name ?? '任务本不可用'
    if (task.calendarId) {
      if (!legacyQuery.data) return '任务本待确认'
      const book = books.get(task.calendarId)
      if (book?.legacy) return book.name
    }
    return '无任务本'
  }

  function toggleSelect(id: string, checked: boolean) {
    setSelected((prev) => {
      const next = new Set(prev)
      if (checked) next.add(id)
      else next.delete(id)
      return next
    })
  }

  function clearTaskDetailParam() {
    if (!taskId) return
    setParams((previous) => {
      const next = new URLSearchParams(previous)
      next.delete('task')
      next.delete('field')
      next.delete('index')
      return next
    }, { replace: true })
  }

  function closeTaskDetail() {
    setDetailTask(null)
    clearTaskDetailParam()
  }

  const bookFilters: TaskBookChoice[] = [
    { id: '', name: '全部任务本' },
    { id: UNASSIGNED, name: '未指定任务本' },
    ...bookChoices,
  ]

  return (
    <div className="flex h-full min-h-0 flex-col">
      <PageHeader
        title="任务"
        subtitle={data ? `共 ${data.totalCount} 条` : undefined}
        actions={
          <Button
            variant="primary"
            size="sm"
            onClick={() => {
              setEditorTask(null)
              setEditorOpen(true)
            }}
          >
            <Plus className="size-4" aria-hidden /> 新建任务
          </Button>
        }
      />

      <div className="mb-3 flex flex-wrap items-center gap-2">
        <div className="relative min-w-40 flex-1">
          <Search className="pointer-events-none absolute top-2.5 left-2.5 size-4 text-text-4" aria-hidden />
          <Input
            aria-label="搜索任务标题"
            placeholder="搜索任务标题…"
            className="w-full pl-8"
            value={search}
            onChange={(event) => setSearch(event.target.value)}
          />
        </div>
        <Select
          ariaLabel="筛选任务本"
          className="max-w-full min-w-0 sm:max-w-64 [&>span:first-child]:truncate"
          value={bookFilter}
          onValueChange={setTaskBook}
          options={bookFilters.map(({ id, name, taskCount }) => ({
            value: id,
            label: taskCount == null ? name : `${name} (${taskCount})`,
          }))}
          placeholder="任务本待确认"
        />
        <Select<TaskListSort>
          ariaLabel="任务排序"
          value={sortBy}
          onValueChange={(value) => {
            setSortBy(value)
            setString(STORAGE_KEYS.calendarTaskSort, value)
          }}
          options={[
            { value: 'due', label: '截止时间（近到远）' },
            { value: 'priority', label: '优先级（高到低）' },
          ]}
        />
      </div>

      <div className="mb-3 flex flex-wrap items-center gap-2">
        <div className="flex flex-wrap gap-1.5" role="group" aria-label="快捷筛选">
          {QUICK_OPTIONS.map(({ key, label, value }) => (
            <Chip
              key={key}
              active={quick[key] === value}
              onClick={() => setQuick({ ...quick, [key]: quick[key] ? undefined : value })}
            >
              {label}
            </Chip>
          ))}
        </div>
        <Button
          variant="ghost"
          size="sm"
          onClick={() => {
            setQuick({})
            setSearch('')
            setStatuses(OPEN_STATUSES)
            setTaskBook('')
          }}
        >
          重置筛选
        </Button>
      </div>
      <div className="mb-3">
        <TaskStatusFilter selected={statuses} onChange={setStatuses} />
      </div>

      <div className="flex min-h-0 flex-1 gap-4">
        {/* 任务本树（任务本列表，选中进 URL）+ 优先级分布 */}
        <aside className="hidden w-52 shrink-0 md:block">
          <Card className="p-2">
            {bookFilters.map((book) => (
              <button
                key={book.id}
                type="button"
                aria-pressed={bookFilter === book.id}
                onClick={() => setTaskBook(book.id)}
                className={cn(
                  'flex h-8 w-full items-center gap-2 rounded-ctl px-2 text-[13px] transition-colors',
                  bookFilter === book.id ? 'bg-primary-soft text-primary-hover' : 'text-text-2 hover:bg-surface',
                )}
              >
                <span className="min-w-0 flex-1 truncate text-left">{book.name}</span>
                {book.taskCount != null && <span className="tnum text-[11px] text-text-4">{book.taskCount}</span>}
              </button>
            ))}
          </Card>
          <PriorityBars />
        </aside>

        {/* 任务列表 */}
        <div className={cn('min-w-0 flex-1', selectedIds.length > 0 && 'pb-24')}>
          {isLoading ? (
            <div className="space-y-2">
              {Array.from({ length: 6 }, (_, i) => (
                <Skeleton key={i} className="h-12" />
              ))}
            </div>
          ) : tasksQuery.isError && !data ? (
            /* 查询失败必须与「空结果」区分：空态会误导用户以为没有任务 */
            <Card>
              <EmptyState
                title="任务加载失败"
                description={tasksQuery.error instanceof Error ? tasksQuery.error.message : '网络异常或服务暂不可用'}
                action={
                  <Button variant="primary" size="sm" onClick={() => void tasksQuery.refetch()}>
                    重试
                  </Button>
                }
              />
            </Card>
          ) : tasks.length === 0 ? (
            <Card>
              <EmptyState
                title="没有符合条件的任务"
                description="切换筛选条件，或新建一个任务。"
                action={
                  <Button
                    variant="primary"
                    size="sm"
                    onClick={() => {
                      setEditorTask(null)
                      setEditorOpen(true)
                    }}
                  >
                    <Plus className="size-4" aria-hidden /> 新建任务
                  </Button>
                }
              />
            </Card>
          ) : (
            <Card className="divide-y divide-divider overflow-hidden">
              <AnimatePresence initial={false}>
                {tasks.map((task) => {
                  const done = task.status === TASK_STATUS.completed
                  const badge = PRIORITY_BADGE[task.priority]
                  const book = bookName(task)
                  return (
                    <motion.div
                      layout
                      key={task.id}
                      initial={{ opacity: 0 }}
                      animate={{ opacity: 1 }}
                      exit={{ opacity: 0, height: 0, transition: { duration: 0.18 } }}
                      className={cn(
                        'group flex items-center gap-3 px-4 py-2.5 transition-colors hover:bg-surface',
                        selected.has(task.id) && 'bg-primary-soft/50',
                      )}
                    >
                      <Checkbox
                        checked={selected.has(task.id)}
                        onCheckedChange={(v) => toggleSelect(task.id, v)}
                        ariaLabel={`选择 ${task.title}`}
                      />
                      <span
                        className={cn('h-5 w-[3px] shrink-0 rounded-full', task.priority >= 9 ? 'bg-crit' : task.priority >= 5 ? 'bg-warn' : 'bg-border-strong')}
                        aria-hidden
                      />
                      <CompleteCircle
                        done={done}
                        onToggle={() =>
                          toggleComplete.mutate({ task, completed: !done }, {
                            onSuccess: () => {
                              justCompletedRef.current = !done
                            },
                          })
                        }
                      />
                      <button
                        type="button"
                        className="min-w-0 flex-1 text-left outline-none"
                        onClick={() => setDetailTask(task)}
                      >
                        <span className="relative block truncate text-sm">
                          <span className={cn('block truncate', done ? 'text-text-4' : 'text-text-1')}>
                            {task.title}
                          </span>
                          {/* 划线扫过：完成时从左向右画出，替代静态 line-through */}
                          <motion.span
                            aria-hidden
                            className="absolute top-1/2 left-0 h-px w-full origin-left bg-text-4"
                            initial={false}
                            animate={{ scaleX: done ? 1 : 0 }}
                            transition={{ duration: 0.2, ease: [0.32, 0.72, 0.24, 1] }}
                          />
                        </span>
                        <span className="mt-0.5 flex items-center gap-2 text-[11px] text-text-4">
                          <span className="max-w-40 truncate">{book}</span>
                          {task.due && (
                            <DueText due={task.due} inactive={done || task.status === TASK_STATUS.cancelled} />
                          )}
                          {task.dtStart && <span className="tnum">已排 {formatTime(task.dtStart)}</span>}
                          {task.estimatedDuration && <span>预计 {formatDurationC(task.estimatedDuration)}</span>}
                        </span>
                      </button>
                      <div className="flex shrink-0 items-center gap-1.5">
                        {badge && <StatusBadge size="xs" tone={badge.tone} dot={false}>{badge.label}</StatusBadge>}
                        {task.status === TASK_STATUS.inProcess && (
                          <StatusBadge size="xs" tone="ok">进行中</StatusBadge>
                        )}
                        {task.status === TASK_STATUS.cancelled && (
                          <StatusBadge size="xs" tone="neutral" dot={false}>已取消</StatusBadge>
                        )}
                        {done && <StatusBadge size="xs" tone="ok" dot={false}>已完成</StatusBadge>}
                        {!isKnownTaskStatus(task.status) && (
                          <StatusBadge size="xs" tone="warn" dot={false}>未知状态</StatusBadge>
                        )}
                        <button
                          type="button"
                          aria-label={`执行时间段：${task.title}`}
                          title="执行时间段"
                          onClick={() => setSegmentsTask(task)}
                          className="rounded-ctl p-1.5 text-text-4 transition-colors outline-none hover:bg-surface-2 hover:text-text-1"
                        >
                          <Timer className="size-4" aria-hidden />
                        </button>
                      </div>
                    </motion.div>
                  )
                })}
              </AnimatePresence>
            </Card>
          )}

          {data && tasksQuery.isError && (
            <InlineAlert tone="crit" className="mt-3" title={tasksQuery.isFetchNextPageError ? '加载更多失败' : '刷新失败'}>
              {tasksQuery.error.message}
              {!tasksQuery.isFetchNextPageError && (
                <Button size="sm" className="ml-2" onClick={() => void tasksQuery.refetch()}>重试</Button>
              )}
            </InlineAlert>
          )}
          {tasksQuery.hasNextPage && (
            <div className="mt-3 flex items-center justify-center gap-3 text-[13px] text-text-3">
              <span className="tnum" aria-live="polite">已加载 {tasks.length} 条</span>
              <Button
                size="sm"
                loading={tasksQuery.isFetchingNextPage}
                disabled={tasksQuery.isFetching}
                onClick={() => void tasksQuery.fetchNextPage({ cancelRefetch: false })}
              >
                {tasksQuery.isFetchNextPageError ? '重试加载更多' : '加载更多'}
              </Button>
            </div>
          )}
        </div>
      </div>

      {/* 多选批操作条（吸底） */}
      {selectedIds.length > 0 && (
        <div className="fixed inset-x-0 bottom-0 z-30 flex flex-wrap items-center gap-2 border-t border-border bg-bg px-4 py-2.5 shadow-overlay md:pl-[280px] lg:pl-[296px]">
          <span className="tnum text-[13px] text-text-2">已选 {selectedIds.length} 项</span>
          <Button variant="secondary" size="sm" onClick={() => setSelected(new Set(tasks.map((t) => t.id)))}>
            全选已加载
          </Button>
          <Button variant="secondary" size="sm" onClick={() => setSelected(new Set())}>
            取消选择
          </Button>
          <Button
            variant="danger-soft"
            size="sm"
            className="ml-auto"
            loading={batchDelete.isPending}
            onClick={async () => {
              const ids = selectedIds
              const confirmed = window.confirm(`删除选中的 ${ids.length} 个任务？（将进入回收站）`)
              if (!confirmed) return
              await batchDelete.mutateAsync(ids)
              setSelected(new Set())
            }}
          >
            删除选中
          </Button>
        </div>
      )}

      <TaskEditorDialog
        open={editorOpen}
        onOpenChange={setEditorOpen}
        taskBooks={bookChoices}
        initialTaskBookId={taskBookId}
        task={editorTask ?? null}
      />
      <TaskSegmentsDialog
        taskId={segmentsTask?.id ?? null}
        taskTitle={segmentsTask?.title ?? ''}
        onClose={() => setSegmentsTask(null)}
      />

      {/* 详情（只读）→ 点「编辑」才进编辑弹窗 */}
      <TaskDetailDialog
        task={liveDetailTask}
        taskBookName={liveDetailTask ? bookName(liveDetailTask) : undefined}
        searchField={searchFieldTarget?.field}
        searchIndex={searchFieldTarget?.index}
        searchSourceId={searchFieldTarget?.sourceId}
        onClose={closeTaskDetail}
        onEdit={(t) => {
          setDetailTask(null)
          clearTaskDetailParam()
          setEditorTask(t)
          setEditorOpen(true)
        }}
      />
    </div>
  )
}

/** 完成圆钮：打勾描边动画（pathLength 0→1），高频正反馈的核心时刻 */
function CompleteCircle({ done, onToggle }: { done: boolean; onToggle: () => void }) {
  return (
    <button
      type="button"
      aria-label={done ? '标记未完成' : '标记完成'}
      onClick={onToggle}
      className={cn(
        'grid size-4.5 shrink-0 place-items-center rounded-full border transition-colors duration-150 outline-none',
        done ? 'border-ok bg-ok text-white' : 'border-border-strong hover:border-primary',
      )}
    >
      {done && (
        <svg viewBox="0 0 16 16" className="size-3 overflow-visible" aria-hidden>
          <motion.path
            d="M3.5 8.5 6.5 11.5 12.5 4.5"
            fill="none"
            stroke="currentColor"
            strokeWidth={2}
            strokeLinecap="round"
            strokeLinejoin="round"
            initial={{ pathLength: 0 }}
            animate={{ pathLength: 1 }}
            transition={{ duration: 0.22, ease: 'easeOut' }}
          />
        </svg>
      )}
    </button>
  )
}

const PRIORITY_TIERS: { priority: number; label: string; color: string }[] = [
  { priority: 9, label: '高', color: 'bg-crit' },
  { priority: 5, label: '中', color: 'bg-warn' },
  { priority: 1, label: '低', color: 'bg-border-strong' },
]

/**
 * 优先级分布（任务本树下方）：三条计数查询只要 totalCount（pageSize=1），
 * 条宽按三者最大值归一。给「先做哪类」一个一眼可见的粗略依据。
 */
function PriorityBars() {
  const queries = useQueries({
    queries: PRIORITY_TIERS.map((t) => ({
      queryKey: ['calendar', 'tasks', 'prio-count', t.priority],
      queryFn: () => tasksApi.listPaged({ priority: t.priority, page: 1, pageSize: 1 }),
      staleTime: 60_000,
    })),
  })
  const counts = PRIORITY_TIERS.map((_, i) => queries[i]?.data?.totalCount ?? 0)
  const max = Math.max(1, ...counts)
  return (
    <Card className="mt-3 p-3">
      <p className="text-[11px] font-medium text-text-3">优先级分布</p>
      <div className="mt-2 space-y-1.5">
        {PRIORITY_TIERS.map((t, i) => (
          <div key={t.priority} className="flex items-center gap-2">
            <span className="w-4 text-[11px] text-text-4">{t.label}</span>
            <div className="h-1.5 min-w-0 flex-1 overflow-hidden rounded-full bg-surface-2">
              {queries[i]?.isLoading ? (
                <div className="skeleton-breathe h-full w-1/3 rounded-full bg-surface-2/0" />
              ) : (
                <div
                  className={cn('h-full rounded-full transition-[width] duration-300', t.color)}
                  style={{ width: `${(counts[i] / max) * 100}%` }}
                />
              )}
            </div>
            <CountUp value={counts[i]} className="w-8 text-right text-[11px] text-text-3" />
          </div>
        ))}
      </div>
    </Card>
  )
}
