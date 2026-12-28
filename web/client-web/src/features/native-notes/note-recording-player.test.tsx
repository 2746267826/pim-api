// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { NoteRecordingPlayer, recordingAudioChunks } from './note-recording-player'
import type { PreservedMaterialFile } from './material-model'

vi.mock('./material-model', async () => {
  const actual = await vi.importActual<typeof import('./material-model')>('./material-model')
  return { ...actual, sha256Hex: vi.fn(async () => 'b'.repeat(64)) }
})

const files: PreservedMaterialFile[] = [
  {
    path: 'recordings/recording-1/s0002-c000001.wav',
    kind: 'AudioChunk',
    sha256: 'b'.repeat(64),
    sizeBytes: 3,
    recordingId: 'recording-1',
    segment: 2,
    chunkIndex: 1,
    samples: 160,
  },
  {
    path: 'recordings/recording-1/s0001-c000001.opus',
    kind: 'AudioChunk',
    sha256: 'b'.repeat(64),
    sizeBytes: 3,
    recordingId: 'recording-1',
    segment: 1,
    chunkIndex: 1,
    samples: 160,
  },
  {
    path: 'recordings/recording-1/manifest.json',
    kind: 'RecordingManifest',
    sha256: 'c'.repeat(64),
    sizeBytes: 10,
    recordingId: 'recording-1',
  },
]

afterEach(() => {
  vi.restoreAllMocks()
})

describe('note recording playback', () => {
  it('keeps supported audio chunks in manifest order and excludes manifests', () => {
    expect(recordingAudioChunks(files, 'recording-1').map((file) => file.path)).toEqual([
      'recordings/recording-1/s0001-c000001.opus',
      'recordings/recording-1/s0002-c000001.wav',
    ])
    expect(recordingAudioChunks(files, 'other-recording')).toEqual([])
  })

  it('loads a chunk through the version file loader before exposing audio controls', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:note-recording') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    const loadFile = vi.fn(async () => new Uint8Array([1, 2, 3]))
    const user = userEvent.setup()
    render(<NoteRecordingPlayer recordingId="recording-1" files={files} loadFile={loadFile} />)

    await user.click(screen.getAllByRole('button', { name: '加载并播放' })[0])

    expect(loadFile).toHaveBeenCalledWith(1, expect.any(AbortSignal))
    expect(screen.getByLabelText('播放录音第 1 段')).toBeTruthy()
  })
})
