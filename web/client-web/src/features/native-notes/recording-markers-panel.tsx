import { useEffect, useMemo, useState } from 'react'
import { Button, Input } from '@/components/ui'
import {
  NoteRecordingMarkerPlayer,
  formatSampleTimestamp,
} from '@/features/ai/note-asr-recording-player'
import type { NativeNotesClient, NativeNoteRecordingMarker } from './api'

interface RecordingEntry {
  id: string
  createdAtMillis: number
}

interface RecordingMarkersPanelProps {
  noteId: string
  versionId: string
  recordings: unknown[]
  api: NativeNotesClient
  serverBinding: string
  editable: boolean
  onMarkersChange: (recordingId: string) => void
}

interface RecordingMarkerState {
  items: NativeNoteRecordingMarker[]
  loading: boolean
  error: string
}

function readRecording(value: unknown): RecordingEntry | null {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return null
  const candidate = value as Record<string, unknown>
  if (typeof candidate.id !== 'string' || !candidate.id) return null
  return {
    id: candidate.id,
    createdAtMillis: typeof candidate.createdAtMillis === 'number' ? candidate.createdAtMillis : 0,
  }
}

function errorText(error: unknown): string {
  return error instanceof Error ? error.message : '读取录音标记失败，请重试。'
}

export function RecordingMarkersPanel({
  noteId,
  versionId,
  recordings,
  api,
  serverBinding,
  editable,
  onMarkersChange,
}: RecordingMarkersPanelProps) {
  const entries = useMemo(() => recordings.map(readRecording).filter((item): item is RecordingEntry => item !== null), [recordings])
  const [stateByRecording, setStateByRecording] = useState<Record<string, RecordingMarkerState>>({})
  const [drafts, setDrafts] = useState<Record<string, string>>({})
  const [savingIds, setSavingIds] = useState<string[]>([])
  const [playing, setPlaying] = useState<{ recordingId: string; offsetSamples: number; requestKey: number } | null>(null)
  const [requestKey, setRequestKey] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    setStateByRecording(Object.fromEntries(entries.map((entry) => [entry.id, {
      items: [], loading: true, error: '',
    }])))
    for (const entry of entries) {
      void api.recordingMarkers(noteId, entry.id, controller.signal).then((response) => {
        if (controller.signal.aborted) return
        const items = response.items.slice().sort((left, right) =>
          left.offsetSamples - right.offsetSamples || left.createdAtMillis - right.createdAtMillis || left.id.localeCompare(right.id))
        setStateByRecording((current) => ({ ...current, [entry.id]: { items, loading: false, error: '' } }))
      }).catch((error: unknown) => {
        if (controller.signal.aborted) return
        setStateByRecording((current) => ({ ...current, [entry.id]: {
          items: current[entry.id]?.items ?? [], loading: false, error: errorText(error),
        } }))
      })
    }
    return () => controller.abort()
  }, [api, entries, noteId])

  async function refresh(entry: RecordingEntry) {
    setStateByRecording((current) => ({ ...current, [entry.id]: {
      items: current[entry.id]?.items ?? [], loading: true, error: '',
    } }))
    try {
      const response = await api.recordingMarkers(noteId, entry.id)
      const items = response.items.slice().sort((left, right) =>
        left.offsetSamples - right.offsetSamples || left.createdAtMillis - right.createdAtMillis || left.id.localeCompare(right.id))
      setStateByRecording((current) => ({ ...current, [entry.id]: { items, loading: false, error: '' } }))
    } catch (error) {
      setStateByRecording((current) => ({ ...current, [entry.id]: {
        items: current[entry.id]?.items ?? [], loading: false, error: errorText(error),
      } }))
    }
  }

  async function saveMarker(entry: RecordingEntry, marker: NativeNoteRecordingMarker) {
    const text = drafts[marker.id] ?? marker.text
    if (!editable || !text.trim() || text === marker.text || savingIds.includes(marker.id)) return
    setSavingIds((current) => [...current, marker.id])
    try {
      const updated = await api.updateRecordingMarker(noteId, entry.id, marker.id, text)
      setStateByRecording((current) => {
        const currentItems = current[entry.id]?.items ?? []
        const nextItems = currentItems.map((item) => item.id === marker.id ? updated : item)
        return { ...current, [entry.id]: { items: nextItems, loading: false, error: '' } }
      })
      setDrafts((current) => { const next = { ...current }; delete next[marker.id]; return next })
      onMarkersChange(entry.id)
    } catch (error) {
      setStateByRecording((current) => ({ ...current, [entry.id]: {
        ...(current[entry.id] ?? { items: [], loading: false, error: '' }), error: errorText(error),
      } }))
    } finally {
      setSavingIds((current) => current.filter((id) => id !== marker.id))
    }
  }

  async function deleteMarker(entry: RecordingEntry, marker: NativeNoteRecordingMarker) {
    if (!editable || savingIds.includes(marker.id)) return
    setSavingIds((current) => [...current, marker.id])
    try {
      await api.deleteRecordingMarker(noteId, entry.id, marker.id)
      setStateByRecording((current) => {
        const currentItems = current[entry.id]?.items ?? []
        const nextItems = currentItems.filter((item) => item.id !== marker.id)
        return { ...current, [entry.id]: { items: nextItems, loading: false, error: '' } }
      })
      setDrafts((current) => { const next = { ...current }; delete next[marker.id]; return next })
      onMarkersChange(entry.id)
    } catch (error) {
      setStateByRecording((current) => ({ ...current, [entry.id]: {
        ...(current[entry.id] ?? { items: [], loading: false, error: '' }), error: errorText(error),
      } }))
    } finally {
      setSavingIds((current) => current.filter((id) => id !== marker.id))
    }
  }

  if (entries.length === 0) return null

  return <section className="space-y-3 rounded-card border border-border bg-surface p-4" aria-labelledby="recording-markers-heading">
    <div>
      <h2 id="recording-markers-heading" className="text-sm font-semibold text-text-1">录音时间轴与重点</h2>
      <p className="mt-1 text-xs leading-5 text-text-3">标记按有效 PCM 样本定位。点击时间可从该处试听，文字会单独保存到服务器。</p>
    </div>
    {entries.map((entry, recordingIndex) => {
      const state = stateByRecording[entry.id] ?? { items: [], loading: true, error: '' }
      return <div key={entry.id} className="space-y-2 rounded-ctl border border-border bg-bg p-3" aria-label={'录音 ' + (recordingIndex + 1) + ' 标记'}>
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h3 className="text-xs font-semibold text-text-1">录音 {recordingIndex + 1}</h3>
          <div className="flex flex-wrap items-center gap-2">
            <span className="font-mono text-[11px] text-text-4">{new Date(entry.createdAtMillis).toLocaleString()}</span>
            <Button size="sm" variant="secondary" onClick={() => {
              const nextRequestKey = requestKey + 1
              setRequestKey(nextRequestKey)
              setPlaying({ recordingId: entry.id, offsetSamples: 0, requestKey: nextRequestKey })
            }}>从头播放</Button>
          </div>
        </div>
        {state.loading && <p role="status" className="text-xs text-text-3">正在读取标记…</p>}
        {state.error && <div className="flex flex-wrap items-center gap-2"><p role="alert" className="text-xs text-text-2">{state.error}</p>
          <Button size="sm" variant="secondary" onClick={() => void refresh(entry)}>重试读取</Button></div>}
        {!state.loading && !state.error && state.items.length === 0 && <p className="text-xs text-text-4">这条录音还没有标记。</p>}
        {state.items.map((marker, markerIndex) => {
          const text = drafts[marker.id] ?? marker.text
          return <div key={marker.id} className="grid gap-2 border-t border-divider pt-2 sm:grid-cols-[7.5rem_minmax(0,1fr)_auto_auto] sm:items-center">
            <Button size="sm" variant="ghost" className="justify-start font-mono" aria-label={'定位到标记 ' + (markerIndex + 1)}
              onClick={() => {
                const nextRequestKey = requestKey + 1
                setRequestKey(nextRequestKey)
                setPlaying({ recordingId: entry.id, offsetSamples: marker.offsetSamples, requestKey: nextRequestKey })
              }}>
              {formatSampleTimestamp(marker.offsetSamples, 16_000)}
            </Button>
            {editable
              ? <Input aria-label={'录音标记 ' + (markerIndex + 1) + ' 文字'} value={text} maxLength={2_000}
                onChange={(event) => setDrafts((current) => ({ ...current, [marker.id]: event.target.value }))} />
              : <p className="min-w-0 whitespace-pre-wrap break-words text-sm text-text-2">{marker.text}</p>}
            {editable && <Button size="sm" variant="secondary" disabled={text.trim().length === 0 || text === marker.text || savingIds.includes(marker.id)}
              loading={savingIds.includes(marker.id)} onClick={() => void saveMarker(entry, marker)}>保存文字</Button>}
            {editable && <Button size="sm" variant="ghost" disabled={savingIds.includes(marker.id)}
              onClick={() => void deleteMarker(entry, marker)}>删除</Button>}
          </div>
        })}
      </div>
    })}
    {playing && <NoteRecordingMarkerPlayer
      key={playing.requestKey}
      noteId={noteId}
      versionId={versionId}
      recordingId={playing.recordingId}
      offsetSamples={playing.offsetSamples}
      recordingNumber={entries.findIndex((entry) => entry.id === playing.recordingId) + 1}
      serverBinding={serverBinding}
      requestKey={playing.requestKey}
      onClose={() => setPlaying(null)}
    />}
    <p className="text-[11px] leading-5 text-text-4">标记文字只在你保存笔记材料时进入新的固定材料版本；修改或删除标记本身不会自动重新整理。</p>
  </section>
}
