import { useId, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Button, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, Label, Select, Textarea } from '@/components/ui'
import { aiApi, type NoteAsrRetry, type NoteAsrSegments, type NoteAsrTask } from './api'
import { createAiRequestId } from './request-id'
import { actualCloudRoute } from './route-config-adapter'

type Segment = NoteAsrSegments['items'][number]
type Action = 'retry' | 'mark' | 'restore' | 'edit' | 'compare' | 'details'
const titles = {
  retry: '重新转写此段', mark: '标为无内容', restore: '撤销无内容标记',
  edit: '编辑转写', compare: '核对新转写', details: '重转处理详情',
}
const statuses: Record<string, string> = {
  Queued: '等待处理', Running: '重新转写中', Unknown: '结果待核对', Succeeded: '重转完成',
  Failed: '重转失败', Blocked: '未发送', Cancelled: '已取消', Incomplete: '结果未完整确认',
}

export function NoteAsrSegmentActions({ task, segment, userId, serverBinding, recordingNumber, range, queryPrefix, showLog }: {
  task: NoteAsrTask
  segment: Segment
  userId: string
  serverBinding: string
  recordingNumber: number
  range: string
  queryPrefix: string[]
  showLog?: (id: string) => void
}) {
  const [action, setAction] = useState<Action | null>(null)
  const status = segment.retranscriptionStatus ?? ''
  const working = status === 'Queued' || status === 'Running' || status === 'Unknown'
  const hasPending = segment.pendingTranscript != null
  const canRetranscribe = (segment.status === 'Succeeded' || segment.awaitingExplicitRetranscription)
    && !working && !hasPending && !segment.noContentMarked
  const retryId = segment.retranscriptionTaskId

  return <div className="flex flex-wrap items-center justify-end gap-2 text-xs text-text-2">
    {status && !segment.noContentMarked && <span role="status">{statuses[status] ?? '重转结果待核对'}</span>}
    {hasPending && !segment.noContentMarked && <Button size="sm" variant="secondary" onClick={() => setAction('compare')}>{titles.compare}</Button>}
    <details className="relative">
      <summary className="cursor-pointer rounded-ctl px-2 py-1" aria-label={'片段 ' + (segment.index + 1) + ' 操作'}>…</summary>
      <div className="absolute right-0 z-10 flex w-max max-w-56 flex-col rounded-ctl border border-border bg-surface p-1 shadow-lg">
        {segment.noContentMarked
          ? <Button size="sm" variant="ghost" onClick={() => setAction('restore')}>{titles.restore}</Button>
          : <>
              <Button size="sm" variant="ghost" disabled={!canRetranscribe} onClick={() => setAction('retry')}>{titles.retry}</Button>
              {segment.status === 'Succeeded' && <Button size="sm" variant="ghost" onClick={() => setAction('edit')}>{titles.edit}</Button>}
              <Button size="sm" variant="ghost" onClick={() => setAction('mark')}>{titles.mark}</Button>
            </>}
        {retryId && <Button size="sm" variant="ghost" onClick={() => setAction('details')}>{titles.details}</Button>}
      </div>
    </details>
    {action && <SegmentDialog action={action} close={() => setAction(null)} task={task} segment={segment}
      userId={userId} serverBinding={serverBinding} recordingNumber={recordingNumber} range={range}
      queryPrefix={queryPrefix} showLog={showLog} />}
  </div>
}

function SegmentDialog({ action, close, task, segment, userId, serverBinding, recordingNumber, range, queryPrefix, showLog }: {
  action: Action
  close: () => void
  task: NoteAsrTask
  segment: Segment
  userId: string
  serverBinding: string
  recordingNumber: number
  range: string
  queryPrefix: string[]
  showLog?: (id: string) => void
}) {
  const qc = useQueryClient()
  const field = useId()
  const originalModel = segment.adoptedDestination ?? task.destination
  const originalRoute = segment.adoptedRoute ?? task.route
  const [modelId, setModelId] = useState(originalModel?.modelId ?? 'local')
  const [mode, setMode] = useState(segment.adoptedExecutionMode ?? task.executionMode ?? 'realtime')
  const [transcript, setTranscript] = useState(segment.transcript ?? '')
  const [operationId] = useState(createAiRequestId)
  const [retryBody, setRetryBody] = useState<NoteAsrRetry | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [requestFailed, setRequestFailed] = useState(false)
  const config = useQuery({
    queryKey: ['ai', userId, serverBinding, 'asr-route-config'], enabled: action === 'retry',
    queryFn: ({ signal }) => aiApi.asrRouteConfig(signal),
  })
  const destinations = useQuery({
    queryKey: ['ai', userId, serverBinding, 'note-asr-destinations'], enabled: action === 'retry',
    queryFn: ({ signal }) => aiApi.noteAsrDestinations(signal),
  })
  const detail = useQuery({
    queryKey: [...queryPrefix, segment.retranscriptionTaskId, 'segments', 0],
    enabled: action === 'details' && Boolean(segment.retranscriptionTaskId),
    queryFn: ({ signal }) => aiApi.noteAsrSegments(segment.retranscriptionTaskId!, 0, signal),
    refetchInterval: 5000,
  })
  const destination = destinations.data?.items.find((item) => item.modelId === modelId)
  const local = modelId === 'local'
  const canBatch = destination?.presetId === 'mimo-multimodal'
    && ['mimo-v2.6-pro', 'mimo-v2.6-flash'].includes(destination.model)
  const executionMode = mode === 'batch' && canBatch ? 'batch' : 'realtime'
  const canRetry = Boolean(config.data && (local ? config.data.localModelId : destination))
  const base = { operationId, expectedUserId: userId, expectedRevision: task.revision }

  async function submit(choice?: 'current' | 'new') {
    if (busy) return
    setBusy(true)
    setError('')
    try {
      if (action === 'retry') {
        if (!retryBody && (!canRetry || !config.data)) return
        const selectedRoute = local ? 'local' : actualCloudRoute(destination?.presetId)
        const body = retryBody ?? {
          retryId: operationId, expectedUserId: userId, expectedRevision: task.revision,
          segmentIndexes: [segment.index], acknowledgePossibleDuplicateCharge: !local,
          consent: destination ? {
            modelId: destination.modelId, modelRevision: destination.modelRevision,
            endpoint: destination.endpoint, presetId: destination.presetId, presetVersion: destination.presetVersion,
            confirmed: true,
          } : null,
          route: config.data ? {
            route: selectedRoute, configRevision: config.data.revision, consentVersion: config.data.consentVersion,
            confirmed: true, executionMode, batchScopeConfirmed: executionMode === 'batch',
          } : undefined,
        }
        setRetryBody(body)
        await aiApi.noteAsrRetranscribe(task.taskId, segment.index, body)
      } else if (action === 'mark' || action === 'restore') {
        await aiApi.noteAsrSegmentDisposition(task.taskId, segment.index, action === 'restore', base)
      } else if (action === 'edit') {
        await aiApi.noteAsrEditTranscript(task.taskId, segment.index, { ...base, transcript })
      } else if (choice) {
        await aiApi.noteAsrResolveTranscript(task.taskId, segment.index, { ...base, choice })
      }
      close()
    } catch (cause) {
      setRequestFailed(true)
      setError(cause instanceof Error ? cause.message : '操作状态未确认，请刷新核对')
    } finally {
      setBusy(false)
      await qc.invalidateQueries({ queryKey: queryPrefix })
    }
  }

  return <Dialog open onOpenChange={(open) => { if (!open && !busy) close() }}>
    <DialogContent showClose={!busy}>
      <DialogHeader title={titles[action]} description={'录音 ' + recordingNumber + ' · ' + range} />
      <DialogBody className="space-y-3 text-sm text-text-2">
        {action === 'retry' && <>
          <Label htmlFor={field + '-model'}>转写模型</Label>
          <Select id={field + '-model'} value={modelId} disabled={busy || retryBody != null}
            options={[
              ...(config.data?.localModelId || originalRoute === 'local' ? [{ value: 'local', label: '本机 · ' + (config.data?.localModelId ?? '原模型') }] : []),
              ...(destinations.data?.items ?? []).map((item) => ({ value: item.modelId, label: item.displayName })),
            ]} onValueChange={(value) => { setModelId(value); setMode('realtime') }} />
          <Label htmlFor={field + '-mode'}>执行方式</Label>
          <Select id={field + '-mode'} value={executionMode} disabled={busy || retryBody != null}
            options={[{ value: 'realtime', label: '普通调用' }, ...(canBatch ? [{ value: 'batch', label: 'Batch' }] : [])]}
            onValueChange={setMode} />
          {config.isError || destinations.isError ? <p role="alert">无法读取转写设置，请关闭后重试。</p>
            : <p>{local ? '本机只处理这一片。' : '确认后仅将这一片发送至所选模型，可能产生费用。'} 处理期间保留现有文字。</p>}
        </>}
        {action === 'mark' && <p>标记后，该片计入已处理范围。原音频、文字和处理记录会保留。</p>}
        {action === 'restore' && <p>{segment.hasPreviousTranscript ? '撤销后恢复此前的文字。' : '撤销后可试听原音频，并手动发起重转。'}</p>}
        {action === 'edit' && <><Label htmlFor={field}>转写文字</Label><Textarea id={field} value={transcript} disabled={busy}
          onChange={(event) => setTranscript(event.target.value)} /></>}
        {action === 'compare' && <div className="grid gap-3 sm:grid-cols-2">
          <div><h4 className="font-semibold">当前文字</h4><p className="whitespace-pre-wrap break-words">{segment.transcript}</p></div>
          <div><h4 className="font-semibold">新转写</h4><p className="whitespace-pre-wrap break-words">{segment.pendingTranscript}</p></div>
        </div>}
        {action === 'details' && <>
          <p>{statuses[segment.retranscriptionStatus ?? ''] ?? '结果待核对'}</p>
          {segment.retranscriptionError && <p>{segment.retranscriptionError}</p>}
          {detail.isError && <p role="alert">处理记录暂时无法读取。</p>}
          {detail.data?.items[0]?.attempts.map((attempt, index) => <div key={attempt.requestId + '/' + index}>
            <span>{statuses[attempt.status] ?? attempt.status}{attempt.errorMessage && ' · ' + attempt.errorMessage}</span>
            {attempt.logId && showLog && <Button size="sm" variant="ghost" onClick={() => showLog(attempt.logId!)}>查看调用记录</Button>}
          </div>)}
        </>}
        {error && <p role="alert">{error}</p>}
      </DialogBody>
      <DialogFooter>
        <Button variant="secondary" disabled={busy} onClick={close}>{action === 'details' ? '关闭' : '取消'}</Button>
        {action === 'compare' && <>
          <Button variant="secondary" disabled={busy || requestFailed} onClick={() => void submit('current')}>保留当前文字</Button>
          <Button disabled={busy || requestFailed} onClick={() => void submit('new')}>采用新转写</Button>
        </>}
        {action !== 'compare' && action !== 'details' && <Button loading={busy}
          disabled={action === 'retry' ? !retryBody && !canRetry : requestFailed} onClick={() => void submit()}>
          {action === 'edit' ? '保存文字' : titles[action]}
        </Button>}
      </DialogFooter>
    </DialogContent>
  </Dialog>
}
