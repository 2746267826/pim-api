// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { webcrypto } from 'node:crypto'
import type { NoteAsrSegments, NoteAsrTask } from './api'
import {
  NoteAsrRecordingPlayer,
  buildNoteAsrRecordingPlaybackPlan,
  formatSampleTimestamp,
} from './note-asr-recording-player'
import { sha256Hex, type NoteMaterialVersion } from '../native-notes/material-model'

const aiApi = vi.hoisted(() => ({ noteAsrVersion: vi.fn() }))
const boundedDownload = vi.hoisted(() => ({ fetch: vi.fn() }))
const session = vi.hoisted(() => ({ binding: 'https://synthetic.invalid' }))
const playingMedia = new WeakSet<HTMLMediaElement>()

vi.mock('./api', () => ({ aiApi }))
vi.mock('@/api/client', () => ({ fetchBoundedDownload: boundedDownload.fetch }))
vi.mock('./note-derived/draft-storage', () => ({ canonicalServerBinding: () => session.binding }))

beforeEach(() => {
  vi.resetAllMocks()
  let objectUrlId = 0
  Object.defineProperty(globalThis, 'crypto', { configurable: true, value: webcrypto })
  Object.defineProperty(HTMLMediaElement.prototype, 'paused', {
    configurable: true,
    get() { return !playingMedia.has(this) },
  })
  Object.defineProperty(HTMLMediaElement.prototype, 'readyState', { configurable: true, get: () => 4 })
  Object.defineProperty(HTMLMediaElement.prototype, 'load', {
    configurable: true,
    value(this: HTMLMediaElement) { queueMicrotask(() => this.dispatchEvent(new Event('loadedmetadata'))) },
  })
  Object.defineProperty(HTMLMediaElement.prototype, 'play', {
    configurable: true,
    value(this: HTMLMediaElement) {
      playingMedia.add(this)
      this.dispatchEvent(new Event('play'))
      return Promise.resolve()
    },
  })
  Object.defineProperty(HTMLMediaElement.prototype, 'pause', {
    configurable: true,
    value(this: HTMLMediaElement) {
      playingMedia.delete(this)
      this.dispatchEvent(new Event('pause'))
    },
  })
  Object.defineProperty(URL, 'createObjectURL', { configurable: true, value: vi.fn(() => 'blob:synthetic-recording-' + ++objectUrlId) })
  Object.defineProperty(URL, 'revokeObjectURL', { configurable: true, value: vi.fn() })
})

afterEach(() => cleanup())

const noteId = '11111111-1111-4111-8111-111111111111'
const versionId = '22222222-2222-4222-8222-222222222222'
const recordingId = '33333333-3333-4333-8333-333333333333'

interface ChunkFixture {
  index: number
  samples: number
  format: 'opus' | 'wav'
  sha256: string
  sizeBytes: number
}

async function makeFixture(chunks: ChunkFixture[]) {
  const recording = {
    id: recordingId,
    chunks: chunks.map((chunk) => ({ segment: 1, index: chunk.index, samples: chunk.samples, format: chunk.format })),
  }
  const recordingJson = JSON.stringify(recording)
  const recordingBytes = new TextEncoder().encode(recordingJson)
  const audioFiles = chunks.map((chunk) => ({
    path: 'recordings/' + recordingId + '/s0001-c' + String(chunk.index).padStart(6, '0') + (chunk.format === 'opus' ? '.opus' : '.wav'),
    kind: 'AudioChunk',
    sha256: chunk.sha256,
    sizeBytes: chunk.sizeBytes,
    recordingId,
    segment: 1,
    chunkIndex: chunk.index,
    samples: chunk.samples,
  }))
  const files = [{
    path: 'recordings/' + recordingId + '/manifest.json',
    kind: 'RecordingManifest',
    sha256: await sha256Hex(recordingBytes),
    sizeBytes: recordingBytes.length,
    recordingId,
  }, ...audioFiles]
  const inputJson = JSON.stringify({
    schemaVersion: 1,
    id: versionId,
    createdAtMillis: 1,
    note: { schemaVersion: 1, id: noteId, revision: 3, title: '样例', createdAtMillis: 1, blocks: [] },
    recordings: [recording],
  })
  const encoder = new TextEncoder()
  const inputSha256 = await sha256Hex(encoder.encode(inputJson))
  const manifestJson = JSON.stringify({
    schemaVersion: 1,
    versionId,
    noteId,
    revision: 3,
    inputSha256,
    files,
  })
  const manifestSha256 = await sha256Hex(encoder.encode(manifestJson))
  const material = {
    inputJson,
    manifestJson,
    upload: {
      versionId,
      noteId,
      phase: 'Uploaded',
      files: files.map((file, index) => ({ ...file, index, partCount: 1, uploadedParts: [0] })),
    },
  } as unknown as NoteMaterialVersion
  const task = {
    noteId,
    versionId,
    sampleRate: 16_000,
    inputSha256,
    manifestSha256,
  } as NoteAsrTask
  return { material, task }
}

function segmentFor(fileIndex: number, chunk: ChunkFixture, changes: Partial<NoteAsrSegments['items'][number]> = {}) {
  return {
    index: 7,
    recordingId,
    recordingSegment: 1,
    chunkIndex: chunk.index,
    sourceFileIndex: fileIndex,
    sourcePath: 'recordings/' + recordingId + '/s0001-c' + String(chunk.index).padStart(6, '0') + (chunk.format === 'opus' ? '.opus' : '.wav'),
    sourceSha256: chunk.sha256,
    sourceOffsetSamples: 4_000,
    recordingOffsetSamples: 20_000,
    timelineOffsetSamples: 20_000,
    samples: 8_000,
    status: 'Succeeded',
    transcript: '已识别文本',
    attempts: [],
    ...changes,
  } satisfies NoteAsrSegments['items'][number]
}

it('maps the ASR source file and recording sample offset into the fixed version timeline', async () => {
  const chunks: ChunkFixture[] = [
    { index: 1, samples: 16_000, format: 'opus', sha256: 'a'.repeat(64), sizeBytes: 480 },
    { index: 2, samples: 12_000, format: 'opus', sha256: 'b'.repeat(64), sizeBytes: 520 },
  ]
  const { material, task } = await makeFixture(chunks)
  const segment = segmentFor(2, chunks[1]!)

  const plan = await buildNoteAsrRecordingPlaybackPlan(task, segment, material)

  expect(plan).toMatchObject({
    recordingId,
    sampleRate: 16_000,
    totalSamples: 28_000,
    startChunkIndex: 1,
    startOffsetSamples: 4_000,
  })
  expect(plan.chunks.map((chunk) => [chunk.fileIndex, chunk.recordingOffsetSamples])).toEqual([[1, 0], [2, 16_000]])
})

it('rejects an ASR location that extends outside its authenticated source chunk', async () => {
  const chunks: ChunkFixture[] = [
    { index: 1, samples: 16_000, format: 'opus', sha256: 'a'.repeat(64), sizeBytes: 480 },
    { index: 2, samples: 12_000, format: 'opus', sha256: 'b'.repeat(64), sizeBytes: 520 },
  ]
  const { material, task } = await makeFixture(chunks)
  const segment = segmentFor(2, chunks[1]!, {
    sourceOffsetSamples: 12_000,
    recordingOffsetSamples: 28_000,
    samples: 1,
  })

  await expect(buildNoteAsrRecordingPlaybackPlan(task, segment, material)).rejects.toThrow('转写分片位置')
})

it('maps a G13 logical segment across two authenticated source files', async () => {
  const chunks: ChunkFixture[] = [
    { index: 1, samples: 16_000, format: 'opus', sha256: 'a'.repeat(64), sizeBytes: 480 },
    { index: 2, samples: 12_000, format: 'opus', sha256: 'b'.repeat(64), sizeBytes: 520 },
  ]
  const { material, task } = await makeFixture(chunks)
  const segment = segmentFor(1, chunks[0]!, {
    sourceOffsetSamples: 8_000,
    recordingOffsetSamples: 8_000,
    timelineOffsetSamples: 8_000,
    samples: 12_000,
    sourceSpans: [
      {
        recordingSegment: 1, chunkIndex: 1, sourceFileIndex: 1, sourceFormat: 'opus',
        sourceOffsetSamples: 8_000, stepOffsetSamples: 0,
        recordingOffsetSamples: 8_000, timelineOffsetSamples: 8_000, samples: 8_000,
        sourcePath: 'recordings/' + recordingId + '/s0001-c000001.opus', sourceSha256: chunks[0]!.sha256,
      },
      {
        recordingSegment: 1, chunkIndex: 2, sourceFileIndex: 2, sourceFormat: 'opus',
        sourceOffsetSamples: 0, stepOffsetSamples: 8_000,
        recordingOffsetSamples: 16_000, timelineOffsetSamples: 16_000, samples: 4_000,
        sourcePath: 'recordings/' + recordingId + '/s0001-c000002.opus', sourceSha256: chunks[1]!.sha256,
      },
    ],
  })

  const plan = await buildNoteAsrRecordingPlaybackPlan(task, segment, material)

  expect(plan).toMatchObject({ startChunkIndex: 0, startOffsetSamples: 8_000, totalSamples: 28_000 })
  expect(plan.chunks.map((chunk) => [chunk.recordingOffsetSamples, chunk.samples])).toEqual([
    [0, 16_000], [16_000, 12_000],
  ])
})

it('rejects a logical source-span map with a sample gap', async () => {
  const chunks: ChunkFixture[] = [
    { index: 1, samples: 16_000, format: 'opus', sha256: 'a'.repeat(64), sizeBytes: 480 },
    { index: 2, samples: 12_000, format: 'opus', sha256: 'b'.repeat(64), sizeBytes: 520 },
  ]
  const { material, task } = await makeFixture(chunks)
  const segment = segmentFor(1, chunks[0]!, {
    sourceOffsetSamples: 8_000,
    recordingOffsetSamples: 8_000,
    timelineOffsetSamples: 8_000,
    samples: 12_000,
    sourceSpans: [
      {
        recordingSegment: 1, chunkIndex: 1, sourceFileIndex: 1, sourceFormat: 'opus',
        sourceOffsetSamples: 8_000, stepOffsetSamples: 0,
        recordingOffsetSamples: 8_000, timelineOffsetSamples: 8_000, samples: 7_999,
        sourcePath: 'recordings/' + recordingId + '/s0001-c000001.opus', sourceSha256: chunks[0]!.sha256,
      },
      {
        recordingSegment: 1, chunkIndex: 2, sourceFileIndex: 2, sourceFormat: 'opus',
        sourceOffsetSamples: 0, stepOffsetSamples: 8_000,
        recordingOffsetSamples: 16_000, timelineOffsetSamples: 16_000, samples: 4_001,
        sourcePath: 'recordings/' + recordingId + '/s0001-c000002.opus', sourceSha256: chunks[1]!.sha256,
      },
    ],
  })

  await expect(buildNoteAsrRecordingPlaybackPlan(task, segment, material)).rejects.toThrow('转写分片位置')
})

it('skips a validated zero-sample WAV placeholder without shifting later offsets', async () => {
  const chunks: ChunkFixture[] = [
    { index: 1, samples: 0, format: 'wav', sha256: 'a'.repeat(64), sizeBytes: 44 },
    { index: 2, samples: 16_000, format: 'opus', sha256: 'b'.repeat(64), sizeBytes: 520 },
  ]
  const { material, task } = await makeFixture(chunks)
  const segment = segmentFor(2, chunks[1]!, {
    sourceOffsetSamples: 0,
    recordingOffsetSamples: 0,
    samples: 16_000,
  })

  const plan = await buildNoteAsrRecordingPlaybackPlan(task, segment, material)

  expect(plan.totalSamples).toBe(16_000)
  expect(plan.startChunkIndex).toBe(0)
  expect(plan.chunks).toHaveLength(1)
  expect(plan.chunks[0]?.fileIndex).toBe(2)
})

it('formats sample timestamps without losing the fractional sample interval', () => {
  expect(formatSampleTimestamp(24_000, 16_000)).toBe('0:01.500000')
  expect(formatSampleTimestamp(58_560_000, 16_000)).toBe('61:00.000000')
})

it('loads only the selected fixed-version audio file, preserves playback through task polling, and continues to the next chunk', async () => {
  const firstBytes = new Uint8Array([1, 2, 3])
  const secondBytes = new Uint8Array([4, 5, 6, 7])
  const chunks: ChunkFixture[] = [
    { index: 1, samples: 16_000, format: 'opus', sha256: await sha256Hex(firstBytes), sizeBytes: firstBytes.length },
    { index: 2, samples: 12_000, format: 'opus', sha256: await sha256Hex(secondBytes), sizeBytes: secondBytes.length },
  ]
  const fixture = await makeFixture(chunks)
  const segment = segmentFor(1, chunks[0]!, {
    sourceOffsetSamples: 4_000,
    recordingOffsetSamples: 4_000,
    samples: 8_000,
  })
  const payloads = new Map([[1, firstBytes], [2, secondBytes]])
  aiApi.noteAsrVersion.mockResolvedValue(fixture.material)
  boundedDownload.fetch.mockImplementation(async (path: string) => {
    const fileIndex = Number(path.split('/').at(-1))
    const bytes = payloads.get(fileIndex)!
    return {
      blob: {
        size: bytes.length,
        arrayBuffer: async () => bytes.slice().buffer as ArrayBuffer,
      } as Blob,
    }
  })

  const view = render(<NoteAsrRecordingPlayer task={fixture.task} segment={segment} recordingNumber={1}
    serverBinding={session.binding} requestKey={1} onClose={vi.fn()} />)
  const audioElements = [...document.querySelectorAll('audio')]
  const audio = audioElements[0]!
  await waitFor(() => expect(audio.currentTime).toBe(0.25))
  expect(aiApi.noteAsrVersion).toHaveBeenCalledOnce()
  await waitFor(() => expect(boundedDownload.fetch).toHaveBeenCalledTimes(2))
  expect(boundedDownload.fetch.mock.calls[0]?.[0]).toContain('/files/1')
  expect(boundedDownload.fetch.mock.calls[1]?.[0]).toContain('/files/2')
  expect(audio.paused).toBe(false)

  view.rerender(<NoteAsrRecordingPlayer task={{ ...fixture.task, phase: 'Succeeded' } as NoteAsrTask}
    segment={{ ...segment, transcript: '轮询后的相同样本范围' }} recordingNumber={1}
    serverBinding={session.binding} requestKey={1} onClose={vi.fn()} />)
  expect(aiApi.noteAsrVersion).toHaveBeenCalledOnce()
  expect(boundedDownload.fetch).toHaveBeenCalledTimes(2)
  expect(audio.paused).toBe(false)

  fireEvent.pause(audio)
  fireEvent.ended(audio)
  const nextAudio = audioElements[1]!
  await waitFor(() => expect(nextAudio.currentTime).toBe(0))
  expect(boundedDownload.fetch).toHaveBeenCalledTimes(2)
  expect(nextAudio.paused).toBe(false)
  expect(screen.getByRole('button', { name: '暂停' })).toBeTruthy()
})

it('keeps a user-initiated play action available when the browser blocks automatic playback', async () => {
  const bytes = new Uint8Array([1, 2, 3])
  const chunk: ChunkFixture = { index: 1, samples: 16_000, format: 'opus', sha256: await sha256Hex(bytes), sizeBytes: bytes.length }
  const fixture = await makeFixture([chunk])
  const segment = segmentFor(1, chunk, { sourceOffsetSamples: 0, recordingOffsetSamples: 0, samples: 8_000 })
  aiApi.noteAsrVersion.mockResolvedValue(fixture.material)
  boundedDownload.fetch.mockResolvedValue({
    blob: { size: bytes.length, arrayBuffer: async () => bytes.slice().buffer as ArrayBuffer } as Blob,
  })
  vi.spyOn(HTMLMediaElement.prototype, 'play').mockRejectedValueOnce(new DOMException('user gesture required', 'NotAllowedError'))

  render(<NoteAsrRecordingPlayer task={fixture.task} segment={segment} recordingNumber={1}
    serverBinding={session.binding} requestKey={1} onClose={vi.fn()} />)

  const playButton = await screen.findByRole('button', { name: '播放录音' })
  fireEvent.click(playButton)
  await waitFor(() => expect(screen.getByRole('button', { name: '暂停' })).toBeTruthy())
})
