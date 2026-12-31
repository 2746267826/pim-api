import type { components } from '@/api/generated/workspace'

export type SearchDomain = 'note' | 'task' | 'event'
export type SearchScope = 'all' | SearchDomain
export type SearchMatch = 'all' | 'any'
export type SearchSort = 'relevance' | 'recent_edited' | 'recent_created'
export type SearchNoteField = 'title' | 'body' | 'transcript' | 'summary' | 'overview' | 'tags'

/**
 * The public search location keeps field/index/label for compatibility. The
 * API-side source-identity follow-up adds these optional fields for transcript
 * hits so the reader can verify the exact task and ASR segment instead of
 * guessing from the legacy zero-based index.
 */
export type SearchFieldLocation = components['schemas']['SearchFieldLocation'] & {
  versionId?: string | null
  taskId?: string | null
  segmentIndex?: number | null
  evidenceId?: string | null
  /** Stable material identity: image:<blockId> or handwriting:<blockId>. */
  sourceId?: string | null
  /** Recognized material text returned with this exact location. */
  excerpt?: string | null
  /** This location belongs to a pending/conflict version. */
  pending?: boolean
}
export type SearchEventOccurrence = components['schemas']['SearchEventOccurrence']
export type SearchGroupFailure = components['schemas']['SearchGroupFailure']

export type SearchResult = Omit<
  components['schemas']['SearchResult'],
  'domain' | 'fieldLocations'
> & {
  domain: SearchDomain
  fieldLocations?: SearchFieldLocation[] | null
  /** The note has at least one pending conflict version; the click identity stays on fieldLocations. */
  hasConflict?: boolean
}

export type SearchGroup = Omit<
  components['schemas']['SearchGroup'],
  'domain' | 'items'
> & {
  domain: SearchDomain
  items: SearchResult[]
}

export type GlobalSearchResult = Omit<
  components['schemas']['GlobalSearchResult'],
  'groups' | 'items'
> & {
  groups: SearchGroup[]
  items: SearchResult[]
  /** Snapshot token required for every server continuation page. */
  resultSetRevision?: string | null
  /** API snapshot revision retained when the client builds a local or composite page. */
  serverResultSetRevision?: string | null
  /** Last refreshed page needed to retain every previously loaded matching result. */
  retainedThroughPage?: number | null
  /**
   * Client-only request generation for this page fetch. It changes whenever the
   * base query replaces the page from the server and is never sent to the API.
   */
  clientPageRequestId?: string
  /** Present when the page was produced from this device's scoped offline caches. */
  localCache?: {
    mode: 'offline'
    cachedNotes: number
    cachedTasks: number
    cachedEvents: number
    pendingNotes: number
    fields: string[]
    availableDomains: SearchDomain[]
    unavailableDomains: SearchDomain[]
    /** Correlation id recorded before this request fell back to the local cache. */
    diagnosticId?: string | null
  }
}

export interface GlobalSearchParams {
  q: string
  scope: SearchScope
  match: SearchMatch
  sort: SearchSort
  page: number
  pageSize?: number
  /** Echoed only on follow-up pages; the first page starts a fresh revision. */
  resultSetRevision?: string | null
  /** Previous server snapshot used only while refreshing page one. */
  previousResultSetRevision?: string
  /** Number of results loaded from the previous snapshot before refresh. */
  previousLoadedCount?: number
  /** One-shot index refresh policy used after a domain reindex. */
  refresh?: 'auto' | 'none'
  /**
   * Note content scope. Omitted means the full confirmed set; an explicit empty
   * array means "no note content" and must not fall back to all fields.
   */
  noteFields?: SearchNoteField[]
}
