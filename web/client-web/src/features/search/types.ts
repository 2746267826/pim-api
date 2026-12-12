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
  /**
   * Snapshot token for the result window (cross-domain or notes-only).
   * The server returns it on successful first and follow-up pages when every
   * selected domain succeeded; older deployments omit it and keep the
   * page-number-only protocol. Cross-domain continuations echo it back;
   * a mismatch surfaces as HTTP 409 / business code 4001 (notes-only: 40901).
   */
  resultSetRevision?: string | null
  /**
   * Client-only request generation for this page fetch. It changes whenever the
   * base query replaces the page from the server and is never sent to the API.
   */
  clientPageRequestId?: string
  /**
   * Client-only: this appended page is the first in the window to reveal a
   * complete revision. Earlier cached pages were fetched without one, so the
   * window must reopen from page 1 instead of stitching onto the stale prefix.
   */
  firstRevisionOnAppend?: boolean
  /** Present when the page was produced from this device's offline note cache. */
  localCache?: {
    mode: 'offline'
    cachedNotes: number
    pendingNotes: number
    fields: string[]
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
  /**
   * Note content scope. Omitted means the full confirmed set; an explicit empty
   * array means "no note content" and must not fall back to all fields.
   */
  noteFields?: SearchNoteField[]
}
