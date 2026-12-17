import { beforeEach, describe, expect, it } from 'vitest'
import {
  clientDiagnosticStorageKey,
  listClientDiagnostics,
  readClientDiagnostic,
  recordClientDiagnosticFailure,
  recordClientDiagnosticSuccess,
} from './client-diagnostics'
import { STORAGE_KEYS, remove, setString } from './storage'

function clearDiagnostics(): void {
  remove(clientDiagnosticStorageKey())
}

describe('client diagnostics', () => {
  beforeEach(() => {
    remove(STORAGE_KEYS.accessToken)
    remove(STORAGE_KEYS.apiBase)
    clearDiagnostics()
  })

  it('keeps first failure, retry and final success under one id across reads', () => {
    const path = '/api/v1/search?q=secret'
    const id = recordClientDiagnosticFailure({
      method: 'GET',
      path,
      kind: 'network',
    })
    expect(id).toMatch(/^web-/)
    recordClientDiagnosticFailure({
      method: 'GET',
      path,
      kind: 'network',
    })
    recordClientDiagnosticSuccess('GET', path)
    const record = readClientDiagnostic(id)
    expect(record).toMatchObject({
      id,
      method: 'GET',
      path: '/api/v1/search',
      resolved: true,
    })
    expect(record?.attempts.map((attempt) => attempt.outcome)).toEqual([
      'failed',
      'failed',
      'succeeded',
    ])
    expect(JSON.stringify(record)).not.toContain('secret')
    expect(JSON.stringify(record)).not.toContain('q=')
  })

  it('retains the first failure after more than the attempt cap and a success', () => {
    const path = '/api/v1/search?q=storm'
    const id = recordClientDiagnosticFailure({
      method: 'GET',
      path,
      kind: 'timeout',
    })
    for (let attempt = 0; attempt < 12; attempt += 1) {
      recordClientDiagnosticFailure({ method: 'GET', path, kind: 'network' })
    }
    recordClientDiagnosticSuccess('GET', path)
    const record = readClientDiagnostic(id)
    expect(record?.attempts).toHaveLength(12)
    expect(record?.attempts[0]).toMatchObject({ outcome: 'failed', kind: 'timeout' })
    expect(record?.attempts.at(-1)).toMatchObject({ outcome: 'succeeded' })
  })

  it('keeps the local diagnostic id separate from the server correlation id', () => {
    const id = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/native-notes',
      kind: 'http',
      status: 503,
      code: 50301,
      correlationId: 'corr-list-1',
    })
    expect(id).toMatch(/^web-/)
    expect(readClientDiagnostic(id)).toMatchObject({ id, correlationId: 'corr-list-1' })
    expect(readClientDiagnostic('corr-list-1')?.attempts[0]).toMatchObject({
      status: 503,
      code: 50301,
    })
    expect(listClientDiagnostics()).toHaveLength(1)
  })

  it('does not persist free-text server messages or identifiers', () => {
    const path = '/api/v1/native-notes/11111111-1111-1111-1111-111111111111'
    recordClientDiagnosticFailure({
      method: 'GET',
      path,
      kind: 'http',
      status: 400,
      code: 40001,
      message: 'SENTINEL-SERVER-TEXT',
    } as never)
    const stored = JSON.stringify(listClientDiagnostics())
    expect(stored).not.toContain('SENTINEL-SERVER-TEXT')
    expect(stored).not.toContain('11111111-1111-1111-1111-111111111111')
    expect(stored).toContain('/api/v1/native-notes/:id')
  })

  it('closes only the matching correlation id, not every failure on the path', () => {
    const path = '/api/v1/search?q=first'
    const first = recordClientDiagnosticFailure({
      method: 'GET',
      path,
      kind: 'http',
      status: 503,
      correlationId: 'corr-first',
    })
    const second = recordClientDiagnosticFailure({
      method: 'GET',
      path,
      kind: 'http',
      status: 503,
      correlationId: 'corr-second',
    })
    recordClientDiagnosticSuccess('GET', path, 'corr-first')
    expect(readClientDiagnostic(first)?.resolved).toBe(true)
    expect(readClientDiagnostic(second)?.resolved).toBe(false)
  })

  it('keeps two account scopes from reading each other', () => {
    setString(STORAGE_KEYS.accessToken, 'token-owner-a')
    const first = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/search?q=first',
      kind: 'network',
    })
    setString(STORAGE_KEYS.accessToken, 'token-owner-b')
    const second = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/search?q=second',
      kind: 'network',
    })
    expect(readClientDiagnostic(first)).toBeNull()
    expect(readClientDiagnostic(second)?.id).toBe(second)
    setString(STORAGE_KEYS.accessToken, 'token-owner-a')
    expect(readClientDiagnostic(first)?.id).toBe(first)
    expect(readClientDiagnostic(second)).toBeNull()
  })

  it('keeps two server bindings from reading each other', () => {
    setString(STORAGE_KEYS.accessToken, 'token-owner')
    setString(STORAGE_KEYS.apiBase, 'https://server-a.example')
    const first = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/search?q=first',
      kind: 'network',
    })
    setString(STORAGE_KEYS.apiBase, 'https://server-b.example')
    const second = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/search?q=second',
      kind: 'network',
    })
    expect(readClientDiagnostic(first)).toBeNull()
    expect(readClientDiagnostic(second)?.id).toBe(second)
    setString(STORAGE_KEYS.apiBase, 'https://server-a.example')
    expect(readClientDiagnostic(first)?.id).toBe(first)
    expect(readClientDiagnostic(second)).toBeNull()
  })

  it('does not resolve a failed search from a different query on the same path', () => {
    const id = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/search?q=first',
      kind: 'network',
    })
    recordClientDiagnosticSuccess('GET', '/api/v1/search?q=second')
    expect(readClientDiagnostic(id)?.resolved).toBe(false)
    recordClientDiagnosticSuccess('GET', '/api/v1/search?q=first')
    expect(readClientDiagnostic(id)?.resolved).toBe(true)
  })
})
