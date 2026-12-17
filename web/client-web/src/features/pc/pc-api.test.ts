// @vitest-environment jsdom
/*
 * PW-19：pc 域的契约形状测试（真实 method/path/query/body）。
 * P03 扩展：质量缺口（/pc/quality missingSegments）、浏览器断开与最后心跳
 * （/pc/tracker/health/latest）、业务日口径（Asia/Shanghai 04:00 起算）与
 * 失败时保留已加载内容，均在本文件覆盖；页面渲染由两页组件负责。
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createElement, type ReactNode } from 'react'
import { cleanup, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { businessDayOf, businessDayRange, businessDayShift, todayBusinessDay } from '@/lib/businessDay'
import { clearTokens, setTokens } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import { pcApi } from './api'
import {
  browserHeartbeatView,
  formatMissingSegment,
  formatShanghaiDateTime,
  hasTrackerEventsQualityComponent,
  missingSegmentMinutes,
  parseQualityMissingSegments,
  pcQualityPath,
  retainedBucketKey,
  trackerHealthLatestPath,
  useAppUsage,
  useBrowserDaily,
  useBrowserSummary,
  useBrowserTimeline,
  useCategoryDictionary,
  usePcSummary,
  usePcQuality,
  useTrackerHealthLatest,
} from './queries'
vi.mock('@/components/viz/echarts-box', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/components/viz/echarts-box')>()
  return {
    ...actual,
    EChartsBox: () => createElement('div', { 'data-testid': 'echarts-box' }),
  }
})

import { PcTrackerPage } from './pages/pc-tracker-page'
import { BrowserPage } from './pages/browser-page'

const BASE = 'https://192.0.2.10:5858'
let calls: { url: string; method: string; body: unknown }[] = []

function envelope(data: unknown): Response {
  return new Response(JSON.stringify({ code: 0, message: 'ok', data }), {
    status: 200,
    headers: { 'content-type': 'application/json' },
  })
}

function errorEnvelope(status: number, message: string): Response {
  return new Response(JSON.stringify({ code: status, message, data: null }), {
    status,
    headers: { 'content-type': 'application/json' },
  })
}

function queryWrapper(client: QueryClient) {
  return ({ children }: { children: ReactNode }) =>
    createElement(QueryClientProvider, { client }, children)
}

function newClient(): QueryClient {
  return new QueryClient({ defaultOptions: { queries: { retry: false } } })
}

/** 按 URL 路径分发 stub：handler 返回该路径应答的 Response。 */
function stubFetchByPath(handler: (url: URL) => Response) {
  calls = []
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input)
      calls.push({
        url,
        method: init?.method ?? 'GET',
        body: typeof init?.body === 'string' ? JSON.parse(init.body) : null,
      })
      return handler(new URL(url))
    }),
  )
}

beforeEach(() => {
  calls = []
  setApiBase(BASE)
  clearTokens()
  // jsdom 无 ResizeObserver（EChartsBox 挂载需要），补空实现；MatchMedia 供 motion 降级判定
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} })
  if (!window.matchMedia) {
    window.matchMedia = (query: string) => ({
      matches: false, media: query, onchange: null,
      addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false,
    }) as MediaQueryList
  }
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      calls.push({
        url: String(input),
        method: init?.method ?? 'GET',
        body: typeof init?.body === 'string' ? JSON.parse(init.body) : null,
      })
      return envelope({ items: [], totalCount: 0 })
    }),
  )
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  setApiBase('')
  clearTokens()
})

describe('pc 域真实请求形状', () => {
  it('summary：GET /api/v1/pc/summary，date 与 force 走查询串', async () => {
    await pcApi.summary('2026-10-11', true)
    const q = new URL(calls.at(-1)!.url).searchParams
    expect(calls.at(-1)!.url.startsWith(`${BASE}/api/v1/pc/summary?`)).toBe(true)
    expect(q.get('date')).toBe('2026-10-11')
    expect(q.get('force')).toBe('true')
  })

  it('browserTimeline：date 必须出现在查询串里', async () => {
    await pcApi.browserTimeline('2026-10-11')
    expect(calls.at(-1)!.url).toBe(`${BASE}/api/v1/pc/browser-tt/timeline?date=2026-10-11`)
  })

  it('browserImport：POST 正文带契约必填字段 content', async () => {
    await pcApi.browserImport({ content: '{"a":1}', mode: 'add' })
    expect(calls.at(-1)).toMatchObject({
      method: 'POST',
      url: `${BASE}/api/v1/pc/browser-tt/import`,
      body: { content: '{"a":1}', mode: 'add' },
    })
  })

  it('categoryDictionary：GET 契约路径', async () => {
    await pcApi.categoryDictionary()
    expect(calls.at(-1)).toMatchObject({
      method: 'GET',
      url: `${BASE}/api/v1/pc/categories/dictionary`,
    })
  })
})

/* ── P03：采集缺口（/api/v1/pc/quality 的 missingSegments）────────────── */

const qualityWithGaps = {
  overallStatus: 'warning',
  label: '存在缺口',
  message: 'm',
  checkedAt: '2026-09-27T12:00:00.000Z',
  components: [
    {
      key: 'tracker-events',
      name: 'PC 原生追踪事件',
      status: 'warning',
      message: 'm',
      details: {
        // 本地（+08:00）07:00–13:00 与 15:00–16:00 两段中段缺口，故意倒序放入
        missingSegments: [
          { startUtc: '2026-09-27T07:00:00.0000000+00:00', endUtc: '2026-09-27T08:00:00.0000000+00:00' },
          { startUtc: '2026-09-26T23:00:00.0000000+00:00', endUtc: '2026-09-27T05:00:00.0000000+00:00' },
        ],
        missingHours: 'x',
        missingHourCount: '2',
      },
    },
    { key: 'keystats', name: '键鼠', status: 'healthy', message: 'ok', details: {} },
  ],
  issues: [],
  nextSteps: [],
}

describe('P03 质量缺口解析', () => {
  it('只取 tracker-events 组件的 missingSegments 并按起点升序', () => {
    const segments = parseQualityMissingSegments(qualityWithGaps)
    expect(segments).toHaveLength(2)
    expect(segments[0].startUtc).toBe('2026-09-26T23:00:00.0000000+00:00')
    expect(segments[1].startUtc).toBe('2026-09-27T07:00:00.0000000+00:00')
    expect(missingSegmentMinutes(segments)).toBe(420)
  })

  it('无效段（结束不晚于开始、不可解析时间）被丢弃，空输入得空数组', () => {
    const bad = {
      components: [{
        key: 'tracker-events',
        details: {
          missingSegments: [
            { startUtc: '2026-09-27T05:00:00.000Z', endUtc: '2026-09-27T05:00:00.000Z' },
            { startUtc: 'not-a-time', endUtc: '2026-09-27T05:00:00.000Z' },
            { startUtc: '2026-09-27T06:00:00.000Z' },
            'junk',
          ],
        },
      }],
    }
    expect(parseQualityMissingSegments(bad)).toEqual([])
    expect(parseQualityMissingSegments(null)).toEqual([])
    expect(parseQualityMissingSegments(undefined)).toEqual([])
    expect(parseQualityMissingSegments({ components: [] })).toEqual([])
  })

  it('缺口时刻按 Asia/Shanghai 墙钟展示（UTC+8，不随浏览器本地时区漂移）', () => {
    const [first] = parseQualityMissingSegments(qualityWithGaps)
    expect(formatMissingSegment(first)).toBe('2026-09-27 07:00–2026-09-27 13:00（Asia/Shanghai）')
    // 2026-09-27T10:00Z = 上海 18:00
    expect(formatShanghaiDateTime(Date.parse('2026-09-27T10:00:00.000Z'))).toBe('2026-09-27 18:00')
  })
})

/* ── P03：浏览器断开与最后心跳（/pc/tracker/health/latest）────────────── */

describe('P03 浏览器心跳视图', () => {
  it('断开时最后心跳 = 上报时刻 − 心跳年龄', () => {
    const view = browserHeartbeatView({
      deviceId: 'dev-b',
      browserConnected: false,
      browserHeartbeatAgeSeconds: 3600,
      reportedAt: '2026-09-27T10:00:00.000Z',
    })
    expect(view.state).toBe('disconnected')
    expect(view.deviceId).toBe('dev-b')
    expect(view.lastHeartbeatAtMs).toBe(Date.parse('2026-09-27T09:00:00.000Z'))
    expect(formatShanghaiDateTime(view.lastHeartbeatAtMs!)).toBe('2026-09-27 17:00')
  })

  it('连接时同样给出最后心跳（年龄 30 秒）', () => {
    const view = browserHeartbeatView({
      deviceId: 'dev-a',
      browserConnected: true,
      browserHeartbeatAgeSeconds: 30,
      reportedAt: '2026-09-27T10:00:00.000Z',
    })
    expect(view.state).toBe('connected')
    expect(view.lastHeartbeatAtMs).toBe(Date.parse('2026-09-27T09:59:30.000Z'))
  })

  it('无心跳年龄时最后心跳退回上报时刻；无健康数据时为 unknown', () => {
    const view = browserHeartbeatView({
      deviceId: 'dev-a',
      browserConnected: false,
      browserHeartbeatAgeSeconds: null,
      reportedAt: '2026-09-27T10:00:00.000Z',
    })
    expect(view.state).toBe('disconnected')
    expect(view.lastHeartbeatAtMs).toBe(Date.parse('2026-09-27T10:00:00.000Z'))
    expect(browserHeartbeatView(null).state).toBe('unknown')
    expect(browserHeartbeatView(undefined).lastHeartbeatAtMs).toBeNull()
  })
})

/* ── P03：业务日口径（上海 04:00 起算）────────────────────────────────── */

describe('P03 业务日', () => {
  it('凌晨 04:00 前归前一业务日，04:00 起归当日', () => {
    // UTC 19:59 = 上海次日 03:59 → 仍属前一业务日 2026-09-27
    expect(businessDayOf(new Date('2026-09-27T19:59:00.000Z'))).toBe('2026-09-27')
    // UTC 20:00 = 上海次日 04:00 → 新业务日开始
    expect(businessDayOf(new Date('2026-09-27T20:00:00.000Z'))).toBe('2026-09-28')
  })

  it('业务日窗口换算为 UTC = 前一日 20:00Z 起、整 24 小时', () => {
    expect(businessDayRange('2026-09-27')).toEqual({
      startUtc: '2026-09-26T20:00:00.000Z',
      endUtc: '2026-09-27T20:00:00.000Z',
    })
    expect(todayBusinessDay(new Date('2026-09-27T16:00:00.000Z'))).toBe('2026-09-27')
  })
})

/* ── P03：queries 接线（请求形状）与失败局部保留 ──────────────────────── */

describe('P03 hooks 请求形状', () => {
  it('usePcQuality 按业务日请求 /pc/quality，且契约无 deviceId 时不臆造该参数', async () => {
    stubFetchByPath(() => envelope(qualityWithGaps))
    const hook = renderHook(() => usePcQuality('2026-09-27'), { wrapper: queryWrapper(newClient()) })
    await waitFor(() => expect(hook.result.current.data).toBeDefined())
    const url = new URL(calls.at(-1)!.url)
    expect(url.pathname).toBe('/api/v1/pc/quality')
    expect(url.searchParams.get('date')).toBe('2026-09-27')
    expect(url.searchParams.get('deviceId')).toBeNull()
    expect(pcQualityPath('2026-09-27')).toBe('/api/v1/pc/quality?date=2026-09-27')
  })

  it('useTrackerHealthLatest：健康接口 404（尚无设备上报）译为 null 数据而不是错误态', async () => {
    stubFetchByPath(() => errorEnvelope(404, 'not found'))
    const hook = renderHook(() => useTrackerHealthLatest(), { wrapper: queryWrapper(newClient()) })
    await waitFor(() => expect(hook.result.current.isSuccess).toBe(true))
    expect(hook.result.current.data).toBeNull()
    expect(new URL(calls.at(-1)!.url).pathname).toBe(trackerHealthLatestPath)
  })

  it('useBrowserTimeline / useBrowserSummary 把日期与范围原样传给 browser-tt 接口', async () => {
    stubFetchByPath(() => envelope([]))
    const timeline = renderHook(() => useBrowserTimeline('2026-09-27'), { wrapper: queryWrapper(newClient()) })
    await waitFor(() => expect(timeline.result.current.isSuccess).toBe(true))
    expect(new URL(calls.at(-1)!.url).searchParams.get('date')).toBe('2026-09-27')

    stubFetchByPath(() => envelope({ sites: [] }))
    const summary = renderHook(
      () => useBrowserSummary({ from: '2026-09-21', to: '2026-09-27' }),
      { wrapper: queryWrapper(newClient()) },
    )
    await waitFor(() => expect(summary.result.current.isSuccess).toBe(true))
    const q = new URL(calls.at(-1)!.url).searchParams
    expect(q.get('from')).toBe('2026-09-21')
    expect(q.get('to')).toBe('2026-09-27')
    expect(q.get('deviceId')).toBeNull()
  })
})

describe('P03 失败局部保留已加载内容', () => {
  it('切业务日后请求失败：保留上一个业务日的成功数据并标记 showingRetainedData', async () => {
    let fail = false
    stubFetchByPath(() => (fail ? errorEnvelope(500, 'boom') : envelope(qualityWithGaps)))
    const hook = renderHook(
      (props: { date: string }) => usePcQuality(props.date),
      { wrapper: queryWrapper(newClient()), initialProps: { date: '2026-09-27' } },
    )
    await waitFor(() => expect(hook.result.current.data).toBeDefined())
    const firstData = hook.result.current.data

    fail = true
    hook.rerender({ date: '2026-09-28' })
    await waitFor(() => expect(hook.result.current.isError).toBe(true))
    // 失败只落在该查询的局部状态：旧的成功内容不清空，且明确标为保留数据
    expect(hook.result.current.data).toBe(firstData)
    expect(hook.result.current.isPlaceholderData || hook.result.current.showingRetainedData).toBe(true)
  })

  it('跨 remount 保留：同 QueryClient 卸载重挂后备份仍可读出（复审 Minor-2）', async () => {
    const client = newClient()
    stubFetchByPath(() => envelope(qualityWithGaps))
    const first = renderHook(() => usePcQuality('2026-09-27'), { wrapper: queryWrapper(client) })
    await waitFor(() => expect(first.result.current.data).toBeDefined())
    first.unmount()
    // 换到新业务日且请求挂起：备份来自 QueryClient 层，不随组件卸载重置
    let resolveFetch: ((r: Response) => void) | null = null
    vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((resolve) => { resolveFetch = resolve })))
    const second = renderHook(() => usePcQuality('2026-09-28'), { wrapper: queryWrapper(client) })
    await waitFor(() => {
      expect(second.result.current.data).toBeDefined()
      expect(second.result.current.isPlaceholderData || second.result.current.showingRetainedData).toBe(true)
    })
    resolveFetch!(envelope(qualityWithGaps))
    second.unmount()
  })

  it('跨账号切换后旧备份不串用（Minor-B）：同 QueryClient 新代际首次失败不显示上一账号数据', async () => {
    const client = newClient()
    setTokens('account-a-access', 'account-a-refresh')
    stubFetchByPath(() => envelope(qualityWithGaps))
    const first = renderHook(() => usePcQuality('2026-09-27'), { wrapper: queryWrapper(client) })
    await waitFor(() => expect(first.result.current.data).toBeDefined())
    first.unmount()
    // 登出并换账号登录：auth-session 代际递增，备份须同步失效（仅计数值变化，不涉及 token 内容断言）
    clearTokens()
    setTokens('account-b-access', 'account-b-refresh')
    stubFetchByPath(() => errorEnvelope(500, 'boom-b'))
    const second = renderHook(() => usePcQuality('2026-09-28'), { wrapper: queryWrapper(client) })
    await waitFor(() => expect(second.result.current.isError).toBe(true))
    expect(second.result.current.data).toBeUndefined()
    expect(second.result.current.showingRetainedData).toBe(false)
    expect(second.result.current.isPlaceholderData).toBe(false)
    second.unmount()
  })

  it('无任何成功数据时失败不伪造内容（data 为 undefined）', async () => {
    stubFetchByPath(() => errorEnvelope(500, 'boom'))
    const hook = renderHook(() => usePcQuality('2026-09-27'), { wrapper: queryWrapper(newClient()) })
    await waitFor(() => expect(hook.result.current.isError).toBe(true))
    expect(hook.result.current.data).toBeUndefined()
    expect(hook.result.current.showingRetainedData).toBe(false)
  })

  it('聚合类 hook 失败同样保留数据（useAppUsage，复审 Important-1 接入面）', async () => {
    let fail = false
    stubFetchByPath(() => (fail ? errorEnvelope(500, 'boom') : envelope({ items: [{ appName: 'Code.exe', totalMinutes: 60 }], totalMinutes: 60 })))
    const hook = renderHook(
      (props: { date: string }) => useAppUsage({ date: props.date }),
      { wrapper: queryWrapper(newClient()), initialProps: { date: '2026-09-27' } },
    )
    await waitFor(() => expect(hook.result.current.data).toBeDefined())
    const firstData = hook.result.current.data
    fail = true
    hook.rerender({ date: '2026-09-28' })
    await waitFor(() => expect(hook.result.current.isError).toBe(true))
    expect(hook.result.current.data).toBe(firstData)
    expect(hook.result.current.isPlaceholderData || hook.result.current.showingRetainedData).toBe(true)
  })

  it('usePcSummary 失败时同样保留已加载内容（复审 Important-1；api.ts 已登记签名无 signal）', async () => {
    let fail = false
    const summaryOk = {
      keystats: null, heatmap: [], timeline: [], sessions: [], metrics: null, categories: [],
    }
    stubFetchByPath(() => (fail ? errorEnvelope(500, 'boom') : envelope(summaryOk)))
    const hook = renderHook(
      (props: { date: string }) => usePcSummary(props.date),
      { wrapper: queryWrapper(newClient()), initialProps: { date: '2026-09-27' } },
    )
    await waitFor(() => expect(hook.result.current.data).toBeDefined())
    const firstData = hook.result.current.data
    fail = true
    hook.rerender({ date: '2026-09-28' })
    await waitFor(() => expect(hook.result.current.isError).toBe(true))
    expect(hook.result.current.data).toBe(firstData)
  })
})

describe('Minor-C retainedBucketKey 桶边界与跨 remount 备份', () => {
  it('browserDaily 桶去掉 from/to 两个范围段：改新范围不绑定旧 from', () => {
    expect(retainedBucketKey(['pc', 'browser', 'daily', '2026-09-21', '2026-09-27']))
      .toBe(JSON.stringify(['pc', 'browser', 'daily']))
    expect(retainedBucketKey(['pc', 'browser', 'daily', '2026-09-01', '2026-09-07']))
      .toBe(retainedBucketKey(['pc', 'browser', 'daily', '2026-09-21', '2026-09-27']))
  })

  it('category-dictionary 两段单例键整键成桶，不再无备份；单段/空键仍无桶', () => {
    expect(retainedBucketKey(['pc', 'category-dictionary']))
      .toBe(JSON.stringify(['pc', 'category-dictionary']))
    expect(retainedBucketKey(['pc'])).toBeNull()
    expect(retainedBucketKey([])).toBeNull()
  })

  it('既有桶形状不回归：force 键保留完整范围段，日期键去掉末段', () => {
    expect(retainedBucketKey(['pc', 'summary', '2026-09-27', false]))
      .toBe(JSON.stringify(['pc', 'summary', '2026-09-27']))
    expect(retainedBucketKey(['pc', 'quality', '2026-09-27']))
      .toBe(JSON.stringify(['pc', 'quality']))
    expect(retainedBucketKey(['pc', 'browser', 'summary', '2026-09-21~2026-09-27']))
      .toBe(JSON.stringify(['pc', 'browser', 'summary']))
  })

  it('分类字典跨 remount 备份可读（两段键边界）：挂起重挂先显示旧字典', async () => {
    const client = newClient()
    const dictionary = [{ id: 'd1', name: '编程', color: '#123456' }]
    stubFetchByPath(() => envelope(dictionary))
    const first = renderHook(() => useCategoryDictionary(), { wrapper: queryWrapper(client) })
    await waitFor(() => expect(first.result.current.data).toEqual(dictionary))
    first.unmount()
    // 清 TanStack 缓存只留备份层：单例键同键重挂本会被缓存命中，挡不住桶断裂回归
    client.clear()
    let resolveFetch: ((r: Response) => void) | null = null
    vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((resolve) => { resolveFetch = resolve })))
    const second = renderHook(() => useCategoryDictionary(), { wrapper: queryWrapper(client) })
    await waitFor(() => {
      expect(second.result.current.data).toEqual(dictionary)
      expect(second.result.current.showingRetainedData || second.result.current.isPlaceholderData).toBe(true)
    })
    resolveFetch!(envelope(dictionary))
    second.unmount()
  })

  it('浏览器日趋势跨 remount 改 from/to 后备份仍可读（桶边界）：挂起重挂先显示旧范围行', async () => {
    const client = newClient()
    const rows = [{ date: '2026-09-27', host: 'a.example.com', focusMs: 1000, visitCount: 1, runMs: 0, mediaMs: 0 }]
    stubFetchByPath(() => envelope(rows))
    const first = renderHook(() => useBrowserDaily('2026-09-21', '2026-09-27'), { wrapper: queryWrapper(client) })
    await waitFor(() => expect(first.result.current.data).toEqual(rows))
    first.unmount()
    let resolveFetch: ((r: Response) => void) | null = null
    vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((resolve) => { resolveFetch = resolve })))
    const second = renderHook(() => useBrowserDaily('2026-09-01', '2026-09-07'), { wrapper: queryWrapper(client) })
    await waitFor(() => {
      expect(second.result.current.data).toEqual(rows)
      expect(second.result.current.showingRetainedData || second.result.current.isPlaceholderData).toBe(true)
    })
    resolveFetch!(envelope(rows))
    second.unmount()
  })
})

describe('P03 页面渲染（复审 Minor-5 / Minor-1 / Minor-7 / Important-1）', () => {
  function pageElement(node: ReactNode, client: QueryClient) {
    return createElement(QueryClientProvider, { client }, node)
  }

  const summaryWithTimeline = {
    keystats: null,
    heatmap: [],
    timeline: [{
      start: '2026-09-27T03:00:00.0400000+00:00',
      end: '2026-09-27T03:30:00.0400000+00:00',
      durationMinutes: 30,
      appName: 'code',
      windowTitle: 'main.ts',
      categoryName: '编程/折腾',
      categoryColor: '#6B5EE4',
      classificationConfidence: 1,
    }],
    sessions: [],
    metrics: {
      totalRecordedDuration: '7h 07m',
      activeInputDuration: '',
      idleDuration: '',
      sessionCount: 0,
      activeAppCount: 0,
      totalKeyPresses: 0,
      totalClicks: 0,
      appSwitchCount: 0,
      switchFrequency: 0,
      mostFocusedApp: '',
      keyClickRatio: 0,
    },
    categories: [],
  }

  const emptySummary = { keystats: null, heatmap: [], timeline: [], sessions: [], metrics: null, categories: [] }

  /** PC 页分发 stub：summary 可返回挂起的 Promise 以冻结加载窗口，其余端点按既有用例同样应答。 */
  function stubPcPageFetch(summary: () => Response | Promise<Response>, health: unknown) {
    calls = []
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = new URL(String(input))
        calls.push({
          url: String(input),
          method: init?.method ?? 'GET',
          body: typeof init?.body === 'string' ? JSON.parse(init.body) : null,
        })
        if (url.pathname.endsWith('/pc/summary')) return summary()
        if (url.pathname.endsWith('/pc/quality')) return envelope(qualityWithGaps)
        if (url.pathname.endsWith('/tracker/health/latest')) return envelope(health)
        if (url.pathname.endsWith('/activity-analysis')) return envelope({ date: '2026-09-27', blockMinutes: 60, blocks: [] })
        if (url.pathname.includes('/aggregation/')) return envelope({ items: [] })
        if (url.pathname.endsWith('/productivity/dashboard')) return envelope({ todayScore: 0, productiveHours: 0, distractingHours: 0, neutralHours: 0, targetHours: 0, goalMet: false, weeklyTrend: [] })
        return envelope([])
      }),
    )
  }

  it('Minor-A 加载中：摘要瓦片骨架+加载说明与时间线骨架+新业务日副标题同现，无保留标注', async () => {
    let resolveSummary: ((r: Response) => void) | null = null
    let summaryCalls = 0
    stubPcPageFetch(() => {
      summaryCalls += 1
      if (summaryCalls === 1) return new Promise<Response>((resolve) => { resolveSummary = resolve })
      return envelope(emptySummary)
    }, { deviceId: 'dev-a', browserConnected: true, browserHeartbeatAgeSeconds: 30, reportedAt: '2026-09-27T10:00:00.000Z' })
    render(pageElement(createElement(PcTrackerPage), newClient()))
    await waitFor(() => expect(screen.getByText('正在加载所选业务日的记录…')).toBeTruthy())
    expect(screen.queryByText('记录时长')).toBeNull()
    expect(screen.queryByText(/显示上一次成功加载的摘要/)).toBeNull()
    expect(screen.queryByText(/显示上一次成功加载的时间线/)).toBeNull()
    expect(document.querySelector('[aria-label="时间线加载中"]')).toBeTruthy()
    expect(screen.getByText(`业务日 ${todayBusinessDay()}（+08:00 墙钟）`)).toBeTruthy()
    resolveSummary!(envelope(emptySummary))
    await waitFor(() => expect(screen.getByText('记录时长')).toBeTruthy())
  })

  it('Minor-A 保留旧值：切换业务日加载窗口内瓦片保留旧值并标注，时间线副标题标注保留且旧时间条仍可见', async () => {
    let hang = false
    let resolveSummary: ((r: Response) => void) | null = null
    stubPcPageFetch(() => {
      if (!hang) return envelope(summaryWithTimeline)
      return new Promise<Response>((resolve) => { resolveSummary = resolve })
    }, { deviceId: 'dev-b', browserConnected: false, browserHeartbeatAgeSeconds: 3600, reportedAt: '2026-09-27T10:00:00.000Z' })
    render(pageElement(createElement(PcTrackerPage), newClient()))
    const firstDay = todayBusinessDay()
    await waitFor(() => expect(screen.getByText('7h 07m')).toBeTruthy())
    expect(screen.getByText(`业务日 ${firstDay}（+08:00 墙钟）`)).toBeTruthy()
    expect(screen.queryByText(/显示上一次成功加载的摘要/)).toBeNull()
    expect(screen.queryByText(/显示上一次成功加载的时间线/)).toBeNull()
    hang = true
    fireEvent.click(screen.getByLabelText('前一天'))
    await waitFor(() => expect(screen.getByText(/显示上一次成功加载的摘要/)).toBeTruthy())
    expect(screen.getByText('记录时长')).toBeTruthy()
    expect(screen.getByText('7h 07m')).toBeTruthy()
    expect(screen.getByText(`业务日 ${businessDayShift(firstDay, -1)}（+08:00 墙钟）· 显示上一次成功加载的时间线`)).toBeTruthy()
    expect(screen.getAllByText(/编程\/折腾/).length).toBeGreaterThan(0)
    expect(document.querySelector('[aria-label="时间线加载中"]')).toBeNull()
    resolveSummary!(envelope(summaryWithTimeline))
  })

  it('Minor-C 已连接一行：最后心跳、设备与「仅反映最近上报设备」限定同行', async () => {
    stubPcPageFetch(() => envelope(emptySummary), { deviceId: 'dev-a', browserConnected: true, browserHeartbeatAgeSeconds: 30, reportedAt: '2026-09-27T10:00:00.000Z' })
    render(pageElement(createElement(PcTrackerPage), newClient()))
    await waitFor(() => expect(screen.getByText('浏览器已连接')).toBeTruthy())
    const row = screen.getByText(/最后心跳 2026-09-27 17:59/)
    expect(row.textContent).toContain('设备 dev-a')
    expect(row.textContent).toContain('仅反映最近上报的设备，不能代表多设备整体连接情况')
  })

  it('电脑记录页：缺口卡含尾部断档与整小时粒度文案，断开摘要与最近设备提示可见（Minor-1/3）', async () => {
    stubFetchByPath((url) => {
      if (url.pathname.endsWith('/pc/quality')) return envelope(qualityWithGaps)
      if (url.pathname.endsWith('/tracker/health/latest')) return envelope({ deviceId: 'dev-b', browserConnected: false, browserHeartbeatAgeSeconds: 3600, reportedAt: '2026-09-27T10:00:00.000Z' })
      if (url.pathname.endsWith('/pc/summary')) return envelope({ keystats: null, heatmap: [], timeline: [], sessions: [], metrics: null, categories: [] })
      if (url.pathname.endsWith('/activity-analysis')) return envelope({ date: '2026-09-27', blockMinutes: 60, blocks: [] })
      if (url.pathname.includes('/aggregation/')) return envelope({ items: [] })
      if (url.pathname.endsWith('/productivity/dashboard')) return envelope({ todayScore: 0, productiveHours: 0, distractingHours: 0, neutralHours: 0, targetHours: 0, goalMet: false, weeklyTrend: [] })
      return envelope([])
    })
    render(pageElement(createElement(PcTrackerPage), newClient()))
    await waitFor(() => expect(screen.getByText('采集缺口（电脑窗口）')).toBeTruthy())
    // Minor-1：说明可含尾部断档、整小时粒度，不再写「仅中段缺口」
    await waitFor(() => expect(screen.getByText(/缺口合计约 420 分钟/)).toBeTruthy())
    expect(screen.getByText(/含服务器报告的尾部断档/)).toBeTruthy()
    expect(screen.getByText(/整小时粒度/)).toBeTruthy()
    expect(screen.queryByText(/仅中段缺口/)).toBeNull()
    // Minor-3：断开摘要与「仅反映最近上报设备」提示
    await waitFor(() => expect(screen.getByText(/浏览器已断开/)).toBeTruthy())
    expect(screen.getByText(/不能代表多设备整体连接情况/)).toBeTruthy()
  })

  it('电脑记录页：quality 缺 tracker-events 组件时不显示「无缺口」绿态（Minor-7）', async () => {
    expect(hasTrackerEventsQualityComponent(qualityWithGaps)).toBe(true)
    expect(hasTrackerEventsQualityComponent({ components: [{ key: 'keystats', details: {} }] })).toBe(false)
    expect(hasTrackerEventsQualityComponent(null)).toBe(false)
    stubFetchByPath((url) => {
      if (url.pathname.endsWith('/pc/quality')) return envelope({ components: [{ key: 'keystats', details: {} }], issues: [] })
      if (url.pathname.endsWith('/tracker/health/latest')) return envelope({ deviceId: 'dev-a', browserConnected: true, browserHeartbeatAgeSeconds: 30, reportedAt: '2026-09-27T10:00:00.000Z' })
      if (url.pathname.endsWith('/pc/summary')) return envelope({ keystats: null, heatmap: [], timeline: [], sessions: [], metrics: null, categories: [] })
      if (url.pathname.endsWith('/activity-analysis')) return envelope({ date: '2026-09-27', blockMinutes: 60, blocks: [] })
      if (url.pathname.includes('/aggregation/')) return envelope({ items: [] })
      if (url.pathname.endsWith('/productivity/dashboard')) return envelope({ todayScore: 0, productiveHours: 0, distractingHours: 0, neutralHours: 0, targetHours: 0, goalMet: false, weeklyTrend: [] })
      return envelope([])
    })
    render(pageElement(createElement(PcTrackerPage), newClient()))
    await waitFor(() => expect(screen.getByText(/缺少采集组件明细/)).toBeTruthy())
    expect(screen.queryByText('无已报告缺口')).toBeNull()
    expect(screen.getByText('质量数据不完整')).toBeTruthy()
  })

  it('浏览器页：断开提示含最后心跳与最近设备说明，失败时出现面板内重试且不清空（Minor-3/5）', async () => {
    let failSummary = false
    stubFetchByPath((url) => {
      if (url.pathname.endsWith('/tracker/health/latest')) return envelope({ deviceId: 'dev-b', browserConnected: false, browserHeartbeatAgeSeconds: 3600, reportedAt: '2026-09-27T10:00:00.000Z' })
      if (url.pathname.endsWith('/browser-tt/summary')) {
        return failSummary
          ? errorEnvelope(500, 'boom')
          : envelope({ from: '2026-09-27', to: '2026-09-27', totalFocusMs: 3600000, totalVisits: 10, totalRunMs: 0, totalMediaMs: 0, siteCount: 1, topHosts: [{ host: 'a.example.com', alias: null, focusMs: 3600000, visitCount: 10 }] })
      }
      if (url.pathname.endsWith('/browser-tt/timeline')) return envelope([{ host: 'a.example.com', startMs: Date.parse('2026-09-27T02:00:00.000Z'), durationMs: 3600000 }])
      return envelope([])
    })
    render(pageElement(createElement(BrowserPage), newClient()))
    await waitFor(() => expect(screen.getByText(/浏览器扩展已断开/)).toBeTruthy())
    expect(screen.getByText(/最后心跳 2026-09-27 17:00/)).toBeTruthy()
    expect(screen.getByText(/不能代表多设备整体连接情况/)).toBeTruthy()
    // 先成功加载摘要，再制造失败：面板内出现原因与「重试」，已加载数值（1h）保留不清零（Minor-5）
    await waitFor(() => expect(screen.getByText(/1h/)).toBeTruthy())
    failSummary = true
    // 切到前一业务日触发新 key 请求失败（不能点已选中的「单日」Segmented，同参数不会重查）
    fireEvent.click(screen.getByText('←'))
    // 等待重试按钮出现
    await waitFor(() => expect(screen.getAllByText('重试').length).toBeGreaterThan(0))
    expect(screen.getByText(/boom/)).toBeTruthy()
  })
})
