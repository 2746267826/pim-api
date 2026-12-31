// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { ApiError, bindBrowserRequestSession, type BrowserRequestSession } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import { filesApi } from '@/features/files/api'
import {
  getNativeNoteRestoreRetryState,
  getSyncedFile,
  getUnifiedRecycleBin,
  purgeUnifiedRecycleBin,
  restoreUnifiedRecycleBin,
  type NativeNoteRestoreRetryState,
  type UnifiedRecycleBinItem,
} from '../api'
import { RecycleBinPage } from './recycle-bin-page'

const auth = vi.hoisted(() => ({
  user: { id: 'owner', role: 'user' },
  browserSession: null as BrowserRequestSession | null,
}))
vi.mock('@/features/auth/auth-context', () => ({ useAuth: () => auth }))

vi.mock('@/features/files/api', () => ({
  filesApi: { startSync: vi.fn(), syncStatus: vi.fn() },
}))

vi.mock('../api', async () => {
  const actual = await vi.importActual<typeof import('../api')>('../api')
  return {
    ...actual,
    getNativeNoteRestoreRetryState: vi.fn(),
    getSyncedFile: vi.fn(),
    getUnifiedRecycleBin: vi.fn(),
    purgeUnifiedRecycleBin: vi.fn(),
    restoreUnifiedRecycleBin: vi.fn(),
  }
})

const note: UnifiedRecycleBinItem = {
  domain: 'notes', type: 'note', id: 'note-1', title: '会议笔记', recycledAt: '2026-12-10T10:00:00Z',
  location: '/工作', source: 'native', affectedCount: 1, revision: 'revision-1', sourceAccount: null, restoreScope: null,
}
const file: UnifiedRecycleBinItem = {
  domain: 'files', type: 'file', id: 'file-1', title: '会议录音.mp3', recycledAt: '2026-12-10T09:00:00Z',
  location: '/工作/会议录音.mp3', source: 'onedrive', affectedCount: 1, revision: null, sourceAccount: '工作账号',
  restoreScope: 'pim-soft-delete-only', providerId: 'account-1',
}
const sameAccount = { ...file, id: 'file-2', title: '会议资料.pdf' }
const otherAccount = { ...file, id: 'file-3', title: '旧版纪要.docx', providerId: 'account-2' }
const calendar: UnifiedRecycleBinItem = {
  domain: 'calendar', type: 'event', id: 'event-1', title: '会议', recycledAt: '2026-12-10T08:00:00Z',
  location: '工作日历', source: 'manual', affectedCount: 1, revision: null, sourceAccount: null, restoreScope: null,
}
const task: UnifiedRecycleBinItem = {
  domain: 'tasks', type: 'task', id: 'task-1', title: '整理会议纪要', recycledAt: '2026-12-10T07:00:00Z',
  location: '工作任务本', source: 'manual', affectedCount: 1, revision: null, sourceAccount: null, restoreScope: null,
}

let client: QueryClient

beforeEach(() => {
  vi.resetAllMocks()
  setApiBase('')
  auth.browserSession = bindBrowserRequestSession()
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  let syncTick = 0
  vi.mocked(filesApi.syncStatus).mockImplementation(async () => ({
    syncStatus: 'idle', lastError: null, syncedItemCount: 0,
    lastSyncAt: new Date(Date.UTC(2026, 11, 11, 8, 0, ++syncTick)).toISOString(),
  }))
  vi.mocked(filesApi.startSync).mockResolvedValue({ started: true, message: '已开始同步' })
  vi.mocked(getSyncedFile).mockResolvedValue(null)
  vi.mocked(getUnifiedRecycleBin).mockResolvedValue({ page: 1, pageSize: 50, totalCount: 4, items: [note, file, calendar, task] })
  vi.mocked(restoreUnifiedRecycleBin).mockResolvedValue({
    results: [
      { domain: 'notes', type: 'note', id: note.id, status: 'failed', message: '请重试', replayed: false, restoreScope: null },
      { domain: 'files', type: 'file', id: file.id, status: 'source_pending', message: '请在来源网盘处理', replayed: false, restoreScope: 'pim-soft-delete-only' },
    ],
  })
  vi.mocked(purgeUnifiedRecycleBin).mockResolvedValue({
    receiptId: 'purge-receipt-1', operationId: 'stable-note-request', action: 'purge',
    succeeded: 1, failed: 0, sourcePending: 1,
    items: [
      { index: 0, domain: 'note', id: note.id, title: note.title, status: 'success', action: 'purge', source: 'builtin', message: '已永久删除', errorCode: null },
      { index: 1, domain: 'file', id: file.id, title: file.title, status: 'source_pending', action: 'purge', source: 'onedrive', message: '来源网盘待确认', errorCode: null },
    ],
  })
  vi.mocked(getNativeNoteRestoreRetryState).mockResolvedValue({
    note: { status: 'Recycled', revision: 'revision-2' } as NativeNoteRestoreRetryState['note'],
    operation: { operation: 'restore_native_note', state: 'failed' } as NativeNoteRestoreRetryState['operation'],
  })
  let nextId = 0
  vi.stubGlobal('crypto', { randomUUID: vi.fn()
    .mockReturnValueOnce('stable-note-request')
    .mockReturnValueOnce('file-request')
    .mockReturnValueOnce('retry-note-request')
    .mockImplementation(() => 'next-request-' + ++nextId),
  })
})

afterEach(() => auth.browserSession?.invalidate())

afterEach(() => {
  cleanup()
  client.clear()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

function renderPage() {
  return render(
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={['/recycle-bin']}>
        <RecycleBinPage />
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

function renderItems(...items: UnifiedRecycleBinItem[]) {
  vi.mocked(getUnifiedRecycleBin).mockResolvedValue({ page: 1, pageSize: 50, totalCount: items.length, items })
  renderPage()
}

async function selectPage() {
  await screen.findAllByRole('checkbox', { name: /^选择 / })
  fireEvent.click(screen.getByRole('checkbox', { name: '选择当前页回收项' }))
}

function confirmPurge() {
  fireEvent.click(screen.getByRole('button', { name: '永久删除所选' }))
  fireEvent.change(screen.getByPlaceholderText('永久删除'), { target: { value: '永久删除' } })
  fireEvent.click(screen.getByRole('button', { name: '永久删除' }))
}

function mockPurgeReceipt(statuses: Record<string, string>) {
  vi.mocked(purgeUnifiedRecycleBin).mockImplementationOnce(async ({ operationId, items }) => {
    const results = items.map(({ domain, id }, index) => ({
      index, domain, id, action: 'purge', title: id, status: statuses[id], message: '回执 ' + id,
    }))
    return {
      operationId, receiptId: 'receipt-' + operationId, action: 'purge', items: results,
      succeeded: results.filter((item) => item.status === 'success').length,
      failed: results.filter((item) => item.status === 'failed').length,
      sourcePending: results.filter((item) => item.status === 'source_pending').length,
    }
  })
}

function mockRestoreReceipt(statuses: Record<string, string>) {
  vi.mocked(restoreUnifiedRecycleBin).mockImplementationOnce(async (items) => ({
    results: items.map(({ domain, type, id }) => ({ domain, type, id, status: statuses[id], message: '回执 ' + id })),
  }))
}

function syncedFile(item: UnifiedRecycleBinItem, providerId: string) {
  return {
    id: item.id, providerId, name: item.title, path: '/新目录/' + item.title, itemType: item.type,
    isDeleted: false, externalFileId: 'external-' + item.id, indexStatus: 'indexed',
    createdAt: '2026-12-09T10:00:00Z', modifiedAt: '2026-12-10T10:00:00Z', syncedAt: '2026-12-11T08:00:02Z',
  }
}

describe('Q03 unified recycle bin', () => {
  it('shows the four fixed domains, supports cross-domain selection, and gives each item feedback', async () => {
    renderPage()
    await screen.findByText('会议笔记')
    expect(screen.getByText('会议录音.mp3')).toBeTruthy()
    expect(screen.getByText('会议')).toBeTruthy()
    expect(screen.getByText('整理会议纪要')).toBeTruthy()
    for (const label of ['全部', '笔记', '文件', '任务', '日历']) {
      expect(screen.getByRole('button', { name: label })).toBeTruthy()
    }

    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议笔记' }))
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议录音.mp3' }))
    expect(screen.getByText('已选择 2 项，可跨领域恢复或永久删除')).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    await waitFor(() => expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(1))
    const firstRequest = vi.mocked(restoreUnifiedRecycleBin).mock.calls[0][0]
    expect(firstRequest).toHaveLength(2)
    expect(firstRequest.find((item) => item.domain === 'notes')?.requestId).toBe('stable-note-request')
    expect(await screen.findByText('失败')).toBeTruthy()
    expect(screen.getByText('来源待处理')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '重试' })).toBeNull()

    vi.mocked(restoreUnifiedRecycleBin).mockResolvedValueOnce({
      results: [{ domain: 'notes', type: 'note', id: note.id, status: 'failed', message: '仍待处理', replayed: false, restoreScope: null }],
    })
    fireEvent.click(screen.getByRole('button', { name: '检查状态并继续' }))
    await waitFor(() => expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(2))
    const retryRequest = vi.mocked(restoreUnifiedRecycleBin).mock.calls[1][0][0]
    expect(retryRequest).toMatchObject({
      domain: 'notes',
      id: note.id,
      expectedRevision: 'revision-2',
      requestId: 'retry-note-request',
    })
    expect(retryRequest.requestId).not.toBe(firstRequest.find((item) => item.domain === 'notes')?.requestId)
    expect(getNativeNoteRestoreRetryState).toHaveBeenCalledWith(note.id, 'stable-note-request')
    expect(screen.getByText('来源待处理')).toBeTruthy()
  })

  it('offers copy restoration for calendar and task conflicts', async () => {
    vi.mocked(restoreUnifiedRecycleBin).mockReset()
      .mockResolvedValueOnce({
        results: [{ domain: 'tasks', type: 'task', id: task.id, status: 'conflict', message: '恢复存在冲突', replayed: false, restoreScope: null }],
      })
      .mockResolvedValueOnce({
        results: [{ domain: 'tasks', type: 'task', id: task.id, status: 'succeeded', message: '已恢复为副本', replayed: false, restoreScope: null }],
      })

    renderPage()
    await screen.findByText('整理会议纪要')
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 整理会议纪要' }))
    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    await waitFor(() => expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(1))
    fireEvent.click(await screen.findByRole('button', { name: '恢复为副本' }))
    await waitFor(() => expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(2))
    expect(vi.mocked(restoreUnifiedRecycleBin).mock.calls[1][0][0]).toMatchObject({
      domain: 'tasks',
      type: 'task',
      id: task.id,
      restoreAsCopy: true,
    })
    expect(vi.mocked(restoreUnifiedRecycleBin).mock.calls[1][0][0].requestId)
      .not.toBe(vi.mocked(restoreUnifiedRecycleBin).mock.calls[0][0][0].requestId)
  })

  it('reuses the same note request identity after a transport failure', async () => {
    vi.mocked(restoreUnifiedRecycleBin)
      .mockRejectedValueOnce(new Error('网络中断'))
      .mockResolvedValueOnce({
        results: [{ domain: 'notes', type: 'note', id: note.id, status: 'succeeded', message: '已恢复', replayed: false, restoreScope: null }],
      })

    renderPage()
    await screen.findByText('会议笔记')
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议笔记' }))
    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    await waitFor(() => expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(1))
    const firstRequest = vi.mocked(restoreUnifiedRecycleBin).mock.calls[0][0]

    await screen.findByText('恢复结果未确认')
    await waitFor(() => expect(screen.getByRole('button', { name: '恢复所选' }).hasAttribute('disabled')).toBe(false))
    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    await waitFor(() => expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(2))
    expect(vi.mocked(restoreUnifiedRecycleBin).mock.calls[1][0]).toEqual(firstRequest)
  })

  it('does not resubmit a note restore while its operation outcome is unknown', async () => {
    vi.mocked(restoreUnifiedRecycleBin).mockResolvedValueOnce({
      results: [{ domain: 'notes', type: 'note', id: note.id, status: 'unknown', message: '结果待确认', replayed: false, restoreScope: null }],
    })
    vi.mocked(getNativeNoteRestoreRetryState).mockResolvedValueOnce({
      note: { status: 'Recycled', revision: 'revision-2' } as NativeNoteRestoreRetryState['note'],
      operation: { operation: 'restore_native_note', state: 'unknown' } as NativeNoteRestoreRetryState['operation'],
    })

    renderPage()
    await screen.findByText('会议笔记')
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议笔记' }))
    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    await waitFor(() => expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(1))

    fireEvent.click(await screen.findByRole('button', { name: '检查状态并继续' }))
    await waitFor(() => expect(getNativeNoteRestoreRetryState).toHaveBeenCalledTimes(1))
    await screen.findByText(/笔记操作状态尚不能安全重试/)
    await waitFor(() => expect(screen.getByRole('button', { name: '恢复所选' }).hasAttribute('disabled')).toBe(false))
    mockRestoreReceipt({ [task.id]: 'succeeded' })
    fireEvent.click(within(screen.getByRole('row', { name: /整理会议纪要/ })).getByRole('button', { name: '恢复' }))
    await screen.findByText('已恢复')
    expect(screen.queryByText('状态待确认')).toBeNull()
    vi.mocked(getNativeNoteRestoreRetryState).mockResolvedValueOnce({
      note: { status: 'Recycled' } as NativeNoteRestoreRetryState['note'],
      operation: { operation: 'restore_native_note', state: 'unknown' } as NativeNoteRestoreRetryState['operation'],
    })
    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    await waitFor(() => expect(getNativeNoteRestoreRetryState).toHaveBeenCalledTimes(2))
    expect(getNativeNoteRestoreRetryState).toHaveBeenLastCalledWith(note.id, 'stable-note-request')
    expect(vi.mocked(restoreUnifiedRecycleBin).mock.calls.map(([items]) => items.map(({ id }) => id)))
      .toEqual([[note.id], [task.id]])
  })

  it('shows folder restore as unverified without offering a retry', async () => {
    const folder: UnifiedRecycleBinItem = {
      domain: 'files', type: 'folder', id: 'folder-1', title: '资料夹', recycledAt: '2026-12-10T06:00:00Z',
      location: '/资料夹', source: 'onedrive', affectedCount: 2, revision: null, sourceAccount: '工作账号', restoreScope: 'pim-soft-delete-only',
    }
    vi.mocked(getUnifiedRecycleBin).mockResolvedValueOnce({ page: 1, pageSize: 50, totalCount: 1, items: [folder] })
    vi.mocked(restoreUnifiedRecycleBin).mockResolvedValueOnce({
      results: [{ domain: 'files', type: 'folder', id: folder.id, status: 'not_verified', message: '无法安全恢复文件夹', replayed: false, restoreScope: 'pim-soft-delete-only' }],
    })

    renderPage()
    await screen.findByText('资料夹')
    fireEvent.click(screen.getByRole('button', { name: '恢复' }))
    await waitFor(() => expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(1))
    expect(await screen.findByText('暂未验证')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '重试' })).toBeNull()
    expect(screen.queryByRole('button', { name: '重新查询来源' })).toBeNull()
  })

  it('rechecks a cloud restore by its submitted account and stable file id after deselection', async () => {
    mockRestoreReceipt({ [file.id]: 'source_pending' })
    vi.mocked(getSyncedFile).mockResolvedValue(syncedFile(file, 'account-1'))
    renderItems(file)
    await selectPage()
    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    const recheck = await screen.findByRole('button', { name: '重新查询来源' })
    fireEvent.click(screen.getByRole('button', { name: '清除选择' }))
    fireEvent.click(recheck)

    expect(await screen.findByText('来源目录已确认恢复至 /新目录/会议录音.mp3')).toBeTruthy()
    expect(screen.getByText('已恢复')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '重新查询来源' })).toBeNull()
    expect(vi.mocked(filesApi.startSync).mock.calls).toEqual([['account-1']])
    expect(filesApi.syncStatus).toHaveBeenCalledWith('account-1')
    expect(vi.mocked(getSyncedFile).mock.calls[0][0]).toBe(file.id)
    expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(1)
    expect(purgeUnifiedRecycleBin).not.toHaveBeenCalled()
  })

  it('retries failed restores together and verifies each cloud item independently of other accounts and successes', async () => {
    mockRestoreReceipt({
      [note.id]: 'failed', [task.id]: 'succeeded', [calendar.id]: 'failed',
      [file.id]: 'source_pending', [sameAccount.id]: 'source_pending', [otherAccount.id]: 'source_pending',
    })
    mockRestoreReceipt({ [note.id]: 'succeeded', [calendar.id]: 'succeeded' })
    vi.mocked(getSyncedFile).mockImplementation(async (id) => {
      if (id === file.id) return syncedFile(file, 'account-1')
      if (id === otherAccount.id) return syncedFile(otherAccount, 'account-1')
      return null
    })
    renderItems(note, task, calendar, file, sameAccount, otherAccount)
    await selectPage()
    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    fireEvent.click(await screen.findByRole('button', { name: '重试未完成项（5）' }))
    await screen.findByRole('button', { name: '重试未完成项（2）' })

    const [original, retry] = vi.mocked(restoreUnifiedRecycleBin).mock.calls.map(([items]) => items)
    expect(retry.map(({ id }) => id)).toEqual([note.id, calendar.id])
    expect(retry[0].expectedRevision).toBe('revision-2')
    expect(retry[0].requestId).not.toBe(original[0].requestId)
    expect(retry[1].requestId).not.toBe(original[2].requestId)
    expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(2)
    expect(filesApi.startSync).toHaveBeenCalledTimes(2)
    expect(filesApi.startSync).toHaveBeenCalledWith('account-1')
    expect(filesApi.startSync).toHaveBeenCalledWith('account-2')
    expect(getSyncedFile).toHaveBeenCalledTimes(3)
    expect(screen.getAllByText('已恢复')).toHaveLength(4)
    expect(screen.getAllByText('来源待处理')).toHaveLength(2)
    expect(screen.getByText(/与原来源账号或文件身份不符/)).toBeTruthy()
    expect(screen.getByText('已选择 2 项，可跨领域恢复或永久删除')).toBeTruthy()
  })

  it('keeps a cloud item on its source check when the user restores it again alongside a new item', async () => {
    mockRestoreReceipt({ [file.id]: 'source_pending' })
    mockRestoreReceipt({ [task.id]: 'succeeded' })
    renderItems(file, task)
    fireEvent.click(await screen.findByRole('checkbox', { name: '选择 会议录音.mp3' }))
    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    await screen.findByText('来源待处理')
    fireEvent.click(screen.getByRole('button', { name: '关闭' }))
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 整理会议纪要' }))
    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    await screen.findByText(/来源目录中尚未确认/)
    expect(screen.getByText('已恢复')).toBeTruthy()
    expect(vi.mocked(restoreUnifiedRecycleBin).mock.calls[1][0].map(({ id }) => id)).toEqual([task.id])
    expect(vi.mocked(filesApi.startSync).mock.calls).toEqual([['account-1']])
  })

  it('replays the full restore attempt unchanged when the selection changes after network loss', async () => {
    vi.mocked(restoreUnifiedRecycleBin).mockRejectedValueOnce(new Error('恢复请求中断'))
    mockRestoreReceipt({ [note.id]: 'succeeded', [task.id]: 'succeeded', [file.id]: 'source_pending' })
    renderItems(note, task, file)
    await selectPage()
    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    await screen.findByText('恢复结果未确认')
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议笔记' }))
    expect(screen.getByRole('button', { name: '恢复所选' }).hasAttribute('disabled')).toBe(true)
    fireEvent.click(screen.getByRole('button', { name: '使用同一操作重试' }))
    await screen.findByText('来源待处理')
    const calls = vi.mocked(restoreUnifiedRecycleBin).mock.calls
    expect(calls).toHaveLength(2)
    expect(calls[0][0]).toHaveLength(3)
    expect(calls[1][0]).toEqual(calls[0][0])
    expect(filesApi.startSync).not.toHaveBeenCalled()
  })

  it('requires explicit confirmation and submits purge with per-item receipt', async () => {
    renderPage()
    await screen.findByText('会议笔记')
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议笔记' }))
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议录音.mp3' }))
    fireEvent.click(screen.getByRole('button', { name: '永久删除所选' }))

    expect(screen.getByText('将永久删除 2 项，成功后无法从 PIM 回收站恢复。')).toBeTruthy()
    const confirmationInput = screen.getAllByRole('textbox')[0]
    expect(confirmationInput).toBeTruthy()
    const confirmationButton = screen.getByRole('button', { name: '永久删除' })
    expect((confirmationButton as HTMLButtonElement).disabled).toBe(true)

    fireEvent.change(confirmationInput, { target: { value: '永久删除' } })
    fireEvent.click(screen.getByRole('button', { name: '永久删除' }))
    await waitFor(() => expect(purgeUnifiedRecycleBin).toHaveBeenCalledTimes(1))

    const request = vi.mocked(purgeUnifiedRecycleBin).mock.calls[0][0]
    expect(request.operationId).toBe('stable-note-request')
    expect(request.items).toEqual([
      { domain: 'note', id: note.id, expectedDeletedAt: note.recycledAt },
      { domain: 'file', id: file.id, expectedDeletedAt: file.recycledAt },
    ])
    expect(await screen.findByText('永久删除结果')).toBeTruthy()
    expect(screen.getAllByText('已永久删除').length).toBe(2)
    expect(screen.getByText('来源待处理')).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '重新查询来源' }))
    await screen.findByText('来源目录已同步，永久删除结果仍需在来源网盘的回收站确认。')
    expect(vi.mocked(filesApi.startSync).mock.calls).toEqual([['account-1']])
    expect(filesApi.syncStatus).toHaveBeenCalledWith('account-1')
    expect(purgeUnifiedRecycleBin).toHaveBeenCalledTimes(1)
    expect(screen.getByText('成功 1 · 失败 0 · 来源待处理 1')).toBeTruthy()
    expect(screen.getByText('来源待处理')).toBeTruthy()
  })

  it('checks one cloud-only purge without replaying the completed purge receipt', async () => {
    const google = { ...file, source: 'google', providerId: 'google-account' }
    mockPurgeReceipt({ [google.id]: 'source_pending' })
    vi.mocked(filesApi.startSync).mockRejectedValueOnce(new Error('来源授权已失效'))
    renderItems(google)
    await selectPage()
    confirmPurge()
    fireEvent.click(await screen.findByRole('button', { name: '重新查询来源' }))
    await screen.findByText(/来源授权已失效/)
    expect(vi.mocked(filesApi.startSync).mock.calls).toEqual([['google-account']])
    expect(screen.getByText('成功 0 · 失败 0 · 来源待处理 1')).toBeTruthy()
    expect(screen.queryByText('永久删除结果未确认')).toBeNull()
    expect(screen.queryByText('已永久删除')).toBeNull()
    expect(purgeUnifiedRecycleBin).toHaveBeenCalledTimes(1)
  })

  it('does not infer a missing provider id from the provider key or account name', async () => {
    mockPurgeReceipt({ [file.id]: 'source_pending' })
    renderItems({ ...file, providerId: null })
    await selectPage()
    confirmPurge()
    fireEvent.click(await screen.findByRole('button', { name: '重新查询来源' }))
    await screen.findByText(/缺少可核对的来源账号/)
    expect(filesApi.syncStatus).not.toHaveBeenCalled()
    expect(filesApi.startSync).not.toHaveBeenCalled()
    expect(purgeUnifiedRecycleBin).toHaveBeenCalledTimes(1)
    expect(screen.getByText('来源待处理')).toBeTruthy()
  })

  it('retries only ordinary failures in one fresh purge and updates each pending account as it finishes', async () => {
    mockPurgeReceipt({
      [note.id]: 'success', [calendar.id]: 'failed', [task.id]: 'failed',
      [file.id]: 'source_pending', [sameAccount.id]: 'source_pending', [otherAccount.id]: 'source_pending',
    })
    mockPurgeReceipt({ [calendar.id]: 'success', [task.id]: 'failed' })
    mockPurgeReceipt({ [task.id]: 'success' })
    let releaseSecond!: () => void
    const waiting = new Promise<void>((resolve) => { releaseSecond = resolve })
    vi.mocked(filesApi.startSync).mockImplementation(async (providerId) => {
      if (providerId === 'account-2') {
        await waiting
        throw new Error('账号二同步失败')
      }
      return { started: true, message: '已开始同步' }
    })
    renderItems(note, calendar, task, file, sameAccount, otherAccount)
    await selectPage()
    confirmPurge()
    const retryAll = await screen.findByRole('button', { name: '重试未完成项（5）' })
    fireEvent.click(retryAll)
    fireEvent.click(retryAll)
    await screen.findByText('成功 2 · 失败 1 · 来源待处理 3')
    await waitFor(() => expect(screen.getAllByText(/来源目录已同步/)).toHaveLength(2))
    expect(screen.getByRole('button', { name: '单项重试' }).hasAttribute('disabled')).toBe(true)
    expect(screen.getByRole('button', { name: '重试未完成项（4）' }).hasAttribute('disabled')).toBe(true)
    expect(vi.mocked(filesApi.startSync).mock.calls).toEqual([['account-1'], ['account-2']])
    const calls = vi.mocked(purgeUnifiedRecycleBin).mock.calls
    expect(calls).toHaveLength(2)
    expect(calls[1][0].operationId).not.toBe(calls[0][0].operationId)
    expect(calls[1][0].items).toEqual([
      { domain: 'calendar', id: calendar.id, expectedDeletedAt: calendar.recycledAt },
      { domain: 'task', id: task.id, expectedDeletedAt: task.recycledAt },
    ])
    releaseSecond()
    await screen.findByText(/账号二同步失败/)
    expect(screen.getAllByText(/来源目录已同步/)).toHaveLength(2)
    await waitFor(() => expect(screen.getByRole('button', { name: '单项重试' }).hasAttribute('disabled')).toBe(false))
    fireEvent.click(screen.getByRole('button', { name: '单项重试' }))
    await screen.findByText('成功 3 · 失败 0 · 来源待处理 3')
    expect(calls[2][0].items).toEqual([calls[1][0].items[1]])
    expect(calls[2][0].operationId).not.toBe(calls[1][0].operationId)
    expect(filesApi.startSync).toHaveBeenCalledTimes(2)
    expect(screen.getByText(/账号二同步失败/)).toBeTruthy()
  })

  it('checks all pending items once per account when there are no ordinary failures', async () => {
    mockPurgeReceipt({ [file.id]: 'source_pending', [sameAccount.id]: 'source_pending', [otherAccount.id]: 'source_pending' })
    vi.mocked(getSyncedFile).mockImplementation(async (id) =>
      id === sameAccount.id ? syncedFile(sameAccount, 'account-1') : null)
    renderItems(file, sameAccount, otherAccount)
    await selectPage()
    confirmPurge()
    fireEvent.click(await screen.findByRole('button', { name: '重试未完成项（3）' }))
    await screen.findByText(/来源目录中仍可见该项/)
    expect(screen.getAllByText(/来源目录已同步/)).toHaveLength(2)
    expect(getSyncedFile).toHaveBeenCalledTimes(3)
    expect(vi.mocked(filesApi.startSync).mock.calls).toEqual([['account-1'], ['account-2']])
    expect(purgeUnifiedRecycleBin).toHaveBeenCalledTimes(1)
    expect(screen.getByText('成功 0 · 失败 0 · 来源待处理 3')).toBeTruthy()
  })

  it('uses the original full purge request after network loss even if another item is selected', async () => {
    vi.mocked(purgeUnifiedRecycleBin)
      .mockRejectedValueOnce(new Error('网络中断'))
      .mockRejectedValueOnce(new ApiError('批次仍在处理中', 40904, 409))
    renderPage()
    await screen.findByText('会议笔记')
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议笔记' }))
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议录音.mp3' }))
    confirmPurge()
    await screen.findByText('永久删除结果未确认')
    fireEvent.click(screen.getByRole('button', { name: '清除选择' }))
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 整理会议纪要' }))
    expect(screen.getByRole('button', { name: '永久删除所选' }).hasAttribute('disabled')).toBe(true)
    fireEvent.click(screen.getByRole('button', { name: '使用同一操作重试' }))
    await screen.findByText(/批次仍在处理中/)
    expect(screen.getByRole('button', { name: '永久删除所选' }).hasAttribute('disabled')).toBe(true)
    fireEvent.click(screen.getByRole('button', { name: '使用同一操作重试' }))
    await screen.findByText('来源待处理')
    const calls = vi.mocked(purgeUnifiedRecycleBin).mock.calls
    expect(calls).toHaveLength(3)
    expect(calls[0][0].items.map(({ id }) => id)).toEqual([note.id, file.id])
    expect(calls[1][0]).toEqual(calls[0][0])
    expect(calls[2][0]).toEqual(calls[0][0])
    expect(filesApi.startSync).not.toHaveBeenCalled()
    expect(screen.queryByText('永久删除结果未确认')).toBeNull()
  })

  it('keeps a lost failure-only retry separate from concurrent cloud feedback and earlier successes', async () => {
    mockPurgeReceipt({ [note.id]: 'success', [file.id]: 'source_pending', [task.id]: 'failed' })
    vi.mocked(purgeUnifiedRecycleBin).mockRejectedValueOnce(new Error('重试回执丢失'))
    mockPurgeReceipt({ [task.id]: 'success' })
    renderItems(note, file, task)
    await selectPage()
    confirmPurge()
    fireEvent.click(await screen.findByRole('button', { name: '重试未完成项（2）' }))
    await screen.findByText('永久删除结果未确认')
    await screen.findByText(/来源目录已同步/)
    expect(screen.getByRole('button', { name: '单项重试' }).hasAttribute('disabled')).toBe(true)
    await waitFor(() => expect(screen.getByRole('button', { name: '使用同一操作重试' }).hasAttribute('disabled')).toBe(false))
    fireEvent.click(screen.getByRole('button', { name: '使用同一操作重试' }))
    await screen.findByText('成功 2 · 失败 0 · 来源待处理 1')
    const calls = vi.mocked(purgeUnifiedRecycleBin).mock.calls
    expect(calls[1][0].items).toEqual([{ domain: 'task', id: task.id, expectedDeletedAt: task.recycledAt }])
    expect(calls[2][0]).toEqual(calls[1][0])
    expect(filesApi.startSync).toHaveBeenCalledTimes(1)
    expect(screen.getByText(/来源目录已同步/)).toBeTruthy()
  })

  it('keeps an unknown historical deletion time while sending its separate version token in a mixed purge', async () => {
    const legacy: UnifiedRecycleBinItem = {
      ...file, source: 'local', restoreScope: 'pim-local-storage', recycledAt: null,
      expectedDeletedAt: '2026-08-10T09:30:50.1234567Z',
    }
    const another = { ...sameAccount, expectedDeletedAt: '2026-12-10T09:00:01Z' }
    mockPurgeReceipt({ [legacy.id]: 'success', [note.id]: 'success', [another.id]: 'source_pending' })
    renderItems(legacy, note, another)
    await selectPage()
    expect(screen.getByText('时间未知')).toBeTruthy()
    expect(screen.queryByText('请刷新后确认删除版本')).toBeNull()
    confirmPurge()
    await screen.findByText('成功 2 · 失败 0 · 来源待处理 1')
    expect(vi.mocked(purgeUnifiedRecycleBin).mock.calls[0][0].items).toEqual([
      { domain: 'file', id: legacy.id, expectedDeletedAt: legacy.expectedDeletedAt },
      { domain: 'note', id: note.id, expectedDeletedAt: note.recycledAt },
      { domain: 'file', id: another.id, expectedDeletedAt: another.expectedDeletedAt },
    ])
  })

  it('blocks the full selection if an item has neither deletion time nor a version token', async () => {
    renderItems(note, { ...file, recycledAt: null, expectedDeletedAt: null })
    await selectPage()
    expect(screen.getByText('请刷新后确认删除版本')).toBeTruthy()
    expect(screen.getByRole('button', { name: '永久删除所选' }).hasAttribute('disabled')).toBe(true)
    expect(purgeUnifiedRecycleBin).not.toHaveBeenCalled()
  })
})
