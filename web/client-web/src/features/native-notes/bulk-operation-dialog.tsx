import { useEffect, useMemo, useRef, useState } from 'react'
import { Button, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, Input } from '@/components/ui'
import { ApiError } from '@/api/client'
import { descendantFolderIds, folderPathLabel, folderPathSegments } from './folder-model'
import type {
  NativeNoteBulkExecuteRequest,
  NativeNoteBulkItem,
  NativeNoteBulkPreview,
  NativeNoteBulkReceipt,
  NativeNoteFolder,
  NativeNotesClient,
} from './api'

export interface StoredBulkAttempt {
  request: NativeNoteBulkExecuteRequest
  receipt?: NativeNoteBulkReceipt
  lookupState?: 'pending' | 'not-found' | 'error'
  lookupMessage?: string
}

export interface StoredBulkOperation {
  action: 'move' | 'recycle'
  targetFolderId: string | null
  operationId: string
  attempts: StoredBulkAttempt[]
}

interface BulkOperationDialogProps {
  open: boolean
  action: 'move' | 'recycle' | null
  selectedItems: NativeNoteBulkItem[]
  folders: NativeNoteFolder[]
  api: NativeNotesClient
  online: boolean
  storedOperation: StoredBulkOperation | null
  onStoredOperationChange: (value: StoredBulkOperation | null) => void
  onClose: () => void
  onReceipt: (receipt: NativeNoteBulkReceipt) => void
}

export function BulkOperationDialog({
  open,
  action,
  selectedItems,
  folders,
  api,
  online,
  storedOperation,
  onStoredOperationChange,
  onClose,
  onReceipt,
}: BulkOperationDialogProps) {
  const [mode, setMode] = useState<'target' | 'preview' | 'receipt'>('target')
  const [browseFolderId, setBrowseFolderId] = useState<string | null>(null)
  const [targetFolderId, setTargetFolderId] = useState<string | null>(null)
  const [draftItems, setDraftItems] = useState<NativeNoteBulkItem[]>([])
  const [preview, setPreview] = useState<NativeNoteBulkPreview | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  const generation = useRef(0)
  const autoLookupAttempt = useRef('')
  const latestAttempt = storedOperation?.attempts.at(-1) ?? null

  const selectedFolderIds = useMemo(() => new Set(
    (mode === 'receipt' && storedOperation
      ? latestAttempt?.request.items ?? selectedItems
      : draftItems)
      .filter((item) => item.kind === 'folder')
      .map((item) => item.id),
  ), [draftItems, latestAttempt?.request.items, mode, selectedItems, storedOperation])
  const excludedFolderIds = useMemo(() => {
    const result = new Set<string>()
    for (const folderId of selectedFolderIds) {
      for (const descendantId of descendantFolderIds(folders, folderId)) result.add(descendantId)
    }
    return result
  }, [folders, selectedFolderIds])
  const childFolders = useMemo(() => folders
    .filter((folder) => (folder.parentFolderId ?? null) === browseFolderId)
    .filter((folder) => !excludedFolderIds.has(folder.folderId))
    .sort((left, right) => left.name.localeCompare(right.name, 'zh-Hans-CN')),
  [browseFolderId, excludedFolderIds, folders])
  const browsePath = useMemo(() => folderPathSegments(folders, browseFolderId), [browseFolderId, folders])

  useEffect(() => {
    if (!online) autoLookupAttempt.current = ''
  }, [online])

  useEffect(() => {
    if (!open) return
    generation.current += 1
    setError('')
    setNotice('')
    setPreview(null)
    if (storedOperation) {
      setMode('receipt')
      return
    }
    setTargetFolderId(null)
    setBrowseFolderId(null)
    setDraftItems(selectedItems.map((item) => ({ ...item })))
    setMode(action === 'move' ? 'target' : 'preview')
    if (action === 'recycle') void loadPreview('recycle', selectedItems, null)
  // Opening snapshots the selected IDs. Later selection changes do not mutate this operation.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [action, open, storedOperation?.operationId])

  useEffect(() => {
    if (!open || !online || !latestAttempt || latestAttempt.receipt ||
        autoLookupAttempt.current === latestAttempt.request.attemptId) return
    autoLookupAttempt.current = latestAttempt.request.attemptId
    void lookupReceipt(latestAttempt)
  // The attempt identity, dialog visibility, and connection state intentionally
  // control this lookup. The callback reads the latest operation state when invoked.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [latestAttempt, online, open])

  useEffect(() => {
    if (!open || !online || latestAttempt?.receipt?.status !== 'processing') return
    const timer = window.setTimeout(() => void lookupReceipt(latestAttempt), 2_000)
    return () => window.clearTimeout(timer)
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [latestAttempt, online, open])

  async function loadPreview(nextAction: 'move' | 'recycle', items: NativeNoteBulkItem[], target: string | null) {
    if (!online) {
      setError('已断网，联网后才能核对批量范围。')
      return
    }
    const requestGeneration = generation.current + 1
    generation.current = requestGeneration
    setBusy(true)
    setError('')
    setNotice('')
    try {
      const result = await api.bulkPreview({ action: nextAction, items, targetFolderId: target })
      if (generation.current !== requestGeneration) return
      setDraftItems(items.map((item) => ({ ...item })))
      setTargetFolderId(target)
      setPreview(result)
      setMode('preview')
    } catch (failure) {
      if (generation.current === requestGeneration) setError(errorText(failure))
    } finally {
      if (generation.current === requestGeneration) setBusy(false)
    }
  }

  function chooseTarget() {
    void loadPreview('move', draftItems, browseFolderId)
  }

  function updateFolderName(item: NativeNoteBulkItem, name: string) {
    setDraftItems((current) => current.map((candidate) =>
      candidate.kind === item.kind && candidate.id === item.id
        ? { ...candidate, newName: name }
        : candidate))
  }

  async function executePreview() {
    if (!preview || !currentAction || !preview.canSubmit || !online || busy) return
    const previous = storedOperation?.attempts.at(-1)
    const canRetryFailedRoots = storedOperation?.action === currentAction && previous?.receipt?.status === 'completed'
    const operationId = canRetryFailedRoots ? storedOperation.operationId : crypto.randomUUID()
    const request: NativeNoteBulkExecuteRequest = {
      operationId,
      attemptId: crypto.randomUUID(),
      previewToken: preview.previewToken,
      action: currentAction,
      items: draftItems,
      targetFolderId: currentAction === 'move' ? targetFolderId : null,
    }
    const operation: StoredBulkOperation = canRetryFailedRoots && storedOperation
      ? { ...storedOperation, attempts: [...storedOperation.attempts, { request, lookupState: 'pending' }] }
      : { action: currentAction, targetFolderId: request.targetFolderId ?? null, operationId, attempts: [{ request, lookupState: 'pending' }] }
    onStoredOperationChange(operation)
    setMode('receipt')
    setBusy(true)
    setError('')
    setNotice('请求已发出，正在记录服务器回执。')
    try {
      const receipt = await api.bulkExecute(request)
      saveReceipt(operation, request.attemptId, receipt)
    } catch (failure) {
      const message = errorText(failure)
      saveAttemptState(operation, request.attemptId, 'error', message)
      setNotice('提交响应未能确认。已保留原操作和尝试编号，联网后先查询原回执。')
      setError(message)
    } finally {
      setBusy(false)
    }
  }

  function saveReceipt(operation: StoredBulkOperation, attemptId: string, receipt: NativeNoteBulkReceipt) {
    const next: StoredBulkOperation = {
      ...operation,
      attempts: operation.attempts.map((attempt) => attempt.request.attemptId === attemptId
        ? { ...attempt, receipt, lookupState: undefined, lookupMessage: undefined }
        : attempt),
    }
    onStoredOperationChange(next)
    onReceipt(receipt)
    setError('')
    setNotice('')
    setBusy(false)
  }

  function saveAttemptState(operation: StoredBulkOperation, attemptId: string,
    lookupState: StoredBulkAttempt['lookupState'], lookupMessage: string) {
    onStoredOperationChange({
      ...operation,
      attempts: operation.attempts.map((attempt) => attempt.request.attemptId === attemptId
        ? { ...attempt, lookupState, lookupMessage }
        : attempt),
    })
  }

  async function lookupReceipt(attempt: StoredBulkAttempt) {
    if (!online || busy) return
    setBusy(true)
    setError('')
    try {
      const receipt = await api.bulkReceipt(attempt.request.operationId, attempt.request.attemptId)
      if (storedOperation) saveReceipt(storedOperation, attempt.request.attemptId, receipt)
    } catch (failure) {
      const notFound = failure instanceof ApiError && failure.status === 404
      const message = notFound
        ? '服务器暂未返回该尝试的回执。HTTP 404 的执行语义仍待核实，当前保持原操作待核实状态。'
        : errorText(failure)
      if (storedOperation) saveAttemptState(storedOperation, attempt.request.attemptId, notFound ? 'not-found' : 'error', message)
      setNotice(notFound
        ? '没有关闭或重放原操作。可以再次查询，或请求服务器关闭未记录的尝试并读取权威回执。'
        : '原操作编号已保留，查询失败后仍待核实。')
      setError(message)
    } finally {
      setBusy(false)
    }
  }

  async function closeMissingAttempt() {
    if (!online || !storedOperation || !latestAttempt || busy) return
    setBusy(true)
    setError('')
    try {
      const receipt = await api.closeBulkAttempt(latestAttempt.request.operationId, latestAttempt.request.attemptId)
      saveReceipt(storedOperation, latestAttempt.request.attemptId, receipt)
    } catch (failure) {
      setError('尝试关闭未得到确认，原操作仍待核实：' + errorText(failure))
    } finally {
      setBusy(false)
    }
  }

  function retryFailedItems() {
    if (!storedOperation || !latestAttempt?.receipt || !online) return
    const failed = latestAttempt.receipt.items
      .filter((item) => item.status === 'failed')
      .map((item) => ({
        kind: item.kind,
        id: item.id,
        newName: latestAttempt.request.items.find((candidate) =>
          candidate.kind === item.kind && candidate.id === item.id)?.newName,
      })) as NativeNoteBulkItem[]
    if (failed.length === 0) return
    setDraftItems(failed)
    setTargetFolderId(storedOperation.targetFolderId)
    if (storedOperation.action === 'move') {
      setBrowseFolderId(storedOperation.targetFolderId)
      setMode('target')
      setNotice('已只保留明确失败项目。请重新核对目标和当前范围。')
    } else {
      void loadPreview('recycle', failed, null)
    }
  }

  function reviewLatestScope() {
    if (!storedOperation || !online) return
    const items = latestAttempt?.request.items ?? selectedItems
    if (storedOperation.action === 'move') {
      setDraftItems(items)
      setTargetFolderId(storedOperation.targetFolderId)
      setBrowseFolderId(storedOperation.targetFolderId)
      setMode('target')
    } else {
      void loadPreview('recycle', items, null)
    }
  }

  const currentAction = storedOperation?.action ?? action
  const currentReceipt = latestAttempt?.receipt
  const isRetryPreview = Boolean(storedOperation && currentReceipt?.status === 'completed')
  const canSubmit = Boolean(preview?.canSubmit && online && !busy)

  return <Dialog open={open} onOpenChange={(value) => { if (!value) onClose() }}>
    <DialogContent className="max-w-2xl">
      <DialogHeader
        title={mode === 'receipt' ? '批量操作结果' : currentAction === 'move' ? '批量移动' : '批量回收'}
        description={mode === 'receipt' ? '按服务器回执保留成功项目和未完成项目。' : '联网核对当前目录、成员、路径和录音限制后再提交。'}
      />
      <DialogBody className="space-y-4">
        {!online && <p role="status" className="rounded-ctl bg-warn-soft px-3 py-2 text-xs text-text-2">已断网，范围核对、目标操作和回执查询已暂停；选择与操作身份保留。</p>}
        {notice && <p role="status" className="text-xs text-text-3">{notice}</p>}
        {error && <p role="alert" className="text-xs text-crit">{error}</p>}

        {mode === 'target' && currentAction === 'move' && <section className="space-y-3">
          <h3 className="text-sm font-medium text-text-1">选择目标目录</h3>
          <nav aria-label="移动目标目录位置" className="flex flex-wrap items-center gap-1 text-xs text-text-3">
            <button type="button" className="rounded-ctl px-2 py-1 hover:bg-surface" onClick={() => setBrowseFolderId(null)}>根目录</button>
            {browsePath.map((segment) => <span key={segment.folderId} className="inline-flex items-center gap-1">
              <span aria-hidden>›</span>
              <button type="button" className="rounded-ctl px-2 py-1 hover:bg-surface" onClick={() => setBrowseFolderId(segment.folderId)}>{segment.name}</button>
            </span>)}
          </nav>
          <div className="max-h-64 space-y-1 overflow-y-auto rounded-ctl border border-border p-2">
            {childFolders.map((folder) => <button key={folder.folderId} type="button" disabled={!online || busy}
              className="flex w-full items-center justify-between rounded-ctl px-3 py-2 text-left text-sm hover:bg-surface disabled:opacity-50"
              onClick={() => setBrowseFolderId(folder.folderId)}>
              <span>{folder.name}</span><span className="text-xs text-text-4">打开目录</span>
            </button>)}
            {childFolders.length === 0 && <p className="px-3 py-2 text-xs text-text-4">当前层没有可进入的子目录。</p>}
          </div>
          {browseFolderId && excludedFolderIds.has(browseFolderId)
            ? <p className="text-xs text-crit">目标位于已选文件夹子树内，不能作为移动目标。</p>
            : <p className="text-xs text-text-3">当前目标：{folderPathLabel(folders, browseFolderId)}</p>}
        </section>}

        {mode === 'preview' && <section className="space-y-3">
          <div className="rounded-ctl bg-surface px-3 py-2 text-xs text-text-2">
            共涉及 {preview?.folderCount ?? 0} 个文件夹、{preview?.noteCount ?? 0} 篇笔记。
            {currentAction === 'move' && '目标：' + (preview?.targetPath.map((item) => item.name).join(' / ') || '根目录')}
          </div>
          {preview?.message && <p className="text-xs text-warn">{preview.message}</p>}
          <div className="max-h-[45vh] space-y-2 overflow-y-auto">
            {preview?.items.map((item) => <article key={item.kind + ':' + item.id} className="rounded-ctl border border-border p-3">
              <div className="flex flex-wrap items-start justify-between gap-2">
                <div className="min-w-0">
                  <p className="text-sm font-medium text-text-1">{item.kind === 'folder' ? '文件夹' : '笔记'} · {item.name}</p>
                  <p className="mt-0.5 text-[11px] text-text-4">原位置：{item.path.map((segment) => segment.name).join(' / ') || '根目录'} · {item.folderCount} 个文件夹 · {item.noteCount} 篇笔记</p>
                </div>
                <span className="text-xs text-text-3">{bulkStatusLabel(item.status)}</span>
              </div>
              {item.message && <p className="mt-2 text-xs text-warn">{item.message}</p>}
              {currentAction === 'move' && item.status === 'rename' && item.kind === 'folder' && <label className="mt-2 block space-y-1 text-xs text-text-3">
                <span>移入后的文件夹名称</span>
                <Input value={draftItems.find((candidate) => candidate.kind === item.kind && candidate.id === item.id)?.newName ?? item.name}
                  maxLength={200} onChange={(event) => updateFolderName({ kind: 'folder', id: item.id }, event.target.value)} />
              </label>}
              {item.members.length > 0 && <details className="mt-2">
                <summary className="cursor-pointer text-xs text-primary">查看 {item.members.length} 个子项</summary>
                <ul className="mt-2 space-y-1 text-xs text-text-3">
                  {item.members.map((member) => <li key={member.kind + ':' + member.id}>{member.kind === 'folder' ? '文件夹' : '笔记'} · {member.name} · {member.path.map((segment) => segment.name).join(' / ') || '根目录'}</li>)}
                </ul>
              </details>}
            </article>)}
          </div>
        </section>}

        {mode === 'receipt' && <ReceiptView attempt={latestAttempt} />}
      </DialogBody>
      <DialogFooter className="flex-wrap">
        {mode === 'target' && <><Button variant="ghost" onClick={onClose}>取消</Button>
          <Button variant="primary" disabled={!online || busy || (browseFolderId !== null && excludedFolderIds.has(browseFolderId))}
            loading={busy} onClick={chooseTarget}>核对当前目标</Button></>}
        {mode === 'preview' && <><Button variant="ghost" disabled={busy} onClick={() => {
            if (currentAction === 'move') setMode('target')
            else onClose()
          }}>返回</Button>
          <Button variant="secondary" disabled={!online || busy} loading={busy}
            onClick={() => void loadPreview(currentAction!, draftItems, targetFolderId)}>重新核对</Button>
          <Button variant="primary" disabled={!canSubmit} loading={busy} onClick={() => void executePreview()}>
            {isRetryPreview ? '确认重试失败项' : currentAction === 'move' ? '确认移动' : '确认回收'}
          </Button></>}
        {mode === 'receipt' && <ReceiptActions
          attempt={latestAttempt}
          online={online}
          busy={busy}
          onClose={onClose}
          onLookup={() => latestAttempt && void lookupReceipt(latestAttempt)}
          onCloseMissing={() => void closeMissingAttempt()}
          onRetry={retryFailedItems}
          onReview={reviewLatestScope}
        />}
      </DialogFooter>
    </DialogContent>
  </Dialog>
}

function ReceiptView({ attempt }: { attempt: StoredBulkAttempt | null }) {
  if (!attempt) return <p className="text-sm text-text-2">操作结果尚未生成。</p>
  if (!attempt.receipt) return <section className="space-y-3">
    <p className="text-sm text-text-2">原操作结果尚未确认。</p>
    <p className="break-all text-xs text-text-4">逻辑操作 {attempt.request.operationId} · 尝试 {attempt.request.attemptId}</p>
    <p className="text-xs text-text-3">断网期间不提交重复操作。恢复网络后查询同一尝试回执。</p>
    {attempt.lookupState === 'not-found' && <p className="text-xs text-warn">HTTP 404 的执行语义仍待核实，原操作保持待核实状态。</p>}
  </section>
  return <section className="space-y-3">
    <p className="text-sm text-text-2">操作状态：{receiptStatusLabel(attempt.receipt.status)}</p>
    <p className="break-all text-xs text-text-4">逻辑操作 {attempt.request.operationId} · 尝试 {attempt.request.attemptId}</p>
    <div className="max-h-[45vh] space-y-2 overflow-y-auto">
      {attempt.receipt.items.map((item) => <article key={item.kind + ':' + item.id} className="rounded-ctl border border-border p-3">
        <p className="text-sm text-text-1">{item.kind === 'folder' ? '文件夹' : '笔记'} · {item.id}</p>
        <p className="mt-1 text-xs text-text-3">{resultStatusLabel(item.status)}</p>
        {item.message && <p className="mt-1 text-xs text-warn">{item.message}</p>}
      </article>)}
      {attempt.receipt.items.length === 0 && <p className="text-xs text-text-3">服务器已关闭该尝试，未执行此尝试中的项目。</p>}
    </div>
  </section>
}

function ReceiptActions({
  attempt, online, busy, onClose, onLookup, onCloseMissing, onRetry, onReview,
}: {
  attempt: StoredBulkAttempt | null
  online: boolean
  busy: boolean
  onClose: () => void
  onLookup: () => void
  onCloseMissing: () => void
  onRetry: () => void
  onReview: () => void
}) {
  return <>
    <Button variant="ghost" onClick={onClose}>关闭结果</Button>
    {attempt && !attempt.receipt && <><Button variant="secondary" disabled={!online || busy} loading={busy} onClick={onLookup}>查询原回执</Button>
      {attempt.lookupState === 'not-found' && <Button variant="secondary" disabled={!online || busy} loading={busy} onClick={onCloseMissing}>请求服务器关闭未记录的尝试</Button>}</>}
    {attempt?.receipt?.status === 'completed' && attempt.receipt.items.some((item) => item.status === 'failed') &&
      <Button variant="secondary" disabled={!online || busy} onClick={onRetry}>重新核对失败项</Button>}
    {attempt?.receipt?.status === 'stale' && <Button variant="secondary" disabled={!online || busy} onClick={onReview}>核对最新范围</Button>}
  </>
}

function bulkStatusLabel(status: string): string {
  switch (status) {
    case 'ready': return '待执行'
    case 'unchanged': return '原地保留'
    case 'rename': return '需要改名'
    case 'unavailable': return '不可用'
    case 'recording': return '正在录音'
    default: return status
  }
}

function receiptStatusLabel(status: string): string {
  switch (status) {
    case 'completed': return '已完成，请检查每项结果'
    case 'processing': return '仍在处理，正在查询原回执'
    case 'stale': return '范围或目标已变化，需要重新核对'
    case 'closed': return '尝试已关闭，服务器确认该尝试未执行'
    default: return status
  }
}

function resultStatusLabel(status: string): string {
  switch (status) {
    case 'succeeded': return '已成功'
    case 'unchanged': return '原地保留'
    case 'failed': return '失败，仍保留在选择中'
    case 'processing': return '处理中'
    default: return status
  }
}

function errorText(error: unknown): string {
  return error instanceof Error ? error.message : '请求失败，请联网后重试。'
}
