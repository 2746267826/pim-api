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
type Site = 'primary' | 'secondary'
type Server = { origin: string; bootstrap: string }

export async function withSettingsServers(check: (first: Server, second: Server) => Promise<Record<Site, OwnerPreference[]>>) {
  const { stdout } = await exec('git', ['rev-parse', 'HEAD'], { cwd: root })
  const head = stdout.trim()
  const webSha = head.slice(0, 7)
  if (head !== process.env.GITHUB_SHA) throw new Error('Settings acceptance checkout differs from the dispatched SHA')
  const temp = await mkdtemp(join(tmpdir(), 'n03-settings-'))
  const project = `n03-${randomBytes(6).toString('hex')}`
  const override = join(temp, 'compose.json')
  const privateLog = '/data/n03-private/bootstrap.jsonl'
  const image = `${project}-api:acceptance`
  const composeFiles = ['-f', join(root, 'scripts/dev/worktree-compose.yml'), '-f', override]
  let webOrigin = 'http://127.0.0.1'
  const compose = (site: Site, ...args: string[]) => exec('docker', ['compose', '-p', `${project}-${site}`, ...composeFiles, ...args], {
    cwd: root, maxBuffer: 16 * 1024 * 1024,
    env: { ...process.env, PIM_WORKTREE_ROOT: root, PIM_WORKTREE_PORT: '0', PIM_WORKTREE_DATABASE: `n03_${site}`, N03_WEB_ORIGIN: webOrigin },
  })

  async function start(site: Site): Promise<Server> {
    // Each project gets its own network and database, file, JWT and data protection state.
    // The second project reuses the very same locally-built product image.
    await compose(site, 'up', '--detach', site === 'primary' ? '--build' : '--no-build', '--wait', '--wait-timeout', '180')
    const binding = (await compose(site, 'port', 'api', '5000')).stdout.trim()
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
    const token = await compose(site, 'exec', '-T', 'api', 'cat', privateLog)
      .then(record => JSON.parse(record.stdout).BootstrapToken)
      .catch(() => { throw new Error('Could not read the isolated bootstrap receipt') })
    if (typeof token !== 'string' || !token) throw new Error('Missing isolated bootstrap receipt')
    console.info('N03 evidence ' + JSON.stringify({ step: 'embedded-build', head, webSha: web.gitSha,
      apiVersion: version.version, database: `n03_${site}`, origin }))
    return { origin, bootstrap: token }
  }

  async function verifyOwners(site: Site, expected: OwnerPreference[]) {
    const rows = await compose(site, 'exec', '-T', 'postgres', 'psql', '-U', 'pim_test', '-d', `n03_${site}`,
      '-tA', '-c', 'SELECT row_to_json(p) FROM (SELECT owner_id AS owner, auto_note_processing_enabled AS enabled, revision FROM note_processing_preferences) p')
    const actual: OwnerPreference[] = rows.stdout.trim().split('\n').filter(Boolean).map(line => JSON.parse(line))
    if (actual.length !== expected.length || expected.some(wanted => !actual.some(row =>
      row.owner === wanted.owner && row.revision === wanted.revision && row.enabled === wanted.enabled))) {
      throw new Error('Database owners or values differ from the authenticated browser readbacks')
    }
    console.info('N03 evidence ' + JSON.stringify({ step: 'database-readback', head, database: `n03_${site}`, rows: actual }))
  }

  try {
    await writeFile(override, JSON.stringify({ services: { api: {
      image, pull_policy: 'never',
      build: { args: { PIM_WEB_SHA: webSha, PIM_VERSION: `0.0.0-n03.${head}` } },
      environment: { PIM_BOOTSTRAP_LOG_PATH: privateLog, Cors__AllowedOrigins: '${N03_WEB_ORIGIN}' },
    } } }))
    const first = await start('primary')
    webOrigin = first.origin
    const second = await start('secondary')
    const expected = await check(first, second)
    await verifyOwners('primary', expected.primary)
    await verifyOwners('secondary', expected.secondary)
  } finally {
    try {
      await Promise.all([compose('primary', 'down', '--volumes', '--remove-orphans'),
        compose('secondary', 'down', '--volumes', '--remove-orphans')])
    } finally {
      await rm(temp, { recursive: true, force: true })
    }
  }
}
