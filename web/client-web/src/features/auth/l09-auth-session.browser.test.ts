/*
 * L09 Web 会话与账号隔离真实浏览器验收。
 *
 * 使用真实 Chromium + 构建后的 Web 入口 + 两个一次性合成 HTTP origin。
 * 合成 API 由 web/scripts/qa/qa-l09-auth-session.mjs 启动；账号、密码与
 * 令牌均在运行时生成，不写入 fixture、console、报告或截图。
 */
import { execFile } from 'node:child_process'
import { existsSync } from 'node:fs'
import { mkdir, mkdtemp, rm } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'
import { chromium, type Browser, type ConsoleMessage, type Page } from 'playwright'
import { preview, type PreviewServer } from 'vite'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { STORAGE_KEYS } from '@/lib/storage'

// @ts-expect-error L09 QA fixture is a plain Node ESM script without a generated declaration.
import { startL09AuthServers } from '../../../../scripts/qa/qa-l09-auth-session.mjs'

type AccountId = 'alpha' | 'beta'
type ServerLabel = 'A' | 'B'
type OriginLabel = ServerLabel | 'unknown' | 'absent'

interface TokenPair {
  accessToken: string
  refreshToken: string
}

interface SyntheticAccount {
  id: AccountId
  username: string
  displayName: string
  password: string
  server: string
}

interface RequestRecord {
  server: ServerLabel
  method: string
  path: string
  accessPresent: boolean
  accessServer: OriginLabel
  accessAccount: string
  refreshPresent: boolean
  refreshServer: OriginLabel
  refreshAccount: string
  loginAccount: string
  status: number
}

interface SyntheticServer {
  origin: string
  requests: RequestRecord[]
  setMeBehavior: (accountId: AccountId, behaviors: string[]) => void
  releaseHolds: () => void
  pendingHolds: () => number
  revoke: (pair: TokenPair) => void
}

interface L09Harness {
  serverA: SyntheticServer
  serverB: SyntheticServer
  account: (server: ServerLabel, accountId: AccountId) => SyntheticAccount
  issue: (server: ServerLabel, accountId: AccountId) => TokenPair
  secrets: () => Set<string>
  close: () => Promise<void>
}

const browserPath = [chromium.executablePath(), '/usr/bin/google-chrome'].find(existsSync)
const accessKey = STORAGE_KEYS.accessToken
const refreshKey = STORAGE_KEYS.refreshToken
const baseKey = STORAGE_KEYS.apiBase

let outDir: string | undefined
let screenshotDir: string | undefined
let server: PreviewServer | undefined
let browser: Browser | undefined
let harness: L09Harness | undefined
let origin = ''
let consoleLines: string[] = []
let consoleQueue: Promise<void>[] = []

function loginHeading(page: Page) {
  return page.getByRole('heading', { name: '登录 PIM', exact: true })
}

function containsSecret(text: string) {
  if (!harness) return false
  for (const secret of harness.secrets()) {
    if (secret && text.includes(secret)) return true
  }
  return false
}

function expectNoSecrets(text: string) {
  expect(containsSecret(text)).toBe(false)
}

async function captureConsole(message: ConsoleMessage) {
  const parts = [message.text()]
  for (const arg of message.args()) {
    try {
      parts.push(await arg.evaluate((value) => {
        try {
          return JSON.stringify(value)
        } catch {
          return String(value)
        }
      }))
    } catch {
      parts.push('[unserializable]')
    }
  }
  consoleLines.push(parts.join(' '))
}

async function flushConsole() {
  await Promise.allSettled(consoleQueue.splice(0))
}

async function expectConsoleSafe() {
  await flushConsole()
  expectNoSecrets(consoleLines.join('\n'))
}

async function newContext(
  seed?: { base: string; pair: TokenPair },
  options: { baseOnly?: boolean } = {},
) {
  if (!browser) throw new Error('browser is not ready')
  const context = await browser.newContext({
    baseURL: origin,
    serviceWorkers: 'block',
    viewport: { width: 1280, height: 800 },
    reducedMotion: 'reduce',
  })
  context.on('page', (page) => {
    page.on('console', (message) => {
      consoleQueue.push(captureConsole(message))
    })
    page.on('pageerror', (error) => { consoleLines.push(`pageerror ${error.message}`) })
  })
  if (seed) {
    await context.addInitScript((data) => {
      if (localStorage.getItem(data.baseKey)) return
      localStorage.setItem(data.baseKey, data.base)
      localStorage.setItem(data.accessKey, data.access)
      localStorage.setItem(data.refreshKey, data.refresh)
    }, {
      baseKey,
      accessKey,
      refreshKey,
      base: seed.base,
      access: seed.pair.accessToken,
      refresh: seed.pair.refreshToken,
    })
  } else if (options.baseOnly) {
    await context.addInitScript((data) => {
      localStorage.setItem(data.baseKey, data.base)
    }, { baseKey, base: options.baseOnly ? harness!.serverA.origin : '' })
  }
  return context
}

async function waitForIdentity(page: Page, displayName: string) {
  await page.getByText(displayName, { exact: true }).first().waitFor({ timeout: 20_000 })
}

async function signIn(page: Page, account: SyntheticAccount) {
  await page.getByLabel('用户名或邮箱').fill(account.username)
  await page.getByLabel('密码', { exact: true }).fill(account.password)
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForURL((url) => new URL(url).pathname !== '/login', { timeout: 20_000 })
}

async function switchServer(page: Page, serverOrigin: string) {
  await page.goto('/settings/server')
  const address = page.getByLabel('API 地址', { exact: true })
  await address.fill(serverOrigin)
  await page.getByRole('button', { name: '保存并重新登录', exact: true }).click()
  await loginHeading(page).waitFor({ timeout: 20_000 })
}

async function waitUntil(predicate: () => boolean, timeout = 20_000, interval = 25) {
  const deadline = Date.now() + timeout
  while (Date.now() < deadline) {
    if (predicate()) return
    await new Promise((resolve) => setTimeout(resolve, interval))
  }
  throw new Error('waitUntil timeout')
}

async function pageEvidence(page: Page) {
  return page.evaluate(() => {
    const values = [document.body?.innerText ?? '']
    for (const input of document.querySelectorAll('input,textarea,select')) {
      values.push(String((input as HTMLInputElement | HTMLTextAreaElement | HTMLSelectElement).value ?? ''))
    }
    const attributes = ['aria-label', 'title', 'placeholder', 'alt', 'data-testid', 'value']
    for (const element of document.querySelectorAll(
      '[aria-label],[title],[placeholder],[alt],[data-testid],[value]',
    )) {
      for (const attribute of attributes) {
        const value = element.getAttribute(attribute)
        if (value) values.push(value)
      }
    }
    return values.join('\n')
  })
}

async function screenshot(page: Page, name: string) {
  if (!screenshotDir) throw new Error('screenshot directory is not ready')
  await expectConsoleSafe()
  const evidence = await pageEvidence(page)
  expectNoSecrets(evidence)
  await page.screenshot({
    path: join(screenshotDir, `${name}.png`),
    animations: 'disabled',
  })
}

function resetRequests() {
  if (!harness) throw new Error('fixture is not ready')
  harness.serverA.requests.length = 0
  harness.serverB.requests.length = 0
  consoleLines = []
  consoleQueue = []
}

function requests(serverLabel: ServerLabel) {
  if (!harness) throw new Error('fixture is not ready')
  return serverLabel === 'A' ? harness.serverA.requests : harness.serverB.requests
}

function issue(serverLabel: ServerLabel, accountId: AccountId) {
  if (!harness) throw new Error('fixture is not ready')
  return harness.issue(serverLabel, accountId)
}

function requestSummary(request: RequestRecord) {
  return `${request.method} ${request.server}${request.path} ` +
    `access=${request.accessServer}/${request.accessAccount} ` +
    `refresh=${request.refreshServer}/${request.refreshAccount} status=${request.status}`
}

function assertNoCrossServerTokens(serverLabel: ServerLabel) {
  const failures = requests(serverLabel).flatMap((request) => {
    const problems: string[] = []
    if (request.accessServer === 'unknown' || request.accessAccount === 'unknown' ||
        request.refreshServer === 'unknown' || request.refreshAccount === 'unknown') {
      problems.push(`unknown origin ${request.method} ${request.path}`)
    }
    if (request.accessPresent && request.accessServer !== serverLabel) {
      problems.push(`access ${request.accessServer} on ${serverLabel}${request.path}`)
    }
    if (request.refreshPresent && request.refreshServer !== serverLabel) {
      problems.push(`refresh ${request.refreshServer} on ${serverLabel}${request.path}`)
    }
    return problems
  })
  expect(failures).toEqual([])
}

describe.skipIf(!browserPath && !process.env.CI)('L09 Web 会话与账号隔离 Chromium', () => {
  beforeAll(async () => {
    if (!browserPath) throw new Error('Chromium is required for L09 browser acceptance')
    harness = await startL09AuthServers() as L09Harness
    process.env.PIM_API_TARGET = harness.serverA.origin
    outDir = await mkdtemp(join(tmpdir(), 'l09-auth-browser-'))
    screenshotDir = join(outDir, 'screenshots')
    await mkdir(screenshotDir, { recursive: true })
    const root = fileURLToPath(new URL('../../../', import.meta.url))
    const vite = createRequire(import.meta.url).resolve('vite/package.json')
    await promisify(execFile)(process.execPath, [
      join(dirname(vite), 'bin/vite.js'), 'build', '--mode', 'production',
      '--outDir', outDir, '--logLevel', 'error',
    ], { cwd: root, env: { ...process.env, NODE_ENV: 'production' } })
    server = await preview({
      root,
      build: { outDir },
      logLevel: 'error',
      preview: { host: '127.0.0.1', port: 0 },
    })
    origin = new URL(server.resolvedUrls!.local[0]!).origin
    browser = await chromium.launch({ executablePath: browserPath })
  }, 180_000)

  afterAll(async () => {
    await flushConsole()
    await browser?.close()
    await server?.close()
    await harness?.close()
    if (outDir) await rm(outDir, { recursive: true, force: true })
  })

  it('L09_BROWSER_ValidSession_OnlyMeRestoresPage', async () => {
    resetRequests()
    if (!harness) throw new Error('fixture is not ready')
    const pair = issue('A', 'alpha')
    const context = await newContext({ base: harness.serverA.origin, pair })
    const page = await context.newPage()
    try {
      await page.goto('/settings')
      await waitForIdentity(page, harness.account('A', 'alpha').displayName)
      expect(await loginHeading(page).count()).toBe(0)
      const me = requests('A').filter((request) =>
        request.path === '/api/v1/auth/me' && request.accessServer === 'A' &&
        request.accessAccount === 'alpha' && request.status === 200)
      expect(me).toHaveLength(1)
      expect(requests('A').some((request) => request.path === '/api/v1/auth/login')).toBe(false)
      expect(requests('A').some((request) => request.path === '/api/v1/auth/refresh')).toBe(false)
      expect(await page.evaluate(() => Boolean(localStorage.getItem('pim.accessToken')))).toBe(true)
      assertNoCrossServerTokens('A')
      await screenshot(page, 'valid-session')
    } finally {
      await context.close()
    }
  })

  it('L09_BROWSER_401_ClearsCurrentServerTokens', async () => {
    resetRequests()
    if (!harness) throw new Error('fixture is not ready')
    const pair = issue('A', 'alpha')
    harness.serverA.revoke(pair)
    const context = await newContext({ base: harness.serverA.origin, pair })
    const page = await context.newPage()
    try {
      await page.goto('/settings')
      await loginHeading(page).waitFor({ timeout: 20_000 })
      const session = await page.evaluate(() => ({
        access: localStorage.getItem('pim.accessToken'),
        refresh: localStorage.getItem('pim.refreshToken'),
        base: localStorage.getItem('pim.apiBase'),
      }))
      expect(session).toEqual({ access: null, refresh: null, base: harness.serverA.origin })
      expect(requests('A').some((request) =>
        request.path === '/api/v1/auth/refresh' && request.refreshServer === 'A' &&
        request.refreshAccount === 'alpha' && request.status === 401)).toBe(true)
      assertNoCrossServerTokens('A')
      await screenshot(page, 'login-401')
    } finally {
      await context.close()
    }
  })

  it('L09_BROWSER_503_KeepsRetryableBootError', async () => {
    resetRequests()
    if (!harness) throw new Error('fixture is not ready')
    const pair = issue('A', 'alpha')
    harness.serverA.setMeBehavior('alpha', ['503'])
    const context = await newContext({ base: harness.serverA.origin, pair })
    const page = await context.newPage()
    try {
      await page.goto('/settings')
      await page.getByText('会话恢复失败', { exact: true }).waitFor({ timeout: 20_000 })
      expect(await loginHeading(page).count()).toBe(0)
      expect(await page.evaluate(() => Boolean(localStorage.getItem('pim.refreshToken')))).toBe(true)
      expect(requests('A').filter((request) =>
        request.path === '/api/v1/auth/me' && request.status === 503)).toHaveLength(1)
      await page.getByRole('button', { name: '重试', exact: true }).click()
      await waitForIdentity(page, harness.account('A', 'alpha').displayName)
      expect(requests('A').filter((request) =>
        request.path === '/api/v1/auth/me' && request.status === 200)).toHaveLength(1)
      assertNoCrossServerTokens('A')
      await screenshot(page, '503-retry')
    } finally {
      harness.serverA.setMeBehavior('alpha', [])
      await context.close()
    }
  }, 20_000)

  it('L09_BROWSER_NetworkFailure_KeepsRetryableBootError', async () => {
    resetRequests()
    if (!harness) throw new Error('fixture is not ready')
    const pair = issue('A', 'alpha')
    harness.serverA.setMeBehavior('alpha', Array.from({ length: 8 }, () => 'network'))
    const context = await newContext({ base: harness.serverA.origin, pair })
    const page = await context.newPage()
    try {
      await page.goto('/settings')
      await page.getByText('会话恢复失败', { exact: true }).waitFor({ timeout: 20_000 })
      expect(await loginHeading(page).count()).toBe(0)
      expect(requests('A').some((request) =>
        request.path === '/api/v1/auth/me' && request.status === 0)).toBe(true)
      harness.serverA.setMeBehavior('alpha', [])
      expect(await page.evaluate(() => Boolean(localStorage.getItem('pim.accessToken')))).toBe(true)
      await page.getByRole('button', { name: '重试', exact: true }).click()
      await waitForIdentity(page, harness.account('A', 'alpha').displayName)
      assertNoCrossServerTokens('A')
      await screenshot(page, 'network-retry')
    } finally {
      harness.serverA.setMeBehavior('alpha', [])
      await context.close()
    }
  }, 20_000)

  it('L09_BROWSER_SplitCredentialWrites_LatchPastCoalescingWindow', async () => {
    resetRequests()
    if (!harness) throw new Error('fixture is not ready')
    const first = issue('A', 'alpha')
    const context = await newContext({ base: harness.serverA.origin, pair: first })
    const retained = await context.newPage()
    const peer = await context.newPage()
    let released = false
    let second: TokenPair | null = null
    try {
      await retained.goto('/settings')
      await waitForIdentity(retained, harness.account('A', 'alpha').displayName)
      await peer.goto('/settings')
      await waitForIdentity(peer, harness.account('A', 'alpha').displayName)
      second = issue('A', 'beta')
      await peer.evaluate((data) => {
        localStorage.setItem(data.accessKey, data.access)
      }, { accessKey, access: second.accessToken })
      await new Promise((resolve) => setTimeout(resolve, 150))
      const early = requests('A').filter((request) =>
        request.path === '/api/v1/auth/me' && request.accessAccount === 'beta')
      expect(early.map(requestSummary), early.map(requestSummary).join('\n')).toEqual([])
      await peer.evaluate((data) => {
        localStorage.setItem(data.refreshKey, data.refresh)
      }, { refreshKey, refresh: second.refreshToken })
      released = true
      await waitForIdentity(retained, harness.account('A', 'beta').displayName)
      const me = requests('A').filter((request) =>
        request.path === '/api/v1/auth/me' && request.accessServer === 'A' &&
        request.accessAccount === 'beta' && request.status === 200)
      expect(me).toHaveLength(1)
      expect(await retained.evaluate((data) =>
        localStorage.getItem(data.accessKey) === data.access &&
        localStorage.getItem(data.refreshKey) === data.refresh,
      {
        accessKey,
        refreshKey,
        access: second.accessToken,
        refresh: second.refreshToken,
      })).toBe(true)
      assertNoCrossServerTokens('A')
      await screenshot(retained, 'split-writes')
    } finally {
      if (!released) {
        await peer.evaluate((data) => {
          localStorage.setItem(data.refreshKey, data.refresh)
        }, { refreshKey, refresh: second?.refreshToken ?? '' }).catch(() => undefined)
      }
      await context.close()
    }
  })

  it('L09_BROWSER_ServerSwitch_MasksOldPageDropsLateMeAndDoesNotLeakToken', async () => {
    resetRequests()
    if (!harness) throw new Error('fixture is not ready')
    const first = issue('A', 'alpha')
    const context = await newContext({ base: harness.serverA.origin, pair: first })
    const retained = await context.newPage()
    const peer = await context.newPage()
    try {
      await retained.goto('/settings')
      await waitForIdentity(retained, harness.account('A', 'alpha').displayName)
      await peer.goto('/settings')
      await waitForIdentity(peer, harness.account('A', 'alpha').displayName)

      const rotated = issue('A', 'alpha')
      harness.serverA.setMeBehavior('alpha', ['hold'])
      await peer.evaluate((data) => {
        localStorage.setItem(data.accessKey, data.access)
        localStorage.setItem(data.refreshKey, data.refresh)
      }, {
        accessKey,
        refreshKey,
        access: rotated.accessToken,
        refresh: rotated.refreshToken,
      })
      await waitUntil(() => harness!.serverA.pendingHolds() >= 1)
      await retained.getByRole('dialog', { name: '正在确认登录身份', exact: true })
        .waitFor({ timeout: 20_000 })

      const beforeLate = requests('A').filter((request) =>
        request.path === '/api/v1/auth/me' && request.accessAccount === 'alpha' &&
        request.status === 200).length
      await peer.goto('/settings/server')
      const address = peer.getByLabel('API 地址', { exact: true })
      await address.fill(harness.serverB.origin)
      await peer.getByRole('button', { name: '保存并重新登录', exact: true }).click()
      await loginHeading(retained).waitFor({ timeout: 20_000 })
      expect(await retained.getByRole('dialog', { name: '正在确认登录身份', exact: true }).count()).toBe(0)

      harness.serverA.releaseHolds()
      await waitUntil(() => requests('A').filter((request) =>
        request.path === '/api/v1/auth/me' && request.accessAccount === 'alpha' &&
        request.status === 200).length > beforeLate)
      expect(await retained.getByText(harness.account('A', 'alpha').displayName, { exact: true }).count()).toBe(0)
      assertNoCrossServerTokens('B')

      await signIn(retained, harness.account('B', 'beta'))
      await waitForIdentity(retained, harness.account('B', 'beta').displayName)
      // The signing-in tab gets its identity from /login. Only the peer confirms it via /me.
      await waitForIdentity(peer, harness.account('B', 'beta').displayName)
      expect(requests('B').filter((request) =>
        request.path === '/api/v1/auth/me' && request.accessAccount === 'beta' &&
        request.status === 200)).toHaveLength(1)
      expect(await retained.evaluate(() => localStorage.getItem('pim.apiBase'))).toBe(harness.serverB.origin)
      assertNoCrossServerTokens('B')
      await screenshot(retained, 'server-switch-b')
    } finally {
      harness.serverA.setMeBehavior('alpha', [])
      harness.serverA.releaseHolds()
      await context.close()
    }
  }, 30_000)

  it('L09_BROWSER_ABServers_RestoreOwnIdentity', async () => {
    resetRequests()
    if (!harness) throw new Error('fixture is not ready')
    const first = issue('A', 'alpha')
    const context = await newContext({ base: harness.serverA.origin, pair: first })
    const page = await context.newPage()
    try {
      await page.goto('/settings')
      await waitForIdentity(page, harness.account('A', 'alpha').displayName)
      await switchServer(page, harness.serverB.origin)
      await signIn(page, harness.account('B', 'beta'))
      await waitForIdentity(page, harness.account('B', 'beta').displayName)
      expect(await page.getByText(harness.account('A', 'alpha').displayName, { exact: true }).count()).toBe(0)
      assertNoCrossServerTokens('B')
      expect(requests('B').filter((request) =>
        request.path === '/api/v1/auth/login' && request.loginAccount === 'beta')).toHaveLength(1)

      await switchServer(page, harness.serverA.origin)
      await signIn(page, harness.account('A', 'alpha'))
      await waitForIdentity(page, harness.account('A', 'alpha').displayName)
      expect(await page.getByText(harness.account('B', 'beta').displayName, { exact: true }).count()).toBe(0)
      assertNoCrossServerTokens('A')
      expect(requests('A').filter((request) =>
        request.path === '/api/v1/auth/login' && request.loginAccount === 'alpha')).toHaveLength(1)
      await screenshot(page, 'ab-switch-back')
    } finally {
      await context.close()
    }
  })

  it('L09_BROWSER_Logout_PreservesIndependentSessionAndColdStart', async () => {
    resetRequests()
    if (!harness) throw new Error('fixture is not ready')
    const pairA = issue('A', 'alpha')
    const pairB = issue('B', 'beta')
    const contextA = await newContext({ base: harness.serverA.origin, pair: pairA })
    const contextB = await newContext({ base: harness.serverB.origin, pair: pairB })
    const pageA = await contextA.newPage()
    const pageB = await contextB.newPage()
    try {
      await pageA.goto('/settings')
      await waitForIdentity(pageA, harness.account('A', 'alpha').displayName)
      await pageB.goto('/settings')
      await waitForIdentity(pageB, harness.account('B', 'beta').displayName)
      await pageA.evaluate(() => {
        localStorage.setItem('pim.nativeNoteDraft.v1.l09-other-server', 'other-server-draft')
      })

      await pageA.locator('button[title^="退出登录"]:visible').click()
      await loginHeading(pageA).waitFor({ timeout: 20_000 })
      const session = await pageA.evaluate(() => ({
        access: localStorage.getItem('pim.accessToken'),
        refresh: localStorage.getItem('pim.refreshToken'),
        base: localStorage.getItem('pim.apiBase'),
        draft: localStorage.getItem('pim.nativeNoteDraft.v1.l09-other-server'),
      }))
      expect(session).toEqual({
        access: null,
        refresh: null,
        base: harness.serverA.origin,
        draft: 'other-server-draft',
      })
      await waitForIdentity(pageB, harness.account('B', 'beta').displayName)

      await pageA.evaluate((serverOrigin) => {
        localStorage.setItem('pim.apiBase', serverOrigin)
      }, harness.serverB.origin)
      await pageA.goto('/settings')
      await signIn(pageA, harness.account('B', 'beta'))
      await waitForIdentity(pageA, harness.account('B', 'beta').displayName)
      assertNoCrossServerTokens('B')
      expect(requests('A').some((request) => request.path === '/api/v1/auth/logout')).toBe(false)

      const meBefore = requests('B').filter((request) =>
        request.path === '/api/v1/auth/me').length
      const cold = await newContext(undefined, { baseOnly: true })
      const coldPage = await cold.newPage()
      try {
        await coldPage.goto('/settings')
        await loginHeading(coldPage).waitFor({ timeout: 20_000 })
        expect(requests('B').filter((request) =>
          request.path === '/api/v1/auth/me').length).toBe(meBefore)
        expect(await coldPage.getByText('会话恢复失败', { exact: true }).count()).toBe(0)
      } finally {
        await cold.close()
      }
      await screenshot(pageA, 'logout-independent')
    } finally {
      await contextA.close()
      await contextB.close()
    }
  }, 30_000)
})
