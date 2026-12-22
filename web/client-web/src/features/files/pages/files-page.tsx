import { useEffect, useMemo, useRef, useState } from 'react'
import { Link } from 'react-router'
import { createPortal } from 'react-dom'
import { useQueryClient } from '@tanstack/react-query'
import {
  ChevronRight,
  Download,
  ExternalLink,
  File as FileIcon,
  FolderPlus,
  Grid2X2,
  Link2,
  List,
  MoreHorizontal,
  RefreshCw,
  Search,
  Share2,
  Trash2,
  Upload,
} from 'lucide-react'
import * as DropdownMenu from '@radix-ui/react-dropdown-menu'
import { fetchBlob } from '@/api/client'
import { filesApi } from '../api'
import { FolderTree } from '../components/folder-tree'
import { TransferPanel } from '../components/transfer-panel'
import { FilePreview } from '../components/file-preview'
import { FileNameDialog, MoveDialog, ShareDialog, DeleteDialog, MySharesDialog } from '../components/file-dialogs'
import {
  useFileItems,
  useFileMutations,
  useFileSearch,
  useManagedCapacity,
  useProviders,
  useSyncStatus,
  useTransferQueue,
} from '../queries'
import { uploadEngine } from '../upload-engine'
import { formatBytes } from '../upload-chunk-plan'
import { STORAGE_KEYS, getJSON, setJSON } from '@/lib/storage'
import { notifySuccess, notifyError } from '@/lib/notify'
import { useCachedBlobUrl } from '@/lib/object-url-cache'
import { Button, Card, Chip, EmptyState, InlineAlert, Input, PageHeader, Segmented, Skeleton } from '@/components/ui'
import { cn } from '@/lib/utils'
import { providerLabel, type FileItem } from '../types'

interface BrowserMemory {
  path: string
  q?: string
  sort: 'name' | 'modified' | 'size'
  order: 'asc' | 'desc'
  view: 'list' | 'grid'
  searchScope: 'folder' | 'all'
  expanded?: boolean
}

const DEFAULT_MEMORY: BrowserMemory = { path: '/', sort: 'name', order: 'asc', view: 'list', searchScope: 'folder', expanded: true }

/** 文件页（02 §files：多网盘三栏浏览器，可在账号间切换） */
export function FilesPage() {
  const [memory, setMemory] = useState<BrowserMemory>(() => ({ ...DEFAULT_MEMORY, ...getJSON<Partial<BrowserMemory>>(STORAGE_KEYS.fileBrowserMemory, {}) }))
  const [q, setQ] = useState('')
  const [selectedIds, setSelectedIds] = useState<Set<string>>(new Set())
  const [previewItem, setPreviewItem] = useState<FileItem | null>(null)
  const [treeOpen, setTreeOpen] = useState(false)
  const [transferOpen, setTransferOpen] = useState(false)
  const [nameDialog, setNameDialog] = useState<{ mode: 'folder' | 'rename'; target?: FileItem } | null>(null)
  const [moveDialog, setMoveDialog] = useState<FileItem[] | null>(null)
  const [deleteDialog, setDeleteDialog] = useState<FileItem[] | null>(null)
  const [shareDialog, setShareDialog] = useState<FileItem | null>(null)
  const [mySharesOpen, setMySharesOpen] = useState(false)
  const [dragging, setDragging] = useState(false)
  const dragDepth = useRef(0)
  const fileInput = useRef<HTMLInputElement>(null)
  const completedTransfers = useRef(new Set<string>())
  const queryClient = useQueryClient()

  const providers = useProviders()
  const accounts = providers.data ?? []
  const { items: transfers } = useTransferQueue()

  useEffect(() => {
    const completed = transfers.filter((t) => t.status === 'done' && !completedTransfers.current.has(t.id))
    if (completed.length === 0) return
    for (const transfer of completed) completedTransfers.current.add(transfer.id)
    // Only confirmed completions refresh server-backed views; queued/failed files never become list entries.
    void queryClient.invalidateQueries({ queryKey: ['files'] })
  }, [transfers, queryClient])

  /*
   * 账号选择：保留记住或显式默认的失效来源，要求用户主动切换；
   * 其次是默认落点账号，最后退回第一个。绝不写死 providers[0] ——
   * 那正是多账号第一次落地的坑（会把另一个账号的文件当成这个账号的）。
   */
  const connectedAccounts = useMemo(() => accounts.filter((a) => a.status === 'connected'), [accounts])
  const [accountId, setAccountId] = useState<string | null>(() => getJSON<string | null>(STORAGE_KEYS.fileAccountId, null))
  const provider = useMemo(
    () =>
      accounts.find((a) => a.id === accountId) ??
      accounts.find((a) => a.isDefault) ??
      connectedAccounts[0],
    [accounts, connectedAccounts, accountId],
  )

  useEffect(() => {
    if (provider && provider.id !== accountId) {
      setAccountId(provider.id)
      setJSON(STORAGE_KEYS.fileAccountId, provider.id)
    }
  }, [provider, accountId])

  const providerReady = provider?.status === 'connected'
  const providerId = providerReady ? provider?.id : undefined
  const selectableAccounts = accounts.filter((account) => account.status === 'connected' || account.id === provider?.id)

  const isGlobalSearch = memory.searchScope === 'all' && q.trim().length > 0
  const folderQuery = useFileItems(providerId, memory.path, isGlobalSearch ? '' : q, memory.sort, memory.order)
  // 搜索默认跨账号（与后端口径一致）；结果里的每条都带 providerId
  const globalQuery = useFileSearch(q, memory.searchScope === 'all')

  const listItems = isGlobalSearch ? (globalQuery.data?.items ?? []) : (folderQuery.data?.result.items ?? [])
  const isLoading = isGlobalSearch ? globalQuery.isLoading : folderQuery.isLoading
  const total = isGlobalSearch ? (globalQuery.data?.totalCount ?? 0) : (folderQuery.data?.result.totalCount ?? 0)

  const syncStatus = useSyncStatus(providerId)
  const managedCapacity = useManagedCapacity(providerId, provider?.provider === 'local')
  const mutations = useFileMutations()

  /* 持久化浏览器记忆 */
  function patchMemory(patch: Partial<BrowserMemory>) {
    setMemory((prev) => {
      const next = { ...prev, ...patch }
      setJSON(STORAGE_KEYS.fileBrowserMemory, next)
      return next
    })
  }

  const breadcrumbs = useMemo(() => {
    const parts = memory.path.split('/').filter(Boolean)
    return [{ name: '我的文件', path: '/' }, ...parts.map((p, i) => ({ name: p, path: '/' + parts.slice(0, i + 1).join('/') }))]
  }, [memory.path])

  const activeTransfers = transfers.filter((t) => t.status === 'uploading' || t.status === 'queued').length

  /* 拖放上传：整中栏为热区 */
  function onDropFiles(files: FileList | null) {
    if (!files?.length || !provider) return
    if (!providerReady) { notifyError('当前文件来源不可用，请重新连接或手动选择其他存储'); return }
    for (const file of Array.from(files)) {
      uploadEngine.enqueue({ providerId: provider.id, file, targetPath: memory.path })
    }
    setQ('')
    setTransferOpen(true)
    notifySuccess(`已加入上传队列（${files.length} 个文件）`)
  }

  /* 粘贴上传（文档级） */
  function onPaste(e: React.ClipboardEvent) {
    const files = e.clipboardData?.files
    if (files?.length) {
      e.preventDefault()
      onDropFiles(files)
    }
  }

  async function download(item: FileItem) {
    if (item.size != null && item.size > 100 * 1024 * 1024) {
      const okConfirm = window.confirm(`该文件 ${formatBytes(item.size)}，超过 100MB，确认打开下载？`)
      if (!okConfirm) return
    }
    const { url } = await filesApi.downloadUrl(item.id)
    window.open(url, '_blank', 'noopener')
  }

  /** 在网盘网页端打开（OneDrive / Google Drive 各自的原生页面） */
  async function openInProvider(item: FileItem) {
    const { url } = await filesApi.openLink(item.id)
    window.open(url, '_blank', 'noopener')
  }

  /* 未绑定引导 */
  if (!providers.isLoading && provider == null) {
    return (
      <div>
        <PageHeader title="文件" subtitle="网盘文件浏览器" actions={
          <Button variant="primary" size="sm" disabled title="请先连接网盘账号">
            <Upload className="size-4" aria-hidden /> 上传文件
          </Button>
        } />
        <Card className="mx-auto max-w-[480px] p-6 text-center">
          <EmptyState
            icon={Link2}
            title="暂时无法加载文件来源"
            description="内置存储无需连接云盘。请重试；若仍不可用，请检查服务端存储状态。"
            action={
              <Button variant="primary" size="sm" onClick={() => void providers.refetch()}>
                <Link2 className="size-4" aria-hidden /> 重试
              </Button>
            }
          />
        </Card>
      </div>
    )
  }

  return (
    <div className="flex h-full min-h-0 flex-col" onPaste={onPaste}>
      <input
        ref={fileInput}
        type="file"
        multiple
        hidden
        aria-label="选择上传文件"
        onChange={(e) => {
          onDropFiles(e.currentTarget.files)
          e.currentTarget.value = ''
        }}
      />
      <PageHeader
        className="[&>div:last-child]:max-w-full [&>div:last-child]:flex-wrap"
        title="文件"
        subtitle={provider?.provider === 'local' ? '服务器持久化存储 · 无需连接云盘' : provider ? `${providerLabel(provider.provider)} · ${provider.accountName ?? '已连接'}` : '文件浏览器'}
        actions={
          <>
            {memory.path === '/' && (
              <Link
                to="/recycle-bin"
                className="inline-flex h-8 items-center gap-1.5 rounded-ctl px-3 text-[13px] font-medium text-text-2 transition-colors outline-none hover:bg-surface hover:text-text-1"
              >
                <Trash2 className="size-4" aria-hidden /> 回收站
              </Link>
            )}
            {/* 账号选择：两个及以上账号时必须能切换（工单 F2.3 / AC-5） */}
            {selectableAccounts.length > 1 && (
              <label className="flex min-w-0 max-w-full items-center gap-1.5 text-xs text-text-3">
                <span className="sr-only">选择网盘账号</span>
                <select
                  aria-label="选择网盘账号"
                  className="max-w-full rounded-ctl border border-border bg-bg px-2 py-1 text-xs text-text-1 outline-none"
                  value={provider?.id ?? ''}
                  onChange={(e) => {
                    setAccountId(e.target.value)
                    setJSON(STORAGE_KEYS.fileAccountId, e.target.value)
                    // 换账号 = 换一棵目录树，路径回到根并清空选择
                    patchMemory({ path: '/' })
                    setSelectedIds(new Set())
                  }}
                >
                  {selectableAccounts.map((account) => (
                    <option key={account.id} value={account.id}>
                      {providerLabel(account.provider)} · {account.accountName ?? account.id.slice(0, 8)}
                      {account.isDefault ? '（默认）' : ''}
                      {account.status !== 'connected' ? '（不可用）' : ''}
                    </option>
                  ))}
                </select>
              </label>
            )}
            {selectableAccounts.length === 1 && provider && (
              <Chip>{providerLabel(provider.provider)}</Chip>
            )}
            {providerReady && provider && !provider.isDefault && (
              <Button variant="ghost" size="sm" onClick={() => {
                void filesApi.setDefault(provider.id).then(() => queryClient.invalidateQueries({ queryKey: ['files'] }))
                  .catch((error: unknown) => notifyError(error instanceof Error ? error.message : '设置默认存储失败'))
              }}>设为附件默认</Button>
            )}
            <Button variant="ghost" size="sm" className="lg:hidden" onClick={() => setTreeOpen(true)}>
              目录
            </Button>
            <Button
              variant="primary"
              size="sm"
              disabled={!providerReady}
              title={provider ? `上传到 ${provider.accountName ?? providerLabel(provider.provider)}：${memory.path}` : '请先连接网盘账号'}
              onClick={() => fileInput.current?.click()}
            >
              <Upload className="size-4" aria-hidden /> 上传文件
            </Button>
            <Button variant="ghost" size="sm" className="relative" onClick={() => setTransferOpen((o) => !o)}>
              <Upload className="size-4" aria-hidden /> 传输
              {activeTransfers > 0 && (
                <span className="absolute -top-1 -right-1 grid size-4 place-items-center rounded-full bg-primary text-[10px] text-primary-fg">{activeTransfers}</span>
              )}
            </Button>
            <Button variant="secondary" size="sm" onClick={() => setMySharesOpen(true)}>
              <Share2 className="size-4" aria-hidden /> 我的分享
            </Button>
            <Button variant="primary" size="sm" disabled={!providerReady} onClick={() => setNameDialog({ mode: 'folder' })}>
              <FolderPlus className="size-4" aria-hidden /> 新建文件夹
            </Button>
          </>
        }
      />
      {provider && !providerReady && <div role="alert" className="mx-3 mb-3 rounded-card border border-border bg-surface px-3 py-2 text-sm text-text-2">
        当前文件来源不可用。请重新连接，或手动选择内置存储；不会自动更换上传位置。
      </div>}
      {provider?.provider === 'local' && providerReady && <ManagedCapacitySummary query={managedCapacity} />}

      {/* 同步状态横幅（条件轮询） */}
      {syncStatus.data?.syncStatus === 'syncing' && (
        <div className="mb-2 flex items-center gap-2 rounded-ctl border border-info-border bg-info-soft px-3 py-1.5 text-xs text-info">
          <RefreshCw className="size-3.5 animate-spin" aria-hidden />
          正在同步 {provider ? providerLabel(provider.provider) : '网盘'} 目录…（每 2 秒刷新状态）
        </div>
      )}
      {syncStatus.data?.syncStatus === 'error' && syncStatus.data.lastError && (
        <div className="mb-2 flex items-center gap-2 rounded-ctl border border-crit-border bg-crit-soft px-3 py-1.5 text-xs text-crit">
          {syncStatus.data.lastError}
          <Button
            variant="ghost"
            size="sm"
            className="ml-auto"
            loading={mutations.startSync.isPending}
            onClick={() => provider && void mutations.startSync.mutateAsync(provider.id)}
          >
            重新同步
          </Button>
        </div>
      )}

      <div className="flex min-h-0 flex-1 gap-4">
        {/* 左：文件夹树 */}
        <aside className="hidden w-[220px] shrink-0 overflow-y-auto rounded-card border border-border bg-bg p-2 shadow-card lg:block">
          {providerId && (
            <FolderTree
              providerId={providerId}
              currentPath={memory.path}
              onNavigate={(p) => patchMemory({ path: p })}
            />
          )}
        </aside>

        {/* 中：工具行 + 列表（拖放热区） */}
        <div
          role="region"
          aria-label="文件列表，可拖放或粘贴文件上传"
          tabIndex={0}
          className={cn('flex min-w-0 flex-1 flex-col rounded-card border bg-bg shadow-card transition-colors', dragging ? 'border-primary bg-primary-soft/30' : 'border-border')}
          onDragEnter={(e) => {
            e.preventDefault()
            dragDepth.current++
            setDragging(true)
          }}
          onDragOver={(e) => e.preventDefault()}
          onDragLeave={() => {
            dragDepth.current--
            if (dragDepth.current <= 0) setDragging(false)
          }}
          onDrop={(e) => {
            e.preventDefault()
            dragDepth.current = 0
            setDragging(false)
            onDropFiles(e.dataTransfer.files)
          }}
        >
          {/* 工具行 */}
          <div className="flex flex-wrap items-center gap-2 border-b border-divider px-3 py-2">
            {/* 面包屑 */}
            <nav className="flex min-w-0 items-center gap-0.5 text-[13px]">
              {breadcrumbs.map((b, i) => (
                <span key={b.path} className="flex min-w-0 items-center gap-0.5">
                  {i > 0 && <ChevronRight className="size-3.5 shrink-0 text-text-4" aria-hidden />}
                  <button
                    type="button"
                    onClick={() => patchMemory({ path: b.path })}
                    className={cn('truncate rounded-ctl px-1 py-0.5 outline-none hover:bg-surface', i === breadcrumbs.length - 1 ? 'font-medium text-text-1' : 'text-text-3')}
                  >
                    {b.name}
                  </button>
                </span>
              ))}
            </nav>

            <div className="ml-auto flex items-center gap-1.5">
              <div className="relative">
                <Search className="pointer-events-none absolute top-2 left-2 size-3.5 text-text-4" aria-hidden />
                <Input
                  className="h-7 w-40 pl-7 text-[13px]"
                  placeholder="搜索文件…"
                  value={q}
                  onChange={(e) => setQ(e.target.value)}
                />
              </div>
              <Chip active={memory.searchScope === 'all'} onClick={() => patchMemory({ searchScope: memory.searchScope === 'all' ? 'folder' : 'all' })}>
                全盘
              </Chip>
              <span className="tnum hidden text-[11px] text-text-4 sm:inline">{total} 项</span>
              <Segmented
                size="sm"
                value={memory.view}
                onValueChange={(v) => patchMemory({ view: v })}
                options={[
                  { value: 'list', label: <List className="size-3.5" aria-hidden /> },
                  { value: 'grid', label: <Grid2X2 className="size-3.5" aria-hidden /> },
                ]}
              />
            </div>
          </div>

          {/* 列表/网格 */}
          <div className="min-h-0 flex-1 overflow-y-auto">
            {isLoading ? (
              <div className="space-y-1.5 p-3">
                {Array.from({ length: 8 }, (_, i) => <Skeleton key={i} className="h-9" />)}
              </div>
            ) : listItems.length === 0 ? (
              <EmptyState
                title={q.trim() ? '没有匹配的文件' : '这个文件夹是空的'}
                description={q.trim() ? '试试更换关键词或切换搜索范围。' : '点击「上传文件」选择文件，也可拖放或粘贴到这里。'}
              />
            ) : memory.view === 'list' ? (
              <table className="w-full text-[13px]">
                <thead className="sticky top-0 z-10 bg-surface text-left text-xs text-text-3">
                  <tr>
                    <th className="w-9 px-3 py-2">
                      <input
                        type="checkbox"
                        aria-label="全选"
                        className="size-3.5 accent-primary"
                        checked={selectedIds.size === listItems.length && listItems.length > 0}
                        onChange={(e) => setSelectedIds(e.target.checked ? new Set(listItems.map((i) => i.id)) : new Set())}
                      />
                    </th>
                    <th className="px-2 py-2 font-medium">
                      <SortHeader label="名称" active={memory.sort === 'name'} order={memory.order} onClick={() => patchMemory({ sort: 'name', order: memory.sort === 'name' && memory.order === 'asc' ? 'desc' : 'asc' })} />
                    </th>
                    <th className="w-28 px-2 py-2 text-right font-medium">
                      <SortHeader label="大小" active={memory.sort === 'size'} order={memory.order} onClick={() => patchMemory({ sort: 'size', order: memory.sort === 'size' && memory.order === 'asc' ? 'desc' : 'asc' })} />
                    </th>
                    <th className="hidden w-36 px-2 py-2 font-medium sm:table-cell">
                      <SortHeader label="修改时间" active={memory.sort === 'modified'} order={memory.order} onClick={() => patchMemory({ sort: 'modified', order: memory.sort === 'modified' && memory.order === 'asc' ? 'desc' : 'asc' })} />
                    </th>
                    <th className="w-10 px-2 py-2" />
                  </tr>
                </thead>
                <tbody className="divide-y divide-divider">
                  {listItems.map((item) => (
                    <FileRow
                      key={item.id}
                      item={item}
                      selected={selectedIds.has(item.id)}
                      previewing={previewItem?.id === item.id}
                      onToggleSelect={() =>
                        setSelectedIds((prev) => {
                          const next = new Set(prev)
                          if (next.has(item.id)) next.delete(item.id)
                          else next.add(item.id)
                          return next
                        })
                      }
                      onOpen={() => (item.itemType === 'folder' ? patchMemory({ path: item.path, q: '' }) : setPreviewItem(item))}
                      onPreview={() => setPreviewItem(item)}
                      onRename={() => setNameDialog({ mode: 'rename', target: item })}
                      onMove={() => setMoveDialog([item])}
                      onDelete={() => setDeleteDialog([item])}
                      onShare={accounts.find((account) => account.id === item.providerId)?.provider === 'local' ? undefined : () => setShareDialog(item)}
                      onDownload={() => void download(item)}
                      onOpenOneDrive={accounts.find((account) => account.id === item.providerId)?.provider === 'local' ? undefined : () => void openInProvider(item)}
                    />
                  ))}
                </tbody>
              </table>
            ) : (
              <div className="grid grid-cols-2 gap-3 p-3 sm:grid-cols-3 xl:grid-cols-4">
                {listItems.map((item) => (
                  <button
                    key={item.id}
                    type="button"
                    onClick={() => (item.itemType === 'folder' ? patchMemory({ path: item.path, q: '' }) : setPreviewItem(item))}
                    className={cn(
                      'flex flex-col items-center gap-2 rounded-card border p-3 text-center transition-colors outline-none',
                      previewItem?.id === item.id ? 'border-primary bg-primary-soft' : 'border-border hover:border-border-strong',
                    )}
                  >
                    <Thumbnail item={item} />
                    <span className="line-clamp-2 break-all text-[12px] text-text-1">{item.name}</span>
                    {item.itemType === 'file' && <span className="tnum text-[10px] text-text-4">{formatBytes(item.size)}</span>}
                  </button>
                ))}
              </div>
            )}
          </div>

          {/* 多选批操作条 */}
          {selectedIds.size > 0 && (
            <div className="flex shrink-0 items-center gap-2 border-t border-border bg-surface px-3 py-2">
              <span className="tnum text-[13px] text-text-2">已选 {selectedIds.size} 项</span>
              <Button
                variant="secondary"
                size="sm"
                loading={mutations.move.isPending}
                onClick={() => setMoveDialog(listItems.filter((i) => selectedIds.has(i.id)))}
              >
                移动
              </Button>
              <Button
                variant="danger-soft"
                size="sm"
                onClick={() => setDeleteDialog(listItems.filter((i) => selectedIds.has(i.id)))}
              >
                <Trash2 className="size-3.5" aria-hidden /> 删除
              </Button>
              <Button variant="ghost" size="sm" className="ml-auto" onClick={() => setSelectedIds(new Set())}>
                取消选择
              </Button>
            </div>
          )}
        </div>

        {/*
          右：预览/传输面板。
          仅在有选中文件或传输任务时占位，否则整列收起、中间栏自动占满宽度
          （此前恒定显示「选择文件以预览」空态，白白吃掉 340px）。
        */}
        {(previewItem != null || transferOpen || activeTransfers > 0) && (
          <aside className={cn(
            'shrink-0',
            transferOpen
              ? 'fixed inset-x-3 bottom-24 z-30 max-h-[70dvh] overflow-y-auto xl:static xl:z-auto xl:max-h-none xl:w-[340px] xl:overflow-visible'
              : 'hidden w-[340px] xl:block',
          )}>
            {transferOpen || activeTransfers > 0 ? (
              <TransferPanel onClose={() => setTransferOpen(false)} />
            ) : (
              <FilePreview item={previewItem!} providerKey={accounts.find((account) => account.id === previewItem?.providerId)?.provider} onClose={() => setPreviewItem(null)} />
            )}
          </aside>
        )}
      </div>

      {/* 窄屏抽屉：目录树 */}
      {treeOpen && createPortal(
        <div className="fixed inset-0 z-50 flex lg:hidden">
          <div className="absolute inset-0 bg-text-1/30" onClick={() => setTreeOpen(false)} />
          <div className="relative z-10 h-full w-[260px] animate-[pim-slide-in-left_240ms_cubic-bezier(.32,.72,.24,1)] overflow-y-auto bg-bg p-3">
            <FolderTree
              providerId={provider?.id ?? ''}
              currentPath={memory.path}
              onNavigate={(p) => {
                patchMemory({ path: p })
                setTreeOpen(false)
              }}
            />
          </div>
        </div>, document.body
      )}

      {/* 窄屏抽屉：预览 */}
      {previewItem && createPortal(
        <div className="fixed inset-0 z-50 xl:hidden">
          <div className="absolute inset-0 bg-text-1/30" onClick={() => setPreviewItem(null)} />
          <div className="absolute inset-y-0 right-0 z-10 flex w-[min(420px,100vw)] flex-col bg-bg">
            <FilePreview item={previewItem} providerKey={accounts.find((account) => account.id === previewItem.providerId)?.provider} onClose={() => setPreviewItem(null)} />
          </div>
        </div>, document.body
      )}

      {/* 弹窗族 */}
      {nameDialog && (
        <FileNameDialog
          mode={nameDialog.mode}
          target={nameDialog.target}
          currentPath={memory.path}
          providerId={provider?.id ?? ''}
          onClose={() => setNameDialog(null)}
        />
      )}
      {moveDialog && <MoveDialog items={moveDialog} providerId={provider?.id ?? ''} onClose={() => setMoveDialog(null)} />}
      {deleteDialog && <DeleteDialog items={deleteDialog} onClose={() => setDeleteDialog(null)} onDone={() => setSelectedIds(new Set())} />}
      {shareDialog && <ShareDialog item={shareDialog} onClose={() => setShareDialog(null)} />}
      {mySharesOpen && <MySharesDialog onClose={() => setMySharesOpen(false)} />}
    </div>
  )
}

const CAPACITY_EXCLUSION_LABELS: Record<string, string> = {
  'legacy-note-parts': '旧 .part 材料',
  'unreceived-reservations': '未接收预留',
  'directory-and-database-metadata': '目录/数据库元数据',
  'server-share-copies': '服务器分享副本',
  'physical-volume-availability': '物理卷可用量',
}

function capacityMetric(value: number | null | undefined): string {
  if (value == null || !Number.isFinite(value) || value < 0) return '未知'
  if (value < 1024) return `${value} B`

  const units = ['KiB', 'MiB', 'GiB', 'TiB', 'PiB']
  let scaled = value
  let unitIndex = -1
  do {
    scaled /= 1024
    unitIndex += 1
  } while (scaled >= 1024 && unitIndex < units.length - 1)

  return `${scaled.toFixed(2)} ${units[unitIndex]}`
}

function capacityCount(value: number | null | undefined): string {
  return value == null ? '未知' : new Intl.NumberFormat('zh-CN').format(value)
}

function capacityPercent(used: number | null | undefined, quota: number | null | undefined): number | null {
  if (used == null || quota == null || !Number.isFinite(used) || !Number.isFinite(quota) || quota <= 0) return null
  return Math.min(100, Math.max(0, (used / quota) * 100))
}

function ManagedCapacitySummary({ query }: { query: ReturnType<typeof useManagedCapacity> }) {
  const data = query.data
  const percent = capacityPercent(data?.usedBytes, data?.quotaBytes)
  const overage = data?.usedBytes != null && data.quotaBytes != null && data.usedBytes > data.quotaBytes
    ? data.usedBytes - data.quotaBytes
    : null
  const excludedScopes = data?.excludedScopes ?? []

  return (
    <section aria-label="内置存储容量" className="mx-3 mb-3 rounded-card border border-border bg-surface px-3 py-2.5">
      <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-[13px]">
        <span className="font-medium text-text-1">已核实的托管对象用量</span>
        {query.isLoading && <span className="text-text-3">正在读取…</span>}
        {data && (
          <span className="tnum text-text-2">
            {capacityMetric(data.usedBytes)} / {capacityMetric(data.quotaBytes)}
          </span>
        )}
        <Button
          variant="ghost"
          size="sm"
          className="ml-auto"
          loading={query.isFetching}
          onClick={() => void query.refetch()}
        >
          <RefreshCw className="size-3.5" aria-hidden /> 刷新
        </Button>
      </div>

      {query.isError && (
        <InlineAlert tone="crit" title="容量读取失败" className="mt-2">
          <div className="flex flex-wrap items-center gap-2">
            {!data && <span>暂无已确认数据。</span>}
            <span>{query.error instanceof Error ? query.error.message : '无法取得当前容量快照'}</span>
            <Button variant="ghost" size="sm" onClick={() => void query.refetch()}>重试</Button>
          </div>
        </InlineAlert>
      )}

      {data && (
        <>
          <div className="mt-2 grid grid-cols-2 gap-x-4 gap-y-1 text-xs text-text-3 sm:grid-cols-4">
            <span>剩余 {capacityMetric(data.quotaRemainingBytes)}</span>
            <span>对象 {capacityCount(data.objectCount)} / {capacityCount(data.objectQuota)}，剩余 {capacityCount(data.objectQuotaRemaining)}</span>
            <span>刷新于 {data.refreshedAt ? new Date(data.refreshedAt).toLocaleString('zh-CN') : '未知'}</span>
            <span>范围 {data.measurementScope || '未知'}</span>
          </div>
          {percent != null && (
            <div
              className="mt-2 h-1.5 overflow-hidden rounded-full bg-surface-2"
              role="progressbar"
              aria-label="内置存储容量使用比例"
              aria-valuemin={0}
              aria-valuemax={100}
              aria-valuenow={percent}
            >
              <div className={cn('h-full rounded-full', overage != null ? 'bg-crit' : 'bg-primary')} style={{ width: String(percent) + '%' }} />
            </div>
          )}
          {overage != null && <p className="mt-1 text-xs text-crit">已超出 {capacityMetric(overage)}</p>}
          <p className="mt-2 text-xs text-text-3">
            这是受限的 managed-blob-objects 统计，不代表完整服务器容量。当前不含{' '}
            {excludedScopes.map((scope) => CAPACITY_EXCLUSION_LABELS[scope] ?? scope).join('、') || '未知范围'}。
          </p>
        </>
      )}
    </section>
  )
}

/* ── 行 / 缩略图 / 排序头 ─────────────────────────────────── */

function SortHeader({ label, active, order, onClick }: { label: string; active: boolean; order: 'asc' | 'desc'; onClick: () => void }) {
  return (
    <button type="button" onClick={onClick} className={cn('inline-flex items-center gap-1 outline-none hover:text-text-1', active && 'text-text-1')}>
      {label}
      {active && <span className="text-[9px]">{order === 'asc' ? '▲' : '▼'}</span>}
    </button>
  )
}

function Thumbnail({ item }: { item: FileItem }) {
  const isImage = item.mimeType?.startsWith('image/')
  const imageUrl = useCachedBlobUrl(
    'thumbnail',
    `files-thumbnail:${item.id}`,
    (signal) => fetchBlob(`/api/v1/files/items/${item.id}/thumbnail?size=medium`, signal),
    Boolean(isImage && item.itemType !== 'folder'),
  )

  if (item.itemType === 'folder') {
    return <span className="grid size-10 place-items-center rounded-ctl bg-surface-2 text-text-3"><FolderPlus className="size-5" aria-hidden /></span>
  }
  if (imageUrl.url) return <img src={imageUrl.url} alt="" className="size-10 rounded-ctl object-cover" />
  return <span className="grid size-10 place-items-center rounded-ctl bg-surface-2 text-text-3"><FileIcon className="size-5" aria-hidden /></span>
}

function FileRow({
  item,
  selected,
  previewing,
  onToggleSelect,
  onOpen,
  onPreview,
  onRename,
  onMove,
  onDelete,
  onShare,
  onDownload,
  onOpenOneDrive,
}: {
  item: FileItem
  selected: boolean
  previewing: boolean
  onToggleSelect: () => void
  onOpen: () => void
  onPreview: () => void
  onRename: () => void
  onMove: () => void
  onDelete: () => void
  onShare?: () => void
  onDownload: () => void
  onOpenOneDrive?: () => void
}) {
  return (
    <tr className={cn('transition-colors hover:bg-surface', (selected || previewing) && 'bg-primary-soft/60')}>
      <td className="px-3 py-1.5">
        <input type="checkbox" checked={selected} onChange={onToggleSelect} className="size-3.5 accent-primary" aria-label={`选择 ${item.name}`} />
      </td>
      <td className="px-2 py-1.5">
        <button type="button" onClick={onOpen} className="flex min-w-0 items-center gap-2 text-left outline-none">
          <span className="grid size-5 shrink-0 place-items-center text-text-3">
            {item.itemType === 'folder' ? <FolderPlus className="size-3.5" aria-hidden /> : <FileIcon className="size-3.5" aria-hidden />}
          </span>
          <span className="truncate text-text-1" title={item.path}>{item.name}</span>
        </button>
      </td>
      <td className="tnum px-2 py-1.5 text-right text-text-3">{item.itemType === 'folder' ? '—' : formatBytes(item.size)}</td>
      <td className="tnum hidden px-2 py-1.5 text-text-3 sm:table-cell">{new Date(item.modifiedAt).toLocaleString('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' })}</td>
      <td className="px-2 py-1.5">
        <DropdownMenu.Root>
          <DropdownMenu.Trigger asChild>
            <button type="button" aria-label={`${item.name} 操作`} className="rounded-ctl p-1 text-text-3 outline-none hover:bg-surface-2 data-[state=open]:bg-surface-2">
              <MoreHorizontal className="size-4" aria-hidden />
            </button>
          </DropdownMenu.Trigger>
          <DropdownMenu.Portal>
            <DropdownMenu.Content sideOffset={4} align="end" className="z-50 min-w-32 rounded-ctl border border-border bg-bg p-1 shadow-overlay animate-[pim-pop-in_150ms_ease-out]">
              {item.itemType === 'file' && (
                <>
                  <MenuItem onSelect={onPreview}>预览</MenuItem>
                  <MenuItem onSelect={onDownload}><Download className="size-3.5" aria-hidden /> 下载</MenuItem>
                </>
              )}
              <MenuItem onSelect={onRename}>重命名</MenuItem>
              <MenuItem onSelect={onMove}>移动到…</MenuItem>
              {onShare && <MenuItem onSelect={onShare}>
                <ExternalLink className="size-3.5" aria-hidden /> 分享
              </MenuItem>}
              {onOpenOneDrive && <MenuItem onSelect={onOpenOneDrive}>在网盘中打开</MenuItem>}
              <DropdownMenu.Separator className="my-1 h-px bg-divider" />
              <MenuItem onSelect={onDelete} danger>
                <Trash2 className="size-3.5" aria-hidden /> 删除
              </MenuItem>
            </DropdownMenu.Content>
          </DropdownMenu.Portal>
        </DropdownMenu.Root>
      </td>
    </tr>
  )
}

function MenuItem({ children, onSelect, danger, disabled }: { children: React.ReactNode; onSelect: () => void; danger?: boolean; disabled?: boolean }) {
  return (
    <DropdownMenu.Item
      disabled={disabled}
      onSelect={onSelect}
      className={cn(
        'flex cursor-default items-center gap-2 rounded-ctl px-2 py-1.5 text-[13px] outline-none data-[highlighted]:bg-surface data-[disabled]:opacity-50',
        danger ? 'text-crit data-[highlighted]:bg-crit-soft' : 'text-text-1',
      )}
    >
      {children}
    </DropdownMenu.Item>
  )
}

