import { STORAGE_KEYS, getString, setString } from './storage'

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
  message: string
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

function readAll(): ClientDiagnosticRecord[] {
  const raw = getString(STORAGE_KEYS.clientDiagnosticLog)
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
    setString(STORAGE_KEYS.clientDiagnosticLog, JSON.stringify(records.slice(0, MAX_RECORDS)))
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
  return path.split('?')[0] ?? path
}

function requestKey(path: string): string {
  const separator = path.indexOf('?')
  if (separator < 0) return path
  const base = path.slice(0, separator)
  const query = path.slice(separator + 1)
  // FNV-1a over the query string: separates different searches without
  // persisting the terms themselves.
  let hash = 0x811c9dc5
  for (let index = 0; index < query.length; index += 1) {
    hash ^= query.charCodeAt(index)
    hash = Math.imul(hash, 0x01000193)
  }
  return `${base}#${(hash >>> 0).toString(16).padStart(8, '0')}`
}

export function recordClientDiagnosticFailure(input: {
  method: string
  path: string
  kind: ClientDiagnosticKind
  message: string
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
    message: input.message.slice(0, 500),
    status: input.status ?? null,
    code: input.code ?? null,
  }
  if (recentIndex >= 0) {
    const record = records[recentIndex]!
    record.updatedAt = at
    record.attempts = [...record.attempts, attempt].slice(-MAX_ATTEMPTS)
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

export function recordClientDiagnosticSuccess(method: string, path: string): void {
  const normalizedMethod = method.toUpperCase()
  const key = requestKey(path)
  const now = Date.now()
  const records = readAll()
  let changed = false
  for (const record of records) {
    if (record.resolved ||
        record.method !== normalizedMethod ||
        (record.requestKey ?? record.path) !== key) continue
    // Only an immediate retry of the failed endpoint proves recovery. A later,
    // unrelated request to the same path must not rewrite an old first failure.
    if (now - Date.parse(record.updatedAt) > RETRY_WINDOW_MS) continue
    const at = new Date().toISOString()
    record.resolved = true
    record.updatedAt = at
    const success: ClientDiagnosticAttempt = {
      at,
      outcome: 'succeeded',
      kind: 'unknown',
      message: '请求已成功',
      status: null,
      code: null,
    }
    record.attempts = [...record.attempts, success].slice(-MAX_ATTEMPTS)
    changed = true
  }
  if (changed) writeAll(records)
}

export function readClientDiagnostic(id: string): ClientDiagnosticRecord | null {
  return readAll().find((record) => record.id === id) ?? null
}

export function listClientDiagnostics(): ClientDiagnosticRecord[] {
  return readAll()
}

export const clientDiagnosticStorageKey = STORAGE_KEYS.clientDiagnosticLog
