import type { components } from '@/api/generated'
import type { NoteLibrarySource } from './api'
import type { NoteFolderPathSegment } from './folder-model'

export interface NoteLibraryEntry {
  noteId: string
  title: string
  currentVersionId: string
  hasConflict: boolean
  createdAt: string | null
  lastModifiedAt: string | null
  folderId: string | null
  folderPath: NoteFolderPathSegment[]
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

export function groupNoteLibrary(items: NoteLibrarySource[]): NoteLibraryEntry[] {
  return items.map((item) => ({
    noteId: item.noteId,
    title: item.title || '未命名笔记',
    currentVersionId: item.currentVersionId,
    hasConflict: item.hasConflict,
    createdAt: validTimestamp(item.createdAt),
    lastModifiedAt: validTimestamp(item.lastModifiedAt),
    folderId: folderId(item),
    folderPath: folderPath(item),
    audio: mapAudio(item.audio),
    processing: mapProcessing(item.processing),
  }) satisfies NoteLibraryEntry)
}

function folderId(item: NoteLibrarySource): string | null {
  const value = (item as { folderId?: unknown }).folderId
  return typeof value === 'string' && value.length > 0 ? value : null
}

function folderPath(item: NoteLibrarySource): NoteFolderPathSegment[] {
  const value = (item as { folderPath?: unknown }).folderPath
  if (!Array.isArray(value)) return []
  return value.flatMap((segment) => {
    if (!segment || typeof segment !== 'object') return []
    const candidate = segment as { folderId?: unknown; name?: unknown }
    return typeof candidate.folderId === 'string' && candidate.folderId.length > 0 &&
      typeof candidate.name === 'string' && candidate.name.length > 0
      ? [{ folderId: candidate.folderId, name: candidate.name }]
      : []
  })
}

export function sortNoteLibrary(items: NoteLibraryEntry[]): NoteLibraryEntry[] {
  return [...items].sort((left, right) => {
    const byModified = compareTimestamp(right.lastModifiedAt, left.lastModifiedAt)
    if (byModified !== 0) return byModified
    const byCreated = compareTimestamp(right.createdAt, left.createdAt)
    if (byCreated !== 0) return byCreated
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
