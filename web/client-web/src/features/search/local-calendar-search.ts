import { STORAGE_KEYS, getString, setString } from '@/lib/storage'
import type { EventResponse, TaskBook, TaskChecklistItem, TaskResponse } from '@/features/calendar/types'
import { formatDurationC } from '@/lib/datetime'
import { noteSearchTerms } from './note-result-target'
import type {
  GlobalSearchParams,
  SearchDomain,
  SearchFieldLocation,
  SearchGroup,
  SearchResult,
} from './types'

export interface LocalCalendarSearchScope {
  ownerId: string
  serverBinding: string
}

interface CachedTask {
  id: string
  title: string
  description: string | null
  taskBookId: string | null
  due: string | null
  dtStart: string | null
  plannedEnd: string | null
  estimatedDuration: string | null
  minimumSegment: string | null
  createdAt: string | null
  updatedAt: string | null
  checklistItems: Array<Pick<TaskChecklistItem, 'id' | 'title' | 'sortOrder' | 'isDone'>> | null
}

interface CachedEvent {
  id: string
  title: string
  description: string | null
  location: string | null
  dtStart: string
  dtEnd: string
  rRule: string | null
  recurrenceId: string | null
  seriesMasterId: string | null
  isSeriesMaster: boolean
  isException: boolean
  isOnlineMeeting: boolean
  attendees: Array<{ name: string | null }>
  onlineMeetingProvider: string | null
  createdAt: string | null
  updatedAt: string | null
}

interface CachedEventWindow {
  key: string
  fetchedAt: string
  items: CachedEvent[]
}

interface StoredCalendarSearchCache {
  schemaVersion: 1
  ownerId: string
  serverBinding: string
  hasTaskSnapshot: boolean
  hasEventSnapshot: boolean
  taskBooks: Array<{ id: string; name: string }>
  tasks: CachedTask[]
  eventWindows: CachedEventWindow[]
}

const MAX_TASKS = 250
const MAX_TASK_BOOKS = 100
const MAX_EVENT_WINDOWS = 4
const MAX_EVENTS_PER_WINDOW = 250
const MAX_DESCRIPTION_LENGTH = 3_000
const MAX_CHECKLIST_ITEMS = 30
const MAX_CHECKLIST_TITLE_LENGTH = 300
const EMPTY_CACHE: Omit<StoredCalendarSearchCache, 'ownerId' | 'serverBinding'> = {
  schemaVersion: 1,
  hasTaskSnapshot: false,
  hasEventSnapshot: false,
  taskBooks: [],
  tasks: [],
  eventWindows: [],
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return Boolean(value) && typeof value === 'object' && !Array.isArray(value)
}

function cacheStorageKey(scope: LocalCalendarSearchScope): string | null {
  if (!scope.ownerId.trim() || !scope.serverBinding.trim()) return null
  return [
    STORAGE_KEYS.globalSearchCalendarCachePrefix,
    encodeURIComponent(scope.ownerId),
    encodeURIComponent(scope.serverBinding),
  ].join('/')
}

function boundedString(value: unknown, maximum: number): string | null {
  return typeof value === 'string' ? value.slice(0, maximum) : null
}

function normalizeTask(value: unknown): CachedTask | null {
  if (!isRecord(value) || typeof value.id !== 'string' || !value.id ||
      typeof value.title !== 'string') return null
  const checklist = Array.isArray(value.checklistItems)
    ? value.checklistItems.flatMap((raw) => {
      if (!isRecord(raw) || typeof raw.id !== 'string' || typeof raw.title !== 'string') return []
      return [{
        id: raw.id,
        title: raw.title.slice(0, MAX_CHECKLIST_TITLE_LENGTH),
        sortOrder: typeof raw.sortOrder === 'number' && Number.isFinite(raw.sortOrder)
          ? raw.sortOrder
          : 0,
        isDone: raw.isDone === true,
      }]
    }).slice(0, MAX_CHECKLIST_ITEMS)
    : null
  return {
    id: value.id,
    title: value.title.slice(0, 500),
    description: boundedString(value.description, MAX_DESCRIPTION_LENGTH),
    taskBookId: boundedString(value.taskBookId, 100),
    due: boundedString(value.due, 80),
    dtStart: boundedString(value.dtStart, 80),
    plannedEnd: boundedString(value.plannedEnd, 80),
    estimatedDuration: boundedString(value.estimatedDuration, 80),
    minimumSegment: boundedString(value.minimumSegment, 80),
    createdAt: boundedString(value.createdAt, 80),
    updatedAt: boundedString(value.updatedAt, 80),
    checklistItems: checklist,
  }
}

function normalizeEvent(value: unknown): CachedEvent | null {
  if (!isRecord(value) || typeof value.id !== 'string' || !value.id ||
      typeof value.title !== 'string' || typeof value.dtStart !== 'string' ||
      typeof value.dtEnd !== 'string') return null
  const attendees = Array.isArray(value.attendees)
    ? value.attendees.flatMap((raw) => isRecord(raw) && typeof raw.name === 'string'
      ? [{ name: raw.name.slice(0, 255) }]
      : []).slice(0, 100)
    : []
  return {
    id: value.id,
    title: value.title.slice(0, 500),
    description: boundedString(value.description, MAX_DESCRIPTION_LENGTH),
    location: boundedString(value.location, 500),
    dtStart: value.dtStart.slice(0, 80),
    dtEnd: value.dtEnd.slice(0, 80),
    rRule: boundedString(value.rRule ?? value.rrule, 2_000),
    recurrenceId: boundedString(value.recurrenceId, 255),
    seriesMasterId: boundedString(value.seriesMasterId, 100),
    isSeriesMaster: value.isSeriesMaster === true,
    isException: value.isException === true,
    isOnlineMeeting: value.isOnlineMeeting === true,
    attendees,
    onlineMeetingProvider: boundedString(value.onlineMeetingProvider, 255),
    createdAt: boundedString(value.createdAt, 80),
    updatedAt: boundedString(value.updatedAt, 80),
  }
}

function readCache(scope: LocalCalendarSearchScope): StoredCalendarSearchCache {
  const key = cacheStorageKey(scope)
  if (!key) return { ...EMPTY_CACHE, ownerId: scope.ownerId, serverBinding: scope.serverBinding }
  try {
    const raw = getString(key)
    const parsed: unknown = raw ? JSON.parse(raw) : null
    if (!isRecord(parsed) || parsed.schemaVersion !== 1 ||
        parsed.ownerId !== scope.ownerId || parsed.serverBinding !== scope.serverBinding) {
      return { ...EMPTY_CACHE, ownerId: scope.ownerId, serverBinding: scope.serverBinding }
    }
    const taskBooks = Array.isArray(parsed.taskBooks)
      ? parsed.taskBooks.flatMap((item) => isRecord(item) &&
        typeof item.id === 'string' && typeof item.name === 'string'
        ? [{ id: item.id, name: item.name.slice(0, 500) }] : []).slice(0, MAX_TASK_BOOKS)
      : []
    const tasks = Array.isArray(parsed.tasks)
      ? parsed.tasks.map(normalizeTask).filter((item): item is CachedTask => item !== null).slice(0, MAX_TASKS)
      : []
    const eventWindows = Array.isArray(parsed.eventWindows)
      ? parsed.eventWindows.flatMap((item) => {
        if (!isRecord(item) || typeof item.key !== 'string' || typeof item.fetchedAt !== 'string' ||
            !Array.isArray(item.items)) return []
        return [{
          key: item.key,
          fetchedAt: item.fetchedAt,
          items: item.items.map(normalizeEvent)
            .filter((event): event is CachedEvent => event !== null)
            .slice(0, MAX_EVENTS_PER_WINDOW),
        }]
      }).slice(0, MAX_EVENT_WINDOWS)
      : []
    return {
      schemaVersion: 1,
      ownerId: scope.ownerId,
      serverBinding: scope.serverBinding,
      hasTaskSnapshot: parsed.hasTaskSnapshot === true,
      hasEventSnapshot: parsed.hasEventSnapshot === true,
      taskBooks,
      tasks,
      eventWindows,
    }
  } catch {
    return { ...EMPTY_CACHE, ownerId: scope.ownerId, serverBinding: scope.serverBinding }
  }
}

function writeCache(cache: StoredCalendarSearchCache): boolean {
  const key = cacheStorageKey(cache)
  if (!key) return false
  try {
    setString(key, JSON.stringify(cache))
    return true
  } catch {
    return false
  }
}

function toCachedTask(task: TaskResponse): CachedTask | null {
  return normalizeTask(task)
}

function toCachedEvent(event: EventResponse): CachedEvent | null {
  return normalizeEvent(event)
}

/** Store one complete, successfully loaded task list as this identity's latest server snapshot. */
export function replaceCachedTasks(scope: LocalCalendarSearchScope, tasks: readonly TaskResponse[]): boolean {
  const cache = readCache(scope)
  const previous = new Map(cache.tasks.map((task) => [task.id, task]))
  cache.tasks = tasks.flatMap((response) => {
    const task = toCachedTask(response)
    if (!task) return []
    if (task.checklistItems === null)
      task.checklistItems = previous.get(task.id)?.checklistItems ?? []
    return [task]
  }).slice(0, MAX_TASKS)
  cache.hasTaskSnapshot = true
  return writeCache(cache)
}

/** Merge a successful page or detail read into the task cache without losing other loaded tasks. */
export function cacheTasks(scope: LocalCalendarSearchScope, tasks: readonly TaskResponse[]): boolean {
  const cache = readCache(scope)
  const byId = new Map(cache.tasks.map((task) => [task.id, task]))
  for (const task of tasks) {
    const next = toCachedTask(task)
    if (!next) continue
    if (next.checklistItems === null)
      next.checklistItems = byId.get(next.id)?.checklistItems ?? []
    byId.set(next.id, next)
  }
  cache.tasks = [...byId.values()].slice(-MAX_TASKS)
  cache.hasTaskSnapshot ||= tasks.length > 0
  return writeCache(cache)
}

/** Remove successfully deleted tasks from every cached result in this identity. */
export function removeCachedTasks(scope: LocalCalendarSearchScope, taskIds: readonly string[]): boolean {
  if (taskIds.length === 0) return true
  const cache = readCache(scope)
  const removed = new Set(taskIds)
  cache.tasks = cache.tasks.filter((task) => !removed.has(task.id))
  return writeCache(cache)
}

export function cacheTaskBooks(scope: LocalCalendarSearchScope, taskBooks: readonly TaskBook[]): boolean {
  const cache = readCache(scope)
  cache.taskBooks = taskBooks.map((book) => ({ id: book.id, name: book.name }))
    .slice(0, MAX_TASK_BOOKS)
  return writeCache(cache)
}

export function cacheTaskChecklist(
  scope: LocalCalendarSearchScope,
  taskId: string,
  checklist: readonly TaskChecklistItem[],
): boolean {
  const cache = readCache(scope)
  const task = cache.tasks.find((item) => item.id === taskId)
  if (!task) return false
  task.checklistItems = checklist.map((item) => ({
    id: item.id,
    title: item.title.slice(0, MAX_CHECKLIST_TITLE_LENGTH),
    sortOrder: item.sortOrder,
    isDone: item.isDone,
  })).slice(0, MAX_CHECKLIST_ITEMS)
  return writeCache(cache)
}

/** Keep one changed checklist item searchable after an acknowledged write. */
export function cacheTaskChecklistItem(
  scope: LocalCalendarSearchScope,
  taskId: string,
  item: TaskChecklistItem,
): boolean {
  const cache = readCache(scope)
  const task = cache.tasks.find((candidate) => candidate.id === taskId)
  if (!task) return false
  const items = task.checklistItems ?? []
  task.checklistItems = [...items.filter((candidate) => candidate.id !== item.id), {
    id: item.id,
    title: item.title.slice(0, MAX_CHECKLIST_TITLE_LENGTH),
    sortOrder: item.sortOrder,
    isDone: item.isDone,
  }].slice(0, MAX_CHECKLIST_ITEMS)
  task.updatedAt = null
  return writeCache(cache)
}

export function removeCachedTaskChecklistItem(
  scope: LocalCalendarSearchScope,
  taskId: string,
  itemId: string,
): boolean {
  const cache = readCache(scope)
  const task = cache.tasks.find((candidate) => candidate.id === taskId)
  if (!task?.checklistItems) return false
  task.checklistItems = task.checklistItems.filter((item) => item.id !== itemId)
  task.updatedAt = null
  return writeCache(cache)
}

/** Replace one successfully fetched calendar window, including removals from that window. */
export function replaceCachedEventWindow(
  scope: LocalCalendarSearchScope,
  windowKey: string,
  events: readonly EventResponse[],
): boolean {
  const cache = readCache(scope)
  const window: CachedEventWindow = {
    key: windowKey,
    fetchedAt: new Date().toISOString(),
    items: events.map(toCachedEvent).filter((event): event is CachedEvent => event !== null)
      .slice(0, MAX_EVENTS_PER_WINDOW),
  }
  cache.eventWindows = [window, ...cache.eventWindows.filter((item) => item.key !== windowKey)]
    .slice(0, MAX_EVENT_WINDOWS)
  cache.hasEventSnapshot = true
  return writeCache(cache)
}

/** Merge a successfully read event detail or page into a small partial-cache window. */
export function cacheEvents(scope: LocalCalendarSearchScope, events: readonly EventResponse[]): boolean {
  const cache = readCache(scope)
  const existing = cache.eventWindows.find((window) => window.key === 'partial')
  const byId = new Map((existing?.items ?? []).map((event) => [eventIdentity(event), event]))
  for (const event of events) {
    const next = toCachedEvent(event)
    if (next) byId.set(eventIdentity(next), next)
  }
  const partial: CachedEventWindow = {
    key: 'partial',
    fetchedAt: new Date().toISOString(),
    items: [...byId.values()].slice(-MAX_EVENTS_PER_WINDOW),
  }
  cache.eventWindows = [partial, ...cache.eventWindows.filter((window) => window.key !== 'partial')]
    .slice(0, MAX_EVENT_WINDOWS)
  cache.hasEventSnapshot = true
  return writeCache(cache)
}

/** Remove a successfully deleted occurrence or series from every cached calendar window. */
export function removeCachedEvents(
  scope: LocalCalendarSearchScope,
  input: {
    id: string
    scope?: { scope?: 'this' | 'series'; recurrenceId?: string; originalEventId?: string }
  },
): boolean {
  const cache = readCache(scope)
  const ids = new Set([input.id, input.scope?.originalEventId].filter((id): id is string => Boolean(id)))
  const occurrenceId = input.scope?.scope === 'this' ? input.scope.recurrenceId : undefined
  cache.eventWindows = cache.eventWindows.map((window) => ({
    ...window,
    items: window.items.filter((event) => {
      const belongsToTarget = ids.has(event.id) ||
        (event.seriesMasterId !== null && ids.has(event.seriesMasterId))
      if (!belongsToTarget) return true
      if (!occurrenceId) return false
      if (event.isSeriesMaster && event.dtStart === occurrenceId) return false
      return event.recurrenceId !== occurrenceId
    }),
  }))
  return writeCache(cache)
}

function eventId(event: CachedEvent): string {
  return event.seriesMasterId ?? event.id
}

function isRecurringEvent(event: CachedEvent): boolean {
  return event.isSeriesMaster || event.isException || Boolean(event.rRule || event.recurrenceId)
}

function eventIdentity(event: CachedEvent): string {
  return `${eventId(event)}|${event.recurrenceId ?? ''}`
}

function eventDocuments(cache: StoredCalendarSearchCache): CachedEvent[] {
  const byIdentity = new Map<string, { event: CachedEvent; fetchedAt: string }>()
  for (const window of cache.eventWindows) {
    for (const event of window.items) {
      const key = eventIdentity(event)
      const previous = byIdentity.get(key)
      if (!previous || window.fetchedAt > previous.fetchedAt) {
        byIdentity.set(key, { event, fetchedAt: window.fetchedAt })
      }
    }
  }
  return [...byIdentity.values()].map((entry) => entry.event)
}

function dateText(values: readonly (string | null)[]): string {
  const parts = new Set<string>()
  for (const value of values) {
    if (!value) continue
    const match = /^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})/.exec(value)
    if (!match) {
      parts.add(value)
      continue
    }
    const [, year, month, day, hour, minute] = match
    parts.add(`${year}-${month}-${day}`)
    parts.add(`${year}-${month}-${day} ${hour}:${minute}`)
    parts.add(`${year}年${Number(month)}月${Number(day)}日`)
  }
  return [...parts].join(' ')
}

function scheduleText(task: CachedTask): string {
  const durations = [task.estimatedDuration, task.minimumSegment].flatMap((value) =>
    value ? [value, formatDurationC(value)] : [],
  )
  return [dateText([task.dtStart, task.plannedEnd]), ...durations].filter(Boolean).join(' ')
}

function meetingProviderLabel(provider: string | null): string {
  switch (provider?.trim().toLowerCase()) {
    case 'teams': return 'Microsoft Teams'
    case 'zoom': return 'Zoom'
    case 'meet': return 'Google Meet'
    case 'other': return '在线会议'
    default: return ''
  }
}

function stripMarkup(text: string): string {
  return text
    .replace(/!\[[^\]]*\]\([^)]*\)/g, ' ')
    .replace(/\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/<[^>]*>/g, ' ')
    .replace(/[\#*_>`~]+/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
}

function excerpt(text: string, terms: readonly string[], maximum = 180): string {
  const plain = stripMarkup(text)
  if (!plain) return ''
  const positions = terms.map((term) => plain.toLowerCase().indexOf(term.toLowerCase()))
    .filter((position) => position >= 0)
  const first = positions.length ? Math.min(...positions) : 0
  const start = Math.max(0, first - Math.floor(maximum / 4))
  const end = Math.min(plain.length, start + maximum)
  const adjustedStart = end - start < maximum && start > 0 ? Math.max(0, end - maximum) : start
  return `${adjustedStart > 0 ? '…' : ''}${plain.slice(adjustedStart, end).trim()}${end < plain.length ? '…' : ''}`
}

function titleScore(title: string, term: string): number {
  if (title.trim().toLowerCase() === term.toLowerCase()) return 120
  if (title.toLowerCase().startsWith(term.toLowerCase())) return 90
  return 70
}

function toResult(
  domain: 'task' | 'event',
  id: string,
  title: string,
  url: string,
  fields: Array<{
    field: string
    label: string
    text: string
    score: number
    index?: number
    sourceId?: string
  }>,
  terms: readonly string[],
  params: GlobalSearchParams,
  updatedAt: string | null,
  createdAt: string | null,
  eventOccurrence?: SearchResult['eventOccurrence'],
): SearchResult | null {
  const matchedTerms = new Set<string>()
  const matched = fields.flatMap((field) => {
    const fieldTerms = terms.filter((term) => field.text.toLowerCase().includes(term.toLowerCase()))
    if (!fieldTerms.length) return []
    fieldTerms.forEach((term) => matchedTerms.add(term.toLowerCase()))
    return [{ ...field, fieldTerms }]
  })
  if (!matched.length || (params.match === 'all' && terms.some((term) => !matchedTerms.has(term.toLowerCase())))) {
    return null
  }
  let score = matched.reduce((sum, field) => sum + field.fieldTerms.reduce((points, term) =>
    points + (field.field === 'title' ? titleScore(field.text, term) : field.score), 0), 0)
  if (matched.some((field) => field.field === 'title')) score += 10_000
  const locations: SearchFieldLocation[] = matched.map((field) => ({
    field: field.field,
    label: field.label,
    ...(field.index === undefined ? {} : { index: field.index }),
    ...(field.sourceId === undefined ? {} : { sourceId: field.sourceId }),
    excerpt: excerpt(field.text, field.fieldTerms, 60),
  }))
  const snippetSource = matched.find((field) => field.field !== 'title') ?? matched[0]!
  const result: SearchResult = {
    moduleName: 'calendar',
    type: domain,
    id,
    title,
    snippet: excerpt(snippetSource.text, terms),
    url,
    domain,
    score,
    matchedFields: [...new Set(matched.map((field) => field.field))],
    fieldLocations: locations,
    eventOccurrence,
    sourceState: 'device_cache',
    updatedAt,
    createdAt,
  }
  return { ...result, sortKey: localSortKey(result, params.sort) }
}

function taskResults(cache: StoredCalendarSearchCache, terms: readonly string[], params: GlobalSearchParams): SearchResult[] {
  const taskBookNames = new Map(cache.taskBooks.map((book) => [book.id, book.name]))
  const items: SearchResult[] = []
  for (const task of cache.tasks) {
    const checklist = [...(task.checklistItems ?? [])]
      .sort((left, right) => left.sortOrder - right.sortOrder || left.id.localeCompare(right.id))
    const fields = [
      { field: 'title', label: '标题', text: task.title, score: 70 },
      { field: 'description', label: '描述', text: task.description ?? '', score: 35 },
      ...checklist.map((item, index) => ({
        field: 'checklist', label: '清单', text: item.title, score: 40, index: index + 1, sourceId: item.id,
      })),
      ...(task.taskBookId && taskBookNames.has(task.taskBookId)
        ? [{ field: 'taskBook', label: '任务本', text: taskBookNames.get(task.taskBookId)!, score: 45 }]
        : []),
      ...(task.due ? [{ field: 'due', label: '截止时间', text: dateText([task.due]), score: 25 }] : []),
      ...(task.dtStart || task.plannedEnd || task.estimatedDuration || task.minimumSegment
        ? [{ field: 'schedule', label: '安排', text: scheduleText(task), score: 30 }]
        : []),
    ]
    const item = toResult(
      'task', task.id, task.title, `/tasks?task=${encodeURIComponent(task.id)}`,
      fields, terms, params, task.updatedAt, task.createdAt,
    )
    if (item) items.push(item)
  }
  return items
}

function eventResults(cache: StoredCalendarSearchCache, terms: readonly string[], params: GlobalSearchParams): SearchResult[] {
  const items: SearchResult[] = []
  for (const event of eventDocuments(cache)) {
    const id = eventId(event)
    const recurring = isRecurringEvent(event)
    const recurrenceId = event.recurrenceId ?? (recurring ? event.dtStart : null)
    const occurrence = {
      eventId: id,
      recurrenceId,
      seriesMasterId: event.seriesMasterId ?? (recurring ? event.id : null),
      startsAt: event.dtStart,
    }
    const fields = [
      { field: 'title', label: '标题', text: event.title, score: 70 },
      { field: 'description', label: '描述', text: event.description ?? '', score: 35 },
      { field: 'location', label: '地点', text: event.location ?? '', score: 40 },
      {
        field: 'participants', label: '参与人',
        text: [...new Set(event.attendees.map((attendee) => attendee.name).filter(Boolean))].join(' '),
        score: 40,
      },
      ...(event.isOnlineMeeting && meetingProviderLabel(event.onlineMeetingProvider)
        ? [{ field: 'meetingLink', label: '会议链接', text: meetingProviderLabel(event.onlineMeetingProvider), score: 35 }]
        : []),
      ...(recurring
        ? [{ field: 'recurrence', label: '重复日程', text: dateText([event.dtStart]), score: 30 }]
        : []),
    ]
    const occurrenceQuery = recurrenceId
      ? `&occurrence=${encodeURIComponent(recurrenceId)}`
      : ''
    const item = toResult(
      'event', id, event.title, `/calendar?event=${encodeURIComponent(id)}${occurrenceQuery}`,
      fields, terms, params, event.updatedAt, event.createdAt, occurrence,
    )
    if (item) items.push(item)
  }
  return items
}

function compareIds(left: string, right: string): number {
  return left < right ? -1 : left > right ? 1 : 0
}

function hasTitleHit(item: SearchResult): boolean {
  return item.fieldLocations?.some((location) => location.field === 'title') ?? false
}

function compareResults(params: GlobalSearchParams, left: SearchResult, right: SearchResult): number {
  const leftEdited = Date.parse(left.updatedAt ?? '') || 0
  const rightEdited = Date.parse(right.updatedAt ?? '') || 0
  const leftCreated = Date.parse(left.createdAt ?? '') || 0
  const rightCreated = Date.parse(right.createdAt ?? '') || 0
  if (params.sort === 'recent_edited') {
    return rightEdited - leftEdited || rightCreated - leftCreated ||
      compareIds(left.domain, right.domain) || compareIds(left.type, right.type) ||
      compareIds(left.id, right.id) ||
      compareIds(left.eventOccurrence?.recurrenceId ?? '', right.eventOccurrence?.recurrenceId ?? '')
  }
  if (params.sort === 'recent_created') {
    return rightCreated - leftCreated || rightEdited - leftEdited ||
      compareIds(left.domain, right.domain) || compareIds(left.type, right.type) ||
      compareIds(left.id, right.id) ||
      compareIds(left.eventOccurrence?.recurrenceId ?? '', right.eventOccurrence?.recurrenceId ?? '')
  }
  return Number(hasTitleHit(right)) - Number(hasTitleHit(left)) ||
    rightEdited - leftEdited || (right.score ?? 0) - (left.score ?? 0) || rightCreated - leftCreated ||
    compareIds(left.domain, right.domain) || compareIds(left.type, right.type) ||
    compareIds(left.id, right.id) ||
    compareIds(left.eventOccurrence?.recurrenceId ?? '', right.eventOccurrence?.recurrenceId ?? '')
}

function optionTime(value: string | null | undefined): string {
  if (!value) return 'none'
  const timestamp = Date.parse(value)
  return Number.isFinite(timestamp) ? new Date(timestamp).toISOString() : 'none'
}

function localSortKey(item: SearchResult, sort: GlobalSearchParams['sort']): string {
  const primary = sort === 'recent_edited'
    ? `${optionTime(item.updatedAt)}|${optionTime(item.createdAt)}`
    : sort === 'recent_created'
      ? `${optionTime(item.createdAt)}|${optionTime(item.updatedAt)}`
      : `${hasTitleHit(item) ? '1' : '0'}|${optionTime(item.updatedAt)}|${(item.score ?? 0).toString()}|${optionTime(item.createdAt)}`
  return `${primary}|${item.domain}|${item.type}|${item.id}|${item.eventOccurrence?.recurrenceId ?? ''}`
}

export function sortSearchResultsForParams(
  params: GlobalSearchParams,
  items: readonly SearchResult[],
): SearchResult[] {
  return [...items]
    .sort((left, right) => compareResults(params, left, right))
    .map((item) => ({ ...item, sortKey: localSortKey(item, params.sort) }))
}

function requestedDomains(scope: GlobalSearchParams['scope']): SearchDomain[] {
  return scope === 'all' ? ['note', 'task', 'event'] : [scope]
}

function noCacheFailure(): SearchGroup['failure'] {
  return {
    code: 'OFFLINE_CACHE_UNAVAILABLE',
    message: '当前设备没有可用缓存',
    correlationId: '',
    retryable: false,
  }
}

/** Merge scoped local content before applying one stable, unified page boundary. */
export function buildLocalCalendarGroups(
  scope: LocalCalendarSearchScope,
  params: GlobalSearchParams,
  noteResults: readonly SearchResult[],
  noteCacheAvailable: boolean,
  noteCache: { cachedNotes: number; pendingNotes: number; fields: string[] },
): {
  items: SearchResult[]
  groups: SearchGroup[]
  localCache: NonNullable<import('./types').GlobalSearchResult['localCache']>
} {
  const cache = readCache(scope)
  const terms = [...new Set(noteSearchTerms(params.q).map((term) => term.toLowerCase()))]
  const domains = requestedDomains(params.scope)
  const allResults = [
    ...(domains.includes('note') ? noteResults : []),
    ...(domains.includes('task') ? taskResults(cache, terms, params) : []),
    ...(domains.includes('event') ? eventResults(cache, terms, params) : []),
  ]
  const pageSize = params.pageSize ?? 20
  const start = (Math.max(1, params.page) - 1) * pageSize
  const sortedResults = sortSearchResultsForParams(params, allResults)
  const pageItems = sortedResults.slice(start, start + pageSize)
  const available = new Set<SearchDomain>()
  if (noteCacheAvailable) available.add('note')
  if (cache.hasTaskSnapshot || cache.tasks.length > 0) available.add('task')
  if (cache.hasEventSnapshot || cache.eventWindows.length > 0) available.add('event')
  const groups = domains.map((domain) => {
    const domainItems = pageItems.filter((item) => item.domain === domain)
    const totalCount = sortedResults.filter((item) => item.domain === domain).length
    const unavailable = !available.has(domain) && !(domain === 'note' && params.noteFields?.length === 0)
    return {
      domain,
      label: domain === 'note' ? '笔记' : domain === 'task' ? '任务' : '日程',
      totalCount,
      items: domainItems,
      ...(unavailable ? { failure: noCacheFailure() } : {}),
    } satisfies SearchGroup
  })
  const noteMeta = noteCache
  return {
    items: pageItems,
    groups,
    localCache: {
      mode: 'offline',
      cachedNotes: noteMeta.cachedNotes,
      cachedTasks: cache.tasks.length,
      cachedEvents: eventDocuments(cache).length,
      pendingNotes: noteMeta.pendingNotes,
      fields: noteMeta.fields,
      availableDomains: [...available],
      unavailableDomains: domains.filter((domain) => !available.has(domain) &&
        !(domain === 'note' && params.noteFields?.length === 0)),
    },
  }
}

export function readCachedCalendarCounts(scope: LocalCalendarSearchScope): {
  tasks: number
  events: number
  hasTaskSnapshot: boolean
  hasEventSnapshot: boolean
} {
  const cache = readCache(scope)
  return {
    tasks: cache.tasks.length,
    events: eventDocuments(cache).length,
    hasTaskSnapshot: cache.hasTaskSnapshot,
    hasEventSnapshot: cache.hasEventSnapshot,
  }
}
