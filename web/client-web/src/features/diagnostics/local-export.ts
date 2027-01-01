import { strToU8, zip } from 'fflate'
import { APP_VERSION } from '@/api/version'
import { getApiBase } from '@/lib/apiBase'
import { anonymousClientDiagnosticScope, clientDiagnosticScope, listClientDiagnostics } from '@/lib/client-diagnostics'
import { STORAGE_KEYS } from '@/lib/storage'
import { redactDiagnosticText } from './redaction'
import { diagnosticQueue } from './queue'
import { listLocalCleanupDiagnostics } from './local-errors'

export const LOCAL_DIAGNOSTIC_FILES = [
  'manifest.json', 'browser-environment.json', 'render-errors.json', 'failed-requests.json', 'cleanup-errors.json',
] as const

const LOCAL_RENDER_KEY = STORAGE_KEYS.localRenderDiagnosticsPrefix

export function recordLocalRenderError(error: Error, componentStack?: string): void {
  try {
    const key = LOCAL_RENDER_KEY + encodeURIComponent(clientDiagnosticScope())
    const existing = JSON.parse(localStorage.getItem(key) ?? '[]') as Array<Record<string, string>>
    existing.push({
      occurredAtUtc: new Date().toISOString(),
      message: redactDiagnosticText(error.message, Number.MAX_SAFE_INTEGER, true),
      stackTrace: redactDiagnosticText([error.stack, componentStack].filter(Boolean).join('\n'), Number.MAX_SAFE_INTEGER, true),
    })
    while (existing.length > 100) existing.shift()
    let serialized = JSON.stringify(existing)
    while (new TextEncoder().encode(serialized).byteLength > 512 * 1024 && existing.length > 1) {
      existing.shift()
      serialized = JSON.stringify(existing)
    }
    if (new TextEncoder().encode(serialized).byteLength <= 512 * 1024) {
      localStorage.setItem(key, serialized)
    }
  } catch { /* Diagnostic persistence must not interrupt rendering recovery. */ }
}

function safeServerAddress(): string {
  try {
    const url = new URL(getApiBase() || window.location.origin)
    if (url.protocol !== 'https:' && url.protocol !== 'http:') return ''
    return url.origin + url.pathname
  } catch { return '' }
}

/** Generates the user-requested package entirely in this browser, including offline. */
export async function buildLocalDiagnosticZip(
  params: { days?: number } = {},
  signal?: AbortSignal,
): Promise<Blob> {
  signal?.throwIfAborted()
  const cutoff = Date.now() - (params.days ?? 7) * 86_400_000
  const renderKey = LOCAL_RENDER_KEY + encodeURIComponent(clientDiagnosticScope())
  let localRenderErrors: Array<Record<string, string>> = []
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(renderKey) ?? '[]')
    if (Array.isArray(stored)) {
      localRenderErrors = stored.filter((event): event is Record<string, string> =>
        Boolean(event) && typeof event === 'object'
        && typeof event.occurredAtUtc === 'string'
        && typeof event.message === 'string'
        && typeof event.stackTrace === 'string')
    }
  } catch { /* Ignore malformed local history. */ }
  const queuedErrors = (diagnosticQueue.getLocalEvents?.() ?? [])
    .filter((event) => Date.parse(event.occurredAtUtc) >= cutoff)
    .map((event) => ({
      occurredAtUtc: event.occurredAtUtc,
      appVersion: event.appVersion,
      kind: event.kind,
      message: redactDiagnosticText(event.message, Number.MAX_SAFE_INTEGER, true),
      stackTrace: redactDiagnosticText(event.stackTrace, Number.MAX_SAFE_INTEGER, true),
      attributes: event.attributes,
    }))
  const errors = [
    ...queuedErrors,
    ...localRenderErrors.filter((event) => Date.parse(event.occurredAtUtc) >= cutoff),
  ]
  const cleanupScopes = new Set([clientDiagnosticScope(), anonymousClientDiagnosticScope()])
  const cleanupErrors = [...cleanupScopes].flatMap((scope) => listLocalCleanupDiagnostics(scope))
    .filter((event) => Date.parse(event.occurredAtUtc) >= cutoff)
    .map((event) => ({
      occurredAtUtc: event.occurredAtUtc,
      errorType: redactDiagnosticText(event.errorType, 128, true),
      context: redactDiagnosticText(event.context, 512),
    }))
  const requests = listClientDiagnostics().filter((record) => Date.parse(record.updatedAt) >= cutoff)
    .map((record) => ({
      clientDiagnosticId: redactDiagnosticText(record.id, 128, true),
      correlationId: redactDiagnosticText(record.correlationId ?? '', 128, true) || null,
      method: record.method,
      path: redactDiagnosticText(record.path, 300, true),
      attempts: record.attempts.map((attempt) => ({
        at: attempt.at, outcome: attempt.outcome, kind: attempt.kind,
        status: attempt.status, code: attempt.code,
      })),
      resolved: record.resolved,
    }))
  const environment = {
    pageVersion: APP_VERSION,
    browser: navigator.userAgent,
    language: navigator.language,
    route: window.location.pathname,
    server: safeServerAddress(),
  }
  const manifest = {
    schemaVersion: 'pim.web-diagnostics.v1', generatedAtUtc: new Date().toISOString(),
    files: LOCAL_DIAGNOSTIC_FILES,
    days: params.days ?? 7,
    renderEventCount: errors.length, failedRequestCount: requests.length, cleanupErrorCount: cleanupErrors.length,
    localHistoryLimits: { renderEvents: 100, renderBytes: 512 * 1024, requests: 50 },
  }
  const files: Record<string, Uint8Array> = {}
  for (const [name, value] of [
    [LOCAL_DIAGNOSTIC_FILES[0], manifest], [LOCAL_DIAGNOSTIC_FILES[1], environment],
    [LOCAL_DIAGNOSTIC_FILES[2], errors], [LOCAL_DIAGNOSTIC_FILES[3], requests],
    [LOCAL_DIAGNOSTIC_FILES[4], cleanupErrors],
  ] as const) {
    // A final pass also protects old local records and environment strings.
    files[name] = strToU8(redactDiagnosticText(JSON.stringify(value, null, 2), Number.MAX_SAFE_INTEGER, true))
  }
  return new Promise((resolve, reject) => {
    let aborted = false
    const abort = () => {
      aborted = true
      reject(new DOMException('导出已取消', 'AbortError'))
    }
    zip(files, { level: 6 }, (error, data) => {
      signal?.removeEventListener('abort', abort)
      if (aborted || signal?.aborted) return
      if (error) { reject(error); return }
      resolve(new Blob([new Uint8Array(data).buffer], { type: 'application/zip' }))
    })
    signal?.addEventListener('abort', abort, { once: true })
    if (signal?.aborted) abort()
  })
}
