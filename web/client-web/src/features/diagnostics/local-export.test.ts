// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { strFromU8, unzipSync } from 'fflate'
import { clearTokens } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import {
  anonymousClientDiagnosticScope,
  captureClientDiagnosticScope,
  clientDiagnosticStorageKey,
  listClientDiagnostics,
  recordClientDiagnosticFailure,
} from '@/lib/client-diagnostics'
import { setString } from '@/lib/storage'
import { diagnosticQueue } from './queue'
import {
  listLocalCleanupDiagnostics,
  localCleanupDiagnosticsStorageKey,
  recordLocalCleanupError,
  type LocalCleanupErrorContext,
} from './local-errors'
import { buildLocalDiagnosticZip } from './local-export'

beforeEach(() => {
  localStorage.clear()
  clearTokens()
  setApiBase('')
  diagnosticQueue.detach()
})

afterEach(() => {
  diagnosticQueue.detach()
  localStorage.clear()
  clearTokens()
  setApiBase('')
})

describe('local diagnostic ZIP', () => {
  it('persists scoped cleanup context and exports the safe local record', async () => {
    const context = '浏览器存储空间不足，清理操作失败（QuotaExceededError）'
    recordLocalCleanupError('QuotaExceededError', context)

    expect(listLocalCleanupDiagnostics()).toMatchObject([{
      errorType: 'QuotaExceededError',
      context,
    }])
    const stored = localStorage.getItem(localCleanupDiagnosticsStorageKey()) ?? ''
    expect(stored).toContain('QuotaExceededError')
    expect(stored).toContain(context)

    const blob = await buildLocalDiagnosticZip()
    const archive = unzipSync(new Uint8Array(await blob.arrayBuffer()))
    const cleanupErrors = JSON.parse(strFromU8(archive['cleanup-errors.json']!)) as Array<{
      errorType: string
      context: string
    }>
    expect(cleanupErrors).toMatchObject([{ errorType: 'QuotaExceededError', context }])
  })

  it('after login exports same-server anonymous cleanup errors and excludes other servers', async () => {
    setApiBase('https://pim-b.example')
    const anonymousScope = anonymousClientDiagnosticScope()
    recordLocalCleanupError(
      'QuotaExceededError',
      '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
      anonymousScope,
    )
    recordLocalCleanupError(
      'AbortError',
      '浏览器中止了缓存清理（AbortError）',
      'https://pim-c.example|anonymous',
    )
    localStorage.setItem('pim.accessToken', 'new-account-token')

    const blob = await buildLocalDiagnosticZip()
    const archive = unzipSync(new Uint8Array(await blob.arrayBuffer()))
    const cleanupErrors = JSON.parse(strFromU8(archive['cleanup-errors.json']!)) as Array<{
      errorType: string
      context: string
    }>

    expect(cleanupErrors).toMatchObject([{
      errorType: 'QuotaExceededError',
      context: '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
    }])
    expect(cleanupErrors).toHaveLength(1)
  })

  it('rejects cleanup context outside the fixed user-facing allowlist', () => {
    const unsafeContext = '清理失败 file=/home/alice/private-note.txt token=secret-access-token' as LocalCleanupErrorContext
    recordLocalCleanupError('QuotaExceededError', unsafeContext)

    expect(listLocalCleanupDiagnostics()).toEqual([])
    expect(localStorage.getItem(localCleanupDiagnosticsStorageKey())).toBeNull()
  })

  it('rebuilds stored cleanup events from the allowlisted shape and drops damaged values', () => {
    const occurredAtUtc = new Date().toISOString()
    setString(localCleanupDiagnosticsStorageKey(), JSON.stringify([
      {
        occurredAtUtc,
        errorType: 'QuotaExceededError',
        context: '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
        privateBody: 'PRIVATE-NOTE',
      },
      {
        occurredAtUtc: 'not-a-date',
        errorType: 'QuotaExceededError',
        context: '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
      },
      {
        occurredAtUtc,
        errorType: 'UntrustedError',
        context: 'token=private',
      },
    ]))

    expect(listLocalCleanupDiagnostics()).toEqual([{
      occurredAtUtc,
      errorType: 'QuotaExceededError',
      context: '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
    }])
  })

  it('exports local IDs separately from actual or absent server correlation IDs', async () => {
    const localId = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/local-failure',
      kind: 'network',
    })
    const serverCorrelationId = 'api-correlation-609'
    const serverLocalId = recordClientDiagnosticFailure({
      method: 'POST',
      path: '/api/v1/server-failure',
      kind: 'http',
      status: 503,
      correlationId: serverCorrelationId,
    })

    const legacyAt = new Date().toISOString()
    const scope = captureClientDiagnosticScope()
    const legacyRecord = {
      id: 'web-legacy-local-id',
      createdAt: legacyAt,
      updatedAt: legacyAt,
      method: 'PUT',
      path: '/api/v1/legacy-failure',
      requestKey: '/api/v1/legacy-failure#legacy',
      attempts: [{ at: legacyAt, outcome: 'failed', kind: 'network', status: null, code: null }],
      resolved: false,
    }
    setString(clientDiagnosticStorageKey(scope), JSON.stringify([
      ...listClientDiagnostics(scope),
      legacyRecord,
    ]))

    const blob = await buildLocalDiagnosticZip()
    const archive = unzipSync(new Uint8Array(await blob.arrayBuffer()))
    const requests = JSON.parse(strFromU8(archive['failed-requests.json']!)) as Array<{
      clientDiagnosticId: string
      correlationId: string | null
    }>
    const byClientId = new Map(requests.map((request) => [request.clientDiagnosticId, request]))

    expect(byClientId.get(localId)).toMatchObject({
      clientDiagnosticId: localId,
      correlationId: null,
    })
    expect(byClientId.get(serverLocalId)).toMatchObject({
      clientDiagnosticId: serverLocalId,
      correlationId: serverCorrelationId,
    })
    expect(byClientId.get('web-legacy-local-id')).toMatchObject({
      clientDiagnosticId: 'web-legacy-local-id',
      correlationId: null,
    })
    expect(requests.every((request) => request.correlationId !== request.clientDiagnosticId)).toBe(true)
  })
})
