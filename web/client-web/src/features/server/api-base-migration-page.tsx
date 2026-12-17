import { InlineAlert } from '@/components/ui'
import type { ApiBaseIssue } from '@/lib/apiBase'
import { ServerForm } from './server-form'

/** I1：旧远程 HTTP 配置的可见阻断页；修复或留空同源后才恢复应用路由。 */
export function ApiBaseMigrationPage({ issue }: { issue: ApiBaseIssue }) {
  return (
    <div className="grid min-h-dvh place-items-center bg-surface px-4">
      <div className="w-full max-w-[520px]">
        <div className="mb-6 flex flex-col items-center gap-2">
          <span className="size-3 rounded-full bg-crit" aria-hidden />
          <h1 className="text-xl font-semibold text-text-1">需要更新服务器地址</h1>
          <p className="text-[13px] text-text-3">旧配置使用明文 HTTP，已被安全策略阻断</p>
        </div>
        <div className="space-y-4 rounded-card border border-border bg-bg p-6 shadow-card">
          <InlineAlert tone="crit">
            <span role="alert">{issue.message}</span>
          </InlineAlert>
          <ServerForm mode="setup" />
        </div>
      </div>
    </div>
  )
}
