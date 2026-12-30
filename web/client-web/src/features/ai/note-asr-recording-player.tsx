import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { fetchBoundedDownload } from '@/api/client'
import { Button, Select } from '@/components/ui'
import { aiApi, type NoteAsrSegments, type NoteAsrTask } from './api'
import { canonicalServerBinding } from './note-derived/draft-storage'
import { parseMaterialVersion, sha256Hex, type NoteMaterialVersion } from '../native-notes/material-model'

type NoteAsrSegment = NoteAsrSegments['items'][number]
type PlaybackTask = Pick<NoteAsrTask, 'noteId' | 'versionId' | 'sampleRate' | 'inputSha256' | 'manifestSha256'>
type PlaybackSegment = Pick<NoteAsrSegment,
  'recordingId' | 'recordingSegment' | 'chunkIndex' | 'recordingOffsetSamples' | 'timelineOffsetSamples' |
  'sourceOffsetSamples' | 'sourceFileIndex' | 'sourcePath' | 'sourceSha256' | 'sourceSpans' | 'samples'>
type JsonObject = Record<string, unknown>
const RECORDING_SAMPLE_RATE_HZ = 16_000

interface RecordingChunk {
  fileIndex: number
  path: string
  filename: string
  sha256: string
  sizeBytes: number
  samples: number
  recordingSegment: number
  chunkIndex: number
  recordingOffsetSamples: number
  mediaType: 'audio/ogg' | 'audio/wav'
}

interface VerifiedRecordingChunk {
  blob: Blob
  waveformPeaks: number[] | null
}

export interface NoteAsrRecordingPlaybackPlan {
  recordingId: string
  sampleRate: number
  totalSamples: number
  chunks: RecordingChunk[]
  startChunkIndex: number
  startOffsetSamples: number
}

function jsonObject(value: unknown): JsonObject | null {
  return value && typeof value === 'object' && !Array.isArray(value) ? value as JsonObject : null
}

function safeSamples(value: unknown, allowZero = false): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && (allowZero ? value >= 0 : value > 0)
}

export function downsampleWaveform(channels: readonly Float32Array[], bucketCount = 64): number[] {
  if (!channels.length || !Number.isSafeInteger(bucketCount) || bucketCount <= 0) return []
  const sampleCount = Math.max(...channels.map((channel) => channel.length))
  if (sampleCount <= 0) return []

  return Array.from({ length: bucketCount }, (_, bucketIndex) => {
    const start = Math.min(sampleCount - 1, Math.floor(bucketIndex * sampleCount / bucketCount))
    const end = Math.min(sampleCount, Math.max(start + 1, Math.floor((bucketIndex + 1) * sampleCount / bucketCount)))
    let peak = 0
    for (const channel of channels) {
      const channelEnd = Math.min(end, channel.length)
      for (let sampleIndex = Math.min(start, channel.length); sampleIndex < channelEnd; sampleIndex += 1) {
        peak = Math.max(peak, Math.abs(channel[sampleIndex] ?? 0))
      }
    }
    return peak
  })
}

async function decodeWaveform(blob: Blob): Promise<number[] | null> {
  const AudioContextConstructor = globalThis.AudioContext
  if (typeof AudioContextConstructor !== 'function') return null

  let context: AudioContext | null = null
  try {
    context = new AudioContextConstructor()
    const decoded = await context.decodeAudioData(await blob.arrayBuffer())
    const channels = Array.from({ length: decoded.numberOfChannels }, (_, channelIndex) => decoded.getChannelData(channelIndex))
    return downsampleWaveform(channels)
  } catch {
    return null
  } finally {
    if (context && context.state !== 'closed') {
      try {
        await context.close()
      } catch {
        // A waveform decoder failure must not interrupt HTML audio playback.
      }
    }
  }
}

function validSha256(value: unknown): value is string {
  return typeof value === 'string' && /^[a-f\d]{64}$/i.test(value)
}

function audioType(path: string): RecordingChunk['mediaType'] | null {
  const normalizedPath = path.toLowerCase()
  if (normalizedPath.endsWith('.opus')) return 'audio/ogg'
  if (normalizedPath.endsWith('.wav')) return 'audio/wav'
  return null
}

function audioTypeMatches(source: JsonObject | null, mediaType: RecordingChunk['mediaType']): boolean {
  const format = source?.format
  const mimeType = source?.mimeType
  const formatType = format == null ? null
    : typeof format === 'string' && format.trim().toLowerCase() === 'opus' ? 'audio/ogg'
      : typeof format === 'string' && format.trim().toLowerCase() === 'wav' ? 'audio/wav' : undefined
  const mimeBase = mimeType == null ? null
    : typeof mimeType === 'string' ? mimeType.split(';', 1)[0]?.trim().toLowerCase() : undefined
  const mimeFormat = mimeBase == null ? null
    : mimeBase === 'audio/ogg' || mimeBase === 'audio/opus' ? 'audio/ogg'
      : mimeBase === 'audio/wav' || mimeBase === 'audio/x-wav' ? 'audio/wav' : undefined
  if (formatType === undefined || mimeFormat === undefined ||
      (formatType !== null && mimeFormat !== null && formatType !== mimeFormat)) return false
  return (formatType ?? mimeFormat ?? 'audio/wav') === mediaType
}

/** Build the recording-local PCM timeline from the exact ASR task version and its manifest. */
export async function buildNoteAsrRecordingPlaybackPlan(
  task: PlaybackTask,
  segment: PlaybackSegment,
  material: NoteMaterialVersion,
): Promise<NoteAsrRecordingPlaybackPlan> {
  if (task.versionId !== material.upload.versionId || task.noteId !== material.upload.noteId ||
      material.upload.phase === 'Uploading') {
    throw new Error('转写任务与固定材料版本不一致')
  }
  if (!Number.isSafeInteger(task.sampleRate) || task.sampleRate <= 0 ||
      !validSha256(task.inputSha256) || !validSha256(task.manifestSha256)) {
    throw new Error('转写任务缺少有效的采样率或材料摘要')
  }

  const encoder = new TextEncoder()
  const inputSha256 = await sha256Hex(encoder.encode(material.inputJson))
  const manifestSha256 = await sha256Hex(encoder.encode(material.manifestJson))
  if (inputSha256 !== task.inputSha256.toLowerCase() || manifestSha256 !== task.manifestSha256.toLowerCase()) {
    throw new Error('固定材料摘要与转写任务不一致')
  }

  const input = jsonObject(JSON.parse(material.inputJson))
  const manifest = jsonObject(JSON.parse(material.manifestJson))
  if (!input || input.id !== task.versionId || !manifest || manifest.inputSha256 !== inputSha256) {
    throw new Error('固定材料输入与清单不一致')
  }
  const parsed = parseMaterialVersion(material)
  const recordings = Array.isArray(input.recordings) ? input.recordings : []
  const matchingRecordings = recordings.map(jsonObject).filter((recording) => recording?.id === segment.recordingId)
  if (matchingRecordings.length !== 1) throw new Error('固定材料中找不到唯一的目标录音')
  const recording = matchingRecordings[0]!
  const sourceChunks = Array.isArray(recording.chunks) ? recording.chunks : []
  if (!sourceChunks.length) throw new Error('固定材料中没有可播放的录音块')

  const usedFiles = new Set<number>()
  let recordingOffsetSamples = 0
  const chunks = sourceChunks.map((value): RecordingChunk => {
    const source = jsonObject(value)
    const recordingSegment = source?.segment
    const chunkIndex = source?.index
    const samples = source?.samples
    if (!safeSamples(recordingSegment) || !safeSamples(chunkIndex) || !safeSamples(samples, true)) {
      throw new Error('录音清单包含无效的片段范围')
    }

    const matches = parsed.manifestFiles.flatMap((file, index) =>
      file.kind === 'AudioChunk' && file.recordingId === segment.recordingId &&
      file.segment === recordingSegment && file.chunkIndex === chunkIndex ? [{ file, index }] : [])
    if (matches.length !== 1) throw new Error('录音块与固定材料文件清单不一致')
    const { file, index: fileIndex } = matches[0]!
    const uploaded = material.upload.files.find((candidate) => candidate.index === fileIndex)
    const mediaType = audioType(file.path)
    const declaredSizeMatches = mediaType === 'audio/wav'
      ? file.sizeBytes === 44 + Number(samples) * 2
      : mediaType === 'audio/ogg' && Number(samples) > 0 && file.sizeBytes <= 64 * 1024 * 1024
    if (usedFiles.has(fileIndex) || !mediaType || file.kind !== 'AudioChunk' ||
        file.recordingId !== segment.recordingId || file.segment !== recordingSegment ||
        file.chunkIndex !== chunkIndex || file.samples !== samples || !audioTypeMatches(source, mediaType) ||
        !declaredSizeMatches || !validSha256(file.sha256) ||
        !Number.isSafeInteger(file.sizeBytes) || file.sizeBytes <= 0 ||
        !uploaded || uploaded.path !== file.path || uploaded.kind !== file.kind ||
        uploaded.sha256.toLowerCase() !== file.sha256.toLowerCase() || uploaded.sizeBytes !== file.sizeBytes) {
      throw new Error('录音块无法通过固定材料清单核对')
    }
    usedFiles.add(fileIndex)
    const chunk: RecordingChunk = {
      fileIndex, path: file.path, filename: file.path.split('/').at(-1) ?? '',
      sha256: file.sha256.toLowerCase(), sizeBytes: file.sizeBytes, samples,
      recordingSegment, chunkIndex, recordingOffsetSamples, mediaType,
    }
    recordingOffsetSamples += samples
    if (!Number.isSafeInteger(recordingOffsetSamples)) throw new Error('录音总样本数超出可定位范围')
    return chunk
  }).filter((chunk) => chunk.samples > 0)

  if (!safeSamples(segment.recordingOffsetSamples, true) || !safeSamples(segment.sourceOffsetSamples, true) ||
      !safeSamples(segment.samples) || !Number.isSafeInteger(segment.sourceFileIndex) || segment.sourceFileIndex < 0 ||
      !Number.isSafeInteger(segment.recordingSegment) || segment.recordingSegment <= 0 ||
      !Number.isSafeInteger(segment.chunkIndex) || segment.chunkIndex <= 0 ||
      !safeSamples(segment.timelineOffsetSamples, true) || segment.recordingId !== recording.id) {
    throw new Error('转写分片的录音内样本范围无效')
  }
  const startChunkIndex = chunks.findIndex((chunk) => chunk.fileIndex === segment.sourceFileIndex)
  const startChunk = chunks[startChunkIndex]
  const expectedRecordingOffset = startChunk
    ? startChunk.recordingOffsetSamples + segment.sourceOffsetSamples
    : Number.NaN
  if (!startChunk || startChunk.path !== segment.sourcePath || startChunk.sha256 !== segment.sourceSha256.toLowerCase() ||
      startChunk.recordingSegment !== segment.recordingSegment || startChunk.chunkIndex !== segment.chunkIndex ||
      !safeSamples(expectedRecordingOffset, true) || segment.recordingOffsetSamples !== expectedRecordingOffset ||
      segment.sourceOffsetSamples > startChunk.samples) {
    throw new Error('转写分片位置与固定录音样本范围不一致')
  }

  const sourceSpans = segment.sourceSpans == null
    ? [{
      recordingSegment: segment.recordingSegment,
      chunkIndex: segment.chunkIndex,
      sourceFileIndex: segment.sourceFileIndex,
      sourceFormat: startChunk.mediaType === 'audio/ogg' ? 'opus' : 'wav',
      sourceOffsetSamples: segment.sourceOffsetSamples,
      stepOffsetSamples: 0,
      recordingOffsetSamples: segment.recordingOffsetSamples,
      timelineOffsetSamples: segment.timelineOffsetSamples,
      samples: segment.samples,
      sourcePath: segment.sourcePath,
      sourceSha256: segment.sourceSha256,
    }]
    : segment.sourceSpans
  if (sourceSpans.length === 0) throw new Error('转写分片缺少可核对的原件范围')

  let stepOffsetSamples = 0
  let recordingEndSamples = segment.recordingOffsetSamples
  let timelineEndSamples = segment.timelineOffsetSamples
  const usedSourceFiles = new Set<number>()
  for (const span of sourceSpans) {
    const sourceChunkIndex = chunks.findIndex((chunk) => chunk.fileIndex === span.sourceFileIndex)
    const sourceChunk = chunks[sourceChunkIndex]
    const expectedFormat = sourceChunk?.mediaType === 'audio/ogg' ? 'opus' : 'wav'
    if (!sourceChunk || usedSourceFiles.has(span.sourceFileIndex) ||
        !Number.isSafeInteger(span.recordingSegment) || span.recordingSegment !== sourceChunk.recordingSegment ||
        !Number.isSafeInteger(span.chunkIndex) || span.chunkIndex !== sourceChunk.chunkIndex ||
        !Number.isSafeInteger(span.sourceOffsetSamples) || span.sourceOffsetSamples < 0 ||
        !safeSamples(span.samples) || span.sourceOffsetSamples > sourceChunk.samples ||
        span.samples > sourceChunk.samples - span.sourceOffsetSamples ||
        !Number.isSafeInteger(span.stepOffsetSamples) || span.stepOffsetSamples !== stepOffsetSamples ||
        !safeSamples(span.recordingOffsetSamples, true) || span.recordingOffsetSamples !== recordingEndSamples ||
        !safeSamples(span.timelineOffsetSamples, true) || span.timelineOffsetSamples !== timelineEndSamples ||
        span.sourceFormat !== expectedFormat || span.sourcePath !== sourceChunk.path ||
        !validSha256(span.sourceSha256) || span.sourceSha256.toLowerCase() !== sourceChunk.sha256) {
      throw new Error('转写分片位置与固定录音样本范围不一致')
    }
    if (span.sourceFileIndex === segment.sourceFileIndex && stepOffsetSamples === 0 &&
        (span.sourceOffsetSamples !== segment.sourceOffsetSamples ||
          span.recordingOffsetSamples !== segment.recordingOffsetSamples)) {
      throw new Error('转写分片起点与固定录音样本范围不一致')
    }
    usedSourceFiles.add(span.sourceFileIndex)
    stepOffsetSamples += span.samples
    recordingEndSamples += span.samples
    timelineEndSamples += span.samples
    if (!Number.isSafeInteger(stepOffsetSamples) || !Number.isSafeInteger(recordingEndSamples) ||
        !Number.isSafeInteger(timelineEndSamples)) {
      throw new Error('转写分片范围超出可定位范围')
    }
  }
  if (stepOffsetSamples !== segment.samples || sourceSpans[0]?.sourceFileIndex !== segment.sourceFileIndex ||
      sourceSpans[0]?.sourceOffsetSamples !== segment.sourceOffsetSamples ||
      sourceSpans[0]?.recordingOffsetSamples !== segment.recordingOffsetSamples) {
    throw new Error('转写分片位置与固定录音样本范围不一致')
  }

  return {
    recordingId: segment.recordingId, sampleRate: task.sampleRate, totalSamples: recordingOffsetSamples, chunks,
    startChunkIndex, startOffsetSamples: segment.sourceOffsetSamples,
  }
}

export function formatSampleTimestamp(samples: number, sampleRate: number): string {
  if (!safeSamples(samples, true) || !Number.isSafeInteger(sampleRate) || sampleRate <= 0) return '0:00.000000'
  const totalSeconds = Math.floor(samples / sampleRate)
  const minutes = Math.floor(totalSeconds / 60)
  const seconds = totalSeconds % 60
  const remainingSamples = samples % sampleRate
  const microseconds = Math.floor(remainingSamples * 1_000_000 / sampleRate)
  return minutes + ':' + String(seconds).padStart(2, '0') + '.' + String(microseconds).padStart(6, '0')
}

function errorText(error: unknown): string {
  return error instanceof Error ? error.message : '请求失败，请刷新核对'
}

function isNotAllowedError(error: unknown): boolean {
  return error !== null && typeof error === 'object' && 'name' in error && error.name === 'NotAllowedError'
}

type AudioSlot = 0 | 1

interface AudioPrefetch {
  chunkIndex: number
  slot: AudioSlot
  token: number
  controller: AbortController
  promise: Promise<void>
}

function otherAudioSlot(slot: AudioSlot): AudioSlot {
  return slot === 0 ? 1 : 0
}

function loadAudioSource(audio: HTMLAudioElement, source: string, signal: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal.aborted) {
      reject(Object.assign(new Error('音频加载已取消'), { name: 'AbortError' }))
      return
    }
    const finish = (action: () => void) => {
      audio.removeEventListener('loadedmetadata', loaded)
      audio.removeEventListener('error', failed)
      signal.removeEventListener('abort', aborted)
      action()
    }
    const loaded = () => finish(resolve)
    const failed = () => finish(() => reject(new Error('浏览器无法解码该录音文件')))
    const aborted = () => finish(() => reject(Object.assign(new Error('音频加载已取消'), { name: 'AbortError' })))
    audio.addEventListener('loadedmetadata', loaded, { once: true })
    audio.addEventListener('error', failed, { once: true })
    signal.addEventListener('abort', aborted, { once: true })
    audio.src = source
    audio.load()
  })
}

async function sha256Blob(blob: Blob): Promise<string> {
  const digest = new Uint8Array(await globalThis.crypto.subtle.digest('SHA-256', await blob.arrayBuffer()))
  return [...digest].map((part) => part.toString(16).padStart(2, '0')).join('')
}

export function NoteAsrRecordingPlayer({ task, segment, recordingNumber, serverBinding, requestKey, startSamples, showVersionDetails = true, onClose }: {
  task: NoteAsrTask
  segment: NoteAsrSegment
  recordingNumber: number
  serverBinding: string
  requestKey: number
  startSamples?: number
  showVersionDetails?: boolean
  onClose: () => void
}) {
  const audioRefs = useRef<[HTMLAudioElement | null, HTMLAudioElement | null]>([null, null])
  const objectUrlRefs = useRef<[string, string]>(['', ''])
  const loadedChunkIndexesRef = useRef<[number | null, number | null]>([null, null])
  const activeAudioSlotRef = useRef<AudioSlot>(0)
  const prefetchRef = useRef<AudioPrefetch | null>(null)
  const prefetchTokenRef = useRef(0)
  const controllerRef = useRef<AbortController | null>(null)
  const generationRef = useRef(0)
  const chunkLoadRef = useRef(0)
  const planRef = useRef<NoteAsrRecordingPlaybackPlan | null>(null)
  const activeChunkIndexRef = useRef<number | null>(null)
  const isSeekingRef = useRef(false)
  const lastCommittedSeekRef = useRef<number | null>(null)
  const playbackRateRef = useRef(1)
  const isPlayingRef = useRef(false)
  const [plan, setPlan] = useState<NoteAsrRecordingPlaybackPlan | null>(null)
  const [activeChunkIndex, setActiveChunkIndex] = useState<number | null>(null)
  const [currentSamples, setCurrentSamples] = useState(segment.recordingOffsetSamples)
  const [seekDraft, setSeekDraft] = useState(segment.recordingOffsetSamples)
  const [playbackRate, setPlaybackRate] = useState('1')
  const [isLoading, setIsLoading] = useState(true)
  const [isPlaying, setIsPlaying] = useState(false)
  const [needsPlayGesture, setNeedsPlayGesture] = useState(false)
  const [error, setError] = useState('')
  const [retry, setRetry] = useState(0)
  const [waveformsByFileIndex, setWaveformsByFileIndex] = useState<Record<number, number[] | null>>({})
  const versionId = task.versionId
  const setFirstAudio = useCallback((audio: HTMLAudioElement | null) => { audioRefs.current[0] = audio }, [])
  const setSecondAudio = useCallback((audio: HTMLAudioElement | null) => { audioRefs.current[1] = audio }, [])
  const playbackTask = useMemo<PlaybackTask>(() => ({
    noteId: task.noteId,
    versionId: task.versionId,
    sampleRate: task.sampleRate,
    inputSha256: task.inputSha256,
    manifestSha256: task.manifestSha256,
  }), [task.inputSha256, task.manifestSha256, task.noteId, task.sampleRate, task.versionId])
  const playbackSegment = useMemo<PlaybackSegment>(() => ({
    recordingId: segment.recordingId,
    recordingSegment: segment.recordingSegment,
    chunkIndex: segment.chunkIndex,
    recordingOffsetSamples: segment.recordingOffsetSamples,
    timelineOffsetSamples: segment.timelineOffsetSamples,
    sourceOffsetSamples: segment.sourceOffsetSamples,
    sourceFileIndex: segment.sourceFileIndex,
    sourcePath: segment.sourcePath,
    sourceSha256: segment.sourceSha256,
    sourceSpans: segment.sourceSpans,
    samples: segment.samples,
  }), [segment.chunkIndex, segment.recordingId, segment.recordingOffsetSamples, segment.recordingSegment,
    segment.samples, segment.sourceFileIndex, segment.sourceOffsetSamples, segment.sourcePath,
    segment.sourceSha256, segment.sourceSpans, segment.timelineOffsetSamples])

  const clearAudioSlot = useCallback((slot: AudioSlot) => {
    const audio = audioRefs.current[slot]
    if (audio) {
      audio.pause()
      audio.removeAttribute('src')
      audio.load()
    }
    if (objectUrlRefs.current[slot]) URL.revokeObjectURL(objectUrlRefs.current[slot])
    objectUrlRefs.current[slot] = ''
    loadedChunkIndexesRef.current[slot] = null
  }, [])

  const cancelPrefetch = useCallback(() => {
    prefetchTokenRef.current += 1
    const pending = prefetchRef.current
    prefetchRef.current = null
    if (pending) {
      pending.controller.abort()
      clearAudioSlot(pending.slot)
    }
  }, [clearAudioSlot])

  const fetchVerifiedChunk = useCallback(async (
    chunk: RecordingChunk,
    signal: AbortSignal,
    isCurrent: () => boolean,
  ): Promise<VerifiedRecordingChunk | null> => {
    const { blob } = await fetchBoundedDownload(
      '/api/v1/native-notes/versions/' + encodeURIComponent(versionId) + '/files/' + chunk.fileIndex,
      signal,
      {
        refreshOn401: true,
        expectedFilename: chunk.filename,
        expectedContentType: chunk.mediaType,
        maxBytes: chunk.sizeBytes,
        assertActive: () => {
          if (signal.aborted || canonicalServerBinding() !== serverBinding) {
            throw new Error('服务器或登录会话已改变，请重新打开转写任务。')
          }
        },
      },
    )
    if (!isCurrent()) return null
    if (blob.size !== chunk.sizeBytes) throw new Error('录音文件大小与固定材料不一致')
    const digest = await sha256Blob(blob)
    if (!isCurrent()) return null
    if (canonicalServerBinding() !== serverBinding) throw new Error('服务器或登录会话已改变，请重新打开转写任务。')
    if (digest !== chunk.sha256) throw new Error('录音文件摘要与固定材料不一致')
    const waveformPeaks = await decodeWaveform(blob)
    if (!isCurrent()) return null
    return { blob, waveformPeaks }
  }, [serverBinding, versionId])

  const loadBlobIntoSlot = useCallback(async (
    slot: AudioSlot,
    chunkIndex: number,
    blob: Blob,
    signal: AbortSignal,
    isCurrent: () => boolean,
  ): Promise<boolean> => {
    const audio = audioRefs.current[slot]
    if (!audio || !isCurrent()) return false
    clearAudioSlot(slot)
    const objectUrl = URL.createObjectURL(blob)
    objectUrlRefs.current[slot] = objectUrl
    try {
      await loadAudioSource(audio, objectUrl, signal)
      if (!isCurrent()) return false
      loadedChunkIndexesRef.current[slot] = chunkIndex
      return true
    } catch (failure) {
      if (isCurrent()) clearAudioSlot(slot)
      throw failure
    }
  }, [clearAudioSlot])

  const prefetchNextChunk = useCallback((
    chunkIndex: number,
    activeSlot: AudioSlot,
    generation: number,
    parentSignal: AbortSignal,
  ) => {
    const currentPlan = planRef.current
    const nextIndex = chunkIndex + 1
    const chunk = currentPlan?.chunks[nextIndex]
    if (!currentPlan || !chunk) return
    const slot = otherAudioSlot(activeSlot)
    if (loadedChunkIndexesRef.current[slot] === nextIndex ||
        (prefetchRef.current?.chunkIndex === nextIndex && prefetchRef.current.slot === slot)) return

    cancelPrefetch()
    clearAudioSlot(slot)
    const token = ++prefetchTokenRef.current
    const controller = new AbortController()
    const cancelWithParent = () => controller.abort()
    if (parentSignal.aborted) controller.abort()
    else parentSignal.addEventListener('abort', cancelWithParent, { once: true })
    const isCurrent = () => !controller.signal.aborted && generationRef.current === generation &&
      prefetchTokenRef.current === token
    const pending: AudioPrefetch = {
      chunkIndex: nextIndex,
      slot,
      token,
      controller,
      promise: Promise.resolve(),
    }
    prefetchRef.current = pending
    pending.promise = (async () => {
      try {
        const downloaded = await fetchVerifiedChunk(chunk, controller.signal, isCurrent)
        if (!downloaded || !isCurrent()) return
        setWaveformsByFileIndex((current) => ({ ...current, [chunk.fileIndex]: downloaded.waveformPeaks }))
        const loaded = await loadBlobIntoSlot(slot, nextIndex, downloaded.blob, controller.signal, isCurrent)
        if (!loaded || !isCurrent()) return
        const audio = audioRefs.current[slot]
        if (audio) audio.playbackRate = playbackRateRef.current
      } catch {
        if (isCurrent()) clearAudioSlot(slot)
      } finally {
        parentSignal.removeEventListener('abort', cancelWithParent)
        if (prefetchRef.current === pending) prefetchRef.current = null
      }
    })()
  }, [cancelPrefetch, clearAudioSlot, fetchVerifiedChunk, loadBlobIntoSlot])

  const loadChunk = useCallback(async (chunkIndex: number, offsetSamples: number, autoplay: boolean) => {
    const currentPlan = planRef.current
    const controller = controllerRef.current
    const generation = generationRef.current
    const chunk = currentPlan?.chunks[chunkIndex]
    if (!currentPlan || !controller || !chunk) return
    const loadId = ++chunkLoadRef.current
    const isCurrent = () => !controller.signal.aborted && generationRef.current === generation && chunkLoadRef.current === loadId
    const pendingPrefetch = prefetchRef.current?.chunkIndex === chunkIndex ? prefetchRef.current : null
    if (prefetchRef.current && !pendingPrefetch) cancelPrefetch()
    const cachedSlotIndex = loadedChunkIndexesRef.current.findIndex((value) => value === chunkIndex)
    const targetSlot = cachedSlotIndex >= 0
      ? cachedSlotIndex as AudioSlot
      : pendingPrefetch?.slot ?? (activeChunkIndexRef.current === null
        ? activeAudioSlotRef.current
        : otherAudioSlot(activeAudioSlotRef.current))
    const previousAudio = audioRefs.current[activeAudioSlotRef.current]
    previousAudio?.pause()
    isPlayingRef.current = false
    setIsPlaying(false)
    setNeedsPlayGesture(false)
    setIsLoading(true)
    setError('')

    try {
      if (pendingPrefetch) await pendingPrefetch.promise
      if (!isCurrent()) return
      if (loadedChunkIndexesRef.current[targetSlot] !== chunkIndex) {
        clearAudioSlot(targetSlot)
        const downloaded = await fetchVerifiedChunk(chunk, controller.signal, isCurrent)
        if (!downloaded || !isCurrent()) return
        setWaveformsByFileIndex((current) => ({ ...current, [chunk.fileIndex]: downloaded.waveformPeaks }))
        await loadBlobIntoSlot(targetSlot, chunkIndex, downloaded.blob, controller.signal, isCurrent)
      }
      if (!isCurrent()) return
      const audio = audioRefs.current[targetSlot]
      if (!audio || loadedChunkIndexesRef.current[targetSlot] !== chunkIndex) return

      audio.currentTime = offsetSamples / currentPlan.sampleRate
      audio.playbackRate = playbackRateRef.current
      activeAudioSlotRef.current = targetSlot
      activeChunkIndexRef.current = chunkIndex
      setActiveChunkIndex(chunkIndex)
      const absoluteSample = chunk.recordingOffsetSamples + offsetSamples
      setCurrentSamples(absoluteSample)
      setSeekDraft(absoluteSample)
      setIsLoading(false)
      prefetchNextChunk(chunkIndex, targetSlot, generation, controller.signal)
      if (autoplay) {
        try {
          await audio.play()
          if (!isCurrent()) return
          isPlayingRef.current = true
          setIsPlaying(true)
          setNeedsPlayGesture(false)
        } catch (failure) {
          if (!isCurrent()) return
          if (isNotAllowedError(failure)) {
            isPlayingRef.current = false
            setIsPlaying(false)
            setNeedsPlayGesture(true)
          } else {
            throw failure
          }
        }
      }
    } catch (failure) {
      if (!isCurrent()) return
      isPlayingRef.current = false
      setIsPlaying(false)
      setIsLoading(false)
      activeChunkIndexRef.current = null
      setActiveChunkIndex(null)
      clearAudioSlot(targetSlot)
      setError(showVersionDetails ? errorText(failure) : '原录音读取或播放失败，请刷新核对。')
    }
  }, [cancelPrefetch, clearAudioSlot, fetchVerifiedChunk, loadBlobIntoSlot, prefetchNextChunk, showVersionDetails])

  useEffect(() => {
    const generation = ++generationRef.current
    const controller = new AbortController()
    controllerRef.current = controller
    cancelPrefetch()
    activeAudioSlotRef.current = 0
    clearAudioSlot(0)
    clearAudioSlot(1)
    loadedChunkIndexesRef.current = [null, null]
    chunkLoadRef.current += 1
    planRef.current = null
    activeChunkIndexRef.current = null
    isPlayingRef.current = false
    setPlan(null)
    setActiveChunkIndex(null)
    setCurrentSamples(playbackSegment.recordingOffsetSamples)
    setSeekDraft(playbackSegment.recordingOffsetSamples)
    setPlaybackRate('1')
    playbackRateRef.current = 1
    setIsLoading(true)
    setIsPlaying(false)
    setNeedsPlayGesture(false)
    setError('')
    setWaveformsByFileIndex({})

    const isCurrent = () => !controller.signal.aborted && generationRef.current === generation
    async function prepare() {
      try {
        if (canonicalServerBinding() !== serverBinding) throw new Error('服务器或登录会话已改变，请重新打开转写任务。')
        const material = await aiApi.noteAsrVersion(playbackTask.versionId, controller.signal)
        if (!isCurrent()) return
        const playbackPlan = await buildNoteAsrRecordingPlaybackPlan(playbackTask, playbackSegment, material)
        if (!isCurrent()) return
        planRef.current = playbackPlan
        setPlan(playbackPlan)
        const requestedSamples = Number.isSafeInteger(startSamples) ? startSamples! : segment.recordingOffsetSamples
        const segmentStart = segment.recordingOffsetSamples
        const segmentEnd = segmentStart + segment.samples
        const targetSamples = Math.max(segmentStart, Math.min(segmentEnd - 1, requestedSamples))
        const targetChunkIndex = playbackPlan.chunks.findIndex((chunk) =>
          targetSamples >= chunk.recordingOffsetSamples && targetSamples < chunk.recordingOffsetSamples + chunk.samples)
        const targetChunk = playbackPlan.chunks[targetChunkIndex]
        if (targetChunk) {
          await loadChunk(targetChunkIndex, targetSamples - targetChunk.recordingOffsetSamples, true)
        } else {
          await loadChunk(playbackPlan.startChunkIndex, playbackPlan.startOffsetSamples, true)
        }
      } catch (failure) {
        if (!isCurrent()) return
        setIsLoading(false)
        setError(showVersionDetails ? errorText(failure) : '无法核对固定版本录音，请刷新后重试。')
      }
    }
    void prepare()

    return () => {
      controller.abort()
      if (controllerRef.current === controller) controllerRef.current = null
      generationRef.current += 1
      chunkLoadRef.current += 1
      planRef.current = null
      isPlayingRef.current = false
      cancelPrefetch()
      clearAudioSlot(0)
      clearAudioSlot(1)
    }
  }, [cancelPrefetch, clearAudioSlot, loadChunk, playbackSegment, playbackTask, requestKey, retry, segment.recordingOffsetSamples, segment.samples, serverBinding, showVersionDetails, startSamples])

  const togglePlayback = async () => {
    const audio = audioRefs.current[activeAudioSlotRef.current]
    if (!audio || !audio.src) return
    if (!audio.paused) {
      audio.pause()
      return
    }
    try {
      await audio.play()
      isPlayingRef.current = true
      setIsPlaying(true)
      setNeedsPlayGesture(false)
      setError('')
    } catch (failure) {
      if (isNotAllowedError(failure)) {
        setNeedsPlayGesture(true)
        return
      }
      setError(showVersionDetails ? errorText(failure) : '当前浏览器暂时无法播放该录音。')
    }
  }

  const commitSeek = (targetSamples: number) => {
    const currentPlan = planRef.current
    if (!currentPlan || !safeSamples(targetSamples, true)) return
    const target = Math.min(targetSamples, currentPlan.totalSamples)
    if (lastCommittedSeekRef.current === target) return
    lastCommittedSeekRef.current = target
    if (target === currentPlan.totalSamples) {
      const lastIndex = currentPlan.chunks.length - 1
      const lastChunk = currentPlan.chunks[lastIndex]
      isPlayingRef.current = false
      setIsPlaying(false)
      audioRefs.current[activeAudioSlotRef.current]?.pause()
      setCurrentSamples(target)
      setSeekDraft(target)
      if (lastChunk && activeChunkIndexRef.current === lastIndex && audioRefs.current[activeAudioSlotRef.current]?.readyState) {
        audioRefs.current[activeAudioSlotRef.current]!.currentTime = lastChunk.samples / currentPlan.sampleRate
      } else if (lastChunk) {
        void loadChunk(lastIndex, lastChunk.samples, false)
      }
      return
    }

    const targetChunkIndex = currentPlan.chunks.findIndex((chunk) =>
      target >= chunk.recordingOffsetSamples && target < chunk.recordingOffsetSamples + chunk.samples)
    const targetChunk = currentPlan.chunks[targetChunkIndex]
    if (!targetChunk) return
    const offsetSamples = target - targetChunk.recordingOffsetSamples
    const audio = audioRefs.current[activeAudioSlotRef.current]
    if (activeChunkIndexRef.current === targetChunkIndex && audio?.readyState) {
      audio.currentTime = offsetSamples / currentPlan.sampleRate
      setCurrentSamples(target)
      setSeekDraft(target)
    } else {
      void loadChunk(targetChunkIndex, offsetSamples, isPlayingRef.current)
    }
  }

  const onEnded = (slot: AudioSlot) => {
    if (slot !== activeAudioSlotRef.current) return
    const currentPlan = planRef.current
    const currentIndex = activeChunkIndexRef.current
    if (!currentPlan || currentIndex == null) return
    if (currentIndex + 1 >= currentPlan.chunks.length) {
      isPlayingRef.current = false
      setIsPlaying(false)
      setCurrentSamples(currentPlan.totalSamples)
      setSeekDraft(currentPlan.totalSamples)
      return
    }
    void loadChunk(currentIndex + 1, 0, true)
  }

  const onTimeUpdate = (slot: AudioSlot) => {
    if (slot !== activeAudioSlotRef.current) return
    const currentPlan = planRef.current
    const chunk = currentPlan?.chunks[activeChunkIndexRef.current ?? -1]
    const audio = audioRefs.current[slot]
    if (!currentPlan || !chunk || !audio || !Number.isFinite(audio.currentTime)) return
    const sample = Math.min(currentPlan.totalSamples, chunk.recordingOffsetSamples +
      Math.max(0, Math.round(audio.currentTime * currentPlan.sampleRate)))
    setCurrentSamples(sample)
    if (!isSeekingRef.current) setSeekDraft(sample)
  }

  const changeRate = (value: string) => {
    const rate = Number(value)
    if (![0.5, 0.75, 1, 1.25, 1.5, 1.75, 2].includes(rate)) return
    playbackRateRef.current = rate
    setPlaybackRate(value)
    for (const audio of audioRefs.current) if (audio) audio.playbackRate = rate
  }

  const onAudioPlay = (slot: AudioSlot) => {
    if (slot !== activeAudioSlotRef.current) return
    isPlayingRef.current = true
    setIsPlaying(true)
  }

  const onAudioPause = (slot: AudioSlot) => {
    if (slot !== activeAudioSlotRef.current) return
    isPlayingRef.current = false
    setIsPlaying(false)
  }

  const onAudioError = (slot: AudioSlot) => {
    if (slot !== activeAudioSlotRef.current || activeChunkIndexRef.current == null) return
    isPlayingRef.current = false
    setIsPlaying(false)
    setIsLoading(false)
    setError(showVersionDetails ? '浏览器无法继续播放该录音文件' : '原录音播放失败，请刷新后重试。')
  }

  const waveformBars = useMemo(() => {
    if (!plan) return []
    const bucketCount = 96
    return Array.from({ length: bucketCount }, (_, bucketIndex) => {
      const sample = Math.min(plan.totalSamples - 1, Math.floor((bucketIndex + 0.5) * plan.totalSamples / bucketCount))
      const chunk = plan.chunks.find((candidate) =>
        sample >= candidate.recordingOffsetSamples && sample < candidate.recordingOffsetSamples + candidate.samples)
      if (!chunk) return { height: 8, known: false, played: sample <= currentSamples }

      const peaks = waveformsByFileIndex[chunk.fileIndex]
      const hasPeak = Array.isArray(peaks) && peaks.length > 0
      const peakIndex = hasPeak
        ? Math.min(peaks.length - 1, Math.floor((sample - chunk.recordingOffsetSamples) * peaks.length / chunk.samples))
        : -1
      const height = hasPeak ? Math.max(7, Math.round((peaks[peakIndex] ?? 0) * 100)) : 8
      return { height, known: hasPeak, played: sample <= currentSamples }
    })
  }, [currentSamples, plan, waveformsByFileIndex])

  return <section aria-label={'录音 ' + recordingNumber + ' 回放'} className="space-y-3 rounded-ctl border border-primary/30 bg-primary/5 p-4">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h4 className="text-sm font-semibold text-text-1">录音 {recordingNumber} 回放</h4>
      <div className="flex items-center gap-3"><span className="text-xs text-text-3">片段 {formatSampleTimestamp(segment.recordingOffsetSamples, task.sampleRate)}–{formatSampleTimestamp(segment.recordingOffsetSamples + segment.samples, task.sampleRate)}</span>
        <Button size="sm" variant="ghost" onClick={onClose}>关闭回放</Button></div>
    </div>
    <audio ref={setFirstAudio} preload="auto" aria-hidden="true" tabIndex={-1} className="sr-only"
      onEnded={() => onEnded(0)} onTimeUpdate={() => onTimeUpdate(0)} onPlay={() => onAudioPlay(0)}
      onPause={() => onAudioPause(0)} onError={() => onAudioError(0)} />
    <audio ref={setSecondAudio} preload="auto" aria-hidden="true" tabIndex={-1} className="sr-only"
      onEnded={() => onEnded(1)} onTimeUpdate={() => onTimeUpdate(1)} onPlay={() => onAudioPlay(1)}
      onPause={() => onAudioPause(1)} onError={() => onAudioError(1)} />
    {isLoading && <p role="status" className="text-sm text-text-2">正在核对并加载录音…</p>}
    {error && <div className="flex flex-wrap items-center gap-2"><p role="alert" className="text-sm text-text-2">{error}</p>
      <Button size="sm" variant="secondary" onClick={() => setRetry((value) => value + 1)}>重试读取原录音</Button></div>}
    {plan && !error && <div className="space-y-3">
      <div className="flex flex-wrap items-center gap-2">
        <Button size="sm" variant="secondary" disabled={isLoading || activeChunkIndex == null}
          onClick={() => void togglePlayback()}>{isPlaying ? '暂停' : needsPlayGesture ? '播放录音' : '播放'}</Button>
        <label className="flex items-center gap-2 text-xs text-text-2">播放速度
          <Select ariaLabel="播放速度" value={playbackRate} options={[0.5, 0.75, 1, 1.25, 1.5, 1.75, 2].map((rate) => ({ value: String(rate), label: rate + '×' }))}
            onValueChange={changeRate} /></label>
        <span className="text-xs text-text-3">{activeChunkIndex == null ? '等待音频' : '已同步 · 已校验'}</span>
      </div>
      <div role="img" aria-label="录音波形进度" className="flex h-12 items-center gap-px overflow-hidden rounded-ctl bg-surface px-2">
        {waveformBars.map((bar, index) => <span key={index} aria-hidden="true"
          className={bar.played ? 'flex-1 rounded-full bg-primary' : bar.known ? 'flex-1 rounded-full bg-text-3' : 'flex-1 rounded-full bg-border'}
          style={{ height: bar.height + '%' }} />)}
      </div>
      <label className="block space-y-1 text-xs text-text-2">
        <span className="sr-only">录音播放进度</span>
        <input type="range" aria-label="录音播放进度" min={0} max={plan.totalSamples} step={1}
          value={Math.min(seekDraft, plan.totalSamples)} disabled={isLoading}
          onPointerDown={() => { isSeekingRef.current = true }}
          onKeyDown={() => { isSeekingRef.current = true }}
          onChange={(event) => { lastCommittedSeekRef.current = null; setSeekDraft(Number(event.currentTarget.value)) }}
          onPointerUp={(event) => { commitSeek(Number(event.currentTarget.value)); isSeekingRef.current = false }}
          onKeyUp={(event) => { commitSeek(Number(event.currentTarget.value)); isSeekingRef.current = false }}
          onBlur={(event) => { commitSeek(Number(event.currentTarget.value)); isSeekingRef.current = false }}
          className="w-full accent-primary" />
        <span className="flex justify-between font-mono"><span>{formatSampleTimestamp(currentSamples, plan.sampleRate)}</span>
          <span>{formatSampleTimestamp(plan.totalSamples, plan.sampleRate)}</span></span>
      </label>
    </div>}
  </section>
}

export function NoteRecordingMarkerPlayer({
  noteId,
  versionId,
  recordingId,
  offsetSamples,
  recordingNumber,
  serverBinding,
  requestKey,
  showVersionDetails = false,
  onClose,
}: {
  noteId: string
  versionId: string
  recordingId: string
  offsetSamples: number
  recordingNumber: number
  serverBinding: string
  requestKey: number
  showVersionDetails?: boolean
  onClose: () => void
}) {
  const [playback, setPlayback] = useState<{ task: NoteAsrTask; segment: NoteAsrSegment } | null>(null)
  const [error, setError] = useState('')
  const [retry, setRetry] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    let current = true
    setPlayback(null)
    setError('')

    const prepare = async () => {
      try {
        const material = await aiApi.noteAsrVersion(versionId, controller.signal)
        if (!current) return
        if (canonicalServerBinding() !== serverBinding || material.upload.noteId !== noteId ||
            material.upload.versionId !== versionId || material.upload.phase === 'Uploading') {
          throw new Error('录音材料与当前笔记版本不一致')
        }
        const inputHash = await sha256Hex(new TextEncoder().encode(material.inputJson))
        const manifestHash = await sha256Hex(new TextEncoder().encode(material.manifestJson))
        const input = jsonObject(JSON.parse(material.inputJson))
        const manifest = jsonObject(JSON.parse(material.manifestJson))
        if (!input || !manifest || manifest.inputSha256 !== inputHash) {
          throw new Error('固定材料摘要无法核对')
        }
        const matches = (Array.isArray(input.recordings) ? input.recordings : [])
          .map(jsonObject).filter((recording) => recording?.id === recordingId)
        if (matches.length !== 1) throw new Error('固定材料中找不到这条录音')
        const recording = matches[0]!
        const manifestFiles = Array.isArray(manifest.files) ? manifest.files.map(jsonObject) : []
        const chunks = Array.isArray(recording.chunks) ? recording.chunks.map(jsonObject)
          .filter((chunk): chunk is JsonObject => chunk !== null)
          .sort((left, right) => Number(left.segment) - Number(right.segment) || Number(left.index) - Number(right.index)) : []
        let cumulativeSamples = 0
        let target: { chunk: JsonObject; fileIndex: number; file: JsonObject; startSamples: number } | null = null
        for (const chunk of chunks) {
          if (!chunk || !safeSamples(chunk.samples, true)) throw new Error('录音片段范围无效')
          const match = manifestFiles.flatMap((file, fileIndex) =>
            file?.kind === 'AudioChunk' && file.recordingId === recordingId &&
              file.segment === chunk.segment && file.chunkIndex === chunk.index ? [{ file, fileIndex }] : [])
          if (match.length !== 1) throw new Error('录音片段与固定材料清单不一致')
          if (Number(chunk.samples) > 0 && offsetSamples < cumulativeSamples + Number(chunk.samples)) {
            target = { chunk, fileIndex: match[0]!.fileIndex, file: match[0]!.file, startSamples: cumulativeSamples }
            break
          }
          cumulativeSamples += Number(chunk.samples)
        }
        if (!target && chunks.length > 0 && offsetSamples === cumulativeSamples) {
          const chunk = chunks.at(-1)
          if (chunk && safeSamples(chunk.samples, true) && Number(chunk.samples) > 0) {
            const match = manifestFiles.flatMap((file, fileIndex) =>
              file?.kind === 'AudioChunk' && file.recordingId === recordingId &&
                file.segment === chunk.segment && file.chunkIndex === chunk.index ? [{ file, fileIndex }] : [])
            if (match.length === 1) {
              target = { chunk, fileIndex: match[0]!.fileIndex, file: match[0]!.file,
                startSamples: Math.max(0, cumulativeSamples - Number(chunk.samples)) }
            }
          }
        }
        if (!target || !validSha256(target.file.sha256) || typeof target.file.path !== 'string') {
          throw new Error('标记位置超出可播放的固定录音范围')
        }
        const sample = Math.min(offsetSamples, target.startSamples + Number(target.chunk.samples) - 1)
        const task = {
          noteId, versionId, sampleRate: RECORDING_SAMPLE_RATE_HZ,
          inputSha256: inputHash, manifestSha256: manifestHash,
        } as unknown as NoteAsrTask
        const segment = {
          recordingId,
          recordingOffsetSamples: sample,
          sourceOffsetSamples: sample - target.startSamples,
          sourceFileIndex: target.fileIndex,
          sourcePath: target.file.path,
          sourceSha256: target.file.sha256.toLowerCase(),
          samples: 1,
        } as NoteAsrSegment
        if (current) setPlayback({ task, segment })
      } catch (failure) {
        if (current && !controller.signal.aborted) setError(errorText(failure))
      }
    }
    void prepare()
    return () => {
      current = false
      controller.abort()
    }
  }, [noteId, offsetSamples, recordingId, retry, serverBinding, versionId])

  if (playback) return <NoteAsrRecordingPlayer
    task={playback.task}
    segment={playback.segment}
    recordingNumber={recordingNumber}
    serverBinding={serverBinding}
    requestKey={requestKey}
    showVersionDetails={showVersionDetails}
    onClose={onClose}
  />
  return <section className="space-y-2 rounded-ctl border border-primary/30 bg-primary/5 p-3" aria-label="录音标记回放">
    {error
      ? <div className="flex flex-wrap items-center gap-2"><p role="alert" className="text-sm text-text-2">{error}</p>
        <Button size="sm" variant="secondary" onClick={() => setRetry((value) => value + 1)}>重试</Button>
        <Button size="sm" variant="ghost" onClick={onClose}>关闭</Button></div>
      : <p role="status" className="text-sm text-text-2">正在核对固定录音并定位到标记…</p>}
  </section>
}
