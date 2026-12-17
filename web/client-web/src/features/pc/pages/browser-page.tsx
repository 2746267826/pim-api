import { useMemo, useState } from 'react'
import { RefreshCw, Upload } from 'lucide-react'
import { pcApi } from '../api'
import {
  browserHeartbeatView,
  formatShanghaiDateTime,
  queryErrorText,
  useBrowserDaily,
  useBrowserSummary,
  useBrowserTimeline,
  useTrackerHealthLatest,
} from '../queries'
import { useQueryClient } from '@tanstack/react-query'
import { DayGanttBars } from '@/components/viz/day-gantt-bars'
import { EChartsBox, asTooltipItem, chartTooltip } from '@/components/viz/echarts-box'
import { todayBusinessDay, businessDayShift } from '@/lib/businessDay'
import { MetricCard, Button, Card, CardTitle, Chip, Dialog, DialogBody, DialogContent, DialogHeader, EmptyState, InlineAlert, Input, Label, PageHeader, Segmented, StatusBadge, Textarea } from '@/components/ui'
import { notifySuccess } from '@/lib/notify'

const PALETTE = ['#2563EB', '#16A34A', '#F59E0B', '#8B5CF6', '#EC4899', '#14B8A6', '#F97316', '#6366F1', '#84CC16', '#64748B']

type Mode = 'day' | 'range'

/**
 * 浏览器使用（02 §pc-tracker/browser：单日/范围双模式 + 导入弹窗）
 *
 * P03 确认口径：本页只统计浏览器站点来源（多设备累计），与电脑记录页的窗口/键鼠
 * 来源分开显示、不相加；时间轴只显示有站点事件的时段，扩展断开时明确提示并给出
 * 最后心跳，空白时段不解释为「未使用」；各查询失败只落在局部告警并可重试，
 * 已加载内容保留不清零。
 */
export function BrowserPage() {
  const [mode, setMode] = useState<Mode>('day')
  const [day, setDay] = useState(() => todayBusinessDay())
  const [from, setFrom] = useState(() => businessDayShift(todayBusinessDay(), -6))
  const [to, setTo] = useState(() => todayBusinessDay())
  const [importOpen, setImportOpen] = useState(false)
  const qc = useQueryClient()

  const summary = useBrowserSummary(mode === 'day' ? { date: day } : { from, to })
  const daily = useBrowserDaily(from, to, mode === 'range')
  const timeline = useBrowserTimeline(day, mode === 'day')
  const health = useTrackerHealthLatest()
  const summaryRetained = Boolean(summary.showingRetainedData || summary.isPlaceholderData)
  const timelineRetained = Boolean(timeline.showingRetainedData || timeline.isPlaceholderData)
  const dailyRetained = Boolean(daily.showingRetainedData || daily.isPlaceholderData)

  /* 单日时段分布（甘特条） */
  const gantt = useMemo(() => {
    const byHost = new Map<string, { start: number; dur: number }[]>()
    for (const row of timeline.data ?? []) {
      const list = byHost.get(row.host) ?? []
      list.push({ start: row.startMs, dur: row.durationMs })
      byHost.set(row.host, list)
    }
    const segs: { start: string; end: string; label: string; color: string }[] = []
    let ci = 0
    for (const [host, list] of byHost) {
      const color = PALETTE[ci++ % PALETTE.length]
      for (const seg of list) {
        const s = new Date(seg.start)
        const e = new Date(seg.start + seg.dur)
        segs.push({ start: s.toISOString(), end: e.toISOString(), label: host, color })
      }
    }
    return segs
  }, [timeline.data])

  /* 范围日趋势（按日总专注柱状） */
  const trendOption = useMemo(() => {
    const rows = daily.data ?? []
    const byDate = new Map<string, { hours: number; visits: number }>()
    for (const r of rows) {
      const prev = byDate.get(r.date) ?? { hours: 0, visits: 0 }
      byDate.set(r.date, { hours: prev.hours + r.focusMs / 3600_000, visits: prev.visits + r.visitCount })
    }
    const dates = [...byDate.keys()].sort()
    return {
      tooltip: chartTooltip({
        trigger: 'axis',
        axisPointer: { type: 'shadow' },
        formatter: (p) => {
          const it = asTooltipItem(p)
          const d = byDate.get(dates[it.dataIndex ?? 0])
          return `${it.axisValueLabel ?? it.name}<br/>专注 <b>${(d?.hours ?? 0).toFixed(2)}</b> 小时<br/>访问 ${d?.visits ?? 0} 次`
        },
      }),
      grid: { left: 46, right: 12, top: 10, bottom: 24 },
      xAxis: { type: 'category', data: dates.map((d) => d.slice(5)), axisLabel: { fontSize: 10, color: '#94A3B8' } },
      yAxis: { type: 'value', name: '小时', nameTextStyle: { fontSize: 9, color: '#94A3B8' }, axisLabel: { fontSize: 10, color: '#94A3B8' } },
      series: [{ type: 'bar', barWidth: 18, itemStyle: { color: '#2563EB', borderRadius: [3, 3, 0, 0] }, data: dates.map((d) => Number((byDate.get(d)?.hours ?? 0).toFixed(2))) }],
    }
  }, [daily.data])

  /* 站点排行条形 */
  const hostsOption = useMemo(() => {
    const hosts = (summary.data?.topHosts ?? []).slice(0, 8).slice().reverse()
    return {
      tooltip: chartTooltip({
        trigger: 'axis',
        axisPointer: { type: 'shadow' },
        formatter: (p) => {
          const it = asTooltipItem(p)
          const h = hosts.find((x) => x.host === it.name)
          return `${it.name}<br/>专注 <b>${Math.round(Number(it.value))}</b> 分钟${h ? `<br/>访问 ${h.visitCount} 次` : ''}`
        },
      }),
      grid: { left: 104, right: 24, top: 6, bottom: 20 },
      xAxis: { type: 'value', axisLabel: { fontSize: 10, color: '#94A3B8' } },
      yAxis: { type: 'category', data: hosts.map((h) => h.host), axisLabel: { fontSize: 11, color: '#64748B' } },
      series: [{ type: 'bar', barWidth: 12, itemStyle: { color: '#16A34A', borderRadius: [0, 3, 3, 0] }, data: hosts.map((h) => Math.round(h.focusMs / 60000)) }],
    }
  }, [summary.data])

  const hours = Math.round((summary.data?.totalFocusMs ?? 0) / 3600_000 * 10) / 10

  return (
    <div className="space-y-5">
      <PageHeader
        title="浏览器使用"
        subtitle="站点级停留分析（浏览器来源单独统计，与电脑窗口记录分开，不相加）"
        actions={
          <>
            <Segmented
              size="sm"
              value={mode}
              onValueChange={(v) => setMode(v)}
              options={[
                { value: 'day', label: '单日' },
                { value: 'range', label: '范围' },
              ]}
            />
            <Button variant="secondary" size="sm" onClick={() => setImportOpen(true)}>
              <Upload className="size-4" aria-hidden /> 导入历史
            </Button>
          </>
        }
      />

      {/* 日期控制 */}
      {mode === 'day' ? (
        <div className="flex items-center gap-2">
          <Button variant="ghost" size="sm" onClick={() => setDay(businessDayShift(day, -1))}>←</Button>
          <Chip active className="tnum">{day}（业务日，04:00 起算）</Chip>
          <Button variant="ghost" size="sm" onClick={() => setDay(businessDayShift(day, 1))}>→</Button>
          <Chip onClick={() => setDay(todayBusinessDay())}>今天</Chip>
        </div>
      ) : (
        <div className="flex flex-wrap items-center gap-2">
          <Chip active={from === businessDayShift(todayBusinessDay(), -6)} onClick={() => { setFrom(businessDayShift(todayBusinessDay(), -6)); setTo(todayBusinessDay()) }}>近 7 天</Chip>
          <Chip active={from === businessDayShift(todayBusinessDay(), -29)} onClick={() => { setFrom(businessDayShift(todayBusinessDay(), -29)); setTo(todayBusinessDay()) }}>近 30 天</Chip>
          <Input type="date" aria-label="业务日范围起始" className="w-40" value={from} onChange={(e) => setFrom(e.target.value)} />
          <span className="text-text-3">→</span>
          <Input type="date" aria-label="业务日范围结束" className="w-40" value={to} onChange={(e) => setTo(e.target.value)} />
        </div>
      )}

      <BrowserConnectionAlert health={health} />

      {summary.isError && (
        <LocalFailureAlert
          title={summary.data ? '站点摘要更新失败（已保留已加载内容）' : '站点摘要加载失败'}
          error={summary.error}
          fallback="无法获取浏览器站点摘要"
          retained={summaryRetained}
          retrying={summary.isFetching}
          onRetry={() => void summary.refetch()}
        />
      )}
      {summaryRetained && summary.isFetching && !summary.isError && (
        <p className="text-[12px] text-text-3">正在刷新，当前显示上一次成功加载的站点摘要。</p>
      )}

      {/* 摘要卡条 */}
      <div className="grid grid-cols-2 gap-3 lg:grid-cols-4">
        <MetricCard label="总专注时长" value={`${hours}h`} hint="浏览器来源 · 多设备累计" />
        <MetricCard label="总访问次数" value={(summary.data?.totalVisits ?? 0).toLocaleString()} />
        <MetricCard label="站点数" value={summary.data?.siteCount ?? 0} hint="按域名去重" />
        <MetricCard label="媒体播放" value={`${Math.round((summary.data?.totalMediaMs ?? 0) / 60000)} 分钟`} />
      </div>

      {/* 图表区 */}
      {mode === 'day' ? (
        <Card className="p-4">
          <CardTitle>各域名时段分布（浏览器来源）</CardTitle>
          <p className="mt-1 text-[12px] text-text-3">
            只显示有站点事件的时段；空白时段不推断为未使用浏览器，连接状态见上方提示。
          </p>
          {timeline.isError && (
            <div className="mt-2">
              <LocalFailureAlert
                title={timeline.data ? '站点时间线更新失败（显示已加载内容）' : '站点时间线加载失败'}
                error={timeline.error}
                fallback="无法获取该业务日的站点时间线"
                retained={timelineRetained}
                retrying={timeline.isFetching}
                onRetry={() => void timeline.refetch()}
              />
            </div>
          )}
          {timelineRetained && timeline.isFetching && !timeline.isError && (
            <p className="mt-1 text-[11px] text-text-4">新日期加载中，显示上一次成功加载的时段分布。</p>
          )}
          <div className="mt-3">
            {gantt.length === 0 ? (
              <EmptyState size="sm" title="当日暂无站点停留数据" description="该业务日未采集到站点事件；空白时段不代表未使用浏览器，连接状态见上方提示。" />
            ) : (
              <DayGanttBars segments={gantt} height={30} />
            )}
          </div>
        </Card>
      ) : (
        <Card className="p-4">
          <CardTitle>专注时长日趋势</CardTitle>
          {daily.isError && (
            <div className="mt-2">
              <LocalFailureAlert
                title={daily.data ? '日趋势更新失败（显示已加载内容）' : '日趋势加载失败'}
                error={daily.error}
                fallback="无法获取浏览器站点日趋势"
                retained={dailyRetained}
                retrying={daily.isFetching}
                onRetry={() => void daily.refetch()}
              />
            </div>
          )}
          {dailyRetained && daily.isFetching && !daily.isError && (
            <p className="mt-1 text-[11px] text-text-4">新日期加载中，显示上一次成功加载的日趋势。</p>
          )}
          <div className="mt-3">
            <EChartsBox option={trendOption} height={230} />
          </div>
        </Card>
      )}

      <Card className="p-4">
        <CardTitle>站点排行（专注分钟）</CardTitle>
        {summaryRetained && summary.isFetching && !summary.isError && (
          <p className="mt-1 text-[11px] text-text-4">新日期加载中，显示上一次成功加载的站点排行。</p>
        )}
        <div className="mt-3">
          {(summary.data?.topHosts?.length ?? 0) === 0 ? (
            <EmptyState size="sm" title="暂无站点数据" />
          ) : (
            <EChartsBox option={hostsOption} height={220} />
          )}
        </div>
      </Card>

      <ImportDialog open={importOpen} onClose={() => { setImportOpen(false); void qc.invalidateQueries({ queryKey: ['pc', 'browser'] }) }} />
    </div>
  )
}

/**
 * 局部失败状态（P03 规则 7）：只在本板块显示具体原因与重试入口；
 * retained=true 时明确告知当前仍在显示上一次成功加载的内容，不清空、不冒充新数据。
 */
function LocalFailureAlert({
  title,
  error,
  fallback,
  retained,
  retrying,
  onRetry,
}: {
  title: string
  error: unknown
  fallback: string
  retained?: boolean
  retrying?: boolean
  onRetry: () => void
}) {
  return (
    <InlineAlert tone="crit" title={title}>
      <span>
        {queryErrorText(error, fallback)}
        {retained ? ' 当前显示上一次成功加载的内容。' : null}
      </span>
      <span className="ml-2 inline-block align-middle">
        <Button variant="secondary" size="sm" loading={retrying} onClick={onRetry}>
          <RefreshCw className="size-3.5" aria-hidden /> 重试
        </Button>
      </span>
    </InlineAlert>
  )
}

/**
 * 浏览器连接状态（P03 规则 2）：断开时明确提示并给出最后心跳；
 * 尚无守护进程上报时只说未知，不作断开推断；请求失败只落在局部告警并可重试。
 */
function BrowserConnectionAlert({ health }: { health: ReturnType<typeof useTrackerHealthLatest> }) {
  if (health.isError) {
    return (
      <LocalFailureAlert
        title={health.data ? '浏览器连接状态更新失败（显示已加载内容）' : '浏览器连接状态加载失败'}
        error={health.error}
        fallback="无法获取浏览器连接状态"
        retained={Boolean(health.showingRetainedData || health.isPlaceholderData)}
        retrying={health.isFetching}
        onRetry={() => void health.refetch()}
      />
    )
  }
  if (health.isLoading && !health.data) {
    return <p className="text-[12px] text-text-4">浏览器连接状态加载中…</p>
  }
  if (!health.data) {
    return <p className="text-[12px] text-text-4">尚无守护进程上报，浏览器连接状态未知（不作断开推断）。此状态仅反映最近上报的设备，不能代表多设备整体连接情况。</p>
  }
  const view = browserHeartbeatView(health.data)
  const heartbeat = view.lastHeartbeatAtMs != null ? formatShanghaiDateTime(view.lastHeartbeatAtMs) : '—'
  const device = view.deviceId ? ` · 设备 ${view.deviceId}` : ''
  const retainedNote = (health.showingRetainedData || health.isPlaceholderData) ? '（上一次成功状态）' : ''
  if (view.state === 'disconnected') {
    return (
      <InlineAlert tone="warn" title="浏览器扩展已断开">
        <span className="tnum">
          最后心跳 {heartbeat}（Asia/Shanghai）{device}{retainedNote}；此状态仅反映最近上报的设备，不能代表多设备整体连接情况；断开后无站点事件的时段不代表未使用浏览器。
        </span>
        <span className="ml-2 inline-block align-middle">
          <Button variant="secondary" size="sm" loading={health.isFetching} onClick={() => void health.refetch()}>
            <RefreshCw className="size-3.5" aria-hidden /> 刷新连接状态
          </Button>
        </span>
      </InlineAlert>
    )
  }
  if (view.state === 'connected') {
    return (
      <p className="flex flex-wrap items-center gap-1.5 text-[12px] text-text-3">
        <StatusBadge tone="ok" dot={false}>浏览器已连接</StatusBadge>
        <span className="tnum">最后心跳 {heartbeat}{device}{retainedNote}</span>
      </p>
    )
  }
  return (
    <p className="text-[12px] text-text-3">
      <span className="tnum">浏览器连接状态未知 · 最后心跳 {heartbeat}{retainedNote}</span>
    </p>
  )
}

function ImportDialog({ open, onClose }: { open: boolean; onClose: () => void }) {
  const [content, setContent] = useState('')
  const [mode, setMode] = useState<'overwrite' | 'add'>('overwrite')
  const qc = useQueryClient()

  return (
    <Dialog open={open} onOpenChange={onClose}>
      <DialogContent className="max-w-[520px]">
        <DialogHeader title="导入历史站点数据" description="支持 tt4b 备份 markdown 或记录页导出 JSON" />
        <DialogBody className="space-y-3">
          <div>
            <Label>模式</Label>
            <Segmented
              value={mode}
              onValueChange={(v) => setMode(v)}
              options={[
                { value: 'overwrite', label: '覆盖' },
                { value: 'add', label: '累加' },
              ]}
            />
          </div>
          <Textarea rows={6} className="mono text-xs" placeholder="粘贴文件内容…" value={content} onChange={(e) => setContent(e.target.value)} />
        </DialogBody>
        <Button
          variant="primary"
          className="absolute bottom-4 right-4"
          disabled={!content.trim()}
          onClick={async () => {
            const res = await pcApi.browserImport({ content, mode })
            notifySuccess(`导入 ${res.rows} 行 · ${res.dates} 天 · ${res.hosts} 站点`)
            qc.invalidateQueries({ queryKey: ['pc', 'browser'] })
            setContent('')
            onClose()
          }}
        >
          导入
        </Button>
      </DialogContent>
    </Dialog>
  )
}
