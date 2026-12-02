/*
 * A01/E01/F03/Q07 在线正文保存与跨会话读回验收（真实 Web + 真实 API）。
 *
 * 前置：
 *   - 真实 API 已启动，数据库为空（脚本会走公开引导注册首个管理员）；
 *   - 真实构建产物由 vite preview 提供，且 /api 已同源代理到该 API；
 *   - 浏览器由 Playwright 启动，不读取 .env，不接触生产数据。
 *
 * 用法：
 *   PIM_WEB_BASE=http://127.0.0.1:4173 \
 *   PIM_QA_API_BASE=http://127.0.0.1:5999 \
 *   PIM_EVIDENCE_DIR=/tmp/pim-online-note-evidence \
 *   node scripts/qa-online-note-save.mjs
 *
 * 报告只写 noteId/versionId、步骤与截图路径；不写 token、密码或完整响应。
 */
import { createHash, randomUUID } from 'node:crypto'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { chromium } from 'playwright'
import { strFromU8, unzipSync } from 'fflate'

const WEB_BASE = (process.env.PIM_WEB_BASE ?? 'http://127.0.0.1:4173').replace(/\/+$/, '')
const API_BASE = (process.env.PIM_QA_API_BASE ?? 'http://127.0.0.1:5999').replace(/\/+$/, '')
const OUT = process.env.PIM_EVIDENCE_DIR ?? '/tmp/pim-online-note-evidence'

mkdirSync(OUT, { recursive: true })

const suffix = `${Date.now().toString(36)}${Math.random().toString(36).slice(2, 8)}`
const ownerUsername = `qa-note-owner-${suffix}`
const ownerPassword = `PimQa-${suffix}-Owner!9`
const otherUsername = `qa-note-other-${suffix}`
const otherPassword = `PimQa-${suffix}-Other!9`
const noteTitle = `在线验收甲 ${suffix}`
const noteBody = `甲的第一版正文 ${suffix}`
const secondTitle = `在线验收甲第二版 ${suffix}`
const secondBody = `甲的第二版正文 ${suffix}`
const conflictTitle = `在线验收甲冲突候选 ${suffix}`
const conflictBody = `甲的冲突候选正文 ${suffix}`
const historyTitle = `在线验收甲历史 ${suffix}`
const historyBody = `甲在选边后的合法续写 ${suffix}`

const checks = []
const screenshots = []
const consoleErrors = []
const pageErrors = []
const ids = {}
const startedAt = new Date().toISOString()

function assert(condition, message) {
  if (!condition) throw new Error(message)
}

async function check(name, action) {
  try {
    const detail = await action()
    checks.push({ name, status: 'PASS', detail: detail ?? null })
    process.stdout.write(`PASS ${name}\n`)
    return detail
  } catch (error) {
    checks.push({ name, status: 'FAIL', detail: String(error?.stack ?? error) })
    process.stdout.write(`FAIL ${name}: ${error?.message ?? error}\n`)
    throw error
  }
}

function dataOf(payload) {
  if (payload && typeof payload === 'object' && !Array.isArray(payload) && 'data' in payload) {
    return payload.data
  }
  return payload
}

async function api(method, urlPath, { token, body, raw = false } = {}) {
  const headers = { accept: 'application/json' }
  if (body !== undefined) headers['content-type'] = 'application/json'
  if (token) headers.authorization = `Bearer ${token}`
  const response = await fetch(API_BASE + urlPath, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  if (raw) {
    return {
      status: response.status,
      contentType: response.headers.get('content-type') ?? '',
      bytes: new Uint8Array(await response.arrayBuffer()),
    }
  }
  const text = await response.text()
  let json = null
  try {
    json = text ? JSON.parse(text) : null
  } catch {
    // 保留原始 text 供失败详情使用
  }
  return { status: response.status, json, text }
}

function brief(value, limit = 240) {
  const text = typeof value === 'string' ? value : JSON.stringify(value)
  return (text ?? '').slice(0, limit)
}

function sha256(bytes) {
  return createHash('sha256').update(bytes).digest('hex')
}

function localFingerprint(value) {
  let left = 0xdeadbeef
  let right = 0x41c6ce57
  for (let index = 0; index < value.length; index += 1) {
    const code = value.charCodeAt(index)
    left = Math.imul(left ^ code, 2_654_435_761)
    right = Math.imul(right ^ code, 1_597_334_677)
  }
  left = Math.imul(left ^ (left >>> 16), 2_246_822_507) ^
    Math.imul(right ^ (right >>> 13), 3_266_489_909)
  right = Math.imul(right ^ (right >>> 16), 2_246_822_507) ^
    Math.imul(left ^ (left >>> 13), 3_266_489_909)
  return `${(right >>> 0).toString(16).padStart(8, '0')}${(left >>> 0).toString(16).padStart(8, '0')}`
}

function candidateFingerprint(title, baseVersionId, blocks) {
  return localFingerprint(JSON.stringify({ title, baseVersionId, blocks }))
}

function preservedFilesFromManifest(manifest) {
  return (manifest.files ?? []).map((file) => ({
    path: file.path,
    kind: file.kind,
    sha256: file.sha256,
    sizeBytes: file.sizeBytes,
    ...(file.blockId != null ? { blockId: file.blockId } : {}),
    ...(file.recordingId != null ? { recordingId: file.recordingId } : {}),
    ...(file.segment != null ? { segment: file.segment } : {}),
    ...(file.chunkIndex != null ? { chunkIndex: file.chunkIndex } : {}),
    ...(file.samples != null ? { samples: file.samples } : {}),
  }))
}

/**
 * Build the same persisted binding a real pre-upload freeze writes: exact source input,
 * exact preserved file manifest and exact per-member identities. Used only for fixtures whose
 * server candidate version never formed.
 */
function frozenCandidateFields(inputJson, manifest, candidateVersionId, overrides = {}) {
  const input = JSON.parse(inputJson)
  input.id = candidateVersionId
  if (overrides.title) input.note.title = overrides.title
  if (overrides.blocks) input.note.blocks = overrides.blocks
  const sourceInputJson = JSON.stringify(input)
  return {
    candidateInputSha256: sha256(Buffer.from(sourceInputJson, 'utf8')),
    frozenSourceInputJson: sourceInputJson,
    frozenPreservedFiles: preservedFilesFromManifest(manifest),
    frozenRevision: Number(input.note?.revision ?? 0),
    frozenMembers: overrides.frozenMembers ?? [],
  }
}

function requireStatus(result, expected, label) {
  assert(result.status === expected,
    `${label}: expected ${expected}, got ${result.status} ${brief(result.json ?? result.text)}`)
  return dataOf(result.json)
}

async function receipt(token, versionId) {
  return requireStatus(await api('GET', `/api/v1/native-notes/versions/${versionId}/receipt`, { token }), 200,
    '完整回执')
}

async function current(token, noteId) {
  return requireStatus(await api('GET', `/api/v1/native-notes/${noteId}/current`, { token }), 200,
    '当前版本')
}

async function waitForCurrent(token, noteId, predicate, label, timeoutMs = 60000) {
  const deadline = Date.now() + timeoutMs
  let latest = null
  while (Date.now() < deadline) {
    latest = await current(token, noteId)
    if (predicate(latest)) return latest
    await new Promise((resolve) => setTimeout(resolve, 500))
  }
  throw new Error(`${label}：等待服务器当前版本超时 ${brief(latest)}`)
}

async function versions(token, noteId) {
  return requireStatus(await api('GET', `/api/v1/native-notes/${noteId}/versions`, { token }), 200,
    '版本列表')
}

async function verifyBundle(token, versionId, label) {
  const download = await api('GET', `/api/v1/native-notes/versions/${versionId}/bundle`, { token, raw: true })
  assert(download.status === 200, `${label}: bundle HTTP ${download.status}`)
  assert(download.contentType.startsWith('application/zip'), `${label}: content-type=${download.contentType}`)
  const files = unzipSync(download.bytes)
  assert(files['material-version.json'], `${label}: missing material-version.json`)
  assert(files['materials.json'], `${label}: missing materials.json`)
  const input = JSON.parse(strFromU8(files['material-version.json']))
  const manifest = JSON.parse(strFromU8(files['materials.json']))
  assert(input.id === versionId, `${label}: input id ${input.id} != ${versionId}`)
  assert(manifest.versionId === versionId, `${label}: manifest version ${manifest.versionId} != ${versionId}`)
  const members = []
  const bytesByPath = {}
  for (const file of manifest.files ?? []) {
    const bytes = files[file.path]
    assert(bytes, `${label}: missing member ${file.path}`)
    const digest = sha256(Buffer.from(bytes))
    assert(digest === file.sha256, `${label}: ${file.path} sha ${digest} != ${file.sha256}`)
    assert(bytes.length === file.sizeBytes, `${label}: ${file.path} size ${bytes.length} != ${file.sizeBytes}`)
    members.push({ path: file.path, sha256: digest, sizeBytes: bytes.length })
    bytesByPath[file.path] = Buffer.from(bytes)
  }
  return { input, manifest, members, bytesByPath }
}

async function capture(page, name) {
  const file = path.join(OUT, `${name}.png`)
  await page.screenshot({ path: file })
  screenshots.push(path.basename(file))
}

async function login(context, username, password, label) {
  const page = await context.newPage()
  page.on('dialog', (dialog) => {
    void dialog.accept().catch(() => undefined)
  })
  page.on('console', (message) => {
    if (message.type() === 'error') consoleErrors.push(`${label}: ${message.text().slice(0, 300)}`)
  })
  page.on('pageerror', (error) => pageErrors.push(`${label}: ${String(error).slice(0, 300)}`))
  await page.goto(`${WEB_BASE}/login`, { waitUntil: 'domcontentloaded' })
  await page.locator('#login-username').fill(username)
  await page.locator('#login-password').fill(password)
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForFunction(() => Boolean(localStorage.getItem('pim.accessToken')), null, { timeout: 30000 })
  await page.goto(`${WEB_BASE}/native-notes`, { waitUntil: 'domcontentloaded' })
  await page.getByRole('heading', { name: '笔记库' }).waitFor({ timeout: 30000 })
  return page
}

async function newPage(context, label) {
  const page = await context.newPage()
  page.on('dialog', (dialog) => {
    void dialog.accept().catch(() => undefined)
  })
  page.on('console', (message) => {
    if (message.type() === 'error') consoleErrors.push(`${label}: ${message.text().slice(0, 300)}`)
  })
  page.on('pageerror', (error) => pageErrors.push(`${label}: ${String(error).slice(0, 300)}`))
  return page
}

async function openNotesPage(page) {
  await page.goto(`${WEB_BASE}/native-notes`, { waitUntil: 'domcontentloaded' })
  await page.getByRole('heading', { name: '笔记库' }).waitFor({ timeout: 30000 })
}

async function startNewNote(page, title, body) {
  await page.getByRole('button', { name: '新建笔记' }).first().click()
  await page.locator('input#native-note-title').fill(title)
  await page.locator('textarea[aria-label="正文块 1"]').fill(body)
}

async function openNote(page, noteId, expectedTitle, expectedBody) {
  await page.goto(`${WEB_BASE}/native-notes?note=${noteId}`, { waitUntil: 'domcontentloaded' })
  await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
  await page.waitForFunction((expected) => {
    const element = document.querySelector('input[aria-label="笔记标题"]')
    return element && element.value === expected
  }, expectedTitle, { timeout: 30000 })
  await page.waitForFunction((expected) => {
    const element = document.querySelector('textarea[aria-label="正文块 1"]')
    return element && element.value.includes(expected)
  }, expectedBody, { timeout: 30000 })
}

async function noteInput(currentVersion) {
  const parsed = JSON.parse(currentVersion.inputJson)
  return parsed.note
}

async function draftKeys(page, noteId) {
  return page.evaluate((noteId) => Object.keys(localStorage).filter((key) =>
    key.startsWith('pim.nativeNoteDraft.v1/') && key.endsWith(`/${noteId}`)), noteId)
}

async function candidateDraftKeys(page, noteId) {
  return page.evaluate((noteId) => Object.keys(localStorage).filter((key) =>
    key.startsWith('pim.nativeNoteDraft.v1/') && key.includes(`/${noteId}/candidate/`)), noteId)
}

async function waitForNoDraft(page, noteId) {
  await page.waitForFunction((noteId) => !Object.keys(localStorage).some((key) =>
    key.startsWith('pim.nativeNoteDraft.v1/') && key.endsWith(`/${noteId}`)), noteId, { timeout: 30000 })
}

async function readDraft(page, noteId) {
  return page.evaluate((target) => {
    const key = Object.keys(localStorage).find((item) =>
      item.startsWith('pim.nativeNoteDraft.v1/') && item.endsWith(`/${target}`))
    if (!key) return null
    try {
      return JSON.parse(localStorage.getItem(key))
    } catch {
      return null
    }
  }, noteId)
}

function trackSubmissions(page) {
  const submissions = []
  page.on('request', (request) => {
    if (request.method() !== 'POST') return
    const pathname = new URL(request.url()).pathname
    const clone = pathname.endsWith('/clone')
    if (!clone && !pathname.endsWith('/api/v1/native-notes/versions')) return
    let payload = null
    try {
      payload = request.postDataJSON()
    } catch {
      return
    }
    const material = clone ? payload?.material : payload
    if (!material?.versionId || !material?.noteId || !material?.manifestJson) return
    let inputSha256 = null
    try {
      inputSha256 = JSON.parse(material.manifestJson).inputSha256
    } catch {
      inputSha256 = null
    }
    submissions.push({
      kind: clone ? 'clone' : 'begin',
      versionId: material.versionId,
      noteId: material.noteId,
      baseVersionId: material.baseVersionId ?? null,
      inputSha256,
    })
  })
  return submissions
}

function trackReceiptRequests(page) {
  const versionIds = []
  page.on('request', (request) => {
    const match = new URL(request.url()).pathname.match(/\/versions\/([0-9a-f-]{36})\/receipt$/)
    if (match) versionIds.push(match[1])
  })
  return versionIds
}

async function holdNextReceipt(page) {
  let release = () => undefined
  const hold = new Promise((resolve) => {
    release = resolve
  })
  let seen = false
  let versionId = null
  let markSeen
  const seenPromise = new Promise((resolve) => {
    markSeen = resolve
  })
  const handler = async (route) => {
    const match = new URL(route.request().url()).pathname.match(/\/versions\/([0-9a-f-]{36})\/receipt$/)
    if (!seen && match) {
      seen = true
      versionId = match[1]
      markSeen(versionId)
      await hold
      await route.abort().catch(() => undefined)
      return
    }
    await route.continue().catch(() => undefined)
  }
  await page.route('**/api/v1/native-notes/versions/*/receipt', handler)
  return {
    seen: seenPromise,
    get versionId() {
      return versionId
    },
    release: () => release(),
  }
}

async function routeReceiptFault(page, mode) {
  let remaining = 1
  const versionIds = []
  const handler = async (route) => {
    const match = new URL(route.request().url()).pathname.match(/\/versions\/([0-9a-f-]{36})\/receipt$/)
    if (match) versionIds.push(match[1])
    if (!match || remaining <= 0) {
      await route.continue().catch(() => undefined)
      return
    }
    remaining -= 1
    if (mode === 'http') {
      await route.fulfill({
        status: 503,
        contentType: 'application/json',
        body: JSON.stringify({ code: 50301, message: '隔离验收注入：回执暂时不可读' }),
      }).catch(() => undefined)
      return
    }
    const response = await route.fetch().catch(() => null)
    if (!response) return
    const payload = await response.json()
    payload.data = {
      ...payload.data,
      complete: false,
      files: (payload.data.files ?? []).map((file, index) => index === 0
        ? { ...file, completeParts: Math.max(0, (file.partCount ?? 0) - 1), complete: false }
        : file),
    }
    await route.fulfill({ response, json: payload }).catch(() => undefined)
  }
  await page.route('**/api/v1/native-notes/versions/*/receipt', handler)
  return versionIds
}

async function tamperReceiptDigest(page, versionId, digest) {
  let tamperedCount = 0
  const handler = async (route) => {
    const match = new URL(route.request().url()).pathname.match(/\/versions\/([0-9a-f-]{36})\/receipt$/)
    if (!match || match[1] !== versionId) {
      await route.continue().catch(() => undefined)
      return
    }
    const response = await route.fetch().catch(() => null)
    if (!response) return
    let payload
    try {
      payload = await response.json()
    } catch {
      await route.continue().catch(() => undefined)
      return
    }
    const forged = { ...(payload?.data ?? payload), inputSha256: digest }
    const next = payload && typeof payload === 'object' && !Array.isArray(payload) && 'data' in payload
      ? { ...payload, data: forged }
      : forged
    await route.fulfill({ response, json: next }).catch(() => undefined)
    tamperedCount += 1
  }
  await page.route('**/api/v1/native-notes/versions/*/receipt', handler)
  return {
    get tamperedCount() {
      return tamperedCount
    },
    stop: () => page.unroute('**/api/v1/native-notes/versions/*/receipt', handler)
      .catch(() => undefined),
  }
}

async function uploadNoteMaterial(token, noteId, baseVersionId, title, body) {
  const versionId = randomUUID()
  const blockId = randomUUID()
  const note = {
    schemaVersion: 1,
    id: noteId,
    revision: 1,
    title,
    createdAtMillis: 1,
    blocks: [{ id: blockId, kind: 'markdown', text: body }],
  }
  const noteRaw = Buffer.from(JSON.stringify(note), 'utf8')
  const markdown = Buffer.from(body, 'utf8')
  const inputJson = JSON.stringify({
    schemaVersion: 1,
    id: versionId,
    createdAtMillis: 1,
    note,
    recordings: [],
  })
  const files = [
    { path: 'note.json', kind: 'Document', sha256: sha256(noteRaw), sizeBytes: noteRaw.length },
    { path: 'document.md', kind: 'Markdown', sha256: sha256(markdown), sizeBytes: markdown.length },
  ]
  const manifestJson = JSON.stringify({
    schemaVersion: 1,
    versionId,
    noteId,
    revision: 1,
    inputSha256: sha256(Buffer.from(inputJson, 'utf8')),
    files,
  })
  const started = await api('POST', '/api/v1/native-notes/versions', {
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
  const begun = requireStatus(started, 200, 'API 提交固定材料版本')
  const content = { 'note.json': noteRaw, 'document.md': markdown }
  const partSize = begun.limits.partSizeBytes
  for (const file of begun.files) {
    const raw = content[file.path]
    assert(raw, `API 材料缺少 ${file.path}`)
    for (let part = 0; part < file.partCount; part += 1) {
      const chunk = raw.subarray(part * partSize, Math.min(raw.length, (part + 1) * partSize))
      const response = await fetch(
        `${API_BASE}/api/v1/native-notes/versions/${versionId}/files/${file.index}/parts/${part}?sha256=${sha256(chunk)}`,
        {
          method: 'PUT',
          headers: {
            authorization: `Bearer ${token}`,
            'content-type': 'application/octet-stream',
          },
          body: chunk,
        },
      )
      assert(response.status === 200, `API 分片 ${file.path}#${part} HTTP ${response.status}`)
    }
  }
  const completed = requireStatus(
    await api('POST', `/api/v1/native-notes/versions/${versionId}/complete`, { token }),
    200,
    'API 完成固定材料版本',
  )
  return { versionId, upload: completed }
}

const PNG_ONE_PIXEL = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
  'base64',
)
const PNG_ONE_PIXEL_ALT = Buffer.concat([PNG_ONE_PIXEL, Buffer.from([0])])

/**
 * Upload a fixed material version with a real photo block and (optionally) an ink block.
 * The browser must hydrate these from the version files, so the bytes are the only source.
 */
async function uploadMediaNoteMaterial(token, noteId, baseVersionId, title, body, options = {}) {
  const versionId = randomUUID()
  const markdownId = options.markdownBlockId ?? randomUUID()
  const photoBlockId = options.photoBlockId ?? randomUUID()
  const photoAssetId = options.photoAssetId ?? randomUUID()
  const inkBlockId = options.inkBlockId ?? randomUUID()
  const photoBytes = options.photoBytes ?? PNG_ONE_PIXEL
  const includePhoto = options.includePhoto !== false
  const includeInk = options.includeInk !== false
  const inkBytes = options.inkBytes ?? PNG_ONE_PIXEL
  const ink = options.rawInkJson
    ? JSON.parse(options.rawInkJson)
    : { width: 320, height: 240, strokes: [] }
  const inkJson = options.rawInkJson ?? JSON.stringify(ink)
  const inkHash = sha256(Buffer.from(inkJson))
  const photoPath = `assets/${photoAssetId}.png`
  const inkPath = `assets/${inkBlockId}-${inkHash}.png`
  const blocks = [{ id: markdownId, kind: 'markdown', text: body }]
  if (includePhoto) {
    blocks.push({
      id: photoBlockId,
      kind: 'photo',
      assetId: photoAssetId,
      mimeType: 'image/png',
      sha256: sha256(photoBytes),
    })
  }
  if (includeInk) blocks.push({ id: inkBlockId, kind: 'ink', ink })
  const note = {
    schemaVersion: 1,
    id: noteId,
    revision: 1,
    title,
    createdAtMillis: 1,
    blocks,
  }
  let noteText = JSON.stringify(note)
  let inputText = JSON.stringify({
    schemaVersion: 1,
    id: versionId,
    createdAtMillis: 2,
    note,
    recordings: [],
  })
  if (options.rawInkJson) {
    const canonicalInk = JSON.stringify(ink)
    assert(noteText.includes(canonicalInk), '源 JSON 中的 ink 块不可替换')
    assert(inputText.includes(canonicalInk), '源 input 中的 ink 块不可替换')
    noteText = noteText.replace(canonicalInk, inkJson)
    inputText = inputText.replace(canonicalInk, inkJson)
  }
  const noteRaw = Buffer.from(noteText, 'utf8')
  const rendered = [
    body,
    ...(includePhoto ? [`![照片](${photoPath})`] : []),
    ...(includeInk ? [`![手写卡片](${inkPath})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->`] : []),
  ].join('\n\n')
  const markdown = Buffer.from(rendered, 'utf8')
  const inputJson = inputText
  const files = [
    { path: 'note.json', kind: 'Document', sha256: sha256(noteRaw), sizeBytes: noteRaw.length },
    { path: 'document.md', kind: 'Markdown', sha256: sha256(markdown), sizeBytes: markdown.length },
  ]
  if (includePhoto) {
    files.push({
      path: photoPath,
      kind: 'Photo',
      sha256: sha256(photoBytes),
      sizeBytes: photoBytes.length,
      blockId: photoBlockId,
    })
  }
  if (includeInk) {
    files.push({
      path: inkPath,
      kind: 'InkPreview',
      sha256: sha256(inkBytes),
      sizeBytes: inkBytes.length,
      blockId: inkBlockId,
    })
  }
  const manifestJson = JSON.stringify({
    schemaVersion: 1,
    versionId,
    noteId,
    revision: 1,
    inputSha256: sha256(Buffer.from(inputJson, 'utf8')),
    files,
  })
  const started = await api('POST', '/api/v1/native-notes/versions', {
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
  const begun = requireStatus(started, 200, 'API 提交照片/手写固定材料版本')
  const content = {
    'note.json': noteRaw,
    'document.md': markdown,
    ...(includePhoto ? { [photoPath]: photoBytes } : {}),
    ...(includeInk ? { [inkPath]: inkBytes } : {}),
  }
  const partSize = begun.limits.partSizeBytes
  for (const file of begun.files) {
    const raw = content[file.path]
    assert(raw, `API 材料缺少 ${file.path}`)
    for (let part = 0; part < file.partCount; part += 1) {
      const chunk = raw.subarray(part * partSize, Math.min(raw.length, (part + 1) * partSize))
      const response = await fetch(
        `${API_BASE}/api/v1/native-notes/versions/${versionId}/files/${file.index}/parts/${part}?sha256=${sha256(chunk)}`,
        {
          method: 'PUT',
          headers: {
            authorization: `Bearer ${token}`,
            'content-type': 'application/octet-stream',
          },
          body: chunk,
        },
      )
      assert(response.status === 200, `API 分片 ${file.path}#${part} HTTP ${response.status}`)
    }
  }
  const completed = requireStatus(
    await api('POST', `/api/v1/native-notes/versions/${versionId}/complete`, { token }),
    200,
    'API 完成照片/手写固定材料版本',
  )
  const fileIndex = (target) => files.findIndex((file) => file.path === target)
  return {
    versionId,
    upload: completed,
    note,
    photo: includePhoto
      ? {
        blockId: photoBlockId,
        assetId: photoAssetId,
        path: photoPath,
        sha256: sha256(photoBytes),
        sizeBytes: photoBytes.length,
        fileIndex: fileIndex(photoPath),
        bytes: photoBytes,
      }
      : null,
    ink: includeInk
      ? {
        blockId: inkBlockId,
        path: inkPath,
        sha256: inkHash,
        previewSha256: sha256(inkBytes),
        sizeBytes: inkBytes.length,
        fileIndex: fileIndex(inkPath),
        bytes: inkBytes,
        ink,
        rawInkJson: inkJson,
      }
      : null,
  }
}

let browser
try {
  console.log(`在线笔记真实浏览器验收 web=${WEB_BASE} api=${API_BASE}`)

  const registration = await api('POST', '/api/v1/auth/register', {
    body: {
      username: ownerUsername,
      email: `${ownerUsername}@example.invalid`,
      displayName: 'QA Note Owner',
      password: ownerPassword,
    },
  })
  assert([200, 201].includes(registration.status),
    `引导注册失败（需要空数据库）：HTTP ${registration.status} ${brief(registration.text)}`)
  const ownerSession = dataOf(registration.json)
  const ownerToken = ownerSession?.accessToken
  assert(ownerToken, '引导注册未返回 accessToken')
  ids.ownerUserId = ownerSession?.user?.id ?? null

  const createdOther = await api('POST', '/api/v1/admin/users', {
    token: ownerToken,
    body: {
      username: otherUsername,
      email: `${otherUsername}@example.invalid`,
      displayName: 'QA Note Other',
      password: otherPassword,
      role: 'user',
    },
  })
  assert(createdOther.status === 201, `创建隔离账号乙失败：HTTP ${createdOther.status} ${brief(createdOther.text)}`)
  ids.otherUserId = dataOf(createdOther.json)?.id ?? null
  const otherLogin = await api('POST', '/api/v1/auth/login', {
    body: { username: otherUsername, password: otherPassword },
  })
  assert(otherLogin.status === 200, `隔离账号乙登录失败：HTTP ${otherLogin.status}`)
  const otherToken = dataOf(otherLogin.json)?.accessToken
  assert(otherToken, '账号乙登录未返回 accessToken')

  browser = await chromium.launch({ headless: true })
  const ownerContext = await browser.newContext({ viewport: { width: 1440, height: 1000 } })
  const secondContext = await browser.newContext({ viewport: { width: 1440, height: 1000 } })
  const otherContext = await browser.newContext({ viewport: { width: 1440, height: 1000 } })
  const ownerPage = await login(ownerContext, ownerUsername, ownerPassword, 'owner-a1')
  const secondPage = await login(secondContext, ownerUsername, ownerPassword, 'owner-a2')
  const otherPage = await login(otherContext, otherUsername, otherPassword, 'other-b')

  const noteId = await check('真实 Web 新建笔记并在线保存 → 正文已同步', async () => {
    await ownerPage.getByRole('button', { name: '新建笔记' }).first().click()
    await ownerPage.locator('input#native-note-title').fill(noteTitle)
    await ownerPage.locator('textarea[aria-label="正文块 1"]').fill(noteBody)
    await ownerPage.getByRole('button', { name: '保存笔记' }).first().click()
    await ownerPage.waitForFunction(() => new URL(location.href).searchParams.has('note'), null,
      { timeout: 60000 })
    const id = new URL(ownerPage.url()).searchParams.get('note')
    assert(id, '保存后 URL 未带 note')
    await ownerPage.locator('input#native-note-title').waitFor({ timeout: 30000 })
    ids.noteId = id
    await capture(ownerPage, '01-owner-first-save')
    return id
  })

  const firstVersion = await check('正式服务写入后可读当前版本与固定材料', async () => {
    const currentVersion = await current(ownerToken, noteId)
    const note = await noteInput(currentVersion)
    assert(note?.title === noteTitle, `current title=${note?.title}`)
    assert(note.blocks?.some((block) => block.text === noteBody), 'current body missing')
    ids.firstVersionId = currentVersion.upload.versionId
    return currentVersion
  })

  await check('普通 Uploaded 完整回执可读、允许清理且逐文件完整', async () => {
    const data = await receipt(ownerToken, firstVersion.upload.versionId)
    assert(data.complete === true && data.phase === 'Uploaded', `receipt ${brief(data)}`)
    assert(data.versionId === firstVersion.upload.versionId, 'receipt versionId mismatch')
    assert(data.currentVersionId === firstVersion.upload.versionId, 'receipt current mismatch')
    assert(data.cleanup?.eligible === true && data.cleanup?.state === 'cleanable', `cleanup ${brief(data.cleanup)}`)
    assert(data.files?.length > 0 && data.files.every((file) => file.complete === true), 'files incomplete')
    return { sha: data.inputSha256, files: data.files.length }
  })

  await check('普通 Uploaded 材料包可独立还原 input/manifest 与成员摘要', async () => {
    const bundle = await verifyBundle(ownerToken, firstVersion.upload.versionId, '普通上传')
    assert(bundle.input.note?.title === noteTitle, 'bundle title mismatch')
    return { members: bundle.members.map((member) => member.path) }
  })

  await check('普通 Uploaded 保存后本机草稿被清理', async () => {
    await waitForNoDraft(ownerPage, noteId)
    return { draftKeys: await draftKeys(ownerPage, noteId) }
  })

  await check('同账号第二会话按原 noteId 读回标题与正文', async () => {
    await openNote(secondPage, noteId, noteTitle, noteBody)
    const data = await current(ownerToken, noteId)
    const note = await noteInput(data)
    assert(note.title === noteTitle, 'second session title mismatch')
    await capture(secondPage, '02-second-session-readback')
    return { title: note.title, versionId: data.upload.versionId }
  })

  await check('账号乙按原 noteId 读不到正文且响应不泄露 noteId', async () => {
    await otherPage.goto(`${WEB_BASE}/native-notes?note=${noteId}`, { waitUntil: 'domcontentloaded' })
    await otherPage.getByText('笔记读取失败').waitFor({ timeout: 30000 })
    const pageText = await otherPage.locator('body').innerText()
    assert(!pageText.includes(noteTitle), 'other account page leaked note title')
    assert(!pageText.includes(noteBody), 'other account page leaked note body')
    const denied = await api('GET', `/api/v1/native-notes/${noteId}/current`, { token: otherToken })
    assert(denied.status === 404, `other account current HTTP ${denied.status}`)
    assert(!denied.text.includes(noteId), 'other account response leaked noteId')
    await capture(otherPage, '03-other-account-isolation')
    return { status: denied.status }
  })

  const secondVersion = await check('同账号第二会话编辑保存形成服务器当前版', async () => {
    await openNote(secondPage, noteId, noteTitle, noteBody)
    await secondPage.locator('input#native-note-title').fill(secondTitle)
    await secondPage.locator('textarea[aria-label="正文块 1"]').fill(secondBody)
    await secondPage.getByRole('button', { name: '保存笔记' }).first().click()
    const data = await waitForCurrent(ownerToken, noteId,
      (item) => item.upload.versionId !== firstVersion.upload.versionId &&
        JSON.parse(item.inputJson).note?.title === secondTitle,
      '第二会话保存未成为服务器当前版')
    const note = await noteInput(data)
    assert(note.title === secondTitle, `second version title=${note.title}`)
    assert(data.upload.baseVersionId === firstVersion.upload.versionId, 'second version base mismatch')
    ids.secondVersionId = data.upload.versionId
    await capture(secondPage, '04-second-session-second-version')
    return data
  })

  const conflictVersion = await check('本机基于旧基线保存 → 完整 Conflict，双版和本机原件均保留', async () => {
    await ownerPage.locator('input#native-note-title').fill(conflictTitle)
    await ownerPage.locator('textarea[aria-label="正文块 1"]').fill(conflictBody)
    await ownerPage.getByRole('button', { name: '保存笔记' }).first().click()
    await ownerPage.getByText(/两份内容和本机原件均已保留/).first().waitFor({ timeout: 60000 })
    await ownerPage.getByText('发现内容冲突').first().waitFor({ timeout: 30000 })

    const list = await versions(ownerToken, noteId)
    const candidate = list.find((item) => item.phase === 'Conflict' || item.hasConflict === true)
    assert(candidate, `conflict candidate missing: ${brief(list)}`)
    assert(candidate.isCurrent === false, 'conflict candidate must not be current')
    assert(candidate.baseVersionId === firstVersion.upload.versionId, 'candidate base mismatch')
    ids.conflictVersionId = candidate.versionId

    const keys = await draftKeys(ownerPage, noteId)
    assert(keys.length === 1, `expected one local draft, got ${keys.length}`)
    const stored = await ownerPage.evaluate((key) => JSON.parse(localStorage.getItem(key)), keys[0])
    assert(stored.title === conflictTitle, `local draft title=${stored.title}`)
    assert(stored.baseVersionId === firstVersion.upload.versionId, 'local draft base mismatch')
    assert(stored.candidateVersionId === candidate.versionId, 'local draft candidate mismatch')
    assert(/^[0-9a-f]{64}$/.test(stored.candidateInputSha256 ?? ''),
      `local draft candidate digest=${stored.candidateInputSha256}`)
    ids.candidateInputSha256 = stored.candidateInputSha256
    await capture(ownerPage, '05-owner-conflict-panel')
    return candidate
  })

  await check('Conflict 回执完整但不可清理，且指向原 current 与候选身份', async () => {
    const data = await receipt(ownerToken, conflictVersion.versionId)
    assert(data.complete === true && data.phase === 'Conflict', `conflict receipt ${brief(data)}`)
    assert(data.versionId === conflictVersion.versionId, 'receipt candidate mismatch')
    assert(data.baseVersionId === firstVersion.upload.versionId, 'receipt base mismatch')
    assert(data.currentVersionId === secondVersion.upload.versionId, 'receipt current mismatch')
    assert(data.cleanup?.eligible === false && data.cleanup?.state === 'conflict-unresolved',
      `cleanup ${brief(data.cleanup)}`)
    assert(data.cleanup?.retainReasons?.includes('conflict-unresolved'), 'missing retain reason')
    assert(data.inputSha256 === ids.candidateInputSha256, 'candidate digest differs from local draft')
    assert(data.files?.length > 0 &&
      data.files.every((file) => file.complete === true && file.completeParts === file.partCount),
    `candidate files ${brief(data.files)}`)
    return { sha: data.inputSha256, cleanup: data.cleanup.state }
  })

  await check('实际 current 与候选分别完整，且 current 将同一候选列为可恢复兄弟', async () => {
    const candidateReceipt = await receipt(ownerToken, conflictVersion.versionId)
    const currentReceipt = await receipt(ownerToken, secondVersion.upload.versionId)
    assert(currentReceipt.complete === true && currentReceipt.phase === 'Uploaded',
      `current receipt ${brief(currentReceipt)}`)
    assert(currentReceipt.isCurrent === true &&
      currentReceipt.currentVersionId === secondVersion.upload.versionId,
    'actual current identity mismatch')
    assert(currentReceipt.files?.length > 0 &&
      currentReceipt.files.every((file) => file.complete === true &&
        file.completeParts === file.partCount),
    `actual current files ${brief(currentReceipt.files)}`)
    const sibling = (currentReceipt.conflicts ?? []).find((item) =>
      item.versionId === conflictVersion.versionId)
    assert(sibling && sibling.readable === true, `candidate sibling ${brief(sibling)}`)
    assert(sibling.baseVersionId === firstVersion.upload.versionId, 'sibling base mismatch')
    assert(sibling.inputSha256 === candidateReceipt.inputSha256, 'sibling input sha mismatch')
    assert(sibling.manifestSha256 === candidateReceipt.manifestSha256, 'sibling manifest sha mismatch')
    assert(sibling.fileCount === candidateReceipt.files.length, 'sibling file count mismatch')
    assert(sibling.totalBytes === candidateReceipt.totalBytes, 'sibling total bytes mismatch')
    assert(sibling.files?.length > 0 &&
      sibling.files.every((file) => file.complete === true &&
        file.completeParts === file.partCount),
    `sibling files ${brief(sibling.files)}`)
    return {
      currentVersionId: currentReceipt.versionId,
      candidateVersionId: candidateReceipt.versionId,
    }
  })

  await check('云端两个原始固定包均可按各自 versionId 独立恢复', async () => {
    const currentReceipt = await receipt(ownerToken, secondVersion.upload.versionId)
    const conflictReceipt = await receipt(ownerToken, conflictVersion.versionId)
    assert(currentReceipt.complete === true && conflictReceipt.complete === true, 'receipt completeness')
    const currentBundle = await verifyBundle(ownerToken, secondVersion.upload.versionId, '服务器当前版')
    const conflictBundle = await verifyBundle(ownerToken, conflictVersion.versionId, '冲突候选版')
    assert(currentBundle.manifest.versionId !== conflictBundle.manifest.versionId, 'bundle identities collapsed')
    return {
      current: currentBundle.members.map((member) => member.path),
      conflict: conflictBundle.members.map((member) => member.path),
    }
  })

  await check('另一会话正常读回冲突面板并显式采用候选', async () => {
    await secondPage.reload({ waitUntil: 'domcontentloaded' })
    await secondPage.getByText('发现内容冲突').waitFor({ timeout: 30000 })
    const adopt = secondPage.getByRole('button', { name: '采用这份内容' })
    await adopt.waitFor({ timeout: 30000 })
    await adopt.click()
    await secondPage.getByText(/已采用所选内容/).first().waitFor({ timeout: 60000 })
    const data = await current(ownerToken, noteId)
    const note = await noteInput(data)
    assert(data.upload.versionId === conflictVersion.versionId, 'adopted version is not candidate')
    assert(note.title === conflictTitle, `adopted title=${note.title}`)
    await capture(secondPage, '06-second-session-adopt')
    return { versionId: data.upload.versionId, title: note.title }
  })

  await check('解冲突后完整 Uploaded 回执可读且允许清理', async () => {
    const data = await receipt(ownerToken, conflictVersion.versionId)
    assert(data.complete === true && data.phase === 'Uploaded', `resolved receipt ${brief(data)}`)
    assert(data.isCurrent === true && data.currentVersionId === conflictVersion.versionId, 'receipt not current')
    assert(data.cleanup?.eligible === true && data.cleanup?.state === 'cleanable', `cleanup ${brief(data.cleanup)}`)
    const repeated = await receipt(ownerToken, conflictVersion.versionId)
    assert(repeated.inputSha256 === data.inputSha256, 'repeat input sha changed')
    assert(repeated.manifestSha256 === data.manifestSha256, 'repeat manifest sha changed')
    assert(JSON.stringify(repeated.cleanup) === JSON.stringify(data.cleanup), 'repeat cleanup changed')
    return { sha: data.inputSha256, cleanup: data.cleanup.state }
  })

  await check('未被选中的旧 current 仍完整可恢复并按 Uploaded 规则可清理', async () => {
    const data = await receipt(ownerToken, secondVersion.upload.versionId)
    assert(data.complete === true && data.phase === 'Uploaded' && data.isCurrent === false,
      `old current receipt ${brief(data)}`)
    assert(data.cleanup?.eligible === true, `old current cleanup ${brief(data.cleanup)}`)
    await verifyBundle(ownerToken, secondVersion.upload.versionId, '未被选中的旧 current')
    return { versionId: secondVersion.upload.versionId, cleanup: data.cleanup.state }
  })

  const historyVersion = await check('选边后合法保存在同账号第二会话生效，已选候选成为历史 Uploaded', async () => {
    await openNote(secondPage, noteId, conflictTitle, conflictBody)
    await secondPage.locator('input#native-note-title').fill(historyTitle)
    await secondPage.locator('textarea[aria-label="正文块 1"]').fill(historyBody)
    await secondPage.getByRole('button', { name: '保存笔记' }).first().click()
    const data = await waitForCurrent(ownerToken, noteId,
      (item) => item.upload.versionId !== conflictVersion.versionId &&
        JSON.parse(item.inputJson).note?.title === historyTitle,
      '选边后的合法续写未成为服务器当前版')
    assert(data.upload.baseVersionId === conflictVersion.versionId, 'follow-up base mismatch')
    const historical = await receipt(ownerToken, conflictVersion.versionId)
    assert(historical.complete === true && historical.phase === 'Uploaded',
      `historical receipt ${brief(historical)}`)
    assert(historical.isCurrent === false &&
      historical.currentVersionId === data.upload.versionId,
    'historical candidate still appears current')
    assert(historical.cleanup?.eligible === true, `historical cleanup ${brief(historical.cleanup)}`)
    await verifyBundle(ownerToken, conflictVersion.versionId, '历史 Uploaded 候选')
    ids.historyVersionId = data.upload.versionId
    await capture(secondPage, '07-second-session-history-after-adopt')
    return data
  })

  await check('持有本机原件的设备正常读回后，按完整 Uploaded 回执清理本机草稿', async () => {
    const before = await draftKeys(ownerPage, noteId)
    assert(before.length === 1, 'expected local draft before readback')
    await ownerPage.reload({ waitUntil: 'domcontentloaded' })
    await ownerPage.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await ownerPage.waitForFunction((expected) => {
      const element = document.querySelector('input[aria-label="笔记标题"]')
      return element && element.value === expected
    }, historyTitle, { timeout: 30000 })
    await waitForNoDraft(ownerPage, noteId)
    const bodyText = await ownerPage.locator('body').innerText()
    assert(!bodyText.includes('本机草稿基于旧版本'), 'stale draft warning still visible after cleanup')
    await ownerPage.reload({ waitUntil: 'domcontentloaded' })
    await openNote(ownerPage, noteId, historyTitle, historyBody)
    await waitForNoDraft(ownerPage, noteId)
    await capture(ownerPage, '08-owner-readback-after-resolution')
    return {
      draftKeys: await draftKeys(ownerPage, noteId),
      candidateVersionId: conflictVersion.versionId,
      currentVersionId: historyVersion.upload.versionId,
    }
  })

  await check('跨账号隔离在解冲突后仍成立', async () => {
    const denied = await api('GET', `/api/v1/native-notes/versions/${conflictVersion.versionId}/receipt`,
      { token: otherToken })
    assert(denied.status === 404, `other account receipt HTTP ${denied.status}`)
    assert(!denied.text.includes(noteId), 'other account receipt leaked noteId')
    return { status: denied.status }
  })

  console.log('\n[新增] Q07/F03 在途关闭、摘要错配与回执重试')

  const inflightTitle = `在途普通候选 ${suffix}`
  const inflightBody = `在途普通候选正文 ${suffix}`
  let inflightNoteId = ''
  let inflightCandidateId = ''
  let inflightFrozenSha = ''
  let inflightDraftRaw = ''
  const inflightPage = await newPage(ownerContext, 'owner-inflight-close')
  await openNotesPage(inflightPage)

  await check('首个上传请求前已持久化冻结候选与摘要，服务端提交后回执前关闭', async () => {
    const submissions = trackSubmissions(inflightPage)
    const hold = await holdNextReceipt(inflightPage)
    await startNewNote(inflightPage, inflightTitle, inflightBody)
    const beginRequest = inflightPage.waitForRequest((request) => {
      const pathname = new URL(request.url()).pathname
      return request.method() === 'POST' && pathname.endsWith('/api/v1/native-notes/versions')
    }, { timeout: 60000 })
    await inflightPage.getByRole('button', { name: '保存笔记' }).first().click()
    const beginBody = (await beginRequest).postDataJSON()
    inflightNoteId = beginBody.noteId
    inflightCandidateId = await hold.seen
    assert(inflightCandidateId, '未观察到回执请求')
    assert(submissions.length >= 1 && submissions[0].versionId === inflightCandidateId,
      `提交身份=${brief(submissions)}`)
    const frozenSha = JSON.parse(beginBody.manifestJson).inputSha256
    inflightFrozenSha = frozenSha
    const draft = await readDraft(inflightPage, inflightNoteId)
    assert(draft, '在途时未找到本机草稿')
    assert(draft.candidateVersionId === inflightCandidateId,
      `草稿候选=${draft.candidateVersionId}`)
    assert(draft.candidateInputSha256 === frozenSha, '草稿摘要与冻结清单不一致')
    assert(draft.baseVersionId === null, '新建笔记草稿基线应为空')
    assert((await draftKeys(inflightPage, inflightNoteId)).length === 1, '本机草稿数量异常')
    const committed = await current(ownerToken, inflightNoteId)
    assert(committed.upload.versionId === inflightCandidateId, '服务端当前版不是冻结候选')
    assert(committed.upload.phase === 'Uploaded', `服务端阶段=${committed.upload.phase}`)
    inflightDraftRaw = await inflightPage.evaluate((target) => {
      const key = Object.keys(localStorage).find((item) =>
        item.startsWith('pim.nativeNoteDraft.v1/') && item.endsWith(`/${target}`))
      return key ? localStorage.getItem(key) : null
    }, inflightNoteId)
    assert(inflightDraftRaw, '未读到本机草稿原文')
    await inflightPage.close()
    hold.release()
    return {
      noteId: inflightNoteId,
      candidateVersionId: inflightCandidateId,
      frozenInputSha256: frozenSha,
    }
  })

  await check('回执摘要错配时重开保留本机候选草稿', async () => {
    const page = await newPage(ownerContext, 'owner-digest-mismatch')
    const mismatchedDigest = '0'.repeat(64)
    const tamper = await tamperReceiptDigest(page, inflightCandidateId, mismatchedDigest)
    try {
      const receiptSeen = page.waitForRequest((request) =>
        new URL(request.url()).pathname.endsWith(`/versions/${inflightCandidateId}/receipt`),
      { timeout: 45000 })
      await page.goto(`${WEB_BASE}/native-notes?note=${inflightNoteId}`, { waitUntil: 'domcontentloaded' })
      await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
      await receiptSeen
      // 重开页可能在同一候选上发出多次回执请求。必须让每一次都保持摘要错配，
      // 否则后到的真实回执会按完整回执规则合法清理草稿，掩盖本次回归。
      await page.getByText('本机草稿基于旧版本，未自动载入').waitFor({ timeout: 30000 })
      await page.waitForTimeout(1200)
      const draft = await readDraft(page, inflightNoteId)
      assert(draft, '摘要错配后本机草稿被误清')
      assert(draft.candidateVersionId === inflightCandidateId, '摘要错配后候选身份丢失')
      assert(draft.candidateInputSha256 === inflightFrozenSha, '摘要错配后冻结摘要被改写')
      assert(draft.title === inflightTitle, `摘要错配后草稿内容被替换：${draft.title}`)
      assert(tamper.tamperedCount >= 1, '未注入摘要错配回执')
      return {
        candidateVersionId: inflightCandidateId,
        expectedInputSha256: inflightFrozenSha,
        tamperedReceipts: tamper.tamperedCount,
        staleNotice: true,
        draftKept: true,
      }
    } finally {
      await tamper.stop()
      await page.close().catch(() => undefined)
    }
  })

  await check('较新本机草稿与候选身份不符时重开保留用户修改', async () => {
    const newerTitle = `${inflightTitle} 较新编辑`
    const patchPage = await newPage(ownerContext, 'owner-newer-draft')
    await openNotesPage(patchPage)
    const patched = await patchPage.evaluate(({ target, title }) => {
      const key = Object.keys(localStorage).find((item) =>
        item.startsWith('pim.nativeNoteDraft.v1/') && item.endsWith(`/${target}`))
      if (!key) return null
      const draft = JSON.parse(localStorage.getItem(key))
      draft.title = title
      draft.blocks = (draft.blocks ?? []).map((block) => block.kind === 'markdown'
        ? { ...block, text: `${block.text} 较新编辑` }
        : block)
      draft.updatedAt = new Date().toISOString()
      draft.localRevision = (draft.localRevision ?? 0) + 1
      draft.localWriteId = 'qa-newer-local-draft'
      localStorage.setItem(key, JSON.stringify(draft))
      return draft
    }, { target: inflightNoteId, title: newerTitle })
    assert(patched, '未找到可更新的本机草稿')
    await patchPage.close()

    const reopen = await newPage(ownerContext, 'owner-newer-draft-check')
    await reopen.goto(`${WEB_BASE}/native-notes?note=${inflightNoteId}`, { waitUntil: 'domcontentloaded' })
    await reopen.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await reopen.waitForTimeout(1200)
    const kept = await readDraft(reopen, inflightNoteId)
    assert(kept, '较新本机草稿被误清')
    assert(kept.title === newerTitle, `较新草稿标题=${kept.title}`)
    await reopen.close()

    const restorePage = await newPage(ownerContext, 'owner-newer-draft-restore')
    await openNotesPage(restorePage)
    const restored = await restorePage.evaluate(({ target, raw }) => {
      const key = Object.keys(localStorage).find((item) =>
        item.startsWith('pim.nativeNoteDraft.v1/') && item.endsWith(`/${target}`))
      if (!key) return false
      localStorage.setItem(key, raw)
      return true
    }, { target: inflightNoteId, raw: inflightDraftRaw })
    assert(restored, '未能恢复原冻结草稿用于后续清理验证')
    await restorePage.close()
    return { newerTitle, draftKept: true, restoredFrozenDraft: true }
  })

  await check('普通 Uploaded 在途回执缺失后重开按原候选清理并跨会话读回', async () => {
    const page = await newPage(ownerContext, 'owner-inflight-readback')
    const receipts = trackReceiptRequests(page)
    await page.goto(`${WEB_BASE}/native-notes?note=${inflightNoteId}`, { waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await waitForNoDraft(page, inflightNoteId)
    assert(receipts.includes(inflightCandidateId),
      `重开未按候选读回执：${receipts.join(',')}`)
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await waitForNoDraft(page, inflightNoteId)
    await openNote(secondPage, inflightNoteId, inflightTitle, inflightBody)
    await capture(page, '09-owner-inflight-readback')
    await page.close()
    return { candidateVersionId: inflightCandidateId, currentVersionId: inflightCandidateId }
  })

  await check('31 天独立候选槽重开可恢复/导出并原位继续编辑，原主槽与候选槽保留', async () => {
    const recoveryNoteId = randomUUID()
    const recoveryBaseTitle = `31天恢复基线 ${suffix}`
    const recoveryBaseBody = `31天恢复基线正文 ${suffix}`
    const recoveryCurrentTitle = `31天恢复当前 ${suffix}`
    const recoveryCurrentBody = `31天恢复当前正文 ${suffix}`
    const recoveryCandidateBody = `31天候选原正文 ${suffix}`
    const recoveryEditedBody = `31天候选原位续写 ${suffix}`
    const baseline = await uploadNoteMaterial(
      ownerToken, recoveryNoteId, null, recoveryBaseTitle, recoveryBaseBody)
    const current = await uploadNoteMaterial(
      ownerToken, recoveryNoteId, baseline.versionId, recoveryCurrentTitle, recoveryCurrentBody)
    assert(current.upload.isCurrent === true, '31 天恢复场景的服务器 current 未形成')
    const currentBundle = await verifyBundle(ownerToken, current.upload.versionId, '31 天恢复当前版')

    const mainCandidateId = randomUUID()
    const slotCandidateId = randomUUID()
    const mainBlockId = randomUUID()
    const slotBlockId = randomUUID()
    const mainBlocks = [{ kind: 'markdown', id: mainBlockId, text: '31天主槽正文' }]
    const slotBlocks = [{ kind: 'markdown', id: slotBlockId, text: recoveryCandidateBody }]
    const slotFrozen = frozenCandidateFields(
      JSON.stringify(currentBundle.input),
      currentBundle.manifest,
      slotCandidateId,
      { title: '31 天前的独立候选', blocks: slotBlocks },
    )
    const page = await newPage(ownerContext, 'owner-candidate-recovery')
    await openNotesPage(page)
    const seeded = await page.evaluate((input) => {
      const base = [
        'pim.nativeNoteDraft.v1',
        encodeURIComponent(input.ownerId),
        encodeURIComponent(location.origin),
        input.noteId,
      ].join('/')
      const mainKey = base
      const slotKey = `${base}/candidate/${encodeURIComponent(input.slotCandidateId)}`
      const binding = {
        ownerId: input.ownerId,
        serverBinding: location.origin,
        noteId: input.noteId,
      }
      localStorage.setItem(mainKey, JSON.stringify({
        schemaVersion: 1,
        binding,
        title: '31 天前主槽候选',
        blocks: input.mainBlocks,
        baseVersionId: input.baseVersionId,
        candidateVersionId: input.mainCandidateId,
        candidateInputSha256: 'a'.repeat(64),
        candidateFingerprint: input.mainFingerprint,
        updatedAt: input.updatedAt,
        localRevision: 1,
        localWriteId: 'qa-main-31d',
      }))
      localStorage.setItem(slotKey, JSON.stringify({
        schemaVersion: 1,
        binding,
        title: '31 天前的独立候选',
        blocks: input.slotBlocks,
        baseVersionId: input.currentVersionId,
        candidateVersionId: input.slotCandidateId,
        ...input.slotFrozen,
        candidateFingerprint: input.slotFingerprint,
        updatedAt: input.updatedAt,
        localRevision: 1,
        localWriteId: 'qa-slot-31d',
      }))
      return { mainKey, slotKey }
    }, {
      ownerId: ids.ownerUserId,
      noteId: recoveryNoteId,
      baseVersionId: baseline.versionId,
      currentVersionId: current.upload.versionId,
      mainCandidateId,
      slotCandidateId,
      mainBlocks,
      slotBlocks,
      slotFrozen,
      mainFingerprint: candidateFingerprint('31 天前主槽候选', baseline.versionId, mainBlocks),
      slotFingerprint: candidateFingerprint('31 天前的独立候选', current.upload.versionId, slotBlocks),
      updatedAt: new Date(Date.now() - 31 * 24 * 60 * 60 * 1000).toISOString(),
    })
    assert(seeded?.mainKey && seeded?.slotKey, '未能写入 31 天候选草稿夹具')
    assert((await candidateDraftKeys(page, recoveryNoteId)).includes(seeded.slotKey),
      '31 天候选夹具未写入独立候选槽')

    const receipts = trackReceiptRequests(page)
    await page.goto(`${WEB_BASE}/native-notes?note=${recoveryNoteId}`, { waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await page.getByText('发现独立的待确认候选草稿').waitFor({ timeout: 30000 })
    await page.getByText('31 天前的独立候选').waitFor({ timeout: 30000 })
    await page.waitForTimeout(800)
    assert(receipts.includes(mainCandidateId), `主槽候选未先核回执：${receipts.join(',')}`)
    assert(receipts.includes(slotCandidateId), `独立候选槽未先核回执：${receipts.join(',')}`)
    const before = await page.evaluate(({ mainKey, slotKey }) => ({
      main: localStorage.getItem(mainKey),
      slot: localStorage.getItem(slotKey),
    }), seeded)
    assert(before.main && before.slot, '31 天候选在主槽/独立槽被误删')

    const downloadPromise = page.waitForEvent('download', { timeout: 15000 })
    await page.getByRole('button', { name: '下载候选草稿' }).first().click()
    const download = await downloadPromise
    assert(download.suggestedFilename().includes('candidate'), '候选导出文件名未标识 candidate')

    await page.getByRole('button', { name: '恢复候选继续编辑' }).click()
    await page.waitForFunction((expected) => {
      const element = document.querySelector('input[aria-label="笔记标题"]')
      return element && element.value === expected
    }, '31 天前的独立候选', { timeout: 30000 })
    await page.locator('textarea[aria-label="正文块 1"]').fill(recoveryEditedBody)
    await page.getByRole('button', { name: '保存笔记' }).first().click()
    const saved = await waitForCurrent(ownerToken, recoveryNoteId, (item) => {
      const note = JSON.parse(item.inputJson).note
      return note?.title === '31 天前的独立候选' &&
        note.blocks?.some((block) => block.text === recoveryEditedBody)
    }, '独立候选恢复后的原位续写未成为服务器当前版')
    assert(saved.upload.baseVersionId === current.upload.versionId,
      `恢复候选保存基线=${saved.upload.baseVersionId}`)
    const after = await page.evaluate(({ mainKey, slotKey }) => ({
      main: localStorage.getItem(mainKey),
      slot: localStorage.getItem(slotKey),
    }), seeded)
    assert(after.main && after.slot, '恢复候选保存后原主槽或原候选槽被误删')
    await capture(page, '12-owner-candidate-recovery')
    await page.close()
    return {
      noteId: recoveryNoteId,
      currentVersionId: current.upload.versionId,
      mainCandidateId,
      slotCandidateId,
      recoveredVersionId: saved.upload.versionId,
      mainAndSlotPreserved: true,
    }
  })

  await check('持久存储不可用时在 begin/clone 前中止，故障解除后同一内容可保存', async () => {
    const page = await newPage(ownerContext, 'owner-storage-fault')
    await openNotesPage(page)
    await page.getByRole('button', { name: '新建笔记' }).first().click()
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    const submissions = trackSubmissions(page)
    const title = `存储故障仍然保留 ${suffix}`
    const body = `存储故障正文 ${suffix}`
    await page.evaluate(() => {
      const original = Storage.prototype.setItem
      Storage.prototype.setItem = function setItem() {
        throw new DOMException('QuotaExceededError')
      }
      window.__pimRestoreStorage = () => {
        Storage.prototype.setItem = original
      }
    })
    await page.locator('input#native-note-title').fill(title)
    await page.locator('textarea[aria-label="正文块 1"]').fill(body)
    await page.getByRole('button', { name: '保存笔记' }).first().click()
    await page.getByText(/冻结候选未落盘，尚未开始上传/).first().waitFor({ timeout: 30000 })
    assert(submissions.length === 0, `持久存储故障时仍发起上传：${submissions.length}`)
    assert(await page.locator('input#native-note-title').inputValue() === title,
      '持久存储故障后标题丢失')
    assert(await page.locator('textarea[aria-label="正文块 1"]').inputValue() === body,
      '持久存储故障后正文丢失')
    await page.evaluate(() => window.__pimRestoreStorage())
    await page.getByRole('button', { name: '重试同一提交' }).first().click()
    await page.waitForFunction(() => new URL(location.href).searchParams.has('note'), null,
      { timeout: 60000 })
    const noteId = new URL(page.url()).searchParams.get('note')
    assert(noteId, '存储故障解除后保存未生成 noteId')
    await waitForCurrent(ownerToken, noteId, (item) => {
      const note = JSON.parse(item.inputJson).note
      return note?.title === title && note.blocks?.some((block) => block.text === body)
    }, '存储故障解除后的保存未成为服务器当前版')
    await capture(page, '13-owner-storage-fault-recovery')
    await page.close()
    return { noteId, submissions: submissions.length, contentPreserved: true }
  })

  async function receiptFaultScenario(label, mode, title, body) {
    const page = await newPage(ownerContext, `owner-receipt-${label}`)
    await openNotesPage(page)
    const submissions = trackSubmissions(page)
    const receiptVersions = await routeReceiptFault(page, mode)
    await startNewNote(page, title, body)
    const beginRequest = page.waitForRequest((request) => {
      const pathname = new URL(request.url()).pathname
      return request.method() === 'POST' && pathname.endsWith('/api/v1/native-notes/versions')
    }, { timeout: 60000 })
    await page.getByRole('button', { name: '保存笔记' }).first().click()
    const beginBody = (await beginRequest).postDataJSON()
    const noteId = beginBody.noteId
    const frozenSha = JSON.parse(beginBody.manifestJson).inputSha256
    await page.getByText(/服务器尚未确认完整回执/).first().waitFor({ timeout: 60000 })
    assert(!new URL(page.url()).searchParams.has('note'), '回执未确认时父页已经导航')
    assert((await draftKeys(page, noteId)).length === 1, '回执失败后本机草稿丢失')
    const draft = await readDraft(page, noteId)
    assert(draft?.candidateVersionId === beginBody.versionId, '回执失败后候选身份丢失')
    assert(draft?.candidateInputSha256 === frozenSha, '回执失败后冻结摘要丢失')
    assert(await page.locator('input#native-note-title').inputValue() === title,
      '回执失败后编辑器内容被替换')
    await page.getByRole('button', { name: '重试同一提交' }).first().waitFor({ timeout: 10000 })
    await page.getByRole('button', { name: '重试同一提交' }).first().click()
    await page.waitForFunction(() => new URL(location.href).searchParams.has('note'), null,
      { timeout: 60000 })
    await waitForNoDraft(page, noteId)
    assert(submissions.length >= 2, `重试未发起第二次提交：${submissions.length}`)
    const first = submissions[0]
    const second = submissions[1]
    assert(first.versionId === second.versionId &&
      first.noteId === second.noteId &&
      first.inputSha256 === second.inputSha256, '重试未复用同一冻结提交')
    assert(receiptVersions.filter((id) => id === first.versionId).length >= 2,
      `回执未按同一候选重试：${receiptVersions.join(',')}`)
    assert(new URL(page.url()).searchParams.get('note') === noteId, '保存后导航到其他笔记')
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await waitForNoDraft(page, noteId)
    await openNote(secondPage, noteId, title, body)
    await capture(page, `10-owner-receipt-${label}`)
    await page.close()
    return {
      noteId,
      candidateVersionId: first.versionId,
      submissions: submissions.length,
      receiptVersions,
    }
  }

  await check('回执 GET 不可用时保留新建编辑器与冻结提交，原位重试成功后才导航', async () => {
    return receiptFaultScenario('http', 'http',
      `回执故障笔记 ${suffix}`, `回执故障正文 ${suffix}`)
  })

  await check('回执材料校验失败时保留草稿，原位重试同一候选后清理', async () => {
    return receiptFaultScenario('validation', 'validation',
      `回执校验失败笔记 ${suffix}`, `回执校验失败正文 ${suffix}`)
  })

  console.log('\n[新增] Q07 完整 Conflict 在途关闭、选边与历史版本清理')

  const conflictStreamNoteId = randomUUID()
  const streamBaseTitle = `在途冲突基线 ${suffix}`
  const streamBaseBody = `在途冲突基线正文 ${suffix}`
  const streamCurrentTitle = `在途冲突当前 ${suffix}`
  const streamCurrentBody = `在途冲突当前正文 ${suffix}`
  const streamCandidateTitle = `在途冲突候选 ${suffix}`
  const streamCandidateBody = `在途冲突候选正文 ${suffix}`
  const streamHistoryTitle = `在途冲突续写 ${suffix}`
  const streamHistoryBody = `在途冲突续写正文 ${suffix}`
  const streamOtherTitle = `其他冲突候选 ${suffix}`
  const streamOtherBody = `其他冲突候选正文 ${suffix}`

  const streamBaseline = await uploadNoteMaterial(
    ownerToken, conflictStreamNoteId, null, streamBaseTitle, streamBaseBody)
  assert(streamBaseline.upload.phase === 'Uploaded', `基线阶段=${streamBaseline.upload.phase}`)

  const conflictStreamPage = await newPage(ownerContext, 'owner-conflict-inflight')
  await openNote(conflictStreamPage, conflictStreamNoteId, streamBaseTitle, streamBaseBody)
  await openNote(secondPage, conflictStreamNoteId, streamBaseTitle, streamBaseBody)
  await secondPage.locator('input#native-note-title').fill(streamCurrentTitle)
  await secondPage.locator('textarea[aria-label="正文块 1"]').fill(streamCurrentBody)
  await secondPage.getByRole('button', { name: '保存笔记' }).first().click()
  const streamCurrent = await waitForCurrent(ownerToken, conflictStreamNoteId,
    (item) => item.upload.versionId !== streamBaseline.versionId &&
      JSON.parse(item.inputJson).note?.title === streamCurrentTitle,
    '第二会话未形成在途冲突的服务器当前版')

  let streamCandidateId = ''
  await check('Conflict 在途关闭前本机草稿已绑定冻结候选并保留实际 current', async () => {
    await conflictStreamPage.locator('input#native-note-title').fill(streamCandidateTitle)
    await conflictStreamPage.locator('textarea[aria-label="正文块 1"]').fill(streamCandidateBody)
    const hold = await holdNextReceipt(conflictStreamPage)
    const cloneRequest = conflictStreamPage.waitForRequest((request) => {
      const pathname = new URL(request.url()).pathname
      return request.method() === 'POST' && pathname.endsWith('/clone')
    }, { timeout: 60000 })
    await conflictStreamPage.getByRole('button', { name: '保存笔记' }).first().click()
    const cloneBody = (await cloneRequest).postDataJSON()
    streamCandidateId = await hold.seen
    assert(streamCandidateId, '未观察到 Conflict 候选回执请求')
    assert(cloneBody.material.versionId === streamCandidateId, '回执候选与冻结提交不一致')
    const frozenSha = JSON.parse(cloneBody.material.manifestJson).inputSha256
    const draft = await readDraft(conflictStreamPage, conflictStreamNoteId)
    assert(draft, 'Conflict 在途时未找到本机草稿')
    assert(draft.candidateVersionId === streamCandidateId, 'Conflict 草稿候选身份丢失')
    assert(draft.candidateInputSha256 === frozenSha, 'Conflict 草稿冻结摘要丢失')
    assert(draft.baseVersionId === streamBaseline.versionId, 'Conflict 草稿基线不一致')
    const candidateReceipt = await receipt(ownerToken, streamCandidateId)
    assert(candidateReceipt.phase === 'Conflict', `候选阶段=${candidateReceipt.phase}`)
    assert(candidateReceipt.baseVersionId === streamBaseline.versionId, '候选基线不一致')
    assert(candidateReceipt.currentVersionId === streamCurrent.upload.versionId,
      '候选回执的实际 current 不一致')
    assert(candidateReceipt.cleanup.eligible === false, 'Conflict 候选不应允许清理')
    await conflictStreamPage.close()
    hold.release()
    return {
      candidateVersionId: streamCandidateId,
      baseVersionId: streamBaseline.versionId,
      actualCurrentVersionId: streamCurrent.upload.versionId,
    }
  })

  await check('重开仍读到 Conflict 时保留本机候选草稿', async () => {
    const page = await newPage(ownerContext, 'owner-conflict-kept')
    const receiptSeen = page.waitForRequest((request) =>
      new URL(request.url()).pathname.endsWith(`/versions/${streamCandidateId}/receipt`),
    { timeout: 45000 })
    await page.goto(`${WEB_BASE}/native-notes?note=${conflictStreamNoteId}`,
      { waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await page.getByText('本机草稿基于旧版本，未自动载入').waitFor({ timeout: 30000 })
    await receiptSeen
    await page.waitForTimeout(800)
    const draft = await readDraft(page, conflictStreamNoteId)
    assert(draft && draft.candidateVersionId === streamCandidateId, '仍冲突时草稿被误清')
    assert(draft.candidateInputSha256, '仍冲突时草稿摘要丢失')
    await page.close()
    return { candidateVersionId: streamCandidateId, draftKept: true }
  })

  await check('另一会话 promote 且合法续写后重开按原候选清理，其他冲突候选仍完整', async () => {
    await secondPage.reload({ waitUntil: 'domcontentloaded' })
    await secondPage.getByText('发现内容冲突').waitFor({ timeout: 30000 })
    const adopt = secondPage.getByRole('button', { name: '采用这份内容' }).first()
    await adopt.waitFor({ timeout: 30000 })
    await adopt.click()
    await secondPage.getByText(/已采用所选内容/).first().waitFor({ timeout: 60000 })
    const adopted = await current(ownerToken, conflictStreamNoteId)
    assert(adopted.upload.versionId === streamCandidateId, 'promote 未选中在途候选')
    assert(adopted.upload.phase === 'Uploaded' && adopted.upload.isCurrent === true,
      `promote 后阶段=${adopted.upload.phase}`)
    await secondPage.waitForFunction((expected) => {
      const element = document.querySelector('input[aria-label="笔记标题"]')
      return element && element.value === expected
    }, streamCandidateTitle, { timeout: 30000 })

    const other = await uploadNoteMaterial(ownerToken, conflictStreamNoteId,
      streamCurrent.upload.versionId, streamOtherTitle, streamOtherBody)
    assert(other.upload.phase === 'Conflict', `其他候选阶段=${other.upload.phase}`)

    await secondPage.locator('input#native-note-title').fill(streamHistoryTitle)
    await secondPage.locator('textarea[aria-label="正文块 1"]').fill(streamHistoryBody)
    await secondPage.getByRole('button', { name: '保存笔记' }).first().click()
    const history = await waitForCurrent(ownerToken, conflictStreamNoteId,
      (item) => item.upload.versionId !== streamCandidateId &&
        JSON.parse(item.inputJson).note?.title === streamHistoryTitle,
      '选边后的合法续写未成为服务器当前版')
    assert(history.upload.baseVersionId === streamCandidateId, '合法续写基线不是已选候选')

    const cleanupPage = await newPage(ownerContext, 'owner-conflict-cleanup')
    const receipts = trackReceiptRequests(cleanupPage)
    await cleanupPage.goto(`${WEB_BASE}/native-notes?note=${conflictStreamNoteId}`,
      { waitUntil: 'domcontentloaded' })
    await cleanupPage.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await waitForNoDraft(cleanupPage, conflictStreamNoteId)
    assert(receipts.includes(streamCandidateId),
      `历史 Uploaded 清理未按原候选读回执：${receipts.join(',')}`)
    await cleanupPage.waitForFunction((expected) => {
      const element = document.querySelector('input[aria-label="笔记标题"]')
      return element && element.value === expected
    }, streamHistoryTitle, { timeout: 30000 })
    await waitForNoDraft(cleanupPage, conflictStreamNoteId)
    await cleanupPage.reload({ waitUntil: 'domcontentloaded' })
    await cleanupPage.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await waitForNoDraft(cleanupPage, conflictStreamNoteId)
    await capture(cleanupPage, '11-owner-conflict-inflight-cleanup')
    await cleanupPage.close()

    const otherReceipt = await receipt(ownerToken, other.versionId)
    assert(otherReceipt.phase === 'Conflict', `其他候选阶段=${otherReceipt.phase}`)
    assert(otherReceipt.cleanup.eligible === false, '其他冲突候选不应允许清理')
    assert(otherReceipt.files?.length > 0 && otherReceipt.files.every((file) => file.complete === true),
      '其他冲突候选材料不完整')
    await verifyBundle(ownerToken, other.versionId, '其他冲突候选')
    const historical = await receipt(ownerToken, streamCandidateId)
    assert(historical.phase === 'Uploaded' && historical.isCurrent === false,
      `已选候选历史阶段=${historical.phase}`)
    assert(historical.cleanup.eligible === true, '已选候选历史版应允许清理')
    assert(historical.currentVersionId === history.upload.versionId, '历史候选的 current 不一致')
    const otherSibling = (historical.conflicts ?? []).find((item) => item.versionId === other.versionId)
    assert(otherSibling?.readable === true, '历史候选回执未把其他候选列为可恢复')
    await openNote(secondPage, conflictStreamNoteId, streamHistoryTitle, streamHistoryBody)
    return {
      candidateVersionId: streamCandidateId,
      historyVersionId: history.upload.versionId,
      otherCandidateVersionId: other.versionId,
      otherCandidatePreserved: true,
    }
  })

  await check('冻结候选按固定材料恢复：同 ID 新照片、手写缺失、摘要变化与原件导出', async () => {
    const fixedNoteId = randomUUID()
    const fixedBaseTitle = `固定材料基线 ${suffix}`
    const fixedBaseBody = `固定材料基线正文 ${suffix}`
    const fixedCandidateTitle = `固定材料候选 ${suffix}`
    const fixedCandidateBody = `固定材料候选正文 ${suffix}`
    const fixedCurrentTitle = `固定材料当前 ${suffix}`
    const fixedCurrentBody = `固定材料当前正文 ${suffix}`
    const fixedMainId = randomUUID()
    const fixedCandidateId = randomUUID()
    const fixedPhotoAfterAsset = randomUUID()
    const base = await uploadMediaNoteMaterial(
      ownerToken, fixedNoteId, null, fixedBaseTitle, fixedBaseBody)
    assert(base.upload.phase === 'Uploaded', `固定材料基线阶段=${base.upload.phase}`)
    assert(base.photo && base.ink, '固定材料基线缺少照片或手写')
    const current = await uploadMediaNoteMaterial(
      ownerToken, fixedNoteId, base.versionId, fixedCurrentTitle, fixedCurrentBody, {
        photoBlockId: base.photo.blockId,
        photoAssetId: fixedPhotoAfterAsset,
        photoBytes: PNG_ONE_PIXEL_ALT,
        includeInk: false,
      })
    assert(current.upload.phase === 'Uploaded' && current.upload.isCurrent === true,
      `固定材料当前版阶段=${current.upload.phase}`)
    assert(current.photo && current.photo.sha256 !== base.photo.sha256,
      '固定材料当前版未形成同 ID 新照片')
    const baseBundle = await verifyBundle(ownerToken, base.versionId, '固定材料基线')
    const fixedFrozen = frozenCandidateFields(
      JSON.stringify(baseBundle.input),
      baseBundle.manifest,
      fixedCandidateId,
      {
        title: fixedCandidateTitle,
        frozenMembers: [
          {
            blockId: base.photo.blockId,
            kind: 'photo',
            source: 'frozen',
            materialId: base.photo.assetId,
            path: base.photo.path,
            mimeType: 'image/png',
            sha256: base.photo.sha256,
            sizeBytes: base.photo.sizeBytes,
            fileIndex: base.photo.fileIndex,
          },
          {
            blockId: base.ink.blockId,
            kind: 'ink',
            source: 'frozen',
            materialId: base.ink.path,
            path: base.ink.path,
            sha256: base.ink.sha256,
            previewSha256: base.ink.previewSha256,
            sizeBytes: base.ink.sizeBytes,
            fileIndex: base.ink.fileIndex,
            rawInkJson: base.ink.rawInkJson,
            rawInkJsonSize: Buffer.byteLength(base.ink.rawInkJson),
          },
        ],
      },
    )

    const candidateBlocks = [
      { kind: 'markdown', id: base.note.blocks[0].id, text: fixedCandidateBody },
      {
        kind: 'photo',
        id: base.photo.blockId,
        saved: true,
        assetId: base.photo.assetId,
        materialId: base.photo.assetId,
        mimeType: 'image/png',
        path: base.photo.path,
        sha256: base.photo.sha256,
        sizeBytes: base.photo.sizeBytes,
        bytesBase64: base.photo.bytes.toString('base64'),
        fileIndex: base.photo.fileIndex,
      },
      {
        kind: 'ink',
        id: base.ink.blockId,
        saved: true,
        materialId: base.ink.path,
        path: base.ink.path,
        sha256: base.ink.sha256,
        previewSha256: base.ink.previewSha256,
        rawInkJson: base.ink.rawInkJson,
        rawInkJsonSize: Buffer.byteLength(base.ink.rawInkJson),
        sizeBytes: base.ink.sizeBytes,
        bytesBase64: base.ink.bytes.toString('base64'),
        ink: base.ink.ink,
        fileIndex: base.ink.fileIndex,
      },
    ]
    const page = await newPage(ownerContext, 'owner-fixed-media')
    const submissions = trackSubmissions(page)
    await page.route(
      `**/api/v1/native-notes/versions/${fixedCandidateId}/receipt`,
      (route) => route.fulfill({
        status: 503,
        contentType: 'application/json',
        body: JSON.stringify({ code: 50301, message: '隔离验收注入：候选回执不可读' }),
      }),
    )
    await openNotesPage(page)
    const seeded = await page.evaluate((input) => {
      const baseKey = [
        'pim.nativeNoteDraft.v1',
        encodeURIComponent(input.ownerId),
        encodeURIComponent(location.origin),
        input.noteId,
      ].join('/')
      const slotKey = `${baseKey}/candidate/${encodeURIComponent(input.candidateId)}`
      const binding = {
        ownerId: input.ownerId,
        serverBinding: location.origin,
        noteId: input.noteId,
      }
      localStorage.setItem(baseKey, JSON.stringify({
        schemaVersion: 1,
        binding,
        title: '固定材料旧主槽',
        blocks: [{ kind: 'markdown', id: input.mainBlockId, text: '固定材料旧主槽正文' }],
        baseVersionId: input.staleBaseVersionId,
        updatedAt: new Date().toISOString(),
        localRevision: 1,
        localWriteId: 'qa-fixed-main',
      }))
      localStorage.setItem(slotKey, JSON.stringify({
        schemaVersion: 1,
        binding,
        title: input.title,
        blocks: input.blocks,
        baseVersionId: input.baseVersionId,
        candidateVersionId: input.candidateId,
        ...input.fixedFrozen,
        candidateFingerprint: input.fingerprint,
        updatedAt: new Date().toISOString(),
        localRevision: 1,
        localWriteId: 'qa-fixed-candidate',
      }))
      return { baseKey, slotKey }
    }, {
      ownerId: ids.ownerUserId,
      noteId: fixedNoteId,
      candidateId: fixedCandidateId,
      title: fixedCandidateTitle,
      blocks: candidateBlocks,
      fixedFrozen,
      baseVersionId: base.versionId,
      staleBaseVersionId: randomUUID(),
      mainBlockId: fixedMainId,
      fingerprint: candidateFingerprint(fixedCandidateTitle, base.versionId, candidateBlocks),
    })
    assert(seeded?.slotKey, '固定材料候选夹具未写入')

    await page.goto(`${WEB_BASE}/native-notes?note=${fixedNoteId}`, { waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await page.getByText('发现独立的待确认候选草稿').waitFor({ timeout: 30000 })
    await page.getByText(fixedCandidateTitle).waitFor({ timeout: 30000 })
    await page.waitForTimeout(800)

    const downloadPromise = page.waitForEvent('download', { timeout: 15000 })
    await page.getByRole('button', { name: '下载候选草稿' }).first().click()
    const download = await downloadPromise
    const exported = JSON.parse(readFileSync(await download.path(), 'utf8'))
    assert(exported.complete === true, `候选导出未标记完整：${brief(exported.verification)}`)
    assert(exported.candidateVersionId === fixedCandidateId, '候选导出身份不一致')
    const exportedPhoto = (exported.materials ?? []).find((item) =>
      item.kind === 'photo' && item.blockId === base.photo.blockId)
    const exportedInk = (exported.materials ?? []).find((item) =>
      item.kind === 'ink' && item.blockId === base.ink.blockId)
    assert(exportedPhoto?.verified === true, `照片导出未通过固定校验：${brief(exportedPhoto)}`)
    assert(exportedPhoto.sha256 === base.photo.sha256, '照片导出摘要与冻结点不一致')
    assert(exportedPhoto.sizeBytes === base.photo.sizeBytes, '照片导出长度与冻结点不一致')
    assert(Buffer.from(exportedPhoto.bytesBase64, 'base64').equals(base.photo.bytes),
      '照片导出字节与冻结点不一致')
    assert(exportedInk?.verified === true, `手写导出未通过固定校验：${brief(exportedInk)}`)
    assert(exportedInk.rawInkJson === base.ink.rawInkJson, '手写导出原始 ink JSON 不一致')
    assert(exportedInk.rawInkJsonSize === Buffer.byteLength(base.ink.rawInkJson),
      '手写导出原始 ink JSON 长度不一致')
    assert(exportedInk.previewSha256 === base.ink.previewSha256, '手写导出预览摘要不一致')
    assert(Buffer.from(exportedInk.bytesBase64, 'base64').equals(base.ink.bytes),
      '手写导出字节与冻结点不一致')

    await page.getByRole('button', { name: '恢复候选继续编辑' }).click()
    await page.waitForFunction((expected) => {
      const element = document.querySelector('input[aria-label="笔记标题"]')
      return element && element.value === expected
    }, fixedCandidateTitle, { timeout: 30000 })
    const imageDigests = await page.evaluate(async () => {
      const digest = async (bytes) => [...new Uint8Array(
        await crypto.subtle.digest('SHA-256', bytes),
      )].map((part) => part.toString(16).padStart(2, '0')).join('')
      const images = [...document.querySelectorAll('img')].filter((image) =>
        image.alt.startsWith('正文照片') || image.alt.startsWith('手写卡片'))
      return Promise.all(images.map(async (image) => ({
        alt: image.alt,
        sha256: await digest(await (await fetch(image.src)).arrayBuffer()),
      })))
    })
    assert(imageDigests.some((item) => item.alt.startsWith('正文照片') &&
      item.sha256 === base.photo.sha256), `恢复后的照片不是冻结点原件：${brief(imageDigests)}`)
    assert(imageDigests.some((item) => item.alt.startsWith('手写卡片') &&
      item.sha256 === base.ink.previewSha256), `恢复后的手写不是冻结点原件：${brief(imageDigests)}`)
    assert(!imageDigests.some((item) => item.sha256 === current.photo.sha256),
      '恢复后的照片错误使用了当前版同 ID 新照片')
    await capture(page, '13-owner-fixed-media-restore')

    await page.evaluate(({ slotKey }) => {
      const slot = JSON.parse(localStorage.getItem(slotKey))
      const photo = slot.blocks.find((block) => block.kind === 'photo')
      photo.sha256 = 'f'.repeat(64)
      localStorage.setItem(slotKey, JSON.stringify(slot))
    }, seeded)
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await page.getByText('发现独立的待确认候选草稿').waitFor({ timeout: 30000 })
    await page.getByRole('button', { name: '恢复候选继续编辑' }).click()
    await page.getByText('冻结候选固定材料不完整，已阻止保存').waitFor({ timeout: 30000 })
    await page.getByText(/候选草稿的固定材料不完整/).waitFor({ timeout: 30000 })
    assert(await page.getByRole('button', { name: '保存笔记' }).first().isDisabled(),
      '固定材料摘要变化后仍允许保存')
    assert(submissions.length === 0, `固定材料不完整时仍发起上传：${submissions.length}`)
    assert(await page.evaluate((slotKey) => localStorage.getItem(slotKey), seeded.slotKey),
      '固定材料摘要变化后候选槽被误清')
    assert(await page.evaluate((mainKey) => localStorage.getItem(mainKey), seeded.baseKey),
      '固定材料摘要变化后主槽被误清')

    const tamperedDownload = page.waitForEvent('download', { timeout: 15000 })
    await page.getByRole('button', { name: '下载候选草稿' }).first().click()
    const tampered = JSON.parse(readFileSync(await (await tamperedDownload).path(), 'utf8'))
    assert(tampered.complete === false, '摘要变化的候选导出错误标记为完整')
    const tamperedPhoto = (tampered.materials ?? []).find((item) => item.kind === 'photo')
    assert(tamperedPhoto?.verified === false, '摘要变化的照片导出错误标记为已校验')
    assert(Buffer.from(tamperedPhoto.bytesBase64, 'base64').equals(base.photo.bytes),
      '摘要变化的候选导出丢失原始字节')
    await capture(page, '14-owner-fixed-media-incomplete')

    await page.evaluate(({ slotKey, photoSha256 }) => {
      const slot = JSON.parse(localStorage.getItem(slotKey))
      const photo = slot.blocks.find((block) => block.kind === 'photo')
      const ink = slot.blocks.find((block) => block.kind === 'ink')
      photo.sha256 = photoSha256
      ink.rawInkJson = ink.rawInkJson.replace('"width":320', '"width":321')
      localStorage.setItem(slotKey, JSON.stringify(slot))
    }, { slotKey: seeded.slotKey, photoSha256: base.photo.sha256 })
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await page.getByText('发现独立的待确认候选草稿').waitFor({ timeout: 30000 })
    await page.getByRole('button', { name: '恢复候选继续编辑' }).click()
    await page.getByText('冻结候选固定材料不完整，已阻止保存').waitFor({ timeout: 30000 })
    await page.getByText(/原始 JSON/).first().waitFor({ timeout: 30000 })
    assert(await page.getByRole('button', { name: '保存笔记' }).first().isDisabled(),
      'ink JSON 摘要变化后仍允许保存')
    assert(submissions.length === 0, `ink JSON 不完整时仍发起上传：${submissions.length}`)
    assert(await page.evaluate((slotKey) => localStorage.getItem(slotKey), seeded.slotKey),
      'ink JSON 摘要变化后候选槽被误清')
    assert(await page.evaluate((mainKey) => localStorage.getItem(mainKey), seeded.baseKey),
      'ink JSON 摘要变化后主槽被误清')

    const inkTamperedDownloadPromise = page.waitForEvent('download', { timeout: 15000 })
    await page.getByRole('button', { name: '下载候选草稿' }).first().click()
    const inkTampered = JSON.parse(readFileSync(await (await inkTamperedDownloadPromise).path(), 'utf8'))
    assert(inkTampered.complete === false, 'ink JSON 变化的候选导出错误标记为完整')
    const inkTamperedPhoto = (inkTampered.materials ?? []).find((item) =>
      item.kind === 'photo' && item.blockId === base.photo.blockId)
    const inkTamperedInk = (inkTampered.materials ?? []).find((item) =>
      item.kind === 'ink' && item.blockId === base.ink.blockId)
    assert(inkTamperedPhoto?.verified === true, 'ink JSON 变化时照片成员应保持已验证')
    assert(inkTamperedInk?.verified === false, 'ink JSON 变化的手写导出错误标记为已校验')
    assert(inkTamperedInk.rawInkJson === base.ink.rawInkJson,
      'ink 导出未保留冻结的原始 JSON')
    assert(inkTamperedInk.rawInkJsonSize === Buffer.byteLength(base.ink.rawInkJson),
      'ink 导出丢失原始 JSON 长度')
    assert(inkTamperedInk.sha256 === base.ink.sha256, 'ink 导出丢失原始 JSON 摘要')
    assert(inkTamperedInk.previewSha256 === base.ink.previewSha256, 'ink 导出丢失原始预览摘要')
    assert(inkTamperedInk.sizeBytes === base.ink.sizeBytes, 'ink 导出丢失原始预览长度')
    assert(inkTamperedInk.ink?.width === 320, 'ink 导出解析对象被错误改写')
    assert(Buffer.from(inkTamperedInk.bytesBase64, 'base64').equals(base.ink.bytes),
      'ink 导出丢失原始预览字节')
    await capture(page, '14b-owner-fixed-ink-incomplete')
    await page.close()
    return {
      noteId: fixedNoteId,
      baseVersionId: base.versionId,
      currentVersionId: current.versionId,
      candidateVersionId: fixedCandidateId,
      originalPhotoRecovered: true,
      originalInkRecovered: true,
      sameIdCurrentPhotoIgnored: true,
      tamperedInkJsonRejected: true,
    }
  })

  await check('同 ID 换图恢复后继续保存，服务端候选材料包引用冻结原图', async () => {
    const noteId = randomUUID()
    const baseTitle = `同 ID 换图恢复基线 ${suffix}`
    const baseBody = `同 ID 换图恢复基线正文 ${suffix}`
    const currentTitle = `同 ID 换图恢复当前 ${suffix}`
    const currentBody = `同 ID 换图恢复当前正文 ${suffix}`
    const candidateTitle = `同 ID 换图恢复候选 ${suffix}`
    const candidateBody = `同 ID 换图恢复候选正文 ${suffix}`
    const continuedBody = `同 ID 换图恢复后续写 ${suffix}`
    const candidateId = randomUUID()
    const mainBlockId = randomUUID()
    const afterAssetId = randomUUID()
    const base = await uploadMediaNoteMaterial(
      ownerToken, noteId, null, baseTitle, baseBody)
    assert(base.upload.phase === 'Uploaded' && base.photo && base.ink,
      '同 ID 换图恢复基线缺少固定材料')
    const current = await uploadMediaNoteMaterial(
      ownerToken, noteId, base.versionId, currentTitle, currentBody, {
        photoBlockId: base.photo.blockId,
        photoAssetId: afterAssetId,
        photoBytes: PNG_ONE_PIXEL_ALT,
        includeInk: false,
      })
    assert(current.upload.phase === 'Uploaded' && current.upload.isCurrent === true,
      '同 ID 换图恢复当前版未形成')
    assert(current.photo && current.photo.sha256 !== base.photo.sha256,
      '同 ID 换图恢复当前版未替换照片')
    const baseBundle = await verifyBundle(ownerToken, base.versionId, '同 ID 换图恢复基线')
    const candidateBlocks = [
      { kind: 'markdown', id: base.note.blocks[0].id, text: candidateBody },
      {
        kind: 'photo',
        id: base.photo.blockId,
        saved: true,
        assetId: base.photo.assetId,
        materialId: base.photo.assetId,
        mimeType: 'image/png',
        path: base.photo.path,
        sha256: base.photo.sha256,
        sizeBytes: base.photo.sizeBytes,
        bytesBase64: base.photo.bytes.toString('base64'),
        fileIndex: base.photo.fileIndex,
      },
      {
        kind: 'ink',
        id: base.ink.blockId,
        saved: true,
        materialId: base.ink.path,
        path: base.ink.path,
        sha256: base.ink.sha256,
        previewSha256: base.ink.previewSha256,
        rawInkJson: base.ink.rawInkJson,
        rawInkJsonSize: Buffer.byteLength(base.ink.rawInkJson),
        sizeBytes: base.ink.sizeBytes,
        bytesBase64: base.ink.bytes.toString('base64'),
        ink: base.ink.ink,
        fileIndex: base.ink.fileIndex,
      },
    ]
    const candidateFrozen = frozenCandidateFields(
      JSON.stringify(baseBundle.input),
      baseBundle.manifest,
      candidateId,
      {
        title: candidateTitle,
        frozenMembers: [
          {
            blockId: base.photo.blockId,
            kind: 'photo',
            source: 'frozen',
            materialId: base.photo.assetId,
            path: base.photo.path,
            mimeType: 'image/png',
            sha256: base.photo.sha256,
            sizeBytes: base.photo.sizeBytes,
            fileIndex: base.photo.fileIndex,
          },
          {
            blockId: base.ink.blockId,
            kind: 'ink',
            source: 'frozen',
            materialId: base.ink.path,
            path: base.ink.path,
            sha256: base.ink.sha256,
            previewSha256: base.ink.previewSha256,
            sizeBytes: base.ink.sizeBytes,
            fileIndex: base.ink.fileIndex,
            rawInkJson: base.ink.rawInkJson,
            rawInkJsonSize: Buffer.byteLength(base.ink.rawInkJson),
          },
        ],
      },
    )
    const page = await newPage(ownerContext, 'owner-continue-frozen-media')
    await openNotesPage(page)
    const seeded = await page.evaluate((input) => {
      const baseKey = [
        'pim.nativeNoteDraft.v1',
        encodeURIComponent(input.ownerId),
        encodeURIComponent(location.origin),
        input.noteId,
      ].join('/')
      const slotKey = `${baseKey}/candidate/${encodeURIComponent(input.candidateId)}`
      const binding = {
        ownerId: input.ownerId,
        serverBinding: location.origin,
        noteId: input.noteId,
      }
      localStorage.setItem(baseKey, JSON.stringify({
        schemaVersion: 1,
        binding,
        title: '同 ID 换图恢复旧主槽',
        blocks: [{ kind: 'markdown', id: input.mainBlockId, text: '同 ID 换图恢复旧主槽正文' }],
        baseVersionId: input.staleBaseVersionId,
        updatedAt: new Date().toISOString(),
        localRevision: 1,
        localWriteId: 'qa-continue-frozen-main',
      }))
      localStorage.setItem(slotKey, JSON.stringify({
        schemaVersion: 1,
        binding,
        title: input.title,
        blocks: input.blocks,
        baseVersionId: input.baseVersionId,
        candidateVersionId: input.candidateId,
        ...input.frozen,
        candidateFingerprint: input.fingerprint,
        updatedAt: new Date().toISOString(),
        localRevision: 1,
        localWriteId: 'qa-continue-frozen-candidate',
      }))
      return { baseKey, slotKey }
    }, {
      ownerId: ids.ownerUserId,
      noteId,
      candidateId,
      title: candidateTitle,
      blocks: candidateBlocks,
      baseVersionId: base.versionId,
      staleBaseVersionId: randomUUID(),
      mainBlockId,
      frozen: candidateFrozen,
      fingerprint: candidateFingerprint(candidateTitle, base.versionId, candidateBlocks),
    })
    assert(seeded?.slotKey, '同 ID 换图恢复候选夹具未写入')

    const submissions = trackSubmissions(page)
    await page.goto(`${WEB_BASE}/native-notes?note=${noteId}`, { waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await page.getByText('发现独立的待确认候选草稿').waitFor({ timeout: 30000 })
    await page.getByRole('button', { name: '恢复候选继续编辑' }).click()
    await page.waitForFunction((expected) => {
      const element = document.querySelector('input[aria-label="笔记标题"]')
      return element && element.value === expected
    }, candidateTitle, { timeout: 30000 })
    const imageDigests = await page.evaluate(async () => {
      const digest = async (bytes) => [...new Uint8Array(
        await crypto.subtle.digest('SHA-256', bytes),
      )].map((part) => part.toString(16).padStart(2, '0')).join('')
      const images = [...document.querySelectorAll('img')].filter((image) =>
        image.alt.startsWith('正文照片'))
      return Promise.all(images.map(async (image) => ({
        alt: image.alt,
        sha256: await digest(await (await fetch(image.src)).arrayBuffer()),
      })))
    })
    assert(imageDigests.some((item) => item.sha256 === base.photo.sha256),
      `恢复后的照片不是冻结原图：${brief(imageDigests)}`)
    assert(!imageDigests.some((item) => item.sha256 === current.photo.sha256),
      '恢复后的照片错误使用了当前版同 ID 新照片')

    await page.locator('textarea[aria-label="正文块 1"]').fill(continuedBody)
    await page.getByRole('button', { name: '保存笔记' }).first().click()
    const deadline = Date.now() + 60000
    let continued = null
    while (Date.now() < deadline) {
      const list = await versions(ownerToken, noteId)
      continued = list.find((item) =>
        item.versionId !== base.versionId &&
        item.versionId !== current.versionId &&
        item.baseVersionId === base.versionId)
      if (continued) break
      await new Promise((resolve) => setTimeout(resolve, 500))
    }
    assert(continued, `冻结原图续写未形成服务器候选：${brief(submissions)}`)
    const continuedId = continued.versionId
    const continuedReceipt = await receipt(ownerToken, continuedId)
    assert(continuedReceipt.complete === true && continuedReceipt.phase === 'Conflict',
      `冻结原图续写回执 ${brief(continuedReceipt)}`)
    assert(continuedReceipt.baseVersionId === base.versionId,
      '冻结原图续写候选基线不是冻结基线')
    const continuedBundle = await verifyBundle(ownerToken, continuedId, '同 ID 换图恢复续写候选')
    const continuedPhoto = (continuedBundle.manifest.files ?? []).find((file) =>
      file.kind === 'Photo' && file.blockId === base.photo.blockId)
    assert(continuedPhoto?.path === base.photo.path,
      `续写候选照片路径=${continuedPhoto?.path}，期望=${base.photo.path}`)
    assert(continuedPhoto.sha256 === base.photo.sha256,
      '续写候选照片摘要不是冻结原图摘要')
    assert(Buffer.from(continuedBundle.bytesByPath[base.photo.path]).equals(base.photo.bytes),
      '续写候选照片字节不是冻结原图字节')
    assert(!continuedBundle.manifest.files.some((file) => file.path.includes(afterAssetId)),
      '续写候选错误引用了当前版同 ID 新照片')
    const continuedInk = (continuedBundle.manifest.files ?? []).find((file) =>
      file.kind === 'InkPreview' && file.blockId === base.ink.blockId)
    assert(continuedInk?.path === base.ink.path, '续写候选手写路径不是冻结原件')
    assert(continuedInk.sha256 === base.ink.previewSha256,
      '续写候选手写预览摘要不是冻结原件')
    await capture(page, '14d-owner-continue-frozen-media')
    await page.close()
    return {
      noteId,
      candidateVersionId: continuedId,
      baseVersionId: base.versionId,
      actualCurrentVersionId: current.versionId,
      frozenPhotoPath: base.photo.path,
      frozenPhotoSha256: base.photo.sha256,
      submissions: submissions.length,
    }
  })

  await check('源 JSON 含 320.0 的冻结 ink 重开恢复导出完整，篡改原始 JSON 后阻断并保留候选', async () => {
    const rawInkJson = '{"width":320.0,"height":240,"strokes":[]}'
    const rawInkJsonSize = Buffer.byteLength(rawInkJson)
    const noteId = randomUUID()
    const baseTitle = `非规范 ink 基线 ${suffix}`
    const baseBody = `非规范 ink 基线正文 ${suffix}`
    const currentTitle = `非规范 ink 当前 ${suffix}`
    const currentBody = `非规范 ink 当前正文 ${suffix}`
    const candidateTitle = `非规范 ink 候选 ${suffix}`
    const base = await uploadMediaNoteMaterial(
      ownerToken, noteId, null, baseTitle, baseBody, { rawInkJson })
    assert(base.upload.phase === 'Uploaded', `非规范 ink 基线阶段=${base.upload.phase}`)
    assert(base.ink, '非规范 ink 基线缺少手写材料')
    assert(base.ink.rawInkJson === rawInkJson, '固定材料上传未保留原始 ink JSON')
    const currentVersion = await uploadMediaNoteMaterial(
      ownerToken, noteId, base.versionId, currentTitle, currentBody, {
        rawInkJson,
        photoBlockId: base.photo.blockId,
        photoAssetId: base.photo.assetId,
        inkBlockId: base.ink.blockId,
      })
    assert(currentVersion.upload.phase === 'Uploaded' && currentVersion.upload.isCurrent === true,
      `非规范 ink 当前版阶段=${currentVersion.upload.phase}`)
    const storedCurrent = await current(ownerToken, noteId)
    assert(storedCurrent.inputJson.includes('"width":320.0'),
      '服务端未保留源 input 中的 320.0 原始 JSON')
    assert(JSON.parse(storedCurrent.inputJson).note.blocks
      .find((block) => block.id === base.ink.blockId)?.ink?.width === 320,
      '服务端解析后的 ink 尺寸不是 320')

    const mainKey = await (async () => {
      const setupPage = await newPage(ownerContext, 'owner-fixed-ink-320-stale-main')
      await openNotesPage(setupPage)
      const key = await setupPage.evaluate(({ ownerId, targetNoteId, mainBlockId, staleBaseId }) => {
        const storageKey = [
          'pim.nativeNoteDraft.v1',
          encodeURIComponent(ownerId),
          encodeURIComponent(location.origin),
          targetNoteId,
        ].join('/')
        localStorage.setItem(storageKey, JSON.stringify({
          schemaVersion: 1,
          binding: { ownerId, serverBinding: location.origin, noteId: targetNoteId },
          title: '非规范 ink 旧主槽',
          blocks: [{ kind: 'markdown', id: mainBlockId, text: '非规范 ink 旧主槽正文' }],
          baseVersionId: staleBaseId,
          updatedAt: new Date().toISOString(),
          localRevision: 1,
          localWriteId: 'qa-fixed-ink-320-stale-main',
        }))
        return storageKey
      }, {
        ownerId: ids.ownerUserId,
        targetNoteId: noteId,
        mainBlockId: randomUUID(),
        staleBaseId: randomUUID(),
      })
      await setupPage.close()
      return key
    })()
    const freezePage = await newPage(ownerContext, 'owner-fixed-ink-320-freeze')
    await freezePage.route('**/api/v1/native-notes/versions/*/clone', (route) => route.abort())
    await openNote(freezePage, noteId, currentTitle, currentBody)
    await freezePage.getByText('本机草稿基于旧版本，未自动载入').waitFor({ timeout: 30000 })
    await freezePage.locator('input#native-note-title').fill(candidateTitle)
    await freezePage.getByRole('button', { name: '保存笔记' }).first().click()
    await freezePage.waitForFunction((target) => Object.keys(localStorage).some((key) =>
      key.includes(`/${target}/candidate/`)), noteId, { timeout: 30000 })
    const seeded = await freezePage.evaluate((target) => {
      const key = Object.keys(localStorage).find((item) =>
        item.includes(`/${target}/candidate/`))
      if (!key) return null
      return { key, draft: JSON.parse(localStorage.getItem(key)) }
    }, noteId)
    assert(seeded?.draft, '320.0 冻结候选未落盘')
    assert(seeded.draft.candidateVersionId, '320.0 冻结候选缺少候选 ID')
    const frozenInk = seeded.draft.blocks.find((block) => block.kind === 'ink')
    assert(frozenInk?.rawInkJson === rawInkJson, `冻结草稿未保留原始 ink JSON：${brief(frozenInk)}`)
    assert(frozenInk.rawInkJsonSize === rawInkJsonSize,
      `冻结草稿原始 ink JSON 长度=${frozenInk.rawInkJsonSize}`)
    assert(frozenInk.sha256 === base.ink.sha256, '冻结草稿 ink 摘要与源包不一致')
    assert(frozenInk.ink?.width === 320, '冻结草稿解析对象尺寸不是 320')
    await freezePage.close()

    const page = await newPage(ownerContext, 'owner-fixed-ink-320-reopen')
    const submissions = trackSubmissions(page)
    await page.goto(`${WEB_BASE}/native-notes?note=${noteId}`, { waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await page.getByText('发现独立的待确认候选草稿').waitFor({ timeout: 30000 })
    const downloadPromise = page.waitForEvent('download', { timeout: 15000 })
    await page.getByRole('button', { name: '下载候选草稿' }).first().click()
    const exported = JSON.parse(readFileSync(await (await downloadPromise).path(), 'utf8'))
    assert(exported.complete === true, `320.0 冻结 ink 导出未标记完整：${brief(exported.verification)}`)
    const exportedInk = (exported.materials ?? []).find((item) => item.kind === 'ink')
    assert(exportedInk?.verified === true, `320.0 冻结 ink 导出未通过校验：${brief(exportedInk)}`)
    assert(exportedInk.rawInkJson === rawInkJson, '候选导出未保留原始 ink JSON')
    assert(exportedInk.rawInkJsonSize === rawInkJsonSize, '候选导出未保留原始 ink JSON 长度')
    assert(exportedInk.sha256 === base.ink.sha256, '候选导出 ink 摘要与源包不一致')
    assert(exportedInk.previewSha256 === base.ink.previewSha256, '候选导出预览摘要不一致')
    assert(exportedInk.ink?.width === 320, '候选导出解析对象尺寸不是 320')
    assert(Buffer.from(exportedInk.bytesBase64, 'base64').equals(base.ink.bytes),
      '候选导出丢失原始预览字节')

    await page.getByRole('button', { name: '恢复候选继续编辑' }).click()
    await page.waitForFunction((expected) => {
      const element = document.querySelector('input[aria-label="笔记标题"]')
      return element && element.value === expected
    }, candidateTitle, { timeout: 30000 })
    assert(submissions.length === 0, `320.0 冻结 ink 恢复时发起了上传：${submissions.length}`)

    await page.evaluate(({ slotKey }) => {
      const slot = JSON.parse(localStorage.getItem(slotKey))
      const ink = slot.blocks.find((block) => block.kind === 'ink')
      ink.rawInkJson = ink.rawInkJson.replace('320.0', '321.0')
      localStorage.setItem(slotKey, JSON.stringify(slot))
    }, { slotKey: seeded.key })
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await page.getByText('发现独立的待确认候选草稿').waitFor({ timeout: 30000 })
    await page.getByRole('button', { name: '恢复候选继续编辑' }).click()
    await page.getByText('冻结候选固定材料不完整，已阻止保存').waitFor({ timeout: 30000 })
    await page.getByText(/原始 JSON/).first().waitFor({ timeout: 30000 })
    assert(await page.getByRole('button', { name: '保存笔记' }).first().isDisabled(),
      '320.0 原始 ink JSON 被篡改后仍允许保存')
    assert(submissions.length === 0, `320.0 原始 ink JSON 被篡改后仍发起上传：${submissions.length}`)
    assert(await page.evaluate((key) => localStorage.getItem(key), seeded.key),
      '320.0 原始 ink JSON 被篡改后候选槽被误清')
    assert(await page.evaluate((key) => localStorage.getItem(key), mainKey),
      '320.0 原始 ink JSON 被篡改后主槽被误清')

    const tamperedDownload = page.waitForEvent('download', { timeout: 15000 })
    await page.getByRole('button', { name: '下载候选草稿' }).first().click()
    const tampered = JSON.parse(readFileSync(await (await tamperedDownload).path(), 'utf8'))
    assert(tampered.complete === false, '篡改 320.0 原始 ink JSON 后导出错误标记为完整')
    const tamperedInk = (tampered.materials ?? []).find((item) => item.kind === 'ink')
    assert(tamperedInk?.verified === false, '篡改 320.0 原始 ink JSON 后导出错误标记为已校验')
    assert(tamperedInk.rawInkJson === rawInkJson,
      '篡改后导出未保留冻结的原始 ink JSON')
    assert(tamperedInk.rawInkJsonSize === rawInkJsonSize, '篡改后导出丢失原始 ink JSON 长度')
    assert(tamperedInk.sha256 === base.ink.sha256, '篡改后导出丢失原始 ink 摘要')
    assert(tamperedInk.previewSha256 === base.ink.previewSha256, '篡改后导出丢失原始预览摘要')
    assert(Buffer.from(tamperedInk.bytesBase64, 'base64').equals(base.ink.bytes),
      '篡改后导出丢失原始预览字节')
    await capture(page, '14c-owner-fixed-ink-320-incomplete')
    await page.close()
    return {
      noteId,
      candidateVersionId: seeded.draft.candidateVersionId,
      rawInkJson,
      rawInkJsonSize,
      nonCanonicalInkRecovered: true,
      nonCanonicalInkExported: true,
      tamperedRawInkJsonRejected: true,
    }
  })

  await check('满配额时旧候选可枚举/加载/恢复/导出，新上传在 write 前被拒绝', async () => {
    const quotaNoteId = randomUUID()
    const quotaBlockId = randomUUID()
    const quotaCandidateId = randomUUID()
    const quotaTitle = `满配额旧候选 ${suffix}`
    const quotaBody = `满配额旧候选正文 ${suffix} `
      + '配'.repeat(300_000)
    const quotaBlocks = [{ kind: 'markdown', id: quotaBlockId, text: quotaBody }]
    const base = await uploadNoteMaterial(
      ownerToken, quotaNoteId, null, `满配额基线 ${suffix}`, `满配额基线正文 ${suffix}`)
    assert(base.upload.phase === 'Uploaded', `满配额基线阶段=${base.upload.phase}`)
    const baseBundle = await verifyBundle(ownerToken, base.versionId, '满配额基线')
    const quotaFrozen = frozenCandidateFields(
      JSON.stringify(baseBundle.input),
      baseBundle.manifest,
      quotaCandidateId,
      { title: quotaTitle, blocks: quotaBlocks },
    )
    const page = await newPage(ownerContext, 'owner-quota')
    const submissions = trackSubmissions(page)
    await page.route(
      `**/api/v1/native-notes/versions/${quotaCandidateId}/receipt`,
      (route) => route.fulfill({
        status: 503,
        contentType: 'application/json',
        body: JSON.stringify({ code: 50301, message: '隔离验收注入：满配额候选回执不可读' }),
      }),
    )
    await openNotesPage(page)
    const seeded = await page.evaluate((input) => {
      const baseKey = [
        'pim.nativeNoteDraft.v1',
        encodeURIComponent(input.ownerId),
        encodeURIComponent(location.origin),
        input.noteId,
      ].join('/')
      const slotKey = `${baseKey}/candidate/${encodeURIComponent(input.candidateId)}`
      const binding = {
        ownerId: input.ownerId,
        serverBinding: location.origin,
        noteId: input.noteId,
      }
      localStorage.setItem(slotKey, JSON.stringify({
        schemaVersion: 1,
        binding,
        title: input.title,
        blocks: input.blocks,
        baseVersionId: input.baseVersionId,
        candidateVersionId: input.candidateId,
        ...input.quotaFrozen,
        candidateFingerprint: input.fingerprint,
        updatedAt: new Date().toISOString(),
        localRevision: 1,
        localWriteId: 'qa-quota-candidate',
      }))
      return { baseKey, slotKey }
    }, {
      ownerId: ids.ownerUserId,
      noteId: quotaNoteId,
      candidateId: quotaCandidateId,
      title: quotaTitle,
      blocks: quotaBlocks,
      quotaFrozen,
      baseVersionId: base.versionId,
      fingerprint: candidateFingerprint(quotaTitle, base.versionId, quotaBlocks),
    })
    assert(seeded?.slotKey, '满配额候选夹具未写入')

    const fill = await page.evaluate(() => {
      const chunk = 'x'.repeat(64 * 1024)
      let count = 0
      try {
        for (;;) {
          localStorage.setItem(`__pim_quota_fill_${count}`, chunk)
          count += 1
        }
      } catch {
        if (count > 0) localStorage.removeItem(`__pim_quota_fill_${count - 1}`)
        return { count }
      }
    })
    assert(fill?.count > 0, '未能在隔离浏览器中填满 localStorage 配额')

    await page.goto(`${WEB_BASE}/native-notes?note=${quotaNoteId}`, { waitUntil: 'domcontentloaded' })
    await page.locator('input#native-note-title').waitFor({ timeout: 30000 })
    await page.getByText('发现独立的待确认候选草稿').waitFor({ timeout: 30000 })
    await page.getByText(quotaTitle).waitFor({ timeout: 30000 })
    const exportWhileFull = page.waitForEvent('download', { timeout: 15000 })
    await page.getByRole('button', { name: '下载候选草稿' }).first().click()
    const exportedWhileFull = JSON.parse(readFileSync(await (await exportWhileFull).path(), 'utf8'))
    assert(exportedWhileFull.complete === true, '满配额时旧候选无法完整导出')

    await page.getByRole('button', { name: '恢复候选继续编辑' }).click()
    await page.waitForFunction((expected) => {
      const element = document.querySelector('input[aria-label="笔记标题"]')
      return element && element.value === expected
    }, quotaTitle, { timeout: 30000 })
    assert((await page.locator('textarea[aria-label="正文块 1"]').inputValue()).startsWith(quotaBody.slice(0, 100)),
      '满配额时旧候选正文未完整恢复')

    await page.getByRole('button', { name: '保存笔记' }).first().click()
    await page.getByText(/冻结候选未落盘，尚未开始上传/).first().waitFor({ timeout: 30000 })
    assert(submissions.length === 0, `满配额时仍发起上传：${submissions.length}`)
    assert(await page.evaluate((slotKey) => localStorage.getItem(slotKey), seeded.slotKey),
      '满配额保存失败后旧候选槽被误清')

    await page.evaluate(() => {
      for (const key of Object.keys(localStorage)) {
        if (key.startsWith('__pim_quota_fill_')) localStorage.removeItem(key)
      }
    })
    await page.getByRole('button', { name: '重试同一提交' }).first().click()
    const saved = await waitForCurrent(ownerToken, quotaNoteId, (item) => {
      const note = JSON.parse(item.inputJson).note
      return note?.title === quotaTitle &&
        note.blocks?.some((block) => block.text === quotaBody)
    }, '满配额解除后的重试未成为服务器当前版')
    assert(saved.upload.versionId !== base.versionId, '满配额重试仍停留在基线版本')
    assert(submissions.length === 1, `满配额重试未只提交一次：${submissions.length}`)
    assert(await page.evaluate((slotKey) => localStorage.getItem(slotKey), seeded.slotKey),
      '新候选保存成功后误清了旧候选槽')
    await capture(page, '15-owner-quota-candidate-recovery')
    await page.evaluate(() => {
      for (const key of Object.keys(localStorage)) {
        if (key.startsWith('__pim_quota_fill_')) localStorage.removeItem(key)
      }
    })
    await page.close()
    return {
      noteId: quotaNoteId,
      oldCandidateVersionId: quotaCandidateId,
      savedVersionId: saved.upload.versionId,
      quotaRejectedNewUpload: true,
      oldCandidatePreserved: true,
    }
  })

  writeFileSync(path.join(OUT, 'report.json'), JSON.stringify({
    startedAt,
    finishedAt: new Date().toISOString(),
    webBase: WEB_BASE,
    apiBase: API_BASE,
    ids,
    checks,
    screenshots,
    consoleErrors,
    pageErrors,
  }, null, 2))
  console.log(`\n成果：${checks.filter((item) => item.status === 'PASS').length}/${checks.length} 通过`)
  console.log(`证据目录：${OUT}`)
} catch (error) {
  writeFileSync(path.join(OUT, 'report.json'), JSON.stringify({
    startedAt,
    finishedAt: new Date().toISOString(),
    webBase: WEB_BASE,
    apiBase: API_BASE,
    ids,
    checks,
    screenshots,
    consoleErrors,
    pageErrors,
    error: String(error?.stack ?? error),
  }, null, 2))
  console.error(`\n验收失败：${error?.message ?? error}`)
  process.exitCode = 1
} finally {
  await browser?.close().catch(() => undefined)
}
