import { useEffect, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from 'react-router'
import { Bell, Check, Plus, RefreshCw } from 'lucide-react'
import { Button, Card, Chip, EmptyState, Input, Label, Select, Skeleton, StatusBadge, Switch } from '@/components/ui'
import { notifyError, notifySuccess } from '@/lib/notify'
import { formatTime } from '@/lib/datetime'
import { UsageRequests } from './usage-requests'
import { formatUsageAmount } from './usage-amount'
import {
  aiApi,
  type AiUsageLimitUsage,
  type AiUsageReminder,
  type SaveAiUsageLimitRule,
} from './api'

const statusLabels: Record<string, string> = {
  not_configured: '未配置',
  normal: '正常',
  warning: '接近提醒值',
  reached: '已达到提醒值',
  unknown: '用量待确认',
}

const costBasisLabels: Record<string, string> = {
  configured_estimate: '配置费率估算',
  provider_actual: '服务商实际金额',
  provider_estimate: '服务商估算',
}

const guid = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i

function validCycle(period: string | null, value: string) {
  if (period !== 'day' && period !== 'month') return false
  const date = period === 'month' ? value + '-01' : value
  if (!/^\d{4}-\d{2}-\d{2}$/.test(date)) return false
  const year = Number(date.slice(0, 4))
  if (year < 2000 || year > 2200) return false
  const instant = new Date(date + 'T00:00:00Z')
  return Number.isFinite(instant.getTime()) && instant.toISOString().slice(0, 10) === date
}

function statusTone(value: string): 'ok' | 'warn' | 'crit' | 'neutral' {
  if (value === 'normal') return 'ok'
  if (value === 'warning') return 'warn'
  if (value === 'reached') return 'crit'
  return 'neutral'
}

function limitValue(value: string): number | null {
  const trimmed = value.trim()
  if (!trimmed) return null
  const parsed = Number(trimmed)
  return Number.isFinite(parsed) && parsed > 0 ? parsed : null
}

function usageText(value: number | null | undefined, configured: boolean, suffix: string): string {
  if (!configured) return '未配置'
  return value == null ? '—（待确认）' : `${value}${suffix}`
}

export function AiUsageLimits({ userId }: { userId: string }) {
  const qc = useQueryClient()
  const prefix = ['ai', userId, 'usage-limits']
  const connections = useQuery({
    queryKey: ['ai', userId, 'connections'],
    queryFn: ({ signal }) => aiApi.connections(signal),
  })
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const selected = connections.data?.find((item) => item.id === selectedId) ?? connections.data?.[0] ?? null
  const usage = useQuery({
    queryKey: [...prefix, 'usage', selected?.id, selected?.limit.period],
    queryFn: ({ signal }) => aiApi.connectionUsage(selected!.id, selected!.limit.period, undefined, signal),
    enabled: selected != null,
    refetchInterval: (query) => (query.state.data?.runningRequestCount ?? 0) > 0 ? 3000 : false,
  })
  const reminders = useQuery({
    queryKey: [...prefix, 'reminders', selected?.id],
    queryFn: ({ signal }) => aiApi.usageReminders({ connectionId: selected!.id, limit: 50 }, signal),
    enabled: selected != null,
  })
  const [newName, setNewName] = useState('')
  const [connectionName, setConnectionName] = useState('')
  const [standardConcurrencyLimit, setStandardConcurrencyLimit] = useState('4')
  const [batchConcurrencyLimit, setBatchConcurrencyLimit] = useState('1')
  const [enabled, setEnabled] = useState(false)
  const [period, setPeriod] = useState<'day' | 'month'>('month')
  const [warningPercent, setWarningPercent] = useState('80')
  const [tokenLimit, setTokenLimit] = useState('')
  const [costLimit, setCostLimit] = useState('')
  const [currency, setCurrency] = useState('')
  const [costBasis, setCostBasis] = useState('configured_estimate')
  const [timeZoneId, setTimeZoneId] = useState('Asia/Shanghai')
  const [busy, setBusy] = useState(false)
  const [saveError, setSaveError] = useState('')

  useEffect(() => {
    if (selected) {
      setSaveError('')
      setSelectedId(selected.id)
      setConnectionName(selected.name)
      setStandardConcurrencyLimit(String(selected.standardConcurrencyLimit))
      setBatchConcurrencyLimit(String(selected.batchConcurrencyLimit))
      setEnabled(selected.limit.enabled)
      setPeriod(selected.limit.period)
      setWarningPercent(String(selected.limit.warningPercent))
      setTokenLimit(selected.limit.tokenLimit == null ? '' : String(selected.limit.tokenLimit))
      setCostLimit(selected.limit.costLimit == null ? '' : String(selected.limit.costLimit))
      setCurrency(selected.limit.currency ?? '')
      setCostBasis(selected.limit.costBasis ?? 'configured_estimate')
      setTimeZoneId(selected.limit.timeZoneId)
    }
  }, [selected])

  const refresh = async () => {
    await qc.invalidateQueries({ queryKey: ['ai', userId] })
  }

  async function createConnection() {
    const name = newName.trim()
    if (!name) return
    setBusy(true)
    try {
      const created = await aiApi.createConnection({ name })
      setNewName('')
      setSelectedId(created.id)
      await refresh()
      notifySuccess('AI服务连接已创建')
    } catch (error) {
      notifyError(errorText(error))
    } finally {
      setBusy(false)
    }
  }

  async function saveName() {
    if (!selected || !connectionName.trim()) return
    setBusy(true)
    try {
      await aiApi.updateConnection(selected.id, { name: connectionName.trim(), expectedRevision: selected.revision })
      await refresh()
      notifySuccess('连接名称已保存')
    } catch (error) {
      notifyError(errorText(error))
    } finally {
      setBusy(false)
    }
  }

  async function saveConcurrency() {
    if (!selected) return
    const standard = Number(standardConcurrencyLimit)
    const batch = Number(batchConcurrencyLimit)
    if (!Number.isInteger(standard) || standard < 1 || standard > 2147483647 ||
        !Number.isInteger(batch) || batch < 1 || batch > 2147483647) {
      setSaveError('并发上限须为 1 至 2147483647 的整数')
      return
    }
    setBusy(true)
    setSaveError('')
    try {
      await aiApi.updateConnection(selected.id, {
        name: connectionName.trim(),
        expectedRevision: selected.revision,
        standardConcurrencyLimit: standard,
        batchConcurrencyLimit: batch,
      })
      await refresh()
      notifySuccess('Provider 并发上限已保存')
    } catch (error) {
      setSaveError(errorText(error))
    } finally {
      setBusy(false)
    }
  }

  async function saveLimit() {
    if (!selected) return
    setSaveError('')
    const warning = Number(warningPercent)
    if (!Number.isInteger(warning) || warning < 1 || warning > 99) {
      setSaveError('提前提醒比例须为1–99的整数')
      return
    }
    const tokens = limitValue(tokenLimit)
    const cost = limitValue(costLimit)
    if (tokenLimit.trim() && (tokens == null || !Number.isSafeInteger(tokens))) {
      setSaveError('Token 提醒值须为正整数')
      return
    }
    if (costLimit.trim() && cost == null) {
      setSaveError('费用提醒值须为正数')
      return
    }
    if (enabled && tokens == null && cost == null) {
      setSaveError('启用提醒时至少填写 Token 或费用提醒值')
      return
    }
    if (cost != null && !/^[a-z]{3}$/i.test(currency.trim())) {
      setSaveError('费用提醒须填写三位币种代码，如 CNY')
      return
    }
    const body: SaveAiUsageLimitRule = {
      expectedRevision: selected.limit.revision,
      enabled,
      period,
      warningPercent: warning,
      tokenLimit: tokens,
      costLimit: cost,
      currency: costLimit.trim() ? currency.trim().toUpperCase() || null : null,
      costBasis: costBasis as SaveAiUsageLimitRule['costBasis'],
      timeZoneId: timeZoneId.trim(),
    }
    setBusy(true)
    try {
      await aiApi.saveConnectionUsageLimit(selected.id, body)
      await refresh()
      notifySuccess('用量提醒已保存')
    } catch (error) {
      setSaveError(errorText(error))
    } finally {
      setBusy(false)
    }
  }

  async function markRead(item: AiUsageReminder) {
    try {
      await aiApi.markUsageReminderRead(item.id)
      await qc.invalidateQueries({ queryKey: [...prefix, 'reminders'] })
    } catch (error) {
      notifyError(errorText(error))
    }
  }

  return <Card className="space-y-4 p-5">
    <div className="flex flex-wrap items-start justify-between gap-3">
      <div>
        <h2 className="text-sm font-semibold text-text-1">连接级用量提醒</h2>
        <p className="mt-1 max-w-[720px] text-xs leading-5 text-text-3">同一 AI 服务连接下的文字、视觉和 ASR 调用共享周期用量。达到提醒值后任务继续执行，缺失的用量单独标明。</p>
      </div>
      <Button size="sm" variant="ghost" onClick={() => void refresh()}><RefreshCw className="size-4" aria-hidden />刷新</Button>
    </div>
    <div className="flex flex-wrap items-end gap-2 rounded-ctl border border-border p-3">
      <div className="min-w-[240px] flex-1"><Label htmlFor="ai-new-connection">新连接名称</Label><Input id="ai-new-connection" value={newName} onChange={(event) => setNewName(event.target.value)} placeholder="例如：主力云端模型" /></div>
      <Button variant="secondary" disabled={busy || !newName.trim()} onClick={() => void createConnection()}><Plus className="size-4" aria-hidden />新增连接</Button>
    </div>
    {connections.isLoading ? <Skeleton className="h-20" /> : connections.isError ? <EmptyState title="连接读取失败" description={errorText(connections.error)} action={<Button onClick={() => void connections.refetch()}>重试</Button>} /> : !connections.data?.length ? <EmptyState title="还没有连接级配置" description="保存模型时会自动创建连接，也可以在这里先建立共享连接。" />
      : <div className="flex flex-wrap gap-2">{connections.data.map((connection) => <button key={connection.id} type="button" className={`rounded-ctl border px-3 py-2 text-left ${connection.id === selected?.id ? 'border-accent bg-surface' : 'border-border'}`} onClick={() => setSelectedId(connection.id)}>
        <span className="block text-sm font-medium text-text-1">{connection.name}</span>
        <span className="mt-1 block text-xs text-text-3">{connection.modelCount} 个模型 · {connection.limit.enabled ? '提醒已启用' : '提醒未启用'}</span>
      </button>)}</div>}
    {selected && <div className="grid gap-4 xl:grid-cols-[minmax(0,1fr)_minmax(0,1.2fr)]">
      <div className="space-y-4">
        <div className="rounded-ctl border border-border p-4">
          <div className="flex items-end gap-2"><div className="min-w-0 flex-1"><Label htmlFor="ai-connection-name">连接名称</Label><Input id="ai-connection-name" value={connectionName} disabled={busy} onChange={(event) => setConnectionName(event.target.value)} /></div><Button size="sm" variant="secondary" disabled={busy || !connectionName.trim()} onClick={() => void saveName()}>保存名称</Button></div>
          <p className="mt-2 text-xs text-text-3">绑定模型数 {selected.modelCount} · 版本 {selected.revision.slice(0, 8)}</p>
        </div>
        <div className="space-y-3 rounded-ctl border border-border p-4">
          <div>
            <h3 className="text-sm font-medium text-text-1">Provider 并发上限</h3>
            <p className="mt-1 text-xs text-text-3">按服务连接分别限制标准请求和远端 Batch。修改后，已运行请求会完成，新请求按新上限调度。</p>
          </div>
          <div className="grid gap-3 sm:grid-cols-2">
            <div><Label htmlFor="ai-standard-concurrency">标准请求并发</Label><Input id="ai-standard-concurrency" inputMode="numeric" value={standardConcurrencyLimit} disabled={busy} onChange={(event) => setStandardConcurrencyLimit(event.target.value)} /></div>
            <div><Label htmlFor="ai-batch-concurrency">Batch 并发</Label><Input id="ai-batch-concurrency" inputMode="numeric" value={batchConcurrencyLimit} disabled={busy} onChange={(event) => setBatchConcurrencyLimit(event.target.value)} /></div>
          </div>
          <div className="flex justify-end"><Button variant="secondary" disabled={busy || !connectionName.trim()} loading={busy} onClick={() => void saveConcurrency()}>保存并发上限</Button></div>
        </div>
        <div className="space-y-3 rounded-ctl border border-border p-4">
          <div className="flex items-center justify-between gap-3"><div><Label htmlFor="ai-usage-limit-enabled">启用用量提醒</Label><p className="mt-1 text-xs text-text-3">达到提前比例或 100% 提醒值时生成提醒；任务继续执行，可在原任务页停止或调整设置。</p></div><Switch id="ai-usage-limit-enabled" checked={enabled} disabled={busy} onCheckedChange={setEnabled} /></div>
          <div className="grid gap-3 sm:grid-cols-2"><div><Label htmlFor="ai-usage-period">统计周期</Label><Select id="ai-usage-period" ariaLabel="统计周期" value={period} disabled={busy} options={[{ value: 'day', label: '每日' }, { value: 'month', label: '每月' }]} onValueChange={(value) => setPeriod(value as 'day' | 'month')} /></div><div><Label htmlFor="ai-usage-warning">提前提醒比例</Label><Input id="ai-usage-warning" inputMode="numeric" value={warningPercent} disabled={busy} onChange={(event) => setWarningPercent(event.target.value)} /></div></div>
          <div className="grid gap-3 sm:grid-cols-2"><div><Label htmlFor="ai-token-limit">Token 提醒值（可选）</Label><Input id="ai-token-limit" inputMode="numeric" value={tokenLimit} disabled={busy} onChange={(event) => setTokenLimit(event.target.value)} placeholder="留空表示不按 Token 提醒" /></div><div><Label htmlFor="ai-cost-limit">费用提醒值（可选）</Label><Input id="ai-cost-limit" inputMode="decimal" value={costLimit} disabled={busy} onChange={(event) => setCostLimit(event.target.value)} placeholder="留空表示不按费用提醒" /></div></div>
          <div className="grid gap-3 sm:grid-cols-2"><div><Label htmlFor="ai-cost-currency">费用币种</Label><Input id="ai-cost-currency" maxLength={3} value={currency} disabled={busy} onChange={(event) => setCurrency(event.target.value.toUpperCase())} placeholder="例如 CNY" /></div><div><Label htmlFor="ai-cost-basis">费用依据</Label><Select id="ai-cost-basis" ariaLabel="费用依据" value={costBasis} disabled={busy} options={[{ value: 'configured_estimate', label: '配置费率估算（默认）' }, { value: 'provider_actual', label: '服务商实际金额' }]} onValueChange={setCostBasis} /></div></div>
          <p className="text-xs text-text-3">费用只累计同一币种、同一依据；切换依据会重新核对当前累计，历史提醒保留原依据。</p>
          <div><Label htmlFor="ai-usage-time-zone">连接时区</Label><Input id="ai-usage-time-zone" value={timeZoneId} disabled={busy} onChange={(event) => setTimeZoneId(event.target.value)} /></div>
          {saveError && <p role="alert" className="text-sm text-warn">{saveError}</p>}
          <div className="flex justify-end"><Button variant="primary" disabled={busy} loading={busy} onClick={() => void saveLimit()}>保存用量提醒</Button></div>
        </div>
      </div>
      <UsageSummary usage={usage.data} loading={usage.isLoading} error={usage.error} retry={() => void usage.refetch()} />
    </div>}
    {usage.data && !usage.isError && <CurrentRequests key={[usage.data.connectionId, usage.data.period, usage.data.cycleKey].join('/')}
      userId={userId} usage={usage.data} />}
    {selected && <ReminderList reminders={reminders.data ?? []} loading={reminders.isLoading} error={reminders.error} retry={() => void reminders.refetch()} markRead={(item) => void markRead(item)} />}
  </Card>
}

function CurrentRequests({ userId, usage }: { userId: string; usage: AiUsageLimitUsage }) {
  const [open, setOpen] = useState(false)
  return <div className="space-y-3">
    <Button size="sm" aria-expanded={open} onClick={() => setOpen(!open)}>{open ? '收起请求明细' : '查看本周期请求明细'}</Button>
    {open && <UsageRequests userId={userId} connectionId={usage.connectionId}
      scope={{ period: usage.period, cycleKey: usage.cycleKey }} />}
  </div>
}

export function UsageReminderHistory({ userId, params, clear }: {
  userId: string
  params: URLSearchParams
  clear: () => void
}) {
  const connectionId = params.get('connectionId') ?? ''
  const period = params.get('period')
  const cycleKey = params.get('cycleKey') ?? ''
  const reminderId = params.get('reminderId') ?? ''
  const valid = guid.test(connectionId) && guid.test(reminderId) && validCycle(period, cycleKey) &&
    ['tab', 'connectionId', 'period', 'cycleKey', 'reminderId'].every((key) => params.getAll(key).length === 1)
  // The server checks the event against this connection and supplies the original cycle,
  // boundaries, pricing basis and time zone. A rejected link never falls back to current usage.
  const summary = useQuery({
    queryKey: ['ai', userId, 'usage-reminder', connectionId, period, cycleKey, reminderId],
    queryFn: ({ signal }) => aiApi.connectionUsage(connectionId, period ?? undefined, cycleKey, signal, reminderId),
    enabled: valid,
    retry: false,
  })
  const usage = summary.data
  return <Card className="space-y-4 p-5">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <h2 className="text-sm font-semibold text-text-1">提醒原周期明细</h2>
      <Button size="sm" onClick={clear}>返回全部调用记录</Button>
    </div>
    {!valid ? <EmptyState title="提醒定位信息不完整" description="请从用量提醒打开对应周期明细。" />
      : summary.isLoading ? <Skeleton className="h-48" />
      : summary.isError || !usage ? <EmptyState title="提醒周期读取失败" description={errorText(summary.error)}
          action={<Button onClick={() => void summary.refetch()}>重试</Button>} />
      : <>
        <UsageSummary usage={usage} heading={usage.connectionName + ' · 提醒原周期用量'}
          loading={false} error={null} retry={() => void summary.refetch()} />
        <UsageRequests key={reminderId} userId={userId} connectionId={usage.connectionId}
          scope={{ period: usage.period, cycleKey: usage.cycleKey, reminderId }} />
      </>}
  </Card>
}

function UsageSummary({ usage, loading, error, retry, heading = '当前周期用量' }: {
  usage?: AiUsageLimitUsage
  loading: boolean
  error: unknown
  retry: () => void
  heading?: string
}) {
  if (loading) return <Skeleton className="h-64" />
  if (error || !usage) return <Card className="p-4"><EmptyState title="周期用量读取失败" description={errorText(error)} action={<Button onClick={retry}>重试</Button>} /></Card>
  return <div className="space-y-3 rounded-ctl border border-border p-4">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <div><h3 className="text-sm font-semibold text-text-1">{heading}</h3>
        <p className="mt-1 text-xs text-text-3">{usage.cycleKey} · {usage.timeZoneId}</p></div>
      <StatusBadge dot={false} tone={statusTone(usage.status)}>{statusLabels[usage.status] ?? usage.status}</StatusBadge>
    </div>
    <div className="grid grid-cols-2 gap-2 sm:grid-cols-4">{[
      ['请求数', String(usage.requestCount)],
      ['Token', usageText(usage.totalTokens, usage.tokenLimit != null, '')],
      ['费用', usage.costLimit == null ? '未配置' : formatUsageAmount(usage.estimatedCost, usage.currency)],
      ['进行中', String(usage.runningRequestCount)],
    ].map(([label, value]) => <div key={label} className="rounded-ctl bg-surface p-3">
      <p className="text-xs text-text-3">{label}</p><p className="mt-1 text-sm font-semibold text-text-1">{value}</p></div>)}</div>
    <p className="text-xs leading-5 text-text-3">已上报总 Token {usage.tokenReportedRequestCount}/{usage.requestCount} 条 · 未知 Token {usage.tokenUnknownRequestCount} 条 · 结果未确认 {usage.incompleteRequestCount} 条</p>
    <p className="text-xs leading-5 text-text-3">Token 状态 {statusLabels[usage.tokenStatus] ?? usage.tokenStatus} · 费用状态 {statusLabels[usage.costStatus] ?? usage.costStatus} · 费用依据 {costBasisLabels[usage.costBasis]} · 待确认费用 {usage.costUnknownRequestCount} 条 · 部分计价 {usage.costPartialRequestCount ?? 0} 条 · 其他币种 {usage.costExcludedRequestCount} 条</p>
    {!!usage.costTotals?.length && <ul className="space-y-1 text-xs text-text-2">
      {usage.costTotals.map((total) => <li key={total.basis + total.currency}>
        {costBasisLabels[total.basis]} · {formatUsageAmount(total.amount, total.currency)} · 完整 {total.completeRequestCount} 条 · 部分 {total.partialRequestCount} 条
      </li>)}
    </ul>}
    {usage.coverageNotes.length > 0 && <ul className="space-y-1 text-xs leading-5 text-text-3">
      {usage.coverageNotes.map((note) => <li key={note}>· {note}</li>)}
    </ul>}
  </div>
}

function ReminderList({ reminders, loading, error, retry, markRead }: {
  reminders: AiUsageReminder[]
  loading: boolean
  error: unknown
  retry: () => void
  markRead: (item: AiUsageReminder) => void
}) {
  if (loading) return <Skeleton className="h-24" />
  if (error) return <div className="rounded-ctl border border-border p-4"><EmptyState title="提醒读取失败" description={errorText(error)} action={<Button onClick={retry}>重试</Button>} /></div>
  return <div className="space-y-3 rounded-ctl border border-border p-4">
    <div className="flex items-center gap-2"><Bell className="size-4 text-text-3" aria-hidden />
      <h3 className="text-sm font-semibold text-text-1">用量提醒</h3><Chip>{reminders.filter((item) => !item.read).length} 条未读</Chip></div>
    {!reminders.length && <p className="text-xs text-text-3">当前连接暂无提醒。</p>}
    {reminders.map((item) => {
      const { connectionId, period, cycleKey, snapshot } = item
      const query = new URLSearchParams({ tab: 'history', connectionId, period, cycleKey, reminderId: item.id })
      return <div key={item.id} className="flex flex-wrap items-center justify-between gap-3 rounded-ctl bg-surface p-3">
        <div className="min-w-0">
          <div className="flex flex-wrap items-center gap-2">
            <StatusBadge dot={false} tone={statusTone(item.level)}>{statusLabels[item.level]}</StatusBadge>
            <span className="text-xs text-text-3">{cycleKey} · {item.timeZoneId} · {formatTime(item.updatedAt)}</span>
          </div>
          <p className="mt-1 text-xs text-text-2">{item.metrics.map((m) => m === 'tokens' ? 'Token' : '费用').join('、')}提醒 · Token {usageText(snapshot.totalTokens, snapshot.tokenLimit != null, '')} · 费用 {snapshot.costLimit == null ? '未配置' : formatUsageAmount(snapshot.estimatedCost, snapshot.currency)} · {costBasisLabels[snapshot.costBasis]}</p>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <Link className="text-sm text-accent hover:underline" to={'/settings/ai?' + query}>查看原周期明细</Link>
          {item.read ? <span className="text-xs text-text-3">已读</span>
            : <Button size="sm" variant="ghost" onClick={() => markRead(item)}><Check className="size-4" aria-hidden />标记已读</Button>}
        </div>
      </div>
    })}
  </div>
}

function errorText(error: unknown): string {
  return error instanceof Error ? error.message : '请求失败，请稍后重试'
}
