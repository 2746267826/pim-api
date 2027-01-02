import { useEffect, useMemo, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useBlocker, useParams, useSearchParams } from 'react-router'
import * as DropdownMenu from '@radix-ui/react-dropdown-menu'
import { ArrowDown, ArrowUp, MoreHorizontal, Play, Plus, Redo2, RefreshCw, ShieldCheck, Square, Trash2, Undo2 } from 'lucide-react'
import { Button, Card, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, EmptyState, Input, Label, PageHeader, Select, Skeleton, StatusBadge, Textarea } from '@/components/ui'
import { useAuth } from '@/features/auth/auth-context'
import { formatTime } from '@/lib/datetime'
import { notificationApi } from '@/features/notifications/api'
import { aiApi, type NoteAsrTask } from '../api'
import { createAiRequestId } from '../request-id'
import { NoteAsrStartPanel } from '../note-asr-start-panel'
import { NoteAsrOwnerTasks } from '../note-asr-owner-tasks'
import { NoteProcessingPanel } from '../note-processing/note-processing-panel'
import { NoteExportDialog } from '@/features/native-notes/note-export-dialog'
import {
  noteDerivedApi,
  type NoteDerivedArtifact,
  type NoteDerivedEditHistory,
  type NoteDerivedDestination,
  type NoteDerivedEditHistoryOperation,
  type NoteDerivedLimits,
  type NoteDerivedSource,
  type NoteDerivedSteps,
  type NoteDerivedTask,
  type NoteDerivedVersion,
  type NoteOrganizationMode,
  type RetryNoteDerived,
  type SaveNoteDerivedManual,
  type StartNoteDerived,
} from './api'
import {
  canAdoptSelectedVersion,
  canonicalServerBinding,
  clearOverviewHistoryIntent,
  clearStoredIntent,
  createStoredDraft,
  editStoredDraft,
  loadStoredDraft,
  loadOverviewHistoryIntent,
  persistStoredDraft,
  reserveAndPersistIntent,
  reserveOverviewHistoryIntent,
  type NoteDerivedArtifactKind,
  type NoteDerivedDraftScope,
  type PendingOverviewHistoryIntent,
  type StoredNoteDerivedDraft,
} from './draft-storage'
import { presentNoteDerivedIssue } from './issue-presentation'
import { pendingArtifactVersion } from './pending-artifact-version'
import {
  beginManualSave,
  isVersionHead,
  resolveManualSave,
  type ManualSaveSnapshot,
} from './draft-protection'
import { NoteTaskSuggestionsPanel } from './note-task-suggestions'
import {
  noteSearchExcerpt,
  noteSearchFieldLabel,
  parseNoteSearchTarget,
  type NoteSearchTarget,
} from '@/features/search/note-result-target'

const phaseNames: Record<string, string> = {
  Queued: '等待处理',
  Running: '处理中',
  Succeeded: '已完成',
  NeedsAttention: '有步骤需处理',
  Stopped: '已停止',
  Blocked: '输入有缺口',
  Failed: '失败',
}
const stepNames: Record<string, string> = {
  ImageEvidence: '图片证据',
  AudioBatchEvidence: '录音批次整理',
  RecordSynthesis: '总结生成',
  AnalysisSynthesis: '概览生成',
}
const kindNames: Record<NoteDerivedArtifactKind, string> = {
  CompleteRecord: '总结',
  IndependentAnalysis: '概览',
}
const organizationNames: Record<NoteOrganizationMode, string> = {
  Auto: '自动',
  Class: '课堂',
  Meeting: '会议',
  General: '通用',
}
const authorNames = { Model: '模型生成', User: '人工修订' } as const
const failureText = (error: unknown, showVersionDetails: boolean, fallback: string) =>
  showVersionDetails && error instanceof Error && error.message.trim() ? error.message : fallback
const phaseLabel = (value: string, showVersionDetails: boolean) =>
  phaseNames[value] ?? (showVersionDetails ? value : '处理状态待核对')
const stepLabel = (value: string, showVersionDetails: boolean, key?: string) =>
  key?.startsWith('audio-batch:') ? '录音批次整理' :
    key?.startsWith('text-batch:') ? '正文分批证据' :
    stepNames[value] ?? (showVersionDetails ? value : '处理步骤')
const time = (value: string) => formatTime(value)

function tone(value: string) {
  if (value === 'Succeeded') return 'ok' as const
  if (value === 'Queued' || value === 'Running') return 'info' as const
  if (value === 'Blocked' || value === 'Failed') return 'crit' as const
  return 'warn' as const
}

function State({ value, showVersionDetails }: { value: string; showVersionDetails: boolean }) {
  return <StatusBadge dot={false} tone={tone(value)}>{phaseLabel(value, showVersionDetails)}</StatusBadge>
}

function SectionTitle({ number, title, description }: { number?: string; title: string; description: string }) {
  return <div className="flex items-start gap-3">
    {number && <span className="grid size-7 shrink-0 place-items-center rounded-full bg-primary/10 text-xs font-semibold text-primary">{number}</span>}
    <div className="min-w-0"><h2 className="text-sm font-semibold text-text-1">{title}</h2><p className="mt-1 text-xs leading-5 text-text-3">{description}</p></div>
  </div>
}

function bindingScope(ownerId: string, serverBinding: string, artifactId: string, sourceVersionId: string, kind: NoteDerivedArtifactKind, artifactVersionId?: string, noteId?: string): NoteDerivedDraftScope {
  return { ownerId, serverBinding, artifactId, sourceVersionId, kind, ...(artifactVersionId ? { artifactVersionId } : {}), ...(noteId ? { noteId } : {}) }
}

function loadLocalRecord(scope: NoteDerivedDraftScope): { record: StoredNoteDerivedDraft; error: string | null } {
  const loaded = loadStoredDraft(scope)
  if (!loaded.ok) return { record: createStoredDraft(scope), error: loaded.error.message }
  return { record: loaded.value ?? createStoredDraft(scope), error: null }
}

export function NoteDerivedPage() {
  const { user } = useAuth()
  const [serverBinding, setServerBinding] = useState(canonicalServerBinding)
  useEffect(() => {
    const update = () => setServerBinding(canonicalServerBinding())
    window.addEventListener('pim:api-base-changed', update)
    return () => window.removeEventListener('pim:api-base-changed', update)
  }, [])
  const ownerId = user?.id ?? ''
  return <Workspace key={`${ownerId}/${user?.role ?? ''}/${serverBinding}`} ownerId={ownerId} serverBinding={serverBinding} role={user?.role} />
}

function Workspace({ ownerId, serverBinding, role }: { ownerId: string; serverBinding: string; role?: string }) {
  const canViewVersions = role === 'admin'
  const qc = useQueryClient()
  const { noteId: routeNoteId } = useParams<{ noteId?: string }>()
  const [searchParams, setSearchParams] = useSearchParams()
  const searchTarget = useMemo(() => parseNoteSearchTarget(searchParams), [searchParams])
  const derivedSearchKind = searchTarget?.field === 'record' || searchTarget?.field === 'summary'
    ? 'CompleteRecord'
    : searchTarget?.field === 'analysis' || searchTarget?.field === 'overview'
      ? 'IndependentAnalysis'
      : null
  const overviewRoute = Boolean(routeNoteId)
  const overviewView = searchParams.get('view') === 'summary' ? 'summary' : 'overview'
  const overviewMode = overviewRoute || searchParams.has('view')
  const asrSection = useRef<HTMLElement>(null)
  const organizeSection = useRef<HTMLElement>(null)
  const [sourcePage, setSourcePage] = useState(0)
  const [sourceVersionId, setSourceVersionId] = useState(() =>
    canViewVersions ? searchParams.get('version') ?? searchParams.get('versionId') ?? '' : '')
  const requestedArtifactVersionId = searchParams.get('artifactVersionId') ?? ''
  const [unresolvedNoteLink, setUnresolvedNoteLink] = useState(false)
  const [ignoredHistoricalVersion] = useState(() =>
    !canViewVersions && (searchParams.has('version') || searchParams.has('versionId')))
  const [asrTaskId, setAsrTaskId] = useState('')
  const [asrSelectionRevision, setAsrSelectionRevision] = useState(0)
  const [taskId, setTaskId] = useState('')
  const [message, setMessage] = useState('')
  const sources = useQuery({ queryKey: ['note-derived', ownerId, serverBinding, 'sources', sourcePage], queryFn: ({ signal }) => noteDerivedApi.sources(sourcePage, signal) })
  const destinations = useQuery({ queryKey: ['note-derived', ownerId, serverBinding, 'destinations', 'NoteOrganization'], queryFn: ({ signal }) => noteDerivedApi.destinations('NoteOrganization', signal) })
  const limits = useQuery({ queryKey: ['note-derived', ownerId, serverBinding, 'limits'], queryFn: ({ signal }) => noteDerivedApi.limits(signal) })
  const requestedNoteId = routeNoteId ?? searchParams.get('noteId') ?? ''
  const requestedNotificationId = searchParams.get('notificationId') ?? ''
  const requestedRunId = searchParams.get('runId') ?? ''
  const requestedAction = searchParams.get('action')
  const visibleSources = useMemo(() => {
    const items = sources.data?.items ?? []
    return canViewVersions ? items : items.filter((item) => item.isCurrent)
  }, [canViewVersions, sources.data])
  const source = visibleSources.find((item) => item.versionId === sourceVersionId)
  useEffect(() => {
    if (canViewVersions || (!searchParams.has('version') && !searchParams.has('versionId'))) return
    setSearchParams((current) => {
      const next = new URLSearchParams(current)
      next.delete('version')
      next.delete('versionId')
      return next
    }, { replace: true })
  }, [canViewVersions, searchParams, setSearchParams])
  useEffect(() => {
    if (!sourceVersionId && requestedNoteId && sources.data) {
      const matchingNoteVersions = visibleSources.filter((item) => item.noteId === requestedNoteId)
      const preferredVersion = canViewVersions
        ? matchingNoteVersions.find((item) => item.isCurrent) ?? matchingNoteVersions[0]
        : matchingNoteVersions.find((item) => item.isCurrent)
      if (preferredVersion) {
        setSourceVersionId(preferredVersion.versionId)
        setSearchParams((current) => {
          const next = new URLSearchParams(current)
          if (canViewVersions) next.set('version', preferredVersion.versionId)
          else {
            next.delete('version')
            next.delete('versionId')
          }
          return next
        }, { replace: true })
        return
      }
    }
    const searchingForLinkedSource = Boolean(sourceVersionId || requestedNoteId)
    const sourceFound = source || (requestedNoteId && visibleSources.some((item) => item.noteId === requestedNoteId))
    if (searchingForLinkedSource && sources.data && !sourceFound) {
      if (sourcePage + sources.data.items.length < sources.data.total) setSourcePage((page) => page + 20)
      else if (requestedNoteId) setUnresolvedNoteLink(true)
    } else if (sourceFound) {
      setUnresolvedNoteLink(false)
    }
  }, [canViewVersions, requestedNoteId, source, sourcePage, sourceVersionId, sources.data, setSearchParams, visibleSources])
  useEffect(() => {
    if (!source || (requestedAction !== 'transcribe' && requestedAction !== 'organize')) return
    const target = requestedAction === 'transcribe' && source.recordings > 0 ? asrSection.current : organizeSection.current
    if (!target) return
    target.scrollIntoView({ block: 'start' })
    target.focus({ preventScroll: true })
    setSearchParams((current) => {
      const next = new URLSearchParams(current)
      next.delete('action')
      return next
    }, { replace: true })
  }, [requestedAction, setSearchParams, source])
  const tasks = useQuery({
    queryKey: ['note-derived', ownerId, serverBinding, 'tasks', source?.noteId ?? 'all'],
    queryFn: ({ signal }) => noteDerivedApi.tasks(source?.noteId ?? null, signal),
    refetchInterval: (query) => query.state.data?.some((item) => item.phase === 'Running' || item.phase === 'Queued') ? 5000 : false,
  })
  const asrTasks = useQuery({
    queryKey: ['ai', ownerId, serverBinding, 'note-asr-owner', 'tasks'],
    queryFn: ({ signal }) => aiApi.noteAsrTasks(signal),
    enabled: Boolean(source && source.recordings > 0),
    refetchInterval: 5000,
  })
  const sourceAsrTasks = (asrTasks.data ?? []).filter((item) => item.versionId === source?.versionId)
  const reusableAsrTasks = (asrTasks.data ?? []).filter((item) => item.versionId === source?.versionId && item.phase === 'Succeeded' && item.totalSegments > 0 && item.completedSegments === item.totalSegments && item.failedSegments === 0)
  const selectedAsrTaskId = asrTaskId || reusableAsrTasks[0]?.taskId || sourceAsrTasks[0]?.taskId || ''
  const selectedTask = tasks.data?.find((item) => item.taskId === taskId)
  const noteId = source?.noteId ?? selectedTask?.noteId ?? ''
  const artifacts = useQuery({
    queryKey: ['note-derived', ownerId, serverBinding, 'artifacts', noteId],
    queryFn: ({ signal }) => noteDerivedApi.artifacts(noteId, signal),
    enabled: Boolean(noteId),
    refetchInterval: (query) => query.state.data?.some((item) => item.versions.some((version) => !version.isHead)) ? 5000 : false,
  })
  const refreshedSuccessfulTaskIds = useRef(new Set<string>())
  useEffect(() => {
    if (!noteId) return
    const completedTasks = (tasks.data ?? []).filter((item) =>
      item.noteId === noteId && item.phase === 'Succeeded' && !refreshedSuccessfulTaskIds.current.has(item.taskId))
    if (!completedTasks.length) return
    for (const item of completedTasks) refreshedSuccessfulTaskIds.current.add(item.taskId)
    void qc.invalidateQueries({ queryKey: ['note-derived', ownerId, serverBinding, 'artifacts', noteId] })
  }, [noteId, ownerId, qc, serverBinding, tasks.data])
  const linkedArtifactVersionAvailable = Boolean(requestedArtifactVersionId) &&
    Boolean(artifacts.data?.some((item) => item.versions.some((version) => version.versionId === requestedArtifactVersionId)))
  const missingArtifactVersionId = Boolean(requestedArtifactVersionId) && Boolean(noteId) &&
    artifacts.isSuccess && !linkedArtifactVersionAvailable
  const refresh = () => {
    void qc.invalidateQueries({ queryKey: ['note-derived', ownerId, serverBinding] })
    void qc.invalidateQueries({ queryKey: ['ai', ownerId, serverBinding, 'note-asr-owner', 'tasks'] })
  }
  const refreshArtifacts = () => {
    void qc.invalidateQueries({ queryKey: ['note-derived', ownerId, serverBinding, 'artifacts'] })
  }
  const returnParams = canViewVersions ? new URLSearchParams(searchParams) : new URLSearchParams()
  if (canViewVersions && sourceVersionId) returnParams.set('version', sourceVersionId)
  returnParams.delete('versionId')
  returnParams.delete('action')
  if (!canViewVersions) {
    const returnNoteId = source?.noteId ?? requestedNoteId
    if (returnNoteId) returnParams.set('note', returnNoteId)
  }
  const returnQuery = returnParams.toString()
  const reusableAsr = reusableAsrTasks.length > 0
  const activeAsr = (asrTasks.data ?? []).some((item) => item.versionId === source?.versionId && (item.phase === 'Queued' || item.phase === 'Running'))
  const failedAsr = (asrTasks.data ?? []).some((item) => item.versionId === source?.versionId && ['NeedsAttention', 'Stopped', 'Failed', 'Blocked', 'Cancelled'].includes(item.phase))
  const processingSubtitle = source
    ? source.recordings > 0
      ? reusableAsr ? '已有可复用的成功转写，可直接整理；也可以先检查其他转写任务。'
        : activeAsr ? '录音正在转写中；完成后可复用结果，也可以先查看任务进度。'
          : failedAsr ? '已有转写未完整成功；可查看原因并重试，或重新转写后再整理。'
            : '先完成录音转写，再生成总结和概览。'
      : canViewVersions ? '该版本没有录音，可直接生成总结和概览。' : '这份内容没有录音，可直接生成总结和概览。'
    : canViewVersions ? '选择固定版本后，按需转写录音或直接整理。' : '选择笔记内容后，按需转写录音或直接整理。'
  const artifactKinds = overviewMode
    ? [overviewView === 'summary' ? 'CompleteRecord' : 'IndependentAnalysis'] as const
    : ['CompleteRecord', 'IndependentAnalysis'] as const
  const contentPath = routeNoteId ? `/native-notes/${encodeURIComponent(routeNoteId)}/overview` : '/native-notes/processing'
  const viewPath = (view: 'summary' | 'overview') => {
    const query = new URLSearchParams()
    if (!routeNoteId) query.set('noteId', requestedNoteId)
    query.set('view', view)
    return `${contentPath}?${query.toString()}`
  }

  return <div className="space-y-5">
      <PageHeader title={overviewMode ? '笔记总结与概览' : '继续处理这篇笔记'} subtitle={overviewMode ? '查看已处理内容，并在概览页直接编辑结构化模块。' : processingSubtitle} actions={<>
      <Link className="inline-flex h-8 items-center justify-center rounded-ctl px-3 text-[13px] font-medium text-text-2 transition-colors hover:bg-surface hover:text-text-1 focus-visible:outline-2 focus-visible:outline-primary-ring" to={`/native-notes${returnQuery ? `?${returnQuery}` : ''}`}>返回所选笔记</Link>
      <Button variant="secondary" size="sm" onClick={refresh}><RefreshCw className="size-4" aria-hidden />刷新</Button>
    </>} />
    {requestedNoteId && <nav aria-label="笔记内容页签" className="flex flex-wrap gap-2 rounded-ctl border border-border bg-bg p-2">
      <Link className="rounded-ctl px-3 py-2 text-sm text-text-2 hover:bg-surface" to={`/native-notes?note=${encodeURIComponent(requestedNoteId)}`}>原始内容</Link>
      <Link className="rounded-ctl px-3 py-2 text-sm text-text-2 hover:bg-surface" to={`/native-notes/processing?noteId=${encodeURIComponent(requestedNoteId)}&action=transcribe`}>转写</Link>
      <Link className={`rounded-ctl px-3 py-2 text-sm ${overviewMode && overviewView === 'summary' ? 'bg-primary/10 font-medium text-primary' : 'text-text-2 hover:bg-surface'}`} to={viewPath('summary')}>总结</Link>
      <Link className={`rounded-ctl px-3 py-2 text-sm ${overviewMode && overviewView === 'overview' ? 'bg-primary/10 font-medium text-primary' : 'text-text-2 hover:bg-surface'}`} to={viewPath('overview')}>概览</Link>
    </nav>}
    <details className="rounded-ctl border border-info-border bg-info-soft px-4 py-3 text-sm text-text-2">
      <summary className="flex cursor-pointer items-center gap-2 font-medium"><ShieldCheck className="size-4 shrink-0 text-info" aria-hidden />隐私与处理说明</summary>
      <div className="mt-2 space-y-1 pl-6 text-xs leading-5 text-text-3">
        <p>打开页面不会自动调用模型；只有明确确认后才会创建任务。提交意图会保存在本机以便核对。</p>
        <p>{role === 'admin' ? '管理员可在设置 → AI 与 ASR 维护共享目标；本页只使用启用的安全目标，不显示凭据。' : '普通账号只能使用管理员启用的共享目标，不能查看或配置模型凭据。'}</p>
      </div>
    </details>

    <div className="space-y-5">
        <Card className="space-y-4 p-5">
          <SectionTitle title={canViewVersions ? '选择笔记材料' : '选择笔记内容'} description={canViewVersions ? '从所选笔记的固定版本继续；零录音版本可直接整理，录音版本先完成转写。' : '选择一篇笔记继续；没有录音的内容可直接整理，有录音的内容先完成转写。'} />
          {sources.isPending ? <Skeleton className="h-16" /> : sources.isError ? <EmptyState title={canViewVersions ? '材料版本加载失败' : '笔记内容加载失败'} action={<Button onClick={() => void sources.refetch()}>重试</Button>} />
            : !visibleSources.length ? <EmptyState title={canViewVersions ? '没有已上传材料' : '没有可处理的当前内容'} description={canViewVersions ? '请先在客户端提交完整笔记材料版本。' : '请先保存或打开一篇笔记，再继续处理。'} />
              : <>
                <div><Label htmlFor="note-derived-source">{canViewVersions ? '材料版本' : '选择笔记内容'}</Label>
                  <Select id="note-derived-source" ariaLabel={canViewVersions ? '材料版本' : '选择笔记内容'} value={sourceVersionId} className="mt-1 w-full"
                    options={visibleSources.map((item) => ({
                      value: item.versionId,
                      label: canViewVersions
                        ? `${item.title || '未命名笔记'} · ${time(item.createdAt)}${item.isCurrent ? ' · 当前版' : ' · 历史版'}${item.hasConflict ? ' · 冲突保全' : ''}`
                        : `${item.title || '未命名笔记'} · ${time(item.createdAt)}`,
                    }))}
                    onValueChange={(value) => {
                      setSourceVersionId(value)
                      setSearchParams((current) => {
                        const next = new URLSearchParams(current)
                        next.delete('artifactVersionId')
                        if (canViewVersions) {
                          next.set('version', value)
                        } else {
                          const selected = sources.data?.items.find((item) => item.versionId === value)
                          if (selected) next.set('noteId', selected.noteId)
                          next.delete('version')
                          next.delete('versionId')
                        }
                        return next
                      }, { replace: true })
                      setAsrTaskId('')
                      setTaskId('')
                      setMessage('')
                    }} /></div>
                {source && <p className="text-xs leading-5 text-text-3">{source.recordings === 0 ? (canViewVersions ? '零录音版本' : '没有录音') : `${source.recordings} 次录音`} · 有效录音 {Math.floor(source.totalSamples / source.sampleRate / 60)}:{String(Math.floor(source.totalSamples / source.sampleRate) % 60).padStart(2, '0')} · 全部原录音保留</p>}
                {sources.data.total > 20 && <div className="flex gap-2"><Button size="sm" disabled={sourcePage === 0} onClick={() => setSourcePage((page) => page - 20)}>上一页材料</Button><Button size="sm" disabled={sourcePage + 20 >= sources.data.total} onClick={() => setSourcePage((page) => page + 20)}>下一页材料</Button></div>}
              </>}
        </Card>

        {source && <NoteProcessingPanel key={`processing-${source.versionId}`} ownerId={ownerId}
          serverBinding={serverBinding} noteId={source.noteId} versionId={source.versionId}
          useCurrentMaterial={!canViewVersions && source.isCurrent}
          showVersionDetails={canViewVersions}
          onChanged={() => refresh()} />}

        {source && <OrganizationPreferencesControl ownerId={ownerId}
          serverBinding={serverBinding} noteId={source.noteId} />}

        {source && source.recordings > 0 && <section ref={asrSection} tabIndex={-1} aria-label="录音转写" className="space-y-3 rounded-ctl border border-primary/20 bg-primary/5 p-4 outline-none sm:p-5">
          <div><h2 className="text-base font-semibold text-text-1">{reusableAsr ? '已有成功转写' : '1 · 先完成录音转写'}</h2><p className="mt-1 text-sm text-text-3">{reusableAsr ? '已选用完整成功结果，可直接继续整理；如需其他结果可在任务列表中切换。' : activeAsr ? '当前转写完成后即可复用；暂不需要重复启动。' : failedAsr ? '查看失败任务，重试或重新转写；只有完整成功的结果可用于整理。' : '完成转写后，可选择成功结果用于笔记整理。'}</p></div>
          <NoteAsrOwnerTasks userId={ownerId} serverBinding={serverBinding} versionId={source.versionId}
            showVersionDetails={canViewVersions}
            selectedTaskId={selectedAsrTaskId} onSelect={(taskId) => {
              setAsrTaskId(taskId)
              setAsrSelectionRevision((revision) => revision + 1)
            }} />
          {asrTasks.isSuccess && !activeAsr && (reusableAsr ? <details className="rounded-card border border-border bg-bg px-4 py-3 shadow-card">
            <summary className="cursor-pointer text-sm font-medium text-text-2">重新转写（可选）</summary>
            <div className="mt-3"><NoteAsrStartPanel key={`asr-${source.versionId}`} userId={ownerId} serverBinding={serverBinding} versionId={source.versionId}
              showVersionDetails={canViewVersions}
              onCreated={(task) => {
                setAsrTaskId(task.taskId)
                setMessage('转写任务已保存；可离开此页，稍后从所选笔记继续。')
                void qc.invalidateQueries({ queryKey: ['ai', ownerId, serverBinding, 'note-asr-owner', 'tasks'] })
              }} /></div>
          </details> : <NoteAsrStartPanel key={`asr-${source.versionId}`} userId={ownerId} serverBinding={serverBinding} versionId={source.versionId}
            showVersionDetails={canViewVersions}
            onCreated={(task) => {
              setAsrTaskId(task.taskId)
              setMessage('转写任务已保存；可离开此页，稍后从所选笔记继续。')
              void qc.invalidateQueries({ queryKey: ['ai', ownerId, serverBinding, 'note-asr-owner', 'tasks'] })
            }} />)}
        </section>}
        {source && <section ref={organizeSection} tabIndex={-1} aria-label="整理生成" className="space-y-3 rounded-ctl border border-border p-4 outline-none sm:p-5">
          <div><h2 className="text-base font-semibold text-text-1">{source.recordings > 0 ? '2 · 整理并生成' : '1 · 整理并生成'}</h2><p className="mt-1 text-sm text-text-3">{canViewVersions ? '生成总结与概览；原笔记和已选版本保持不变。' : '生成总结与概览；原笔记和当前内容保持不变。'}</p></div>
          {source.recordings > 0 && <p className="rounded-ctl bg-surface p-3 text-sm text-text-2">
            {canViewVersions
              ? '仅使用当前固定版本已成功的转写。若转写仍在处理中，可稍后返回；本页不会自动启动生成。若账号已开启自动笔记处理，材料完成事件可能已按持续授权创建任务，可在处理状态中核对。'
              : '仅使用当前内容已成功的转写。若转写仍在处理中，可稍后返回；本页不会自动启动生成。若账号已开启自动笔记处理，材料完成事件可能已按持续授权创建任务，可在处理状态中核对。'}
          </p>}
          <StartTaskCard key={source.versionId} ownerId={ownerId} serverBinding={serverBinding} role={role} source={source}
          destinations={destinations.data?.items ?? []} defaultModelId={destinations.data?.defaultModelId ?? null}
          destinationsError={destinations.isError
            ? failureText(destinations.error, canViewVersions, '暂时无法读取安全目标，请刷新核对。')
            : ''}
          asrTasks={asrTasks.data ?? []} selectedAsrTaskId={selectedAsrTaskId} asrSelectionRevision={asrSelectionRevision} asrLoading={asrTasks.isPending} limits={limits.data}
          onCreated={(task) => {
            setTaskId(task.taskId)
            setMessage(canViewVersions
              ? '派生任务已创建，后续生成不会自动覆盖当前选用版本。'
              : '生成任务已创建，后续结果不会自动覆盖当前内容。')
            refresh()
          }} />
        </section>}

        {selectedTask && <div role="status" aria-label="当前整理任务摘要" className="rounded-ctl border border-border bg-bg p-3 text-xs text-text-2">
          <span className="font-medium">整理进度：{phaseLabel(selectedTask.phase, canViewVersions)}</span>
          <span className="ml-2 text-text-3">ASR {selectedTask.coverage.completedTranscriptSegments}/{selectedTask.coverage.transcriptSegments} 片 · 图片 {selectedTask.coverage.completedPhotos + selectedTask.coverage.completedInkPreviews}/{selectedTask.coverage.photos + selectedTask.coverage.inkPreviews}</span>
        </div>}

        <details className="rounded-card border border-border bg-bg px-4 py-3 shadow-card">
          <summary className="cursor-pointer text-sm font-medium text-text-2">更多：历史任务与处理进度{tasks.data?.length ? ` · ${tasks.data.length} 项` : ''}</summary>
          <div className="mt-3 space-y-3 p-1">
          <div className="flex flex-wrap items-center justify-between gap-2"><div><h2 className="text-sm font-semibold text-text-1">处理进度</h2><p className="mt-1 text-xs text-text-3">任务保存在服务器，可离开后返回；旧任务与结果不会被新稿自动替换。</p></div><Button size="sm" variant="ghost" onClick={() => void tasks.refetch()}>刷新任务</Button></div>
          {tasks.isPending ? <Skeleton className="h-16" /> : tasks.isError ? <p role="alert" className="text-sm text-text-2">任务加载失败：{failureText(tasks.error, canViewVersions, '请刷新核对。')}</p>
            : !tasks.data?.length ? <p className="text-sm text-text-3">还没有派生任务。</p>
              : <div className="space-y-2">{tasks.data.map((item) => <button key={item.taskId} type="button" onClick={() => setTaskId(item.taskId)}
                className="flex w-full flex-wrap items-center justify-between gap-2 rounded-ctl border border-border p-3 text-left text-sm hover:bg-surface">
                <span className="min-w-0"><span className="block truncate">{time(item.createdAt)} · {item.coverage.complete ? '材料覆盖完整' : '有材料缺口'}</span><span className="mt-1 block text-xs text-text-3">ASR {item.coverage.completedTranscriptSegments}/{item.coverage.transcriptSegments} 片 · 图片 {item.coverage.completedPhotos + item.coverage.completedInkPreviews}/{item.coverage.photos + item.coverage.inkPreviews}</span></span>
                <State value={item.phase} showVersionDetails={canViewVersions} /></button>)}</div>}
          </div>
        </details>

        {taskId && <details className="min-w-0">
          <summary className="cursor-pointer rounded-card border border-border bg-bg px-4 py-3 text-sm font-medium text-text-2 shadow-card">更多：任务详情、停止与恢复 · {selectedTask ? phaseLabel(selectedTask.phase, canViewVersions) : '查看任务'}</summary>
          <div className="mt-3"><TaskDetailCard key={taskId} taskId={taskId} ownerId={ownerId} serverBinding={serverBinding}
            showVersionDetails={canViewVersions} onChanged={refresh} /></div>
        </details>}
    </div>

    {message && <p role="status" className="rounded-ctl bg-surface p-3 text-sm text-text-2">{message}</p>}
    {ignoredHistoricalVersion && <p role="status" className="rounded-ctl bg-info-soft p-3 text-sm text-text-2">
      关联的材料版本已不是当前内容，已改为打开当前内容；本机草稿仍按原版本保存，未被覆盖。
    </p>}
    {unresolvedNoteLink && !source && <p role="status" className="rounded-ctl bg-warn-soft p-3 text-sm text-text-2">
      本机 AI 草稿关联的笔记已不在可处理的当前内容中；草稿仍保留在本机，请在下方选择一篇当前笔记核对。
    </p>}
    {missingArtifactVersionId && <p role="status" className="rounded-ctl bg-warn-soft p-3 text-sm text-text-2">
      本机 AI 草稿关联的结果版本已不在服务器返回的列表中；请核对当前可用版本，草稿仍保留在本机。
    </p>}
    {noteId && <div className="grid gap-5 lg:grid-cols-2">
      {artifactKinds.map((kind) => {
        const artifact = artifacts.data?.find((item) => item.kind === kind)
        if (!artifact) return <Card key={kind} className="p-5"><EmptyState title={kindNames[kind]} description={canViewVersions
          ? '任务生成完成后，候选版本会出现在这里；需要明确选择后才成为当前选用版本。'
          : '任务生成完成后，新结果会出现在这里；采用后才成为当前内容。'} /></Card>
        return <ArtifactCard key={`${artifact.artifactId}/${artifact.revision}`} artifact={artifact} ownerId={ownerId}
          serverBinding={serverBinding} showVersionDetails={canViewVersions} onChanged={refreshArtifacts}
          focusedVersionId={requestedArtifactVersionId}
          searchTarget={derivedSearchKind === kind ? searchTarget : null}
          notificationId={artifact.kind === 'CompleteRecord' ? requestedNotificationId : undefined}
          expectedRunId={artifact.kind === 'CompleteRecord' ? requestedRunId : undefined} />
      })}
    </div>}
  </div>
}

function OrganizationPreferencesControl({ ownerId, serverBinding, noteId }: {
  ownerId: string
  serverBinding: string
  noteId: string
}) {
  const queryClient = useQueryClient()
  const queryKey = ['note-derived', ownerId, serverBinding, 'organization-preferences', noteId]
  const preferences = useQuery({
    queryKey,
    queryFn: ({ signal }) => noteDerivedApi.organizationPreferences(noteId, signal),
  })
  const [open, setOpen] = useState(false)
  const [mode, setMode] = useState<NoteOrganizationMode>('Auto')
  const [instruction, setInstruction] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')

  useEffect(() => {
    if (!open || !preferences.data) return
    setMode(preferences.data.mode)
    setInstruction(preferences.data.instruction)
    setError('')
  }, [open, preferences.data])

  async function save() {
    if (!preferences.data) return
    setBusy(true)
    setError('')
    try {
      const saved = await noteDerivedApi.saveOrganizationPreferences(noteId, {
        expectedRevision: preferences.data.revision,
        mode,
        instruction,
      })
      queryClient.setQueryData(queryKey, saved)
      setOpen(false)
    } catch (saveError) {
      setError(saveError instanceof Error ? saveError.message : '保存失败，请刷新后重试')
      if (saveError instanceof Error && saveError.message) {
        await preferences.refetch().catch(() => undefined)
      }
    } finally {
      setBusy(false)
    }
  }

  return <section className="flex flex-wrap items-center justify-between gap-3 rounded-ctl border border-border bg-bg px-4 py-3" aria-label="本篇整理方式">
    <div>
      <h2 className="text-sm font-medium text-text-1">本篇整理方式</h2>
      {preferences.isPending ? <p className="mt-1 text-xs text-text-3">正在读取偏好…</p>
        : preferences.isError || !preferences.data ? <p className="mt-1 text-xs text-crit">整理偏好读取失败</p>
          : <p className="mt-1 text-xs text-text-3">{organizationNames[preferences.data.mode]}；保存只影响下一次整理</p>}
    </div>
    <div className="flex items-center gap-2">
      {preferences.isError && <Button size="sm" variant="ghost" onClick={() => void preferences.refetch()}>重试读取</Button>}
      <Button size="sm" variant="secondary" disabled={!preferences.data} onClick={() => setOpen(true)}>更改整理方式</Button>
    </div>
    <Dialog open={open} onOpenChange={(value) => { if (!busy) setOpen(value) }}>
      <DialogContent showClose={!busy}>
        <DialogHeader title="更改本篇整理方式" description="保存偏好不会启动模型。本次已开始的任务继续使用启动时固定的方式。" />
        <DialogBody className="space-y-4">
          <div className="space-y-1">
            <Label htmlFor="note-organization-mode">整理方式</Label>
            <Select id="note-organization-mode" ariaLabel="整理方式" value={mode}
              options={[
                { value: 'Auto', label: '自动判断' },
                { value: 'Class', label: '课堂' },
                { value: 'Meeting', label: '会议' },
                { value: 'General', label: '通用' },
              ]} onValueChange={(value) => setMode(value as NoteOrganizationMode)} />
          </div>
          <div className="space-y-1">
            <Label htmlFor="note-organization-instruction">补充要求（可选）</Label>
            <Textarea id="note-organization-instruction" value={instruction}
              maxLength={20000} rows={7} onChange={(event) => setInstruction(event.target.value)}
              placeholder="例如，突出公式推导，区分已定事项与待确认问题" />
          </div>
          {error && <p role="alert" className="text-sm text-crit">{error}</p>}
        </DialogBody>
        <DialogFooter>
          <Button variant="secondary" disabled={busy} onClick={() => setOpen(false)}>取消</Button>
          <Button variant="primary" loading={busy} disabled={busy || !preferences.data}
            onClick={() => void save()}>保存偏好</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </section>
}

function StartTaskCard({ ownerId, serverBinding, role, source, destinations, defaultModelId, destinationsError, asrTasks, selectedAsrTaskId, asrSelectionRevision, asrLoading, limits, onCreated }: {
  ownerId: string
  serverBinding: string
  role?: string
  source: NoteDerivedSource
  destinations: NoteDerivedDestination[]
  defaultModelId: string | null
  destinationsError: string
  asrTasks: NoteAsrTask[]
  selectedAsrTaskId: string
  asrSelectionRevision: number
  asrLoading: boolean
  limits: NoteDerivedLimits | undefined
  onCreated: (task: NoteDerivedTask) => void
}) {
  const canViewVersions = role === 'admin'
  const scope = bindingScope(ownerId, serverBinding, 'task-create', source.versionId, 'CompleteRecord', undefined, source.noteId)
  const initial = loadLocalRecord(scope)
  const [stored, setStored] = useState(initial.record)
  const [storageError, setStorageError] = useState(initial.error)
  const [destinationId, setDestinationId] = useState('')
  const [consentedTo, setConsentedTo] = useState('')
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const destination = destinations.find((item) => destinationKey(item) === destinationId)
  const completedAsr = asrTasks.find((task) => task.taskId === selectedAsrTaskId && task.versionId === source.versionId && task.phase === 'Succeeded' && task.totalSegments > 0 && task.completedSegments === task.totalSegments && task.failedSegments === 0)
  const needsAsr = source.recordings > 0
  const approval = [source.versionId, destinationId, needsAsr ? (completedAsr?.taskId ?? '') : 'zero-recording'].join('/')
  const approvalWithSelection = `${approval}/${asrSelectionRevision}`
  const ready = Boolean(destination) && (!needsAsr || Boolean(completedAsr)) && !stored.pending
  const pending = stored.pending
  useEffect(() => {
    if (destinationId || !defaultModelId) return
    const preferred = destinations.find((item) => item.modelId === defaultModelId)
    if (preferred) setDestinationId(destinationKey(preferred))
  }, [defaultModelId, destinationId, destinations])

  async function persistIntent(intentId: string, body: StartNoteDerived) {
    const reserved = reserveAndPersistIntent(stored, 'create', intentId, {}, JSON.stringify(body))
    if (!reserved.ok) {
      setStorageError(reserved.error.message)
      return null
    }
    setStored(reserved.value.record)
    setStorageError(null)
    return reserved.value
  }

  async function start() {
    if (!ready || !destination || (needsAsr && !completedAsr) || busy || consentedTo !== approvalWithSelection) return
    const body: StartNoteDerived = {
      taskId: createAiRequestId(),
      expectedUserId: ownerId,
      versionId: source.versionId,
      asrTaskId: needsAsr ? completedAsr?.taskId ?? null : null,
      consent: { modelId: destination.modelId, modelRevision: destination.modelRevision, endpoint: destination.endpoint, confirmed: true },
    }
    const reserved = await persistIntent(body.taskId, body)
    if (!reserved) return
    setBusy(true); setMessage('')
    try {
      const task = await noteDerivedApi.start(body)
      const cleared = clearStoredIntent(reserved.record, body.taskId)
      if (cleared.ok) setStored(cleared.value)
      onCreated(task)
    } catch (error) {
      setMessage(failureText(error, canViewVersions, '提交状态未确认，请刷新核对') + (canViewVersions
        ? '。提交意图已保存，请用同一标识核对或重新提交，不要新建另一个任务。'
        : '。提交状态已保存，可核对原提交或重试，不要新建另一个任务。'))
    } finally {
      setBusy(false)
    }
  }

  async function reconcile() {
    if (!pending?.requestJson || busy) return
    let body: StartNoteDerived
    try { body = JSON.parse(pending.requestJson) as StartNoteDerived } catch { setStorageError('原提交意图无法解析，请保留本机记录并联系维护者核对。'); return }
    setBusy(true); setMessage('')
    try {
      const task = await noteDerivedApi.start(body)
      const cleared = clearStoredIntent(stored, pending.intentId)
      if (cleared.ok) setStored(cleared.value)
      onCreated(task)
    } catch (error) {
      setMessage(failureText(error, canViewVersions, '核对未确认，请刷新核对') + '。仍保留原任务标识，没有重新分配。')
    } finally {
      setBusy(false)
    }
  }

  return <Card className="space-y-4 p-5">
    <SectionTitle title="整理设置" description="选择处理服务，确认材料范围和费用后开始整理。" />
    {destinationsError && <p role="alert" className="text-sm text-text-2">安全目标加载失败：{destinationsError}</p>}
    <div className="grid gap-3 md:grid-cols-2">
      <div><Label htmlFor="note-derived-model">本次生成目标</Label><Select id="note-derived-model" ariaLabel="本次生成目标" value={destinationId} className="mt-1 w-full"
        options={[{ value: '', label: destinations.length ? '请选择安全目标' : '暂无可用安全目标' }, ...destinations.map((item) => ({ value: destinationKey(item), label: item.displayName }))]}
        onValueChange={(value) => { setDestinationId(value); setConsentedTo('') }} disabled={busy || Boolean(stored.pending)} /></div>
    </div>
    {!destinations.length && <p role="status" className="rounded-ctl bg-surface p-3 text-xs leading-5 text-text-3">暂无可用的共享生成目标。{role === 'admin' ? '请先在“设置 → AI 与 ASR”启用安全目标。' : '普通账号不能查看或配置模型凭据，请联系管理员启用共享目标。'}</p>}
    {needsAsr && !asrLoading && !completedAsr && <p role="status" className="rounded-ctl bg-surface p-3 text-xs leading-5 text-text-3">
      请在转写任务列表中选择{canViewVersions ? '本版本' : '当前内容'}完整成功的结果；处理中或部分失败的结果不能用于整理。
    </p>}
    {!needsAsr && <p className="rounded-ctl bg-surface p-3 text-xs leading-5 text-text-3">
      {canViewVersions
        ? '该版本为零录音材料，不需要绑定 ASR 任务；正文、照片和手写图仍会由服务端完整核对。'
        : '这份内容没有录音，不需要创建转写任务；正文、照片和手写图仍会由服务端完整核对。'}
    </p>}
    <div role="group" aria-label="本次生成目标、材料范围与费用" className="space-y-1 rounded-ctl border border-border p-3 text-xs leading-5 text-text-2">
      <p>{destination
        ? `本次目标：${destination.displayName}${canViewVersions ? ` · ${destination.model}` : ''}`
        : '本次目标：尚未选择可用的共享生成目标'}</p>
      <p>发送材料：{canViewVersions ? '固定版本的' : '这份内容的'}完整正文、照片和手写渲染图{needsAsr ? '，以及已核对成功的 ASR 转写' : ''}。</p>
      <p className="font-medium text-warn">创建后可能产生服务商费用；页面不会自动创建或自动付费。</p>
    </div>
    {destination && <details className="text-xs text-text-3"><summary className="cursor-pointer">诊断与高级限制</summary><div className="mt-2 space-y-2 rounded-ctl bg-surface p-3">
      <p>目标能力：{destination.capabilities.join(' / ') || '由服务端判定'}</p>
      {canViewVersions && <p className="break-all font-mono">服务地址：{destination.endpoint}</p>}
      {limits && <p>应用请求正文资源上限 {(limits.applicationRequestBodyCeilingBytes / (1024 * 1024)).toLocaleString()} MiB · 最多 {limits.maxEvidenceSteps.toLocaleString()} 个处理步骤 · 单次提示最多 {limits.maxSynthesisInputChars.toLocaleString()} 字符</p>}
      {limits?.visionBudgetsAreModelSpecific && <p>图片与视觉调用预算由所选模型能力决定</p>}
      {limits?.requiresCalibratedTextTokenEstimator && <p>正文 token 估值未校准时将记录问题并保留既有结果</p>}
    </div></details>}
    <label className="flex items-start gap-2 rounded-ctl border border-border p-3 text-xs leading-5 text-text-2">
      <input type="checkbox" className="mt-0.5 size-4 shrink-0 accent-primary" checked={consentedTo === approvalWithSelection && approvedKey(source.versionId, destinationId, completedAsr?.taskId ?? '', needsAsr) === approval} disabled={!ready || busy}
        onChange={(event) => setConsentedTo(event.target.checked ? approvalWithSelection : '')} />
      <span>确认将上述材料发送至上方所选生成目标，并理解可能产生服务商费用。{canViewVersions ? '目标或材料版本' : '目标或处理内容'}变化后需要重新确认。</span>
    </label>
    {storageError && <p role="alert" className="rounded-ctl bg-warn-soft p-3 text-xs leading-5 text-warn">{storageError}</p>}
    {pending && <div className="space-y-2 rounded-ctl border border-warn-border bg-warn-soft p-3 text-xs leading-5 text-text-2"><p>{canViewVersions ? `已有创建意图 ${pending.intentId}，还没有确认服务端结果。刷新或丢响应时必须用同一标识核对。` : '已有一次创建请求尚未确认。刷新或丢失响应后，请先核对原提交。'}</p><Button size="sm" onClick={() => void reconcile()} disabled={busy || !pending.requestJson}>核对原提交</Button></div>}
    {message && <p role="alert" className="rounded-ctl bg-surface p-3 text-sm text-text-2">{message}</p>}
    <div className="flex flex-wrap gap-2"><Button variant="primary" loading={busy} disabled={!ready || consentedTo !== approvalWithSelection} onClick={() => void start()}><Play className="size-4" aria-hidden />生成总结与概览</Button></div>
  </Card>
}

function TaskDetailCard({ taskId, ownerId, serverBinding, showVersionDetails, onChanged }: {
  taskId: string
  ownerId: string
  serverBinding: string
  showVersionDetails: boolean
  onChanged: () => void
}) {
  const qc = useQueryClient()
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [recoveryRequest, setRecoveryRequest] = useState<{ stepKey: string; requestId: number } | null>(null)
  const nextRecoveryRequestId = useRef(0)
  const task = useQuery({ queryKey: ['note-derived', ownerId, serverBinding, 'task', taskId], queryFn: ({ signal }) => noteDerivedApi.task(taskId, signal), refetchInterval: 5000 })
  const steps = useQuery({ queryKey: ['note-derived', ownerId, serverBinding, 'steps', taskId], queryFn: ({ signal }) => noteDerivedApi.steps(taskId, 0, signal), refetchInterval: 5000 })
  if (task.isPending) return <Card className="p-5"><Skeleton className="h-28" /></Card>
  if (task.isError || !task.data) return <Card className="p-5"><EmptyState title="任务读取失败" description={failureText(task.error, showVersionDetails, '请刷新核对。')} action={<Button onClick={() => void task.refetch()}>重试</Button>} /></Card>
  const value = task.data
  async function stop() {
    setBusy(true); setMessage('')
    try { await noteDerivedApi.stop(taskId); await qc.invalidateQueries({ queryKey: ['note-derived', ownerId, serverBinding] }); onChanged() }
    catch (error) {
      setMessage(failureText(error, showVersionDetails, '停止状态未确认，请刷新核对。'))
    }
    finally { setBusy(false) }
  }
  function refreshStatus() {
    void task.refetch()
    void steps.refetch()
    onChanged()
  }
  return <Card className="space-y-4 p-5">
    <div className="flex flex-wrap items-start justify-between gap-2"><div><h2 className="text-sm font-semibold text-text-1">当前任务进度</h2><p className="mt-1 text-xs text-text-3">{time(value.createdAt)} · 任务已保存，可离开后返回</p></div><State value={value.phase} showVersionDetails={showVersionDetails} /></div>
    <details className="text-xs leading-5 text-text-3"><summary className="cursor-pointer">处理详情</summary><div className="mt-2 space-y-3 rounded-ctl bg-surface p-3">
    <div className="grid gap-2 sm:grid-cols-2 lg:grid-cols-4">
      <Metric label="正文块" value={String(value.coverage.textBlocks)} />
      <Metric label="ASR 片段" value={`${value.coverage.completedTranscriptSegments}/${value.coverage.transcriptSegments}`} />
      <Metric label="照片" value={`${value.coverage.completedPhotos}/${value.coverage.photos}`} />
      <Metric label="手写图" value={`${value.coverage.completedInkPreviews}/${value.coverage.inkPreviews}`} />
    </div>
    </div></details>
    {!value.coverage.complete && <div className="rounded-ctl border border-warn-border bg-warn-soft p-3 text-xs leading-5 text-text-2"><p className="font-medium">当前不能发布“完整”结果</p><p>材料覆盖仍有缺口；生成任务可以继续保持失败状态，不能被页面改写成完整。</p></div>}
    {value.issues.length > 0 && <section className="space-y-2" aria-label="需要处理的问题"><h3 className="text-xs font-medium text-text-2">需要处理的问题</h3>{value.issues.map((issue, index) => {
      const presentation = presentNoteDerivedIssue(issue)
      const issueStep = issue.stepKey ? steps.data?.items.find((step) => step.key === issue.stepKey) : undefined
      const canSelectStep = Boolean(value.isCanonicalInitial && value.phase !== 'Blocked' && issueStep &&
        issueStep.status !== 'Succeeded' && issueStep.status !== 'Running')
      let recovery = presentation.recovery
      let explanation = presentation.explanation
      let nextStep = presentation.nextStep
      if (presentation.recovery === 'retry-step' && !canSelectStep && value.phase === 'Blocked' &&
          issueStep?.status === 'Queued') {
        recovery = 'open-organize'
        explanation = '笔记材料或生成目标未通过开始前的核对，任务尚未进入生成步骤。'
        nextStep = '请先处理上方问题，再从笔记重新发起整理。'
      } else if (presentation.recovery === 'retry-step' && !canSelectStep && !value.isCanonicalInitial) {
        recovery = 'open-organize'
        nextStep = '这条历史任务不能从这里恢复；请在笔记的当前材料中重新发起整理。'
      } else if (presentation.recovery === 'retry-step' && !canSelectStep) {
        if (steps.isPending) {
          nextStep = '正在核对可恢复步骤，请稍后查看或刷新任务状态。'
        } else if (steps.isError) {
          nextStep = '暂时无法核对可恢复步骤，请刷新任务状态后再决定是否恢复。'
        } else if (issueStep) {
          nextStep = '该步骤当前正在处理或已完成，暂不提供重发；刷新任务状态核对最新结果。'
        } else {
          nextStep = '当前没有匹配到可恢复步骤，刷新任务状态并核对最新结果。'
        }
      }
      return <div key={`${issue.code}/${issue.stepKey}/${index}`} className="rounded-ctl border border-border p-3 text-xs leading-5 text-text-2">
        <p className="font-medium">{explanation}</p>
        <p className="mt-1">{nextStep}</p>
        {recovery === 'open-note' && <Link className="mt-2 inline-flex rounded-ctl border border-border px-3 py-1.5 text-xs font-medium text-text-1 hover:bg-surface" to={`/native-notes?note=${encodeURIComponent(value.noteId)}`}>打开笔记</Link>}
        {recovery === 'open-asr' && <Link className="mt-2 inline-flex rounded-ctl border border-border px-3 py-1.5 text-xs font-medium text-text-1 hover:bg-surface" to={`/native-notes/processing?noteId=${encodeURIComponent(value.noteId)}&action=transcribe`}>查看转写任务</Link>}
        {recovery === 'open-organize' && <Link className="mt-2 inline-flex rounded-ctl border border-border px-3 py-1.5 text-xs font-medium text-text-1 hover:bg-surface" to={`/native-notes/processing?noteId=${encodeURIComponent(value.noteId)}&action=organize`}>调整整理方式</Link>}
        {recovery === 'retry-step' && canSelectStep && <Button className="mt-2" size="sm" variant="secondary" disabled={busy} onClick={() => {
          if (!issue.stepKey) return
          nextRecoveryRequestId.current += 1
          setRecoveryRequest({ stepKey: issue.stepKey, requestId: nextRecoveryRequestId.current })
        }}>选择此步骤恢复</Button>}
        {(recovery === 'refresh' || recovery === 'retry-step' && !canSelectStep) && <Button className="mt-2" size="sm" variant="secondary" onClick={refreshStatus}>刷新任务状态</Button>}
      </div>
    })}
    <details className="rounded-ctl border border-border px-3 py-2 text-xs leading-5 text-text-3"><summary className="cursor-pointer font-medium text-text-2">查看诊断</summary><div className="mt-2 space-y-2"><p className="break-all font-mono">任务编号：{value.taskId}</p>{showVersionDetails && <><p className="break-all font-mono">材料来源版本：{value.sourceVersionId}</p><p className="break-all font-mono">输入摘要：{value.inputSha256}</p></>}{value.issues.map((issue, index) => <div key={`diagnostic/${issue.code}/${index}`} className="space-y-1 break-all font-mono"><p>错误码：{issue.code}</p><p>原始说明：{issue.message}</p>{issue.sourcePath && <p>内部路径：{issue.sourcePath}</p>}{issue.blockId && <p>材料块：{issue.blockId}</p>}{issue.stepKey && <p>步骤标识：{issue.stepKey}</p>}</div>)}</div></details>
    </section>}
    {!value.backgroundProcessingAvailable && <p className="text-xs text-text-3">服务器后台处理当前不可用；任务已保存，不会伪造完成状态。</p>}
    <div className="flex flex-wrap gap-2"><Button size="sm" variant="secondary" disabled={busy || value.stopRequested || value.phase === 'Succeeded'} onClick={() => void stop()}><Square className="size-3.5" aria-hidden />停止后续步骤</Button><Button size="sm" variant="ghost" onClick={() => { void task.refetch(); void steps.refetch() }}><RefreshCw className="size-3.5" aria-hidden />刷新步骤</Button></div>
    <details className="text-xs text-text-3"><summary className="cursor-pointer">{showVersionDetails ? '步骤、尝试与 endpoint 详情' : '步骤与尝试详情'}</summary>
    {steps.isPending ? <Skeleton className="h-28" /> : steps.isError ? <p role="alert" className="text-sm text-text-2">步骤读取失败：{failureText(steps.error, showVersionDetails, '请刷新核对。')}</p>
      : !steps.data?.items.length ? <p className="text-sm text-text-3">当前没有可显示的步骤。</p>
        : <div className="space-y-2">{steps.data.items.map((step) => <div key={step.key} className="space-y-2 rounded-ctl border border-border p-3">
          <div className="flex flex-wrap items-center justify-between gap-2"><div><p className="text-sm text-text-1">{stepLabel(step.kind, showVersionDetails, step.key)}</p>{showVersionDetails && <p className="mt-1 break-all text-xs text-text-3">{step.key}</p>}</div><State value={step.status} showVersionDetails={showVersionDetails} /></div>
          {step.attempts.length > 0 && <div className="space-y-1">{step.attempts.map((attempt, index) => <p key={attempt.requestId} className="break-all text-xs text-text-3">第 {index + 1} 次 · {phaseLabel(attempt.status, showVersionDetails)}{showVersionDetails && attempt.errorCode ? ` · ${attempt.errorCode}` : ''}{attempt.errorMessage ? ` · ${showVersionDetails ? attempt.errorMessage : '处理记录需核对'}` : ''}{showVersionDetails && attempt.logId ? ` · 调用 ${attempt.logId}` : ''}</p>)}</div>}
        </div>)}</div>}
    </details>
    <RetryControls key={`${value.taskId}/${value.sourceVersionId}`} task={value} steps={steps.data} ownerId={ownerId}
      serverBinding={serverBinding} showVersionDetails={showVersionDetails} onChanged={onChanged}
      recoveryRequest={recoveryRequest} />
    {message && <p role="alert" className="rounded-ctl bg-surface p-3 text-sm text-text-2">{message}</p>}
  </Card>
}

function RetryControls({ task, steps, ownerId, serverBinding, showVersionDetails, onChanged, recoveryRequest }: {
  task: NoteDerivedTask
  steps: NoteDerivedSteps | undefined
  ownerId: string
  serverBinding: string
  showVersionDetails: boolean
  onChanged: () => void
  recoveryRequest: { stepKey: string; requestId: number } | null
}) {
  const scope = bindingScope(ownerId, serverBinding, `task-retry:${task.taskId}`, task.sourceVersionId, 'CompleteRecord', undefined, task.noteId)
  const initial = loadLocalRecord(scope)
  const [stored, setStored] = useState(initial.record)
  const [selected, setSelected] = useState<string[]>([])
  const [approved, setApproved] = useState('')
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState(initial.error ?? '')
  const handledRecoveryRequestId = useRef<number | null>(null)
  const pending = stored.pending
  const candidates = steps?.items.filter((step) => step.status !== 'Succeeded' && step.status !== 'Running') ?? []
  const restorable = new Set(candidates.map((step) => step.key))
  const canApplyRecoveryRequest = Boolean(recoveryRequest && restorable.has(recoveryRequest.stepKey))
  useEffect(() => {
    if (!recoveryRequest || handledRecoveryRequestId.current === recoveryRequest.requestId || !canApplyRecoveryRequest) return
    handledRecoveryRequestId.current = recoveryRequest.requestId
    if (pending) {
      setMessage('已有恢复意图尚未确认，请先核对原恢复提交。')
      return
    }
    setSelected((current) => current.includes(recoveryRequest.stepKey) ? current : [...current, recoveryRequest.stepKey])
  }, [canApplyRecoveryRequest, pending, recoveryRequest])
  const effective = retryScope(selected, steps?.items ?? [], restorable)
  const downstream = effective.filter((key) => !selected.includes(key))
  const approval = `${task.revision}/${effective.join(',')}`
  const acknowledged = approved === approval
  const stepName = (key: string) => {
    const step = steps?.items.find((item) => item.key === key)
    return step ? stepLabel(step.kind, false, step.key) : '处理步骤'
  }

  const effectiveSet = new Set(effective)
  const blockedPrerequisites = [...new Set((steps?.items ?? []).flatMap((step) => {
    if (!restorable.has(step.key) || effectiveSet.has(step.key) ||
        !step.dependsOn.some((key) => effectiveSet.has(key))) return []
    return step.dependsOn.filter((key) => {
      const dependency = steps?.items.find((item) => item.key === key)
      return dependency && dependency.status !== 'Succeeded' && !effectiveSet.has(key)
    })
  }))]

  async function submit(body: RetryNoteDerived) {
    const reserved = reserveAndPersistIntent(stored, 'retry', body.retryId, {}, JSON.stringify(body))
    if (!reserved.ok) { setMessage(reserved.error.message); return null }
    setStored(reserved.value.record)
    setMessage('')
    return reserved.value
  }
  async function retry() {
    if (busy || !effective.length || !acknowledged || pending) return
    const body: RetryNoteDerived = { retryId: createAiRequestId(), expectedUserId: ownerId, expectedRevision: task.revision, stepKeys: effective, consent: task.destination, acknowledgePossibleDuplicateCharge: true }
    const reserved = await submit(body)
    if (!reserved) return
    setBusy(true)
    try {
      await noteDerivedApi.retry(task.taskId, body)
      const cleared = clearStoredIntent(reserved.record, body.retryId)
      if (cleared.ok) setStored(cleared.value)
      setSelected([]); setApproved(''); onChanged()
    } catch (error) {
      setMessage(failureText(error, showVersionDetails, '恢复状态未确认，请刷新核对') + '。恢复意图已保存，必须用同一标识核对。')
    }
    finally { setBusy(false) }
  }
  async function replay() {
    if (!pending?.requestJson || busy) return
    let body: RetryNoteDerived
    try { body = JSON.parse(pending.requestJson) as RetryNoteDerived } catch { setMessage('原恢复意图无法解析，未重新分配。'); return }
    setBusy(true)
    try {
      await noteDerivedApi.retry(task.taskId, body)
      const cleared = clearStoredIntent(stored, pending.intentId)
      if (cleared.ok) setStored(cleared.value)
      onChanged()
    } catch (error) {
      setMessage(failureText(error, showVersionDetails, '核对未确认，请刷新核对') + '。仍保留原恢复标识。')
    }
    finally { setBusy(false) }
  }
  if (!pending && (!task.isCanonicalInitial || task.phase === 'Blocked' || !candidates.length)) return null
  return <div className="space-y-3 rounded-ctl border border-warn-border p-3">
    <h3 className="text-xs font-medium text-text-2">显式恢复</h3>
    {!pending && candidates.map((step) => <label key={step.key} className="flex items-center gap-2 text-xs text-text-2"><input type="checkbox" checked={selected.includes(step.key)}
      onChange={(event) => setSelected((current) => event.target.checked ? [...current, step.key] : current.filter((key) => key !== step.key))} disabled={busy || step.dependsOn.some((key) => {
        const dependency = steps?.items.find((item) => item.key === key)
        return dependency?.status !== 'Succeeded' && !effectiveSet.has(key)
      })} />{stepLabel(step.kind, false, step.key)}</label>)}
    {pending && <div className="space-y-2 text-xs leading-5 text-text-2"><p>已有恢复意图，不会分配新标识。</p><Button size="sm" disabled={busy || !pending.requestJson} onClick={() => void replay()}>核对原恢复提交</Button></div>}
    {!pending && selected.length > 0 && <>
      <p className="text-xs leading-5 text-text-2">本次将重发 {effective.length} 个步骤：{effective.map(stepName).join('、')}。{downstream.length > 0 ? `其中 ${downstream.length} 个下游缺口会一并恢复；` : ''}服务端不会隐式追加未列出的步骤。</p>
      {blockedPrerequisites.length > 0 && <p className="text-xs leading-5 text-text-2">
        要恢复下游步骤，还需选择未成功的前序：{blockedPrerequisites.map(stepName).join('、')}。
      </p>}
      <label className="flex items-start gap-2 text-xs leading-5 text-text-2"><input type="checkbox" checked={acknowledged} onChange={(event) => setApproved(event.target.checked ? approval : '')} /><span>确认恢复以上 {effective.length} 个步骤，理解它们都可能产生服务商调用与费用；成功或执行中步骤不重跑。</span></label>
      <Button size="sm" disabled={busy || !acknowledged} onClick={() => void retry()}>恢复已确认步骤</Button></>}
    {message && <p role="alert" className="text-xs leading-5 text-text-2">{message}</p>}
  </div>
}

function retryScope(selected: string[], items: NoteDerivedSteps['items'],
  restorable: ReadonlySet<string>): string[] {
  const included = new Set(selected.filter((key) => restorable.has(key)))
  let changed = true
  while (changed) {
    changed = false
    for (const step of items) {
      if (included.has(step.key) || !restorable.has(step.key)) continue
      if (!step.dependsOn.some((key) => included.has(key))) continue
      const dependenciesSatisfied = step.dependsOn.every((key) => {
        const dependency = items.find((item) => item.key === key)
        return dependency?.status === 'Succeeded' || included.has(key)
      })
      if (!dependenciesSatisfied) continue
      included.add(step.key)
      changed = true
    }
  }
  return items.filter((step) => included.has(step.key)).map((step) => step.key)
}

function ArtifactCard({ artifact, ownerId, serverBinding, showVersionDetails, onChanged, focusedVersionId, searchTarget, notificationId, expectedRunId }: {
  artifact: NoteDerivedArtifact
  ownerId: string
  serverBinding: string
  showVersionDetails: boolean
  onChanged: () => void
  focusedVersionId?: string
  searchTarget?: NoteSearchTarget | null
  notificationId?: string
  expectedRunId?: string
}) {
  const runVersionId = expectedRunId
    ? artifact.versions.find((item) => item.generationTaskId === expectedRunId)?.versionId
    : undefined
  const initialVersionId = focusedVersionId && artifact.versions.some((item) => item.versionId === focusedVersionId)
    ? focusedVersionId
    : runVersionId ?? artifact.headVersionId ?? artifact.versions[0]?.versionId ?? ''
  const [selectedVersionId, setSelectedVersionId] = useState(initialVersionId)
  const appliedFocus = useRef(focusedVersionId)
  useEffect(() => {
    if (appliedFocus.current === focusedVersionId) return
    appliedFocus.current = focusedVersionId
    if (!focusedVersionId) return
    if (artifact.versions.some((item) => item.versionId === focusedVersionId)) setSelectedVersionId(focusedVersionId)
  }, [artifact.versions, focusedVersionId])
  useEffect(() => {
    if (!runVersionId) return
    if (artifact.versions.find((item) => item.versionId === selectedVersionId)?.generationTaskId === expectedRunId) return
    setSelectedVersionId(runVersionId)
  }, [artifact.versions, expectedRunId, runVersionId, selectedVersionId])
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const version = useQuery({
    queryKey: ['note-derived', ownerId, serverBinding, 'version', artifact.artifactId, selectedVersionId],
    queryFn: ({ signal }) => noteDerivedApi.version(artifact.artifactId, selectedVersionId, signal),
    enabled: Boolean(selectedVersionId),
  })
  const selectedSummary = artifact.versions.find((item) => item.versionId === selectedVersionId)
  const readAttempt = useRef<string | null>(null)
  useEffect(() => {
    if (!notificationId || !expectedRunId || version.isPending || version.isError || !version.data ||
        version.data.generationTaskId !== expectedRunId || version.data.contentMarkdown.trim().length === 0 ||
        readAttempt.current === notificationId) return
    readAttempt.current = notificationId
    void notificationApi.markRead(notificationId).catch(() => {
      if (readAttempt.current === notificationId) readAttempt.current = null
    })
  }, [expectedRunId, notificationId, version.data, version.isError, version.isPending])
  const pendingSummary = showVersionDetails ? undefined : pendingArtifactVersion(artifact)
  const showingPending = Boolean(selectedSummary && !selectedSummary.isHead)
  const headVersionId = artifact.headVersionId

  async function selectVersion() {
    if (!selectedVersionId || busy) return
    setBusy(true); setMessage('')
    try {
      await noteDerivedApi.select(artifact.artifactId, { expectedHeadRevision: artifact.revision, versionId: selectedVersionId })
      if (version.data) {
        const scope = bindingScope(ownerId, serverBinding, artifact.artifactId, version.data.sourceVersionId, artifact.kind,
          showVersionDetails ? undefined : version.data.versionId, artifact.noteId)
        const loaded = loadStoredDraft(scope)
        if (!loaded.ok) setMessage(loaded.error.message)
        else if (!loaded.value) {
          const reset = createStoredDraft(scope, version.data.contentMarkdown, version.data.versionId)
          const persisted = persistStoredDraft(reset, { allowBaseChange: true })
          if (!persisted.ok) setMessage(persisted.error.message)
        } else if (canAdoptSelectedVersion(loaded.value, version.data.versionId)) {
          setMessage(showVersionDetails
            ? '服务端版本已设为当前；本机草稿已基于该版本，未改写本机内容。'
            : '已采用这份整理结果；本机草稿已是该内容，未改写。')
        } else if (!loaded.value.dirty && !loaded.value.pending) {
          const reset: StoredNoteDerivedDraft = {
            ...loaded.value,
            draft: {
              ...loaded.value.draft,
              text: version.data.contentMarkdown,
              savedText: version.data.contentMarkdown,
              baseToken: version.data.versionId,
              editRevision: loaded.value.draft.editRevision + 1,
            },
            dirty: false,
          }
          const persisted = persistStoredDraft(reset, { allowBaseChange: true })
          if (!persisted.ok) setMessage(persisted.error.message)
        } else {
          setMessage(showVersionDetails
            ? `服务端版本已设为当前；本机草稿基于 ${loaded.value.draft.baseToken || '未记录版本'}，已保留，未被选择操作覆盖。`
            : '已采用这份整理结果；本机尚未保存的草稿已保留，没有被覆盖。')
        }
      }
      onChanged()
    } catch (error) {
      setMessage(failureText(error, showVersionDetails, '采用状态未确认，请刷新核对。'))
    }
    finally { setBusy(false) }
  }

  return <Card className="space-y-4 p-5">
    <div className="flex flex-wrap items-start justify-between gap-3"><div><h2 className="text-base font-semibold text-text-1">{kindNames[artifact.kind]}</h2><p className="mt-1 text-xs leading-5 text-text-3">{showVersionDetails ? '正文优先显示；选择新版本或人工修订都不会覆盖旧正文。' : '正文优先显示；采用新整理结果或人工修订都不会覆盖原正文。'}</p></div><StatusBadge tone={artifact.headVersionId ? 'ok' : 'warn'} dot={false}>{artifact.headVersionId ? (showVersionDetails ? '已选用版本' : '已采用') : (showVersionDetails ? '等待明确选择' : '有新结果待采用')}</StatusBadge></div>
    <div className="text-xs text-text-3">当前查看：{selectedSummary ? `${authorNames[selectedSummary.author]} · ${time(selectedSummary.createdAt)}` : '尚无内容'}</div>
    {selectedSummary && showVersionDetails && <details className="text-xs leading-5 text-text-3"><summary className="cursor-pointer">高级选项：版本历史与处理详情</summary><div className="mt-2 space-y-3 rounded-ctl bg-surface p-3"><p>模型生成版本先作为候选；需要时可明确切换选用版本，保留人工稿和历史记录。</p><div className="space-y-2"><Label htmlFor={`artifact-version-${artifact.artifactId}`}>版本历史</Label><Select id={`artifact-version-${artifact.artifactId}`} ariaLabel={`${kindNames[artifact.kind]}版本历史`} value={selectedVersionId} className="w-full"
      options={artifact.versions.length ? artifact.versions.map((item) => ({ value: item.versionId, label: `${authorNames[item.author]} · ${time(item.createdAt)}${item.isHead ? ' · 已选用' : ''}${item.hasConflict ? ' · 冲突候选' : ''}` })) : [{ value: '', label: '还没有可读取版本' }]}
      onValueChange={setSelectedVersionId} disabled={busy || !artifact.versions.length} /></div>
    <div className="flex flex-wrap items-center gap-2"><Button size="sm" variant="secondary" disabled={busy || !selectedVersionId || selectedSummary.isHead} onClick={() => void selectVersion()}>明确设为当前版本</Button><Button size="sm" variant="ghost" disabled={!selectedVersionId} onClick={() => void version.refetch()}><RefreshCw className="size-3.5" aria-hidden />刷新正文</Button></div>
    <div className="space-y-1 font-mono"><p className="break-all">结果 ID：{artifact.artifactId}</p><p className="break-all">版本 ID：{selectedSummary.versionId}</p><p className="break-all">材料来源版本：{selectedSummary.sourceVersionId}</p>{selectedSummary.generationTaskId && <p className="break-all">生成任务：{selectedSummary.generationTaskId}</p>}</div></div></details>}
    {!showVersionDetails && pendingSummary && !showingPending && (
      <div className="rounded-ctl border border-info-border bg-info-soft p-3">
        <p className="text-xs leading-5 text-text-2">有新的整理结果尚未采用；当前内容保持不变。</p>
        <Button className="mt-2" size="sm" variant="secondary" onClick={() => setSelectedVersionId(pendingSummary.versionId)}>
          查看新结果
        </Button>
      </div>
    )}
    {selectedSummary && !showVersionDetails && !selectedSummary.isHead && (
      <div className="rounded-ctl border border-border bg-surface p-3">
        <p className="text-xs leading-5 text-text-3">这是一份新的整理结果。采用后会成为当前内容，原内容仍保留在服务器。</p>
        <div className="mt-2 flex flex-wrap gap-2">
          <Button size="sm" variant="secondary" loading={busy} disabled={busy} onClick={() => void selectVersion()}>
            采用这份整理结果
          </Button>
          {headVersionId && (
            <Button size="sm" variant="ghost" disabled={busy} onClick={() => setSelectedVersionId(headVersionId)}>
              返回当前内容
            </Button>
          )}
        </div>
      </div>
    )}
    {selectedSummary?.isHead && <NoteExportDialog noteId={artifact.noteId}
      defaultSection={artifact.kind === 'CompleteRecord' ? 'summary' : 'overview'} />}
    {version.isPending ? <Skeleton className="h-40" /> : version.isError ? <p role="alert" className="text-sm text-text-2">{showVersionDetails ? '版本读取失败' : '内容读取失败'}：{failureText(version.error, showVersionDetails, '请刷新核对。')}</p>
      : version.data ? <ArtifactEditor key={`${artifact.revision}/${version.data.versionId}`} artifact={artifact} version={version.data} ownerId={ownerId} serverBinding={serverBinding} showVersionDetails={showVersionDetails} onChanged={onChanged} onVersionSaved={setSelectedVersionId} searchTarget={searchTarget} /> : null}
    {version.data && <NoteTaskSuggestionsPanel
      key={`task-suggestions-${artifact.artifactId}/${version.data.versionId}`}
      userId={ownerId} serverBinding={serverBinding} noteId={artifact.noteId}
      artifactId={artifact.artifactId} versionId={version.data.versionId} showTechnicalDetails={showVersionDetails} />}
    {message && <p role="alert" className="rounded-ctl bg-surface p-3 text-sm text-text-2">{message}</p>}
  </Card>
}

function ArtifactEditor(props: {
  artifact: NoteDerivedArtifact
  version: NoteDerivedVersion
  ownerId: string
  serverBinding: string
  showVersionDetails: boolean
  onChanged: () => void
  onVersionSaved: (versionId: string) => void
  searchTarget?: NoteSearchTarget | null
}) {
  return props.artifact.kind === 'IndependentAnalysis'
    ? <OverviewArtifactEditor {...props} />
    : <SummaryArtifactEditor {...props} />
}

type OverviewModule = NonNullable<NoteDerivedVersion['overviewModules']>[number]
const overviewModuleNames: Record<string, string> = {
  text: '文字卡片', bullets: '要点列表', comparison: '比较表',
  formula: '公式', quote: '引用', timeline: '时间线',
}
type OverviewDraft = { headline: string; introduction: string; modules: OverviewModule[] }
type OverviewVersion = NoteDerivedVersion & {
  overviewHeadline?: string | null
  overviewIntroduction?: string | null
}
type OverviewManualRevision = SaveNoteDerivedManual & {
  overviewModules: OverviewModule[]
  overviewHeadline: string
  overviewIntroduction: string
  editSessionId?: string
}
type OverviewHistoryIntent = {
  noteId: string
  redo: boolean
  operation: NoteDerivedEditHistoryOperation
}

function isOverviewHistoryIntent(value: unknown): value is OverviewHistoryIntent {
  if (!value || typeof value !== 'object') return false
  const intent = value as Record<string, unknown>
  if (typeof intent.noteId !== 'string' || !intent.noteId.trim() || typeof intent.redo !== 'boolean' ||
      !intent.operation || typeof intent.operation !== 'object') return false
  const operation = intent.operation as Record<string, unknown>
  return typeof operation.operationId === 'string' && Boolean(operation.operationId.trim()) &&
    typeof operation.expectedUserId === 'string' && Boolean(operation.expectedUserId.trim()) &&
    typeof operation.expectedHistoryRevision === 'string' && Boolean(operation.expectedHistoryRevision.trim())
}

function parseOverviewMarkdown(markdown: string, fallbackModules: readonly OverviewModule[] = []): OverviewDraft {
  const lines = markdown.replace(/\r/g, '').split('\n')
  const headlineIndex = lines.findIndex((line) => line.startsWith('# '))
  const headline = headlineIndex >= 0 ? lines[headlineIndex]!.slice(2).trim() : ''
  const sectionIndexes = lines.flatMap((line, index) => line.startsWith('## ') ? [index] : [])
  const firstSection = sectionIndexes[0] ?? lines.length
  const introductionLines = lines.slice(headlineIndex >= 0 ? headlineIndex + 1 : 0, firstSection)
  const introduction = introductionLines.join('\n').trim()
  const usedKeys = new Set<string>()
  const reservedKeys = new Set(fallbackModules.map((module) => module.key))
  let nextGeneratedKey = 1
  const modules = sectionIndexes.map((sectionIndex, index) => {
    const nextIndex = sectionIndexes[index + 1] ?? lines.length
    const title = lines[sectionIndex]!.slice(3).trim()
    const fallback = fallbackModules.find((candidate) =>
      !usedKeys.has(candidate.key) && candidate.title === title)
    let key = fallback?.key
    while (!key || usedKeys.has(key) || (!fallback && reservedKeys.has(key))) {
      key = `overview-${String(nextGeneratedKey++).padStart(4, '0')}`
    }
    usedKeys.add(key)
    return {
      key,
      kind: fallback?.kind || 'text',
      title,
      contentMarkdown: lines.slice(sectionIndex + 1, nextIndex).join('\n').trim(),
    }
  })
  return { headline, introduction, modules: modules.length ? modules : [...fallbackModules] }
}

function overviewFromVersion(version: NoteDerivedVersion): OverviewDraft {
  const structured = version as OverviewVersion
  const modules = [...(version.overviewModules ?? [])]
  const parsed = parseOverviewMarkdown(version.contentMarkdown, modules)
  const structuredDraft = {
    headline: structured.overviewHeadline?.trim() || parsed.headline || '概览',
    introduction: structured.overviewIntroduction?.trim() || parsed.introduction || '概览说明',
    modules,
  }
  const markdown = version.contentMarkdown.replace(/\r\n/g, '\n').trimEnd()
  const structuredMarkdown = overviewMarkdown(structuredDraft).replace(/\r\n/g, '\n').trimEnd()
  if (markdown && markdown !== structuredMarkdown) {
    return {
      headline: parsed.headline || '概览',
      introduction: parsed.introduction ||
        (parsed.modules.length ? '概览说明' : markdown),
      modules: parsed.modules,
    }
  }
  return {
    ...structuredDraft,
    modules: modules.length ? modules : parsed.modules,
  }
}

function parseStoredOverview(text: string, fallback: OverviewDraft): OverviewDraft {
  try {
    const value: unknown = JSON.parse(text)
    if (value && typeof value === 'object') {
      const candidate = value as Partial<OverviewDraft>
      if (typeof candidate.headline === 'string' && typeof candidate.introduction === 'string' &&
          Array.isArray(candidate.modules) && candidate.modules.every((module) =>
            Boolean(module) && typeof module.key === 'string' && typeof module.kind === 'string' &&
            typeof module.title === 'string' && typeof module.contentMarkdown === 'string')) {
        return { headline: candidate.headline, introduction: candidate.introduction,
          modules: candidate.modules as OverviewModule[] }
      }
    }
  } catch {
    // Older local drafts stored the generated Markdown. Parse that representation below.
  }
  const parsed = parseOverviewMarkdown(text, fallback.modules)
  return {
    headline: parsed.headline || fallback.headline,
    introduction: parsed.introduction || fallback.introduction,
    modules: parsed.modules,
  }
}

function serializeOverviewDraft(draft: OverviewDraft): string {
  return JSON.stringify(draft)
}

function overviewMarkdown(draft: OverviewDraft): string {
  const parts = [`# ${draft.headline}`, draft.introduction]
  for (const module of draft.modules) parts.push(`## ${module.title}`, module.contentMarkdown)
  return parts.join('\n\n').trimEnd()
}

function validateOverviewDraft(draft: OverviewDraft): string | null {
  if (draft.headline.trim().length < 1 || draft.headline.length > 200 || draft.headline.includes('\0')) return '结论不能为空且不能超过 200 字。'
  if (draft.introduction.trim().length < 1 || draft.introduction.length > 4000 || draft.introduction.includes('\0')) return '说明不能为空且不能超过 4000 字。'
  if (draft.modules.length > 20) return '概览模块不能超过 20 个。'
  if (overviewMarkdown(draft).length > 1000000) return '概览总正文不能超过 1000000 字。'
  const keys = new Set<string>()
  for (const module of draft.modules) {
    if (!module.key.trim() || module.key.length > 100 || /[\x00-\x1f\x7f]/.test(module.key) || keys.has(module.key)) return '模块标识无效或重复。'
    keys.add(module.key)
    if (!['text', 'bullets', 'comparison', 'formula', 'quote', 'timeline'].includes(module.kind)) return '概览模块类型不受支持。'
    if (!module.title.trim() || module.title.length > 200 || /[\x00-\x1f\x7f]/.test(module.title)) return '每个模块都需要标题，且不能超过 200 字。'
    if (module.contentMarkdown.length > 50000 || module.contentMarkdown.includes('\0')) return '单个模块正文不能超过 50000 字。'
    if (module.kind === 'comparison' && module.contentMarkdown.trim()) {
      const rows = module.contentMarkdown.split('\n').map((line) => line.trim())
        .filter((line) => line.startsWith('|') && line.endsWith('|')).map(splitOverviewTableRow)
      if (rows.length < 3 || rows.some((row) => row.length !== rows[0]?.length) ||
          rows[0]!.length < 2 || rows[1]!.some((cell) => !/^:?-{3,}:?$/.test(cell)))
        return `“${module.title}”需要有效的 Markdown 比较表。`
    }
  }
  return null
}

function splitOverviewTableRow(row: string): string[] {
  const cells: string[] = []
  let cell = ''
  let escaped = false
  for (let index = 1; index < row.length - 1; index += 1) {
    const character = row[index]!
    if (character === '|' && !escaped) {
      cells.push(cell.trim())
      cell = ''
      continue
    }
    cell += character
    escaped = character === '\\' && !escaped
    if (character !== '\\') escaped = false
  }
  cells.push(cell.trim())
  return cells
}

function comparisonTableRows(markdown: string): { lineIndex: number; cells: string[] }[] | null {
  const rows = markdown.split('\n').flatMap((line, lineIndex) => {
    const trimmed = line.trim()
    return trimmed.startsWith('|') && trimmed.endsWith('|')
      ? [{ lineIndex, cells: splitOverviewTableRow(trimmed) }]
      : []
  })
  if (rows.length < 3 || rows[0]!.cells.length < 2 ||
      rows.some((row) => row.cells.length !== rows[0]!.cells.length) ||
      rows[1]!.cells.some((cell) => !/^:?-{3,}:?$/.test(cell))) return null
  return rows
}

function updateComparisonCell(markdown: string, lineIndex: number, cellIndex: number, value: string): string {
  const lines = markdown.split('\n')
  const cells = splitOverviewTableRow(lines[lineIndex]!.trim())
  cells[cellIndex] = value.replace(/\\\|/g, '|').replace(/\|/g, '\\|')
  lines[lineIndex] = `| ${cells.join(' | ')} |`
  return lines.join('\n')
}

function OverviewModuleBodyEditor({ module, disabled, label, onChange, onCompositionStart, onCompositionEnd }: {
  module: OverviewModule
  disabled: boolean
  label: string
  onChange: (value: string) => void
  onCompositionStart: () => void
  onCompositionEnd: () => void
}) {
  const rows = module.kind === 'comparison' ? comparisonTableRows(module.contentMarkdown) : null
  if (rows) return <div className="overflow-x-auto rounded-ctl border border-border"><table className="w-full border-collapse"><thead><tr>{rows[0]!.cells.map((cell, cellIndex) => <th key={cellIndex} className="min-w-32 border-b border-border bg-surface p-2 text-left text-xs font-medium text-text-2"><Input aria-label={`${module.title}表头第 ${cellIndex + 1} 列`} className="min-w-28 text-xs" value={cell.replace(/\\\|/g, '|')} disabled={disabled} onCompositionStart={onCompositionStart} onCompositionEnd={onCompositionEnd} onChange={(event) => onChange(updateComparisonCell(module.contentMarkdown, rows[0]!.lineIndex, cellIndex, event.target.value))} /></th>)}</tr></thead><tbody>{rows.slice(2).map((row, rowIndex) => <tr key={row.lineIndex}>{row.cells.map((cell, cellIndex) => <td key={cellIndex} className="border-b border-border p-2 align-top"><Input aria-label={`${module.title}第 ${rowIndex + 1} 行第 ${cellIndex + 1} 列`} className="min-w-28 text-xs" value={cell.replace(/\\\|/g, '|')} disabled={disabled} onCompositionStart={onCompositionStart} onCompositionEnd={onCompositionEnd} onChange={(event) => onChange(updateComparisonCell(module.contentMarkdown, row.lineIndex, cellIndex, event.target.value))} /></td>)}</tr>)}</tbody></table></div>
  return <Textarea aria-label={label} className="min-h-28 font-mono text-xs" maxLength={50000} value={module.contentMarkdown} disabled={disabled} onCompositionStart={onCompositionStart} onCompositionEnd={onCompositionEnd} onChange={(event) => onChange(event.target.value)} />
}

function OverviewMarkdownBody({ module }: { module: OverviewModule }) {
  const lines = module.contentMarkdown.split('\n')
  if (module.kind === 'comparison') {
    const rows = lines.map((line) => line.trim())
      .filter((line) => line.startsWith('|') && line.endsWith('|'))
      .map(splitOverviewTableRow)
    if (rows.length >= 3) return <div className="overflow-x-auto"><table className="w-full border-collapse text-left text-xs"><thead><tr>{rows[0]!.map((cell, index) => <th key={index} className="border-b border-border px-2 py-2 font-semibold text-text-1">{cell}</th>)}</tr></thead><tbody>{rows.slice(2).map((row, rowIndex) => <tr key={rowIndex}>{row.map((cell, cellIndex) => <td key={cellIndex} className="border-b border-border px-2 py-2 align-top text-text-2">{cell}</td>)}</tr>)}</tbody></table></div>
  }
  if (module.kind === 'formula') return <pre className="overflow-x-auto whitespace-pre-wrap rounded-ctl bg-surface p-3 font-mono text-xs leading-5 text-text-2">{module.contentMarkdown}</pre>
  if (module.kind === 'quote') return <blockquote className="border-l-2 border-primary/40 pl-3 text-sm leading-6 text-text-2">{module.contentMarkdown}</blockquote>

  const blocks: ReactNode[] = []
  let paragraphs: string[] = []
  let list: string[] = []
  const flushParagraph = () => {
    if (!paragraphs.length) return
    blocks.push(<p key={`p-${blocks.length}`} className="whitespace-pre-wrap text-sm leading-6 text-text-2">{paragraphs.join('\n')}</p>)
    paragraphs = []
  }
  const flushList = () => {
    if (!list.length) return
    const items = list
    blocks.push(module.kind === 'timeline'
      ? <ol key={`ol-${blocks.length}`} className="ml-5 list-decimal space-y-1 text-sm leading-6 text-text-2">{items.map((item, index) => <li key={index}>{item}</li>)}</ol>
      : <ul key={`ul-${blocks.length}`} className="ml-5 list-disc space-y-1 text-sm leading-6 text-text-2">{items.map((item, index) => <li key={index}>{item}</li>)}</ul>)
    list = []
  }
  for (const line of lines) {
    if (line.startsWith('- ') || line.startsWith('* ')) {
      flushParagraph()
      list.push(line.slice(2))
    } else if (!line.trim()) {
      flushParagraph()
      flushList()
    } else {
      flushList()
      paragraphs.push(line)
    }
  }
  flushParagraph()
  flushList()
  return <div className="space-y-2">{blocks}</div>
}

function normalizedOverviewRecord(
  record: StoredNoteDerivedDraft,
  scope: NoteDerivedDraftScope,
  version: NoteDerivedVersion,
): StoredNoteDerivedDraft {
  const fallback = overviewFromVersion(version)
  if (!record.draft.text && !record.pending)
    return createStoredDraft(scope, serializeOverviewDraft(fallback), version.versionId)
  const text = serializeOverviewDraft(parseStoredOverview(record.draft.text, fallback))
  const savedText = serializeOverviewDraft(parseStoredOverview(record.draft.savedText, fallback))
  return { ...record, draft: { ...record.draft, text, savedText }, dirty: text !== savedText }
}

function DerivedSearchTargetNotice({ artifactKind, version, target }: {
  artifactKind: NoteDerivedArtifactKind
  version: NoteDerivedVersion
  target?: NoteSearchTarget | null
}) {
  const targetKind = target?.field === 'record' || target?.field === 'summary'
    ? 'CompleteRecord'
    : target?.field === 'analysis' || target?.field === 'overview'
      ? 'IndependentAnalysis'
      : null
  const excerpt = target && targetKind === artifactKind
    ? noteSearchExcerpt(version.contentMarkdown, target.query)
    : null
  const found = excerpt !== null
  const noticeRef = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (!found) return
    const timer = window.setTimeout(() => noticeRef.current?.scrollIntoView({ block: 'center' }), 0)
    return () => window.clearTimeout(timer)
  }, [found, target?.query, version.versionId])
  if (!target || targetKind !== artifactKind) return null
  return <div ref={noticeRef} data-search-target-status={found ? 'found' : 'unavailable'}
    data-search-target-field={target.field}
    className="space-y-2 rounded-ctl border border-info-border bg-info-soft p-3 text-xs leading-5 text-text-2">
    <p>全文搜索命中：{noteSearchFieldLabel(target.field)}。{found
      ? '已在当前服务器版本中定位。'
      : '当前服务器版本未找到原命中词，内容可能已经变化。'}</p>
    {found && <p data-search-highlight="derived" className="rounded-ctl bg-bg p-2 whitespace-pre-wrap break-words">
      {excerpt.map((segment, index) => segment.hit
        ? <mark key={String(index)} data-search-highlight-term={segment.text}>{segment.text}</mark>
        : <span key={String(index)}>{segment.text}</span>)}
    </p>}
  </div>
}

function OverviewArtifactEditor({ artifact, version, ownerId, serverBinding, showVersionDetails, onChanged, onVersionSaved, searchTarget }: {
  artifact: NoteDerivedArtifact
  version: NoteDerivedVersion
  ownerId: string
  serverBinding: string
  showVersionDetails: boolean
  onChanged: () => void
  onVersionSaved: (versionId: string) => void
  searchTarget?: NoteSearchTarget | null
}) {
  const scope = bindingScope(ownerId, serverBinding, artifact.artifactId, version.sourceVersionId,
    artifact.kind, showVersionDetails ? undefined : version.versionId, artifact.noteId)
  const loaded = useMemo(() => loadLocalRecord(scope), [scope.ownerId, scope.serverBinding,
    scope.artifactId, scope.sourceVersionId, scope.kind, scope.artifactVersionId, scope.noteId])
  const historyIntentScope: NoteDerivedDraftScope = {
    ownerId, serverBinding, artifactId: artifact.artifactId,
    sourceVersionId: version.sourceVersionId, kind: artifact.kind, noteId: artifact.noteId,
  }
  const loadedHistoryIntent = useMemo(() => loadOverviewHistoryIntent(historyIntentScope),
    [ownerId, serverBinding, artifact.artifactId, version.sourceVersionId, artifact.kind, artifact.noteId])
  const [stored, setStored] = useState(() => normalizedOverviewRecord(loaded.record, scope, version))
  const [storageError, setStorageError] = useState(loaded.error ??
    (loadedHistoryIntent.ok ? '' : loadedHistoryIntent.error.message))
  const [pendingHistoryIntent, setPendingHistoryIntent] = useState<PendingOverviewHistoryIntent | null>(
    loadedHistoryIntent.ok ? loadedHistoryIntent.value : null)
  const [message, setMessage] = useState('')
  const [editing, setEditing] = useState(false)
  const [busy, setBusy] = useState(false)
  const [blockedByConflict, setBlockedByConflict] = useState(false)
  const [isComposing, setIsComposing] = useState(false)
  const [addModule, setAddModule] = useState<{ kind: 'text' | 'bullets'; title: string; contentMarkdown: string } | null>(null)
  const latest = useRef(stored)
  const activeSessionId = useRef<string | null>(null)
  const saveTimer = useRef<number | undefined>(undefined)
  const saveQueue = useRef<Promise<void>>(Promise.resolve())
  const queuedDrafts = useRef(new Set<string>())
  const headRevision = useRef(artifact.revision)
  const headVersionId = useRef(artifact.headVersionId)
  const initiallyHead = useRef(version.versionId === artifact.headVersionId)
  const blockedByConflictRef = useRef(false)
  const [history, setHistory] = useState<{ revision: string; canUndo: boolean; canRedo: boolean } | null>(null)
  const overview = parseStoredOverview(stored.draft.text, overviewFromVersion(version))
  const pendingHistory = Boolean(pendingHistoryIntent)
  const hasPendingChanges = stored.dirty || Boolean(stored.pending) || Boolean(pendingHistoryIntent) || busy || isComposing || addModule !== null
  const canEdit = !blockedByConflict && !pendingHistoryIntent && (version.versionId === headVersionId.current ||
    (initiallyHead.current && stored.dirty))
  const canStructure = canEdit && !stored.pending && !pendingHistoryIntent && !busy
  const canHistory = canStructure && !stored.dirty
  const blocker = useBlocker(hasPendingChanges)

  function commit(record: StoredNoteDerivedDraft) {
    latest.current = record
    setStored(record)
  }

  function beginComposition() {
    if (saveTimer.current !== undefined) window.clearTimeout(saveTimer.current)
    setIsComposing(true)
  }

  function endComposition() {
    setIsComposing(false)
  }

  function applyOverview(next: OverviewDraft) {
    const edited = editStoredDraft(latest.current, serializeOverviewDraft(next))
    if (!edited.ok) { setStorageError(edited.error.message); return false }
    const persisted = persistStoredDraft(edited.value)
    commit(persisted.ok ? persisted.value : edited.value)
    setStorageError(persisted.ok ? '' : persisted.error.message)
    if (persisted.ok && !persisted.value.dirty) activeSessionId.current = null
    return true
  }

  function enqueueSave(snapshot: OverviewDraft, editSessionId: string | null) {
    const text = serializeOverviewDraft(snapshot)
    if (queuedDrafts.current.has(text) || text === latest.current.draft.savedText) return
    queuedDrafts.current.add(text)
    const task = saveQueue.current.then(async () => {
      if (latest.current.pending) return
      await saveSnapshot(snapshot, editSessionId)
    }).finally(() => {
      queuedDrafts.current.delete(text)
      if (activeSessionId.current === editSessionId &&
          latest.current.draft.text === text && !latest.current.dirty && !latest.current.pending)
        activeSessionId.current = null
      if (!queuedDrafts.current.size && !latest.current.pending && !latest.current.dirty &&
          headVersionId.current) {
        onVersionSaved(headVersionId.current)
        onChanged()
      }
    })
    saveQueue.current = task.catch(() => undefined)
  }

  async function saveSnapshot(snapshot: OverviewDraft, editSessionId: string | null, retryBody?: OverviewManualRevision) {
    if (!artifact.headVersionId || (!retryBody && blockedByConflictRef.current)) return
    if (editSessionId && activeSessionId.current === editSessionId) activeSessionId.current = null
    if (!retryBody) {
      const validation = validateOverviewDraft(snapshot)
      if (validation) { setMessage(validation); return }
    }
    const submittedText = serializeOverviewDraft(snapshot)
    const current = latest.current
    if (current.pending && !retryBody) return
    const started = retryBody ? null : beginManualSave(current.draft)
    const body: OverviewManualRevision = retryBody ?? {
      revisionId: createAiRequestId(),
      expectedHeadRevision: headRevision.current,
      expectedHeadVersionId: headVersionId.current,
      contentMarkdown: overviewMarkdown(snapshot),
      overviewModules: snapshot.modules,
      overviewHeadline: snapshot.headline,
      overviewIntroduction: snapshot.introduction,
      ...(editSessionId ? { editSessionId } : {}),
    }
    if (started) {
      const reserved = reserveAndPersistIntent({ ...current, draft: started.state },
        'manual-save', body.revisionId, {}, JSON.stringify(body), submittedText)
      if (!reserved.ok) { setStorageError(reserved.error.message); return }
      commit(reserved.value.record)
    }
    setBusy(true)
    setMessage('')
    try {
      const mutation = await noteDerivedApi.saveManual(artifact.artifactId, body)
      const headApplied = mutation.artifact.headVersionId === mutation.versionId
      if (headApplied) {
        headVersionId.current = mutation.versionId
        headRevision.current = mutation.artifact.revision
      } else {
        headVersionId.current = mutation.artifact.headVersionId
        headRevision.current = mutation.artifact.revision
        if (mutation.hasConflict) {
          blockedByConflictRef.current = true
          setBlockedByConflict(true)
        }
      }
      if (!headApplied && !mutation.hasConflict) {
        const history = await noteDerivedApi.editHistory(artifact.noteId, body.revisionId)
        if (history.confirmedOperationId !== body.revisionId) {
          setMessage('人工版本已写入，但当前 head 尚未恢复；保存意图仍保留，可继续核对原操作。')
          return
        }
        blockedByConflictRef.current = true
        setBlockedByConflict(true)
      }
      const pendingId = retryBody?.revisionId ?? body.revisionId
      const cleared = clearStoredIntent(latest.current, pendingId)
      const base = cleared.ok ? cleared.value : latest.current
      const confirmedText = retryBody ? (base.pending?.submittedText ?? submittedText) : submittedText
      const nextDraft = headApplied
        ? { ...base.draft, savedText: confirmedText, baseToken: mutation.versionId }
        : base.draft
      const next: StoredNoteDerivedDraft = { ...base, draft: nextDraft,
        dirty: nextDraft.text !== nextDraft.savedText }
      const persisted = persistStoredDraft(next, { allowBaseChange: true, allowPendingChange: true })
      commit(persisted.ok ? persisted.value : next)
      setStorageError(persisted.ok ? '' : persisted.error.message)
      setMessage(headApplied
        ? '概览修改已同步。'
        : '版本基线已变化；本机修改仍保留，核对当前版本后可重新保存。')
    } catch (error) {
      setMessage(failureText(error, showVersionDetails, '保存状态未确认，请刷新核对') +
        '。原操作标识与内容已保留，可重试核对。')
    } finally {
      setBusy(false)
    }
  }

  useEffect(() => {
    if (!editing || !stored.dirty || stored.pending || !canEdit || blockedByConflict || isComposing) return
    saveTimer.current = window.setTimeout(() => {
      enqueueSave(parseStoredOverview(latest.current.draft.text, overviewFromVersion(version)),
        activeSessionId.current)
    }, 650)
    return () => window.clearTimeout(saveTimer.current)
  }, [blockedByConflict, editing, stored.dirty, stored.draft.text, stored.pending, canEdit, isComposing, version])

  useEffect(() => {
    if (blocker.state !== 'blocked') return
    if (window.confirm('概览有未同步修改或保存尚未确认，确定离开当前页面吗？')) blocker.proceed()
    else blocker.reset()
  }, [blocker])

  useEffect(() => {
    if (!hasPendingChanges) return
    const beforeUnload = (event: BeforeUnloadEvent) => {
      event.preventDefault()
      event.returnValue = ''
    }
    window.addEventListener('beforeunload', beforeUnload)
    return () => window.removeEventListener('beforeunload', beforeUnload)
  }, [hasPendingChanges])

  useEffect(() => {
    let active = true
    void noteDerivedApi.editHistory(artifact.noteId).then((result) => {
      if (active) setHistory(result)
    }).catch(() => { if (active) setHistory(null) })
    return () => { active = false }
  }, [artifact.noteId, artifact.revision])

  function updateTextField(field: 'headline' | 'introduction', value: string) {
    if (!activeSessionId.current) activeSessionId.current = createAiRequestId()
    applyOverview({ ...parseStoredOverview(latest.current.draft.text, overviewFromVersion(version)), [field]: value })
  }

  function updateModule(index: number, patch: Partial<OverviewModule>) {
    if (!activeSessionId.current) activeSessionId.current = createAiRequestId()
    const current = parseStoredOverview(latest.current.draft.text, overviewFromVersion(version))
    applyOverview({ ...current, modules: current.modules.map((module, position) =>
      position === index ? { ...module, ...patch } : module) })
  }

  function changeStructure(update: (current: OverviewDraft) => OverviewDraft) {
    if (saveTimer.current !== undefined) window.clearTimeout(saveTimer.current)
    const current = parseStoredOverview(latest.current.draft.text, overviewFromVersion(version))
    if (latest.current.dirty && activeSessionId.current)
      enqueueSave(current, activeSessionId.current)
    const structureSessionId = createAiRequestId()
    activeSessionId.current = structureSessionId
    const next = update(current)
    if (applyOverview(next)) enqueueSave(next, structureSessionId)
  }

  function finishEditing() {
    if (saveTimer.current !== undefined) window.clearTimeout(saveTimer.current)
    if (latest.current.dirty && activeSessionId.current)
      enqueueSave(parseStoredOverview(latest.current.draft.text, overviewFromVersion(version)),
        activeSessionId.current)
    activeSessionId.current = null
    setEditing(false)
  }

  async function restoreHistory(redo: boolean) {
    if (!canHistory) return
    setBusy(true)
    setMessage('')
    try {
      const current = await noteDerivedApi.editHistory(artifact.noteId)
      const operation = { expectedHistoryRevision: current.revision, expectedUserId: ownerId,
        operationId: createAiRequestId() }
      const intent: OverviewHistoryIntent = { noteId: artifact.noteId, redo, operation }
      const reserved = reserveOverviewHistoryIntent(historyIntentScope, operation.operationId,
        JSON.stringify(intent))
      if (!reserved.ok) {
        setStorageError(reserved.error.message)
        return
      }
      setPendingHistoryIntent(reserved.value)
      setStorageError('')
      await runHistoryIntent(intent)
    } catch (error) {
      setMessage(failureText(error, showVersionDetails, '撤销或重做未确认，请刷新历史后重试。'))
    } finally {
      setBusy(false)
    }
  }

  async function runHistoryIntent(intent: OverviewHistoryIntent) {
    const operationId = intent.operation.operationId
    const current = await noteDerivedApi.editHistory(intent.noteId, operationId)
    setHistory(current)
    if (current.confirmedOperationId === operationId) {
      await finishHistoryIntent(intent, current)
      return
    }
    if (current.revision !== intent.operation.expectedHistoryRevision) {
      const refreshed = await noteDerivedApi.artifact(artifact.artifactId)
      finishHistoryLocalState(operationId, refreshed)
      setEditing(false)
      setMessage('笔记历史已变化；原撤销或重做未执行，请按当前历史重新操作。')
      return
    }

    const result = intent.redo
      ? await noteDerivedApi.redoEditHistory(intent.noteId, intent.operation)
      : await noteDerivedApi.undoEditHistory(intent.noteId, intent.operation)
    if (result.confirmedOperationId !== operationId)
      throw new Error('服务器尚未确认原撤销或重做操作')
    await finishHistoryIntent(intent, result)
  }

  async function finishHistoryIntent(
    intent: OverviewHistoryIntent,
    result: NoteDerivedEditHistory,
  ) {
    if (result.confirmedOperationId !== intent.operation.operationId)
      throw new Error('服务器尚未确认原撤销或重做操作')
    const refreshed = await noteDerivedApi.artifact(artifact.artifactId)
    setHistory(result)
    finishHistoryLocalState(intent.operation.operationId, refreshed)
    setEditing(false)
  }

  function finishHistoryLocalState(operationId: string, refreshed: NoteDerivedArtifact) {
    const cleared = clearOverviewHistoryIntent(historyIntentScope, operationId)
    if (cleared.ok) setPendingHistoryIntent(null)
    else setStorageError(cleared.error.message)
    headVersionId.current = refreshed.headVersionId
    headRevision.current = refreshed.revision
    activeSessionId.current = null
    if (refreshed.headVersionId) onVersionSaved(refreshed.headVersionId)
    onChanged()
  }

  async function replayPending() {
    if (busy) return
    const historyPending = pendingHistoryIntent
    if (historyPending) {
      let parsed: unknown
      try { parsed = JSON.parse(historyPending.requestJson) }
      catch { setStorageError('原撤销或重做意图无法解析；本机仍保留原操作标识。'); return }
      if (!isOverviewHistoryIntent(parsed)) {
        setStorageError('原撤销或重做意图无法解析；本机仍保留原操作标识。')
        return
      }
      const intent = parsed
      if (intent.noteId !== artifact.noteId || intent.operation.operationId !== historyPending.intentId ||
          intent.operation.expectedUserId !== ownerId) {
        setStorageError('原撤销或重做意图与当前笔记不匹配；本机仍保留原操作标识。')
        return
      }
      setBusy(true)
      setMessage('')
      try { await runHistoryIntent(intent) }
      catch (error) {
        setMessage(failureText(error, showVersionDetails, '撤销或重做未确认，请继续核对原操作。'))
      } finally { setBusy(false) }
      return
    }
    const pending = latest.current.pending
    const requestJson = pending?.requestJson
    if (!pending || !requestJson) return
    let body: OverviewManualRevision
    try { body = JSON.parse(requestJson) as OverviewManualRevision }
    catch { setStorageError('原概览保存意图无法解析，草稿仍留在本机。'); return }
    if (body.overviewModules && !body.editSessionId?.trim()) {
      body = { ...body, editSessionId: body.revisionId }
    }
    await saveSnapshot(parseStoredOverview(body.overviewModules
      ? serializeOverviewDraft({ headline: body.overviewHeadline, introduction: body.overviewIntroduction, modules: body.overviewModules })
      : body.contentMarkdown, overviewFromVersion(version)), body.editSessionId ?? null, body)
    if (!latest.current.pending && headVersionId.current) {
      if (!latest.current.dirty) {
        onVersionSaved(headVersionId.current)
        onChanged()
      } else if (!blockedByConflictRef.current) {
        enqueueSave(parseStoredOverview(latest.current.draft.text, overviewFromVersion(version)),
          activeSessionId.current)
      }
    }
  }

  async function refreshConflictBase() {
    setBusy(true)
    try {
      const refreshed = await noteDerivedApi.artifact(artifact.artifactId)
      headVersionId.current = refreshed.headVersionId
      headRevision.current = refreshed.revision
      blockedByConflictRef.current = false
      setBlockedByConflict(false)
      setMessage('已刷新当前版本基线；本机概览草稿仍保留。')
    } catch (error) {
      setMessage(failureText(error, showVersionDetails, '当前版本读取失败，请稍后刷新。'))
    } finally { setBusy(false) }
  }

  function submitNewModule() {
    if (!addModule || overview.modules.length >= 20) return
    changeStructure((current) => ({ ...current, modules: [...current.modules, {
      key: createAiRequestId(), kind: addModule.kind, title: addModule.title.trim(),
      contentMarkdown: addModule.contentMarkdown,
    }] }))
    setAddModule(null)
  }

  return <section className="space-y-4 rounded-ctl border border-border p-4">
    <DerivedSearchTargetNotice artifactKind={artifact.kind} version={version} target={searchTarget} />
    <div className="flex flex-wrap items-center justify-between gap-2">
      <div><h3 className="text-sm font-semibold text-text-1">概览速览</h3><p className="mt-1 text-xs text-text-3">结论、说明和模块按当前顺序呈现。</p></div>
      <div className="flex flex-wrap items-center gap-2">
        <StatusBadge tone={busy ? 'info' : stored.dirty || stored.pending || pendingHistory ? 'warn' : 'neutral'} dot={false}>
          {pendingHistory ? '历史操作待核对' : stored.pending ? '保存待核对' : busy ? '正在同步' : stored.dirty ? '有未同步修改' : '已同步'}
        </StatusBadge>
        {editing ? <Button size="sm" variant="secondary" disabled={busy || Boolean(stored.pending) || pendingHistory} onClick={finishEditing}>完成</Button>
          : <Button size="sm" variant="secondary" disabled={!canEdit || blockedByConflict || Boolean(stored.pending) || pendingHistory} onClick={() => setEditing(true)}>编辑概览</Button>}
      </div>
    </div>
    {editing ? <div className="flex flex-wrap items-center gap-2">
      <Button size="sm" variant="ghost" disabled={!canHistory || !history?.canUndo} onClick={() => void restoreHistory(false)}><Undo2 className="size-3.5" aria-hidden />撤销</Button>
      <Button size="sm" variant="ghost" disabled={!canHistory || !history?.canRedo} onClick={() => void restoreHistory(true)}><Redo2 className="size-3.5" aria-hidden />重做</Button>
      {!canEdit && <span className="text-xs text-text-3">先采用当前版本后才能编辑。</span>}
    </div> : null}
    {editing ? <div className="space-y-4">
      <div className="grid gap-3 rounded-ctl border border-border bg-surface p-3">
        <div><Label htmlFor={`overview-headline-${artifact.artifactId}`}>结论</Label><Input id={`overview-headline-${artifact.artifactId}`} className="mt-1" maxLength={200} value={overview.headline} disabled={!canEdit} onCompositionStart={beginComposition} onCompositionEnd={endComposition} onChange={(event) => updateTextField('headline', event.target.value)} /></div>
        <div><Label htmlFor={`overview-intro-${artifact.artifactId}`}>说明</Label><Textarea id={`overview-intro-${artifact.artifactId}`} className="mt-1 min-h-20" maxLength={4000} value={overview.introduction} disabled={!canEdit} onCompositionStart={beginComposition} onCompositionEnd={endComposition} onChange={(event) => updateTextField('introduction', event.target.value)} /></div>
      </div>
      <div className="space-y-3">{overview.modules.map((module, index) => <Card key={module.key} className="space-y-3 p-3">
        <div className="flex items-center justify-between gap-2">
          <span className="text-xs text-text-3">模块 {index + 1} · {overviewModuleNames[module.kind] ?? module.kind}</span>
          <DropdownMenu.Root>
            <DropdownMenu.Trigger asChild><Button size="sm" variant="ghost" aria-label={`模块 ${module.title} 的操作`} disabled={!canStructure}><MoreHorizontal className="size-4" aria-hidden /></Button></DropdownMenu.Trigger>
            <DropdownMenu.Portal><DropdownMenu.Content sideOffset={4} align="end" className="z-50 min-w-36 rounded-ctl border border-border bg-bg p-1 shadow-overlay">
              <DropdownMenu.Item disabled={index === 0} onSelect={() => changeStructure((current) => { const modules = [...current.modules]; [modules[index - 1], modules[index]] = [modules[index]!, modules[index - 1]!]; return { ...current, modules } })} className="flex cursor-default items-center gap-2 rounded-ctl px-2 py-2 text-sm text-text-1 outline-none data-[highlighted]:bg-surface data-[disabled]:opacity-50"><ArrowUp className="size-3.5" aria-hidden />上移</DropdownMenu.Item>
              <DropdownMenu.Item disabled={index === overview.modules.length - 1} onSelect={() => changeStructure((current) => { const modules = [...current.modules]; [modules[index], modules[index + 1]] = [modules[index + 1]!, modules[index]!]; return { ...current, modules } })} className="flex cursor-default items-center gap-2 rounded-ctl px-2 py-2 text-sm text-text-1 outline-none data-[highlighted]:bg-surface data-[disabled]:opacity-50"><ArrowDown className="size-3.5" aria-hidden />下移</DropdownMenu.Item>
              <DropdownMenu.Item onSelect={() => changeStructure((current) => ({ ...current, modules: current.modules.filter((item) => item.key !== module.key) }))} className="flex cursor-default items-center gap-2 rounded-ctl px-2 py-2 text-sm text-crit outline-none data-[highlighted]:bg-surface"><Trash2 className="size-3.5" aria-hidden />删除模块</DropdownMenu.Item>
            </DropdownMenu.Content></DropdownMenu.Portal>
          </DropdownMenu.Root>
        </div>
        <div><Label htmlFor={`overview-module-title-${module.key}`}>模块标题</Label><Input id={`overview-module-title-${module.key}`} className="mt-1" maxLength={200} value={module.title} disabled={!canEdit} onCompositionStart={beginComposition} onCompositionEnd={endComposition} onChange={(event) => updateModule(index, { title: event.target.value })} /></div>
        <div><Label>模块正文</Label><div className="mt-1"><OverviewModuleBodyEditor module={module} disabled={!canEdit} label={`${module.title}模块正文`} onCompositionStart={beginComposition} onCompositionEnd={endComposition} onChange={(contentMarkdown) => updateModule(index, { contentMarkdown })} /></div></div>
      </Card>)}</div>
      <div className="relative inline-block max-w-full">
        <Button size="sm" variant="secondary" disabled={!canStructure || overview.modules.length >= 20} onClick={() => setAddModule({ kind: 'text', title: '', contentMarkdown: '' })}><Plus className="size-3.5" aria-hidden />新增模块</Button>
        {addModule && <div role="dialog" aria-label="新增概览模块" className="absolute left-0 top-full z-40 mt-2 max-h-[min(70vh,32rem)] w-[min(520px,calc(100vw-3rem))] space-y-3 overflow-y-auto rounded-ctl border border-border bg-bg p-4 shadow-overlay">
          <div><h4 className="text-sm font-semibold text-text-1">新增概览模块</h4><p className="mt-1 text-xs leading-5 text-text-3">选择文字卡片或要点列表，添加后可以继续调整顺序。</p></div>
          <div><Label htmlFor={`overview-new-kind-${artifact.artifactId}`}>模块类型</Label><Select id={`overview-new-kind-${artifact.artifactId}`} ariaLabel="模块类型" className="mt-1 w-full" value={addModule.kind} options={[{ value: 'text', label: '文字卡片' }, { value: 'bullets', label: '要点列表' }]} onValueChange={(value) => setAddModule((current) => current ? { ...current, kind: value as 'text' | 'bullets' } : current)} /></div>
          <div><Label htmlFor={`overview-new-title-${artifact.artifactId}`}>模块标题</Label><Input id={`overview-new-title-${artifact.artifactId}`} className="mt-1" maxLength={200} value={addModule.title} onCompositionStart={beginComposition} onCompositionEnd={endComposition} onChange={(event) => setAddModule((current) => current ? { ...current, title: event.target.value } : current)} /></div>
          <div><Label htmlFor={`overview-new-content-${artifact.artifactId}`}>模块正文</Label><Textarea id={`overview-new-content-${artifact.artifactId}`} className="mt-1 min-h-28" maxLength={50000} value={addModule.contentMarkdown} onCompositionStart={beginComposition} onCompositionEnd={endComposition} onChange={(event) => setAddModule((current) => current ? { ...current, contentMarkdown: event.target.value } : current)} /></div>
          <div className="flex justify-end gap-2"><Button variant="ghost" onClick={() => setAddModule(null)}>取消</Button><Button variant="primary" disabled={!addModule.title.trim() || overview.modules.length >= 20} onClick={submitNewModule}>添加模块</Button></div>
        </div>}
      </div>
    </div> : <div className="space-y-4">
      <header className="rounded-ctl border border-primary/20 bg-primary/5 p-4"><h4 className="text-lg font-semibold text-text-1">{overview.headline}</h4><p className="mt-2 whitespace-pre-wrap text-sm leading-6 text-text-2">{overview.introduction}</p></header>
      <div className="grid gap-3 md:grid-cols-2">{overview.modules.map((module) => <article key={module.key} className="min-w-0 rounded-ctl border border-border bg-bg p-4"><h4 className="mb-3 text-sm font-semibold text-text-1">{module.title}</h4><OverviewMarkdownBody module={module} /></article>)}</div>
      {!overview.modules.length && <p className="rounded-ctl bg-surface p-4 text-sm text-text-3">还没有概览模块。</p>}
    </div>}
    {storageError && <p role="alert" className="rounded-ctl bg-warn-soft p-3 text-xs leading-5 text-warn">{storageError}</p>}
    {message && <p role="status" className="rounded-ctl bg-surface p-3 text-xs leading-5 text-text-2">{message}</p>}
    {(stored.pending || pendingHistoryIntent) && <div className="space-y-2 rounded-ctl border border-warn-border bg-warn-soft p-3 text-xs leading-5 text-text-2"><p>{pendingHistory ? '撤销或重做回执尚未核对；原操作标识已保留。' : '概览保存回执尚未确认；本机输入仍保留。'}</p><Button size="sm" disabled={busy || (pendingHistory ? !pendingHistoryIntent?.requestJson : !stored.pending?.requestJson)} onClick={() => void replayPending()}>{pendingHistory ? '核对原撤销或重做' : '核对原保存'}</Button></div>}
    {blockedByConflict && !stored.pending && <div className="flex flex-wrap items-center gap-2 rounded-ctl border border-warn-border bg-warn-soft p-3 text-xs leading-5 text-text-2"><span>当前服务器版本已变化，草稿保持在本机。</span><Button size="sm" variant="secondary" disabled={busy} onClick={() => void refreshConflictBase()}>刷新当前版本</Button></div>}
  </section>
}

function SummaryArtifactEditor({ artifact, version, ownerId, serverBinding, showVersionDetails, onChanged, onVersionSaved, searchTarget }: {
  artifact: NoteDerivedArtifact
  version: NoteDerivedVersion
  ownerId: string
  serverBinding: string
  showVersionDetails: boolean
  onChanged: () => void
  onVersionSaved: (versionId: string) => void
  searchTarget?: NoteSearchTarget | null
}) {
  const scope = bindingScope(ownerId, serverBinding, artifact.artifactId, version.sourceVersionId, artifact.kind,
    showVersionDetails ? undefined : version.versionId, artifact.noteId)
  const initial = loadLocalRecord(scope)
  const [stored, setStored] = useState(() => initial.record.draft.text || initial.record.pending ? initial.record : { ...initial.record, draft: createStoredDraft(scope, version.contentMarkdown, version.versionId).draft, dirty: false })
  const [error, setError] = useState(initial.error ?? '')
  const [message, setMessage] = useState('')
  const [busy, setBusy] = useState(false)
  const latest = useRef(stored)
  const pending = stored.pending
  const canSave = artifact.headVersionId === version.versionId && !pending && !busy

  function commit(record: StoredNoteDerivedDraft) {
    latest.current = record
    setStored(record)
  }

  function edit(text: string) {
    const next = editStoredDraft(stored, text)
    if (!next.ok) { setError(next.error.message); return }
    const persisted = persistStoredDraft(next.value)
    if (persisted.ok) {
      commit(persisted.value)
      setError('')
    } else {
      commit(next.value)
      setError(persisted.error.message)
    }
  }

  async function saveNew() {
    if (!canSave || !artifact.headVersionId) return
    const body: SaveNoteDerivedManual = { revisionId: createAiRequestId(), expectedHeadRevision: artifact.revision, expectedHeadVersionId: artifact.headVersionId, contentMarkdown: stored.draft.text }
    const started = beginManualSave(stored.draft)
    const reserved = reserveAndPersistIntent({ ...stored, draft: started.state }, 'manual-save', body.revisionId, {}, JSON.stringify(body))
    if (!reserved.ok) { setError(reserved.error.message); return }
    commit(reserved.value.record); setBusy(true); setMessage('')
    try {
      const mutation = await noteDerivedApi.saveManual(artifact.artifactId, body)
      const receipt = reconcileReceipt(latest.current, started.snapshot, mutation, body, body.revisionId)
      commit(receipt.record); setError(receipt.error); setMessage(receipt.message)
      if (!receipt.record.dirty && mutation.artifact.headVersionId === mutation.versionId)
        onVersionSaved(mutation.versionId)
      onChanged()
    } catch (failure) { setMessage(failureText(failure, showVersionDetails, '保存状态未确认，请刷新核对') + (showVersionDetails
      ? '。人工保存意图已保存，刷新后必须用同一标识重新提交核对。'
      : '。保存状态已记录，刷新后可重新提交核对。')) }
    finally { setBusy(false) }
  }

  async function replay() {
    if (!pending?.requestJson || busy) return
    let body: SaveNoteDerivedManual
    try { body = JSON.parse(pending.requestJson) as SaveNoteDerivedManual } catch { setError('原人工保存意图无法解析；没有重新分配标识。'); return }
    const snapshot: ManualSaveSnapshot = {
      sequence: stored.draft.saveSequence,
      editRevision: pending.submittedEditRevision ?? stored.draft.editRevision,
      baseToken: pending.submittedBaseToken ?? stored.draft.baseToken,
      text: pending.submittedText ?? body.contentMarkdown,
    }
    setBusy(true)
    try {
      const mutation = await noteDerivedApi.saveManual(artifact.artifactId, body)
      const receipt = reconcileReceipt(latest.current, snapshot, mutation, body, pending.intentId)
      commit(receipt.record); setError(receipt.error); setMessage(receipt.message)
      if (!receipt.record.dirty && mutation.artifact.headVersionId === mutation.versionId)
        onVersionSaved(mutation.versionId)
      onChanged()
    } catch (failure) { setMessage(failureText(failure, showVersionDetails, '核对未确认，请刷新核对') + (showVersionDetails ? '。仍保留原人工保存标识。' : '。保存状态仍保留，可再次核对。')) }
    finally { setBusy(false) }
  }

  function reconcileReceipt(
    current: StoredNoteDerivedDraft,
    snapshot: ManualSaveSnapshot,
    mutation: { artifact: NoteDerivedArtifact; versionId: string },
    body: SaveNoteDerivedManual,
    intentId: string,
  ) {
    const headApplied = isVersionHead(mutation.artifact.headVersionId, mutation.versionId)
    const resolution = resolveManualSave(current.draft, snapshot, { kind: 'saved', headToken: mutation.versionId })
    const cleared = clearStoredIntent(current, intentId)
    const base = cleared.ok ? cleared.value : current
    let next: StoredNoteDerivedDraft
    let nextMessage: string
    if (resolution.status === 'edited-during-save' || resolution.status === 'superseded') {
      next = base
      nextMessage = '保存回执已核对；保存期间的新输入仍保留，旧回执没有覆盖本机草稿。'
    } else {
      const baseToken = headApplied ? mutation.versionId : (mutation.artifact.headVersionId ?? current.draft.baseToken)
      next = {
        ...base,
        draft: { ...base.draft, savedText: body.contentMarkdown, baseToken },
        dirty: false,
      }
      nextMessage = headApplied
        ? showVersionDetails ? '人工修订已保存并成为当前版本。' : '修改已保存并成为当前内容。'
        : showVersionDetails ? '候选已保存，当前选用未改变；请比较后明确选择。' : '新内容已保存，当前内容未改变；请比较后选择采用哪一份。'
    }
    const persisted = persistStoredDraft(next, { allowBaseChange: true, allowPendingChange: true })
    return {
      record: persisted.ok ? persisted.value : next,
      error: persisted.ok ? '' : persisted.error.message,
      message: nextMessage,
    }
  }

  return <div className="space-y-3 rounded-ctl border border-border p-3">
    <div className="flex flex-wrap items-center justify-between gap-2"><div><h3 className="text-sm font-medium text-text-1">完整文本编辑</h3><p className="mt-1 text-xs text-text-3">当前查看：{authorNames[version.author]} · {time(version.createdAt)} · {version.isHead ? (showVersionDetails ? '当前选用版本' : '当前内容') : (showVersionDetails ? '候选版本' : '新整理结果')}</p></div><StatusBadge tone={stored.dirty ? 'warn' : 'neutral'} dot={false}>{stored.dirty ? '有未保存修改' : '已保存到本机'}</StatusBadge></div>
    {showVersionDetails && <details className="text-xs leading-5 text-text-3"><summary className="cursor-pointer">本机草稿核对信息</summary><div className="mt-2 space-y-1 rounded-ctl bg-surface p-3 font-mono"><p className="break-all">本机草稿基于：{stored.draft.baseToken || '未绑定版本'}</p><p className="break-all">结果 ID：{artifact.artifactId}</p><p className="break-all">材料来源版本：{version.sourceVersionId}</p></div></details>}
    <DerivedSearchTargetNotice artifactKind={artifact.kind} version={version} target={searchTarget} />
    <details className="text-xs text-text-3"><summary className="cursor-pointer">{showVersionDetails ? '查看所选版本服务端原文' : '查看服务器原文'}</summary><pre className="mt-2 max-h-48 overflow-auto whitespace-pre-wrap break-words rounded-ctl bg-surface p-3 text-text-2">{version.contentMarkdown}</pre></details>
    <Textarea aria-label={`${kindNames[artifact.kind]}正文`} className="min-h-72 font-mono text-xs" value={stored.draft.text} onChange={(event) => edit(event.target.value)} />
    {error && <p role="alert" className="rounded-ctl bg-warn-soft p-3 text-xs leading-5 text-warn">{error}</p>}
    {message && <p role="status" className="rounded-ctl bg-surface p-3 text-xs leading-5 text-text-2">{message}</p>}
    {pending && <div className="space-y-2 rounded-ctl border border-warn-border bg-warn-soft p-3 text-xs leading-5 text-text-2"><p>{showVersionDetails ? `人工保存意图 ${pending.intentId} 已保存，但服务端结果未确认。` : '这次人工保存尚未确认；可先用原提交核对。'}</p><Button size="sm" disabled={busy || !pending.requestJson} onClick={() => void replay()}>{showVersionDetails ? '用原标识核对' : '核对原提交'}</Button></div>}
    <div className="flex flex-wrap items-center gap-2"><Button size="sm" variant="primary" loading={busy} disabled={!canSave} onClick={() => void saveNew()}>{showVersionDetails ? '保存为人工修订' : '保存修改'}</Button><span className="text-xs text-text-3">{!artifact.headVersionId ? (showVersionDetails ? '请先选择一个版本作为当前选用版本。' : '请先采用一份整理结果。') : version.versionId !== artifact.headVersionId ? (showVersionDetails ? '所选版本不是当前选用版本，请先明确选择。' : '这份整理结果尚未采用，请先采用。') : (showVersionDetails ? '保存冲突会保留候选，不覆盖当前选用版本。' : '保存冲突会保留另一份内容，不覆盖当前内容。')}</span></div>
  </div>
}

function Metric({ label, value }: { label: string; value: string }) {
  return <div className="rounded-ctl bg-surface p-3"><p className="text-xs text-text-3">{label}</p><p className="mt-1 text-sm font-medium text-text-1">{value}</p></div>
}

function destinationKey(destination: NoteDerivedDestination) {
  return `${destination.modelId}/${destination.modelRevision}/${destination.endpoint}`
}

function approvedKey(versionId: string, destinationId: string, asrTaskId: string, needsAsr: boolean) {
  return [versionId, destinationId, needsAsr ? asrTaskId : 'zero-recording'].join('/')
}
