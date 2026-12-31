import type { SearchFieldLocation, SearchResult } from './types'

export interface NoteSearchTarget {
  query: string
  field: string
  index: number | null
  /** Optional source identity added for transcript hits; older responses omit it. */
  sourceVersionId?: string | null
  sourceTaskId?: string | null
  sourceSegmentIndex?: number | null
  sourceEvidenceId?: string | null
  /** Exact material card identity: image:<blockId> or handwriting:<blockId>. */
  sourceMaterialId?: string | null
  /** Server-provided material text used for a visible, non-fabricated highlight. */
  sourceExcerpt?: string | null
  /** The selected location belongs to a pending/conflict version. */
  sourcePending?: boolean
  /** The note has a pending conflict version, even if this location is current. */
  sourceConflict?: boolean
}

export type NoteSearchTargetStatus = 'idle' | 'found' | 'missing' | 'elsewhere' | 'unavailable'

export interface NoteSearchContext {
  query: string
  scope: 'all' | 'note' | 'task' | 'event'
  match: 'all' | 'any'
  sort: 'relevance' | 'recent_edited' | 'recent_created'
  lastLoadedPage: number
  /** Raw noteFields value; undefined omits the parameter and '' is an explicit empty scope. */
  noteFields?: string
}

export interface SearchFieldTarget {
  field: string
  index: number | null
  sourceId?: string | null
}

export const NOTE_SEARCH_FIELD_LABELS: Record<string, string> = {
  title: '标题',
  body: '正文',
  summary: '总结',
  overview: '概览',
  tags: '标签',
  record: '完整记录',
  analysis: '独立分析',
  transcript: '转写',
  image: '图片文字',
  handwriting: '手写文字',
}

const DERIVED_FIELDS = ['record', 'summary', 'analysis', 'overview']
const PRIMARY_FIELDS = ['title', 'body']

export function noteSearchFieldLabel(field: string | null | undefined): string {
  if (!field) return '笔记'
  return NOTE_SEARCH_FIELD_LABELS[field] ?? field
}

export function noteSearchIndexLabel(field: string, index: number | null | undefined): string {
  if (index === null || index === undefined) return ''
  if (field === 'transcript') {
    return index === 0 ? '转写全文' : `第 ${index} 段`
  }
  return `第 ${index} 块`
}

export function preferredNoteLocation(
  locations: SearchFieldLocation[] | null | undefined,
): SearchFieldLocation | null {
  if (!locations?.length) return null
  // A pending location is the click identity the server reported. Prefer it over
  // a current title/body hit from the same note so the reader opens the exact
  // version that matched, not a same-titled current version.
  const withoutTags = locations.filter((item) => item.field !== 'tags')
  const pending = withoutTags.filter((item) => item.pending)
  const candidates = pending.length > 0 ? pending : withoutTags
  for (const field of DERIVED_FIELDS) {
    const location = candidates.find((item) => item.field === field)
    if (location) return location
  }
  for (const field of PRIMARY_FIELDS) {
    const location = candidates.find((item) => item.field === field)
    if (location) return location
  }
  return candidates[0] ?? locations.find((item) => item.field === 'tags') ?? locations[0] ?? null
}

export function noteSearchTerms(query: string): string[] {
  return query
    .split(/\s+/)
    .map((value) => value.trim())
    .filter(Boolean)
}

export function noteSearchTextMatches(
  text: string,
  query: string,
): boolean {
  const terms = noteSearchTerms(query).map((value) => value.toLocaleLowerCase())
  if (!terms.length) return false
  const haystack = text.toLocaleLowerCase()
  return terms.some((term) => haystack.includes(term))
}

export function firstNoteSearchTermPosition(
  text: string,
  query: string,
): { term: string; at: number } | null {
  const haystack = text.toLocaleLowerCase()
  const first = noteSearchTerms(query)
    .map((value) => ({ value, at: haystack.indexOf(value.toLocaleLowerCase()) }))
    .filter((term) => term.at >= 0)
    .sort((left, right) => left.at - right.at)[0] ?? null
  return first ? { term: first.value, at: first.at } : null
}

export interface NoteSearchExcerptSegment {
  text: string
  hit: boolean
}

/**
 * 从命中位置截取一段可高亮的短摘录。定位失败时返回 null，
 * 让界面只说“未找到”，不伪造高亮片段。
 */
export function noteSearchExcerpt(
  text: string,
  query: string,
  radius = 40,
): NoteSearchExcerptSegment[] | null {
  const first = firstNoteSearchTermPosition(text, query)
  if (!first) return null
  const terms = noteSearchTerms(query)
    .map((value) => value.toLocaleLowerCase())
    .sort((left, right) => right.length - left.length)
  const start = Math.max(0, first.at - radius)
  const end = Math.min(text.length, first.at + first.term.length + radius)
  const slice = text.slice(start, end)
  const segments: NoteSearchExcerptSegment[] = []
  let cursor = 0
  while (cursor < slice.length) {
    const remainder = slice.slice(cursor).toLocaleLowerCase()
    let matchAt = -1
    let matchLength = 0
    for (const term of terms) {
      const at = remainder.indexOf(term)
      if (at < 0) continue
      if (matchAt < 0 || at < matchAt || (at === matchAt && term.length > matchLength)) {
        matchAt = at
        matchLength = term.length
      }
    }
    if (matchAt < 0) {
      segments.push({ text: slice.slice(cursor), hit: false })
      break
    }
    if (matchAt > 0) segments.push({ text: slice.slice(cursor, cursor + matchAt), hit: false })
    segments.push({ text: slice.slice(cursor + matchAt, cursor + matchAt + matchLength), hit: true })
    cursor += matchAt + matchLength
  }
  if (start > 0) segments.unshift({ text: '…', hit: false })
  if (end < text.length) segments.push({ text: '…', hit: false })
  return segments
}

export function parseSearchFieldTarget(params: URLSearchParams): SearchFieldTarget | null {
  const field = params.get('field')?.trim() ?? ''
  if (!field) return null
  const rawIndex = params.get('index')
  const parsedIndex = rawIndex == null || rawIndex.trim() === '' ? Number.NaN : Number(rawIndex)
  const target: SearchFieldTarget = {
    field,
    index: Number.isInteger(parsedIndex) && parsedIndex >= 1 ? parsedIndex : null,
  }
  const sourceId = params.get('sourceId')
  if (sourceId !== null) target.sourceId = sourceId
  return target
}

function searchResultLocation(item: SearchResult): SearchFieldLocation | null {
  if (item.domain === 'note') return preferredNoteLocation(item.fieldLocations)
  return item.fieldLocations?.[0] ?? null
}

export function noteSearchHref(item: SearchResult, context: NoteSearchContext): string {
  const url = new URL(item.url, 'http://pim.local')
  if (item.domain === 'event' && item.eventOccurrence) {
    url.searchParams.set('event', item.eventOccurrence.eventId)
    if (item.eventOccurrence.recurrenceId) {
      url.searchParams.set('occurrence', item.eventOccurrence.recurrenceId)
    } else {
      url.searchParams.delete('occurrence')
    }
  }
  url.searchParams.set('q', context.query)
  url.searchParams.set('scope', context.scope)
  url.searchParams.set('match', context.match)
  url.searchParams.set('sort', context.sort)
  if (context.lastLoadedPage > 1) {
    url.searchParams.set('page', String(context.lastLoadedPage))
  }
  if (context.noteFields !== undefined) {
    url.searchParams.set('noteFields', context.noteFields)
  }
  const location = searchResultLocation(item)
  const derivedView = item.domain !== 'note'
    ? null
    : location?.field === 'record' || location?.field === 'summary'
      ? 'summary'
      : location?.field === 'analysis' || location?.field === 'overview'
        ? 'overview'
        : null
  if (derivedView) {
    url.pathname = '/native-notes/' + encodeURIComponent(item.id) + '/overview'
    url.searchParams.delete('note')
    url.searchParams.set('view', derivedView)
  }
  if (location?.field) {
    url.searchParams.set('field', location.field)
    if (location.index !== null && location.index !== undefined) {
      url.searchParams.set('index', String(location.index))
    } else {
      url.searchParams.delete('index')
    }
    if (item.domain === 'note') {
      if (location.versionId) url.searchParams.set('sourceVersion', location.versionId)
      if (location.taskId) url.searchParams.set('sourceTask', location.taskId)
      if (location.segmentIndex !== null && location.segmentIndex !== undefined) {
        url.searchParams.set('sourceSegment', String(location.segmentIndex))
      }
      if (location.evidenceId) url.searchParams.set('sourceEvidence', location.evidenceId)
      if (location.sourceId) url.searchParams.set('sourceMaterial', location.sourceId)
      if (location.excerpt) {
        url.searchParams.set('sourceExcerpt', clipSourceExcerpt(location.excerpt, context.query))
      }
      if (location.pending) url.searchParams.set('sourcePending', '1')
      if (item.hasConflict) url.searchParams.set('sourceConflict', '1')
    } else if (location.sourceId) {
      url.searchParams.set('sourceId', location.sourceId)
    }
  }
  return `${url.pathname}${url.search}`
}

const MAX_SOURCE_EXCERPT = 600

/**
 * Keep enough recognized material text to show the actual term in place while
 * preventing a long OCR section from turning the reader URL into a data store.
 */
export function clipSourceExcerpt(
  text: string,
  query: string,
  maxLength = MAX_SOURCE_EXCERPT,
): string {
  if (text.length <= maxLength) return text
  const first = firstNoteSearchTermPosition(text, query)
  if (!first) return text.slice(0, maxLength)
  const start = Math.max(0, Math.min(first.at - Math.floor(maxLength / 3), text.length - maxLength))
  return text.slice(start, start + maxLength)
}

export function parseNoteSearchTarget(
  params: URLSearchParams,
): NoteSearchTarget | null {
  const query = params.get('q')?.trim() ?? ''
  const field = params.get('field')?.trim() ?? ''
  if (!query || !field) return null
  const parsedIndex = Number(params.get('index'))
  const minimumIndex = field === 'transcript' ? 0 : 1
  const target: NoteSearchTarget = {
    query,
    field,
    index: Number.isInteger(parsedIndex) && parsedIndex >= minimumIndex ? parsedIndex : null,
  }
  const sourceVersionId = params.get('sourceVersion')?.trim()
  const sourceTaskId = params.get('sourceTask')?.trim()
  const rawSegmentIndex = params.get('sourceSegment')
  const parsedSegmentIndex = rawSegmentIndex == null || rawSegmentIndex.trim() === ''
    ? Number.NaN
    : Number(rawSegmentIndex)
  const sourceEvidenceId = params.get('sourceEvidence')?.trim()
  const sourceMaterialId = params.get('sourceMaterial')?.trim()
  const sourceExcerpt = params.get('sourceExcerpt')
  if (sourceVersionId) target.sourceVersionId = sourceVersionId
  if (sourceTaskId) target.sourceTaskId = sourceTaskId
  if (Number.isInteger(parsedSegmentIndex) && parsedSegmentIndex >= 0) {
    target.sourceSegmentIndex = parsedSegmentIndex
  }
  if (sourceEvidenceId) target.sourceEvidenceId = sourceEvidenceId
  if (sourceMaterialId) target.sourceMaterialId = sourceMaterialId
  if (sourceExcerpt) target.sourceExcerpt = sourceExcerpt
  if (params.get('sourcePending') === '1' || params.get('sourcePending') === 'true') {
    target.sourcePending = true
  }
  if (params.get('sourceConflict') === '1' || params.get('sourceConflict') === 'true') {
    target.sourceConflict = true
  }
  return target
}

export function returnToSearchHref(params: URLSearchParams): string {
  const next = new URLSearchParams()
  const query = params.get('q')?.trim() ?? ''
  if (query) next.set('q', query)
  const scope = params.get('scope')
  if (scope === 'note' || scope === 'task' || scope === 'event') next.set('scope', scope)
  const match = params.get('match')
  if (match === 'any') next.set('match', match)
  const sort = params.get('sort')
  if (sort === 'recent_edited' || sort === 'recent_created') next.set('sort', sort)
  const page = Number(params.get('page'))
  if (Number.isInteger(page) && page > 1) next.set('page', String(page))
  if (params.has('noteFields')) next.set('noteFields', params.get('noteFields') ?? '')
  return `/search?${next.toString()}`
}
