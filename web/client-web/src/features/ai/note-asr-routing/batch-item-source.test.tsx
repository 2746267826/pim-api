// @vitest-environment jsdom
import { webcrypto } from 'node:crypto'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { aiApi } from '../api'
import { batchSegmentIndex, BatchItemSource } from './batch-item-source'

vi.mock('../api', () => ({ aiApi: { noteAsrTask: vi.fn(), noteAsrSegments: vi.fn() } }))
const task = { taskId: 'task-a', versionId: 'version-a', attemptId: 'try-a', executionMode: 'batch' }
const source = { taskId: task.taskId, attemptId: task.attemptId, batchId: 'batch-a', viewer: 'owner' }
const part = { index: 1, sourceFileIndex: 4, recordingId: 'recording-a', sourceOffsetSamples: 100,
  sourcePath: 'recordings/a/s0001-c000002.opus', sourceSha256: 'b'.repeat(64), samples: 16000,
  receiptKind: 'batch', providerHandle: source.batchId, evidenceId: 'proof-1', recordingSegment: 1, chunkIndex: 2,
  attempts: [], status: 'Succeeded', timelineOffsetSamples: 0, recordingOffsetSamples: 0 }
const client = () => new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
function open() {
  render(<QueryClientProvider client={client()}><BatchItemSource source={source} index={1} succeeded /></QueryClientProvider>)
}
beforeEach(() => {
  vi.mocked(aiApi.noteAsrTask).mockResolvedValue({
    ...task, revision: 'r', noteId: 'note', language: 'zh', inputSha256: 'a', manifestSha256: 'b', phase: 'Succeeded',
    canonicalInitialTaskId: task.taskId, isCanonicalInitial: true,
    totalSegments: 2, completedSegments: 2, failedSegments: 0, totalSamples: 32000, completedSamples: 32000,
    sampleRate: 16000, stopRequested: false, createdAt: '', updatedAt: '',
  })
  vi.mocked(aiApi.noteAsrSegments).mockResolvedValue({ offset: 1, total: 2, items: [part] })
})
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.resetAllMocks() })

it('只接受后端逐片生成的原样标识', () => {
  expect(batchSegmentIndex('seg-0')).toBe(0)
  expect(batchSegmentIndex('seg-100')).toBe(100)
  for (const id of ['seg-01', 'seg-1\n', 'seg-1.0', 'seg-+1', 'seg--1', 'seg-2147483648', '', 'line-2']) {
    expect(batchSegmentIndex(id)).toBeNull()
  }
})

it.each([{ providerHandle: 'batch-b' }, { receiptKind: 'local' }, { evidenceId: null }, { index: 0 }])(
  '成功项必须核对本批次、回执种类和所选项，拒绝 %o', async change => {
    vi.mocked(aiApi.noteAsrSegments).mockResolvedValue({ offset: 1, total: 2, items: [{ ...part, ...change }] })
    open()
    expect(await screen.findByText('无法将来源录音与本次批次和尝试核对。')).toBeTruthy()
    expect(screen.queryByRole('button', { name: /试听来源录音/ })).toBeNull()
    expect(screen.queryByText(part.sourceSha256, { exact: false })).toBeNull()
  })

it('先读来源元数据，点击试听后才请求固定版本文件，404 保留当前来源标识', async () => {
  vi.stubGlobal('crypto', webcrypto)
  const download = vi.fn().mockResolvedValue(new Response(null, { status: 404 }))
  vi.stubGlobal('fetch', download)
  open()
  const play = await screen.findByRole('button', { name: '试听来源录音（整块）' })
  expect(download).not.toHaveBeenCalled()
  await userEvent.click(play)
  expect(await screen.findByText('来源录音已移除或当前不可读。')).toBeTruthy()
  expect(String(download.mock.calls[0]?.[0])).toContain('/api/v1/native-notes/versions/version-a/files/4')
  expect(screen.getByText('来源 SHA256 ' + part.sourceSha256)).toBeTruthy()
  expect(document.querySelector('audio')).toBeNull()
})
