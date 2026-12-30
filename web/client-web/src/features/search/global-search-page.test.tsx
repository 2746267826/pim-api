// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import {
  QueryClient,
  QueryClientProvider,
  onlineManager,
  type InfiniteData,
} from '@tanstack/react-query'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router'
import { ApiError } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import type {
  GlobalSearchResult,
  SearchGroup,
  SearchResult,
} from './types'
import { searchKeys } from './queries'
import { GlobalSearchPage } from './pages/global-search-page'
import { cacheNoteContent } from './local-note-search'
import { saveNoteDraft } from '@/features/native-notes/note-draft-storage'

const searchApiMock = vi.hoisted(() => ({
  query: vi.fn(),
  reindex: vi.fn(),
}))

vi.mock('./api', () => ({ searchApi: searchApiMock }))
vi.mock('@/features/auth/auth-context', () => ({
  useAuth: () => ({ user: { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa' } }),
}))

const NOTE_ID = '11111111-1111-4111-8111-111111111111'
const TASK_ID = '22222222-2222-4222-8222-222222222222'
const EVENT_ID = '33333333-3333-4333-8333-333333333333'

function result(
  domain: SearchResult['domain'],
  id: string,
  title: string,
  url: string,
): SearchResult {
  return {
    moduleName: domain === 'note' ? 'notes' : 'calendar',
    type: domain,
    id,
    title,
    snippet: `${title} 的摘要`,
    url,
    domain,
    score: 90,
    matchedFields: ['标题'],
    fieldLocations: [{ field: 'title', label: '标题' }],
    sourceState: 'server',
    updatedAt: '2026-11-25T08:00:00Z',
    createdAt: '2026-11-20T08:00:00Z',
    sortKey: `${domain}|${id}`,
  }
}

function group(
  domain: SearchGroup['domain'],
  label: string,
  items: SearchResult[],
  totalCount = items.length,
): SearchGroup {
  return { domain, label, totalCount, items }
}

function response(
  groups: SearchGroup[],
  pageNumber = 1,
  totalPages = 1,
): GlobalSearchResult {
  const items = groups.flatMap((item) => item.items)
  return {
    items,
    page: pageNumber,
    pageSize: 20,
    totalCount: groups.reduce((sum, item) => sum + item.totalCount, 0),
    totalPages,
    query: '研究',
    scope: 'all',
    match: 'all',
    sort: 'relevance',
    groups,
    generatedAt: '2026-11-25T09:00:00Z',
    resultSetRevision: 'rs-response-default',
  }
}

function page(entry = '/search?q=%E7%A0%94%E7%A9%B6', existingClient?: QueryClient) {
  const client = existingClient ?? new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  return render(
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={[entry]}>
        <Routes>
          <Route path="/search" element={<><GlobalSearchPage /><LocationProbe /></>} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

function LocationProbe() {
  const location = useLocation()
  return <div data-testid="location">{location.pathname + location.search}</div>
}

function deferred<T>(): {
  promise: Promise<T>
  resolve: (value: T) => void
  reject: (reason: unknown) => void
} {
  let resolve!: (value: T) => void
  let reject!: (reason: unknown) => void
  const promise = new Promise<T>((done, fail) => {
    resolve = done
    reject = fail
  })
  return { promise, resolve, reject }
}

beforeEach(() => {
  vi.resetAllMocks()
  localStorage.clear()
  setApiBase('https://192.0.2.10:5858')
  searchApiMock.reindex.mockImplementation((domain: string, mode: string) => Promise.resolve({
    domains: [{
      domain,
      mode,
      succeeded: true,
      searchIndexId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      attempt: 1,
      affectedCount: 1,
      errorCode: null,
      errorMessage: null,
      requestId: 'req-search-reindex',
      correlationId: 'corr-search-reindex',
      startedAt: '2026-11-25T09:00:00Z',
      completedAt: '2026-11-25T09:00:01Z',
    }],
    completedAt: '2026-11-25T09:00:01Z',
  }))
})

afterEach(() => {
  cleanup()
  setApiBase('')
})

describe('GlobalSearchPage', () => {
  it('renders grouped task, event and note hits and links to the exact objects', async () => {
    searchApiMock.query
      .mockResolvedValueOnce(response([
        group('note', '笔记', [], 43),
        group('task', '任务', [], 1),
        group('event', '日程', [], 1),
      ], 1, 2))
      .mockResolvedValueOnce(response([
        group('note', '笔记', [result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`)], 43),
        group('task', '任务', [{
          ...result('task', TASK_ID, '研究任务', `/tasks?task=${TASK_ID}`),
          fieldLocations: [{ field: 'checklist', label: '清单', index: 2 }],
        }], 1),
        group('event', '日程', [{
          ...result('event', EVENT_ID, '研究日程', `/calendar?event=${EVENT_ID}`),
          fieldLocations: [{ field: 'participants', label: '参与人', sourceId: 'contact-1' }],
          eventOccurrence: {
            eventId: EVENT_ID,
            recurrenceId: '2026-11-25T10:00:00Z',
            seriesMasterId: EVENT_ID,
            startsAt: '2026-11-25T10:00:00Z',
          },
        }], 1),
      ], 2, 2))

    page('/search?q=%E7%A0%94%E7%A9%B6&match=any&sort=recent_edited&page=2')

    expect(await screen.findByText('研究笔记')).toBeTruthy()
    expect(screen.getByText('研究任务')).toBeTruthy()
    expect(screen.getByText('研究日程')).toBeTruthy()
    expect(screen.getByRole('heading', { name: '笔记' })).toBeTruthy()
    expect(screen.getByRole('heading', { name: '任务' })).toBeTruthy()
    expect(screen.getByRole('heading', { name: '日程' })).toBeTruthy()

    expect(screen.getByRole('link', { name: /研究笔记/ }).getAttribute('href'))
      .toBe(`/native-notes?note=${NOTE_ID}&q=%E7%A0%94%E7%A9%B6&scope=all&match=any&sort=recent_edited&page=2&field=title`)
    expect(screen.getByRole('link', { name: /研究任务/ }).getAttribute('href'))
      .toBe(`/tasks?task=${TASK_ID}&q=%E7%A0%94%E7%A9%B6&scope=all&match=any&sort=recent_edited&page=2&field=checklist&index=2`)
    expect(screen.getByRole('link', { name: /研究日程/ }).getAttribute('href'))
      .toBe(`/calendar?event=${EVENT_ID}&occurrence=2026-11-25T10%3A00%3A00Z&q=%E7%A0%94%E7%A9%B6&scope=all&match=any&sort=recent_edited&page=2&field=participants&sourceId=contact-1`)

    expect(searchApiMock.query).toHaveBeenCalledWith(
      {
        q: '研究',
        scope: 'all',
        match: 'any',
        sort: 'recent_edited',
        page: 1,
        pageSize: 20,
      },
      expect.anything(),
    )
    expect(searchApiMock.query).toHaveBeenCalledWith(
      expect.objectContaining({ page: 2 }),
      expect.anything(),
    )
  })

  it('restores a deep page by loading pages 1, 2 and 3 in order', async () => {
    const hit = (id: string, title: string) => result(
      'note',
      id,
      title,
      `/native-notes?note=${id}`,
    )
    searchApiMock.query
      .mockResolvedValueOnce(response([
        group('note', '笔记', [hit(NOTE_ID, '第一页笔记')], 3),
      ], 1, 3))
      .mockResolvedValueOnce(response([
        group('note', '笔记', [hit('77777777-7777-4777-8777-777777777777', '第二页笔记')], 3),
      ], 2, 3))
      .mockResolvedValueOnce(response([
        group('note', '笔记', [hit('88888888-8888-4888-8888-888888888888', '第三页笔记')], 3),
      ], 3, 3))

    page('/search?q=%E7%A0%94%E7%A9%B6&page=3')

    expect(await screen.findByText('第三页笔记')).toBeTruthy()
    expect(screen.getByText('第一页笔记')).toBeTruthy()
    expect(screen.getByText('第二页笔记')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1, 2, 3])
    expect(screen.getByRole('link', { name: /第三页笔记/ }).getAttribute('href'))
      .toContain('page=3')
  })

  it('shows an unknown edit time for a note hit instead of its creation time', async () => {
    const unknownNote = { ...result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`), updatedAt: null }
    const knownTask = result('task', TASK_ID, '研究任务', `/tasks?task=${TASK_ID}`)
    searchApiMock.query.mockResolvedValue(response([
      group('note', '笔记', [unknownNote]),
      group('task', '任务', [knownTask]),
    ]))

    page()

    expect(await screen.findByText('研究笔记')).toBeTruthy()
    expect(screen.getByText('编辑时间未知')).toBeTruthy()
    // 不得回落到该笔记的创建时间（11-20）。
    expect(screen.queryByText(/11.?20/)).toBeNull()
  })

  it('keeps empty input from querying and distinguishes a true no-match result', async () => {
    page('/search')
    expect(screen.getByText('输入关键词开始搜索')).toBeTruthy()
    expect(searchApiMock.query).not.toHaveBeenCalled()

    cleanup()
    searchApiMock.query.mockResolvedValue(response([
      group('note', '笔记', []),
      group('task', '任务', []),
      group('event', '日程', []),
    ]))
    page()
    expect(await screen.findByText('没有找到匹配内容')).toBeTruthy()
  })

  it('searches the same account/server cache offline and says it is not a cloud miss', async () => {
    cacheNoteContent({
      ownerId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      serverBinding: 'https://192.0.2.10:5858',
    }, {
      noteId: NOTE_ID,
      versionId: 'version-offline',
      title: '离线研究笔记',
      createdAt: '2026-11-20T00:00:00Z',
      updatedAt: '2026-11-25T00:00:00Z',
      blocks: [
        { kind: 'photo' },
        { kind: 'markdown', text: '研究 方法 只在本机缓存里' },
      ],
    })
    const online = vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false)
    try {
      page('/search?q=%E7%A0%94%E7%A9%B6')

      expect(await screen.findByText('已断网 · 仅搜索本机缓存')).toBeTruthy()
      expect((await screen.findAllByText('离线研究笔记')).length).toBeGreaterThan(0)
      expect(screen.getByText('本机缓存')).toBeTruthy()
      expect(screen.getByText('本机已读取 1 篇笔记。')).toBeTruthy()
      expect(screen.getByRole('link', { name: /离线研究笔记/ }).getAttribute('href'))
        .toContain(`note=${NOTE_ID}`)
      expect(searchApiMock.query).not.toHaveBeenCalled()
    } finally {
      online.mockRestore()
    }
  })

  it('rebuilds an expired offline snapshot from the local cache before continuing pagination', async () => {
    const online = vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false)
    onlineManager.setOnline(false)
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      for (let index = 0; index < 25; index += 1) {
        cacheNoteContent({
          ownerId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
          serverBinding: 'https://192.0.2.10:5858',
        }, {
          noteId: `11111111-1111-4111-8111-${String(index).padStart(12, '0')}`,
          versionId: `offline-${index}`,
          title: `离线研究笔记 ${index}`,
          blocks: [{ kind: 'markdown', text: '研究 本机缓存' }],
        })
      }

      page('/search?q=%E7%A0%94%E7%A9%B6&scope=note')
      expect(await screen.findByRole('link', { name: /离线研究笔记 0/ })).toBeTruthy()
      expect(screen.getByText('已加载 20 / 25 条')).toBeTruthy()

      await act(async () => {
        await vi.advanceTimersByTimeAsync(30 * 60 * 1000 + 1)
      })
      await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
      expect(await screen.findByText(/搜索结果已变化，旧续页不能继续/)).toBeTruthy()
      expect(screen.getByRole('button', { name: '重新加载搜索结果' })).toBeTruthy()
      expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()

      await userEvent.click(screen.getByRole('button', { name: '重新加载搜索结果' }))
      expect(await screen.findByRole('link', { name: /离线研究笔记 0/ })).toBeTruthy()
      expect(screen.getByRole('button', { name: '加载更多搜索结果' })).toBeTruthy()
      await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
      expect(await screen.findByRole('link', { name: /离线研究笔记 20/ })).toBeTruthy()
      expect(screen.getByText('已加载 25 / 25 条')).toBeTruthy()
      expect(searchApiMock.query).not.toHaveBeenCalled()
    } finally {
      vi.useRealTimers()
      onlineManager.setOnline(true)
      online.mockRestore()
    }
  })

  it('does not send a client-only cache revision when a server refresh follows a network fallback', async () => {
    const online = vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(true)
    searchApiMock.query
      .mockRejectedValueOnce(new ApiError('网络暂不可用'))
      .mockResolvedValueOnce({
        ...response([
          group('note', '笔记', [result('note', NOTE_ID, '联网后更新的结果', `/native-notes?note=${NOTE_ID}`)]),
          group('task', '任务', []),
          group('event', '日程', []),
        ]),
        resultSetRevision: 'r'.repeat(64),
      })

    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      page('/search?q=%E7%A0%94%E7%A9%B6')
      expect(await screen.findByText('云端搜索失败 · 仅显示本机缓存')).toBeTruthy()

      await act(async () => { await vi.advanceTimersByTimeAsync(60_000) })

      expect(await screen.findByText('联网后更新的结果')).toBeTruthy()
      expect(searchApiMock.query).toHaveBeenCalledTimes(2)
      expect(searchApiMock.query.mock.calls[1]?.[0]).toMatchObject({ page: 1, refresh: 'auto' })
      expect(searchApiMock.query.mock.calls[1]?.[0]).not.toHaveProperty('previousResultSetRevision')
    } finally {
      vi.useRealTimers()
      online.mockRestore()
    }
  })

  it('does not turn an empty offline cache into a cloud no-match', async () => {
    const online = vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false)
    try {
      page('/search?q=%E7%A0%94%E7%A9%B6&scope=note')

      expect(await screen.findByText('已断网 · 仅搜索本机缓存')).toBeTruthy()
      expect(await screen.findByText('本机还没有可搜索的笔记缓存')).toBeTruthy()
      expect(screen.getByText(/这不是云端无匹配/)).toBeTruthy()
      expect(screen.queryByText('没有找到匹配内容')).toBeNull()
      expect(searchApiMock.query).not.toHaveBeenCalled()
    } finally {
      online.mockRestore()
    }
  })

  it('runs a cache-only query while the browser is really offline and no API base is saved', async () => {
    setApiBase('')
    cacheNoteContent({
      ownerId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      serverBinding: window.location.origin,
    }, {
      noteId: NOTE_ID,
      versionId: 'version-same-origin',
      title: '同源离线笔记',
      blocks: [{ kind: 'markdown', text: '研究 只存在于同源本机缓存' }],
    })
    const online = vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false)
    onlineManager.setOnline(false)
    try {
      page('/search?q=%E7%A0%94%E7%A9%B6&scope=note')

      expect(await screen.findByText('已断网 · 仅搜索本机缓存')).toBeTruthy()
      expect(await screen.findByText('同源离线笔记')).toBeTruthy()
      expect(screen.getByText('本机缓存')).toBeTruthy()
      expect(searchApiMock.query).not.toHaveBeenCalled()
    } finally {
      onlineManager.setOnline(true)
      online.mockRestore()
    }
  })

  it('includes the latest pending draft and marks it as syncing while offline', async () => {
    saveNoteDraft({
      ownerId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      serverBinding: 'https://192.0.2.10:5858',
      noteId: NOTE_ID,
    }, {
      title: '待同步的离线笔记',
      blocks: [{ kind: 'markdown', id: 'block-offline', text: '研究 新的本机原文' }],
      baseVersionId: 'version-offline',
    })
    const online = vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false)
    try {
      page('/search?q=%E6%96%B0%E7%9A%84%E6%9C%AC%E6%9C%BA%E5%8E%9F%E6%96%87')

      expect(await screen.findByText('待同步的离线笔记')).toBeTruthy()
      expect(screen.getByText('正在同步')).toBeTruthy()
      expect(screen.getByText(/其中 1 篇含本机待同步改动/)).toBeTruthy()
    } finally {
      online.mockRestore()
    }
  })

  it('removes an online hit when the pending draft replaced the old word', async () => {
    cacheNoteContent({
      ownerId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      serverBinding: 'https://192.0.2.10:5858',
    }, {
      noteId: NOTE_ID,
      versionId: 'version-pending',
      title: '研究笔记',
      blocks: [{ kind: 'markdown', text: '旧的云端词语' }],
    })
    saveNoteDraft({
      ownerId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      serverBinding: 'https://192.0.2.10:5858',
      noteId: NOTE_ID,
    }, {
      title: '研究笔记',
      blocks: [{ kind: 'markdown', id: 'block-1', text: '新的本机词语' }],
      baseVersionId: 'version-pending',
    })
    searchApiMock.query.mockResolvedValue(response([
      group('note', '笔记', [result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`)], 1),
      group('task', '任务', []),
      group('event', '日程', []),
    ]))

    page(`/search?q=${encodeURIComponent('旧的云端词语')}&scope=note`)

    expect(await screen.findByText('没有找到匹配内容')).toBeTruthy()
    expect(screen.queryByText('研究笔记')).toBeNull()
  })

  it('adds a pending draft hit that the server has not accepted yet', async () => {
    saveNoteDraft({
      ownerId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      serverBinding: 'https://192.0.2.10:5858',
      noteId: NOTE_ID,
    }, {
      title: '待同步的在线笔记',
      blocks: [{ kind: 'markdown', id: 'block-1', text: '新的本机原文' }],
      baseVersionId: 'version-pending',
    })
    searchApiMock.query.mockResolvedValue(response([
      group('note', '笔记', [], 0),
      group('task', '任务', []),
      group('event', '日程', []),
    ]))

    page(`/search?q=${encodeURIComponent('新的本机原文')}&scope=note`)

    expect(await screen.findByText('待同步的在线笔记')).toBeTruthy()
    expect(screen.getByText('正在同步')).toBeTruthy()
  })

  it('toggles the six note content fields, sends them, and keeps them on return', async () => {
    searchApiMock.query.mockResolvedValue(response([
      group('note', '笔记', [result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`)], 1),
      group('task', '任务', []),
      group('event', '日程', []),
    ]))

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note&noteFields=title')

    expect(await screen.findByText('研究笔记')).toBeTruthy()
    expect(screen.getByRole('button', { name: '标题' }).getAttribute('aria-pressed')).toBe('true')
    expect(screen.getByRole('button', { name: '正文' }).getAttribute('aria-pressed')).toBe('false')
    expect(searchApiMock.query).toHaveBeenCalledWith(
      expect.objectContaining({ noteFields: ['title'] }),
      expect.anything(),
    )
    expect(screen.getByRole('link', { name: /研究笔记/ }).getAttribute('href'))
      .toContain('noteFields=title')

    await userEvent.click(screen.getByRole('button', { name: '正文' }))
    await waitFor(() => expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&scope=note&noteFields=title%2Cbody'))
    expect(searchApiMock.query).toHaveBeenLastCalledWith(
      expect.objectContaining({ noteFields: ['title', 'body'] }),
      expect.anything(),
    )
  })

  it('treats an explicit empty note-field scope as empty instead of all', async () => {
    searchApiMock.query.mockResolvedValue(response([
      group('note', '笔记', [], 0),
      group('task', '任务', []),
      group('event', '日程', []),
    ]))

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note&noteFields=')

    expect(await screen.findByText('笔记内容范围为空')).toBeTruthy()
    expect(screen.queryByText('没有找到匹配内容')).toBeNull()
    expect(searchApiMock.query).toHaveBeenCalledWith(
      expect.objectContaining({ noteFields: [] }),
      expect.anything(),
    )
  })

  it('shows material hit labels and links to the exact pending card identity', async () => {
    const materialHit: SearchResult = {
      ...result('note', NOTE_ID, '材料笔记', `/native-notes?note=${NOTE_ID}`),
      hasConflict: true,
      matchedFields: ['标题', '图片文字', '手写文字'],
      fieldLocations: [
        { field: 'title', label: '标题', versionId: 'current-version' },
        {
          field: 'image',
          label: '图片文字',
          index: 1,
          versionId: 'pending-version',
          sourceId: 'image:block-1',
          excerpt: '图片上的说明：梯度裁剪参数。',
          pending: true,
        },
        {
          field: 'handwriting',
          label: '手写文字',
          index: 2,
          versionId: 'current-version',
          sourceId: 'handwriting:block-2',
          excerpt: '手写：梯度下降。',
        },
      ],
    }
    searchApiMock.query.mockResolvedValue(response([
      group('note', '笔记', [materialHit], 1),
      group('task', '任务', []),
      group('event', '日程', []),
    ]))

    page(`/search?q=${encodeURIComponent('梯度')}&scope=note`)

    expect(await screen.findByText('材料笔记')).toBeTruthy()
    expect(screen.getByText('待确认来源')).toBeTruthy()
    expect(screen.getByText('含冲突候选')).toBeTruthy()
    expect(screen.getByText('命中：图片文字 · 第 1 块 · 待确认')).toBeTruthy()
    expect(screen.getByText('命中：手写文字 · 第 2 块')).toBeTruthy()
    const href = screen.getByRole('link', { name: /材料笔记/ }).getAttribute('href') ?? ''
    const url = new URL(href, 'http://pim.local')
    expect(url.searchParams.get('field')).toBe('image')
    expect(url.searchParams.get('sourceVersion')).toBe('pending-version')
    expect(url.searchParams.get('sourceMaterial')).toBe('image:block-1')
    expect(url.searchParams.get('sourceExcerpt')).toContain('梯度')
    expect(url.searchParams.get('sourcePending')).toBe('1')
    expect(url.searchParams.get('sourceConflict')).toBe('1')
  })

  it('re-queries the same search window after a pending hit returns to search', async () => {
    const client = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    searchApiMock.query.mockResolvedValue(response([
      group('note', '笔记', [result('note', NOTE_ID, '待确认笔记', `/native-notes?note=${NOTE_ID}`)], 1),
      group('task', '任务', []),
      group('event', '日程', []),
    ]))

    const first = page(`/search?q=${encodeURIComponent('梯度')}&scope=note`, client)
    expect(await screen.findByText('待确认笔记')).toBeTruthy()
    expect(searchApiMock.query).toHaveBeenCalledTimes(1)
    first.unmount()

    page(`/search?q=${encodeURIComponent('梯度')}&scope=note`, client)
    expect(await screen.findByText('待确认笔记')).toBeTruthy()
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))
  })

  it('automatically rebuilds the loaded prefix under one new snapshot and keeps the current page', async () => {
    const oldRevision = 'q'.repeat(64)
    const newRevision = 'r'.repeat(64)
    const pageOne = (title: string, revision: string) => ({
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, title, `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: revision,
    })
    const pageTwo = (title: string, revision: string) => ({
      ...response([
        group('note', '笔记', [result('note', TASK_ID, title, `/native-notes?note=${TASK_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 45,
      resultSetRevision: revision,
    })
    searchApiMock.query
      .mockResolvedValueOnce(pageOne('旧第一页', oldRevision))
      .mockResolvedValueOnce(pageTwo('旧第二页', oldRevision))
      .mockResolvedValueOnce(pageOne('新第一页', newRevision))
      .mockResolvedValueOnce(pageTwo('新第二页', newRevision))

    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      page('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created&page=2')
      expect(await screen.findByText('旧第二页')).toBeTruthy()

      await act(async () => { await vi.advanceTimersByTimeAsync(60_000) })

      expect(await screen.findByText('新第二页')).toBeTruthy()
      expect(screen.getByText('新第一页')).toBeTruthy()
      expect(screen.queryByText('旧第一页')).toBeNull()
      expect(screen.queryByText('旧第二页')).toBeNull()
      expect(screen.getByTestId('location').textContent)
        .toBe('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created&page=2')
      expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1, 2])
      expect(searchApiMock.query.mock.calls[2]?.[0]).toMatchObject({ page: 1, refresh: 'auto' })
      expect(searchApiMock.query.mock.calls[3]?.[0]).toMatchObject({
        page: 2,
        refresh: 'none',
        resultSetRevision: newRevision,
      })
    } finally {
      vi.useRealTimers()
    }
  })

  it('automatically removes a result after its refreshed snapshot no longer contains it', async () => {
    const previous = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '已删除的命中', `/native-notes?note=${NOTE_ID}`)], 1),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      totalCount: 1,
      totalPages: 1,
      resultSetRevision: 's'.repeat(64),
    }
    const current = {
      ...response([
        group('note', '笔记', []),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      totalCount: 0,
      totalPages: 0,
      resultSetRevision: 't'.repeat(64),
    }
    searchApiMock.query
      .mockResolvedValueOnce(previous)
      .mockResolvedValueOnce(current)

    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      page('/search?q=%E7%A0%94%E7%A9%B6&scope=note&match=any&sort=recent_edited')
      expect(await screen.findByText('已删除的命中')).toBeTruthy()

      await act(async () => { await vi.advanceTimersByTimeAsync(60_000) })

      expect(await screen.findByText('没有找到匹配内容')).toBeTruthy()
      expect(screen.queryByText('已删除的命中')).toBeNull()
      expect(screen.getByTestId('location').textContent)
        .toBe('/search?q=%E7%A0%94%E7%A9%B6&scope=note&match=any&sort=recent_edited')
      expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 1])
    } finally {
      vi.useRealTimers()
    }
  })

  it('reindexes only the failed domain and keeps other domains from the prior snapshot', async () => {
    const firstPageNotes = [
      result('note', NOTE_ID, '旧第一页笔记', '/native-notes?note=' + NOTE_ID),
      ...Array.from({ length: 19 }, (_, index) => result(
        'note',
        `88888888-8888-4888-8888-${String(index).padStart(12, '0')}`,
        `旧第一页补充笔记 ${index}`,
        `/native-notes?note=extra-${index}`,
      )),
    ]
    const first = {
      ...response([
        group('note', '笔记', firstPageNotes, 21),
        group('task', '任务', []),
        group('event', '日程', [], 1),
      ], 1, 2),
      totalCount: 22,
      resultSetRevision: 'rs-before-reindex',
    }
    const secondFailed = {
      ...response([
        group('note', '笔记', [result('note', TASK_ID, '旧第二页笔记', '/native-notes?note=' + TASK_ID)], 21),
        group('task', '任务', []),
        {
          domain: 'event' as const,
          label: '日程',
          totalCount: 1,
          items: [],
          failure: {
            code: '50301',
            message: '日程服务暂时不可用',
            correlationId: 'corr-event-index',
            retryable: true,
          },
        },
      ], 2, 2),
      totalCount: 22,
      resultSetRevision: 'rs-before-reindex',
    }
    const rebuiltEvents = {
      ...response([
        group('event', '日程', [result('event', EVENT_ID, '重建后的日程', '/calendar?event=' + EVENT_ID)]),
      ]),
      scope: 'event',
      totalCount: 1,
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondFailed)
      .mockResolvedValueOnce(rebuiltEvents)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    expect(await screen.findByText('旧第一页笔记')).toBeTruthy()
    expect(await screen.findByText('旧第二页笔记')).toBeTruthy()
    expect(await screen.findByText('日程服务暂时不可用')).toBeTruthy()
    expect(screen.getByText('已加载 21 / 22 条')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('旧第一页笔记')).toBeTruthy()
    expect(await screen.findByText('旧第二页笔记')).toBeTruthy()
    expect(await screen.findByText('重建后的日程')).toBeTruthy()
    expect(screen.queryByText('日程服务暂时不可用')).toBeNull()
    expect(searchApiMock.reindex).toHaveBeenCalledWith(
      'event',
      'incremental',
      expect.objectContaining({ signal: expect.any(AbortSignal) }),
    )

    const calls = searchApiMock.query.mock.calls.map((call) => call[0])
    expect(calls.map((call) => call.page)).toEqual([1, 2, 1])
    expect(calls[2]).toMatchObject({ page: 1, scope: 'event', refresh: 'none' })
    expect(calls[2]?.resultSetRevision).toBeUndefined()
    expect(screen.getByText('已加载 22 / 22 条')).toBeTruthy()
    expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&page=2')
  })

  it('discards a late automatic snapshot refresh after a domain retry starts', async () => {
    const delayedRefresh = deferred<GlobalSearchResult>()
    const initial = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '重试前的笔记', `/native-notes?note=${NOTE_ID}`)], 1),
        group('task', '任务', []),
        {
          domain: 'event' as const,
          label: '日程',
          totalCount: 0,
          items: [],
          failure: {
            code: '50301',
            message: '日程索引刷新失败',
            correlationId: 'corr-event-before-retry',
            retryable: true,
          },
        },
      ]),
      resultSetRevision: 'rs-before-event-retry',
    }
    const lateSnapshot = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '迟到的旧快照', `/native-notes?note=${NOTE_ID}`)], 1),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      resultSetRevision: 'rs-late-old-refresh',
    }
    const rebuiltSnapshot = {
      ...response([
        group('event', '日程', [result('event', EVENT_ID, '领域重试后的日程', `/calendar?event=${EVENT_ID}`)], 1),
      ]),
      scope: 'event',
      totalCount: 1,
      resultSetRevision: 'rs-after-event-retry',
    }
    searchApiMock.query
      .mockResolvedValueOnce(initial)
      .mockImplementationOnce(() => delayedRefresh.promise)
      .mockResolvedValueOnce(rebuiltSnapshot)

    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      page()
      expect(await screen.findByText('重试前的笔记')).toBeTruthy()
      await act(async () => { await vi.advanceTimersByTimeAsync(60_000) })
      await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))
      expect(searchApiMock.query.mock.calls[1]?.[0]).toMatchObject({ page: 1, refresh: 'auto' })

      await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

      expect(await screen.findByText('领域重试后的日程')).toBeTruthy()
      expect(screen.getByText('重试前的笔记')).toBeTruthy()
      await act(async () => { delayedRefresh.resolve(lateSnapshot) })

      expect(screen.getByText('领域重试后的日程')).toBeTruthy()
      expect(screen.getByText('重试前的笔记')).toBeTruthy()
      expect(screen.queryByText('迟到的旧快照')).toBeNull()
      expect(searchApiMock.reindex).toHaveBeenCalledWith(
        'event',
        'incremental',
        expect.objectContaining({ signal: expect.any(AbortSignal) }),
      )
      expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 1, 1])
    } finally {
      vi.useRealTimers()
    }
  })

  it('preserves the displayed query data and shows reindex diagnostics when one domain rebuild fails', async () => {
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '最后一次成功的笔记', '/native-notes?note=' + NOTE_ID)], 1),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 2),
      totalCount: 1,
      resultSetRevision: 'rs-last-good',
    }
    const failedSecond = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 1,
          items: [],
          failure: {
            code: '50301',
            message: '笔记服务暂时不可用',
            correlationId: 'corr-note-query',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 2),
      totalCount: 1,
      resultSetRevision: 'rs-last-good',
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(failedSecond)
    searchApiMock.reindex.mockResolvedValueOnce({
      domains: [{
        domain: 'note',
        mode: 'incremental',
        succeeded: false,
        searchIndexId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
        attempt: 4,
        affectedCount: 0,
        errorCode: '50342',
        errorMessage: '索引增量重建失败，已保留最后一次成功索引',
        requestId: 'req-note-reindex-failed',
        correlationId: 'corr-note-reindex-failed',
        startedAt: '2026-11-25T09:00:00Z',
        completedAt: '2026-11-25T09:00:01Z',
      }],
      completedAt: '2026-11-25T09:00:01Z',
    })

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note&page=2')

    expect(await screen.findByText('最后一次成功的笔记')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('索引增量重建失败，已保留最后一次成功索引')).toBeTruthy()
    expect(screen.getByText('最后一次成功的笔记')).toBeTruthy()
    expect(screen.getByText(/错误码 50342/)).toBeTruthy()
    expect(screen.getByText(/requestId req-note-reindex-failed/)).toBeTruthy()
    expect(screen.getByText(/corr-note-reindex-failed/)).toBeTruthy()
    expect(searchApiMock.reindex).toHaveBeenCalledWith(
      'note',
      'incremental',
      expect.objectContaining({ signal: expect.any(AbortSignal) }),
    )
    expect(searchApiMock.query).toHaveBeenCalledTimes(2)
  })

  it('keeps the old result set if a rebuilt continuation changes revision', async () => {
    const initialFirst = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '旧第一页笔记', '/native-notes?note=' + NOTE_ID)], 2),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 2),
      resultSetRevision: 'rs-old-snapshot',
    }
    const initialSecond = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 2,
          items: [],
          failure: {
            code: '50301',
            message: '续页笔记服务暂时不可用',
            correlationId: 'corr-page-two-failure',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 2),
      resultSetRevision: 'rs-old-snapshot',
    }
    const rebuiltFirst = {
      ...response([
        group('note', '笔记', [result('note', TASK_ID, '新第一页笔记', '/native-notes?note=' + TASK_ID)], 2),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 2),
      resultSetRevision: 'rs-new-snapshot',
    }
    const changedSecond = {
      ...response([
        group('note', '笔记', [result('note', EVENT_ID, '不一致的第二页', '/native-notes?note=' + EVENT_ID)], 2),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 2),
      resultSetRevision: 'rs-another-snapshot',
    }
    searchApiMock.query
      .mockResolvedValueOnce(initialFirst)
      .mockResolvedValueOnce(initialSecond)
      .mockResolvedValueOnce(rebuiltFirst)
      .mockResolvedValueOnce(changedSecond)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    expect(await screen.findByText('旧第一页笔记')).toBeTruthy()
    expect(await screen.findByText('续页笔记服务暂时不可用')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText(/搜索结果已变化，无法恢复完整分页快照/)).toBeTruthy()
    expect(screen.getByText(/错误码 40901/)).toBeTruthy()
    expect(screen.getByText('旧第一页笔记')).toBeTruthy()
    expect(screen.queryByText('新第一页笔记')).toBeNull()
    expect(screen.queryByText('不一致的第二页')).toBeNull()
    const calls = searchApiMock.query.mock.calls.map((call) => call[0])
    expect(calls.map((call) => call.page)).toEqual([1, 2, 1, 2])
    expect(calls[2]).toMatchObject({ page: 1, refresh: 'none' })
    expect(calls[2]?.resultSetRevision).toBeUndefined()
    expect(calls[3]).toMatchObject({
      page: 2,
      refresh: 'none',
      resultSetRevision: 'rs-new-snapshot',
    })
  })

  it('does not report every domain as failed when page 2 fails after page 1 returned results', async () => {
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '第一页笔记', `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      totalCount: 45,
      totalPages: 3,
    }
    const failedGroup = (
      domain: 'note' | 'task' | 'event',
      label: string,
      message: string,
    ) => ({
      domain,
      label,
      totalCount: 0,
      items: [],
      failure: {
        code: '50301',
        message,
        correlationId: `corr-page2-${domain}`,
        retryable: true,
      },
    })
    const secondFailed = {
      ...response([
        failedGroup('note', '笔记', '笔记服务暂时不可用'),
        failedGroup('task', '任务', '任务服务暂时不可用'),
        failedGroup('event', '日程', '日程服务暂时不可用'),
      ], 2, 3),
      totalCount: 45,
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondFailed)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    expect(screen.getByText('任务服务暂时不可用')).toBeTruthy()
    expect(screen.getByText('日程服务暂时不可用')).toBeTruthy()
    expect(screen.getByText(/已保留此前加载的 1 条结果/)).toBeTruthy()
    expect(screen.getByText('已加载 1 / 45 条')).toBeTruthy()
    expect(screen.queryByText(/所有领域暂时不可用/)).toBeNull()
  })

  it('rebuilds pages 1 through 3 after reindexing a domain failure on page 3', async () => {
    const hit = (id: string, title: string) => result('note', id, title, '/native-notes?note=' + id)
    const first = { ...response([group('note', '笔记', [hit(NOTE_ID, '第一页笔记')], 45)], 1, 3), resultSetRevision: 'rs-old-page-three' }
    const second = { ...response([group('note', '笔记', [hit(TASK_ID, '第二页笔记')], 45)], 2, 3), resultSetRevision: 'rs-old-page-three' }
    const thirdFailed = {
      ...response([{
        domain: 'note' as const,
        label: '笔记',
        totalCount: 45,
        items: [],
        failure: {
          code: '50301',
          message: '第三页笔记服务暂时不可用',
          correlationId: 'corr-page3',
          retryable: true,
        },
      }], 3, 3),
      totalCount: 45,
      resultSetRevision: 'rs-old-page-three',
    }
    const revision = 'rs-new-page-three'
    const refreshedFirst = { ...response([group('note', '笔记', [hit(NOTE_ID, '新第一页笔记')], 45)], 1, 3), resultSetRevision: revision }
    const refreshedSecond = { ...response([group('note', '笔记', [hit(TASK_ID, '新第二页笔记')], 45)], 2, 3), resultSetRevision: revision }
    const refreshedThird = { ...response([group('note', '笔记', [hit(EVENT_ID, '第三页笔记')], 45)], 3, 3), resultSetRevision: revision }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(second)
      .mockResolvedValueOnce(thirdFailed)
      .mockResolvedValueOnce(refreshedFirst)
      .mockResolvedValueOnce(refreshedSecond)
      .mockResolvedValueOnce(refreshedThird)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=3')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText('第二页笔记')).toBeTruthy()
    expect(await screen.findByText('第三页笔记服务暂时不可用')).toBeTruthy()
    expect(screen.getByText(/已保留此前加载的 2 条结果/)).toBeTruthy()
    expect(screen.getByText(/共 45 条/)).toBeTruthy()
    expect(screen.getByText('已加载 2 / 45 条')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('第三页笔记')).toBeTruthy()
    expect(screen.getByText('新第一页笔记')).toBeTruthy()
    expect(screen.getByText('新第二页笔记')).toBeTruthy()
    expect(screen.queryByText('第一页笔记')).toBeNull()
    expect(screen.queryByText('第二页笔记')).toBeNull()
    expect(screen.queryByText('第三页笔记服务暂时不可用')).toBeNull()
    expect(screen.getByText('已加载 3 / 45 条')).toBeTruthy()
    expect(searchApiMock.reindex).toHaveBeenCalledWith(
      'note',
      'incremental',
      expect.objectContaining({ signal: expect.any(AbortSignal) }),
    )
    const calls = searchApiMock.query.mock.calls.map((call) => call[0])
    expect(calls.map((call) => call.page)).toEqual([1, 2, 3, 1, 2, 3])
    expect(calls[3]).toMatchObject({ page: 1, refresh: 'none' })
    expect(calls[3]?.resultSetRevision).toBeUndefined()
    expect(calls[4]).toMatchObject({ page: 2, refresh: 'none', resultSetRevision: revision })
    expect(calls[5]).toMatchObject({ page: 3, refresh: 'none', resultSetRevision: revision })
  })

  it('links a note that hit both body and tags to the body block', async () => {
    searchApiMock.query.mockResolvedValue(response([
      group('note', '笔记', [{
        ...result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`),
        matchedFields: ['标签', '正文'],
        fieldLocations: [
          { field: 'tags', label: '标签' },
          { field: 'body', label: '正文', index: 2 },
        ],
      }], 1),
      group('task', '任务', []),
      group('event', '日程', []),
    ]))

    page()

    expect(await screen.findByText('研究笔记')).toBeTruthy()
    const href = new URL(
      screen.getByRole('link', { name: /研究笔记/ }).getAttribute('href')!,
      'http://pim.local',
    )
    expect(href.searchParams.get('field')).toBe('body')
    expect(href.searchParams.get('index')).toBe('2')
  })

  it('appends the next batch without dropping the first page and sends the next page to the API', async () => {
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      totalCount: 45,
      totalPages: 3,
    }
    const second = {
      ...response([
        group('note', '笔记', [result('note', '77777777-7777-4777-8777-777777777777', '研究第二篇', '/native-notes?note=77777777-7777-4777-8777-777777777777')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      page: 2,
      totalCount: 45,
      totalPages: 3,
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(second)

    page('/search?q=%E7%A0%94%E7%A9%B6')

    expect(await screen.findByText('研究笔记')).toBeTruthy()
    expect(screen.getByText('已加载 1 / 45 条')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))

    await waitFor(() => expect(searchApiMock.query).toHaveBeenLastCalledWith(
      expect.objectContaining({ q: '研究', page: 2, pageSize: 20 }),
      expect.anything(),
    ))
    expect(await screen.findByText('研究第二篇')).toBeTruthy()
    expect(screen.getByText('研究笔记')).toBeTruthy()
    expect(screen.getByText('已加载 2 / 45 条')).toBeTruthy()
  })

  it('writes the loaded page back to the URL so a reload restores the same result window', async () => {
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      totalCount: 45,
      totalPages: 3,
    }
    const second = {
      ...response([
        group('note', '笔记', [result('note', '77777777-7777-4777-8777-777777777777', '研究第二篇', '/native-notes?note=77777777-7777-4777-8777-777777777777')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      page: 2,
      totalCount: 45,
      totalPages: 3,
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(second)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note')

    expect(await screen.findByText('研究笔记')).toBeTruthy()
    expect(screen.getByTestId('location').textContent).toBe('/search?q=%E7%A0%94%E7%A9%B6&scope=note')
    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))

    expect(await screen.findByText('研究第二篇')).toBeTruthy()
    await waitFor(() => expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&scope=note&page=2'))
  })

  it('does not write an old filter back when a pending append finishes after a filter switch', async () => {
    let resolveOldPage!: (value: GlobalSearchResult) => void
    const oldPagePending = new Promise<GlobalSearchResult>((resolve) => {
      resolveOldPage = resolve
    })
    const noteFirst = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      totalCount: 45,
      totalPages: 3,
    }
    const noteSecond = {
      ...response([
        group('note', '笔记', [result('note', '77777777-7777-4777-8777-777777777777', '研究第二篇', '/native-notes?note=77777777-7777-4777-8777-777777777777')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      page: 2,
      totalCount: 45,
      totalPages: 3,
    }
    const taskFirst = response([
      group('note', '笔记', []),
      group('task', '任务', [result('task', TASK_ID, '研究任务', `/tasks?task=${TASK_ID}`)], 1),
      group('event', '日程', []),
    ])
    searchApiMock.query
      .mockResolvedValueOnce(noteFirst)
      .mockImplementationOnce(() => oldPagePending)
      .mockResolvedValueOnce(taskFirst)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note')

    expect(await screen.findByText('研究笔记')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))
    await userEvent.click(screen.getByRole('button', { name: '任务' }))

    expect(await screen.findByText('研究任务')).toBeTruthy()
    expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&scope=task')

    await act(async () => resolveOldPage(noteSecond))

    await waitFor(() => expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&scope=task'))
    expect(screen.getByText('研究任务')).toBeTruthy()
    expect(screen.queryByText('研究第二篇')).toBeNull()
  })

  it('keeps loaded results when appending the next batch fails, then retries the same next page', async () => {
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      totalCount: 45,
      totalPages: 3,
    }
    const second = {
      ...response([
        group('note', '笔记', [result('note', '77777777-7777-4777-8777-777777777777', '研究第二篇', '/native-notes?note=77777777-7777-4777-8777-777777777777')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      page: 2,
      totalCount: 45,
      totalPages: 3,
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockRejectedValueOnce(new ApiError('分批加载超时', 50401, 504, null, null, 'corr-append'))
      .mockResolvedValueOnce(second)

    page('/search?q=%E7%A0%94%E7%A9%B6')

    expect(await screen.findByText('研究笔记')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('分批加载超时')).toBeTruthy()
    expect(screen.getByText('研究笔记')).toBeTruthy()
    expect(screen.getByText(/corr-append/)).toBeTruthy()
    expect(screen.getByTestId('location').textContent).toBe('/search?q=%E7%A0%94%E7%A9%B6')

    await userEvent.click(screen.getByRole('button', { name: '重试加载' }))
    expect(await screen.findByText('研究第二篇')).toBeTruthy()
    expect(screen.getByText('研究笔记')).toBeTruthy()
    await waitFor(() => expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&page=2'))
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1, 2, 2])
    expect(searchApiMock.query).toHaveBeenCalledTimes(3)
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).toMatchObject({ page: 2, pageSize: 20 })
  })

  it('retries the same failed page from a deep link without advancing the URL', async () => {
    const hit = (id: string, title: string) => result(
      'note',
      id,
      title,
      `/native-notes?note=${id}`,
    )
    const first = response([
      group('note', '笔记', [hit(NOTE_ID, '第一页笔记')], 45),
      group('task', '任务', []),
      group('event', '日程', []),
    ], 1, 3)
    const second = response([
      group('note', '笔记', [hit('77777777-7777-4777-8777-777777777777', '第二页笔记')], 45),
      group('task', '任务', []),
      group('event', '日程', []),
    ], 2, 3)
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockRejectedValueOnce(new ApiError('第二页加载超时', 50401, 504, null, null, 'corr-deep-append'))
      .mockResolvedValueOnce(second)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText('第二页加载超时')).toBeTruthy()
    expect(screen.getByTestId('location').textContent).toBe('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    await userEvent.click(screen.getByRole('button', { name: '重试加载' }))
    expect(await screen.findByText('第二页笔记')).toBeTruthy()
    expect(screen.getByText('第一页笔记')).toBeTruthy()
    expect(screen.getByTestId('location').textContent).toBe('/search?q=%E7%A0%94%E7%A9%B6&page=2')
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1, 2, 2])
    expect(searchApiMock.query).toHaveBeenCalledTimes(3)
  })

  it('restores page 3 after retrying a failed intermediate page 2 without moving the URL back', async () => {
    const hit = (id: string, title: string) => result(
      'note',
      id,
      title,
      `/native-notes?note=${id}`,
    )
    const first = response([
      group('note', '笔记', [hit(NOTE_ID, '第一页笔记')], 45),
      group('task', '任务', []),
      group('event', '日程', []),
    ], 1, 3)
    const second = response([
      group('note', '笔记', [hit('77777777-7777-4777-8777-777777777777', '第二页笔记')], 45),
      group('task', '任务', []),
      group('event', '日程', []),
    ], 2, 3)
    const third = response([
      group('note', '笔记', [hit('88888888-8888-4888-8888-888888888888', '第三页笔记')], 45),
      group('task', '任务', []),
      group('event', '日程', []),
    ], 3, 3)
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockRejectedValueOnce(new ApiError('第二页加载超时', 50401, 504, null, null, 'corr-deep-page3'))
      .mockResolvedValueOnce(second)
      .mockResolvedValueOnce(third)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=3')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText('第二页加载超时')).toBeTruthy()
    expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&page=3')

    await userEvent.click(screen.getByRole('button', { name: '重试加载' }))

    expect(await screen.findByText('第二页笔记')).toBeTruthy()
    expect(await screen.findByText('第三页笔记')).toBeTruthy()
    expect(screen.getByText('第一页笔记')).toBeTruthy()
    expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&page=3')
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1, 2, 2, 3])
  })

  it('keeps loaded rows on a changed result revision and reopens from page 1', async () => {
    const hit = (id: string, title: string) => result(
      'note',
      id,
      title,
      `/native-notes?note=${id}`,
    )
    const first = {
      ...response([
        group('note', '笔记', [hit(NOTE_ID, '第一页笔记')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      resultSetRevision: 'rs-old',
    }
    const fresh = {
      ...response([
        group('note', '笔记', [hit('99999999-9999-4999-8999-999999999999', '重新加载的第一页')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      resultSetRevision: 'rs-new',
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockRejectedValueOnce(new ApiError(
        '结果集已变化，请从第一页重新加载',
        40901,
        409,
        null,
        null,
        'corr-revision-409',
      ))
      .mockResolvedValueOnce(fresh)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText(/搜索结果已变化，旧续页不能继续/)).toBeTruthy()
    expect(screen.getByText(/HTTP 409/)).toBeTruthy()
    expect(screen.getByText(/40901/)).toBeTruthy()
    expect(screen.getByText(/corr-revision-409/)).toBeTruthy()
    // The loaded row and its browsing context survive until the user reopens.
    expect(screen.getByText('第一页笔记')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()
    expect(screen.queryByRole('button', { name: '重试加载' })).toBeNull()
    expect(screen.getByTestId('location').textContent).toBe('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    await userEvent.click(screen.getByRole('button', { name: '重新加载搜索结果' }))

    expect(await screen.findByText('重新加载的第一页')).toBeTruthy()
    expect(screen.queryByText('第一页笔记')).toBeNull()
    await waitFor(() => expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6'))
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).not.toHaveProperty('resultSetRevision')
  })

  it('rebuilds every page after a failed domain recovers with its full total', async () => {
    const hit = (id: string, title: string) => result(
      'note',
      id,
      title,
      `/native-notes?note=${id}`,
    )
    // The real API only counts healthy domains, so a failed note domain collapses
    // totalCount/totalPages for the requested scope instead of reporting 45/3.
    const collapsedFirst = response([
      {
        domain: 'note' as const,
        label: '笔记',
        totalCount: 0,
        items: [],
        failure: {
          code: '50301',
          message: '笔记服务暂时不可用',
          correlationId: 'corr-collapsed',
          retryable: true,
        },
      },
    ], 1, 0)
    const recoveredRevision = 'rs-recovered-note-domain'
    const recoveredItems = Array.from({ length: 45 }, (_, index) => hit(
      `88888888-8888-4888-8888-${String(index).padStart(12, '0')}`,
      `研究笔记 ${index + 1}`,
    ))
    const recoveredFirst = {
      ...response([group('note', '笔记', recoveredItems.slice(0, 20), 45)], 1, 3),
      resultSetRevision: recoveredRevision,
    }
    const recoveredSecond = {
      ...response([group('note', '笔记', recoveredItems.slice(20, 40), 45)], 2, 3),
      resultSetRevision: recoveredRevision,
    }
    const recoveredThird = {
      ...response([group('note', '笔记', recoveredItems.slice(40), 45)], 3, 3),
      resultSetRevision: recoveredRevision,
    }
    searchApiMock.query
      .mockResolvedValueOnce(collapsedFirst)
      .mockResolvedValueOnce(recoveredFirst)
      .mockResolvedValueOnce(recoveredSecond)
      .mockResolvedValueOnce(recoveredThird)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note')

    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('研究笔记 1')).toBeTruthy()
    expect(await screen.findByText('研究笔记 45')).toBeTruthy()
    expect(screen.getByText('已加载 45 / 45 条')).toBeTruthy()
    expect(searchApiMock.reindex).toHaveBeenCalledWith(
      'note',
      'incremental',
      expect.objectContaining({ signal: expect.any(AbortSignal) }),
    )
    expect(searchApiMock.query.mock.calls[1]?.[0]).toMatchObject({ page: 1, refresh: 'none' })
    expect(searchApiMock.query.mock.calls[1]?.[0].resultSetRevision).toBeUndefined()
    expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1, 1, 2, 3])
    expect(searchApiMock.query.mock.calls[2]?.[0]).toMatchObject({
      page: 2,
      resultSetRevision: recoveredRevision,
    })
    expect(searchApiMock.query.mock.calls[3]?.[0]).toMatchObject({
      page: 3,
      resultSetRevision: recoveredRevision,
    })
    await waitFor(() => expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&scope=note&page=3'))
  })

  it('shows the server correlation id when the aggregate request fails', async () => {
    searchApiMock.query.mockRejectedValue(
      new ApiError('搜索服务暂时不可用', 50001, 503, null, null, 'corr-global-q08'),
    )

    page()

    expect(await screen.findByText('搜索服务暂时不可用')).toBeTruthy()
    expect(screen.getByText(/错误码 50001/)).toBeTruthy()
    expect(screen.getByText(/corr-global-q08/)).toBeTruthy()
    expect(screen.getByRole('button', { name: /重试查询/ })).toBeTruthy()
  })

  it('hides the domain retry action when the failure is not retryable', async () => {
    searchApiMock.query.mockResolvedValue(response([
      group('note', '笔记', []),
      group('task', '任务', []),
      {
        domain: 'event',
        label: '日程',
        totalCount: 0,
        items: [],
        failure: {
          code: '40001',
          message: '日程搜索参数无效',
          correlationId: 'corr-no-retry',
          retryable: false,
        },
      },
    ]))

    page()

    expect(await screen.findByText('日程搜索参数无效')).toBeTruthy()
    expect(screen.queryByRole('button', { name: /重试该领域/ })).toBeNull()
  })

  it('aborts an in-flight domain reindex when the server binding changes', async () => {
    const retryGate = deferred<{ domains: []; completedAt: string }>()
    let resolveNewSearch!: (value: GlobalSearchResult) => void
    const failed = response([
      group('note', '笔记', [result('note', NOTE_ID, '研究笔记', '/native-notes?note=' + NOTE_ID)]),
      group('task', '任务', []),
      {
        domain: 'event',
        label: '日程',
        totalCount: 0,
        items: [],
        failure: {
          code: '50301',
          message: '日程服务暂时不可用',
          correlationId: 'corr-stale',
          retryable: true,
        },
      },
    ])
    const empty = response([
      group('note', '笔记', []),
      group('task', '任务', []),
      group('event', '日程', []),
    ])
    searchApiMock.query
      .mockResolvedValueOnce(failed)
      .mockImplementationOnce(() => new Promise((resolve) => {
        resolveNewSearch = resolve
      }))
    searchApiMock.reindex.mockImplementationOnce(() => retryGate.promise)

    page()
    expect(await screen.findByText('研究笔记')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    await waitFor(() => expect(searchApiMock.reindex).toHaveBeenCalledTimes(1))
    const retrySignal = searchApiMock.reindex.mock.calls[0]![2]!.signal as AbortSignal
    expect(retrySignal.aborted).toBe(false)

    act(() => setApiBase('https://198.51.100.20:5858'))
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))
    await waitFor(() => expect(retrySignal.aborted).toBe(true))

    await act(async () => retryGate.resolve({ domains: [], completedAt: '2026-11-25T09:00:01Z' }))
    await act(async () => resolveNewSearch(empty))

    expect(await screen.findByText('没有找到匹配内容')).toBeTruthy()
    expect(screen.queryByText('研究笔记')).toBeNull()
  })

  it('quotes the cross-domain revision on append and reopens on explicit HTTP 409 business code 40901', async () => {
    const hit = (id: string, title: string) => result(
      'note',
      id,
      title,
      `/native-notes?note=${id}`,
    )
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '第一页笔记', `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', [result('task', TASK_ID, '第一页任务', `/calendar?task=${TASK_ID}`)], 45),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'a'.repeat(64),
    }
    const reopened = {
      ...response([
        group('note', '笔记', [hit('99999999-9999-4999-8999-999999999999', '重新加载的第一页')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'b'.repeat(64),
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockRejectedValueOnce(new ApiError(
        '搜索结果已更新，请从第一页重新搜索',
        40901,
        409,
        null,
        null,
        'corr-cross-40901',
      ))
      .mockResolvedValueOnce(reopened)

    page('/search?q=%E7%A0%94%E7%A9%B6')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(screen.getByText('第一页任务')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))

    expect(searchApiMock.query).toHaveBeenNthCalledWith(
      2,
      expect.objectContaining({ page: 2, resultSetRevision: 'a'.repeat(64) }),
      expect.anything(),
    )
    expect(await screen.findByText(/搜索结果已变化，旧续页不能继续/)).toBeTruthy()
    expect(screen.getByText(/HTTP 409 \/ 40901/)).toBeTruthy()
    expect(screen.getByText(/corr-cross-40901/)).toBeTruthy()
    expect(screen.queryByRole('button', { name: /重试加载/ })).toBeNull()
    expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '重新加载搜索结果' }))
    expect(await screen.findByText('重新加载的第一页')).toBeTruthy()
    expect(screen.queryByText('第一页笔记')).toBeNull()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).not.toHaveProperty('resultSetRevision')
  })

  it('treats a 40901 group failure as an expired page and reopens from page 1', async () => {
    const hit = (id: string, title: string) => result(
      'note',
      id,
      title,
      `/native-notes?note=${id}`,
    )
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '第一页笔记', `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'c'.repeat(64),
    }
    const secondStale = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '40901',
            message: '搜索结果已变化',
            correlationId: 'corr-group-40901',
            retryable: false,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 45,
      resultSetRevision: 'c'.repeat(64),
    }
    const reopened = {
      ...response([
        group('note', '笔记', [hit('99999999-9999-4999-8999-999999999999', '重新加载的第一页')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'd'.repeat(64),
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondStale)
      .mockResolvedValueOnce(reopened)

    page('/search?q=%E7%A0%94%E7%A9%B6')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))

    expect(await screen.findByText(/搜索结果已变化，旧续页不能继续/)).toBeTruthy()
    expect(screen.getByText(/corr-group-40901/)).toBeTruthy()
    expect(searchApiMock.query).toHaveBeenNthCalledWith(
      2,
      expect.objectContaining({ page: 2, resultSetRevision: 'c'.repeat(64) }),
      expect.anything(),
    )
    expect(screen.queryByRole('button', { name: /重试该领域/ })).toBeNull()
    expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '重新加载搜索结果' }))
    expect(await screen.findByText('重新加载的第一页')).toBeTruthy()
    expect(screen.queryByText('第一页笔记')).toBeNull()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1])
  })

  it('keeps malformed-time validation failures ordinary and does not report them as expired', async () => {
    searchApiMock.query.mockRejectedValue(
      new ApiError('时间范围无效', 40001, 400, null, null, 'corr-bad-time'),
    )

    page('/search?q=%E7%A0%94%E7%A9%B6')

    expect(await screen.findByText('时间范围无效')).toBeTruthy()
    expect(screen.getByText(/错误码 40001/)).toBeTruthy()
    expect(screen.getByText(/corr-bad-time/)).toBeTruthy()
    expect(screen.queryByText(/搜索结果已变化，旧续页不能继续/)).toBeNull()
    expect(screen.queryByRole('button', { name: '重新加载搜索结果' })).toBeNull()
  })

  it('stops deep-link restore at an explicitly expired intermediate page (40901) until reload', async () => {
    const hit = (id: string, title: string) => result(
      'note',
      id,
      title,
      `/native-notes?note=${id}`,
    )
    const first = {
      ...response([
        group('note', '笔记', [hit(NOTE_ID, '第一页笔记')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'e'.repeat(64),
    }
    const secondExpired = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '40901',
            message: '搜索结果已变化',
            correlationId: 'corr-deep-40901',
            retryable: false,
          },
        },
        group('task', '任务', [hit('77777777-7777-4777-8777-777777777777', '第二页任务')], 45),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 45,
      resultSetRevision: 'e'.repeat(64),
    }
    const reopened = {
      ...response([
        group('note', '笔记', [hit('99999999-9999-4999-8999-999999999999', '重新加载的第一页')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'f'.repeat(64),
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondExpired)
      .mockResolvedValue(reopened)

    vi.useFakeTimers({ shouldAdvanceTime: true })
    page('/search?q=%E7%A0%94%E7%A9%B6&page=3')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText(/搜索结果已变化，旧续页不能继续/)).toBeTruthy()
    expect(screen.getByText(/corr-deep-40901/)).toBeTruthy()
    // Group failures carry no HTTP status; the alert must not claim HTTP 409.
    expect(screen.queryByText(/HTTP 409/)).toBeNull()
    expect(screen.getByText('第二页任务')).toBeTruthy()
    await waitFor(() => expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1, 2]))
    expect(screen.queryByText('第三页笔记')).toBeNull()
    expect(searchApiMock.query.mock.calls[1]?.[0]).toMatchObject({
      page: 2,
      resultSetRevision: 'e'.repeat(64),
    })
    vi.useRealTimers()

    await userEvent.click(screen.getByRole('button', { name: '重新加载搜索结果' }))
    expect(await screen.findByText('重新加载的第一页')).toBeTruthy()
    expect(screen.queryByText('第一页笔记')).toBeNull()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).not.toHaveProperty('resultSetRevision')
  })

  it('rebuilds all previously loaded pages after reindex with one revision-bound snapshot', async () => {
    const taskAt = (index: number, label: string) => result(
      'task',
      '77777777-7777-4777-8777-' + String(index).padStart(12, '0'),
      label + ' ' + index,
      '/tasks?task=' + index,
    )
    const taskRange = (start: number, count: number, label: string) =>
      Array.from({ length: count }, (_, index) => taskAt(start + index, label))
    const noteRange = (start: number, count: number, label: string) =>
      Array.from({ length: count }, (_, index) => result(
        'note',
        '88888888-8888-4888-8888-' + String(start + index).padStart(12, '0'),
        label + ' ' + (start + index),
        '/native-notes?note=' + (start + index),
      ))
    const oldRevision = 'rs-before-reindex-three-pages'
    const newRevision = 'rs-after-reindex-three-pages'
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '旧笔记', '/native-notes?note=' + NOTE_ID)], 1),
        group('task', '任务', taskRange(0, 19, '旧任务'), 59),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 60,
      resultSetRevision: oldRevision,
    }
    const second = {
      ...response([
        group('note', '笔记', [], 1),
        group('task', '任务', taskRange(19, 20, '旧任务'), 59),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 60,
      resultSetRevision: oldRevision,
    }
    const thirdFailed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 1,
          items: [],
          failure: {
            code: '50301',
            message: '第三页笔记服务暂时不可用',
            correlationId: 'corr-third-page-note',
            retryable: true,
          },
        },
        group('task', '任务', taskRange(39, 20, '旧任务'), 59),
        group('event', '日程', []),
      ], 3, 3),
      totalCount: 60,
      resultSetRevision: oldRevision,
    }
    const refreshedFirst = {
      ...response([
        group('note', '笔记', noteRange(0, 20, '重建后的笔记'), 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: newRevision,
    }
    const refreshedSecond = {
      ...response([
        group('note', '笔记', noteRange(20, 20, '重建后的笔记'), 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 45,
      resultSetRevision: newRevision,
    }
    const refreshedThird = {
      ...response([
        group('note', '笔记', noteRange(40, 5, '重建后的笔记'), 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 3, 3),
      totalCount: 45,
      resultSetRevision: newRevision,
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(second)
      .mockResolvedValueOnce(thirdFailed)
      .mockResolvedValueOnce(refreshedFirst)
      .mockResolvedValueOnce(refreshedSecond)
      .mockResolvedValueOnce(refreshedThird)

    page('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created&page=3')

    expect(await screen.findByText('旧任务 58')).toBeTruthy()
    expect(screen.getByText('旧笔记')).toBeTruthy()
    expect(await screen.findByText('第三页笔记服务暂时不可用')).toBeTruthy()
    expect(screen.getByText('已加载 60 / 60 条')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('重建后的笔记 44')).toBeTruthy()
    expect(screen.getByText('重建后的笔记 0')).toBeTruthy()
    expect(screen.getByText('旧任务 0')).toBeTruthy()
    expect(screen.getByText('旧任务 58')).toBeTruthy()
    expect(screen.queryByText('旧笔记')).toBeNull()
    expect(screen.queryByText('第三页笔记服务暂时不可用')).toBeNull()
    expect(searchApiMock.reindex).toHaveBeenCalledWith(
      'note',
      'incremental',
      expect.objectContaining({ signal: expect.any(AbortSignal) }),
    )
    const calls = searchApiMock.query.mock.calls.map((call) => call[0])
    expect(calls.map((call) => call.page)).toEqual([1, 2, 3, 1, 2, 3])
    expect(calls[3]).toMatchObject({ page: 1, refresh: 'none' })
    expect(calls[3]?.resultSetRevision).toBeUndefined()
    expect(calls[4]).toMatchObject({
      page: 2,
      refresh: 'none',
      resultSetRevision: newRevision,
    })
    expect(calls[5]).toMatchObject({
      page: 3,
      refresh: 'none',
      resultSetRevision: newRevision,
    })
    expect(screen.getByText('已加载 104 / 104 条')).toBeTruthy()
    await waitFor(() => expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created&page=6'))
  })

  it('rejects an incomplete refreshed snapshot without falling back to revisionless paging', async () => {
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '旧第一页笔记', '/native-notes?note=' + NOTE_ID)], 2),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 2),
      resultSetRevision: 'rs-before-incomplete-rebuild',
    }
    const secondFailed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 2,
          items: [],
          failure: {
            code: '50301',
            message: '笔记续页暂不可用',
            correlationId: 'corr-incomplete-rebuild',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 2),
      resultSetRevision: 'rs-before-incomplete-rebuild',
    }
    const refreshedFirst = {
      ...response([
        group('note', '笔记', [result('note', TASK_ID, '不完整的新首屏', '/native-notes?note=' + TASK_ID)], 2),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 2),
      resultSetRevision: undefined,
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondFailed)
      .mockResolvedValueOnce(refreshedFirst)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note&page=2')

    expect(await screen.findByText('旧第一页笔记')).toBeTruthy()
    expect(await screen.findByText('笔记续页暂不可用')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText(/搜索续页缺少 resultSetRevision/)).toBeTruthy()
    expect(screen.getByText('旧第一页笔记')).toBeTruthy()
    expect(screen.queryByText('不完整的新首屏')).toBeNull()
    expect(searchApiMock.query).toHaveBeenCalledTimes(3)
    expect(searchApiMock.query.mock.calls[2]?.[0]).toMatchObject({ page: 1, refresh: 'none' })
    expect(searchApiMock.query.mock.calls[2]?.[0].resultSetRevision).toBeUndefined()
  })

})
