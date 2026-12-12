// @vitest-environment jsdom
/*
 * P02 手机记录正式页返修验收（真实 MobileRecordsPage + 真实 queries hooks）：
 * 只替换 mobileApi 网络边界，用 deferred Promise 驱动真实查询状态机，
 * 断言筛选传参、下钻继承筛选、按**全范围事件证据**判纯汇总、切换范围不借用旧数据，
 * 翻页只影响时段明细、图表 series 输入与逐层局部重试。ECharts canvas 在 jsdom
 * 不可用，图表 option 的真实值由 mock 捕获断言，画布渲染归浏览器 QA。
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'

const apiMocks = vi.hoisted(() => ({
  overview: vi.fn(),
  heatmap: vi.fn(),
  charts: vi.fn(),
  blocks: vi.fn(),
  devicesManage: vi.fn(),
  blockSessions: vi.fn(),
  sessionEvents: vi.fn(),
}))

vi.mock('./api', () => ({
  mobileApi: {
    analyticsOverview: apiMocks.overview,
    heatmap: apiMocks.heatmap,
    charts: apiMocks.charts,
    timelineBlocks: apiMocks.blocks,
    devicesManage: apiMocks.devicesManage,
    blockSessions: apiMocks.blockSessions,
    sessionEvents: apiMocks.sessionEvents,
  },
}))

const chartOptions = vi.hoisted(() => [] as unknown[])

vi.mock('@/lib/businessDay', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/businessDay')>()),
  todayBusinessDay: () => '2026-12-12',
}))

vi.mock('@/components/viz/echarts-box', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/components/viz/echarts-box')>()
  return {
    ...actual,
    EChartsBox: (props: { option?: unknown }) => {
      chartOptions.push(props.option)
      return <div data-testid="echarts-box" />
    },
  }
})

import { MobileRecordsPage } from './pages/mobile-records-page'

const DEVICES = [
  { deviceId: 'phone-main', displayName: '主力手机' },
  { deviceId: 'phone-alt', displayName: '备用手机' },
]

function overviewData(overrides: Record<string, unknown> = {}) {
  return {
    range: {
      rangeStartUtc: '2026-12-05T20:00:00.000Z',
      rangeEndUtc: '2026-12-12T20:00:00.000Z',
      localStartDate: '2026-12-06',
      localEndDate: '2026-12-12',
    },
    generatedAt: '2026-12-12T00:00:00.000Z',
    totalForegroundSeconds: 7200,
    dailyAverageSeconds: 1028,
    highestUseLocalDate: '2026-12-12',
    peakLocalHour: 20,
    appCount: 2,
    switchOrPickupCount: 3,
    completeness: 0.9,
    quality: {
      usageEventsCoverage: 0.9,
      fallbackShare: 0.1,
      missingMetadataAppCount: 0,
      systemNoiseShare: 0,
      failedOrPartialSyncBatchCount: 0,
      lastSyncAt: '2026-12-12T00:00:00.000Z',
    },
    goalProgress: null,
    anomalies: [],
    suggestions: [],
    ...overrides,
  }
}

const CHART_TITLES: Record<string, string> = {
  'category-share': '分类占比',
  'top-apps': 'Top App',
  'daily-total': '每日趋势',
  'hour-distribution': '小时分布',
  'category-trend': '分类趋势',
  'switch-trend': '切换趋势',
  comparison: '周期对比',
  'goal-marker': '目标进度',
}

function chart(key: string, chartType: string, points: unknown[] = []) {
  return { key, title: CHART_TITLES[key] ?? key, chartType, unit: 'seconds', points }
}

function block(overrides: Record<string, unknown> = {}) {
  return {
    id: 'block-1',
    startUtc: '2026-12-12T12:00:00.000Z',
    endUtc: '2026-12-12T12:30:00.000Z',
    localStart: '2026-12-12 20:00',
    localEnd: '2026-12-12 20:30',
    lifeCategory: '聊天',
    foregroundSeconds: 1800,
    sessionCount: 1,
    appCount: 1,
    topApps: [{ packageName: 'com.tencent.mm', displayName: '微信', foregroundSeconds: 1800 }],
    qualityFlags: [],
    sourceMix: { events: 1800 },
    includesSystemNoise: false,
    ...overrides,
  }
}

type ChartFixture = ReturnType<typeof chart>

function defaultCharts(): ChartFixture[] {
  return [
    chart('category-share', 'category-share'),
    chart('top-apps', 'top-apps'),
    chart('daily-total', 'daily-total'),
    chart('hour-distribution', 'hour-distribution'),
    chart('category-trend', 'category-trend'),
    chart('switch-trend', 'switch-trend'),
  ]
}

type TimelinePage = {
  items: unknown[]
  hasMore: boolean
  totalCount: number
  nextCursor: string | null
}

function pageOf(all: unknown[], page: number, pageSize = 20): TimelinePage {
  const start = (page - 1) * pageSize
  return {
    items: all.slice(start, start + pageSize),
    hasMore: start + pageSize < all.length,
    totalCount: all.length,
    nextCursor: null,
  }
}

function blockHasEvents(raw: unknown): boolean {
  const mix = ((raw ?? {}) as { sourceMix?: Record<string, number> | null }).sourceMix ?? {}
  return (mix.events ?? 0) > 0
}

/**
 * 模拟真实 timeline-blocks 的两种查询：
 * - source=events 只返回事件块，但 totalCount 覆盖**整个筛选范围**（不是当前页）；
 * - 普通查询按 page/pageSize 分页，供时段明细使用。
 */
function mockTimelinePages(all: unknown[], eventBlocks = all.filter(blockHasEvents)) {
  apiMocks.blocks.mockImplementation(async (p: Record<string, unknown>) => {
    if (p.source === 'events') {
      return {
        items: eventBlocks.slice(0, Number(p.pageSize ?? 1)),
        hasMore: eventBlocks.length > 1,
        totalCount: eventBlocks.length,
        nextCursor: null,
      }
    }
    return pageOf(all, Number(p.page ?? 1), Number(p.pageSize ?? 20))
  })
}

function deferred<T>() {
  let resolve!: (v: T) => void
  let reject!: (e: unknown) => void
  const promise = new Promise<T>((res, rej) => {
    resolve = res
    reject = rej
  })
  return { promise, resolve, reject }
}

let client: QueryClient

function renderPage() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
  return render(
    <MemoryRouter initialEntries={['/mobile-records']}>
      <QueryClientProvider client={client}>
        <MobileRecordsPage />
      </QueryClientProvider>
    </MemoryRouter>,
  )
}

beforeEach(() => {
  Element.prototype.hasPointerCapture = () => false
  Element.prototype.setPointerCapture = () => {}
  Element.prototype.releasePointerCapture = () => {}
  Element.prototype.scrollIntoView = () => {}
  vi.stubGlobal('matchMedia', vi.fn().mockImplementation((query: string) => ({
    matches: false,
    media: query,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn(),
  })))
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} })

  chartOptions.length = 0
  apiMocks.overview.mockResolvedValue(overviewData())
  apiMocks.heatmap.mockResolvedValue([])
  apiMocks.charts.mockResolvedValue(defaultCharts())
  apiMocks.blocks.mockImplementation(async (p: Record<string, unknown>) => ({
    ...pageOf([], Number(p.page ?? 1), Number(p.pageSize ?? 20)),
  }))
  apiMocks.devicesManage.mockResolvedValue(DEVICES)
  apiMocks.blockSessions.mockResolvedValue([])
  apiMocks.sessionEvents.mockResolvedValue([])
})

function lastParams(mock: { mock: { calls: unknown[][] } }): Record<string, unknown> {
  const call = mock.mock.calls.at(-1)
  return (call?.[0] ?? {}) as Record<string, unknown>
}

async function settle() {
  await waitFor(() => expect(apiMocks.overview).toHaveBeenCalled())
  // 等待首轮四查询落定（宽松等待至概览指标可见）
  await screen.findByText('使用总时长')
}

afterEach(() => {
  cleanup()
  client?.clear()
  vi.unstubAllGlobals()
  vi.clearAllMocks()
})

describe('MobileRecordsPage P02 筛选', () => {
  it('设备/分类/包名/系统噪声参数真正传入四查询，业务日窗口走上海 04:00', async () => {
    renderPage()
    await settle()

    // 默认多设备范围标识可见（不选设备 = 全部设备累计）
    expect(screen.getByText(/全部设备累计/)).toBeTruthy()
    expect(screen.getByLabelText('设备筛选')).toBeTruthy()
    expect(screen.getByLabelText('分类筛选')).toBeTruthy()
    expect(screen.getByLabelText('包名筛选')).toBeTruthy()
    expect(screen.getByLabelText('包含系统噪声')).toBeTruthy()

    fireEvent.change(screen.getByLabelText('包名筛选'), { target: { value: 'com.tencent.mm' } })

    await waitFor(() => {
      for (const mock of [apiMocks.overview, apiMocks.heatmap, apiMocks.charts, apiMocks.blocks]) {
        expect(lastParams(mock).packageName).toBe('com.tencent.mm')
      }
    })

    const first = lastParams(apiMocks.overview)
    expect(first.rangeStartUtc).toBe('2026-12-05T20:00:00.000Z')
    expect(first.rangeEndUtc).toBe('2026-12-12T20:00:00.000Z')
    expect(first.timezone).toBe('Asia/Shanghai')
    expect(first.deviceId).toBeUndefined()
    expect(first.category).toBeUndefined()
    expect(first.includeSystemNoise).toBeFalsy()

    // 分类与系统噪声同样真正传入（非仅界面摆放）
    fireEvent.change(screen.getByLabelText('分类筛选'), { target: { value: '聊天' } })
    await waitFor(() => {
      expect(lastParams(apiMocks.overview).category).toBe('聊天')
    })
    fireEvent.click(screen.getByLabelText('包含系统噪声'))
    await waitFor(() => {
      expect(lastParams(apiMocks.overview).includeSystemNoise).toBe(true)
    })

    // 选单台设备后范围标识变为该设备，参数传入全部四查询
    fireEvent.change(screen.getByLabelText('设备筛选'), { target: { value: 'phone-main' } })
    await waitFor(() => expect(screen.getByLabelText('当前筛选范围').textContent).toContain('主力手机'))
    await waitFor(() => {
      for (const mock of [apiMocks.overview, apiMocks.heatmap, apiMocks.charts, apiMocks.blocks]) {
        const last = lastParams(mock)
        expect(last.deviceId).toBe('phone-main')
        expect(last.category).toBe('聊天')
        expect(last.packageName).toBe('com.tencent.mm')
      }
    })
  })

  it('Important2：隐藏系统噪声下可见数据只有汇总时不画时段（覆盖率口径不再冒充）', async () => {
    // 复刻评审反例：概览质量含隐藏噪声事件覆盖率约 0.06，但同筛选可见行只有 fallback。
    apiMocks.overview.mockResolvedValue(overviewData({
      quality: {
        usageEventsCoverage: 0.06,
        fallbackShare: 0.94,
        missingMetadataAppCount: 0,
        systemNoiseShare: 0.06,
        failedOrPartialSyncBatchCount: 0,
        lastSyncAt: '2026-12-12T00:00:00.000Z',
      },
    }))
    apiMocks.charts.mockResolvedValue([
      chart('category-share', 'category-share', [{ key: '聊天', label: '聊天', value: 3600, lifeCategory: '聊天' }]),
      chart('top-apps', 'top-apps', [{ key: 'com.tencent.mm', label: '微信', value: 3600, packageName: 'com.tencent.mm' }]),
      chart('daily-total', 'daily-total', [{ key: '2026-12-12', label: '2026-12-12', value: 3600, localDate: '2026-12-12' }]),
      chart('hour-distribution', 'hour-distribution', [{ key: '20', label: '20:00', value: 3600, localHour: 20 }]),
      chart('category-trend', 'category-trend'),
      chart('switch-trend', 'switch-trend', [{ key: '2026-12-12', label: '2026-12-12', value: 2, localDate: '2026-12-12' }]),
    ])
    mockTimelinePages([block({ sourceMix: { fallback: 1800 } })], [])

    renderPage()
    await settle()

    expect(await screen.findAllByText(/仅有时长汇总/)).not.toHaveLength(0)
    expect(screen.queryByText('小时分布')).toBeNull()
    expect(screen.queryByText('切换趋势')).toBeNull()
    expect(screen.queryByText('使用热力图')).toBeNull()
    expect(screen.getByText('Top App')).toBeTruthy()
    expect(screen.getAllByText(/累计/).length).toBeGreaterThan(0)
    fireEvent.click(screen.getByText('微信'))
    expect(screen.queryByText('无会话明细')).toBeNull()
    expect(apiMocks.blockSessions).not.toHaveBeenCalled()
  })

  it('Important2：图表先到而时间线未确认时先隐藏时段图，确认有事件后恢复', async () => {
    const blocksDeferred = deferred<{ items: unknown[]; hasMore: boolean; totalCount: number; nextCursor: string | null }>()
    apiMocks.blocks.mockReturnValue(blocksDeferred.promise)
    apiMocks.charts.mockResolvedValue([
      chart('top-apps', 'top-apps', [{ key: 'com.tencent.mm', label: '微信', value: 3600, packageName: 'com.tencent.mm' }]),
      chart('hour-distribution', 'hour-distribution', [{ key: '20', label: '20:00', value: 3600, localHour: 20 }]),
    ])

    renderPage()
    await screen.findByText('使用总时长')
    // 时间线未返回：时段图不得先画
    expect(screen.queryByText('小时分布')).toBeNull()
    expect(screen.getByText('Top App')).toBeTruthy()

    blocksDeferred.resolve({
      items: [block({ sourceMix: { events: 1800 } })],
      hasMore: false,
      totalCount: 1,
      nextCursor: null,
    })
    expect(await screen.findByText('小时分布')).toBeTruthy()
  })

  it('Important2：概览失败时不默认有事件，时段图先隐藏且概览区保留原因', async () => {
    apiMocks.overview.mockRejectedValue(new Error('概览服务不可用'))
    mockTimelinePages([block({ sourceMix: { fallback: 1800 } })], [])
    apiMocks.charts.mockResolvedValue([
      chart('top-apps', 'top-apps', [{ key: 'com.tencent.mm', label: '微信', value: 3600, packageName: 'com.tencent.mm' }]),
      chart('hour-distribution', 'hour-distribution', [{ key: '20', label: '20:00', value: 3600, localHour: 20 }]),
    ])

    renderPage()
    expect(await screen.findByText(/概览服务不可用/)).toBeTruthy()
    await waitFor(() => expect(screen.queryByText('小时分布')).toBeNull())
    expect(screen.getByText('Top App')).toBeTruthy()
  })

  it('Important1：全范围事件证据判定来源，第一页纯汇总不隐藏图表且翻页前后稳定，切换筛选重新判定', async () => {
    const summaryBlocks = Array.from({ length: 20 }, (_, i) => block({
      id: `summary-${i}`,
      localStart: '2026-12-12 20:00',
      localEnd: '2026-12-12 20:30',
      foregroundSeconds: 1800,
      sourceMix: { fallback: 1800 },
      qualityFlags: ['fallback-only'],
      topApps: [{ packageName: 'com.summary.app', displayName: '汇总应用', foregroundSeconds: 1800 }],
    }))
    const eventBlock = block({
      id: 'event-older',
      localStart: '2026-12-06 04:00',
      localEnd: '2026-12-06 04:30',
      foregroundSeconds: 1200,
      sourceMix: { events: 1200 },
      topApps: [{ packageName: 'com.event.app', displayName: '早期事件应用', foregroundSeconds: 1200 }],
    })
    const allBlocks = [...summaryBlocks, eventBlock]
    const page2 = deferred<TimelinePage>()

    apiMocks.overview.mockResolvedValue(overviewData({
      totalForegroundSeconds: 7200,
      dailyAverageSeconds: 1028,
    }))
    apiMocks.heatmap.mockResolvedValue([{
      bucketStartUtc: '2026-12-05T20:00:00.000Z',
      bucketEndUtc: '2026-12-05T21:00:00.000Z',
      localDate: '2026-12-06',
      localHour: 4,
      lifeCategory: '聊天',
      foregroundSeconds: 600,
      qualityFlags: [],
    }])
    apiMocks.charts.mockResolvedValue([
      chart('top-apps', 'top-apps', [{ key: 'com.event.app', label: '早期事件应用', value: 3600, packageName: 'com.event.app' }]),
      chart('hour-distribution', 'hour-distribution', [{ key: '4', label: '04:00', value: 1200, localHour: 4 }]),
    ])
    apiMocks.blocks.mockImplementation(async (p: Record<string, unknown>) => {
      const summaryFilter = p.packageName === 'com.summary.app'
      const visibleBlocks = summaryFilter ? summaryBlocks : allBlocks
      const eventBlocks = summaryFilter ? [] : [eventBlock]
      if (p.source === 'events') {
        return {
          items: eventBlocks.slice(0, 1),
          hasMore: eventBlocks.length > 1,
          totalCount: eventBlocks.length,
          nextCursor: null,
        }
      }
      const pageNo = Number(p.page ?? 1)
      if (!summaryFilter && pageNo === 2) return page2.promise
      return pageOf(visibleBlocks, pageNo, Number(p.pageSize ?? 20))
    })

    type CapturedOption = {
      xAxis?: { data?: unknown[] }
      yAxis?: { data?: unknown[] }
      series?: { data?: unknown[] }[]
    }
    const chartOption = (predicate: (option: CapturedOption) => boolean) =>
      (chartOptions as CapturedOption[]).find(predicate)
    const hourOption = () => chartOption((option) => option.xAxis?.data?.[0] === '04:00')
    const topAppsOption = () => chartOption((option) => option.yAxis?.data?.includes('早期事件应用') === true)
    const eventProbeCalls = () => apiMocks.blocks.mock.calls
      .filter(([p]) => (p as Record<string, unknown>).source === 'events')

    renderPage()
    await settle()
    expect(await screen.findByText('小时分布')).toBeTruthy()
    expect(screen.queryByText(/该范围只有应用累计时长/)).toBeNull()
    expect(screen.getByText('使用热力图')).toBeTruthy()
    expect((await screen.findAllByText('汇总应用')).length).toBeGreaterThan(0)
    expect(screen.queryByText('早期事件应用')).toBeNull()
    expect(screen.getAllByText(/2 小时/).length).toBeGreaterThan(0)
    expect(await screen.findByLabelText(/2026-12-06 周日 · 10分钟/)).toBeTruthy()
    await waitFor(() => expect(hourOption()?.series?.[0]?.data).toEqual([20]))
    expect(topAppsOption()?.series?.[0]?.data).toEqual([60])

    const overviewCalls = apiMocks.overview.mock.calls.length
    const heatmapCalls = apiMocks.heatmap.mock.calls.length
    const chartsCalls = apiMocks.charts.mock.calls.length
    const probesBeforePaging = eventProbeCalls().length

    fireEvent.click(screen.getByRole('button', { name: '下一页' }))
    await waitFor(() => expect(apiMocks.blocks.mock.calls.some(
      ([p]) => (p as Record<string, unknown>).source !== 'events'
        && Number((p as Record<string, unknown>).page) === 2,
    )).toBe(true))

    // 第二页尚未返回时（placeholder 阶段）：范围级概览/图表/热力必须保持，
    // 不能被时间线分页占位清空；分页只影响时段明细。
    expect(screen.getAllByText(/2 小时/).length).toBeGreaterThan(0)
    expect(screen.getByText('小时分布')).toBeTruthy()
    expect(screen.getByText('使用热力图')).toBeTruthy()
    expect(screen.getByLabelText(/2026-12-06 周日 · 10分钟/)).toBeTruthy()
    expect(hourOption()?.series?.[0]?.data).toEqual([20])
    expect(apiMocks.overview.mock.calls.length).toBe(overviewCalls)
    expect(apiMocks.heatmap.mock.calls.length).toBe(heatmapCalls)
    expect(apiMocks.charts.mock.calls.length).toBe(chartsCalls)
    expect(eventProbeCalls().length).toBe(probesBeforePaging)
    expect(eventProbeCalls().every(([p]) => Number((p as Record<string, unknown>).page) === 1)).toBe(true)

    page2.resolve(pageOf(allBlocks, 2, 20))
    expect(await screen.findByText('早期事件应用')).toBeTruthy()
    expect(screen.getAllByText(/2 小时/).length).toBeGreaterThan(0)
    expect(screen.getByText('小时分布')).toBeTruthy()
    expect(screen.getByText('使用热力图')).toBeTruthy()
    expect(screen.getByLabelText(/2026-12-06 周日 · 10分钟/)).toBeTruthy()
    expect(hourOption()?.series?.[0]?.data).toEqual([20])
    expect(topAppsOption()?.series?.[0]?.data).toEqual([60])

    // 切到只有汇总的筛选：全范围事件证据重新判定为 0，时段内容必须重新隐藏。
    const probesBeforeSummaryFilter = eventProbeCalls().length
    fireEvent.change(screen.getByLabelText('包名筛选'), { target: { value: 'com.summary.app' } })
    await waitFor(() => expect(eventProbeCalls().length).toBeGreaterThan(probesBeforeSummaryFilter))
    await waitFor(() => expect(screen.queryByText('小时分布')).toBeNull())
    expect(screen.queryByText('使用热力图')).toBeNull()
    expect(screen.getAllByText(/该范围只有应用累计时长/).length).toBeGreaterThan(0)

    // 清掉筛选后又必须重新判定为有事件，而不是缓存成纯汇总。
    const probesBeforeClear = eventProbeCalls().length
    fireEvent.change(screen.getByLabelText('包名筛选'), { target: { value: '' } })
    await waitFor(() => expect(eventProbeCalls().length).toBeGreaterThan(probesBeforeClear))
    await waitFor(() => expect(screen.getByText('小时分布')).toBeTruthy())
    expect(screen.getByText('使用热力图')).toBeTruthy()
  })

  it('Minor1：四区块失败时逐区保留原因并各自重试，接线互换会暴露', async () => {
    let blockPageAttempts = 0
    apiMocks.overview
      .mockRejectedValueOnce(new Error('概览服务不可用'))
      .mockResolvedValue(overviewData())
    apiMocks.charts
      .mockRejectedValueOnce(new Error('连接服务器超时'))
      .mockResolvedValue(defaultCharts())
    apiMocks.heatmap
      .mockRejectedValueOnce(new Error('热力图服务不可用'))
      .mockResolvedValue([])
    apiMocks.blocks.mockImplementation(async (p: Record<string, unknown>) => {
      if (p.source === 'events') return pageOf([], 1, 1)
      blockPageAttempts += 1
      if (blockPageAttempts === 1) throw new Error('时间线服务不可用')
      return pageOf([], 1, 20)
    })

    renderPage()
    expect(await screen.findByText(/概览服务不可用/)).toBeTruthy()
    expect(await screen.findByText(/连接服务器超时/)).toBeTruthy()
    expect(await screen.findByText(/热力图服务不可用/)).toBeTruthy()
    expect(await screen.findByText(/时间线服务不可用/)).toBeTruthy()

    const blockPageCalls = () => apiMocks.blocks.mock.calls
      .filter(([p]) => (p as Record<string, unknown>).source !== 'events').length
    const eventProbeCalls = () => apiMocks.blocks.mock.calls
      .filter(([p]) => (p as Record<string, unknown>).source === 'events').length

    function clickRetryFor(title: string) {
      const alert = screen.getByText(title).closest('[role="alert"]')
      expect(alert).toBeTruthy()
      fireEvent.click(within(alert as HTMLElement).getByRole('button', { name: '重试' }))
    }

    // 逐区点击自己的重试按钮：只有对应查询重新调用；只比较总调用数会让两个按钮
    // 接线互换后仍然通过，因此这里每次都锁定其他查询的调用数不变。
    let overviewCalls = apiMocks.overview.mock.calls.length
    let chartsCalls = apiMocks.charts.mock.calls.length
    let heatmapCalls = apiMocks.heatmap.mock.calls.length
    let blockCalls = blockPageCalls()
    let probeCalls = eventProbeCalls()
    clickRetryFor('概览加载失败')
    await waitFor(() => expect(apiMocks.overview.mock.calls.length).toBeGreaterThan(overviewCalls))
    expect(apiMocks.charts.mock.calls.length).toBe(chartsCalls)
    expect(apiMocks.heatmap.mock.calls.length).toBe(heatmapCalls)
    expect(blockPageCalls()).toBe(blockCalls)
    expect(eventProbeCalls()).toBe(probeCalls)

    overviewCalls = apiMocks.overview.mock.calls.length
    chartsCalls = apiMocks.charts.mock.calls.length
    heatmapCalls = apiMocks.heatmap.mock.calls.length
    blockCalls = blockPageCalls()
    probeCalls = eventProbeCalls()
    clickRetryFor('使用热力图加载失败')
    await waitFor(() => expect(apiMocks.heatmap.mock.calls.length).toBeGreaterThan(heatmapCalls))
    expect(apiMocks.overview.mock.calls.length).toBe(overviewCalls)
    expect(apiMocks.charts.mock.calls.length).toBe(chartsCalls)
    expect(blockPageCalls()).toBe(blockCalls)
    expect(eventProbeCalls()).toBe(probeCalls)

    overviewCalls = apiMocks.overview.mock.calls.length
    chartsCalls = apiMocks.charts.mock.calls.length
    heatmapCalls = apiMocks.heatmap.mock.calls.length
    blockCalls = blockPageCalls()
    probeCalls = eventProbeCalls()
    clickRetryFor('图表加载失败')
    await waitFor(() => expect(apiMocks.charts.mock.calls.length).toBeGreaterThan(chartsCalls))
    expect(apiMocks.overview.mock.calls.length).toBe(overviewCalls)
    expect(apiMocks.heatmap.mock.calls.length).toBe(heatmapCalls)
    expect(blockPageCalls()).toBe(blockCalls)
    expect(eventProbeCalls()).toBe(probeCalls)

    overviewCalls = apiMocks.overview.mock.calls.length
    chartsCalls = apiMocks.charts.mock.calls.length
    heatmapCalls = apiMocks.heatmap.mock.calls.length
    blockCalls = blockPageCalls()
    probeCalls = eventProbeCalls()
    clickRetryFor('时间线块加载失败')
    await waitFor(() => expect(blockPageCalls()).toBeGreaterThan(blockCalls))
    expect(apiMocks.overview.mock.calls.length).toBe(overviewCalls)
    expect(apiMocks.charts.mock.calls.length).toBe(chartsCalls)
    expect(apiMocks.heatmap.mock.calls.length).toBe(heatmapCalls)
    expect(eventProbeCalls()).toBe(probeCalls)
    expect(screen.getByText('使用总时长')).toBeTruthy()
  })

  it('Important1：下钻继承设备/分类/包名/噪声筛选并取回原会话', async () => {
    const noiseBlock = block({
      id: 'block-noise',
      lifeCategory: '工具/系统',
      sourceMix: { events: 120 },
      topApps: [{ packageName: 'com.android.systemui', displayName: '系统界面', foregroundSeconds: 120 }],
      includesSystemNoise: true,
    })
    apiMocks.blocks.mockResolvedValue({
      items: [noiseBlock],
      hasMore: false,
      totalCount: 1,
      nextCursor: null,
    })
    apiMocks.blockSessions.mockResolvedValue([{
      id: 'session-noise-1',
      deviceId: 'phone-main',
      packageName: 'com.android.systemui',
      displayName: '系统界面',
      startUtc: '2026-12-12T12:00:00.000Z',
      endUtc: '2026-12-12T12:02:00.000Z',
      durationSeconds: 120,
      lifeCategory: '工具/系统',
      source: 'events',
      confidence: 1,
      qualityFlags: [],
    }])

    renderPage()
    await settle()
    fireEvent.click(screen.getByLabelText('包含系统噪声'))
    fireEvent.change(screen.getByLabelText('包名筛选'), { target: { value: 'com.android.systemui' } })
    await waitFor(() => {
      expect(lastParams(apiMocks.blocks).packageName).toBe('com.android.systemui')
    })

    fireEvent.click(await screen.findByText('系统界面'))
    await waitFor(() => expect(screen.getAllByText('系统界面').length).toBeGreaterThanOrEqual(2))
    expect(apiMocks.blockSessions).toHaveBeenCalled()
    const [, drillParams] = apiMocks.blockSessions.mock.calls.at(-1) as [string, Record<string, unknown>]
    expect(drillParams.packageName).toBe('com.android.systemui')
    expect(drillParams.includeSystemNoise).toBe(true)
    expect(drillParams.timezone).toBe('Asia/Shanghai')
    expect(drillParams.rangeStartUtc).toBeTruthy()
    // 有数据会话回读：原会话 ID 对应行可见（会话行再次出现系统界面），不是成功空响应冒充
    await waitFor(() => expect(screen.getAllByText('系统界面').length).toBeGreaterThanOrEqual(2))
    expect(screen.queryByText('无会话明细')).toBeNull()
  })

  it('Minor1：二级与三级下钻失败各自重试且互不冒充空态', async () => {
    apiMocks.blocks.mockResolvedValue({
      items: [block()],
      hasMore: false,
      totalCount: 1,
      nextCursor: null,
    })
    apiMocks.blockSessions
      .mockRejectedValueOnce(new Error('会话服务超时'))
      .mockResolvedValueOnce([{
        id: 'session-1',
        deviceId: 'phone-main',
        packageName: 'com.tencent.mm',
        displayName: '微信',
        startUtc: '2026-12-12T12:00:00.000Z',
        endUtc: '2026-12-12T12:30:00.000Z',
        durationSeconds: 1800,
        lifeCategory: '聊天',
        source: 'events',
        confidence: 1,
        qualityFlags: [],
      }])
    apiMocks.sessionEvents
      .mockRejectedValueOnce(new Error('事件服务超时'))
      .mockResolvedValue([{ id: 'ev-1', sessionId: 'session-1', deviceId: 'phone-main', packageName: 'com.tencent.mm', eventType: 'foreground', eventTimeUtc: '2026-12-12T12:00:00.000Z', className: null, rawJson: '{}' }])

    renderPage()
    await settle()
    fireEvent.click(screen.getByText('微信'))
    expect(await screen.findByText(/会话服务超时/)).toBeTruthy()
    expect(screen.queryByText('无会话明细')).toBeNull()

    const beforeRetry = apiMocks.blockSessions.mock.calls.length
    fireEvent.click(screen.getByRole('button', { name: '重试' }))
    await waitFor(() => expect(apiMocks.blockSessions.mock.calls.length).toBeGreaterThan(beforeRetry))
    // 二级重试成功后出现会话行
    await waitFor(() => expect(screen.getAllByText('微信').length).toBeGreaterThan(0))

    // 三级：点会话后事件失败，再重试恢复
    const sessionButtons = screen.getAllByText('微信')
    fireEvent.click(sessionButtons[sessionButtons.length - 1]!)
    expect(await screen.findByText(/事件服务超时/)).toBeTruthy()
    expect(screen.queryByText('无事件明细')).toBeNull()
    const eventsBefore = apiMocks.sessionEvents.mock.calls.length
    fireEvent.click(screen.getByRole('button', { name: '重试' }))
    await waitFor(() => expect(apiMocks.sessionEvents.mock.calls.length).toBeGreaterThan(eventsBefore))
    expect(await screen.findByText('foreground')).toBeTruthy()
  })

  it('Minor1：图表 mock 捕获 series 输入按真实点生成', async () => {
    apiMocks.charts.mockResolvedValue([
      chart('top-apps', 'top-apps', [
        { key: 'com.tencent.mm', label: '微信', value: 3600, packageName: 'com.tencent.mm' },
        { key: 'com.ss.android.ugc.aweme', label: '抖音', value: 1800, packageName: 'com.ss.android.ugc.aweme' },
      ]),
      chart('hour-distribution', 'hour-distribution', [
        { key: '20', label: '20:00', value: 1800, localHour: 20 },
      ]),
    ])
    apiMocks.blocks.mockResolvedValue({
      items: [block({ sourceMix: { events: 1800 } })],
      hasMore: false,
      totalCount: 1,
      nextCursor: null,
    })

    renderPage()
    await screen.findByText('Top App')
    await waitFor(() => expect(chartOptions.length).toBeGreaterThan(0))
    type CapturedOption = {
      xAxis?: { data?: unknown[] }
      yAxis?: { data?: unknown[] }
      series?: { data?: unknown[] }[]
    }
    const options = chartOptions as CapturedOption[]
    // 排行图把秒换算成分钟：1800s→30、3600s→60，且按 reverse 后的 y 轴顺序输出。
    const topApps = options.find((option) => option.yAxis?.data?.includes('微信') === true)
    expect(topApps?.yAxis?.data).toEqual(['抖音', '微信'])
    expect(topApps?.series?.[0]?.data).toEqual([30, 60])
    // 小时分布的具体柱值同样是分钟（1800s→30），不是只断言标签出现过。
    const hourDistribution = options.find((option) => option.xAxis?.data?.[0] === '20:00')
    expect(hourDistribution?.series?.[0]?.data).toEqual([30])
  })

  it('Important3：切换设备延迟未返回时不借用旧范围，失败显错重试恢复', async () => {
    // 全部设备：30 分钟 + 备用手机块；主力手机单独：10 分钟 + 主力块（延迟返回）
    apiMocks.overview.mockImplementation(async (p: Record<string, unknown>) =>
      p.deviceId === 'phone-main'
        ? overviewData({ totalForegroundSeconds: 600, dailyAverageSeconds: 600 })
        : overviewData({ totalForegroundSeconds: 1800, dailyAverageSeconds: 1800 }),
    )
    const mainBlocks = deferred<{ items: unknown[]; hasMore: boolean; totalCount: number; nextCursor: string | null }>()
    apiMocks.blocks.mockImplementation(async (p: Record<string, unknown>) => {
      if (p.deviceId === 'phone-main') return mainBlocks.promise
      return {
        items: [block({ id: 'block-alt', topApps: [{ packageName: 'com.example.alt', displayName: '备用应用', foregroundSeconds: 1800 }] })],
        hasMore: false,
        totalCount: 1,
        nextCursor: null,
      }
    })
    apiMocks.charts.mockImplementation(async (p: Record<string, unknown>) =>
      p.deviceId === 'phone-main'
        ? [chart('top-apps', 'top-apps', [{ key: 'com.tencent.mm', label: '微信', value: 600, packageName: 'com.tencent.mm' }])]
        : [chart('top-apps', 'top-apps', [{ key: 'com.example.alt', label: '备用应用', value: 1800, packageName: 'com.example.alt' }])],
    )

    renderPage()
    await settle()
    expect(screen.getAllByText(/30 分钟/).length).toBeGreaterThan(0)
    expect(screen.getByText(/全部设备累计/)).toBeTruthy()

    fireEvent.change(screen.getByLabelText('设备筛选'), { target: { value: 'phone-main' } })
    // 新键未返回：范围标识不得已显示新设备且数值仍为旧值；旧数值不应挂在新范围下
    await waitFor(() => expect(screen.getByLabelText('当前筛选范围').textContent).toContain('范围切换中'))
    expect(screen.queryAllByText(/30 分钟/)).toHaveLength(0)
    expect(screen.queryByText('备用应用')).toBeNull()

    mainBlocks.resolve({
      items: [block({ id: 'block-main', topApps: [{ packageName: 'com.tencent.mm', displayName: '微信', foregroundSeconds: 600 }] })],
      hasMore: false,
      totalCount: 1,
      nextCursor: null,
    })
    await waitFor(() => expect(screen.getByLabelText('当前筛选范围').textContent).toContain('主力手机'))
    expect(screen.getAllByText(/10 分钟/).length).toBeGreaterThan(0)
  })

  it('Important4：全部设备累计显式未去重并可展开逐设备明细', async () => {
    apiMocks.overview.mockResolvedValue(overviewData({
      totalForegroundSeconds: 1800,
      dailyAverageSeconds: 1800,
      suggestions: [{
        code: 'device-cumulative-unduplicated',
        text: '全部设备为“设备累计·未去重”：phone-main 1200 秒 [2026-12-10 21:00–22:00]；phone-alt 600 秒 [2026-12-10 21:00–22:00]',
        drilldownTarget: 'overview:total',
      }],
    }))

    renderPage()
    await settle()
    expect(screen.getAllByText(/30 分钟/).length).toBeGreaterThan(0)

    const details = screen.getByLabelText('设备累计明细') as HTMLDetailsElement
    expect(details.open).toBe(false)
    expect(details.textContent).toContain('phone-main 1200 秒')
    expect(details.textContent).toContain('phone-alt 600 秒')
    expect(details.textContent).toContain('2026-12-10 21:00–22:00')

    fireEvent.click(screen.getByText('设备累计·未去重（展开逐设备明细）'))
    expect(details.open).toBe(true)
    // 明细条目从通用建议中移出，避免同一口径在建议区重复出现
    expect(screen.queryAllByText(/全部设备为“设备累计·未去重”/)).toHaveLength(1)
  })

  it('Important3：切换后首次失败占位消失显错，重试点同范围恢复', async () => {
    let mainAttempts = 0
    apiMocks.overview.mockImplementation(async (p: Record<string, unknown>) => {
      if (p.deviceId === 'phone-main') {
        mainAttempts += 1
        if (mainAttempts === 1) throw new Error('主力手机概览超时')
        return overviewData({ totalForegroundSeconds: 600, dailyAverageSeconds: 600 })
      }
      return overviewData({ totalForegroundSeconds: 1800, dailyAverageSeconds: 1800 })
    })

    renderPage()
    await settle()
    fireEvent.change(screen.getByLabelText('设备筛选'), { target: { value: 'phone-main' } })

    expect(await screen.findByText(/主力手机概览超时/)).toBeTruthy()
    // 失败态不应继续借用全部设备的 30 分钟冒充主力手机
    expect(screen.queryAllByText(/30 分钟/)).toHaveLength(0)

    fireEvent.click(screen.getByRole('button', { name: '重试' }))
    await waitFor(() => expect(screen.getAllByText(/10 分钟/).length).toBeGreaterThan(0))
    expect(screen.getByLabelText('当前筛选范围').textContent).toContain('主力手机')
  })

  it('Important3：同范围刷新失败保留已成功内容（与切换借用区分）', async () => {
    let calls = 0
    apiMocks.overview.mockImplementation(async () => {
      calls += 1
      if (calls === 1) return overviewData({ totalForegroundSeconds: 1800, dailyAverageSeconds: 1800 })
      throw new Error('刷新超时')
    })

    renderPage()
    await settle()
    expect(screen.getAllByText(/30 分钟/).length).toBeGreaterThan(0)

    // 强制刷新（同键 invalidate refetch，筛选不变）：旧成功值保留，错误只在概览区提示
    fireEvent.click(screen.getByText(/强制刷新/))
    expect(await screen.findByText(/刷新超时/)).toBeTruthy()
    expect(screen.getAllByText(/30 分钟/).length).toBeGreaterThan(0)
    expect(screen.getByLabelText('当前筛选范围').textContent).toContain('全部设备累计')
  })
})
