/*
 * B10 Web 本机草稿持久化验收。
 *
 * 只连接本机 Vite 开发服务器，所有 /api 请求由 Playwright 拦截为合成数据；
 * 不读取 .env、不访问真实 API、不使用生产凭据。截图与报告仅写入 /tmp。
 *
 * 用法：
 *   PIM_WEB_BASE=http://127.0.0.1:3210 node scripts/qa-note-draft-persistence.mjs
 */
import { spawnSync } from 'node:child_process'
import { mkdirSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { chromium } from 'playwright'

const BASE = (process.env.PIM_WEB_BASE ?? 'http://127.0.0.1:3000').replace(/\/+$/, '')
const ORIGIN = new URL(BASE).origin
const OUT = process.env.PIM_EVIDENCE_DIR ?? '/tmp/pim-b10-web-evidence'
const DRAFT_PREFIX = 'pim.nativeNoteDraft.v1'
const ACCESS_TOKEN = 'synthetic-access-token-never-persisted'
const REFRESH_TOKEN = 'synthetic-refresh-token-never-persisted'
const OWNER_A = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const OWNER_B = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
const NOTE_ID = '11111111-1111-4111-8111-111111111111'
const BASE_VERSION_ID = '22222222-2222-4222-8222-222222222222'
const NEXT_VERSION_ID = '33333333-3333-4333-8333-333333333333'
const BLOCK_ID = '44444444-4444-4444-8444-444444444444'
const SERVER_TITLE = '课堂笔记'
const SERVER_BODY = '# 第一课\n\n保留原文。'

mkdirSync(OUT, { recursive: true })

function gitOutput(args) {
  const result = spawnSync('git', args, { encoding: 'utf8' })
  return (result.stdout ?? '').trim()
}

const head = gitOutput(['rev-parse', 'HEAD'])
const worktree = gitOutput(['status', '--porcelain'])
const startedAt = new Date().toISOString()
const steps = []
const consoleErrors = []
const dialogs = []
const apiLog = []
const resourceFailures = []
const navigations = []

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

function draftKey(ownerId, noteId = NOTE_ID) {
  return [DRAFT_PREFIX, encodeURIComponent(ownerId), encodeURIComponent(ORIGIN), encodeURIComponent(noteId)]
    .join('/')
}

function inputJson(title, body, revision, versionId) {
  return JSON.stringify({
    schemaVersion: 1,
    createdAtMillis: 1,
    id: versionId,
    note: {
      schemaVersion: 1,
      id: NOTE_ID,
      revision,
      title,
      createdAtMillis: 1,
      blocks: [{ id: BLOCK_ID, kind: 'markdown', text: body }],
    },
    recordings: [],
  })
}

function manifestJson(versionId, revision) {
  return JSON.stringify({
    schemaVersion: 1,
    versionId,
    noteId: NOTE_ID,
    inputSha256: 'a'.repeat(64),
    revision,
    files: [],
  })
}

const LIMITS = {
  partSizeBytes: 1024 * 1024,
  maxMetadataCharacters: 8_388_608,
  maxVersionBytes: 64 * 1024 * 1024 * 1024,
  maxUserReservedBytes: 64 * 1024 * 1024 * 1024,
  maxFiles: 100_000,
  maxPendingVersions: 10,
  maxVersionsPerUser: 1000,
  uploadExpiryHours: 1,
}

function uploadFor({
  versionId,
  baseVersionId,
  currentVersionId,
  revision,
  phase = 'Uploaded',
  isCurrent = true,
  files = [],
}) {
  return {
    versionId,
    noteId: NOTE_ID,
    baseVersionId,
    currentVersionId,
    phase,
    createdAt: '2026-11-29T08:00:00Z',
    expiresAt: '2026-11-29T09:00:00Z',
    isCurrent,
    hasConflict: false,
    limits: LIMITS,
    files,
    revision,
  }
}

function materialFor({ title, body, revision = 0, versionId = BASE_VERSION_ID, baseVersionId = null }) {
  return {
    inputJson: inputJson(title, body, revision, versionId),
    manifestJson: manifestJson(versionId, revision),
    upload: uploadFor({
      versionId,
      baseVersionId,
      currentVersionId: versionId,
      revision,
    }),
  }
}

function createServer() {
  const current = materialFor({ title: SERVER_TITLE, body: SERVER_BODY })
  return {
    current,
    versions: [current.upload],
    materials: new Map([[current.upload.versionId, current]]),
    pending: new Map(),
    failNextClone: false,
    failCurrentOnce: false,
    failMaterialVersionOnce: false,
  }
}

function envelope(data, status = 200, message = 'ok') {
  return {
    status,
    contentType: 'application/json',
    body: JSON.stringify({
      code: status < 400 ? 0 : 50000 + status,
      message,
      data,
      timestamp: new Date().toISOString(),
    }),
  }
}

function apiFailure(status, message) {
  return envelope(null, status, message)
}

function noteTitle(material) {
  return JSON.parse(material.inputJson).note.title
}

function completeUpload(server, versionId) {
  const pending = server.pending.get(versionId)
  if (!pending) return null
  const previous = server.current.upload.versionId
  server.versions = server.versions.map((upload) => ({ ...upload, isCurrent: false }))
  const upload = {
    ...pending.upload,
    phase: 'Uploaded',
    isCurrent: true,
    hasConflict: false,
    currentVersionId: previous,
    files: pending.upload.files.map((file) => ({
      ...file,
      uploadedParts: Array.from({ length: file.partCount }, (_, index) => index),
    })),
  }
  server.current = { ...pending, upload }
  server.versions = [upload, ...server.versions.filter((item) => item.versionId !== versionId)]
  server.materials.set(versionId, server.current)
  server.pending.delete(versionId)
  return upload
}

function receiptFor(upload) {
  const digest = 'c'.repeat(64)
  return {
    noteId: upload.noteId,
    versionId: upload.versionId,
    baseVersionId: upload.baseVersionId,
    currentVersionId: upload.currentVersionId,
    phase: upload.phase,
    complete: true,
    isCurrent: upload.isCurrent,
    hasConflict: upload.hasConflict,
    savedAt: upload.createdAt,
    expiresAt: upload.expiresAt,
    verifiedAt: upload.createdAt,
    inputSha256: digest,
    manifestSha256: digest,
    fileCount: upload.files.length,
    totalBytes: upload.files.reduce((total, file) => total + file.sizeBytes, 0),
    files: upload.files.map((file) => ({
      index: file.index,
      path: file.path,
      kind: file.kind,
      sha256: file.sha256,
      sizeBytes: file.sizeBytes,
      partCount: file.partCount,
      completeParts: file.partCount,
      complete: file.uploadedParts.length === file.partCount,
    })),
    conflicts: [],
    cleanup: {
      eligible: upload.phase === 'Uploaded' && !upload.hasConflict,
      state: upload.phase === 'Uploaded' && !upload.hasConflict ? 'cleanable' : 'conflict-unresolved',
      retainReasons: upload.phase === 'Uploaded' && !upload.hasConflict ? [] : ['conflict-unresolved'],
    },
  }
}

async function handleApi(route, server, identity) {
  const request = route.request()
  const url = new URL(request.url())
  const pathname = url.pathname
  const method = request.method()
  if (pathname.startsWith('/api/v1/native-notes')) {
    apiLog.push(`${method} ${pathname}${url.search}`)
  }

  if (pathname === '/api/version') {
    return route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        version: 'synthetic-b10',
        capabilities: [],
        latestVersion: null,
        checkedAt: null,
        error: null,
      }),
    })
  }
  if (pathname === '/api/v1/auth/me') {
    return route.fulfill(envelope({
      id: identity.ownerId,
      username: 'synthetic',
      displayName: '合成用户',
      role: 'admin',
    }))
  }
  if (pathname === '/api/v1/status/summary') {
    return route.fulfill(envelope({
      status: 'ok',
      label: '正常',
      message: '合成状态',
      checkedAt: new Date().toISOString(),
    }))
  }
  if (pathname === '/api/v1/quick-notes' && method === 'GET') {
    return route.fulfill(envelope({
      items: [],
      totalCount: 0,
      page: 1,
      pageSize: 20,
      totalPages: 0,
    }))
  }
  if (pathname === '/api/v1/calendar/calendars' || pathname === '/api/v1/calendar/task-books') {
    return route.fulfill(envelope([]))
  }
  if (pathname === '/api/v1/native-notes/upload-limits') {
    return route.fulfill(envelope(LIMITS))
  }
  if (pathname === '/api/v1/native-notes' && method === 'GET') {
    return route.fulfill(envelope({
      items: [{
        noteId: NOTE_ID,
        title: noteTitle(server.current),
        currentVersionId: server.current.upload.versionId,
        hasConflict: false,
      }],
      total: 1,
      offset: 0,
    }))
  }
  if (pathname === `/api/v1/native-notes/${NOTE_ID}/current`) {
    if (server.failCurrentOnce) {
      server.failCurrentOnce = false
      return route.fulfill(apiFailure(422, '合成当前版本刷新失败'))
    }
    return route.fulfill(envelope({ ...server.current, upload: server.current.upload }))
  }
  if (pathname === `/api/v1/native-notes/${NOTE_ID}/versions`) {
    return route.fulfill(envelope(server.versions))
  }

  const materialMatch = pathname.match(/^\/api\/v1\/native-notes\/versions\/([^/]+)$/)
  if (materialMatch) {
    const versionId = decodeURIComponent(materialMatch[1])
    if (server.failMaterialVersionOnce && versionId === server.current.upload.versionId) {
      server.failMaterialVersionOnce = false
      return route.fulfill(apiFailure(422, '合成正文材料刷新失败'))
    }
    const material = server.materials.get(versionId) ??
      [...server.pending.values()].find((item) => item.upload.versionId === versionId)
    return route.fulfill(material ? envelope(material) : apiFailure(404, '合成材料版本不存在'))
  }

  const cloneMatch = pathname.match(/^\/api\/v1\/native-notes\/versions\/([^/]+)\/clone$/)
  if (cloneMatch && method === 'POST') {
    if (server.failNextClone) {
      server.failNextClone = false
      return route.fulfill(apiFailure(503, '合成上传中断'))
    }
    const body = request.postDataJSON()
    const material = body.material
    const manifest = JSON.parse(material.manifestJson)
    const files = manifest.files.map((file, index) => ({
      ...file,
      index,
      partCount: Math.ceil(file.sizeBytes / LIMITS.partSizeBytes),
      uploadedParts: [],
    }))
    const upload = uploadFor({
      versionId: material.versionId,
      baseVersionId: material.baseVersionId,
      currentVersionId: server.current.upload.versionId,
      revision: JSON.parse(material.inputJson).note.revision,
      phase: 'Uploading',
      isCurrent: false,
      files,
    })
    server.pending.set(material.versionId, {
      inputJson: material.inputJson,
      manifestJson: material.manifestJson,
      upload,
    })
    server.materials.set(material.versionId, {
      inputJson: material.inputJson,
      manifestJson: material.manifestJson,
      upload,
    })
    return route.fulfill(envelope(upload))
  }

  const completeMatch = pathname.match(/^\/api\/v1\/native-notes\/versions\/([^/]+)\/complete$/)
  if (completeMatch && method === 'POST') {
    const upload = completeUpload(server, decodeURIComponent(completeMatch[1]))
    return route.fulfill(upload ? envelope(upload) : apiFailure(404, '合成上传版本不存在'))
  }

  const receiptMatch = pathname.match(/^\/api\/v1\/native-notes\/versions\/([^/]+)\/receipt$/)
  if (receiptMatch && method === 'GET') {
    const versionId = decodeURIComponent(receiptMatch[1])
    const material = server.materials.get(versionId) ??
      [...server.pending.values()].find((item) => item.upload.versionId === versionId)
    return route.fulfill(material
      ? envelope(receiptFor(material.upload))
      : apiFailure(404, '合成材料版本不存在'))
  }

  const promoteMatch = pathname.match(/^\/api\/v1\/native-notes\/versions\/([^/]+)\/promote$/)
  if (promoteMatch && method === 'POST') {
    const upload = completeUpload(server, decodeURIComponent(promoteMatch[1]))
    return route.fulfill(upload ? envelope(upload) : apiFailure(404, '合成上传版本不存在'))
  }

  if (/^\/api\/v1\/native-notes\/versions\/[^/]+\/files\/\d+\/parts\/\d+$/.test(pathname)) {
    return route.fulfill(envelope('ok'))
  }
  if (/^\/api\/v1\/native-notes\/versions\/[^/]+\/files\/\d+$/.test(pathname)) {
    return route.fulfill({ status: 404, contentType: 'application/json', body: '{}' })
  }

  consoleErrors.push(`未合成的 API 请求：${method} ${pathname}`)
  return route.fulfill(apiFailure(404, '合成验收未实现该端点'))
}

async function newContext(browser, server, identity) {
  const context = await browser.newContext({
    viewport: { width: 1440, height: 1000 },
    acceptDownloads: true,
  })
  await context.addInitScript(({ access, refresh }) => {
    localStorage.setItem('pim.accessToken', access)
    localStorage.setItem('pim.refreshToken', refresh)
  }, { access: ACCESS_TOKEN, refresh: REFRESH_TOKEN })
  await context.route((url) => url.pathname.startsWith('/api/'), (route) => handleApi(route, server, identity))
  return context
}

function wirePage(page) {
  page.on('dialog', async (dialog) => {
    dialogs.push({ type: dialog.type(), message: dialog.message() })
    await dialog.accept()
  })
  page.on('console', (message) => {
    const text = message.text()
    const expectedSyntheticStatus = /Failed to load resource: the server responded with a status of (404|422|503)/.test(text)
    if (message.type() === 'error' && !expectedSyntheticStatus) consoleErrors.push(text)
  })
  page.on('pageerror', (error) => consoleErrors.push(String(error)))
  page.on('framenavigated', (frame) => {
    if (frame === page.mainFrame()) navigations.push({ at: new Date().toISOString(), url: frame.url() })
  })
  page.on('response', (response) => {
    if (response.status() >= 400) {
      resourceFailures.push({ status: response.status(), method: response.request().method(), path: new URL(response.url()).pathname })
    }
  })
  return page
}

async function newPage(context) {
  return wirePage(await context.newPage())
}

async function openNote(page) {
  await page.goto(`${BASE}/native-notes?note=${encodeURIComponent(NOTE_ID)}`, { waitUntil: 'domcontentloaded' })
  await page.getByLabel('笔记标题', { exact: true }).waitFor({ state: 'visible', timeout: 20_000 })
}

async function readDraft(page, key) {
  return page.evaluate((storageKey) => localStorage.getItem(storageKey), key)
}

async function waitDraft(page, key, text = '') {
  try {
    await page.waitForFunction(({ storageKey, expected }) => {
      const raw = localStorage.getItem(storageKey)
      return Boolean(raw && raw.includes(expected))
    }, { storageKey: key, expected: text }, { timeout: 10_000 })
  } catch (error) {
    const diagnostic = await page.evaluate(() => ({
      keys: Object.keys(localStorage),
      text: document.body.innerText.slice(0, 2_000),
    }))
    throw new Error(`${error.message}\nDIAGNOSTIC ${JSON.stringify(diagnostic)}`)
  }
}

async function waitDraftGone(page, key) {
  try {
    await page.waitForFunction((storageKey) => localStorage.getItem(storageKey) === null, key, { timeout: 15_000 })
  } catch (error) {
    const diagnostic = await page.evaluate((storageKey) => ({
      raw: localStorage.getItem(storageKey),
      text: document.body.innerText.slice(0, 2_000),
    }), key)
    throw new Error(`${error.message}\nDIAGNOSTIC ${JSON.stringify(diagnostic)}`)
  }
}

async function screenshot(page, name) {
  const file = path.join(OUT, `${name}.png`)
  await page.screenshot({ path: file, fullPage: false })
  return file
}

function draftSnapshot(title, body, baseVersionId) {
  return {
    schemaVersion: 1,
    binding: { ownerId: OWNER_A, serverBinding: ORIGIN, noteId: NOTE_ID },
    title,
    blocks: [{ kind: 'markdown', id: BLOCK_ID, text: body }],
    baseVersionId,
    updatedAt: new Date().toISOString(),
    localRevision: 2,
    localWriteId: 'synthetic-local-write',
  }
}

const browser = await chromium.launch({
  ...(process.env.PIM_PLAYWRIGHT_CHROMIUM ? { executablePath: process.env.PIM_PLAYWRIGHT_CHROMIUM } : {}),
  args: ['--no-sandbox'],
})
let reportWritten = false

try {
  await step('reload-and-background-restore', async () => {
    const server = createServer()
    const identity = { ownerId: OWNER_A }
    const context = await newContext(browser, server, identity)
    const page = await newPage(context)
    await openNote(page)

    const title = '本机草稿：刷新后保留'
    const body = '保存在浏览器，不是服务器。'
    const backgroundBody = '切后台前最后收到的正文。'
    const key = draftKey(OWNER_A)

    await page.getByLabel('笔记标题', { exact: true }).fill(title)
    await page.getByLabel('正文块 1').fill(body)
    await waitDraft(page, key, title)

    const raw = await readDraft(page, key)
    assert(raw && JSON.parse(raw).binding.ownerId === OWNER_A, '草稿键未按 owner 绑定')
    assert(JSON.parse(raw).binding.serverBinding === ORIGIN, '草稿键未按 server 绑定')
    assert(!raw.includes(ACCESS_TOKEN) && !raw.includes(REFRESH_TOKEN), '草稿包含认证令牌')
    assert(!raw.includes('"accessToken"') && !raw.includes('"refreshToken"'), '草稿包含令牌字段名')

    await page.getByLabel('正文块 1').fill(backgroundBody)
    await page.evaluate(() => {
      Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true })
      document.dispatchEvent(new Event('visibilitychange'))
    })
    await waitDraft(page, key, backgroundBody)
    const hiddenShot = await screenshot(page, '01-background-flush')

    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.getByText('已恢复本机未提交草稿').waitFor({ timeout: 15_000 })
    assert((await page.getByLabel('笔记标题', { exact: true }).inputValue()) === title, '页面刷新后标题未恢复')
    assert((await page.getByLabel('正文块 1').inputValue()) === backgroundBody, '页面刷新后正文未恢复')
    assert(await page.getByText('有未保存更改').count() > 0, '页面刷新恢复的草稿未标记为未保存')
    const reloadShot = await screenshot(page, '02a-reload-restored-local-only')

    await page.close()
    const reopened = await newPage(context)
    await openNote(reopened)
    await reopened.getByText('已恢复本机未提交草稿').waitFor({ timeout: 15_000 })
    assert((await reopened.getByLabel('笔记标题', { exact: true }).inputValue()) === title, '刷新后标题未恢复')
    assert((await reopened.getByLabel('正文块 1').inputValue()) === backgroundBody, '刷新后正文未恢复')
    assert(await reopened.getByText('有未保存更改').count() > 0, '恢复草稿未标记为未保存')
    assert(await reopened.getByText('无未保存更改').count() === 0, '恢复草稿被误标为已同步')
    const restoredShot = await screenshot(reopened, '02-restored-local-only')
    await context.close()
    return { key, hiddenShot, reloadShot, restoredShot }
  })

  await step('owner-isolation', async () => {
    const server = createServer()
    const identity = { ownerId: OWNER_A }
    const context = await newContext(browser, server, identity)
    let page = await newPage(context)
    await openNote(page)
    await page.getByLabel('笔记标题', { exact: true }).fill('只属于账号 A')
    const ownerAKey = draftKey(OWNER_A)
    await waitDraft(page, ownerAKey, '只属于账号 A')
    await page.close()

    identity.ownerId = OWNER_B
    page = await newPage(context)
    await openNote(page)
    assert((await page.getByLabel('笔记标题', { exact: true }).inputValue()) === SERVER_TITLE, '账号 B 读到了账号 A 的草稿')
    assert(await page.getByText('已恢复本机未提交草稿').count() === 0, '账号 B 出现恢复告警')
    const ownerBKey = draftKey(OWNER_B)
    assert(await readDraft(page, ownerBKey) === null, '账号 B 草稿键不应存在')
    assert(await readDraft(page, ownerAKey) !== null, '账号 A 草稿不应被账号 B 清理')
    const shot = await screenshot(page, '03-owner-isolation')
    await context.close()
    return { ownerAKey, ownerBKey, shot }
  })

  await step('upload-failure-retry-and-clear-receipt', async () => {
    const server = createServer()
    const identity = { ownerId: OWNER_A }
    const context = await newContext(browser, server, identity)
    const page = await newPage(context)
    await openNote(page)
    const key = draftKey(OWNER_A)
    const title = '上传失败也不能丢'
    const body = '失败后保留并重试。'
    await page.getByLabel('笔记标题', { exact: true }).fill(title)
    await page.getByLabel('正文块 1').fill(body)
    await waitDraft(page, key, title)

    server.failNextClone = true
    await page.getByRole('button', { name: '保存笔记' }).first().click()
    await page.getByRole('button', { name: '重试同一提交' }).waitFor({ timeout: 15_000 })
    assert(await page.getByText(/合成上传中断/).count() > 0, '上传失败提示缺失')
    const failedRaw = await readDraft(page, key)
    assert(failedRaw?.includes(title) && failedRaw.includes(body), '上传失败覆盖了本机草稿')
    const failedShot = await screenshot(page, '04-upload-failure-retained')

    await page.getByRole('button', { name: '重试同一提交' }).click()
    await waitDraftGone(page, key)
    assert(noteTitle(server.current) === title, '服务器未收到重试后的标题')
    await page.close()

    const reopened = await newPage(context)
    await openNote(reopened)
    assert((await reopened.getByLabel('笔记标题', { exact: true }).inputValue()) === title, '成功后重开未读取服务器标题')
    assert(await reopened.getByText('已恢复本机未提交草稿').count() === 0, '成功后本机草稿仍被恢复')
    const syncedShot = await screenshot(reopened, '05-server-receipt-cleared-draft')
    await context.close()
    return { failedShot, syncedShot, clearedKey: key }
  })

  await step('refresh-failure-keeps-editor-and-draft', async () => {
    const server = createServer()
    const identity = { ownerId: OWNER_A }
    const context = await newContext(browser, server, identity)
    const page = await newPage(context)
    await openNote(page)
    const key = draftKey(OWNER_A)
    const title = '刷新失败仍在编辑器'
    await page.getByLabel('笔记标题', { exact: true }).fill(title)
    await page.getByLabel('正文块 1').fill('刷新失败不能替换当前快照。')
    await waitDraft(page, key, title)

    server.failCurrentOnce = true
    server.failMaterialVersionOnce = true
    await page.getByRole('button', { name: '刷新版本历史' }).click()
    await page.getByText('笔记刷新失败，本机草稿已保留').waitFor({ timeout: 15_000 })
    assert((await page.getByLabel('笔记标题', { exact: true }).inputValue()) === title, '刷新失败替换了当前编辑器')
    assert((await readDraft(page, key))?.includes(title), '刷新失败丢失了本机草稿')
    const failedShot = await screenshot(page, '06-refresh-failure-retained')

    await page.getByRole('button', { name: '就地重试' }).first().click()
    await page.getByText('笔记刷新失败，本机草稿已保留').waitFor({ state: 'detached', timeout: 15_000 })
    const retriedShot = await screenshot(page, '07-refresh-retry-recovered')
    await context.close()
    return { failedShot, retriedShot }
  })

  await step('stale-draft-preserved-until-explicit-discard', async () => {
    const server = createServer()
    const identity = { ownerId: OWNER_A }
    const context = await newContext(browser, server, identity)
    let page = await newPage(context)
    await page.goto(`${BASE}/native-notes`, { waitUntil: 'domcontentloaded' })
    const key = draftKey(OWNER_A)
    await page.evaluate(({ storageKey, draft }) => localStorage.setItem(storageKey, JSON.stringify(draft)), {
      storageKey: key,
      draft: draftSnapshot('旧版本本机草稿', '旧版本正文', 'older-version'),
    })
    await openNote(page)
    await page.getByText('本机草稿基于旧版本，未自动载入').waitFor({ timeout: 15_000 })
    assert((await page.getByLabel('笔记标题', { exact: true }).inputValue()) === SERVER_TITLE, '旧版本草稿被自动载入')
    const staleShot = await screenshot(page, '08-stale-draft-gated')

    await page.getByLabel('笔记标题', { exact: true }).fill('不应覆盖旧草稿槽')
    await page.evaluate(() => window.dispatchEvent(new Event('pagehide')))
    await page.waitForTimeout(700)
    assert((await readDraft(page, key))?.includes('旧版本本机草稿'), '编辑覆盖了旧版本草稿槽')

    await page.getByRole('button', { name: '保存笔记' }).first().click()
    await page.getByText(/固定材料版本已保存/).waitFor({ timeout: 15_000 })
    await page.waitForTimeout(1_500)
    assert((await readDraft(page, key))?.includes('旧版本本机草稿'), '服务器保存后误删旧版本草稿')
    await context.close()

    const refreshedServer = createServer()
    const refreshed = materialFor({ title: '服务器新版本', body: '服务器已经变化。', revision: 1, versionId: NEXT_VERSION_ID })
    const secondContext = await newContext(browser, refreshedServer, identity)
    page = await newPage(secondContext)
    await openNote(page)
    await page.getByLabel('笔记标题', { exact: true }).fill('变化前仍在编辑')
    await waitDraft(page, key, '变化前仍在编辑')
    refreshedServer.current = refreshed
    refreshedServer.versions = [refreshed.upload, ...refreshedServer.versions]
    refreshedServer.materials.set(refreshed.upload.versionId, refreshed)
    await page.getByRole('button', { name: '刷新版本历史' }).click()
    await page.getByText('服务器当前版本已更新').waitFor({ timeout: 15_000 })
    const movedShot = await screenshot(page, '09-server-version-moved')

    // 该按钮只释放本机草稿并重建编辑器，不改变 URL；避免 Playwright 等待未发生的导航。
    await page.getByRole('button', { name: '载入服务器最新版本' }).click({ noWaitAfter: true })
    await page.waitForTimeout(800)
    assert((await page.getByLabel('笔记标题', { exact: true }).inputValue()) === '服务器新版本', '未载入服务器最新版本')
    assert(await readDraft(page, key) === null, '明确丢弃后本机草稿又被卸载兜底写回')
    assert(await page.getByText('已恢复本机未提交草稿').count() === 0, '明确丢弃后仍恢复草稿')
    const discardedShot = await screenshot(page, '10-explicit-discard-no-recreate')
    await secondContext.close()
    return { staleShot, movedShot, discardedShot }
  })

  await step('corrupt-draft-preserved-and-explicitly-released', async () => {
    const server = createServer()
    const identity = { ownerId: OWNER_A }
    const context = await newContext(browser, server, identity)
    const page = await newPage(context)
    await page.goto(`${BASE}/native-notes`, { waitUntil: 'domcontentloaded' })
    const key = draftKey(OWNER_A)
    await page.evaluate(({ storageKey }) => localStorage.setItem(storageKey, '{broken-json'), { storageKey: key })
    await openNote(page)
    await page.getByText('本机草稿损坏，未自动覆盖').waitFor({ timeout: 15_000 })
    await page.getByLabel('笔记标题', { exact: true }).fill('不能覆盖损坏原文')
    await page.evaluate(() => window.dispatchEvent(new Event('pagehide')))
    await page.waitForTimeout(700)
    assert(await readDraft(page, key) === '{broken-json', '自动写入覆盖了损坏草稿')
    const corruptShot = await screenshot(page, '11-corrupt-draft-gated')

    const downloadPromise = page.waitForEvent('download', { timeout: 8_000 }).catch(() => null)
    await page.getByRole('button', { name: '备份并释放草稿键' }).click()
    const download = await downloadPromise
    await waitDraft(page, key, '不能覆盖损坏原文')
    const entries = await page.evaluate(() => Object.keys(localStorage)
      .filter((storageKey) => storageKey.startsWith('pim.nativeNoteDraft.v1/'))
      .map((storageKey) => ({ key: storageKey, raw: localStorage.getItem(storageKey) })))
    const recovery = entries.find((entry) => entry.key.includes('/recovery/'))
    assert(recovery?.raw === '{broken-json', '损坏原文没有进入恢复副本')
    assert(download?.suggestedFilename().startsWith('pim-note-draft-'), '未触发损坏草稿下载')
    const recoveredShot = await screenshot(page, '12-corrupt-recovery-and-new-draft')
    await context.close()
    return {
      corruptShot,
      recoveredShot,
      recoveryKey: recovery.key,
      download: download.suggestedFilename(),
    }
  })

  await step('new-note-draft-library-recovery', async () => {
    const server = createServer()
    const identity = { ownerId: OWNER_A }
    const context = await newContext(browser, server, identity)
    let page = await newPage(context)
    await page.goto(`${BASE}/native-notes`, { waitUntil: 'domcontentloaded' })
    await page.getByRole('button', { name: /新建笔记/ }).click()
    const title = '刷新后新建草稿'
    const body = '新笔记正文也要保留'
    await page.getByLabel('笔记标题', { exact: true }).fill(title)
    await page.getByLabel('正文块 1').fill(body)
    await page.evaluate(() => window.dispatchEvent(new Event('pagehide')))
    await page.waitForTimeout(700)
    await page.close()

    page = await newPage(context)
    await page.goto(`${BASE}/native-notes`, { waitUntil: 'domcontentloaded' })
    await page.getByText('本机未提交草稿').first().waitFor({ timeout: 15_000 })
    await page.getByRole('button', { name: /继续编辑/ }).first().click()
    await page.getByLabel('笔记标题', { exact: true }).waitFor({ timeout: 10_000 })
    assert((await page.getByLabel('笔记标题', { exact: true }).inputValue()) === title, '新建笔记草稿标题未恢复')
    assert((await page.getByLabel('正文块 1').inputValue()) === body, '新建笔记草稿正文未恢复')
    assert(await page.getByText('已从当前浏览器恢复未提交草稿。内容尚未保存到服务器。').count() > 0,
      '新建笔记草稿未说明仅在本机')
    const shot = await screenshot(page, '13-new-note-draft-recovered')
    await context.close()
    return { shot, key: draftKey(OWNER_A) }
  })

  const passed = steps.every((item) => item.status === 'PASS')
  writeFileSync(path.join(OUT, 'report.json'), JSON.stringify({
    status: passed ? 'PASS' : 'FAIL',
    head,
    worktreeClean: worktree === '',
    worktreeStatus: worktree,
    base: BASE,
    startedAt,
    finishedAt: new Date().toISOString(),
    steps,
    dialogs,
    navigations,
    consoleErrors,
    apiLog,
    resourceFailures,
  }, null, 2))
  reportWritten = true
  process.stdout.write(`\nB10 Web 本机草稿持久化验收通过：${steps.length}/${steps.length}\n`)
  process.stdout.write(`head=${head} worktree=${worktree === '' ? 'clean' : 'dirty'} evidence=${OUT}\n`)
} catch (error) {
  if (!reportWritten) {
    writeFileSync(path.join(OUT, 'report.json'), JSON.stringify({
      status: 'FAIL',
      head,
      worktreeClean: worktree === '',
      worktreeStatus: worktree,
      base: BASE,
      startedAt,
      finishedAt: new Date().toISOString(),
      steps,
      dialogs,
      navigations,
      consoleErrors,
      apiLog,
      resourceFailures,
      failure: String(error?.stack ?? error),
    }, null, 2))
  }
  process.stderr.write(`\nB10 Web 本机草稿持久化验收失败：${error?.stack ?? error}\n`)
  process.exitCode = 1
} finally {
  await browser.close()
}
