import { useEffect, useMemo, useRef, useState } from 'react'
import { Button } from '@/components/ui'
import { sha256Hex, type PreservedMaterialFile } from './material-model'

interface RecordingChunk extends PreservedMaterialFile {
  fileIndex: number
  mediaType: 'audio/ogg' | 'audio/wav'
}

export interface NoteRecordingPlayerProps {
  recordingId: string
  recordingNumber?: number
  files: readonly PreservedMaterialFile[]
  loadFile?: (fileIndex: number, signal: AbortSignal) => Promise<Uint8Array>
}

function mediaTypeForPath(path: string): RecordingChunk['mediaType'] | null {
  const normalized = path.toLowerCase()
  if (normalized.endsWith('.opus') || normalized.endsWith('.ogg')) return 'audio/ogg'
  if (normalized.endsWith('.wav')) return 'audio/wav'
  return null
}

export function recordingAudioChunks(
  files: readonly PreservedMaterialFile[],
  recordingId: string,
): RecordingChunk[] {
  return files
    .map((file, fileIndex) => {
      const mediaType = mediaTypeForPath(file.path)
      if (file.kind !== 'AudioChunk' || file.recordingId !== recordingId || !mediaType) return null
      return { ...file, fileIndex, mediaType }
    })
    .filter((file): file is RecordingChunk => file !== null)
    .sort((left, right) => (left.segment ?? 0) - (right.segment ?? 0) ||
      (left.chunkIndex ?? 0) - (right.chunkIndex ?? 0) || left.fileIndex - right.fileIndex)
}

function errorText(error: unknown): string {
  return error instanceof Error ? error.message : '录音分片读取失败，请重试。'
}

function AudioChunk({
  chunk,
  chunkNumber,
  loadFile,
}: {
  chunk: RecordingChunk
  chunkNumber: number
  loadFile?: NoteRecordingPlayerProps['loadFile']
}) {
  const [objectUrl, setObjectUrl] = useState('')
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const controllerRef = useRef<AbortController | null>(null)
  const mountedRef = useRef(true)

  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
      controllerRef.current?.abort()
    }
  }, [])

  useEffect(() => () => {
    if (objectUrl) URL.revokeObjectURL(objectUrl)
  }, [objectUrl])

  async function load() {
    if (!loadFile || loading || objectUrl) return
    const controller = new AbortController()
    controllerRef.current = controller
    setLoading(true)
    setError('')
    try {
      const bytes = await loadFile(chunk.fileIndex, controller.signal)
      if (bytes.byteLength !== chunk.sizeBytes) {
        throw new Error('录音文件大小与固定材料不一致')
      }
      const digest = await sha256Hex(bytes)
      if (digest !== chunk.sha256.toLowerCase()) {
        throw new Error('录音文件摘要与固定材料不一致')
      }
      if (controller.signal.aborted || !mountedRef.current) return
      setObjectUrl(URL.createObjectURL(new Blob([bytes as BlobPart], { type: chunk.mediaType })))
    } catch (failure) {
      if (!controller.signal.aborted) setError(errorText(failure))
    } finally {
      if (controllerRef.current === controller) controllerRef.current = null
      if (!controller.signal.aborted && mountedRef.current) setLoading(false)
    }
  }

  return <div className="space-y-2 rounded-ctl border border-divider bg-bg px-3 py-2">
    <div className="flex flex-wrap items-center gap-2">
      <span className="text-xs text-text-2">第 {chunkNumber} 段</span>
      <span className="text-[11px] text-text-4">{chunk.samples ?? 0} 个样本</span>
      {!objectUrl && <Button size="sm" variant="secondary" disabled={!loadFile || loading} loading={loading}
        onClick={() => void load()}>加载并播放</Button>}
    </div>
    {objectUrl && <audio controls preload="metadata" src={objectUrl} className="w-full"
      aria-label={\`播放录音第 \${chunkNumber} 段\`} onError={() => setError('当前浏览器无法播放该录音格式')} />}
    {error && <p role="alert" className="text-xs text-crit">{error}</p>}
  </div>
}

export function NoteRecordingPlayer({
  recordingId,
  recordingNumber,
  files,
  loadFile,
}: NoteRecordingPlayerProps) {
  const chunks = useMemo(() => recordingAudioChunks(files, recordingId), [files, recordingId])
  const label = recordingNumber == null ? '录音回放' : \`录音 \${recordingNumber} 回放\`

  return <section className="mt-3 space-y-2 rounded-ctl border border-primary/30 bg-primary/5 p-3"
    aria-label={label}>
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h4 className="text-xs font-semibold text-text-1">{label}</h4>
      <span className="text-[11px] text-text-3">按分片加载，原始录音保持不变</span>
    </div>
    {chunks.length === 0
      ? <p className="text-xs text-text-3">当前版本没有可播放的录音分片。</p>
      : !loadFile
        ? <p className="text-xs text-text-3">保存当前版本后重新打开，才能加载录音分片。</p>
        : chunks.map((chunk, index) => <AudioChunk key={chunk.fileIndex} chunk={chunk} chunkNumber={index + 1} loadFile={loadFile} />)}
  </section>
}
