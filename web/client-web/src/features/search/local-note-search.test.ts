// @vitest-environment jsdom
import { beforeEach, describe, expect, it } from 'vitest'
import {
  buildLocalNoteSearch,
  cacheNoteContent,
  cacheNoteTranscript,
  readLocalNoteCache,
} from './local-note-search'
import { clearNoteDraft, saveNoteDraft } from '@/features/native-notes/note-draft-storage'
import type { GlobalSearchParams } from './types'

const SCOPE = { ownerId: 'owner-a', serverBinding: 'https://pim-a.example' }
const OTHER_SCOPE = { ownerId: 'owner-a', serverBinding: 'https://pim-b.example' }
const DRAFT_SCOPE = { ...SCOPE, noteId: 'note-1' }

function params(query: string, patch: Partial<GlobalSearchParams> = {}): GlobalSearchParams {
  return {
    q: query,
    scope: 'note',
    match: 'all',
    sort: 'relevance',
    page: 1,
    pageSize: 20,
    ...patch,
  }
}

function cacheNote(noteId = 'note-1', body = '第一段 云端内容', extra?: {
  title?: string
  updatedAt?: string
  summary?: string
}) {
  return cacheNoteContent(SCOPE, {
    noteId,
    versionId: 'version-1',
    title: extra?.title ?? '研究笔记',
    createdAt: '2026-11-20T00:00:00Z',
    updatedAt: extra?.updatedAt ?? '2026-11-25T00:00:00Z',
    blocks: [
      { kind: 'photo' },
      { kind: 'markdown', text: body },
      { kind: 'markdown', text: '第二段 方法' },
    ],
    summary: extra?.summary ?? '总结含方法',
    overview: '概览内容',
    tags: ['标签甲'],
  })
}

beforeEach(() => {
  localStorage.clear()
})

describe('local note search cache', () => {
  it('searches only content actually cached for the same owner and server', () => {
    expect(cacheNote()).toBe(true)
    expect(readLocalNoteCache(SCOPE)).toHaveLength(1)

    const hit = buildLocalNoteSearch(SCOPE, params('方法'))
    expect(hit.totalCount).toBe(1)
    expect(hit.localCache).toMatchObject({ mode: 'offline', cachedNotes: 1, pendingNotes: 0 })
    expect(hit.groups[0]?.items[0]).toMatchObject({
      id: 'note-1',
      title: '研究笔记',
      sourceState: 'cache',
    })
    expect(hit.groups[0]?.items[0]?.fieldLocations).toEqual(expect.arrayContaining([
      expect.objectContaining({ field: 'body', index: 3 }),
    ]))

    expect(buildLocalNoteSearch(OTHER_SCOPE, params('方法')).totalCount).toBe(0)
  })

  it('allows all terms to match across blocks of the same note only', () => {
    cacheNote('note-1', 'alpha 只在第一段', { title: '甲' })
    cacheNoteContent(SCOPE, {
      noteId: 'note-2',
      versionId: 'version-2',
      title: '乙',
      blocks: [{ kind: 'markdown', text: 'beta 只在另一篇' }],
    })

    expect(buildLocalNoteSearch(SCOPE, params('alpha beta')).totalCount).toBe(0)

    cacheNote('note-1', 'alpha 第一段', { title: '甲' })
    cacheNoteContent(SCOPE, {
      noteId: 'note-1',
      versionId: 'version-1',
      title: '甲',
      blocks: [
        { kind: 'markdown', text: 'alpha 第一段' },
        { kind: 'markdown', text: 'beta 第二段' },
      ],
    })
    const hit = buildLocalNoteSearch(SCOPE, params('alpha beta'))
    expect(hit.totalCount).toBe(1)
    expect(hit.groups[0]?.items[0]?.id).toBe('note-1')
  })

  it('replaces the cached body with the latest pending draft text', () => {
    cacheNote('note-1', '旧的云端词语')
    saveNoteDraft(DRAFT_SCOPE, {
      title: '研究笔记（待同步）',
      blocks: [{ kind: 'markdown', id: 'block-1', text: '新的本机词语' }],
      baseVersionId: 'version-1',
    })

    expect(buildLocalNoteSearch(SCOPE, params('旧的云端词语')).totalCount).toBe(0)
    const pending = buildLocalNoteSearch(SCOPE, params('新的本机词语'))
    expect(pending.totalCount).toBe(1)
    expect(pending.localCache).toMatchObject({ pendingNotes: 1 })
    expect(pending.groups[0]?.items[0]).toMatchObject({
      sourceState: 'pending',
      title: '研究笔记（待同步）',
      updatedAt: expect.any(String),
    })
  })

  it('keeps a hit and updates its state after the draft is confirmed to the server', () => {
    saveNoteDraft(DRAFT_SCOPE, {
      title: '待同步标题',
      blocks: [{ kind: 'markdown', id: 'block-1', text: '待同步的新原文' }],
      baseVersionId: 'version-1',
    })
    expect(buildLocalNoteSearch(SCOPE, params('新原文')).groups[0]?.items[0]?.sourceState)
      .toBe('pending')

    clearNoteDraft(DRAFT_SCOPE)
    cacheNoteContent(SCOPE, {
      noteId: 'note-1',
      versionId: 'version-2',
      title: '已确认标题',
      blocks: [{ kind: 'markdown', text: '待同步的新原文' }],
    })

    const confirmed = buildLocalNoteSearch(SCOPE, params('新原文'))
    expect(confirmed.totalCount).toBe(1)
    expect(confirmed.localCache).toMatchObject({ pendingNotes: 0 })
    expect(confirmed.groups[0]?.items[0]).toMatchObject({
      sourceState: 'cache',
      title: '已确认标题',
    })
  })

  it('includes transcript text only after that exact version transcript was read', () => {
    cacheNote()
    expect(cacheNoteTranscript(SCOPE, {
      noteId: 'note-1',
      versionId: 'version-1',
      text: '录音里提到的独有词',
    })).toBe(true)

    const hit = buildLocalNoteSearch(SCOPE, params('独有词'))
    expect(hit.totalCount).toBe(1)
    expect(hit.groups[0]?.items[0]?.fieldLocations).toEqual(expect.arrayContaining([
      expect.objectContaining({ field: 'transcript', index: 0 }),
    ]))

    expect(cacheNoteTranscript(SCOPE, {
      noteId: 'note-1',
      versionId: 'version-other',
      text: '不应继承',
    })).toBe(false)
  })
})
