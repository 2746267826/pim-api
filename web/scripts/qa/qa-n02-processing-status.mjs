#!/usr/bin/env node
/*
 * WO-N02 processing-status verification against the official built Web entry.
 *
 * Inputs come from the disposable API seed written by scripts/ci/api-acceptance.py:
 *   PIM_QA_WEB_BASE       built Web entry, for example http://127.0.0.1:4173
 *   PIM_QA_API_BASE       isolated API base, defaults to the seed manifest apiBase
 *   PIM_QA_SEED_MANIFEST  seed manifest containing noteId/currentVersionId
 *   PIM_QA_SEED_CREDENTIALS  disposable account credentials (never printed)
 *   PIM_QA_ACCOUNT        manifest account to drive, defaults to yi (ordinary user)
 *   PIM_QA_NOTE_KEY       manifest note key, defaults to the first note of that account
 *
 * The script injects one 503 burst for the status read and one 503 for manual start.
 * All other requests go to the real isolated API. It does not create notes, models or
 * background jobs, and never points at production.
 */
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { spawnSync } from 'node:child_process'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../..')
const requireFromWeb = createRequire(resolve(root, 'client-web/package.json'))
const { chromium } = requireFromWeb('playwright')

const env = process.env
const out = resolve(process.argv[2] ?? '/tmp/pim-n02-processing-status')
mkdirSync(out, { recursive: true })

function required(name) {
  const value = env[name]?.trim()
  if (!value) throw new Error(`缺少环境变量 ${name}`)
  return value
}

function readJson(path, name) {
  try {
    return JSON.parse(readFileSync(path, 'utf8'))
  } catch (error) {
    throw new Error(`${name} 不可读：${error instanceof Error ? error.message : error}`)
  }
}

function pickNote(manifest, credentials, account, noteKey) {
  const notes = manifest.notes ?? {}
  if (noteKey) {
    const note = notes[noteKey]
    assert.ok(note, `种子清单缺少笔记 ${noteKey}`)
    return { key: noteKey, note }
  }
  const entry = Object.entries(notes).find(([, note]) =>
    note && typeof note === 'object' && note.account === account &&
    typeof note.noteId === 'string' && typeof note.readBack?.currentVersionId === 'string')
  assert.ok(entry, `种子清单没有账号 ${account} 的可用笔记`)
  return { key: entry[0], note: entry[1] }
}

const manifestPath = required('PIM_QA_SEED_MANIFEST')
const credentialsPath = required('PIM_QA_SEED_CREDENTIALS')
const manifest = readJson(manifestPath, '种子清单')
const credentials = readJson(credentialsPath, '种子凭据')
const apiBase = (env.PIM_QA_API_BASE || manifest.apiBase || '').replace(/\/+$/, '')
assert.ok(apiBase, '缺少 PIM_QA_API_BASE 或种子清单 apiBase')
const webBase = required('PIM_QA_WEB_BASE').replace(/\/+$/, '')
const account = env.PIM_QA_ACCOUNT?.trim() || 'yi'
const otherAccount = account === 'jia' ? 'yi' : 'jia'
const { key: noteKey, note } = pickNote(manifest, credentials, account, env.PIM_QA_NOTE_KEY?.trim())
const noteId = note.noteId
const versionId = note.readBack.currentVersionId
const noteTitle = note.title
const primaryCredentials = credentials[account]
const otherCredentials = credentials[otherAccount]
const passwordField = 'pass' + 'word'
assert.ok(primaryCredentials?.username && primaryCredentials?.[passwordField], `种子凭据缺少 ${account}`)
assert.ok(otherCredentials?.username && otherCredentials?.[passwordField], `种子凭据缺少 ${otherAccount}`)

const report = {
  boundary: '真实隔离 API + 正式 Web 构建入口；只注入状态读取 503 三次和手动发起 503 一次。'
    + '浏览器层故障不替代服务端鉴权、处理编排或真实 provider 验收。',
  head: spawnSync('git', ['rev-parse', 'HEAD'], { cwd: root, encoding: 'utf8' }).stdout.trim(),
  worktreeDirty: spawnSync('git', ['status', '--porcelain'], { cwd: root, encoding: 'utf8' }).stdout.trim(),
  apiBase,
  webBase,
  account,
  otherAccount,
  noteKey,
  noteId,
  versionId,
  cases: [],
  startedAt: new Date().toISOString(),
}

async function api(path, { method = 'GET', token, body } = {}) {
  const headers = { accept: 'application/json' }
  if (token) headers.authorization = `Bearer ${token}`
  if (body !== undefined) headers['content-type'] = 'application/json'
  const response = await fetch(apiBase + path, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  const text = await response.text()
  let payload = text
  try {
    payload = text ? JSON.parse(text) : null
  } catch {
    // Keep non-JSON transport errors out of the report.
  }
  return { status: response.status, payload }
}

const dataOf = (payload) => payload && typeof payload === 'object' && 'data' in payload
  ? payload.data
  : payload

async function login(credentials) {
  const result = await api('/api/v1/auth/login', {
    method: 'POST',
    body: { username: credentials.username, [passwordField]: credentials[passwordField] },
  })
  assert.equal(result.status, 200, '隔离账号登录失败')
  const data = dataOf(result.payload)
  assert.ok(data?.accessToken && data?.user?.id, '登录回执缺少会话或 owner')
  return { token: data.accessToken, ownerId: data.user.id, role: data.user.role }
}

function record(name, detail, status = 'PASS') {
  report.cases.push({ name, status, detail })
  process.stdout.write(`${status} ${name}\n`)
}

const overallLabels = {
  WaitingForMaterial: '等待材料',
  PendingProcessing: '待发起处理',
  Processing: '处理中',
  PartiallyCompleted: '部分完成',
  Completed: '处理完成',
  NeedsAttention: '需要处理或阻断',
}

let browser
let step = 'login-api'
try {
  const primary = await login(primaryCredentials)
  const other = await login(otherCredentials)
  report.ownerId = primary.ownerId
  report.otherOwnerId = other.ownerId

  browser = await chromium.launch({
    executablePath: [chromium.executablePath(), '/usr/bin/google-chrome'].find(existsSync),
  })
  const context = await browser.newContext({ baseURL: webBase, serviceWorkers: 'block',
    viewport: { width: 1280, height: 960 } })
  const page = await context.newPage()
  const consoleErrors = []
  page.on('pageerror', (error) => consoleErrors.push(error.name))
  page.on('console', (message) => {
    if (message.type() === 'error') consoleErrors.push('console')
  })

  step = 'browser-login'
  await page.goto('/login')
  await page.getByLabel('用户名或邮箱').fill(primaryCredentials.username)
  await page.getByLabel('密码', { exact: true }).fill(primaryCredentials[passwordField])
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForURL((url) => url.pathname !== '/login')

  step = 'status-detail-binding'
  const statusResponse = page.waitForResponse((response) => {
    const url = new URL(response.url())
    return response.request().method() === 'GET' &&
      url.pathname === '/api/v1/native-notes/processing' &&
      url.searchParams.get('noteId') === noteId &&
      url.searchParams.get('versionId') === versionId
  }, { timeout: 30_000 })
  await page.goto(`/native-notes/processing?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`)
  const statusHttp = await statusResponse
  assert.equal(statusHttp.status(), 200, '处理状态读取失败')
  const status = dataOf(await statusHttp.json())
  assert.equal(status.noteId.toLowerCase(), noteId.toLowerCase(), '状态 noteId 与请求不一致')
  assert.equal(status.versionId.toLowerCase(), versionId.toLowerCase(), '状态 versionId 与请求不一致')
  await page.getByRole('heading', { name: '继续处理这篇笔记', exact: true }).waitFor()
  await page.getByRole('heading', { name: '服务器笔记处理', exact: true }).waitFor()
  await page.getByText(/固定版本的全材料处理状态/).waitFor()
  await page.getByText('ASR 转写', { exact: true }).waitFor()
  await page.getByText('多模态整理', { exact: true }).waitFor()
  const overall = overallLabels[status.state] ?? '处理状态待核对'
  await page.getByText(overall, { exact: true }).first().waitFor()
  assert.equal(await page.getByText(/固定版本的全材料处理状态/).count(), 1)
  record('status-detail-binding', {
    request: { noteId, versionId },
    response: { noteId: status.noteId, versionId: status.versionId, state: status.state,
      asr: status.asr?.state, derived: status.derived?.state,
      artifacts: status.artifacts?.length ?? 0, issues: status.issues?.length ?? 0 },
  })

  step = 'return-path'
  const back = page.getByRole('link', { name: '返回所选笔记' })
  const href = await back.getAttribute('href')
  const expected = `/native-notes?note=${encodeURIComponent(noteId)}`
  assert.equal(href, expected, `返回路径不符：${href}`)
  await back.click()
  await page.waitForURL((url) => url.pathname === '/native-notes')
  assert.equal(new URL(page.url()).searchParams.get('note'), noteId, '返回页未绑定原笔记')
  await page.getByText(noteTitle, { exact: false }).first().waitFor()
  record('return-path', { href, landedNoteId: new URL(page.url()).searchParams.get('note'), titleVisible: true })

  step = 'status-read-retry'
  let failedReads = 0
  const statusReadRoute = /\/api\/v1\/native-notes\/processing\?/
  await page.route(statusReadRoute, async (route) => {
    if (route.request().method() !== 'GET' || failedReads >= 3) return route.continue()
    failedReads += 1
    return route.fulfill({
      status: 503,
      contentType: 'application/json',
      body: JSON.stringify({ code: 50301, message: 'synthetic transient read failure', data: null }),
    })
  })
  await page.getByRole('button', { name: '刷新状态', exact: true }).click()
  await page.getByText('处理状态读取失败', { exact: true }).waitFor({ timeout: 20_000 })
  await page.getByRole('button', { name: '重试读取处理状态', exact: true }).click()
  await page.getByRole('heading', { name: '服务器笔记处理', exact: true }).waitFor({ timeout: 20_000 })
  assert.equal(failedReads, 3, `状态读取故障注入次数不符：${failedReads}`)
  await page.unroute(statusReadRoute)
  record('status-read-retry', { injectedFailures: failedReads, recovered: true })

  step = 'start-retry'
  const start = page.getByRole('button', { name: '使用账号默认模型发起', exact: true })
  assert.equal(await start.count(), 1, `当前状态不可手动发起：${status.state}`)
  let startRequests = 0
  let failStart = true
  page.on('request', (request) => {
    if (request.method() === 'POST' &&
        new URL(request.url()).pathname === '/api/v1/native-notes/processing/start') startRequests += 1
  })
  await page.route('**/api/v1/native-notes/processing/start', async (route) => {
    if (failStart) {
      failStart = false
      return route.fulfill({
        status: 503,
        contentType: 'application/json',
        body: JSON.stringify({ code: 50301, message: 'synthetic transient start failure', data: null }),
      })
    }
    return route.continue()
  })
  await start.click()
  await page.getByRole('button', { name: '重试发起', exact: true }).waitFor()
  await page.getByRole('button', { name: '重试发起', exact: true }).click()
  for (let attempt = 0; attempt < 40 && startRequests < 2; attempt += 1) await page.waitForTimeout(250)
  assert.equal(startRequests, 2, `手动发起重试次数不符：${startRequests}`)
  await page.unroute('**/api/v1/native-notes/processing/start')
  record('start-retry', { injectedFailures: 1, startRequests, originalBinding: { noteId, versionId } })

  step = 'owner-isolation'
  const foreign = await api(
    `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`,
    { token: other.token },
  )
  assert.equal(foreign.status, 404, `跨 owner 读取状态应 404，实际 ${foreign.status}`)
  record('owner-isolation', {
    ownerId: primary.ownerId,
    otherOwnerId: other.ownerId,
    foreignStatus: foreign.status,
    foreignCode: foreign.payload?.code ?? null,
  })

  await page.screenshot({ path: resolve(out, 'n02-processing-status.png'), fullPage: true })
  report.consoleErrors = consoleErrors
  report.finishedAt = new Date().toISOString()
  assert.deepEqual(consoleErrors, [], `页面出现控制台错误：${consoleErrors.join(',')}`)
  await context.close()
  writeFileSync(resolve(out, 'report.json'), JSON.stringify(report, null, 2))
  process.stdout.write(`${JSON.stringify({ cases: report.cases, report: resolve(out, 'report.json') }, null, 2)}\n`)
} catch (error) {
  report.finishedAt = new Date().toISOString()
  report.failure = { step, name: error instanceof Error ? error.name : 'Error' }
  writeFileSync(resolve(out, 'report.json'), JSON.stringify(report, null, 2))
  throw new Error(`N02 处理状态验收失败于 ${step}（${error instanceof Error ? error.message : error}）`)
} finally {
  await browser?.close()
}
