import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useLocation, useNavigate, useParams } from 'react-router'
import { Button, Card, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, EmptyState, PageHeader, Skeleton, StatusBadge } from '@/components/ui'
import { useAuth } from '@/features/auth/auth-context'
import { formatTime } from '@/lib/datetime'
import { notifyError, notifySuccess } from '@/lib/notify'
import { aiApi, type CallDetail, type CallItem } from './api'
import { CallRecordContent } from './call-record-content'

const stateNames: Record<string, string> = {
  Preparing: '准备中', Queued: '排队中', Cancelling: '取消中', Succeeded: '成功',
  Failed: '失败', Blocked: '未执行', TimedOut: '超时', FailedValidation: '结构不符',
  Running: '进行中', Cancelled: '已取消', Incomplete: '未完整/未确认',
}

function stateTone(value: string): 'ok' | 'info' | 'warn' | 'crit' {
  if (value === 'Succeeded') return 'ok'
  if (['Preparing', 'Running', 'Queued', 'Cancelling'].includes(value)) return 'info'
  if (['Blocked', 'Cancelled', 'Incomplete', 'TimedOut'].includes(value)) return 'warn'
  return 'crit'
}

function errorText(error: unknown) {
  return error instanceof Error ? error.message : '请求失败，请稍后重试。'
}

function contentWasPurged(row: CallDetail) {
  try {
    const metadata: unknown = JSON.parse(row.metadataJson ?? '{}')
    return metadata !== null && typeof metadata === 'object' &&
      'contentPurged' in metadata && metadata.contentPurged === true
  } catch {
    return false
  }
}

const publicDiagnosticReasons = new Set([
  'AI 服务拒绝了本次调用。', 'AI 服务未找到本次调用所需的资源。',
  'AI 服务响应超时，请稍后重试。', 'AI 服务当前限流，请稍后重试。',
  'AI 服务暂时不可用，请稍后重试。', 'AI 服务未能处理本次调用。',
  'AI 调用未成功，请稍后重试。', 'AI 调用超时，结果可能未确认。',
  'AI 服务未能返回完整结果。', 'AI 模型配置当前不可用。',
  'AI 服务繁忙，请稍后重试。', 'AI 服务暂时熔断，请稍后重试。',
  '已达到 AI 用量限制。', '调用已取消。', 'AI 调用结果未确认。',
  'AI 调用被阻止。', 'AI 返回内容未通过校验。',
])

const publicDiagnosticCodes = new Set([
  'provider_timeout', 'provider_timeout_unknown', 'provider_timeout_outcome_unknown',
  'worker_timeout', 'worker_timeout_before_send', 'url_preflight_timeout', 'timeout',
  'provider_error', 'provider_incomplete', 'incomplete_output', 'output_limit_reached',
  'response_too_large', 'asr_request_mismatch', 'audio_manifest_mismatch', 'image_manifest_mismatch',
  'configuration_unavailable', 'busy', 'circuit_open', 'usage_limit_blocked',
  'usage_limit_reached', 'usage_limit_unknown', 'usage_limit_busy', 'user_cancelled',
  'user_cancelled_before_send', 'user_cancel_requested', 'user_cancel_outcome_unknown',
  'user_cancel_late', 'caller_disconnect', 'outcome_unknown', 'preparation_interrupted',
  'worker_lost_outcome_unknown',
])

function publicDiagnosticReason(value: string | null | undefined) {
  return value && publicDiagnosticReasons.has(value) ? value : null
}

function publicDiagnosticCode(value: string | null | undefined) {
  const code = value?.trim().toLowerCase()
  if (!code) return null
  if (/^upstream_http_[0-9]{3}$/.test(code)) return code
  return publicDiagnosticCodes.has(code) ? code : null
}

export function MyAiCallsPage() {
  const { user } = useAuth()
  const navigate = useNavigate()
  const location = useLocation()
  const [page, setPage] = useState(1)
  const rows = useQuery({
    queryKey: ['ai', 'my-calls', user?.id, page],
    queryFn: ({ signal }) => aiApi.myHistory(page, signal),
    enabled: Boolean(user),
  })

  if (!user) return <EmptyState title="需要登录" description="登录后可查看自己的 AI 调用记录。" />

  return <div className="space-y-4">
    <PageHeader title="我的 AI 调用记录" subtitle="仅显示当前账号发起的调用。"
      actions={<Button variant="secondary" onClick={() => void rows.refetch()}>刷新</Button>} />
    {rows.isLoading ? <Skeleton className="h-48" /> : rows.isError ?
      <EmptyState title="调用记录读取失败" description={errorText(rows.error)}
        action={<Button onClick={() => void rows.refetch()}>重试</Button>} /> :
      !rows.data?.items.length ? <EmptyState title="暂无调用记录" description="完成一次 AI 调用后会显示在这里。" /> :
      <Card className="divide-y divide-border p-0">
        {rows.data.items.map((row: CallItem) => <button key={row.id} type="button"
          className="flex w-full flex-wrap items-center justify-between gap-3 p-4 text-left hover:bg-surface-2"
          onClick={() => navigate('/settings/ai/my-calls/' + encodeURIComponent(row.id), {
            state: { returnTo: location.pathname + location.search },
          })}>
          <span className="min-w-0 flex-1">
            <span className="block truncate text-sm font-medium text-text-1">{row.modelProfileName ?? row.model}</span>
            <span className="mt-1 block text-xs text-text-3">{row.purpose} · {formatTime(row.initiatedAt ?? row.startedAt)}</span>
          </span>
          <span className="flex items-center gap-3">
            <span className="text-xs text-text-3">{row.totalTokens == null ? 'Token 未上报' : row.totalTokens + ' Token'}</span>
            <StatusBadge dot={false} tone={stateTone(row.status)}>{stateNames[row.status] ?? row.status}</StatusBadge>
          </span>
        </button>)}
        <div className="flex items-center justify-between p-3">
          <span className="text-xs text-text-3">第 {rows.data.page} 页，共 {rows.data.totalPages} 页</span>
          <span className="flex gap-2">
            <Button size="sm" variant="secondary" disabled={page <= 1} onClick={() => setPage(value => Math.max(1, value - 1))}>上一页</Button>
            <Button size="sm" variant="secondary" disabled={page >= rows.data.totalPages} onClick={() => setPage(value => value + 1)}>下一页</Button>
          </span>
        </div>
      </Card>}
  </div>
}

export function AiRequestDetailPage({ admin = false }: { admin?: boolean }) {
  const { requestId = '' } = useParams()
  const { user } = useAuth()
  const navigate = useNavigate()
  const location = useLocation()
  const queryClient = useQueryClient()
  const [confirmClear, setConfirmClear] = useState(false)
  const detail = useQuery({
    queryKey: ['ai', 'request-detail', user?.id, requestId],
    queryFn: async ({ signal }) => {
      const row = admin ? await aiApi.detail(requestId, signal) : await aiApi.myDetail(requestId, signal)
      if (row.id.toLowerCase() !== requestId.toLowerCase()) throw new Error('返回的调用标识与所选记录不符。')
      return row
    },
    enabled: Boolean(user && requestId),
    refetchInterval: query => query.state.data?.status === 'Running' ? 3000 : false,
  })
  const clear = useMutation({
    mutationFn: () => aiApi.clearMyContent(requestId),
    onSuccess: async () => {
      setConfirmClear(false)
      notifySuccess('调用正文与材料已清理，最小状态和用量记录仍保留。')
      await queryClient.invalidateQueries({ queryKey: ['ai', 'request-detail', user?.id, requestId] })
      await queryClient.invalidateQueries({ queryKey: ['ai', 'my-calls', user?.id] })
    },
    onError: (error: unknown) => notifyError(errorText(error)),
  })
  const back = () => {
    const returnTo = (location.state as { returnTo?: unknown } | null)?.returnTo
    navigate(typeof returnTo === 'string' ? returnTo : admin ? '/settings/ai?tab=history' : '/settings/ai/my-calls')
  }

  if (!user) return <EmptyState title="需要登录" description="登录后可查看调用详情。" />
  const row = detail.data
  const owned = row?.userId === user.id
  const purged = row ? contentWasPurged(row) : false
  const errorCode = row && owned ? row.errorCode : publicDiagnosticCode(row?.errorCode)
  const errorMessage = row && owned ? row.errorMessage : publicDiagnosticReason(row?.errorMessage)
  const canClear = owned && Boolean(row?.finishedAt) && !purged &&
    ['Succeeded', 'Failed', 'Blocked', 'TimedOut', 'FailedValidation', 'Cancelled', 'Incomplete'].includes(row?.status ?? '')

  return <div className="mx-auto max-w-5xl space-y-4">
    <PageHeader title="AI 调用详情" subtitle={row ? (row.modelProfileName ?? row.model) + ' · ' + formatTime(row.initiatedAt ?? row.startedAt) : undefined}
      actions={<Button variant="secondary" onClick={back}>返回调用记录</Button>} />
    {detail.isLoading ? <Skeleton className="h-56" /> : detail.isError || !row ?
      <EmptyState title="详情读取失败" description={errorText(detail.error)}
        action={<Button onClick={() => void detail.refetch()}>重试</Button>} /> : <Card className="space-y-4 p-5">
      <div className="flex flex-wrap items-center gap-3">
        <StatusBadge dot={false} tone={stateTone(row.status)}>{stateNames[row.status] ?? row.status}</StatusBadge>
        <span className="break-all text-xs text-text-3">调用标识：{row.id}</span>
      </div>
      <div className="grid gap-2 text-xs text-text-3 sm:grid-cols-2">
        <p>用途 {row.purpose} · 模型 {row.modelProfileName ?? row.model}</p>
        <p>归属账号 {row.userId ?? '未知'}</p>
        <p>发起 {row.initiatedAt ? formatTime(row.initiatedAt) : '—'}</p>
        <p>完成 {row.finishedAt ? formatTime(row.finishedAt) : '—'} · 耗时 {row.durationMs == null ? '—' : row.durationMs + 'ms'}</p>
        <p>输入 Token {row.usage?.promptTokens ?? '未上报'} · 输出 Token {row.usage?.completionTokens ?? '未上报'} · 总 Token {row.usage?.totalTokens ?? '未上报'}</p>
        <p>记录费用 {row.usage?.estimatedCost == null ? '未知' : row.usage.estimatedCost + ' ' + (row.usage.currency ?? '币种未提供')}</p>
      </div>
      {errorCode && <p className="break-all text-xs text-text-3">错误代码：{errorCode}</p>}
      {owned ? purged ? <section className="rounded-ctl border border-border p-4">
        <h2 className="text-sm font-semibold text-text-1">调用内容已清理</h2>
        <p className="mt-2 text-xs text-text-3">请求正文、回复正文和调用材料已删除。状态、Token、费用及诊断代码仍保留。</p>
      </section> : <section className="space-y-3">
        {errorMessage && <p role="alert" className="rounded-ctl bg-surface p-3 text-sm text-text-2">{errorMessage}</p>}
        <CallRecordContent row={row} viewer={user.id} />
        {canClear && <div className="border-t border-border pt-3">
          <Button variant="secondary" onClick={() => setConfirmClear(true)}>清理此调用的正文与材料</Button>
          <p className="mt-2 text-xs text-text-3">清理后保留调用状态、已上报用量和费用记录。</p>
        </div>}
      </section> : <section aria-label="仅显示排障信息" className="space-y-3 rounded-ctl border border-border p-4">
        <h2 className="text-sm font-medium text-text-1">仅显示排障信息</h2>
        <p className="text-xs text-text-3">此调用归属其他账号，系统仅返回授权的排障字段。</p>
        {errorMessage && <p role="alert" className="rounded-ctl bg-surface p-3 text-sm text-text-2">{errorMessage}</p>}
      </section>}
    </Card>}
    <Dialog open={confirmClear} onOpenChange={setConfirmClear}>
      <DialogContent>
        <DialogHeader title="清理调用内容" description="请求、回复和该调用保存的图片或音频引用将被清理。状态与计费记录会保留。" />
        <DialogBody><p className="text-sm text-text-2">清理后无法恢复调用正文和材料。</p></DialogBody>
        <DialogFooter>
          <Button variant="secondary" disabled={clear.isPending} onClick={() => setConfirmClear(false)}>取消</Button>
          <Button variant="primary" loading={clear.isPending} onClick={() => clear.mutate()}>确认清理</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </div>
}

export function AdminAiRequestDetailPage() {
  return <AiRequestDetailPage admin />
}
