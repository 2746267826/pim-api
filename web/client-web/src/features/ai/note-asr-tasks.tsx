import { useMemo, useRef, useState } from 'react'
import { useInfiniteQuery, useQuery, useQueryClient, type InfiniteData } from '@tanstack/react-query'
import { Button, Card, EmptyState, Label, Select, Skeleton, StatusBadge } from '@/components/ui'
import { formatTime } from '@/lib/datetime'
import { ApiError } from '@/api/client'
import { aiApi, type Model, type ModelSettings, type NoteAsrSegment, type NoteAsrSegments, type NoteAsrStart, type NoteAsrTask } from './api'
import { createAiRequestId } from './request-id'
import { NoteAsrReprocessPanel } from './note-asr-reprocess-panel'
import { canonicalServerBinding } from './note-derived/draft-storage'
import { NoteAsrSegmentActions } from './note-asr-segment-actions'
import { NoteAsrRecordingPlayer } from './note-asr-recording-player'

const errorText = (error: unknown) => error instanceof Error ? error.message : '请求失败，请刷新核对'
function mergeSegments(...pages: NoteAsrSegment[][]) {
  const byIndex = new Map<number, NoteAsrSegment>()
  for (const page of pages) {
    for (const segment of page) byIndex.set(segment.index, segment)
  }
  return [...byIndex.values()].sort((left, right) => left.index - right.index)
}

function groupSegmentsByRecording(segments: NoteAsrSegment[]) {
  const recordings = new Map<string, { key: string; segments: NoteAsrSegment[] }>()
  for (const segment of segments) {
    const key = segment.recordingId ? 'recording:' + segment.recordingId : 'segment:' + segment.index
    const recording = recordings.get(key) ?? { key, segments: [] }
    recording.segments.push(segment)
    recordings.set(key, recording)
  }
  return [...recordings.values()]
}

const names: Record<string, string> = { Queued: '等待处理', Running: '转写中', Succeeded: '转写完成', NeedsAttention: '有分片需处理', Stopped: '已停止',
  Failed: '失败', Blocked: '未发送', Cancelled: '已取消', Incomplete: '结果未完整确认', TimedOut: '超时', Unknown: '结果待核对', NoContent: '无内容' }
const recoveryReasons: Record<string, string> = { Queued: '本段仍在队列中，尚未开始。',
  Running: '本段仍在处理中。',
  Failed: '本段处理失败，可单独重试。',
  NeedsAttention: '结果仍需核对，确认后可恢复。',
  Blocked: '本段尚未发送，请核对处理设置。',
  Cancelled: '本段已取消，可重新提交此片。',
  FailedValidation: '本段结果校验未通过，可重新提交此片。',
  Stopped: '任务停止时本段未完成，可单片恢复。',
  Incomplete: '服务商未返回完整转写，可按原录音片恢复。',
  TimedOut: '等待结果超时，状态仍需核对。',
  Unknown: '无法确认服务商是否处理，重试可能重复计费。' }
const retryableSegmentStatuses = new Set(['Failed', 'Blocked', 'TimedOut', 'FailedValidation', 'Cancelled', 'Incomplete', 'Unknown'])
const time = (samples: number, rate = 16000) => `${Math.floor(samples / rate / 60)}:${String(Math.floor(samples / rate) % 60).padStart(2, '0')}`
function canRetrySegment(segment: NoteAsrSegment) {
  return !segment.awaitingExplicitRetranscription && retryableSegmentStatuses.has(segment.status)
}
const preciseTime = (samples: number, rate: number) => {
  const seconds = samples / rate
  return `${Math.floor(seconds / 60)}:${(seconds % 60).toFixed(5).padStart(8, '0')}`
}
function stateLabel(value: string, showVersionDetails: boolean) {
  return names[value] ?? (showVersionDetails ? value : '处理状态待核对')
}
function State({ value, showVersionDetails = true }: { value: string; showVersionDetails?: boolean }) {
  return <StatusBadge dot={false} tone={value === 'Succeeded' ? 'ok' : ['Queued', 'Running'].includes(value) ? 'info' : 'warn'}>{stateLabel(value, showVersionDetails)}</StatusBadge>
}

export function NoteAsrTasks({ userId, models, settings, showDetail }: { userId: string; models: Model[]; settings: ModelSettings; showDetail: (id: string) => void }) {
  const qc = useQueryClient(), prefix = ['ai', userId, 'note-asr']
  const [sourcePage, setSourcePage] = useState(0), [versionId, setVersionId] = useState(''), [modelId, setModelId] = useState(''), [language, setLanguage] = useState('auto')
  const [approved, setApproved] = useState(''), [intent, setIntent] = useState<NoteAsrStart | null>(null), [selected, setSelected] = useState('')
  const [message, setMessage] = useState(''), [busy, setBusy] = useState(false)
  const sending = useRef(false)
  const sources = useQuery({ queryKey: [...prefix, 'sources', sourcePage], queryFn: ({ signal }) => aiApi.noteAsrSources(sourcePage, signal) })
  const tasks = useQuery({ queryKey: [...prefix, 'tasks'], queryFn: ({ signal }) => aiApi.noteAsrTasks(signal), refetchInterval: 5000 })
  const presets = useQuery({ queryKey: ['ai', userId, 'asr-presets'], queryFn: ({ signal }) => aiApi.asrPresets(signal) })
  const model = models.find((m) => m.id === (modelId || settings.transcriptionModelId))
  const preset = presets.data?.find((p) => p.id === model?.asrPresetId)
  const endpoint = model && preset ? model.baseUrl + preset.operationPath : ''
  const source = sources.data?.items.find((s) => s.versionId === versionId)
  const versionTasks = useMemo(() => versionId ? (tasks.data ?? []).filter((task) => task.versionId === versionId) : [], [tasks.data, versionId])
  const approvalKey = [versionId, model?.id, model?.revision, preset?.id, preset?.version, endpoint, language].join('/')
  const ready = settings.enabled && model?.enabled && preset && source && source.totalSamples > 0
  async function start() {
    if (sending.current || !ready || !model || !preset || approved !== approvalKey || intent) return
    const body: NoteAsrStart = { taskId: createAiRequestId(), expectedUserId: userId, versionId, language,
      consent: { modelId: model.id, modelRevision: model.revision, presetId: preset.id, presetVersion: preset.version, endpoint, confirmed: true } }
    sending.current = true; setBusy(true); setMessage(''); setIntent(body)
    try { const task = await aiApi.noteAsrStart(body); setSelected(task.taskId); setIntent(null); setApproved(''); await qc.invalidateQueries({ queryKey: prefix }) }
    catch (error) { setMessage(errorText(error) + '。任务可能已经保存，请先核对，页面不会自动新建或重新发送。') }
    finally { sending.current = false; setBusy(false) }
  }
  async function reconcileIntent() {
    if (!intent || busy) return
    setBusy(true)
    try { const task = await aiApi.noteAsrTask(intent.taskId); setSelected(task.taskId); setIntent(null); setMessage('已找到原任务，没有重新发送。'); await qc.invalidateQueries({ queryKey: prefix }) }
    catch (error) { setMessage(errorText(error) + '。可以使用原标识再次保存任务，服务端会核对已有任务。') }
    finally { setBusy(false) }
  }
  return <div className="space-y-4">
    <Card className="space-y-4 p-5"><div><h2 className="text-sm font-semibold text-text-1">固定笔记录音转写</h2>
      <p className="mt-1 text-xs text-text-3">选择已上传的材料版本，后台逐片转写。关闭页面后继续，已完成分片保留；编辑原笔记不会改变本次材料。Web 可创建正文/照片材料，含录音版本由 Android 或 Windows 上传；材料接收后可前往“笔记处理”生成完整记录与独立分析。</p></div>
      {sources.isPending ? <Skeleton className="h-20" /> : sources.isError ? <EmptyState title="材料版本加载失败" action={<Button onClick={() => void sources.refetch()}>重试</Button>} />
        : !sources.data?.items.length ? <EmptyState title="没有已上传材料" description="可先在笔记库创建正文/照片材料，或由 Android 上传含录音版本；材料接收后请前往“笔记处理”。" action={<Button size="sm" variant="secondary" onClick={() => { window.location.assign('/native-notes') }}>前往笔记库</Button>} />
          : <><Label htmlFor="note-asr-source">固定材料版本</Label><Select id="note-asr-source" ariaLabel="固定材料版本" value={versionId} disabled={busy || !!intent}
            options={sources.data.items.map((s) => ({ value: s.versionId, label: `${s.title || '未命名笔记'} · ${formatTime(s.createdAt)}${s.isCurrent ? ' · 当前版' : ' · 历史版'}${s.hasConflict ? ' · 冲突保全' : ''}` }))}
            onValueChange={(value) => { setVersionId(value); setApproved('') }} />
            {source && <p className="text-xs text-text-3">{source.recordings} 次录音 · 有效录音 {time(source.totalSamples, source.sampleRate)} · 暂停不计时。全部原录音保留。</p>}</>}
      {versionId && versionTasks.length > 0 && <div className="space-y-2 rounded-ctl border border-border p-3">
        <p className="text-xs font-medium text-text-2">该版本已有 {versionTasks.length} 条转写记录，历史任务与结果保留。</p>
        {versionTasks.map((task) => <button key={task.taskId} type="button"
          className="flex w-full flex-wrap items-center justify-between gap-2 rounded-ctl bg-surface px-3 py-2 text-left text-xs" onClick={() => setSelected(task.taskId)}>
          <span>历史任务 {formatTime(task.createdAt)} · {task.completedSegments}/{task.totalSegments} 片
            {!task.isCanonicalInitial && ' · 非当前链头，不自动派发'}</span><State value={task.phase} /></button>)}
        <p className="text-xs text-text-3">同一初始任务会收敛到链头；历史重复的初始任务不会自动派发。显式重处理仍可能产生服务商费用，且不会覆盖历史结果。</p>
      </div>}
      {sources.data && sources.data.total > 20 && <div className="flex gap-2"><Button size="sm" disabled={sourcePage === 0 || busy || !!intent} onClick={() => { setSourcePage((p) => p - 20); setVersionId('') }}>上一页材料</Button>
        <Button size="sm" disabled={sourcePage + 20 >= sources.data.total || busy || !!intent} onClick={() => { setSourcePage((p) => p + 20); setVersionId('') }}>下一页材料</Button></div>}
      <div><Label htmlFor="note-asr-model">长录音ASR模型</Label><Select id="note-asr-model" ariaLabel="长录音ASR模型" value={modelId} disabled={busy || !!intent}
        options={[{ value: '', label: '使用默认ASR模型' }, ...models.filter((m) => m.enabled && m.asrPresetId && m.capabilities.includes('Transcription')).map((m) => ({ value: m.id, label: m.name }))]}
        onValueChange={(value) => { setModelId(value); setApproved(''); setLanguage('auto') }} /></div>
      <div><Label htmlFor="note-asr-language">长录音识别语言</Label><Select id="note-asr-language" ariaLabel="长录音识别语言" value={language} disabled={busy || !!intent || !preset}
        options={(preset?.languages ?? ['auto']).map((value) => ({ value, label: ({ auto: '自动识别', zh: '中文', en: '英语' } as Record<string, string>)[value] ?? value }))}
        onValueChange={(value) => { setLanguage(value); setApproved('') }} /></div>
      {model && preset && <div className="space-y-2 rounded-ctl border border-border p-3 text-xs text-text-2"><p>发送至：{model.name} · {model.model} · {preset.name} v{preset.version}</p><p className="break-all font-mono">{endpoint}</p>
        <p>全部录音按最长一分钟拆分，逐片可能产生服务商费用。配置变化后会停止发送，需重新核对。</p>
        <label className="flex items-start gap-2"><input type="checkbox" className="mt-0.5 size-4 shrink-0 accent-primary" checked={approved === approvalKey} disabled={!ready || busy || !!intent}
          onChange={(event) => setApproved(event.target.checked ? approvalKey : '')} /><span>确认将该固定版本的全部录音发送至上述模型</span></label></div>}
      <div className="flex flex-wrap gap-2"><Button variant="primary" loading={busy} disabled={!ready || approved !== approvalKey || !!intent} onClick={() => void start()}>开始后台转写</Button>
        {intent && <><Button disabled={busy} onClick={() => void reconcileIntent()}>核对已提交任务</Button><Button disabled={busy} variant="secondary" onClick={async () => {
          setBusy(true); try { const task = await aiApi.noteAsrStart(intent); setSelected(task.taskId); setIntent(null); setMessage('原任务已核对保存'); await qc.invalidateQueries({ queryKey: prefix }) }
          catch (error) { setMessage(errorText(error)) } finally { setBusy(false) }
        }}>使用原标识保存</Button></>}</div>
      {message && <p role="alert" className="text-sm text-text-2">{message}</p>}
    </Card>
    <Card className="space-y-3 p-5"><div className="flex items-center justify-between gap-3"><h2 className="text-sm font-semibold text-text-1">已保存的转写任务</h2><Button size="sm" variant="ghost" onClick={() => void qc.invalidateQueries({ queryKey: prefix })}>刷新任务</Button></div>
      {tasks.isPending ? <Skeleton className="h-20" /> : tasks.isError ? <p role="alert">任务加载失败，请刷新核对。</p> : !tasks.data?.length ? <p className="text-sm text-text-3">还没有转写任务。</p>
        : <div className="space-y-2">{tasks.data.map((task) => <button key={task.taskId} type="button" className="flex w-full flex-wrap items-center justify-between gap-2 rounded-ctl border border-border p-3 text-left text-sm" onClick={() => setSelected(task.taskId)}>
          <span>{formatTime(task.createdAt)} · {task.completedSegments}/{task.totalSegments} 片
            {!task.isCanonicalInitial && ' · 非当前链头'}</span><State value={task.phase} /></button>)}</div>}
    </Card>
    {selected && <TaskDetail key={selected} id={selected} userId={userId} serverBinding={canonicalServerBinding()} prefix={prefix} showDetail={showDetail} />}
  </div>
}

export function TaskDetail({ id, userId, serverBinding, prefix, showDetail, showVersionDetails = true }: {
  id: string
  userId: string
  serverBinding: string
  prefix: string[]
  showDetail?: (id: string) => void
  showVersionDetails?: boolean
}) {
  const qc = useQueryClient(), [selected, setSelected] = useState<number[]>([]), [approved, setApproved] = useState(''), [busy, setBusy] = useState(false), [message, setMessage] = useState('')
  const [playback, setPlayback] = useState<{ segment: NoteAsrSegment; recordingNumber: number; requestKey: number; startSamples?: number } | null>(null)
  const task = useQuery({ queryKey: [...prefix, id], queryFn: ({ signal }) => aiApi.noteAsrTask(id, signal), refetchInterval: 5000 })
  const transcriptHistory = useQuery({
    queryKey: [...prefix, id, 'transcript-history'],
    queryFn: ({ signal }) => aiApi.noteAsrTranscriptHistory(id, signal),
    refetchInterval: 5000,
  })
  const historyOperation = useRef<{ redo: boolean; operationId: string; revision: string } | null>(null)
  const segmentQueryKey = [...prefix, id, 'segments']
  const segments = useInfiniteQuery({
    queryKey: segmentQueryKey,
    queryFn: ({ pageParam, signal }) => aiApi.noteAsrSegments(id, pageParam, signal),
    initialPageParam: 0,
    getNextPageParam: (lastPage) => {
      const nextOffset = lastPage.offset + lastPage.items.length
      return nextOffset < lastPage.total ? nextOffset : undefined
    },
    refetchInterval: 5000,
  })
  const displayedSegments = mergeSegments(...(segments.data?.pages.map((page) => page.items) ?? []))
  const recordings = groupSegmentsByRecording(displayedSegments)
  const selectedSegments = displayedSegments.filter((segment) => selected.includes(segment.index))
  const selectedSegmentsAreRetryable = selectedSegments.length === selected.length
    && selectedSegments.every(canRetrySegment)
  const selectedState = selectedSegments
    .map((segment) => `${segment.index}:${segment.status}:${segment.attempts.length}`)
    .join(',')
  const approvalKey = `${task.data?.revision}/${selected.join(',')}/${selectedState}`
  async function change(action: (task: NoteAsrTask) => Promise<NoteAsrTask>) {
    if (!task.data || busy) return
    setBusy(true); setMessage('')
    try { await action(task.data); setSelected([]); setApproved(''); await qc.invalidateQueries({ queryKey: prefix }) }
    catch (error) { setApproved(''); setMessage((showVersionDetails ? errorText(error) : '操作状态未确认，请刷新核对') + '。请先刷新核对，恢复操作不会自动重发。') }
    finally { setBusy(false) }
  }
  async function changeTranscriptHistory(redo: boolean) {
    const history = transcriptHistory.data
    if (!history || busy) return
    const pending = historyOperation.current
    if (pending && pending.redo !== redo) {
      setMessage('上次文字历史操作回执未确认，请先重试同一操作。')
      return
    }
    const operation = pending && pending.redo === redo
      ? pending
      : { redo, operationId: createAiRequestId(), revision: history.revision }
    historyOperation.current = operation
    setBusy(true)
    setMessage('')
    try {
      const body = { operationId: operation.operationId, expectedUserId: userId,
        expectedHistoryRevision: operation.revision }
      if (redo) await aiApi.noteAsrRedoTranscript(id, body)
      else await aiApi.noteAsrUndoTranscript(id, body)
      historyOperation.current = null
      await qc.invalidateQueries({ queryKey: prefix })
    } catch (error) {
      if (error instanceof ApiError && error.status >= 400 && error.status < 500) {
        historyOperation.current = null
        setMessage(errorText(error) + '。文字历史已刷新，请核对后继续。')
        await qc.invalidateQueries({ queryKey: prefix })
      } else {
        setMessage(errorText(error) + '。请刷新核对文字历史状态。')
      }
    } finally {
      setBusy(false)
    }
  }
  async function loadMoreSegments() {
    if (!segments.hasNextPage || segments.isFetchingNextPage) return
    setMessage('')
    try {
      const result = await segments.fetchNextPage({ cancelRefetch: false })
      if (result.isFetchNextPageError) {
        setMessage((showVersionDetails ? errorText(result.error) : '转写暂时无法读取') + '。请重试加载，页面不会重新发送转写任务。')
        return
      }
      const page = result.data?.pages.at(-1)
      if (page && !page.items.length && displayedSegments.length < page.total) {
        qc.setQueryData<InfiniteData<NoteAsrSegments, number>>(segmentQueryKey, (current) => current
          ? { pages: current.pages.slice(0, -1), pageParams: current.pageParams.slice(0, -1) }
          : current)
        setMessage('后续转写暂时无法读取，请重试加载。')
      }
    } catch (error) {
      setMessage((showVersionDetails ? errorText(error) : '转写暂时无法读取') + '。请重试加载，页面不会重新发送转写任务。')
    }
  }
  return <Card className="space-y-4 p-5"><h2 className="text-sm font-semibold text-text-1">录音转写结果与恢复</h2>
    {!task.data ? task.isError ? <p role="alert">任务读取失败，请刷新核对。</p> : <Skeleton className="h-20" /> : <>
      <div className="flex flex-wrap items-center justify-between gap-2"><State value={task.data.phase} showVersionDetails={showVersionDetails} /><span className="text-xs text-text-3">{task.data.completedSegments}/{task.data.totalSegments} 片{Boolean(task.data.noContentSegments) && <> · {task.data.noContentSegments} 片无内容</>} · 已覆盖 {time(task.data.completedSamples, task.data.sampleRate)} / {time(task.data.totalSamples, task.data.sampleRate)}</span></div>
      <progress aria-label="转写覆盖进度" className="h-2 w-full accent-primary" max={task.data.totalSamples} value={task.data.completedSamples} />
      <div className="flex flex-wrap items-center gap-2" aria-label="转写文字编辑历史">
        <Button size="sm" variant="secondary" disabled={busy || !transcriptHistory.data?.canUndo}
          onClick={() => void changeTranscriptHistory(false)}>撤销文字修改</Button>
        <Button size="sm" variant="secondary" disabled={busy || !transcriptHistory.data?.canRedo}
          onClick={() => void changeTranscriptHistory(true)}>重做文字修改</Button>
        {transcriptHistory.isError && <span role="alert" className="text-xs text-text-2">文字编辑历史暂不可读</span>}
      </div>
      {!task.data.backgroundProcessingAvailable && <p role="status" className="text-sm text-text-2">服务器未启用后台调度，任务已保存；启用后才会继续处理。</p>}
      <p className="text-xs text-text-3">{task.data.destination ? '本任务使用已确认的云端目标' : '本机排队转写 · 未发送云端'}</p>
      {task.data.destination && showVersionDetails && <details className="text-xs text-text-3"><summary className="cursor-pointer">处理详情：服务地址</summary><p className="mt-1 break-all font-mono">{task.data.destination.endpoint}</p></details>}
      <p className="text-xs text-text-3">停止后不再发送下一片，当前已发送分片会先核对结果。未知结果不会自动重试。</p>
      {!task.data.stopRequested && task.data.phase !== 'Succeeded' && <Button size="sm" variant="secondary" disabled={busy} onClick={() => void change(() => aiApi.noteAsrStop(id))}>停止后续转写</Button>}
      {segments.isError && <div className="flex flex-wrap items-center gap-2"><p role="alert">转写结果加载失败，请刷新核对。</p><Button size="sm" variant="secondary" onClick={() => void segments.refetch()}>重试加载转写</Button></div>}
      <div className="space-y-4">{recordings.map((recording, recordingIndex) => {
        return <section key={recording.key} aria-label={'录音' + (recordingIndex + 1)} className="space-y-3 rounded-ctl border border-border p-4">
          <h3 className="text-sm font-semibold text-text-1">录音 {recordingIndex + 1}</h3>
          <div aria-label={'录音' + (recordingIndex + 1) + '转写'} className="space-y-3 whitespace-pre-wrap break-words text-sm text-text-1">
            {recording.segments.map((part) => {
              const transcript = part.transcript?.trim() ?? ''
              const sentences = part.sentences ?? []
              const retryable = canRetrySegment(part)
              const selectedForRetry = selected.includes(part.index)
              const latestAttemptError = part.attempts.at(-1)?.errorMessage?.trim()
              const recoveryReason = showVersionDetails && latestAttemptError
                ? latestAttemptError
                : recoveryReasons[part.status] ?? '本段尚未完成，结果需要核对。'
              const toggleRetrySelection = () => {
                setSelected((current) => current.includes(part.index)
                  ? current.filter((index) => index !== part.index)
                  : [...current, part.index])
                setApproved('')
              }
              const recordingEnd = part.recordingOffsetSamples + part.samples
              const timelineEnd = part.timelineOffsetSamples + part.samples
              const from = preciseTime(part.recordingOffsetSamples, task.data!.sampleRate)
              const recordingRange = '录音内 ' + time(part.recordingOffsetSamples, task.data!.sampleRate) + '–' + time(recordingEnd, task.data!.sampleRate)
              const timelineRange = '全篇 ' + time(part.timelineOffsetSamples, task.data!.sampleRate) + '–' + time(timelineEnd, task.data!.sampleRate)
              return <div key={part.index} className="space-y-1">
                <div className="flex flex-wrap items-start justify-between gap-2">
                  <p className="text-xs text-text-3">{recordingRange} · {timelineRange}</p>
                  {task.data?.sourceSegmentIndex == null && <NoteAsrSegmentActions task={task.data!} segment={part}
                    userId={userId} serverBinding={serverBinding} recordingNumber={recordingIndex + 1}
                    range={recordingRange} queryPrefix={prefix} showLog={showDetail} />}
                </div>
                {transcript
                  ? sentences.length > 0
                    ? <div className="space-y-1 px-2">{sentences.map((sentence) => {
                      const sentenceSamples = Math.max(part.recordingOffsetSamples,
                        Math.round(sentence.startSeconds * task.data!.sampleRate))
                      const speaker = sentence.hasSpeakerOverride
                        ? sentence.speakerName || '未标注' : sentence.modelSpeaker || '未标注'
                      return <div key={sentence.id} className="flex flex-wrap items-start gap-2 rounded-ctl px-1 py-1 hover:bg-surface">
                        <button type="button" className="min-w-0 flex-1 text-left focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary"
                          aria-label={'播放句子：' + sentence.text + '，约 ' + preciseTime(sentenceSamples, task.data!.sampleRate)}
                          onClick={() => setPlayback((current) => ({ segment: part, recordingNumber: recordingIndex + 1,
                            requestKey: (current?.requestKey ?? 0) + 1, startSamples: sentenceSamples }))}>
                          <span className="mr-2 text-xs text-text-3">≈{preciseTime(sentenceSamples, task.data!.sampleRate)}</span>
                          <span className="mr-2 text-xs text-text-2">{speaker}</span>{sentence.text}
                        </button>
                        {task.data?.sourceSegmentIndex == null && <NoteAsrSegmentActions task={task.data!} segment={part}
                          userId={userId} serverBinding={serverBinding} recordingNumber={recordingIndex + 1}
                          range={recordingRange} queryPrefix={prefix} showLog={showDetail} sentenceId={sentence.id} />}
                      </div>
                    })}</div>
                    : <><button type="button" className="block w-full rounded-ctl px-2 py-1 text-left hover:bg-surface focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary" aria-label={'播放转写片段：' + transcript + '，录音' + (recordingIndex + 1) + '内 ' + from} onClick={() => setPlayback((current) => ({ segment: part, recordingNumber: recordingIndex + 1, requestKey: (current?.requestKey ?? 0) + 1 }))}>{transcript}</button>
                    {part.status !== 'Succeeded' && <div className="flex flex-wrap items-center gap-2 px-2 text-xs text-text-2">
                      <State value={part.status} showVersionDetails={showVersionDetails} />
                      <span>{recoveryReason}</span>
                      {(retryable || selectedForRetry) && <Button size="sm" variant="secondary" disabled={busy} onClick={toggleRetrySelection}>
                        {selectedForRetry ? '取消重试此段' : '重试此段'}
                      </Button>}
                    </div>}
                    {part.status === 'Succeeded' && selectedForRetry && <div className="px-2">
                      <Button size="sm" variant="secondary" disabled={busy} onClick={toggleRetrySelection}>取消重试此段</Button>
                    </div>}
                    </>
                  : <div className="flex flex-wrap items-center gap-2 rounded-ctl bg-surface px-2 py-2">
                    <State value={part.status} showVersionDetails={showVersionDetails} />
                    <span>{part.noContentMarked ? '已人工确认无内容' : part.transcriptManuallyCleared
                      ? '文字已手动清空' : part.status === 'Succeeded' ? '空转写' : '此处转写尚未返回'}</span>
                    {part.status !== 'Succeeded' && !part.noContentMarked && <span className="text-xs text-text-2">{recoveryReason}</span>}
                    <Button size="sm" variant="secondary" onClick={() => setPlayback((current) => ({ segment: part, recordingNumber: recordingIndex + 1, requestKey: (current?.requestKey ?? 0) + 1 }))}>试听原音频 · {time(part.recordingOffsetSamples, task.data!.sampleRate)}</Button>
                    {(retryable || selectedForRetry) && <Button size="sm" variant="secondary" disabled={busy} onClick={toggleRetrySelection}>
                      {selectedForRetry ? '取消重试此段' : '重试此段'}
                    </Button>}
                  </div>}
              </div>
            })}
            {!recording.segments.length && <p className="text-sm text-text-3">暂无转写结果。</p>}
          </div>
          <details className="text-xs text-text-3"><summary className="cursor-pointer">分片处理详情</summary><div className="mt-2 space-y-3">
            {recording.segments.map((part) => {
              return <div key={part.index} className="space-y-2 rounded-ctl bg-surface p-3">
                <div className="flex flex-wrap items-center justify-between gap-2"><span className="text-sm">第 {part.index + 1} 片 · {time(part.timelineOffsetSamples)}–{time(part.timelineOffsetSamples + part.samples)}</span><State value={part.status} showVersionDetails={showVersionDetails} /></div>
                <p>{showVersionDetails ? '第 ' + part.recordingSegment + ' 段 · 原始分块 ' + part.chunkIndex : '本段录音'} · {part.attempts.length} 次记录</p>
                {part.attempts.map((attempt, index) => <div key={attempt.requestId + '/' + index} className="flex flex-wrap items-center gap-2 text-xs text-text-3"><span>第 {index + 1} 次 · {stateLabel(attempt.status, showVersionDetails)}{attempt.errorMessage ? ' · ' + (showVersionDetails ? attempt.errorMessage : '处理记录需核对') : ''}</span>
                  {attempt.logId && showDetail && <Button size="sm" variant="ghost" onClick={() => showDetail(attempt.logId!)}>查看分片调用记录</Button>}</div>)}
                {part.sentenceTimelineIssue && <p>句级定位回退：{part.sentenceTimelineIssue}</p>}
                {part.sentenceTimelineHasGaps && <p>模型估算句级时间存在间隙。</p>}
                {part.sentenceTimelineHasOverlaps && <p>模型估算句级时间存在重叠。</p>}
                {part.pendingSentenceTimelineIssue && <p>新结果句级定位回退：{part.pendingSentenceTimelineIssue}</p>}
                {part.pendingSentenceTimelineHasGaps && <p>新结果模型估算句级时间存在间隙。</p>}
                {part.pendingSentenceTimelineHasOverlaps && <p>新结果模型估算句级时间存在重叠。</p>}
              </div>
            })}
          </div></details>
        </section>
      })}</div>
      {task.data && playback && <NoteAsrRecordingPlayer key={playback.requestKey} task={task.data} segment={playback.segment}
        recordingNumber={playback.recordingNumber} serverBinding={serverBinding} requestKey={playback.requestKey}
        startSamples={playback.startSamples} showVersionDetails={showVersionDetails} onClose={() => setPlayback(null)} />}
      {segments.hasNextPage && <div className="space-y-2">
        <p className="text-xs text-text-3">还有转写内容未显示。继续加载后，会自动合并到对应录音。</p>
        <Button size="sm" variant="secondary" disabled={segments.isFetchingNextPage} onClick={() => void loadMoreSegments()}>{segments.isFetchingNextPage ? '正在加载转写…' : '加载更多转写'}</Button>
      </div>}
      {selected.length > 0 && <div className="space-y-3 rounded-ctl border border-border p-3"><p className="break-all text-xs text-text-2">
        {task.data.destination
          ? showVersionDetails
            ? `恢复 ${selected.length} 片，仍发送至：${task.data.destination.endpoint} · ${task.data.destination.presetId} v${task.data.destination.presetVersion}。原调用记录和成功转写保留。`
            : `恢复 ${selected.length} 片，仍发送至已确认的云端目标。原调用记录和成功转写保留。`
          : `恢复 ${selected.length} 片，仍在本机执行；不需要云端凭据，本机不可用时只排队。原调用记录和成功转写保留。`}
      </p>
        {!selectedSegmentsAreRetryable && <p role="status" className="text-xs text-text-2">所选片段状态已变化，请刷新核对后重新选择。</p>}
        <label className="flex items-start gap-2 text-xs text-text-2"><input type="checkbox" aria-label="确认分片恢复和可能重复计费" checked={approved === approvalKey} onChange={(event) => setApproved(event.target.checked ? approvalKey : '')} /><span>已核对原目标和记录，确认恢复，理解未知结果的重试可能重复计费</span></label>
        <Button disabled={busy || approved !== approvalKey || !selectedSegmentsAreRetryable} onClick={() => void change((value) => aiApi.noteAsrRetry(id, { retryId: createAiRequestId(), expectedUserId: userId, expectedRevision: value.revision,
          segmentIndexes: selected, consent: value.destination ?? null, acknowledgePossibleDuplicateCharge: true }))}>恢复所选分片</Button></div>}
      <details className="text-xs text-text-3"><summary className="cursor-pointer">高级选项：重处理与历史</summary><div className="mt-3"><NoteAsrReprocessPanel task={task.data} userId={userId} serverBinding={serverBinding} showVersionDetails={showVersionDetails} /></div></details>
      {message && <p role="alert" className="text-sm text-text-2">{message}</p>}
    </>}
  </Card>
}
