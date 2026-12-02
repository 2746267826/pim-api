import { STORAGE_KEYS, getString, remove, setString } from './storage'
import { getApiBase } from './apiBase'

export type ClientDiagnosticKind =
  | 'network'
  | 'timeout'
  | 'parse'
  | 'http'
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
export function clientDiagnosticScope(): string {
  const binding = getApiBase() ||
    (typeof window !== 'undefined' ? window.location.origin : 'local')
  const token = getString(STORAGE_KEYS.accessToken) ?? ''
  const owner = jwtSubject(token) ?? (token ? `token-${fnv(token)}` : 'anonymous')
  return `${binding}|${owner}`
}

export function clientDiagnosticStorageKey(): string {
  return `${STORAGE_KEYS.clientDiagnosticLog}.${encodeURIComponent(clientDiagnosticScope())}`
}

function readAll(): ClientDiagnosticRecord[] {
  const raw = getString(clientDiagnosticStorageKey())
  if (!raw) return []
  try {
    const parsed = JSON.parse(raw) as unknown
    if (!Array.isArray(parsed)) return []
    return parsed.filter((item): item is ClientDiagnosticRecord => {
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
  } catch {
    return []
  }
}

function writeAll(records: readonly ClientDiagnosticRecord[]): void {
  try {
    setString(clientDiagnosticStorageKey(), JSON.stringify(records.slice(0, MAX_RECORDS)))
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
}): string {
  const now = new Date()
  const at = now.toISOString()
  const method = input.method.toUpperCase()
  const path = normalizePath(input.path)
  const key = requestKey(input.path)
  const records = readAll()
  const serverCorrelationId = input.correlationId?.trim() || ''
  const id = serverCorrelationId || localId()
  const existingIndex = records.findIndex((record) =>
    !record.resolved &&
    record.method === method &&
    (record.requestKey ?? record.path) === key &&
    record.id === id)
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
    code: input.code ?? null,
  }
  if (recentIndex >= 0) {
    const record = records[recentIndex]!
    record.updatedAt = at
    record.attempts = appendAttempt(record.attempts, attempt)
    records[recentIndex] = record
    writeAll(records)
    return record.id
  }
  const record: ClientDiagnosticRecord = {
    id,
    createdAt: at,
    updatedAt: at,
    method,
    path,
    requestKey: key,
    attempts: [attempt],
    resolved: false,
  }
  writeAll([record, ...records])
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
): void {
  const normalizedMethod = method.toUpperCase()
  const key = requestKey(path)
  const now = Date.now()
  const records = readAll()
  const candidates = records
    .filter((record) =>
      !record.resolved &&
      record.method === normalizedMethod &&
      (record.requestKey ?? record.path) === key &&
      now - Date.parse(record.updatedAt) <= RETRY_WINDOW_MS)
    .sort((left, right) => Date.parse(right.updatedAt) - Date.parse(left.updatedAt))
  // Prefer the exact server correlation id. A successful response normally carries a new id,
  // so fall back to the newest unresolved attempt of this request key — never to every match.
  const target = (correlationId
    ? candidates.find((record) => record.id === correlationId)
    : null) ?? candidates[0]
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
  writeAll(records)
}

export function clearClientDiagnostics(): void {
  remove(clientDiagnosticStorageKey())
}

export function readClientDiagnostic(id: string): ClientDiagnosticRecord | null {
  return readAll().find((record) => record.id === id) ?? null
}

export function listClientDiagnostics(): ClientDiagnosticRecord[] {
  return readAll()
}
