/*
 * A02/A04 真实浏览器验收：真实构建产物 + 真实隔离 API。
 *
 * 与 qa-files-upload.mjs 的差别：业务数据不 mock。列表、搜索、打开来源、返回的
 * 请求与响应全部来自真实 API；Playwright 路由只做两处「获准隔离环境」的故障注入：
 *   1) 搜索结果第 2 页笔记域失败 → 已载入结果与浏览保留 + 原位重试；
 *   2) 旧查询首屏响应迟到 → 界面必须保留新查询结果。
 * 注入点在脚本内 searchRequests 计数器旁，报告里写明只影响 /api/v1/search。
 *
 * 用法：PIM_QA_API_BASE=http://127.0.0.1:5999 node scripts/qa-a02-a04-note-library.mjs [输出目录]
 * 前置：npm run build（需要 dist/）。
 */
import assert from 'node:assert/strict'
import { createHash, randomUUID } from 'node:crypto'
import { createServer } from 'node:http'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { dirname, extname, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'
import { spawnSync } from 'node:child_process'
import { chromium } from 'playwright'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const dist = resolve(root, 'dist')
assert.ok(existsSync(resolve(dist, 'index.html')), '先运行 npm run build')
const out = resolve(process.argv[2] ?? '/tmp/pim-a02-a04-browser')
mkdirSync(out, { recursive: true })
const API_BASE = (process.env.PIM_QA_API_BASE ?? 'http://127.0.0.1:5999').replace(/\/+$/, '')
const tag = randomUUID().slice(0, 8)
const PASSWORD = `Qa-${tag}-Tmp!9`
const sha256 = (value) => createHash('sha256').update(value).digest('hex')
const utc = (year, month, day, hour = 0, minute = 0) => Date.UTC(year, month - 1, day, hour, minute)

const report = {
  boundary:
    '真实构建产物 + 真实隔离 API（一次性 PostgreSQL）。仅第 2 页笔记域失败与旧查询迟到两处'
    + '在浏览器路由层注入；其余请求走真实服务。不冒充真实云端、真机或生产数据。',
  apiBase: API_BASE,
  head: spawnSync('git', ['rev-parse', 'HEAD'], { encoding: 'utf8' }).stdout.trim(),
  worktreeDirty: spawnSync('git', ['status', '--porcelain'], { encoding: 'utf8' }).stdout.trim(),
  startedAt: new Date().toISOString(),
  injectedFaults: [],
  steps: [],
  apiLog: [],
  searchRequests: [],
  consoleErrors: [],
}

function step(name, detail) {
  report.steps.push({ name, status: 'PASS', detail: detail ?? null })
  process.stdout.write(`PASS ${name}\n`)
}

async function run(name, action) {
  try {
    const detail = await action()
    step(name, detail)
    return detail
  } catch (error) {
    report.steps.push({ name, status: 'FAIL', detail: String(error?.stack ?? error) })
    process.stdout.write(`FAIL ${name}\n${error?.stack ?? error}\n`)
    throw error
  }
}

function finish() {
  report.finishedAt = new Date().toISOString()
  writeFileSync(resolve(out, 'report.json'), JSON.stringify(report, null, 2))
}

/* ── 真实 API 客户端 ──────────────────────────────────────────────── */

async function api(method, path, { token, body, raw } = {}) {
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
  const response = await fetch(`${API_BASE}${path}`, { method, headers, body: payload })
  const text = await response.text()
  let parsed = text
  if (text) {
    try {
      parsed = JSON.parse(text)
    } catch {
      parsed = text
    }
  }
  report.apiLog.push(`${method} ${path} → ${response.status}`)
  return { status: response.status, body: parsed }
}

const dataOf = (body) => (body && typeof body === 'object' && 'data' in body ? body.data : body)

async function uploadNote(token, { noteId, title, body, createdAtMillis, rootMillis, revision, baseVersionId }) {
  const versionId = randomUUID()
  const note = {
    schemaVersion: 1,
    id: noteId,
    revision,
    title,
    createdAtMillis,
    blocks: [{ id: randomUUID(), kind: 'markdown', text: body }],
  }
  const inputJson = JSON.stringify({
    schemaVersion: 1,
    id: versionId,
    createdAtMillis: rootMillis,
    note,
    recordings: [],
  })
  const noteRaw = Buffer.from(JSON.stringify(note), 'utf8')
  const markdown = Buffer.from(body, 'utf8')
  const files = [
    { path: 'note.json', kind: 'Document', sha256: sha256(noteRaw), sizeBytes: noteRaw.length },
    { path: 'document.md', kind: 'Markdown', sha256: sha256(markdown), sizeBytes: markdown.length },
  ]
  const begin = await api('POST', '/api/v1/native-notes/versions', {
    token,
    body: {
      versionId,
      noteId,
      baseVersionId: baseVersionId ?? null,
      inputJson,
      manifestJson: JSON.stringify({
        schemaVersion: 1,
        versionId,
        noteId,
        revision,
        inputSha256: sha256(Buffer.from(inputJson, 'utf8')),
        files,
      }),
      storageConsent: true,
    },
  })
  assert.equal(begin.status, 200, `begin 失败 ${begin.status} ${JSON.stringify(begin.body)?.slice(0, 200)}`)
  const upload = dataOf(begin.body)
  const bytes = { 'note.json': noteRaw, 'document.md': markdown }
  for (const file of upload.files ?? []) {
    const rawBytes = bytes[file.path]
    assert.ok(rawBytes, `未知文件 ${file.path}`)
    for (let part = 0; part < file.partCount; part += 1) {
      const piece = rawBytes.subarray(part * 1048576, (part + 1) * 1048576)
      const put = await api(
        'PUT',
        `/api/v1/native-notes/versions/${versionId}/files/${file.index}/parts/${part}`
          + `?sha256=${sha256(piece)}`,
        { token, raw: piece },
      )
      assert.equal(put.status, 200, `分片上传失败 ${put.status}`)
    }
  }
  const complete = await api('POST', `/api/v1/native-notes/versions/${versionId}/complete`, { token })
  assert.equal(complete.status, 200, `complete 失败 ${complete.status}`)
  return versionId
}

async function registerOrLogin() {
  const username = `qa-a02-${tag}`
  const register = await api('POST', '/api/v1/auth/register', {
    body: { username, email: `${username}@example.invalid`, password: PASSWORD, displayName: 'QA 甲' },
  })
  if (register.status === 200 || register.status === 201) {
    const data = dataOf(register.body)
    return { token: data.accessToken, id: data.user?.id, username, mode: 'bootstrap-register' }
  }
  const user = process.env.PIM_QA_USERNAME
  const pass = process.env.PIM_QA_PASSWORD
  assert.ok(user && pass, `引导注册不可用（${register.status}）且没有提供隔离账号环境变量`)
  const login = await api('POST', '/api/v1/auth/login', { body: { username: user, password: pass } })
  assert.equal(login.status, 200, '隔离账号登录失败')
  const data = dataOf(login.body)
  return { token: data.accessToken, id: data.user?.id, username: user, mode: 'env-login' }
}

/* ── 静态产物 + /api 服务端转发（浏览器视角同源，不需要 CORS 白名单） ── */

const mime = {
  '.html': 'text/html; charset=utf-8', '.js': 'text/javascript', '.css': 'text/css',
  '.woff2': 'font/woff2', '.woff': 'font/woff', '.svg': 'image/svg+xml',
  '.json': 'application/json', '.png': 'image/png', '.jpg': 'image/jpeg',
  '.webp': 'image/webp', '.ico': 'image/x-icon',
}

const server = createServer(async (req, res) => {
  const url = new URL(req.url, 'http://127.0.0.1')
  if (url.pathname.startsWith('/api/')) {
    const chunks = []
    for await (const chunk of req) chunks.push(chunk)
    const upstream = await fetch(`${API_BASE}${url.pathname}${url.search}`, {
      method: req.method,
      headers: Object.entries(req.headers)
        .filter(([key]) => !['host', 'content-length', 'connection'].includes(key))
        .flatMap(([key, value]) => (Array.isArray(value) ? value.map((item) => [key, item]) : [[key, value]])),
      body: chunks.length ? Buffer.concat(chunks) : undefined,
    })
    const headers = { 'content-type': upstream.headers.get('content-type') ?? 'application/json' }
    const correlationId = upstream.headers.get('x-correlation-id')
    if (correlationId) headers['x-correlation-id'] = correlationId
    res.writeHead(upstream.status, headers)
    res.end(Buffer.from(await upstream.arrayBuffer()))
    return
  }
  const candidate = resolve(dist, `.${decodeURIComponent(url.pathname)}`)
  const file = existsSync(candidate) && extname(candidate) && candidate.startsWith(dist + sep)
    ? candidate
    : resolve(dist, 'index.html')
  res.setHeader('content-type', mime[extname(file)] ?? 'application/octet-stream')
  res.end(readFileSync(file))
})
await new Promise((done) => server.listen(0, '127.0.0.1', done))
const base = `http://127.0.0.1:${server.address().port}`

/* ── 合成清单：甲两篇正例 + 排序对照 + 分页 + 乙私有篇 ──────────── */

const jia = await registerOrLogin()
report.accounts = { jia }

const yiName = `qa-yi-${tag}`
const yiCreate = await api('POST', '/api/v1/admin/users', {
  token: jia.token,
  body: {
    username: yiName,
    email: `${yiName}@example.invalid`,
    displayName: 'QA 乙',
    password: PASSWORD,
    role: 'user',
  },
})
assert.ok([200, 201].includes(yiCreate.status), `创建乙失败 ${yiCreate.status}`)
const yiLogin = await api('POST', '/api/v1/auth/login', { body: { username: yiName, password: PASSWORD } })
assert.equal(yiLogin.status, 200, '乙登录失败')
report.accounts.yi = { id: dataOf(yiCreate.body)?.id, username: yiName, token: dataOf(yiLogin.body).accessToken }

const NOTES = {
  body: { noteId: randomUUID(), title: '甲·正文定位', createdMillis: utc(2026, 10, 1),
    editedMillis: utc(2026, 11, 3, 2) },
  material: { noteId: randomUUID(), title: '甲·材料定位', createdMillis: utc(2026, 10, 30, 1, 30),
    materialRootMillis: utc(2026, 11, 10) },
  olderLongEdit: { noteId: randomUUID(), title: '甲·排序-先建后改', createdMillis: utc(2026, 10, 5),
    editedMillis: utc(2026, 11, 26) },
  newerShortEdit: { noteId: randomUUID(), title: '甲·排序-后建先改', createdMillis: utc(2026, 11, 20),
    editedMillis: utc(2026, 11, 21) },
  private: { noteId: randomUUID(), title: '乙·私有笔记' },
  paging: [],
}

await run('甲·正文定位：创建 → 正文编辑（真实版本链）', async () => {
  NOTES.body.v1 = await uploadNote(jia.token, {
    noteId: NOTES.body.noteId, title: NOTES.body.title, body: '初稿，尚无关键词。',
    createdAtMillis: NOTES.body.createdMillis, rootMillis: NOTES.body.createdMillis, revision: 1,
  })
  NOTES.body.v2 = await uploadNote(jia.token, {
    noteId: NOTES.body.noteId, title: NOTES.body.title,
    body: '正文含关键词：梯度 在第一段。',
    createdAtMillis: NOTES.body.createdMillis, rootMillis: NOTES.body.editedMillis,
    revision: 2, baseVersionId: NOTES.body.v1,
  })
})

await run('甲·材料定位：创建 → 仅整理（正文不变，材料包根更晚）', async () => {
  const body = '材料篇正文（同含 梯度），整理产物含关键词。'
  NOTES.material.v1 = await uploadNote(jia.token, {
    noteId: NOTES.material.noteId, title: NOTES.material.title, body,
    createdAtMillis: NOTES.material.createdMillis, rootMillis: NOTES.material.createdMillis, revision: 1,
  })
  NOTES.material.v2 = await uploadNote(jia.token, {
    noteId: NOTES.material.noteId, title: NOTES.material.title, body,
    createdAtMillis: NOTES.material.createdMillis, rootMillis: NOTES.material.materialRootMillis,
    revision: 1, baseVersionId: NOTES.material.v1,
  })
})

await run('排序对照两篇：先建后改 / 后建先改', async () => {
  NOTES.olderLongEdit.v1 = await uploadNote(jia.token, {
    noteId: NOTES.olderLongEdit.noteId, title: NOTES.olderLongEdit.title, body: '排序对照一。',
    createdAtMillis: NOTES.olderLongEdit.createdMillis,
    rootMillis: NOTES.olderLongEdit.editedMillis, revision: 1,
  })
  NOTES.newerShortEdit.v1 = await uploadNote(jia.token, {
    noteId: NOTES.newerShortEdit.noteId, title: NOTES.newerShortEdit.title, body: '排序对照二。',
    createdAtMillis: NOTES.newerShortEdit.createdMillis,
    rootMillis: NOTES.newerShortEdit.editedMillis, revision: 1,
  })
})

await run('22 篇分页样本（真实页大小 20 → 两页）', async () => {
  for (let index = 1; index <= 22; index += 1) {
    const noteId = randomUUID()
    const created = utc(2026, 8, 1) + index * 60_000
    await uploadNote(jia.token, {
      noteId, title: `甲·分页${index}`, body: `分页词 第 ${index} 篇`,
      createdAtMillis: created, rootMillis: created, revision: 1,
    })
    NOTES.paging.push({ noteId, title: `甲·分页${index}` })
  }
})

await run('乙·私有篇（同词 梯度）', async () => {
  NOTES.private.v1 = await uploadNote(report.accounts.yi.token, {
    noteId: NOTES.private.noteId, title: NOTES.private.title,
    body: '乙的私有内容：梯度 只属于乙。',
    createdAtMillis: utc(2026, 11, 2, 11), rootMillis: utc(2026, 11, 2, 11), revision: 1,
  })
})

report.notes = NOTES
writeFileSync(resolve(out, 'notes.json'), JSON.stringify(NOTES, null, 2))

/* ── 浏览器 ──────────────────────────────────────────────────────── */

let browser

async function newContext(token, faults = {}) {
  const context = await browser.newContext({ viewport: { width: 1440, height: 950 }, serviceWorkers: 'block' })
  await context.addInitScript(({ access }) => localStorage.setItem('pim.accessToken', access), { access: token })
  await context.route('**/api/v1/search*', async (route) => {
    const url = new URL(route.request().url())
    const pageNo = Number(url.searchParams.get('page') ?? '1')
    const query = url.searchParams.get('q') ?? ''
    report.searchRequests.push({ query, page: pageNo, at: new Date().toISOString() })
    if (faults.failPageTwo?.enabled && pageNo === 2) {
      faults.failPageTwo.hits += 1
      const body = {
        code: 0,
        message: 'ok',
        data: {
          query,
          scope: 'note',
          match: 'all',
          sort: url.searchParams.get('sort') ?? 'relevance',
          page: 2,
          pageSize: 20,
          totalCount: faults.failPageTwo.totalCount,
          totalPages: 2,
          generatedAt: new Date().toISOString(),
          items: [],
          groups: [{
            domain: 'note', label: '笔记', totalCount: 0, items: [],
            failure: { code: '50301', message: '笔记服务暂时不可用（隔离注入）',
              correlationId: 'corr-injected-page2', retryable: true },
          }],
        },
        timestamp: new Date().toISOString(),
      }
      await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) })
      return
    }
    if (faults.lateFirstPage?.query === query && pageNo === 1) {
      await new Promise((done) => setTimeout(done, faults.lateFirstPage.ms))
    }
    await route.continue()
  })
  const page = await context.newPage()
  page.on('console', (message) => {
    if (message.type() === 'error') report.consoleErrors.push(message.text())
  })
  page.on('pageerror', (error) => report.consoleErrors.push(String(error)))
  return page
}

const labelFor = (page, millis) => page.evaluate((value) => {
  const date = new Date(value)
  const pad = (item) => String(item).padStart(2, '0')
  return `${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}`
}, millis)

const cardText = async (page, noteId) => {
  const card = page.locator(`article[data-note-id="${noteId}"]`)
  await card.waitFor({ state: 'visible', timeout: 25_000 })
  return (await card.innerText()).replace(/\s+/g, ' ')
}

const listOrder = (page) => page.$$eval('article[data-note-id]', (nodes) =>
  nodes.map((node) => node.getAttribute('data-note-id')))

try {
  browser = await chromium.launch()
  const page = await newContext(jia.token)

  await run('列表：每张卡片同时显示创建与最后编辑时间（真实 API 数据）', async () => {
    await page.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
    const bodyCard = await cardText(page, NOTES.body.noteId)
    const created = await labelFor(page, NOTES.body.createdMillis)
    const edited = await labelFor(page, NOTES.body.editedMillis)
    assert.ok(bodyCard.includes(`创建 ${created}`), `创建时间不符：${bodyCard}`)
    assert.ok(bodyCard.includes(`最后编辑 ${edited}`), `最后编辑应为正文编辑 11-03：${bodyCard}`)
    assert.ok(bodyCard.includes('无录音'), `无录音应明确表达：${bodyCard}`)
    const materialCard = await cardText(page, NOTES.material.noteId)
    const materialCreated = await labelFor(page, NOTES.material.createdMillis)
    const materialModified = await labelFor(page, NOTES.material.materialRootMillis)
    assert.ok(materialCard.includes(`创建 ${materialCreated}`), `材料篇创建时间不符：${materialCard}`)
    // A02-02 现行缺口如实取证：仅整理把最后编辑读成材料包根时间。
    assert.ok(materialCard.includes(`最后编辑 ${materialModified}`),
      `材料篇最后编辑当前应为材料包根：${materialCard}`)
    await page.screenshot({ path: resolve(out, '01-list-modified-order.png'), fullPage: true })
    return { bodyCard, materialCard, expected: { created, edited, materialCreated, materialModified } }
  })

  await run('切换「最近创建」：两种排序行序相反，双时间保持可见', async () => {
    const modifiedOrder = await listOrder(page)
    const modifiedPair = [modifiedOrder.indexOf(NOTES.olderLongEdit.noteId),
      modifiedOrder.indexOf(NOTES.newerShortEdit.noteId)]
    assert.ok(modifiedPair[0] >= 0 && modifiedPair[0] < modifiedPair[1],
      `最近编辑序应先建后改（11-26）在前：${modifiedOrder}`)
    const subtitleModified = await page.getByText('按最后修改时间排列').isVisible()
    assert.ok(subtitleModified, '默认应显示按最后修改时间排列')
    await page.getByRole('tablist', { name: '笔记排序' }).getByText('最近创建', { exact: true }).click()
    await page.waitForFunction(() => document.body.innerText.includes('最近创建在前'), undefined,
      { timeout: 10_000 })
    const createdOrder = await listOrder(page)
    const createdPair = [createdOrder.indexOf(NOTES.olderLongEdit.noteId),
      createdOrder.indexOf(NOTES.newerShortEdit.noteId)]
    assert.ok(createdPair[0] >= 0 && createdPair[1] >= 0 && createdPair[1] < createdPair[0],
      `最近创建序应后建（11-20）在前：${createdOrder}`)
    const card = await cardText(page, NOTES.olderLongEdit.noteId)
    const created = await labelFor(page, NOTES.olderLongEdit.createdMillis)
    const edited = await labelFor(page, NOTES.olderLongEdit.editedMillis)
    assert.ok(card.includes(`创建 ${created}`) && card.includes(`最后编辑 ${edited}`),
      `切换后双时间应保持可见：${card}`)
    await page.screenshot({ path: resolve(out, '02-list-created-order.png'), fullPage: true })
    return { modifiedOrder, createdOrder, modifiedPair, createdPair, card }
  })

  await run('展开卡片：明细仍显示创建与最后编辑，并给出处理详情', async () => {
    const card = page.locator(`article[data-note-id="${NOTES.body.noteId}"]`)
    const toggle = page.getByRole('button', { name: `展开 ${NOTES.body.title} 的处理详情` })
    await toggle.click()
    const created = await labelFor(page, NOTES.body.createdMillis)
    const edited = await labelFor(page, NOTES.body.editedMillis)
    const text = (await card.innerText()).replace(/\s+/g, ' ')
    assert.ok(text.includes(`创建 ${created}`) && text.includes(`最后编辑 ${edited}`),
      `展开后双时间缺失：${text}`)
    assert.ok(text.includes('上传开始'), `展开后应显示上传时间：${text}`)
    assert.ok(await page.getByRole('button', { name: `收起 ${NOTES.body.title} 的处理详情` }).isVisible(),
      '展开状态应可识别')
    await page.screenshot({ path: resolve(out, '03-list-expanded.png'), fullPage: true })
    return { text: text.slice(0, 400) }
  })

  await run('甲列表看不到乙的私有笔记', async () => {
    const texts = await page.$$eval('article[data-note-id]', (nodes) => nodes.map((node) => node.textContent))
    assert.ok(!texts.some((text) => text?.includes(NOTES.private.title)), '甲列表出现乙私有笔记')
    return { cards: texts.length }
  })

  const search = await newContext(jia.token)
  await run('甲搜索「梯度」：真实命中两篇并标来源', async () => {
    await search.goto(`${base}/search?q=${encodeURIComponent('梯度')}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await search.getByText(NOTES.body.title).waitFor({ state: 'visible', timeout: 25_000 })
    const cards = await search.$$eval('a[href*="/native-notes?note="]', (nodes) => nodes.map((node) => ({
      href: node.getAttribute('href'),
      text: node.textContent?.replace(/\s+/g, ' ').trim(),
    })))
    assert.equal(cards.length, 2, `应命中两篇：${JSON.stringify(cards)}`)
    assert.ok(cards.some((card) => card.href?.includes(NOTES.body.noteId) && card.text?.includes('命中：正文')),
      `正文篇应标来源正文：${JSON.stringify(cards)}`)
    assert.ok(cards.some((card) => card.href?.includes(NOTES.material.noteId)), '材料篇应命中')
    assert.ok(!cards.some((card) => card.href?.includes(NOTES.private.noteId)), '甲搜索出现乙私有笔记')
    await search.screenshot({ path: resolve(out, '04-search-results.png'), fullPage: true })
    return { cards }
  })

  await run('从结果打开正确笔记并定位来源，返回后保留查询与已载入结果', async () => {
    await search.getByRole('link', { name: new RegExp(NOTES.body.title) }).click()
    await search.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    const banner = search.locator('div[role="status"]').filter({ hasText: '来自全文搜索' })
    await banner.first().waitFor({ state: 'visible', timeout: 25_000 })
    const bannerText = await banner.first().innerText()
    assert.ok(bannerText.includes('正文'), `来源应标正文：${bannerText}`)
    const opened = new URL(search.url())
    assert.equal(opened.searchParams.get('note'), NOTES.body.noteId, '打开的笔记身份不符')
    assert.equal(opened.searchParams.get('q'), '梯度', '打开后应保留查询')
    assert.equal(opened.searchParams.get('field'), 'body', '应带命中字段')
    await search.screenshot({ path: resolve(out, '05-opened-from-search.png'), fullPage: true })
    await search.getByRole('link', { name: '返回搜索结果' }).click()
    await search.waitForURL(/\/search\?/, { timeout: 25_000 })
    const returned = new URL(search.url())
    assert.equal(returned.searchParams.get('q'), '梯度', '返回后应保留查询')
    // 返回后搜索页按 URL 里的查询重新加载：等两篇命中都落到位再断言数量。
    await search.waitForFunction(({ bodyId, materialId }) => {
      const hrefs = [...document.querySelectorAll('a[href*="/native-notes?note="]')]
        .map((node) => node.getAttribute('href') ?? '')
      return hrefs.some((href) => href.includes(bodyId))
        && hrefs.some((href) => href.includes(materialId))
    }, { bodyId: NOTES.body.noteId, materialId: NOTES.material.noteId }, { timeout: 25_000 })
    const kept = await search.$$eval('a[href*="/native-notes?note="]', (nodes) => nodes.length)
    assert.equal(kept, 2, '返回后应保留已载入结果')
    await search.screenshot({ path: resolve(out, '06-search-returned.png'), fullPage: true })
    return { bannerText, returnedUrl: search.url(), kept }
  })

  const failPageTwo = { enabled: true, hits: 0, totalCount: NOTES.paging.length }
  const paging = await newContext(jia.token, { failPageTwo })
  await run('第 2 页失败：保留已载入结果与计数，原位重试后不重复不遗漏', async () => {
    await paging.goto(`${base}/search?q=${encodeURIComponent('分页词')}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await paging.getByText(NOTES.paging[0].title, { exact: true }).waitFor({ state: 'visible', timeout: 30_000 })
    const firstPage = await paging.$$eval('a[href*="/native-notes?note="]', (nodes) => nodes.length)
    assert.equal(firstPage, 20, `首页应为 20 条：${firstPage}`)
    assert.ok(await paging.getByText(/已加载 20 \/ 22 条/).isVisible(), '应显示已加载 20 / 22 条')

    await paging.getByRole('button', { name: '加载更多搜索结果' }).click()
    const alert = paging.getByText('笔记服务暂时不可用（隔离注入）')
    await alert.waitFor({ state: 'visible', timeout: 20_000 })
    assert.ok(await paging.getByText(/已保留此前加载的 20 条结果/).isVisible(),
      '应提示已保留此前加载的结果')
    const retained = await paging.$$eval('a[href*="/native-notes?note="]', (nodes) => nodes.length)
    assert.equal(retained, 20, `失败后应保留 20 条：${retained}`)
    assert.equal(failPageTwo.hits, 1, '第 2 页失败应只命中一次注入')
    const scrollBefore = await paging.evaluate(() => {
      const scroller = document.querySelector('.overflow-y-auto')
      return scroller ? { top: scroller.scrollTop } : null
    })
    await paging.screenshot({ path: resolve(out, '07-search-page2-failed.png'), fullPage: true })

    failPageTwo.enabled = false
    await paging.getByRole('button', { name: '重试该领域' }).click()
    await paging.getByText(NOTES.paging[21].title, { exact: true }).waitFor({ state: 'visible', timeout: 30_000 })
    const hrefs = await paging.$$eval('a[href*="/native-notes?note="]', (nodes) => nodes.map((node) => node.getAttribute('href')))
    const unique = new Set(hrefs)
    assert.equal(hrefs.length, 22, `重试后应 22 条：${hrefs.length}`)
    assert.equal(unique.size, 22, '重试后不应重复')
    const missing = NOTES.paging.filter((item) => ![...unique].some((href) => href?.includes(item.noteId)))
    assert.equal(missing.length, 0, `重试后不应遗漏：${JSON.stringify(missing)}`)
    report.injectedFaults.push({
      kind: 'search-page-2-note-domain-failure',
      location: 'Playwright route: /api/v1/search page=2 → note group failure (50301, retryable)',
      hits: failPageTwo.hits, totalCount: failPageTwo.totalCount,
    })
    await paging.screenshot({ path: resolve(out, '08-search-page2-retried.png'), fullPage: true })
    return { firstPage, retained, after: hrefs.length, unique: unique.size, scrollBefore }
  })

  const lateFirstPage = { query: '分页词', ms: 3000 }
  const late = await newContext(jia.token, { lateFirstPage })
  await run('旧查询迟到：界面保留新查询结果，不被旧响应覆盖', async () => {
    await late.goto(`${base}/search?q=${encodeURIComponent('分页词')}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await late.getByRole('textbox', { name: '全局搜索关键词' }).fill('梯度')
    await late.getByRole('button', { name: '搜索', exact: true }).click()
    await late.getByText(NOTES.body.title).waitFor({ state: 'visible', timeout: 25_000 })
    await late.waitForTimeout(4000)
    const titles = await late.$$eval('a[href*="/native-notes?note="]',
      (nodes) => nodes.map((node) => node.textContent?.replace(/\s+/g, ' ').trim()))
    assert.ok(titles.some((text) => text?.includes(NOTES.body.title)), `应保留新结果：${JSON.stringify(titles)}`)
    assert.ok(!titles.some((text) => text?.includes('甲·分页')), `旧结果不得覆盖新结果：${JSON.stringify(titles)}`)
    assert.equal(new URL(late.url()).searchParams.get('q'), '梯度', 'URL 应保留新查询')
    report.injectedFaults.push({
      kind: 'late-first-page-response',
      location: 'Playwright route: /api/v1/search q=分页词 page=1 delayed 3000ms',
      observedQuery: '梯度',
    })
    await late.screenshot({ path: resolve(out, '09-search-late-response.png'), fullPage: true })
    return { titles, url: late.url() }
  })

  const yi = await newContext(report.accounts.yi.token)
  await run('乙搜索「梯度」只命中自己的私有篇', async () => {
    await yi.goto(`${base}/search?q=${encodeURIComponent('梯度')}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await yi.getByText(NOTES.private.title).waitFor({ state: 'visible', timeout: 25_000 })
    const cards = await yi.$$eval('a[href*="/native-notes?note="]', (nodes) => nodes.map((node) => ({
      href: node.getAttribute('href'),
      text: node.textContent?.replace(/\s+/g, ' ').trim(),
    })))
    assert.equal(cards.length, 1, `乙应只命中自己一篇：${JSON.stringify(cards)}`)
    assert.ok(cards[0].href?.includes(NOTES.private.noteId), '乙命中的应是自己的私有篇')
    assert.ok(!cards.some((card) => card.href?.includes(NOTES.body.noteId)), '乙不得命中甲的正文篇')
    await yi.screenshot({ path: resolve(out, '10-search-yi.png'), fullPage: true })
    return { cards }
  })

  await run('乙的列表只有自己的笔记', async () => {
    await yi.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
    await yi.locator('article[data-note-id]').first().waitFor({ state: 'visible', timeout: 25_000 })
    const order = await listOrder(yi)
    assert.deepEqual(order, [NOTES.private.noteId], `乙列表应只有自己的笔记：${order}`)
    await yi.screenshot({ path: resolve(out, '11-list-yi.png'), fullPage: true })
    return { order }
  })

  assert.deepEqual(report.consoleErrors, [], `浏览器控制台错误：${JSON.stringify(report.consoleErrors)}`)
  finish()
  process.stdout.write(`\n全部通过，证据目录：${out}\n`)
} finally {
  finish()
  await browser?.close()
  server.close()
}
