import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { filesApi } from '@/features/files/api'
import type { SyncStatus } from '@/features/files/types'
import { getSyncedFile, type UnifiedRecycleBinItem } from './api'
import { requerySources } from './source-requery'

vi.mock('@/features/files/api', () => ({ filesApi: { syncStatus: vi.fn(), startSync: vi.fn() } }))
vi.mock('./api', () => ({ getSyncedFile: vi.fn() }))

const item: UnifiedRecycleBinItem = {
  id: 'folder-1', domain: 'files', type: 'folder', title: '资料', affectedCount: 1,
  source: 'google', providerId: 'drive-1', restoreScope: 'pim-soft-delete-only',
}
const before: SyncStatus = {
  syncStatus: 'idle', lastSyncAt: '2026-12-10T10:00:00Z', lastError: null, syncedItemCount: 200,
}
const after = { ...before, lastSyncAt: '2026-12-11T10:00:00Z', syncedItemCount: 0 }

beforeEach(() => {
  vi.useFakeTimers()
  vi.resetAllMocks()
  vi.mocked(filesApi.startSync).mockResolvedValue({ started: true, message: '已加入队列' })
  vi.mocked(filesApi.syncStatus).mockResolvedValue(before)
})

afterEach(() => {
  vi.useRealTimers()
})

describe('来源同步回读', () => {
  it('等待新一轮同步，在队列中读到上次的 idle 或仍在运行时保留待确认状态', async () => {
    const update = vi.fn()
    vi.mocked(filesApi.syncStatus)
      .mockResolvedValueOnce(before)
      .mockResolvedValueOnce(before)
      .mockResolvedValueOnce({ ...before, syncStatus: 'syncing' })
      .mockResolvedValueOnce(after)
    vi.mocked(getSyncedFile).mockRejectedValueOnce(new Error('读取目录失败'))
    const pending = requerySources('restore', [item], update, new AbortController().signal)
    await vi.advanceTimersByTimeAsync(0)
    expect(filesApi.startSync).toHaveBeenCalledTimes(1)
    expect(update).toHaveBeenLastCalledWith(item, expect.stringContaining('等待来源更新'))
    expect(getSyncedFile).not.toHaveBeenCalled()
    await vi.advanceTimersByTimeAsync(2_000)
    expect(update).toHaveBeenLastCalledWith(item, '来源正在同步…')
    expect(getSyncedFile).not.toHaveBeenCalled()
    await vi.advanceTimersByTimeAsync(2_000)
    await pending
    expect(update).toHaveBeenLastCalledWith(item, expect.stringContaining('读取目录失败'))
  })

  it('复用运行中的同步，状态读取失败时保留该账号全部项目', async () => {
    const update = vi.fn()
    const other = { ...item, id: 'folder-2' }
    vi.mocked(filesApi.syncStatus)
      .mockResolvedValueOnce({ ...before, syncStatus: 'syncing' })
      .mockRejectedValueOnce(new Error('读取进度失败'))
    await requerySources('purge', [item, other], update, new AbortController().signal)
    expect(filesApi.startSync).not.toHaveBeenCalled()
    expect(update).toHaveBeenCalledWith(item, expect.stringContaining('读取进度失败'))
    expect(update).toHaveBeenCalledWith(other, expect.stringContaining('读取进度失败'))
  })

  it('排队时等待旧错误更新，同步带有未解析项目时保留待确认状态', async () => {
    const update = vi.fn()
    const stale: SyncStatus = { ...before, syncStatus: 'error', lastError: '上次同步中断' }
    vi.mocked(filesApi.syncStatus)
      .mockResolvedValueOnce(stale)
      .mockResolvedValueOnce(stale)
      .mockResolvedValueOnce({ ...after, lastError: '有条目因父目录不可见已跳过' })
    const pending = requerySources('restore', [item], update, new AbortController().signal)
    await vi.advanceTimersByTimeAsync(0)
    await vi.advanceTimersByTimeAsync(2_000)
    await pending
    expect(filesApi.startSync).toHaveBeenCalledTimes(1)
    expect(update).toHaveBeenLastCalledWith(item, expect.stringContaining('因父目录不可见已跳过'))
    expect(getSyncedFile).not.toHaveBeenCalled()
  })

  it('同账号的一个条目读取缓慢时，其余条目可以先反馈', async () => {
    const update = vi.fn()
    const other = { ...item, id: 'folder-2' }
    let release!: () => void
    const waiting = new Promise<void>((resolve) => { release = resolve })
    vi.mocked(filesApi.syncStatus).mockResolvedValueOnce(before).mockResolvedValueOnce(after)
    vi.mocked(getSyncedFile).mockImplementation(async (id) => {
      if (id === item.id) await waiting
      return null
    })
    const pending = requerySources('restore', [item, other], update, new AbortController().signal)
    await vi.advanceTimersByTimeAsync(0)
    expect(update).toHaveBeenLastCalledWith(other, expect.stringContaining('尚未确认该项已恢复'))
    release()
    await pending
    expect(update).toHaveBeenLastCalledWith(item, expect.stringContaining('尚未确认该项已恢复'))
    expect(filesApi.startSync).toHaveBeenCalledTimes(1)
    expect(getSyncedFile).toHaveBeenCalledTimes(2)
  })

  it('超时后仍可重查，旧进度和条目计数都不能确认恢复', async () => {
    const update = vi.fn()
    const pendingSyncs = new Map<string, number>()
    const pending = requerySources('restore', [item], update, new AbortController().signal, pendingSyncs)
    await vi.advanceTimersByTimeAsync(0)
    await vi.runAllTimersAsync()
    await pending
    expect(update).toHaveBeenLastCalledWith(item, expect.stringContaining('尚未确认'))
    expect(getSyncedFile).not.toHaveBeenCalled()
    expect(filesApi.startSync).toHaveBeenCalledTimes(1)

    vi.mocked(filesApi.syncStatus).mockResolvedValueOnce(after)
    vi.mocked(getSyncedFile).mockResolvedValueOnce(null)
    await requerySources('restore', [item], update, new AbortController().signal, pendingSyncs)
    expect(filesApi.startSync).toHaveBeenCalledTimes(1)
    expect(getSyncedFile).toHaveBeenCalledTimes(1)
    expect(update).toHaveBeenLastCalledWith(item, expect.stringContaining('尚未确认该项已恢复'))
  })

  it('离开页面后停止读取，也丢弃迟到的同步状态', async () => {
    const update = vi.fn()
    const controller = new AbortController()
    const pending = requerySources('restore', [item], update, controller.signal)
    await vi.advanceTimersByTimeAsync(0)
    controller.abort()
    await pending
    expect(vi.getTimerCount()).toBe(0)
    expect(filesApi.syncStatus).toHaveBeenCalledTimes(2)
    expect(getSyncedFile).not.toHaveBeenCalled()
    expect(update).toHaveBeenLastCalledWith(item, expect.stringContaining('等待来源更新'))
    await requerySources('purge', [item], update, controller.signal)
    expect(filesApi.syncStatus).toHaveBeenCalledTimes(2)
  })
})
