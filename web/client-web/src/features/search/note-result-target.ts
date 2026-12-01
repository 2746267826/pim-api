import type { SearchFieldLocation, SearchResult } from './types'

export interface NoteSearchTarget {
  query: string
  field: string
  index: number | null
}

export type NoteSearchTargetStatus = 'idle' | 'found' | 'missing' | 'elsewhere'

export interface NoteSearchContext {
  query: string
  scope: 'all' | 'note' | 'task' | 'event'
  match: 'all' | 'any'
  sort: 'relevance' | 'recent_edited' | 'recent_created'
  lastLoadedPage: number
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

const PRIMARY_FIELDS = ['title', 'body']

export function noteSearchFieldLabel(field: string | null | undefined): string {
  if (!field) return '笔记'
  return NOTE_SEARCH_FIELD_LABELS[field] ?? field
}

export function preferredNoteLocation(
  locations: SearchFieldLocation[] | null | undefined,
): SearchFieldLocation | null {
  if (!locations?.length) return null
  for (const field of PRIMARY_FIELDS) {
    const location = locations.find((item) => item.field === field)
    if (location) return location
  }
  return locations.find((item) => item.field !== 'tags') ?? locations[0] ?? null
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

export function noteSearchHref(item: SearchResult, context: NoteSearchContext): string {
  if (item.domain !== 'note') return item.url
  const url = new URL(item.url, 'http://pim.local')
  url.searchParams.set('q', context.query)
  url.searchParams.set('scope', context.scope)
  url.searchParams.set('match', context.match)
  url.searchParams.set('sort', context.sort)
  if (context.lastLoadedPage > 1) {
    url.searchParams.set('page', String(context.lastLoadedPage))
  }
  const location = preferredNoteLocation(item.fieldLocations)
  if (location?.field) {
    url.searchParams.set('field', location.field)
    if (location.index !== null && location.index !== undefined) {
      url.searchParams.set('index', String(location.index))
    }
  }
  return `${url.pathname}${url.search}`
}

export function parseNoteSearchTarget(
  params: URLSearchParams,
): NoteSearchTarget | null {
  const query = params.get('q')?.trim() ?? ''
  const field = params.get('field')?.trim() ?? ''
  if (!query || !field) return null
  const parsedIndex = Number(params.get('index'))
  return {
    query,
    field,
    index: Number.isInteger(parsedIndex) && parsedIndex > 0 ? parsedIndex : null,
  }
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
  return `/search?${next.toString()}`
}
