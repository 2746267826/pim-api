import { describe, expect, it } from 'vitest'
import type { NoteLibrarySource } from './api'
import { groupNoteLibrary, sortNoteLibrary } from './library-model'

const noteId = '11111111-1111-4111-8111-111111111111'
const versionId = '33333333-3333-4333-8333-333333333333'

function summary(overrides: Partial<NoteLibrarySource> = {}): NoteLibrarySource {
  return {
    noteId,
    title: '课堂笔记',
    currentVersionId: versionId,
    hasConflict: false,
    createdAt: '2026-10-20T09:30:00Z',
    lastModifiedAt: '2026-11-03T08:00:00Z',
    folderId: null,
    folderPath: [],
    tags: [],
    isPinned: false,
    isFavorite: false,
    audio: {
      recordingCount: 2,
      totalSamples: 1_040_000,
      sampleRate: 16_000,
      totalDurationMilliseconds: 65_000,
    },
    processing: {
      uploadPhase: 'Uploaded',
      uploadCreatedAt: '2026-11-01T10:00:00Z',
      state: 'Completed',
      transcriptionState: 'Succeeded',
      organizationState: 'Succeeded',
      transcriptionUpdatedAt: '2026-11-01T10:05:00Z',
      organizationUpdatedAt: '2026-11-01T10:07:00Z',
    },
    ...overrides,
  }
}

describe('native note library model', () => {
  it('maps title, creation time, last modification time, cumulative recording duration and per-note processing states', () => {
    const [entry] = groupNoteLibrary([summary({
      hasConflict: true,
      isPinned: true,
      isFavorite: true,
    })])

    expect(entry).toMatchObject({
      noteId,
      title: '课堂笔记',
      currentVersionId: versionId,
      hasConflict: true,
      isPinned: true,
      isFavorite: true,
      createdAt: '2026-10-20T09:30:00Z',
      lastModifiedAt: '2026-11-03T08:00:00Z',
      audio: {
        availability: 'available',
        recordingCount: 2,
        totalDurationMilliseconds: 65_000,
      },
      processing: {
        availability: 'known',
        uploadPhase: 'Uploaded',
        state: 'Completed',
        transcriptionState: 'Succeeded',
        organizationState: 'Succeeded',
      },
    })
  })

  it('uses the empty recording state instead of inventing a duration', () => {
    const [entry] = groupNoteLibrary([summary({
      audio: { recordingCount: 0, totalSamples: 0, sampleRate: 16_000, totalDurationMilliseconds: 0 },
    })])

    expect(entry?.audio).toEqual({ availability: 'none' })
  })

  it('keeps old-server rows readable when creation, recording or processing fields are absent', () => {
    const legacy = {
      noteId,
      title: '旧服务笔记',
      currentVersionId: versionId,
      hasConflict: false,
    } as unknown as NoteLibrarySource
    const [entry] = groupNoteLibrary([legacy])

    expect(entry).toMatchObject({
      title: '旧服务笔记',
      createdAt: null,
      lastModifiedAt: null,
      audio: { availability: 'unknown' },
      processing: { availability: 'unknown' },
    })
  })

  it('falls back to a readable title without merging distinct notes', () => {
    const other = '99999999-9999-4999-8999-999999999999'
    const items = groupNoteLibrary([
      summary({ title: '' }),
      summary({ noteId: other, title: '课堂笔记' }),
    ])

    expect(items).toHaveLength(2)
    expect(items[0]?.title).toBe('未命名笔记')
  })

  it('sorts by last modification time, not by creation or upload time', () => {
    const first = summary({
      noteId: '11111111-1111-4111-8111-111111111111',
      createdAt: '2026-10-03T00:00:00Z',
      lastModifiedAt: '2026-11-01T00:00:00Z',
      processing: {
        ...summary().processing,
        uploadCreatedAt: '2026-11-02T00:00:00Z',
      },
    })
    const second = summary({
      noteId: '22222222-2222-4222-8222-222222222222',
      createdAt: '2026-10-01T00:00:00Z',
      lastModifiedAt: '2026-11-03T00:00:00Z',
      processing: {
        ...summary().processing,
        uploadCreatedAt: '2026-11-01T00:00:00Z',
      },
    })
    const entries = groupNoteLibrary([first, second])

    expect(sortNoteLibrary(entries).map((item) => item.noteId))
      .toEqual([second.noteId, first.noteId])
  })

  it('keeps an unknown edit time and compares it by creation time without rewriting it', () => {
    const known = summary({
      noteId: '11111111-1111-4111-8111-111111111111',
      createdAt: '2026-09-01T00:00:00Z',
      lastModifiedAt: '2026-09-18T02:00:00Z',
    })
    const unknown = summary({
      noteId: '22222222-2222-4222-8222-222222222222',
      createdAt: '2026-09-14T00:00:00Z',
      lastModifiedAt: null,
    })
    const older = summary({
      noteId: '33333333-3333-4333-8333-333333333333',
      createdAt: '2026-09-05T00:00:00Z',
      lastModifiedAt: '2026-09-12T00:00:00Z',
    })
    const entries = groupNoteLibrary([older, unknown, known])

    // 最近编辑：甲一(9-18)、甲二(创建 9-14 参与比较)、甲三(9-12)。
    expect(sortNoteLibrary(entries, 'modified').map((item) => item.noteId))
      .toEqual([known.noteId, unknown.noteId, older.noteId])
    // 最近创建：甲二(9-14)、甲三(9-5)、甲一(9-1)。
    expect(sortNoteLibrary(entries, 'created').map((item) => item.noteId))
      .toEqual([unknown.noteId, older.noteId, known.noteId])
    // 未知只用于比较，读回值保持为空。
    expect(sortNoteLibrary(entries)[1]?.lastModifiedAt).toBeNull()
  })

  it('keeps old-server rows deterministic when timestamps are absent', () => {
    const firstLegacy = {
      noteId: '11111111-1111-4111-8111-111111111111',
      title: '旧服务甲',
      currentVersionId: versionId,
      hasConflict: false,
    } as unknown as NoteLibrarySource
    const secondLegacy = {
      ...firstLegacy,
      noteId: '22222222-2222-4222-8222-222222222222',
      title: '旧服务乙',
    }
    const entries = groupNoteLibrary([secondLegacy, firstLegacy])

    expect(sortNoteLibrary(entries).map((item) => item.noteId))
      .toEqual([firstLegacy.noteId, secondLegacy.noteId])
  })

  it('orders by creation time when the recent-created order is requested', () => {
    const createdFirst = summary({
      noteId: '11111111-1111-4111-8111-111111111111',
      createdAt: '2026-10-01T00:00:00Z',
      lastModifiedAt: '2026-11-05T00:00:00Z',
    })
    const createdLast = summary({
      noteId: '22222222-2222-4222-8222-222222222222',
      createdAt: '2026-10-30T00:00:00Z',
      lastModifiedAt: '2026-10-30T00:00:00Z',
    })
    const entries = groupNoteLibrary([createdFirst, createdLast])

    expect(sortNoteLibrary(entries, 'modified').map((item) => item.noteId))
      .toEqual([createdFirst.noteId, createdLast.noteId])
    expect(sortNoteLibrary(entries, 'created').map((item) => item.noteId))
      .toEqual([createdLast.noteId, createdFirst.noteId])
  })
})
