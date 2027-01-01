import { STORAGE_KEYS, getString, remove, setString } from './storage'
import { getApiBase } from './apiBase'

export type ClientDiagnosticKind =
  | 'network'
  | 'timeout'
  | 'parse'
  | 'http'
  | 'storage'
  | 'unknown'

export interface ClientDiagnosticAttempt {
  at: string
  outcome: 'failed' | 'succeeded'
  kind: ClientDiagnosticKind
  status: number | null
  code: number | null
}

export interface ClientDiagnosticRecord {
  id: string
  /** API-provided correlation ID. Null when this record only has a local ID. */
  correlationId?: string | null
  createdAt: string
  updatedAt: string
  method: string
  path: string
  /** Redacted request identity: path plus a hash of the query string. */
  requestKey: string
  attempts: ClientDiagnosticAttempt[]
  resolved: boolean
}

const MAX_RECORDS = 50
const MAX_ATTEMPTS = 12
const RETRY_WINDOW_MS = 60_000

function fnv(value: string): string {
  let hash = 0x811c9dc5
  for (let index = 0; index < value.length; index += 1) {
    hash ^= value.charCodeAt(index)
    hash = Math.imul(hash, 0x01000193)
  }
  return (hash >>> 0).toString(16).padStart(8, '0')
}

function jwtSubject(token: string): string | null {
  const payload = token.split('.')[1]
  if (!payload) return null
  try {
    const normalized = payload.replace(/-/g, '+').replace(/_/g, '/')
    const padded = normalized + '='.repeat((4 - normalized.length % 4) % 4)
    if (typeof atob !== 'function') return null
    const decoded = atob(padded)
    const parsed = JSON.parse(decoded) as Record<string, unknown>
    const subject = parsed.nameid ?? parsed.sub ??
      parsed['http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier']
    return typeof subject === 'string' && subject.length > 0 ? subject : null
  } catch {
    return null
  }
}

/**
 * Diagnostics are local evidence for one account on one server. Scope the storage key by the
 * configured service binding and the JWT subject so switching either can never reveal the
 * previous scope's failures. The token itself is never persisted.
 */
function diagnosticServerBinding(): string {
  return getApiBase() ||
    (typeof window !== 'undefined' ? window.location.origin : 'local')
}

/** Anonymous diagnostics remain isolated to the configured server binding. */
export function anonymousClientDiagnosticScope(): string {
  return `${diagnosticServerBinding()}|anonymous`
}

export function clientDiagnosticScope(): string {
  const binding = diagnosticServerBinding()
  const token = getString(STORAGE_KEYS.accessToken) ?? ''
  const owner = jwtSubject(token) ?? (token ? `token-${fnv(token)}` : 'anonymous')
  return `${binding}|${owner}`
}

/**
 * Fix the account and server binding at request start. A request that settles after
 * the user switches either one must still write to the scope that issued it.
 */
export function captureClientDiagnosticScope(): string {
  return clientDiagnosticScope()
}

export function clientDiagnosticStorageKey(scope = clientDiagnosticScope()): string {
  return `${STORAGE_KEYS.clientDiagnosticLog}.${encodeURIComponent(scope)}`
}

const MIN_BUSINESS_CODE = 0
const MAX_BUSINESS_CODE = 999_999

/** Persist only a server business code, never an arbitrary JSON runtime value. */
export function normalizeClientDiagnosticCode(value: unknown): number | null {
  return typeof value === 'number' &&
    Number.isSafeInteger(value) &&
    value >= MIN_BUSINESS_CODE &&
    value <= MAX_BUSINESS_CODE
    ? value
    : null
}

function normalizeAttempts(attempts: readonly ClientDiagnosticAttempt[]): ClientDiagnosticAttempt[] {
  return attempts.map((attempt) => ({
    ...attempt,
    code: normalizeClientDiagnosticCode(attempt.code),
  }))
}

function normalizeCorrelationId(record: Pick<ClientDiagnosticRecord, 'id' | 'correlationId'>): string | null {
  if (typeof record.correlationId === 'string') return record.correlationId
  if (record.correlationId === null || record.id.startsWith('web-')) return null
  return record.id
}

function readAll(scope: string): ClientDiagnosticRecord[] {
  const raw = getString(clientDiagnosticStorageKey(scope))
  if (!raw) return []
  try {
    const parsed = JSON.parse(raw) as unknown
    if (!Array.isArray(parsed)) return []
    return parsed
      .filter((item): item is ClientDiagnosticRecord => {
        if (!item || typeof item !== 'object') return false
        const record = item as Partial<ClientDiagnosticRecord>
        return typeof record.id === 'string' &&
          typeof record.createdAt === 'string' &&
          typeof record.updatedAt === 'string' &&
          typeof record.method === 'string' &&
          typeof record.path === 'string' &&
          (record.requestKey === undefined || typeof record.requestKey === 'string') &&
          Array.isArray(record.attempts)
      })
      .map((record) => ({
        ...record,
        correlationId: normalizeCorrelationId(record),
        attempts: normalizeAttempts(record.attempts),
      }))
  } catch {
    return []
  }
}

function writeAll(scope: string, records: readonly ClientDiagnosticRecord[]): void {
  try {
    setString(clientDiagnosticStorageKey(scope), JSON.stringify(records.slice(0, MAX_RECORDS)))
  } catch {
    // Diagnostics must never break the actual request path.
  }
}

function localId(): string {
  const random = typeof crypto !== 'undefined' && 'randomUUID' in crypto
    ? crypto.randomUUID().replace(/-/g, '').slice(0, 16)
    : Math.random().toString(36).slice(2, 18)
  return `web-${Date.now().toString(36)}-${random}`
}

function normalizePath(path: string): string {
  return (path.split(/[?#]/, 1)[0] ?? path)
    .replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi, ':id')
    .replace(/\/\d+(?=\/|$)/g, '/:id')
    .slice(0, 300)
}

function requestKey(path: string): string {
  const normalized = normalizePath(path)
  // FNV-1a over the full request target: separates note ids and searches without
  // persisting either. The visible path stays the normalized route template.
  let hash = 0x811c9dc5
  for (let index = 0; index < path.length; index += 1) {
    hash ^= path.charCodeAt(index)
    hash = Math.imul(hash, 0x01000193)
  }
  return `${normalized}#${(hash >>> 0).toString(16).padStart(8, '0')}`
}

export function recordClientDiagnosticFailure(input: {
  method: string
  path: string
  kind: ClientDiagnosticKind
  status?: number | null
  code?: number | null
  correlationId?: string | null
}, scope = captureClientDiagnosticScope()): string {
  const now = new Date()
  const at = now.toISOString()
  const method = input.method.toUpperCase()
  const path = normalizePath(input.path)
  const key = requestKey(input.path)
  const records = readAll(scope)
  const serverCorrelationId = input.correlationId?.trim() || ''
  const id = localId()
  const existingIndex = records.findIndex((record) =>
    !record.resolved &&
    record.method === method &&
    (record.requestKey ?? record.path) === key &&
    Boolean(serverCorrelationId) &&
    (record.correlationId === serverCorrelationId ||
      (!record.correlationId && record.id === serverCorrelationId)))
  // A server correlation id identifies one request attempt. Never fold it into
  // another attempt's record, or the UI would show an id the server never sent.
  const recentIndex = existingIndex >= 0
    ? existingIndex
    : (serverCorrelationId
      ? -1
      : records.findIndex((record) =>
        !record.resolved &&
        record.method === method &&
        (record.requestKey ?? record.path) === key &&
        Date.parse(at) - Date.parse(record.updatedAt) <= RETRY_WINDOW_MS))
  const attempt: ClientDiagnosticAttempt = {
    at,
    outcome: 'failed',
    kind: input.kind,
    status: input.status ?? null,
    code: normalizeClientDiagnosticCode(input.code),
  }
  if (recentIndex >= 0) {
    const record = records[recentIndex]!
    record.updatedAt = at
    record.correlationId = serverCorrelationId || record.correlationId || null
    record.attempts = appendAttempt(record.attempts, attempt)
    records[recentIndex] = record
    writeAll(scope, records)
    return record.id
  }
  const record: ClientDiagnosticRecord = {
    id,
    correlationId: serverCorrelationId || null,
    createdAt: at,
    updatedAt: at,
    method,
    path,
    requestKey: key,
    attempts: [attempt],
    resolved: false,
  }
  writeAll(scope, [record, ...records])
  return id
}

function appendAttempt(
  attempts: readonly ClientDiagnosticAttempt[],
  attempt: ClientDiagnosticAttempt,
): ClientDiagnosticAttempt[] {
  if (attempts.length < MAX_ATTEMPTS) return [...attempts, attempt]
  // The first failure is the evidence the review requires after the retry cap. Keep it and
  // the most recent attempts instead of letting a successful tail evict the original cause.
  return [attempts[0]!, ...attempts.slice(-(MAX_ATTEMPTS - 2)), attempt]
}

export function recordClientDiagnosticSuccess(
  method: string,
  path: string,
  correlationId?: string | null,
  scope = captureClientDiagnosticScope(),
): void {
  const normalizedMethod = method.toUpperCase()
  const key = requestKey(path)
  const now = Date.now()
  const records = readAll(scope)
  const candidates = records
    .filter((record) =>
      !record.resolved &&
      record.method === normalizedMethod &&
      (record.requestKey ?? record.path) === key &&
      now - Date.parse(record.updatedAt) <= RETRY_WINDOW_MS)
    .sort((left, right) => Date.parse(right.updatedAt) - Date.parse(left.updatedAt))
  // A supplied server correlation id must match the same failed attempt. Responses without
  // one settle the newest unresolved attempt for this request key.
  const target = correlationId
    ? candidates.find((record) => record.correlationId === correlationId ||
      (!record.correlationId && record.id === correlationId))
    : candidates[0]
  if (!target) return
  const at = new Date().toISOString()
  target.resolved = true
  target.updatedAt = at
  target.attempts = appendAttempt(target.attempts, {
    at,
    outcome: 'succeeded',
    kind: 'unknown',
    status: null,
    code: null,
  })
  writeAll(scope, records)
}

export function clearClientDiagnostics(scope = captureClientDiagnosticScope()): void {
  remove(clientDiagnosticStorageKey(scope))
}

export function readClientDiagnostic(id: string, scope = captureClientDiagnosticScope()): ClientDiagnosticRecord | null {
  return readAll(scope).find((record) => record.id === id || record.correlationId === id) ?? null
}

export function listClientDiagnostics(scope = captureClientDiagnosticScope()): ClientDiagnosticRecord[] {
  return readAll(scope)
}
