import { useEffect, useMemo, useState } from 'react'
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
  currentUnconfirmed: boolean
  phase: string
  fileCount: number | null
  recordings: number | null
}

const uploadSourcePageSize = 50
const uploadSourceSnapshotAttempts = 2

interface UploadSourcesPageParam {
  offset: number
  prefixKeys: string[] | null
  targetCount: number
}

interface UploadSourcesPage extends NativeNoteUploadSources {
  verifiedPrefix: NativeNoteUploadSource[]
  unconfirmedCurrentKeys?: string[]
  unstable?: boolean
}

interface UploadSourcesPrefix {
  firstPage: NativeNoteUploadSources
  items: NativeNoteUploadSource[]
  total: number
  consistent: boolean
  currentConflictNoteIds: string[]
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

  function captureFirstFailure(failure: unknown, key: readonly unknown[]) {
    if (queryClient.getQueryData(key) !== undefined) return
    const captured = { error: failure, at: new Date().toISOString() }
    setReadFailures((current) => ({
      first: current.first ?? captured,
      latest: current.latest,
    }))
  }

  const noteVersions = useQuery({
    queryKey: noteQueryKey,
    queryFn: async ({ signal }) => {
      try {
        return await api.versions(noteId ?? '', signal)
      } catch (failure) {
        captureFirstFailure(failure, noteQueryKey)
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
        if (pageParam.offset === 0) {
          return await readUploadSourcesFirstPage(api, signal)
        }

        const expectedPrefix = pageParam.prefixKeys ?? []
        const before = await readUploadSourcesPrefix(api, expectedPrefix, signal)
        if (!before.consistent) {
          return await rebuildUploadSources(
            api, before.firstPage, pageParam.targetCount, signal,
            before.currentConflictNoteIds)
        }

        const page = await api.uploadSources(
          pageParam.offset, uploadSourcePageSize, true, signal)
        const candidateItems = before.items.concat(page.items)
        const candidatePrefix = candidateItems.map(uploadSourceKey)
        const candidateConflictNoteIds = currentConflictNoteIds(candidateItems)
        const after = await readUploadSourcesPrefix(
          api, candidatePrefix, signal, candidateItems)
        if (candidateConflictNoteIds.size === 0 && page.items.length > 0 &&
            page.offset === pageParam.offset &&
            before.total === page.total && page.total === after.total && after.consistent) {
          return { ...page, verifiedPrefix: after.items }
        }
        // 已展示前缀或新续页任一处漂移：丢弃续页，以最新首页重建已请求的深度。
        const knownConflictNoteIds = new Set([
          ...candidateConflictNoteIds,
          ...after.currentConflictNoteIds,
        ])
        return await rebuildUploadSources(
          api, after.firstPage, pageParam.targetCount, signal, knownConflictNoteIds)
      } catch (failure) {
        captureFirstFailure(failure, accountQueryKey)
        throw failure
      }
    },
    initialPageParam: {
      offset: 0,
      prefixKeys: null,
      targetCount: uploadSourcePageSize,
    },
    getNextPageParam: (last) => {
      if (last.unstable) return undefined
      const loaded = last.offset + last.items.length
      return loaded < last.total
        ? {
          offset: loaded,
          prefixKeys: last.verifiedPrefix.map(uploadSourceKey),
          targetCount: loaded + uploadSourcePageSize,
        }
        : undefined
    },
    enabled: !scoped,
  })

  useEffect(() => {
    // 只把查询真正 settled 的终端错误记为“上次显示的失败”。自动重试中的单次失败
    // 只更新 fetchFailureReason，不会发出 error 状态，因此恢复批次的临时失败不会
    // 覆盖用户刚刚看到的末次错误。
    const cache = queryClient.getQueryCache()
    const activeKey = scoped
      ? ['native-notes', ownerId, serverBinding, 'upload-records', 'note', noteId]
      : ['native-notes', ownerId, serverBinding, 'upload-records', 'account']
    const activeQuery = cache.find({ queryKey: activeKey, exact: true })
    if (!activeQuery) return
    return cache.subscribe((event) => {
      if (event.type !== 'updated') return
      const action = event.action
      if (action.type !== 'error' || !('error' in action)) return
      if (event.query !== activeQuery) return
      setReadFailures((current) => ({
        first: current.first,
        latest: { error: action.error, at: new Date().toISOString() },
      }))
    })
  }, [queryClient, scoped, ownerId, serverBinding, noteId])

  const rows = useMemo<UploadRecordRow[]>(() => {
    if (scoped) {
      return (noteVersions.data ?? []).map((upload) =>
        noteUploadRecord(upload, target.noteTitle, noteId ?? ''))
    }
    const pages = accountSources.data?.pages ?? []
    const latestPrefix = pages.at(-1)?.verifiedPrefix ?? pages.flatMap((page) => page.items)
    const unconfirmedCurrentKeys = new Set(pages.at(-1)?.unconfirmedCurrentKeys ?? [])
    return dedupeUploadSources(latestPrefix)
      .map((source) => sourceUploadRecord(
        source, unconfirmedCurrentKeys.has(uploadSourceKey(source))))
  }, [accountSources.data, noteId, noteVersions.data, scoped, target.noteTitle])

  const loading = scoped ? noteVersions.isPending : accountSources.isPending
  const fetching = scoped ? noteVersions.isFetching : accountSources.isFetching
  const error = scoped ? noteVersions.error : accountSources.error
  const hasData = scoped ? noteVersions.data !== undefined : accountSources.data !== undefined
  const failedBeforeLoad = error != null && !hasData
  const unstableSources = !scoped && Boolean(accountSources.data?.pages.at(-1)?.unstable)
  const retainedFailure = readFailures.latest ?? readFailures.first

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
              {retainedFailure && error == null && <details className="rounded-ctl border border-border bg-surface px-3 py-2 text-xs text-text-3">
                <summary className="cursor-pointer font-medium text-text-2">上次读取失败（已恢复，仍可回看）</summary>
                <RetainedFailure
                  failure={retainedFailure}
                  label={!readFailures.latest ? '首次失败' :
                    readFailures.first && readFailures.first.error !== readFailures.latest.error
                      ? '最近一次失败'
                      : undefined}
                />
                {readFailures.latest && readFailures.first &&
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

              {!scoped && unstableSources && <InlineAlert tone="warn" title="上传记录分页尚未稳定">
                <p>
                  读取过程中上传记录持续变化，暂时无法确认完整一致的分页快照；当前只显示最新首页的一致前缀。
                  {accountSources.data?.pages.at(-1)?.unconfirmedCurrentKeys?.length
                    ? '已隐藏同一篇笔记的冲突当前版标记，请重新读取确认。'
                    : ''}
                </p>
                <Button className="mt-2" size="sm" loading={fetching} disabled={fetching} onClick={retry}>
                  <RefreshCw className="size-4" aria-hidden />重新读取上传记录
                </Button>
              </InlineAlert>}
              {!scoped && !unstableSources && accountSources.hasNextPage && <Button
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

function sameUploadSourceState(left: NativeNoteUploadSource, right: NativeNoteUploadSource | undefined) {
  return right != null && left.phase === right.phase && left.isCurrent === right.isCurrent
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

function currentConflictNoteIds(items: NativeNoteUploadSource[]) {
  const currentKeysByNoteId = new Map<string, Set<string>>()
  for (const item of items) {
    if (!item.isCurrent) continue
    const keys = currentKeysByNoteId.get(item.noteId) ?? new Set<string>()
    keys.add(uploadSourceKey(item))
    currentKeysByNoteId.set(item.noteId, keys)
  }
  return new Set([...currentKeysByNoteId]
    .filter(([, keys]) => keys.size > 1)
    .map(([id]) => id))
}

function suppressUnconfirmedCurrentMarkers(
  items: NativeNoteUploadSource[],
  noteIdsToSuppress: Iterable<string>,
) {
  const suppressedNoteIds = new Set(noteIdsToSuppress)
  const unconfirmedCurrentKeys = items
    .filter((item) => item.isCurrent && suppressedNoteIds.has(item.noteId))
    .map(uploadSourceKey)
  return {
    items: items.map((item) => item.isCurrent && suppressedNoteIds.has(item.noteId)
      ? { ...item, isCurrent: false }
      : item),
    unconfirmedCurrentKeys,
  }
}

async function readUploadSourcesFirstPage(
  api: NativeNotesClient,
  signal: AbortSignal,
): Promise<UploadSourcesPage> {
  let firstPage = await api.uploadSources(0, uploadSourcePageSize, true, signal)
  const conflictNoteIds = new Set<string>()
  for (let attempt = 0; attempt < uploadSourceSnapshotAttempts; attempt += 1) {
    const conflictingIds = currentConflictNoteIds(firstPage.items)
    if (conflictingIds.size === 0) {
      return { ...firstPage, verifiedPrefix: firstPage.items }
    }
    conflictingIds.forEach((id) => conflictNoteIds.add(id))
    if (attempt + 1 < uploadSourceSnapshotAttempts) {
      firstPage = await api.uploadSources(0, uploadSourcePageSize, true, signal)
    }
  }

  const safePrefix = suppressUnconfirmedCurrentMarkers(firstPage.items, conflictNoteIds)
  return {
    ...firstPage,
    items: safePrefix.items,
    verifiedPrefix: safePrefix.items,
    unconfirmedCurrentKeys: safePrefix.unconfirmedCurrentKeys,
    unstable: true,
  }
}

async function readUploadSourcesPrefix(
  api: NativeNotesClient,
  expectedKeys: string[],
  signal: AbortSignal,
  expectedItems?: NativeNoteUploadSource[],
): Promise<UploadSourcesPrefix> {
  let firstPage: NativeNoteUploadSources | null = null
  let total: number | null = null
  let consistent = true
  const items: NativeNoteUploadSource[] = []
  for (let offset = 0; offset < expectedKeys.length; offset += uploadSourcePageSize) {
    const page = await api.uploadSources(offset, uploadSourcePageSize, true, signal)
    if (offset === 0) firstPage = page
    if (total == null) total = page.total
    if (page.offset !== offset || page.total !== total || page.total < expectedKeys.length) {
      consistent = false
    }
    const expected = expectedKeys.slice(offset, offset + uploadSourcePageSize)
    const actual = page.items.map(uploadSourceKey)
    if (actual.length !== expected.length ||
        actual.some((key, index) => key !== expected[index])) {
      consistent = false
    }
    const expectedPageItems = expectedItems?.slice(offset, offset + uploadSourcePageSize)
    if (expectedPageItems && (page.items.length !== expectedPageItems.length ||
        page.items.some((item, index) => !sameUploadSourceState(item, expectedPageItems[index])))) {
      consistent = false
    }
    items.push(...page.items)
  }
  if (new Set(expectedKeys).size !== expectedKeys.length ||
      new Set(items.map(uploadSourceKey)).size !== items.length) {
    consistent = false
  }
  if (!firstPage) {
    firstPage = await api.uploadSources(0, uploadSourcePageSize, true, signal)
    total = firstPage.total
    items.push(...firstPage.items)
  }
  const currentConflicts = currentConflictNoteIds(items)
  if (currentConflicts.size > 0) consistent = false
  return {
    firstPage,
    items,
    total: total ?? firstPage.total,
    consistent,
    currentConflictNoteIds: [...currentConflicts],
  }
}

async function rebuildUploadSources(
  api: NativeNotesClient,
  firstPage: NativeNoteUploadSources,
  targetCount: number,
  signal: AbortSignal,
  knownConflictNoteIds: Iterable<string> = [],
): Promise<UploadSourcesPage> {
  let basePage = firstPage
  const conflictedNoteIds = new Set(knownConflictNoteIds)
  for (let attempt = 0; attempt < uploadSourceSnapshotAttempts; attempt += 1) {
    let items = dedupeUploadSources(basePage.items)
    let total = basePage.total
    let consistent = true
    const baseConflicts = currentConflictNoteIds(items)
    baseConflicts.forEach((id) => conflictedNoteIds.add(id))
    if (baseConflicts.size > 0) {
      consistent = false
      if (attempt + 1 < uploadSourceSnapshotAttempts) {
        basePage = await api.uploadSources(0, uploadSourcePageSize, true, signal)
      }
      continue
    }
    while (items.length < targetCount && items.length < total) {
      const offset = items.length
      const page = await api.uploadSources(offset, uploadSourcePageSize, true, signal)
      const candidate = dedupeUploadSources(items.concat(page.items))
      const candidateConflicts = currentConflictNoteIds(candidate)
      candidateConflicts.forEach((id) => conflictedNoteIds.add(id))
      const check = await readUploadSourcesPrefix(
        api, candidate.map(uploadSourceKey), signal, candidate)
      check.currentConflictNoteIds.forEach((id) => conflictedNoteIds.add(id))
      if (candidateConflicts.size > 0 ||
          candidate.length !== items.length + page.items.length ||
          page.items.length === 0 || page.total !== total ||
          page.total !== check.total || page.offset !== offset || !check.consistent) {
        basePage = check.firstPage
        consistent = false
        break
      }
      items = check.items
      total = check.total
      basePage = check.firstPage
    }
    if (consistent) {
      return {
        total,
        offset: 0,
        items,
        verifiedPrefix: items,
      }
    }
  }
  // 有限次重读后仍无法确认一致快照：只保留最新首页前缀，并给用户明确的重试入口。
  const safePrefix = suppressUnconfirmedCurrentMarkers(
    dedupeUploadSources(basePage.items), conflictedNoteIds)
  return {
    total: basePage.total,
    offset: 0,
    items: safePrefix.items,
    verifiedPrefix: safePrefix.items,
    unconfirmedCurrentKeys: safePrefix.unconfirmedCurrentKeys,
    unstable: true,
  }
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
    currentUnconfirmed: false,
    phase: upload.phase,
    fileCount: upload.files.length,
    recordings: null,
  }
}

function sourceUploadRecord(
  source: NativeNoteUploadSource,
  currentUnconfirmed = false,
): UploadRecordRow {
  return {
    key: `${source.noteId}/${source.versionId}`,
    noteId: source.noteId,
    versionId: source.versionId,
    title: source.title || '未命名笔记',
    createdAt: source.createdAt,
    expiresAt: null,
    isCurrent: source.isCurrent,
    currentUnconfirmed,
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
  if (row.currentUnconfirmed && row.phase === 'Uploaded') {
    return {
      kindLabel: '当前状态待核对',
      kindTone: 'warn',
      phaseLabel: '已提交',
      phaseTone: 'warn',
      detail: '同一篇笔记的多个版本曾同时标记为当前版；已隐藏当前标记，请重新读取确认。',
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
