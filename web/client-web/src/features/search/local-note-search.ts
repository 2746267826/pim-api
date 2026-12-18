import { STORAGE_KEYS, getString, setString } from '@/lib/storage'
import {
  listNoteDrafts,
  type StoredNoteDraft,
} from '@/features/native-notes/note-draft-storage'
import {
  noteSearchExcerpt,
  noteSearchFieldLabel,
  noteSearchTerms,
} from './note-result-target'
import type {
  GlobalSearchParams,
  GlobalSearchResult,
  SearchFieldLocation,
  SearchGroup,
  SearchResult,
} from './types'

export interface LocalNoteSearchScope {
  ownerId: string
  serverBinding: string
}

export interface CachedNoteBodyBlock {
  /** One-based position in the full material block list, matching the reader target index. */
  index: number
  text: string
}

export interface CachedNoteContent {
  noteId: string
  versionId: string
  title: string
  createdAt: string | null
  /** Trusted note-content edit time. Never substitute the upload timestamp here. */
  updatedAt: string | null
  /** Server material-version creation time; kept separately for diagnostics and display. */
  uploadedAt: string | null
  bodyBlocks: CachedNoteBodyBlock[]
  summary: string
  overview: string
  tags: string[]
  transcript?: string | null
  cachedAt: string
}

export interface CacheNoteContentInput {
  noteId: string
  versionId: string
  title: string
  createdAt?: string | null
  updatedAt?: string | null
  uploadedAt?: string | null
  blocks: readonly { kind: string; text?: string }[]
  summary?: string
  overview?: string
  tags?: readonly string[]
}

interface StoredLocalNoteSearchCache {
  schemaVersion: 2
  ownerId: string
  serverBinding: string
  notes: CachedNoteContent[]
}

const MAX_CACHED_NOTES = 200
const MAX_FIELD_CHARACTERS = 1_000_000
const EMPTY_TAGS: string[] = []
const LOCAL_NOTE_FIELDS = ['title', 'body', 'summary', 'overview', 'tags', 'transcript'] as const

function nonEmpty(value: string): boolean {
  return value.trim().length > 0
}

function cacheStorageKey(scope: LocalNoteSearchScope): string | null {
  if (!nonEmpty(scope.ownerId) || !nonEmpty(scope.serverBinding)) return null
  return [
    STORAGE_KEYS.nativeNoteSearchCachePrefix,
    encodeURIComponent(scope.ownerId),
    encodeURIComponent(scope.serverBinding),
  ].join('/')
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return Boolean(value) && typeof value === 'object' && !Array.isArray(value)
}

function boundedText(value: unknown): string {
  return typeof value === 'string' ? value.slice(0, MAX_FIELD_CHARACTERS) : ''
}

function normalizeBodyBlocks(value: unknown): CachedNoteBodyBlock[] {
  if (!Array.isArray(value)) return []
  const blocks: CachedNoteBodyBlock[] = []
  for (const raw of value) {
    if (!isRecord(raw) || !Number.isSafeInteger(raw.index) || Number(raw.index) < 1) continue
    const text = boundedText(raw.text)
    if (!text.trim()) continue
    blocks.push({ index: Number(raw.index), text })
  }
  return blocks.sort((left, right) => left.index - right.index)
}

function normalizeNote(value: unknown, trustedClocks: boolean): CachedNoteContent | null {
  if (!isRecord(value) ||
      typeof value.noteId !== 'string' || !value.noteId ||
      typeof value.versionId !== 'string' || !value.versionId ||
      typeof value.title !== 'string') {
    return null
  }
  return {
    noteId: value.noteId,
    versionId: value.versionId,
    title: value.title.slice(0, 500),
    createdAt: typeof value.createdAt === 'string' ? value.createdAt : null,
    // Schema 1 stored the upload time in updatedAt, so its edit clock cannot be
    // trusted. Keep the cached content, but downgrade the unknown clock instead
    // of carrying the old fabricated value forward.
    updatedAt: trustedClocks && typeof value.updatedAt === 'string' ? value.updatedAt : null,
    bodyBlocks: normalizeBodyBlocks(value.bodyBlocks),
    summary: boundedText(value.summary),
    overview: boundedText(value.overview),
    tags: Array.isArray(value.tags)
      ? value.tags.filter((tag): tag is string => typeof tag === 'string').slice(0, 200)
      : [],
    transcript: typeof value.transcript === 'string'
      ? value.transcript.slice(0, MAX_FIELD_CHARACTERS)
      : null,
    uploadedAt: trustedClocks && typeof value.uploadedAt === 'string' ? value.uploadedAt : null,
    cachedAt: typeof value.cachedAt === 'string' ? value.cachedAt : new Date(0).toISOString(),
  }
}

function readCache(scope: LocalNoteSearchScope): CachedNoteContent[] {
  const key = cacheStorageKey(scope)
  if (!key) return []
  let raw: string | null
  try {
    raw = getString(key)
  } catch {
    return []
  }
  if (raw == null) return []
  let parsed: unknown
  try {
    parsed = JSON.parse(raw)
  } catch {
    return []
  }
  if (!isRecord(parsed) ||
      (parsed.schemaVersion !== 1 && parsed.schemaVersion !== 2) ||
      parsed.ownerId !== scope.ownerId ||
      parsed.serverBinding !== scope.serverBinding ||
      !Array.isArray(parsed.notes)) {
    return []
  }
  const trustedClocks = parsed.schemaVersion === 2
  return parsed.notes
    .map((note) => normalizeNote(note, trustedClocks))
    .filter((note): note is CachedNoteContent => note !== null)
}

function writeCache(scope: LocalNoteSearchScope, notes: readonly CachedNoteContent[]): boolean {
  const key = cacheStorageKey(scope)
  if (!key) return false
  const next: StoredLocalNoteSearchCache = {
    schemaVersion: 2,
    ownerId: scope.ownerId,
    serverBinding: scope.serverBinding,
    notes: [...notes]
      .sort((left, right) => Date.parse(right.cachedAt) - Date.parse(left.cachedAt))
      .slice(0, MAX_CACHED_NOTES),
  }
  try {
    setString(key, JSON.stringify(next))
    return true
  } catch {
    return false
  }
}

function bodyBlocksFromBlocks(blocks: readonly { kind: string; text?: string }[]): CachedNoteBodyBlock[] {
  return blocks.flatMap((block, index) => block.kind === 'markdown'
    ? [{ index: index + 1, text: (block.text ?? '').slice(0, MAX_FIELD_CHARACTERS) }]
    : [])
}

function bodyBlocksFromDraft(draft: StoredNoteDraft): CachedNoteBodyBlock[] {
  return draft.blocks.flatMap((block, index) => block.kind === 'markdown'
    ? [{ index: index + 1, text: block.text.slice(0, MAX_FIELD_CHARACTERS) }]
    : [])
}

/**
 * Persist only content the current browser actually rendered for this account and
 * server. Offline search must never imply that an unread transcript/image exists.
 */
export function cacheNoteContent(
  scope: LocalNoteSearchScope,
  input: CacheNoteContentInput,
): boolean {
  if (!nonEmpty(input.noteId) || !nonEmpty(input.versionId) || !nonEmpty(input.title)) return false
  const notes = readCache(scope)
  const previous = notes.find((note) => note.noteId === input.noteId)
  // An explicit null means the server has no trusted edit clock for this
  // version. Only an omitted field may inherit the previous cached value.
  const hasField = (field: keyof CacheNoteContentInput) =>
    Object.prototype.hasOwnProperty.call(input, field)
  const next: CachedNoteContent = {
    noteId: input.noteId,
    versionId: input.versionId,
    title: input.title.slice(0, 500),
    createdAt: hasField('createdAt')
      ? input.createdAt ?? null
      : previous?.createdAt ?? null,
    updatedAt: hasField('updatedAt')
      ? input.updatedAt ?? null
      : previous?.updatedAt ?? null,
    uploadedAt: hasField('uploadedAt')
      ? input.uploadedAt ?? null
      : previous?.uploadedAt ?? null,
    bodyBlocks: bodyBlocksFromBlocks(input.blocks),
    summary: (input.summary ?? previous?.summary ?? '').slice(0, MAX_FIELD_CHARACTERS),
    overview: (input.overview ?? previous?.overview ?? '').slice(0, MAX_FIELD_CHARACTERS),
    tags: (input.tags ?? previous?.tags ?? EMPTY_TAGS).slice(0, 200),
    transcript: previous?.versionId === input.versionId ? previous.transcript ?? null : null,
    cachedAt: new Date().toISOString(),
  }
  const without = notes.filter((note) => note.noteId !== input.noteId)
  return writeCache(scope, [next, ...without])
}

/** Cache transcript text only after the reader really fetched it for this version. */
export function cacheNoteTranscript(
  scope: LocalNoteSearchScope,
  input: { noteId: string; versionId: string; text: string },
): boolean {
  const notes = readCache(scope)
  const index = notes.findIndex((note) => note.noteId === input.noteId)
  if (index < 0) return false
  const existing = notes[index]!
  // A different version must not inherit an older transcript.
  if (existing.versionId !== input.versionId) return false
  const next = [...notes]
  next[index] = {
    ...existing,
    transcript: input.text.slice(0, MAX_FIELD_CHARACTERS),
    cachedAt: new Date().toISOString(),
  }
  return writeCache(scope, next)
}

export function readLocalNoteCache(scope: LocalNoteSearchScope): CachedNoteContent[] {
  return readCache(scope)
}

function textContainsAnyTerm(text: string, terms: readonly string[]): boolean {
  if (!text || !terms.length) return false
  const haystack = text.toLocaleLowerCase()
  return terms.some((term) => haystack.includes(term))
}

function noteMatches(
  texts: readonly { text: string }[],
  terms: readonly string[],
  match: GlobalSearchParams['match'],
): boolean {
  if (!texts.length || !terms.length) return false
  if (match === 'any') return texts.some((field) => textContainsAnyTerm(field.text, terms))
  // "all" is a whole-note rule: each term may live in a different selected field
  // of the same note. Requiring every term in one field would lose a title + body hit.
  return terms.every((term) => texts.some((field) =>
    field.text.toLocaleLowerCase().includes(term)))
}

function matchingBlocks(
  blocks: readonly CachedNoteBodyBlock[],
  terms: readonly string[],
): CachedNoteBodyBlock[] {
  return blocks.filter((block) => textContainsAnyTerm(block.text, terms))
}

interface CandidateNote {
  note: CachedNoteContent
  title: string
  bodyBlocks: CachedNoteBodyBlock[]
  pending: boolean
  updatedAt: string | null
  createdAt: string | null
}

function draftOverlay(
  cached: readonly CachedNoteContent[],
  drafts: readonly StoredNoteDraft[],
): CandidateNote[] {
  const byId = new Map(cached.map((note) => [note.noteId, note]))
  const candidates: CandidateNote[] = []
  const pendingIds = new Set<string>()
  for (const draft of drafts) {
    const base = byId.get(draft.binding.noteId)
    pendingIds.add(draft.binding.noteId)
    candidates.push({
      note: base ?? {
        noteId: draft.binding.noteId,
        versionId: draft.baseVersionId ?? '',
        title: draft.title,
        createdAt: draft.updatedAt,
        updatedAt: draft.updatedAt,
        uploadedAt: null,
        bodyBlocks: [],
        summary: '',
        overview: '',
        tags: [],
        transcript: null,
        cachedAt: draft.updatedAt,
      },
      title: draft.title,
      bodyBlocks: bodyBlocksFromDraft(draft),
      pending: true,
      updatedAt: draft.updatedAt,
      createdAt: base?.createdAt ?? draft.updatedAt,
    })
  }
  for (const note of cached) {
    if (pendingIds.has(note.noteId)) continue
    candidates.push({
      note,
      title: note.title,
      bodyBlocks: note.bodyBlocks,
      pending: false,
      updatedAt: note.updatedAt,
      createdAt: note.createdAt,
    })
  }
  return candidates
}

function fieldTexts(
  candidate: CandidateNote,
  selected: readonly string[] | undefined,
): Array<{ field: string; text: string; index: number | null }> {
  const allowed = selected === undefined ? null : new Set(selected)
  return ([
    { field: 'title', text: candidate.title, index: null },
    { field: 'body', text: candidate.bodyBlocks.map((block) => block.text).join('\n'), index: null },
    { field: 'summary', text: candidate.note.summary, index: null },
    { field: 'overview', text: candidate.note.overview, index: null },
    { field: 'tags', text: candidate.note.tags.join('、'), index: null },
    { field: 'transcript', text: candidate.note.transcript ?? '', index: 0 },
  ] satisfies Array<{ field: (typeof LOCAL_NOTE_FIELDS)[number]; text: string; index: number | null }>)
    .filter((field) => allowed === null || allowed.has(field.field))
}

function scoreForMatchedFields(fields: readonly string[]): number {
  return fields.reduce((score, field) => score + (
    field === 'title' ? 100
      : field === 'body' ? 20
        : 10
  ), 0)
}

function toSearchResult(candidate: CandidateNote, params: GlobalSearchParams): SearchResult | null {
  const terms = noteSearchTerms(params.q).map((term) => term.toLocaleLowerCase())
  if (!terms.length) return null
  const texts = fieldTexts(candidate, params.noteFields)
  if (!noteMatches(texts, terms, params.match)) return null
  const matched = texts.filter((field) => textContainsAnyTerm(field.text, terms))
  if (!matched.length) return null
  const matchedFields = matched.map((field) => noteSearchFieldLabel(field.field))
  const locations: SearchFieldLocation[] = matched.flatMap((field) => {
    if (field.field === 'body') {
      const blocks = matchingBlocks(candidate.bodyBlocks, terms)
      return blocks.length > 0
        ? blocks.map((block) => ({ field: 'body', label: '正文', index: block.index }))
        : [{ field: 'body', label: '正文', index: null }]
    }
    return [{ field: field.field, label: noteSearchFieldLabel(field.field), index: field.index }]
  })
  const excerptSource = matched[0]!
  const block = excerptSource.field === 'body'
    ? matchingBlocks(candidate.bodyBlocks, terms)[0] ?? null
    : null
  const excerpt = noteSearchExcerpt(block?.text ?? excerptSource.text, params.q)
  const snippet = excerpt?.map((segment) => segment.text).join('') ?? ''
  return {
    moduleName: 'notes',
    type: 'note',
    id: candidate.note.noteId,
    title: candidate.title || '未命名笔记',
    snippet,
    url: `/native-notes?note=${encodeURIComponent(candidate.note.noteId)}`,
    domain: 'note',
    score: scoreForMatchedFields(matched.map((field) => field.field)),
    matchedFields,
    fieldLocations: locations,
    sourceState: candidate.pending ? 'pending' : 'cache',
    updatedAt: candidate.updatedAt,
    createdAt: candidate.createdAt,
    sortKey: `note|${candidate.note.noteId}`,
  }
}

function compareResults(params: GlobalSearchParams, left: SearchResult, right: SearchResult): number {
  if (params.sort === 'recent_edited' || params.sort === 'recent_created') {
    const leftValue = params.sort === 'recent_created'
      ? left.createdAt
      : left.updatedAt ?? left.createdAt
    const rightValue = params.sort === 'recent_created'
      ? right.createdAt
      : right.updatedAt ?? right.createdAt
    return (Date.parse(rightValue ?? '') || 0) - (Date.parse(leftValue ?? '') || 0)
  }
  return (right.score ?? 0) - (left.score ?? 0)
    || (Date.parse(right.updatedAt ?? right.createdAt ?? '') || 0)
      - (Date.parse(left.updatedAt ?? left.createdAt ?? '') || 0)
}

/**
 * Build a page from content cached for exactly this account and server. Pending
 * local drafts replace the server body/title, so replaced words exit the result
 * without creating a second accepted-note truth.
 */
export function buildLocalNoteSearch(
  scope: LocalNoteSearchScope,
  params: GlobalSearchParams,
): GlobalSearchResult {
  const cached = readCache(scope)
  const drafts = listNoteDrafts(scope.ownerId, scope.serverBinding)
    .map((summary) => summary.draft)
  const candidates = draftOverlay(cached, drafts)
  const results = params.scope === 'task' || params.scope === 'event'
    ? []
    : candidates
      .map((candidate) => toSearchResult(candidate, params))
      .filter((result): result is SearchResult => result !== null)
      .sort((left, right) => compareResults(params, left, right))
  const pageSize = params.pageSize ?? 20
  const totalCount = results.length
  const totalPages = totalCount === 0 ? 0 : Math.ceil(totalCount / pageSize)
  const page = Math.max(1, Math.min(params.page, Math.max(1, totalPages)))
  const start = (page - 1) * pageSize
  const items = results.slice(start, start + pageSize)
  const groups: SearchGroup[] = params.scope === 'task' || params.scope === 'event'
    ? []
    : [{ domain: 'note', label: '笔记', totalCount, items }]
  return {
    items,
    page,
    pageSize,
    totalCount,
    totalPages,
    query: params.q,
    scope: params.scope,
    match: params.match,
    sort: params.sort,
    groups,
    generatedAt: new Date().toISOString(),
    localCache: {
      mode: 'offline',
      cachedNotes: cached.length,
      pendingNotes: candidates.filter((candidate) => candidate.pending).length,
      fields: ['title', 'body', 'summary', 'overview', 'tags', 'transcript'],
    },
  }
}

/**
 * Online search stays server-backed for every other note, but a pending draft
 * on this device is the current text for its own note. Replace that note's
 * server row (and add the note when the server cannot see the draft yet) so an
 * old word cannot survive only because it is still in the accepted version.
 */
export function mergePendingDraftsIntoServerResult(
  scope: LocalNoteSearchScope,
  params: GlobalSearchParams,
  serverResult: GlobalSearchResult,
): GlobalSearchResult {
  if (params.scope === 'task' || params.scope === 'event') return serverResult
  const drafts = listNoteDrafts(scope.ownerId, scope.serverBinding)
    .map((summary) => summary.draft)
  if (!drafts.length) return serverResult
  const candidates = draftOverlay(readCache(scope), drafts)
    .filter((candidate) => candidate.pending)
  if (!candidates.length) return serverResult
  const pendingIds = new Set(candidates.map((candidate) => candidate.note.noteId))
  const pendingResults = candidates
    .map((candidate) => toSearchResult(candidate, params))
    .filter((result): result is SearchResult => result !== null)
    .sort((left, right) => compareResults(params, left, right))
  const pageSize = params.pageSize ?? 20
  let sawNoteGroup = false
  const groups: SearchGroup[] = serverResult.groups.map((group) => {
    if (group.domain !== 'note') return group
    sawNoteGroup = true
    const items = group.items.filter((item) => !pendingIds.has(item.id))
    const removed = group.items.length - items.length
    if (serverResult.page === 1) items.push(...pendingResults)
    items.sort((left, right) => compareResults(params, left, right))
    return {
      ...group,
      items: items.slice(0, pageSize),
      totalCount: Math.max(0, group.totalCount - removed
        + (serverResult.page === 1 ? pendingResults.length : 0)),
    }
  })
  if (!sawNoteGroup && serverResult.page === 1 && pendingResults.length > 0) {
    groups.push({
      domain: 'note',
      label: '笔记',
      totalCount: pendingResults.length,
      items: pendingResults.slice(0, pageSize),
    })
  }
  const totalCount = groups.reduce((sum, group) => sum + group.totalCount, 0)
  return {
    ...serverResult,
    groups,
    items: groups.flatMap((group) => group.items),
    totalCount,
    totalPages: totalCount === 0 ? 0 : Math.ceil(totalCount / pageSize),
  }
}
