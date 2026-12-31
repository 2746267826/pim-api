import { useState, type ReactNode } from 'react'
import { AlertTriangle, Check, Copy, History, RefreshCw } from 'lucide-react'
import { Button, Card, InlineAlert, Skeleton, StatusBadge } from '@/components/ui'
import { formatTime } from '@/lib/datetime'
import { copyText } from '@/lib/clipboard'
import { cn } from '@/lib/utils'
import type { NativeNoteMemberResolutionRequest } from './api'
import { parseMaterialVersion, type NoteMaterialUpload, type NoteMaterialVersion } from './material-model'
import {
  buildNoteVersionViews,
  safeVersionSummary,
  type NoteVersionView,
  type SafeVersionSummary,
} from './version-model'

export interface PromoteVersionOutcome {
  status: 'adopted' | 'confirmed' | 'stale' | 'failed'
  message: string
}

export interface ConflictMaterialState {
  material?: NoteMaterialVersion
  loading: boolean
  error?: unknown
}

export interface NoteVersionPanelProps {
  mode?: 'admin' | 'conflict'
  noteId: string
  versions: NoteMaterialUpload[]
  versionsLoading: boolean
  versionsError: unknown
  refreshIssue: string[]
  current: NoteMaterialVersion | undefined
  currentLoading: boolean
  currentError: unknown
  selectedVersionId: string
  conflictMaterials: Record<string, ConflictMaterialState | undefined>
  promoteInFlight: boolean
  promotingVersionId: string
  resolvingVersionId: string
  onOpenVersion: (versionId: string) => void
  onOpenCurrent: () => void
  onRefresh: () => void
  onCancelConflict: () => void
  onPromote: (versionId: string) => Promise<PromoteVersionOutcome>
  onResolveConflict: (
    versionId: string,
    memberResolutions: NativeNoteMemberResolutionRequest[],
  ) => Promise<PromoteVersionOutcome>
  /** A full-text hit came from the pending/conflict version. */
  searchTargetPending?: boolean
}

export function NoteVersionPanel({
  mode = 'admin',
  noteId,
  versions,
  versionsLoading,
  versionsError,
  refreshIssue,
  current,
  currentLoading,
  currentError,
  selectedVersionId,
  conflictMaterials,
  promoteInFlight,
  promotingVersionId,
  resolvingVersionId,
  onOpenVersion,
  onOpenCurrent,
  onRefresh,
  onCancelConflict,
  onPromote,
  onResolveConflict,
  searchTargetPending = false,
}: NoteVersionPanelProps) {
  const isAdmin = mode === 'admin'
  const views = buildNoteVersionViews(versions)
  const conflictVersions = views.filter((view) => view.kind === 'conflict')
  const currentVersionId = current?.upload.currentVersionId ?? versions.find((version) => version.isCurrent)?.versionId ?? null
  const conflictKey = `${noteId}:${currentVersionId ?? 'none'}:${conflictVersions.map((view) => view.upload.versionId).join(',')}`
  const [dismissedConflictKey, setDismissedConflictKey] = useState('')
  const [notice, setNotice] = useState<{ tone: 'ok' | 'warn' | 'crit'; text: string } | null>(null)
  const showConflict = refreshIssue.length === 0 && Boolean(current) &&
    conflictVersions.length > 0 && dismissedConflictKey !== conflictKey
  const currentSummary = safeVersionSummary(current)

  function cancelConflict() {
    if (promoteInFlight) return
    setDismissedConflictKey(conflictKey)
    setNotice(null)
    onCancelConflict()
  }

  async function promote(versionId: string) {
    if (promoteInFlight) return
    setNotice(null)
    try {
      const outcome = await onPromote(versionId)
      setNotice({
        tone: outcome.status === 'adopted' || outcome.status === 'confirmed'
          ? 'ok'
          : outcome.status === 'stale' ? 'warn' : 'crit',
        text: outcome.message,
      })
    } catch (failure) {
      setNotice({
        tone: 'crit',
        text: `${errorText(failure)}。未确认本次操作是否成功，请刷新核对后再选择。`,
      })
    }
  }

  async function resolveConflict(
    versionId: string,
    memberResolutions: NativeNoteMemberResolutionRequest[],
  ) {
    if (promoteInFlight) return
    setNotice(null)
    try {
      const outcome = await onResolveConflict(versionId, memberResolutions)
      setNotice({
        tone: outcome.status === 'adopted' || outcome.status === 'confirmed'
          ? 'ok'
          : outcome.status === 'stale' ? 'warn' : 'crit',
        text: outcome.message,
      })
    } catch (failure) {
      setNotice({
        tone: 'crit',
        text: `${errorText(failure)}。未确认本次操作是否成功，请刷新核对后再选择。`,
      })
    }
  }

  if (!isAdmin) {
    if (refreshIssue.length > 0) {
      return (
        <Card className="mb-4 space-y-3 p-4">
          {notice && <InlineAlert tone={notice.tone} title={notice.tone === 'ok' ? '已完成' : '需要核对'}>{notice.text}</InlineAlert>}
          <InlineAlert tone="warn" title="暂时无法核对另一份内容">
            {refreshIssue.join('、')}未能重新读取。为避免在旧内容上继续选择，已隐藏冲突选择。
            <Button className="mt-2" size="sm" variant="secondary" disabled={promoteInFlight} onClick={onRefresh}>
              重新读取并核对
            </Button>
          </InlineAlert>
        </Card>
      )
    }
    if (versionsLoading || currentLoading) {
      return <Card className="mb-4 space-y-3 p-4"><Skeleton className="h-16" /><Skeleton className="h-16" /></Card>
    }
    if (versionsError || currentError) {
      return (
        <Card className="mb-4 space-y-3 p-4">
          <InlineAlert tone="crit" title="冲突状态读取失败">
            {errorText(versionsError ?? currentError)}。为避免在旧内容上继续选择，已隐藏冲突选择。
            <Button className="mt-2" size="sm" variant="secondary" disabled={promoteInFlight} onClick={onRefresh}>
              重新读取并核对
            </Button>
          </InlineAlert>
        </Card>
      )
    }
    if (!current || conflictVersions.length === 0) return null
    if (dismissedConflictKey === conflictKey) {
      return (
        <Card className="mb-4 flex flex-wrap items-center gap-2 p-3 text-xs text-text-2">
          <AlertTriangle className="size-4 shrink-0 text-warn" aria-hidden />
          <span className="mr-auto">还有内容等待确认；另一份内容仍保存在服务器。</span>
          <Button size="sm" variant="secondary" disabled={promoteInFlight} onClick={() => setDismissedConflictKey('')}>
            查看并选择
          </Button>
        </Card>
      )
    }
    return (
      <div className="mb-4 space-y-2">
        {notice && <InlineAlert tone={notice.tone} title={notice.tone === 'ok' ? '已完成' : '需要核对'}>{notice.text}</InlineAlert>}
        <ConflictComparison
          current={current}
          currentSummary={currentSummary}
          candidates={conflictVersions}
          materials={conflictMaterials}
          promoteInFlight={promoteInFlight}
          promotingVersionId={promotingVersionId}
          resolvingVersionId={resolvingVersionId}
          onAdopt={promote}
          onConfirmCurrent={resolveConflict}
          onCancel={cancelConflict}
          searchTargetPending={searchTargetPending}
        />
      </div>
    )
  }

  return (
    <Card className="space-y-4 p-4" aria-labelledby="note-version-heading">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div>
          <h2 id="note-version-heading" className="flex items-center gap-1.5 text-sm font-semibold text-text-1">
            <History className="size-4 text-text-3" aria-hidden /> 版本与保存编号
          </h2>
          <p className="mt-1 text-xs leading-5 text-text-3">
            每个版本都保留在服务器上。历史版本只读；发生真实冲突时，请明确选择继续使用哪一份内容。
          </p>
        </div>
        <Button size="sm" variant="ghost" aria-label="刷新版本历史" disabled={promoteInFlight} onClick={onRefresh}>
          <RefreshCw className="size-3.5" aria-hidden /> 刷新
        </Button>
      </div>

      {notice && <InlineAlert tone={notice.tone} title={notice.tone === 'ok' ? '版本已更新' : '需要核对'}>{notice.text}</InlineAlert>}

      {refreshIssue.length > 0 && (
        <InlineAlert tone="warn" title="冲突状态未完成刷新">
          {refreshIssue.join('、')}未能重新读取。为避免在旧数据上继续选择，已隐藏冲突候选。
          <Button className="mt-2" size="sm" variant="secondary" disabled={promoteInFlight} onClick={onRefresh}>
            重新读取并核对
          </Button>
        </InlineAlert>
      )}

      {currentLoading ? <Skeleton className="h-20" />
        : currentError ? (
          <InlineAlert tone="crit" title="当前版本读取失败">
            {errorText(currentError)}。版本历史可能仍可查看，请刷新后重试。
          </InlineAlert>
        ) : current ? (
          <div className="rounded-ctl border border-border bg-surface p-3 text-xs leading-5 text-text-2">
            <div className="flex flex-wrap items-center gap-2">
              <StatusBadge tone="ok" dot={false}>当前版</StatusBadge>
              {currentSummary?.revision != null && <span className="text-text-4">修订 {currentSummary.revision}</span>}
            </div>
            <dl className="mt-2 grid gap-x-4 gap-y-1 sm:grid-cols-[7rem_minmax(0,1fr)]">
              <dt className="text-text-4">当前版本 ID</dt>
              <dd className="mono break-all text-text-1">{current.upload.versionId}</dd>
              <dt className="text-text-4">来源版本</dt>
              <dd className="mono break-all text-text-1">{current.upload.baseVersionId ?? '新建笔记'}</dd>
              <dt className="text-text-4">保存时间</dt>
              <dd className="tnum text-text-1">{formatTime(current.upload.createdAt)}</dd>
            </dl>
          </div>
        ) : (
          <p className="rounded-ctl border border-border bg-surface p-3 text-xs text-text-3">
            还没有已保存的当前版本。第一次保存后会在这里显示版本 ID、保存编号和来源版本。
          </p>
        )}

      {showConflict ? (
        <ConflictComparison
          current={current}
          currentSummary={currentSummary}
          candidates={conflictVersions}
          materials={conflictMaterials}
          promoteInFlight={promoteInFlight}
          promotingVersionId={promotingVersionId}
          resolvingVersionId={resolvingVersionId}
          onAdopt={promote}
          onConfirmCurrent={resolveConflict}
          onCancel={cancelConflict}
          searchTargetPending={searchTargetPending}
        />
      ) : refreshIssue.length === 0 && current && conflictVersions.length > 0 ? (
        <div className="flex flex-wrap items-center gap-2 rounded-ctl border border-warn-border bg-warn-soft px-3 py-2 text-xs text-warn">
          <AlertTriangle className="size-4 shrink-0" aria-hidden />
          <span className="mr-auto">还有 {conflictVersions.length} 个冲突候选待处理；查看后可明确选择或稍后处理。</span>
          <Button size="sm" variant="secondary" onClick={() => setDismissedConflictKey('')}>查看冲突</Button>
        </div>
      ) : null}

      <div>
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h3 className="text-xs font-semibold text-text-1">版本历史</h3>
          <span className="tnum text-[11px] text-text-4">
            {versions.length} 个版本 · {conflictVersions.length} 个冲突候选
          </span>
        </div>
        {versionsLoading ? <div className="mt-2 space-y-2"><Skeleton className="h-16" /><Skeleton className="h-16" /></div>
          : versionsError ? (
            <InlineAlert className="mt-2" tone="crit" title="版本历史读取失败">
              <p>{errorText(versionsError)}</p>
              <Button className="mt-2" size="sm" variant="secondary" onClick={onRefresh}>重新读取</Button>
            </InlineAlert>
          ) : views.length === 0 ? (
            <p className="mt-2 rounded-ctl bg-surface p-3 text-xs text-text-3">还没有历史版本。</p>
          ) : (
            <ol className="mt-2 space-y-2" aria-label="版本历史列表">
              {views.map((view) => (
                <VersionHistoryItem
                  key={view.upload.versionId}
                  view={view}
                  selected={view.upload.versionId === selectedVersionId || (view.upload.isCurrent && !selectedVersionId)}
                  onOpen={() => view.upload.isCurrent ? onOpenCurrent() : onOpenVersion(view.upload.versionId)}
                />
              ))}
            </ol>
          )}
      </div>
    </Card>
  )
}

function VersionHistoryItem({
  view,
  selected,
  onOpen,
}: {
  view: NoteVersionView
  selected: boolean
  onOpen: () => void
}) {
  const { upload } = view
  const statusTone = view.kind === 'current' ? 'ok' : view.kind === 'conflict' ? 'warn' : view.kind === 'uploading' ? 'info' : 'neutral'
  const content = <div className="min-w-0 flex-1">
    <span className="flex flex-wrap items-center gap-1.5">
      <StatusBadge tone={statusTone} dot={false}>{view.kindLabel}</StatusBadge>
      <span className="text-xs font-medium text-text-1">{view.phaseLabel}</span>
      <time className="tnum ml-auto text-[11px] text-text-4" dateTime={upload.createdAt}>{formatTime(upload.createdAt)}</time>
    </span>
    <span className="mt-1.5 block text-[11px] leading-5 text-text-3">
      版本 ID / 保存编号 <span className="mono break-all text-text-2">{upload.versionId}</span>
    </span>
    <span className="block text-[11px] leading-5 text-text-3">
      来源版本 <span className="mono break-all text-text-2">{upload.baseVersionId ?? '新建笔记'}</span>
    </span>
  </div>

  if (!view.canOpen) {
    return <li className="rounded-ctl border border-border bg-surface p-3">{content}</li>
  }
  return <li>
    <button
      type="button"
      onClick={onOpen}
      aria-label={`查看版本 ${formatTime(upload.createdAt)}，${view.kindLabel}，版本 ID ${upload.versionId}`}
      aria-current={selected ? 'true' : undefined}
      className={cn(
        'flex w-full items-start gap-2 rounded-ctl border p-3 text-left outline-none transition-colors hover:border-border-strong hover:bg-surface',
        selected ? 'border-primary bg-primary/5' : 'border-border bg-bg',
      )}
    >
      {content}
      {selected && <Check className="mt-0.5 size-4 shrink-0 text-primary" aria-hidden />}
    </button>
  </li>
}

function ConflictComparison({
  current,
  currentSummary,
  candidates,
  materials,
  promoteInFlight,
  promotingVersionId,
  resolvingVersionId,
  onAdopt,
  onConfirmCurrent,
  onCancel,
  searchTargetPending,
}: {
  current: NoteMaterialVersion | undefined
  currentSummary: SafeVersionSummary | null
  candidates: NoteVersionView[]
  materials: Record<string, ConflictMaterialState | undefined>
  promoteInFlight: boolean
  promotingVersionId: string
  resolvingVersionId: string
  onAdopt: (versionId: string) => void
  onConfirmCurrent: (
    versionId: string,
    memberResolutions: NativeNoteMemberResolutionRequest[],
  ) => void
  onCancel: () => void
  searchTargetPending?: boolean
}) {
  const [copiedVersionId, setCopiedVersionId] = useState('')
  const [copyError, setCopyError] = useState('')
  const [memberResolutions, setMemberResolutions] = useState<Record<string, Record<string, boolean>>>({})

  function selectMember(versionId: string, memberId: string, useCandidate: boolean) {
    setMemberResolutions((current) => ({
      ...current,
      [versionId]: { ...current[versionId], [memberId]: useCandidate },
    }))
  }

  async function copyCandidate(versionId: string) {
    const state = materials[versionId]
    if (!state?.material || state.loading || state.error) return
    try {
      const parsed = parseMaterialVersion(state.material)
      const text = parsed.blocks
        .filter((block) => block.kind === 'markdown')
        .map((block) => block.text)
        .join('\n\n')
      await copyText(text)
      setCopyError('')
      setCopiedVersionId(versionId)
      window.setTimeout(() => setCopiedVersionId((current) =>
        current === versionId ? '' : current), 2_000)
    } catch (failure) {
      setCopiedVersionId('')
      setCopyError(failure instanceof Error ? failure.message : '复制失败')
    }
  }

  return (
    <section
      id="note-conflict-panel"
      tabIndex={-1}
      data-note-conflict-panel={searchTargetPending ? 'pending' : 'conflict'}
      className="rounded-card border border-warn-border bg-warn-soft/50 p-3 outline-none focus-visible:ring-2 focus-visible:ring-primary"
      aria-labelledby="note-conflict-heading"
    >
      {searchTargetPending && (
        <InlineAlert className="mb-3" tone="warn" title="命中来自待确认版本">
          全文搜索命中的是尚未成为当前正文的另一份已保存内容。请先核对并明确选择；确认后返回搜索会重新查询并按最终内容重判。
        </InlineAlert>
      )}
      <div className="flex items-start gap-2">
        <AlertTriangle className="mt-0.5 size-4 shrink-0 text-warn" aria-hidden />
        <div>
          <h3 id="note-conflict-heading" className="text-sm font-semibold text-text-1">发现内容冲突</h3>
          <p className="mt-1 text-xs leading-5 text-text-2">
            服务器已保存另一端的修改。照片或手写成员可逐项选择服务器版或此设备版，其他冲突保留服务器内容。
          </p>
        </div>
      </div>
      <div className="mt-3 grid gap-3 lg:grid-cols-2">
        <ConflictSide
          label="服务器当前内容"
          createdAt={current?.upload.createdAt ?? null}
          summary={currentSummary}
          tone="ok"
          action={<Button size="sm" variant="secondary" disabled={promoteInFlight} onClick={onCancel}>保留当前内容</Button>}
        />
        <div className="space-y-2">
          {candidates.map((candidate) => {
            const state = materials[candidate.upload.versionId]
            const summary = safeVersionSummary(state?.material)
            const materialReady = Boolean(summary) && !state?.loading && !state?.error
            const hasUnresolvedMemberConflicts = candidate.upload.hasConflict &&
              (Boolean(candidate.upload.conflicts?.length) || candidate.upload.mergedVersionId != null)
            const mediaConflicts = (candidate.upload.conflicts ?? [])
              .filter((conflict) => isMediaConflict(conflict.kind))
            const choices = memberResolutions[candidate.upload.versionId] ?? {}
            const resolutions = mediaConflicts.map((conflict) => ({
              memberId: conflict.memberId,
              useCandidate: choices[conflict.memberId] ?? false,
            }))
            return <ConflictSide
              key={candidate.upload.versionId}
              label="另一份已保存内容"
              createdAt={candidate.upload.createdAt}
              summary={summary}
              loading={state?.loading ?? false}
              error={state?.error}
              tone="warn"
              detail={candidate.upload.conflicts?.length && materialReady && current && state?.material
                ? <ConflictMemberDetails current={current} candidate={state.material}
                    conflicts={candidate.upload.conflicts}
                    resolutions={choices}
                    disabled={promoteInFlight}
                    onSelect={(memberId, useCandidate) =>
                      selectMember(candidate.upload.versionId, memberId, useCandidate)} />
                : null}
              action={<div className="text-right">
                <div className="flex flex-wrap justify-end gap-2">
                  <Button
                    size="sm"
                    variant="secondary"
                    loading={resolvingVersionId === candidate.upload.versionId}
                    disabled={promoteInFlight}
                    onClick={() => onConfirmCurrent(candidate.upload.versionId, resolutions)}
                  >
                    {mediaConflicts.length ? '确认并应用选择' : '确认云端'}
                  </Button>
                  <Button
                    size="sm"
                    variant="primary"
                    loading={promotingVersionId === candidate.upload.versionId}
                    disabled={!materialReady || promoteInFlight || hasUnresolvedMemberConflicts}
                    onClick={() => onAdopt(candidate.upload.versionId)}
                  >
                    采用这份内容
                  </Button>
                  <Button
                    size="sm"
                    variant="ghost"
                    disabled={!materialReady || promoteInFlight}
                    onClick={() => void copyCandidate(candidate.upload.versionId)}
                  >
                    <Copy className="size-3.5" aria-hidden />
                    {copiedVersionId === candidate.upload.versionId ? '已复制' : '复制全文'}
                  </Button>
                </div>
                {copyError && <p className="mt-1 text-[11px] text-crit">{copyError}</p>}
                {!materialReady && (
                  <p className="mt-1 text-[11px] text-text-3">
                    {state?.loading
                      ? '另一份内容读取中，暂不能采用。'
                      : '内容暂未读取，暂不能采用；请重新读取后重试。'}
                  </p>
                )}
                {hasUnresolvedMemberConflicts && (
                  <p className="mt-1 text-[11px] text-text-3">这份候选仍有未解决的成员冲突，请先确认云端内容。</p>
                )}
              </div>}
            />
          })}
        </div>
      </div>
      <div className="mt-3 flex flex-wrap items-center justify-end gap-2">
        <p className="mr-auto text-[11px] text-text-3">取消不会提交任何更改；另一份内容仍保留在服务器。</p>
        <Button size="sm" variant="ghost" disabled={promoteInFlight} onClick={onCancel}>稍后处理</Button>
      </div>
    </section>
  )
}

function ConflictSide({
  label,
  createdAt,
  summary,
  loading = false,
  error,
  tone,
  detail,
  action,
}: {
  label: string
  createdAt: string | null
  summary: SafeVersionSummary | null
  loading?: boolean
  error?: unknown
  tone: 'ok' | 'warn'
  detail?: ReactNode
  action: ReactNode
}) {
  return (
    <article className="flex min-w-0 flex-col rounded-ctl border border-border bg-bg p-3">
      <div className="flex items-center gap-2">
        <StatusBadge tone={tone} dot={false}>{label}</StatusBadge>
        {createdAt && <time className="tnum ml-auto text-[11px] text-text-4" dateTime={createdAt}>{formatTime(createdAt)}</time>}
      </div>
      <h4 className="mt-2 truncate text-sm font-medium text-text-1">{summary?.title ?? '内容摘要暂不可用'}</h4>
      {loading ? <Skeleton className="mt-1 h-14" />
        : error ? <InlineAlert className="mt-1" tone="crit">{errorText(error)}</InlineAlert>
          : <p className="mt-1 line-clamp-3 min-h-10 whitespace-pre-wrap break-words text-xs leading-5 text-text-2">
            {summary?.excerpt || '此内容只包含材料或暂时无法读取文字摘要。'}
          </p>}
      {detail}
      <dl className="mt-2 grid gap-x-3 gap-y-0.5 text-[11px] leading-5 text-text-3 sm:grid-cols-[4.5rem_minmax(0,1fr)]">
        {summary && <>
          <dt>正文块</dt>
          <dd>{summary.markdownBlocks} 个 · 照片 {summary.photoBlocks} 张 · 手写 {summary.inkBlocks} 张</dd>
          <dt>录音</dt>
          <dd>{summary.recordings} 段</dd>
        </>}
      </dl>
      <div className="mt-3 flex justify-end">{action}</div>
    </article>
  )
}

function ConflictMemberDetails({
  current,
  candidate,
  conflicts,
  resolutions,
  disabled,
  onSelect,
}: {
  current: NoteMaterialVersion
  candidate: NoteMaterialVersion
  conflicts: NonNullable<NoteMaterialUpload['conflicts']>
  resolutions: Record<string, boolean>
  disabled: boolean
  onSelect: (memberId: string, useCandidate: boolean) => void
}) {
  const currentParsed = parseConflictMaterial(current)
  const candidateParsed = parseConflictMaterial(candidate)
  if (!currentParsed || !candidateParsed) return null
  return <section className="mt-3 space-y-2 rounded-ctl border border-warn-border bg-warn-soft/40 p-2" aria-label="需要确认的内容差异">
    <h5 className="text-[11px] font-semibold text-text-1">需要确认的部分</h5>
    {conflicts.map((conflict) => <div key={`${conflict.kind}/${conflict.memberId}`} className="rounded-ctl border border-border bg-bg p-2">
      <p className="text-[11px] font-medium text-text-1">{conflictMemberLabel(
        currentParsed.blocks.some((block) => block.id === conflict.memberId) ? currentParsed : candidateParsed,
        conflict.memberId, conflict.kind,
      )}</p>
      <p className="mt-0.5 text-[11px] text-text-3">{conflict.reason}</p>
      <div className="mt-1 grid gap-2 sm:grid-cols-2">
        <div className="min-w-0">
          <p className="text-[10px] text-text-4">服务器当前内容</p>
          <p className="mt-0.5 max-h-24 overflow-auto whitespace-pre-wrap break-words text-[11px] leading-5 text-text-2">
            {conflictValue(currentParsed, conflict.memberId, conflict.kind)}
          </p>
        </div>
        <div className="min-w-0">
          <p className="text-[10px] text-text-4">此设备的离线修改</p>
          <p className="mt-0.5 max-h-24 overflow-auto whitespace-pre-wrap break-words text-[11px] leading-5 text-text-2">
            {conflictValue(candidateParsed, conflict.memberId, conflict.kind)}
          </p>
        </div>
      </div>
      {isMediaConflict(conflict.kind) && <div className="mt-2 flex flex-wrap items-center justify-end gap-2">
        <span className="mr-auto text-[10px] text-text-4">应用到当前笔记</span>
        <Button
          size="sm"
          variant={resolutions[conflict.memberId] !== true ? 'secondary' : 'ghost'}
          aria-pressed={resolutions[conflict.memberId] !== true}
          disabled={disabled}
          onClick={() => onSelect(conflict.memberId, false)}
        >
          使用服务器版
        </Button>
        <Button
          size="sm"
          variant={resolutions[conflict.memberId] === true ? 'secondary' : 'ghost'}
          aria-pressed={resolutions[conflict.memberId] === true}
          disabled={disabled}
          onClick={() => onSelect(conflict.memberId, true)}
        >
          使用此设备版
        </Button>
      </div>}
    </div>)}
  </section>
}

function isMediaConflict(kind: string) {
  const normalizedKind = kind.trim().toLowerCase()
  return normalizedKind === 'photo' || normalizedKind === 'ink'
}

function parseConflictMaterial(material: NoteMaterialVersion) {
  try {
    return parseMaterialVersion(material)
  } catch {
    return null
  }
}

function conflictValue(
  parsed: NonNullable<ReturnType<typeof parseConflictMaterial>>,
  memberId: string,
  kind: string,
): string {
  const property = conflictProperty(parsed, memberId, kind)
  if (property) return formatConflictProperty(property)
  if (memberId === '$note') {
    const body = parsed.blocks.filter((block) => block.kind === 'markdown')
      .map((block) => block.text).join('\n\n')
    return `标题：${parsed.title}\n\n${body || '（无文字正文）'}`
  }
  if (memberId === 'title') return parsed.title || '空标题'
  if (memberId === 'summary') return parsed.summary || '已清除'
  if (memberId === 'overview') return parsed.overview || '已清除'
  if (memberId === 'tags') return parsed.tags.join('、') || '已清除'
  if (memberId === '$order') return parsed.blocks.map((block) => block.id).join(' → ')
  if (memberId.startsWith('recording:')) {
    const recordingId = memberId.slice('recording:'.length)
    const recording = parsed.recordingEntries.find((entry): entry is Record<string, unknown> =>
      isObjectRecord(entry) && entry.id === recordingId)
    if (!recording) return `此版本未包含录音材料 ${recordingId}`
    const chunks = Array.isArray(recording.chunks)
      ? recording.chunks.filter(isObjectRecord).map((chunk) =>
        `第 ${String(chunk.segment ?? '?')} 段 · 录音块 ${String(chunk.index ?? '?')}` +
        (chunk.samples === undefined ? '' : ` · ${String(chunk.samples)} 样本`))
      : []
    return `录音状态：${String(recording.phase ?? '未知')}\n${chunks.length ? chunks.join('\n') : '尚无封口录音块'}`
  }
  const block = parsed.blocks.find((item) => item.id === memberId)
  if (!block) return '此版本已删除该内容块'
  if (block.kind === 'markdown') return block.text || '空白正文段落'
  if (block.kind === 'photo') return `照片材料 ${block.path}`
  if (block.kind === 'ink') return `手写材料 ${block.path}`
  return `录音块 ${block.recordingId}`
}

function conflictMemberLabel(
  parsed: NonNullable<ReturnType<typeof parseConflictMaterial>>,
  memberId: string,
  kind: string,
): string {
  const property = conflictProperty(parsed, memberId, kind)
  if (property?.scope === 'root') return `根属性：${property.name}`
  if (property?.scope === 'note') return `笔记扩展属性：${property.name}`
  if (memberId.startsWith('$root:')) return `根属性：${memberId.slice('$root:'.length)}`
  if (kind.trim().toLowerCase() === 'noteproperty') return `笔记扩展属性：${memberId}`
  if (memberId === '$note') return '新篇整体内容'
  if (memberId === '$order') return '正文块顺序'
  const fieldLabels: Record<string, string> = {
    title: '笔记标题',
    summary: '总结内容',
    overview: '概览内容',
    tags: '标签',
  }
  if (fieldLabels[memberId]) return fieldLabels[memberId]!
  if (memberId.startsWith('recording:'))
    return `录音 ${memberId.slice('recording:'.length)}`
  const block = parsed.blocks.find((item) => item.id === memberId)
  if (!block) return '正文或材料成员'
  if (block.kind === 'markdown') return `正文段落 ${block.text.trim().slice(0, 24) || '（空白）'}`
  if (block.kind === 'photo') return '照片材料'
  if (block.kind === 'ink') return '手写材料'
  return '录音块'
}

type ConflictProperty = { scope: 'root' | 'note'; name: string; exists: boolean; value: unknown }

function conflictProperty(
  parsed: NonNullable<ReturnType<typeof parseConflictMaterial>>,
  memberId: string,
  kind: string,
): ConflictProperty | null {
  const normalizedKind = kind.trim().toLowerCase()
  const scope = memberId.startsWith('$root:')
    ? 'root'
    : normalizedKind === 'noteproperty'
      ? 'note'
      : null
  if (!scope) return null
  const name = scope === 'root' ? memberId.slice('$root:'.length) : memberId
  try {
    const input = JSON.parse(parsed.sourceInputJson) as unknown
    if (!isObjectRecord(input)) return null
    const source = scope === 'root' ? input : input.note
    if (!isObjectRecord(source)) return null
    return { scope, name, exists: Object.prototype.hasOwnProperty.call(source, name), value: source[name] }
  } catch {
    return null
  }
}

function formatConflictProperty(property: ConflictProperty): string {
  if (!property.exists) return '此版本未设置'
  if (property.value === null) return '空值'
  if (typeof property.value === 'string') return property.value || '空字符串'
  const formatted = JSON.stringify(property.value, null, 2)
  return formatted === undefined ? '无法显示' : formatted
}

function isObjectRecord(value: unknown): value is Record<string, unknown> {
  return Boolean(value) && typeof value === 'object' && !Array.isArray(value)
}

function errorText(error: unknown) {
  return error instanceof Error ? error.message : '请求失败，请刷新核对'
}
