import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { setupApi } from './setup'
import { resetRefreshState } from './client'

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'content-type': 'application/json' },
  })
}

beforeEach(() => resetRefreshState())
afterEach(() => vi.unstubAllGlobals())

describe('setupApi', () => {
  it('公开状态请求禁止缓存且不携带 Bearer', async () => {
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) =>
      jsonResponse({ needsSetup: true }))
    vi.stubGlobal('fetch', fetchMock)

    await expect(setupApi.status()).resolves.toEqual({ needsSetup: true })

    const [url, init] = fetchMock.mock.calls[0]!
    expect(url).toBe('/api/setup/status')
    expect(init?.cache).toBe('no-store')
    expect(new Headers(init?.headers).has('Authorization')).toBe(false)
  })

  it('初始化只提交 token/用户名/密码，并解包成功文案', async () => {
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) =>
      jsonResponse({
        code: 0,
        message: 'ok',
        data: '管理员已创建',
        timestamp: '2026-12-02T00:00:00Z',
      }, 201))
    vi.stubGlobal('fetch', fetchMock)

    await expect(setupApi.initialize({
      token: 'bootstrap-token',
      username: 'admin',
      password: 'first-admin-pass',
    })).resolves.toBe('管理员已创建')

    const [url, init] = fetchMock.mock.calls[0]!
    expect(url).toBe('/api/setup/initialize')
    expect(init?.method).toBe('POST')
    expect(JSON.parse(String(init?.body))).toEqual({
      token: 'bootstrap-token',
      username: 'admin',
      password: 'first-admin-pass',
    })
  })
})
