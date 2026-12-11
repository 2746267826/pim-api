/*
 * E02 上传记录真实浏览器验收。
 *
 * 由 qa-a02-a04-note-library.mjs 在同一个真实构建产物、真实 Test API、
 * 一次性 PostgreSQL 和隔离材料目录上调用。业务数据全部经真实 HTTP 路由写入；
 * 只有首败三次 503 由浏览器路由层注入，重试后的记录仍来自真实服务。
 */
import assert from 'node:assert/strict'
import { createHash, randomUUID } from 'node:crypto'
import { spawn } from 'node:child_process'
import { createServer as createNetServer } from 'node:net'
import {
  createWriteStream,
  existsSync,
  mkdirSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { tmpdir } from 'node:os'

const sourcesPath = '/api/v1/native-notes/asr-tasks/sources'
const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '../../..')
const pageSize = 50

function sha256(value) {
  return createHash('sha256').update(value).digest('hex')
}

function redact(value) {
  return String(value)
    .replace(/eyJ[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{20,}/g, '[jwt-redacted]')
    .replace(/E02-[A-Za-z0-9!-]{8,}/g, '[credential-redacted]')
}

function safeMember({ id, username, mode }) {
  return { id, username, mode }
}

async function api(base, method, path, { token, body, raw } = {}) {
  const headers = { accept: 'application/json' }
  if (token) headers.authorization = `Bearer ${token}`
  let payload
  if (raw !== undefined) {
    headers['content-type'] = 'application/octet-stream'
    payload = raw
  } else if (body !== undefined) {
    headers['content-type'] = 'application/json'
    payload = JSON.stringify(body)
  }
  const response = await fetch(`${base}${path}`, { method, headers, body: payload })
  const text = await response.text()
  let parsed = text
  if (text) {
    try {
      parsed = JSON.parse(text)
    } catch {
      parsed = text
    }
  }
  return {
    status: response.status,
    headers: response.headers,
    body: parsed,
  }
}

function dataOf(body) {
  return body && typeof body === 'object' && 'data' in body ? body.data : body
}

async function login(base, username, password) {
  const response = await api(base, 'POST', '/api/v1/auth/login', {
    body: { username, password },
  })
  assert.equal(response.status, 200, `${username} 登录失败：HTTP ${response.status}`)
  return dataOf(response.body)
}

async function createMember(primaryBase, adminToken, name, tag) {
  const username = `e02-${name}-${tag}`
  const password = `E02-${randomUUID()}!9`
  const created = await api(primaryBase, 'POST', '/api/v1/admin/users', {
    token: adminToken,
    body: {
      username,
      email: `${username}@example.invalid`,
      displayName: username,
      password,
      role: 'user',
    },
  })
  assert.ok([200, 201].includes(created.status),
    `创建 E02 隔离账号失败：HTTP ${created.status}`)
  const session = await login(primaryBase, username, password)
  return {
    id: dataOf(created.body)?.id,
    username,
    password,
    token: session.accessToken,
    mode: 'admin-created',
  }
}

function noteJson({ noteId, title, body, revision, createdAtMillis, updatedAtMillis }) {
  return {
    schemaVersion: 1,
    id: noteId,
    revision,
    title,
    createdAtMillis,
    ...(updatedAtMillis === undefined ? {} : { updatedAtMillis }),
    blocks: [{ id: randomUUID(), kind: 'markdown', text: body }],
  }
}

async function uploadNote(base, token, {
  noteId,
  title,
  body = 'E02 受控上传材料',
  revision = 1,
  baseVersionId = null,
  createdAtMillis = Date.now() - 60_000,
  updatedAtMillis = createdAtMillis,
  deferComplete = false,
}) {
  const versionId = randomUUID()
  const note = noteJson({ noteId, title, body, revision, createdAtMillis, updatedAtMillis })
  const inputJson = JSON.stringify({
    schemaVersion: 1,
    id: versionId,
    createdAtMillis,
    note,
    recordings: [],
  })
  const noteRaw = Buffer.from(JSON.stringify(note), 'utf8')
  const markdown = Buffer.from(body, 'utf8')
  const files = [
    { path: 'note.json', kind: 'Document', sha256: sha256(noteRaw), sizeBytes: noteRaw.length },
    { path: 'document.md', kind: 'Markdown', sha256: sha256(markdown), sizeBytes: markdown.length },
  ]
  const bytes = { 'note.json': noteRaw, 'document.md': markdown }
  const manifestJson = JSON.stringify({
    schemaVersion: 1,
    versionId,
    noteId,
    revision,
    inputSha256: sha256(Buffer.from(inputJson, 'utf8')),
    files,
  })
  const begin = await api(base, 'POST', '/api/v1/native-notes/versions', {
    token,
    body: {
      versionId,
      noteId,
      baseVersionId,
      inputJson,
      manifestJson,
      storageConsent: true,
    },
  })
  assert.equal(begin.status, 200,
    `E02 begin 失败：HTTP ${begin.status} ${JSON.stringify(begin.body)?.slice(0, 160)}`)
  const upload = dataOf(begin.body)
  for (const file of upload.files ?? []) {
    const raw = bytes[file.path]
    assert.ok(raw, `E02 未知上传文件 ${file.path}`)
    for (let part = 0; part < file.partCount; part += 1) {
      const piece = raw.subarray(part * 1048576, (part + 1) * 1048576)
      const put = await api(
        base,
        'PUT',
        `/api/v1/native-notes/versions/${versionId}/files/${file.index}/parts/${part}`
          + `?sha256=${sha256(piece)}`,
        { token, raw: piece },
      )
      assert.equal(put.status, 200, `E02 上传分片失败：HTTP ${put.status}`)
    }
  }
  if (!deferComplete) {
    const complete = await api(base, 'POST', `/api/v1/native-notes/versions/${versionId}/complete`, { token })
    assert.equal(complete.status, 200,
      `E02 complete 失败：HTTP ${complete.status} ${JSON.stringify(complete.body)?.slice(0, 160)}`)
  }
  return versionId
}

async function readSourcesPage(base, token, offset) {
  const response = await api(
    base,
    'GET',
    `${sourcesPath}?offset=${offset}&limit=${pageSize}&includeUploading=true`,
    { token },
  )
  assert.equal(response.status, 200, `读取上传来源失败：HTTP ${response.status}`)
  return dataOf(response.body)
}

async function readAllSources(base, token) {
  const first = await readSourcesPage(base, token, 0)
  const items = [...first.items]
  while (items.length < first.total) {
    const page = await readSourcesPage(base, token, items.length)
    assert.equal(page.snapshotId, first.snapshotId, '稳定读取的 snapshotId 不应变化')
    assert.equal(page.total, first.total, '稳定读取的 total 不应变化')
    items.push(...page.items)
  }
  return { ...first, items }
}

function sourceKey(item) {
  return `${item.noteId}/${item.versionId}`
}

async function signIn(page, webBase, member) {
  await page.goto(`${webBase}/native-notes`, { waitUntil: 'domcontentloaded' })
  const loginHeading = page.getByRole('heading', { name: '登录 PIM', exact: true })
  const rootHeading = page.getByRole('heading', { name: '根目录', exact: true })
  const deadline = Date.now() + 30_000
  while (Date.now() < deadline) {
    if (await loginHeading.isVisible().catch(() => false)) break
    if (await rootHeading.isVisible().catch(() => false)) break
    await page.waitForTimeout(200)
  }
  if (await rootHeading.isVisible().catch(() => false)) {
    await logout(page)
  }
  if (await loginHeading.isVisible().catch(() => false)) {
    await page.getByLabel('用户名或邮箱').fill(member.username)
    await page.getByLabel('密码', { exact: true }).fill(member.password)
    await page.getByRole('button', { name: '登录', exact: true }).click()
  }
  await rootHeading.waitFor()
}

async function logout(page) {
  await page.getByTitle('退出登录', { exact: true }).click()
  await page.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
}

async function openAccountHistory(page) {
  const trigger = page.getByRole('button', { name: '更多', exact: true })
  await trigger.click()
  await page.getByRole('menuitem', { name: '上传记录', exact: true }).click()
  const dialog = page.getByRole('dialog', { name: '上传记录' })
  await dialog.waitFor()
  return dialog
}

async function closeDialog(page, dialog) {
  await page.keyboard.press('Escape')
  await dialog.waitFor({ state: 'hidden' })
}

function rowFor(dialog, noteId, versionId) {
  return dialog.locator(`[data-upload-record="${noteId}/${versionId}"]`)
}

async function waitForRecordCount(dialog, count) {
  await dialog.locator('[data-upload-record]').nth(count - 1).waitFor({ timeout: 40_000 })
  assert.equal(await dialog.locator('[data-upload-record]').count(), count)
}

async function rowKeys(dialog) {
  return dialog.locator('[data-upload-record]').evaluateAll((nodes) =>
    nodes.map((node) => node.getAttribute('data-upload-record')))
}

async function freePort() {
  const server = createNetServer()
  await new Promise((done) => server.listen(0, '127.0.0.1', done))
  const port = server.address().port
  await new Promise((done) => server.close(done))
  return port
}

async function waitForHealth(base, child, logStream, timeoutMs = 90_000) {
  const deadline = Date.now() + timeoutMs
  while (Date.now() < deadline) {
    if (child.exitCode !== null) {
      throw new Error(`第二隔离 API 提前退出：code=${child.exitCode}`)
    }
    try {
      const response = await fetch(`${base}/health`)
      if (response.ok) return
    } catch {
      // Not listening yet.
    }
    await new Promise((done) => setTimeout(done, 500))
  }
  logStream.write('\nE02 secondary API health timeout\n')
  throw new Error('第二隔离 API 未在 90 秒内就绪')
}

function retainSecondaryLog(logPath, evidenceOut) {
  if (!evidenceOut || !existsSync(logPath)) return null
  const target = resolve(evidenceOut, 'secondary-api.out.log')
  const safe = Buffer.from(redact(readFileSync(logPath, 'utf8')), 'utf8')
  writeFileSync(target, safe, { mode: 0o600 })
  return {
    name: 'secondary-api.out.log',
    path: target,
    sha256: sha256(safe),
    bytes: safe.length,
  }
}

async function startSecondaryApi(webBase, evidenceOut) {
  const connection = process.env.PIM_TEST_CONN
  const jwtPath = process.env.RUNNER_TEMP
    ? resolve(process.env.RUNNER_TEMP, 'jwt.pem')
    : ''
  if (!connection || !jwtPath || !existsSync(jwtPath)) {
    return {
      status: 'NOT-VERIFIED',
      reason: '缺少 PIM_TEST_CONN 或同一 JWT 私钥，无法在本次 CI 隔离环境启动第二 API。',
    }
  }
  const port = await freePort()
  const base = `http://127.0.0.1:${port}`
  const root = resolve(tmpdir(), `pim-e02-secondary-${randomUUID()}`)
  const logs = resolve(root, 'logs')
  const bootstrap = resolve(root, 'bootstrap')
  const materials = resolve(root, 'materials')
  mkdirSync(logs, { recursive: true, mode: 0o700 })
  mkdirSync(bootstrap, { recursive: true, mode: 0o700 })
  mkdirSync(materials, { recursive: true })
  const logPath = resolve(root, 'secondary-api.out.log')
  const logStream = createWriteStream(logPath, { flags: 'a', mode: 0o600 })
  const child = spawn('dotnet', [
    'run',
    '--project',
    'src/Pim.Api',
    '--no-launch-profile',
    '--no-build',
    '--no-restore',
  ], {
    cwd: repoRoot,
    env: {
      ...process.env,
      ASPNETCORE_ENVIRONMENT: 'Test',
      ASPNETCORE_URLS: base,
      DisableHangfire: 'true',
      ConnectionStrings__DefaultConnection: connection,
      Jwt__PrivateKeyPath: jwtPath,
      DataProtection__KeysPath: process.env.RUNNER_TEMP
        ? resolve(process.env.RUNNER_TEMP, 'dp_keys')
        : resolve(root, 'dp_keys'),
      PIM_LOG_DIR: logs,
      PIM_BOOTSTRAP_LOG_PATH: resolve(bootstrap, 'pim-api-bootstrap.jsonl'),
      NativeNotes__StorageRoot: materials,
      ManagedStorage__Root: resolve(materials, 'binary'),
      Cors__AllowedOrigins: webBase,
    },
    stdio: ['ignore', 'pipe', 'pipe'],
  })
  child.stdout.pipe(logStream, { end: false })
  child.stderr.pipe(logStream, { end: false })
  try {
    await waitForHealth(base, child, logStream)
    return {
      status: 'PASS',
      base,
      child,
      root,
      logPath,
      async stop(evidenceOut) {
        child.kill('SIGTERM')
        const exited = await new Promise((done) => {
          const timer = setTimeout(done, 5_000)
          child.once('exit', () => {
            clearTimeout(timer)
            done(true)
          })
        })
        if (!exited && child.exitCode === null) child.kill('SIGKILL')
        await new Promise((done) => logStream.end(done))
        const retained = retainSecondaryLog(logPath, evidenceOut)
        rmSync(root, { recursive: true, force: true })
        return retained
      },
    }
  } catch (error) {
    child.kill('SIGKILL')
    await new Promise((done) => logStream.end(done))
    return {
      status: 'FAIL',
      base,
      reason: String(error),
      root,
      log: retainSecondaryLog(logPath, evidenceOut),
    }
  }
}

function makeEvidence(out) {
  mkdirSync(out, { recursive: true })
  const report = {
    schemaVersion: 1,
    boundary:
      '真实构建产物、真实 Test API、一次性 PostgreSQL、隔离材料存储。'
      + '业务写入和成功读取均走真实 HTTP；仅场景 4 在缓存重开后注入本轮首败三次 503。'
      + '第二服务器使用同一一次性数据库、同一 JWT 私钥、独立材料与日志目录。',
    startedAt: new Date().toISOString(),
    scenarios: [],
    requests: [],
    responses: [],
    console: [],
    injectedFaults: [],
    assertions: [],
    artifacts: [],
    evidenceIsolation: {
      componentMocks: {
        usedAsProductEvidence: false,
        note: 'Vitest 组件夹具单独运行；本报告只引用 Chromium 对当前构建与真实 API 的操作。',
      },
      historicalRuns: {
        usedAsProductEvidence: false,
        note: '旧 PR #647、旧 head 92c2b6eb359c3f992890cc552f8d5340b639d9f3 与其历史 run '
          + '只用于提取差量和反例，不作为当前 head 证据。',
      },
      currentHeadRequired: true,
    },
  }
  const requestLog = []
  const responseLog = []
  return { report, requestLog, responseLog }
}

function writeEvidence(out, report, requestLog, responseLog) {
  report.finishedAt = new Date().toISOString()
  writeFileSync(resolve(out, 'requests.json'), JSON.stringify(requestLog, null, 2))
  writeFileSync(resolve(out, 'responses.json'), JSON.stringify(responseLog, null, 2))
  writeFileSync(resolve(out, 'report.json'), JSON.stringify(report, null, 2))
  const names = ['report.json', 'requests.json', 'responses.json']
  for (const name of names) {
    const path = resolve(out, name)
    report.artifacts.push({ name, sha256: sha256(readFileSync(path)), bytes: readFileSync(path).length })
  }
  const manifest = {
    head: report.head,
    files: [
      ...report.artifacts,
      ...report.scenarios.flatMap((scenario) => scenario.screenshots ?? []),
    ],
  }
  writeFileSync(resolve(out, 'manifest.json'), JSON.stringify(manifest, null, 2))
}

export async function verifyE02UploadRecords({
  browser,
  webBase,
  primaryBase,
  adminToken,
  evidenceDir,
  head,
  tree,
}) {
  const out = resolve(evidenceDir, 'e02-upload-records')
  const { report, requestLog, responseLog } = makeEvidence(out)
  report.head = head
  report.tree = tree
  report.webBase = webBase
  report.primaryBase = primaryBase
  const tag = randomUUID().slice(0, 8)
  const accounts = {}
  const read = { primary: [], secondary: [] }
  let activePage = null
  let secondary = null
  const responseBodyJobs = []

  function recordRequest(request) {
    const url = new URL(request.url())
    if (!url.pathname.startsWith('/api/')) return
    const entry = {
      at: new Date().toISOString(),
      method: request.method(),
      origin: url.origin,
      path: url.pathname,
      query: Object.fromEntries(url.searchParams),
    }
    requestLog.push(entry)
    report.requests.push(entry)
  }

  function recordResponse(response) {
    const url = new URL(response.url())
    if (!url.pathname.startsWith('/api/')) return
    const entry = {
      at: new Date().toISOString(),
      method: response.request().method(),
      origin: url.origin,
      path: url.pathname,
      query: Object.fromEntries(url.searchParams),
      status: response.status(),
      correlationId: response.headers()['x-correlation-id'] ?? null,
    }
    responseLog.push(entry)
    report.responses.push(entry)
    if (url.pathname === sourcesPath && response.status() === 200) {
      let job
      job = response.json().then((body) => {
        const page = dataOf(body)
        // The A02/A04 harness serves the product and proxies /api through webBase;
        // only the second isolated API has its own direct origin.
        const bucket = secondary?.status === 'PASS' && url.origin === secondary.base
          ? read.secondary
          : read.primary
        entry.body = {
          total: page?.total,
          offset: page?.offset,
          snapshotId: page?.snapshotId,
          items: (page?.items ?? []).map((item) => ({
            noteId: item.noteId,
            versionId: item.versionId,
            title: item.title,
            phase: item.phase,
            isCurrent: item.isCurrent,
            hasConflict: item.hasConflict,
          })),
        }
        bucket.push({
          at: entry.at,
          offset: Number(url.searchParams.get('offset') ?? '0'),
          total: page?.total,
          snapshotId: page?.snapshotId,
          itemCount: page?.items?.length,
          itemKeys: (page?.items ?? []).map(sourceKey),
        })
      }).catch(() => undefined).finally(() => {
        const index = responseBodyJobs.indexOf(job)
        if (index >= 0) responseBodyJobs.splice(index, 1)
      })
      responseBodyJobs.push(job)
    }
  }

  async function flushResponseBodies() {
    while (responseBodyJobs.length > 0) {
      await Promise.all([...responseBodyJobs])
    }
  }

  function watchPage(page) {
    activePage = page
    page.on('request', recordRequest)
    page.on('response', recordResponse)
    page.on('console', (message) => {
      if (message.type() !== 'error' && message.type() !== 'warning') return
      report.console.push({
        at: new Date().toISOString(),
        type: message.type(),
        text: redact(message.text()),
        location: message.location().url,
      })
    })
  }

  async function scenario(name, body) {
    const record = {
      name,
      status: 'PASS',
      startedAt: new Date().toISOString(),
      assertions: [],
      screenshots: [],
    }
    const scenarioOut = resolve(out, `scenario-${report.scenarios.length + 1}`)
    mkdirSync(scenarioOut, { recursive: true })
    report.scenarios.push(record)
    function pass(label, detail = '') {
      const assertion = { label, detail, at: new Date().toISOString() }
      record.assertions.push(assertion)
      report.assertions.push({ scenario: name, ...assertion })
      assert.ok(true)
    }
    try {
      await body({ record, scenarioOut, pass })
    } catch (error) {
      record.status = 'FAIL'
      record.error = redact(error?.stack ?? error)
      record.finishedAt = new Date().toISOString()
      if (activePage) {
        const shot = resolve(scenarioOut, 'failure.png')
        await activePage.screenshot({ path: shot, fullPage: true }).catch(() => undefined)
        if (existsSync(shot)) {
          record.screenshots.push({
            name: `${record.name} failure`,
            path: shot,
            sha256: sha256(readFileSync(shot)),
          })
        }
      }
      throw error
    }
    record.finishedAt = new Date().toISOString()
    const shot = resolve(scenarioOut, 'screen.png')
    await activePage.screenshot({ path: shot, fullPage: true }).catch(() => undefined)
    if (existsSync(shot)) {
      record.screenshots.push({
        name: `${record.name} final screen`,
        path: shot,
        sha256: sha256(readFileSync(shot)),
      })
    }
  }

  let browserContext = null
  try {
    browserContext = await browser.newContext({
      viewport: { width: 1440, height: 960 },
      serviceWorkers: 'block',
    })
    const page = await browserContext.newPage()
    page.setDefaultTimeout(30_000)
    watchPage(page)

    await scenario('E02-1 默认收起、混合阶段账户记录与单篇范围', async ({ record, pass }) => {
      const owner = await createMember(primaryBase, adminToken, 'owner', tag)
      const other = await createMember(primaryBase, adminToken, 'other', tag)
      accounts.owner = safeMember(owner)
      accounts.other = safeMember(other)
      const noteId = randomUUID()
      const title = `E02 处理详情目标 ${tag}`
      const createdAt = Date.now() - 60_000
      const submitted = await uploadNote(primaryBase, owner.token, {
        noteId, title, body: 'E02 已提交版本', revision: 1, createdAtMillis: createdAt,
      })
      const uploading = await uploadNote(primaryBase, owner.token, {
        noteId, title, body: 'E02 未完成上传', revision: 2, baseVersionId: submitted,
        createdAtMillis: createdAt + 1_000, deferComplete: true,
      })
      const submittedCurrent = await uploadNote(primaryBase, owner.token, {
        noteId, title, body: 'E02 当前提交版本', revision: 3, baseVersionId: submitted,
        createdAtMillis: createdAt + 2_000,
      })
      const conflict = await uploadNote(primaryBase, owner.token, {
        noteId, title, body: 'E02 冲突候选', revision: 4, baseVersionId: submitted,
        createdAtMillis: createdAt + 3_000,
      })
      const siblingId = randomUUID()
      const sibling = await uploadNote(primaryBase, owner.token, {
        noteId: siblingId, title: `E02 同账户其他笔记 ${tag}`, body: 'E02 其他笔记',
        revision: 1, createdAtMillis: createdAt + 4_000,
      })
      const otherNoteId = randomUUID()
      const otherVersion = await uploadNote(primaryBase, other.token, {
        noteId: otherNoteId, title: `E02 乙账号私有 ${tag}`, body: 'E02 乙账号私有',
        revision: 1, createdAtMillis: createdAt + 5_000,
      })
      const expected = await readAllSources(primaryBase, owner.token)
      record.expectedOrder = expected.items.map(sourceKey)
      record.versionPhases = expected.items
        .filter((item) => item.noteId === noteId)
        .map((item) => ({ versionId: item.versionId, phase: item.phase, isCurrent: item.isCurrent }))

      const requestStart = requestLog.length
      await signIn(page, webBase, owner)
      await page.locator(`article[data-note-id="${noteId}"]`).waitFor()
      assert.equal(
        requestLog.slice(requestStart).filter((item) => item.path === sourcesPath).length,
        0,
        '默认进入笔记库不应读取上传记录',
      )
      pass('默认只显示笔记，未请求 sources')

      const dialog = await openAccountHistory(page)
      await rowFor(dialog, noteId, conflict).waitFor({ timeout: 40_000 })
      const keys = await rowKeys(dialog)
      assert.deepEqual(keys, record.expectedOrder, '账户记录应按服务端稳定快照顺序完整显示')
      assert.equal(keys.length, expected.items.length)
      pass('打开“更多 → 上传记录”后请求并显示完整账户历史', `${keys.length} 条`)
      assert.equal(await dialog.locator(`[data-upload-record="${siblingId}/${sibling}"]`).count(), 1)
      assert.equal(await dialog.locator(`[data-upload-record="${otherNoteId}/${otherVersion}"]`).count(), 0)
      pass('账户列表按 owner 隔离，不混入另一账号')
      assert.equal(await rowFor(dialog, noteId, uploading).getByText('未完成上传', { exact: true }).count(), 1)
      assert.equal(await rowFor(dialog, noteId, conflict).getByText('冲突候选', { exact: true }).count(), 1)
      assert.equal(await rowFor(dialog, noteId, submittedCurrent).getByText('当前版', { exact: true }).count(), 1)
      pass('Uploading、已提交当前版、历史版和 Conflict 均可回看')
      assert.equal(
        await dialog.locator(`[data-upload-phase="Failed"]`).count(),
        0,
        '当前来源契约未提供 Failed 生产状态；不能伪造真实证词',
      )
      record.evidenceGaps = [{
        item: 'Failed 上传版本',
        status: 'NOT-VERIFIED',
        reason: 'GET /api/v1/native-notes/asr-tasks/sources 的 NoteAsrSourceDto.phase '
          + '由材料账本 Uploading|Uploaded|Conflict 投影；当前 master 没有 Failed 生产写入路径。',
      }]

      await closeDialog(page, dialog)
      const afterClose = requestLog.length
      const reopened = await openAccountHistory(page)
      await rowFor(reopened, noteId, conflict).waitFor({ timeout: 40_000 })
      assert.ok(requestLog.slice(afterClose).some((item) => item.path === sourcesPath),
        '重新打开账户入口应重新读取，而不是改变入口语义')
      pass('关闭后重新打开仍必须从“更多”入口进入并重新读取')
      await closeDialog(page, reopened)

      const scopedStart = requestLog.length
      const card = page.locator(`article[data-note-id="${noteId}"]`)
      await card.getByRole('button', { name: `展开 ${title} 的处理详情`, exact: true }).click()
      await card.getByRole('button', { name: '查看本篇上传记录', exact: true }).click()
      const scoped = page.getByRole('dialog', { name: '上传记录' })
      await scoped.waitFor()
      await rowFor(scoped, noteId, conflict).waitFor()
      const scopedKeys = await rowKeys(scoped)
      assert.deepEqual(scopedKeys, [
        `${noteId}/${conflict}`,
        `${noteId}/${submittedCurrent}`,
        `${noteId}/${uploading}`,
        `${noteId}/${submitted}`,
      ])
      assert.equal(await scoped.locator(`[data-upload-record="${siblingId}/${sibling}"]`).count(), 0)
      assert.equal(requestLog.slice(scopedStart).filter((item) => item.path === sourcesPath).length, 0)
      assert.equal(await scoped.getByRole('button', { name: '查看全部上传记录', exact: true }).count(), 0,
        '单篇弹窗必须没有切到账户上传记录的第二入口')
      assert.ok(requestLog.slice(scopedStart)
        .some((item) => item.path === `/api/v1/native-notes/${noteId}/versions`),
      '单篇入口必须只读取目标 noteId 的 versions')
      pass('单篇“查看本篇上传记录”只显示目标 noteId，无账户切换入口，且不请求账户 sources')
      await closeDialog(page, scoped)

      const scopedReopenStart = requestLog.length
      await card.getByRole('button', { name: '查看本篇上传记录', exact: true }).click()
      const reopenedScoped = page.getByRole('dialog', { name: '上传记录' })
      await reopenedScoped.waitFor()
      await rowFor(reopenedScoped, noteId, conflict).waitFor()
      assert.equal(await reopenedScoped.getByRole('button', {
        name: '查看全部上传记录',
        exact: true,
      }).count(), 0, '重新打开单篇弹窗仍不得出现账户入口')
      assert.equal(requestLog.slice(scopedReopenStart)
        .filter((item) => item.path === sourcesPath).length, 0,
      '重新打开单篇弹窗不得请求账户 sources')
      assert.ok(requestLog.slice(scopedReopenStart)
        .some((item) => item.path === `/api/v1/native-notes/${noteId}/versions`),
      '重新打开单篇弹窗仍只读取目标 noteId 的 versions')
      pass('关闭重开单篇弹窗仍只有目标 versions，没有第二账户入口')
      record.rows = {
        account: keys.length,
        scoped: scopedKeys.length,
        targetVersions: [conflict, submittedCurrent, uploading, submitted],
      }
      await closeDialog(page, reopenedScoped)
    })

    await scenario('E02-2 三页快照中插入版本：不混页、全部 versionId 唯一、current 唯一', async ({
      record,
      pass,
    }) => {
      const owner = await createMember(primaryBase, adminToken, 'paging', tag)
      accounts.paging = safeMember(owner)
      const secondSession = await login(primaryBase, owner.username, owner.password)
      const noteId = randomUUID()
      const title = `E02 三页历史 ${tag}`
      const created = Date.now() - 600_000
      let current = null
      const versionIds = []
      for (let index = 1; index <= 110; index += 1) {
        current = await uploadNote(primaryBase, owner.token, {
          noteId,
          title,
          body: `E02 三页历史 v${index}`,
          revision: index,
          baseVersionId: current,
          createdAtMillis: created + index * 1_000,
        })
        versionIds.push(current)
        if (index % 10 === 0) await new Promise((done) => setTimeout(done, 10))
      }
      let inserted = false
      let insertedVersion = null
      await page.route((url) => url.pathname === sourcesPath, async (route) => {
        const url = new URL(route.request().url())
        if (!inserted && Number(url.searchParams.get('offset') ?? '0') === pageSize) {
          inserted = true
          insertedVersion = await uploadNote(primaryBase, secondSession.accessToken, {
            noteId,
            title,
            body: 'E02 第二授权会话插入版本',
            revision: 111,
            baseVersionId: current,
            createdAtMillis: created + 111_000,
          })
        }
        await route.continue()
      })
      await signIn(page, webBase, owner)
      await page.locator(`article[data-note-id="${noteId}"]`).waitFor()
      const dialog = await openAccountHistory(page)
      await waitForRecordCount(dialog, 111)
      assert.equal(inserted, true, '第二页读取前应真实插入一个新版本')
      const keys = await rowKeys(dialog)
      assert.equal(new Set(keys).size, 111, '所有 noteId/versionId 键必须唯一')
      assert.equal(new Set(keys.map((key) => key.split('/')[1])).size, 111,
        '所有 versionId 必须唯一')
      assert.equal(await dialog.locator('[data-upload-current="true"]').count(), 1,
        '同一笔记只能有一个确认后的当前版')
      await rowFor(dialog, noteId, insertedVersion).waitFor()
      const total = Number(await dialog.locator('[aria-label="上传记录列表"]').getAttribute('data-upload-total'))
      assert.equal(total, 111)
      pass('跨三页稳定集合完整显示 111 个唯一版本，当前版唯一')
      await flushResponseBodies()
      const stableSnapshot = await dialog.locator('[aria-label="上传记录列表"]').getAttribute('data-upload-snapshot')
      assert.ok(stableSnapshot)
      const sourceReads = read.primary.filter((item) => item.itemKeys?.some((key) => key.includes(noteId)))
      const snapshots = [...new Set(sourceReads.map((item) => item.snapshotId))]
      assert.ok(snapshots.length >= 2, '插页前后必须观察到不同 snapshotId')
      const stablePages = sourceReads.filter((item) => item.snapshotId === stableSnapshot)
      assert.ok(stablePages.some((item) => item.offset === 0))
      assert.ok(stablePages.some((item) => item.offset === pageSize))
      assert.ok(stablePages.some((item) => item.offset === pageSize * 2))
      pass('最终页面只使用同一个 snapshotId 覆盖 offset=0/50/100',
        `${snapshots.length} 个临时快照被拒收`)
      const finalServer = await readAllSources(primaryBase, owner.token)
      assert.deepEqual(keys, finalServer.items.map(sourceKey),
        '页面最终键序必须与稳定服务端集合一致')
      pass('页面最终集合与服务端稳定快照逐键一致')
      record.snapshotIds = snapshots
      record.stableSnapshotId = stableSnapshot
      record.insertedVersion = insertedVersion
      record.versionCount = keys.length
      record.currentCount = 1
      await closeDialog(page, dialog)
      await page.unroute((url) => url.pathname === sourcesPath)
    })

    await scenario('E02-2 等总数首尾 current 互换：不能只靠 total 判断稳定', async ({ record, pass }) => {
      const owner = await createMember(primaryBase, adminToken, 'equal-total', tag)
      accounts.equalTotal = safeMember(owner)
      const secondSession = await login(primaryBase, owner.username, owner.password)
      const noteId = randomUUID()
      const title = `E02 等总数首尾 ${tag}`
      const created = Date.now() - 600_000
      let current = null
      let oldest = null
      for (let index = 1; index <= 102; index += 1) {
        current = await uploadNote(primaryBase, owner.token, {
          noteId,
          title,
          body: `E02 等总数 v${index}`,
          revision: index,
          baseVersionId: current,
          createdAtMillis: created + index * 1_000,
        })
        if (index === 1) oldest = current
        if (index % 10 === 0) await new Promise((done) => setTimeout(done, 10))
      }
      const newest = current
      let promoted = false
      await page.route((url) => url.pathname === sourcesPath, async (route) => {
        const url = new URL(route.request().url())
        if (!promoted && Number(url.searchParams.get('offset') ?? '0') === pageSize) {
          promoted = true
          const promote = await api(
            primaryBase,
            'POST',
            `/api/v1/native-notes/versions/${oldest}/promote`,
            {
              token: secondSession.accessToken,
              body: { expectedCurrentVersionId: newest },
            },
          )
          assert.equal(promote.status, 200, `首尾 current 互换失败：HTTP ${promote.status}`)
        }
        await route.continue()
      })
      await signIn(page, webBase, owner)
      await page.locator(`article[data-note-id="${noteId}"]`).waitFor()
      const dialog = await openAccountHistory(page)
      await waitForRecordCount(dialog, 102)
      assert.equal(promoted, true)
      const rows = dialog.locator('[data-upload-record]')
      assert.equal(await rows.first().getAttribute('data-upload-record'), `${noteId}/${newest}`)
      assert.equal(await rows.last().getAttribute('data-upload-record'), `${noteId}/${oldest}`)
      assert.equal(await rows.first().getAttribute('data-upload-current'), 'false')
      assert.equal(await rows.last().getAttribute('data-upload-current'), 'true')
      assert.equal(await dialog.locator('[data-upload-current="true"]').count(), 1)
      const total = Number(await dialog.locator('[aria-label="上传记录列表"]').getAttribute('data-upload-total'))
      assert.equal(total, 102)
      pass('total 保持 102，首尾 current 标记从最新版换到最旧版')
      await flushResponseBodies()
      const stableSnapshot = await dialog.locator('[aria-label="上传记录列表"]').getAttribute('data-upload-snapshot')
      const sourceReads = read.primary.filter((item) => item.itemKeys?.some((key) => key.includes(noteId)))
      const totals = [...new Set(sourceReads.map((item) => item.total))]
      const snapshots = [...new Set(sourceReads.map((item) => item.snapshotId))]
      assert.deepEqual(totals, [102], '并发变化前后 total 必须完全相同')
      assert.ok(snapshots.length >= 2, '仅 current 互换也必须改变 snapshotId')
      assert.ok(sourceReads.filter((item) => item.snapshotId === stableSnapshot)
        .some((item) => item.offset === pageSize))
      pass('服务端 snapshotId 检出等总数首尾变化，页面丢弃混页后收敛')
      record.snapshotIds = snapshots
      record.stableSnapshotId = stableSnapshot
      record.newestVersion = newest
      record.oldestVersion = oldest
      record.totalBeforeAfter = totals
      await closeDialog(page, dialog)
      await page.unroute((url) => url.pathname === sourcesPath)
    })

    await scenario('E02-4 缓存重开三次 503：保留首败、手动重试后仍可回看', async ({
      record,
      pass,
    }) => {
      const owner = await createMember(primaryBase, adminToken, 'retry', tag)
      accounts.retry = safeMember(owner)
      const noteId = randomUUID()
      const versionId = await uploadNote(primaryBase, owner.token, {
        noteId,
        title: `E02 首败恢复 ${tag}`,
        body: 'E02 真实恢复记录',
        revision: 1,
      })
      await signIn(page, webBase, owner)
      await page.locator(`article[data-note-id="${noteId}"]`).waitFor()
      const warm = await openAccountHistory(page)
      await rowFor(warm, noteId, versionId).waitFor()
      assert.equal(await warm.locator('[data-upload-record]').count(), 1)
      pass('先成功读取一次，建立可重开的查询缓存')
      await closeDialog(page, warm)

      const refreshedVersionId = await uploadNote(primaryBase, owner.token, {
        noteId,
        title: `E02 首败恢复 ${tag}`,
        body: 'E02 缓存重开后的真实服务记录',
        revision: 2,
        baseVersionId: versionId,
      })
      const faults = [
        { id: 'e02-read-a', status: 503, message: '隔离首败 A' },
        { id: 'e02-read-b', status: 503, message: '隔离重试失败 B' },
        { id: 'e02-read-c', status: 503, message: '自动重试耗尽 C' },
      ]
      let failures = 0
      let focusFaultArmed = false
      let focusFailures = 0
      await page.route((url) => url.pathname === sourcesPath, async (route) => {
        if (focusFaultArmed) {
          focusFaultArmed = false
          focusFailures += 1
          const fault = {
            id: 'e02-focus-d',
            status: 503,
            message: '聚焦重读临时失败 D',
          }
          report.injectedFaults.push({ scenario: 'E02-4', ...fault, at: new Date().toISOString() })
          await route.fulfill({
            status: 503,
            headers: { 'x-correlation-id': fault.id },
            json: { code: 50301, message: fault.message },
          })
          return
        }
        if (failures >= faults.length) {
          await route.continue()
          return
        }
        const fault = faults[failures]
        failures += 1
        report.injectedFaults.push({ scenario: 'E02-4', ...fault, at: new Date().toISOString() })
        await route.fulfill({
          status: 503,
          headers: { 'x-correlation-id': fault.id },
          json: { code: 50301, message: fault.message },
        })
      })
      const dialog = await openAccountHistory(page)
      await rowFor(dialog, noteId, versionId).waitFor({ timeout: 35_000 })
      await dialog.getByText('上传记录刷新失败', { exact: true }).waitFor({ timeout: 35_000 })
      assert.equal(failures, 3, '全局重试应恰好再试两次')
      assert.equal(await dialog.locator('[data-upload-record]').count(), 1,
        '临时失败不能覆盖已缓存的成功列表')
      const initialText = await dialog.innerText()
      assert.match(initialText, /e02-read-c/)
      assert.match(initialText, /HTTP 503/)
      assert.match(initialText, /50301/)
      pass('缓存重开暴露终止错误 C，同时保留原成功列表')
      await dialog.getByText('首次读取失败（仍可回看）', { exact: true }).click()
      const withFirst = await dialog.innerText()
      assert.match(withFirst, /e02-read-a/)
      assert.match(withFirst, /隔离首败 A/)
      pass('缓存非空时本轮首败 A 仍被记录并可展开回看')
      await dialog.getByRole('button', { name: '重试刷新', exact: true }).click()
      await rowFor(dialog, noteId, refreshedVersionId).getByText('当前版', { exact: true })
        .waitFor({ timeout: 35_000 })
      assert.equal(failures, 3)
      assert.equal(await dialog.locator('[data-upload-record]').count(), 2)
      assert.equal(await dialog.getByText('上传记录刷新失败', { exact: true }).count(), 0)
      pass('手动重试成功后显示真实服务新增的当前版，而非缓存副本')
      await dialog.getByText('上次读取失败（已恢复，仍可回看）', { exact: true }).click()
      const recoveredText = await dialog.innerText()
      assert.match(recoveredText, /e02-read-a/)
      assert.match(recoveredText, /e02-read-c/)
      pass('恢复成功后首败与终止失败均未被抹掉')
      focusFaultArmed = true
      const focusedRead = page.waitForResponse(
        (response) => new URL(response.url()).pathname === sourcesPath && response.status() === 200,
        { timeout: 35_000 },
      )
      await page.evaluate(() => window.dispatchEvent(new Event('visibilitychange')))
      await focusedRead
      assert.equal(focusFailures, 1, '聚焦重读应先命中一次注入的 503 D')
      pass('聚焦重读注入 503 D，随后自动重试成功并回到真实服务')
      await dialog.getByText(/聚焦重读临时失败 D/).first().waitFor({ state: 'attached' })
      const retainedFailures = dialog.locator('details').filter({
        hasText: '上次读取失败（已恢复，仍可回看）',
      })
      await retainedFailures.waitFor()
      const retainedHtml = await retainedFailures.innerHTML()
      assert.match(retainedHtml, /e02-read-a/)
      assert.match(retainedHtml, /e02-read-c/)
      assert.match(retainedHtml, /e02-focus-d/)
      if (!(await retainedFailures.evaluate((element) => element.open))) {
        await retainedFailures.locator('summary').click()
      }
      assert.equal(await retainedFailures.evaluate((element) => element.open), true)
      const retainedText = await retainedFailures.innerText()
      assert.match(retainedText, /e02-read-a/)
      assert.match(retainedText, /e02-read-c/)
      assert.match(retainedText, /e02-focus-d/)
      pass('第二次恢复后首败 A、终止失败 C 与最近失败 D 仍可展开回看')
      record.failures = faults.map((fault) => fault.id)
      record.cachedReopen = true
      record.focusFailure = 'e02-focus-d'
      record.focusFailures = focusFailures
      record.requestCount = 7
      record.rowVersionId = versionId
      record.refreshedVersionId = refreshedVersionId
      await closeDialog(page, dialog)
      await page.unroute((url) => url.pathname === sourcesPath)
    })

    await scenario('E02-3 账号真实退出重登与正式设置页切服后的作用域隔离', async ({
      record,
      pass,
    }) => {
      const ownerA = await createMember(primaryBase, adminToken, 'scope-a', tag)
      const ownerB = await createMember(primaryBase, adminToken, 'scope-b', tag)
      const noteA = randomUUID()
      const versionA = await uploadNote(primaryBase, ownerA.token, {
        noteId: noteA,
        title: `E02 甲账号标记 ${tag}`,
        body: 'E02 account-a-marker',
      })
      const noteB = randomUUID()
      const versionB = await uploadNote(primaryBase, ownerB.token, {
        noteId: noteB,
        title: `E02 乙账号标记 ${tag}`,
        body: 'E02 account-b-marker',
      })
      await signIn(page, webBase, ownerA)
      let dialog = await openAccountHistory(page)
      await rowFor(dialog, noteA, versionA).waitFor()
      assert.equal(await rowFor(dialog, noteB, versionB).count(), 0)
      await closeDialog(page, dialog)
      await logout(page)
      await signIn(page, webBase, ownerB)
      dialog = await openAccountHistory(page)
      await rowFor(dialog, noteB, versionB).waitFor()
      assert.equal(await rowFor(dialog, noteA, versionA).count(), 0)
      assert.doesNotMatch(await dialog.innerText(), /E02 甲账号标记|e02-read-[abc]/)
      pass('同一浏览器真实退出并登录另一账号后，旧 owner 记录和错误详情不可见')
      await closeDialog(page, dialog)
      await logout(page)

      const ownerServer = await createMember(primaryBase, adminToken, 'server-scope', tag)
      const primaryNote = randomUUID()
      const primaryVersion = await uploadNote(primaryBase, ownerServer.token, {
        noteId: primaryNote,
        title: `E02 主服务器标记 ${tag}`,
        body: 'E02 primary-server-marker',
      })
      secondary = await startSecondaryApi(webBase, out)
      record.secondaryApi = {
        status: secondary.status,
        base: secondary.base ?? null,
        reason: secondary.reason ?? null,
        log: secondary.log ?? null,
      }
      report.secondaryApi = record.secondaryApi
      if (secondary.log) report.artifacts.push(secondary.log)
      if (secondary.status !== 'PASS') {
        record.evidenceGaps = [{
          item: '第二隔离 API 切服',
          status: secondary.status,
          reason: secondary.reason,
        }]
        throw new Error(`第二隔离 API 不可用：${secondary.reason ?? secondary.status}`)
      }
      const secondaryNote = randomUUID()
      const secondaryVersion = await uploadNote(secondary.base, ownerServer.token, {
        noteId: secondaryNote,
        title: `E02 次服务器标记 ${tag}`,
        body: 'E02 secondary-server-marker',
      })
      await signIn(page, webBase, ownerServer)
      dialog = await openAccountHistory(page)
      await rowFor(dialog, primaryNote, primaryVersion).waitFor()
      assert.equal(await rowFor(dialog, secondaryNote, secondaryVersion).count(), 0)
      pass('切服前只显示主服务器记录')
      await closeDialog(page, dialog)

      await page.goto(`${webBase}/settings/server`, { waitUntil: 'domcontentloaded' })
      await page.getByLabel('API 地址').fill(secondary.base)
      await page.getByRole('button', { name: '测试连接', exact: true }).click()
      await page.getByText(/已连接 · PIM API/).waitFor()
      await page.getByRole('button', { name: '保存并重新登录', exact: true }).click()
      await page.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
      // The settings form sends an authenticated user back to /settings after
      // re-login. Use the shared sign-in path so the assertion enters the note
      // library through the same guard redirect a user would.
      await signIn(page, webBase, ownerServer)
      dialog = await openAccountHistory(page)
      await rowFor(dialog, secondaryNote, secondaryVersion).waitFor()
      assert.equal(await rowFor(dialog, primaryNote, primaryVersion).count(), 0)
      pass('通过“设置 → 服务器连接 → 保存并重新登录”后只显示目标服务器记录')
      await flushResponseBodies()
      const switchedReads = read.secondary.filter((item) =>
        item.itemKeys?.some((key) => key.includes(secondaryNote)))
      assert.ok(switchedReads.length > 0, '切服后上传记录请求必须来自第二服务器')
      assert.equal(read.secondary.every((item) => item.snapshotId), true)
      pass('第二服务器返回真实 snapshotId，旧服务器请求未进入新作用域')
      record.accountMarker = { a: versionA, b: versionB }
      record.serverMarker = {
        primary: primaryVersion,
        secondary: secondaryVersion,
        primaryNote,
        secondaryNote,
      }
    })
  } finally {
    if (secondary?.status === 'PASS') {
      const retained = await secondary.stop(out)
      if (retained) {
        report.artifacts.push(retained)
        report.secondaryApi.log = retained
      }
    }
    await browserContext?.close().catch(() => undefined)
    report.accounts = accounts
    writeEvidence(out, report, requestLog, responseLog)
  }

  const failed = report.scenarios.filter((item) => item.status !== 'PASS')
  if (failed.length > 0) {
    throw new Error(`E02 浏览器场景失败：${failed.map((item) => item.name).join('；')}`)
  }
  const summary = {
    head: report.head,
    tree: report.tree,
    boundary: report.boundary,
    requestCount: report.requests.length,
    responseCount: report.responses.length,
    injectedFaults: report.injectedFaults.map((fault) => ({
      id: fault.id,
      status: fault.status,
      message: fault.message,
    })),
    scenarios: report.scenarios.map((scenario) => ({
      name: scenario.name,
      status: scenario.status,
      assertions: scenario.assertions.map((assertion) => assertion.label),
      screenshots: scenario.screenshots.map((screenshot) => ({
        file: screenshot.path.split('/').slice(-2).join('/'),
        sha256: screenshot.sha256,
      })),
    })),
    artifacts: report.artifacts.map((artifact) => ({
      file: artifact.name.split('/').pop(),
      sha256: artifact.sha256,
      bytes: artifact.bytes,
    })),
  }
  process.stdout.write(`E02_EVIDENCE_SUMMARY ${JSON.stringify(summary)}\n`)
  return {
    evidenceDir: out,
    scenarios: report.scenarios.map((item) => ({
      name: item.name,
      status: item.status,
      assertions: item.assertions.length,
      screenshots: item.screenshots.length,
    })),
    evidenceGaps: report.scenarios.flatMap((item) => item.evidenceGaps ?? []),
    failed: 0,
  }
}
