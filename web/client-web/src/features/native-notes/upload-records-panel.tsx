import { useEffect, useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { RefreshCw, Upload } from 'lucide-react'
import { Button, Dialog, DialogBody, DialogContent, DialogHeader, EmptyState, InlineAlert, Skeleton, StatusBadge } from '@/components/ui'
import type { Tone } from '@/components/ui'
import { ApiError } from '@/api/client'
import { formatTime } from '@/lib/datetime'
import type {
  NativeNoteUploadSource,
  NativeNoteUploadSourcePage,
  NativeNotesClient,
} from './api'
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
  isCurrent: boolean
  currentUnconfirmed: boolean
  phase: string
  fileCount: number | null
  recordings: number | null
  failureReason: string | null
  failedAt: string | null
}

interface CapturedFailure {
  error: unknown
  at: string
}

interface ReadFailures {
  first: CapturedFailure | null
  terminal: CapturedFailure | null
  recent: CapturedFailure | null
  recovered: boolean
}

interface UploadSourcesSnapshot {
  items: NativeNoteUploadSource[]
  total: number
  snapshotId: string | null
  unstable: boolean
  attempts: number
}

const uploadSourcePageSize = 50
const uploadSourceSnapshotAttempts = 3

const EMPTY_READ_FAILURES: ReadFailures = {
  first: null,
  terminal: null,
  recent: null,
  recovered: false,
}

class UploadSourceSnapshotChanged extends Error {
  constructor() {
    super('上传记录分页快照发生变化')
    this.name = 'UploadSourceSnapshotChanged'
  }
}

export function UploadRecordsDialog({
  target,
  ownerId,
  serverBinding,
  api,
  onClose,
}: {
  target: UploadRecordsTarget
  ownerId: string
  serverBinding: string
  api: NativeNotesClient
  onClose: () => void
}) {
  const noteId = target.noteId
  const scoped = Boolean(noteId)
  const [readFailures, setReadFailures] = useState<ReadFailures>(EMPTY_READ_FAILURES)
  const noteQueryKey = ['native-notes', ownerId, serverBinding, 'upload-records', 'note', noteId] as const
  const accountQueryKey = ['native-notes', ownerId, serverBinding, 'upload-records', 'account'] as const

  function captureAttemptFailure(failure: unknown) {
    const captured = { error: failure, at: new Date().toISOString() }
    setReadFailures((current) => ({
      ...current,
      first: current.first ?? captured,
      recent: captured,
      recovered: false,
    }))
  }

  function markAttemptSuccess() {
    setReadFailures((current) => current.recovered ? current : { ...current, recovered: true })
  }

  const noteVersions = useQuery({
    queryKey: noteQueryKey,
    queryFn: async ({ signal }) => {
      try {
        const versions = await api.versions(noteId ?? '', signal)
        markAttemptSuccess()
        return versions
      } catch (failure) {
        captureAttemptFailure(failure)
        throw failure
      }
    },
    enabled: scoped,
    staleTime: 0,
    refetchOnWindowFocus: true,
  })

  const accountSources = useQuery({
    queryKey: accountQueryKey,
    queryFn: async ({ signal }) => {
      try {
        const snapshot = await readUploadSourcesSnapshot(api, signal)
        markAttemptSuccess()
        return snapshot
      } catch (failure) {
        captureAttemptFailure(failure)
        throw failure
      }
    },
    enabled: !scoped,
    staleTime: 0,
    refetchOnWindowFocus: true,
  })

  const data = scoped ? noteVersions.data : accountSources.data
  const error = scoped ? noteVersions.error : accountSources.error
  const loading = scoped ? noteVersions.isPending : accountSources.isPending
  const fetching = scoped ? noteVersions.isFetching : accountSources.isFetching
  const failedBeforeLoad = error != null && data === undefined

  useEffect(() => {
    // React Query only publishes this error after its configured retries are
    // exhausted. Keep the first terminal failure the user actually saw; later
    // focus or manual attempts may only add a newer failure entry.
    if (error == null || fetching) return
    const captured = { error, at: new Date().toISOString() }
    setReadFailures((current) => {
      if (current.recent?.error === error && current.terminal != null) return current
      return {
        ...current,
        terminal: current.terminal ?? captured,
        recent: captured,
      }
    })
  }, [error, fetching])

  const rows = useMemo<UploadRecordRow[]>(() => {
    if (scoped) {
      return (noteVersions.data ?? []).map((upload) =>
        noteUploadRecord(upload, target.noteTitle, noteId ?? ''))
    }
    const snapshot = accountSources.data
    if (!snapshot) return []
    return snapshot.items.map((source) =>
      sourceUploadRecord(source, snapshot.unstable && source.isCurrent))
  }, [accountSources.data, noteId, noteVersions.data, scoped, target.noteTitle])

  const primaryFailure = readFailures.terminal?.error ?? error
  const retainedFailure = readFailures.terminal ?? readFailures.first ?? readFailures.recent
  const unstable = !scoped && accountSources.data?.unstable === true

  function retry() {
    if (scoped) void noteVersions.refetch()
    else void accountSources.refetch()
  }

  return <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
    <DialogContent className="max-w-[740px]">
      <DialogHeader
        title="上传记录"
        description={scoped
          ? `仅显示《${target.noteTitle || '未命名笔记'}》关联的上传版本；不会混入其他笔记、账号或服务器绑定。`
          : '当前登录账号与当前服务器绑定下的全部上传版本，含进行中的未完成上传。'}
      />
      <DialogBody className="space-y-3">
        {!scoped && <p className="text-[11px] leading-5 text-text-4">
          这里汇总当前账号与当前服务器绑定下的上传版本；进行中的版本会标注为上传中，未提交完成前不会成为当前版本。
        </p>}

        {failedBeforeLoad
          ? <InlineAlert tone="crit" title="上传记录读取失败">
            <p>{errorText(primaryFailure)}</p>
            <FailureDetails error={primaryFailure} />
            {readFailures.first && readFailures.first.error !== primaryFailure && <details
              className="mt-2 rounded-ctl border border-border bg-surface px-3 py-2 text-xs text-text-3"
            >
              <summary className="cursor-pointer font-medium text-text-2">
                首次读取失败（自动重试前，仍可回看）
              </summary>
              <RetainedFailure failure={readFailures.first} recovered={false} />
            </details>}
            {readFailures.recent &&
              readFailures.recent.error !== primaryFailure &&
              readFailures.recent.error !== readFailures.first?.error && <details
                className="mt-2 rounded-ctl border border-border bg-surface px-3 py-2 text-xs text-text-3"
              >
                <summary className="cursor-pointer font-medium text-text-2">
                  最近一次读取失败（未覆盖终止错误）
                </summary>
                <RetainedFailure failure={readFailures.recent} recovered={false} />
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
                {readFailures.first && readFailures.first.error !== error && <details
                  className="mt-2 rounded-ctl border border-border bg-surface px-3 py-2 text-xs text-text-3"
                >
                  <summary className="cursor-pointer font-medium text-text-2">首次读取失败（仍可回看）</summary>
                  <RetainedFailure failure={readFailures.first} recovered={false} />
                </details>}
                {readFailures.terminal &&
                  readFailures.terminal.error !== error &&
                  readFailures.terminal.error !== readFailures.first?.error && <details
                    className="mt-2 rounded-ctl border border-border bg-surface px-3 py-2 text-xs text-text-3"
                  >
                    <summary className="cursor-pointer font-medium text-text-2">终止读取失败（仍可回看）</summary>
                    <RetainedFailure failure={readFailures.terminal} />
                  </details>}
                {readFailures.recent &&
                  readFailures.recent.error !== error &&
                  readFailures.recent.error !== readFailures.first?.error &&
                  readFailures.recent.error !== readFailures.terminal?.error && <details
                    className="mt-2 rounded-ctl border border-border bg-surface px-3 py-2 text-xs text-text-3"
                  >
                    <summary className="cursor-pointer font-medium text-text-2">最近一次读取失败（仍可回看）</summary>
                    <RetainedFailure failure={readFailures.recent} />
                  </details>}
                <Button className="mt-2" size="sm" loading={fetching} disabled={fetching} onClick={retry}>
                  <RefreshCw className="size-4" aria-hidden />重试刷新
                </Button>
              </InlineAlert>}
              {retainedFailure && error == null && <RetainedFailures failures={readFailures} />}

              {rows.length === 0
                ? <EmptyState
                  icon={Upload}
                  title={scoped ? '该篇没有可显示的上传记录' : '还没有可显示的上传记录'}
                  description={scoped
                    ? '当前账号和当前服务器绑定下没有该篇的可读取版本；不会显示其他笔记的记录。'
                    : '当前账号和当前服务器绑定下还没有上传版本；可稍后刷新或在单篇详情继续上传。'}
                />
                : <ol
                  className="space-y-2"
                  aria-label="上传记录列表"
                  data-upload-total={scoped ? rows.length : accountSources.data?.total}
                  data-upload-snapshot={scoped ? undefined : accountSources.data?.snapshotId ?? undefined}
                  data-upload-unstable={unstable ? 'true' : undefined}
                >
                  {rows.map((row) => <UploadRecordItem key={row.key} row={row} />)}
                </ol>}

              {unstable && <InlineAlert tone="warn" title="上传记录分页尚未稳定">
                <p>
                  读取过程中上传记录持续变化，未能在有限次重读内确认完整分页快照。
                  已丢弃混合页，当前只显示最后一次读取的第一页；未经整组核对，所有当前版标记均已隐藏。
                  请重新读取核对，本页不会把不完整集合当成已结束。
                </p>
                <Button className="mt-2" size="sm" loading={fetching} disabled={fetching} onClick={retry}>
                  <RefreshCw className="size-4" aria-hidden />重新读取上传记录
                </Button>
              </InlineAlert>}
            </>}
      </DialogBody>
    </DialogContent>
  </Dialog>
}

function RetainedFailures({ failures }: { failures: ReadFailures }) {
  const terminal = failures.terminal
  const first = failures.first
  const recent = failures.recent
  if (!terminal && !first && !recent) return null
  return <details className="rounded-ctl border border-border bg-surface px-3 py-2 text-xs text-text-3">
    <summary className="cursor-pointer font-medium text-text-2">上次读取失败（已恢复，仍可回看）</summary>
    {terminal && <RetainedFailure failure={terminal} label="终止失败" />}
    {first && first.error !== terminal?.error && <RetainedFailure failure={first} label="首次失败" />}
    {recent &&
      recent.error !== terminal?.error &&
      recent.error !== first?.error && <RetainedFailure failure={recent} label="最近一次失败" />}
  </details>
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
    data-upload-current={row.isCurrent ? 'true' : 'false'}
    data-upload-unconfirmed-current={row.currentUnconfirmed ? 'true' : undefined}
    data-upload-phase={row.phase}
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
    </p>
    <p className="mt-1 text-xs leading-5 text-text-3">{status.detail}</p>
    {row.phase === 'Failed' && (row.failureReason || row.failedAt) && <p
      className="mt-1 text-xs leading-5 text-text-3"
    >
      {row.failureReason && <span className="block break-words">失败原因：{row.failureReason}</span>}
      {row.failedAt && <span className="block">失败时间 {formatTime(row.failedAt)}</span>}
    </p>}
  </li>
}

function uploadSourceKey(source: NativeNoteUploadSource) {
  return `${source.noteId}/${source.versionId}`
}

function validatePage(
  page: NativeNoteUploadSourcePage,
  expectedOffset: number,
  expectedTotal?: number,
  expectedSnapshotId?: string,
) {
  if (page.offset !== expectedOffset ||
      page.items.length > uploadSourcePageSize ||
      !Number.isInteger(page.total) || page.total < 0 ||
      page.offset + page.items.length > page.total ||
      (expectedTotal !== undefined && page.total !== expectedTotal) ||
      (expectedSnapshotId !== undefined && page.snapshotId !== expectedSnapshotId) ||
      page.snapshotId.trim().length === 0) {
    throw new UploadSourceSnapshotChanged()
  }
}

function validateCompleteSet(items: NativeNoteUploadSource[], total: number) {
  if (items.length !== total) throw new UploadSourceSnapshotChanged()
  const versionIds = new Set<string>()
  const currentKeysByNoteId = new Map<string, Set<string>>()
  for (const item of items) {
    const key = uploadSourceKey(item)
    if (versionIds.has(item.versionId)) throw new UploadSourceSnapshotChanged()
    versionIds.add(item.versionId)
    if (!item.isCurrent) continue
    const currentKeys = currentKeysByNoteId.get(item.noteId) ?? new Set<string>()
    currentKeys.add(key)
    currentKeysByNoteId.set(item.noteId, currentKeys)
  }
  for (const currentKeys of currentKeysByNoteId.values()) {
    if (currentKeys.size > 1) throw new UploadSourceSnapshotChanged()
  }
}

async function readUploadSourcesSnapshotAttempt(
  api: NativeNotesClient,
  signal: AbortSignal,
): Promise<{ first: NativeNoteUploadSourcePage; items: NativeNoteUploadSource[] }> {
  const first = await api.uploadSources(0, uploadSourcePageSize, true, signal)
  validatePage(first, 0)
  const items = [...first.items]
  while (items.length < first.total) {
    if (first.items.length === 0) throw new UploadSourceSnapshotChanged()
    const page = await api.uploadSources(items.length, uploadSourcePageSize, true, signal)
    validatePage(page, items.length, first.total, first.snapshotId)
    if (page.items.length === 0) throw new UploadSourceSnapshotChanged()
    const pageKeys = page.items.map(uploadSourceKey)
    if (new Set(pageKeys).size !== pageKeys.length) throw new UploadSourceSnapshotChanged()
    items.push(...page.items)
  }
  validateCompleteSet(items, first.total)
  return { first, items }
}

async function readUploadSourcesSnapshot(
  api: NativeNotesClient,
  signal: AbortSignal,
): Promise<UploadSourcesSnapshot> {
  let lastFirst: NativeNoteUploadSourcePage | null = null
  for (let attempt = 1; attempt <= uploadSourceSnapshotAttempts; attempt += 1) {
    try {
      const result = await readUploadSourcesSnapshotAttempt(api, signal)
      return {
        items: result.items,
        total: result.first.total,
        snapshotId: result.first.snapshotId,
        unstable: false,
        attempts: attempt,
      }
    } catch (failure) {
      if (!(failure instanceof UploadSourceSnapshotChanged) || signal.aborted) throw failure
      // Keep the newest first page only for the explicit unstable state. It is
      // never combined with a page read from another snapshot.
      lastFirst = await api.uploadSources(0, uploadSourcePageSize, true, signal)
      validatePage(lastFirst, 0)
    }
  }
  if (!lastFirst) throw new UploadSourceSnapshotChanged()
  return {
    items: lastFirst.items,
    total: lastFirst.total,
    snapshotId: lastFirst.snapshotId,
    unstable: true,
    attempts: uploadSourceSnapshotAttempts,
  }
}

function noteUploadRecord(upload: NoteMaterialUpload, title: string, noteId: string): UploadRecordRow {
  return {
    key: `${noteId}/${upload.versionId}`,
    noteId,
    versionId: upload.versionId,
    title: title || '未命名笔记',
    createdAt: upload.createdAt,
    isCurrent: upload.isCurrent,
    currentUnconfirmed: false,
    phase: upload.hasConflict ? 'Conflict' : upload.phase,
    fileCount: upload.files.length,
    recordings: null,
    failureReason: upload.failureReason ?? null,
    failedAt: upload.failedAt ?? null,
  }
}

function sourceUploadRecord(
  source: NativeNoteUploadSource,
  currentUnconfirmed = false,
): UploadRecordRow {
  return {
    key: uploadSourceKey(source),
    noteId: source.noteId,
    versionId: source.versionId,
    title: source.title || '未命名笔记',
    createdAt: source.createdAt,
    isCurrent: currentUnconfirmed ? false : source.isCurrent,
    currentUnconfirmed,
    phase: source.phase,
    fileCount: null,
    recordings: source.recordings,
    failureReason: source.failureReason ?? null,
    failedAt: source.failedAt ?? null,
  }
}

function uploadStatus(row: UploadRecordRow): {
  kindLabel: string
  kindTone: Tone
  phaseLabel: string
  phaseTone: Tone
  detail: string
} {
  if (row.currentUnconfirmed) {
    return {
      kindLabel: '当前状态待核对',
      kindTone: 'warn',
      phaseLabel: phaseName(row.phase),
      phaseTone: 'warn',
      detail: '分页快照未能收敛，已隐藏未经整组核对的当前版标记；请重新读取确认。',
    }
  }
  if (row.phase === 'Uploading') {
    return {
      kindLabel: '未完成上传',
      kindTone: 'info',
      phaseLabel: '上传中',
      phaseTone: 'info',
      detail: '该版本尚未完整提交，不会成为当前笔记；补传完成后才会进入可用版本。',
    }
  }
  if (row.phase === 'Failed') {
    return {
      kindLabel: '上传失败',
      kindTone: 'crit',
      phaseLabel: '上传失败',
      phaseTone: 'crit',
      detail: '该版本未完成提交，记录会保留到清理或重新上传。',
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
      phaseLabel: phaseName(row.phase),
      phaseTone: 'ok',
      detail: '当前笔记使用的完整版本。',
    }
  }
  return {
    kindLabel: '历史版',
    kindTone: 'neutral',
    phaseLabel: phaseName(row.phase),
    phaseTone: 'neutral',
    detail: '已完整保存、当前未采用的历史版本。',
  }
}

function phaseName(phase: string) {
  if (phase === 'Uploaded') return '已提交'
  if (phase === 'Uploading') return '上传中'
  if (phase === 'Conflict') return '冲突'
  if (phase === 'Failed') return '失败'
  return phase || '状态待核对'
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
