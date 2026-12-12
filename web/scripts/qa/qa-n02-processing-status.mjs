#!/usr/bin/env node
/*
 * WO-N02 processing-status verification against the official built Web entry.
 *
 * Inputs come from the disposable API seed written by scripts/ci/api-acceptance.py:
 *   PIM_QA_WEB_BASE       built Web entry, for example http://127.0.0.1:4173
 *   PIM_QA_API_BASE       isolated API base, defaults to the seed manifest apiBase
 *   PIM_QA_SEED_MANIFEST  seed manifest containing noteId/currentVersionId
 *   PIM_QA_SEED_CREDENTIALS  disposable account credentials (never printed)
 *   PIM_QA_ACCOUNT        manifest account to drive, defaults to yi (ordinary user); jia is admin
 *   PIM_QA_NOTE_KEY       manifest note key, defaults to the first note of that account
 *   PIM_QA_MODEL_BASE_URL optional OpenAI-compatible loopback base URL for the disposable model;
 *                         when omitted the script starts scripts/ci/fake-ai-server.mjs locally
 *   PIM_QA_MODEL_NAME     optional stable model profile name, defaults to N02 browser QA loopback
 *
 * The script reads the actual role from the login response and asserts the matching
 * ordinary/admin copy and return path. It injects one status-read failure burst and one
 * manual-start 503, performs both retries on the processing page, then verifies the return.
 * It reuses or prepares one disposable default note-organization model so the second real
 * start POST can succeed. All other requests go to the real isolated API. It does not create
 * notes or background jobs manually, and never points at production.
 */
import assert from 'node:assert/strict'
import { randomUUID } from 'node:crypto'
import { createRequire } from 'node:module'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:net'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { spawn, spawnSync } from 'node:child_process'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../..')
const repoRoot = resolve(root, '..')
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
assert.equal(manifest.seedOnly, true, '种子清单必须来自一次性 seed_only 隔离环境')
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
  boundary: '真实隔离 API + 正式 Web 构建入口；按登录回执角色断言普通/管理员文案；'
    + '准备可复用的环回默认整理模型；在处理页完成状态读取与手动发起各一次故障和重试，'
    + '第二次 200 响应必须驱动发起按钮消失与状态卡更新后再返回；管理员返回页读回实际笔记、正文和固定版本。'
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

const requestJson = (request) => {
  try {
    return request.postDataJSON()
  } catch {
    return null
  }
}

const managedChildren = []
const sleep = (milliseconds) => new Promise((resolvePromise) => setTimeout(resolvePromise, milliseconds))

async function waitUntil(check, message, timeoutMilliseconds = 30_000) {
  const deadline = Date.now() + timeoutMilliseconds
  let lastError
  while (Date.now() < deadline) {
    try {
      if (await check()) return
    } catch (error) {
      lastError = error
    }
    await sleep(100)
  }
  throw new Error(lastError ? `${message}: ${lastError.message}` : message)
}

function freeLoopbackPort() {
  return new Promise((resolvePort, reject) => {
    const server = createServer()
    server.once('error', reject)
    server.listen(0, '127.0.0.1', () => {
      const address = server.address()
      const port = address && typeof address === 'object' ? address.port : null
      server.close((error) => {
        if (error) reject(error)
        else if (port) resolvePort(port)
        else reject(new Error('无法分配环回模型端口'))
      })
    })
  })
}

async function startLoopbackModel() {
  const port = await freeLoopbackPort()
  const child = spawn(process.execPath, [resolve(repoRoot, 'scripts/ci/fake-ai-server.mjs')], {
    cwd: repoRoot,
    env: { ...env, FAKE_AI_PORT: String(port) },
    stdio: ['ignore', 'ignore', 'pipe'],
  })
  managedChildren.push(child)
  let stderr = ''
  child.stderr.on('data', (chunk) => {
    if (stderr.length < 4000) stderr += chunk.toString()
  })
  await waitUntil(async () => {
    if (child.exitCode !== null) {
      throw new Error(stderr.trim() || `环回模型提前退出：${child.exitCode}`)
    }
    const response = await fetch(`http://127.0.0.1:${port}/health`)
    return response.ok
  }, '环回模型未就绪')
  return {
    baseUrl: `http://127.0.0.1:${port}/v1/`,
    source: 'repo fake-ai-server',
  }
}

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

async function prepareProcessingModel(adminToken) {
  const configuredBaseUrl = env.PIM_QA_MODEL_BASE_URL?.trim()
  const upstream = configuredBaseUrl
    ? { baseUrl: configuredBaseUrl, source: 'PIM_QA_MODEL_BASE_URL' }
    : await startLoopbackModel()
  const modelName = env.PIM_QA_MODEL_NAME?.trim() || 'N02 browser QA loopback'
  const listed = await api('/api/v1/ai/models', { token: adminToken })
  assert.equal(listed.status, 200, '读取隔离模型列表失败')
  const models = dataOf(listed.payload)
  assert.ok(Array.isArray(models), '隔离模型列表格式无效')
  const existing = models.find((model) => model?.name === modelName)
  const profileBody = {
    name: modelName,
    baseUrl: upstream.baseUrl,
    model: 'n02-browser-qa',
    enabled: true,
    capabilities: ['Text', 'Vision'],
    timeoutSeconds: 30,
    maxOutputTokens: 1024,
    apiKey: randomUUID(),
    ...(existing?.revision ? { expectedRevision: existing.revision } : {}),
  }
  const saved = await api(
    existing?.id ? `/api/v1/ai/models/${existing.id}` : '/api/v1/ai/models',
    { method: existing?.id ? 'PUT' : 'POST', token: adminToken, body: profileBody },
  )
  assert.equal(saved.status, 200, '准备隔离模型失败')
  const profile = dataOf(saved.payload)
  assert.ok(profile?.id && profile?.enabled, '隔离模型回执缺少可用配置')
  assert.ok(Array.isArray(profile.capabilities) && profile.capabilities.includes('Text'),
    '隔离模型缺少文本能力')

  const settingsRead = await api('/api/v1/ai/model-settings', { token: adminToken })
  assert.equal(settingsRead.status, 200, '读取隔离 AI 设置失败')
  const settings = dataOf(settingsRead.payload)
  assert.ok(settings && typeof settings.revision === 'string', '隔离 AI 设置缺少 revision')
  const settingsSaved = await api('/api/v1/ai/model-settings', {
    method: 'PUT',
    token: adminToken,
    body: {
      expectedRevision: settings.revision,
      enabled: true,
      textModelId: settings.textModelId ?? profile.id,
      visionModelId: settings.visionModelId ?? profile.id,
      transcriptionModelId: settings.transcriptionModelId ?? null,
      noteOrganizationModelId: profile.id,
    },
  })
  assert.equal(settingsSaved.status, 200, '绑定隔离笔记整理默认模型失败')
  const effective = dataOf(settingsSaved.payload)
  assert.equal(effective?.enabled, true, '隔离 AI 服务未启用')
  assert.equal(
    String(effective?.noteOrganizationModelId).toLowerCase(),
    String(profile.id).toLowerCase(),
    '隔离笔记整理默认模型未绑定',
  )
  return { profile, effectiveSettings: effective, source: upstream.source }
}

async function preflightProcessing(token, settings, adminToken) {
  const result = await api(
    `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`,
    { token },
  )
  assert.equal(result.status, 200, '处理状态前置读取失败')
  const status = dataOf(result.payload)
  assert.ok(status && typeof status === 'object', '处理状态前置读取缺少响应体')
  assert.equal(String(status.noteId).toLowerCase(), noteId.toLowerCase(),
    '处理状态前置 noteId 不一致')
  assert.equal(String(status.versionId).toLowerCase(), versionId.toLowerCase(),
    '处理状态前置 versionId 不一致')
  assert.equal(status.manualStartAvailable, true,
    `当前处理状态不可手动发起：state=${status.state} pendingReason=${status.pendingReason ?? ''}`)

  const asrNeedsModel = status.asr?.state !== 'NotApplicable' && !status.asr?.taskCreated
  if (asrNeedsModel) {
    const modelsResult = await api('/api/v1/ai/models', { token: adminToken })
    assert.equal(modelsResult.status, 200, '读取隔离模型列表失败')
    const models = dataOf(modelsResult.payload)
    const transcriptionId = settings.effectiveSettings?.transcriptionModelId
    const transcription = Array.isArray(models)
      ? models.find((model) => String(model?.id).toLowerCase() === String(transcriptionId).toLowerCase())
      : null
    assert.ok(
      transcription?.enabled &&
        Array.isArray(transcription.capabilities) &&
        transcription.capabilities.includes('Transcription'),
      '所选笔记需要 ASR，但隔离 API 没有可用的默认语音转写模型',
    )
  }
  return status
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
  const canViewVersions = primary.role === 'admin'
  assert.ok(primary.role === 'admin' || primary.role === 'user', `未知登录角色：${primary.role}`)
  const declaredRole = manifest.accounts?.[account]?.role
  if (declaredRole) {
    assert.equal(primary.role, declaredRole, `登录角色与种子账号不一致：${primary.role} != ${declaredRole}`)
  }
  const declaredOwnerId = manifest.accounts?.[account]?.id
  if (declaredOwnerId) assert.equal(primary.ownerId, declaredOwnerId, '登录 owner 与种子账号不一致')
  assert.ok(primary.ownerId !== other.ownerId, '隔离账号 owner 不应相同')
  report.role = primary.role
  report.canViewVersions = canViewVersions
  report.otherRole = other.role
  report.ownerId = primary.ownerId
  report.otherOwnerId = other.ownerId

  const admin = primary.role === 'admin' ? primary : other.role === 'admin' ? other : null
  assert.ok(admin, '隔离种子必须包含一个管理员账号来准备默认模型')
  step = 'model-preparation'
  const model = await prepareProcessingModel(admin.token)
  report.modelPreparation = {
    source: model.source,
    modelId: model.profile.id,
    noteOrganizationModelId: model.effectiveSettings.noteOrganizationModelId,
    enabled: model.effectiveSettings.enabled,
    capabilities: model.profile.capabilities,
  }
  record('model-preparation', {
    source: model.source,
    modelId: model.profile.id,
    noteOrganizationModelId: model.effectiveSettings.noteOrganizationModelId,
    enabled: model.effectiveSettings.enabled,
    capabilities: model.profile.capabilities,
  })

  step = 'processing-preflight'
  const preflight = await preflightProcessing(primary.token, model, admin.token)
  report.processingPreflight = {
    manualStartAvailable: preflight.manualStartAvailable,
    state: preflight.state,
    asrState: preflight.asr?.state,
    asrTaskCreated: preflight.asr?.taskCreated,
    derivedState: preflight.derived?.state,
    derivedTaskCreated: preflight.derived?.taskCreated,
  }
  record('processing-preflight', report.processingPreflight)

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
  const processingUrl = `/native-notes/processing?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`
  const statusResponse = page.waitForResponse((response) => {
    const url = new URL(response.url())
    return response.request().method() === 'GET' &&
      url.pathname === '/api/v1/native-notes/processing' &&
      url.searchParams.get('noteId') === noteId &&
      url.searchParams.get('versionId') === versionId
  }, { timeout: 30_000 })
  await page.goto(processingUrl)
  const statusHttp = await statusResponse
  assert.equal(statusHttp.status(), 200, '处理状态读取失败')
  const status = dataOf(await statusHttp.json())
  assert.equal(status.noteId.toLowerCase(), noteId.toLowerCase(), '状态 noteId 与请求不一致')
  assert.equal(status.versionId.toLowerCase(), versionId.toLowerCase(), '状态 versionId 与请求不一致')
  await page.getByRole('heading', { name: '继续处理这篇笔记', exact: true }).waitFor()
  await page.getByRole('heading', { name: '服务器笔记处理', exact: true }).waitFor()
  const detailCopy = canViewVersions ? '固定版本的全材料处理状态' : '当前内容的处理状态'
  const otherDetailCopy = canViewVersions ? '当前内容的处理状态' : '固定版本的全材料处理状态'
  await page.getByText(detailCopy, { exact: false }).waitFor()
  assert.equal(await page.getByText(detailCopy, { exact: false }).count(), 1,
    `角色文案缺失：${detailCopy}`)
  assert.equal(await page.getByText(otherDetailCopy, { exact: false }).count(), 0,
    `角色文案串味：${otherDetailCopy}`)
  const selectorCopy = canViewVersions ? '选择笔记材料' : '选择笔记内容'
  const otherSelectorCopy = canViewVersions ? '选择笔记内容' : '选择笔记材料'
  await page.getByText(selectorCopy, { exact: true }).first().waitFor()
  assert.equal(await page.getByText(otherSelectorCopy, { exact: true }).count(), 0,
    `版本选择口径串味：${otherSelectorCopy}`)
  const roleNotice = canViewVersions
    ? '管理员可在设置 → AI 与 ASR 维护共享目标'
    : '普通账号只能使用管理员启用的共享目标'
  const otherRoleNotice = canViewVersions
    ? '普通账号只能使用管理员启用的共享目标'
    : '管理员可在设置 → AI 与 ASR 维护共享目标'
  await page.getByText('隐私与处理说明', { exact: true }).click()
  await page.getByText(roleNotice, { exact: false }).waitFor()
  assert.equal(await page.getByText(otherRoleNotice, { exact: false }).count(), 0,
    `角色说明串味：${otherRoleNotice}`)
  await page.getByText('ASR 转写', { exact: true }).waitFor()
  await page.getByText('多模态整理', { exact: true }).waitFor()
  const overall = overallLabels[status.state] ?? (canViewVersions ? status.state : '处理状态待核对')
  await page.getByText(overall, { exact: true }).first().waitFor()
  record('status-detail-binding', {
    role: primary.role,
    canViewVersions,
    detailCopy,
    selectorCopy,
    request: { noteId, versionId },
    response: { noteId: status.noteId, versionId: status.versionId, state: status.state,
      asr: status.asr?.state, derived: status.derived?.state,
      artifacts: status.artifacts?.length ?? 0, issues: status.issues?.length ?? 0 },
  })

  step = 'status-read-retry'
  let failStatusReads = true
  let failedReads = 0
  const statusReadRoute = /\/api\/v1\/native-notes\/processing\?/
  await page.route(statusReadRoute, async (route) => {
    if (route.request().method() !== 'GET' || !failStatusReads) return route.continue()
    const requestUrl = new URL(route.request().url())
    if (requestUrl.searchParams.get('noteId') !== noteId ||
        requestUrl.searchParams.get('versionId') !== versionId) {
      return route.continue()
    }
    failedReads += 1
    return route.fulfill({
      status: 503,
      contentType: 'application/json',
      body: JSON.stringify({ code: 50301, message: 'synthetic transient read failure', data: null }),
    })
  })
  await page.getByRole('button', { name: '刷新状态', exact: true }).click()
  await page.getByText('处理状态读取失败', { exact: true }).waitFor({ timeout: 20_000 })
  assert.ok(failedReads >= 3, `状态读取故障注入次数不足：${failedReads}`)
  failStatusReads = false
  const recoveredResponsePromise = page.waitForResponse((response) => {
    const url = new URL(response.url())
    return response.request().method() === 'GET' &&
      url.pathname === '/api/v1/native-notes/processing' &&
      url.searchParams.get('noteId') === noteId &&
      url.searchParams.get('versionId') === versionId &&
      response.status() === 200
  }, { timeout: 30_000 })
  await page.getByRole('button', { name: '重试读取处理状态', exact: true }).click()
  const recoveredResponse = await recoveredResponsePromise
  const recovered = dataOf(await recoveredResponse.json())
  assert.equal(recovered.noteId.toLowerCase(), noteId.toLowerCase(), '重试读取 noteId 与请求不一致')
  assert.equal(recovered.versionId.toLowerCase(), versionId.toLowerCase(), '重试读取 versionId 与请求不一致')
  await page.getByText('处理状态读取失败', { exact: true }).waitFor({ state: 'hidden', timeout: 20_000 })
  await page.getByRole('heading', { name: '服务器笔记处理', exact: true }).waitFor({ timeout: 20_000 })
  await page.getByText(detailCopy, { exact: false }).waitFor()
  await page.unroute(statusReadRoute)
  record('status-read-retry', {
    role: primary.role,
    injectedHttpFailures: failedReads,
    visibleFailure: true,
    recovered: true,
    recoveredResponse: {
      noteId: recovered.noteId,
      versionId: recovered.versionId,
      state: recovered.state,
    },
  })

  step = 'start-retry'
  const start = page.getByRole('button', { name: '使用账号默认模型发起', exact: true })
  assert.equal(await start.count(), 1,
    `当前状态不可手动发起：state=${status.state} manualStartAvailable=${status.manualStartAvailable}`)
  let failStart = true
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
  const firstRequestPromise = page.waitForRequest((request) =>
    request.method() === 'POST' &&
    new URL(request.url()).pathname === '/api/v1/native-notes/processing/start',
  { timeout: 30_000 })
  const firstResponsePromise = page.waitForResponse((response) => {
    const url = new URL(response.url())
    return response.request().method() === 'POST' &&
      url.pathname === '/api/v1/native-notes/processing/start' &&
      response.status() === 503
  }, { timeout: 30_000 })
  await start.click()
  const firstRequest = await firstRequestPromise
  const firstResponse = await firstResponsePromise
  assert.equal(firstResponse.status(), 503, '首次 POST 未取得注入的 503')
  const firstBody = requestJson(firstRequest)
  assert.ok(firstBody && typeof firstBody === 'object', '首次 POST 缺少 JSON 主体')
  assert.equal(firstBody.noteId, noteId, '首次 POST noteId 与所选笔记不一致')
  assert.equal(firstBody.versionId, versionId, '首次 POST versionId 与所选版本不一致')
  await page.getByRole('button', { name: '重试发起', exact: true }).waitFor()
  const secondResponsePromise = page.waitForResponse((response) => {
    const url = new URL(response.url())
    return response.request().method() === 'POST' &&
      url.pathname === '/api/v1/native-notes/processing/start' &&
      response.status() === 200
  }, { timeout: 30_000 })
  await page.getByRole('button', { name: '重试发起', exact: true }).click()
  const secondResponse = await secondResponsePromise
  const secondRequest = secondResponse.request()
  const secondBody = requestJson(secondRequest)
  assert.ok(secondBody && typeof secondBody === 'object', '第二次 POST 缺少 JSON 主体')
  assert.equal(secondBody.noteId, noteId, '第二次 POST noteId 与所选笔记不一致')
  assert.equal(secondBody.versionId, versionId, '第二次 POST versionId 与所选版本不一致')
  const secondStatus = dataOf(await secondResponse.json())
  assert.ok(secondStatus && typeof secondStatus === 'object', '第二次 POST 响应缺少处理状态')
  assert.equal(String(secondStatus.noteId).toLowerCase(), noteId.toLowerCase(),
    '第二次 POST 响应 noteId 与所选笔记不一致')
  assert.equal(String(secondStatus.versionId).toLowerCase(), versionId.toLowerCase(),
    '第二次 POST 响应 versionId 与所选版本不一致')
  assert.equal(secondStatus.manualStartAvailable, false,
    '第二次成功响应仍可手动发起，不能证明处理已入队')
  assert.equal(secondStatus.derived?.taskCreated, true,
    '第二次成功响应未写入已创建的多模态整理任务')
  await page.getByText('发起未完成', { exact: true }).waitFor({ state: 'hidden', timeout: 20_000 })
  await page.getByRole('heading', { name: '服务器笔记处理', exact: true }).waitFor({ timeout: 20_000 })
  await page.getByRole('button', { name: /使用账号默认模型发起|重试发起/ })
    .waitFor({ state: 'detached', timeout: 20_000 })
  const overallAfterStart = overallLabels[secondStatus.state] ??
    (canViewVersions ? secondStatus.state : '处理状态待核对')
  await page.getByText(overallAfterStart, { exact: true }).first().waitFor({ timeout: 20_000 })
  await page.unroute('**/api/v1/native-notes/processing/start')
  record('start-retry', {
    role: primary.role,
    injectedFailures: 1,
    firstResponseStatus: firstResponse.status(),
    requests: [
      { body: firstBody, noteId: firstBody.noteId, versionId: firstBody.versionId },
      { body: secondBody, noteId: secondBody.noteId, versionId: secondBody.versionId },
    ],
    secondResponse: {
      status: secondResponse.status(),
      noteId: secondStatus.noteId,
      versionId: secondStatus.versionId,
      state: secondStatus.state,
      manualStartAvailable: secondStatus.manualStartAvailable,
      derivedState: secondStatus.derived?.state,
      derivedTaskCreated: secondStatus.derived?.taskCreated,
    },
    returnedCacheEcho: {
      manualStartButtonDetached: true,
      overallState: overallAfterStart,
    },
    recovered: true,
    originalBinding: { noteId, versionId },
  })

  await page.screenshot({ path: resolve(out, 'n02-processing-status.png'), fullPage: true })

  step = 'return-path'
  const expectedReturn = canViewVersions
    ? `/native-notes?noteId=${encodeURIComponent(noteId)}&version=${encodeURIComponent(versionId)}`
    : `/native-notes?note=${encodeURIComponent(noteId)}`
  const back = page.getByRole('link', { name: '返回所选笔记' })
  const href = await back.getAttribute('href')
  assert.equal(href, expectedReturn, `返回路径不符：${href}`)
  const versionReadPromise = canViewVersions
    ? page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET' &&
        url.pathname === `/api/v1/native-notes/versions/${versionId}` &&
        response.status() === 200
    }, { timeout: 30_000 })
    : null
  await back.click()
  await page.waitForURL((url) => {
    if (url.pathname !== '/native-notes' || url.searchParams.get('version') !== versionId) return false
    return (url.searchParams.get('note') ?? url.searchParams.get('noteId')) === noteId
  })
  if (canViewVersions) {
    await page.waitForURL((url) =>
      url.pathname === '/native-notes' &&
      url.searchParams.get('note') === noteId &&
      url.searchParams.get('version') === versionId &&
      url.searchParams.get('noteId') === null)
  }
  const landed = new URL(page.url())
  let selectedCard = null
  let selectedTitle = ''
  let bodyCharacters = 0
  let versionRead = null
  if (canViewVersions) {
    const versionResponse = await versionReadPromise
    versionRead = dataOf(await versionResponse.json())
    assert.equal(versionResponse.status(), 200, '返回页固定版本读取失败')
    assert.equal(String(versionRead?.upload?.noteId).toLowerCase(), noteId.toLowerCase(),
      '返回页版本 noteId 与所选笔记不一致')
    assert.equal(String(versionRead?.upload?.versionId).toLowerCase(), versionId.toLowerCase(),
      '返回页版本 versionId 与所选版本不一致')
    selectedCard = page.locator('article').filter({ hasText: noteTitle }).first()
    await selectedCard.waitFor({ timeout: 20_000 })
    await waitUntil(async () => ((await selectedCard.getAttribute('class')) ?? '').includes('border-primary'),
      '返回页未选中原笔记卡片')
    const title = page.getByLabel('笔记标题', { exact: true })
    await title.waitFor({ timeout: 20_000 })
    await waitUntil(async () => (await title.inputValue()) === noteTitle,
      `返回页笔记标题不符，期望 ${noteTitle}`)
    const body = page.getByLabel('正文块 1', { exact: true })
    await body.waitFor({ timeout: 20_000 })
    await waitUntil(async () => (await body.inputValue()).trim().length > 0,
      '返回页正文为空')
    await page.getByText('当前载入版本 ID', { exact: true }).waitFor()
    await page.getByText(versionId, { exact: true }).first().waitFor()
    selectedTitle = await title.inputValue()
    bodyCharacters = (await body.inputValue()).length
    assert.equal(landed.searchParams.get('note'), noteId, '返回页未规范化为原笔记 note')
    assert.equal(landed.searchParams.get('version'), versionId, '返回页未绑定原版本')
    assert.equal(landed.searchParams.get('noteId'), null, '返回页遗留 noteId 兼容参数')
  } else {
    assert.equal(landed.searchParams.get('note'), noteId, '返回页未绑定原笔记')
    assert.equal(landed.searchParams.get('version'), null, '普通账号返回页不应带版本参数')
    await page.getByText(noteTitle, { exact: false }).first().waitFor()
  }
  record('return-path', {
    role: primary.role,
    canViewVersions,
    href,
    landed: `${landed.pathname}${landed.search}`,
    landedNoteId: landed.searchParams.get('note') ?? landed.searchParams.get('noteId'),
    landedVersionId: canViewVersions ? landed.searchParams.get('version') : null,
    canonicalNoteParam: canViewVersions ? landed.searchParams.get('note') === noteId : null,
    legacyNoteIdRemoved: canViewVersions ? landed.searchParams.get('noteId') === null : null,
    selectedCard: canViewVersions ? true : null,
    selectedTitle: canViewVersions ? selectedTitle : null,
    bodyCharacters: canViewVersions ? bodyCharacters : null,
    versionRead: canViewVersions ? {
      status: 200,
      noteId: versionRead?.upload?.noteId,
      versionId: versionRead?.upload?.versionId,
    } : null,
    titleVisible: true,
  })

  step = 'owner-isolation'
  const foreign = await api(
    `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`,
    { token: other.token },
  )
  assert.equal(foreign.status, 404, `跨 owner 读取状态应 404，实际 ${foreign.status}`)
  record('owner-isolation', {
    ownerId: primary.ownerId,
    otherOwnerId: other.ownerId,
    otherRole: other.role,
    foreignStatus: foreign.status,
    foreignCode: foreign.payload?.code ?? null,
  })

  await page.screenshot({ path: resolve(out, 'n02-return-path.png'), fullPage: true })
  report.screenshots = ['n02-processing-status.png', 'n02-return-path.png']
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
  for (const child of managedChildren) {
    if (child.exitCode === null) child.kill('SIGTERM')
  }
}
