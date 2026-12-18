#!/usr/bin/env node
/*
 * L09 Web 会话与账号隔离验收（真实浏览器 + 两个一次性隔离合成 HTTP 服务）。
 *
 * 入口：PIM_QA_WEB_BASE 指向已构建的 Web 入口（例如 preview http://127.0.0.1:4173）。
 * 本脚本自己启动两个 loopback 合成 API（不同 origin），账号、密码和令牌全部在
 * 本次进程内生成；不连接生产、pim_test、真实 pim-api 或任何外部服务。
 *
 * 覆盖：有效会话只经 /auth/me 恢复；401 清令牌回登录；503/网络失败可重试；
 * 跨标签分次写入合并凭据对；切 server 遮旧页/忽略迟到旧响应/不把旧令牌发到
 * 新 server；A/B 各自身份；登出只清当前绑定；无凭据冷启动；console/DOM/
 * report/截图无秘密。
 *
 * 安全：只输出用例名、布尔值、计数、协议内账号标签和 loopback origin；
 * 不输出密码、令牌、Authorization 或响应体原值。截图只拍登录后的设置页，
 * 且写入前先检查当前页面文本、输入值和敏感属性。
 *
 * 自检（不启动浏览器）：PIM_QA_SAFE_OUTPUT_SELF_TEST=1 node qa-l09-auth-session.mjs
 */
import assert, { AssertionError } from 'node:assert/strict'
import { randomBytes } from 'node:crypto'
import { createServer } from 'node:http'
import { existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { basename, dirname, join, resolve } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'

const scriptDir = dirname(fileURLToPath(import.meta.url))
const clientRoot = resolve(scriptDir, '../../client-web')
const requireFromClient = createRequire(resolve(clientRoot, 'package.json'))

const accessKey = 'pim.accessToken'
const refreshKey = 'pim.refreshToken'
const baseKey = 'pim.apiBase'
const draftKey = 'pim.nativeNoteDraft.v1.l09-other-server'

let activeSecrets = () => new Set()

function runtimeSecret(prefix) {
  return `${prefix}.${randomBytes(24).toString('base64url')}`
}

function jsonBody(value) {
  return JSON.stringify(value)
}

function envelope(data) {
  return { code: 0, message: 'ok', data, timestamp: '2026-12-13T00:00:00.000Z' }
}

function redact(value, secrets) {
  let text = typeof value === 'string' ? value : String(value ?? '')
  for (const secret of secrets) {
    if (secret) text = text.split(secret).join('[redacted]')
  }
  return text
}

function findSecret(text, secrets) {
  for (const secret of secrets) {
    if (secret && text.includes(secret)) return true
  }
  return false
}

function assertNoSecrets(text, secrets, where) {
  if (findSecret(text, secrets)) {
    throw new Error(`secret detected before ${where}; output blocked`)
  }
}

function readRequestBody(request, limit = 64 * 1024) {
  return new Promise((resolveBody, reject) => {
    const chunks = []
    let size = 0
    request.on('data', (chunk) => {
      size += chunk.length
      if (size > limit) {
        reject(new Error('request body too large'))
        request.destroy()
        return
      }
      chunks.push(chunk)
    })
    request.on('end', () => {
      try {
        const raw = Buffer.concat(chunks).toString('utf8')
        resolveBody(raw ? JSON.parse(raw) : {})
      } catch (error) {
        reject(error)
      }
    })
    request.on('error', reject)
  })
}

class TokenRegistry {
  constructor() {
    this.knownAccess = new Map()
    this.knownRefresh = new Map()
    this.activeAccess = new Map()
    this.activeRefresh = new Map()
  }

  record(server, accountId, accessToken, refreshToken) {
    const owner = { server, account: accountId }
    this.knownAccess.set(accessToken, owner)
    this.knownRefresh.set(refreshToken, owner)
    this.activeAccess.set(accessToken, owner)
    this.activeRefresh.set(refreshToken, owner)
  }

  revoke(pair) {
    this.activeAccess.delete(pair.accessToken)
    this.activeRefresh.delete(pair.refreshToken)
  }
}

export class L09SyntheticServer {
  constructor(label, registry) {
    this.label = label
    this.registry = registry
    this.origin = ''
    this.server = null
    this.requests = []
    this.accounts = new Map()
    this.meBehaviors = new Map()
    this.refreshBehaviors = new Map()
    this.holds = []
    this.serial = 0
    this.secrets = new Set()
  }

  addAccount(account) {
    this.accounts.set(account.id, { ...account, server: this.label })
    this.secrets.add(account.password)
  }

  issue(accountId) {
    const serial = ++this.serial
    const accessToken = runtimeSecret(`l09-${this.label}-access-${accountId}-${serial}`)
    const refreshToken = runtimeSecret(`l09-${this.label}-refresh-${accountId}-${serial}`)
    this.registry.record(this.label, accountId, accessToken, refreshToken)
    this.secrets.add(accessToken)
    this.secrets.add(refreshToken)
    return { accessToken, refreshToken }
  }

  revoke(pair) {
    this.registry.revoke(pair)
  }

  setMeBehavior(accountId, behaviors) {
    this.meBehaviors.set(accountId, [...behaviors])
  }

  setRefreshBehavior(accountId, behaviors) {
    this.refreshBehaviors.set(accountId, [...behaviors])
  }

  pendingHolds() {
    return this.holds.length
  }

  releaseHolds() {
    const pending = this.holds.splice(0)
    for (const release of pending) release()
  }

  async start() {
    this.server = createServer((request, response) => {
      void this.handle(request, response)
    })
    await new Promise((resolveStart, reject) => {
      this.server.once('error', reject)
      this.server.listen(0, '127.0.0.1', () => {
        const address = this.server.address()
        this.origin = `http://127.0.0.1:${address.port}`
        resolveStart()
      })
    })
    return this
  }

  async close() {
    this.releaseHolds()
    if (!this.server) return
    this.server.closeAllConnections?.()
    await new Promise((resolveClose) => this.server.close(() => resolveClose()))
  }

  requestLabel(request) {
    const url = new URL(request.url ?? '/', this.origin)
    const authorization = request.headers.authorization
    const accessToken = authorization?.startsWith('Bearer ')
      ? authorization.slice('Bearer '.length)
      : undefined
    const owner = accessToken ? this.registry.knownAccess.get(accessToken) : undefined
    return {
      server: this.label,
      method: request.method ?? 'GET',
      path: url.pathname,
      accessPresent: Boolean(accessToken),
      accessServer: accessToken ? (owner?.server ?? 'unknown') : 'absent',
      accessAccount: accessToken ? (owner?.account ?? 'unknown') : 'absent',
      refreshPresent: false,
      refreshServer: 'absent',
      refreshAccount: 'absent',
      loginAccount: 'absent',
      status: 0,
      origin: request.headers.origin ?? null,
    }
  }

  send(response, request, call, status, body, contentType = 'application/json') {
    call.status = status
    this.requests.push(call)
    const origin = request.headers.origin
    response.statusCode = status
    response.setHeader('content-type', contentType)
    response.setHeader('access-control-allow-origin', origin ?? '*')
    response.setHeader('access-control-allow-methods', 'GET, POST, OPTIONS')
    response.setHeader('access-control-allow-headers', 'authorization, content-type')
    response.setHeader('access-control-max-age', '600')
    response.setHeader('vary', 'origin')
    if (status === 204) {
      response.end()
      return
    }
    response.end(jsonBody(body))
  }

  async handle(request, response) {
    const call = this.requestLabel(request)
    if (request.method === 'OPTIONS') {
      this.send(response, request, call, 204, null)
      return
    }

    const authorization = request.headers.authorization
    const accessToken = authorization?.startsWith('Bearer ')
      ? authorization.slice('Bearer '.length)
      : undefined
    const accessOwner = accessToken ? this.registry.activeAccess.get(accessToken) : undefined

    if (call.path === '/api/version' && request.method === 'GET') {
      this.send(response, request, call, 200, { version: 'l09-qa-fixture', capabilities: [] })
      return
    }
    if (call.path === '/api/setup/status' && request.method === 'GET') {
      call.status = 200
      this.requests.push(call)
      const origin = request.headers.origin
      response.statusCode = 200
      response.setHeader('content-type', 'application/json')
      response.setHeader('cache-control', 'no-store')
      response.setHeader('access-control-allow-origin', origin ?? '*')
      response.end(jsonBody({ needsSetup: false }))
      return
    }

    if (call.path === '/api/v1/auth/login' && request.method === 'POST') {
      const body = await readRequestBody(request).catch(() => ({}))
      const matched = [...this.accounts.values()].find((account) =>
        account.username === body.username && account.password === body.password)
      if (!matched) {
        this.send(response, request, call, 401, { code: 40101, message: 'invalid credentials' })
        return
      }
      call.loginAccount = matched.id
      const pair = this.issue(matched.id)
      this.send(response, request, call, 200, envelope({
        user: {
          id: matched.id,
          username: matched.username,
          displayName: matched.displayName,
          role: 'user',
        },
        accessToken: pair.accessToken,
        refreshToken: pair.refreshToken,
        expiresAt: '2027-12-13T00:00:00.000Z',
      }))
      return
    }

    if (call.path === '/api/v1/auth/me' && request.method === 'GET') {
      if (!accessOwner) {
        this.send(response, request, call, 401, { code: 40100, message: 'unauthorized' })
        return
      }
      const accountId = accessOwner.account
      const behavior = this.meBehaviors.get(accountId)?.shift() ?? 'ok'
      if (behavior === '401') {
        this.send(response, request, call, 401, { code: 40100, message: 'unauthorized' })
        return
      }
      if (behavior === '503') {
        this.send(response, request, call, 503, { code: 50300, message: 'temporary unavailable' })
        return
      }
      if (behavior === 'network') {
        call.status = 0
        this.requests.push(call)
        response.destroy()
        return
      }
      if (behavior === 'hold') {
        await new Promise((resolveHold) => {
          this.holds.push(resolveHold)
        })
      }
      const account = this.accounts.get(accountId)
      this.send(response, request, call, 200, envelope({
        id: account.id,
        username: account.username,
        displayName: account.displayName,
        role: 'user',
      }))
      return
    }

    if (call.path === '/api/v1/auth/refresh' && request.method === 'POST') {
      const body = await readRequestBody(request).catch(() => ({}))
      const refreshToken = typeof body.refreshToken === 'string' ? body.refreshToken : undefined
      call.refreshPresent = Boolean(refreshToken)
      const refreshKnownOwner = refreshToken
        ? this.registry.knownRefresh.get(refreshToken)
        : undefined
      call.refreshServer = refreshToken ? (refreshKnownOwner?.server ?? 'unknown') : 'absent'
      call.refreshAccount = refreshToken ? (refreshKnownOwner?.account ?? 'unknown') : 'absent'
      const refreshOwner = refreshToken
        ? this.registry.activeRefresh.get(refreshToken)
        : undefined
      if (!refreshOwner) {
        this.send(response, request, call, 401, { code: 40100, message: 'unauthorized' })
        return
      }
      const behavior = this.refreshBehaviors.get(refreshOwner.account)?.shift() ?? 'ok'
      if (behavior === '401') {
        this.send(response, request, call, 401, { code: 40100, message: 'unauthorized' })
        return
      }
      if (behavior === '503') {
        this.send(response, request, call, 503, { code: 50300, message: 'temporary unavailable' })
        return
      }
      if (behavior === 'network') {
        call.status = 0
        this.requests.push(call)
        response.destroy()
        return
      }
      if (behavior === 'hold') {
        await new Promise((resolveHold) => {
          this.holds.push(resolveHold)
        })
      }
      const pair = this.issue(refreshOwner.account)
      this.send(response, request, call, 200, envelope({
        accessToken: pair.accessToken,
        refreshToken: pair.refreshToken,
      }))
      return
    }

    if (call.path === '/api/v1/calendar/reminders' && request.method === 'GET') {
      if (!accessOwner) {
        this.send(response, request, call, 401, { code: 40100, message: 'unauthorized' })
        return
      }
      const account = this.accounts.get(accessOwner.account)
      this.send(response, request, call, 200, envelope([{
        id: `${this.label}-${account.id}-reminder`,
        relatedObjectType: 'task',
        relatedObjectId: '11111111-1111-4111-8111-111111111111',
        title: `${account.displayName} 的提醒`,
        body: '',
        triggerReason: '',
        riskLevel: 'L1LowRiskAction',
        channels: ['AndroidNotification'],
        doNotDisturbStart: null,
        doNotDisturbEnd: null,
        scheduledAt: '2026-12-13T03:00:00.000Z',
        status: 'Dismissed',
        isMissed: false,
      }]))
      return
    }

    if (call.path.startsWith('/api/')) {
      this.send(response, request, call, 200, envelope([]))
      return
    }
    this.send(response, request, call, 404, { code: 40400, message: 'not found' })
  }
}

export function tokenOriginSummary(requests) {
  const summary = {
    access: { A: 0, B: 0, unknown: 0, absent: 0 },
    refresh: { A: 0, B: 0, unknown: 0, absent: 0 },
    login: { alpha: 0, beta: 0, absent: 0 },
  }
  for (const request of requests) {
    summary.access[request.accessServer] = (summary.access[request.accessServer] ?? 0) + 1
    summary.refresh[request.refreshServer] = (summary.refresh[request.refreshServer] ?? 0) + 1
    summary.login[request.loginAccount] = (summary.login[request.loginAccount] ?? 0) + 1
  }
  return summary
}

export function assertNoCrossServerTokens(requests, target) {
  const failures = []
  for (const request of requests) {
    if (request.server !== target) continue
    if (request.accessServer === 'unknown' || request.accessAccount === 'unknown' ||
        request.refreshServer === 'unknown' || request.refreshAccount === 'unknown') {
      failures.push({
        path: request.path,
        access: [request.accessServer, request.accessAccount],
        refresh: [request.refreshServer, request.refreshAccount],
        reason: 'unknown-token-origin',
      })
      continue
    }
    if (request.accessPresent && request.accessServer !== target) {
      failures.push({ path: request.path, access: request.accessServer, reason: 'access-cross-server' })
    }
    if (request.refreshPresent && request.refreshServer !== target) {
      failures.push({ path: request.path, refresh: request.refreshServer, reason: 'refresh-cross-server' })
    }
  }
  if (failures.length > 0) {
    throw new Error(`cross-server or unknown token origin: ${JSON.stringify(failures)}`)
  }
  return tokenOriginSummary(requests.filter((request) => request.server === target))
}

export async function startL09AuthServers() {
  const credentials = {
    alpha: runtimeSecret('l09-qa-password-alpha'),
    beta: runtimeSecret('l09-qa-password-beta'),
  }
  const definitions = {
    alpha: { id: 'alpha', username: 'l09-qa-alpha', displayName: 'L09 合成甲' },
    beta: { id: 'beta', username: 'l09-qa-beta', displayName: 'L09 合成乙' },
  }
  const registry = new TokenRegistry()
  const serverA = new L09SyntheticServer('A', registry)
  const serverB = new L09SyntheticServer('B', registry)
  for (const account of Object.values(definitions)) {
    serverA.addAccount({
      ...account,
      displayName: `${account.displayName}（A）`,
      password: credentials[account.id],
    })
    serverB.addAccount({
      ...account,
      displayName: `${account.displayName}（B）`,
      password: credentials[account.id],
    })
  }
  await serverA.start()
  await serverB.start()
  return {
    serverA,
    serverB,
    account(server, accountId) {
      const target = server === 'A' ? serverA : serverB
      return target.accounts.get(accountId)
    },
    issue(server, accountId) {
      const target = server === 'A' ? serverA : serverB
      return target.issue(accountId)
    },
    requests(server) {
      return (server === 'A' ? serverA : serverB).requests
    },
    secrets() {
      return new Set([...serverA.secrets, ...serverB.secrets, ...Object.values(credentials)])
    },
    async close() {
      await Promise.all([serverA.close(), serverB.close()])
    },
  }
}

function safeError(error, getSecrets) {
  const secrets = getSecrets()
  if (error instanceof AssertionError) {
    return {
      name: 'AssertionError',
      message: redact(error.message, secrets).slice(0, 300),
    }
  }
  return {
    name: error instanceof Error ? error.name : 'Error',
    message: redact(error instanceof Error ? error.message : String(error), secrets).slice(0, 300),
  }
}

function caseRecorder(cases, getSecrets, reset) {
  return async function runCase(id, action) {
    await reset?.()
    const startedAt = Date.now()
    try {
      const details = await action()
      cases.push({ id, status: 'PASS', details, ms: Date.now() - startedAt })
    } catch (error) {
      cases.push({
        id,
        status: 'FAIL',
        ms: Date.now() - startedAt,
        error: safeError(error, getSecrets),
      })
    }
  }
}

function findChromium(chromium) {
  const candidates = [chromium.executablePath(), '/usr/bin/google-chrome', '/usr/bin/chromium']
  return candidates.find((candidate) => candidate && existsSync(candidate)) ?? null
}

function seedScriptData(base, access, refresh) {
  return { baseKey, accessKey, refreshKey, base, access, refresh }
}

async function seedContext(context, pair, base) {
  await context.addInitScript((data) => {
    if (localStorage.getItem(data.baseKey)) return
    localStorage.setItem(data.baseKey, data.base)
    localStorage.setItem(data.accessKey, data.access)
    localStorage.setItem(data.refreshKey, data.refresh)
  }, seedScriptData(base, pair.accessToken, pair.refreshToken))
}

async function signIn(page, account) {
  await page.getByLabel('用户名或邮箱').fill(account.username)
  await page.getByLabel('密码', { exact: true }).fill(account.password)
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForURL((url) => new URL(url).pathname !== '/login', { timeout: 20_000 })
}

async function waitForIdentity(page, displayName) {
  await page.getByText(displayName, { exact: true }).first().waitFor({ timeout: 20_000 })
}

async function switchServer(page, serverOrigin) {
  await page.goto('/settings/server')
  const address = page.getByLabel('API 地址', { exact: true })
  await address.fill(serverOrigin)
  await page.getByRole('button', { name: '保存并重新登录', exact: true }).click()
  await page.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor({ timeout: 20_000 })
}

async function waitUntil(predicate, timeout = 20_000, interval = 25) {
  const deadline = Date.now() + timeout
  while (Date.now() < deadline) {
    if (predicate()) return
    await new Promise((resolveWait) => setTimeout(resolveWait, interval))
  }
  throw new Error('waitUntil timeout')
}

async function collectPageEvidence(page) {
  return page.evaluate(() => {
    const values = [document.body?.innerText ?? '']
    for (const input of document.querySelectorAll('input,textarea,select')) {
      values.push(String(input.value ?? ''))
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

async function writeScreenshotGate(page, path, getSecrets) {
  const evidence = await collectPageEvidence(page)
  assertNoSecrets(evidence, getSecrets(), `screenshot:${basename(path)}`)
  await page.screenshot({ path, animations: 'disabled' })
  return evidence
}

function writeReportFile(reportPath, report, getSecrets) {
  const text = JSON.stringify(report, null, 2)
  assertNoSecrets(text, getSecrets(), 'report')
  writeFileSync(reportPath, text)
}

async function captureConsole(message, sink) {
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
  sink.push(parts.join(' '))
}

export async function runL09Acceptance({ webBase, outputDir, browser } = {}) {
  const out = outputDir ?? resolve(process.env.PIM_QA_REPORT_DIR ?? '/tmp/pim-l09-auth-session')
  mkdirSync(out, { recursive: true })
  const harness = await startL09AuthServers()
  const getSecrets = () => harness.secrets()
  activeSecrets = getSecrets
  const cases = []
  const consoleTexts = []
  const consoleQueue = []
  const domTexts = []
  const runCase = caseRecorder(cases, getSecrets, () => {
    harness.serverA.requests.length = 0
    harness.serverB.requests.length = 0
  })
  let ownedBrowser = null
  let localBrowser = browser
  const flushConsole = async () => {
    await Promise.all(consoleQueue.splice(0))
  }
  const screenshot = async (page, name) => {
    await flushConsole()
    assertNoSecrets(consoleTexts.join('\n'), getSecrets(), `console before screenshot:${name}`)
    const path = resolve(out, `${name}.png`)
    const evidence = await writeScreenshotGate(page, path, getSecrets)
    domTexts.push(evidence)
    return path
  }
  try {
    if (!webBase) {
      throw new Error('PIM_QA_WEB_BASE 未挂载：没有可执行的已构建 Web 入口')
    }
    if (!localBrowser) {
      const { chromium } = requireFromClient('playwright')
      const executablePath = findChromium(chromium)
      if (!executablePath) throw new Error('Chromium/Chrome 不可执行：宿主阻断真实浏览器')
      ownedBrowser = await chromium.launch({ executablePath })
      localBrowser = ownedBrowser
    }
    const baseUrl = webBase.replace(/\/+$/, '')
    const contextFor = async (pair = null, serverOrigin = null) => {
      const context = await localBrowser.newContext({
        baseURL: baseUrl,
        serviceWorkers: 'block',
        viewport: { width: 1280, height: 800 },
        reducedMotion: 'reduce',
      })
      context.on('page', (page) => {
        page.on('console', (message) => {
          consoleQueue.push(captureConsole(message, consoleTexts))
        })
        page.on('pageerror', (error) => { consoleTexts.push(`pageerror ${error.message}`) })
      })
      if (pair && serverOrigin) await seedContext(context, pair, serverOrigin)
      return context
    }

    await runCase('valid-session-only-me', async () => {
      const pair = harness.issue('A', 'alpha')
      const context = await contextFor(pair, harness.serverA.origin)
      const page = await context.newPage()
      try {
        await page.goto('/settings')
        await waitForIdentity(page, harness.account('A', 'alpha').displayName)
        const me = harness.requests('A').filter((request) =>
          request.path === '/api/v1/auth/me' && request.accessAccount === 'alpha' &&
          request.accessServer === 'A' && request.status === 200)
        assert.equal(me.length, 1)
        assert.equal(harness.requests('A').some((request) => request.path === '/api/v1/auth/login'), false)
        assert.equal(harness.requests('A').some((request) => request.path === '/api/v1/auth/refresh'), false)
        const origins = assertNoCrossServerTokens(harness.requests('A'), 'A')
        return { meCount: me.length, loginCount: 0, refreshCount: 0, origins,
          screenshot: await screenshot(page, 'valid-session') }
      } finally {
        await context.close()
      }
    })

    await runCase('401-clears-current-server', async () => {
      const pair = harness.issue('A', 'alpha')
      harness.serverA.revoke(pair)
      const context = await contextFor(pair, harness.serverA.origin)
      const page = await context.newPage()
      try {
        await page.goto('/settings')
        await page.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor({ timeout: 20_000 })
        const session = await page.evaluate(() => ({
          access: localStorage.getItem('pim.accessToken'),
          refresh: localStorage.getItem('pim.refreshToken'),
          base: localStorage.getItem('pim.apiBase'),
        }))
        assert.equal(session.access, null)
        assert.equal(session.refresh, null)
        assert.equal(session.base, harness.serverA.origin)
        const refresh = harness.requests('A').filter((request) =>
          request.path === '/api/v1/auth/refresh')
        assert.ok(refresh.some((request) =>
          request.refreshServer === 'A' && request.refreshAccount === 'alpha' && request.status === 401))
        const origins = assertNoCrossServerTokens(harness.requests('A'), 'A')
        return { tokensCleared: true, basePreserved: true, origins,
          screenshot: await screenshot(page, 'login-401') }
      } finally {
        await context.close()
      }
    })

    await runCase('503-retryable-boot-error', async () => {
      const pair = harness.issue('A', 'alpha')
      harness.serverA.setMeBehavior('alpha', ['503'])
      const context = await contextFor(pair, harness.serverA.origin)
      const page = await context.newPage()
      try {
        await page.goto('/settings')
        await page.getByText('会话恢复失败', { exact: true }).waitFor({ timeout: 20_000 })
        assert.equal(await page.getByRole('heading', { name: '登录 PIM', exact: true }).count(), 0)
        assert.equal(await page.evaluate(() => Boolean(localStorage.getItem('pim.accessToken'))), true)
        assert.equal(harness.requests('A').filter((request) =>
          request.path === '/api/v1/auth/me' && request.status === 503).length, 1)
        await page.getByRole('button', { name: '重试', exact: true }).click()
        await waitForIdentity(page, harness.account('A', 'alpha').displayName)
        assert.equal(harness.requests('A').filter((request) =>
          request.path === '/api/v1/auth/me' && request.status === 200).length, 1)
        const origins = assertNoCrossServerTokens(harness.requests('A'), 'A')
        return { retryRecovered: true, origins, screenshot: await screenshot(page, '503-retry') }
      } finally {
        harness.serverA.setMeBehavior('alpha', [])
        await context.close()
      }
    })

    await runCase('network-retryable-boot-error', async () => {
      const pair = harness.issue('A', 'alpha')
      harness.serverA.setMeBehavior('alpha', Array.from({ length: 8 }, () => 'network'))
      const context = await contextFor(pair, harness.serverA.origin)
      const page = await context.newPage()
      try {
        await page.goto('/settings')
        await page.getByText('会话恢复失败', { exact: true }).waitFor({ timeout: 20_000 })
        assert.equal(await page.getByRole('heading', { name: '登录 PIM', exact: true }).count(), 0)
        assert.equal(await page.evaluate(() => Boolean(localStorage.getItem('pim.refreshToken'))), true)
        assert.ok(harness.requests('A').some((request) =>
          request.path === '/api/v1/auth/me' && request.status === 0))
        harness.serverA.setMeBehavior('alpha', [])
        await page.getByRole('button', { name: '重试', exact: true }).click()
        await waitForIdentity(page, harness.account('A', 'alpha').displayName)
        const origins = assertNoCrossServerTokens(harness.requests('A'), 'A')
        return { retryRecovered: true, origins, screenshot: await screenshot(page, 'network-retry') }
      } finally {
        harness.serverA.setMeBehavior('alpha', [])
        harness.serverA.releaseHolds()
        await context.close()
      }
    })

    await runCase('split-credential-writes-latch', async () => {
      const first = harness.issue('A', 'alpha')
      const context = await contextFor(first, harness.serverA.origin)
      const retained = await context.newPage()
      const peer = await context.newPage()
      let released = false
      let second = null
      try {
        await retained.goto('/settings')
        await waitForIdentity(retained, harness.account('A', 'alpha').displayName)
        await peer.goto('/settings')
        await waitForIdentity(peer, harness.account('A', 'alpha').displayName)
        second = harness.issue('A', 'beta')
        await peer.evaluate((data) => {
          localStorage.setItem(data.accessKey, data.access)
        }, { accessKey, access: second.accessToken })
        await new Promise((resolveWait) => setTimeout(resolveWait, 150))
        assert.equal(harness.requests('A').filter((request) =>
          request.path === '/api/v1/auth/me' && request.accessAccount === 'beta').length, 0)
        await peer.evaluate((data) => {
          localStorage.setItem(data.refreshKey, data.refresh)
        }, { refreshKey, refresh: second.refreshToken })
        released = true
        await waitForIdentity(retained, harness.account('A', 'beta').displayName)
        const me = harness.requests('A').filter((request) =>
          request.path === '/api/v1/auth/me' && request.accessAccount === 'beta' && request.status === 200)
        assert.equal(me.length, 1)
        assert.equal(me[0].accessServer, 'A')
        assert.equal(await retained.evaluate((data) =>
          localStorage.getItem(data.accessKey) === data.access &&
          localStorage.getItem(data.refreshKey) === data.refresh,
        { accessKey, refreshKey, access: second.accessToken, refresh: second.refreshToken }), true)
        const origins = assertNoCrossServerTokens(harness.requests('A'), 'A')
        return { earlyMeCount: 0, betaMeCount: me.length, origins,
          screenshot: await screenshot(retained, 'split-writes') }
      } finally {
        if (!released && second) {
          await peer.evaluate((data) => {
            localStorage.setItem(data.refreshKey, data.refresh)
          }, { refreshKey, refresh: second.refreshToken }).catch(() => undefined)
        }
        await context.close()
      }
    })

    await runCase('server-switch-masks-and-ignores-late-me', async () => {
      const first = harness.issue('A', 'alpha')
      const context = await contextFor(first, harness.serverA.origin)
      const retained = await context.newPage()
      const peer = await context.newPage()
      try {
        await retained.goto('/settings')
        await waitForIdentity(retained, harness.account('A', 'alpha').displayName)
        await peer.goto('/settings')
        await waitForIdentity(peer, harness.account('A', 'alpha').displayName)

        const rotated = harness.issue('A', 'alpha')
        harness.serverA.setMeBehavior('alpha', ['hold'])
        await peer.evaluate((data) => {
          localStorage.setItem(data.accessKey, data.access)
          localStorage.setItem(data.refreshKey, data.refresh)
        }, { accessKey, refreshKey, access: rotated.accessToken, refresh: rotated.refreshToken })
        await waitUntil(() => harness.serverA.pendingHolds() >= 1)
        await retained.getByRole('dialog', { name: '正在确认登录身份', exact: true })
          .waitFor({ timeout: 20_000 })

        const beforeLate = harness.requests('A').filter((request) =>
          request.path === '/api/v1/auth/me' && request.accessAccount === 'alpha' &&
          request.status === 200).length
        await peer.goto('/settings/server')
        const address = peer.getByLabel('API 地址', { exact: true })
        await address.fill(harness.serverB.origin)
        await peer.getByRole('button', { name: '保存并重新登录', exact: true }).click()
        await retained.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor({ timeout: 20_000 })
        assert.equal(await retained.getByRole('dialog', { name: '正在确认登录身份', exact: true }).count(), 0)

        harness.serverA.releaseHolds()
        await waitUntil(() => harness.requests('A').filter((request) =>
          request.path === '/api/v1/auth/me' && request.accessAccount === 'alpha' &&
          request.status === 200).length > beforeLate)
        assert.equal(await retained.getByText(harness.account('A', 'alpha').displayName, { exact: true }).count(), 0)
        assertNoCrossServerTokens(harness.requests('B'), 'B')

        await signIn(retained, harness.account('B', 'beta'))
        await waitForIdentity(retained, harness.account('B', 'beta').displayName)
        await waitForIdentity(peer, harness.account('B', 'beta').displayName)
        assert.equal(harness.requests('B').filter((request) =>
          request.path === '/api/v1/auth/me' && request.accessAccount === 'beta' &&
          request.status === 200).length, 1)
        assert.equal(await retained.evaluate(() => localStorage.getItem('pim.apiBase')), harness.serverB.origin)
        const origins = assertNoCrossServerTokens(harness.requests('B'), 'B')
        return { lateMeIgnored: true, newServerIdentity: true, origins,
          screenshot: await screenshot(retained, 'server-switch-b') }
      } finally {
        harness.serverA.setMeBehavior('alpha', [])
        harness.serverA.releaseHolds()
        await context.close()
      }
    })

    await runCase('ab-servers-switch-back', async () => {
      const first = harness.issue('A', 'alpha')
      const context = await contextFor(first, harness.serverA.origin)
      const page = await context.newPage()
      try {
        await page.goto('/settings')
        await waitForIdentity(page, harness.account('A', 'alpha').displayName)
        await switchServer(page, harness.serverB.origin)
        await signIn(page, harness.account('B', 'beta'))
        await waitForIdentity(page, harness.account('B', 'beta').displayName)
        assert.equal(await page.getByText(harness.account('A', 'alpha').displayName, { exact: true }).count(), 0)
        assertNoCrossServerTokens(harness.requests('B'), 'B')
        await switchServer(page, harness.serverA.origin)
        await signIn(page, harness.account('A', 'alpha'))
        await waitForIdentity(page, harness.account('A', 'alpha').displayName)
        assert.equal(await page.getByText(harness.account('B', 'beta').displayName, { exact: true }).count(), 0)
        assertNoCrossServerTokens(harness.requests('A'), 'A')
        assert.equal(harness.requests('B').filter((request) =>
          request.path === '/api/v1/auth/login' && request.loginAccount === 'beta').length, 1)
        assert.equal(harness.requests('A').filter((request) =>
          request.path === '/api/v1/auth/login' && request.loginAccount === 'alpha').length, 1)
        return { ownIdentityA: true, ownIdentityB: true,
          origins: tokenOriginSummary(harness.requests('A')),
          screenshot: await screenshot(page, 'ab-switch-back') }
      } finally {
        await context.close()
      }
    })

    await runCase('logout-preserves-independent-session', async () => {
      const pairA = harness.issue('A', 'alpha')
      const pairB = harness.issue('B', 'beta')
      const contextA = await contextFor(pairA, harness.serverA.origin)
      const contextB = await contextFor(pairB, harness.serverB.origin)
      const pageA = await contextA.newPage()
      const pageB = await contextB.newPage()
      try {
        await pageA.goto('/settings')
        await waitForIdentity(pageA, harness.account('A', 'alpha').displayName)
        await pageB.goto('/settings')
        await waitForIdentity(pageB, harness.account('B', 'beta').displayName)
        await pageA.evaluate((key) => {
          localStorage.setItem(key, 'other-server-draft')
        }, draftKey)

        await pageA.locator('button[title^="退出登录"]:visible').click()
        await pageA.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor({ timeout: 20_000 })
        const session = await pageA.evaluate((key) => ({
          access: localStorage.getItem('pim.accessToken'),
          refresh: localStorage.getItem('pim.refreshToken'),
          base: localStorage.getItem('pim.apiBase'),
          draft: localStorage.getItem(key),
        }), draftKey)
        assert.equal(session.access, null)
        assert.equal(session.refresh, null)
        assert.equal(session.base, harness.serverA.origin)
        assert.equal(session.draft, 'other-server-draft')
        await waitForIdentity(pageB, harness.account('B', 'beta').displayName)

        await pageA.evaluate((origin) => {
          localStorage.setItem('pim.apiBase', origin)
        }, harness.serverB.origin)
        await pageA.goto('/settings')
        await signIn(pageA, harness.account('B', 'beta'))
        await waitForIdentity(pageA, harness.account('B', 'beta').displayName)
        assertNoCrossServerTokens(harness.requests('B'), 'B')
        assert.equal(harness.requests('A').some((request) =>
          request.path === '/api/v1/auth/logout'), false)
        return { currentBindingOnly: true, independentSession: true,
          screenshot: await screenshot(pageA, 'logout-independent') }
      } finally {
        await contextA.close()
        await contextB.close()
      }
    })

    await runCase('cold-start-no-credentials', async () => {
      const beforeA = harness.requests('A').filter((request) =>
        request.path === '/api/v1/auth/me').length
      const beforeB = harness.requests('B').filter((request) =>
        request.path === '/api/v1/auth/me').length
      const context = await contextFor()
      await context.addInitScript((data) => {
        localStorage.setItem(data.baseKey, data.base)
      }, { baseKey, base: harness.serverA.origin })
      const page = await context.newPage()
      try {
        await page.goto('/settings')
        await page.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor({ timeout: 20_000 })
        assert.equal(harness.requests('A').filter((request) =>
          request.path === '/api/v1/auth/me').length, beforeA)
        assert.equal(harness.requests('B').filter((request) =>
          request.path === '/api/v1/auth/me').length, beforeB)
        assert.equal(await page.getByText('会话恢复失败', { exact: true }).count(), 0)
        return { coldStartLogin: true, meCalls: 0,
          screenshot: await screenshot(page, 'cold-start') }
      } finally {
        await context.close()
      }
    })

    await flushConsole()
    const allRequests = [...harness.requests('A'), ...harness.requests('B')]
    const reportText = JSON.stringify({ cases, allRequests }, null, 2)
    const currentSecrets = getSecrets()
    const secretHits = {
      console: findSecret(consoleTexts.join('\n'), currentSecrets) ? 1 : 0,
      report: findSecret(reportText, currentSecrets) ? 1 : 0,
      dom: findSecret(domTexts.join('\n'), currentSecrets) ? 1 : 0,
    }
    const redactionFailed = Object.values(secretHits).some((count) => count !== 0)
    if (redactionFailed) throw new Error('secret detected; report and screenshots blocked')
    const report = {
      boundary: '真实 Chromium + 两个本地一次性合成 HTTP API；不连接生产、pim_test、真实 pim-api 或外部服务。',
      head: process.env.GITHUB_SHA || process.env.PIM_QA_HEAD || null,
      webBase: baseUrl,
      apiOrigins: [harness.serverA.origin, harness.serverB.origin],
      startedAt: new Date().toISOString(),
      cases,
      origins: tokenOriginSummary(allRequests),
      secretHits,
      passed: cases.filter((entry) => entry.status === 'PASS').length,
      failed: cases.filter((entry) => entry.status === 'FAIL').length,
      redactionFailed,
    }
    const reportPath = resolve(out, 'report.json')
    writeReportFile(reportPath, report, getSecrets)
    return { report, reportPath, secrets: secretHits }
  } finally {
    await Promise.all(consoleQueue.splice(0))
    await ownedBrowser?.close().catch(() => undefined)
    await harness.close()
  }
}

async function selfTest() {
  const secret = runtimeSecret('l09-selftest')
  const text = redact(JSON.stringify({ note: secret, token: secret }), new Set([secret]))
  if (text.includes(secret) || !text.includes('[redacted]')) {
    console.error('::error::L09 浏览器输出脱敏自检失败')
    process.exit(1)
  }

  const issued = new Set()
  const liveSecrets = () => new Set(issued)
  const beforeIssue = liveSecrets()
  const runtime = runtimeSecret('l09-selftest-runtime')
  issued.add(runtime)
  if (redact(runtime, beforeIssue).includes('[redacted]')) {
    console.error('::error::L09 运行时 token 快照自检失败')
    process.exit(1)
  }
  let runtimeBlocked = false
  try {
    assertNoSecrets(runtime, liveSecrets(), 'runtime-token')
  } catch {
    runtimeBlocked = true
  }
  if (!runtimeBlocked) {
    console.error('::error::L09 运行时 token 门禁自检失败')
    process.exit(1)
  }

  const dir = mkdtempSync(join(tmpdir(), 'l09-selftest-'))
  const leakedReport = resolve(dir, 'leak-report.json')
  let reportBlocked = false
  try {
    writeReportFile(leakedReport, { leak: runtime }, liveSecrets)
  } catch {
    reportBlocked = true
  }
  let screenshotCalled = false
  let screenshotBlocked = false
  const fakePage = {
    evaluate: async () => runtime,
    screenshot: async () => { screenshotCalled = true },
  }
  try {
    await writeScreenshotGate(fakePage, resolve(dir, 'leak.png'), liveSecrets)
  } catch {
    screenshotBlocked = true
  }
  const artifactsBlocked = reportBlocked && screenshotBlocked && !screenshotCalled &&
    !existsSync(leakedReport) && !existsSync(resolve(dir, 'leak.png'))
  rmSync(dir, { recursive: true, force: true })
  if (!artifactsBlocked) {
    console.error('::error::L09 失败路径报告/截图写入前门禁自检失败')
    process.exit(1)
  }
  console.log('status=clean selfTest=l09-browser-output runtimeToken=blocked artifacts=blocked')
}

const invokedDirectly = process.argv[1] &&
  pathToFileURL(resolve(process.argv[1])).href === import.meta.url

if (invokedDirectly) {
  if (process.env.PIM_QA_SAFE_OUTPUT_SELF_TEST === '1') {
    await selfTest()
    process.exit(0)
  }
  const webBase = process.env.PIM_QA_WEB_BASE?.trim()
  if (!webBase) {
    console.error('BLOCKED: 缺少 PIM_QA_WEB_BASE（没有已构建 Web 入口；未启动浏览器）')
    process.exit(2)
  }
  try {
    const { report, reportPath } = await runL09Acceptance({
      webBase,
      outputDir: process.env.PIM_QA_REPORT_DIR,
    })
    console.log(`report=${reportPath}`)
    console.log(`result=${report.failed === 0 ? 'PASS' : 'FAIL'} passed=${report.passed} failed=${report.failed}`)
    for (const entry of report.cases) {
      console.log(`case=${entry.id} status=${entry.status}`)
    }
    process.exit(report.failed === 0 ? 0 : 1)
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error)
    console.error(`BLOCKED: ${redact(message, activeSecrets())}`)
    process.exit(2)
  }
}
