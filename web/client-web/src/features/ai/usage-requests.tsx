import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Button, Chip, EmptyState, Skeleton, StatusBadge } from '@/components/ui'
import { formatTime } from '@/lib/datetime'
import { aiApi, type AiUsageRequest, type UsagePeriod } from './api'
import { formatUsageAmount } from './usage-amount'

const pageSize = 25
const statuses: Record<string, string> = {
  succeeded: '成功', failed: '失败', incomplete: '结果未确认', blocked: '未执行',
  queued: '排队中', preparing: '准备中', running: '进行中', cancelling: '正在取消',
  timed_out: '超时', cancelled: '已取消', failed_validation: '结构不符', unknown: '结果未确认',
}
const components: Record<string, string> = {
  input: '普通输入', output: '输出', cached_input: '缓存输入', audio_input: '音频输入', duration: '计费时长',
}

function quantity(value: number | null | undefined) {
  return value == null ? '—' : value.toLocaleString('zh-CN', { maximumFractionDigits: 6 })
}

function BillingDetail({ request }: { request: AiUsageRequest }) {
  const { configuredEstimate, providerActual, providerEstimate, rate } = request
  const duration = rate?.billing === 'duration' || request.billedSeconds != null ||
    request.processingSeconds != null || request.sourceSeconds != null || request.transcribedSeconds != null
  return <article className="space-y-3 rounded-ctl border border-border p-4">
    <div className="flex flex-wrap items-center gap-2">
      <span className="break-all font-medium text-text-1">{request.model}</span>
      <Chip>{request.batch ? 'Batch' : '普通请求'}</Chip>
      <StatusBadge dot={false} tone={request.status === 'succeeded' ? 'ok' : 'neutral'}>
        {statuses[request.status] ?? '状态待确认'}
      </StatusBadge>
      <span className="text-xs text-text-3">{request.batch ? '提交' : '发起'}于 {formatTime(request.initiatedAt)}</span>
    </div>
    {request.providerAttempted === false ? <p className="text-xs text-text-3">尚未向服务商发送，未计入用量。</p> : <>
      <p className="text-xs leading-5 text-text-2">输入 Token {quantity(request.inputTokens)} · 输出 Token {quantity(request.outputTokens)} · 总 Token {quantity(request.totalTokens)}
        <br />缓存输入 {quantity(request.cachedInputTokens)} · 音频输入 {quantity(request.audioInputTokens)} · 其中缓存音频 {quantity(request.cachedAudioInputTokens)}</p>
      {duration && <p className="text-xs leading-5 text-text-2">
        源文件 {quantity(request.sourceSeconds)} 秒 · 服务商处理 {quantity(request.processingSeconds)} 秒 · 转写覆盖 {quantity(request.transcribedSeconds)} 秒
        <br />计费时长 {quantity(request.billedSeconds)} 秒{request.billedSecondsSource && ' · 来源 ' + request.billedSecondsSource}
        {rate?.billing === 'duration' && (rate.rounding === 'minute' ? ' · 每次向上取整至整分钟' : ' · 按计费秒数折算')}
      </p>}
      <dl className="grid gap-2 text-sm sm:grid-cols-3">
        <div className="rounded-ctl bg-surface p-3"><dt className="text-xs text-text-3">配置费率估算</dt>
          <dd>{formatUsageAmount(configuredEstimate?.amount, configuredEstimate?.currency)}
            {request.estimatePartial && <span className="block text-xs text-text-3">部分计量待确认</span>}</dd></div>
        <div className="rounded-ctl bg-surface p-3"><dt className="text-xs text-text-3">服务商实际金额</dt>
          <dd>{formatUsageAmount(providerActual?.amount, providerActual?.currency)}</dd></div>
        <div className="rounded-ctl bg-surface p-3"><dt className="text-xs text-text-3">服务商估算</dt>
          <dd>{formatUsageAmount(providerEstimate?.amount, providerEstimate?.currency)}</dd></div>
      </dl>
      {request.lines.length > 0 ? <details className="text-xs text-text-2">
        <summary className="cursor-pointer">配置费率计算明细</summary>
        {request.pricingRevision && <p className="mt-2 break-all">费率修订 {request.pricingRevision}</p>}
        <div className="mt-2 overflow-x-auto"><table className="w-full min-w-[380px] text-left">
          <thead><tr><th>分类</th><th>计价数量</th><th>单价（{rate?.currency}）</th><th>金额</th></tr></thead>
          <tbody>{request.lines.map((line) => <tr key={line.component} className="border-t border-border">
            <td className="py-2">{components[line.component] ?? '其他分类'}</td>
            <td>{line.quantity == null ? '待确认' : quantity(line.quantity) + (line.unit === 'per_million' ? ' Token' : ' 秒')}</td>
            <td>{line.unitPrice == null ? '未配置' : quantity(line.unitPrice) + (line.unit === 'per_million' ? ' / 百万 Token' : ' / 分钟')}</td>
            <td>{formatUsageAmount(line.amount, rate?.currency)}</td>
          </tr>)}</tbody>
        </table></div>
      </details> : !configuredEstimate && <p className="text-xs text-text-3">本次请求缺少可用的费率快照。</p>}
    </>}
  </article>
}

export function UsageRequests({ userId, connectionId, scope }: {
  userId: string
  connectionId: string
  scope: UsagePeriod
}) {
  const [offset, setOffset] = useState(0)
  const requests = useQuery({
    queryKey: ['ai', userId, 'usage-requests', connectionId, scope, offset],
    queryFn: ({ signal }) => aiApi.connectionUsageRequests(connectionId, scope, offset, pageSize, signal),
  })
  if (requests.isLoading) return <Skeleton className="h-48" />
  const page = requests.data
  if (requests.isError || !page) return <EmptyState title="请求明细读取失败"
    description={requests.error?.message} action={<Button onClick={() => void requests.refetch()}>重试</Button>} />
  return <section className="space-y-3">
    <h3 className="text-sm font-semibold text-text-1">请求费用明细（{page.totalCount}）</h3>
    {page.items.length === 0 && <p className="text-sm text-text-3">该周期没有请求记录。</p>}
    {page.items.map((request) => <BillingDetail key={request.logId} request={request} />)}
    {(page.totalCount > pageSize || offset > 0) && <div className="flex flex-wrap items-center justify-end gap-2">
      <span className="text-xs text-text-3">第 {offset + 1}–{offset + page.items.length} 条</span>
      <Button size="sm" disabled={offset === 0} onClick={() => setOffset(Math.max(0, offset - pageSize))}>上一页</Button>
      <Button size="sm" disabled={offset + pageSize >= page.totalCount} onClick={() => setOffset(offset + pageSize)}>下一页</Button>
    </div>}
  </section>
}
