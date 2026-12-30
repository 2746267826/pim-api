// @vitest-environment jsdom
import { beforeEach, describe, expect, it } from 'vitest'
import {
  buildLocalNoteSearch,
  cacheNoteContent,
  cacheNoteTranscript,
  mergePendingDraftsIntoServerPages,
  mergePendingDraftsIntoServerResult,
  removeCachedNoteContent,
  readLocalNoteCache,
} from './local-note-search'
import { clearNoteDraft, saveNoteDraft } from '@/features/native-notes/note-draft-storage'
import type { GlobalSearchParams, GlobalSearchResult } from './types'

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
  createdAt?: string
  updatedAt?: string | null
  uploadedAt?: string
  summary?: string
}) {
  const hasUpdatedAt = Boolean(extra && Object.prototype.hasOwnProperty.call(extra, 'updatedAt'))
  return cacheNoteContent(SCOPE, {
    noteId,
    versionId: 'version-1',
    title: extra?.title ?? '研究笔记',
    createdAt: extra?.createdAt ?? '2026-11-20T00:00:00Z',
    updatedAt: hasUpdatedAt ? extra!.updatedAt ?? null : '2026-11-25T00:00:00Z',
    uploadedAt: extra?.uploadedAt ?? '2026-11-26T00:00:00Z',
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
  it('keeps upload time separate from the trusted edit clock', () => {
    cacheNote('note-1', '甲', {
      createdAt: '2026-11-14T00:00:00Z',
      updatedAt: null,
      uploadedAt: '2026-11-20T00:00:00Z',
    })
    expect(readLocalNoteCache(SCOPE)[0]).toMatchObject({
      createdAt: '2026-11-14T00:00:00Z',
      updatedAt: null,
      uploadedAt: '2026-11-20T00:00:00Z',
    })
  })

  it('removes recycled note content from this server and account cache', () => {
    cacheNote('note-1', '回收后不应命中')
    cacheNote('note-2', '仍保留的笔记')
    removeCachedNoteContent(SCOPE, ['note-1'])

    expect(readLocalNoteCache(SCOPE).map((note) => note.noteId)).toEqual(['note-2'])
    expect(readLocalNoteCache(OTHER_SCOPE).map((note) => note.noteId)).toEqual([])
  })

  it('does not inherit an old edit clock when the current version reports unknown', () => {
    cacheNote('note-1', '甲', { updatedAt: '2026-11-25T00:00:00Z' })
    cacheNote('note-1', '乙', { updatedAt: null })
    expect(readLocalNoteCache(SCOPE)[0]).toMatchObject({
      updatedAt: null,
      createdAt: '2026-11-20T00:00:00Z',
    })
  })

  it('keeps schema-1 content but drops its fabricated edit and upload clocks', () => {
    cacheNote('note-1', '旧缓存', {
      createdAt: '2026-11-14T00:00:00Z',
      updatedAt: '2026-11-25T00:00:00Z',
      uploadedAt: '2026-11-25T00:00:00Z',
    })
    const key = Object.keys(localStorage)
      .find((candidate) => candidate.startsWith('pim.nativeNoteSearchCache.v1'))
    expect(key).toBeTruthy()
    const legacy = JSON.parse(localStorage.getItem(key!) ?? '{}') as {
      schemaVersion: number
      notes: Array<{ updatedAt: string | null; uploadedAt?: string | null }>
    }
    legacy.schemaVersion = 1
    legacy.notes[0]!.updatedAt = '2026-11-25T00:00:00Z'
    delete legacy.notes[0]!.uploadedAt
    localStorage.setItem(key!, JSON.stringify(legacy))

    const migrated = readLocalNoteCache(SCOPE)[0]
    expect(migrated).toMatchObject({
      createdAt: '2026-11-14T00:00:00Z',
      updatedAt: null,
      uploadedAt: null,
    })
    expect(migrated?.bodyBlocks).toContainEqual({ index: 2, text: '旧缓存' })
  })

  it('sorts unknown edit time after known edits and never by creation or upload time', () => {
    cacheNote('unknown-edit', '甲 共同', {
      title: '十一月十四创建',
      createdAt: '2026-11-14T00:00:00Z',
      updatedAt: null,
      uploadedAt: '2026-11-30T00:00:00Z',
    })
    cacheNote('edited-ten', '乙 共同', {
      title: '十一月十编辑',
      createdAt: '2026-11-01T00:00:00Z',
      updatedAt: '2026-11-10T00:00:00Z',
      uploadedAt: '2026-11-11T00:00:00Z',
    })
    cacheNote('edited-three', '丙 共同', {
      title: '十一月三编辑',
      createdAt: '2026-10-01T00:00:00Z',
      updatedAt: '2026-11-03T00:00:00Z',
      uploadedAt: '2026-11-20T00:00:00Z',
    })
    const ordered = buildLocalNoteSearch(SCOPE, params('共同', { sort: 'recent_edited' }))
    expect(ordered.groups[0]?.items.map((item) => item.id)).toEqual([
      'edited-ten',
      'edited-three',
      'unknown-edit',
    ])
  })

  it('searches only content actually cached for the same owner and server', () => {
    expect(cacheNote()).toBe(true)
    expect(readLocalNoteCache(SCOPE)).toHaveLength(1)

    const hit = buildLocalNoteSearch(SCOPE, params('方法'))
    expect(hit.totalCount).toBe(1)
    expect(hit.localCache).toMatchObject({ mode: 'offline', cachedNotes: 1, pendingNotes: 0 })
    expect(hit.groups[0]?.items[0]).toMatchObject({
      id: 'note-1',
      title: '研究笔记',
      sourceState: 'device_cache',
    })
    expect(hit.groups[0]?.items[0]?.fieldLocations).toEqual(expect.arrayContaining([
      expect.objectContaining({ field: 'body', index: 3 }),
    ]))

    expect(buildLocalNoteSearch(OTHER_SCOPE, params('方法')).totalCount).toBe(0)
  })

  it('honours the selected note fields and treats an explicit empty scope as empty', () => {
    cacheNote()

    expect(buildLocalNoteSearch(SCOPE, params('方法', { noteFields: ['title'] })).totalCount).toBe(0)
    expect(buildLocalNoteSearch(SCOPE, params('研究', { noteFields: ['title'] })).totalCount).toBe(1)
    expect(buildLocalNoteSearch(SCOPE, params('研究', { noteFields: [] })).totalCount).toBe(0)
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

  it('matches all terms across selected fields of one note without using an excluded field', () => {
    cacheNote('note-1', '正文含学习率', { title: '梯度标题' })

    const both = buildLocalNoteSearch(SCOPE, params('梯度 学习率', {
      noteFields: ['title', 'body'],
    }))
    expect(both.totalCount).toBe(1)
    expect(both.groups[0]?.items[0]?.fieldLocations).toEqual(expect.arrayContaining([
      expect.objectContaining({ field: 'title' }),
      expect.objectContaining({ field: 'body', index: 2 }),
    ]))

    expect(buildLocalNoteSearch(SCOPE, params('梯度 学习率', {
      noteFields: ['body'],
    })).totalCount).toBe(0)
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
      sourceState: 'pending_sync',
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
      .toBe('pending_sync')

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
      sourceState: 'device_cache',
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

  it('replaces an online server row with the current pending draft text', () => {
    cacheNote('note-1', '旧的云端词语')
    saveNoteDraft(DRAFT_SCOPE, {
      title: '待同步标题',
      blocks: [{ kind: 'markdown', id: 'block-1', text: '新的本机词语' }],
      baseVersionId: 'version-1',
    })
    const serverRow = {
      moduleName: 'notes',
      type: 'note',
      id: 'note-1',
      title: '研究笔记',
      snippet: '旧的云端词语',
      url: '/native-notes?note=note-1',
      domain: 'note' as const,
      sourceState: 'server',
      matchedFields: ['正文'],
      fieldLocations: [{ field: 'body', label: '正文', index: 1 }],
    }
    const serverResult = {
      items: [serverRow],
      page: 1,
      pageSize: 20,
      totalCount: 1,
      totalPages: 1,
      query: '旧的云端词语',
      scope: 'note' as const,
      match: 'all' as const,
      sort: 'relevance' as const,
      groups: [{ domain: 'note' as const, label: '笔记', totalCount: 1, items: [serverRow] }],
      generatedAt: new Date().toISOString(),
    }

    const oldWord = mergePendingDraftsIntoServerResult(
      SCOPE,
      params('旧的云端词语'),
      serverResult,
    )
    expect(oldWord.totalCount).toBe(0)
    expect(oldWord.items).toHaveLength(0)

    const newWord = mergePendingDraftsIntoServerResult(
      SCOPE,
      params('新的本机词语'),
      { ...serverResult, items: [], totalCount: 0, totalPages: 0, groups: [
        { domain: 'note', label: '笔记', totalCount: 0, items: [] },
      ] },
    )
    expect(newWord.items).toHaveLength(1)
    expect(newWord.items[0]).toMatchObject({ id: 'note-1', sourceState: 'pending_sync', title: '待同步标题' })
  })

  it('keeps an online hit and switches it from pending back to the server after confirmation', () => {
    cacheNote('note-1', '旧的云端词语')
    saveNoteDraft(DRAFT_SCOPE, {
      title: '待同步标题',
      blocks: [{ kind: 'markdown', id: 'block-1', text: '确认后的新原文' }],
      baseVersionId: 'version-1',
    })
    const serverRow = {
      moduleName: 'notes',
      type: 'note',
      id: 'note-1',
      title: '已确认标题',
      snippet: '确认后的新原文',
      url: '/native-notes?note=note-1',
      domain: 'note' as const,
      sourceState: 'server',
      matchedFields: ['正文'],
      fieldLocations: [{ field: 'body', label: '正文', index: 1 }],
    }
    const serverResult = {
      items: [serverRow],
      page: 1,
      pageSize: 20,
      totalCount: 1,
      totalPages: 1,
      query: '确认后的新原文',
      scope: 'note' as const,
      match: 'all' as const,
      sort: 'relevance' as const,
      groups: [{ domain: 'note' as const, label: '笔记', totalCount: 1, items: [serverRow] }],
      generatedAt: new Date().toISOString(),
    }

    const before = mergePendingDraftsIntoServerResult(SCOPE, params('确认后的新原文'), serverResult)
    expect(before.items[0]).toMatchObject({ sourceState: 'pending_sync', title: '待同步标题' })

    clearNoteDraft(DRAFT_SCOPE)
    const after = mergePendingDraftsIntoServerResult(SCOPE, params('确认后的新原文'), serverResult)
    expect(after.items).toHaveLength(1)
    expect(after.items[0]).toMatchObject({ sourceState: 'server', title: '已确认标题' })
  })

  it('merges pending notes across a complete server window before pagination', () => {
    saveNoteDraft(DRAFT_SCOPE, {
      title: '笔记一待同步',
      blocks: [{ kind: 'markdown', id: 'block-1', text: '新的搜索词' }],
      baseVersionId: 'version-1',
    })
    saveNoteDraft({ ...DRAFT_SCOPE, noteId: 'note-2' }, {
      title: '笔记二待同步',
      blocks: [{ kind: 'markdown', id: 'block-2', text: '新的搜索词' }],
      baseVersionId: 'version-2',
    })
    const serverItem = (domain: 'note' | 'task' | 'event', id: string) => ({
      moduleName: domain === 'note' ? 'notes' : 'calendar',
      type: domain,
      id,
      title: id,
      snippet: 'server result',
      url: `/${domain}?id=${id}`,
      domain,
      sourceState: 'server',
      score: 1,
      matchedFields: ['正文'],
      fieldLocations: [{ field: 'body', label: '正文', index: 1 }],
      updatedAt: '2026-11-20T00:00:00Z',
      createdAt: '2026-11-01T00:00:00Z',
    })
    const makePage = (page: number, item: ReturnType<typeof serverItem>): GlobalSearchResult => ({
      items: [item],
      page,
      pageSize: 1,
      totalCount: 3,
      totalPages: 3,
      query: '新的搜索词',
      scope: 'all',
      match: 'all',
      sort: 'relevance',
      groups: [
        { domain: 'note', label: '笔记', totalCount: 1, items: item.domain === 'note' ? [item] : [] },
        { domain: 'task', label: '任务', totalCount: 1, items: item.domain === 'task' ? [item] : [] },
        { domain: 'event', label: '日程', totalCount: 1, items: item.domain === 'event' ? [item] : [] },
      ],
      generatedAt: '2026-11-27T00:00:00Z',
      resultSetRevision: 'a'.repeat(64),
    })
    const merged = mergePendingDraftsIntoServerPages(
      SCOPE,
      params('新的搜索词', { scope: 'all', pageSize: 1 }),
      [
        makePage(1, serverItem('event', 'event-1')),
        makePage(2, serverItem('note', 'note-1')),
        makePage(3, serverItem('task', 'task-1')),
      ],
    )

    expect(merged.totalCount).toBe(4)
    expect(merged.groups.find((group) => group.domain === 'note')?.totalCount).toBe(2)
    expect(merged.items).toHaveLength(4)
    expect(merged.items.filter((item) => item.id === 'note-1')).toHaveLength(1)
    expect(merged.items.filter((item) => item.domain === 'note').map((item) => item.sourceState))
      .toEqual(['pending_sync', 'pending_sync'])
    expect(merged.items.map((item) => item.id)).toContain('note-2')
  })
})
