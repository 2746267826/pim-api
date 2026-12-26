// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { RecordingMarkersPanel } from './recording-markers-panel'
import type { NativeNotesClient, NativeNoteRecordingMarker } from './api'

const markerPlayer = vi.hoisted(() => vi.fn((props: {
  noteId: string
  versionId: string
  recordingId: string
  offsetSamples: number
}) => {
  void props
  return null
}))
vi.mock('@/features/ai/note-asr-recording-player', () => ({
  NoteRecordingMarkerPlayer: markerPlayer,
  formatSampleTimestamp: (samples: number) => String(samples),
}))

afterEach(cleanup)
beforeEach(() => markerPlayer.mockClear())

const firstMarker: NativeNoteRecordingMarker = {
  id: 'marker-id',
  noteId: 'note-id',
  recordingId: 'recording-id',
  offsetSamples: 32_000,
  text: '讲师给出的例子',
  createdAtMillis: 10,
  updatedAtMillis: 10,
}

describe('recording markers panel', () => {
  it('loads, edits, and deletes a marker through the recording API', async () => {
    const user = userEvent.setup()
    const updatedMarker = { ...firstMarker, text: '课后核对定义', updatedAtMillis: 20 }
    const api = {
      recordingMarkers: vi.fn().mockResolvedValue({
        noteId: 'note-id', recordingId: 'recording-id', sampleRateHz: 16_000, items: [firstMarker],
      }),
      updateRecordingMarker: vi.fn().mockResolvedValue(updatedMarker),
      deleteRecordingMarker: vi.fn().mockResolvedValue(updatedMarker),
    } as unknown as NativeNotesClient
    const onMarkersChange = vi.fn()

    render(<RecordingMarkersPanel
      noteId="note-id"
      versionId="version-id"
      recordings={[{ id: 'recording-id', createdAtMillis: 1 }]}
      api={api}
      serverBinding="https://pim.example"
      editable
      onMarkersChange={onMarkersChange}
    />)

    await user.click(screen.getByRole('button', { name: '从头播放' }))
    expect(markerPlayer.mock.calls[0]?.[0]).toEqual(expect.objectContaining({
      noteId: 'note-id', versionId: 'version-id', recordingId: 'recording-id', offsetSamples: 0,
    }))

    const input = await screen.findByRole('textbox', { name: '录音标记 1 文字' })
    expect((input as HTMLInputElement).value).toBe('讲师给出的例子')
    expect(onMarkersChange).not.toHaveBeenCalled()
    await user.click(screen.getByRole('button', { name: '定位到标记 1' }))
    expect(markerPlayer.mock.calls[1]?.[0]).toEqual(expect.objectContaining({
      noteId: 'note-id', versionId: 'version-id', recordingId: 'recording-id', offsetSamples: 32_000,
    }))
    await user.clear(input)
    await user.type(input, '课后核对定义')
    await user.click(screen.getByRole('button', { name: '保存文字' }))
    await waitFor(() => expect(api.updateRecordingMarker).toHaveBeenCalledWith(
      'note-id', 'recording-id', 'marker-id', '课后核对定义',
    ))
    expect(onMarkersChange).toHaveBeenLastCalledWith('recording-id')

    await user.click(screen.getByRole('button', { name: '删除' }))
    await waitFor(() => expect(api.deleteRecordingMarker).toHaveBeenCalledWith(
      'note-id', 'recording-id', 'marker-id',
    ))
    expect(await screen.findByText('这条录音还没有标记。')).toBeTruthy()
  })
})
