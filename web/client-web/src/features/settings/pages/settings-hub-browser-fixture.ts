import { execFile, execFileSync } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { mkdtemp, rm, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'

const exec = promisify(execFile)
const root = fileURLToPath(new URL('../../../../../../', import.meta.url))
const settings = 'web/client-web/src/features/settings'

// The ordinary Web job runs component tests. An explicit branch CI dispatch also
// runs the browser case when the settings shell or its dedicated tests changed.
export function runSettingsAcceptance() {
  if (process.env.GITHUB_ACTIONS !== 'true' || process.env.GITHUB_EVENT_NAME !== 'workflow_dispatch') return false
  if (process.env.PIM_N03_BROWSER === '1') return true
  const changes = execFileSync('git', ['diff', '--name-only', 'origin/master...HEAD', '--',
    `${settings}/routes.tsx`, `${settings}/pages/settings-hub*`], { cwd: root, encoding: 'utf8' })
  return changes.trim().length > 0
}

type OwnerPreference = { owner: string; enabled: boolean; revision: string }

export async function withSettingsServer(check: (origin: string, bootstrap: string) => Promise<OwnerPreference[]>) {
  const { stdout } = await exec('git', ['rev-parse', 'HEAD'], { cwd: root })
  const head = stdout.trim()
  const webSha = head.slice(0, 7)
  if (head !== process.env.GITHUB_SHA) throw new Error('Settings acceptance checkout differs from the dispatched SHA')
  const temp = await mkdtemp(join(tmpdir(), 'n03-settings-'))
  const project = `n03-${randomBytes(6).toString('hex')}`
  const override = join(temp, 'compose.json')
  const privateLog = '/data/n03-private/bootstrap.jsonl'
  const composeArgs = ['compose', '-p', project, '-f', join(root, 'scripts/dev/worktree-compose.yml'), '-f', override]
  const env = { ...process.env, PIM_WORKTREE_ROOT: root, PIM_WORKTREE_PORT: '0', PIM_WORKTREE_DATABASE: 'n03_settings' }
  const compose = (...args: string[]) => exec('docker', [...composeArgs, ...args], { cwd: root, env, maxBuffer: 16 * 1024 * 1024 })
  try {
    await writeFile(override, JSON.stringify({ services: { api: {
      build: { args: { PIM_WEB_SHA: webSha, PIM_VERSION: `0.0.0-n03.${head}` } },
      environment: { PIM_BOOTSTRAP_LOG_PATH: privateLog },
    } } }))
    await compose('up', '--detach', '--build', '--wait', '--wait-timeout', '180')
    const binding = (await compose('port', 'api', '5000')).stdout.trim()
    if (!/^127\.0\.0\.1:\d+$/.test(binding)) throw new Error('Expected a disposable loopback port')
    const origin = `http://${binding}`
    const version = await (await fetch(origin + '/api/version')).json()
    const web = await (await fetch(origin + '/web-version.json')).json()
    if (web.gitSha !== webSha || version.webSha !== webSha || !version.version.includes(head)) {
      throw new Error('The embedded Web or API build does not identify the requested head')
    }
    const state = await (await fetch(origin + '/api/setup/status')).json()
    if (state.needsSetup !== true) throw new Error('Expected a new, uninitialized N03 database')
    // Read only this run's private bootstrap file. Do not log or attach its contents.
    const privateRecord = await compose('exec', '-T', 'api', 'cat', privateLog)
    const token = JSON.parse(privateRecord.stdout).BootstrapToken
    if (typeof token !== 'string' || !token) throw new Error('Missing isolated bootstrap receipt')
    console.info('N03 evidence ' + JSON.stringify({ step: 'embedded-build', head, webSha: web.gitSha,
      apiVersion: version.version, database: env.PIM_WORKTREE_DATABASE, origin }))
    const expected = await check(origin, token)
    const rows = await compose('exec', '-T', 'postgres', 'psql', '-U', 'pim_test', '-d', env.PIM_WORKTREE_DATABASE,
      '-tA', '-c', 'SELECT row_to_json(p) FROM (SELECT owner_id AS owner, auto_note_processing_enabled AS enabled, revision FROM note_processing_preferences) p')
    const actual: OwnerPreference[] = rows.stdout.trim().split('\n').filter(Boolean).map(line => JSON.parse(line))
    if (actual.length !== expected.length || expected.some(wanted => !actual.some(row =>
      row.owner === wanted.owner && row.revision === wanted.revision && row.enabled === wanted.enabled))) {
      throw new Error('Database owners or values differ from the authenticated browser readbacks')
    }
    console.info('N03 evidence ' + JSON.stringify({ step: 'database-readback', head, rows: actual }))
  } finally {
    try {
      await compose('down', '--volumes', '--remove-orphans', '--rmi', 'local')
    } finally {
      await rm(temp, { recursive: true, force: true })
    }
  }
}
