import { captureClientDiagnosticScope, clientDiagnosticScope } from '@/lib/client-diagnostics'
import { STORAGE_KEYS } from '@/lib/storage'
import { redactDiagnosticText } from './redaction'

export const LOCAL_CLEANUP_ERROR_TYPES = [
  'QuotaExceededError', 'SecurityError', 'InvalidStateError', 'AbortError', 'UnknownError',
] as const
export type LocalCleanupErrorType = typeof LOCAL_CLEANUP_ERROR_TYPES[number]

export const LOCAL_CLEANUP_ERROR_CONTEXTS = [
  '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
  '浏览器拒绝访问本机缓存（SecurityError）',
  '本机缓存当前不可用（InvalidStateError）',
  '浏览器中止了缓存清理（AbortError）',
  '清理临时缓存失败（未知本机错误）',
] as const
export type LocalCleanupErrorContext = typeof LOCAL_CLEANUP_ERROR_CONTEXTS[number]

export interface LocalCleanupErrorRecord {
  occurredAtUtc: string
  errorType: LocalCleanupErrorType
  context: LocalCleanupErrorContext
}

const LOCAL_CLEANUP_KEY = STORAGE_KEYS.localCleanupDiagnosticsPrefix
const MAX_LOCAL_CLEANUP_ERRORS = 100
const MAX_LOCAL_CLEANUP_BYTES = 512 * 1024

export function localCleanupDiagnosticsStorageKey(scope = clientDiagnosticScope()): string {
  return LOCAL_CLEANUP_KEY + encodeURIComponent(scope)
}

export function listLocalCleanupDiagnostics(scope = clientDiagnosticScope()): LocalCleanupErrorRecord[] {
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(localCleanupDiagnosticsStorageKey(scope)) ?? '[]')
    if (!Array.isArray(parsed)) return []
    return parsed.flatMap((value): LocalCleanupErrorRecord[] => {
      if (!value || typeof value !== 'object') return []
      const record = value as Record<string, unknown>
      const timestamp = typeof record.occurredAtUtc === 'string'
        ? Date.parse(record.occurredAtUtc)
        : Number.NaN
      const errorType = record.errorType
      const context = record.context
      if (!Number.isFinite(timestamp)
        || typeof errorType !== 'string'
        || !(LOCAL_CLEANUP_ERROR_TYPES as readonly string[]).includes(errorType)
        || typeof context !== 'string'
        || !(LOCAL_CLEANUP_ERROR_CONTEXTS as readonly string[]).includes(context)) return []
      return [{
        occurredAtUtc: new Date(timestamp).toISOString(),
        errorType: errorType as LocalCleanupErrorType,
        context: context as LocalCleanupErrorContext,
      }]
    })
  } catch {
    return []
  }
}

/** Store only a known cleanup error type and fixed user-facing context for this client scope. */
export function recordLocalCleanupError(
  errorType: LocalCleanupErrorType,
  context: LocalCleanupErrorContext,
  scope = captureClientDiagnosticScope(),
): void {
  try {
    if (!LOCAL_CLEANUP_ERROR_TYPES.includes(errorType) || !LOCAL_CLEANUP_ERROR_CONTEXTS.includes(context)) return
    const key = localCleanupDiagnosticsStorageKey(scope)
    const existing = listLocalCleanupDiagnostics(scope)
    existing.push({
      occurredAtUtc: new Date().toISOString(),
      errorType: redactDiagnosticText(errorType, 128, true) as LocalCleanupErrorType,
      context: redactDiagnosticText(context, 512) as LocalCleanupErrorContext,
    })
    while (existing.length > MAX_LOCAL_CLEANUP_ERRORS) existing.shift()
    let serialized = JSON.stringify(existing)
    while (new TextEncoder().encode(serialized).byteLength > MAX_LOCAL_CLEANUP_BYTES && existing.length > 1) {
      existing.shift()
      serialized = JSON.stringify(existing)
    }
    if (new TextEncoder().encode(serialized).byteLength <= MAX_LOCAL_CLEANUP_BYTES) {
      localStorage.setItem(key, serialized)
    }
  } catch { /* Diagnostic persistence must not interrupt cleanup failure handling. */ }
}
