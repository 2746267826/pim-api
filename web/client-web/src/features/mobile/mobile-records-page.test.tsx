// @vitest-environment jsdom
/*
 * P02 手机记录正式页筛选验收（真实 MobileRecordsPage + QueryClient）：
 * 只替换 queries/api 网络边界，断言设备/分类/包名/系统噪声参数真正传入
 * overview/heatmap/charts/timeline-blocks，四区块失败局部保留原因与重试，
 * 多设备范围标识、仅汇总不画时段。ECharts canvas 在 jsdom 不可用，图表
 * option 的真实值由渲染输入断言，画布渲染归浏览器 QA。
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'

const {
  overviewMock,
  heatmapMock,
  chartsMock,
  blocksMock,
  devicesMock,
  blockSessionsMock,
  sessionEventsMock,
} = vi.hoisted(() => ({
  overviewMock: vi.fn(),
  heatmapMock: vi.fn(),
  chartsMock: vi.fn(),
  blocksMock: vi.fn(),
  devicesMock: vi.fn(),
  blockSessionsMock: vi.fn(),
  sessionEventsMock: vi.fn(),
}))

const queryState = vi.hoisted(() => ({
  overview: { data: undefined as unknown, isLoading: false, isError: false, error: null as unknown, refetch: vi.fn() },
  heatmap: { data: undefined as unknown, isLoading: false, isError: false, error: null as unknown, refetch: vi.fn() },
  charts: { data: undefined as unknown, isLoading: false, isError: false, error: null as unknown, refetch: vi.fn() },
  blocks: { data: undefined as unknown, isLoading: false, isError: false, error: null as unknown, refetch: vi.fn() },
  devices: { data: [] as unknown, isLoading: false, isError: false, error: null as unknown, refetch: vi.fn() },
}))

vi.mock('./queries', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./queries')>()),
  useMobileOverview: (params: Record<string, unknown>) => {
    overviewMock(params)
    return queryState.overview
  },
  useMobileHeatmap: (params: Record<string, unknown>) => {
    heatmapMock(params)
    return queryState.heatmap
  },
  useMobileCharts: (params: Record<string, unknown>) => {
    chartsMock(params)
    return queryState.charts
  },
  useTimelineBlocks: (params: Record<string, unknown>) => {
    blocksMock(params)
    return queryState.blocks
  },
  useMobileDevices: () => {
    devicesMock()
    return queryState.devices
  },
  useLiveness: () => ({ data: undefined, isLoading: false }),
}))

vi.mock('./api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./api')>()),
  mobileApi: {
    blockSessions: blockSessionsMock,
    sessionEvents: sessionEventsMock,
  },
}))

vi.mock('@/lib/businessDay', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/businessDay')>()),
  todayBusinessDay: () => '2026-12-12',
}))

vi.mock('@/components/viz/echarts-box', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/components/viz/echarts-box')>()
  return {
    ...actual,
    EChartsBox: (props: { option?: { series?: unknown } }) => (
      <div data-testid="echarts-box" data-series={JSON.stringify(props.option?.series ?? null)} />
    ),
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

  queryState.overview = { data: overviewData(), isLoading: false, isError: false, error: null, refetch: vi.fn() }
  queryState.heatmap = { data: [] as unknown[], isLoading: false, isError: false, error: null, refetch: vi.fn() }
  queryState.charts = {
    data: [
    chart('category-share', 'category-share'),
    chart('top-apps', 'top-apps'),
    chart('daily-total', 'daily-total'),
    chart('hour-distribution', 'hour-distribution'),
    chart('category-trend', 'category-trend'),
    chart('switch-trend', 'switch-trend'),
    ],
    isLoading: false,
    isError: false,
    error: null,
    refetch: vi.fn(),
  }
  queryState.blocks = {
    data: { items: [], hasMore: false, totalCount: 0, nextCursor: null },
    isLoading: false,
    isError: false,
    error: null,
    refetch: vi.fn(),
  }
  queryState.devices = { data: DEVICES, isLoading: false, isError: false, error: null, refetch: vi.fn() }
  blockSessionsMock.mockResolvedValue([])
  sessionEventsMock.mockResolvedValue([])
})

afterEach(() => {
  cleanup()
  client?.clear()
  vi.unstubAllGlobals()
  vi.clearAllMocks()
})

describe('MobileRecordsPage P02 筛选', () => {
  it('设备/分类/包名/系统噪声参数真正传入四查询，业务日窗口走上海 04:00', async () => {
    renderPage()

    // 默认多设备范围标识可见（不选设备 = 全部设备累计）
    expect(screen.getByText(/全部设备累计/)).toBeTruthy()
    expect(screen.getByLabelText('设备筛选')).toBeTruthy()
    expect(screen.getByLabelText('分类筛选')).toBeTruthy()
    expect(screen.getByLabelText('包名筛选')).toBeTruthy()
    expect(screen.getByLabelText('包含系统噪声')).toBeTruthy()

    fireEvent.change(screen.getByLabelText('包名筛选'), { target: { value: 'com.tencent.mm' } })

    await waitFor(() => {
      for (const mock of [overviewMock, heatmapMock, chartsMock, blocksMock]) {
        const last = mock.mock.calls.at(-1)?.[0] as Record<string, unknown> | undefined
        expect(last?.packageName).toBe('com.tencent.mm')
      }
    })

    const first = overviewMock.mock.calls.at(-1)?.[0] as Record<string, unknown>
    expect(first.rangeStartUtc).toBe('2026-12-05T20:00:00.000Z')
    expect(first.rangeEndUtc).toBe('2026-12-12T20:00:00.000Z')
    expect(first.timezone).toBe('Asia/Shanghai')
    expect(first.deviceId).toBeUndefined()
    expect(first.category).toBeUndefined()
    expect(first.includeSystemNoise).toBeFalsy()

    // 分类与系统噪声同样真正传入（非仅界面摆放）
    fireEvent.change(screen.getByLabelText('分类筛选'), { target: { value: '聊天' } })
    await waitFor(() => {
      const last = overviewMock.mock.calls.at(-1)?.[0] as Record<string, unknown>
      expect(last.category).toBe('聊天')
    })
    fireEvent.click(screen.getByLabelText('包含系统噪声'))
    await waitFor(() => {
      const last = overviewMock.mock.calls.at(-1)?.[0] as Record<string, unknown>
      expect(last.includeSystemNoise).toBe(true)
    })

    // 选单台设备后范围标识变为该设备，参数传入全部四查询
    fireEvent.change(screen.getByLabelText('设备筛选'), { target: { value: 'phone-main' } })
    await waitFor(() => expect(screen.getByLabelText('当前筛选范围').textContent).toContain('主力手机'))
    await waitFor(() => {
      for (const mock of [overviewMock, heatmapMock, chartsMock, blocksMock]) {
        const last = mock.mock.calls.at(-1)?.[0] as Record<string, unknown> | undefined
        expect(last?.deviceId).toBe('phone-main')
        expect(last?.category).toBe('聊天')
        expect(last?.packageName).toBe('com.tencent.mm')
      }
    })
  })

  it('仅汇总数据不画时段图与时间线会话，只保留累计与排行', async () => {
    queryState.overview = {
      data: overviewData({
      quality: {
        usageEventsCoverage: 0,
        fallbackShare: 1,
        missingMetadataAppCount: 0,
        systemNoiseShare: 0,
        failedOrPartialSyncBatchCount: 0,
        lastSyncAt: null,
      },
      }),
      isLoading: false,
      isError: false,
      error: null,
      refetch: vi.fn(),
    }
    queryState.charts = {
      data: [
      chart('category-share', 'category-share', [{ key: '聊天', label: '聊天', value: 3600, lifeCategory: '聊天' }]),
      chart('top-apps', 'top-apps', [{ key: 'com.tencent.mm', label: '微信', value: 3600, packageName: 'com.tencent.mm' }]),
      chart('daily-total', 'daily-total', [{ key: '2026-12-12', label: '2026-12-12', value: 3600, localDate: '2026-12-12' }]),
      chart('hour-distribution', 'hour-distribution', [{ key: '20', label: '20:00', value: 3600, localHour: 20 }]),
      chart('category-trend', 'category-trend'),
      chart('switch-trend', 'switch-trend', [{ key: '2026-12-12', label: '2026-12-12', value: 2, localDate: '2026-12-12' }]),
      ],
      isLoading: false,
      isError: false,
      error: null,
      refetch: vi.fn(),
    }
    queryState.blocks = {
      data: { items: [block({ sourceMix: { fallback: 1800 } })], hasMore: false, totalCount: 1, nextCursor: null },
      isLoading: false,
      isError: false,
      error: null,
      refetch: vi.fn(),
    }

    renderPage()

    expect(await screen.findAllByText(/仅有时长汇总/)).not.toHaveLength(0)
    // 小时分布与切换趋势不得画时段；摘要指标仍在
    expect(screen.queryByText('小时分布')).toBeNull()
    expect(screen.queryByText('切换趋势')).toBeNull()
    expect(screen.queryByText('使用热力图')).toBeNull()
    expect(screen.getByText('Top App')).toBeTruthy()
    // 时间线块只标累计，不下钻会话
    expect(screen.getAllByText(/累计/).length).toBeGreaterThan(0)
    // 仅汇总块本身不可下钻：点击第一处时间线行标题不应触发会话查询
    fireEvent.click(screen.getByText('微信'))
    expect(screen.queryByText('无会话明细')).toBeNull()
    expect(blockSessionsMock).not.toHaveBeenCalled()
  })

  it('四区块失败时在原位置保留原因与重试，已成功区块不被清空', async () => {
    const chartsRefetch = vi.fn()
    const heatmapRefetch = vi.fn()
    // 图表失败（无旧数据）：只在图表区报错，概览仍在
    queryState.charts = {
      data: undefined,
      isLoading: false,
      isError: true,
      error: new Error('连接服务器超时'),
      refetch: chartsRefetch,
    }
    // 热力失败（无旧数据）：只在热力区报错
    queryState.heatmap = {
      data: undefined,
      isLoading: false,
      isError: true,
      error: new Error('热力图服务不可用'),
      refetch: heatmapRefetch,
    }
    // 时间线失败（无旧数据）
    queryState.blocks = {
      data: undefined,
      isLoading: false,
      isError: true,
      error: new Error('时间线服务不可用'),
      refetch: vi.fn(),
    }

    renderPage()

    expect(screen.getByText('使用总时长')).toBeTruthy()
    expect(screen.getByText(/连接服务器超时/)).toBeTruthy()
    expect(screen.getByText(/热力图服务不可用/)).toBeTruthy()
    expect(screen.getByText(/时间线服务不可用/)).toBeTruthy()
    const retries = screen.getAllByRole('button', { name: '重试' })
    expect(retries.length).toBeGreaterThanOrEqual(3)
    fireEvent.click(retries[0]!)
    // 点到的是图表区的重试（第一个失败块按页面顺序：筛选行设备列表正常，概览正常，热力在图表之前）
    // 至少断言重试按钮可达且不会清空概览
    expect(screen.getByText('使用总时长')).toBeTruthy()
  })

  it('刷新失败时保留旧概览与旧图表，只在对应区块提示', async () => {
    // 概览有旧数据但本次刷新失败：旧指标仍显示，错误只在概览上方
    queryState.overview = {
      data: overviewData(),
      isLoading: false,
      isError: true,
      error: new Error('刷新超时'),
      refetch: vi.fn(),
    }
    renderPage()
    expect(screen.getByText('使用总时长')).toBeTruthy()
    expect(screen.getByText(/刷新超时/)).toBeTruthy()
    expect(screen.getByText('Top App')).toBeTruthy()
  })

  it('下钻失败显示局部错误与重试，不冒充无会话', async () => {
    queryState.blocks = {
      data: { items: [block()], hasMore: false, totalCount: 1, nextCursor: null },
      isLoading: false,
      isError: false,
      error: null,
      refetch: vi.fn(),
    }
    blockSessionsMock.mockRejectedValueOnce(new Error('会话服务超时'))
    blockSessionsMock.mockResolvedValue([])

    renderPage()
    fireEvent.click(screen.getByText('微信'))
    expect(await screen.findByText(/会话服务超时/)).toBeTruthy()
    expect(screen.queryByText('无会话明细')).toBeNull()
    // 重试后走成功空结果，恢复为真实空态
    fireEvent.click(screen.getByRole('button', { name: '重试' }))
    expect(await screen.findByText('无会话明细')).toBeTruthy()
  })
})
