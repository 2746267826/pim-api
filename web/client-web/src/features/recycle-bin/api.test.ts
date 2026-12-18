import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { clearTokens } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import {
  getNativeNoteRestoreRetryState,
  getSyncedFile,
  getUnifiedRecycleBin,
  purgeUnifiedRecycleBin,
  restoreUnifiedRecycleBin,
} from './api'

const BASE = 'http://127.0.0.1:5858'
let calls: { url: string; method: string; body: unknown }[] = []

function envelope(data: unknown): Response {
  return new Response(JSON.stringify({ code: 0, message: 'ok', data }), {
    status: 200,
    headers: { 'content-type': 'application/json' },
  })
}

beforeEach(() => {
  calls = []
  setApiBase(BASE)
  clearTokens()
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    calls.push({
      url: String(input),
      method: init?.method ?? 'GET',
      body: typeof init?.body === 'string' ? JSON.parse(init.body) : null,
    })
    return envelope({
      items: [], page: 1, pageSize: 50, totalCount: 0, results: [],
      receiptId: '99999999-9999-4999-8999-999999999999', operationId: null,
      action: 'purge', succeeded: 0, failed: 0, sourcePending: 0,
    })
  }))
})

afterEach(() => {
  vi.unstubAllGlobals()
  setApiBase('')
  clearTokens()
})

describe('统一回收站请求形状', () => {
  it('列表使用领域、搜索与分页查询参数', async () => {
    await getUnifiedRecycleBin('files', '合同', 2)
    const url = new URL(calls[0].url)
    expect(url.pathname).toBe('/api/v1/recycle-bin')
    expect(url.searchParams.get('domain')).toBe('files')
    expect(url.searchParams.get('search')).toBe('合同')
    expect(url.searchParams.get('page')).toBe('2')
    expect(url.searchParams.get('pageSize')).toBe('50')
  })

  it('按固定的文件身份回读同步后的正常条目，区分条目缺失和读取失败', async () => {
    const id = '44444444-4444-4444-8444-444444444444'
    await getSyncedFile(id)
    expect(calls).toEqual([{ url: BASE + '/api/v1/files/items/' + id, method: 'GET', body: null }])

    vi.mocked(fetch).mockResolvedValueOnce(Response.json({ code: 5300, message: '文件不存在' }, { status: 404 }))
    await expect(getSyncedFile(id)).resolves.toBeNull()
    vi.mocked(fetch).mockResolvedValueOnce(Response.json({ code: 5322, message: '账号授权失效' }, { status: 403 }))
    await expect(getSyncedFile(id)).rejects.toMatchObject({ code: 5322 })
  })

  it('恢复请求保留笔记版本令牌和请求身份', async () => {
    await restoreUnifiedRecycleBin([{
      domain: 'notes', type: 'note', id: '11111111-1111-4111-8111-111111111111',
      expectedRevision: '22222222-2222-4222-8222-222222222222',
      requestId: '33333333-3333-4333-8333-333333333333',
    }])
    expect(calls[0].url).toBe(`${BASE}/api/v1/recycle-bin/restore`)
    expect(calls[0].method).toBe('POST')
    expect(calls[0].body).toEqual({
      items: [{
        domain: 'notes', type: 'note', id: '11111111-1111-4111-8111-111111111111',
        expectedRevision: '22222222-2222-4222-8222-222222222222',
        requestId: '33333333-3333-4333-8333-333333333333',
      }],
    })
  })

  it('恢复重试仍仅读取笔记版本和原操作状态，跳过整理结果', async () => {
    const noteId = '11111111-1111-4111-8111-111111111111'
    const requestId = '22222222-2222-4222-8222-222222222222'
    const path = BASE + '/api/v1/native-notes/mcp/notes/' + noteId
    await getNativeNoteRestoreRetryState(noteId, requestId)
    expect(calls).toEqual([
      { url: path + '?includeResults=false&versionLimit=1', method: 'GET', body: null },
      { url: path + '/operations/' + requestId, method: 'GET', body: null },
    ])
  })

  it('永久清理走独立端点并保留同一 operationId', async () => {
    await purgeUnifiedRecycleBin({
      items: [{
        domain: 'file', id: '44444444-4444-4444-8444-444444444444',
        expectedDeletedAt: '2026-12-10T03:00:00Z',
      }],
      operationId: '55555555-5555-4555-8555-555555555555',
    })
    expect(calls[0].url).toBe(`${BASE}/api/v1/recycle-bin/purge`)
    expect(calls[0].method).toBe('POST')
    expect(calls[0].body).toEqual({
      items: [{
        domain: 'file', id: '44444444-4444-4444-8444-444444444444',
        expectedDeletedAt: '2026-12-10T03:00:00Z',
      }],
      operationId: '55555555-5555-4555-8555-555555555555',
    })
  })
})
