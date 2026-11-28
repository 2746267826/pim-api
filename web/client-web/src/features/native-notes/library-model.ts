import type { components } from '@/api/generated'
import type { NoteLibrarySource } from './api'

export interface NoteLibraryEntry {
  noteId: string
  title: string
  currentVersionId: string
  hasConflict: boolean
  createdAt: string | null
  audio: NoteLibraryAudio
  processing: NoteLibraryProcessing
}

export type NoteLibraryAudio =
  | { availability: 'none' }
  | {
      availability: 'available'
      recordingCount: number
      totalSamples: number
      sampleRate: number
      totalDurationMilliseconds: number
    }
  | { availability: 'unknown' }

export type NoteLibraryProcessing =
  | {
      availability: 'known'
      uploadPhase: string
      uploadCreatedAt: string
      state: components['schemas']['NoteProcessingState']
      transcriptionState: components['schemas']['NoteProcessingChainState']
      organizationState: components['schemas']['NoteProcessingChainState']
      transcriptionUpdatedAt: string | null
      organizationUpdatedAt: string | null
    }
  | { availability: 'unknown' }

export type NoteLibrarySort = 'recent-upload' | 'recent-created'

export function groupNoteLibrary(items: NoteLibrarySource[]): NoteLibraryEntry[] {
  return items.map((item) => ({
    noteId: item.noteId,
    title: item.title || '未命名笔记',
    currentVersionId: item.currentVersionId,
    hasConflict: item.hasConflict,
    createdAt: validTimestamp(item.createdAt),
    audio: mapAudio(item.audio),
    processing: mapProcessing(item.processing),
  }) satisfies NoteLibraryEntry)
}

export function sortNoteLibrary(
  items: NoteLibraryEntry[],
  sort: NoteLibrarySort,
): NoteLibraryEntry[] {
  const field = sort === 'recent-created' ? 'createdAt' : null
  return [...items].sort((left, right) => {
    if (field) {
      const byCreated = compareTimestamp(right.createdAt, left.createdAt)
      if (byCreated !== 0) return byCreated
    }
    const byUpload = compareTimestamp(
      right.processing.availability === 'known' ? right.processing.uploadCreatedAt : null,
      left.processing.availability === 'known' ? left.processing.uploadCreatedAt : null,
    )
    if (byUpload !== 0) return byUpload
    return left.noteId.localeCompare(right.noteId)
  })
}

function mapAudio(audio: NoteLibrarySource['audio'] | undefined): NoteLibraryAudio {
  if (!audio || !isCount(audio.recordingCount) || !isCount(audio.totalSamples) ||
      !isCount(audio.sampleRate) || !isCount(audio.totalDurationMilliseconds)) {
    return { availability: 'unknown' }
  }
  if (audio.recordingCount === 0) return { availability: 'none' }
  return {
    availability: 'available',
    recordingCount: audio.recordingCount,
    totalSamples: audio.totalSamples,
    sampleRate: audio.sampleRate,
    totalDurationMilliseconds: audio.totalDurationMilliseconds,
  }
}

function mapProcessing(
  processing: NoteLibrarySource['processing'] | undefined,
): NoteLibraryProcessing {
  if (!processing || typeof processing.uploadPhase !== 'string' ||
      !validTimestamp(processing.uploadCreatedAt) ||
      typeof processing.state !== 'string' ||
      typeof processing.transcriptionState !== 'string' ||
      typeof processing.organizationState !== 'string') {
    return { availability: 'unknown' }
  }
  return {
    availability: 'known',
    uploadPhase: processing.uploadPhase,
    uploadCreatedAt: processing.uploadCreatedAt,
    state: processing.state,
    transcriptionState: processing.transcriptionState,
    organizationState: processing.organizationState,
    transcriptionUpdatedAt: validTimestamp(processing.transcriptionUpdatedAt),
    organizationUpdatedAt: validTimestamp(processing.organizationUpdatedAt),
  }
}

function isCount(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0
}

function validTimestamp(value: string | null | undefined): string | null {
  return typeof value === 'string' && value.length > 0 ? value : null
}

function compareTimestamp(left: string | null, right: string | null): number {
  const leftValue = timestampValue(left)
  const rightValue = timestampValue(right)
  return leftValue === rightValue ? 0 : leftValue - rightValue
}

function timestampValue(value: string | null): number {
  if (!value) return Number.NEGATIVE_INFINITY
  const parsed = Date.parse(value)
  return Number.isNaN(parsed) ? Number.NEGATIVE_INFINITY : parsed
}
