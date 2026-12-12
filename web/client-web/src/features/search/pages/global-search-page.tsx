import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type FormEvent } from 'react'
import { Link, useSearchParams } from 'react-router'
import { useQueryClient, type InfiniteData } from '@tanstack/react-query'
import {
  Calendar,
  CheckSquare,
  NotebookPen,
  RefreshCw,
  Search,
} from 'lucide-react'
import { ApiError } from '@/api/client'
import {
  Button,
  Card,
  Chip,
  EmptyState,
  InlineAlert,
  Input,
  PageHeader,
  Skeleton,
} from '@/components/ui'
import {
  searchKeys,
  useGlobalSearchWithSource,
  useSearchIdentity,
  type SearchSource,
} from '../queries'
import { searchApi } from '../api'
import {
  noteSearchHref,
  noteSearchIndexLabel,
  preferredNoteLocation,
  type NoteSearchContext,
} from '../note-result-target'
import {
  readSearchScroll,
  searchWindowKey,
  writeSearchScroll,
  type SearchWindowIdentity,
} from '../search-scroll-memory'
import type {
  GlobalSearchParams,
  GlobalSearchResult,
  SearchDomain,
  SearchGroup,
  SearchMatch,
  SearchNoteField,
  SearchResult,
  SearchScope,
  SearchSort,
} from '../types'

function DiagnosticHint({ id }: { id: string | null }) {
  if (!id) return null
  return (
    <>
      {' · '}
      <a
        className="text-primary underline underline-offset-2"
        href={`/diagnostics/client?id=${encodeURIComponent(id)}`}
      >
        查看诊断
      </a>
    </>
  )
}

const PAGE_SIZE = 20
const MAX_QUERY_LENGTH = 200

const SCOPE_OPTIONS: Array<{ value: SearchScope; label: string }> = [
  { value: 'all', label: '全部' },
  { value: 'note', label: '笔记' },
  { value: 'task', label: '任务' },
  { value: 'event', label: '日程' },
]

const MATCH_OPTIONS: Array<{ value: SearchMatch; label: string }> = [
  { value: 'all', label: '全部包含' },
  { value: 'any', label: '任一包含' },
]

const SORT_OPTIONS: Array<{ value: SearchSort; label: string }> = [
  { value: 'relevance', label: '相关程度' },
  { value: 'recent_edited', label: '最近编辑' },
  { value: 'recent_created', label: '最近创建' },
]

const NOTE_FIELD_OPTIONS: Array<{ value: SearchNoteField; label: string }> = [
  { value: 'title', label: '标题' },
  { value: 'body', label: '正文' },
  { value: 'transcript', label: '转写' },
  { value: 'summary', label: '总结' },
  { value: 'overview', label: '概览' },
  { value: 'tags', label: '标签' },
]
const ALL_NOTE_FIELDS = NOTE_FIELD_OPTIONS.map((option) => option.value)

const DOMAIN_ICON = {
  note: NotebookPen,
  task: CheckSquare,
  event: Calendar,
} satisfies Record<SearchDomain, typeof Search>

function sourceStateLabel(state: string | undefined): string {
  if (state === 'server') return '服务器'
  if (state === 'cache') return '本机缓存'
  if (state === 'pending') return '正在同步'
  return state ?? '未知来源'
}

function parseScope(value: string | null): SearchScope {
  return value === 'note' || value === 'task' || value === 'event' ? value : 'all'
}

function parseMatch(value: string | null): SearchMatch {
  return value === 'any' ? 'any' : 'all'
}

function parseSort(value: string | null): SearchSort {
  return value === 'recent_edited' || value === 'recent_created'
    ? value
    : 'relevance'
}

function parseNoteFields(value: string | null): SearchNoteField[] | undefined {
  if (value === null) return undefined
  const selected = new Set(value.split(',').map((item) => item.trim()))
  return ALL_NOTE_FIELDS.filter((field) => selected.has(field))
}

function noteFieldsParam(fields: readonly SearchNoteField[]): string | null {
  const selected = new Set(fields)
  if (ALL_NOTE_FIELDS.every((field) => selected.has(field))) return null
  if (selected.size === 0) return ''
  return ALL_NOTE_FIELDS.filter((field) => selected.has(field)).join(',')
}

function parsePage(value: string | null): number {
  const page = Number(value)
  return Number.isInteger(page) && page >= 1 ? page : 1
}

interface SearchWindow {
  ownerId: string
  serverBinding: string
  query: string
  scope: SearchScope
  match: SearchMatch
  sort: SearchSort
  noteFields: string
  page: number
}

function sameSearchWindow(left: SearchWindow, right: SearchWindow): boolean {
  return left.ownerId === right.ownerId
    && left.serverBinding === right.serverBinding
    && left.query === right.query
    && left.scope === right.scope
    && left.match === right.match
    && left.sort === right.sort
    && left.noteFields === right.noteFields
    && left.page === right.page
}

function formatResultTime(item: SearchResult): string | null {
  // 笔记的编辑时间只认服务端可信内容保存时钟；未知时不拿创建时间冒充。
  const value = item.domain === 'note'
    ? item.updatedAt ?? null
    : item.eventOccurrence?.startsAt ?? item.updatedAt ?? item.createdAt
  if (!value) return null
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return null
  return new Intl.DateTimeFormat('zh-CN', {
    month: 'numeric',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  }).format(date)
}

function errorDetails(error: unknown): {
  message: string
  code: string | null
  status: number | null
  correlationId: string | null
} {
  if (error instanceof ApiError) {
    return {
      message: error.message,
      code: error.code >= 0 ? String(error.code) : null,
      status: error.status > 0 ? error.status : null,
      correlationId: error.correlationId,
    }
  }
  return {
    message: error instanceof Error ? error.message : '搜索请求失败，请稍后重试',
    code: null,
    status: null,
    correlationId: null,
  }
}

const CROSS_DOMAIN_EXPIRED_CODE = '4001'
const NOTE_ONLY_EXPIRED_CODE = '40901'

/**
 * Whether an ApiError means the loaded result window expired.
 * The classification is by explicit business code only: cross-domain
 * 4001 and notes-only 40901 are both expired result sets regardless of
 * which scope the URL currently carries, because the server decides the
 * code from the domains it actually searched. HTTP status alone never
 * suffices, so validation (40001/400), transport failures, and provider
 * failures never surface as an expired window.
 */
function isExpiredResultSetError(error: unknown): boolean {
  if (!(error instanceof ApiError)) return false
  return error.code === 4001 || error.code === 40901
}

type ExpiredGroupFailure = SearchGroup['failure']

/**
 * Whether a per-domain group failure means the loaded prefix expired.
 * The server emits 4001 for cross-domain windows and 40901 for
 * notes-only windows; either explicit code means the loaded prefix
 * expired. Ordinary provider failures (5xxxx) and validation (40001)
 * stay ordinary domain failures.
 */
function isExpiredGroupFailure(failure: ExpiredGroupFailure): boolean {
  if (!failure) return false
  return failure.code === NOTE_ONLY_EXPIRED_CODE ||
    failure.code === CROSS_DOMAIN_EXPIRED_CODE
}

interface MergedSearchGroups {
  groups: SearchGroup[]
  failurePages: Partial<Record<SearchDomain, number>>
}

interface RetryPageEntry {
  group: SearchGroup
  /** The revision returned by the retry, or the quoted revision when the server omits it. */
  revision: string | null
  /** The revision sent with the retry request; null when the failed page had none. */
  quotedRevision: string | null
  /** The client request generation of the base page this retry repaired. */
  pageRequestId: string | null
}

interface RetryErrorEntry {
  domain: SearchDomain
  message: string
  /** The page whose failed domain produced this retry error. */
  page: number
  /** The client request generation of that page when the retry started. */
  pageRequestId: string | null
  /** The result-set revision this retry error was quoted against. */
  revision: string | null
}

function isRetryErrorCurrent(
  error: RetryErrorEntry,
  pages: readonly GlobalSearchResult[],
  latestRevision: string | null,
): boolean {
  if (error.pageRequestId === null) return false
  const page = pages.find((loaded) => loaded.page === error.page)
  if (!page || page.clientPageRequestId !== error.pageRequestId) return false
  const pageRevision = page.resultSetRevision ?? latestRevision
  return latestRevision === error.revision && pageRevision === error.revision
}

function itemIdentity(item: SearchResult): string {
  return `${item.id}|${item.eventOccurrence?.recurrenceId ?? ''}`
}

function resultDomAnchor(item: SearchResult): string {
  return `${item.domain}|${item.id}|${item.eventOccurrence?.recurrenceId ?? ''}`
}

function resultAnchor(item: SearchResult): string {
  const base = resultDomAnchor(item)
  if (item.domain !== 'note') return base
  const location = preferredNoteLocation(item.fieldLocations)
  if (!location) return base
  // A note can have several live sources. Keep the exact clicked source in the return anchor so
  // another source of the same note cannot masquerade as the one that disappeared.
  return [
    base,
    location.versionId ?? '',
    location.sourceId ?? '',
    location.taskId ?? '',
    location.segmentIndex ?? '',
    location.evidenceId ?? '',
    location.field ?? '',
    location.index ?? '',
  ].join('|')
}

function findAnchorNode(root: HTMLElement, anchor: string): HTMLElement | null {
  const quoted = anchor.replace(/"/g, '\\"')
  const rich = root.querySelector<HTMLElement>(`[data-search-return-anchor="${quoted}"]`)
  if (rich) return rich
  // Snapshots written before source identity existed only contain domain|id|recurrence.
  return anchor.split('|').length <= 3
    ? root.querySelector<HTMLElement>(`[data-search-result="${quoted}"]`)
    : null
}

function mergePages(
  pages: GlobalSearchResult[],
  overrides: ReadonlyMap<string, RetryPageEntry> = new Map(),
): MergedSearchGroups {
  const order: SearchDomain[] = []
  const groups = new Map<SearchDomain, SearchGroup>()
  const seen = new Map<SearchDomain, Set<string>>()
  const failurePages: Partial<Record<SearchDomain, number>> = {}
  for (const page of pages) {
    for (const pageGroup of page.groups) {
      const override = overrides.get(`${pageGroup.domain}:${page.page}`)
      // A retry is bound to both the base page request and the revision it quoted.
      // The request identity distinguishes a newer revisionless polling failure
      // from the older result page that the retry originally repaired.
      const pageRevision = page.resultSetRevision ?? null
      const samePageRequest = override !== undefined &&
        override.pageRequestId !== null &&
        override.pageRequestId === page.clientPageRequestId
      const group = override && samePageRequest && (
        pageRevision === null ||
        override.revision === pageRevision ||
        override.quotedRevision === pageRevision)
        ? override.group
        : pageGroup
      let merged = groups.get(group.domain)
      if (!merged) {
        merged = { ...group, items: [] }
        groups.set(group.domain, merged)
        seen.set(group.domain, new Set())
        order.push(group.domain)
      }
      merged = groups.get(group.domain)!
      merged.label = group.label
      if (group.failure) {
        // A failed domain reports no total or items; keep what earlier pages established.
        merged.failure ??= group.failure
        failurePages[group.domain] ??= page.page
        continue
      }
      merged.totalCount = group.totalCount
      const identities = seen.get(group.domain)!
      for (const item of group.items) {
        const identity = itemIdentity(item)
        if (identities.has(identity)) continue
        identities.add(identity)
        merged.items.push(item)
      }
    }
  }
  return { groups: order.map((domain) => groups.get(domain)!), failurePages }
}

function mergeRetryPageGroups(
  cachedGroups: readonly SearchGroup[],
  freshGroups: readonly SearchGroup[],
): SearchGroup[] {
  const cachedByDomain = new Map(cachedGroups.map((group) => [group.domain, group]))
  const freshByDomain = new Map(freshGroups.map((group) => [group.domain, group]))
  const domains = [
    ...cachedGroups.map((group) => group.domain),
    ...freshGroups
      .map((group) => group.domain)
      .filter((domain) => !cachedByDomain.has(domain)),
  ]
  return domains.map((domain) => {
    const cached = cachedByDomain.get(domain)
    const fresh = freshByDomain.get(domain)
    if (!cached) return fresh!
    if (!fresh) return cached

    const identities = new Set(cached.items.map(itemIdentity))
    const items = [...cached.items]
    for (const item of fresh.items) {
      const identity = itemIdentity(item)
      if (identities.has(identity)) continue
      identities.add(identity)
      items.push(item)
    }
    return {
      ...cached,
      label: fresh.label,
      totalCount: fresh.failure ? cached.totalCount : fresh.totalCount,
      items,
      failure: fresh.failure,
    }
  })
}

/**
 * Groups for a retry that first obtains a complete revision: the response is
 * the authoritative slice for its page, so stale cached items from the
 * partial prefix must not be carried into the rebuilt window.
 */
function replaceRetryPageGroups(
  cachedGroups: readonly SearchGroup[],
  freshGroups: readonly SearchGroup[],
): SearchGroup[] {
  const cachedByDomain = new Map(cachedGroups.map((group) => [group.domain, group]))
  const domains = [
    ...cachedGroups.map((group) => group.domain),
    ...freshGroups
      .map((group) => group.domain)
      .filter((domain) => !cachedByDomain.has(domain)),
  ]
  const freshByDomain = new Map(freshGroups.map((group) => [group.domain, group]))
  return domains.map((domain) => {
    const cached = cachedByDomain.get(domain)
    const fresh = freshByDomain.get(domain)
    if (!fresh) return cached!
    if (!cached) return fresh
    return {
      ...cached,
      label: fresh.label,
      totalCount: fresh.failure ? cached.totalCount : fresh.totalCount,
      items: [...fresh.items],
      failure: fresh.failure,
    }
  })
}

function revisionBeforePage(
  pages: readonly GlobalSearchResult[],
  targetPage: number,
): string | null {
  let revision: string | null = null
  for (const page of pages) {
    if (page.page >= targetPage) break
    if (page.resultSetRevision) revision = page.resultSetRevision
  }
  return revision
}

function fieldLocationLabel(field: string, label: string, index: number | null | undefined): string {
  const suffix = noteSearchIndexLabel(field, index)
  return suffix ? `${label} · ${suffix}` : label
}

function SearchResultCard({
  item,
  context,
  returned,
  onActivate,
}: {
  item: SearchResult
  context: NoteSearchContext
  returned: boolean
  onActivate: () => void
}) {
  const Icon = DOMAIN_ICON[item.domain] ?? Search
  const fields = item.fieldLocations?.map((location) =>
    fieldLocationLabel(location.field, location.label, location.index))
    ?? item.matchedFields
    ?? []
  const hasPendingLocation = Boolean(item.fieldLocations?.some((location) => location.pending))
  const time = formatResultTime(item)
  const editTimeUnknown = item.domain === 'note' && !time
  return (
    <Link
      to={noteSearchHref(item, context)}
      viewTransition
      data-search-result={resultDomAnchor(item)}
      data-search-return-anchor={resultAnchor(item)}
      data-search-result-pending={hasPendingLocation ? 'true' : undefined}
      data-search-result-conflict={item.hasConflict ? 'true' : undefined}
      data-search-returned={returned ? 'true' : undefined}
      aria-current={returned ? 'true' : undefined}
      onClick={onActivate}
      className={`group block rounded-ctl border bg-bg px-3 py-3 transition-colors hover:border-border-strong hover:bg-surface-2 focus-visible:outline-2 focus-visible:outline-primary ${returned ? 'border-primary ring-2 ring-primary/40' : 'border-border'}`}
    >
      <div className="flex items-start gap-2.5">
        <span className="mt-0.5 grid size-8 shrink-0 place-items-center rounded-ctl bg-surface-2 text-text-3 group-hover:text-primary">
          <Icon className="size-4" aria-hidden />
        </span>
        <div className="min-w-0 flex-1">
          <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
            <span className="truncate text-[14px] font-medium text-text-1">{item.title}</span>
            {time && <span className="tnum text-xs text-text-4">{time}</span>}
            {editTimeUnknown && <span className="text-xs text-text-4">编辑时间未知</span>}
            {hasPendingLocation && (
              <span className="rounded-full bg-warn-soft px-2 py-0.5 text-[11px] text-warn">
                待确认来源
              </span>
            )}
            {item.hasConflict && (
              <span className="rounded-full bg-warn-soft px-2 py-0.5 text-[11px] text-warn">
                含冲突候选
              </span>
            )}
            <span className="ml-auto rounded-full bg-surface-2 px-2 py-0.5 text-[11px] text-text-3">
              {sourceStateLabel(item.sourceState)}
            </span>
          </div>
          {item.snippet && (
            <p className="mt-1 line-clamp-2 text-[13px] leading-5 text-text-2">{item.snippet}</p>
          )}
          {fields.length > 0 && (
            <div className="mt-2 flex flex-wrap gap-1">
              {fields.slice(0, 6).map((field, index) => {
                const location = item.fieldLocations?.[index]
                return (
                  <span
                    key={`${field}-${index}`}
                    data-search-field={location?.field}
                    data-search-field-pending={location?.pending ? 'true' : undefined}
                    className="rounded-full bg-primary-soft px-2 py-0.5 text-[11px] text-primary"
                  >
                    命中：{field}{location?.pending ? ' · 待确认' : ''}
                  </span>
                )
              })}
            </div>
          )}
        </div>
      </div>
    </Link>
  )
}

function SearchGroupSection({
  group,
  context,
  retryBusy,
  retryError,
  retryBlocked,
  suppressFailureAlert,
  returnedAnchor,
  onActivateResult,
  onRetry,
}: {
  group: SearchGroup
  context: NoteSearchContext
  retryBusy: boolean
  retryError: string | null
  retryBlocked: boolean
  returnedAnchor: string | null
  onActivateResult: (item: SearchResult) => void
  onRetry: () => void
  suppressFailureAlert?: boolean
}) {
  return (
    <section aria-labelledby={`search-group-${group.domain}`} className="space-y-2">
      <div className="flex items-center gap-2">
        <h2 id={`search-group-${group.domain}`} className="text-sm font-semibold text-text-1">
          {group.label}
        </h2>
        <span className="tnum rounded-full bg-surface-2 px-2 py-0.5 text-[11px] text-text-3">
          {group.totalCount}
        </span>
        {group.failure?.retryable && !retryBlocked && (
          <Button
            size="sm"
            variant="secondary"
            className="ml-auto"
            disabled={retryBusy}
            onClick={onRetry}
          >
            <RefreshCw className={retryBusy ? 'size-3.5 animate-spin' : 'size-3.5'} aria-hidden />
            {retryBusy ? '重试中' : '重试该领域'}
          </Button>
        )}
      </div>
      {group.failure && !suppressFailureAlert && (
        <InlineAlert tone="crit">
          <div className="space-y-1">
            <div>{group.failure.message}</div>
            <div className="text-xs text-text-3">
              错误码 {group.failure.code} · 关联编号 <span className="mono">{group.failure.correlationId}</span>
              <DiagnosticHint id={group.failure.correlationId} />
            </div>
            {group.items.length > 0 && (
              <div className="text-xs text-text-3">
                已保留此前加载的 {group.items.length} 条结果
                {group.totalCount > 0 ? `（共 ${group.totalCount} 条）` : ''}。
              </div>
            )}
            {retryError && <div className="text-xs">{retryError}</div>}
          </div>
        </InlineAlert>
      )}
      {group.items.length > 0 ? (
        <div className="space-y-2">
          {group.items.map((item) => <SearchResultCard
            key={`${item.domain}-${item.id}-${item.eventOccurrence?.recurrenceId ?? ''}`}
            item={item}
            context={context}
            returned={returnedAnchor === resultAnchor(item)}
            onActivate={() => onActivateResult(item)}
          />)}
        </div>
      ) : !group.failure && (
        <p className="rounded-ctl border border-dashed border-border px-3 py-4 text-center text-xs text-text-4">
          {group.totalCount > 0 ? '本页该领域没有结果' : '该领域没有命中'}
        </p>
      )}
    </section>
  )
}

function SnapshotConflictAlert({
  conflict,
  reloading,
  onReload,
}: {
  conflict: { message: string; code: string | null; status: number | null; correlationId: string | null }
  reloading: boolean
  onReload: () => void
}) {
  return (
    <InlineAlert tone="crit" title="搜索结果已变化，旧续页不能继续">
      <div className="space-y-1">
        <div>{conflict.message}</div>
        <div className="text-xs text-text-3">
          服务器返回
          {conflict.status ? ` HTTP ${conflict.status}` : ''}
          {conflict.code ? ` / ${conflict.code}` : ' / 未收到可解析的业务错误码'}
          {conflict.correlationId
            ? <> · 关联编号 <span className="mono break-all">{conflict.correlationId}</span></>
            : ''}
          {' · 已加载结果和浏览位置仍保留'}
        </div>
        <div className="text-xs text-text-3">
          重新加载会从第一页取得新的结果集修订号；旧的深链页不会再自动续取。
        </div>
        <Button
          size="sm"
          variant="secondary"
          loading={reloading}
          disabled={reloading}
          onClick={onReload}
        >
          <RefreshCw className="size-3.5" aria-hidden /> 重新加载搜索结果
        </Button>
      </div>
    </InlineAlert>
  )
}

export function GlobalSearchPage() {
  const [params, setParams] = useSearchParams()
  const query = params.get('q')?.trim() ?? ''
  const scope = parseScope(params.get('scope'))
  const match = parseMatch(params.get('match'))
  const sort = parseSort(params.get('sort'))
  const rawNoteFields = params.get('noteFields')
  const noteFields = useMemo(() => parseNoteFields(rawNoteFields), [rawNoteFields])
  const selectedNoteFields = noteFields ?? ALL_NOTE_FIELDS
  const noteFieldsKey = noteFields === undefined ? 'all' : noteFields.join(',')
  const page = parsePage(params.get('page'))
  const [input, setInput] = useState(query)
  const searchInputRef = useRef<HTMLInputElement>(null)
  const [offline, setOffline] = useState(() =>
    typeof navigator !== 'undefined' && navigator.onLine === false)
  const [retryDomain, setRetryDomain] = useState<SearchDomain | null>(null)
  const [retryPages, setRetryPages] = useState<Record<string, RetryPageEntry>>({})
  const [retryError, setRetryError] = useState<RetryErrorEntry | null>(null)
  const [manualSnapshotConflict, setManualSnapshotConflict] = useState<{
    message: string
    code: string | null
    status: number | null
    correlationId: string | null
    revision: string | null
    page: number
    pageRequestId: string | null
  } | null>(null)
  const [snapshotReloading, setSnapshotReloading] = useState(false)
  const snapshotReloadingRef = useRef(false)
  const latestSearchWindow = useRef<SearchWindow | null>(null)
  const retryGeneration = useRef(0)
  // At most one reopen owns the lock at a time, keyed by the retry generation
  // that started it: the window-change effect releases a superseded lock and
  // the reopen's own cleanup only releases while its generation is current.
  const reopeningGenerationRef = useRef<number | null>(null)
  const retryAbort = useRef<AbortController | null>(null)
  const identity = useSearchIdentity()
  const queryClient = useQueryClient()
  const listRef = useRef<HTMLDivElement>(null)
  const returnedAnchorRef = useRef<string | null>(null)
  const returnedAnchorFocusHandledRef = useRef(false)
  const saveScrollRef = useRef<() => void>(() => {})
  const [returnedAnchor, setReturnedAnchor] = useState<string | null>(null)

  useEffect(() => setInput(query), [query])
  useEffect(() => {
    const goOffline = () => setOffline(true)
    const goOnline = () => setOffline(false)
    window.addEventListener('offline', goOffline)
    window.addEventListener('online', goOnline)
    return () => {
      window.removeEventListener('offline', goOffline)
      window.removeEventListener('online', goOnline)
    }
  }, [])
  useEffect(() => {
    retryGeneration.current += 1
    retryAbort.current?.abort()
    retryAbort.current = null
    setRetryPages({})
    setRetryError(null)
    setRetryDomain(null)
    setManualSnapshotConflict(null)
    snapshotReloadingRef.current = false
    setSnapshotReloading(false)
    // The window this effect ran for changed (page-correction reopen or a
    // new search term in the same mount): release the reopen lock it owned
    // so a later window can reopen again. Keyed by generation, so a late
    // cleanup from the superseded reopen cannot clear a newer window's lock.
    // The increment above already advanced past the owning generation, so
    // release any lock recorded before it (null means no reopen is active).
    const supersededGeneration = reopeningGenerationRef.current
    if (reopeningGenerationRef.current !== null &&
        reopeningGenerationRef.current < retryGeneration.current) {
      reopeningGenerationRef.current = null
      // The superseded window's first-revision marker must not survive into
      // its reopened cache; otherwise every later refresh batch holds.
      if (supersededGeneration !== null) {
        const staleKey = searchKeys.global(
          identity.ownerId,
          identity.serverBinding,
          searchParams,
          searchSource,
        )
        queryClient.setQueryData<InfiniteData<GlobalSearchResult>>(
          staleKey,
          (current) => current
            ? {
              ...current,
              pages: current.pages.map((loaded) =>
                loaded.firstRevisionOnAppend
                  ? { ...loaded, firstRevisionOnAppend: false }
                  : loaded),
            }
            : current,
        )
      }
    }
    return () => {
      retryGeneration.current += 1
      retryAbort.current?.abort()
      retryAbort.current = null
    }
  }, [identity.ownerId, identity.serverBinding, query, scope, match, noteFieldsKey, sort, page])

  const searchParams = useMemo<GlobalSearchParams>(() => ({
    q: query,
    scope,
    match,
    sort,
    noteFields,
    page,
    pageSize: PAGE_SIZE,
  }), [query, scope, match, sort, noteFields, page])
  const searchWindow = useMemo<SearchWindow>(() => ({
    ownerId: identity.ownerId,
    serverBinding: identity.serverBinding,
    query,
    scope,
    match,
    sort,
    noteFields: noteFieldsKey,
    page,
  }), [identity.ownerId, identity.serverBinding, match, noteFieldsKey, page, query, scope, sort])
  useLayoutEffect(() => {
    latestSearchWindow.current = searchWindow
  }, [searchWindow])
  const searchSource: SearchSource = offline ? 'cache' : 'server'
  const search = useGlobalSearchWithSource(searchParams, identity, searchSource)
  const pages = search.data?.pages ?? []
  const offlineMeta = search.data?.pages[0]?.localCache
  const offlineMode = offline || Boolean(offlineMeta)
  const latestResultRevision = pages.reduce<string | null>((current, page) =>
    page.resultSetRevision ?? current, null)
  const visibleRetryError = useMemo(
    () => retryError && isRetryErrorCurrent(retryError, pages, latestResultRevision)
      ? retryError
      : null,
    [latestResultRevision, pages, retryError],
  )
  useEffect(() => {
    if (retryError && !visibleRetryError) setRetryError(null)
  }, [retryError, visibleRetryError])
  const activeRetryPages = useMemo(() => {
    if (pages.some((loaded) => loaded.firstRevisionOnAppend)) return {}
    if (!latestResultRevision) return retryPages
    return Object.fromEntries(Object.entries(retryPages).filter(([, entry]) =>
      entry.revision === null
        ? entry.quotedRevision === latestResultRevision
        : entry.revision === latestResultRevision))
  }, [latestResultRevision, pages, retryPages])
  const merged = mergePages(pages, new Map(Object.entries(activeRetryPages)))
  const groups = merged.groups
  const failurePages = merged.failurePages
  const fetchNextPage = search.fetchNextPage
  const loadedPage = search.data?.pages.at(-1)?.page ?? 0
  // An explicitly expired group failure stops every later page until reload.
  // A loaded window that still has a domain failure but no complete revision
  // also holds paging: continuing could fetch a later slice of the recovered
  // set and dedupe away the recovered domain's first page. Retrying the
  // failed domain folds its recovered total and revision back in; windows
  // without any failure keep the legacy revisionless paging protocol.
  const pagingHeld = pages.some((loaded) =>
      loaded.groups.some((group) => isExpiredGroupFailure(group.failure))) ||
    (!latestResultRevision && groups.some((group) => group.failure))

  const appendFirstRevisionPage = pages.find((loaded) => loaded.firstRevisionOnAppend) ?? null
  const retryGenerationRef = retryGeneration
  useEffect(() => {
    if (!appendFirstRevisionPage || reopeningGenerationRef.current !== null) return
    const generation = retryGenerationRef.current
    reopeningGenerationRef.current = generation
    snapshotReloadingRef.current = true
    setSnapshotReloading(true)
    retryAbort.current?.abort()
    retryAbort.current = null
    setRetryPages({})
    setRetryError(null)
    setRetryDomain(null)
    setManualSnapshotConflict(null)
    const queryKey = searchKeys.global(
      identity.ownerId,
      identity.serverBinding,
      searchParams,
      searchSource,
    )
    updateParams({ page: 1 })
    void (async () => {
      try {
        await queryClient.cancelQueries({ queryKey, exact: true })
        await queryClient.resetQueries({ queryKey, exact: true })
      } finally {
        if (reopeningGenerationRef.current === generation) {
          reopeningGenerationRef.current = null
        }
        if (generation === retryGenerationRef.current) {
          snapshotReloadingRef.current = false
          setSnapshotReloading(false)
        }
      }
    })()
  }, [appendFirstRevisionPage, identity.ownerId, identity.serverBinding, queryClient, searchParams, searchSource])

  useEffect(() => {
    if (!query
      || pagingHeld
      || snapshotReloadingRef.current
      || page <= loadedPage
      || search.isPending
      || search.isError
      || search.isFetchNextPageError
      || search.isFetchingNextPage
      || !search.hasNextPage) {
      return
    }
    void fetchNextPage().catch(() => undefined)
  }, [
    fetchNextPage,
    loadedPage,
    page,
    pagingHeld,
    query,
    search.hasNextPage,
    search.isError,
    search.isFetchNextPageError,
    search.isFetchingNextPage,
    search.isPending,
    snapshotReloading,
  ])

  function updateParams(patch: Partial<{
    q: string
    scope: SearchScope
    match: SearchMatch
    sort: SearchSort
    noteFields: SearchNoteField[]
    page: number
  }>) {
    // 换关键词/范围/排序等于换一份结果：离开前先把旧窗口的位置记下来。
    // 同一窗口内翻页不是换窗口，不能在这里覆盖已保存的位置。
    const changesWindow = (patch.q !== undefined && patch.q !== query)
      || (patch.scope !== undefined && patch.scope !== scope)
      || (patch.match !== undefined && patch.match !== match)
      || (patch.sort !== undefined && patch.sort !== sort)
      || (patch.noteFields !== undefined &&
        noteFieldsParam(patch.noteFields) !== noteFieldsParam(noteFields ?? ALL_NOTE_FIELDS))
    if (changesWindow) saveScrollRef.current()
    const next = new URLSearchParams()
    const nextQuery = patch.q ?? query
    const nextScope = patch.scope ?? scope
    const nextMatch = patch.match ?? match
    const nextSort = patch.sort ?? sort
    const nextNoteFields = patch.noteFields ?? noteFields ?? ALL_NOTE_FIELDS
    const nextPage = patch.page ?? 1
    if (nextQuery) next.set('q', nextQuery)
    if (nextScope !== 'all') next.set('scope', nextScope)
    if (nextMatch !== 'all') next.set('match', nextMatch)
    if (nextSort !== 'relevance') next.set('sort', nextSort)
    const nextNoteFieldsValue = noteFieldsParam(nextNoteFields)
    if (nextNoteFieldsValue !== null) next.set('noteFields', nextNoteFieldsValue)
    if (nextPage > 1) next.set('page', String(nextPage))
    setParams(next)
  }

  function toggleNoteField(field: SearchNoteField) {
    const selected = new Set(selectedNoteFields)
    if (selected.has(field)) selected.delete(field)
    else selected.add(field)
    updateParams({
      noteFields: ALL_NOTE_FIELDS.filter((item) => selected.has(item)),
    })
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    updateParams({ q: input.trim() })
  }

  async function loadMore() {
    if (pagingHeld || !search.hasNextPage || search.isFetchingNextPage) return
    const requestedWindow = searchWindow
    // Always append the page after the last successfully loaded one. On a failed
    // append the URL must stay on the last loaded page so retry asks for the same
    // page instead of advancing again (which would also trigger the restore effect).
    const nextPage = loadedPage + 1
    // fetchNextPage resolves with an error result instead of rejecting, so gate the
    // URL writeback on the result; a failed append must keep the previous page.
    const result = await search.fetchNextPage()
    if (result.isError) return
    const currentWindow = latestSearchWindow.current
    if (!currentWindow || !sameSearchWindow(currentWindow, requestedWindow)) return
    // A deep link may need several pages; retrying an intermediate page must not
    // move the URL backwards before the requested page has been restored.
    if (nextPage <= requestedWindow.page) return
    if (page !== nextPage) updateParams({ page: nextPage })
  }

  async function retry(domain: SearchDomain) {
    if (retryDomain) return
    const retryPage = failurePages[domain] ?? 1
    const generation = retryGeneration.current
    const controller = new AbortController()
    retryAbort.current?.abort()
    retryAbort.current = controller
    setRetryDomain(domain)
    setRetryError(null)
    const retryRevision = revisionBeforePage(pages, retryPage)
    const retryPageSnapshot = pages.find((loaded) => loaded.page === retryPage)
    const retryPageRequestId = retryPageSnapshot?.clientPageRequestId ?? null
    // Whether the loaded window already carries a complete revision. A retry
    // that first obtains one rebuilds its page from the response alone.
    const hadCompleteRevision = latestResultRevision !== null
    // A failed page normally has no revision of its own, so bind the retry error
    // to the revision its window quoted; if the page does carry one, that page
    // revision is the identity a later poll would replace.
    const retryPageRevision = retryPageSnapshot?.resultSetRevision ?? retryRevision
    const retryQueryKey = searchKeys.global(
      identity.ownerId,
      identity.serverBinding,
      searchParams,
      searchSource,
    )
    const readLiveRetryState = () => {
      const livePages = queryClient.getQueryData<InfiniteData<GlobalSearchResult>>(
        retryQueryKey,
      )?.pages ?? []
      const livePage = livePages.find((loaded) => loaded.page === retryPage)
      const liveRevision = livePages.reduce<string | null>((current, loaded) =>
        loaded.resultSetRevision ?? current, null)
      return {
        page: livePage,
        revision: liveRevision,
        current: livePage !== undefined &&
          liveRevision === retryPageRevision &&
          (retryPageRequestId === null ||
            livePage.clientPageRequestId === retryPageRequestId),
      }
    }
    try {
      // Re-query the exact failed page against the same result-set revision as the
      // pages before it. A changed revision is a conflict, not a fresh result.
      const result = await searchApi.query({
        ...searchParams,
        page: retryPage,
        ...(retryRevision ? { resultSetRevision: retryRevision } : {}),
      }, { signal: controller.signal })
      if (generation !== retryGeneration.current || controller.signal.aborted) return
      const group = result.groups.find((item) => item.domain === domain)
      if (!group) throw new Error('重试响应缺少对应领域结果')
      if (group.failure) {
        if (isExpiredGroupFailure(group.failure)) {
          if (!readLiveRetryState().current) return
          setManualSnapshotConflict({
            message: group.failure.message,
            code: group.failure.code,
            status: null,
            correlationId: group.failure.correlationId,
            revision: retryRevision,
            page: retryPage,
            pageRequestId: retryPageRequestId,
          })
          return
        }
        if (retryPageRequestId === null || !readLiveRetryState().current) return
        setRetryError({
          domain,
          message: `${group.failure.message}（${group.failure.code}，${group.failure.correlationId}）`,
          page: retryPage,
          pageRequestId: retryPageRequestId,
          revision: retryPageRevision,
        })
        return
      }
      setManualSnapshotConflict(null)
      // A new polling page may have landed while this retry was in flight. The late
      // retry belongs to the old revision and must not be written into the live result.
      const expectedRevision = result.resultSetRevision ?? retryRevision ?? null
      const live = readLiveRetryState()
      if (!live.current) return
      if (live.revision !== null && expectedRevision !== live.revision) return
      const cachedRevision = live.page?.resultSetRevision ?? null
      if (cachedRevision !== null && expectedRevision !== null &&
          cachedRevision !== expectedRevision) return
      // A retry response carrying a complete revision is authoritative for
      // its page slice: replace the failed page instead of merging, whether
      // the revision was already known or is first obtained here.
      const rebuildFromRevision = !hadCompleteRevision && expectedRevision !== null
      const replacePageSlice = result.resultSetRevision !== null &&
        result.resultSetRevision !== undefined
      if (rebuildFromRevision && retryPage > 1) {
        // The first complete revision arrived on a later page, so the
        // recovered slice alone is not a continuous prefix. Reopen a fresh
        // window from page 1: resetting the infinite query drops every
        // cached page and page-param with it, and page 1 refetches under
        // the new revision instead of stranding the cursor past it.
        setRetryPages({})
        setRetryError(null)
        updateParams({ page: 1 })
        await queryClient.cancelQueries({ queryKey: retryQueryKey, exact: true })
        await queryClient.resetQueries({ queryKey: retryQueryKey, exact: true })
        return
      }
      const mergedRetryGroups = (rebuildFromRevision || replacePageSlice)
        ? replaceRetryPageGroups(live.page?.groups ?? [], result.groups)
        : mergeRetryPageGroups(live.page?.groups ?? [], result.groups)
      setRetryPages((current) => {
        const next = { ...current }
        for (const mergedGroup of mergedRetryGroups) {
          next[`${mergedGroup.domain}:${retryPage}`] = {
            group: mergedGroup,
            revision: expectedRevision,
            quotedRevision: retryRevision,
            pageRequestId: retryPageRequestId,
          }
        }
        return next
      })
      // The API only counts healthy domains, so a recovered domain can turn a
      // collapsed totalPages back into additional pages. Fold the recovered total
      // into the infinite cache so hasNextPage reflects the real result window.
      const pageSize = searchParams.pageSize ?? PAGE_SIZE
      queryClient.setQueryData<InfiniteData<GlobalSearchResult>>(
        retryQueryKey,
        (current) => {
          if (!current) return current
          const pagesWithTotals = current.pages.map((loaded) => {
            if (rebuildFromRevision) {
              // First complete revision on page 1: rebuilt page 1 is the
              // whole continuous prefix; partial later slices are dropped.
              if (loaded.page !== retryPage) return null
              const groups = replaceRetryPageGroups(loaded.groups, result.groups)
              return {
                ...loaded,
                groups,
                items: groups.flatMap((item) => item.items),
                totalCount: groups.reduce((sum, item) => sum + item.totalCount, 0),
              }
            }
            if (loaded.page !== retryPage) return loaded
            const groups = replacePageSlice
              ? replaceRetryPageGroups(loaded.groups, result.groups)
              : mergeRetryPageGroups(loaded.groups, result.groups)
            return {
              ...loaded,
              groups,
              items: groups.flatMap((item) => item.items),
              totalCount: groups.reduce((sum, item) => sum + item.totalCount, 0),
            }
          }).filter((loaded) => loaded !== null)
          const totalCount = Math.max(
            ...pagesWithTotals.map((loaded) => loaded.totalCount),
            0,
          )
          const totalPages = totalCount === 0 ? 0 : Math.ceil(totalCount / pageSize)
          return {
            ...current,
            pages: pagesWithTotals.map((loaded) => ({
              ...loaded,
              totalPages,
              ...(expectedRevision
                ? { resultSetRevision: expectedRevision }
                : {}),
            })),
          }
        },
      )
    } catch (error) {
      if (controller.signal.aborted || generation !== retryGeneration.current) return
      const detail = errorDetails(error)
      if (isExpiredResultSetError(error)) {
        if (!readLiveRetryState().current) return
        setManualSnapshotConflict({
          ...detail,
          revision: retryRevision,
          page: retryPage,
          pageRequestId: retryPageRequestId,
        })
        return
      }
      if (retryPageRequestId === null || !readLiveRetryState().current) return
      setRetryError({
        domain,
        message: [
          detail.code ? `${detail.message}（${detail.code}）` : detail.message,
          detail.correlationId ? `关联编号 ${detail.correlationId}` : null,
        ].filter(Boolean).join(' · '),
        page: retryPage,
        pageRequestId: retryPageRequestId,
        revision: retryPageRevision,
      })
    } finally {
      if (retryAbort.current === controller) retryAbort.current = null
      if (generation === retryGeneration.current) setRetryDomain(null)
    }
  }

  async function reloadAfterSnapshotConflict() {
    if (snapshotReloadingRef.current) return
    snapshotReloadingRef.current = true
    setSnapshotReloading(true)
    const generation = retryGeneration.current
    const queryKey = searchKeys.global(
      identity.ownerId,
      identity.serverBinding,
      searchParams,
      searchSource,
    )
    retryAbort.current?.abort()
    try {
      // A changed snapshot invalidates every loaded page; reopen from page 1 so
      // the new revision and first-page identities are the only visible result.
      updateParams({ page: 1 })
      setRetryPages({})
      setRetryError(null)
      setRetryDomain(null)
      setManualSnapshotConflict(null)
      await queryClient.cancelQueries({ queryKey, exact: true })
      await queryClient.resetQueries({ queryKey, exact: true })
    } finally {
      if (generation === retryGeneration.current) {
        snapshotReloadingRef.current = false
        setSnapshotReloading(false)
      }
    }
  }

  const visibleGroups = groups.filter((group) =>
    group.items.length > 0 || group.failure || group.totalCount > 0)
  const effectiveTotal = groups.reduce((sum, group) => sum + group.totalCount, 0)
  const effectivePages = effectiveTotal === 0
    ? 0
    : Math.max(1, Math.ceil(effectiveTotal / PAGE_SIZE))
  const lastLoadedPage = pages.at(-1)?.page ?? 1
  const noteFieldsContextValue = noteFields === undefined ? undefined : noteFields.join(',')
  const resultContext = useMemo<NoteSearchContext>(() => ({
    query,
    scope,
    match,
    sort,
    lastLoadedPage: Math.max(1, lastLoadedPage),
    noteFields: noteFieldsContextValue,
  }), [lastLoadedPage, match, noteFieldsContextValue, query, scope, sort])
  const hasAnyResults = groups.some((group) => group.items.length > 0 || group.totalCount > 0)
  const allFailed = query.length > 0 && !search.isPending && !search.isError &&
    groups.length > 0 && groups.every((group) => group.failure) && !hasAnyResults
  const globalError = !search.data && search.isError ? errorDetails(search.error) : null
  const appendError = search.isFetchNextPageError ? errorDetails(search.error) : null
  const snapshotConflict = search.isFetchNextPageError && search.data !== undefined &&
    isExpiredResultSetError(search.error)
      ? errorDetails(search.error)
      : null
  const manualConflictPage = manualSnapshotConflict
    ? pages.find((loaded) => loaded.page === manualSnapshotConflict.page)
    : undefined
  const manualConflict = manualSnapshotConflict &&
    manualSnapshotConflict.revision === latestResultRevision &&
    manualConflictPage !== undefined &&
    (manualSnapshotConflict.pageRequestId === null ||
      manualConflictPage.clientPageRequestId === manualSnapshotConflict.pageRequestId)
      ? manualSnapshotConflict
      : null
  // A loaded page can also carry the expiry as a per-domain group failure
  // (deep-link restore of an intermediate page). Promote it to the same
  // snapshot-conflict alert so the user reloads from page 1 instead of
  // seeing an ordinary domain failure with a dead retry affordance.
  const expiredGroupConflict = useMemo(() => {
    for (const page of pages) {
      for (const group of page.groups) {
        if (!isExpiredGroupFailure(group.failure)) continue
        return {
          message: group.failure!.message,
          code: group.failure!.code,
          status: null,
          correlationId: group.failure!.correlationId,
        }
      }
    }
    return null
  }, [pages])
  const visibleSnapshotConflict = snapshotConflict ?? manualConflict ?? expiredGroupConflict
  const loadedCount = groups.reduce((sum, group) => sum + group.items.length, 0)
  const scrollWindow = useMemo<SearchWindowIdentity>(() => ({
    ownerId: identity.ownerId,
    serverBinding: identity.serverBinding,
    query,
    scope,
    match,
    sort,
    noteFields: noteFieldsKey,
  }), [identity.ownerId, identity.serverBinding, match, noteFieldsKey, query, scope, sort])
  const scrollKey = useMemo(() => query ? searchWindowKey(scrollWindow) : '', [query, scrollWindow])
  const loadedCountRef = useRef(loadedCount)
  const scrollTopRef = useRef(0)
  const activeKeyRef = useRef('')
  const restorePendingRef = useRef(false)
  // 待恢复的位置快照；拿到结果并渲染到保存时的条数后应用一次，之后交给用户滚动。
  const [pendingRestore, setPendingRestore] =
    useState<{ loaded: number; top: number; anchor: string | null } | null>(null)

  useLayoutEffect(() => {
    loadedCountRef.current = loadedCount
  }, [loadedCount])
  useLayoutEffect(() => {
    activeKeyRef.current = scrollKey
  }, [scrollKey])

  useEffect(() => {
    returnedAnchorRef.current = null
    returnedAnchorFocusHandledRef.current = false
    restorePendingRef.current = false
    setReturnedAnchor(null)
    setPendingRestore(null)
    scrollTopRef.current = 0
    if (!scrollKey) return
    let storage: Storage
    try {
      storage = window.sessionStorage
    } catch {
      return
    }
    const snapshot = readSearchScroll(storage, scrollKey)
    if (!snapshot) return
    restorePendingRef.current = true
    returnedAnchorRef.current = snapshot.anchor
    setReturnedAnchor(snapshot.anchor)
    setPendingRestore({ loaded: snapshot.loaded, top: snapshot.top, anchor: snapshot.anchor })
  }, [scrollKey])

  // 只有结果渲染到「返回前已加载的数量」之后才把滚动位置放回去，
  // 否则更深的结果还没出现，容器上限会把 scrollTop 截短。
  useEffect(() => {
    if (!pendingRestore || search.isPending) return
    // 结果被删减时（页数变少）用当前可显示的范围恢复，不能一直干等。
    if (loadedCount < pendingRestore.loaded && (search.hasNextPage || search.isFetchingNextPage)) return
    if (scrollTopRef.current > 0) return
    const revealAnchor = () => {
      const anchor = returnedAnchorRef.current
      if (!anchor) return
      const node = listRef.current ? findAnchorNode(listRef.current, anchor) : null
      if (!node) return
      const scroller = listRef.current
      if (!scroller) return
      const nodeBox = node.getBoundingClientRect()
      const listBox = scroller.getBoundingClientRect()
      if (nodeBox.top >= listBox.top && nodeBox.bottom <= listBox.bottom) return
      node.scrollIntoView?.({ block: 'nearest' })
    }
    const apply = () => {
      const element = listRef.current
      if (!element) return
      element.scrollTop = pendingRestore.top
      scrollTopRef.current = element.scrollTop
      restorePendingRef.current = false
      setPendingRestore(null)
      revealAnchor()
    }
    const frame = window.requestAnimationFrame
      ? window.requestAnimationFrame(apply)
      : window.setTimeout(apply, 0)
    return () => {
      if (window.cancelAnimationFrame) window.cancelAnimationFrame(frame)
      else window.clearTimeout(frame)
    }
  }, [loadedCount, pendingRestore, search.hasNextPage, search.isFetchingNextPage, search.isPending])

  // Cached results may still contain the old anchor while the return refetch is
  // in flight. Decide focus only after that refetch settles, otherwise focus is
  // skipped before the disappeared hit is removed from the visible result set.
  useEffect(() => {
    if (!returnedAnchor ||
        returnedAnchorFocusHandledRef.current ||
        search.isPending ||
        search.isFetching ||
        search.isFetchingNextPage) {
      return
    }
    const element = listRef.current
    if (!element) return
    returnedAnchorFocusHandledRef.current = true
    if (!findAnchorNode(element, returnedAnchor)) {
      searchInputRef.current?.focus()
    }
  }, [
    loadedCount,
    returnedAnchor,
    search.isFetching,
    search.isFetchingNextPage,
    search.isPending,
  ])

  const rememberScroll = useCallback((anchor?: string | null) => {
    if (!scrollKey) return
    const element = listRef.current
    const top = element ? element.scrollTop : scrollTopRef.current
    if (element) scrollTopRef.current = top
    const identityAnchor = anchor === undefined ? returnedAnchorRef.current : anchor
    if (identityAnchor !== undefined) returnedAnchorRef.current = identityAnchor
    let storage: Storage
    try {
      storage = window.sessionStorage
    } catch {
      return
    }
    writeSearchScroll(storage, scrollKey, {
      loaded: loadedCountRef.current,
      top,
      anchor: returnedAnchorRef.current,
    })
  }, [scrollKey])
  useLayoutEffect(() => {
    saveScrollRef.current = () => rememberScroll()
  }, [rememberScroll])

  // 离开搜索页（打开来源、返回键、切页签）时保存当前浏览位置；
  // 返回时同一查询窗口会在结果恢复后重新落到这里。
  // 换查询窗口不在这里写：updateParams 已用旧窗口的条数保存过，
  // 此刻按新窗口的空白结果重写会把旧位置清掉。
  // 结果还没渲染出来时也不写：开发态 StrictMode 会立即卸载重挂一次，
  // 那时按 0 条/0 位移落盘会抹掉正要恢复的位置。
  useEffect(() => {
    if (!scrollKey) return
    const key = scrollKey
    return () => {
      if (activeKeyRef.current !== key) return
      if (restorePendingRef.current) return
      if (loadedCountRef.current === 0 && scrollTopRef.current === 0) return
      rememberScroll()
    }
  }, [rememberScroll, scrollKey])

  return (
    <div className="flex h-full min-h-0 flex-col" data-search-source={searchSource}>
      <PageHeader
        title="全局搜索"
        subtitle="统一搜索任务、日程和笔记；文件搜索仍使用文件页的独立入口。"
      />

      <Card className="p-3">
        <form onSubmit={submit} className="flex flex-wrap items-center gap-2">
          <div className="relative min-w-[220px] flex-1">
            <Search className="pointer-events-none absolute top-2.5 left-2.5 size-4 text-text-4" aria-hidden />
            <Input
              aria-label="全局搜索关键词"
              ref={searchInputRef}
              value={input}
              maxLength={MAX_QUERY_LENGTH}
              onChange={(event) => setInput(event.target.value)}
              placeholder="搜索任务、日程和笔记… 多个关键词用空格分隔"
              className="pl-9"
            />
          </div>
          <Button type="submit" variant="primary">搜索</Button>
        </form>
        <div className="mt-3 flex flex-wrap items-center gap-x-4 gap-y-2">
          <div className="flex flex-wrap items-center gap-1.5" aria-label="搜索范围">
            <span className="text-xs text-text-4">范围</span>
            {SCOPE_OPTIONS.map((option) => (
              <Chip
                key={option.value}
                active={scope === option.value}
                onClick={() => updateParams({ scope: option.value })}
              >
                {option.label}
              </Chip>
            ))}
          </div>
          {(scope === 'all' || scope === 'note') && (
            <div className="flex flex-wrap items-center gap-1.5" aria-label="笔记内容范围">
              <span className="text-xs text-text-4">笔记内容</span>
              {NOTE_FIELD_OPTIONS.map((option) => (
                <Chip
                  key={option.value}
                  active={selectedNoteFields.includes(option.value)}
                  onClick={() => toggleNoteField(option.value)}
                >
                  {option.label}
                </Chip>
              ))}
              <Button
                size="sm"
                variant="ghost"
                onClick={() => updateParams({ noteFields: ALL_NOTE_FIELDS })}
              >
                全选
              </Button>
            </div>
          )}
          <div className="flex flex-wrap items-center gap-1.5" aria-label="匹配方式">
            <span className="text-xs text-text-4">匹配</span>
            {MATCH_OPTIONS.map((option) => (
              <Chip
                key={option.value}
                active={match === option.value}
                onClick={() => updateParams({ match: option.value })}
              >
                {option.label}
              </Chip>
            ))}
          </div>
          <div className="flex flex-wrap items-center gap-1.5" aria-label="排序方式">
            <span className="text-xs text-text-4">排序</span>
            {SORT_OPTIONS.map((option) => (
              <Chip
                key={option.value}
                active={sort === option.value}
                onClick={() => updateParams({ sort: option.value })}
              >
                {option.label}
              </Chip>
            ))}
          </div>
        </div>
        <p className="mt-2 text-xs text-text-4">
          默认全部包含；最多 {MAX_QUERY_LENGTH} 个字符、10 个关键词。
        </p>
      </Card>

      <div
        ref={listRef}
        data-search-results-scroller
        className="mt-4 min-h-0 flex-1 overflow-y-auto pr-1"
        onScroll={(event) => {
          scrollTopRef.current = event.currentTarget.scrollTop
        }}
      >
        {query && offlineMode && (
          <div className="mb-3">
            <InlineAlert
              tone="warn"
              title={offline ? '已断网 · 仅搜索本机缓存' : '云端搜索失败 · 仅显示本机缓存'}
            >
              <div className="space-y-1">
                <div>
                  本机已读取 {offlineMeta?.cachedNotes ?? 0} 篇笔记
                  {offlineMeta && offlineMeta.pendingNotes > 0
                    ? `，其中 ${offlineMeta.pendingNotes} 篇含本机待同步改动`
                    : ''}。
                </div>
                {offlineMeta?.diagnosticId && (
                  <div className="text-xs text-text-3">
                    云端请求失败，已显示本机缓存；关联编号{' '}
                    <span className="mono break-all">{offlineMeta.diagnosticId}</span>
                    <DiagnosticHint id={offlineMeta.diagnosticId} />
                  </div>
                )}
                <div className="text-xs text-text-3">
                  只搜索当前账号和服务器在本机实际读取过的标题、正文、整理产物和已读转写；未读取的转写或图片文字不会伪装成云端无匹配。
                  {scope === 'all' || scope === 'task' || scope === 'event'
                    ? ' 任务和日程需要联网，本机缓存只覆盖笔记。'
                    : ''}
                </div>
                <Button size="sm" variant="secondary" onClick={() => {
                  setOffline(false)
                  void search.refetch()
                }}>
                  <RefreshCw className="size-3.5" aria-hidden /> 重试联网
                </Button>
              </div>
            </InlineAlert>
          </div>
        )}
        {!query ? (
          <EmptyState
            title="输入关键词开始搜索"
            description="任务、日程和笔记会按领域分组显示；点击结果可直接打开对应对象。"
          />
        ) : search.isPending ? (
          <div className="space-y-3" aria-label="搜索中">
            {[0, 1, 2].map((index) => <Skeleton key={index} className="h-24 w-full" />)}
          </div>
        ) : globalError ? (
          <InlineAlert tone="crit">
            <div className="space-y-2">
              <div>{globalError.message}</div>
              <div className="text-xs text-text-3">
                {globalError.code ? `错误码 ${globalError.code}` : '未收到可解析的业务错误码'}
                {globalError.correlationId
                  ? ` · 关联编号 ${globalError.correlationId}`
                  : ''}
                <DiagnosticHint id={globalError.correlationId} />
              </div>
              <Button size="sm" variant="secondary" onClick={() => void search.refetch()}>
                <RefreshCw className="size-3.5" aria-hidden /> 重试查询
              </Button>
            </div>
          </InlineAlert>
        ) : allFailed ? (
          <div className="space-y-3">
            <InlineAlert tone="crit">所有领域暂时不可用；可分别重试，其他领域结果不会被清空。</InlineAlert>
            {visibleSnapshotConflict && (
              <SnapshotConflictAlert
                conflict={visibleSnapshotConflict}
                reloading={snapshotReloading}
                onReload={() => void reloadAfterSnapshotConflict()}
              />
            )}
            {groups.map((group) => (
              <SearchGroupSection
                key={group.domain}
                group={group}
                context={resultContext}
                retryBusy={retryDomain === group.domain}
                retryError={visibleRetryError?.domain === group.domain
                  ? visibleRetryError.message
                  : null}
                retryBlocked={Boolean(visibleSnapshotConflict)}
                suppressFailureAlert={isExpiredGroupFailure(group.failure)}
                returnedAnchor={returnedAnchor}
                onActivateResult={(item) => {
                  rememberScroll(resultAnchor(item))
                }}
                onRetry={() => void retry(group.domain)}
              />
            ))}
          </div>
        ) : visibleGroups.length === 0 && (scope === 'note' || scope === 'all') &&
            noteFields !== undefined && noteFields.length === 0 ? (
          <EmptyState
            title="笔记内容范围为空"
            description="当前显式没有选择任何笔记内容，因此不会回退成全选。请选择至少一类笔记内容后再搜索。"
          />
        ) : visibleGroups.length === 0 && offlineMode ? (
          <EmptyState
            title={offlineMeta && offlineMeta.cachedNotes > 0
              ? '本机缓存没有匹配内容'
              : '本机还没有可搜索的笔记缓存'}
            description={scope === 'task' || scope === 'event'
              ? '这不是云端无匹配：断网时任务和日程不能检索，本机缓存只覆盖已经读取过的笔记。'
              : '这不是云端无匹配：断网时只搜索当前账号和服务器在本机实际读取过的笔记；未读取的转写或图片文字不会出现在这里。'}
          />
        ) : visibleGroups.length === 0 ? (
          <EmptyState
            title="没有找到匹配内容"
            description="尝试减少关键词、切换为“任一包含”，或扩大搜索范围。"
          />
        ) : (
          <div className="space-y-5">
            {visibleGroups.map((group) => (
              <SearchGroupSection
                key={group.domain}
                group={group}
                context={resultContext}
                retryBusy={retryDomain === group.domain}
                retryError={visibleRetryError?.domain === group.domain
                  ? visibleRetryError.message
                  : null}
                retryBlocked={Boolean(visibleSnapshotConflict)}
                suppressFailureAlert={isExpiredGroupFailure(group.failure)}
                returnedAnchor={returnedAnchor}
                onActivateResult={(item) => {
                  rememberScroll(resultAnchor(item))
                }}
                onRetry={() => void retry(group.domain)}
              />
            ))}
            {visibleSnapshotConflict && (
              <SnapshotConflictAlert
                conflict={visibleSnapshotConflict}
                reloading={snapshotReloading}
                onReload={() => void reloadAfterSnapshotConflict()}
              />
            )}
            {appendError && !visibleSnapshotConflict && !pagingHeld && (
              <InlineAlert tone="crit">
                <div className="flex flex-wrap items-center gap-2">
                  <div className="min-w-0 flex-1">
                    <div>{appendError.message}</div>
                    <div className="text-xs text-text-3">
                      {appendError.code ? `错误码 ${appendError.code}` : '未收到可解析的业务错误码'}
                      {appendError.correlationId ? ` · 关联编号 ${appendError.correlationId}` : ''}
                      <DiagnosticHint id={appendError.correlationId} />
                      {' · 已加载结果仍保留'}
                    </div>
                  </div>
                  <Button size="sm" variant="secondary" onClick={loadMore}>
                    <RefreshCw className="size-3.5" aria-hidden /> 重试加载
                  </Button>
                </div>
              </InlineAlert>
            )}
            {!appendError && !visibleSnapshotConflict && !pagingHeld && search.hasNextPage && (
              <div className="flex justify-center border-t border-divider pt-3">
                <Button
                  size="sm"
                  variant="secondary"
                  loading={search.isFetchingNextPage}
                  onClick={loadMore}
                >
                  加载更多搜索结果
                </Button>
              </div>
            )}
          </div>
        )}
      </div>

      {query && !search.isPending && !globalError && effectivePages > 0 && (
        <div className="mt-3 flex flex-wrap items-center justify-end gap-2 border-t border-divider pt-3">
          <span className="tnum text-xs text-text-3">
            已加载 {loadedCount} / {effectiveTotal} 条
          </span>
        </div>
      )}
    </div>
  )
}
