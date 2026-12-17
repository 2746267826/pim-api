// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import {
  getUnifiedRecycleBin,
  restoreUnifiedRecycleBin,
  type UnifiedRecycleBinItem,
} from '../api'
import { RecycleBinPage } from './recycle-bin-page'

vi.mock('../api', async () => {
  const actual = await vi.importActual<typeof import('../api')>('../api')
  return { ...actual, getUnifiedRecycleBin: vi.fn(), restoreUnifiedRecycleBin: vi.fn() }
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

let client: QueryClient

beforeEach(() => {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  vi.mocked(getUnifiedRecycleBin).mockResolvedValue({ page: 1, pageSize: 50, totalCount: 3, items: [note, file, calendar] })
  vi.mocked(restoreUnifiedRecycleBin).mockResolvedValue({
    results: [{ domain: 'notes', type: 'note', id: note.id, status: 'failed', message: '请重试', replayed: false, restoreScope: null }],
  })
  vi.stubGlobal('crypto', { randomUUID: vi.fn(() => 'stable-note-request') })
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
  it('allows cross-domain selection and keeps the same note request identity on retry', async () => {
    renderPage()
    await screen.findByText('会议笔记')

    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议笔记' }))
    fireEvent.click(screen.getByRole('checkbox', { name: '选择 会议录音.mp3' }))
    expect(screen.getByText('已选择 2 项，可跨领域恢复')).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '恢复所选' }))
    await waitFor(() => expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(1))
    const firstRequest = vi.mocked(restoreUnifiedRecycleBin).mock.calls[0][0]
    expect(firstRequest).toHaveLength(2)
    expect(firstRequest.find((item) => item.domain === 'notes')?.requestId).toBe('stable-note-request')

    fireEvent.click(await screen.findByRole('button', { name: '重试' }))
    await waitFor(() => expect(restoreUnifiedRecycleBin).toHaveBeenCalledTimes(2))
    expect(vi.mocked(restoreUnifiedRecycleBin).mock.calls[1][0]).toEqual([
      firstRequest.find((item) => item.domain === 'notes'),
    ])
  })
})
