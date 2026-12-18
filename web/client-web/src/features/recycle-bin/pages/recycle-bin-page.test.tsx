// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import {
  getNativeNoteRestoreRetryState,
  getUnifiedRecycleBin,
  purgeUnifiedRecycleBin,
  restoreUnifiedRecycleBin,
  type NativeNoteRestoreRetryState,
  type UnifiedRecycleBinItem,
} from '../api'
import { RecycleBinPage } from './recycle-bin-page'

vi.mock('../api', async () => {
  const actual = await vi.importActual<typeof import('../api')>('../api')
  return {
    ...actual,
    getNativeNoteRestoreRetryState: vi.fn(),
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
  location: '/工作/会议录音.mp3', source: 'onedrive', affectedCount: 1, revision: null, sourceAccount: '工作账号', restoreScope: 'pim-soft-delete-only',
}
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
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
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
  vi.stubGlobal('crypto', { randomUUID: vi.fn()
    .mockReturnValueOnce('stable-note-request')
    .mockReturnValueOnce('file-request')
    .mockReturnValueOnce('retry-note-request')
    .mockReturnValue('next-note-request'),
  })
})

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
    expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(1)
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
    expect(screen.getByText('暂未验证')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '重试' })).toBeNull()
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
    expect(screen.getByText('永久删除结果')).toBeTruthy()
    expect(screen.getAllByText('已永久删除').length).toBe(2)
    expect(screen.getByText('来源待处理')).toBeTruthy()
  })

  it('reuses the same purge operation identity for an unknown result', async () => {
    vi.mocked(purgeUnifiedRecycleBin)
      .mockRejectedValueOnce(new Error('网络中断'))
      .mockResolvedValueOnce({
        receiptId: 'purge-receipt-2', operationId: 'stable-note-request', action: 'purge',
        succeeded: 1, failed: 0, sourcePending: 0,
        items: [{ index: 0, domain: 'note', id: note.id, title: note.title, status: 'success', action: 'purge', source: 'builtin', message: '已永久删除', errorCode: null }],
      })

    renderPage()
    await screen.findByText('会议笔记')
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议笔记' }))
    fireEvent.click(screen.getByRole('button', { name: '永久删除所选' }))
    fireEvent.change(screen.getAllByRole('textbox')[0], { target: { value: '永久删除' } })
    fireEvent.click(screen.getByRole('button', { name: '永久删除' }))
    await waitFor(() => expect(purgeUnifiedRecycleBin).toHaveBeenCalledTimes(1))
    expect(screen.getByText(/结果未确认/)).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '使用同一操作重试' }))
    await waitFor(() => expect(purgeUnifiedRecycleBin).toHaveBeenCalledTimes(2))
    expect(vi.mocked(purgeUnifiedRecycleBin).mock.calls[1][0].operationId).toBe(
      vi.mocked(purgeUnifiedRecycleBin).mock.calls[0][0].operationId,
    )
  })
})
