import { filesApi } from '@/features/files/api'
import { fixedIntervalMs } from '@/lib/polling'
import { getSyncedFile, type UnifiedRecycleBinItem } from './api'

const syncInterval = fixedIntervalMs(2_000)
const MAX_STATUS_READS = 6
const FILE_READ_CONCURRENCY = 4

type SourceUpdate = (item: UnifiedRecycleBinItem, message: string, restored?: boolean) => void

function nextStatusRead(signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    const timer = setTimeout(finish, syncInterval())
    function finish() {
      clearTimeout(timer)
      signal.removeEventListener('abort', finish)
      resolve()
    }
    signal.addEventListener('abort', finish, { once: true })
  })
}

async function syncSource(
  providerId: string,
  progress: (message: string) => void,
  signal: AbortSignal,
  pendingSyncs: Map<string, number>,
) {
  const before = await filesApi.syncStatus(providerId)
  if (signal.aborted) return false
  const previous = before.lastSyncAt ? Date.parse(before.lastSyncAt) : 0
  // A long sync can finish between two user checks. Use that result before queueing another job.
  const pendingSince = pendingSyncs.get(providerId)
  if (pendingSince !== undefined && before.syncStatus === 'idle' && previous > pendingSince) {
    pendingSyncs.delete(providerId)
    if (before.lastError) throw new Error(before.lastError)
    return true
  }
  if (before.syncStatus !== 'syncing') {
    const response = await filesApi.startSync(providerId)
    if (signal.aborted) return false
    if (response.started === false) throw new Error(response.message || '来源同步未启动')
    progress('已请求同步，正在等待来源更新…')
  }
  pendingSyncs.set(providerId, previous)

  // A queued job can still show the previous idle or error state until a worker picks it up.
  let waitingForStart = before.syncStatus !== 'syncing'
  for (let attempt = 0; attempt < MAX_STATUS_READS; attempt++) {
    if (attempt > 0) await nextStatusRead(signal)
    if (signal.aborted) return false
    const status = await filesApi.syncStatus(providerId)
    if (signal.aborted) return false
    if (status.syncStatus === 'error') {
      const previousError = waitingForStart && before.syncStatus === 'error'
        && before.lastSyncAt === status.lastSyncAt && before.lastError === status.lastError
      if (previousError && attempt < MAX_STATUS_READS - 1) continue
      pendingSyncs.delete(providerId)
      throw new Error(status.lastError || '来源同步失败')
    }
    if (status.syncStatus === 'syncing') {
      waitingForStart = false
      progress('来源正在同步…')
      continue
    }
    if (status.syncStatus !== 'idle' || !status.lastSyncAt) continue
    if (!(Date.parse(status.lastSyncAt) > previous)) continue
    pendingSyncs.delete(providerId)
    if (status.lastError) throw new Error(status.lastError)
    return true
  }
  progress('来源同步结果尚未确认，请稍后重新查询。')
  return false
}

async function readItem(
  action: 'restore' | 'purge',
  item: UnifiedRecycleBinItem,
  update: SourceUpdate,
  signal: AbortSignal,
) {
  try {
    const file = await getSyncedFile(item.id, signal)
    if (signal.aborted) return
    if (file && (file.id !== item.id || file.providerId !== item.providerId || file.itemType !== item.type)) {
      update(item, '返回的条目与原来源账号或文件身份不符，请刷新后核对。')
      return
    }
    const active = file?.isDeleted === false
    if (action === 'purge') {
      update(item, active
        ? '来源目录中仍可见该项，请在来源网盘核对永久删除结果。'
        : '来源目录已同步，永久删除结果仍需在来源网盘的回收站确认。')
    } else if (active) {
      update(item, '来源目录已确认恢复至 ' + file.path, true)
    } else {
      update(item, '来源目录中尚未确认该项已恢复，请在来源回收站核对。')
    }
  } catch (error) {
    if (signal.aborted) return
    update(item, '读取来源条目失败，' + (error instanceof Error ? error.message : '请稍后重新查询'))
  }
}

export async function requerySources(
  action: 'restore' | 'purge',
  items: UnifiedRecycleBinItem[],
  update: SourceUpdate,
  signal: AbortSignal,
  pendingSyncs = new Map<string, number>(),
) {
  if (signal.aborted) return
  const groups = new Map<string, UnifiedRecycleBinItem[]>()
  for (const item of items) {
    if (item.domain !== 'files' || !item.providerId?.trim() || item.source === 'local' || item.source === 'builtin') {
      update(item, '缺少可核对的来源账号，请刷新回收站后重新选择。')
      continue
    }
    const group = groups.get(item.providerId) ?? []
    group.push(item)
    groups.set(item.providerId, group)
  }

  await Promise.all([...groups].map(async ([providerId, group]) => {
    const progress = (message: string) => {
      if (signal.aborted) return
      for (const item of group) update(item, message)
    }
    progress('正在查询来源…')
    try {
      if (!await syncSource(providerId, progress, signal, pendingSyncs)) return
    } catch (error) {
      progress('来源同步未确认，' + (error instanceof Error ? error.message : '请稍后重新查询'))
      return
    }
    progress('来源目录已更新，正在核对条目…')
    // A slow file lookup must not hold up the other results for the same account.
    const remaining = group.values()
    async function readNext() {
      for (const item of remaining) {
        if (signal.aborted) return
        await readItem(action, item, update, signal)
      }
    }
    await Promise.all(Array.from({ length: Math.min(FILE_READ_CONCURRENCY, group.length) }, readNext))
  }))
}
