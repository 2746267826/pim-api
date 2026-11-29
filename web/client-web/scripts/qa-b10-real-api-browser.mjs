/*
 * B10 Web 真实 API + Chromium 验收。
 *
 * 该脚本通过真实浏览器入口登录、创建笔记，并经由 Vite 代理连接隔离 Kestrel/PostgreSQL。
 * 不使用页面内 mock；仅对单次 complete 请求注入 503 以验证失败重试。
 *
 * 必需环境变量：
 *   PIM_WEB_BASE       必须是 http loopback:3321 根地址，例如 http://127.0.0.1:3321
 *   PIM_API_TARGET     启动 Vite 时使用的隔离 API 根地址，例如 http://127.0.0.1:58463；
 *                      必须是另一个显式端口的 http loopback 根地址，且不能命中保留端口
 *   PIM_B10_DATABASE_NAME  API 必须实际连接的 pim_b10_* 隔离库名
 *   PIM_B10_USER       隔离测试账号
 *   PIM_B10_PASS       隔离测试账号密码
 * API 同时必须设置 ASPNETCORE_ENVIRONMENT=Test 和 PIM_B10_QA_DIAGNOSTICS=true；
 * /api/version 只会在这个显式 Test opt-in 下返回实际环境与数据库名。
 * 可选：
 *   PIM_PLAYWRIGHT_CHROMIUM   Chromium 可执行文件
 *   PIM_EVIDENCE_DIR          截图与 report.json 输出目录
 *
 * 报告只有在“全部步骤通过 + 唯一注入失败被观测 + 无其它浏览器错误 + 工作树干净 +
 * head 为完整 SHA + 运行中 Vite 提供的 qa-b10-evidence.mjs 与当前 checkout 逐字节一致 +
 * /api/version 的 +<sha> 版本尾缀与当前 HEAD 匹配”时才记 PASS；否则一律 FAIL。
 *
 * 运行态 API 必须用同一 checkout 的 commit-tagged 版本编译/启动，例如先用
 * scripts/ci/resolve-version.sh 生成 -dev+<sha7>（或 PR 的 -pr.<n>+<sha7>），再把它作为
 * InformationalVersion / PIM_VERSION 传给 dotnet 或 Docker。本地默认 0.0.0-local 没有
 * SHA 尾缀，脚本会保持 NOT-VERIFIED 并拒绝记 PASS；旧 head 的报告不能复用。
 */
import { createHash, randomFillSync } from 'node:crypto'
import { spawnSync } from 'node:child_process'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { deflateSync } from 'node:zlib'
import {
  QA_B10_BEGIN_PATH,
  QA_B10_CLONE_PATH,
  QA_B10_DATABASE_HEADER,
  QA_B10_ENVIRONMENT_HEADER,
  QA_B10_EXPECTED_CONSOLE_ERROR,
  assertBrowserUrl,
  assertProxyMatchesApi,
  assertVersionProbeResponse,
  decodeViteRawModule,
  evaluateDiagnostics,
  isAllowedBrowserRequest,
  parseIsolatedTargets,
  validateRetryEvidence,
  versionSourceBinding,
} from './qa-b10-evidence.mjs'

const envFile = path.resolve(process.cwd(), '.env')
if (existsSync(envFile) && typeof process.loadEnvFile === 'function') process.loadEnvFile(envFile)

const USER = process.env.PIM_B10_USER ?? ''
const PASS = process.env.PIM_B10_PASS ?? ''
const requestedOut = process.env.PIM_EVIDENCE_DIR ?? '/tmp/pim-b10-real-api-evidence'
const DRAFT_PREFIX = 'pim.nativeNoteDraft.v1'
const STAMP = Date.now().toString(36)
const TITLE = `B10 真实浏览器 ${STAMP}`

if (!USER || !PASS) {
  throw new Error('需要 PIM_B10_USER、PIM_B10_PASS；脚本只允许连接隔离测试环境')
}

const targets = parseIsolatedTargets(process.env)
const BASE = targets.webBase
const API_TARGET = targets.apiTarget
const EXPECTED_DATABASE_NAME = targets.expectedDatabaseName
const WEB_SOURCE_PATH = 'scripts/qa-b10-evidence.mjs'

function gitOutput(args) {
  const result = spawnSync('git', args, { encoding: 'utf8' })
  if (result.status !== 0) throw new Error(`git ${args.join(' ')} failed: ${result.stderr ?? ''}`)
  return (result.stdout ?? '').trim()
}

const repositoryRoot = gitOutput(['rev-parse', '--show-toplevel'])
const OUT = path.resolve(requestedOut)
const relativeOut = path.relative(repositoryRoot, OUT)
if (relativeOut === '' || (!relativeOut.startsWith(`..${path.sep}`) && relativeOut !== '..' && !path.isAbsolute(relativeOut))) {
  throw new Error(`PIM_EVIDENCE_DIR 必须位于仓库之外：${OUT}`)
}

mkdirSync(OUT, { recursive: true })

const startedAt = new Date().toISOString()
const steps = []
const consoleErrors = []
const pageErrors = []
const resourceFailures = []
const failedRequests = []
const blockedRequests = []
const injectedFailures = []
let apiVersion = null
let proxyVersion = null
let apiRuntime = null
let proxyRuntime = null
let webSource = null
let apiSourceBinding = {
  status: 'NOT-VERIFIED',
  versionSha7: null,
  expectedSha7: null,
  reason: '运行尚未取得 API 版本',
}

function requestBodyDigest(body) {
  return {
    bytes: Buffer.byteLength(body),
    sha256: createHash('sha256').update(body).digest('hex'),
  }
}

function sha256Text(text) {
  return createHash('sha256').update(text).digest('hex')
}

function parseUrl(raw) {
  try {
    return new URL(raw)
  } catch {
    return null
  }
}

const head = gitOutput(['rev-parse', 'HEAD'])
const branch = gitOutput(['rev-parse', '--abbrev-ref', 'HEAD'])
let worktreeStatus = gitOutput(['status', '--porcelain'])
let headAtFinish = head
const scriptPath = fileURLToPath(import.meta.url)
const evidenceScriptPath = fileURLToPath(new URL('./qa-b10-evidence.mjs', import.meta.url))
const scriptSha256 = createHash('sha256').update(readFileSync(scriptPath)).digest('hex')
const evidenceScriptSha256 = createHash('sha256').update(readFileSync(evidenceScriptPath)).digest('hex')

function assert(condition, message) {
  if (!condition) throw new Error(message)
}

async function step(name, action) {
  try {
    const detail = await action()
    steps.push({ name, status: 'PASS', detail: detail ?? null })
    process.stdout.write(`PASS ${name}\n`)
    return detail
  } catch (error) {
    steps.push({ name, status: 'FAIL', detail: String(error?.stack ?? error) })
    throw error
  }
}

const CRC_TABLE = (() => {
  const table = new Uint32Array(256)
  for (let index = 0; index < 256; index += 1) {
    let value = index
    for (let bit = 0; bit < 8; bit += 1) value = (value & 1) ? 0xedb88320 ^ (value >>> 1) : value >>> 1
    table[index] = value >>> 0
  }
  return table
})()

function crc32(bytes) {
  let crc = 0xffffffff
  for (const byte of bytes) crc = CRC_TABLE[(crc ^ byte) & 0xff] ^ (crc >>> 8)
  return (crc ^ 0xffffffff) >>> 0
}

function pngChunk(type, data) {
  const typeBytes = Buffer.from(type, 'ascii')
  const length = Buffer.alloc(4)
  length.writeUInt32BE(data.length)
  const crc = Buffer.alloc(4)
  crc.writeUInt32BE(crc32(Buffer.concat([typeBytes, data])))
  return Buffer.concat([length, typeBytes, data, crc])
}

/** 生成合法 RGBA PNG；level 0 让大图恰好落在 4M 字符草稿预算之外。 */
function makePng(width, height, noisy, level = 9) {
  const raw = Buffer.alloc(height * (1 + width * 4))
  const pixel = Buffer.alloc(width * 4)
  if (noisy) randomFillSync(pixel)
  for (let row = 0; row < height; row += 1) {
    const offset = row * (1 + width * 4)
    raw[offset] = 0
    pixel.copy(raw, offset + 1)
  }
  const ihdr = Buffer.alloc(13)
  ihdr.writeUInt32BE(width, 0)
  ihdr.writeUInt32BE(height, 4)
  ihdr[8] = 8
  ihdr[9] = 6
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    pngChunk('IHDR', ihdr),
    pngChunk('IDAT', deflateSync(raw, { level })),
    pngChunk('IEND', Buffer.alloc(0)),
  ])
}

function draftKey(ownerId, noteId, serverBinding) {
  return [DRAFT_PREFIX, encodeURIComponent(ownerId), encodeURIComponent(serverBinding), encodeURIComponent(noteId)]
    .join('/')
}

function wirePage(page) {
  page.on('console', (message) => {
    if (message.type() === 'error') consoleErrors.push(message.text())
  })
  page.on('pageerror', (error) => pageErrors.push(String(error)))
  page.on('response', (response) => {
    if (response.status() >= 400) {
      resourceFailures.push({
        status: response.status(),
        method: response.request().method(),
        path: new URL(response.url()).pathname,
      })
    }
  })
  page.on('requestfailed', (request) => {
    failedRequests.push({
      method: request.method(),
      path: new URL(request.url()).pathname,
      errorText: request.failure()?.errorText ?? 'unknown request failure',
    })
  })
  return page
}

async function screenshot(page, name) {
  const file = path.join(OUT, `${name}.png`)
  await page.screenshot({ path: file, fullPage: false })
  return file
}

async function versionAt(origin, label) {
  let response
  try {
    response = await fetch(`${origin}/api/version`, {
      redirect: 'manual',
      signal: AbortSignal.timeout(10_000),
    })
  } catch (error) {
    throw new Error(`读取 ${label} ${origin}/api/version 失败：${error?.message ?? error}`)
  }
  assertVersionProbeResponse(response, origin, label)
  let body
  try {
    body = await response.json()
  } catch {
    throw new Error(
      `${label} ${origin}/api/version 没有返回 JSON；Vite 可能没有把 /api 代理到 PIM_API_TARGET`,
    )
  }
  return {
    body,
    runtime: {
      environment: response.headers.get(QA_B10_ENVIRONMENT_HEADER),
      databaseName: response.headers.get(QA_B10_DATABASE_HEADER),
    },
    probe: {
      status: response.status,
      url: response.url,
      redirected: response.redirected,
    },
  }
}

async function bindRunningWebSource() {
  const localSource = readFileSync(evidenceScriptPath, 'utf8')
  let response
  try {
    response = await fetch(`${BASE}/${WEB_SOURCE_PATH}?raw`, {
      redirect: 'manual',
      signal: AbortSignal.timeout(10_000),
    })
  } catch (error) {
    throw new Error(`读取运行中 Vite 源文件失败：${error?.message ?? error}`)
  }
  assertVersionProbeResponse(response, BASE, 'Vite 源文件')
  let servedSource
  try {
    servedSource = decodeViteRawModule(await response.text())
  } catch (error) {
    throw new Error(`运行中 Vite 没有返回可读的 qa-b10-evidence.mjs 源文件：${error?.message ?? error}`)
  }
  if (servedSource !== localSource) {
    throw new Error('运行中 Vite 提供的 qa-b10-evidence.mjs 与当前 checkout 不一致')
  }
  const sha256 = sha256Text(servedSource)
  assert(sha256 === evidenceScriptSha256, '运行中 Vite 源文件哈希与本地证据脚本哈希不一致')
  return { path: WEB_SOURCE_PATH, bytes: Buffer.byteLength(servedSource), sha256 }
}

async function newGuardedContext(options) {
  assert(browser, '浏览器尚未启动')
  const context = await browser.newContext(options)
  await context.route('**/*', async (route) => {
    const request = route.request()
    const rawUrl = request.url()
    if (isAllowedBrowserRequest(rawUrl, BASE)) {
      await route.continue()
      return
    }
    const parsed = parseUrl(rawUrl)
    blockedRequests.push({
      method: request.method(),
      origin: parsed?.origin ?? '(invalid)',
      path: parsed?.pathname ?? '(invalid)',
      resourceType: request.resourceType(),
    })
    try {
      await route.abort('blockedbyclient')
    } catch {
      // The failed request is recorded above and still fails diagnostics.
    }
  })
  return context
}

async function gotoWeb(page, pathname) {
  await page.goto(`${BASE}${pathname}`, { waitUntil: 'domcontentloaded' })
  assertBrowserUrl(page.url(), BASE)
}

async function reloadWeb(page) {
  await page.reload({ waitUntil: 'domcontentloaded' })
  assertBrowserUrl(page.url(), BASE)
}

async function login(page) {
  await gotoWeb(page, '/login')
  await page.getByLabel('用户名或邮箱').fill(USER)
  await page.getByLabel('密码', { exact: true }).fill(PASS)
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 20_000 })
  assertBrowserUrl(page.url(), BASE)
}

async function openNotes(page) {
  await gotoWeb(page, '/native-notes')
  await page.getByRole('heading', { name: '笔记' }).first().waitFor({ timeout: 20_000 })
  await page.getByRole('button', { name: '新建笔记', exact: true }).first().waitFor({ timeout: 20_000 })
}

async function openNote(page, noteId) {
  await gotoWeb(page, `/native-notes?note=${encodeURIComponent(noteId)}`)
  await page.getByLabel('笔记标题', { exact: true }).waitFor({ timeout: 20_000 })
}

async function waitDraftContains(page, key, text) {
  try {
    await page.waitForFunction(({ storageKey, expected }) => {
      const raw = localStorage.getItem(storageKey)
      return Boolean(raw && raw.includes(expected))
    }, { storageKey: key, expected: text }, { timeout: 15_000 })
  } catch (error) {
    const diagnostic = await page.evaluate((storageKey) => ({
      draft: localStorage.getItem(storageKey)?.slice(0, 2_000),
      keys: Object.keys(localStorage).filter((item) => item.startsWith('pim.nativeNoteDraft.v1')),
      text: document.body.innerText.slice(0, 2_000),
    }), key)
    throw new Error(`${error.message}\nDIAGNOSTIC ${JSON.stringify(diagnostic)}`)
  }
}

async function waitDraftGone(page, key) {
  try {
    await page.waitForFunction((storageKey) => localStorage.getItem(storageKey) === null, key, { timeout: 30_000 })
  } catch (error) {
    const diagnostic = await page.evaluate((storageKey) => ({
      draft: localStorage.getItem(storageKey)?.slice(0, 2_000),
      keys: Object.keys(localStorage).filter((item) => item.startsWith('pim.nativeNoteDraft.v1')),
      text: document.body.innerText.slice(0, 2_000),
    }), key)
    throw new Error(`${error.message}\nDIAGNOSTIC ${JSON.stringify(diagnostic)}`)
  }
}

async function currentDraftKey(page, noteId) {
  const origin = new URL(BASE).origin
  const me = await page.evaluate(async () => {
    const response = await fetch('/api/v1/auth/me', {
      headers: { Authorization: `Bearer ${localStorage.getItem('pim.accessToken') ?? ''}` },
    })
    return response.json()
  })
  const ownerId = me?.data?.id
  assert(typeof ownerId === 'string' && ownerId.length > 0, '无法从真实 /auth/me 读取 ownerId')
  return draftKey(ownerId, noteId, origin)
}

async function checkConsentAndSave(page, buttonName = '保存笔记') {
  const consent = page.getByLabel('确认保存到当前服务器')
  if (!(await consent.isChecked())) await consent.check()
  await page.getByRole('button', { name: buttonName }).first().click()
}

async function drawInk(page) {
  await page.getByRole('button', { name: '添加手写卡片' }).click()
  const canvas = page.getByTestId('ink-canvas')
  await canvas.waitFor({ timeout: 10_000 })
  const box = await canvas.boundingBox()
  assert(box, '手写画布没有可绘制区域')
  const startX = box.x + box.width * 0.35
  const startY = box.y + box.height * 0.45
  await page.mouse.move(startX, startY)
  await page.mouse.down()
  await page.mouse.move(startX + 40, startY + 30, { steps: 8 })
  await page.mouse.move(startX + 90, startY + 10, { steps: 8 })
  await page.mouse.up()
  await page.getByRole('button', { name: '保存手写' }).click()
  await page.getByAltText(/手写卡片/).first().waitFor({ timeout: 10_000 })
}

let browser = null
let reportWritten = false

try {
  assert(/^[0-9a-f]{40}$/.test(head), '当前 HEAD 不是完整 Git SHA')
  assert(worktreeStatus === '', `验收开始前工作树必须干净：${worktreeStatus}`)
  const { chromium } = await import('playwright')
  browser = await chromium.launch({
    ...(process.env.PIM_PLAYWRIGHT_CHROMIUM ? { executablePath: process.env.PIM_PLAYWRIGHT_CHROMIUM } : {}),
    args: ['--no-sandbox'],
  })
  const context = await newGuardedContext({ viewport: { width: 1440, height: 1000 }, acceptDownloads: true })
  const page = wirePage(await context.newPage())

  await step('bind-running-vite-source', async () => {
    webSource = await bindRunningWebSource()
    return webSource
  })

  await step('verify-isolated-api-through-vite-proxy', async () => {
    const direct = await versionAt(API_TARGET, 'PIM_API_TARGET')
    const proxied = await versionAt(BASE, 'PIM_WEB_BASE 代理')
    const checked = assertProxyMatchesApi(direct, proxied, API_TARGET, EXPECTED_DATABASE_NAME)
    apiVersion = checked.apiVersion
    proxyVersion = checked.proxyVersion
    apiRuntime = checked.apiRuntime
    proxyRuntime = checked.proxyRuntime
    apiSourceBinding = versionSourceBinding(apiVersion, head)
    if (apiSourceBinding.status !== 'SHA7-MATCHED') {
      throw new Error(apiSourceBinding.reason)
    }
    return {
      apiTarget: API_TARGET,
      version: direct.body.version,
      capabilities: direct.body.capabilities,
      runtime: checked.apiRuntime,
      sourceBinding: apiSourceBinding,
    }
  })

  await login(page)
  await openNotes(page)

  const noteId = await step('create-note-through-real-ui', async () => {
    await page.getByRole('button', { name: '新建笔记', exact: true }).first().click()
    await page.getByLabel('笔记标题', { exact: true }).fill(TITLE)
    await page.getByLabel('正文块 1').fill('B10 基线正文。')
    await checkConsentAndSave(page)
    await page.waitForURL((url) => Boolean(url.searchParams.get('note')), { timeout: 30_000 })
    assertBrowserUrl(page.url(), BASE)
    const id = new URL(page.url()).searchParams.get('note')
    assert(id, '保存后 URL 中没有 note 参数')
    await page.getByLabel('笔记标题', { exact: true }).waitFor({ timeout: 20_000 })
    await page.waitForFunction((expected) => {
      const input = document.querySelector('input[aria-label="笔记标题"]')
      return input instanceof HTMLInputElement && input.value === expected
    }, TITLE, { timeout: 20_000 })
    const shot = await screenshot(page, '01-created-through-ui')
    return { id, shot }
  })

  const saveState = await context.storageState()
  const key = await currentDraftKey(page, noteId.id)

  await step('new-note-draft-library-survives-close', async () => {
    const draftContext = await newGuardedContext({ viewport: { width: 1440, height: 1000 }, storageState: saveState })
    let draftPage = wirePage(await draftContext.newPage())
    await openNotes(draftPage)
    await draftPage.getByRole('button', { name: '新建笔记', exact: true }).first().click()
    const newTitle = `${TITLE} 新建草稿`
    const newBody = '新建笔记关闭后仍应能从本机草稿库继续。'
    await draftPage.getByLabel('笔记标题', { exact: true }).fill(newTitle)
    await draftPage.getByLabel('正文块 1').fill(newBody)
    await draftPage.evaluate(() => window.dispatchEvent(new Event('pagehide')))
    await draftPage.waitForFunction(({ prefix, expected }) => Object.keys(localStorage)
      .some((storageKey) => storageKey.startsWith(prefix) && (localStorage.getItem(storageKey) ?? '').includes(expected)),
    { prefix: DRAFT_PREFIX, expected: newTitle }, { timeout: 15_000 })
    await draftPage.close()

    draftPage = wirePage(await draftContext.newPage())
    await openNotes(draftPage)
    await draftPage.getByText('本机未提交草稿').first().waitFor({ timeout: 20_000 })
    await draftPage.getByRole('button', { name: '继续编辑' }).first().click()
    await draftPage.getByLabel('笔记标题', { exact: true }).waitFor({ timeout: 20_000 })
    assert((await draftPage.getByLabel('笔记标题', { exact: true }).inputValue()) === newTitle, '新建草稿标题未恢复')
    assert((await draftPage.getByLabel('正文块 1').inputValue()) === newBody, '新建草稿正文未恢复')
    assert(await draftPage.getByText('已从当前浏览器恢复未提交草稿。内容尚未保存到服务器。').count() > 0,
      '新建草稿未标明仅在本机')
    const shot = await screenshot(draftPage, '02a-new-note-draft-library')
    await draftContext.close()
    return { shot }
  })

  await step('body-photo-ink-draft-survives-background-and-reload', async () => {
    const draftTitle = `${TITLE} 本机草稿`
    const draftBody = '正文、照片和手写都应从浏览器草稿恢复。'
    await page.getByLabel('笔记标题', { exact: true }).fill(draftTitle)
    await page.getByLabel('正文块 1').fill(draftBody)
    const smallPng = makePng(96, 96, true, 6)
    await page.locator('input[aria-label="添加照片"]').setInputFiles({
      name: 'b10-small.png',
      mimeType: 'image/png',
      buffer: smallPng,
    })
    await page.getByAltText(/正文照片/).first().waitFor({ timeout: 10_000 })
    await drawInk(page)
    await page.waitForFunction((storageKey) => {
      const raw = localStorage.getItem(storageKey)
      return Boolean(raw && raw.includes('"kind":"photo"') && raw.includes('"kind":"ink"'))
    }, key, { timeout: 15_000 })
    const raw = await page.evaluate((storageKey) => localStorage.getItem(storageKey), key)
    assert(raw.includes(draftTitle), '本机草稿没有最新标题')
    assert(raw?.includes('"kind":"photo"') && raw.includes('"kind":"ink"'), '附件或手写没有进入本机草稿')
    assert(!raw.includes('accessToken') && !raw.includes('refreshToken'), '草稿包含认证令牌')

    await page.evaluate(() => {
      Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true })
      document.dispatchEvent(new Event('visibilitychange'))
    })
    const backgroundShot = await screenshot(page, '02-background-flush')

    await reloadWeb(page)
    await page.getByText('已恢复本机未提交草稿').waitFor({ timeout: 20_000 })
    assert((await page.getByLabel('笔记标题', { exact: true }).inputValue()) === draftTitle, '刷新后标题未恢复')
    assert((await page.getByLabel('正文块 1').inputValue()) === draftBody, '刷新后正文未恢复')
    await page.getByAltText(/正文照片/).first().waitFor({ timeout: 10_000 })
    await page.getByAltText(/手写卡片/).first().waitFor({ timeout: 10_000 })
    assert(await page.getByText(/新附件.*(?:未写入本机草稿|超过本机存储范围)/).count() === 0,
      '恢复后错误提示新照片或手写未写入本机草稿')
    assert(await page.getByText('有未保存更改').count() > 0, '恢复草稿后未标记未保存')
    const reloadShot = await screenshot(page, '03-reload-photo-ink-restored')

    await checkConsentAndSave(page)
    await waitDraftGone(page, key)
    await page.getByLabel('笔记标题', { exact: true }).waitFor({ timeout: 20_000 })
    await reloadWeb(page)
    await page.getByLabel('笔记标题', { exact: true }).waitFor({ timeout: 20_000 })
    assert((await page.getByLabel('笔记标题', { exact: true }).inputValue()) === draftTitle, '完整回执后服务器标题未回读')
    assert((await page.getByLabel('正文块 1').inputValue()) === draftBody, '完整回执后服务器正文未回读')
    await page.getByAltText(/正文照片/).first().waitFor({ timeout: 10_000 })
    await page.getByAltText(/手写卡片/).first().waitFor({ timeout: 10_000 })
    assert(await page.getByText('已恢复本机未提交草稿').count() === 0, '完整回执后仍恢复本机草稿')
    const receiptShot = await screenshot(page, '04-full-receipt-cleared-and-readback')
    return { backgroundShot, reloadShot, receiptShot }
  })

  await context.close()

  await step('cross-tab-conflict-preserves-both-drafts', async () => {
    const tabContext = await newGuardedContext({ viewport: { width: 1440, height: 1000 }, storageState: saveState })
    const first = wirePage(await tabContext.newPage())
    const second = wirePage(await tabContext.newPage())
    await openNote(first, noteId.id)
    await openNote(second, noteId.id)

    const firstTitle = `${TITLE} 标签页 A`
    const secondTitle = `${TITLE} 标签页 B`
    await first.getByLabel('笔记标题', { exact: true }).fill(firstTitle)
    await waitDraftContains(first, key, firstTitle)
    await second.getByLabel('笔记标题', { exact: true }).fill(secondTitle)
    await second.evaluate(() => window.dispatchEvent(new Event('pagehide')))
    await second.getByText('本机草稿写入遇到问题').waitFor({ timeout: 15_000 })
    assert(await second.getByText(/另一标签页已更新本机草稿/).count() > 0, '没有显示跨标签冲突说明')
    const firstRaw = await first.evaluate((storageKey) => localStorage.getItem(storageKey), key)
    assert(firstRaw?.includes(firstTitle) && !firstRaw.includes(secondTitle), '跨标签冲突覆盖了较新草稿')
    const recovery = await second.evaluate(() => Object.keys(localStorage)
      .filter((storageKey) => storageKey.startsWith('pim.nativeNoteDraft.v1') && storageKey.includes('/recovery/')))
    assert(recovery.length > 0, '冲突内容没有另存恢复副本')
    await second.getByText('本机草稿写入遇到问题').scrollIntoViewIfNeeded()
    const shot = await screenshot(second, '05-cross-tab-conflict')
    await tabContext.close()
    return { shot, recoveryCount: recovery.length }
  })

  await step('save-failure-keeps-draft-and-retries-same-submission', async () => {
    const retryContext = await newGuardedContext({ viewport: { width: 1440, height: 1000 }, storageState: saveState })
    const retryPage = wirePage(await retryContext.newPage())
    await openNote(retryPage, noteId.id)
    const retryKey = await currentDraftKey(retryPage, noteId.id)
    const failedTitle = `${TITLE} 保存失败重试`
    await retryPage.getByLabel('笔记标题', { exact: true }).fill(failedTitle)
    await retryPage.getByLabel('正文块 1').fill('第一次完成请求失败，草稿必须保留。')
    await waitDraftContains(retryPage, retryKey, failedTitle)

    const intentRequests = []
    retryPage.on('request', (request) => {
      if (request.method() !== 'POST') return
      const pathname = new URL(request.url()).pathname
      const isBegin = pathname === QA_B10_BEGIN_PATH
      const isClone = QA_B10_CLONE_PATH.test(pathname)
      if (!isBegin && !isClone) return
      const body = request.postData() ?? ''
      intentRequests.push({
        method: request.method(),
        path: pathname,
        body: { text: body, ...requestBodyDigest(body) },
      })
    })

    let failNext = true
    const completeRequests = []
    await retryPage.route('**/api/v1/native-notes/versions/*/complete', async (route) => {
      const requestUrl = route.request().url()
      if (!isAllowedBrowserRequest(requestUrl, BASE)) {
        const parsed = parseUrl(requestUrl)
        blockedRequests.push({
          method: route.request().method(),
          origin: parsed?.origin ?? '(invalid)',
          path: parsed?.pathname ?? '(invalid)',
          resourceType: route.request().resourceType(),
        })
        await route.abort('blockedbyclient')
        return
      }
      const body = route.request().postData() ?? ''
      completeRequests.push({
        method: route.request().method(),
        path: new URL(route.request().url()).pathname,
        body: { text: body, ...requestBodyDigest(body) },
      })
      if (!failNext) return route.fallback()
      failNext = false
      injectedFailures.push({
        status: 503,
        method: 'POST',
        path: new URL(route.request().url()).pathname,
        requestIndex: completeRequests.length - 1,
      })
      await route.fulfill({
        status: 503,
        contentType: 'application/json',
        body: JSON.stringify({ code: 50300, message: 'B10 注入的完成请求失败', data: null }),
      })
    })

    await checkConsentAndSave(retryPage)
    await retryPage.getByRole('button', { name: '重试同一提交' }).waitFor({ timeout: 20_000 })
    assert(await retryPage.getByText(/B10 注入的完成请求失败/).count() > 0, '保存失败原因没有显示')
    const failedRaw = await retryPage.evaluate((storageKey) => localStorage.getItem(storageKey), retryKey)
    assert(failedRaw?.includes(failedTitle), '保存失败后本机草稿被清理')
    await retryPage.getByText(/B10 注入的完成请求失败/).scrollIntoViewIfNeeded()
    const failedShot = await screenshot(retryPage, '06-save-failure-draft-retained')

    await retryPage.getByRole('button', { name: '重试同一提交' }).click()
    await waitDraftGone(retryPage, retryKey)
    const retryEvidence = validateRetryEvidence({ intentRequests, completeRequests, injectedFailures })
    await reloadWeb(retryPage)
    await retryPage.getByLabel('笔记标题', { exact: true }).waitFor({ timeout: 20_000 })
    assert((await retryPage.getByLabel('笔记标题', { exact: true }).inputValue()) === failedTitle, '重试成功后服务器未回读标题')
    const retriedShot = await screenshot(retryPage, '07-retry-saved-and-cleared')
    await retryContext.close()
    return {
      failedShot,
      retriedShot,
      ...retryEvidence,
    }
  })

  await step('over-budget-photo-degrades-draft-then-clean-receipt-and-next-save', async () => {
    const budgetContext = await newGuardedContext({ viewport: { width: 1440, height: 1000 }, storageState: saveState })
    const budgetPage = wirePage(await budgetContext.newPage())
    await openNote(budgetPage, noteId.id)
    const budgetKey = await currentDraftKey(budgetPage, noteId.id)
    const budgetTitle = `${TITLE} 超预算附件`
    const budgetBody = '超预算照片不能进入草稿，但正文必须保留。'
    await budgetPage.getByLabel('笔记标题', { exact: true }).fill(budgetTitle)
    await budgetPage.getByLabel('正文块 1').fill(budgetBody)
    const bigPng = makePng(1000, 762, true, 0)
    assert(bigPng.length > 3_000_000, `大图生成过小：${bigPng.length}`)
    await budgetPage.locator('input[aria-label="添加照片"]').setInputFiles({
      name: 'b10-over-budget.png',
      mimeType: 'image/png',
      buffer: bigPng,
    })
    await budgetPage.getByText('部分新附件未写入本机草稿').waitFor({ timeout: 20_000 })
    await budgetPage.getByText('部分新附件未写入本机草稿').scrollIntoViewIfNeeded()
    await waitDraftContains(budgetPage, budgetKey, budgetBody)
    const degraded = JSON.parse(await budgetPage.evaluate((storageKey) => localStorage.getItem(storageKey), budgetKey))
    assert(degraded.omittedAttachmentCount === 1, `降级计数异常：${degraded.omittedAttachmentCount}`)
    assert(!degraded.blocks.some((block) => block.kind === 'photo' && block.saved === false),
      '超预算的新照片仍被写入草稿')
    const degradedShot = await screenshot(budgetPage, '08-over-budget-degraded-draft')

    await checkConsentAndSave(budgetPage)
    await waitDraftGone(budgetPage, budgetKey)
    assert(await budgetPage.getByText('本机草稿写入遇到问题').count() === 0, '完整回执后误报本机草稿冲突')
    await budgetPage.getByLabel('笔记标题', { exact: true }).waitFor({ timeout: 20_000 })
    await reloadWeb(budgetPage)
    await budgetPage.getByLabel('笔记标题', { exact: true }).waitFor({ timeout: 20_000 })
    assert((await budgetPage.getByLabel('笔记标题', { exact: true }).inputValue()) === budgetTitle,
      '超预算保存后服务器未回读标题')
    await budgetPage.getByAltText(/正文照片/).last().waitFor({ timeout: 10_000 })
    const receiptShot = await screenshot(budgetPage, '09-over-budget-receipt-cleared')

    const followUpBody = `${budgetBody} 后续保存仍应成功。`
    await budgetPage.getByLabel('正文块 1').fill(followUpBody)
    await waitDraftContains(budgetPage, budgetKey, followUpBody)
    await checkConsentAndSave(budgetPage)
    await waitDraftGone(budgetPage, budgetKey)
    await reloadWeb(budgetPage)
    await budgetPage.getByLabel('正文块 1').waitFor({ timeout: 20_000 })
    assert((await budgetPage.getByLabel('正文块 1').inputValue()) === followUpBody, '超预算后的后续保存未回读正文')
    const followUpShot = await screenshot(budgetPage, '10-follow-up-save-cleared')
    await budgetContext.close()
    return { degradedShot, receiptShot, followUpShot, photoBytes: bigPng.length }
  })

  worktreeStatus = gitOutput(['status', '--porcelain'])
  headAtFinish = gitOutput(['rev-parse', 'HEAD'])
  const diagnostics = evaluateDiagnostics({
    steps,
    injectedFailures,
    consoleErrors,
    pageErrors,
    failedRequests,
    resourceFailures,
    blockedRequests,
    expectedConsoleErrorText: QA_B10_EXPECTED_CONSOLE_ERROR,
    worktreeStatus,
    head,
    headAtFinish,
    repositoryRoot,
    scriptSha256,
    evidenceScriptSha256,
    webSourceSha256: webSource?.sha256 ?? '',
    apiSourceBinding: apiSourceBinding.status,
    apiSourceSha7: apiSourceBinding.versionSha7,
  })
  const passed = diagnostics.passed
  writeFileSync(path.join(OUT, 'report.json'), JSON.stringify({
    status: passed ? 'PASS' : 'FAIL',
    head,
    headAtFinish,
    branch,
    scriptSha256,
    evidenceScriptSha256,
    webSource,
    repositoryRoot,
    sourceBinding: apiSourceBinding,
    worktreeClean: worktreeStatus === '',
    worktreeStatus,
    webBase: BASE,
    apiTarget: API_TARGET,
    apiVersion,
    proxyVersion,
    apiRuntime,
    proxyRuntime,
    noteId: noteId.id,
    startedAt,
    finishedAt: new Date().toISOString(),
    steps,
    injectedFailures,
    consoleErrors,
    pageErrors,
    failedRequests,
    resourceFailures,
    blockedRequests,
    diagnostics,
  }, null, 2))
  reportWritten = true
  if (!passed) {
    throw new Error(`浏览器验收诊断失败：${JSON.stringify(diagnostics)}`)
  }
  process.stdout.write(`\nB10 真实 API 浏览器验收通过：${steps.length}/${steps.length}\n`)
  process.stdout.write(`evidence=${OUT}\n`)
} catch (error) {
  if (!reportWritten) {
    worktreeStatus = gitOutput(['status', '--porcelain'])
    headAtFinish = gitOutput(['rev-parse', 'HEAD'])
    const diagnostics = evaluateDiagnostics({
      steps,
      injectedFailures,
      consoleErrors,
      pageErrors,
      failedRequests,
      resourceFailures,
      blockedRequests,
      expectedConsoleErrorText: QA_B10_EXPECTED_CONSOLE_ERROR,
      worktreeStatus,
      head,
      headAtFinish,
      repositoryRoot,
      scriptSha256,
      evidenceScriptSha256,
      webSourceSha256: webSource?.sha256 ?? '',
      apiSourceBinding: apiSourceBinding.status,
      apiSourceSha7: apiSourceBinding.versionSha7,
    })
    writeFileSync(path.join(OUT, 'report.json'), JSON.stringify({
      status: 'FAIL',
      head,
      headAtFinish,
      branch,
      scriptSha256,
      evidenceScriptSha256,
      webSource,
      repositoryRoot,
      sourceBinding: apiSourceBinding,
      worktreeClean: worktreeStatus === '',
      worktreeStatus,
      webBase: BASE,
      apiTarget: API_TARGET,
      apiVersion,
      proxyVersion,
      apiRuntime,
      proxyRuntime,
      startedAt,
      finishedAt: new Date().toISOString(),
      steps,
      injectedFailures,
      consoleErrors,
      pageErrors,
      failedRequests,
      resourceFailures,
      blockedRequests,
      diagnostics,
      failure: String(error?.stack ?? error),
    }, null, 2))
  }
  process.stderr.write(`\nB10 真实 API 浏览器验收失败：${error?.stack ?? error}\n`)
  process.exitCode = 1
} finally {
  await browser?.close()
}
