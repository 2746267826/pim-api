import { useMemo, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { RefreshCw, Trash2 } from 'lucide-react'
import {
  Button,
  Card,
  Chip,
  Checkbox,
  EmptyState,
  InlineAlert,
  Input,
  PageHeader,
  Skeleton,
  StatusBadge,
} from '@/components/ui'
import { formatTime } from '@/lib/datetime'
import { notifyError } from '@/lib/notify'
import {
  getUnifiedRecycleBin,
  recycleBinKey,
  restoreUnifiedRecycleBin,
  type UnifiedRecycleBinItem,
  type UnifiedRecycleBinRestoreItem,
  type UnifiedRecycleBinRestoreResult,
} from '../api'

const PAGE_SIZE = 50
const DOMAIN_FILTERS = [
  { value: 'all', label: '全部' },
  { value: 'notes', label: '笔记' },
  { value: 'files', label: '文件' },
  { value: 'tasks', label: '任务' },
  { value: 'calendar', label: '日历' },
] as const

const DOMAIN_LABELS: Record<string, string> = {
  notes: '笔记',
  files: '文件',
  tasks: '任务',
  calendar: '日历',
}

const TYPE_LABELS: Record<string, string> = {
  note: '笔记',
  file: '文件',
  folder: '文件夹',
  calendar: '日历本',
  event: '日程',
  'task-book': '任务本',
  task: '任务',
}

type SelectedItems = Map<string, UnifiedRecycleBinItem>

export function RecycleBinPage() {
  const queryClient = useQueryClient()
  const [domain, setDomain] = useState('all')
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const [selected, setSelected] = useState<SelectedItems>(() => new Map())
  const [feedback, setFeedback] = useState<UnifiedRecycleBinRestoreResult[]>([])
  const [lastRestoreItems, setLastRestoreItems] = useState<UnifiedRecycleBinRestoreItem[]>([])
  const noteRequestIds = useState(() => new Map<string, string>())[0]

  const list = useQuery({
    queryKey: ['unified-recycle-bin', domain, search, page],
    queryFn: ({ signal }) => getUnifiedRecycleBin(domain, search, page, signal),
    placeholderData: (previous) => previous,
    refetchOnMount: 'always',
  })

  const restore = useMutation({
    mutationFn: (items: UnifiedRecycleBinRestoreItem[]) => restoreUnifiedRecycleBin(items),
    onSuccess: (result, items) => {
      setFeedback(result.results)
      setLastRestoreItems(items)
      const succeeded = new Set(
        result.results
          .filter((item) => item.status === 'succeeded')
          .map(recycleBinKey),
      )
      setSelected((current) => {
        const next = new Map(current)
        for (const key of succeeded) next.delete(key)
        return next
      })
      void queryClient.invalidateQueries({ queryKey: ['unified-recycle-bin'] })
    },
    onError: (error) => notifyError(error instanceof Error ? error.message : '恢复请求失败'),
  })

  const items = list.data?.items ?? []
  const pageKeys = useMemo(() => items.map(recycleBinKey), [items])
  const selectedOnPage = items.filter((item) => selected.has(recycleBinKey(item))).length
  const allPageSelected = items.length > 0 && selectedOnPage === items.length
  const selectedItems = [...selected.values()]

  function setFilter(nextDomain: string) {
    setDomain(nextDomain)
    setPage(1)
  }

  function toggleItem(item: UnifiedRecycleBinItem) {
    const key = recycleBinKey(item)
    setSelected((current) => {
      const next = new Map(current)
      if (next.has(key)) next.delete(key)
      else next.set(key, item)
      return next
    })
  }

  function togglePage() {
    setSelected((current) => {
      const next = new Map(current)
      if (allPageSelected) {
        for (const key of pageKeys) next.delete(key)
      } else {
        for (const item of items) next.set(recycleBinKey(item), item)
      }
      return next
    })
  }

  function requestIdFor(item: UnifiedRecycleBinItem): string {
    const key = recycleBinKey(item)
    const existing = noteRequestIds.get(key)
    if (existing) return existing
    const requestId = crypto.randomUUID()
    noteRequestIds.set(key, requestId)
    return requestId
  }

  function toRestoreRequest(item: UnifiedRecycleBinItem): UnifiedRecycleBinRestoreItem {
    const request: UnifiedRecycleBinRestoreItem = {
      domain: item.domain,
      type: item.type,
      id: item.id,
    }
    if (item.domain === 'notes') {
      request.expectedRevision = item.revision ?? undefined
      request.requestId = requestIdFor(item)
    }
    return request
  }

  function submitRestore(itemsToRestore: UnifiedRecycleBinItem[]) {
    if (itemsToRestore.length === 0) return
    restore.mutate(itemsToRestore.map(toRestoreRequest))
  }

  function retryResult(result: UnifiedRecycleBinRestoreResult) {
    const key = recycleBinKey(result)
    const request = lastRestoreItems.find((item) => recycleBinKey(item) === key)
    if (request) restore.mutate([request])
  }

  return (
    <div>
      <PageHeader
        title="回收站"
        subtitle={'笔记、文件、任务和日历 · 共 ' + (list.data?.totalCount ?? 0) + ' 项'}
        actions={
          <Button variant="secondary" size="sm" onClick={() => void list.refetch()} loading={list.isFetching}>
            <RefreshCw className="size-4" aria-hidden /> 刷新
          </Button>
        }
      />

      <div className="mb-3 flex flex-wrap items-center gap-2">
        <div className="flex flex-wrap gap-1.5">
          {DOMAIN_FILTERS.map((filter) => (
            <Chip key={filter.value} active={domain === filter.value} onClick={() => setFilter(filter.value)}>
              {filter.label}
            </Chip>
          ))}
        </div>
        <Input
          className="ml-auto w-56"
          placeholder="搜索标题或原位置…"
          value={search}
          onChange={(event) => { setSearch(event.target.value); setPage(1) }}
          aria-label="搜索回收站"
        />
      </div>

      <InlineAlert tone="info" title="来源与清理边界">
        文件列表表示 PIM 侧软删除记录。OneDrive 和 Google Drive 的来源回收站状态与恢复由来源网盘确认。笔记回收会停止排队处理，恢复后需手动继续。彻底删除清理编排仍待 A07 全量边界核验。
      </InlineAlert>

      {selectedItems.length > 0 && (
        <div className="mt-3 flex flex-wrap items-center gap-2 rounded-ctl border border-primary-border bg-primary-soft px-3 py-2">
          <span className="text-[13px] text-text-1">已选择 {selectedItems.length} 项，可跨领域恢复</span>
          <Button variant="primary" size="sm" loading={restore.isPending} onClick={() => submitRestore(selectedItems)}>
            恢复所选
          </Button>
          <Button variant="ghost" size="sm" onClick={() => setSelected(new Map())}>清除选择</Button>
        </div>
      )}

      {feedback.length > 0 && (
        <Card className="mt-3 p-3">
          <div className="mb-2 flex items-center justify-between gap-2">
            <div className="text-sm font-medium text-text-1">恢复结果</div>
            <Button variant="ghost" size="sm" onClick={() => setFeedback([])}>关闭</Button>
          </div>
          <div className="space-y-1.5">
            {feedback.map((result) => {
              const succeeded = result.status === 'succeeded'
              const pending = result.status === 'source_pending'
              return (
                <div key={recycleBinKey(result) + '-' + result.message} className="flex flex-wrap items-center gap-2 text-[13px]">
                  <StatusBadge tone={succeeded ? 'ok' : pending ? 'warn' : 'crit'} dot={false} size="xs">
                    {succeeded ? '已恢复' : pending ? '来源待处理' : '失败'}
                  </StatusBadge>
                  <span className="min-w-0 flex-1 truncate text-text-2">{result.message}</span>
                  {!succeeded && (
                    <Button variant="secondary" size="sm" disabled={restore.isPending} onClick={() => retryResult(result)}>
                      重试
                    </Button>
                  )}
                </div>
              )
            })}
          </div>
        </Card>
      )}

      <Card className="mt-3 overflow-x-auto">
        <table className="w-full text-[13px]">
          <thead>
            <tr className="bg-surface text-left text-xs text-text-3">
              <th className="w-10 px-3 py-2">
                <Checkbox
                  checked={allPageSelected ? true : selectedOnPage > 0 ? 'indeterminate' : false}
                  onCheckedChange={togglePage}
                  ariaLabel="选择当前页回收项"
                />
              </th>
              <th className="px-3 py-2 font-medium">领域</th>
              <th className="px-3 py-2 font-medium">标题</th>
              <th className="px-3 py-2 font-medium">原位置 / 来源</th>
              <th className="px-3 py-2 font-medium">回收时间</th>
              <th className="w-24 px-3 py-2" />
            </tr>
          </thead>
          <tbody className="divide-y divide-divider">
            {list.isLoading ? (
              <tr><td colSpan={6} className="p-3"><Skeleton className="h-24" /></td></tr>
            ) : items.map((item) => {
              const key = recycleBinKey(item)
              const isPendingSource = item.restoreScope === 'pim-soft-delete-only'
              return (
                <tr key={key} className="transition-colors hover:bg-surface">
                  <td className="px-3 py-2">
                    <Checkbox checked={selected.has(key)} onCheckedChange={() => toggleItem(item)} ariaLabel={'选择 ' + item.title} />
                  </td>
                  <td className="px-3 py-2">
                    <StatusBadge tone="neutral" dot={false} size="xs">{DOMAIN_LABELS[item.domain] ?? item.domain}</StatusBadge>
                    <div className="mt-1 text-[11px] text-text-4">{TYPE_LABELS[item.type] ?? item.type}</div>
                  </td>
                  <td className="max-w-[240px] px-3 py-2 text-text-1">
                    <div className="truncate">{item.title}</div>
                    {item.affectedCount > 1 && <div className="text-[11px] text-text-4">同一操作影响 {item.affectedCount} 项</div>}
                  </td>
                  <td className="max-w-[280px] px-3 py-2 text-text-3">
                    <div className="truncate">{item.location ?? '—'}</div>
                    <div className="truncate text-[11px] text-text-4">
                      {item.sourceAccount ? item.source + ' · ' + item.sourceAccount : item.source}
                      {isPendingSource && ' · 仅 PIM 软删除'}
                    </div>
                  </td>
                  <td className="tnum whitespace-nowrap px-3 py-2 text-text-3">{item.recycledAt ? formatTime(item.recycledAt) : '时间未知'}</td>
                  <td className="px-3 py-2 text-right">
                    <Button variant="ghost" size="sm" disabled={restore.isPending} onClick={() => submitRestore([item])}>恢复</Button>
                  </td>
                </tr>
              )
            })}
            {!list.isLoading && items.length === 0 && (
              <tr><td colSpan={6}><EmptyState icon={Trash2} size="sm" title="回收站是空的" /></td></tr>
            )}
          </tbody>
        </table>
      </Card>

      {(list.data?.totalCount ?? 0) > PAGE_SIZE && (
        <div className="mt-3 flex items-center justify-end gap-2 text-[13px] text-text-3">
          <Button variant="secondary" size="sm" disabled={page <= 1} onClick={() => setPage((current) => current - 1)}>上一页</Button>
          <span className="tnum">{page} / {Math.ceil((list.data?.totalCount ?? 0) / PAGE_SIZE)}</span>
          <Button variant="secondary" size="sm" disabled={page >= Math.ceil((list.data?.totalCount ?? 0) / PAGE_SIZE)} onClick={() => setPage((current) => current + 1)}>下一页</Button>
        </div>
      )}
    </div>
  )
}
