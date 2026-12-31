import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError } from '@/api/client'
import { Button, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, Label, Select, Textarea } from '@/components/ui'
import { aiApi, type NoteAsrRetry, type NoteAsrSegment, type NoteAsrTask } from './api'
import { createAiRequestId } from './request-id'
import { actualCloudRoute } from './route-config-adapter'

type Action = 'retry' | 'mark' | 'restore' | 'edit' | 'compare' | 'details' | 'speaker'
const titles = {
  retry: '重新转写此段', mark: '标为无内容', restore: '撤销无内容标记',
  edit: '编辑转写', compare: '核对新转写', details: '重转处理详情', speaker: '设置说话人',
}
const statuses: Record<string, string> = {
  Queued: '等待处理', Running: '重新转写中', Unknown: '结果待核对', Succeeded: '重转完成',
  Failed: '重转失败', Blocked: '未发送', Cancelled: '已取消', Incomplete: '结果未完整确认',
}
type SpeakerOperationRequest = {
  operationId: string
  expectedUserId: string
  expectedRevision: string
  expectedSpeakerRevision: string
}

export function NoteAsrSegmentActions({ task, segment, userId, serverBinding, recordingNumber, range, queryPrefix, showLog, sentenceId }: {
  task: NoteAsrTask
  segment: NoteAsrSegment
  userId: string
  serverBinding: string
  recordingNumber: number
  range: string
  queryPrefix: string[]
  showLog?: (id: string) => void
  sentenceId?: string
}) {
  const [action, setAction] = useState<Action | null>(null)
  const status = segment.retranscriptionStatus ?? ''
  const working = status === 'Queued' || status === 'Running' || status === 'Unknown'
  const hasPending = segment.pendingTranscript != null
  const canRetranscribe = !sentenceId && (segment.status === 'Succeeded' || segment.awaitingExplicitRetranscription)
    && !working && !hasPending && !segment.noContentMarked

  return <div className="flex flex-wrap items-center justify-end gap-2 text-xs text-text-2">
    {sentenceId ? <Button size="sm" variant="ghost" onClick={() => setAction('speaker')}>说话人</Button> : <>
      {status && !segment.noContentMarked && <span role="status">{statuses[status] ?? '重转结果待核对'}</span>}
      {hasPending && !segment.noContentMarked && <Button size="sm" variant="secondary" onClick={() => setAction('compare')}>{titles.compare}</Button>}
    </>}
    <details className="relative">
      <summary className="cursor-pointer rounded-ctl px-2 py-1" aria-label={'片段 ' + (segment.index + 1) + ' 操作'}>…</summary>
      <div className="absolute right-0 z-10 flex w-max max-w-56 flex-col rounded-ctl border border-border bg-surface p-1 shadow-lg">
        {sentenceId ? <>
          <Button size="sm" variant="ghost" onClick={() => setAction('edit')}>修改此句</Button>
          <Button size="sm" variant="ghost" onClick={() => setAction('speaker')}>{titles.speaker}</Button>
        </> : segment.noContentMarked ? <Button size="sm" variant="ghost" onClick={() => setAction('restore')}>{titles.restore}</Button> : <>
          <Button size="sm" variant="ghost" disabled={!canRetranscribe} onClick={() => setAction('retry')}>{titles.retry}</Button>
          {(segment.status === 'Succeeded' || segment.transcript != null) &&
            <Button size="sm" variant="ghost" onClick={() => setAction('edit')}>{titles.edit}</Button>}
          <Button size="sm" variant="ghost" onClick={() => setAction('mark')}>{titles.mark}</Button>
        </>}
        {(segment.retranscriptionTaskId || segment.sentenceTimelineIssue ||
          segment.sentenceTimelineHasGaps || segment.sentenceTimelineHasOverlaps ||
          segment.pendingSentenceTimelineIssue || segment.pendingSentenceTimelineHasGaps ||
          segment.pendingSentenceTimelineHasOverlaps) && !sentenceId &&
          <Button size="sm" variant="ghost" onClick={() => setAction('details')}>{titles.details}</Button>}
      </div>
    </details>
    {action && <SegmentDialog action={action} close={() => setAction(null)} task={task} segment={segment}
      userId={userId} serverBinding={serverBinding} recordingNumber={recordingNumber} range={range}
      queryPrefix={queryPrefix} showLog={showLog} sentenceId={sentenceId} />}
  </div>
}

function SegmentDialog({ action, close, task, segment, userId, serverBinding, recordingNumber, range, queryPrefix, showLog, sentenceId }: {
  action: Action
  close: () => void
  task: NoteAsrTask
  segment: NoteAsrSegment
  userId: string
  serverBinding: string
  recordingNumber: number
  range: string
  queryPrefix: string[]
  showLog?: (id: string) => void
  sentenceId?: string
}) {
  const qc = useQueryClient()
  const field = useId()
  const sentence = sentenceId ? segment.sentences?.find((item) => item.id === sentenceId) : undefined
  const originalModel = segment.adoptedDestination ?? task.destination
  const originalRoute = segment.adoptedRoute ?? task.route
  const [modelId, setModelId] = useState(originalModel?.modelId ?? 'local')
  const [mode, setMode] = useState(segment.adoptedExecutionMode ?? task.executionMode ?? 'realtime')
  const draftKey = 'pim-note-asr-draft:' + serverBinding + ':' + task.taskId + ':' + segment.index + ':' +
    (segment.transcriptResultIdentity ?? 'unbound') + ':' + (sentenceId ?? 'whole')
  const initialText = sentence?.text ?? segment.transcript ?? ''
  const [editSessionId] = useState(createAiRequestId)
  const [beginOperationId, setBeginOperationId] = useState(createAiRequestId)
  const [endOperationId] = useState(createAiRequestId)
  const [transcript, setTranscript] = useState(() => {
    try { return localStorage.getItem(draftKey) ?? initialText } catch { return initialText }
  })
  const transcriptRef = useRef(transcript)
  transcriptRef.current = transcript
  const [operationId] = useState(createAiRequestId)
  const [retryBody, setRetryBody] = useState<NoteAsrRetry | null>(null)
  const [busy, setBusy] = useState(false)
  const [finishingEdit, setFinishingEdit] = useState(false)
  const [editSessionReady, setEditSessionReady] = useState(false)
  const [error, setError] = useState('')
  const [statusMessage, setStatusMessage] = useState('')
  const [composing, setComposing] = useState(false)
  const [requestFailed, setRequestFailed] = useState(false)
  const [speakerId, setSpeakerId] = useState(() => sentence?.hasSpeakerOverride
    ? sentence.speakerId ?? '__none__' : '__model__')
  const [speakerName, setSpeakerName] = useState('')
  const [applyMatching, setApplyMatching] = useState(false)
  const [renameId, setRenameId] = useState('')
  const [renameName, setRenameName] = useState('')
  const [mergeFrom, setMergeFrom] = useState('')
  const [mergeTo, setMergeTo] = useState('')
  const latestTask = useRef(task)
  const savedText = useRef(initialText)
  const editSessionReadyRef = useRef(false)
  const failedSave = useRef<{ text: string; operationId: string; outcomeUnknown: boolean } | null>(null)
  const speakerOperations = useRef(new Map<string, SpeakerOperationRequest>())
  const taskOperationQueue = useRef<Promise<void>>(Promise.resolve())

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
  const speakerRoster = useQuery({
    queryKey: [...queryPrefix, 'speakers'], enabled: action === 'speaker',
    queryFn: ({ signal }) => aiApi.noteAsrSpeakers(task.taskId, signal),
  })
  useEffect(() => { latestTask.current = task }, [task])
  const destination = destinations.data?.items.find((item) => item.modelId === modelId)
  const local = modelId === 'local'
  const canBatch = destination?.presetId === 'mimo-multimodal'
    && ['mimo-v2.6-pro', 'mimo-v2.6-flash'].includes(destination.model)
  const executionMode = mode === 'batch' && canBatch ? 'batch' : 'realtime'
  const canRetry = Boolean(config.data && (local ? config.data.localModelId : destination))
  const base = () => ({ operationId: createAiRequestId(), expectedUserId: userId, expectedRevision: latestTask.current.revision })
  const queueTaskOperation = useCallback(<T,>(operation: () => Promise<T>) => {
    const next = taskOperationQueue.current.then(operation, operation)
    taskOperationQueue.current = next.then(() => undefined, () => undefined)
    return next
  }, [])
  const runSpeakerOperation = async <T,>(signature: string, send: (request: SpeakerOperationRequest) => Promise<T>) =>
    queueTaskOperation(async () => {
      let request = speakerOperations.current.get(signature)
      if (!request) {
        const speakerRevision = speakerRoster.data?.revision
        if (!speakerRevision) throw new Error('说话人名册尚未加载，请稍候重试')
        request = {
          operationId: createAiRequestId(),
          expectedUserId: userId,
          expectedRevision: latestTask.current.revision,
          expectedSpeakerRevision: speakerRevision,
        }
        speakerOperations.current.set(signature, request)
      }
      try {
        const updated = await send(request)
        speakerOperations.current.delete(signature)
        return updated
      } catch (cause) {
        if (cause instanceof ApiError && cause.status >= 400 && cause.status < 500) {
          speakerOperations.current.delete(signature)
          throw cause
        }
        try {
          const updated = await send(request)
          speakerOperations.current.delete(signature)
          return updated
        } catch (retryCause) {
          if (retryCause instanceof ApiError && retryCause.status >= 400 && retryCause.status < 500)
            speakerOperations.current.delete(signature)
          throw retryCause
        }
      }
    })
  const mutateWithLatestRevision = useCallback(async <T,>(id: string,
    operation: (body: { operationId: string; expectedUserId: string; expectedRevision: string }) => Promise<T>) => {
    const body = {
      operationId: id, expectedUserId: userId, expectedRevision: latestTask.current.revision,
    }
    try {
      return await operation(body)
    } catch (cause) {
      if (!(cause instanceof ApiError) || (cause.status !== 0 && cause.status < 500)) throw cause
      // Replaying the same operation id and revision verifies an unknown receipt without
      // applying an old draft on top of another device's newer transcript.
      return operation(body)
    }
  }, [userId])

  const startEditing = useCallback(async () => {
    setBusy(true)
    setError('')
    setStatusMessage('正在打开转写编辑…')
    try {
      const updated = await queueTaskOperation(() => mutateWithLatestRevision(beginOperationId, (body) =>
        aiApi.noteAsrBeginTranscriptEdit(task.taskId, segment.index, { ...body, sessionId: editSessionId })))
      latestTask.current = updated
      editSessionReadyRef.current = true
      setEditSessionReady(true)
      setStatusMessage('编辑会话已连接')
      return true
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : '无法连接转写编辑会话')
      setStatusMessage('编辑会话未连接，草稿仍保留')
      return false
    } finally {
      setBusy(false)
    }
  }, [beginOperationId, editSessionId, mutateWithLatestRevision, queueTaskOperation, segment.index, task.taskId])

  const renewEditingSession = useCallback(async () => queueTaskOperation(async () => {
    if (!editSessionReadyRef.current) return false
    try {
      latestTask.current = await aiApi.noteAsrRenewTranscriptEdit(task.taskId, segment.index, editSessionId)
      setStatusMessage('编辑会话已续期')
      return true
    } catch (cause) {
      if (!(cause instanceof ApiError) || (cause.status !== 0 && cause.status < 500)) throw cause
      latestTask.current = await aiApi.noteAsrRenewTranscriptEdit(task.taskId, segment.index, editSessionId)
      setStatusMessage('编辑会话已续期')
      return true
    }
  }), [editSessionId, queueTaskOperation, segment.index, task.taskId])

  const persistTranscript = useCallback(async (value: string, retryOperationId?: string) => {
    const operationId = retryOperationId ?? (failedSave.current?.text === value
      ? failedSave.current.operationId : createAiRequestId())
    return queueTaskOperation(async () => {
      const send = async (text: string, id: string) => {
        if (text === savedText.current) return true
        if (!editSessionReadyRef.current && failedSave.current?.operationId !== id) return false
        setBusy(true)
        setError('')
        setStatusMessage('正在同步文字…')
        setRequestFailed(false)
        try {
          const updated = await mutateWithLatestRevision(id, (body) => sentenceId
            ? aiApi.noteAsrEditSentence(task.taskId, segment.index, sentenceId, {
              ...body, text, editSessionId,
            })
            : aiApi.noteAsrEditTranscript(task.taskId, segment.index, {
              ...body, transcript: text, editSessionId,
            }))
          latestTask.current = updated
          savedText.current = text
          if (failedSave.current?.operationId === id) failedSave.current = null
          if (transcriptRef.current === text) {
            try { localStorage.removeItem(draftKey) } catch { /* 页面缓存不可用时仍以服务器结果为准。 */ }
          }
          setStatusMessage('文字已同步')
          setRequestFailed(false)
          void qc.invalidateQueries({ queryKey: queryPrefix })
          return true
        } catch (cause) {
          const outcomeUnknown = !(cause instanceof ApiError) || cause.status === 0 || cause.status >= 500
          failedSave.current = { text, operationId: id, outcomeUnknown }
          setRequestFailed(true)
          setStatusMessage('保存失败，草稿已保留')
          setError(cause instanceof Error ? cause.message : '操作状态未确认，请刷新核对')
          return false
        } finally {
          setBusy(false)
        }
      }

      const unresolved = failedSave.current
      if (unresolved && unresolved.operationId !== operationId) {
        if (unresolved.outcomeUnknown) {
          if (!await send(unresolved.text, unresolved.operationId)) return false
        } else {
          failedSave.current = null
        }
      }
      return send(value, operationId)
    })
  }, [draftKey, editSessionId, mutateWithLatestRevision, qc, queryPrefix, queueTaskOperation, segment.index, sentenceId, task.taskId])

  const endEditing = useCallback(async () => {
    if (!editSessionReadyRef.current) return true
    setFinishingEdit(true)
    setError('')
    try {
      const updated = await queueTaskOperation(() => mutateWithLatestRevision(endOperationId, (body) =>
        aiApi.noteAsrEndTranscriptEdit(task.taskId, segment.index, { ...body, sessionId: editSessionId })))
      latestTask.current = updated
      editSessionReadyRef.current = false
      setEditSessionReady(false)
      return true
    } catch (cause) {
      if (cause instanceof ApiError && cause.status === 409) {
        editSessionReadyRef.current = false
        setEditSessionReady(false)
        setBeginOperationId(createAiRequestId())
        await qc.invalidateQueries({ queryKey: queryPrefix })
      }
      setError(cause instanceof Error ? cause.message : '编辑会话结束状态未确认')
      setStatusMessage('会话结束未确认，请重试')
      return false
    } finally {
      setFinishingEdit(false)
    }
  }, [editSessionId, endOperationId, mutateWithLatestRevision, qc, queryPrefix, queueTaskOperation, segment.index, task.taskId])

  const retryTranscriptSave = useCallback(async () => {
    const pending = failedSave.current
    if (!pending) return
    const saved = await persistTranscript(pending.text, pending.operationId)
    if (saved && transcriptRef.current !== savedText.current)
      await persistTranscript(transcriptRef.current)
  }, [persistTranscript])

  useEffect(() => {
    if (action !== 'edit') return
    void startEditing()
  }, [action, startEditing])

  useEffect(() => {
    if (action !== 'edit' || !editSessionReady) return
    const renew = () => {
      void renewEditingSession().catch((cause) => {
        if (cause instanceof ApiError && cause.status === 409) {
          editSessionReadyRef.current = false
          setEditSessionReady(false)
          setBeginOperationId(createAiRequestId())
          void qc.invalidateQueries({ queryKey: queryPrefix })
        }
        setError(cause instanceof Error ? cause.message : '编辑会话续期失败')
        setStatusMessage('编辑会话续期失败，输入仍保留')
      })
    }
    const interval = window.setInterval(renew, 5 * 60 * 1000)
    const handleVisibility = () => {
      if (document.visibilityState === 'visible') renew()
    }
    document.addEventListener('visibilitychange', handleVisibility)
    return () => {
      window.clearInterval(interval)
      document.removeEventListener('visibilitychange', handleVisibility)
    }
  }, [action, editSessionReady, qc, queryPrefix, renewEditingSession])

  useEffect(() => {
    if (action !== 'edit' || !editSessionReady || composing || transcript === savedText.current) return
    try { localStorage.setItem(draftKey, transcript) } catch { /* 内存状态仍保留输入。 */ }
    const timer = window.setTimeout(() => { void persistTranscript(transcript) }, 650)
    return () => window.clearTimeout(timer)
  }, [action, composing, draftKey, editSessionReady, persistTranscript, transcript])

  useEffect(() => {
    if (action !== 'edit') return
    const beforeUnload = (event: BeforeUnloadEvent) => {
      if (transcript !== savedText.current || failedSave.current !== null || busy) {
        event.preventDefault()
        event.returnValue = ''
      }
    }
    window.addEventListener('beforeunload', beforeUnload)
    return () => window.removeEventListener('beforeunload', beforeUnload)
  }, [action, busy, transcript])

  const requestClose = useCallback(async () => {
    if (busy) return
    if (action === 'edit' && failedSave.current?.outcomeUnknown) {
      await retryTranscriptSave()
      if (failedSave.current?.outcomeUnknown) {
        setError('保存回执仍未确认，请先重试同步后再关闭。')
        setStatusMessage('保存状态待核对，草稿仍保留')
        return
      }
    }
    if (action === 'edit' && (transcriptRef.current !== savedText.current || failedSave.current !== null) &&
        !window.confirm('还有未同步的文字，确定关闭并放弃本页草稿吗？')) return
    if (action === 'edit' && !await endEditing()) return
    if (action === 'edit') {
      try { localStorage.removeItem(draftKey) } catch { /* 页面缓存不可用时仍以服务器结果为准。 */ }
    }
    close()
  }, [action, busy, close, draftKey, endEditing, retryTranscriptSave])

  async function submit(choice?: 'current' | 'new') {
    if (busy) return
    setBusy(true)
    setError('')
    try {
      if (action === 'retry') {
        if (!retryBody && (!canRetry || !config.data)) return
        const selectedRoute = local ? 'local' : actualCloudRoute(destination?.presetId)
        const body = retryBody ?? {
          retryId: operationId, expectedUserId: userId, expectedRevision: latestTask.current.revision,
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
        const updated = await aiApi.noteAsrRetranscribe(task.taskId, segment.index, body)
        latestTask.current = updated
      } else if (action === 'mark' || action === 'restore') {
        const updated = await aiApi.noteAsrSegmentDisposition(task.taskId, segment.index, action === 'restore', { ...base() })
        latestTask.current = updated
      } else if (action === 'edit') {
        if (failedSave.current) {
          await retryTranscriptSave()
          if (failedSave.current) return
        }
        const saved = await persistTranscript(transcript)
        if (!saved) return
        if (!await endEditing()) return
      } else if (action === 'speaker') {
        if (!sentenceId) return
        const selectedSpeakerId = speakerId === '__none__' || speakerId === '__model__' ||
          speakerId === '__new__' || !speakerId ? null : speakerId
        const selectedName = speakerId === '__new__' ? speakerName.trim() : null
        const signature = JSON.stringify(['assign', sentenceId, selectedSpeakerId, selectedName, applyMatching, speakerId === '__model__'])
        const updated = await runSpeakerOperation(signature, (request) => aiApi.noteAsrAssignSpeaker(
          task.taskId, segment.index, sentenceId, { ...request, speakerId: selectedSpeakerId,
            name: selectedName, applyToMatchingModelSpeaker: applyMatching, restoreModelSpeaker: speakerId === '__model__' }))
        latestTask.current = updated
      } else if (choice) {
        const updated = await aiApi.noteAsrResolveTranscript(task.taskId, segment.index, { ...base(), choice })
        latestTask.current = updated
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

  async function createSpeaker() {
    if (!speakerName.trim() || busy || !speakerRoster.data?.revision) return
    setBusy(true); setError('')
    try {
      const name = speakerName.trim()
      const signature = JSON.stringify(['create', name])
      const updated = await runSpeakerOperation(signature, (request) =>
        aiApi.noteAsrCreateSpeaker(task.taskId, { ...request, name }))
      latestTask.current = updated; setSpeakerName(''); setStatusMessage('说话人已创建')
      await qc.invalidateQueries({ queryKey: queryPrefix })
    } catch (cause) { setError(cause instanceof Error ? cause.message : '说话人创建失败') }
    finally { setBusy(false); await qc.invalidateQueries({ queryKey: queryPrefix }) }
  }

  async function renameSpeaker() {
    if (!renameId || !renameName.trim() || busy || !speakerRoster.data?.revision) return
    setBusy(true); setError('')
    try {
      const name = renameName.trim()
      const signature = JSON.stringify(['rename', renameId, name])
      const updated = await runSpeakerOperation(signature, (request) =>
        aiApi.noteAsrRenameSpeaker(task.taskId, renameId, { ...request, name }))
      latestTask.current = updated; setStatusMessage('说话人名称已更新')
      await qc.invalidateQueries({ queryKey: queryPrefix })
    } catch (cause) { setError(cause instanceof Error ? cause.message : '说话人改名失败') }
    finally { setBusy(false); await qc.invalidateQueries({ queryKey: queryPrefix }) }
  }

  async function mergeSpeakers() {
    if (!mergeFrom || !mergeTo || mergeFrom === mergeTo || busy || !speakerRoster.data?.revision) return
    setBusy(true); setError('')
    try {
      const signature = JSON.stringify(['merge', mergeFrom, mergeTo])
      const updated = await runSpeakerOperation(signature, (request) =>
        aiApi.noteAsrMergeSpeakers(task.taskId, mergeFrom, { ...request, targetSpeakerId: mergeTo }))
      latestTask.current = updated; setStatusMessage('说话人已合并')
      await qc.invalidateQueries({ queryKey: queryPrefix })
    } catch (cause) { setError(cause instanceof Error ? cause.message : '说话人合并失败') }
    finally { setBusy(false); await qc.invalidateQueries({ queryKey: queryPrefix }) }
  }

  const speakers = speakerRoster.data?.items ?? segment.speakers ?? []
  return <Dialog open onOpenChange={(open) => { if (!open) requestClose() }}>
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
        {action === 'edit' && <>
          <Label htmlFor={field}>转写文字{sentenceId ? '（句子）' : ''}</Label>
          <Textarea id={field} value={transcript} disabled={!editSessionReady || finishingEdit}
            onChange={(event) => setTranscript(event.target.value)}
            onCompositionStart={() => setComposing(true)} onCompositionEnd={() => setComposing(false)} />
          <p role="status" className="text-xs text-text-3">{composing ? '中文输入法组字中，暂不保存' : statusMessage || '停止输入约650毫秒后自动保存'}</p>
          {!editSessionReady && !busy && <Button size="sm" variant="secondary" onClick={() => void startEditing()}>重试连接编辑会话</Button>}
          {requestFailed && <Button size="sm" variant="secondary" disabled={!editSessionReady || busy}
            onClick={() => void retryTranscriptSave()}>重试保存</Button>}
        </>}
        {action === 'speaker' && sentence && <>
          {speakerRoster.isLoading && <p role="status">正在读取本篇说话人…</p>}
          {speakerRoster.isError && <p role="alert">本篇说话人暂时无法读取，请重试后再修改归属。</p>}
          <p>模型标记：{sentence.modelSpeaker || '未标注'} · 当前归属：{sentence.hasSpeakerOverride ? sentence.speakerName || '未标注' : sentence.modelSpeaker || '未标注'}</p>
          <Label htmlFor={field + '-speaker'}>归属本篇说话人</Label>
          <Select id={field + '-speaker'} value={speakerId} disabled={busy || !speakerRoster.data?.revision}
            options={[{ value: '__model__', label: '恢复模型标记' }, { value: '__none__', label: '未标注' }, { value: '__new__', label: '新建名称' }, ...speakers.map((item) => ({ value: item.speakerId, label: item.name }))]}
            onValueChange={setSpeakerId} />
          {speakerId === '__new__' && <><Label htmlFor={field + '-name'}>新名称</Label><input id={field + '-name'} className="w-full rounded-ctl border border-border bg-surface px-3 py-2" value={speakerName} onChange={(event) => setSpeakerName(event.target.value)} maxLength={40} /></>}
          <label className="flex items-center gap-2"><input type="checkbox" checked={applyMatching} disabled={!sentence.modelSpeaker} onChange={(event) => setApplyMatching(event.target.checked)} />本次识别中相同的模型标记一起应用</label>
          <details className="rounded-ctl border border-border p-3"><summary className="cursor-pointer">管理本篇说话人</summary>
            <div className="mt-3 space-y-3">
              <p className="text-xs text-text-3">名称调整会更新本篇当前和历史转写中已明确归属的句子。当前覆盖数量显示在说话人列表中。</p>
              <div className="flex gap-2"><input aria-label="新说话人名称" disabled={!speakerRoster.data?.revision} className="min-w-0 flex-1 rounded-ctl border border-border bg-surface px-3 py-2" value={speakerName} onChange={(event) => setSpeakerName(event.target.value)} maxLength={40} /><Button size="sm" disabled={busy || !speakerRoster.data?.revision || !speakerName.trim()} onClick={() => void createSpeaker()}>新建</Button></div>
              <div className="grid gap-2 sm:grid-cols-2"><Select ariaLabel="要改名的说话人" value={renameId} disabled={!speakerRoster.data?.revision} options={[{ value: '', label: '选择改名对象' }, ...speakers.map((item) => ({ value: item.speakerId, label: item.name + '（' + item.sentenceCount + '句）' }))]} onValueChange={setRenameId} /><input aria-label="新的说话人名称" className="min-w-0 rounded-ctl border border-border bg-surface px-3 py-2" value={renameName} onChange={(event) => setRenameName(event.target.value)} maxLength={40} /></div>
              <Button size="sm" variant="secondary" disabled={busy || !speakerRoster.data?.revision || !renameId || !renameName.trim()} onClick={() => void renameSpeaker()}>改名</Button>
              <div className="grid gap-2 sm:grid-cols-2"><Select ariaLabel="要合并的说话人" value={mergeFrom} disabled={!speakerRoster.data?.revision} options={[{ value: '', label: '选择合并来源' }, ...speakers.map((item) => ({ value: item.speakerId, label: item.name }))]} onValueChange={setMergeFrom} /><Select ariaLabel="合并目标说话人" value={mergeTo} disabled={!speakerRoster.data?.revision} options={[{ value: '', label: '选择合并目标' }, ...speakers.map((item) => ({ value: item.speakerId, label: item.name }))]} onValueChange={setMergeTo} /></div>
              <Button size="sm" variant="secondary" disabled={busy || !speakerRoster.data?.revision || !mergeFrom || !mergeTo || mergeFrom === mergeTo} onClick={() => void mergeSpeakers()}>合并说话人</Button>
            </div>
          </details>
        </>}
        {action === 'compare' && <div className="grid gap-3 sm:grid-cols-2">
          <div><h4 className="font-semibold">当前文字和说话人</h4><p className="whitespace-pre-wrap break-words">{segment.transcript}</p>
            {segment.sentences?.map((item) => <p key={item.id} className="text-xs text-text-3">≈{item.startSeconds.toFixed(3)}–{item.endSeconds.toFixed(3)} · {item.speakerName || '未标注'} · {item.text}</p>)}</div>
          <div><h4 className="font-semibold">新转写和模型标记</h4><p className="whitespace-pre-wrap break-words">{segment.pendingTranscript}</p>
            {segment.pendingSentences?.map((item) => <p key={item.id} className="text-xs text-text-3">≈{item.startSeconds.toFixed(3)}–{item.endSeconds.toFixed(3)} · {item.modelSpeaker || '未标注'} · {item.text}</p>)}</div>
        </div>}
        {action === 'details' && <>{segment.retranscriptionStatus &&
          <p>{statuses[segment.retranscriptionStatus] ?? '结果待核对'}</p>}
          {segment.sentenceTimelineIssue && <p>句级定位回退：{segment.sentenceTimelineIssue}</p>}
          {segment.sentenceTimelineHasGaps && <p>模型估算句级时间存在间隙。</p>}
          {segment.sentenceTimelineHasOverlaps && <p>模型估算句级时间存在重叠。</p>}
          {segment.pendingSentenceTimelineIssue && <p>新结果句级定位回退：{segment.pendingSentenceTimelineIssue}</p>}
          {segment.pendingSentenceTimelineHasGaps && <p>新结果模型估算句级时间存在间隙。</p>}
          {segment.pendingSentenceTimelineHasOverlaps && <p>新结果模型估算句级时间存在重叠。</p>}
          {segment.transcriptManuallyCleared && <p>文字已手动清空，仍可试听本片音频。</p>}
          {segment.retranscriptionError && <p>{segment.retranscriptionError}</p>}
          {detail.isError && <p role="alert">处理记录暂时无法读取。</p>}
          {detail.data?.items[0]?.attempts.map((attempt, index) => <div key={attempt.requestId + '/' + index}><span>{statuses[attempt.status] ?? attempt.status}{attempt.errorMessage && ' · ' + attempt.errorMessage}</span>{attempt.logId && showLog && <Button size="sm" variant="ghost" onClick={() => showLog(attempt.logId!)}>查看调用记录</Button>}</div>)}</>}
        {error && <p role="alert">{error}</p>}
      </DialogBody>
      <DialogFooter>
        <Button variant="secondary" disabled={busy} onClick={requestClose}>{action === 'details' ? '关闭' : action === 'edit' ? '完成' : '取消'}</Button>
        {action === 'compare' && <><Button variant="secondary" disabled={busy || requestFailed} onClick={() => void submit('current')}>保留当前文字</Button><Button disabled={busy || requestFailed} onClick={() => void submit('new')}>采用新转写</Button></>}
        {action !== 'compare' && action !== 'details' && action !== 'edit' && action !== 'speaker' && <Button loading={busy} disabled={action === 'retry' ? !retryBody && !canRetry : requestFailed} onClick={() => void submit()}>{titles[action]}</Button>}
        {action === 'edit' && <Button loading={busy} disabled={!editSessionReady || busy} onClick={() => void submit()}>保存并完成</Button>}
        {action === 'speaker' && <Button loading={busy} disabled={!sentence || !speakerRoster.data?.revision} onClick={() => void submit()}>保存归属</Button>}
      </DialogFooter>
    </DialogContent>
  </Dialog>
}
