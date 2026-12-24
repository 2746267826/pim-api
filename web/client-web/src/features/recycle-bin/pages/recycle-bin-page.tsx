import { useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { RefreshCw, Trash2 } from 'lucide-react'
import type { BrowserRequestSession } from '@/api/client'
import {
  Button,
  Card,
  Chip,
  Checkbox,
  ConfirmDialog,
  Dialog,
  DialogBody,
  DialogContent,
  DialogFooter,
  DialogHeader,
  EmptyState,
  InlineAlert,
  Input,
  PageHeader,
  Skeleton,
  StatusBadge,
} from '@/components/ui'
import { useAuth } from '@/features/auth/auth-context'
import { providerLabel } from '@/features/files/types'
import { getApiBase } from '@/lib/apiBase'
import { formatTime } from '@/lib/datetime'
import { notifyError } from '@/lib/notify'
import {
  getNativeNoteFolderRestorePreview,
  getNativeNoteTagRestorePreview,
  getUnifiedRecycleBin,
  recycleBinKey,
  type NativeNoteFolderRestorePreview,
  type NativeNoteTagRestorePreview,
  type UnifiedRecycleBinItem,
} from '../api'
import { canRetryRestore, purgeTarget, useRecycleBinActions } from '../use-recycle-bin-actions'
import { RecycledNoteDialog } from './recycled-note-dialog'

const PAGE_SIZE = 50
const MAX_RESTORE_BATCH = 100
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
  tag: '标签',
}

type SelectedItems = Map<string, UnifiedRecycleBinItem>
type FolderRestoreConfirmation = { item: UnifiedRecycleBinItem; preview: NativeNoteFolderRestorePreview }
type TagRestoreConfirmation = { item: UnifiedRecycleBinItem; preview: NativeNoteTagRestorePreview }
type RestoreConfirmation = {
  items: UnifiedRecycleBinItem[]
  folders: FolderRestoreConfirmation[]
  tags: TagRestoreConfirmation[]
}

function ResultDescription({ item, message }: { item: UnifiedRecycleBinItem; message?: string | null }) {
  return (
    <div className="min-w-0 flex-1 basis-40 text-text-2">
      <div className="break-words text-text-1">
        {item.title}
        {item.domain === 'files' && ' · ' + providerLabel(item.source)}
        {item.sourceAccount && ' · ' + item.sourceAccount}
      </div>
      <div aria-live="polite">{message}</div>
    </div>
  )
}

export function RecycleBinPage() {
  const { user, browserSession, hostChannel } = useAuth()
  if (!user) return null
  const server = hostChannel === 'host' ? window.location.origin : getApiBase()
  const scope = JSON.stringify([hostChannel, server, user.id, user.role])
  return (
    <RecycleBinWorkspace key={scope} scope={scope} session={browserSession}
      ready={hostChannel === 'host' || !!browserSession?.isCurrent()} />
  )
}

function RecycleBinWorkspace({ scope, session, ready }: {
  scope: string
  session: BrowserRequestSession | null
  ready: boolean
}) {
  const [domain, setDomain] = useState('all')
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const [selected, setSelected] = useState<SelectedItems>(() => new Map())
  const [purgeOpen, setPurgeOpen] = useState(false)
  const [restorePreparing, setRestorePreparing] = useState(false)
  const [restoreConfirmation, setRestoreConfirmation] = useState<RestoreConfirmation | null>(null)
  const [preview, setPreview] = useState<{
    item: UnifiedRecycleBinItem
    trigger: HTMLButtonElement
    session: BrowserRequestSession | null
  } | null>(null)
  const {
    busy, unknown, replayUnknown,
    purgeItems, purgeReceiptId, submitPurge, retryPurge,
    restoreItems, submitRestore, retryRestore, restoreConflictAsCopy, closeRestore,
  } = useRecycleBinActions(setSelected)
  const locked = !!busy || !!unknown || restorePreparing

  const list = useQuery({
    queryKey: ['unified-recycle-bin', scope, domain, search, page],
    queryFn: ({ signal }) => getUnifiedRecycleBin(domain, search, page, signal, session ?? undefined),
    enabled: ready,
    gcTime: 0,
    placeholderData: (previous) => previous,
    refetchOnMount: 'always',
  })

  const items = list.data?.items ?? []
  const pageKeys = useMemo(() => items.map(recycleBinKey), [items])
  if (!ready) return null
  const selectedOnPage = items.filter((item) => selected.has(recycleBinKey(item))).length
  const allPageSelected = items.length > 0 && selectedOnPage === items.length
  const selectedItems = [...selected.values()]
  const unresolvedPurgeItems = purgeItems.filter(({ result }) =>
    result.status === 'failed' || result.status === 'source_pending')
  const unresolvedRestoreItems = restoreItems.filter(canRetryRestore)
  const purgeCounts = {
    succeeded: purgeItems.filter((item) => item.result.status === 'success').length,
    failed: purgeItems.filter((item) => item.result.status === 'failed').length,
    sourcePending: purgeItems.filter((item) => item.result.status === 'source_pending').length,
  }
  const hasMissingPurgeToken = selectedItems.some((item) => !purgeTarget(item))
  const replaySelectedRestore = unknown?.submission.action === 'restore'
    && !unknown.submission.preserveFeedback && unknown.submission.targets.length === selectedItems.length
    && unknown.submission.targets.every(({ item }) => selected.get(recycleBinKey(item)) === item)

  function setFilter(nextDomain: string) {
    setDomain(nextDomain)
    setPage(1)
  }

  function toggleItem(item: UnifiedRecycleBinItem) {
    const key = recycleBinKey(item)
    if (!selected.has(key) && selected.size >= MAX_RESTORE_BATCH) {
      notifyError('一次最多选择100项')
      return
    }
    setSelected((current) => {
      const next = new Map(current)
      if (next.has(key)) next.delete(key)
      else next.set(key, item)
      return next
    })
  }

  function togglePage() {
    if (!allPageSelected && selected.size + items.length - selectedOnPage > MAX_RESTORE_BATCH) {
      notifyError('一次最多选择100项，请减少选择后重试')
      return
    }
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

  async function prepareRestore(itemsToRestore: UnifiedRecycleBinItem[]) {
    if (locked || !itemsToRestore.length) return
    const folderItems = itemsToRestore.filter((item) => item.domain === 'notes' && item.type === 'folder')
    const tagItems = itemsToRestore.filter((item) => item.domain === 'notes' && item.type === 'tag')
    if (!folderItems.length && !tagItems.length) {
      submitRestore(itemsToRestore)
      return
    }

    setRestorePreparing(true)
    try {
      const [folders, tags] = await Promise.all([
        Promise.all(folderItems.map(async (item) => {
          const expectedDeletedAt = item.expectedDeletedAt ?? item.recycledAt
          if (!expectedDeletedAt) throw new Error('文件夹缺少删除版本信息，请刷新回收站后重试')
          return {
            item,
            preview: await getNativeNoteFolderRestorePreview(
              item.id, expectedDeletedAt, undefined, session ?? undefined),
          }
        })),
        Promise.all(tagItems.map(async (item) => {
          const expectedDeletedAt = item.expectedDeletedAt ?? item.recycledAt
          if (!expectedDeletedAt) throw new Error('标签缺少删除版本信息，请刷新回收站后重试')
          return {
            item,
            preview: await getNativeNoteTagRestorePreview(
              item.id, expectedDeletedAt, undefined, session ?? undefined),
          }
        })),
      ])
      const requiresConfirmation = folders.some(({ preview }) =>
        preview.parentMissing || preview.nameWillChange) || tags.some(({ preview }) =>
        preview.requiresReuseConfirmation)
      if (requiresConfirmation) setRestoreConfirmation({ items: itemsToRestore, folders, tags })
      else submitRestore(itemsToRestore)
    } catch (error) {
      notifyError(error instanceof Error ? error.message : '读取恢复预览失败，请刷新回收站后重试')
    } finally {
      setRestorePreparing(false)
    }
  }

  function confirmRestorePreview() {
    if (!restoreConfirmation) return
    const expectedRestoredNames = new Map(restoreConfirmation.folders.map(({ item, preview }) =>
      [item.id, preview.proposedName ?? preview.name]))
    const confirmRootFallbackIds = new Set(restoreConfirmation.folders
      .filter(({ preview }) => preview.parentMissing)
      .map(({ item }) => item.id))
    const confirmTagReuseIds = new Set(restoreConfirmation.tags
      .filter(({ preview }) => preview.requiresReuseConfirmation)
      .map(({ item }) => item.id))
    const expectedExistingTagIds = new Map(restoreConfirmation.tags
      .filter(({ preview }) => preview.requiresReuseConfirmation && preview.existingTagId)
      .map(({ item, preview }) => [item.id, preview.existingTagId!]))
    submitRestore(restoreConfirmation.items, {
      confirmRootFallbackIds,
      confirmTagReuseIds,
      expectedRestoredNames,
      expectedExistingTagIds,
    })
    setRestoreConfirmation(null)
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
        文件列表表示 PIM 侧软删除记录。OneDrive 和 Google Drive 的来源回收站状态与恢复由来源网盘确认。笔记回收会停止排队处理，恢复后需手动继续。永久删除会清理当前 PIM 记录及可清理内容，提交后以逐项服务器回执为准。
      </InlineAlert>

      {selectedItems.length > 0 && (
        <div className="mt-3 flex flex-wrap items-center gap-2 rounded-ctl border border-primary-border bg-primary-soft px-3 py-2">
          <span className="text-[13px] text-text-1">已选择 {selectedItems.length} 项，可跨领域恢复或永久删除</span>
          <Button
            variant="primary"
            size="sm"
            loading={busy === 'restore'}
            disabled={locked && !replaySelectedRestore}
            onClick={replaySelectedRestore ? replayUnknown : () => void prepareRestore(selectedItems)}
          >
            恢复所选
          </Button>
          <Button
            variant="danger-soft"
            size="sm"
            disabled={locked || hasMissingPurgeToken}
            loading={busy === 'purge'}
            onClick={() => setPurgeOpen(true)}
          >
            永久删除所选
          </Button>
          <Button variant="ghost" size="sm" onClick={() => setSelected(new Map())}>清除选择</Button>
          {hasMissingPurgeToken && <span className="text-xs text-crit">请刷新后确认删除版本</span>}
        </div>
      )}

      {unknown && (
        <InlineAlert tone="crit" title={unknown.submission.action === 'purge' ? '永久删除结果未确认' : '恢复结果未确认'}>
          {unknown.message} 请求可能已经在服务器生效。请使用同一操作重试，核对原批次的 {unknown.submission.targets.length} 项。
          <Button variant="secondary" size="sm" className="mt-2" onClick={replayUnknown} disabled={!!busy}>
            使用同一操作重试
          </Button>
        </InlineAlert>
      )}

      {purgeItems.length > 0 && (
        <Card className="mt-3 p-3" aria-label="永久删除服务器批次回执">
          <div className="mb-2 flex flex-wrap items-center gap-2">
            <div className="text-sm font-medium text-text-1">永久删除结果</div>
            <StatusBadge tone={purgeCounts.failed > 0 ? 'crit' : purgeCounts.sourcePending > 0 ? 'warn' : 'ok'} dot={false}>
              成功 {purgeCounts.succeeded} · 失败 {purgeCounts.failed} · 来源待处理 {purgeCounts.sourcePending}
            </StatusBadge>
            {purgeReceiptId && <span className="mono ml-auto text-[10px] text-text-4">{purgeReceiptId}</span>}
          </div>
          <div className="space-y-1.5">
            {purgeItems.map((entry) => {
              const result = entry.result
              const succeeded = result.status === 'success'
              const pending = result.status === 'source_pending'
              return (
                <div key={recycleBinKey(entry.item)} className="flex flex-wrap items-center gap-2 text-[13px]">
                  <StatusBadge tone={succeeded ? 'ok' : pending ? 'warn' : 'crit'} dot={false} size="xs">
                    {succeeded ? '已永久删除' : pending ? '来源待处理' : result.status === 'failed' ? '失败' : '状态待确认'}
                  </StatusBadge>
                  <ResultDescription item={entry.item} message={result.message} />
                  {(pending || result.status === 'failed') && (
                    <Button
                      variant="secondary"
                      size="sm"
                      disabled={locked}
                      onClick={() => retryPurge([entry])}
                    >
                      {pending ? '重新查询来源' : '单项重试'}
                    </Button>
                  )}
                </div>
              )
            })}
          </div>
          {unresolvedPurgeItems.length > 1 && (
            <Button
              variant="secondary"
              size="sm"
              className="mt-3"
              disabled={locked}
              onClick={() => retryPurge(unresolvedPurgeItems)}
            >
              重试未完成项（{unresolvedPurgeItems.length}）
            </Button>
          )}
        </Card>
      )}

      {restoreItems.length > 0 && (
        <Card className="mt-3 p-3" aria-label="恢复结果">
          <div className="mb-2 flex items-center justify-between gap-2">
            <div className="text-sm font-medium text-text-1">恢复结果</div>
            <Button variant="ghost" size="sm" onClick={closeRestore} disabled={locked}>关闭</Button>
          </div>
          <div className="space-y-1.5">
            {restoreItems.map((entry) => {
              const result = entry.result
              const succeeded = result.status === 'succeeded'
              const pending = result.status === 'source_pending'
              const statusUnknown = result.status === 'unknown'
              const conflict = result.status === 'conflict'
              const notVerified = result.status === 'not_verified'
              const canRestoreAsCopy = conflict && (
                (result.domain === 'calendar' && result.type === 'event')
                || (result.domain === 'tasks' && result.type === 'task')
              )
              return (
                <div key={recycleBinKey(result)} className="flex flex-wrap items-center gap-2 text-[13px]">
                  <StatusBadge tone={succeeded ? 'ok' : pending || statusUnknown || conflict || notVerified ? 'warn' : 'crit'} dot={false} size="xs">
                    {succeeded ? '已恢复' : pending ? '来源待处理' : statusUnknown ? '状态待确认' : conflict ? '恢复冲突' : notVerified ? '暂未验证' : '失败'}
                  </StatusBadge>
                  <ResultDescription item={entry.item} message={result.message} />
                  {canRestoreAsCopy && (
                    <Button variant="secondary" size="sm" disabled={locked} onClick={() => restoreConflictAsCopy(entry)}>
                      恢复为副本
                    </Button>
                  )}
                  {canRetryRestore(entry) && (
                    <Button variant="secondary" size="sm" disabled={locked} onClick={() => retryRestore([entry])}>
                      {pending ? '重新查询来源' : result.domain === 'notes' ? '检查状态并继续' : '重试'}
                    </Button>
                  )}
                </div>
              )
            })}
          </div>
          {unresolvedRestoreItems.length > 1 && (
            <Button
              variant="secondary"
              size="sm"
              className="mt-3"
              disabled={locked}
              onClick={() => retryRestore(unresolvedRestoreItems)}
            >
              重试未完成项（{unresolvedRestoreItems.length}）
            </Button>
          )}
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
                    {(item.type === 'tag' || item.type === 'folder') &&
                      <div className="text-[11px] text-text-4">
                        {item.type === 'tag'
                          ? item.affectedCount + ' 篇关联笔记'
                          : '子树共 ' + item.affectedCount + ' 个目录与笔记'}
                      </div>}
                    {item.type !== 'tag' && item.type !== 'folder' && item.affectedCount > 1 &&
                      <div className="text-[11px] text-text-4">同一操作影响 {item.affectedCount} 项</div>}
                  </td>
                  <td className="max-w-[280px] px-3 py-2 text-text-3">
                    <div className="truncate">{item.location ?? '—'}</div>
                    <div className="truncate text-[11px] text-text-4">
                      {item.sourceAccount ? item.source + ' · ' + item.sourceAccount : item.source}
                      {isPendingSource && ' · 仅 PIM 软删除'}
                    </div>
                  </td>
                  <td className="tnum whitespace-nowrap px-3 py-2 text-text-3">{item.recycledAt ? formatTime(item.recycledAt) : '时间未知'}</td>
                  <td className="whitespace-nowrap px-3 py-2 text-right">
                    {item.domain === 'notes' && item.type === 'note' && (
                      <Button variant="ghost" size="sm" className="min-h-11 min-w-11" disabled={locked || list.isPlaceholderData}
                        aria-label={'查看 ' + item.title} aria-haspopup="dialog"
                        onClick={(event) => setPreview({ item, trigger: event.currentTarget, session })}>
                        查看
                      </Button>
                    )}
                    <Button variant="ghost" size="sm" disabled={locked} onClick={() => void prepareRestore([item])}>
                      {restorePreparing ? '读取预览…' : '恢复'}
                    </Button>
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

      {preview && preview.session === session && (
        <RecycledNoteDialog
          key={preview.item.id}
          item={preview.item}
          session={session}
          scope={scope}
          trigger={preview.trigger}
          listed={items.some((item) => recycleBinKey(item) === recycleBinKey(preview.item)
            && item.revision === preview.item.revision)}
          onClose={() => setPreview(null)}
        />
      )}

      <ConfirmDialog
        open={purgeOpen}
        onOpenChange={setPurgeOpen}
        tone="danger"
        title="永久删除所选项目"
        description="此操作不可撤销。笔记原稿、材料、处理结果和关联可清理内容，以及 PIM 内置文件记录将被清理。外部云盘项目会保留来源待处理状态。"
        impact={{
          summary: `将永久删除 ${selectedItems.length} 项，成功后无法从 PIM 回收站恢复。`,
          samples: selectedItems.map((item) => item.title),
        }}
        requireText="永久删除"
        confirmLabel="永久删除"
        loading={busy === 'purge'}
        onConfirm={() => {
          submitPurge(selectedItems)
          setPurgeOpen(false)
        }}
      />

      <Dialog open={restoreConfirmation !== null} onOpenChange={(open) => {
        if (!open) setRestoreConfirmation(null)
      }}>
        <DialogContent className="max-w-[560px]">
          <DialogHeader
            title="确认恢复位置与标签"
            description="服务器会在提交时再次核对目录状态和恢复名称。"
          />
          <DialogBody className="space-y-4">
            {restoreConfirmation?.folders.map(({ item, preview: folder }) => (
              <section key={recycleBinKey(item)} className="space-y-1 rounded-ctl border border-divider p-3 text-[13px]">
                <div className="font-medium text-text-1">文件夹：{item.title}</div>
                <div className="text-text-3">
                  恢复路径：{folder.parentMissing
                    ? '根目录'
                    : [...folder.targetPath.map((segment) => segment.name), folder.proposedName ?? folder.name].join(' / ')}
                </div>
                {folder.parentMissing && (
                  <div className="text-warn">原上级目录已不存在，将恢复到根目录。</div>
                )}
                {folder.nameWillChange && (
                  <div className="text-text-3">名称冲突，恢复后名称为「{folder.proposedName ?? folder.name}」。</div>
                )}
                <div className="text-text-3">包含 {folder.folderCount} 个文件夹和 {folder.noteCount} 篇笔记。</div>
              </section>
            ))}
            {restoreConfirmation?.tags.map(({ item, preview: tag }) => (
              <section key={recycleBinKey(item)} className="space-y-1 rounded-ctl border border-divider p-3 text-[13px]">
                <div className="font-medium text-text-1">标签：{item.title}</div>
                {tag.requiresReuseConfirmation && (
                  <div className="text-text-3">将复用现有标签「{tag.existingTagName ?? tag.name}」。</div>
                )}
                <div className="text-text-3">原关联 {tag.associatedNoteCount} 篇笔记，其中 {tag.remainingNoteCount} 篇仍存在、{tag.recycledNoteCount} 篇位于回收站。</div>
                {tag.additionalAssociationCount > 0 && (
                  <div className="text-text-3">恢复后会补回 {tag.additionalAssociationCount} 条仍有效的关联。</div>
                )}
              </section>
            ))}
          </DialogBody>
          <DialogFooter>
            <Button variant="secondary" onClick={() => setRestoreConfirmation(null)}>取消</Button>
            <Button variant="primary" onClick={confirmRestorePreview}>确认恢复</Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </div>
  )
}
