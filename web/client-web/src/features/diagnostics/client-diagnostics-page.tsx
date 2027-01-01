import { useMemo } from 'react'
import { useSearchParams } from 'react-router'
import { Card, EmptyState, InlineAlert, PageHeader } from '@/components/ui'
import { formatTime } from '@/lib/datetime'
import { listClientDiagnostics, readClientDiagnostic } from '@/lib/client-diagnostics'

const KIND_LABELS: Record<string, string> = {
  network: '连接中断或未响应',
  timeout: '请求超时',
  parse: '响应解析失败',
  http: '服务器返回错误',
  storage: '本机缓存操作失败',
  unknown: '请求失败',
}

export function ClientDiagnosticsPage() {
  const [params] = useSearchParams()
  const id = params.get('id')?.trim() ?? ''
  const record = useMemo(() => id ? readClientDiagnostic(id) : null, [id])
  const recent = useMemo(() => listClientDiagnostics().slice(0, 20), [])

  return (
    <div className="space-y-4">
      <PageHeader
        title="客户端诊断"
        subtitle="按关联编号查看本机记录的请求失败、重试和最终结果；不包含请求正文、令牌或用户材料。"
      />
      {id ? (
        record ? (
          <Card className="space-y-3 p-4">
            <div className="flex flex-wrap items-baseline gap-x-3 gap-y-1">
              <h2 className="mono text-sm font-semibold text-text-1">{record.id}</h2>
              <span className="text-xs text-text-3">{record.method} {record.path}</span>
              <span className="text-xs text-text-3">
                {record.resolved ? '已恢复' : '未恢复'}
              </span>
            </div>
            <ol className="space-y-2">
              {record.attempts.map((attempt, index) => (
                <li key={`${attempt.at}-${index}`} className="rounded-ctl border border-border px-3 py-2 text-xs">
                  <div className="flex flex-wrap gap-x-3 gap-y-1">
                    <span className={attempt.outcome === 'succeeded' ? 'text-ok' : 'text-crit'}>
                      {attempt.outcome === 'succeeded' ? '成功' : '失败'}
                    </span>
                    <span className="text-text-3">{formatTime(attempt.at)}</span>
                    <span className="text-text-3">{KIND_LABELS[attempt.kind] ?? attempt.kind}</span>
                    {attempt.status !== null && <span className="text-text-3">HTTP {attempt.status}</span>}
                    {attempt.code !== null && <span className="text-text-3">code {attempt.code}</span>}
                  </div>
                </li>
              ))}
            </ol>
          </Card>
        ) : (
          <InlineAlert tone="warn" title="未找到该关联编号">
            本机没有记录 {id}。诊断记录只保存在当前浏览器，本机缓存清理或更换浏览器后不可回查。
          </InlineAlert>
        )
      ) : recent.length === 0 ? (
        <EmptyState title="暂无客户端失败记录" description="请求失败、超时、连接中断、响应解析失败或本机缓存清理失败会记录在这里。" />
      ) : (
        <Card className="divide-y divide-divider p-0">
          {recent.map((item) => (
            <a
              key={item.id}
              href={`/diagnostics/client?id=${encodeURIComponent(item.id)}`}
              className="block px-4 py-3 text-sm hover:bg-surface-2"
            >
              <div className="mono text-xs text-primary">{item.id}</div>
              <div className="mt-1 text-text-2">{item.method} {item.path}</div>
              <div className="mt-1 text-xs text-text-3">
                {item.resolved ? '已恢复' : '未恢复'} · {formatTime(item.updatedAt)}
              </div>
            </a>
          ))}
        </Card>
      )}
    </div>
  )
}
