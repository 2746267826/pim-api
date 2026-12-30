// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, renderHook, screen, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { getString, remove, setString, STORAGE_KEYS } from '@/lib/storage'
import { calendarsApi, checklistApi, segmentsApi, taskBooksApi, tasksApi, taskTimerApi } from '../api'
import { useTasksInfinite } from '../queries'
import { TASK_STATUS, type PagedResult, type TaskResponse, type TasksPagedParams } from '../types'
import { TasksPage } from './tasks-page'

vi.mock('@/features/auth/auth-context', () => ({
  useAuth: () => ({ user: { id: 'owner' } }),
}))

function task(index: number, overrides: Partial<TaskResponse> = {}): TaskResponse {
  return {
    id: `task-${index}`, uid: `uid-${index}`, title: `报告 ${index}`, status: TASK_STATUS.needsAction,
    priority: 5, description: null, calendarId: null, taskBookId: null, isInbox: false,
    dtStart: null, plannedEnd: null, due: null, estimatedDuration: null, minimumSegment: null,
    sortOrder: 0, percentComplete: 0, subTasks: [], ...overrides,
  }
}

function page(items: TaskResponse[], number = 1, totalCount = items.length, pageSize = 2): PagedResult<TaskResponse> {
  return { items, page: number, pageSize, totalCount, totalPages: Math.ceil(totalCount / pageSize) }
}

let client: QueryClient
let respond: typeof tasksApi.listPaged
let requests: TasksPagedParams[]

beforeEach(() => {
  Element.prototype.hasPointerCapture = () => false
  Element.prototype.setPointerCapture = () => {}
  Element.prototype.releasePointerCapture = () => {}
  Element.prototype.scrollIntoView = () => {}
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} })
  vi.stubGlobal('matchMedia', () => ({
    matches: true, addListener: vi.fn(), removeListener: vi.fn(), addEventListener: vi.fn(), removeEventListener: vi.fn(),
  }))
  client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 60_000 } } })
  requests = []
  // 模拟服务端将每批限制为两条，确保客户端按响应中的大小决定下一批。
  respond = async ({ page: number }) => number === 2
    ? page([task(3, { priority: 9 })], 2, 3)
    : page([task(2), task(1)], 1, 3)
  vi.spyOn(tasksApi, 'listPaged').mockImplementation(async (params, options) => {
    if (!params.sortBy) return page([]) // 优先级分布与今日未完成总数
    requests.push(params)
    return respond(params, options)
  })
  vi.spyOn(taskBooksApi, 'list').mockResolvedValue([{
    id: 'book', name: '学习', kind: 'task', status: 'Active', domainProjectId: null, taskCount: 112,
  }])
  vi.spyOn(calendarsApi, 'list').mockResolvedValue([{
    id: 'old', name: '工作', kind: 'task', eventCount: 0, color: '#0088ff', isDefault: false,
    source: 'local', outlookCalendarBindingId: null, canEdit: true, defaultMuted: false,
  }])
  vi.spyOn(tasksApi, 'create').mockResolvedValue(task(4))
  vi.spyOn(tasksApi, 'update').mockResolvedValue(task(1))
  vi.spyOn(segmentsApi, 'list').mockResolvedValue([])
  vi.spyOn(taskTimerApi, 'state').mockImplementation(async (taskId) => ({
    taskId, taskStatus: TASK_STATUS.needsAction, runningSegmentId: null, runningSince: null,
    accumulatedSeconds: 0, segmentCount: 0,
  }))
})

afterEach(() => {
  cleanup()
  client.clear()
  remove(STORAGE_KEYS.calendarTaskSort)
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

function renderPage(path = '/tasks') {
  return render(
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={[path]}>
        <TasksPage />
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

function click(name: string) {
  fireEvent.click(screen.getByRole('button', { name }))
}

async function pick(label: string, option: string) {
  fireEvent.click(screen.getByRole('combobox', { name: label }))
  fireEvent.click(await screen.findByRole('option', { name: option }))
}

async function loadAndSelect() {
  const loadMore = await screen.findByRole('button', { name: '加载更多' })
  await waitFor(() => expect((loadMore as HTMLButtonElement).disabled).toBe(false))
  fireEvent.click(loadMore)
  await screen.findByText('报告 3')
  // 选择首批也存在的 ID，确保切换后确实清空选择。
  fireEvent.click(screen.getByRole('checkbox', { name: '选择 报告 2' }))
  expect(screen.getByText('已选 1 项')).toBeTruthy()
}

describe('L04 任务列表', () => {
  it('每种条件变化回到首批并清除原多选，快捷条件独立叠加，重置恢复未完成范围', async () => {
    renderPage()
    await screen.findByText('共 3 条')
    const open = [TASK_STATUS.needsAction, TASK_STATUS.inProcess]
    expect(requests[0]).toMatchObject({ status: open, sortBy: 'due', page: 1, pageSize: 50 })
    expect(screen.getByText('已加载 2 条')).toBeTruthy()
    expect(screen.queryByText('报告 3')).toBeNull()

    async function change(action: () => void | Promise<void>) {
      await loadAndSelect()
      const count = requests.length
      await action()
      await waitFor(() => {
        expect(requests.length).toBeGreaterThan(count)
        expect(requests.at(-1)?.page).toBe(1)
        expect((screen.getByRole('button', { name: '加载更多' }) as HTMLButtonElement).disabled).toBe(false)
      })
      expect(requests.slice(count).map((params) => params.page)).toEqual([1])
      expect(screen.queryByText('报告 3')).toBeNull()
      expect(screen.queryByText('已选 1 项')).toBeNull()
    }

    await change(() => { fireEvent.change(screen.getByLabelText('搜索任务标题'), { target: { value: '报告' } }) })
    await change(() => pick('筛选任务本', '学习 (112)'))
    await change(() => click('已完成'))
    await change(() => click('今日截止'))
    await change(() => pick('任务排序', '优先级（高到低）'))
    expect(requests.at(-1)).toMatchObject({
      search: '报告', taskBookId: 'book', status: [...open, TASK_STATUS.completed], dueToday: true, sortBy: 'priority',
    })
    await change(() => click('未指定任务本'))
    click('今日已安排')
    click('高优先')
    click('收集箱')
    await waitFor(() => expect(requests.at(-1)).toMatchObject({
      withoutTaskBook: true, inbox: true, priority: 9, dueToday: true, plannedToday: true,
    }))
    expect(requests.at(-1)?.taskBookId).toBeUndefined()
    expect(requests.at(-1)?.dueFrom).toBeUndefined()
    expect(requests.at(-1)?.plannedTo).toBeUndefined()
    click('全部状态')
    await waitFor(() => expect(requests.at(-1)?.status).toBeUndefined())
    click('重置筛选')
    await waitFor(() => expect(requests.at(-1)).toEqual({ status: open, sortBy: 'priority', page: 1, pageSize: 50 }))
    expect(tasksApi.update).not.toHaveBeenCalled()
    expect(tasksApi.create).not.toHaveBeenCalled()
  }, 15_000)

  it('详情关闭、编辑取消保留顺序、检索与已加载范围，重新进页记住排序', async () => {
    setString(STORAGE_KEYS.calendarTaskSort, 'invalid')
    const view = renderPage('/tasks?taskBookId=book')
    await screen.findByText('报告 2')
    expect(requests[0].sortBy).toBe('due')
    await pick('任务排序', '优先级（高到低）')
    await waitFor(() => {
      expect(requests.at(-1)).toMatchObject({ page: 1, taskBookId: 'book', sortBy: 'priority' })
      expect((screen.getByRole('button', { name: '加载更多' }) as HTMLButtonElement).disabled).toBe(false)
    })
    expect(getString(STORAGE_KEYS.calendarTaskSort)).toBe('priority')
    fireEvent.change(screen.getByLabelText('搜索任务标题'), { target: { value: '报告' } })
    click('今日已安排')
    await waitFor(() => {
      expect(requests.at(-1)).toMatchObject({
        page: 1, search: '报告', taskBookId: 'book', plannedToday: true, sortBy: 'priority',
      })
      expect((screen.getByRole('button', { name: '加载更多' }) as HTMLButtonElement).disabled).toBe(false)
    })
    await loadAndSelect()
    const loadedRequest = requests.at(-1)
    expect(loadedRequest).toMatchObject({
      page: 2, search: '报告', taskBookId: 'book', plannedToday: true, sortBy: 'priority',
    })
    const count = requests.length
    fireEvent.click(screen.getByText('报告 3'))
    const dialog = await screen.findByRole('dialog', { name: '任务详情' })
    expect(within(dialog).getByText('最高')).toBeTruthy()
    fireEvent.click(within(dialog).getByText('关闭'))
    fireEvent.click(screen.getByText('报告 3'))
    click('编辑')
    fireEvent.click(await screen.findByRole('button', { name: '取消' }))
    expect(screen.getAllByRole('checkbox').map((item) => item.getAttribute('aria-label')))
      .toEqual(['选择 报告 2', '选择 报告 1', '选择 报告 3'])
    expect(screen.getByText('已选 1 项')).toBeTruthy()
    expect(screen.getByDisplayValue('报告')).toBeTruthy()
    expect(requests).toHaveLength(count)
    expect(requests.at(-1)).toBe(loadedRequest)
    expect(tasksApi.update).not.toHaveBeenCalled()
    view.unmount()
    renderPage()
    await screen.findByText('报告 2')
    expect(requests.at(-1)).toMatchObject({ page: 1, sortBy: 'priority' })
  })

  it('从搜索清单命中进入任务详情并聚焦服务端返回的清单序号', async () => {
    const detailTask = task(9)
    vi.spyOn(tasksApi, 'get').mockResolvedValue(detailTask)
    vi.spyOn(checklistApi, 'list').mockResolvedValue([
      { id: '00000000-0000-4000-8000-000000000001', taskId: detailTask.id, title: '整理资料', isDone: false, sortOrder: 1 },
      { id: '00000000-0000-4000-8000-000000000002', taskId: detailTask.id, title: '核对发布清单', isDone: false, sortOrder: 2 },
    ])

    renderPage(`/tasks?task=${detailTask.id}&field=checklist&index=2`)

    const dialog = await screen.findByRole('dialog', { name: '任务详情' })
    const matchedItem = await within(dialog).findByText('核对发布清单')
    const target = matchedItem.closest('[data-search-field="checklist"][data-search-index="2"]')
    await waitFor(() => expect(target).toBe(document.activeElement))
    expect(target?.className).toContain('ring-primary/40')
    expect(checklistApi.list).toHaveBeenCalledWith(detailTask.id, expect.anything())
  })

  it('追加失败保留已有任务，重试同一批并按稳定 ID 去重，切回之前条件只显示首批', async () => {
    let attempt = 0
    respond = async (params) => {
      if (params.page === 1) return page([task(2), task(1)], 1, 4)
      if (++attempt === 1) throw new Error('读取下一批超时')
      return page([task(1, { title: '报告修订' }), task(3)], 2, 4)
    }
    renderPage()
    fireEvent.click(await screen.findByRole('button', { name: '加载更多' }))
    await screen.findByText('读取下一批超时')
    expect(screen.getByText('报告 2')).toBeTruthy()
    click('重试加载更多')
    await screen.findByText('报告 3')
    expect(requests.map(({ page }) => page)).toEqual([1, 2, 2])
    expect(screen.getAllByRole('checkbox')).toHaveLength(3)
    expect(screen.getByText('报告修订')).toBeTruthy()
    expect(screen.queryByText('报告 1')).toBeNull()
    click('今日截止')
    await screen.findByText('已加载 2 条')
    click('今日截止')
    await screen.findByText('已加载 2 条')
    expect(requests.map(({ page }) => page)).toEqual([1, 2, 2, 1, 1])
    expect(screen.queryByText('报告 3')).toBeNull()
  })

  it.each([
    ['/tasks?taskBookId=book', '学习', { taskBookId: 'book' }],
    ['/tasks?taskBookId=old', '工作（旧任务簿）', { calendarId: 'old', taskBookId: null }],
    ['/tasks?withoutTaskBook=true', '不指定任务本', { taskBookId: null }],
  ] as const)('从 %s 新建时按所属来源写入默认任务本', async (path, label, membership) => {
    renderPage(path)
    await screen.findByText('报告 2')
    click('新建任务')
    const dialog = await screen.findByRole('dialog', { name: '新建任务' })
    expect(within(dialog).getByLabelText('任务本').textContent).toContain(label)
    fireEvent.change(within(dialog).getByLabelText('标题 *'), { target: { value: '新任务' } })
    click('保存')
    await waitFor(() => expect(tasksApi.create).toHaveBeenCalledWith(expect.objectContaining({ title: '新任务', ...membership })))
  })

  it('按独立本优先显示双重归属，清空时只更新两个归属字段', async () => {
    respond = async () => page([task(1, { taskBookId: 'book', calendarId: 'old' }), task(2, { calendarId: 'old' })])
    renderPage()
    await screen.findAllByText('工作（旧任务簿）')
    fireEvent.click(screen.getByText('报告 1'))
    click('编辑')
    await pick('任务本', '不指定任务本')
    click('保存')
    await waitFor(() => expect(tasksApi.update).toHaveBeenCalledWith('task-1', { taskBookId: null, calendarId: null }))
  })

  it('超过 100 个结果时继续请求第三批并保持服务端顺序', async () => {
    const tasks = Array.from({ length: 101 }, (_, i) => task(101 - i))
    respond = async ({ page: number = 1, pageSize = 50 }) =>
      page(tasks.slice((number - 1) * pageSize, number * pageSize), number, tasks.length, pageSize)
    const { result } = renderHook(() => useTasksInfinite({ sortBy: 'due', pageSize: 50 }), {
      wrapper: ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
    })
    await waitFor(() => expect(result.current.data?.totalCount).toBe(101))
    await act(async () => { await result.current.fetchNextPage() })
    await waitFor(() => expect(result.current.data?.items).toHaveLength(100))
    await act(async () => { await result.current.fetchNextPage() })
    await waitFor(() => expect(result.current.hasNextPage).toBe(false))
    expect(result.current.data?.items.map(({ id }) => id)).toEqual(tasks.map(({ id }) => id))
    expect(requests.map(({ page }) => page)).toEqual([1, 2, 3])
  })
})
