// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { StrictMode } from 'react'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import {
  createMemoryRouter,
  RouterProvider,
} from 'react-router'
import { setApiBase } from '@/lib/apiBase'
import type { GlobalSearchResult, SearchGroup, SearchResult } from './types'
import { GlobalSearchPage } from './pages/global-search-page'
import {
  readSearchScroll,
  searchWindowKey,
  writeSearchScroll,
} from './search-scroll-memory'

const searchApiMock = vi.hoisted(() => ({
  query: vi.fn(),
}))

vi.mock('./api', () => ({ searchApi: searchApiMock }))
vi.mock('@/features/auth/auth-context', () => ({
  useAuth: () => ({ user: { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa' } }),
}))

const OWNER_ID = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const SERVER = 'https://192.0.2.10:5858'

function plainNoteAnchor(id: string): string {
  return `note|${id}|||||||body|1`
}

function noteResult(index: number, page: number): SearchResult {
  const id = `${page}${String(index).padStart(7, '0')}-1111-4111-8111-111111111111`
  return {
    moduleName: 'notes',
    type: 'note',
    id,
    title: `第${page}页笔记 ${index}`,
    snippet: '梯度 的摘要',
    url: `/native-notes?note=${id}`,
    domain: 'note',
    score: 90,
    matchedFields: ['正文'],
    fieldLocations: [{ field: 'body', label: '正文', index: 1 }],
    sourceState: 'server',
    updatedAt: '2026-11-25T08:00:00Z',
    createdAt: '2026-11-20T08:00:00Z',
    sortKey: `note|${id}`,
  }
}

function group(items: SearchResult[], totalCount = 45): SearchGroup {
  return { domain: 'note', label: '笔记', totalCount, items }
}

function response(items: SearchResult[], pageNumber: number): GlobalSearchResult {
  return {
    items,
    page: pageNumber,
    pageSize: 20,
    totalCount: 45,
    totalPages: 3,
    query: '研究',
    scope: 'all',
    match: 'all',
    sort: 'relevance',
    groups: [
      group(items),
      { domain: 'task', label: '任务', totalCount: 0, items: [] },
      { domain: 'event', label: '日程', totalCount: 0, items: [] },
    ],
    generatedAt: '2026-11-25T09:00:00Z',
    resultSetRevision: 'rs-return-path',
  }
}

function NoteStub() {
  return <p>打开的笔记</p>
}

function renderSearch(entry: string, { strict = false } = {}) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  const router = createMemoryRouter([
    { path: '/search', element: <GlobalSearchPage /> },
    { path: '/native-notes', element: <NoteStub /> },
  ], { initialEntries: [entry] })
  const tree = (
    <QueryClientProvider client={client}>
      <RouterProvider router={router} />
    </QueryClientProvider>
  )
  render(strict ? <StrictMode>{tree}</StrictMode> : tree)
  return router
}

const windowKey = (sort: 'relevance' | 'recent_edited' = 'relevance') => searchWindowKey({
  ownerId: OWNER_ID,
  serverBinding: SERVER,
  query: '研究',
  scope: 'all',
  match: 'all',
  sort,
  noteFields: 'all',
})

function scroller(): HTMLElement {
  const element = document.querySelector<HTMLElement>('[data-search-results-scroller]')
  if (!element) throw new Error('缺少搜索结果滚动容器')
  return element
}

beforeEach(() => {
  vi.resetAllMocks()
  sessionStorage.clear()
  setApiBase(SERVER)
})

afterEach(() => {
  cleanup()
  setApiBase('')
})

describe('GlobalSearchPage return path', () => {
  it('restores loaded later pages, the clicked result and a non-zero browse position', async () => {
    const pages = [
      response(Array.from({ length: 20 }, (_, index) => noteResult(index, 1)), 1),
      response(Array.from({ length: 20 }, (_, index) => noteResult(index, 2)), 2),
      response(Array.from({ length: 5 }, (_, index) => noteResult(index, 3)), 3),
    ]
    searchApiMock.query.mockImplementation(async ({ page }: { page: number }) => pages[page - 1])

    const router = renderSearch('/search?q=%E7%A0%94%E7%A9%B6')
    await screen.findByText('第1页笔记 0')
    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('第2页笔记 0')).toBeTruthy()
    expect(screen.getByText('已加载 40 / 45 条')).toBeTruthy()
    expect(router.state.location.search).toBe('?q=%E7%A0%94%E7%A9%B6&page=2')

    const list = scroller()
    list.scrollTop = 1260
    fireEvent.scroll(list)
    await userEvent.click(screen.getByRole('link', { name: /第2页笔记 7/ }))
    expect(await screen.findByText('打开的笔记')).toBeTruthy()
    expect(router.state.location.pathname).toBe('/native-notes')

    const saved = readSearchScroll(sessionStorage, windowKey())
    expect(saved?.top).toBe(1260)
    expect(saved?.loaded).toBe(40)
    expect(saved?.anchor).toBe(plainNoteAnchor(noteResult(7, 2).id))

    await router.navigate(-1)
    expect(await screen.findByText('第2页笔记 7')).toBeTruthy()
    await waitFor(() => expect(scroller().scrollTop).toBe(1260))
    expect(screen.getByText('已加载 40 / 45 条')).toBeTruthy()
    const returned = screen.getByRole('link', { name: /第2页笔记 7/ })
    expect(returned.getAttribute('data-search-returned')).toBe('true')
    expect(returned.getAttribute('aria-current')).toBe('true')
    expect(screen.getByText('第1页笔记 1').closest('a')?.getAttribute('data-search-returned'))
      .toBeNull()
    expect(screen.getByLabelText('全局搜索关键词')).toHaveProperty('value', '研究')

    await userEvent.click(screen.getByRole('button', { name: '加载更多搜索结果' }))
    expect(await screen.findByText('第3页笔记 0')).toBeTruthy()
    expect(screen.getByText('已加载 45 / 45 条')).toBeTruthy()
    expect(router.state.location.search).toBe('?q=%E7%A0%94%E7%A9%B6&page=3')
  })

  it('does not reuse a browse position across a different search window', async () => {
    searchApiMock.query.mockResolvedValue(
      response(Array.from({ length: 20 }, (_, index) => noteResult(index, 1)), 1),
    )
    writeSearchScroll(sessionStorage, windowKey('recent_edited'), {
      loaded: 20,
      top: 900,
      anchor: plainNoteAnchor(noteResult(3, 1).id),
    })

    renderSearch('/search?q=%E7%A0%94%E7%A9%B6')
    expect(await screen.findByText('第1页笔记 0')).toBeTruthy()
    expect(scroller().scrollTop).toBe(0)
    expect(screen.queryByRole('link', { name: /第1页笔记 3/ })?.getAttribute('aria-current'))
      .toBeNull()
  })

  it('returns focus to the query when the saved source hit disappeared', async () => {
    const items = Array.from({ length: 20 }, (_, index) => noteResult(index, 1))
      .filter((_, index) => index !== 7)
    searchApiMock.query.mockResolvedValue(response(items, 1))
    writeSearchScroll(sessionStorage, windowKey(), {
      loaded: 20,
      top: 1260,
      anchor: plainNoteAnchor(noteResult(7, 1).id),
    })

    renderSearch('/search?q=%E7%A0%94%E7%A9%B6')
    expect(await screen.findByText('第1页笔记 0')).toBeTruthy()
    expect(screen.queryByRole('link', { name: /第1页笔记 7/ })).toBeNull()
    await waitFor(() => expect(document.activeElement).toBe(
      screen.getByLabelText('全局搜索关键词'),
    ))
  })

  it('does not treat another source of the same note as the returned source', async () => {
    const source = noteResult(7, 1)
    const currentSource: SearchResult = {
      ...source,
      fieldLocations: [{
        field: 'body',
        label: '正文',
        index: 1,
        versionId: 'current-version',
        sourceId: 'image:other-block',
      }],
    }
    searchApiMock.query.mockResolvedValue(response([currentSource], 1))
    writeSearchScroll(sessionStorage, windowKey(), {
      loaded: 20,
      top: 1260,
      anchor: `note|${source.id}||old-version|image:old-block||||body|1`,
    })

    renderSearch('/search?q=%E7%A0%94%E7%A9%B6')
    expect(await screen.findByText('第1页笔记 7')).toBeTruthy()
    await waitFor(() => expect(document.activeElement).toBe(
      screen.getByLabelText('全局搜索关键词'),
    ))
    expect(screen.getByRole('link', { name: /第1页笔记 7/ })
      .getAttribute('data-search-returned')).toBeNull()
  })

  it('keeps the pending restore snapshot across the StrictMode mount/cancel/mount cycle', async () => {
    const pages = [
      response(Array.from({ length: 20 }, (_, index) => noteResult(index, 1)), 1),
      response(Array.from({ length: 20 }, (_, index) => noteResult(index, 2)), 2),
    ]
    searchApiMock.query.mockImplementation(async ({ page }: { page: number }) => pages[page - 1])
    writeSearchScroll(sessionStorage, windowKey(), {
      loaded: 40,
      top: 1260,
      anchor: plainNoteAnchor(noteResult(7, 2).id),
    })

    // 开发态 StrictMode 会立即执行一次卸载清理；清理不得把待恢复的位置写成 0。
    renderSearch('/search?q=%E7%A0%94%E7%A9%B6&page=2', { strict: true })

    expect(await screen.findByText('已加载 40 / 45 条')).toBeTruthy()
    await waitFor(() => expect(scroller().scrollTop).toBe(1260))
    const saved = readSearchScroll(sessionStorage, windowKey())
    expect(saved?.loaded).toBe(40)
    expect(saved?.top).toBe(1260)
    expect(screen.getByRole('link', { name: /第2页笔记 7/ }).getAttribute('data-search-returned'))
      .toBe('true')
  })
})
