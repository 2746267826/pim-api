import { useMemo, useState } from 'react'
import {
  useInfiniteQuery,
  useQuery,
  useQueryClient,
  type InfiniteData,
} from '@tanstack/react-query'
import { RefreshCw, Upload } from 'lucide-react'
import { Button, Dialog, DialogBody, DialogContent, DialogHeader, EmptyState, InlineAlert, Skeleton, StatusBadge } from '@/components/ui'
import type { Tone } from '@/components/ui'
import { ApiError } from '@/api/client'
import { formatTime } from '@/lib/datetime'
import type { NativeNotesClient, NativeNoteUploadSource, NativeNoteUploadSources } from './api'
import type { NoteMaterialUpload } from './material-model'
import { versionShortId } from './version-model'

export interface UploadRecordsTarget {
  noteId: string | null
  noteTitle: string
}

interface UploadRecordRow {
  key: string
  noteId: string
  versionId: string
  title: string
  createdAt: string
  expiresAt: string | null
  isCurrent: boolean
  phase: string
  fileCount: number | null
  recordings: number | null
}

const uploadSourcePageSize = 50

interface UploadSourcesSnapshot {
  total: number
  keys: string[]
}

interface UploadSourcesPageParam {
  offset: number
  snapshot: UploadSourcesSnapshot | null
  targetCount: number
}

interface UploadSourcesPage extends NativeNoteUploadSources {
  snapshot: UploadSourcesSnapshot
  reset: boolean
}

interface CapturedFailure {
  error: unknown
  at: string
}

export function UploadRecordsDialog({
  target,
  ownerId,
  serverBinding,
  api,
  onClose,
  onShowAll,
}: {
  target: UploadRecordsTarget
  ownerId: string
  serverBinding: string
  api: NativeNotesClient
  onClose: () => void
  onShowAll: () => void
}) {
  const noteId = target.noteId
  const scoped = Boolean(noteId)
  const queryClient = useQueryClient()
  const [readFailures, setReadFailures] = useState<{
    first: CapturedFailure | null
    latest: CapturedFailure | null
  }>({ first: null, latest: null })
  const noteQueryKey = ['native-notes', ownerId, serverBinding, 'upload-records', 'note', noteId]
  const accountQueryKey = ['native-notes', ownerId, serverBinding, 'upload-records', 'account']

  function captureReadFailure(failure: unknown, key: readonly unknown[]) {
    if (queryClient.getQueryData(key) !== undefined) return
    const captured = { error: failure, at: new Date().toISOString() }
    setReadFailures((current) => ({
      first: current.first ?? captured,
      latest: captured,
    }))
  }

  const noteVersions = useQuery({
    queryKey: noteQueryKey,
    queryFn: async ({ signal }) => {
      try {
        return await api.versions(noteId ?? '', signal)
      } catch (failure) {
        captureReadFailure(failure, noteQueryKey)
        throw failure
      }
    },
    enabled: scoped,
  })
  const accountSources = useInfiniteQuery<
    UploadSourcesPage,
    Error,
    InfiniteData<UploadSourcesPage>,
    readonly unknown[],
    UploadSourcesPageParam
  >({
    queryKey: accountQueryKey,
    queryFn: async ({ pageParam, signal }) => {
      try {
        // 来源接口只有 offset 分页。续页前重读首页，用 total 与首页 keys 识别
        // 页间新增/过期的结果集漂移；一旦变化就从首页重建，避免直接拼接旧 offset。
        const firstPage = await api.uploadSources(0, uploadSourcePageSize, true, signal)
        const snapshot = uploadSourcesSnapshot(firstPage)
        if (pageParam.offset === 0) {
          return { ...firstPage, snapshot, reset: true }
        }
        if (pageParam.snapshot &&
            sameUploadSourcesSnapshot(pageParam.snapshot, snapshot)) {
          const page = await api.uploadSources(
            pageParam.offset, uploadSourcePageSize, true, signal)
          return { ...page, snapshot, reset: false }
        }

        const rebuildTarget = Math.max(pageParam.targetCount, firstPage.items.length)
        let items = [...firstPage.items]
        let total = firstPage.total
        while (items.length < rebuildTarget && items.length < total) {
          const next = await api.uploadSources(
            items.length, uploadSourcePageSize, true, signal)
          // 重建过程中结果集再次变化时不混合两代快照，只返回已读的一致前缀。
          if (next.total !== total || next.items.length === 0) break
          items = items.concat(next.items)
        }
        return {
          total,
          offset: 0,
          items: dedupeUploadSources(items),
          snapshot,
          reset: true,
        }
      } catch (failure) {
        captureReadFailure(failure, accountQueryKey)
        throw failure
      }
    },
    initialPageParam: {
      offset: 0,
      snapshot: null,
      targetCount: uploadSourcePageSize,
    },
    getNextPageParam: (last) => {
      const loaded = last.offset + last.items.length
      return loaded < last.total
        ? { offset: loaded, snapshot: last.snapshot, targetCount: loaded + uploadSourcePageSize }
        : undefined
    },
    enabled: !scoped,
  })

  const rows = useMemo<UploadRecordRow[]>(() => {
    if (scoped) {
      return (noteVersions.data ?? []).map((upload) =>
        noteUploadRecord(upload, target.noteTitle, noteId ?? ''))
    }
    const pages = accountSources.data?.pages ?? []
    const lastReset = pages.map((page) => page.reset).lastIndexOf(true)
    const snapshotPages = lastReset >= 0 ? pages.slice(lastReset) : pages
    return dedupeUploadSources(snapshotPages.flatMap((page) => page.items))
      .map(sourceUploadRecord)
  }, [accountSources.data, noteId, noteVersions.data, scoped, target.noteTitle])

  const loading = scoped ? noteVersions.isPending : accountSources.isPending
  const fetching = scoped ? noteVersions.isFetching : accountSources.isFetching
  const error = scoped ? noteVersions.error : accountSources.error
  const hasData = scoped ? noteVersions.data !== undefined : accountSources.data !== undefined
  const failedBeforeLoad = error != null && !hasData

  function retry() {
    if (scoped) void noteVersions.refetch()
    else void accountSources.refetch()
  }

  return <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
    <DialogContent className="max-w-[720px]">
      <DialogHeader
        title="上传记录"
        description={scoped
          ? `仅显示《${target.noteTitle || '未命名笔记'}》关联的上传版本；不会混入其他笔记、账号或服务器绑定。`
          : '当前登录账号与当前服务器绑定下的全部上传版本，含进行中的未完成上传。'}
      />
      <DialogBody className="space-y-3">
        {scoped && <Button size="sm" variant="ghost" className="self-start" onClick={onShowAll}>
          查看全部上传记录
        </Button>}
        {!scoped && <p className="text-[11px] leading-5 text-text-4">
          这里汇总当前账号与当前服务器绑定下的上传版本；进行中的版本会标注为上传中，未提交完成前不会成为当前版本。
        </p>}

        {failedBeforeLoad
          ? <InlineAlert tone="crit" title="上传记录读取失败">
            <p>{errorText(error)}</p>
            <FailureDetails error={error} />
            {readFailures.first && readFailures.first.error !== error &&
              <p className="mt-2 text-[11px] text-text-4">
                自动重试已耗尽，以上显示最后一次失败；首次失败仍可在下方回看。
              </p>}
            {readFailures.first && readFailures.first.error !== error && <details
              className="mt-2 rounded-ctl border border-border bg-surface px-3 py-2 text-xs text-text-3"
            >
              <summary className="cursor-pointer font-medium text-text-2">
                首次读取失败（自动重试前，仍可回看）
              </summary>
              <RetainedFailure failure={readFailures.first} recovered={false} />
            </details>}
            <Button className="mt-2" size="sm" loading={fetching} disabled={fetching} onClick={retry}>
              <RefreshCw className="size-4" aria-hidden />重试读取
            </Button>
          </InlineAlert>
          : loading
            ? <div role="status" className="space-y-2" aria-label="正在读取上传记录">
              <Skeleton className="h-20" />
              <Skeleton className="h-20" />
              <p className="text-center text-xs text-text-3">正在读取上传记录…</p>
            </div>
            : <>
              {error != null && <InlineAlert tone="warn" title="上传记录刷新失败">
                已保留上次成功读取的记录。<span className="ml-1">{errorText(error)}</span>
                <FailureDetails error={error} />
                <Button className="mt-2" size="sm" loading={fetching} disabled={fetching} onClick={retry}>
                  <RefreshCw className="size-4" aria-hidden />重试刷新
                </Button>
              </InlineAlert>}
              {readFailures.latest && error == null && <details className="rounded-ctl border border-border bg-surface px-3 py-2 text-xs text-text-3">
                <summary className="cursor-pointer font-medium text-text-2">上次读取失败（已恢复，仍可回看）</summary>
                <RetainedFailure
                  failure={readFailures.latest}
                  label={readFailures.first && readFailures.first.error !== readFailures.latest.error
                    ? '最近一次失败'
                    : undefined}
                />
                {readFailures.first &&
                  readFailures.first.error !== readFailures.latest.error && <RetainedFailure
                    failure={readFailures.first}
                    label="首次失败"
                  />}
              </details>}

              {rows.length === 0
                ? <EmptyState
                  icon={Upload}
                  title={scoped ? '该篇没有可显示的上传记录' : '还没有可显示的上传记录'}
                  description={scoped
                    ? '当前账号和当前服务器绑定下没有该篇的可读取版本；不会显示其他笔记的记录。'
                    : '当前账号和当前服务器绑定下还没有上传版本；可稍后刷新或在单篇详情继续上传。'}
                />
                : <ol className="space-y-2" aria-label="上传记录列表">
                  {rows.map((row) => <UploadRecordItem key={row.key} row={row} />)}
                </ol>}

              {!scoped && accountSources.hasNextPage && <Button
                size="sm"
                className="w-full"
                loading={accountSources.isFetchingNextPage}
                onClick={() => void accountSources.fetchNextPage()}
              >
                加载更多上传记录
              </Button>}
            </>}
      </DialogBody>
    </DialogContent>
  </Dialog>
}

function RetainedFailure({
  failure,
  label,
  recovered = true,
}: {
  failure: CapturedFailure
  label?: string
  recovered?: boolean
}) {
  return <div className="mt-2 first:mt-0">
    {label && <p className="font-medium text-text-2">{label}</p>}
    <p className="mt-1 break-words">{errorText(failure.error)}</p>
    <FailureDetails error={failure.error} />
    <p className="mt-1 text-[11px] text-text-4">
      失败时间 {formatTime(failure.at)}；{recovered
        ? '本次成功读取没有覆盖这条失败记录。'
        : '自动重试没有覆盖这条首次失败记录。'}
    </p>
  </div>
}

function UploadRecordItem({ row }: { row: UploadRecordRow }) {
  const status = uploadStatus(row)
  return <li
    data-upload-record={`${row.noteId}/${row.versionId}`}
    className="rounded-ctl border border-border bg-bg p-3"
  >
    <div className="flex flex-wrap items-center gap-2">
      <span className="min-w-0 flex-1 truncate text-sm font-medium text-text-1">{row.title}</span>
      <StatusBadge tone={status.kindTone} dot={false} size="xs">{status.kindLabel}</StatusBadge>
      <StatusBadge tone={status.phaseTone} dot={false} size="xs">{status.phaseLabel}</StatusBadge>
    </div>
    <p className="mt-1 flex flex-wrap gap-x-2 text-[11px] text-text-4">
      <span>上传开始 {formatTime(row.createdAt)}</span>
      <span className="mono">版本 {versionShortId(row.versionId)}</span>
      {row.fileCount != null && <span>{row.fileCount} 个文件</span>}
      {row.recordings != null && <span>{row.recordings} 段录音</span>}
      {row.phase === 'Uploading' && row.expiresAt != null &&
        <span>未完成版本保留至 {formatTime(row.expiresAt)}</span>}
    </p>
    <p className="mt-1 text-xs leading-5 text-text-3">{status.detail}</p>
  </li>
}

function uploadSourceKey(source: NativeNoteUploadSource) {
  return `${source.noteId}/${source.versionId}`
}

function uploadSourcesSnapshot(page: NativeNoteUploadSources): UploadSourcesSnapshot {
  return {
    total: page.total,
    keys: page.items.map(uploadSourceKey),
  }
}

function sameUploadSourcesSnapshot(a: UploadSourcesSnapshot, b: UploadSourcesSnapshot) {
  return a.total === b.total &&
    a.keys.length === b.keys.length &&
    a.keys.every((key, index) => key === b.keys[index])
}

function dedupeUploadSources(items: NativeNoteUploadSource[]) {
  const seen = new Set<string>()
  return items.filter((item) => {
    const key = uploadSourceKey(item)
    if (seen.has(key)) return false
    seen.add(key)
    return true
  })
}

function noteUploadRecord(upload: NoteMaterialUpload, title: string, noteId: string): UploadRecordRow {
  return {
    key: `${noteId}/${upload.versionId}`,
    noteId,
    versionId: upload.versionId,
    title: title || '未命名笔记',
    createdAt: upload.createdAt,
    expiresAt: upload.expiresAt ?? null,
    isCurrent: upload.isCurrent,
    phase: upload.phase,
    fileCount: upload.files.length,
    recordings: null,
  }
}

function sourceUploadRecord(source: NativeNoteUploadSource): UploadRecordRow {
  return {
    key: `${source.noteId}/${source.versionId}`,
    noteId: source.noteId,
    versionId: source.versionId,
    title: source.title || '未命名笔记',
    createdAt: source.createdAt,
    expiresAt: null,
    isCurrent: source.isCurrent,
    phase: source.phase,
    fileCount: null,
    recordings: source.recordings,
  }
}

function uploadStatus(row: UploadRecordRow): {
  kindLabel: string
  kindTone: Tone
  phaseLabel: string
  phaseTone: Tone
  detail: string
} {
  if (row.phase === 'Uploading') {
    return {
      kindLabel: '未完成上传',
      kindTone: 'info',
      phaseLabel: '上传中',
      phaseTone: 'info',
      detail: '该版本尚未完整提交，不会成为当前笔记；补传完成后才会进入可用版本。',
    }
  }
  if (row.phase === 'Conflict') {
    return {
      kindLabel: '冲突候选',
      kindTone: 'warn',
      phaseLabel: '等待选择',
      phaseTone: 'warn',
      detail: '该版本与当时服务器内容不一致，需要在笔记页比较后选择采用哪一份。',
    }
  }
  if (row.isCurrent) {
    return {
      kindLabel: '当前版',
      kindTone: 'ok',
      phaseLabel: row.phase === 'Uploaded' ? '已提交' : row.phase || '状态待核对',
      phaseTone: 'ok',
      detail: '当前笔记使用的完整版本。',
    }
  }
  return {
    kindLabel: '历史版',
    kindTone: 'neutral',
    phaseLabel: row.phase === 'Uploaded' ? '已提交' : row.phase || '状态待核对',
    phaseTone: 'neutral',
    detail: '已完整保存、当前未采用的历史版本。',
  }
}

function errorText(error: unknown) {
  if (error instanceof ApiError) {
    return [
      error.message,
      error.status > 0 ? `HTTP ${error.status}` : null,
      error.code >= 0 ? `错误码 ${error.code}` : null,
      error.correlationId ? `关联编号 ${error.correlationId}` : null,
    ].filter(Boolean).join(' · ')
  }
  return error instanceof Error ? error.message : '请求失败，请刷新核对'
}

function FailureDetails({ error }: { error: unknown }) {
  if (!(error instanceof ApiError)) return null
  const envelope = [
    error.status > 0 ? `HTTP ${error.status}` : null,
    error.code >= 0 ? `错误码 ${error.code}` : null,
    error.correlationId ? `关联编号 ${error.correlationId}` : null,
  ].filter(Boolean).join(' · ')
  if (!envelope) return null
  return <details className="mt-2 text-xs text-text-3">
    <summary className="cursor-pointer font-medium text-text-2">查看错误详情</summary>
    <p className="mt-1 break-words">{envelope}
      {error.correlationId && <a
        className="ml-1 text-primary underline underline-offset-2"
        href={`/diagnostics/client?id=${encodeURIComponent(error.correlationId)}`}
      >查看诊断</a>}
    </p>
  </details>
}
