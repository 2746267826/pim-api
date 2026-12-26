// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ApiError } from '@/api/client'
import { NoteAsrTasks, TaskDetail } from './note-asr-tasks'
import type { AsrPreset, Model, ModelSettings, NoteAsrSegments, NoteAsrTask } from './api'

const api = vi.hoisted(() => ({
  noteAsrSources: vi.fn(), noteAsrTasks: vi.fn(), asrPresets: vi.fn(), noteAsrStart: vi.fn(),
  noteAsrTask: vi.fn(), noteAsrSegments: vi.fn(), noteAsrRetry: vi.fn(), noteAsrStop: vi.fn(),
  noteAsrTranscriptHistory: vi.fn(), noteAsrUndoTranscript: vi.fn(), noteAsrRedoTranscript: vi.fn(),
  noteAsrSpeakers: vi.fn(), noteAsrAssignSpeaker: vi.fn(),
  asrRouteConfig: vi.fn(), noteAsrDestinations: vi.fn(), asrReprocessHistory: vi.fn(), asrRoutingAttempts: vi.fn(),
}))
const recordingPlayer = vi.hoisted(() => ({ render: vi.fn<(props: unknown) => void>() }))
vi.mock('./api', () => ({ aiApi: api }))
vi.mock('./note-asr-recording-player', () => ({
  NoteAsrRecordingPlayer: (props: unknown) => {
    recordingPlayer.render(props)
    return null
  },
}))
const owner = '11111111-1111-4111-8111-111111111111', version = '22222222-2222-4222-8222-222222222222', id = '33333333-3333-4333-8333-333333333333'
let qc: QueryClient, model: Model, settings: ModelSettings, task: NoteAsrTask
const showDetail = vi.fn()
beforeEach(() => {
  vi.resetAllMocks()
  recordingPlayer.render.mockClear()
  Object.defineProperties(HTMLElement.prototype, { hasPointerCapture: { configurable: true, value: () => false }, setPointerCapture: { configurable: true, value: () => undefined },
    releasePointerCapture: { configurable: true, value: () => undefined }, scrollIntoView: { configurable: true, value: () => undefined } })
  qc = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
  const preset: AsrPreset = { id: 'mimo-asr', version: '1', name: 'MiMo', defaultBaseUrl: 'https://synthetic.invalid/v1/', operationPath: 'chat/completions', defaultModel: 'mimo-v2.5-asr',
    models: ['mimo-v2.5-asr'], formats: ['wav'], languages: ['auto', 'zh'], maxAudioBytes: 4 * 1024 * 1024, streaming: false }
  model = { id, revision: version, name: '语音模型', baseUrl: preset.defaultBaseUrl, model: preset.defaultModel, enabled: true, capabilities: ['Transcription'], hasApiKey: true,
    timeoutSeconds: 30, maxOutputTokens: 100, createdAt: '2026-10-28T00:00:00Z', updatedAt: '2026-10-28T00:00:00Z', asrPresetId: preset.id }
  settings = { revision: version, enabled: true, textModelId: null, visionModelId: null, transcriptionModelId: id }
  task = { taskId: id, revision: version, noteId: id, versionId: version, inputSha256: 'a'.repeat(64), manifestSha256: 'b'.repeat(64), phase: 'NeedsAttention', language: 'auto',
    destination: { modelId: id, modelRevision: version, endpoint: model.baseUrl + preset.operationPath, presetId: preset.id, presetVersion: '1', confirmed: true },
    createdAt: '2026-10-28T00:00:00Z', updatedAt: '2026-10-28T00:00:00Z', totalSegments: 2, completedSegments: 1, failedSegments: 1,
    totalSamples: 1920000, completedSamples: 960000, sampleRate: 16000, stopRequested: false, isCanonicalInitial: true,
    backgroundProcessingAvailable: true }
  api.asrPresets.mockResolvedValue([preset]); api.noteAsrTasks.mockResolvedValue([])
  api.noteAsrSources.mockResolvedValue({ total: 1, offset: 0, items: [{ noteId: id, versionId: version, title: '课堂材料', createdAt: task.createdAt, isCurrent: true, hasConflict: false, recordings: 1, totalSamples: 1920000, sampleRate: 16000 }] })
  api.noteAsrTask.mockResolvedValue(task); api.noteAsrStart.mockResolvedValue(task); api.noteAsrRetry.mockResolvedValue(task)
  api.noteAsrTranscriptHistory.mockResolvedValue({ revision: version, canUndo: false, canRedo: false })
  api.noteAsrUndoTranscript.mockResolvedValue({ revision: version, canUndo: false, canRedo: false })
  api.noteAsrRedoTranscript.mockResolvedValue({ revision: version, canUndo: false, canRedo: false })
  api.noteAsrSpeakers.mockResolvedValue({ revision: version, items: [] })
  api.noteAsrAssignSpeaker.mockResolvedValue(task)
  api.asrRouteConfig.mockResolvedValue({
    revision: version, defaultRoute: 'cloud-asr', localModelId: null, localModelRevision: null,
    cloudConfigured: true, cloudModelId: id, consentVersion: 'consent-1', updatedAt: task.createdAt,
  })
  api.noteAsrDestinations.mockResolvedValue({ total: 0, items: [] })
  api.asrReprocessHistory.mockResolvedValue({ parentTaskId: id, total: 0, offset: 0, limit: 10, items: [] })
  api.asrRoutingAttempts.mockResolvedValue([])
  api.noteAsrSegments.mockResolvedValue({ total: 2, offset: 0, items: [0, 1].map((index) => ({ index, recordingId: id, recordingSegment: 1, chunkIndex: index + 1, sourceFileIndex: index,
    sourcePath: `recordings/source-${index}.wav`, sourceSha256: 'a'.repeat(64), sourceOffsetSamples: 0, recordingOffsetSamples: index * 960000, timelineOffsetSamples: index * 960000,
    samples: 960000, status: index === 0 ? 'Succeeded' : 'Incomplete', transcript: index === 0 ? '保留成功分片原文' : null,
    attempts: [{ requestId: version + index, logId: id, status: index === 0 ? 'Succeeded' : 'Incomplete', errorMessage: index === 0 ? null : '结果未知，请核对' }] })) })
})
afterEach(() => { cleanup(); qc.clear() })
function page() { return render(<QueryClientProvider client={qc}><NoteAsrTasks userId={owner} models={[model]} settings={settings} showDetail={showDetail} /></QueryClientProvider>) }
async function choose() {
  await screen.findByRole('combobox', { name: '固定材料版本' }); await userEvent.click(screen.getByRole('combobox', { name: '固定材料版本' }))
  await userEvent.click(await screen.findByRole('option', { name: /课堂材料/ }))
}

it('binds fixed material, identity and destination consent, with no sending before explicit confirmation', async () => {
  page(); await choose()
  expect((screen.getByRole('button', { name: '开始后台转写' }) as HTMLButtonElement).disabled).toBe(true)
  await userEvent.click(screen.getByRole('checkbox', { name: '确认将该固定版本的全部录音发送至上述模型' }))
  await userEvent.click(screen.getByRole('button', { name: '开始后台转写' }))
  await screen.findByLabelText('录音1转写')
  expect(api.noteAsrStart).toHaveBeenCalledOnce()
  expect(api.noteAsrStart.mock.calls[0]?.[0]).toEqual(expect.objectContaining({ expectedUserId: owner, versionId: version, consent: task.destination }))
  expect(screen.getByText('保留成功分片原文')).toBeTruthy()
})

it('groups transcript pages by recording and joins later segments into the same transcript', async () => {
  const makeSegment = (index: number, recordingId: string, transcript: string): NoteAsrSegments['items'][number] => ({
    index, recordingId, recordingSegment: 1, chunkIndex: index + 1, sourceFileIndex: index,
    sourcePath: 'recordings/source-' + index + '.wav', sourceSha256: 'a'.repeat(64), sourceOffsetSamples: 0,
    recordingOffsetSamples: index * 960000, timelineOffsetSamples: index * 960000, samples: 960000,
    status: 'Succeeded', transcript, attempts: [],
  })
  const firstPage = Array.from({ length: 10 }, (_, index) => makeSegment(
    index,
    index === 9 ? version : id,
    index === 9 ? '另一段录音的内容' : '录音内容' + (index + 1),
  ))
  const nextPage = makeSegment(10, id, '第一段录音的后续内容')
  api.noteAsrSegments.mockImplementation(async (_taskId: string, offset: number) => ({
    total: 11,
    offset,
    items: offset === 0 ? firstPage : [nextPage],
  }))

  render(<QueryClientProvider client={qc}>
    <TaskDetail id={task.taskId} userId={owner} serverBinding="https://synthetic.invalid" prefix={['ai', owner, 'note-asr-owner']} />
  </QueryClientProvider>)

  const firstTranscript = await screen.findByLabelText('录音1转写')
  expect(firstTranscript.textContent).toContain('录音内容1')
  expect(firstTranscript.textContent).toContain('录音内容9')
  expect((await screen.findByLabelText('录音2转写')).textContent).toContain('另一段录音的内容')

  await userEvent.click(screen.getByRole('button', { name: '加载更多转写' }))
  await waitFor(() => expect(screen.getByLabelText('录音1转写').textContent).toContain('第一段录音的后续内容'))
  expect(screen.getByLabelText('录音1转写').textContent).toContain('录音内容1')

  const refreshedNextPage = { ...nextPage, transcript: '第一段录音刷新后的内容' }
  api.noteAsrSegments.mockImplementation(async (_taskId: string, offset: number) => ({
    total: 11,
    offset,
    items: offset === 0 ? firstPage : [refreshedNextPage],
  }))
  await qc.invalidateQueries({ queryKey: ['ai', owner, 'note-asr-owner', task.taskId, 'segments'] })
  await waitFor(() => expect(screen.getByLabelText('录音1转写').textContent).toContain('第一段录音刷新后的内容'))
  expect(api.noteAsrSegments.mock.calls.some(([taskId, offset]) => taskId === task.taskId && offset === 10)).toBe(true)
})

it('opens the fixed-version player at a clicked transcript segment and can request the same location again', async () => {
  const segment = {
    index: 0, recordingId: id, recordingSegment: 1, chunkIndex: 1, sourceFileIndex: 0,
    sourcePath: 'recordings/source-0.wav', sourceSha256: 'a'.repeat(64), sourceOffsetSamples: 321,
    recordingOffsetSamples: 321, timelineOffsetSamples: 321, samples: 960000,
    status: 'Succeeded', transcript: '可以直接播放的正文', attempts: [],
  } satisfies NoteAsrSegments['items'][number]
  api.noteAsrSegments.mockResolvedValue({ total: 1, offset: 0, items: [segment] })
  render(<QueryClientProvider client={qc}>
    <TaskDetail id={task.taskId} userId={owner} serverBinding="https://synthetic.invalid" prefix={['ai', owner, 'note-asr-owner']} />
  </QueryClientProvider>)

  const transcript = await screen.findByRole('button', { name: /播放转写片段：可以直接播放的正文/ })
  await userEvent.click(transcript)
  await waitFor(() => expect(recordingPlayer.render.mock.calls.at(-1)?.[0]).toMatchObject({
    task,
    segment,
    recordingNumber: 1,
    requestKey: 1,
  }))

  await userEvent.click(transcript)
  await waitFor(() => expect(recordingPlayer.render.mock.calls.at(-1)?.[0]).toMatchObject({ requestKey: 2 }))
})

it('starts playback at the clicked sentence estimate within its logical segment', async () => {
  const segment = {
    index: 0, recordingId: id, recordingSegment: 1, chunkIndex: 1, sourceFileIndex: 0,
    sourcePath: 'recordings/source-0.wav', sourceSha256: 'a'.repeat(64), sourceOffsetSamples: 0,
    recordingOffsetSamples: 32_000, timelineOffsetSamples: 32_000, samples: 960_000,
    status: 'Succeeded', transcript: '第一句\n第二句', attempts: [],
    sentences: [
      { id: 'result:0', ordinal: 0, startSeconds: 32_000 / 16_000, endSeconds: 33_600 / 16_000, text: '第一句' },
      { id: 'result:1', ordinal: 1, startSeconds: 33_600 / 16_000, endSeconds: 35_200 / 16_000, text: '第二句' },
    ],
  } satisfies NoteAsrSegments['items'][number] & { sentences: NonNullable<NoteAsrSegments['items'][number]['sentences']> }
  api.noteAsrSegments.mockResolvedValue({ total: 1, offset: 0, items: [segment] })
  render(<QueryClientProvider client={qc}>
    <TaskDetail id={task.taskId} userId={owner} serverBinding="https://synthetic.invalid" prefix={['ai', owner, 'note-asr-owner']} />
  </QueryClientProvider>)

  await userEvent.click(await screen.findByRole('button', { name: /播放句子：第二句/ }))

  await waitFor(() => expect(recordingPlayer.render.mock.calls.at(-1)?.[0]).toMatchObject({
    segment,
    startSamples: 33_600,
    requestKey: 1,
  }))
})

it('retries an unknown transcript history operation with the same operation id and revision', async () => {
  api.noteAsrTranscriptHistory.mockResolvedValue({ revision: version, canUndo: true, canRedo: false })
  api.noteAsrUndoTranscript.mockRejectedValueOnce(new ApiError('连接中断', -1, 0))
    .mockResolvedValueOnce({ revision: version, canUndo: false, canRedo: true })
  render(<QueryClientProvider client={qc}>
    <TaskDetail id={task.taskId} userId={owner} serverBinding="https://synthetic.invalid" prefix={['ai', owner, 'note-asr-owner']} />
  </QueryClientProvider>)

  const undo = await screen.findByRole('button', { name: '撤销文字修改' })
  await userEvent.click(undo)
  await screen.findByText(/连接中断/)
  await userEvent.click(undo)

  await waitFor(() => expect(api.noteAsrUndoTranscript).toHaveBeenCalledTimes(2))
  expect(api.noteAsrUndoTranscript.mock.calls[1]?.[1]).toEqual(api.noteAsrUndoTranscript.mock.calls[0]?.[1])
})

it('retries an unknown speaker assignment with the same request and accepts a new name', async () => {
  const segment = {
    index: 0, recordingId: id, recordingSegment: 1, chunkIndex: 1, sourceFileIndex: 0,
    sourcePath: 'recordings/source-0.wav', sourceSha256: 'a'.repeat(64), sourceOffsetSamples: 0,
    recordingOffsetSamples: 0, timelineOffsetSamples: 0, samples: 960000, status: 'Succeeded',
    transcript: '请叫我老师', attempts: [],
    sentences: [{ id: 'result:0', ordinal: 0, startSeconds: 0, endSeconds: 1,
      text: '请叫我老师', modelSpeaker: 'A', speakerId: null, hasSpeakerOverride: false }],
  } satisfies NoteAsrSegments['items'][number] & { sentences: NonNullable<NoteAsrSegments['items'][number]['sentences']> }
  api.noteAsrSegments.mockResolvedValue({ total: 1, offset: 0, items: [segment] })
  api.noteAsrAssignSpeaker.mockRejectedValueOnce(new ApiError('连接中断', -1, 0))
    .mockRejectedValueOnce(new ApiError('连接中断', -1, 0))
    .mockResolvedValueOnce(task)
  render(<QueryClientProvider client={qc}>
    <TaskDetail id={task.taskId} userId={owner} serverBinding="https://synthetic.invalid" prefix={['ai', owner, 'note-asr-owner']} />
  </QueryClientProvider>)

  await userEvent.click(await screen.findByRole('button', { name: '说话人' }))
  const speakerSelect = await screen.findByRole('combobox', { name: '归属本篇说话人' })
  await userEvent.click(speakerSelect)
  await userEvent.click(await screen.findByRole('option', { name: '新建名称' }))
  await userEvent.type(await screen.findByLabelText('新名称'), '老师')
  const save = screen.getByRole('button', { name: '保存归属' })

  await userEvent.click(save)
  await screen.findByText(/连接中断/)
  await userEvent.click(save)

  await waitFor(() => expect(api.noteAsrAssignSpeaker).toHaveBeenCalledTimes(3))
  const firstRequest = api.noteAsrAssignSpeaker.mock.calls[0]?.[3]
  expect(api.noteAsrAssignSpeaker.mock.calls[1]?.[3]).toEqual(firstRequest)
  expect(api.noteAsrAssignSpeaker.mock.calls[2]?.[3]).toEqual(firstRequest)
  expect(firstRequest).toEqual(expect.objectContaining({
    expectedUserId: owner, expectedRevision: version, expectedSpeakerRevision: version,
    name: '老师', speakerId: null, restoreModelSpeaker: false,
  }))
})

it('keeps audition available for a successful empty transcript', async () => {
  const segment = {
    index: 0, recordingId: id, recordingSegment: 1, chunkIndex: 1, sourceFileIndex: 0,
    sourcePath: 'recordings/source-0.wav', sourceSha256: 'a'.repeat(64), sourceOffsetSamples: 16000,
    recordingOffsetSamples: 16000, timelineOffsetSamples: 16000, samples: 960000,
    status: 'Succeeded', transcript: null, attempts: [],
  } satisfies NoteAsrSegments['items'][number]
  api.noteAsrSegments.mockResolvedValue({ total: 1, offset: 0, items: [segment] })
  render(<QueryClientProvider client={qc}>
    <TaskDetail id={task.taskId} userId={owner} serverBinding="https://synthetic.invalid" prefix={['ai', owner, 'note-asr-owner']} />
  </QueryClientProvider>)

  await userEvent.click(await screen.findByRole('button', { name: '试听原音频 · 0:01' }))
  await waitFor(() => expect(recordingPlayer.render.mock.calls.at(-1)?.[0]).toMatchObject({
    segment,
    recordingNumber: 1,
    requestKey: 1,
  }))
})

it('keeps a lost start intent and looks it up without allocating another call', async () => {
  api.noteAsrStart.mockRejectedValue(new Error('连接中断'))
  page(); await choose(); await userEvent.click(screen.getByRole('checkbox', { name: '确认将该固定版本的全部录音发送至上述模型' }))
  await userEvent.click(screen.getByRole('button', { name: '开始后台转写' })); await screen.findByRole('button', { name: '核对已提交任务' })
  const intent = api.noteAsrStart.mock.calls[0]?.[0]
  await userEvent.click(screen.getByRole('button', { name: '核对已提交任务' })); await screen.findByLabelText('录音1转写')
  expect(api.noteAsrTask).toHaveBeenCalledWith(intent.taskId)
  expect(api.noteAsrStart).toHaveBeenCalledOnce()
})

it('offers inline recovery for a failed segment and preserves successful receipts until confirmation', async () => {
  api.noteAsrTasks.mockResolvedValue([task]); page()
  await userEvent.click(await screen.findByRole('button', { name: /1\/2 片/ }))
  await screen.findByLabelText('录音1转写')
  expect(screen.queryByRole('button', { name: '重试此段' })).not.toBeNull()
  expect(screen.queryByRole('button', { name: '取消重试此段' })).toBeNull()
  await userEvent.click(screen.getByRole('button', { name: '重试此段' }))
  expect(screen.getByRole('button', { name: '取消重试此段' })).toBeTruthy()
  expect((screen.getByRole('button', { name: '恢复所选分片' }) as HTMLButtonElement).disabled).toBe(true)
  await userEvent.click(screen.getByRole('checkbox', { name: '确认分片恢复和可能重复计费' }))
  await userEvent.click(screen.getByRole('button', { name: '恢复所选分片' }))
  await waitFor(() => expect(api.noteAsrRetry).toHaveBeenCalledOnce())
  expect(api.noteAsrRetry.mock.calls[0]?.[1]).toEqual(expect.objectContaining({ expectedUserId: owner, expectedRevision: task.revision, segmentIndexes: [1], consent: task.destination, acknowledgePossibleDuplicateCharge: true }))
})

it('offers recovery only for eligible failed statuses without treating flattened calls as segment retry count', async () => {
  const statuses = ['Succeeded', 'Running', 'Queued', 'Failed', 'Blocked', 'TimedOut', 'FailedValidation', 'Cancelled', 'Incomplete', 'Unknown', 'Failed']
  api.noteAsrSegments.mockResolvedValue({
    total: statuses.length,
    offset: 0,
    items: statuses.map((status, index) => ({
      index, recordingId: id, recordingSegment: 1, chunkIndex: index + 1, sourceFileIndex: index,
      sourcePath: `recordings/source-${index}.wav`, sourceSha256: 'a'.repeat(64),
      sourceOffsetSamples: index * 100, recordingOffsetSamples: index * 100, timelineOffsetSamples: index * 100,
      samples: 100, status, transcript: null,
      attempts: Array.from({ length: index === 10 ? 10 : 1 }, (_, attemptIndex) => ({
        requestId: `request-${index}-${attemptIndex}`, logId: null, status,
        errorMessage: index === 3 && attemptIndex === 0 ? '服务商响应格式不完整' : null,
      })),
    })),
  })

  render(<QueryClientProvider client={qc}>
    <TaskDetail id={task.taskId} userId={owner} serverBinding="https://synthetic.invalid" prefix={['ai', owner, 'note-asr-owner']} />
  </QueryClientProvider>)

  await screen.findByLabelText('录音1转写')
  expect(screen.getAllByRole('button', { name: '重试此段' })).toHaveLength(8)
  expect(screen.queryByText('Queued')).toBeNull()
  expect(screen.getByText('服务商响应格式不完整')).toBeTruthy()
  expect(screen.getByText('本段仍在队列中，尚未开始。')).toBeTruthy()
})

it('keeps cancellation available when a selected segment becomes successful during polling', async () => {
  render(<QueryClientProvider client={qc}>
    <TaskDetail id={task.taskId} userId={owner} serverBinding="https://synthetic.invalid" prefix={['ai', owner, 'note-asr-owner']} />
  </QueryClientProvider>)

  await screen.findByLabelText('录音1转写')
  await userEvent.click(screen.getByRole('button', { name: '重试此段' }))
  expect(screen.getByRole('button', { name: '取消重试此段' })).toBeTruthy()

  api.noteAsrSegments.mockResolvedValue({
    total: 2,
    offset: 0,
    items: [
      {
        index: 0, recordingId: id, recordingSegment: 1, chunkIndex: 1, sourceFileIndex: 0,
        sourcePath: 'recordings/source-0.wav', sourceSha256: 'a'.repeat(64), sourceOffsetSamples: 0,
        recordingOffsetSamples: 0, timelineOffsetSamples: 0, samples: 960000,
        status: 'Succeeded', transcript: '原成功片段', attempts: [],
      },
      {
        index: 1, recordingId: id, recordingSegment: 1, chunkIndex: 2, sourceFileIndex: 1,
        sourcePath: 'recordings/source-1.wav', sourceSha256: 'a'.repeat(64), sourceOffsetSamples: 0,
        recordingOffsetSamples: 960000, timelineOffsetSamples: 960000, samples: 960000,
        status: 'Succeeded', transcript: '轮询后完成的片段', attempts: [],
      },
    ],
  })
  await qc.invalidateQueries({ queryKey: ['ai', owner, 'note-asr-owner', task.taskId, 'segments'] })

  await screen.findByRole('button', { name: /轮询后完成的片段/ })
  await userEvent.click(screen.getByRole('button', { name: '取消重试此段' }))
  await waitFor(() => expect(screen.queryByRole('button', { name: '取消重试此段' })).toBeNull())
  expect(screen.queryByRole('button', { name: '恢复所选分片' })).toBeNull()
})

it('retries a nullable local task with null consent and no cloud target', async () => {
  const localTask: NoteAsrTask = { ...task, route: 'local', destination: null }
  api.noteAsrTasks.mockResolvedValue([localTask])
  api.noteAsrTask.mockResolvedValue(localTask)
  page()
  await userEvent.click(await screen.findByRole('button', { name: /1\/2 片/ }))
  expect(await screen.findByText('本机排队转写 · 未发送云端')).toBeTruthy()
  await userEvent.click(screen.getByRole('button', { name: '重试此段' }))
  await userEvent.click(screen.getByRole('checkbox', { name: '确认分片恢复和可能重复计费' }))
  await userEvent.click(screen.getByRole('button', { name: '恢复所选分片' }))
  await waitFor(() => expect(api.noteAsrRetry).toHaveBeenCalledOnce())
  expect(api.noteAsrRetry.mock.calls[0]?.[1]).toEqual(expect.objectContaining({
    expectedUserId: owner, expectedRevision: localTask.revision, segmentIndexes: [1], consent: null,
    acknowledgePossibleDuplicateCharge: true,
  }))
})

it('shows immutable history for the chosen version and opens old results without sending', async () => {
  api.noteAsrTasks.mockResolvedValue([task])
  page(); await choose()
  await screen.findByText(/该版本已有 1 条转写记录/)
  await userEvent.click(screen.getByRole('button', { name: /历史任务/ }))
  await screen.findByLabelText('录音1转写')
  expect(api.noteAsrStart).not.toHaveBeenCalled()
})

it('rerun for a version with history needs explicit consent and converges without touching history', async () => {
  api.noteAsrTasks.mockResolvedValue([task])
  page(); await choose()
  await screen.findByText(/历史重复的初始任务不会自动派发/)
  expect((screen.getByRole('button', { name: '开始后台转写' }) as HTMLButtonElement).disabled).toBe(true)
  await userEvent.click(screen.getByRole('checkbox', { name: '确认将该固定版本的全部录音发送至上述模型' }))
  await userEvent.click(screen.getByRole('button', { name: '开始后台转写' }))
  await waitFor(() => expect(api.noteAsrStart).toHaveBeenCalledOnce())
  expect(api.noteAsrStart.mock.calls[0]?.[0].versionId).toBe(version)
  expect(api.noteAsrStart.mock.calls[0]?.[0].consent).toEqual(task.destination)
  await screen.findByText(/该版本已有 1 条转写记录/)
})

it('hides the service endpoint and internal execution identity from ordinary task detail', async () => {
  api.noteAsrTask.mockResolvedValue({ ...task, phase: 'VendorTaskState' })
  api.noteAsrSegments.mockResolvedValue({
    total: 1,
    offset: 0,
    items: [{
      index: 0, recordingId: id, recordingSegment: 1, chunkIndex: 1, sourceFileIndex: 0,
      sourcePath: 'recordings/source-0.wav', sourceSha256: 'a'.repeat(64), sourceOffsetSamples: 0,
      recordingOffsetSamples: 0, timelineOffsetSamples: 0, samples: 960000,
      status: 'VendorSegmentState', transcript: '保留成功分片原文',
      attempts: [{
        requestId: version, logId: id, status: 'VendorAttemptState',
        errorMessage: 'MiMo raw attempt failure',
      }],
    }],
  })
  render(<QueryClientProvider client={qc}>
    <TaskDetail id={task.taskId} userId={owner} serverBinding="https://synthetic.invalid" prefix={['ai', owner, 'note-asr-owner']}
      showVersionDetails={false} />
  </QueryClientProvider>)
  expect(await screen.findByText('录音转写结果与恢复')).toBeTruthy()
  expect(await screen.findByText('本任务使用已确认的云端目标')).toBeTruthy()
  expect((await screen.findAllByText('处理状态待核对')).length).toBeGreaterThan(0)
  expect(screen.getByText(/处理记录需核对/)).toBeTruthy()
  expect(screen.queryByText(/处理详情：服务地址/)).toBeNull()
  expect(screen.queryByText(task.destination!.endpoint)).toBeNull()
  expect(screen.queryByText(task.taskId)).toBeNull()
  expect(screen.queryByText(task.destination!.presetId)).toBeNull()
  expect(screen.queryByText(/第 1 段/)).toBeNull()
  expect(screen.queryByText(/原始分块/)).toBeNull()
  expect(screen.queryByText(/VendorTaskState/)).toBeNull()
  expect(screen.queryByText(/VendorSegmentState/)).toBeNull()
  expect(screen.queryByText(/VendorAttemptState/)).toBeNull()
  expect(screen.queryByText(/MiMo raw attempt failure/)).toBeNull()
})

it('keeps raw execution states and attempt errors for admins', async () => {
  api.noteAsrTask.mockResolvedValue({ ...task, phase: 'VendorTaskState' })
  api.noteAsrSegments.mockResolvedValue({
    total: 1,
    offset: 0,
    items: [{
      index: 0, recordingId: id, recordingSegment: 1, chunkIndex: 1, sourceFileIndex: 0,
      sourcePath: 'recordings/source-0.wav', sourceSha256: 'a'.repeat(64), sourceOffsetSamples: 0,
      recordingOffsetSamples: 0, timelineOffsetSamples: 0, samples: 960000,
      status: 'VendorSegmentState', transcript: '保留成功分片原文',
      attempts: [{
        requestId: version, logId: id, status: 'VendorAttemptState',
        errorMessage: 'provider attempt diagnostic',
      }],
    }],
  })
  render(<QueryClientProvider client={qc}>
    <TaskDetail id={task.taskId} userId={owner} serverBinding="https://synthetic.invalid" prefix={['ai', owner, 'note-asr-owner']} />
  </QueryClientProvider>)

  expect(await screen.findByText('VendorTaskState')).toBeTruthy()
  expect(await screen.findAllByText('VendorSegmentState')).toHaveLength(2)
  expect(await screen.findByText(/VendorAttemptState/)).toBeTruthy()
  expect(await screen.findAllByText(/provider attempt diagnostic/)).toHaveLength(2)
})
