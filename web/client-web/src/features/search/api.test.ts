import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { clearTokens } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import { searchApi } from './api'

const BASE = 'https://192.0.2.10:5858'
let requests: Array<{ url: string; init?: RequestInit }> = []

beforeEach(() => {
  requests = []
  setApiBase(BASE)
  clearTokens()
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    requests.push({ url: String(input), init })
    return new Response(JSON.stringify({
      code: 0,
      message: 'ok',
      data: {
        items: [],
        page: 1,
        pageSize: 20,
        totalCount: 0,
        totalPages: 0,
        query: '研究',
        scope: 'all',
        match: 'all',
        sort: 'relevance',
        groups: [],
        generatedAt: '2026-11-25T00:00:00Z',
      },
    }), {
      status: 200,
      headers: { 'content-type': 'application/json' },
    })
  }))
})

afterEach(() => {
  vi.unstubAllGlobals()
  setApiBase('')
  clearTokens()
})

describe('searchApi', () => {
  it('sends the unified global-search contract without legacy-only parameters', async () => {
    await searchApi.query({
      q: '研究 方法',
      scope: 'event',
      match: 'any',
      sort: 'recent_edited',
      page: 3,
      pageSize: 50,
    })

    const url = new URL(requests.at(-1)!.url)
    expect(url.origin + url.pathname).toBe(`${BASE}/api/v1/search`)
    expect(url.searchParams.get('q')).toBe('研究 方法')
    expect(url.searchParams.get('scope')).toBe('event')
    expect(url.searchParams.get('match')).toBe('any')
    expect(url.searchParams.get('sort')).toBe('recent_edited')
    expect(url.searchParams.get('page')).toBe('3')
    expect(url.searchParams.get('pageSize')).toBe('50')
    expect(url.searchParams.has('type')).toBe(false)
    expect(url.searchParams.has('limit')).toBe(false)
  })

  it('quotes a result-set revision only when a follow-up page supplies one', async () => {
    await searchApi.query({
      q: '研究',
      scope: 'note',
      match: 'all',
      sort: 'relevance',
      page: 2,
      pageSize: 20,
      resultSetRevision: 'rs-42',
    })
    expect(new URL(requests.at(-1)!.url).searchParams.get('resultSetRevision')).toBe('rs-42')

    await searchApi.query({
      q: '研究',
      scope: 'note',
      match: 'all',
      sort: 'relevance',
      page: 1,
      pageSize: 20,
    })
    expect(new URL(requests.at(-1)!.url).searchParams.has('resultSetRevision')).toBe(false)
  })

  it('sends the explicit note-field scope, including an empty one', async () => {
    await searchApi.query({
      q: '研究',
      scope: 'note',
      match: 'all',
      sort: 'relevance',
      page: 1,
      pageSize: 20,
      noteFields: ['title', 'summary'],
    })
    expect(new URL(requests.at(-1)!.url).searchParams.get('noteFields')).toBe('title,summary')

    await searchApi.query({
      q: '研究',
      scope: 'note',
      match: 'all',
      sort: 'relevance',
      page: 1,
      pageSize: 20,
      noteFields: [],
    })
    const url = new URL(requests.at(-1)!.url)
    expect(url.searchParams.has('noteFields')).toBe(true)
    expect(url.searchParams.get('noteFields')).toBe('')
  })

  it('sends the internal refresh policy on a new first-page snapshot request', async () => {
    await searchApi.query({
      q: '研究',
      scope: 'all',
      match: 'all',
      sort: 'relevance',
      page: 1,
      pageSize: 20,
      refresh: 'none',
    })

    expect(new URL(requests.at(-1)!.url).searchParams.get('refresh')).toBe('none')
  })

  it('reindexes only the requested domain and mode', async () => {
    await searchApi.reindex('event', 'incremental')

    const request = requests.at(-1)!
    expect(request.url).toBe(`${BASE}/api/v1/search/reindex`)
    expect(request.init?.method).toBe('POST')
    expect(JSON.parse(String(request.init?.body))).toEqual({
      domain: 'event',
      mode: 'incremental',
    })
  })
})
