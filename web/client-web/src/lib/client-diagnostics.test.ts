import { beforeEach, describe, expect, it } from 'vitest'
import {
  listClientDiagnostics,
  readClientDiagnostic,
  recordClientDiagnosticFailure,
  recordClientDiagnosticSuccess,
} from './client-diagnostics'
import { STORAGE_KEYS, remove } from './storage'

describe('client diagnostics', () => {
  beforeEach(() => {
    remove(STORAGE_KEYS.clientDiagnosticLog)
  })

  it('keeps first failure, retry and final success under one id across reads', () => {
    const id = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/search?q=secret',
      kind: 'network',
      message: '连接中断',
    })
    expect(id).toMatch(/^web-/)
    recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/search?q=secret',
      kind: 'network',
      message: '仍未连接',
    })
    recordClientDiagnosticSuccess('GET', '/api/v1/search?q=secret')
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

  it('uses the server correlation id so the same failure remains queryable', () => {
    const id = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/native-notes',
      kind: 'http',
      message: '存储读取失败',
      status: 503,
      code: 50301,
      correlationId: 'corr-list-1',
    })
    expect(id).toBe('corr-list-1')
    expect(readClientDiagnostic('corr-list-1')?.attempts[0]).toMatchObject({
      status: 503,
      code: 50301,
    })
    expect(listClientDiagnostics()).toHaveLength(1)
  })

  it('keeps a new server correlation id distinct from an older unresolved request', () => {
    const first = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/search',
      kind: 'http',
      message: '第一次失败',
      status: 503,
      correlationId: 'corr-first',
    })
    const second = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/search',
      kind: 'http',
      message: '第二次失败',
      status: 503,
      correlationId: 'corr-second',
    })
    expect(first).toBe('corr-first')
    expect(second).toBe('corr-second')
    expect(readClientDiagnostic('corr-first')?.attempts).toHaveLength(1)
    expect(readClientDiagnostic('corr-second')?.attempts).toHaveLength(1)
    expect(listClientDiagnostics()).toHaveLength(2)
  })

  it('does not resolve a failed search from a different query on the same path', () => {
    const id = recordClientDiagnosticFailure({
      method: 'GET',
      path: '/api/v1/search?q=first',
      kind: 'network',
      message: '连接中断',
    })
    recordClientDiagnosticSuccess('GET', '/api/v1/search?q=second')
    expect(readClientDiagnostic(id)?.resolved).toBe(false)
    recordClientDiagnosticSuccess('GET', '/api/v1/search?q=first')
    expect(readClientDiagnostic(id)?.resolved).toBe(true)
  })
})
