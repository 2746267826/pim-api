import { strToU8, zip } from 'fflate'
import { APP_VERSION } from '@/api/version'
import { getApiBase } from '@/lib/apiBase'
import { listClientDiagnostics } from '@/lib/client-diagnostics'
import { diagnosticQueue } from './queue'
import { redactDiagnosticText } from './redaction'

export const LOCAL_DIAGNOSTIC_FILES = [
  'manifest.json', 'browser-environment.json', 'render-errors.json', 'failed-requests.json',
] as const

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
  const errors = diagnosticQueue.getLocalEvents().filter((event) => Date.parse(event.occurredAtUtc) >= cutoff)
    .map((event) => ({
      occurredAtUtc: event.occurredAtUtc,
      appVersion: event.appVersion,
      kind: event.kind,
      message: event.message,
      stackTrace: event.stackTrace,
      attributes: event.attributes,
    }))
  const requests = listClientDiagnostics().filter((record) => Date.parse(record.updatedAt) >= cutoff)
    .map((record) => ({
      correlationId: redactDiagnosticText(record.id, 128, true),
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
    renderEventCount: errors.length, failedRequestCount: requests.length,
    localHistoryLimits: { renderEvents: 100, renderBytes: 512 * 1024, requests: 50 },
  }
  const files: Record<string, Uint8Array> = {}
  for (const [name, value] of [
    [LOCAL_DIAGNOSTIC_FILES[0], manifest], [LOCAL_DIAGNOSTIC_FILES[1], environment],
    [LOCAL_DIAGNOSTIC_FILES[2], errors], [LOCAL_DIAGNOSTIC_FILES[3], requests],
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
