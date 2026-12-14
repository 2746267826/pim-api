import { useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import type { UseQueryResult } from '@tanstack/react-query'
import { ApiError, apiGet } from '@/api/client'
import { deferredIntervalMs } from '@/lib/polling'
import { pcApi } from './api'
import { parseUtcMs } from './components/timeline-model'
import type { SiteDailyRow, SiteSummary, SiteTimelineRow } from './types'

export const pcKeys = {
  summary: (date: string) => ['pc', 'summary', date] as const,
  heatmap: (start: string, end: string, dim: string) => ['pc', 'heatmap', start, end, dim] as const,
  activity: (date: string) => ['pc', 'activity-analysis', date] as const,
  appUsage: (key: string) => ['pc', 'app-usage', key] as const,
  categories: (key: string) => ['pc', 'categories', key] as const,
  productivity: (date: string) => ['pc', 'productivity', date] as const,
  queue: (limit: number) => ['pc', 'labeling-queue', limit] as const,
  dictionary: ['pc', 'category-dictionary'] as const,
  suggestions: (date: string) => ['pc', 'suggestions', date] as const,
  browserSummary: (key: string) => ['pc', 'browser', 'summary', key] as const,
  browserDaily: (from: string, to: string) => ['pc', 'browser', 'daily', from, to] as const,
  browserTimeline: (date: string) => ['pc', 'browser', 'timeline', date] as const,
  quality: (date: string) => ['pc', 'quality', date] as const,
  trackerHealthLatest: ['pc', 'tracker-health', 'latest'] as const,
}

/*
 * 聚合类接口（app-usage / category-distribution / focus-blocks / late-night）
 * 同时支持 date 单日与 start&end 范围两种模式（见 05/pc-tracker.md），
 * 故统一用 Scope 表达，缓存键取 "date" 或 "start~end"。
 */
export interface PcScope {
  date?: string
  start?: string
  end?: string
}

export function scopeKey(scope: PcScope): string {
  return scope.start && scope.end ? `${scope.start}~${scope.end}` : (scope.date ?? '')
}

/*
 * P03 首片接线（电脑与浏览器活动）：
 * - 采集缺口走既有 /api/v1/pc/quality 的 tracker-events 组件 details.missingSegments
 *   （结构化数组，WO-PC-BACKEND REQ-5 已下发），页面只消费该字段，不解析本地化文案；
 * - 浏览器连接状态走既有 /api/v1/pc/tracker/health/latest（无设备上报时服务端 404，
 *   本文件译为 null 数据态，与「请求失败」严格分开）；
 * - 契约（blob 0bfb4065…）中 summary/activity/aggregation/productivity/heatmap 与
 *   browser-tt 读取端点尚无 deviceId 参数：本片不向这些端点传服务端会忽略的参数，
 *   页面按多设备累计展示，单设备同范围筛选待最小契约变更获授权后另行接线；
 * - 失败保留：下列 hook 在查询失败/切换业务日时保留上一个成功结果（showingRetainedData
 *   明确标记），由页面在局部状态显示失败原因与重试入口，不清空已加载内容。
 */

export interface PcMissingSegment {
  startUtc: string
  endUtc: string
  startMs: number
  endMs: number
}

export interface PcQualityLike {
  components?: { key?: string | null; details?: Record<string, unknown> | null }[] | null
}

export interface TrackerHealthLatestLike {
  deviceId?: string | null
  status?: string | null
  hookActive?: boolean | null
  browserConnected?: boolean | null
  browserHeartbeatAgeSeconds?: number | null
  siteConnected?: boolean | null
  lastError?: string | null
  reportedAt?: string | null
}

export function pcQualityPath(date: string): string {
  return `/api/v1/pc/quality?date=${encodeURIComponent(date)}`
}

export const trackerHealthLatestPath = '/api/v1/pc/tracker/health/latest'

/** 从 /pc/quality 响应里取出结构化缺口段（升序；无效段丢弃）。 */
export function parseQualityMissingSegments(
  quality: PcQualityLike | null | undefined,
): PcMissingSegment[] {
  const component = quality?.components?.find((c) => c?.key === 'tracker-events')
  const raw = component?.details?.missingSegments
  if (!Array.isArray(raw)) return []
  const segments: PcMissingSegment[] = []
  for (const item of raw) {
    if (item == null || typeof item !== 'object') continue
    const { startUtc, endUtc } = item as { startUtc?: unknown; endUtc?: unknown }
    if (typeof startUtc !== 'string' || typeof endUtc !== 'string') continue
    const startMs = parseUtcMs(startUtc)
    const endMs = parseUtcMs(endUtc)
    if (startMs == null || endMs == null || endMs <= startMs) continue
    segments.push({ startUtc, endUtc, startMs, endMs })
  }
  return segments.sort((a, b) => a.startMs - b.startMs)
}

/** 缺口总分钟数（按毫秒差合计，不取整丢秒）。 */
export function missingSegmentMinutes(segments: readonly PcMissingSegment[]): number {
  return segments.reduce((sum, s) => sum + (s.endMs - s.startMs), 0) / 60_000
}

/** UTC 毫秒 → Asia/Shanghai（+08:00）墙钟 'yyyy-MM-dd HH:mm'；非法值回退 '—'。 */
export function formatShanghaiDateTime(utcMs: number): string {
  if (!Number.isFinite(utcMs)) return '—'
  const shifted = new Date(utcMs + 8 * 3_600_000)
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${shifted.getUTCFullYear()}-${pad(shifted.getUTCMonth() + 1)}-${pad(shifted.getUTCDate())} ${pad(shifted.getUTCHours())}:${pad(shifted.getUTCMinutes())}`
}

/** 一段采集缺口的展示文案：本地墙钟起止 + 时区口径。 */
export function formatMissingSegment(segment: PcMissingSegment): string {
  return `${formatShanghaiDateTime(segment.startMs)}–${formatShanghaiDateTime(segment.endMs)}（Asia/Shanghai）`
}

export type BrowserConnectionState = 'connected' | 'disconnected' | 'unknown'

export interface BrowserHeartbeatView {
  state: BrowserConnectionState
  deviceId: string | null
  /** 最后一次浏览器心跳的 UTC 毫秒；无上报/无法解析时为 null */
  lastHeartbeatAtMs: number | null
  reportedAtMs: number | null
}

/**
 * 由最新健康上报推导浏览器连接视图。
 * 最后心跳 = reportedAt − browserHeartbeatAgeSeconds（上报包携带的年龄）；
 * 年龄缺失时退回 reportedAt 本身（守护进程上报时刻即最近一次经桥接的观测点）。
 */
export function browserHeartbeatView(
  health: TrackerHealthLatestLike | null | undefined,
): BrowserHeartbeatView {
  if (!health) return { state: 'unknown', deviceId: null, lastHeartbeatAtMs: null, reportedAtMs: null }
  const reportedAtMs = parseUtcMs(health.reportedAt)
  const ageSeconds = health.browserHeartbeatAgeSeconds
  const ageMs = typeof ageSeconds === 'number' && Number.isFinite(ageSeconds) && ageSeconds >= 0
    ? ageSeconds * 1000
    : 0
  return {
    state: health.browserConnected === true
      ? 'connected'
      : health.browserConnected === false
        ? 'disconnected'
        : 'unknown',
    deviceId: health.deviceId ?? null,
    lastHeartbeatAtMs: reportedAtMs == null ? null : reportedAtMs - ageMs,
    reportedAtMs,
  }
}

/** 局部失败状态的文案：优先用 Error.message（服务端原因），否则回退文案。 */
export function queryErrorText(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback
}

/**
 * 失败保留已有成功内容：记住最近一次成功 data；当前键无 data（加载中/失败）时
 * 继续暴露该保留值，并以 showingRetainedData=true 明确标记（页面据此提示「显示上次内容」）。
 */
function useRetainedQueryData<T>(query: UseQueryResult<T, Error>) {
  const [retained, setRetained] = useState<T | undefined>(undefined)
  const queryData = query.data
  useEffect(() => {
    if (queryData !== undefined) setRetained(queryData)
  }, [queryData])
  const showingRetainedData = queryData === undefined && retained !== undefined
  return Object.assign({}, query, {
    data: queryData ?? retained,
    showingRetainedData,
  })
}

export function usePcSummary(date: string, force = false, enabled = true) {
  const query = useQuery({
    queryKey: [...pcKeys.summary(date), force],
    queryFn: () => pcApi.summary(date, force),
    enabled,
    refetchInterval: () => deferredIntervalMs(),
  })
  return useRetainedQueryData(query)
}

export function useHeatmapGrid(start: string, end: string, dimension: string, enabled = true, force = false) {
  return useQuery({
    queryKey: [...pcKeys.heatmap(start, end, dimension), force],
    queryFn: () => pcApi.heatmapGrid({ start, end, dimension, force }),
    enabled,
  })
}

/** 键鼠范围聚合（GAP-1：30/90 天一次请求，字段与单日 keystats 同构） */
export function useKeystatsRange(start: string, end: string, enabled = true, force = false) {
  return useQuery({
    queryKey: [...pcKeys.heatmap(start, end, 'keystats'), force],
    queryFn: () => pcApi.keystatsRange({ start, end, force }),
    enabled,
  })
}

export function useActivityAnalysis(date: string, enabled = true, force = false) {
  const query = useQuery({
    queryKey: [...pcKeys.activity(date), force],
    queryFn: () => pcApi.activityAnalysis(date, 60, force),
    enabled,
    refetchInterval: () => deferredIntervalMs(),
  })
  return useRetainedQueryData(query)
}

export function useAppUsage(scope: PcScope, enabled = true) {
  const key = scopeKey(scope)
  return useQuery({
    queryKey: pcKeys.appUsage(key),
    queryFn: () => pcApi.appUsage({ ...scope, timezone: 'Asia/Shanghai', limit: 8 }),
    enabled,
  })
}

export function useCategoryDistribution(scope: PcScope, enabled = true) {
  const key = scopeKey(scope)
  return useQuery({
    queryKey: pcKeys.categories(key),
    queryFn: () => pcApi.categoryDistribution({ ...scope, timezone: 'Asia/Shanghai' }),
    enabled,
  })
}

/** 专注块（今日页/总览页用；支持单日与范围） */
export function useFocusBlocks(scope: PcScope, enabled = true) {
  const key = scopeKey(scope)
  return useQuery({
    queryKey: ['pc', 'focus-blocks', key],
    queryFn: () => pcApi.focusBlocks({ ...scope, timezone: 'Asia/Shanghai' }),
    enabled,
  })
}

/** 深夜使用（总览页用；支持单日与范围） */
export function useLateNight(scope: PcScope, enabled = true) {
  const key = scopeKey(scope)
  return useQuery({
    queryKey: ['pc', 'late-night', key],
    queryFn: () => pcApi.lateNight({ ...scope, timezone: 'Asia/Shanghai' }),
    enabled,
  })
}

export function useProductivity(date: string, enabled = true, force = false) {
  return useQuery({
    queryKey: [...pcKeys.productivity(date), force],
    queryFn: () => pcApi.productivity(date, force),
    enabled,
  })
}

export function useLabelingQueue(limit: number) {
  return useQuery({
    queryKey: pcKeys.queue(limit),
    queryFn: () => pcApi.classificationQueue(limit),
    refetchInterval: () => deferredIntervalMs(),
  })
}

export function useCategoryDictionary() {
  return useQuery({
    queryKey: pcKeys.dictionary,
    queryFn: () => pcApi.categoryDictionary(),
    staleTime: 60_000,
  })
}

export function useContextSuggestions(date: string) {
  return useQuery({
    queryKey: pcKeys.suggestions(date),
    queryFn: () => pcApi.suggestions(date),
    refetchInterval: () => deferredIntervalMs(),
  })
}

/** 采集质量（按业务日）：供页面展示结构化缺口段，失败保留上一次成功结果。 */
export function usePcQuality(date: string, enabled = true) {
  const query = useQuery<PcQualityLike>({
    queryKey: pcKeys.quality(date),
    queryFn: ({ signal }) => apiGet<PcQualityLike>(pcQualityPath(date), { signal }),
    enabled,
  })
  return useRetainedQueryData(query)
}

/**
 * 最新采集健康（跨设备取最近上报的一台）。
 * 服务端无任何上报时返回 404：那是「尚无数据」而非请求失败，译为 data=null。
 */
export function useTrackerHealthLatest(enabled = true) {
  const query = useQuery<TrackerHealthLatestLike | null>({
    queryKey: pcKeys.trackerHealthLatest,
    queryFn: async ({ signal }) => {
      try {
        return await apiGet<TrackerHealthLatestLike>(trackerHealthLatestPath, { signal })
      } catch (error) {
        if (error instanceof ApiError && error.status === 404) return null
        throw error
      }
    },
    enabled,
  })
  return useRetainedQueryData(query)
}

/** 浏览器站点摘要（单日 date 或范围 from/to；多设备累计，契约无设备参数）。 */
export function useBrowserSummary(params: { date?: string; from?: string; to?: string }, enabled = true) {
  const key = params.date ?? `${params.from ?? ''}~${params.to ?? ''}`
  const query = useQuery<SiteSummary>({
    queryKey: pcKeys.browserSummary(key),
    queryFn: () => pcApi.browserSummary(params),
    enabled,
  })
  return useRetainedQueryData(query)
}

/** 浏览器站点日趋势（范围模式；多设备累计）。 */
export function useBrowserDaily(from: string, to: string, enabled = true) {
  const query = useQuery<SiteDailyRow[]>({
    queryKey: pcKeys.browserDaily(from, to),
    queryFn: () => pcApi.browserDaily({ from, to }),
    enabled,
  })
  return useRetainedQueryData(query)
}

/** 浏览器单日站点时间线（只含有站点事件的时段；多设备累计）。 */
export function useBrowserTimeline(date: string, enabled = true) {
  const query = useQuery<SiteTimelineRow[]>({
    queryKey: pcKeys.browserTimeline(date),
    queryFn: () => pcApi.browserTimeline(date),
    enabled,
  })
  return useRetainedQueryData(query)
}

export function useLabelMutation() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: { targetType: string; target: string; categoryName?: string; categoryId?: string; scope: 'all' | 'keyword' }) =>
      pcApi.label(body),
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: ['pc'] })
      void qc.invalidateQueries({ queryKey: ['today'] })
    },
  })
}

export function useSuggestionActions() {
  const qc = useQueryClient()
  const invalidate = () => {
    void qc.invalidateQueries({ queryKey: ['pc'] })
    void qc.invalidateQueries({ queryKey: ['today'] })
  }
  /*
   * range 必须带 dateFrom/dateTo：后端 today 模式要求两者明确且相同
   * （缺失时报「今天模式需要 DateFrom 和 DateTo 明确且相同。」）。
   * date 为业务日（+08:00 口径），即重算该日的分类影响面。
   */
  const rangeFor = (date: string) => ({ mode: 'today' as const, dateFrom: date, dateTo: date })
  return {
    reject: useMutation({ mutationFn: (id: string) => pcApi.suggestReject(id), onSuccess: invalidate }),
    preview: useMutation({
      mutationFn: ({ id, categoryName, date }: { id: string; categoryName?: string; date: string }) =>
        pcApi.suggestPreview(id, { categoryName, range: rangeFor(date) }),
    }),
    apply: useMutation({
      mutationFn: ({ id, categoryName, date }: { id: string; categoryName?: string; date: string }) =>
        pcApi.suggestApply(id, { categoryName, range: rangeFor(date) }),
      onSuccess: invalidate,
    }),
  }
}
