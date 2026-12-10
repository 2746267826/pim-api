import { spawn } from 'node:child_process'
import { fileURLToPath } from 'node:url'
import { it } from 'vitest'

// The manual CI dispatch for this audit provisions its own backend and PostgreSQL.
// Normal Web test runs use the adjacent component regressions.
const live = process.env.GITHUB_EVENT_NAME === 'workflow_dispatch' &&
  process.env.GITHUB_REF_NAME === 'codex-linux/j03-batch-call-details'

it.skipIf(!live)('J03 隔离 PostgreSQL、正式 API、模型端收发与 Chromium 用户入口', async () => {
  const runner = fileURLToPath(new URL('../../../scripts/j03/run.sh', import.meta.url))
  await new Promise<void>((resolve, reject) => {
    const child = spawn('bash', [runner], { stdio: 'inherit' })
    child.once('error', reject)
    child.once('exit', code => code === 0 ? resolve() : reject(new Error(`J03 隔离验收退出码 ${code}`)))
  })
}, 15 * 60_000)
