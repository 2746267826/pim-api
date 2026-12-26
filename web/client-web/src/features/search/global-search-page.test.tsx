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
import { clearPageNoteDrafts, saveNoteDraft } from '@/features/native-notes/note-draft-storage'

const searchApiMock = vi.hoisted(() => ({
  query: vi.fn(),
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
  clearPageNoteDrafts()
  setApiBase('https://192.0.2.10:5858')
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
        group('task', '任务', [result('task', TASK_ID, '研究任务', `/tasks?task=${TASK_ID}`)], 1),
        group('event', '日程', [result('event', EVENT_ID, '研究日程', `/calendar?event=${EVENT_ID}`)], 1),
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
      .toBe(`/tasks?task=${TASK_ID}`)
    expect(screen.getByRole('link', { name: /研究日程/ }).getAttribute('href'))
      .toBe(`/calendar?event=${EVENT_ID}`)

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

  it('keeps healthy domains visible when one domain fails and retries only that domain', async () => {
    const failed = response([
      group('note', '笔记', [result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`)]),
      group('task', '任务', []),
      {
        domain: 'event',
        label: '日程',
        totalCount: 0,
        items: [],
        failure: {
          code: '50301',
          message: '日程服务暂时不可用',
          correlationId: 'corr-q08',
          retryable: true,
        },
      },
    ])
    const recovered = response([
      group('note', '笔记', []),
      group('task', '任务', []),
      group('event', '日程', [result('event', EVENT_ID, '研究组会', `/calendar?event=${EVENT_ID}`)]),
    ])
    searchApiMock.query
      .mockResolvedValueOnce(failed)
      .mockResolvedValueOnce(recovered)

    page()

    expect(await screen.findByText('研究笔记')).toBeTruthy()
    expect(screen.getByText('日程服务暂时不可用')).toBeTruthy()
    expect(screen.getByText(/corr-q08/)).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('研究组会')).toBeTruthy()
    expect(screen.getByText('研究笔记')).toBeTruthy()
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))
    expect(searchApiMock.query.mock.calls[1]![0]).toMatchObject({
      q: '研究',
      scope: 'all',
      page: 1,
      pageSize: 20,
    })
  })

  it('keeps loaded deep-page results and counts when a domain fails on page 2, then retries page 2', async () => {
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '第一页笔记', `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      totalCount: 45,
      totalPages: 3,
    }
    const secondFailed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '50301',
            message: '笔记服务暂时不可用',
            correlationId: 'corr-page2',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      page: 2,
      totalCount: 45,
      totalPages: 3,
    }
    const secondRecovered = {
      ...response([
        group('note', '笔记', [result('note', '77777777-7777-4777-8777-777777777777', '第二页笔记', '/native-notes?note=77777777-7777-4777-8777-777777777777')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      page: 2,
      totalCount: 45,
      totalPages: 3,
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondFailed)
      .mockResolvedValueOnce(secondRecovered)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    expect(screen.getByText(/已保留此前加载的 1 条结果/)).toBeTruthy()
    expect(screen.getByText(/共 45 条/)).toBeTruthy()
    expect(screen.getByText('已加载 1 / 45 条')).toBeTruthy()
    expect(screen.queryByText(/所有领域暂时不可用/)).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('第二页笔记')).toBeTruthy()
    expect(screen.getByText('第一页笔记')).toBeTruthy()
    expect(screen.queryByText('笔记服务暂时不可用')).toBeNull()
    expect(screen.getByText('已加载 2 / 45 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).toMatchObject({
      q: '研究',
      page: 2,
      pageSize: 20,
    })
  })

  it('recovers healthy domains on a failed global page when retrying one domain', async () => {
    const firstPageNotes = Array.from({ length: 20 }, (_, index) =>
      result(
        'note',
        `44444444-4444-4444-8444-${String(index).padStart(12, '0')}`,
        `第一页笔记 ${index}`,
        `/native-notes?note=44444444-4444-4444-8444-${String(index).padStart(12, '0')}`,
      ))
    const secondPageNotes = Array.from({ length: 5 }, (_, index) =>
      result(
        'note',
        `55555555-5555-4555-8555-${String(index).padStart(12, '0')}`,
        `第二页笔记 ${index}`,
        `/native-notes?note=55555555-5555-4555-8555-${String(index).padStart(12, '0')}`,
      ))
    const first = {
      ...response([
        group('note', '笔记', firstPageNotes, 25),
        group('task', '任务', [], 1),
        group('event', '日程', [], 1),
      ], 1, 2),
      totalCount: 27,
    }
    const secondFailed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '50301',
            message: '笔记服务暂时不可用',
            correlationId: 'corr-cross-domain-page2',
            retryable: true,
          },
        },
        group('task', '任务', [], 1),
        group('event', '日程', [], 1),
      ], 2, 1),
      totalCount: 2,
    }
    const secondRecovered = response([
      group('note', '笔记', secondPageNotes, 25),
      group('task', '任务', [result('task', TASK_ID, '第二页任务', `/tasks?task=${TASK_ID}`)], 1),
      group('event', '日程', [result('event', EVENT_ID, '第二页日程', `/calendar?event=${EVENT_ID}`)], 1),
    ], 2, 2)
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondFailed)
      .mockResolvedValueOnce(secondRecovered)

    page('/search?q=%E7%A0%94%E7%A9%B6')

    expect(await screen.findByText('第一页笔记 0')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    expect(screen.getByText('已加载 20 / 27 条')).toBeTruthy()
    await waitFor(() => expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&page=2'))

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('第二页笔记 0')).toBeTruthy()
    expect(screen.getByText('第二页任务')).toBeTruthy()
    expect(screen.getByText('第二页日程')).toBeTruthy()
    expect(screen.getByText('已加载 27 / 27 条')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1, 2, 2])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).toMatchObject({
      q: '研究',
      scope: 'all',
      page: 2,
      pageSize: 20,
    })
  })

  it('quotes the previous page revision when retrying a failed domain and reopens on 40901', async () => {
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '第一页笔记', `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      totalCount: 45,
      totalPages: 3,
      resultSetRevision: 'rs-domain',
    }
    const secondFailed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '50301',
            message: '笔记服务暂时不可用',
            correlationId: 'corr-domain-failure',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 45,
      resultSetRevision: 'rs-domain',
    }
    const reopened = {
      ...response([
        group('note', '笔记', [result('note', '99999999-9999-4999-8999-999999999999', '重开后的第一页', '/native-notes?note=99999999-9999-4999-8999-999999999999')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'rs-new',
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondFailed)
      .mockRejectedValueOnce(new ApiError(
        '结果集已变化，请从第一页重新加载',
        40901,
        409,
        null,
        null,
        'corr-domain-409',
      ))
      .mockResolvedValueOnce(reopened)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText(/搜索结果已变化，旧续页不能继续/)).toBeTruthy()
    expect(screen.getByText(/corr-domain-409/)).toBeTruthy()
    expect(screen.getByText('第一页笔记')).toBeTruthy()
    expect(screen.queryByRole('button', { name: /重试该领域/ })).toBeNull()
    expect(searchApiMock.query).toHaveBeenNthCalledWith(
      3,
      expect.objectContaining({ page: 2, resultSetRevision: 'rs-domain' }),
      expect.anything(),
    )

    await userEvent.click(screen.getByRole('button', { name: '重新加载搜索结果' }))
    expect(await screen.findByText('重开后的第一页')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 2, 1])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).not.toHaveProperty('resultSetRevision')
  })

  it('discards a domain retry that returns an older result-set revision', async () => {
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '第一页笔记',
          `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ]),
      totalCount: 45,
      totalPages: 3,
      resultSetRevision: 'rs-live',
    }
    const secondFailed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '50301',
            message: '笔记服务暂时不可用',
            correlationId: 'corr-late-retry',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 45,
      resultSetRevision: 'rs-live',
    }
    const staleRetry = {
      ...response([
        group('note', '笔记', [result('note', '88888888-8888-4888-8888-888888888888',
          '旧修订的续页', '/native-notes?note=88888888-8888-4888-8888-888888888888')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 45,
      resultSetRevision: 'rs-stale',
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondFailed)
      .mockResolvedValueOnce(staleRetry)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(3))
    expect(screen.queryByText('旧修订的续页')).toBeNull()
    expect(screen.getByText('第一页笔记')).toBeTruthy()
    expect(screen.getByRole('button', { name: /重试该领域/ })).toBeTruthy()
  })

  it('applies a first-page retry when the failed page omitted the revision', async () => {
    const failed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '50301',
            message: '首页笔记服务暂时不可用',
            correlationId: 'corr-first-page-no-revision',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const recovered = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '首页重试恢复',
          `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'rs-first-retry',
    }
    searchApiMock.query
      .mockResolvedValueOnce(failed)
      .mockResolvedValueOnce(recovered)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note')

    expect(await screen.findByText('首页笔记服务暂时不可用')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('首页重试恢复')).toBeTruthy()
    expect(screen.queryByText('首页笔记服务暂时不可用')).toBeNull()
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).not.toHaveProperty(
      'resultSetRevision')
  })

  it('applies a continuation-page retry when the failed page omitted the revision', async () => {
    const first = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '第一页笔记',
          `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'rs-page-one',
    }
    const secondFailed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '50301',
            message: '第二页笔记服务暂时不可用',
            correlationId: 'corr-second-page-no-revision',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 45,
    }
    const secondRecovered = {
      ...response([
        group('note', '笔记', [result('note', '77777777-7777-4777-8777-777777777777',
          '第二页重试恢复',
          '/native-notes?note=77777777-7777-4777-8777-777777777777')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 45,
      resultSetRevision: 'rs-page-one',
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondFailed)
      .mockResolvedValueOnce(secondRecovered)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText('第二页笔记服务暂时不可用')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('第二页重试恢复')).toBeTruthy()
    expect(screen.getByText('第一页笔记')).toBeTruthy()
    expect(screen.queryByText('第二页笔记服务暂时不可用')).toBeNull()
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).toMatchObject({
      page: 2,
      resultSetRevision: 'rs-page-one',
    })
  })

  it('shows a newer revisionless polling failure over an earlier retry success', async () => {
    const client = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    const failed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50301',
            message: '轮询前的基础领域失败',
            correlationId: 'corr-initial-poll-failure',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const firstRetry = {
      ...response([
        group('note', '笔记', [result(
          'note',
          NOTE_ID,
          '首次人工重试成功',
          `/native-notes?note=${NOTE_ID}`,
        )], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const polledFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50302',
            message: '轮询返回的新领域失败',
            correlationId: 'corr-new-poll-failure',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const secondRetry = {
      ...response([
        group('note', '笔记', [result(
          'note',
          '77777777-7777-4777-8777-777777777777',
          '第二次人工重试成功',
          '/native-notes?note=77777777-7777-4777-8777-777777777777',
        )], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    searchApiMock.query
      .mockResolvedValueOnce(failed)
      .mockResolvedValueOnce(firstRetry)
      .mockResolvedValueOnce(polledFailure)
      .mockResolvedValueOnce(secondRetry)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note', client)

    expect(await screen.findByText('轮询前的基础领域失败')).toBeTruthy()
    expect(screen.getByText(/50301/)).toBeTruthy()
    expect(screen.getByText(/corr-initial-poll-failure/)).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('首次人工重试成功')).toBeTruthy()
    expect(screen.queryByText('轮询前的基础领域失败')).toBeNull()
    const key = searchKeys.global(
      'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      'https://192.0.2.10:5858',
      {
        q: '研究',
        scope: 'note',
        match: 'all',
        sort: 'relevance',
        page: 1,
        pageSize: 20,
        noteFields: undefined,
      },
      'server',
    )
    const cached = client.getQueryData<InfiniteData<GlobalSearchResult>>(key)
    expect(cached?.pages[0]?.groups.find((item) => item.domain === 'note'))
      .toMatchObject({
        failure: undefined,
        items: [expect.objectContaining({ title: '首次人工重试成功' })],
      })

    await act(async () => {
      await client.refetchQueries({ queryKey: key, exact: true })
    })

    expect(await screen.findByText('轮询返回的新领域失败')).toBeTruthy()
    expect(screen.getByText(/50302/)).toBeTruthy()
    expect(screen.getByText(/corr-new-poll-failure/)).toBeTruthy()
    expect(screen.getByRole('button', { name: /重试该领域/ })).toBeTruthy()
    expect(screen.queryByText('首次人工重试成功')).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('第二次人工重试成功')).toBeTruthy()
    expect(screen.getAllByText('第二次人工重试成功')).toHaveLength(1)
    expect(screen.queryByText('轮询前的基础领域失败')).toBeNull()
    expect(screen.queryByText('轮询返回的新领域失败')).toBeNull()
    expect(screen.queryByRole('button', { name: /重试该领域/ })).toBeNull()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1, 1, 1, 1])
  })

  it('treats a late 40901 as stale after polling advances the revision', async () => {
    const client = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    const retryGate = deferred<GlobalSearchResult>()
    const failed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '50301',
            message: '笔记服务暂时不可用',
            correlationId: 'corr-before-poll',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const polled = {
      ...response([
        group('note', '笔记', [result('note', '99999999-9999-4999-8999-999999999999',
          '轮询后的笔记',
          '/native-notes?note=99999999-9999-4999-8999-999999999999')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'rs-polled',
    }
    searchApiMock.query
      .mockResolvedValueOnce(failed)
      .mockImplementationOnce(() => retryGate.promise)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note', client)

    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))

    const key = searchKeys.global(
      'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      'https://192.0.2.10:5858',
      {
        q: '研究',
        scope: 'note',
        match: 'all',
        sort: 'relevance',
        page: 1,
        noteFields: undefined,
      },
      'server',
    )
    act(() => client.setQueryData(key, {
      pages: [polled],
      pageParams: [{ page: 1, revision: null }],
    }))
    expect(await screen.findByText('轮询后的笔记')).toBeTruthy()

    await act(async () => {
      retryGate.reject(new ApiError(
        '结果集已变化，请从第一页重新加载',
        40901,
        409,
        null,
        null,
        'corr-late-409',
      ))
    })

    await waitFor(() => expect(screen.queryByText(/搜索结果已变化，旧续页不能继续/))
      .toBeNull())
    expect(screen.queryByText(/corr-late-409/)).toBeNull()
    expect(screen.getByText('轮询后的笔记')).toBeTruthy()
    expect(screen.queryByRole('button', { name: /重试该领域/ })).toBeNull()
  })

  it('drops a late ordinary domain retry error after polling loaded a newer failure page', async () => {
    const client = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    const retryGate = deferred<GlobalSearchResult>()
    const initialFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50301',
            message: '第一代基础领域失败',
            correlationId: 'corr-first-generation-base',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const polledFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50302',
            message: '轮询新一代领域失败',
            correlationId: 'corr-polled-generation',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const lateFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50303',
            message: '旧请求晚到领域失败',
            correlationId: 'corr-late-domain-failure',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    searchApiMock.query
      .mockResolvedValueOnce(initialFailure)
      .mockImplementationOnce(() => retryGate.promise)
      .mockResolvedValueOnce(polledFailure)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note', client)

    expect(await screen.findByText('第一代基础领域失败')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))

    const key = searchKeys.global(
      'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      'https://192.0.2.10:5858',
      {
        q: '研究',
        scope: 'note',
        match: 'all',
        sort: 'relevance',
        page: 1,
        noteFields: undefined,
      },
      'server',
    )
    await act(async () => {
      await client.refetchQueries({ queryKey: key, exact: true })
    })

    expect(await screen.findByText('轮询新一代领域失败')).toBeTruthy()
    expect(screen.getAllByText(/50302/).length).toBeGreaterThan(0)
    expect(screen.getByText(/corr-polled-generation/)).toBeTruthy()

    await act(async () => {
      retryGate.resolve(lateFailure)
    })
    await waitFor(() => expect(screen.getByRole('button', { name: /重试该领域/ }))
      .toBeTruthy())

    expect(screen.getByText('轮询新一代领域失败')).toBeTruthy()
    expect(screen.getAllByText(/50302/).length).toBeGreaterThan(0)
    expect(screen.getByText(/corr-polled-generation/)).toBeTruthy()
    expect(screen.queryByText(/旧请求晚到领域失败/)).toBeNull()
    expect(screen.queryByText(/corr-late-domain-failure/)).toBeNull()
  })

  it('drops a late non-40901 request error after polling loaded a newer failure page', async () => {
    const client = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    const retryGate = deferred<GlobalSearchResult>()
    const initialFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50301',
            message: '第一代基础请求失败',
            correlationId: 'corr-first-request-failure',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const polledFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50302',
            message: '轮询新一代请求失败',
            correlationId: 'corr-polled-request-failure',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    searchApiMock.query
      .mockResolvedValueOnce(initialFailure)
      .mockImplementationOnce(() => retryGate.promise)
      .mockResolvedValueOnce(polledFailure)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note', client)

    expect(await screen.findByText('第一代基础请求失败')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))

    const key = searchKeys.global(
      'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      'https://192.0.2.10:5858',
      {
        q: '研究',
        scope: 'note',
        match: 'all',
        sort: 'relevance',
        page: 1,
        noteFields: undefined,
      },
      'server',
    )
    await act(async () => {
      await client.refetchQueries({ queryKey: key, exact: true })
    })

    expect(await screen.findByText('轮询新一代请求失败')).toBeTruthy()
    expect(screen.getAllByText(/50302/).length).toBeGreaterThan(0)
    expect(screen.getByText(/corr-polled-request-failure/)).toBeTruthy()

    await act(async () => {
      retryGate.reject(new ApiError(
        '旧请求晚到传输失败',
        50303,
        503,
        null,
        null,
        'corr-late-request-failure',
      ))
    })
    await waitFor(() => expect(screen.getByRole('button', { name: /重试该领域/ }))
      .toBeTruthy())

    expect(screen.getByText('轮询新一代请求失败')).toBeTruthy()
    expect(screen.getAllByText(/50302/).length).toBeGreaterThan(0)
    expect(screen.getByText(/corr-polled-request-failure/)).toBeTruthy()
    expect(screen.queryByText(/旧请求晚到传输失败/)).toBeNull()
    expect(screen.queryByText(/corr-late-request-failure/)).toBeNull()
  })

  it('clears a displayed retry error when the next polling page arrives', async () => {
    const client = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    const initialFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50301',
            message: '第一代失败页',
            correlationId: 'corr-gen1-base',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const retryFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50302',
            message: '第一代重试错误',
            correlationId: 'corr-gen1-retry',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const polledFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50303',
            message: '第二代轮询失败',
            correlationId: 'corr-gen2-polled',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const polledSuccess = {
      ...response([
        group('note', '笔记', [result(
          'note',
          '99999999-9999-4999-8999-999999999999',
          '第二代轮询成功',
          '/native-notes?note=99999999-9999-4999-8999-999999999999',
        )], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'rs-polled-success',
    }
    searchApiMock.query
      .mockResolvedValueOnce(initialFailure)
      .mockResolvedValueOnce(retryFailure)
      .mockResolvedValueOnce(polledFailure)
      .mockResolvedValueOnce(polledSuccess)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note', client)

    expect(await screen.findByText('第一代失败页')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    expect(await screen.findByText(/第一代重试错误/)).toBeTruthy()
    expect(screen.getByText(/corr-gen1-retry/)).toBeTruthy()

    const key = searchKeys.global(
      'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      'https://192.0.2.10:5858',
      {
        q: '研究',
        scope: 'note',
        match: 'all',
        sort: 'relevance',
        page: 1,
        noteFields: undefined,
      },
      'server',
    )
    await act(async () => {
      await client.refetchQueries({ queryKey: key, exact: true })
    })

    expect(await screen.findByText('第二代轮询失败')).toBeTruthy()
    expect(screen.getAllByText(/50303/).length).toBeGreaterThan(0)
    expect(screen.getByText(/corr-gen2-polled/)).toBeTruthy()
    expect(screen.queryByText(/第一代重试错误/)).toBeNull()
    expect(screen.queryByText(/corr-gen1-retry/)).toBeNull()
    expect(screen.getByRole('button', { name: /重试该领域/ })).toBeTruthy()

    await act(async () => {
      await client.refetchQueries({ queryKey: key, exact: true })
    })
    expect(await screen.findByText('第二代轮询成功')).toBeTruthy()
    expect(screen.queryByText(/第一代重试错误/)).toBeNull()
    expect(screen.queryByText(/corr-gen1-retry/)).toBeNull()
    expect(screen.queryByText('第二代轮询失败')).toBeNull()
  })

  it('keeps a current-generation ordinary retry error visible and recovers on the next retry', async () => {
    const initialFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50301',
            message: '当代基础领域失败',
            correlationId: 'corr-current-base',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const retryFailure = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 45,
          items: [],
          failure: {
            code: '50302',
            message: '当代重试领域失败',
            correlationId: 'corr-current-retry',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const recovered = {
      ...response([
        group('note', '笔记', [result(
          'note',
          NOTE_ID,
          '当代重试恢复',
          `/native-notes?note=${NOTE_ID}`,
        )], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'rs-current-recovered',
    }
    searchApiMock.query
      .mockResolvedValueOnce(initialFailure)
      .mockResolvedValueOnce(retryFailure)
      .mockResolvedValueOnce(recovered)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note')

    expect(await screen.findByText('当代基础领域失败')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    expect(await screen.findByText(/当代重试领域失败/)).toBeTruthy()
    expect(screen.getAllByText(/50302/).length).toBeGreaterThan(0)
    expect(screen.getByText(/corr-current-retry/)).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    expect(await screen.findByText('当代重试恢复')).toBeTruthy()
    expect(screen.getAllByText('当代重试恢复')).toHaveLength(1)
    expect(screen.queryByText('当代基础领域失败')).toBeNull()
    expect(screen.queryByText(/当代重试领域失败/)).toBeNull()
    expect(screen.queryByText(/corr-current-retry/)).toBeNull()
    expect(screen.queryByRole('button', { name: /重试该领域/ })).toBeNull()
  })

  it('keeps a single visible state across consecutive domain retries', async () => {
    const failed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '50301',
            message: '笔记服务暂时不可用',
            correlationId: 'corr-consecutive-first',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
    }
    const recovered = {
      ...response([
        group('note', '笔记', [result('note', NOTE_ID, '连续重试后的唯一结果',
          `/native-notes?note=${NOTE_ID}`)], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: 'rs-consecutive',
    }
    searchApiMock.query
      .mockResolvedValueOnce(failed)
      .mockRejectedValueOnce(new ApiError('第一次重试仍然失败', 50301, 503, null, null,
        'corr-consecutive-retry'))
      .mockResolvedValueOnce(recovered)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note')

    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    expect(await screen.findByText(/第一次重试仍然失败/)).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('连续重试后的唯一结果')).toBeTruthy()
    expect(screen.getAllByText('连续重试后的唯一结果')).toHaveLength(1)
    expect(screen.queryByText('笔记服务暂时不可用')).toBeNull()
    expect(screen.queryByText(/第一次重试仍然失败/)).toBeNull()
    expect(screen.queryByText(/搜索结果已变化，旧续页不能继续/)).toBeNull()
    expect(screen.queryByRole('button', { name: /重试该领域/ })).toBeNull()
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

  it('keeps pages 1 and 2 when page 3 fails, then retries the exact failed page 3', async () => {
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
    const thirdFailed = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '50301',
            message: '第三页笔记服务暂时不可用',
            correlationId: 'corr-page3',
            retryable: true,
          },
        },
        group('task', '任务', []),
        group('event', '日程', []),
      ], 3, 3),
      totalCount: 45,
    }
    const thirdRecovered = response([
      group('note', '笔记', [hit('88888888-8888-4888-8888-888888888888', '第三页笔记')], 45),
      group('task', '任务', []),
      group('event', '日程', []),
    ], 3, 3)
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(second)
      .mockResolvedValueOnce(thirdFailed)
      .mockResolvedValueOnce(thirdRecovered)

    page('/search?q=%E7%A0%94%E7%A9%B6&page=3')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    expect(await screen.findByText('第二页笔记')).toBeTruthy()
    expect(await screen.findByText('第三页笔记服务暂时不可用')).toBeTruthy()
    expect(screen.getByText(/已保留此前加载的 2 条结果/)).toBeTruthy()
    expect(screen.getByText(/共 45 条/)).toBeTruthy()
    expect(screen.getByText('已加载 2 / 45 条')).toBeTruthy()
    expect(screen.queryByText(/所有领域暂时不可用/)).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('第三页笔记')).toBeTruthy()
    expect(screen.getByText('第一页笔记')).toBeTruthy()
    expect(screen.getByText('第二页笔记')).toBeTruthy()
    expect(screen.queryByText('第三页笔记服务暂时不可用')).toBeNull()
    expect(screen.getByText('已加载 3 / 45 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).toMatchObject({
      q: '研究',
      page: 3,
      pageSize: 20,
    })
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

  it('re-enables later pages after a failed domain recovers with its full total', async () => {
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
    const recoveredFirst = response([
      group('note', '笔记', [hit(NOTE_ID, '研究笔记')], 45),
    ], 1, 3)
    const second = response([
      group('note', '笔记', [hit('77777777-7777-4777-8777-777777777777', '研究第二篇')], 45),
    ], 2, 3)
    searchApiMock.query
      .mockResolvedValueOnce(collapsedFirst)
      .mockResolvedValueOnce(recoveredFirst)
      .mockResolvedValueOnce(second)

    page('/search?q=%E7%A0%94%E7%A9%B6&scope=note')

    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('研究笔记')).toBeTruthy()
    expect(screen.getByText('已加载 1 / 45 条')).toBeTruthy()
    const loadMore = await screen.findByRole('button', { name: '加载更多搜索结果' })
    await userEvent.click(loadMore)

    expect(await screen.findByText('研究第二篇')).toBeTruthy()
    expect(screen.getByText('已加载 2 / 45 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1, 1, 2])
    await waitFor(() => expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&scope=note&page=2'))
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

  it('aborts an in-flight domain retry when the server binding changes', async () => {
    let resolveRetry!: (value: GlobalSearchResult) => void
    let resolveNewSearch!: (value: GlobalSearchResult) => void
    const failed = response([
      group('note', '笔记', [result('note', NOTE_ID, '研究笔记', `/native-notes?note=${NOTE_ID}`)]),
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
    const recovered = response([
      group('note', '笔记', []),
      group('task', '任务', []),
      group('event', '日程', [result('event', EVENT_ID, '研究组会', `/calendar?event=${EVENT_ID}`)]),
    ])
    const empty = response([
      group('note', '笔记', []),
      group('task', '任务', []),
      group('event', '日程', []),
    ])
    searchApiMock.query
      .mockResolvedValueOnce(failed)
      .mockImplementationOnce(() => new Promise((resolve) => {
        resolveRetry = resolve
      }))
      .mockImplementationOnce(() => new Promise((resolve) => {
        resolveNewSearch = resolve
      }))

    page()
    expect(await screen.findByText('研究笔记')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))
    const retrySignal = searchApiMock.query.mock.calls[1]![1]!.signal as AbortSignal
    expect(retrySignal.aborted).toBe(false)

    act(() => setApiBase('https://198.51.100.20:5858'))
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(3))
    await waitFor(() => expect(retrySignal.aborted).toBe(true))

    await act(async () => resolveRetry(recovered))
    await act(async () => resolveNewSearch(empty))

    expect(await screen.findByText('没有找到匹配内容')).toBeTruthy()
    expect(screen.queryByText('研究组会')).toBeNull()
  })

  it('quotes the cross-domain revision on append and reopens on explicit HTTP 409 business code 4001', async () => {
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
        4001,
        409,
        null,
        null,
        'corr-cross-4001',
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
    expect(screen.getByText(/HTTP 409 \/ 4001/)).toBeTruthy()
    expect(screen.getByText(/corr-cross-4001/)).toBeTruthy()
    expect(screen.queryByRole('button', { name: /重试加载/ })).toBeNull()
    expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '重新加载搜索结果' }))
    expect(await screen.findByText('重新加载的第一页')).toBeTruthy()
    expect(screen.queryByText('第一页笔记')).toBeNull()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).not.toHaveProperty('resultSetRevision')
  })

  it('treats an in-group 4001 failure code as expired and keeps 40901 on the notes path', async () => {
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
            code: '4001',
            message: '搜索结果已变化',
            correlationId: 'corr-group-4001',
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

    page('/search?q=%E7%A0%94%E7%A9%B6&page=2')

    expect(await screen.findByText('第一页笔记')).toBeTruthy()
    // The group failure surfaces via the snapshot alert title; the domain
    // card stays suppressed (no domain retry affordance below).
    expect(await screen.findByText(/搜索结果已变化，旧续页不能继续/)).toBeTruthy()
    expect(screen.getByText(/corr-group-4001/)).toBeTruthy()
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

  it('stops deep-link restore at an explicitly expired intermediate page (4001) until reload', async () => {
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
            code: '4001',
            message: '搜索结果已变化',
            correlationId: 'corr-deep-4001',
            retryable: false,
          },
        },
        group('task', '任务', [hit('77777777-7777-4777-8777-777777777777', '第二页任务')], 45),
        group('event', '日程', []),
      ], 2, 3),
      totalCount: 45,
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
    expect(screen.getByText(/corr-deep-4001/)).toBeTruthy()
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
      resultSetRevision: '1'.repeat(64),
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
    }
    const reopened = {
      ...response([
        group('note', '笔记', [hit('99999999-9999-4999-8999-999999999999', '重新加载的第一页')], 45),
        group('task', '任务', []),
        group('event', '日程', []),
      ], 1, 3),
      totalCount: 45,
      resultSetRevision: '2'.repeat(64),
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
    expect(screen.queryByText(/HTTP 409/)).toBeNull()
    expect(screen.getByText('第二页任务')).toBeTruthy()
    await waitFor(() => expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1, 2]))
    expect(screen.queryByText('第三页笔记')).toBeNull()
    vi.useRealTimers()

    await userEvent.click(screen.getByRole('button', { name: '重新加载搜索结果' }))
    expect(await screen.findByText('重新加载的第一页')).toBeTruthy()
    expect(screen.queryByText('第一页笔记')).toBeNull()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).not.toHaveProperty('resultSetRevision')
  })

  it('holds later pages until a failed first page recovers the full revision', async () => {
    const taskItem = (id: string, title: string) => result(
      'task',
      id,
      title,
      `/tasks?task=${id}`,
    )
    const noteItem = (id: string, title: string) => result(
      'note',
      id,
      title,
      `/native-notes?note=${id}`,
    )
    const noteIdAt = (index: number) =>
      `66666666-6666-4666-8666-${String(index).padStart(12, '0')}`
    const taskIdAt = (index: number) =>
      `77777777-7777-4777-8777-${String(index).padStart(12, '0')}`
    const notes = Array.from({ length: 20 }, (_, index) =>
      noteItem(noteIdAt(index), `恢复笔记 ${index}`))
    const tasksFirst20 = Array.from({ length: 20 }, (_, index) =>
      taskItem(taskIdAt(index), `任务 ${index}`))
    // Server slices after global ordering: after recovery the 20 notes take
    // page 1, so page 2 holds T0-T19, not a second block of new tasks.
    const tasksNext20 = tasksFirst20

    const revision = '9'.repeat(64)
    const partialFirst = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: {
            code: '50001',
            message: '笔记服务暂时不可用',
            correlationId: 'corr-partial-note',
            retryable: true,
          },
        },
        group('task', '任务', tasksFirst20, 40),
        group('event', '日程', [], 0),
      ], 1, 2),
      totalCount: 40,
    }
    const recoveredFirst = {
      ...response([
        group('note', '笔记', notes, 20),
        group('task', '任务', [], 40),
        group('event', '日程', [], 0),
      ], 1, 3),
      totalCount: 60,
      resultSetRevision: revision,
    }
    const secondPage = {
      ...response([
        group('note', '笔记', [], 20),
        group('task', '任务', tasksNext20, 40),
        group('event', '日程', [], 0),
      ], 2, 3),
      totalCount: 60,
      resultSetRevision: revision,
    }
    searchApiMock.query
      .mockResolvedValueOnce(partialFirst)
      .mockResolvedValueOnce(recoveredFirst)
      .mockResolvedValueOnce(secondPage)

    page('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created')

    expect(await screen.findByText('任务 0')).toBeTruthy()
    expect(screen.getByText('笔记服务暂时不可用')).toBeTruthy()
    expect(screen.queryByText('恢复笔记 0')).toBeNull()
    // The partial first page has no complete revision yet: later pages stay
    // held so a recovered domain cannot be silently deduped away. The user
    // first retries the failed domain, then paging resumes under revision R.
    expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()
    await waitFor(() => expect(searchApiMock.query.mock.calls.map((call) => call[0].page))
      .toEqual([1]))

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))

    expect(await screen.findByText('恢复笔记 0')).toBeTruthy()
    expect(screen.queryByText('笔记服务暂时不可用')).toBeNull()
    expect(screen.getAllByText('恢复笔记 0')).toHaveLength(1)
    // The recovered first page is rebuilt from revision R: its task slice is
    // empty, so the partial prefix tasks return only on the next R page.
    expect(screen.queryByText('任务 0')).toBeNull()
    expect(screen.getByText('已加载 20 / 60 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 1])
    expect(searchApiMock.query.mock.calls[1]?.[0]).toMatchObject({
      page: 1,
      sort: 'recent_created',
    })
    expect(searchApiMock.query.mock.calls[1]?.[0]).not.toHaveProperty('resultSetRevision')

    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('任务 0')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 1, 2])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).toMatchObject({
      page: 2,
      sort: 'recent_created',
      resultSetRevision: revision,
    })
    expect(screen.getAllByText('恢复笔记 0')).toHaveLength(1)
    expect(screen.getAllByText('任务 0')).toHaveLength(1)
    expect(screen.getByText('已加载 40 / 60 条')).toBeTruthy()
  })
  it('rebuilds the first page from the recovered revision without carrying stale tasks', async () => {
    const noteItem = (id: string, title: string) => result('note', id, title, `/native-notes?note=${id}`)
    const taskItem = (id: string, title: string) => result('task', id, title, `/tasks?task=${id}`)
    const noteIdAt = (i: number) => `66666666-6666-4666-8666-${String(i).padStart(12, '0')}`
    const taskIdAt = (i: number) => `77777777-7777-4777-8777-${String(i).padStart(12, '0')}`
    const notes = Array.from({ length: 20 }, (_, i) => noteItem(noteIdAt(i), `恢复笔记 ${i}`))
    const staleTasks = Array.from({ length: 20 }, (_, i) => taskItem(taskIdAt(i), `旧任务 ${i}`))
    // Server order is global recent_created then slicing: R page 1 is the 20
    // recovered notes, page 2 is T1-T20, page 3 is T21-T40. T0 left the set
    // and T40 entered it, so the total stays 40 tasks.
    const page2Tasks = Array.from({ length: 20 }, (_, i) => taskItem(taskIdAt(i + 1), `任务 ${i + 1}`))
    const page3Tasks = Array.from({ length: 20 }, (_, i) => taskItem(taskIdAt(i + 21), `任务 ${i + 21}`))
    const revision = '9'.repeat(64)
    const partialFirst = {
      ...response([
        {
          domain: 'note' as const,
          label: '笔记',
          totalCount: 0,
          items: [],
          failure: { code: '50001', message: '笔记服务暂时不可用', correlationId: 'corr-rebuild-note', retryable: true },
        },
        group('task', '任务', staleTasks, 40),
        group('event', '日程', [], 0),
      ], 1, 2),
      totalCount: 40,
    }
    const recoveredFirst = {
      ...response([
        group('note', '笔记', notes, 20),
        group('task', '任务', [], 40),
        group('event', '日程', [], 0),
      ], 1, 3),
      totalCount: 60,
      resultSetRevision: revision,
    }
    const secondPage = {
      ...response([group('note', '笔记', [], 20), group('task', '任务', page2Tasks, 40), group('event', '日程', [], 0)], 2, 3),
      totalCount: 60, resultSetRevision: revision,
    }
    const thirdPage = {
      ...response([group('note', '笔记', [], 20), group('task', '任务', page3Tasks, 40), group('event', '日程', [], 0)], 3, 3),
      totalCount: 60, resultSetRevision: revision,
    }
    searchApiMock.query
      .mockResolvedValueOnce(partialFirst)
      .mockResolvedValueOnce(recoveredFirst)
      .mockResolvedValueOnce(secondPage)
      .mockResolvedValueOnce(thirdPage)

    page('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created')

    expect(await screen.findByText('旧任务 0')).toBeTruthy()
    expect(screen.getByText('笔记服务暂时不可用')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '加载更多搜索结果' })).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    expect(await screen.findByText('恢复笔记 0')).toBeTruthy()
    expect(screen.queryByText('笔记服务暂时不可用')).toBeNull()
    // First complete revision rebuilds page 1: stale T0 must not carry over.
    expect(screen.queryByText('旧任务 0')).toBeNull()
    expect(screen.getByText('已加载 20 / 60 条')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('任务 1')).toBeTruthy()
    expect(screen.queryByText('旧任务 0')).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('任务 40')).toBeTruthy()
    expect(screen.queryByText('旧任务 0')).toBeNull()
    expect(screen.getAllByText('任务 40')).toHaveLength(1)
    expect(screen.getAllByText('恢复笔记 0')).toHaveLength(1)
    expect(screen.getByText('已加载 60 / 60 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 1, 2, 3])
    expect(searchApiMock.query.mock.calls[2]?.[0]).toMatchObject({ page: 2, resultSetRevision: revision })
    expect(searchApiMock.query.mock.calls[3]?.[0]).toMatchObject({ page: 3, resultSetRevision: revision })
  })

  it('replaces a failed page slice when the retry returns the already-known revision', async () => {
    const noteItem = (id: string, title: string) => result('note', id, title, `/native-notes?note=${id}`)
    const taskItem = (id: string, title: string) => result('task', id, title, `/tasks?task=${id}`)
    const noteIdAt = (i: number) => `66666666-6666-4666-8666-${String(i).padStart(12, '0')}`
    const taskIdAt = (i: number) => `77777777-7777-4777-8777-${String(i).padStart(12, '0')}`
    const notes = Array.from({ length: 20 }, (_, i) => noteItem(noteIdAt(i), `笔记 ${i}`))
    const taskAt = (i: number) => taskItem(taskIdAt(i), `任务 ${i}`)
    const tasks0to19 = Array.from({ length: 20 }, (_, i) => taskAt(i))
    const tasks20to39 = Array.from({ length: 20 }, (_, i) => taskAt(i + 20))
    const revision = 'a'.repeat(64)
    // Global recent_created order: 20 notes (newer) then T0..T39. Page 1 is
    // the notes, page 2 is T0-T19, page 3 is T20-T39.
    const first = {
      ...response([group('note', '笔记', notes, 20), group('task', '任务', [], 40), group('event', '日程', [], 0)], 1, 3),
      totalCount: 60, resultSetRevision: revision,
    }
    const secondFailed = {
      ...response([
        {
          domain: 'note' as const, label: '笔记', totalCount: 0, items: [],
          failure: { code: '50001', message: '笔记服务暂时不可用', correlationId: 'corr-slice-note', retryable: true },
        },
        group('task', '任务', tasks20to39, 40),
        group('event', '日程', [], 0),
      ], 2, 2),
      totalCount: 40,
    }
    const secondRecovered = {
      ...response([group('note', '笔记', [], 20), group('task', '任务', tasks0to19, 40), group('event', '日程', [], 0)], 2, 3),
      totalCount: 60, resultSetRevision: revision,
    }
    const thirdPage = {
      ...response([group('note', '笔记', [], 20), group('task', '任务', tasks20to39, 40), group('event', '日程', [], 0)], 3, 3),
      totalCount: 60, resultSetRevision: revision,
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondFailed)
      .mockResolvedValueOnce(secondRecovered)
      .mockResolvedValueOnce(thirdPage)

    page('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created&page=2')

    expect(await screen.findByText('笔记 0')).toBeTruthy()
    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    // Healthy domain stays visible on the collapsed partial slice.
    expect(screen.getByText('任务 20')).toBeTruthy()
    expect(screen.queryByText('任务 0')).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    expect(await screen.findByText('任务 0')).toBeTruthy()
    expect(screen.queryByText('笔记服务暂时不可用')).toBeNull()
    // Replacement, not merge: the partial T20-T39 slice must not precede the
    // recovered page; only pages 1-2 are loaded (40/60).
    expect(screen.queryByText('任务 20')).toBeNull()
    expect(screen.getByText('已加载 40 / 60 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls[2]?.[0]).toMatchObject({ page: 2, resultSetRevision: revision })

    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('任务 39')).toBeTruthy()
    expect(screen.getAllByText('任务 20')).toHaveLength(1)
    expect(screen.getAllByText('任务 0')).toHaveLength(1)
    expect(screen.getAllByText('笔记 0')).toHaveLength(1)
    expect(screen.getByText('已加载 60 / 60 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 2, 3])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).toMatchObject({ page: 3, resultSetRevision: revision })
  })

  it('rebuilds a continuous prefix when a later page first obtains the full revision', async () => {
    const noteItem = (id: string, title: string) => result('note', id, title, `/native-notes?note=${id}`)
    const taskItem = (id: string, title: string) => result('task', id, title, `/tasks?task=${id}`)
    const noteIdAt = (i: number) => `11111111-1111-4111-8111-${String(i).padStart(12, '0')}`
    const taskIdAt = (i: number) => `77777777-7777-4777-8777-${String(i).padStart(12, '0')}`
    const notes = Array.from({ length: 20 }, (_, i) => noteItem(noteIdAt(i), `旧首屏笔记 ${i}`))
    const notesRebuilt = Array.from({ length: 20 }, (_, i) =>
      noteItem(`22222222-2222-4222-8222-${String(i).padStart(12, '0')}`, `新首屏笔记 ${i}`))
    const taskAt = (i: number) => taskItem(taskIdAt(i), `任务 ${i}`)
    const tasks0to19 = Array.from({ length: 20 }, (_, i) => taskAt(i))
    const tasks20to39 = Array.from({ length: 20 }, (_, i) => taskAt(i + 20))
    const revision = 'b'.repeat(64)
    // Legacy window: page 1 succeeds without a revision (notes fill it),
    // page 2 fails on notes with the collapsed healthy slice T20-T39.
    const first = {
      ...response([group('note', '笔记', notes, 20), group('task', '任务', [], 40), group('event', '日程', [], 0)], 1, 2),
      totalCount: 60,
    }
    const secondFailed = {
      ...response([
        {
          domain: 'note' as const, label: '笔记', totalCount: 0, items: [],
          failure: { code: '50001', message: '笔记服务暂时不可用', correlationId: 'corr-prefix-note', retryable: true },
        },
        group('task', '任务', tasks20to39, 40),
        group('event', '日程', [], 0),
      ], 2, 2),
      totalCount: 40,
    }
    const secondRecovered = {
      ...response([group('note', '笔记', [], 20), group('task', '任务', tasks0to19, 40), group('event', '日程', [], 0)], 2, 3),
      totalCount: 60, resultSetRevision: revision,
    }
    const firstRebuilt = {
      ...response([group('note', '笔记', notesRebuilt, 20), group('task', '任务', [], 40), group('event', '日程', [], 0)], 1, 3),
      totalCount: 60, resultSetRevision: revision,
    }
    const thirdPage = {
      ...response([group('note', '笔记', [], 20), group('task', '任务', tasks20to39, 40), group('event', '日程', [], 0)], 3, 3),
      totalCount: 60, resultSetRevision: revision,
    }
    searchApiMock.query
      .mockResolvedValueOnce(first)
      .mockResolvedValueOnce(secondFailed)
      .mockResolvedValueOnce(secondRecovered)
      .mockResolvedValueOnce(firstRebuilt)
      .mockResolvedValueOnce(secondRecovered)
      .mockResolvedValueOnce(thirdPage)

    vi.useFakeTimers({ shouldAdvanceTime: true })
    page('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created&page=2')

    expect(await screen.findByText('旧首屏笔记 0')).toBeTruthy()
    expect(await screen.findByText('笔记服务暂时不可用')).toBeTruthy()
    expect(screen.getByText('任务 20')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: /重试该领域/ }))
    // First complete revision on page 2 reopens a fresh window: reset drops
    // every cached page, page 1 refetches without a revision, then paging
    // resumes from a continuous prefix under R.
    expect(await screen.findByText('新首屏笔记 0')).toBeTruthy()
    expect(screen.queryByText('笔记服务暂时不可用')).toBeNull()
    expect(screen.queryByText('旧首屏笔记 0')).toBeNull()
    expect(screen.getAllByText('新首屏笔记 0')).toHaveLength(1)
    await waitFor(() => expect(searchApiMock.query.mock.calls.map((call) => call[0].page)
      .slice(0, 4)).toEqual([1, 2, 2, 1]))
    expect(searchApiMock.query.mock.calls[3]?.[0]).not.toHaveProperty('resultSetRevision')
    // Paging under R until the window is complete; the partial slice must
    // never surface as the R page-2 contents ahead of T0-T19.
    await waitFor(() => expect(screen.getByText('任务 0')).toBeTruthy())
    if (screen.queryByRole('button', { name: '加载更多搜索结果' })) {
      await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    }
    expect(await screen.findByText('任务 39')).toBeTruthy()
    expect(screen.getAllByText('任务 39')).toHaveLength(1)
    expect(screen.getAllByText('任务 0')).toHaveLength(1)
    expect(screen.getAllByText('新首屏笔记 0')).toHaveLength(1)
    expect(screen.queryByText('旧首屏笔记 0')).toBeNull()
    expect(screen.getByText('已加载 60 / 60 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.some((call) =>
      call[0].page === 2 && call[0].resultSetRevision === revision)).toBe(true)
    vi.useRealTimers()
  })

  it('reopens from page 1 when a plain continuation first returns the full revision', async () => {
    const taskItem = (id: string, title: string) => result('task', id, title, `/tasks?task=${id}`)
    const taskIdAt = (i: number) => `77777777-7777-4777-8777-${String(i).padStart(12, '0')}`
    const taskAt = (i: number) => taskItem(taskIdAt(i), `任务 ${i}`)
    const range = (from: number, count: number) =>
      Array.from({ length: count }, (_, i) => taskAt(from + i))
    const revision = 'c'.repeat(64)
    // Legacy healthy page 1 has no revision and shows T0-T19 (total 40).
    // The versioned service has T0 unmatched and T40 as newest match, so
    // its page 1 is T40,T1..T19 and page 2 is T20..T39 under revision R.
    const legacyFirst = {
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', range(0, 20), 40),
        group('event', '日程', [], 0),
      ], 1, 2),
      totalCount: 40,
    }
    const versionedSecond = {
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', range(20, 20), 40),
        group('event', '日程', [], 0),
      ], 2, 2),
      totalCount: 40, resultSetRevision: revision,
    }
    const versionedFirst = {
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', [taskAt(40), ...range(1, 19)], 40),
        group('event', '日程', [], 0),
      ], 1, 2),
      totalCount: 40, resultSetRevision: revision,
    }
    searchApiMock.query
      .mockResolvedValueOnce(legacyFirst)
      .mockResolvedValueOnce(versionedSecond)
      .mockResolvedValueOnce(versionedFirst)
      .mockResolvedValueOnce(versionedSecond)

    vi.useFakeTimers({ shouldAdvanceTime: true })
    page('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created')

    expect(await screen.findByText('任务 0')).toBeTruthy()
    expect(screen.queryByText('任务 40')).toBeNull()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1])

    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))

    // The continuation first reveals R: the window must reopen from page 1
    // without a revision, replacing stale T0 with the R first-page identity.
    expect(await screen.findByText('任务 40')).toBeTruthy()
    expect(screen.queryByText('任务 0')).toBeNull()
    expect(screen.getAllByText('任务 40')).toHaveLength(1)
    await waitFor(() => expect(searchApiMock.query.mock.calls.map((call) => call[0].page)
      .slice(0, 3)).toEqual([1, 2, 1]))
    expect(searchApiMock.query.mock.calls[1]?.[0]).not.toHaveProperty('resultSetRevision')
    expect(searchApiMock.query.mock.calls[2]?.[0]).not.toHaveProperty('resultSetRevision')
    expect(screen.getByTestId('location').textContent).toBe('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created')

    expect(await screen.findByText('已加载 20 / 40 条')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('任务 39')).toBeTruthy()
    expect(screen.getAllByText('任务 39')).toHaveLength(1)
    expect(screen.getAllByText('任务 40')).toHaveLength(1)
    expect(screen.queryByText('任务 0')).toBeNull()
    expect(await screen.findByText('已加载 40 / 40 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1, 2])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).toMatchObject({ page: 2, resultSetRevision: revision })
    vi.useRealTimers()
  })

  it('reopens twice in one mount after the URL returns to page 1', async () => {
    const taskItem = (id: string, title: string) => result('task', id, title, `/tasks?task=${id}`)
    const taskIdAt = (seed: string, i: number) => `77777777-7777-4777-8777-${seed}${String(i).padStart(11, '0')}`
    const tasks = (seed: string, label: string, ids: number[]) => ids.map((i) =>
      taskItem(taskIdAt(seed, i), `${label} ${i}`))
    const range = (from: number, count: number) => Array.from({ length: count }, (_, i) => from + i)
    const revisionA = 'd'.repeat(64)
    const revisionB = 'e'.repeat(64)
    const legacy = (label: string, ids: number[]) => ({
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', tasks('1', label, ids), 40),
        group('event', '日程', [], 0),
      ], 1, 2),
      totalCount: 40,
    })
    const versioned = (label: string, pageNumber: number, ids: number[], revision: string) => ({
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', tasks('1', label, ids), 40),
        group('event', '日程', [], 0),
      ], pageNumber, 2),
      totalCount: 40, resultSetRevision: revision,
    })
    const reopenedFirst = deferred<ReturnType<typeof versioned>>()
    searchApiMock.query
      // Query A: healthy revisionless page 1, page 2 first reveals R,
      // the automatic reopen's page 1 is held until released below.
      .mockResolvedValueOnce(legacy('甲任务', range(0, 20)))
      .mockResolvedValueOnce(versioned('甲任务', 2, range(20, 20), revisionA))
      .mockImplementationOnce(() => reopenedFirst.promise)
      // Query B after switching the search term in the same mount: healthy
      // revisionless page 1, page 2 first reveals S, reopened page 1 under S.
      .mockResolvedValueOnce(legacy('乙任务', range(0, 20)))
      .mockResolvedValueOnce(versioned('乙任务', 2, range(20, 20), revisionB))
      .mockResolvedValueOnce(versioned('乙任务', 1, [40, ...range(1, 19)], revisionB))
      .mockResolvedValueOnce(versioned('乙任务', 2, range(20, 20), revisionB))

    vi.useFakeTimers({ shouldAdvanceTime: true })
    page('/search?q=%E7%94%B2&sort=recent_created&page=2')

    expect(await screen.findByText('甲任务 19')).toBeTruthy()
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(3))
    await waitFor(() => expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%94%B2&sort=recent_created'))

    await act(async () => {
      reopenedFirst.resolve(versioned('甲任务', 1, [40, ...range(1, 19)], revisionA))
    })
    expect(await screen.findByText('甲任务 40')).toBeTruthy()
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(3))

    const input = screen.getByLabelText('全局搜索关键词')
    await userEvent.clear(input)
    await userEvent.type(input, '乙')
    await userEvent.click(screen.getByRole('button', { name: '搜索' }))

    expect(await screen.findByText('乙任务 0')).toBeTruthy()
    expect(screen.queryByText('乙任务 40')).toBeNull()
    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))

    expect(await screen.findByText('乙任务 40')).toBeTruthy()
    expect(screen.queryByText('乙任务 0')).toBeNull()
    expect(screen.getAllByText('乙任务 40')).toHaveLength(1)
    // The reopened count flashes past under polling load; gate the manual
    // continuation on the load-more button instead of the transient text.
    await waitFor(() => expect(screen.getByRole('button', { name: '加载更多搜索结果' }))
      .toBeTruthy())
    const callsB = searchApiMock.query.mock.calls.slice(3).map((call) => call[0])
    expect(callsB.slice(0, 3).map((call) => call.page)).toEqual([1, 2, 1])
    expect(callsB[0]).not.toHaveProperty('resultSetRevision')
    expect(callsB[1]).not.toHaveProperty('resultSetRevision')
    expect(callsB[2]).not.toHaveProperty('resultSetRevision')

    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('乙任务 39')).toBeTruthy()
    expect(screen.getAllByText('乙任务 39')).toHaveLength(1)
    await waitFor(() => expect(screen.getByText('已加载 40 / 40 条')).toBeTruthy())
    const lastCall = searchApiMock.query.mock.calls.at(-1)?.[0]
    expect(lastCall).toMatchObject({ page: 2, resultSetRevision: revisionB })
    vi.useRealTimers()
  })

  it('stops a three-page refresh batch at the page that first reveals the revision', async () => {
    const client = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 0 } },
    })
    const taskItem = (id: string, title: string) => result('task', id, title, `/tasks?task=${id}`)
    const taskAt = (i: number) => taskItem(`77777777-7777-4777-8777-${String(i).padStart(12, '0')}`, `任务 ${i}`)
    const range = (from: number, count: number) =>
      Array.from({ length: count }, (_, i) => taskAt(from + i))
    const revisionR = 'f'.repeat(64)
    const legacyPage = (pageNumber: number) => ({
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', range((pageNumber - 1) * 20, 20), 60),
        group('event', '日程', [], 0),
      ], pageNumber, 3),
      totalCount: 60,
    })
    const refreshSecond = {
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', range(41, 19), 60),
        group('event', '日程', [], 0),
      ], 2, 3),
      totalCount: 60, resultSetRevision: revisionR,
    }
    const freshFirst = {
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', [taskAt(60), ...range(1, 19)], 60),
        group('event', '日程', [], 0),
      ], 1, 3),
      totalCount: 60, resultSetRevision: revisionR,
    }
    const freshSecond = {
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', range(20, 20), 60),
        group('event', '日程', [], 0),
      ], 2, 3),
      totalCount: 60, resultSetRevision: revisionR,
    }
    const freshThird = {
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', range(40, 20), 60),
        group('event', '日程', [], 0),
      ], 3, 3),
      totalCount: 60, resultSetRevision: revisionR,
    }
    searchApiMock.query
      .mockResolvedValueOnce(legacyPage(1))
      .mockResolvedValueOnce(legacyPage(2))
      .mockResolvedValueOnce(legacyPage(3))
      .mockResolvedValueOnce(legacyPage(1))
      .mockResolvedValueOnce(refreshSecond)
      .mockResolvedValueOnce(freshFirst)
      .mockResolvedValueOnce(freshSecond)
      .mockResolvedValueOnce(freshThird)

    vi.useFakeTimers({ shouldAdvanceTime: true })
    page('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created&page=3', client)

    expect(await screen.findByText('任务 59')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 3])

    searchApiMock.query.mockClear()
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5_000)
    })

    expect(await screen.findByText('任务 60')).toBeTruthy()
    expect(screen.queryByText('任务 0')).toBeNull()
    await waitFor(() => expect(searchApiMock.query.mock.calls.map((call) => call[0].page)
      .slice(0, 3)).toEqual([1, 2, 1]))
    expect(searchApiMock.query.mock.calls[0]?.[0]).not.toHaveProperty('resultSetRevision')
    expect(searchApiMock.query.mock.calls[1]?.[0]).not.toHaveProperty('resultSetRevision')
    expect(searchApiMock.query.mock.calls[2]?.[0]).not.toHaveProperty('resultSetRevision')

    // The reopened first page may already page on via deep-link restore or
    // still wait for the manual button; drive whichever path is live.
    for (let attempt = 0; attempt < 2 && !screen.queryByText('已加载 60 / 60 条'); attempt += 1) {
      await waitFor(() => expect(
        screen.queryByText('已加载 60 / 60 条')
        ?? screen.queryByRole('button', { name: '加载更多搜索结果' }),
      ).toBeTruthy())
      if (screen.queryByText('已加载 60 / 60 条')) break
      await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    }
    expect(await screen.findByText('任务 59')).toBeTruthy()
    expect(screen.getAllByText('任务 60')).toHaveLength(1)
    expect(screen.getAllByText('任务 59')).toHaveLength(1)
    expect(screen.queryByText('任务 0')).toBeNull()
    expect(await screen.findByText('已加载 60 / 60 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1, 2, 3])
    expect(searchApiMock.query.mock.calls.at(-2)?.[0]).toMatchObject({ page: 2, resultSetRevision: revisionR })
    expect(searchApiMock.query.mock.calls.at(-1)?.[0]).toMatchObject({ page: 3, resultSetRevision: revisionR })
    vi.useRealTimers()
  })

  it('does not let a superseded continuation write page 2 back over the reopen', async () => {
    const taskItem = (id: string, title: string) => result('task', id, title, `/tasks?task=${id}`)
    const taskIdAt = (i: number) => `77777777-7777-4777-8777-${String(i).padStart(12, '0')}`
    const taskAt = (i: number) => taskItem(taskIdAt(i), `任务 ${i}`)
    const range = (from: number, count: number) =>
      Array.from({ length: count }, (_, i) => taskAt(from + i))
    const revision = 'c'.repeat(64)
    const legacyFirst = {
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', range(0, 20), 40),
        group('event', '日程', [], 0),
      ], 1, 2),
      totalCount: 40,
    }
    const versionedSecond = {
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', range(20, 20), 40),
        group('event', '日程', [], 0),
      ], 2, 2),
      totalCount: 40, resultSetRevision: revision,
    }
    const versionedFirst = {
      ...response([
        group('note', '笔记', [], 0),
        group('task', '任务', [taskAt(40), ...range(1, 19)], 40),
        group('event', '日程', [], 0),
      ], 1, 2),
      totalCount: 40, resultSetRevision: revision,
    }
    const continuation = deferred<typeof versionedSecond>()
    const reopened = deferred<typeof versionedFirst>()
    searchApiMock.query
      .mockResolvedValueOnce(legacyFirst)
      .mockImplementationOnce(() => continuation.promise)
      .mockImplementationOnce(() => reopened.promise)
      .mockResolvedValueOnce(versionedSecond)

    vi.useFakeTimers({ shouldAdvanceTime: true })
    page('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created')

    expect(await screen.findByText('任务 0')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(2))

    // The continuation first reveals R while the reopened first page is
    // still in flight: URL and query must stay on the reopened window, no
    // page-2 writeback and no extra request before the user clicks again.
    await act(async () => {
      continuation.resolve(versionedSecond)
    })
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(3))
    await act(async () => {})
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1])
    expect(searchApiMock.query.mock.calls[2]?.[0]).not.toHaveProperty('resultSetRevision')
    expect(screen.getByTestId('location').textContent)
      .toBe('/search?q=%E7%A0%94%E7%A9%B6&sort=recent_created')
    await waitFor(() => expect(searchApiMock.query).toHaveBeenCalledTimes(3))

    await act(async () => {
      reopened.resolve(versionedFirst)
    })
    expect(await screen.findByText('任务 40')).toBeTruthy()
    expect(screen.queryByText('任务 0')).toBeNull()
    expect(screen.getAllByText('任务 40')).toHaveLength(1)
    await waitFor(() => expect(screen.getByRole('button', { name: '加载更多搜索结果' }))
      .toBeTruthy())
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1])

    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('任务 39')).toBeTruthy()
    expect(screen.getAllByText('任务 39')).toHaveLength(1)
    expect(screen.queryByText('任务 0')).toBeNull()
    expect(await screen.findByText('已加载 40 / 40 条')).toBeTruthy()
    expect(searchApiMock.query.mock.calls.map((call) => call[0].page)).toEqual([1, 2, 1, 2])
    expect(searchApiMock.query.mock.calls.at(-1)?.[0])
      .toMatchObject({ page: 2, resultSetRevision: revision })
    vi.useRealTimers()
  })
})
