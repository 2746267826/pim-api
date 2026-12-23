import { useEffect, useRef, useState, type Dispatch, type SetStateAction } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { ApiError } from '@/api/client'
import { notifyError } from '@/lib/notify'
import {
  getNativeNoteRestoreRetryState,
  purgeUnifiedRecycleBin,
  recycleBinKey,
  restoreUnifiedRecycleBin,
  type RecycleBinItemResult,
  type RecycleBinPurgeRequest,
  type UnifiedRecycleBinItem,
  type UnifiedRecycleBinRestoreItem,
  type UnifiedRecycleBinRestoreResult,
} from './api'
import { requerySources } from './source-requery'

type RestoreTarget = { item: UnifiedRecycleBinItem; request: UnifiedRecycleBinRestoreItem }
type PurgeTarget = { item: UnifiedRecycleBinItem; request: RecycleBinPurgeRequest['items'][number] }
type RestoreEntry = RestoreTarget & { result: UnifiedRecycleBinRestoreResult }
type PurgeEntry = PurgeTarget & { result: RecycleBinItemResult }
type RestoreOptions = {
  confirmRootFallbackIds?: ReadonlySet<string>
  confirmTagReuseIds?: ReadonlySet<string>
  expectedRestoredNames?: ReadonlyMap<string, string>
  expectedExistingTagIds?: ReadonlyMap<string, string>
}
type Submission =
  | { action: 'restore'; targets: RestoreTarget[]; preserveFeedback: boolean }
  | { action: 'purge'; targets: PurgeTarget[]; operationId: string; preserveFeedback: boolean }
type Action = Submission['action']
type UnknownResult = { submission: Submission; message: string }

const purgeDomains: Record<string, string> = { notes: 'note', files: 'file', tasks: 'task', calendar: 'calendar' }

function sameDeletion(a: UnifiedRecycleBinItem, b: UnifiedRecycleBinItem) {
  return (a.expectedDeletedAt ?? a.recycledAt) === (b.expectedDeletedAt ?? b.recycledAt)
    && a.providerId === b.providerId && a.revision === b.revision
}

export function purgeTarget(item: UnifiedRecycleBinItem): PurgeTarget | null {
  const domain = item.domain === 'notes' && item.type === 'tag'
    ? 'note_tag'
    : item.domain === 'notes' && item.type === 'folder'
      ? 'note_folder'
      : purgeDomains[item.domain]
  const expectedDeletedAt = item.expectedDeletedAt ?? item.recycledAt
  if (!domain || !expectedDeletedAt) return null
  return { item, request: { domain, id: item.id, expectedDeletedAt } }
}

export function canRetryRestore({ result }: RestoreEntry) {
  return result.status === 'failed' || result.status === 'source_pending'
    || (result.status === 'unknown' && result.domain === 'notes')
}

function mergeEntries<T extends { item: UnifiedRecycleBinItem }>(current: Map<string, T>, updates: T[]) {
  const next = new Map(current)
  for (const entry of updates) next.set(recycleBinKey(entry.item), entry)
  return next
}

export function useRecycleBinActions(setSelected: Dispatch<SetStateAction<Map<string, UnifiedRecycleBinItem>>>) {
  const queryClient = useQueryClient()
  const [restores, setRestores] = useState(() => new Map<string, RestoreEntry>())
  // Closing a result or starting another batch must not forget a pending operation's identity.
  const [restoreBatch, setRestoreBatch] = useState<UnifiedRecycleBinItem[]>([])
  const [purges, setPurges] = useState(() => new Map<string, PurgeEntry>())
  const [purgeReceiptId, setPurgeReceiptId] = useState<string | null>(null)
  const [unknown, setUnknown] = useState<UnknownResult | null>(null)
  const [busy, setBusy] = useState<Action | null>(null)
  const active = useRef<AbortController | null>(null)
  const pendingSyncs = useRef(new Map<string, number>())

  useEffect(() => () => active.current?.abort(), [])

  async function run(action: Action, work: (signal: AbortSignal) => Promise<unknown>) {
    if (active.current) return
    const controller = new AbortController()
    active.current = controller
    setBusy(action)
    try {
      await work(controller.signal)
    } finally {
      active.current = null
      setBusy(null)
    }
  }

  function removeSucceeded(items: UnifiedRecycleBinItem[]) {
    if (!items.length) return
    setSelected((current) => {
      const next = new Map(current)
      for (const item of items) {
        const key = recycleBinKey(item)
        const selected = next.get(key)
        if (selected && sameDeletion(selected, item)) next.delete(key)
      }
      return next
    })
  }

  async function send(submission: Submission) {
    try {
      if (submission.action === 'purge') {
        const receipt = await purgeUnifiedRecycleBin({
          operationId: submission.operationId,
          items: submission.targets.map((target) => target.request),
        })
        if (receipt.operationId && receipt.operationId !== submission.operationId) {
          throw new Error('永久删除回执与原操作不符')
        }
        const entries = submission.targets.map((target) => {
          const result = receipt.items.find((row) => row.domain === target.request.domain && row.id === target.item.id)
          if (!result) throw new Error('永久删除回执不完整')
          return { ...target, result }
        })
        setPurgeReceiptId(receipt.receiptId)
        setPurges((current) => mergeEntries(submission.preserveFeedback ? current : new Map<string, PurgeEntry>(), entries))
        removeSucceeded(entries.filter(({ result }) => result.status === 'success').map(({ item }) => item))
      } else {
        const receipt = await restoreUnifiedRecycleBin(submission.targets.map((target) => target.request))
        const entries = submission.targets.map((target) => {
          const result = receipt.results.find((row) => recycleBinKey(row) === recycleBinKey(target.item))
          if (!result) throw new Error('恢复回执不完整')
          return { ...target, result }
        })
        setRestores((current) => mergeEntries(current, entries))
        removeSucceeded(entries.filter(({ result }) => result.status === 'succeeded').map(({ item }) => item))
      }
      setUnknown(null)
      void queryClient.invalidateQueries({ queryKey: ['unified-recycle-bin'] })
    } catch (error) {
      if (error instanceof ApiError && (error.code === 40001 || error.code === 40902)) {
        setUnknown(null)
        notifyError(error.message)
        return
      }
      // The server may already have applied the request. Replay the entire original payload only.
      setUnknown({ submission, message: error instanceof Error ? error.message : '网络或服务器未返回回执' })
    }
  }

  function submitPurge(items: UnifiedRecycleBinItem[]) {
    if (unknown || !items.length) return
    const targets = items.map(purgeTarget).filter((target) => target !== null)
    if (targets.length !== items.length) {
      notifyError('部分选中项缺少可确认的删除版本信息，请刷新回收站后重新选择。')
      return
    }
    void run('purge', () => send({ action: 'purge', targets, operationId: crypto.randomUUID(), preserveFeedback: false }))
  }

  function submitRestore(items: UnifiedRecycleBinItem[], options: RestoreOptions = {}) {
    if (active.current || unknown || !items.length) return
    const targets: RestoreTarget[] = []
    const retries: RestoreEntry[] = []
    for (const item of items) {
      // Row and selection actions must respect pending source and note checks too.
      const previous = restores.get(recycleBinKey(item))
      if (previous && sameDeletion(previous.item, item)) {
        if (previous.result.status === 'succeeded') continue
        if (canRetryRestore(previous)) {
          retries.push(previous)
          continue
        }
      }
      const request: UnifiedRecycleBinRestoreItem = {
        domain: item.domain, type: item.type, id: item.id, requestId: crypto.randomUUID(),
      }
      if (item.domain === 'notes') request.expectedRevision = item.revision ?? undefined
      if (item.domain === 'notes' && (item.type === 'tag' || item.type === 'folder')) {
        request.expectedDeletedAt = item.expectedDeletedAt ?? item.recycledAt ?? undefined
      }
      if (item.domain === 'notes' && item.type === 'tag')
        request.confirmTagReuse = options.confirmTagReuseIds?.has(item.id) ?? false
      if (item.domain === 'notes' && item.type === 'tag')
        request.expectedExistingTagId = options.expectedExistingTagIds?.get(item.id)
      if (item.domain === 'notes' && item.type === 'folder') {
        request.confirmRootFallback = options.confirmRootFallbackIds?.has(item.id) ?? false
        request.expectedRestoredName = options.expectedRestoredNames?.get(item.id)
      }
      targets.push({ item, request })
    }
    setRestoreBatch(items)
    if (retries.length) retryRestore(retries, targets)
    else if (targets.length) void run('restore', () => send({ action: 'restore', targets, preserveFeedback: false }))
  }

  function updateRestore(item: UnifiedRecycleBinItem, message: string, restored = false) {
    setRestores((current) => {
      const entry = current.get(recycleBinKey(item))
      if (!entry) return current
      const status = restored ? 'succeeded' : entry.result.status
      return mergeEntries(current, [{ ...entry, result: { ...entry.result, message, status } }])
    })
    if (restored) removeSucceeded([item])
  }

  async function checkSources(action: Action, entries: (RestoreEntry | PurgeEntry)[], signal: AbortSignal) {
    const items = entries.filter(({ result }) => result.status === 'source_pending').map(({ item }) => item)
    if (!items.length) return
    await requerySources(action, items, (item, message, restored) => {
      if (action === 'restore') {
        updateRestore(item, message, restored)
      } else {
        setPurges((current) => {
          const entry = current.get(recycleBinKey(item))
          if (!entry) return current
          return mergeEntries(current, [{ ...entry, result: { ...entry.result, message } }])
        })
      }
    }, signal, pendingSyncs.current)
    if (signal.aborted) return
    void queryClient.invalidateQueries({ queryKey: ['unified-recycle-bin'] })
    void queryClient.invalidateQueries({ queryKey: ['files'] })
  }

  function retryPurge(entries: PurgeEntry[]) {
    if (unknown) return
    const failed = entries.filter(({ result }) => result.status === 'failed')
    void run('purge', async (signal) => {
      const sources = checkSources('purge', entries, signal)
      if (failed.length) {
        await send({ action: 'purge', targets: failed, operationId: crypto.randomUUID(), preserveFeedback: true })
      }
      await sources
    })
  }

  async function prepareNoteRetry({ item, request }: RestoreEntry) {
    if (!request.requestId) {
      updateRestore(item, '无法确认笔记恢复请求身份，请刷新回收站后重试')
      return
    }
    try {
      const state = await getNativeNoteRestoreRetryState(item.id, request.requestId)
      if (state.note.status === 'Active') {
        updateRestore(item, '已根据笔记状态确认恢复', true)
        void queryClient.invalidateQueries({ queryKey: ['unified-recycle-bin'] })
        return
      }
      if (state.note.status === 'Recycled' && state.operation.operation === 'restore_native_note'
        && state.operation.state === 'failed') {
        return { ...request, expectedRevision: state.note.revision, requestId: crypto.randomUUID() }
      }
      updateRestore(item, '笔记操作状态尚不能安全重试，请刷新回收站确认当前状态')
      void queryClient.invalidateQueries({ queryKey: ['unified-recycle-bin'] })
    } catch (error) {
      updateRestore(item, error instanceof Error ? error.message : '读取笔记恢复状态失败')
    }
  }

  async function retryFailedRestores(entries: RestoreEntry[], fresh: RestoreTarget[], signal: AbortSignal) {
    const targets = [...fresh]
    for (const entry of entries) {
      if (signal.aborted) return
      if (entry.result.status === 'source_pending' || !canRetryRestore(entry)) continue
      const request = entry.item.domain === 'notes' && entry.item.type === 'note'
        ? await prepareNoteRetry(entry)
        : { ...entry.request, requestId: crypto.randomUUID() }
      if (request) targets.push({ item: entry.item, request })
    }
    if (targets.length && !signal.aborted) await send({ action: 'restore', targets, preserveFeedback: true })
  }

  function retryRestore(entries: RestoreEntry[], targets: RestoreTarget[] = []) {
    if (unknown) return
    void run('restore', (signal) => Promise.all([
      checkSources('restore', entries, signal),
      retryFailedRestores(entries, targets, signal),
    ]))
  }

  function restoreConflictAsCopy(entry: RestoreEntry) {
    if (unknown) return
    const request = { ...entry.request, restoreAsCopy: true, requestId: crypto.randomUUID() }
    void run('restore', () => send({ action: 'restore', targets: [{ item: entry.item, request }], preserveFeedback: true }))
  }

  function replayUnknown() {
    if (unknown) void run(unknown.submission.action, () => send(unknown.submission))
  }

  const restoreItems = restoreBatch.flatMap((item) => {
    const entry = restores.get(recycleBinKey(item))
    return entry && sameDeletion(entry.item, item) ? [entry] : []
  })

  return {
    busy, unknown, replayUnknown,
    purgeItems: [...purges.values()], purgeReceiptId, submitPurge, retryPurge,
    restoreItems, submitRestore, retryRestore, restoreConflictAsCopy,
    closeRestore: () => setRestoreBatch([]),
  }
}
