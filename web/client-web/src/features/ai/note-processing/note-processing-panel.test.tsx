// @vitest-environment jsdom
import { beforeEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { NoteProcessingPanel } from './note-processing-panel'
import type { NoteProcessingStatus } from './api'

const http = vi.hoisted(() => ({
  apiGet: vi.fn(),
  apiPost: vi.fn(),
  apiPut: vi.fn(),
}))
vi.mock('@/api/client', () => http)

const ownerId = '11111111-1111-4111-8111-111111111111'
const noteId = '22222222-2222-4222-8222-222222222222'
const versionId = '33333333-3333-4333-8333-333333333333'
const otherNoteId = '77777777-7777-4777-8777-777777777777'
const otherVersionId = '88888888-8888-4888-8888-888888888888'
let client: QueryClient
const processing: NoteProcessingStatus = {
  processingId: '44444444-4444-4444-8444-444444444444',
  noteId,
  versionId,
  state: 'VendorOverallState' as NoteProcessingStatus['state'],
  autoProcessingEnabled: true,
  autoStarted: false,
  manualStartAvailable: true,
  incrementalScopeSupported: false,
  pendingReason: 'MiMo provider pending diagnostic',
  asr: {
    kind: 'Asr',
    state: 'VendorChainState' as NoteProcessingStatus['asr']['state'],
    taskId: '55555555-5555-4555-8555-555555555555',
    taskCreated: false,
    revision: null,
    phase: 'VendorPhase',
    totalItems: 1,
    completedItems: 0,
    failedItems: 1,
    hasResult: false,
    errors: ['MiMo raw ASR error'],
    waitingReason: 'provider waiting diagnostic',
    items: [],
  },
  derived: {
    kind: 'Derived',
    state: 'WaitingForAsr',
    taskId: '66666666-6666-4666-8666-666666666666',
    taskCreated: false,
    revision: null,
    phase: 'VendorDerivedPhase',
    totalItems: 1,
    completedItems: 0,
    failedItems: 0,
    hasResult: false,
    errors: [],
    waitingReason: 'MiMo provider derived wait',
    items: [],
  },
  artifacts: [],
  issues: [{ code: 'internal_code', message: 'backend issue diagnostic', task: 'Asr' }],
  createdAt: '2026-11-25T00:00:00Z',
  updatedAt: '2026-11-25T00:01:00Z',
  scope: 'FullVersion',
}

function page(showVersionDetails = false) {
  client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 }, mutations: { retry: false } } })
  return render(<QueryClientProvider client={client}>
    <NoteProcessingPanel ownerId={ownerId} serverBinding="https://synthetic.invalid"
      noteId={noteId} versionId={versionId} showVersionDetails={showVersionDetails} />
  </QueryClientProvider>)
}

beforeEach(() => {
  cleanup()
  http.apiGet.mockReset()
  http.apiPost.mockReset()
  http.apiPut.mockReset()
  http.apiGet.mockResolvedValue(processing)
})

it('hides raw processing state, backend reasons and diagnostics from ordinary users', async () => {
  page(false)

  expect(await screen.findByRole('heading', { name: '服务器笔记处理' })).toBeTruthy()
  expect(screen.getAllByText('处理状态待核对').length).toBeGreaterThan(0)
  expect(screen.getByText('处理尚未发起，请核对材料是否完整或稍后手动重试；页面不会自动重发。')).toBeTruthy()
  expect(screen.getAllByText('任务尚未开始，请刷新核对').length).toBeGreaterThan(0)
  expect(screen.getByText('部分材料或处理项尚未完成，请刷新核对；页面不会自动重发。')).toBeTruthy()
  expect(screen.getByText('处理未完整完成，请刷新核对；页面不会自动重发。')).toBeTruthy()
  expect(screen.queryByText(/MiMo/)).toBeNull()
  expect(screen.queryByText(/provider/)).toBeNull()
  expect(screen.queryByText(/Vendor/)).toBeNull()
  expect(screen.queryByText(/backend issue diagnostic/)).toBeNull()
})

it('keeps raw processing state, backend reasons and diagnostics for admins', async () => {
  page(true)

  expect(await screen.findByText('VendorOverallState')).toBeTruthy()
  expect(screen.getByText('VendorChainState')).toBeTruthy()
  expect(screen.getByText('MiMo provider pending diagnostic')).toBeTruthy()
  expect(screen.getByText('provider waiting diagnostic')).toBeTruthy()
  expect(screen.getByText('MiMo provider derived wait')).toBeTruthy()
  expect(screen.getByText('MiMo raw ASR error')).toBeTruthy()
  expect(screen.getByText('backend issue diagnostic')).toBeTruthy()
})

it('binds the status payload to the exact note and version, and retries a mismatched read', async () => {
  http.apiGet
    .mockResolvedValueOnce({ ...processing, versionId: otherVersionId })
    .mockResolvedValueOnce(processing)
  page(true)

  expect(await screen.findByText('处理状态读取失败')).toBeTruthy()
  expect(screen.getByText('处理状态与所选笔记版本不一致，请刷新核对')).toBeTruthy()
  expect(screen.queryByText('VendorOverallState')).toBeNull()
  expect(http.apiGet).toHaveBeenCalledWith(
    `/api/v1/native-notes/processing?noteId=${noteId}&versionId=${versionId}`,
    expect.objectContaining({ signal: expect.any(AbortSignal) }),
  )

  await userEvent.click(screen.getByRole('button', { name: '重试读取处理状态' }))
  expect(await screen.findByText('VendorOverallState')).toBeTruthy()
  expect(http.apiGet).toHaveBeenCalledTimes(2)
})

it('rejects a start response for another note or version and retries with the original binding', async () => {
  http.apiGet.mockResolvedValue({ ...processing, state: 'PendingProcessing' as NoteProcessingStatus['state'] })
  http.apiPost
    .mockResolvedValueOnce({ ...processing, noteId: otherNoteId })
    .mockResolvedValueOnce(processing)
  page(true)

  await userEvent.click(await screen.findByRole('button', { name: '使用账号默认模型发起' }))
  expect(await screen.findByText('发起未完成')).toBeTruthy()
  expect(screen.getByText('处理状态与所选笔记版本不一致，请刷新核对')).toBeTruthy()
  expect(screen.queryByText('VendorOverallState')).toBeNull()

  await userEvent.click(screen.getByRole('button', { name: '重试发起' }))
  await waitFor(() => expect(http.apiPost).toHaveBeenCalledTimes(2))
  await waitFor(() => expect(screen.queryByText('发起未完成')).toBeNull())
  expect(http.apiPost).toHaveBeenLastCalledWith(
    '/api/v1/native-notes/processing/start',
    { noteId, versionId },
  )
  expect(await screen.findByText('VendorOverallState')).toBeTruthy()
})

it('N02_StartRetry_SuccessResponseUpdatesCacheAndProcessingState', async () => {
  const queued: NoteProcessingStatus = {
    ...processing,
    state: 'Processing',
    manualStartAvailable: false,
    pendingReason: null,
    derived: {
      ...processing.derived,
      state: 'Queued',
      taskCreated: true,
      waitingReason: null,
    },
  }
  http.apiGet.mockResolvedValue({
    ...processing,
    state: 'PendingProcessing' as NoteProcessingStatus['state'],
    manualStartAvailable: true,
  })
  http.apiPost
    .mockRejectedValueOnce(new Error('synthetic transient start failure'))
    .mockResolvedValueOnce(queued)
  page(true)

  await userEvent.click(await screen.findByRole('button', { name: '使用账号默认模型发起' }))
  expect(await screen.findByText('发起未完成')).toBeTruthy()
  expect(screen.getByText('synthetic transient start failure')).toBeTruthy()

  await userEvent.click(screen.getByRole('button', { name: '重试发起' }))
  expect(await screen.findByText('处理中')).toBeTruthy()
  expect(screen.queryByRole('button', { name: /使用账号默认模型发起|重试发起/ })).toBeNull()
  expect(screen.getByText('排队中')).toBeTruthy()
  expect(client.getQueryData([
    'note-processing',
    ownerId,
    'https://synthetic.invalid',
    noteId,
    versionId,
  ])).toEqual(queued)
  expect(http.apiPost).toHaveBeenCalledTimes(2)
  expect(http.apiPost).toHaveBeenLastCalledWith(
    '/api/v1/native-notes/processing/start',
    { noteId, versionId },
  )
})

it('uses a generic action failure for ordinary users and keeps the backend error for admins', async () => {
  http.apiPost.mockRejectedValue(new Error('MiMo provider start failure'))
  const ordinary = page(false)

  await userEvent.click(await screen.findByRole('button', { name: '使用账号默认模型发起' }))
  expect(await screen.findByText(/发起未确认，请刷新核对/)).toBeTruthy()
  expect(screen.queryByText(/MiMo provider start failure/)).toBeNull()
  ordinary.unmount()

  const admin = page(true)
  await userEvent.click(await screen.findByRole('button', { name: '使用账号默认模型发起' }))
  expect(await screen.findByText(/MiMo provider start failure/)).toBeTruthy()
  admin.unmount()
})
