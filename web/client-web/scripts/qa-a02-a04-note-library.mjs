/*
 * A02/A04 真实浏览器验收：真实构建产物 + 真实隔离 API。
 *
 * 业务数据来自真实 API。Playwright 路由只注入列表续页和刷新失败、
 * 搜索第 2 页失败及旧查询迟到。页间写入与游标失效走真实版本与列表接口。
 *
 * 待确认来源与 resolve-conflict 场景要求同仓 API 已合入 #633 的待确认检索和
 * POST /api/v1/native-notes/versions/{versionId}/resolve-conflict；脚本不 mock 这两项。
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
import { unzipSync } from 'fflate'
import { chromium } from 'playwright'
import { verifyE02UploadRecords } from './qa-e02-upload-records.mjs'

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
/** Compare instants without pinning the server's ISO offset spelling. */
const sameInstant = (actual, millis) => typeof actual === 'string'
  && Number.isFinite(Date.parse(actual)) && Date.parse(actual) === millis

const report = {
  boundary:
    '真实构建产物及一次性 PostgreSQL 支持的隔离 API。列表续页与刷新失败、搜索第 2 页失败和旧查询迟到由浏览器路由注入。'
    + '页间写入、列表游标与搜索续页失效、转写与材料处理任务走真实隔离 API；转写与视觉模型为回环替身。'
    + '另有一次 resolve-conflict 请求在路由层暂停，等另一会话真实推进当前版后原样放行，以取得真实 409；其余请求走真实服务。',
  apiBase: API_BASE,
  head: spawnSync('git', ['rev-parse', 'HEAD'], { encoding: 'utf8' }).stdout.trim(),
  worktreeDirty: spawnSync('git', ['status', '--porcelain'], { encoding: 'utf8' }).stdout.trim(),
  startedAt: new Date().toISOString(),
  injectedFaults: [],
  expectedOfflineConsoleErrors: [],
  evidenceGaps: {
    recordingInProgressPauseResume: {
      status: 'NOT-VERIFIED',
      reason: '列表音频摘要仅有 recordingCount/totalSamples/sampleRate/totalDurationMilliseconds；'
        + '完整材料校验只接受 phase=Completed|Interrupted，没有可观察的录音进行中、暂停或续录时钟字段。',
      observedContract: [
        'GET /api/v1/native-notes → audio: NativeNoteRecordingSummaryDto',
        'POST /api/v1/native-notes/asr-tasks → ASR 任务状态（不是录音暂停/续录时钟）',
      ],
    },
    serverSwitchThroughSettingsUi: {
      status: 'NOT-VERIFIED',
      reason: '账号隔离用同浏览器替换令牌后重载验证；服务器隔离用现有 pim.apiBase 绑定键与 '
        + 'pim:api-base-changed 事件验证，未驱动设置页远程连接表单。',
    },
    pureWebMaterialOnlyCreation: {
      status: 'NOT-COVERED',
      reason: '本轮 Web 验证带 placement=materialOnly 的输入包写入、读回与续写；'
        + '普通 Web 添加照片入口仍生成 inline，新建 materialOnly 照片的用户入口未覆盖。',
    },
    materialModelUpstream: {
      status: 'LIMITED',
      reason: '材料识别走真实隔离 API 与回环 fake vision；证明来源身份、卡位和正文保持，'
        + '不等同于真实视觉模型识别质量。',
    },
  },
  steps: [],
  apiLog: [],
  searchRequests: [],
  listReads: [],
  listResponses: [],
  consoleErrors: [],
}

function step(name, detail) {
  report.steps.push({ name, status: 'PASS', detail: detail ?? null })
  process.stdout.write(`PASS ${name}\n`)
}

let failedSteps = 0

async function run(name, action, { fatal = true } = {}) {
  try {
    const detail = await action()
    step(name, detail)
    return detail
  } catch (error) {
    failedSteps += 1
    report.steps.push({ name, status: 'FAIL', detail: String(error?.stack ?? error) })
    process.stdout.write(`FAIL ${name}\n${error?.stack ?? error}\n`)
    // 非致命步骤失败后仍继续跑其余独立步骤，让同一轮工件保留后续行为证据；
    // 最终退出码仍为失败，不会把红步骤放行。
    if (!fatal) return undefined
    throw error
  }
}

function finish() {
  report.finishedAt = new Date().toISOString()
  report.failedStepCount = failedSteps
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

async function apiBytes(path, token) {
  const response = await fetch(`${API_BASE}${path}`, {
    headers: { accept: 'application/zip', authorization: `Bearer ${token}` },
  })
  const bytes = Buffer.from(await response.arrayBuffer())
  report.apiLog.push(`GET ${path} → ${response.status} (${bytes.length} bytes)`)
  return {
    status: response.status,
    bytes,
    correlationId: response.headers.get('x-correlation-id'),
  }
}

/**
 * Compare the stable, uncompressed contents of a material bundle. ZIP container hashes are
 * recorded for retrieval, but entry timestamps may change between exports, so only the
 * decompressed entry digests are used as the before/after identity assertion.
 */
function bundleEvidence(bytes) {
  const entries = unzipSync(new Uint8Array(bytes))
  const names = Object.keys(entries).sort()
  const files = Object.fromEntries(names.map((name) => [name, sha256(Buffer.from(entries[name]))]))
  const version = JSON.parse(Buffer.from(entries['material-version.json']).toString('utf8'))
  const manifest = JSON.parse(Buffer.from(entries['materials.json']).toString('utf8'))
  return {
    containerSha256: sha256(bytes),
    sizeBytes: bytes.length,
    entryNames: names,
    files,
    digest: sha256(JSON.stringify(files)),
    versionId: version.id ?? null,
    noteId: version.note?.id ?? null,
    manifestVersionId: manifest.versionId ?? null,
    manifestNoteId: manifest.noteId ?? null,
  }
}

async function bundleFor(token, versionId) {
  const response = await apiBytes(`/api/v1/native-notes/versions/${versionId}/bundle`, token)
  assert.equal(response.status, 200, `材料包读取失败：${versionId} → ${response.status}`)
  return bundleEvidence(response.bytes)
}

async function unpackBundle(token, versionId) {
  const response = await apiBytes(`/api/v1/native-notes/versions/${versionId}/bundle`, token)
  assert.equal(response.status, 200, `材料包读取失败：${versionId} → ${response.status}`)
  const entries = unzipSync(new Uint8Array(response.bytes))
  const readText = (name) => {
    assert.ok(Object.hasOwn(entries, name), `材料包缺少 ${name}`)
    return Buffer.from(entries[name]).toString('utf8')
  }
  return {
    names: Object.keys(entries).sort(),
    has: (name) => Object.hasOwn(entries, name),
    sha256: (name) => sha256(Buffer.from(entries[name])),
    readText,
    document: readText('document.md'),
  }
}

/** Deterministic 16 kHz mono 16-bit WAV bytes for the real material manifest. */
function wavBytes(samples) {
  const dataLength = samples * 2
  const buffer = Buffer.alloc(44 + dataLength)
  buffer.write('RIFF', 0, 'ascii')
  buffer.writeUInt32LE(36 + dataLength, 4)
  buffer.write('WAVE', 8, 'ascii')
  buffer.write('fmt ', 12, 'ascii')
  buffer.writeUInt32LE(16, 16)
  buffer.writeUInt16LE(1, 20)
  buffer.writeUInt16LE(1, 22)
  buffer.writeUInt32LE(16_000, 24)
  buffer.writeUInt32LE(32_000, 28)
  buffer.writeUInt16LE(2, 32)
  buffer.writeUInt16LE(16, 34)
  buffer.write('data', 36, 'ascii')
  buffer.writeUInt32LE(dataLength, 40)
  return buffer
}

async function uploadNote(token, {
  noteId, title, body, blocks, summary, overview, tags,
  createdAtMillis, updatedAtMillis, rootMillis, revision, baseVersionId, recordings, capture,
}) {
  const versionId = randomUUID()
  const noteBlocks = blocks ?? [{ id: randomUUID(), kind: 'markdown', text: body }]
  const noteRecordings = recordings ?? []
  const note = {
    schemaVersion: 1,
    id: noteId,
    revision,
    title,
    createdAtMillis,
    // 客户端可信内容保存时钟；省略即表示旧记录没有可核对的编辑时间。
    ...(updatedAtMillis === undefined ? {} : { updatedAtMillis }),
    blocks: noteBlocks,
    ...(summary ? { summary } : {}),
    ...(overview ? { overview } : {}),
    ...(tags ? { tags } : {}),
  }
  const inputJson = JSON.stringify({
    schemaVersion: 1,
    id: versionId,
    createdAtMillis: rootMillis,
    note,
    recordings: noteRecordings,
  })
  const noteRaw = Buffer.from(JSON.stringify(note), 'utf8')
  const markdown = Buffer.from(
    noteBlocks.filter((block) => block.kind === 'markdown').map((block) => block.text).join('\n\n'),
    'utf8',
  )
  const files = [
    { path: 'note.json', kind: 'Document', sha256: sha256(noteRaw), sizeBytes: noteRaw.length },
    { path: 'document.md', kind: 'Markdown', sha256: sha256(markdown), sizeBytes: markdown.length },
  ]
  const bytes = { 'note.json': noteRaw, 'document.md': markdown }
  for (const recording of noteRecordings) {
    const recordingRaw = Buffer.from(JSON.stringify(recording), 'utf8')
    const prefix = `recordings/${recording.id}`
    const manifestPath = `${prefix}/manifest.json`
    files.push({
      path: manifestPath, kind: 'RecordingManifest',
      sha256: sha256(recordingRaw), sizeBytes: recordingRaw.length,
      recordingId: recording.id,
    })
    bytes[manifestPath] = recordingRaw
    for (const chunk of recording.chunks) {
      const raw = wavBytes(chunk.samples)
      const path = `${prefix}/s${String(chunk.segment).padStart(4, '0')}`
        + `-c${String(chunk.index).padStart(6, '0')}.wav`
      files.push({
        path, kind: 'AudioChunk', sha256: sha256(raw), sizeBytes: raw.length,
        recordingId: recording.id, segment: chunk.segment,
        chunkIndex: chunk.index, samples: chunk.samples,
      })
      bytes[path] = raw
    }
  }
  const manifestJson = JSON.stringify({
    schemaVersion: 1,
    versionId,
    noteId,
    revision,
    inputSha256: sha256(Buffer.from(inputJson, 'utf8')),
    files,
  })
  if (capture) Object.assign(capture, { versionId, inputJson, manifestJson })
  const begin = await api('POST', '/api/v1/native-notes/versions', {
    token,
    body: {
      versionId,
      noteId,
      baseVersionId: baseVersionId ?? null,
      inputJson,
      manifestJson,
      storageConsent: true,
    },
  })
  assert.equal(begin.status, 200, `begin 失败 ${begin.status} ${JSON.stringify(begin.body)?.slice(0, 200)}`)
  const upload = dataOf(begin.body)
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
// 凭据只留在本次进程内；报告只写展示字段。
const showAccount = ({ id, username, mode }) => ({ id, username, mode })
report.accounts = { jia: showAccount(jia) }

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
const yiToken = dataOf(yiLogin.body).accessToken
report.accounts.yi = { id: dataOf(yiCreate.body)?.id, username: yiName, mode: 'admin-created' }

const NOTES = {
  body: { noteId: randomUUID(), title: '甲·正文定位', createdMillis: utc(2026, 10, 1),
    editedMillis: utc(2026, 11, 3, 2) },
  material: { noteId: randomUUID(), title: '甲·材料定位', createdMillis: utc(2026, 10, 30, 1, 30),
    materialRootMillis: utc(2026, 11, 10) },
  olderLongEdit: { noteId: randomUUID(), title: '甲·排序-先建后改', createdMillis: utc(2026, 10, 5),
    editedMillis: utc(2026, 11, 26) },
  newerShortEdit: { noteId: randomUUID(), title: '甲·排序-后建先改', createdMillis: utc(2026, 11, 20),
    editedMillis: utc(2026, 11, 21) },
  // e139 固定三篇：甲一 9-1 创建 / 9-18 编辑；甲二 9-14 创建 / 编辑未知；
  // 甲三 9-5 创建 / 9-12 编辑 / 9-20 仅补传同一版本（编辑时间保持 9-12）。
  jia1: { noteId: randomUUID(), title: '甲一', createdMillis: utc(2026, 9, 1),
    editedMillis: utc(2026, 9, 18, 2) },
  jia2: { noteId: randomUUID(), title: '甲二', createdMillis: utc(2026, 9, 14) },
  jia3: { noteId: randomUUID(), title: '甲三', createdMillis: utc(2026, 9, 5),
    editedMillis: utc(2026, 9, 12), repackageMillis: utc(2026, 9, 20) },
  private: { noteId: randomUUID(), title: '乙·私有笔记' },
  sortFillers: [],
  paging: [],
  multiBlock: { noteId: randomUUID(), title: '甲·两块定位', createdMillis: utc(2026, 9, 10) },
  derived: { noteId: randomUUID(), title: '甲·派生来源隔离', createdMillis: utc(2026, 9, 11) },
  returnPaging: [],
}

await run('甲·正文定位：创建 → 正文编辑（真实版本链）', async () => {
  NOTES.body.v1 = await uploadNote(jia.token, {
    noteId: NOTES.body.noteId, title: NOTES.body.title, body: '初稿，尚无关键词。',
    createdAtMillis: NOTES.body.createdMillis, updatedAtMillis: NOTES.body.createdMillis,
    rootMillis: NOTES.body.createdMillis, revision: 1,
  })
  NOTES.body.v2 = await uploadNote(jia.token, {
    noteId: NOTES.body.noteId, title: NOTES.body.title,
    body: '正文含关键词：梯度 在第一段。',
    createdAtMillis: NOTES.body.createdMillis, updatedAtMillis: NOTES.body.editedMillis,
    rootMillis: NOTES.body.editedMillis,
    revision: 2, baseVersionId: NOTES.body.v1,
  })
})

await run('甲·材料定位：创建 → 仅整理（正文不变，材料包根更晚）', async () => {
  // 正文不含查询词，只有整理产物（总结/概览/标签）命中，用来隔离同一篇的派生来源。
  const body = '材料篇正文（整理产物另存）。'
  NOTES.material.v1 = await uploadNote(jia.token, {
    noteId: NOTES.material.noteId, title: NOTES.material.title, body,
    summary: '材料总结：梯度裁剪参数。',
    overview: '概览：梯度概览。',
    tags: ['梯度'],
    createdAtMillis: NOTES.material.createdMillis, updatedAtMillis: NOTES.material.createdMillis,
    rootMillis: NOTES.material.createdMillis, revision: 1,
  })
  NOTES.material.v2 = await uploadNote(jia.token, {
    noteId: NOTES.material.noteId, title: NOTES.material.title, body,
    summary: '材料总结：梯度裁剪参数。',
    overview: '概览：梯度概览。',
    tags: ['梯度'],
    createdAtMillis: NOTES.material.createdMillis, updatedAtMillis: NOTES.material.materialRootMillis,
    rootMillis: NOTES.material.materialRootMillis,
    revision: 1, baseVersionId: NOTES.material.v1,
  })
})

await run('甲·同篇两块：查询词只落在第 2 块', async () => {
  NOTES.multiBlock.block1 = randomUUID()
  NOTES.multiBlock.block2 = randomUUID()
  NOTES.multiBlock.v1 = await uploadNote(jia.token, {
    noteId: NOTES.multiBlock.noteId, title: NOTES.multiBlock.title,
    blocks: [
      { id: NOTES.multiBlock.block1, kind: 'markdown', text: '第一块只写开场，不含查询词。' },
      { id: NOTES.multiBlock.block2, kind: 'markdown', text: '第二块写学习率调度与余量。' },
    ],
    createdAtMillis: NOTES.multiBlock.createdMillis,
    rootMillis: NOTES.multiBlock.createdMillis, revision: 1,
  })
})

await run('排序对照两篇：先建后改 / 后建先改', async () => {
  NOTES.olderLongEdit.v1 = await uploadNote(jia.token, {
    noteId: NOTES.olderLongEdit.noteId, title: NOTES.olderLongEdit.title, body: '排序对照一。',
    createdAtMillis: NOTES.olderLongEdit.createdMillis,
    updatedAtMillis: NOTES.olderLongEdit.editedMillis,
    rootMillis: NOTES.olderLongEdit.editedMillis, revision: 1,
  })
  NOTES.newerShortEdit.v1 = await uploadNote(jia.token, {
    noteId: NOTES.newerShortEdit.noteId, title: NOTES.newerShortEdit.title, body: '排序对照二。',
    createdAtMillis: NOTES.newerShortEdit.createdMillis,
    updatedAtMillis: NOTES.newerShortEdit.editedMillis,
    rootMillis: NOTES.newerShortEdit.editedMillis, revision: 1,
  })
})

await run('e139 固定三篇：甲一 / 甲二（编辑未知）/ 甲三（仅补传同版本）', async () => {
  NOTES.jia1.v1 = await uploadNote(jia.token, {
    noteId: NOTES.jia1.noteId, title: NOTES.jia1.title, body: '甲一正文。',
    createdAtMillis: NOTES.jia1.createdMillis, updatedAtMillis: NOTES.jia1.editedMillis,
    rootMillis: NOTES.jia1.editedMillis, revision: 1,
  })
  // 旧端形状：revision >= 1 且没有可信 updatedAtMillis，服务端读回编辑时间必须是空。
  NOTES.jia2.v1 = await uploadNote(jia.token, {
    noteId: NOTES.jia2.noteId, title: NOTES.jia2.title, body: '甲二正文。',
    createdAtMillis: NOTES.jia2.createdMillis,
    rootMillis: NOTES.jia2.createdMillis, revision: 1,
  })
  NOTES.jia3.v1 = await uploadNote(jia.token, {
    noteId: NOTES.jia3.noteId, title: NOTES.jia3.title, body: '甲三正文。',
    createdAtMillis: NOTES.jia3.createdMillis, updatedAtMillis: NOTES.jia3.editedMillis,
    rootMillis: NOTES.jia3.editedMillis, revision: 1,
  })
  NOTES.jia3.v2 = await uploadNote(jia.token, {
    noteId: NOTES.jia3.noteId, title: NOTES.jia3.title, body: '甲三正文。',
    createdAtMillis: NOTES.jia3.createdMillis,
    rootMillis: NOTES.jia3.repackageMillis, revision: 1, baseVersionId: NOTES.jia3.v1,
  })
})

await run('49 篇排序填充：让 e139 三篇在两种顺序下都跨真实 50 条分页边界', async () => {
  for (let index = 1; index <= 49; index += 1) {
    const noteId = randomUUID()
    const created = utc(2026, 9, 2) + index * 60_000
    const edited = utc(2026, 9, 13) + index * 60_000
    await uploadNote(jia.token, {
      noteId, title: `甲·排序填充${index}`, body: `排序填充 第 ${index} 篇`,
      createdAtMillis: created, updatedAtMillis: edited,
      rootMillis: edited, revision: 1,
    })
    NOTES.sortFillers.push({ noteId, title: `甲·排序填充${index}` })
  }
})

await run('22 篇分页样本（真实页大小 20 → 两页）', async () => {
  for (let index = 1; index <= 22; index += 1) {
    const noteId = randomUUID()
    const created = utc(2026, 8, 1) + index * 60_000
    await uploadNote(jia.token, {
      noteId, title: `甲·分页${index}`, body: `分页词 第 ${index} 篇`,
      createdAtMillis: created, updatedAtMillis: created, rootMillis: created, revision: 1,
    })
    NOTES.paging.push({ noteId, title: `甲·分页${index}` })
  }
})

await run('45 篇返回位置样本（真实页大小 20 → 三页）', async () => {
  for (let index = 1; index <= 45; index += 1) {
    const noteId = randomUUID()
    const created = utc(2026, 7, 1) + index * 60_000
    await uploadNote(jia.token, {
      noteId, title: `甲·返回词${String(index).padStart(2, '0')}`,
      body: `返回词 第 ${index} 篇，用于核对从后页打开后的浏览位置。`,
      createdAtMillis: created, rootMillis: created, revision: 1,
    })
    NOTES.returnPaging.push({ noteId, title: `甲·返回词${String(index).padStart(2, '0')}` })
  }
})

await run('乙·私有篇（同词 梯度）', async () => {
  NOTES.private.v1 = await uploadNote(yiToken, {
    noteId: NOTES.private.noteId, title: NOTES.private.title,
    body: '乙的私有内容：梯度 只属于乙。',
    createdAtMillis: utc(2026, 11, 2, 11), updatedAtMillis: utc(2026, 11, 2, 11),
    rootMillis: utc(2026, 11, 2, 11), revision: 1,
  })
})

report.notes = NOTES
writeFileSync(resolve(out, 'notes.json'), JSON.stringify(NOTES, null, 2))

/* ── 浏览器 ──────────────────────────────────────────────────────── */

let browser
const pageContextIds = new WeakMap()
let contextSequence = 0
const intentionalOfflineUntil = new WeakMap()

async function newContext(token, faults = {}) {
  const contextId = ++contextSequence
  const context = await browser.newContext({
    viewport: faults.viewport ?? { width: 1440, height: 950 },
    serviceWorkers: 'block',
  })
  if (faults.clipboard) {
    await context.grantPermissions(['clipboard-read', 'clipboard-write'], { origin: base })
  }
  await context.addInitScript(({ access }) => {
    // 账号隔离场景会先写入新令牌，再让本脚本跳过重载时的令牌覆盖。
    if (localStorage.getItem('pim.qaKeepToken') === '1') return
    localStorage.setItem('pim.accessToken', access)
  }, { access: token })
  const list = faults.list
  if (list) {
    await context.route((url) => url.pathname === '/api/v1/native-notes/directory', async (route) => {
      const request = route.request()
      const url = new URL(request.url())
      if (request.method() === 'GET' && url.searchParams.get('cursor') === list.failedCursor) {
        list.failures.push({ url: request.url(), status: 503 })
        await route.fulfill({
          status: 503,
          json: { code: 50301, message: list.message },
          headers: { 'x-correlation-id': list.correlationId },
        })
        return
      }
      await route.continue()
    })
  }
  const holdFirstRead = faults.holdDirectoryFirstRead
  const failRefresh = faults.failDirectoryRefresh
  if (holdFirstRead || failRefresh) {
    await context.route((url) => url.pathname === '/api/v1/native-notes/directory', async (route) => {
      const request = route.request()
      const url = new URL(request.url())
      if (request.method() !== 'GET' || url.searchParams.get('cursor') !== null) {
        await route.fallback()
        return
      }
      if (failRefresh?.enabled) {
        failRefresh.hits += 1
        await route.fulfill({
          status: 503,
          headers: { 'x-correlation-id': failRefresh.correlationId },
          json: { code: 50301, message: failRefresh.message },
        })
        return
      }
      if (holdFirstRead?.active) {
        holdFirstRead.hits += 1
        if (!holdFirstRead.startedAt) holdFirstRead.startedAt = Date.now()
        await holdFirstRead.promise
        // apiFetch 到 60 秒会中止页面侧请求；路由随后放行时可能已取消。
        await route.continue().catch(() => undefined)
        return
      }
      await route.fallback()
    })
  }
  context.on('request', (request) => {
    const url = new URL(request.url())
    if (request.method() === 'GET' && url.pathname === '/api/v1/native-notes/directory') {
      const read = {
        offset: Number(url.searchParams.get('offset') ?? '0'),
        limit: Number(url.searchParams.get('limit') ?? '0'),
        sort: url.searchParams.get('sort'),
        cursor: url.searchParams.get('cursor'),
        folderId: url.searchParams.get('folderId'),
        at: new Date().toISOString(),
      }
      report.listReads.push(read)
      list?.reads.push(read)
    }
  })
  // 记录每个列表响应中服务端实际返回的 noteId 顺序，供页面行序逐条对照。
  context.on('response', async (response) => {
    const url = new URL(response.url())
    if (response.request().method() !== 'GET' || url.pathname !== '/api/v1/native-notes/directory'
      || response.status() !== 200) return
    try {
      const page1 = dataOf(await response.json())
      report.listResponses.push({
        offset: Number(url.searchParams.get('offset') ?? '0'),
        limit: Number(url.searchParams.get('limit') ?? '0'),
        sort: url.searchParams.get('sort'),
        cursor: url.searchParams.get('cursor'),
        // 新契约显式返回 nextCursor（末页为 null）；旧服务端没有该字段。
        nextCursor: Object.prototype.hasOwnProperty.call(page1 ?? {}, 'nextCursor')
          ? page1.nextCursor ?? null : undefined,
        total: Number(page1?.total ?? 0),
        noteIds: (page1?.items ?? []).map((item) => item.noteId),
        atMillis: Date.now(),
      })
    } catch {
      // 页面切换查询时被取消的请求没有响应体，不作为证据。
    }
  })
  await context.route('**/api/v1/search*', async (route) => {
    const url = new URL(route.request().url())
    const pageNo = Number(url.searchParams.get('page') ?? '1')
    const query = url.searchParams.get('q') ?? ''
    report.searchRequests.push({
      context: contextId,
      url: url.toString(),
      frameUrl: route.request().frame?.().url?.() ?? null,
      origin: url.origin,
      query,
      page: pageNo,
      scope: url.searchParams.get('scope'),
      match: url.searchParams.get('match'),
      sort: url.searchParams.get('sort'),
      noteFields: url.searchParams.get('noteFields'),
      revision: url.searchParams.get('resultSetRevision'),
      at: new Date().toISOString(),
    })
    if (faults.searchConflict?.holdPageOne
      && pageNo === 1
      && !url.searchParams.get('resultSetRevision')) {
      await new Promise((release) => {
        faults.searchConflict.releasePageOne = release
      })
    }
    if (faults.searchNetworkFailure?.query === query
      && faults.searchNetworkFailure.remaining > 0) {
      faults.searchNetworkFailure.remaining -= 1
      faults.searchNetworkFailure.hits.push({
        at: new Date().toISOString(),
        page: pageNo,
        url: route.request().url(),
      })
      await route.abort('failed')
      return
    }
    if (faults.searchParseFailure?.query === query
      && faults.searchParseFailure.remaining > 0) {
      faults.searchParseFailure.remaining -= 1
      faults.searchParseFailure.hits.push({
        at: new Date().toISOString(),
        page: pageNo,
        url: route.request().url(),
      })
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: '{"code":0,"message":"ok","data":',
      })
      return
    }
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
    if (message.type() !== 'error') return
    if (message.text().includes('net::ERR_INTERNET_DISCONNECTED')
      && (intentionalOfflineUntil.get(page) ?? 0) >= Date.now()) {
      report.expectedOfflineConsoleErrors.push({
        at: new Date().toISOString(),
        url: message.location().url,
        text: message.text(),
      })
      return
    }
    const heldFirstRead = faults.holdDirectoryFirstRead
    if (heldFirstRead && /net::ERR_ABORTED|net::ERR_FAILED|ERR_CANCELED|Failed to fetch/.test(message.text())
      && (message.location().url === ''
        || message.location().url.startsWith(`${base}/api/v1/native-notes/directory`))) {
      heldFirstRead.consoleFailures.push({
        url: message.location().url,
        text: message.text(),
      })
      return
    }
    const networkError = /^Failed to load resource: the server responded with a status of (409|503)\b/.exec(message.text())
    const url = message.location().url
    const failRefresh = faults.failDirectoryRefresh
    if (failRefresh && networkError?.[1] === '503'
      && url.startsWith(`${base}/api/v1/native-notes/directory`)) {
      failRefresh.consoleFailures.push({ url, status: 503, text: message.text() })
      return
    }
    if (list && networkError && url.startsWith(`${base}/api/v1/native-notes/directory?`)) {
      list.consoleFailures.push({ url, status: Number(networkError[1]), text: message.text() })
      return
    }
    const searchConflict = faults.searchConflict
    if (searchConflict && networkError?.[1] === '409' && url.startsWith(`${base}/api/v1/search?`)
      && new URL(url).searchParams.get('q') === searchConflict.query) {
      searchConflict.consoleFailures.push({ url, text: message.text() })
      return
    }
    const searchNetworkFailure = faults.searchNetworkFailure
    if (searchNetworkFailure && /net::ERR_FAILED|Failed to fetch/i.test(message.text())
      && (url === '' || url.startsWith(`${base}/api/v1/search?`))) {
      searchNetworkFailure.consoleFailures.push({ url, text: message.text() })
      return
    }
    const resolveConflict = faults.resolveConflict
    if (resolveConflict && networkError?.[1] === '409'
      && url.startsWith(`${base}/api/v1/native-notes/versions/`)
      && url.endsWith('/resolve-conflict')) {
      resolveConflict.consoleFailures.push({
        url,
        status: Number(networkError[1]),
        text: message.text(),
      })
      return
    }
    const diagnosticSentinel = faults.diagnosticSentinel
    if (diagnosticSentinel?.query && networkError?.[1] === '503'
      && url.startsWith(`${base}/api/v1/search?`)
      && new URL(url).searchParams.get('q') === diagnosticSentinel.query) {
      diagnosticSentinel.consoleFailures.push({ url, text: message.text() })
      return
    }
    report.consoleErrors.push(message.text())
  })
  page.on('pageerror', (error) => report.consoleErrors.push(String(error)))
  pageContextIds.set(page, contextId)
  return page
}

async function setPageOffline(page, offline) {
  await page.context().setOffline(offline)
  intentionalOfflineUntil.set(page, Date.now() + (offline ? 60_000 : 2_000))
  await page.evaluate((value) => {
    window.dispatchEvent(new Event(value ? 'offline' : 'online'))
  }, offline)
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

const readingPosition = (page) => page.evaluate(() => {
  const panel = document.querySelector('#note-conflict-panel')
  const panelRect = panel?.getBoundingClientRect()
  const panelTop = panelRect?.top ?? null
  const panelBottom = panelRect?.bottom ?? null
  let node = panel?.parentElement ?? null
  while (node) {
    const style = getComputedStyle(node)
    if (node.scrollHeight > node.clientHeight + 1 && /(auto|scroll)/.test(style.overflowY)) {
      return {
        scroller: `${node.tagName.toLowerCase()}.${String(node.className).split(/\s+/)[0] ?? ''}`,
        scrollTop: node.scrollTop,
        panelTop,
        panelBottom,
        viewportHeight: window.innerHeight,
      }
    }
    node = node.parentElement
  }
  return {
    scroller: 'window', scrollTop: window.scrollY, panelTop, panelBottom,
    viewportHeight: window.innerHeight,
  }
})

const listOrder = (page) => page.$$eval('article[data-note-id]', (nodes) =>
  nodes.map((node) => node.getAttribute('data-note-id')))

async function searchPageResponse(page, query, pageNumber, action) {
  const [response] = await Promise.all([
    page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET'
        && url.pathname === '/api/v1/search'
        && url.searchParams.get('q') === query
        && Number(url.searchParams.get('page') ?? 1) === pageNumber
    }, { timeout: 25_000 }),
    action(),
  ])
  return response
}

async function searchResponseMatching(page, expectation, action) {
  const [response] = await Promise.all([
    page.waitForResponse((candidate) => {
      const url = new URL(candidate.url())
      if (candidate.request().method() !== 'GET' || url.pathname !== '/api/v1/search') return false
      if (url.searchParams.get('q') !== expectation.query) return false
      if (Number(url.searchParams.get('page') ?? '1') !== (expectation.page ?? 1)) return false
      if (Object.hasOwn(expectation, 'noteFields')
        && url.searchParams.get('noteFields') !== expectation.noteFields) return false
      if (expectation.match !== undefined
        && url.searchParams.get('match') !== expectation.match) return false
      if (expectation.sort !== undefined
        && url.searchParams.get('sort') !== expectation.sort) return false
      return true
    }, { timeout: 25_000 }),
    action(),
  ])
  return response
}

const NOTE_FIELD_ORDER = ['title', 'body', 'transcript', 'summary', 'overview', 'tags']
const NOTE_FIELD_LABELS = {
  title: '标题',
  body: '正文',
  transcript: '转写',
  summary: '总结',
  overview: '概览',
  tags: '标签',
}

function noteFieldsValue(fields) {
  return NOTE_FIELD_ORDER.every((field) => fields.includes(field))
    ? null
    : NOTE_FIELD_ORDER.filter((field) => fields.includes(field)).join(',')
}

async function waitForNoteTarget(page, expected) {
  await page.waitForFunction((status) => {
    const node = document.querySelector('[data-search-target-status]')
    return node?.getAttribute('data-search-target-status') === status
  }, expected, { timeout: 25_000 })
  const target = page.locator('[data-search-target-status]')
  return {
    status: await target.getAttribute('data-search-target-status'),
    field: await target.getAttribute('data-search-target-field'),
    text: (await target.innerText()).replace(/\s+/g, ' '),
  }
}

/**
 * The editor sits below the note list on narrow screens and below a version
 * panel that fills in after mount. Wait for both chrome reads to settle before
 * measuring the reading anchor, otherwise a later loader is indistinguishable
 * from a product scroll jump.
 */
async function waitForNoteChrome(page, timeout = 25_000) {
  await page.waitForFunction(() =>
    !document.querySelector('[aria-label="正在读取笔记库"]'), null, { timeout })
  await page.getByRole('list', { name: '版本历史列表' })
    .waitFor({ state: 'visible', timeout }).catch(() => undefined)
}

async function waitForInViewport(page, locator, timeout = 15_000) {
  await locator.waitFor({ state: 'visible', timeout })
  const element = await locator.elementHandle({ timeout })
  await page.waitForFunction((node) => {
    const rect = node.getBoundingClientRect()
    return rect.width > 0 && rect.height > 0
      && rect.top >= -1 && rect.bottom <= window.innerHeight + 1
  }, element, { timeout })
}

async function waitForStableBox(page, locator, timeout = 15_000) {
  await locator.waitFor({ state: 'visible', timeout })
  const deadline = Date.now() + timeout
  let previous = null
  let stableSamples = 0
  while (Date.now() < deadline) {
    const box = await locator.evaluate((node) => {
      const rect = node.getBoundingClientRect()
      let scroller = node.parentElement
      while (scroller) {
        const style = getComputedStyle(scroller)
        if (/(auto|scroll)/.test(style.overflowY)
          && scroller.scrollHeight > scroller.clientHeight + 1) break
        scroller = scroller.parentElement
      }
      const scrollerRect = scroller?.getBoundingClientRect()
      const containerTop = scroller && scrollerRect
        ? rect.top - scrollerRect.top - scroller.clientTop
        : rect.top
      const containerLeft = scroller && scrollerRect
        ? rect.left - scrollerRect.left - scroller.clientLeft
        : rect.left
      return {
        x: rect.x,
        y: rect.y,
        width: rect.width,
        height: rect.height,
        containerX: containerLeft,
        containerY: containerTop,
        containerWidth: scroller?.clientWidth ?? window.innerWidth,
        containerHeight: scroller?.clientHeight ?? window.innerHeight,
        scrollContainer: scroller
          ? `${scroller.tagName.toLowerCase()}.${String(scroller.className).split(/\s+/)[0] ?? ''}`
          : 'window',
        scrollContainerTop: scroller?.scrollTop ?? window.scrollY,
        scrollX: window.scrollX,
        scrollY: window.scrollY,
        viewportWidth: window.innerWidth,
        viewportHeight: window.innerHeight,
      }
    })
    const visible = box.width > 0 && box.height > 0
      && box.x >= -1 && box.x + box.width <= box.viewportWidth + 1
      && box.y >= -1 && box.y + box.height <= box.viewportHeight + 1
    const insideContainer = box.width > 0 && box.height > 0
      && box.containerX >= -1 && box.containerX + box.width <= box.containerWidth + 1
      && box.containerY >= -1 && box.containerY + box.height <= box.containerHeight + 1
    if (visible && insideContainer && previous
      && Math.abs(box.x - previous.x) <= 1
      && Math.abs(box.y - previous.y) <= 1
      && Math.abs(box.containerX - previous.containerX) <= 1
      && Math.abs(box.containerY - previous.containerY) <= 1
      && box.scrollContainer === previous.scrollContainer
      && Math.abs(box.scrollContainerTop - previous.scrollContainerTop) <= 1
      && Math.abs(box.scrollY - previous.scrollY) <= 1) {
      stableSamples += 1
    } else {
      stableSamples = 0
    }
    if (visible && insideContainer && stableSamples >= 4) return box
    previous = box
    await page.waitForTimeout(120)
  }
  throw new Error(`元素未在视口内稳定：${JSON.stringify(previous)}`)
}

async function waitForNoteFieldChips(page, selectedLabels) {
  const scope = page.locator('[aria-label="笔记内容范围"]')
  await page.waitForFunction((labels) => {
    const container = document.querySelector('[aria-label="笔记内容范围"]')
    if (!container) return false
    return labels.every((label) => {
      const button = [...container.querySelectorAll('button')]
        .find((item) => item.textContent?.trim() === label)
      return button?.getAttribute('aria-pressed') === 'true'
    })
  }, selectedLabels, { timeout: 10_000 })
  return scope
}

async function verifyListRecovery(token, notes) {
  const trace = {
    reads: [], failures: [], consoleFailures: [],
    correlationId: `corr-list-read-${tag}`,
  }
  const page = await newContext(token, { list: trace })
  const more = page.getByRole('button', { name: '加载更多笔记', exact: true })
  const retry = page.getByRole('button', { name: '重试更新', exact: true })
  const reload = page.getByRole('button', { name: '重新加载列表', exact: true })
  const seededIds = Object.values(notes).flatMap((fixture) => {
    if (Array.isArray(fixture)) return fixture.map(({ noteId }) => noteId)
    return fixture.v1 && fixture !== notes.private ? [fixture.noteId] : []
  }).sort()

  async function listResponse(cursor, action) {
    const [response] = await Promise.all([
      page.waitForResponse((candidate) => {
        const url = new URL(candidate.url())
        return candidate.request().method() === 'GET' && url.pathname === '/api/v1/native-notes/directory'
          && url.searchParams.get('cursor') === cursor
          && url.searchParams.get('sort') === 'recent_edited'
      }, { timeout: 25_000 }),
      action(),
    ])
    const url = new URL(response.url())
    assert.equal(url.searchParams.get('offset'), '0', '游标续页与重开均应请求 offset=0')
    assert.equal(url.searchParams.get('limit'), '50', '列表请求应保留页大小')
    return response
  }

  async function listPage(cursor, action) {
    const response = await listResponse(cursor, action)
    assert.equal(response.status(), 200, `列表读取失败 ${response.status()}`)
    const data = dataOf(await response.json())
    assert.ok(Object.hasOwn(data, 'nextCursor'), '服务应返回 nextCursor')
    assert.ok(data.nextCursor === null || typeof data.nextCursor === 'string' && data.nextCursor.length > 0,
      'nextCursor 应为可继续的游标或显式 null')
    return data
  }

  async function waitForCards(ids) {
    await page.waitForFunction((expected) => {
      const actual = [...document.querySelectorAll('article[data-note-id]')]
        .map((node) => node.getAttribute('data-note-id'))
      return actual.length === expected.length && actual.every((id, index) => id === expected[index])
    }, ids, { timeout: 25_000 })
  }

  async function readToEnd(pages) {
    const usedCursors = new Set()
    while (pages.at(-1).nextCursor !== null) {
      const cursor = pages.at(-1).nextCursor
      assert.ok(!usedCursors.has(cursor), '同一轮不得反复给出相同游标')
      assert.ok(pages.length < Math.ceil(pages[0].total / 50), '列表续页超过服务报告的总页数')
      usedCursors.add(cursor)
      pages.push(await listPage(cursor, () => more.click()))
    }
    await more.waitFor({ state: 'hidden' })
    const rows = pages.flatMap(({ items }) => items)
    const ids = rows.map(({ noteId }) => noteId)
    assert.deepEqual([...ids].sort(), seededIds, '从首页到末页必须覆盖种子组，且每篇只出现一次')
    await waitForCards(ids)
    return rows
  }

  const openFirstPage = () => listPage(null, () =>
    page.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' }))

  const readingPosition = (anchor) => anchor.evaluate((node) => {
    const scroller = node.closest('[data-note-list-scroller]')
    return {
      connected: node.isConnected,
      top: scroller ? Math.round(node.getBoundingClientRect().top - scroller.getBoundingClientRect().top) : null,
    }
  })

  async function readingAnchor(noteId) {
    const anchor = await page.locator(`article[data-note-id="${noteId}"]`).elementHandle()
    await anchor.evaluate((node) => {
      const scroller = node.closest('[data-note-list-scroller]')
      scroller.scrollTop += node.getBoundingClientRect().top - scroller.getBoundingClientRect().top - 12
    })
    const before = await readingPosition(anchor)
    assert.ok(before.top >= 0 && before.top <= 24, '验收应从列表中部已滚动的位置开始')
    return { anchor, before }
  }

  async function expectFailure(cursor, action, message) {
    trace.failedCursor = cursor
    trace.message = message
    const from = trace.reads.length
    try {
      const failed = await listResponse(cursor, action)
      assert.equal(failed.status(), 503)
      assert.equal((await failed.json()).code, 50301, '隔离列表失败应带业务码 50301')
      assert.equal(await failed.headerValue('x-correlation-id'), trace.correlationId,
        '隔离列表失败应带关联编号')
      await retry.waitFor({ state: 'visible' })
      assert.equal(await retry.evaluate(node => Boolean(node.closest('[data-note-list-scroller]'))), false,
        '就地重试动作应位于卡片滚动区之外')
      await page.getByRole('alert').filter({ has: retry }).filter({ hasText: message })
        .waitFor({ state: 'visible' })
      const requests = trace.reads.slice(from)
      assert.ok(requests.length > 0 && requests.every((request) => request.cursor === cursor),
        '自动重试应保留失败请求的游标')
      report.injectedFaults.push({
        kind: 'list-read-error',
        message,
        status: 503,
        code: 50301,
        correlationId: trace.correlationId,
        requests,
      })
    } finally {
      trace.failedCursor = undefined
    }
  }

  try {
    let originalRows
    await run('列表续页失败与刷新失败：保留原卡和浏览位置，按原入口重试至末页', async () => {
      const first = await openFirstPage()
      assert.ok(first.nextCursor, '夹具应跨 50 条列表分页边界')
      const firstIds = first.items.map(({ noteId }) => noteId)
      await waitForCards(firstIds)
      const { anchor, before } = await readingAnchor(firstIds[8])
      await expectFailure(first.nextCursor, () => more.click(), '隔离注入：列表续页暂不可用')
      assert.deepEqual(await listOrder(page), firstIds, '续页失败后应保留原卡')
      assert.deepEqual(await readingPosition(anchor), before, '续页失败后应保留原卡的位置')
      const retryFrom = trace.reads.length
      const second = await listPage(first.nextCursor, () => retry.click())
      assert.deepEqual(trace.reads.slice(retryFrom).map(({ cursor }) => cursor), [first.nextCursor],
        '手动重试应只请求失败的续页')
      const pages = [first, second]
      originalRows = await readToEnd(pages)
      assert.deepEqual(await readingPosition(anchor), before, '成功追加不应移动原卡')
      await retry.waitFor({ state: 'hidden' })
      const fullOrder = originalRows.map(({ noteId }) => noteId)
      const refresh = page.getByRole('button', { name: '刷新笔记库', exact: true })
      await expectFailure(null, () => refresh.click(), '隔离注入：列表刷新暂不可用')
      assert.deepEqual(await listOrder(page), fullOrder, '刷新失败后应保留所有已载入的卡片')
      assert.deepEqual(await readingPosition(anchor), before, '刷新失败后应保留原卡的位置')
      assert.equal(pages.length, 3, '原列表应完整加载三页，才能覆盖刷新重试的全部游标')
      assert.equal(pages.at(-1).nextCursor, null, '原列表末页应显式返回 nextCursor:null')
      const refreshFrom = trace.reads.length
      const refreshCursors = [null, ...pages.slice(0, -1).map(({ nextCursor }) => nextCursor)]
      // 首屏响应后页面还会自动续读后续页；先注册三次真实响应监听，避免按钮隐藏时只读到两页。
      const refreshResponses = refreshCursors.map((cursor) =>
        page.waitForResponse((candidate) => {
          const url = new URL(candidate.url())
          return candidate.request().method() === 'GET'
            && url.pathname === '/api/v1/native-notes/directory'
            && url.searchParams.get('cursor') === cursor
            && url.searchParams.get('sort') === 'recent_edited'
        }, { timeout: 25_000 }))
      await retry.click()
      const responses = await Promise.all(refreshResponses)
      for (const [index, response] of responses.entries()) {
        const url = new URL(response.url())
        assert.equal(url.searchParams.get('offset'), '0', `刷新第 ${index + 1} 页应请求 offset=0`)
        assert.equal(url.searchParams.get('limit'), '50', `刷新第 ${index + 1} 页应保留页大小`)
        assert.equal(url.searchParams.get('cursor'), refreshCursors[index],
          `刷新第 ${index + 1} 页应沿原游标读取`)
        assert.equal(response.status(), 200, `刷新第 ${index + 1} 页应返回 HTTP 200`)
        const data = dataOf(await response.json())
        assert.ok(Object.hasOwn(data, 'nextCursor'), `刷新第 ${index + 1} 页应显式返回 nextCursor`)
        assert.equal(data.nextCursor, pages[index].nextCursor,
          `刷新第 ${index + 1} 页的 nextCursor 应沿原页面链`)
        assert.deepEqual(data.items.map(({ noteId }) => noteId), pages[index].items.map(({ noteId }) => noteId),
          `刷新第 ${index + 1} 页应读回原页完整行序`)
      }
      await waitForCards(fullOrder)
      await retry.waitFor({ state: 'hidden' })
      const refreshReads = trace.reads.slice(refreshFrom)
      assert.deepEqual(refreshReads.map(({ cursor }) => cursor), refreshCursors,
        '手动刷新重试应从首页重新读回所有已加载页，并在末页停止')
      assert.equal(refreshReads.length, 3, '手动刷新重试成功后不应额外请求下一页')
      assert.deepEqual(await readingPosition(anchor), before, '刷新重试成功后应保留原卡的位置')
      await page.screenshot({ path: resolve(out, '13-list-retry-restored.png'), fullPage: true })
      return { firstCursor: first.nextCursor, lastCursor: pages.at(-1).nextCursor,
        total: fullOrder.length, originalPosition: before, order: fullOrder, refreshCursors }
    })

    async function verifyRestart(fixture, previousVersionId, expectedRows, expectedOnFirstPage, updatedAtMillis) {
      const first = await openFirstPage()
      assert.ok(first.nextCursor)
      const firstIds = first.items.map(({ noteId }) => noteId)
      assert.equal(firstIds.includes(fixture.noteId), expectedOnFirstPage,
        '页间写入前必须核实该篇位于该场景所需的页边界一侧')
      await waitForCards(firstIds)
      const { anchor, before } = await readingAnchor(firstIds[8])
      const title = `${fixture.title}（页间新版）`
      const body = `页间写入的新正文 ${title}`
      const versionId = await uploadNote(token, {
        noteId: fixture.noteId, title, body, baseVersionId: previousVersionId,
        revision: 2, createdAtMillis: fixture.createdMillis, updatedAtMillis,
        rootMillis: utc(2026, 11, 29, 1),
      })
      const rejected = await listResponse(first.nextCursor, () => more.click())
      assert.equal(rejected.status(), 409, '页间写入后旧游标应返回 HTTP 409')
      trace.failures.push({ url: rejected.url(), status: 409 })
      const { code, message } = await rejected.json()
      const correlationId = await rejected.headerValue('x-correlation-id')
      assert.equal(code, 40901)
      assert.ok(message.includes('从第一页重新开始') && correlationId)
      await reload.waitFor({ state: 'visible' })
      assert.equal(await reload.evaluate(node => Boolean(node.closest('[data-note-list-scroller]'))), false,
        '重新加载列表动作应位于卡片滚动区之外')
      await page.getByText(correlationId, { exact: true }).waitFor({ state: 'visible' })
      assert.deepEqual(await listOrder(page), firstIds, '游标失效提示应保留已读卡片')
      assert.deepEqual(await readingPosition(anchor), before, '游标失效提示应保留原卡位置')
      await more.waitFor({ state: 'hidden' })

      const restarted = await listPage(null, () => reload.click())
      assert.notEqual(restarted.nextCursor, first.nextCursor, '重开后必须使用新一轮的游标')
      const pages = [restarted]
      const rows = await readToEnd(pages)
      assert.deepEqual(rows.map(({ noteId }) => noteId), expectedRows.map(({ noteId }) => noteId),
        '重开后的整组行序应反映预期的页间移动')
      const moved = rows.find(({ noteId }) => noteId === fixture.noteId)
      assert.equal(moved.currentVersionId, versionId, '列表应在同一笔记身份下返回新当前版本')
      if (updatedAtMillis === undefined) assert.equal(moved.lastModifiedAt ?? null, null)
      else assert.equal(Date.parse(moved.lastModifiedAt), updatedAtMillis)
      await page.locator(`article[data-note-id="${fixture.noteId}"]`)
        .getByText(title, { exact: true }).waitFor({ state: 'visible' })
      const current = await api('GET', `/api/v1/native-notes/${fixture.noteId}/current`, { token })
      assert.equal(current.status, 200)
      const draft = dataOf(current.body)
      assert.equal(draft.upload.versionId, versionId)
      assert.equal(JSON.parse(draft.inputJson).note.blocks[0].text, body)
      return { rows, evidence: {
        noteId: fixture.noteId, previousVersionId, versionId, firstIds, oldCursor: first.nextCursor,
        failure: { status: 409, code, message, correlationId, originalPosition: before },
        newCursor: restarted.nextCursor, lastCursor: pages.at(-1).nextCursor,
        order: rows.map(({ noteId }) => noteId),
      } }
    }

    let movedUp
    await run('未读笔记前移使旧游标失效，重开后首行读回新版并完整续读', async () => {
      const fixture = notes.jia3
      const expected = [
        originalRows.find(({ noteId }) => noteId === fixture.noteId),
        ...originalRows.filter(({ noteId }) => noteId !== fixture.noteId),
      ]
      movedUp = await verifyRestart(fixture, fixture.v2, expected, false, utc(2026, 11, 29))
      return movedUp.evidence
    })

    await run('已读笔记后移使旧游标失效，重开后下一页读回新版且全组无重漏', async () => {
      const fixture = notes.jia1
      const expected = movedUp.rows.filter(({ noteId }) => noteId !== fixture.noteId)
      const insertAt = expected.findIndex((row) => Date.parse(row.lastModifiedAt ?? row.createdAt) < fixture.createdMillis)
      assert.ok(insertAt >= 50, '旧端内容改动后回落到创建时间，该篇必须越过首屏边界')
      expected.splice(insertAt, 0, movedUp.rows.find(({ noteId }) => noteId === fixture.noteId))
      const result = await verifyRestart(fixture, fixture.v1, expected, true, undefined)
      await page.screenshot({ path: resolve(out, '14-list-restarted-after-write.png'), fullPage: true })
      return result.evidence
    })
  } finally {
    await page.context().close()
    for (const failure of trace.consoleFailures) {
      if (!trace.failures.some(({ url, status }) => url === failure.url && status === failure.status)) {
        report.consoleErrors.push(failure.text)
      }
    }
  }
}

async function verifyA10FirstReadTimeoutAndRefreshRetention(token) {
  const hold = {
    active: true,
    hits: 0,
    startedAt: 0,
    release: null,
    promise: null,
    consoleFailures: [],
  }
  hold.promise = new Promise((resolve) => { hold.release = resolve })
  const refreshFault = {
    enabled: false,
    hits: 0,
    message: '隔离注入：列表刷新暂不可用',
    correlationId: `corr-a10-refresh-${tag}`,
    consoleFailures: [],
  }
  const page = await newContext(token, {
    holdDirectoryFirstRead: hold,
    failDirectoryRefresh: refreshFault,
  })
  const readDiagnostics = () => page.evaluate(() => {
    const records = []
    for (const [key, value] of Object.entries(localStorage)) {
      if (key !== 'pim.clientDiagnostics.v1'
        && !key.startsWith('pim.clientDiagnostics.v1.')) continue
      try {
        const parsed = JSON.parse(value)
        if (Array.isArray(parsed)) records.push(...parsed)
      } catch {
        // A damaged unrelated scope must not hide the current scope evidence.
      }
    }
    return records
  })
  const readRecord = async (id) => (await readDiagnostics()).find((record) => record.id === id) ?? null
  const snapshot = () => page.evaluate(() => {
    const scroller = document.querySelector('[data-note-list-scroller]')
    if (!scroller) return null
    const bounds = scroller.getBoundingClientRect()
    const rows = [...scroller.querySelectorAll('article[data-note-id]')]
    const visible = rows.filter((node) => {
      const rect = node.getBoundingClientRect()
      return rect.bottom > bounds.top + 1 && rect.top < bounds.bottom - 1
    })
    return {
      scrollTop: Math.round(scroller.scrollTop),
      scrollHeight: scroller.scrollHeight,
      clientHeight: scroller.clientHeight,
      cardCount: rows.length,
      visibleIds: visible.map((node) => node.getAttribute('data-note-id')),
      visibleText: visible.map((node) =>
        (node.innerText ?? '').replace(/\s+/g, ' ').trim().slice(0, 120)),
    }
  })
  const countText = async () => {
    const node = page.locator('p').filter({ hasText: /共 \d+ 篇/ }).first()
    await node.waitFor({ state: 'visible', timeout: 25_000 })
    return (await node.innerText()).replace(/\s+/g, ' ').trim()
  }

  try {
    return await run('A10 首读 60 秒超时与刷新失败：具体原因、就地重试、列表/滚动/DOM 保留', async () => {
      const evidence = {
        boundary: '真实构建产物 + 真实隔离 API + 真实 Chromium。首读由 Playwright 路由暂挂真实 '
          + '/api/v1/native-notes/directory 请求，超时来自生产 apiFetch 的 60 秒 AbortController；'
          + '刷新失败由路由返回真实 503 信封与关联编号，未替换全局 fetch 或直接调用组件。',
        timeout: {},
        refresh: {},
      }
      const placeholder = page.getByRole('status', { name: '正在读取笔记库' })
      await page.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
      await placeholder.waitFor({ state: 'visible', timeout: 25_000 })
      await page.waitForFunction(() => document.querySelectorAll('article[data-note-id]').length === 0)
      assert.ok(hold.hits > 0, '首读必须命中被暂挂的真实列表请求')
      await page.waitForTimeout(2_000)
      assert.ok(await placeholder.isVisible(), '60 秒超时发生前仍应显示紧凑占位')
      assert.equal(await page.getByText('笔记库读取失败', { exact: true }).count(), 0,
        '请求未结束前不得提前显示首读失败')
      evidence.timeout.before = {
        placeholder: '正在读取笔记库…',
        visible: true,
        errorVisible: false,
        heldRequestHits: hold.hits,
      }

      const timeoutMessage = '请求超时：超过 60 秒未收到服务器响应'
      const timeoutAlert = page.getByRole('alert').filter({
        has: page.getByRole('button', { name: '重试读取', exact: true }),
      })
      await timeoutAlert.waitFor({ state: 'visible', timeout: 75_000 })
      assert.ok((await timeoutAlert.innerText()).includes(timeoutMessage),
        '首读错误应显示具体超时文案')
      const elapsedMs = Date.now() - hold.startedAt
      assert.ok(elapsedMs >= 60_000, `超时必须来自生产 60 秒计时：${elapsedMs}ms`)
      assert.ok(elapsedMs < 75_000, `超时反馈不应被额外自动重放拖长：${elapsedMs}ms`)
      await placeholder.waitFor({ state: 'hidden' })
      assert.equal(await page.getByText('还没有原生笔记', { exact: true }).count(), 0,
        '首读超时不得显示“成功返回空集合”的空状态')
      const retryRead = timeoutAlert.getByRole('button', { name: '重试读取', exact: true })
      await retryRead.waitFor({ state: 'visible' })
      const timeoutDetails = timeoutAlert.locator('details')
      assert.equal(await timeoutDetails.evaluate((node) => node.open), false,
        '首读错误详情应默认收起')
      await timeoutDetails.locator('summary').click()
      const timeoutDetailsText = (await timeoutDetails.innerText()).replace(/\s+/g, ' ')
      const timeoutHref = await timeoutDetails.getByRole('link', { name: '查看诊断' }).getAttribute('href')
      const timeoutDiagnosticId = new URL(timeoutHref, base).searchParams.get('id')
      assert.match(timeoutDiagnosticId, /^web-/)
      assert.ok(timeoutDetailsText.includes(`关联编号 ${timeoutDiagnosticId}`),
        `超时详情应含客户端失败编号：${timeoutDetailsText}`)
      const timeoutRecord = await readRecord(timeoutDiagnosticId)
      assert.ok(timeoutRecord, '首读超时必须在重试前写入客户端失败记录')
      assert.equal(timeoutRecord.path, '/api/v1/native-notes/directory')
      assert.equal(timeoutRecord.attempts[0].outcome, 'failed')
      assert.equal(timeoutRecord.attempts[0].kind, 'timeout')
      assert.equal(timeoutRecord.attempts[0].status, null)
      assert.equal(timeoutRecord.attempts[0].code, null)
      assert.equal(timeoutRecord.resolved, false)
      evidence.timeout.after = {
        elapsedMs,
        message: timeoutMessage,
        diagnosticId: timeoutDiagnosticId,
        detail: timeoutDetailsText,
        placeholderVisible: false,
        emptyStateVisible: false,
        diagnosticAttempt: timeoutRecord.attempts[0],
      }

      hold.active = false
      hold.release()
      const retryReadResponse = page.waitForResponse((candidate) => {
        const url = new URL(candidate.url())
        return candidate.request().method() === 'GET'
          && url.pathname === '/api/v1/native-notes/directory'
          && candidate.status() === 200
      }, { timeout: 25_000 })
      await retryRead.click()
      assert.equal((await retryReadResponse).status(), 200)
      await page.locator('article[data-note-id]').first().waitFor({ state: 'visible', timeout: 25_000 })
      await timeoutAlert.waitFor({ state: 'hidden' })
      await page.waitForFunction((id) => Object.entries(localStorage).some(([key, value]) =>
        (key === 'pim.clientDiagnostics.v1' || key.startsWith('pim.clientDiagnostics.v1.'))
        && value.includes(id) && value.includes('"resolved":true')), timeoutDiagnosticId,
      { timeout: 10_000 })
      const resolvedTimeout = await readRecord(timeoutDiagnosticId)
      assert.equal(resolvedTimeout?.attempts[0].outcome, 'failed', '成功重试后原超时失败必须保留')
      assert.ok(resolvedTimeout?.attempts.some((attempt) => attempt.outcome === 'succeeded'),
        '成功重试后应追加成功结果')
      evidence.timeout.retry = {
        status: 200,
        samePage: true,
        cards: await page.locator('article[data-note-id]').count(),
        attempts: resolvedTimeout?.attempts.map((attempt) => attempt.outcome),
        resolved: resolvedTimeout?.resolved,
        consoleFailures: hold.consoleFailures,
      }

      const scroller = page.locator('[data-note-list-scroller]')
      const totalBefore = await countText()
      const canScroll = await scroller.evaluate((node) => node.scrollHeight > node.clientHeight + 80)
      assert.ok(canScroll, '列表应足够长，才能验证非零浏览位置')
      await scroller.evaluate((node) => {
        node.scrollTop = Math.min(600, node.scrollHeight - node.clientHeight - 10)
      })
      const before = await snapshot()
      assert.ok(before && before.scrollTop > 0, `刷新前必须处于非零浏览位置：${JSON.stringify(before)}`)
      assert.ok(before.visibleIds.length > 0, '刷新前应记录可见行')
      await page.evaluate(() => {
        window.__a10RetainedRows = [...document.querySelectorAll(
          '[data-note-list-scroller] article[data-note-id]')]
      })
      const domStableBefore = await page.evaluate(() => Array.isArray(window.__a10RetainedRows)
        ? window.__a10RetainedRows.length : -1)
      evidence.refresh.before = {
        total: totalBefore,
        scrollTop: before.scrollTop,
        cardCount: before.cardCount,
        visibleIds: before.visibleIds,
        visibleText: before.visibleText,
        domRows: domStableBefore,
      }

      refreshFault.enabled = true
      await page.getByRole('button', { name: '刷新笔记库', exact: true }).click()
      const refreshAlert = page.getByRole('alert').filter({
        has: page.getByRole('button', { name: '重试更新', exact: true }),
      })
      await refreshAlert.waitFor({ state: 'visible', timeout: 15_000 })
      assert.ok(refreshFault.hits > 0, '刷新失败注入必须命中真实刷新请求')
      const afterFailure = await snapshot()
      const totalAfter = await countText()
      const domStableAfter = await page.evaluate(() => {
        const current = [...document.querySelectorAll(
          '[data-note-list-scroller] article[data-note-id]')]
        return current.length === window.__a10RetainedRows.length
          && current.every((node, index) => node === window.__a10RetainedRows[index] && node.isConnected)
      })
      assert.equal(afterFailure.scrollTop, before.scrollTop, '刷新失败必须保留 scrollTop')
      assert.equal(afterFailure.cardCount, before.cardCount, '刷新失败必须保留卡片计数')
      assert.deepEqual(afterFailure.visibleIds, before.visibleIds, '刷新失败必须保留可见行')
      assert.deepEqual(afterFailure.visibleText, before.visibleText, '刷新失败必须保留可见行文本')
      assert.equal(totalAfter, totalBefore, '刷新失败必须保留总数文案')
      assert.ok(domStableAfter, '刷新失败必须保留原 DOM 行节点')
      assert.equal(await refreshAlert.evaluate((node) =>
        Boolean(node.closest('[data-note-list-scroller]'))), false,
      '刷新错误卡必须位于列表滚动区外')
      const retryUpdate = refreshAlert.getByRole('button', { name: '重试更新', exact: true })
      await retryUpdate.waitFor({ state: 'visible' })
      assert.equal(await retryUpdate.evaluate((node) =>
        Boolean(node.closest('[data-note-list-scroller]'))), false,
      '重试更新按钮必须位于列表滚动区外')
      const refreshDetails = refreshAlert.locator('details')
      assert.equal(await refreshDetails.evaluate((node) => node.open), false,
        '刷新错误详情应默认收起')
      await refreshDetails.locator('summary').click()
      const refreshDetailsText = (await refreshDetails.innerText()).replace(/\s+/g, ' ')
      assert.ok(refreshDetailsText.includes('HTTP 503'), `刷新详情应含 HTTP 503：${refreshDetailsText}`)
      assert.ok(refreshDetailsText.includes('错误码 50301'), `刷新详情应含业务码：${refreshDetailsText}`)
      assert.ok(refreshDetailsText.includes(`关联编号 ${refreshFault.correlationId}`),
        `刷新详情应含关联编号：${refreshDetailsText}`)
      const refreshRecord = await readRecord(refreshFault.correlationId)
      assert.ok(refreshRecord, '刷新失败必须在重试前写入客户端失败记录')
      assert.equal(refreshRecord.attempts[0].kind, 'http')
      assert.equal(refreshRecord.attempts[0].status, 503)
      assert.equal(refreshRecord.attempts[0].code, 50301)
      assert.equal(refreshRecord.resolved, false)
      evidence.refresh.failed = {
        correlationId: refreshFault.correlationId,
        hits: refreshFault.hits,
        detail: refreshDetailsText,
        total: totalAfter,
        scrollTop: afterFailure.scrollTop,
        cardCount: afterFailure.cardCount,
        visibleIds: afterFailure.visibleIds,
        domStable: domStableAfter,
        diagnosticAttempt: refreshRecord.attempts[0],
        consoleFailures: refreshFault.consoleFailures,
      }

      refreshFault.enabled = false
      const retryUpdateResponse = page.waitForResponse((candidate) => {
        const url = new URL(candidate.url())
        return candidate.request().method() === 'GET'
          && url.pathname === '/api/v1/native-notes/directory'
          && candidate.status() === 200
      }, { timeout: 25_000 })
      await retryUpdate.click()
      assert.equal((await retryUpdateResponse).status(), 200)
      await refreshAlert.waitFor({ state: 'hidden', timeout: 25_000 })
      await page.waitForFunction((top) => {
        const node = document.querySelector('[data-note-list-scroller]')
        return node && Math.abs(node.scrollTop - top) <= 1
      }, before.scrollTop, { timeout: 10_000 })
      const afterRetry = await snapshot()
      const totalAfterRetry = await countText()
      assert.equal(afterRetry.scrollTop, before.scrollTop, '刷新重试成功后必须保留 scrollTop')
      assert.equal(afterRetry.cardCount, before.cardCount, '刷新重试成功后必须保留卡片计数')
      assert.deepEqual(afterRetry.visibleIds, before.visibleIds, '刷新重试成功后必须保留可见行')
      assert.equal(totalAfterRetry, totalBefore, '刷新重试成功后必须保留总数文案')
      await page.waitForFunction((id) => Object.entries(localStorage).some(([key, value]) =>
        (key === 'pim.clientDiagnostics.v1' || key.startsWith('pim.clientDiagnostics.v1.'))
        && value.includes(id) && value.includes('"resolved":true')), refreshFault.correlationId,
      { timeout: 10_000 })
      const resolvedRefresh = await readRecord(refreshFault.correlationId)
      assert.equal(resolvedRefresh?.attempts[0].outcome, 'failed', '成功重试后原刷新失败必须保留')
      assert.ok(resolvedRefresh?.attempts.some((attempt) => attempt.outcome === 'succeeded'),
        '成功重试后应追加成功结果')

      const diagnosticsPage = await page.context().newPage()
      try {
        await diagnosticsPage.goto(
          `${base}/diagnostics/client?id=${encodeURIComponent(timeoutDiagnosticId)}`,
          { waitUntil: 'domcontentloaded' },
        )
        await diagnosticsPage.getByText('已恢复', { exact: true })
          .waitFor({ state: 'visible', timeout: 25_000 })
        const timeoutFirstAttempt = await diagnosticsPage.locator('ol li').first().innerText()
        assert.ok(timeoutFirstAttempt.includes('失败') && timeoutFirstAttempt.includes('请求超时'),
          `诊断页应保留原超时失败：${timeoutFirstAttempt}`)
        await diagnosticsPage.goto(
          `${base}/diagnostics/client?id=${encodeURIComponent(refreshFault.correlationId)}`,
          { waitUntil: 'domcontentloaded' },
        )
        await diagnosticsPage.getByText('已恢复', { exact: true })
          .waitFor({ state: 'visible', timeout: 25_000 })
        const refreshFirstAttempt = await diagnosticsPage.locator('ol li').first().innerText()
        assert.ok(refreshFirstAttempt.includes('失败')
          && refreshFirstAttempt.includes('服务器返回错误')
          && refreshFirstAttempt.includes('HTTP 503')
          && refreshFirstAttempt.includes('code 50301'),
        `诊断页应保留原刷新失败：${refreshFirstAttempt}`)
        evidence.diagnosticReview = {
          timeout: { id: timeoutDiagnosticId, firstAttempt: timeoutFirstAttempt.replace(/\s+/g, ' ') },
          refresh: { id: refreshFault.correlationId, firstAttempt: refreshFirstAttempt.replace(/\s+/g, ' ') },
        }
      } finally {
        await diagnosticsPage.close()
      }
      evidence.refresh.retried = {
        status: 200,
        total: totalAfterRetry,
        scrollTop: afterRetry.scrollTop,
        cardCount: afterRetry.cardCount,
        visibleIds: afterRetry.visibleIds,
        attempts: resolvedRefresh?.attempts.map((attempt) => attempt.outcome),
        resolved: resolvedRefresh?.resolved,
      }
      report.injectedFaults.push(
        {
          kind: 'first-read-timeout',
          location: 'Playwright route: hold first /api/v1/native-notes/directory request until production 60s apiFetch timeout',
          hits: hold.hits,
          elapsedMs,
          timeoutDiagnosticId,
        },
        {
          kind: 'refresh-503',
          location: 'Playwright route: /api/v1/native-notes/directory first page → 503/50301 with correlation id',
          hits: refreshFault.hits,
          correlationId: refreshFault.correlationId,
        },
      )
      report.a10 = evidence
      await page.screenshot({ path: resolve(out, '16-a10-refresh-retained.png'), fullPage: true })
      return evidence
    })
  } finally {
    await page.context().close()
  }
}

async function verifyTranscriptLocation(page, token) {
  const continuedTerm = `恢复全选词${tag}`
  const continuedTitle = `甲·恢复全选 ${tag}`
  await uploadNote(token, {
    noteId: randomUUID(),
    title: continuedTitle,
    body: `恢复全选正文：${continuedTerm}。`,
    createdAtMillis: utc(2026, 11, 30),
    updatedAtMillis: utc(2026, 11, 30),
    rootMillis: utc(2026, 11, 30),
    revision: 1,
  })
  const seed = spawnSync('python3', [resolve(root, '../../scripts/ci/note-transcript-browser-fixture.py')], {
    env: { ...process.env, ACCEPTANCE_BASE: API_BASE },
    input: JSON.stringify({ access: token }),
    encoding: 'utf8',
    timeout: 185_000,
  })
  if (seed.error) throw seed.error
  assert.equal(seed.status, 0, `隔离转写夹具失败：${seed.stderr.trim()}`)
  const source = JSON.parse(seed.stdout)
  const params = new URLSearchParams({
    q: source.query, scope: 'note', sort: 'recent_created', match: 'any',
  })
  await page.goto(`${base}/search?${params}`, { waitUntil: 'domcontentloaded' })
  const hit = page.locator(`a[data-search-result="note|${source.noteId}|"]`)
  await hit.waitFor({ state: 'visible', timeout: 25_000 })
  const scope = page.locator('[aria-label="笔记内容范围"]')
  await scope.waitFor({ state: 'visible', timeout: 10_000 })
  let selected = [...NOTE_FIELD_ORDER]
  for (const other of NOTE_FIELD_ORDER.filter((field) => field !== 'transcript')) {
    selected = selected.filter((field) => field !== other)
    const response = await searchResponseMatching(
      page,
      { query: source.query, noteFields: noteFieldsValue(selected) },
      () => scope.getByRole('button', { name: NOTE_FIELD_LABELS[other], exact: true }).click(),
    )
    assert.equal(response.status(), 200, `转写范围关闭 ${other} 后搜索应成功`)
  }
  await page.waitForFunction(() =>
    new URL(location.href).searchParams.get('noteFields') === 'transcript')
  assert.equal(new URL(page.url()).searchParams.get('noteFields'), 'transcript',
    '逐项点击后应只剩转写范围')
  await hit.waitFor({ state: 'visible', timeout: 25_000 })
  assert.equal(await hit.locator('[data-search-field]').first().getAttribute('data-search-field'),
    'transcript', '转写范围结果应只标转写命中')
  const target = new URL(await hit.getAttribute('href'), base)
  assert.equal(target.searchParams.get('field'), 'transcript')
  assert.equal(target.searchParams.get('sourceVersion'), source.versionId)
  assert.equal(target.searchParams.get('sourceTask'), source.taskId)
  assert.equal(target.searchParams.get('sourceSegment'), String(source.segmentIndex))
  if (source.evidenceId) assert.equal(target.searchParams.get('sourceEvidence'), source.evidenceId)
  const [readSegment] = await Promise.all([
    page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET'
        && url.pathname === `/api/v1/native-notes/asr-tasks/${source.taskId}/segments`
        && url.searchParams.get('offset') === String(source.segmentIndex)
        && url.searchParams.get('limit') === '1'
    }, { timeout: 25_000 }),
    hit.click(),
  ])
  assert.equal(readSegment.status(), 200)
  const { items } = dataOf(await readSegment.json())
  assert.equal(items.length, 1)
  assert.equal(items[0].index, source.segmentIndex)
  if (source.evidenceId) assert.equal(items[0].evidenceId, source.evidenceId)
  assert.equal(sha256(items[0].transcript), source.transcriptSha256)
  const panel = page.locator('[data-search-derived="transcript"]')
  const mark = panel.locator('mark').filter({ hasText: /^真实浏览器核对$/ })
  await mark.waitFor({ state: 'visible', timeout: 25_000 })
  await page.waitForFunction(() => {
    const term = document.querySelector('[data-search-derived="transcript"] mark')
    const rect = term?.getBoundingClientRect()
    return rect && rect.top >= 0 && rect.bottom <= window.innerHeight
  }, undefined, { timeout: 10_000 })
  const panelText = await panel.innerText()
  assert.ok(panelText.includes(source.query))
  await page.screenshot({ path: resolve(out, '15-transcript-hit.png'), fullPage: true })
  await page.getByRole('link', { name: '返回搜索结果' }).click()
  await hit.and(page.locator('[aria-current="true"]')).waitFor({ state: 'visible', timeout: 25_000 })
  const returned = new URL(page.url())
  for (const [key, value] of params) assert.equal(returned.searchParams.get(key), value)
  assert.equal(await hit.getAttribute('aria-current'), 'true')
  await scope.getByRole('button', { name: '全选', exact: true }).click()
  await page.waitForFunction(() => !new URL(location.href).searchParams.has('noteFields'))
  await waitForNoteFieldChips(page, Object.values(NOTE_FIELD_LABELS))
  for (const label of Object.values(NOTE_FIELD_LABELS)) {
    assert.equal(
      await scope.getByRole('button', { name: label, exact: true }).getAttribute('aria-pressed'),
      'true',
      `恢复全选后“${label}”应显示为已选`,
    )
  }
  await page.waitForFunction(({ id, title }) => {
    const node = document.querySelector(`a[data-search-result="note|${id}|"]`)
    return node?.textContent?.includes(title)
  }, { id: source.noteId, title: source.title }, { timeout: 25_000 })
  const search = page.getByRole('textbox', { name: '全局搜索关键词' })
  await search.fill(continuedTerm)
  const continued = await searchResponseMatching(
    page,
    { query: continuedTerm, noteFields: null },
    () => page.getByRole('button', { name: '搜索', exact: true }).click(),
  )
  assert.equal(continued.status(), 200, '恢复全选后新查询应发出真实搜索')
  await page.getByText(continuedTitle, { exact: true }).waitFor({ state: 'visible', timeout: 25_000 })
  return {
    source,
    panelText,
    scopeNoteFields: 'transcript',
    continuedSearch: { query: continuedTerm, noteFields: null, status: continued.status() },
    returned: returned.pathname + returned.search,
  }
}

async function verifySearchRecovery(token, notes) {
  const query = '分页词'
  const searchConflict = {
    query,
    consoleFailures: [],
    holdPageOne: false,
    releasePageOne: null,
  }
  const page = await newContext(token, { searchConflict })
  const params = new URLSearchParams({ q: query, scope: 'note', sort: 'recent_created', match: 'any' })
  const more = page.getByRole('button', { name: '加载更多搜索结果', exact: true })
  const oldOrder = [...notes].reverse().map(({ noteId }) => noteId)
  const listedNoteIds = () => page.$$eval('a[data-search-result^="note|"]', (nodes) =>
    nodes.map((node) => node.getAttribute('data-search-result').split('|')[1]))
  const requestedRevision = (response) => new URL(response.url()).searchParams.get('resultSetRevision')
  let failedUrl

  try {
    const first = await searchPageResponse(page, query, 1, () =>
      page.goto(`${base}/search?${params}`, { waitUntil: 'domcontentloaded' }))
    assert.equal(first.status(), 200)
    const before = dataOf(await first.json())
    assert.match(before.resultSetRevision, /^[a-f0-9]{64}$/)
    assert.equal(before.totalCount, oldOrder.length)
    const oldPageIds = oldOrder.slice(0, before.pageSize)
    await page.getByText(`已加载 ${before.pageSize} / ${oldOrder.length} 条`).waitFor({ state: 'visible' })
    assert.deepEqual(await listedNoteIds(), oldPageIds)
    const retained = await page.locator(`a[data-search-result="note|${oldPageIds.at(-1)}|"]`).elementHandle()

    const noteId = randomUUID()
    const saved = utc(2026, 11, 28)
    // 轮询开启后，首页自动刷新可能抢在「加载更多」前换掉 revision。
    // 在本段仅暂停自动首页刷新，真实页间写入和 409 仍走服务端。
    searchConflict.holdPageOne = true
    let versionId
    let rejected
    try {
      versionId = await uploadNote(token, {
        noteId, title: '甲·搜索页间新增', body: '分页词 在首页返回之后加入。',
        createdAtMillis: saved, updatedAtMillis: saved, rootMillis: saved, revision: 1,
      })
      rejected = await searchPageResponse(page, query, 2, () => more.click())
    } finally {
      searchConflict.holdPageOne = false
      searchConflict.releasePageOne?.()
      searchConflict.releasePageOne = null
    }
    failedUrl = rejected.url()
    assert.equal(requestedRevision(rejected), before.resultSetRevision)
    assert.equal(rejected.status(), 409)
    const { code, message } = await rejected.json()
    const correlationId = await rejected.headerValue('x-correlation-id')
    assert.equal(code, 40901)
    assert.ok(message.includes('从第一页重新搜索') && correlationId)
    const reload = page.getByRole('button', { name: '重新加载搜索结果', exact: true })
    const alert = page.getByRole('alert').filter({ has: reload })
    await alert.getByText(correlationId, { exact: true }).waitFor({ state: 'visible' })
    assert.deepEqual(await listedNoteIds(), oldPageIds)
    assert.equal(await retained.evaluate((node) => node.isConnected), true, '提示重开时应保留原结果节点')
    await more.waitFor({ state: 'hidden' })

    const restarted = await searchPageResponse(page, query, 1, () => reload.click())
    assert.equal(restarted.status(), 200)
    assert.equal(requestedRevision(restarted), null, '重开首页应签发新结果版本')
    const newFirst = dataOf(await restarted.json())
    assert.match(newFirst.resultSetRevision, /^[a-f0-9]{64}$/)
    assert.notEqual(newFirst.resultSetRevision, before.resultSetRevision)
    const expected = [noteId, ...oldOrder]
    await page.getByText(`已加载 ${newFirst.pageSize} / ${expected.length} 条`).waitFor({ state: 'visible' })
    assert.deepEqual(await listedNoteIds(), expected.slice(0, newFirst.pageSize))
    const continued = await searchPageResponse(page, query, 2, () => more.click())
    assert.equal(continued.status(), 200)
    assert.equal(requestedRevision(continued), newFirst.resultSetRevision)
    const newLast = dataOf(await continued.json())
    assert.equal(newLast.resultSetRevision, newFirst.resultSetRevision)
    await page.getByText(`已加载 ${expected.length} / ${expected.length} 条`).waitFor({ state: 'visible' })
    assert.deepEqual(await listedNoteIds(), expected, '重新搜索后应按创建顺序覆盖所有命中')
    await more.waitFor({ state: 'hidden' })
    for (const [key, value] of params) assert.equal(new URL(page.url()).searchParams.get(key), value)
    await page.screenshot({ path: resolve(out, '16-search-restarted-results.png'), fullPage: true })
    return { noteId, versionId, oldPageIds, oldRevision: before.resultSetRevision,
      conflict: { code, message, correlationId }, newRevision: newFirst.resultSetRevision, noteIds: expected }
  } finally {
    await page.context().close()
    for (const failure of searchConflict.consoleFailures) {
      if (failure.url !== failedUrl) report.consoleErrors.push(failure.text)
    }
  }
}

async function verifyFieldScopes(token) {
  const terms = {
    title: `范围标题词${tag}`,
    body: `范围正文词${tag}`,
    summary: `范围总结词${tag}`,
    overview: `范围概览词${tag}`,
    tags: `范围标签词${tag}`,
  }
  const created = utc(2026, 11, 26)
  const fixture = { noteId: randomUUID(), title: `甲·范围目标 ${terms.title}` }
  fixture.versionId = await uploadNote(token, {
    noteId: fixture.noteId,
    title: fixture.title,
    body: `只有正文范围：${terms.body}。`,
    summary: `总结范围：${terms.summary}。`,
    overview: `概览范围：${terms.overview}。`,
    tags: [terms.tags],
    createdAtMillis: created,
    updatedAtMillis: created,
    rootMillis: created,
    revision: 1,
  })
  const fillers = []
  for (let index = 1; index <= 8; index += 1) {
    const noteId = randomUUID()
    const saved = created + index * 60_000
    await uploadNote(token, {
      noteId,
      title: `甲·范围填充${index} ${terms.title}`,
      body: `${terms.body} 填充 ${index}`,
      summary: `总结：${terms.summary}`,
      overview: `概览：${terms.overview}`,
      tags: [terms.tags],
      createdAtMillis: saved,
      updatedAtMillis: saved,
      rootMillis: saved,
      revision: 1,
    })
    fillers.push(noteId)
  }

  const page = await newContext(token)
  const viewport = page.viewportSize() ?? { width: 1440, height: 950 }
  const scroller = page.locator('[data-search-results-scroller]')
  const results = []
  try {
    for (const field of ['title', 'body', 'summary', 'overview', 'tags']) {
      const query = terms[field]
      const initial = await searchResponseMatching(
        page,
        { query, noteFields: null },
        () => page.goto(`${base}/search?q=${encodeURIComponent(query)}&scope=note`,
          { waitUntil: 'domcontentloaded' }),
      )
      assert.equal(initial.status(), 200, `${field} 首轮搜索应成功`)
      const scope = page.locator('[aria-label="笔记内容范围"]')
      await scope.waitFor({ state: 'visible', timeout: 10_000 })
      let selected = [...NOTE_FIELD_ORDER]
      let lastResponse
      for (const other of NOTE_FIELD_ORDER.filter((item) => item !== field)) {
        selected = selected.filter((item) => item !== other)
        const expected = noteFieldsValue(selected)
        lastResponse = await searchResponseMatching(
          page,
          { query, noteFields: expected },
          () => scope.getByRole('button', { name: NOTE_FIELD_LABELS[other], exact: true }).click(),
        )
        assert.equal(lastResponse.status(), 200, `${field} 关闭 ${other} 后搜索应成功`)
      }
      assert.deepEqual(selected, [field], '点击后只应保留目标内容范围')
      await page.waitForFunction((value) =>
        new URL(location.href).searchParams.get('noteFields') === value, field)
      const payload = dataOf(await lastResponse.json())
      const searchUrl = new URL(page.url())
      assert.equal(searchUrl.searchParams.get('noteFields'), field,
        `URL 应记录唯一范围 ${field}：${searchUrl.search}`)
      const cards = page.locator(`a[data-search-result^="note|"]`)
      await cards.first().waitFor({ state: 'visible', timeout: 25_000 })
      await page.waitForFunction((expected) => {
        const nodes = [...document.querySelectorAll(
          'a[data-search-result^="note|"] [data-search-field]')]
        return nodes.length > 0
          && nodes.every((node) => node.getAttribute('data-search-field') === expected)
      }, field, { timeout: 25_000 })
      const cardCount = await cards.count()
      assert.equal(cardCount, fillers.length + 1,
        `${field} 唯一范围应命中目标与填充共 ${fillers.length + 1} 篇：${cardCount}`)
      const fields = await page.$$eval('a[data-search-result^="note|"] [data-search-field]',
        (nodes) => nodes.map((node) => node.getAttribute('data-search-field')))
      assert.ok(fields.length > 0 && fields.every((value) => value === field),
        `${field} 结果只应标实际命中字段：${JSON.stringify(fields)}`)
      for (const item of payload.items ?? []) {
        assert.deepEqual((item.fieldLocations ?? []).map((location) => location.field), [field],
          `${field} 服务响应只应包含该字段位置：${JSON.stringify(item.fieldLocations)}`)
      }

      const card = page.locator(`a[data-search-result="note|${fixture.noteId}|"]`)
      await scroller.evaluate((node) => { node.scrollTop = node.scrollHeight })
      await page.waitForTimeout(100)
      await card.scrollIntoViewIfNeeded()
      await page.waitForTimeout(100)
      await scroller.evaluate((node) => {
        node.scrollTop = Math.max(1, node.scrollTop - 24)
      })
      await page.waitForTimeout(100)
      const scrollBefore = await scroller.evaluate((node) => node.scrollTop)
      assert.ok(scrollBefore > 0, `${field} 打开前应处于非零浏览位置：${scrollBefore}`)
      await card.click()
      await page.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
      const target = await waitForNoteTarget(page, 'found')
      await page.waitForTimeout(400)
      assert.equal(target.field, field, `${field} 命中入口应到达同一字段`)
      const highlight = page.locator(`[data-search-hit="${field}"]`)
      assert.equal(await highlight.count(), 1, `${field} 只应高亮一个命中位置`)
      const otherHits = await page.$$eval('[data-search-hit]',
        (nodes) => nodes.map((node) => node.getAttribute('data-search-hit')))
      assert.deepEqual([...new Set(otherHits)], [field], `${field} 不应高亮其他位置：${otherHits}`)
      const marked = await page.locator('[data-search-highlight-term]').allTextContents()
      assert.ok(marked.includes(query), `${field} 可见高亮应包含查询词：${JSON.stringify(marked)}`)
      if (field === 'title' || field === 'body') {
        const input = field === 'title'
          ? page.getByRole('textbox', { name: '笔记标题', exact: true })
          : page.getByRole('textbox', { name: '正文块 1', exact: true })
        const selection = await input.evaluate((element) => ({
          text: element.value.slice(element.selectionStart, element.selectionEnd),
        }))
        assert.equal(selection.text, query, `${field} 应选中查询词：${JSON.stringify(selection)}`)
      } else {
        const section = page.locator(`[data-search-derived="${field}"]`)
        await section.getByText(query, { exact: true }).waitFor({ state: 'visible', timeout: 10_000 })
      }
      const targetElement = field === 'title'
        ? page.getByRole('textbox', { name: '笔记标题', exact: true })
        : field === 'body'
          ? page.getByRole('textbox', { name: '正文块 1', exact: true })
          : page.locator(`[data-search-derived="${field}"]`)
      const box = await waitForStableBox(page, targetElement)
      assert.ok(box.x >= -1 && box.x + box.width <= viewport.width + 1
        && box.y >= -1 && box.y + box.height <= viewport.height + 1,
        `${field} 命中位置应进入视口：${JSON.stringify(box)}`)
      await page.screenshot({ path: resolve(out, `20-scope-${field}.png`), fullPage: true })

      const returnedResponse = await searchResponseMatching(
        page,
        { query, noteFields: field },
        () => page.getByRole('link', { name: '返回搜索结果' }).click(),
      )
      assert.equal(returnedResponse.status(), 200, `${field} 返回后应重新搜索`)
      await page.waitForURL(/\/search\?/, { timeout: 25_000 })
      const returnedUrl = new URL(page.url())
      assert.equal(returnedUrl.searchParams.get('q'), query, `${field} 返回后应保留查询`)
      assert.equal(returnedUrl.searchParams.get('noteFields'), field, `${field} 返回后应保留范围`)
      const returnedCard = page.locator(`a[data-search-result="note|${fixture.noteId}|"]`)
      await returnedCard.and(page.locator('[aria-current="true"]')).waitFor({ timeout: 25_000 })
      await page.waitForFunction((before) => {
        const node = document.querySelector('[data-search-results-scroller]')
        return node && Math.abs(node.scrollTop - before) <= 80
      }, scrollBefore, { timeout: 10_000 })
      const scrollAfter = await scroller.evaluate((node) => node.scrollTop)
      results.push({
        field,
        query,
        requestNoteFields: field,
        cardCount,
        marked,
        hitBox: box,
        scrollBefore,
        scrollAfter,
        returnedUrl: `${returnedUrl.pathname}${returnedUrl.search}`,
      })
    }
    report.fieldScopes = {
      fixture,
      fillers: fillers.length,
      results,
      transcript: {
        status: 'covered-by-verifyTranscriptLocation',
        detail: '转写范围在同一真实夹具上逐项点击到只剩 noteFields=transcript，'
          + '并核分片来源、可见 mark、返回后恢复全选与继续搜索。',
      },
    }
    return report.fieldScopes
  } finally {
    await page.context().close()
  }
}

async function verifyNarrowViewport(token) {
  const term = `窄屏正文词${tag}`
  const noteId = randomUUID()
  const saved = utc(2026, 11, 27)
  const versionId = await uploadNote(token, {
    noteId,
    title: `甲·窄屏范围 ${tag}`,
    body: `窄屏正文：${term}。`,
    summary: `总结：窄屏总结词${tag}`,
    createdAtMillis: saved,
    updatedAtMillis: saved,
    rootMillis: saved,
    revision: 1,
  })
  const page = await newContext(token, { viewport: { width: 390, height: 844 } })
  const viewport = page.viewportSize() ?? { width: 390, height: 844 }
  try {
    const response = await searchResponseMatching(
      page,
      { query: term, noteFields: null },
      () => page.goto(`${base}/search?q=${encodeURIComponent(term)}&scope=note`,
        { waitUntil: 'domcontentloaded' }),
    )
    assert.equal(response.status(), 200)
    const card = page.locator(`a[data-search-result="note|${noteId}|"]`)
    await card.waitFor({ state: 'visible', timeout: 25_000 })
    const scope = page.locator('[aria-label="笔记内容范围"]')
    await scope.waitFor({ state: 'visible', timeout: 10_000 })
    for (const label of Object.values(NOTE_FIELD_LABELS)) {
      const chip = scope.getByRole('button', { name: label, exact: true })
      await chip.waitFor({ state: 'visible', timeout: 10_000 })
      const box = await chip.boundingBox()
      assert.ok(box && box.x >= -1 && box.x + box.width <= viewport.width + 1
        && box.y >= -1 && box.y + box.height <= viewport.height + 1 && box.width > 0,
        `窄屏 ${label} 范围应完整可见：${JSON.stringify(box)}`)
    }
    const geometry = await page.evaluate(() => {
      const container = document.querySelector('[aria-label="笔记内容范围"]')
      const chips = [...container.querySelectorAll('button')]
      return {
        innerWidth: window.innerWidth,
        bodyOverflow: document.documentElement.scrollWidth - window.innerWidth,
        scopeOverflow: container.scrollWidth - container.clientWidth,
        chips: chips.map((chip) => ({
          text: chip.textContent?.trim(),
          left: chip.getBoundingClientRect().left,
          right: chip.getBoundingClientRect().right,
        })),
      }
    })
    assert.ok(geometry.scopeOverflow <= 1,
      `窄屏范围容器不应横向溢出：${JSON.stringify(geometry)}`)
    const selected = NOTE_FIELD_ORDER.filter((field) => field !== 'summary')
    const toggled = await searchResponseMatching(
      page,
      { query: term, noteFields: noteFieldsValue(selected) },
      () => scope.getByRole('button', { name: '总结', exact: true }).click(),
    )
    assert.equal(toggled.status(), 200, '窄屏点击范围应发出真实搜索')
    await page.waitForFunction((value) =>
      new URL(location.href).searchParams.get('noteFields') === value,
    noteFieldsValue(selected))
    assert.equal(new URL(page.url()).searchParams.get('noteFields'), noteFieldsValue(selected))
    const requestsBeforeRestore = report.searchRequests.length
    const restoredResponsePromise = page.waitForResponse((candidate) => {
      const url = new URL(candidate.url())
      return candidate.request().method() === 'GET'
        && url.pathname === '/api/v1/search'
        && url.searchParams.get('q') === term
        && !url.searchParams.has('noteFields')
    }, { timeout: 3_000 }).catch(() => null)
    await scope.getByRole('button', { name: '总结', exact: true }).click()
    const restoredResponse = await restoredResponsePromise
    await page.waitForFunction(() => !new URL(location.href).searchParams.has('noteFields'))
    await waitForNoteFieldChips(page, Object.values(NOTE_FIELD_LABELS))
    await card.waitFor({ state: 'visible', timeout: 25_000 })
    const restoredRequests = report.searchRequests.slice(requestsBeforeRestore)
      .filter((request) => request.query === term && !request.noteFields)
    if (restoredResponse) assert.equal(restoredResponse.status(), 200,
      '窄屏恢复全选若发出真实搜索应成功')
    assert.ok(restoredResponse || restoredRequests.length === 0,
      `窄屏恢复全选若发起请求必须收到响应：${JSON.stringify(restoredRequests)}`)

    await card.scrollIntoViewIfNeeded()
    await waitForInViewport(page, card)
    await card.click()
    await page.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    await waitForNoteTarget(page, 'found')
    await waitForNoteChrome(page)
    await page.waitForTimeout(400)
    const body = page.getByLabel('正文块 1')
    const bodyBox = await waitForStableBox(page, body)
    assert.ok(bodyBox.x >= -1 && bodyBox.x + bodyBox.width <= viewport.width + 1
      && bodyBox.y >= 0 && bodyBox.y + bodyBox.height <= viewport.height + 1,
      `窄屏正文命中应完整进入视口：${JSON.stringify(bodyBox)}`)
    assert.ok(bodyBox.containerY >= 0
      && bodyBox.containerY + bodyBox.height <= bodyBox.containerHeight + 1,
      `窄屏正文命中应完整进入真实滚动容器：${JSON.stringify(bodyBox)}`)
    const marked = await page.locator('[data-search-highlight-term]').allTextContents()
    assert.ok(marked.includes(term), `窄屏可见高亮应包含查询词：${JSON.stringify(marked)}`)
    await page.screenshot({ path: resolve(out, '21-narrow-scope-hit.png'), fullPage: true })
    await page.getByRole('link', { name: '返回搜索结果' }).click()
    await page.waitForURL(/\/search\?/, { timeout: 25_000 })
    await card.and(page.locator('[aria-current="true"]')).waitFor({ timeout: 25_000 })
    report.narrowViewport = {
      viewport: { width: 390, height: 844 },
      noteId,
      versionId,
      geometry,
      toggledNoteFields: noteFieldsValue(selected),
      restoredRequestCount: restoredRequests.length,
      marked,
      bodyBox,
    }
    return report.narrowViewport
  } finally {
    await page.context().close()
  }
}

async function verifyMaterialSources(token) {
  const seed = spawnSync('python3', [resolve(root, '../../scripts/ci/note-material-browser-fixture.py')], {
    env: { ...process.env, ACCEPTANCE_BASE: API_BASE },
    input: JSON.stringify({ access: token }),
    encoding: 'utf8',
    timeout: 185_000,
  })
  if (seed.error) throw seed.error
  assert.equal(seed.status, 0, `隔离材料夹具失败：${seed.stderr.trim()}`)
  const fixture = JSON.parse(seed.stdout)
  assert.equal(fixture.documentHasPhotoLink, false, 'materialOnly 照片不得写入 document.md')
  assert.equal(fixture.documentHasInkLink, true, '手写卡应保留 document.md 预览链接')

  const page = await newContext(token)
  try {
    const imageResponse = await searchResponseMatching(
      page,
      { query: fixture.photo.term, noteFields: 'body' },
      () => page.goto(
        `${base}/search?q=${encodeURIComponent(fixture.photo.term)}&scope=note&noteFields=body`,
        { waitUntil: 'domcontentloaded' }),
    )
    assert.equal(imageResponse.status(), 200)
    const imagePayload = dataOf(await imageResponse.json())
    const imageItem = (imagePayload.items ?? []).find((item) => item.id === fixture.noteId)
    assert.ok(imageItem, '图片文字搜索应命中材料篇')
    const imageLocation = (imageItem.fieldLocations ?? []).find((row) => row.field === 'image')
    assert.deepEqual({
      versionId: imageLocation?.versionId,
      taskId: imageLocation?.taskId,
      sourceId: imageLocation?.sourceId,
      evidenceId: imageLocation?.evidenceId,
      pending: imageLocation?.pending,
    }, {
      versionId: fixture.versionId,
      taskId: fixture.taskId,
      sourceId: fixture.photo.sourceId,
      evidenceId: fixture.evidenceId,
      pending: false,
    }, `图片命中身份不符：${JSON.stringify(imageLocation)}`)
    assert.ok((imageLocation.excerpt ?? '').includes(fixture.photo.term),
      `图片命中摘录应含实际识别词：${imageLocation.excerpt}`)
    assert.ok(!(imageLocation.excerpt ?? '').includes(fixture.ink.term),
      '图片摘录不得混入手写识别词')

    const imageCard = page.locator(`a[data-search-result="note|${fixture.noteId}|"]`)
    await imageCard.waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await imageCard.locator('[data-search-field]').first().getAttribute('data-search-field'),
      'image')
    const imageHref = new URL(await imageCard.getAttribute('href'), base)
    assert.equal(imageHref.searchParams.get('field'), 'image')
    assert.equal(imageHref.searchParams.get('sourceVersion'), fixture.versionId)
    assert.equal(imageHref.searchParams.get('sourceTask'), fixture.taskId)
    assert.equal(imageHref.searchParams.get('sourceMaterial'), fixture.photo.sourceId)
    assert.equal(imageHref.searchParams.get('sourceEvidence'), fixture.evidenceId)
    assert.ok((imageHref.searchParams.get('sourceExcerpt') ?? '').includes(fixture.photo.term))
    await imageCard.click()
    await page.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    await waitForNoteTarget(page, 'found')
    const photoCard = page.locator(`[data-search-source-id="${fixture.photo.sourceId}"]`)
    await photoCard.waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await photoCard.getAttribute('data-photo-placement'), 'materialOnly')
    assert.equal(await photoCard.getAttribute('data-photo-block-id'), fixture.photo.blockId)
    assert.equal(await photoCard.getAttribute('data-photo-asset-id'), fixture.photo.assetId)
    assert.equal(await photoCard.getAttribute('data-search-source-version'), fixture.versionId)
    assert.equal(await photoCard.getAttribute('data-search-source-evidence'), fixture.evidenceId)
    assert.equal(await photoCard.getAttribute('data-search-hit'), 'image')
    const photoMark = await photoCard.locator('[data-search-material-excerpt] mark').allTextContents()
    assert.deepEqual(photoMark, [fixture.photo.term], '照片卡片只应高亮实际识别词')
    assert.equal(await page.locator('[data-search-hit="body"]').count(), 0,
      '图片文字命中不得伪造成正文命中')
    assert.equal(await page.locator(`[data-search-source-id="${fixture.ink.sourceId}"]`).count(), 0,
      '照片命中不得同时高亮手写卡')
    const bodyText = await page.getByLabel('正文块 1').inputValue()
    assert.equal(bodyText, fixture.body, '材料命中后正文必须保持原样')
    await page.screenshot({ path: resolve(out, '22-photo-material-hit.png'), fullPage: true })
    await page.getByRole('link', { name: '返回搜索结果' }).click()
    await page.waitForURL(/\/search\?/, { timeout: 25_000 })
    await imageCard.and(page.locator('[aria-current="true"]')).waitFor({ timeout: 25_000 })
    assert.equal(new URL(page.url()).searchParams.get('noteFields'), 'body',
      '返回后应保留正文范围')

    const inkResponse = await searchResponseMatching(
      page,
      { query: fixture.ink.term, noteFields: 'body' },
      () => page.goto(
        `${base}/search?q=${encodeURIComponent(fixture.ink.term)}&scope=note&noteFields=body`,
        { waitUntil: 'domcontentloaded' }),
    )
    assert.equal(inkResponse.status(), 200)
    const inkPayload = dataOf(await inkResponse.json())
    const inkItem = (inkPayload.items ?? []).find((item) => item.id === fixture.noteId)
    assert.ok(inkItem, '手写文字搜索应命中材料篇')
    const inkLocation = (inkItem.fieldLocations ?? []).find((row) => row.field === 'handwriting')
    assert.deepEqual({
      versionId: inkLocation?.versionId,
      taskId: inkLocation?.taskId,
      sourceId: inkLocation?.sourceId,
      evidenceId: inkLocation?.evidenceId,
    }, {
      versionId: fixture.versionId,
      taskId: fixture.taskId,
      sourceId: fixture.ink.sourceId,
      evidenceId: fixture.evidenceId,
    }, `手写命中身份不符：${JSON.stringify(inkLocation)}`)
    assert.ok((inkLocation.excerpt ?? '').includes(fixture.ink.term))
    const inkCard = page.locator(`a[data-search-result="note|${fixture.noteId}|"]`)
    await inkCard.waitFor({ state: 'visible', timeout: 25_000 })
    const inkHref = new URL(await inkCard.getAttribute('href'), base)
    assert.equal(inkHref.searchParams.get('field'), 'handwriting')
    assert.equal(inkHref.searchParams.get('sourceMaterial'), fixture.ink.sourceId)
    assert.equal(inkHref.searchParams.get('sourceEvidence'), fixture.evidenceId)
    await inkCard.click()
    await page.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    await waitForNoteTarget(page, 'found')
    const inkBlock = page.locator(`[data-search-source-id="${fixture.ink.sourceId}"]`)
    await inkBlock.waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await inkBlock.getAttribute('data-search-hit'), 'handwriting')
    assert.equal(await inkBlock.getAttribute('data-search-source-version'), fixture.versionId)
    assert.equal(await inkBlock.getAttribute('data-search-source-evidence'), fixture.evidenceId)
    const inkMark = await inkBlock.locator('[data-search-material-excerpt] mark').allTextContents()
    assert.deepEqual(inkMark, [fixture.ink.term], '手写卡片只应高亮实际识别词')
    assert.equal(await page.locator('[data-search-hit="body"]').count(), 0,
      '手写文字命中不得伪造成正文命中')
    assert.equal(await page.getByLabel('正文块 1').inputValue(), fixture.body,
      '手写命中后正文必须保持原样')
    await page.screenshot({ path: resolve(out, '23-handwriting-material-hit.png'), fullPage: true })
    await page.getByRole('link', { name: '返回搜索结果' }).click()
    await page.waitForURL(/\/search\?/, { timeout: 25_000 })
    await inkCard.and(page.locator('[aria-current="true"]')).waitFor({ timeout: 25_000 })

    const unpacked = await unpackBundle(token, fixture.versionId)
    assert.equal(unpacked.sha256('document.md'), fixture.document.sha256,
      '材料包 document.md 应与夹具冻结内容逐字一致')
    assert.equal(unpacked.document, fixture.document.text, '材料包正文应保持原样')
    assert.ok(unpacked.has(fixture.photo.path), 'materialOnly 照片原字节应随材料包保留')
    assert.equal(unpacked.document.includes(fixture.photo.path), false,
      'materialOnly 照片不得写入 document.md 链接')
    assert.ok(unpacked.has(fixture.ink.path), '手写预览文件应随材料包保留')
    const bundle = await bundleFor(token, fixture.versionId)
    assert.equal(bundle.files[fixture.photo.path], fixture.photo.sha256,
      '照片原字节摘要应在材料包内保持不变')
    assert.equal(bundle.files[fixture.ink.path], fixture.ink.sha256,
      '手写预览字节摘要应在材料包内保持不变')
    const detail = await api('GET', `/api/v1/native-notes/versions/${fixture.versionId}`, { token })
    assert.equal(detail.status, 200)
    const detailData = dataOf(detail.body)
    const detailNote = JSON.parse(detailData.inputJson).note
    const photoBlock = detailNote.blocks.find((block) => block.id === fixture.photo.blockId)
    assert.equal(photoBlock?.kind, 'photo')
    assert.equal(photoBlock?.placement, 'materialOnly')
    assert.equal(photoBlock?.assetId, fixture.photo.assetId)
    assert.equal(detailNote.blocks.find((block) => block.id === fixture.ink.blockId)?.kind, 'ink')

    report.materialSources = {
      noteId: fixture.noteId,
      versionId: fixture.versionId,
      taskId: fixture.taskId,
      evidenceId: fixture.evidenceId,
      modelUpstream: fixture.modelUpstream,
      image: {
        term: fixture.photo.term,
        sourceId: fixture.photo.sourceId,
        blockId: fixture.photo.blockId,
        assetId: fixture.photo.assetId,
        path: fixture.photo.path,
        sha256: fixture.photo.sha256,
        excerpt: imageLocation.excerpt,
        href: `${imageHref.pathname}${imageHref.search}`,
        mark: photoMark,
      },
      handwriting: {
        term: fixture.ink.term,
        sourceId: fixture.ink.sourceId,
        blockId: fixture.ink.blockId,
        path: fixture.ink.path,
        sha256: fixture.ink.sha256,
        excerpt: inkLocation.excerpt,
        href: `${inkHref.pathname}${inkHref.search}`,
        mark: inkMark,
      },
      document: {
        sha256: fixture.document.sha256,
        hasPhotoLink: false,
        hasInkLink: true,
      },
      bodyPreserved: true,
    }
    return report.materialSources
  } finally {
    await page.context().close()
  }
}

async function verifyOfflineAndPending(token) {
  const terms = {
    old: `离线旧词${tag}`,
    next: `离线新词${tag}`,
    summary: `离线总结词${tag}`,
    remote: `离线远端词${tag}`,
  }
  const created = utc(2026, 11, 24)
  const noteId = randomUUID()
  const versionId = await uploadNote(token, {
    noteId,
    title: `甲·离线缓存 ${tag}`,
    body: `${terms.old} 仍保存在云端正文，${terms.remote}。`,
    summary: `云端总结：${terms.summary}。`,
    createdAtMillis: created,
    updatedAtMillis: created,
    rootMillis: created,
    revision: 1,
  })
  const remote = await api('GET',
    `/api/v1/search?q=${encodeURIComponent(terms.remote)}&scope=note&page=1&pageSize=20`,
    { token })
  assert.equal(remote.status, 200)
  assert.ok((dataOf(remote.body)?.items ?? []).length > 0,
    '空缓存场景的查询词必须先确认在云端存在，不能把缺缓存当成云端无匹配')

  const page = await newContext(token)
  try {
    await page.goto(`${base}/native-notes?note=${noteId}`, { waitUntil: 'domcontentloaded' })
    const titleInput = page.getByRole('textbox', { name: '笔记标题', exact: true })
    await titleInput.waitFor({ state: 'visible', timeout: 25_000 })
    await page.waitForFunction((expected) =>
      document.querySelector('#native-note-title')?.value === expected,
    `甲·离线缓存 ${tag}`, { timeout: 25_000 })
    assert.equal(await titleInput.inputValue(), `甲·离线缓存 ${tag}`)
    await page.waitForFunction(({ id, body }) => Object.entries(localStorage).some(([key, value]) =>
      key.startsWith('pim.nativeNoteSearchCache.v1')
      && value.includes(id) && value.includes(body)), { id: noteId, body: terms.old },
    { timeout: 25_000 })
    await page.waitForFunction((expected) =>
      document.querySelector('[aria-label="正文块 1"]')?.value === expected,
    `${terms.old} 仍保存在云端正文，${terms.remote}。`, { timeout: 25_000 })
    const cacheEvidence = await page.evaluate((id) => Object.entries(localStorage)
      .filter(([key, value]) => key.startsWith('pim.nativeNoteSearchCache.v1')
        && value.includes(id))
      .map(([key, value]) => ({ key, value })), noteId)
    assert.equal(cacheEvidence.length, 1, `应只有一份本账号本机缓存：${JSON.stringify(cacheEvidence)}`)
    const parsedCache = JSON.parse(cacheEvidence[0].value)
    assert.equal(parsedCache.ownerId, report.accounts.jia.id,
      '缓存应按当前账号隔离')
    assert.equal(parsedCache.serverBinding, new URL(base).origin,
      '未配置服务器时缓存应按当前同源绑定隔离')
    const cachedTarget = parsedCache.notes.find((note) => note.noteId === noteId)
    assert.ok(cachedTarget?.bodyBlocks?.some((block) => block.text.includes(terms.old)),
      `离线缓存应含已读取正文：${JSON.stringify(cachedTarget)}`)
    assert.ok(cachedTarget?.summary?.includes(terms.summary),
      `离线缓存应含已取得总结：${JSON.stringify(cachedTarget)}`)
    assert.equal(parsedCache.schemaVersion, 2, '离线缓存应升级为分离三时钟的结构')
    assert.ok(sameInstant(cachedTarget.createdAt, created),
      '离线缓存必须保留服务端创建时间')
    assert.ok(sameInstant(cachedTarget.updatedAt, created),
      '离线缓存必须保留云端可信编辑时间')
    assert.ok(cachedTarget.uploadedAt, '离线缓存必须单独保留上传时间')
    assert.notEqual(cachedTarget.uploadedAt, cachedTarget.updatedAt,
      '上传时间不得被当作编辑时间')

    const online = await searchResponseMatching(
      page,
      { query: terms.old },
      () => page.goto(`${base}/search?q=${encodeURIComponent(terms.old)}&scope=note`,
        { waitUntil: 'domcontentloaded' }),
    )
    assert.equal(online.status(), 200)
    const noteCard = page.locator(`a[data-search-result="note|${noteId}|"]`)
    await noteCard.waitFor({ state: 'visible', timeout: 25_000 })
    assert.ok((await noteCard.innerText()).includes('服务器'), '联网搜索应标服务器来源')

    const requestsBeforeOffline = report.searchRequests.length
    await setPageOffline(page, true)
    // 先等页面把离线事件渲染成 cache 数据源，再判断“断网后不请求服务器”。
    // 否则同一 tick 内的点击可能仍按旧 server 源发起请求，形成时序假红。
    await page.locator('[data-search-source="cache"]')
      .waitFor({ state: 'attached', timeout: 25_000 })
    await page.getByText('已断网 · 仅搜索本机缓存', { exact: true }).waitFor({ timeout: 25_000 })
    await page.waitForFunction((id) => {
      const node = document.querySelector(`a[data-search-result="note|${id}|"]`)
      return node?.textContent?.includes('本机缓存')
    }, noteId, { timeout: 25_000 })
    assert.equal(report.searchRequests.length, requestsBeforeOffline,
      '断网后的新查询不得尝试请求服务器')
    const offlineAlert = await page.locator('body').innerText()
    assert.ok(offlineAlert.includes('本机已读取'), `断网提示应说明本机缓存范围：${offlineAlert}`)
    report.offlineCache = {
      key: cacheEvidence[0].key,
      bytes: cacheEvidence[0].value.length,
      ownerId: parsedCache.ownerId,
      serverBinding: parsedCache.serverBinding,
      targetBodyCached: true,
      targetSummaryCached: true,
      clocks: {
        createdAt: cachedTarget.createdAt,
        updatedAt: cachedTarget.updatedAt,
        uploadedAt: cachedTarget.uploadedAt,
      },
    }

    await page.getByLabel('全局搜索关键词').fill(terms.summary)
    await page.getByRole('button', { name: '搜索', exact: true }).click()
    // 旧查询卡片会在新缓存查询落位前短暂保留；URL 与新总结命中同时成立才算切换完成。
    await page.waitForFunction(({ id, query }) => {
      if (new URL(location.href).searchParams.get('q') !== query) return false
      const node = document.querySelector(`a[data-search-result="note|${id}|"]`)
      return [...(node?.querySelectorAll('[data-search-field]') ?? [])]
        .some((field) => field.getAttribute('data-search-field') === 'summary')
    }, { id: noteId, query: terms.summary }, { timeout: 25_000 })
    const offlineFields = await noteCard.locator('[data-search-field]').allTextContents()
    assert.ok(offlineFields.some((text) => text.includes('总结')),
      `断网新查询应读取已取得总结：${JSON.stringify(offlineFields)}`)
    report.offlineSummary = {
      query: terms.summary,
      fields: offlineFields,
      cachedSummary: true,
    }
    assert.equal(report.searchRequests.length, requestsBeforeOffline,
      '断网下换查询词仍不得请求服务器')
    await page.screenshot({ path: resolve(out, '24-offline-cache-hit.png'), fullPage: true })

    const emptyPage = await newContext(token)
    try {
      await emptyPage.goto(`${base}/search`, { waitUntil: 'domcontentloaded' })
      const emptySearch = emptyPage.getByRole('textbox', { name: '全局搜索关键词' })
      await emptySearch.waitFor({ state: 'visible', timeout: 25_000 })
      await emptyPage.evaluate(() => {
        window.__qaNetEvents = []
        for (const type of ['online', 'offline']) {
          window.addEventListener(type, () => window.__qaNetEvents.push([type, Date.now()]))
        }
      })
      const emptyRequests = report.searchRequests.length
      await emptySearch.fill(terms.remote)
      await setPageOffline(emptyPage, true)
      await emptyPage.locator('[data-search-source="cache"]')
        .waitFor({ state: 'attached', timeout: 25_000 })
      await emptyPage.getByRole('button', { name: '搜索', exact: true }).click()
      await emptyPage.waitForFunction((expected) =>
        new URL(location.href).searchParams.get('q') === expected, terms.remote,
      { timeout: 10_000 })
      await emptyPage.getByText('已断网 · 仅搜索本机缓存', { exact: true })
        .waitFor({ state: 'visible', timeout: 25_000 })
      await emptyPage.getByText('本机还没有可搜索的笔记缓存', { exact: true })
        .waitFor({ state: 'visible', timeout: 25_000 })
      const emptyText = await emptyPage.locator('body').innerText()
      assert.ok(emptyText.includes('这不是云端无匹配'), '空缓存必须明确不是云端无匹配')
      assert.equal(await emptyPage.locator(`a[data-search-result="note|${noteId}|"]`).count(), 0,
        '新浏览器上下文没有该账号的缓存时不得显示旧结果')
      const sourceAtQuery = await emptyPage
        .locator('[data-search-source]').getAttribute('data-search-source')
      const netEvents = await emptyPage.evaluate(() => window.__qaNetEvents ?? [])
      const extraRequests = report.searchRequests.slice(emptyRequests)
      const emptyContextRequests = extraRequests.filter(
        (request) => request.context === pageContextIds.get(emptyPage))
      assert.equal(emptyContextRequests.length, 0,
        `空缓存查询不得请求服务器：source=${sourceAtQuery} events=${JSON.stringify(netEvents)} `
        + `requests=${JSON.stringify(extraRequests)}`)
      report.offlineEmptyCache = {
        query: terms.remote,
        message: emptyText.slice(0, 400),
        sourceAtQuery,
        netEvents,
        extraRequests,
      }
    } finally {
      await emptyPage.context().close()
    }

    await setPageOffline(page, false)
    await page.getByText('已断网 · 仅搜索本机缓存', { exact: true })
      .waitFor({ state: 'hidden', timeout: 25_000 })
    await page.goto(`${base}/native-notes?note=${noteId}`, { waitUntil: 'domcontentloaded' })
    const bodyInput = page.getByLabel('正文块 1')
    await bodyInput.waitFor({ state: 'visible', timeout: 25_000 })
    await bodyInput.fill(`${terms.next} 取代旧正文并等待同步。`)
    await page.getByText(/写入浏览器，尚未保存到服务器/).first().waitFor({ timeout: 15_000 })
    const draftKeys = await page.evaluate(() => Object.keys(localStorage)
      .filter((key) => key.startsWith('pim.nativeNoteDraft.v1')))
    assert.ok(draftKeys.length > 0, '编辑后必须在本机受限草稿槽保存')

    await page.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
    const listCard = page.locator(`article[data-note-id="${noteId}"]`)
    await listCard.waitFor({ state: 'visible', timeout: 25_000 })
    assert.ok((await listCard.innerText()).includes('待同步'),
      `有本机草稿的列表卡应标待同步：${await listCard.innerText()}`)
    await setPageOffline(page, true)
    await page.waitForFunction((id) => {
      const node = document.querySelector(`article[data-note-id="${id}"]`)
      return node?.textContent?.includes('断网 · 待同步')
    }, noteId, { timeout: 25_000 })
    await setPageOffline(page, false)
    await page.waitForFunction((id) => {
      const node = document.querySelector(`article[data-note-id="${id}"]`)
      return node?.textContent?.includes('待同步')
    }, noteId, { timeout: 25_000 })

    await page.goto(`${base}/search?q=${encodeURIComponent(terms.next)}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await page.waitForFunction((id) => {
      const node = document.querySelector(`a[data-search-result="note|${id}|"]`)
      return node?.textContent?.includes('正在同步')
    }, noteId, { timeout: 25_000 })
    assert.equal((await noteCard.innerText()).includes(terms.old), false,
      '待同步草稿替换后旧词不得继续命中')
    await page.getByLabel('全局搜索关键词').fill(`${terms.next} ${terms.summary}`)
    const allFields = await searchResponseMatching(
      page,
      { query: `${terms.next} ${terms.summary}` },
      () => page.getByRole('button', { name: '搜索', exact: true }).click(),
    )
    assert.equal(allFields.status(), 200)
    await noteCard.waitFor({ state: 'visible', timeout: 25_000 })
    const crossFields = await noteCard.locator('[data-search-field]').allTextContents()
    assert.ok(crossFields.some((text) => text.includes('正文'))
      && crossFields.some((text) => text.includes('总结')),
    `同篇待同步正文与已取得总结应能跨字段同时命中：${JSON.stringify(crossFields)}`)

    const pendingRequests = report.searchRequests.length
    await setPageOffline(page, true)
    await page.getByText(/其中 1 篇含本机待同步改动/).waitFor({ state: 'visible', timeout: 25_000 })
    await page.waitForFunction((id) => {
      const node = document.querySelector(`a[data-search-result="note|${id}|"]`)
      return node?.textContent?.includes('正在同步')
    }, noteId, { timeout: 25_000 })
    assert.equal(report.searchRequests.length, pendingRequests,
      '断网待同步检索不得请求服务器')
    await setPageOffline(page, false)
    await page.getByText('已断网 · 仅搜索本机缓存', { exact: true })
      .waitFor({ state: 'hidden', timeout: 25_000 })

    await page.goto(`${base}/search?q=${encodeURIComponent(terms.next)}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await noteCard.waitFor({ state: 'visible', timeout: 25_000 })
    await noteCard.click()
    await page.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    await page.getByText('已恢复本机未提交草稿', { exact: false }).waitFor({ timeout: 25_000 })
    await waitForNoteTarget(page, 'found')
    assert.equal(await page.getByLabel('正文块 1').inputValue(), `${terms.next} 取代旧正文并等待同步。`,
      '待同步命中打开后应恢复本机原文')
    const pendingMarked = await page.locator('[data-search-highlight-term]').allTextContents()
    assert.ok(pendingMarked.includes(terms.next), `待同步命中应高亮本机新词：${JSON.stringify(pendingMarked)}`)

    await page.getByLabel('确认保存到当前服务器').check()
    // 页头和「保存与同步」区各有一个同名按钮；真实浏览器里取首个可见按钮，
    // 与既有组件测试的 getAllByRole(...)[0] 保持一致。
    await page.getByRole('button', { name: '保存笔记', exact: true }).first().click()
    await page.getByText(/固定材料版本已保存|笔记已保存到服务器/)
      .waitFor({ timeout: 90_000 })
    const savedCurrent = await api('GET', `/api/v1/native-notes/${noteId}/current`, { token })
    assert.equal(savedCurrent.status, 200, '保存后应能读回当前版本')
    const savedNote = JSON.parse(dataOf(savedCurrent.body).inputJson).note
    assert.ok(Number.isSafeInteger(savedNote.updatedAtMillis),
      `保存包必须携带可信编辑时钟：${JSON.stringify(savedNote)?.slice(0, 200)}`)
    // 保存成功提示与当前版回读可能先于离线缓存刷新落盘；等待该篇缓存明确落到
    // 本次服务端保存时刻后再读取，不能用旧缓存或放宽时钟断言。
    await page.waitForFunction(({ id, millis }) => {
      const entry = Object.entries(localStorage).find(([key, value]) =>
        key.startsWith('pim.nativeNoteSearchCache.v1') && value.includes(id))
      if (!entry) return false
      try {
        const note = JSON.parse(entry[1]).notes.find((item) => item.noteId === id)
        return typeof note?.updatedAt === 'string' && Date.parse(note.updatedAt) === millis
      } catch {
        return false
      }
    }, { id: noteId, millis: savedNote.updatedAtMillis }, { timeout: 30_000 })
    const savedCache = await page.evaluate((id) => {
      const entry = Object.entries(localStorage).find(([key, value]) =>
        key.startsWith('pim.nativeNoteSearchCache.v1') && value.includes(id))
      if (!entry) return null
      return JSON.parse(entry[1]).notes.find((note) => note.noteId === id) ?? null
    }, noteId)
    assert.ok(savedCache, '保存后应保留本机离线缓存')
    assert.ok(sameInstant(savedCache.createdAt, created),
      '保存后创建时间不得被保存时钟覆盖')
    assert.ok(sameInstant(savedCache.updatedAt, savedNote.updatedAtMillis),
      `保存后编辑时间必须取本次保存时刻：cache=${savedCache.updatedAt} note=${savedNote.updatedAtMillis}`)
    assert.ok(savedCache.uploadedAt, '保存后仍须单独保留上传时间')
    assert.notEqual(savedCache.updatedAt, savedCache.uploadedAt,
      '保存后也不得用上传时间冒充编辑时间')
    await searchResponseMatching(
      page,
      { query: terms.next, noteFields: null },
      () => page.goto(`${base}/search?q=${encodeURIComponent(terms.next)}&scope=note`,
        { waitUntil: 'domcontentloaded' }),
    )
    await page.waitForFunction((id) => {
      const node = document.querySelector(`a[data-search-result="note|${id}|"]`)
      return node?.textContent?.includes('服务器')
    }, noteId, { timeout: 30_000 })
    const syncedText = (await noteCard.innerText()).replace(/\s+/g, ' ')
    assert.ok(syncedText.includes(terms.next), `同步确认后应命中新正文：${syncedText}`)

    await page.getByLabel('全局搜索关键词').fill(terms.old)
    await page.getByRole('button', { name: '搜索', exact: true }).click()
    await page.getByText('没有找到匹配内容', { exact: true }).waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await noteCard.count(), 0, '同步确认后旧词必须退出命中')

    await page.getByLabel('全局搜索关键词').fill(terms.next)
    await page.getByRole('button', { name: '搜索', exact: true }).click()
    await noteCard.waitFor({ state: 'visible', timeout: 25_000 })
    await setPageOffline(page, true)
    await page.getByText('已断网 · 仅搜索本机缓存', { exact: true }).waitFor({ timeout: 25_000 })
    await page.waitForFunction((id) => {
      const node = document.querySelector(`a[data-search-result="note|${id}|"]`)
      return node?.textContent?.includes('本机缓存')
    }, noteId, { timeout: 25_000 })
    const syncedOffline = await page.locator('body').innerText()
    assert.equal(syncedOffline.includes('待同步改动'), false,
      `同步确认后离线缓存不应再标待同步：${syncedOffline}`)
    await setPageOffline(page, false)

    report.offlinePending = {
      noteId,
      versionId,
      terms,
      cacheEvidence,
      offlineFields,
      draftKeys: draftKeys.length,
      crossFields,
      pendingMarked,
      syncedText,
      syncedOffline: syncedOffline.slice(0, 300),
      savedClocks: {
        createdAt: savedCache.createdAt,
        updatedAt: savedCache.updatedAt,
        uploadedAt: savedCache.uploadedAt,
        savedAtMillis: savedNote.updatedAtMillis,
      },
    }
    return report.offlinePending
  } finally {
    await page.context().close()
  }
}

async function verifyCacheIsolation(token, yiToken) {
  const term = `账号隔离词${tag}`
  const created = utc(2026, 11, 24, 3)
  const noteId = randomUUID()
  await uploadNote(token, {
    noteId,
    title: `甲·账号隔离 ${tag}`,
    body: `账号隔离正文：${term}。`,
    createdAtMillis: created,
    updatedAtMillis: created,
    rootMillis: created,
    revision: 1,
  })

  const switched = await newContext(token)
  let yiCacheKeys = []
  try {
    await switched.goto(`${base}/native-notes?note=${noteId}`, { waitUntil: 'domcontentloaded' })
    await switched.getByRole('textbox', { name: '笔记标题', exact: true })
      .waitFor({ state: 'visible', timeout: 25_000 })
    await switched.waitForFunction((id) => Object.entries(localStorage).some(([key, value]) =>
      key.startsWith('pim.nativeNoteSearchCache.v1') && value.includes(id)), noteId,
    { timeout: 25_000 })
    await switched.goto(`${base}/search?q=${encodeURIComponent(term)}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    const card = switched.locator(`a[data-search-result="note|${noteId}|"]`)
    await card.waitFor({ state: 'visible', timeout: 25_000 })
    assert.ok((await card.innerText()).includes('服务器'))

    await switched.evaluate((access) => {
      localStorage.setItem('pim.qaKeepToken', '1')
      localStorage.setItem('pim.accessToken', access)
      localStorage.removeItem('pim.refreshToken')
    }, yiToken)
    await switched.reload({ waitUntil: 'domcontentloaded' })
    await switched.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
    await switched.locator(`article[data-note-id="${NOTES.private.noteId}"]`)
      .waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await switched.locator(`article[data-note-id="${noteId}"]`).count(), 0,
      '切换账号后不得继续显示甲的身份或笔记')

    await switched.goto(`${base}/search`, { waitUntil: 'domcontentloaded' })
    const switchedSearch = switched.getByRole('textbox', { name: '全局搜索关键词' })
    await switchedSearch.waitFor({ state: 'visible', timeout: 25_000 })
    await switched.waitForFunction((expected) =>
      localStorage.getItem('pim.accessToken') === expected, yiToken, { timeout: 25_000 })
    const yiCachePrefix = `pim.nativeNoteSearchCache.v1/${encodeURIComponent(report.accounts.yi.id)}/`
    yiCacheKeys = await switched.evaluate((prefix) =>
      Object.keys(localStorage).filter((key) => key.startsWith(prefix)), yiCachePrefix)
    assert.deepEqual(yiCacheKeys, [], `乙账号不应继承甲的本机缓存：${JSON.stringify(yiCacheKeys)}`)
    await switchedSearch.fill(term)
    await setPageOffline(switched, true)
    await switched.getByRole('button', { name: '搜索', exact: true }).click()
    await switched.waitForFunction((expected) =>
      new URL(location.href).searchParams.get('q') === expected, term, { timeout: 10_000 })
    await switched.getByText('已断网 · 仅搜索本机缓存', { exact: true })
      .waitFor({ state: 'visible', timeout: 25_000 })
    await switched.getByText('本机还没有可搜索的笔记缓存', { exact: true })
      .waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await switched.locator(`a[data-search-result="note|${noteId}|"]`).count(), 0,
      '切换账号后的离线搜索不得读取甲的本机缓存')
    await setPageOffline(switched, false)
  } finally {
    await switched.context().close()
  }

  const rebound = await newContext(token)
  try {
    await rebound.goto(`${base}/native-notes?note=${noteId}`, { waitUntil: 'domcontentloaded' })
    await rebound.getByRole('textbox', { name: '笔记标题', exact: true })
      .waitFor({ state: 'visible', timeout: 25_000 })
    await rebound.goto(`${base}/search?q=${encodeURIComponent(term)}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    const card = rebound.locator(`a[data-search-result="note|${noteId}|"]`)
    await card.waitFor({ state: 'visible', timeout: 25_000 })
    await setPageOffline(rebound, true)
    await rebound.waitForFunction((id) => {
      const node = document.querySelector(`a[data-search-result="note|${id}|"]`)
      return node?.textContent?.includes('本机缓存')
    }, noteId, { timeout: 25_000 })
    // 关闭在线查询时可能已排入一次 5s 轮询及其 2 次 1s 重试；先让其收口，
    // 再以切换绑定为界，断言之后不得再产生任何搜索请求。
    await rebound.waitForTimeout(7_500)
    const previousRequests = report.searchRequests.length
    await rebound.evaluate(() => {
      localStorage.setItem('pim.apiBase', 'http://127.0.0.1:9')
      window.dispatchEvent(new CustomEvent('pim:api-base-changed'))
    })
    await rebound.getByText('本机还没有可搜索的笔记缓存', { exact: true })
      .waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await rebound.locator(`a[data-search-result="note|${noteId}|"]`).count(), 0,
      '切换服务器绑定后不得复用原服务器的本机缓存')
    const switchedRequests = report.searchRequests.slice(previousRequests)
    assert.equal(switchedRequests.length, 0,
      `服务器绑定切换后离线搜索不得请求服务器：${JSON.stringify(switchedRequests)}`)
    await setPageOffline(rebound, false)
  } finally {
    await rebound.context().close()
  }

  report.cacheIsolation = {
    noteId,
    term,
    accountSwitch: {
      summary: 'same browser storage, token replaced with 乙; 甲 cached note not readable offline',
      yiCacheKeys,
      emptyCacheMessage: '本机还没有可搜索的笔记缓存',
    },
    serverSwitch: 'same browser storage, pim.apiBase changed and pim:api-base-changed dispatched; old server cache not readable',
    limitation: '服务器切换通过现有 localStorage 绑定键与事件模拟，未驱动设置页远程连接表单。',
  }
  return report.cacheIsolation
}

async function verifyReadingContinuity(token) {
  const term = `连续命中词${tag}`
  const noteId = randomUUID()
  const targetBlock = randomUUID()
  const contextBlock = randomUUID()
  const contextText = '后一段是阅读上下文，不含查询词。'
  const created = utc(2026, 11, 28)
  const updated = utc(2026, 11, 29)
  const v1 = await uploadNote(token, {
    noteId,
    title: `甲·阅读连续 ${tag}`,
    blocks: [
      { id: targetBlock, kind: 'markdown', text: `命中段初始内容：${term} 在段首。` },
      { id: contextBlock, kind: 'markdown', text: contextText },
    ],
    createdAtMillis: created,
    updatedAtMillis: updated,
    rootMillis: updated,
    revision: 1,
  })
  const page = await newContext(token)
  const viewport = page.viewportSize() ?? { width: 1440, height: 950 }
  try {
    const opened = await searchResponseMatching(
      page,
      { query: term },
      () => page.goto(`${base}/search?q=${encodeURIComponent(term)}&scope=note`,
        { waitUntil: 'domcontentloaded' }),
    )
    assert.equal(opened.status(), 200)
    const card = page.locator(`a[data-search-result="note|${noteId}|"]`)
    await card.waitFor({ state: 'visible', timeout: 25_000 })
    await card.click()
    await page.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    await waitForNoteTarget(page, 'found')
    await waitForNoteChrome(page)
    const target = page.locator(`#native-note-block-${targetBlock}`)
    const initial = target
    assert.ok((await initial.inputValue()).includes(term))
    // 先把命中块固定到真实滚动容器的可视锚点，再测刷新后的位置保持；
    // 点击刷新按钮也用 DOM 事件，避免 Playwright 自动把按钮滚进视口。
    await initial.evaluate((element) => element.scrollIntoView({ block: 'center' }))
    const before = await waitForStableBox(page, initial)
    assert.ok(before.x >= -1 && before.x + before.width <= viewport.width + 1
      && before.y >= -1 && before.y + before.height <= viewport.height + 1,
      `刷新前命中段应进入视口：${JSON.stringify(before)}`)

    const v2 = await uploadNote(token, {
      noteId,
      title: `甲·阅读连续 ${tag}`,
      blocks: [
        { id: targetBlock, kind: 'markdown', text: `命中段更新后：${term} 仍然匹配。` },
        { id: contextBlock, kind: 'markdown', text: contextText },
      ],
      createdAtMillis: created,
      updatedAtMillis: updated + 60_000,
      rootMillis: updated + 60_000,
      revision: 2,
      baseVersionId: v1,
    })
    const current2 = page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET'
        && url.pathname === `/api/v1/native-notes/${noteId}/current`
    })
    await page.getByRole('button', { name: '刷新版本历史', exact: true })
      .evaluate((button) => button.click())
    assert.equal((await current2).status(), 200)
    await page.waitForFunction(({ blockId }) => {
      const input = document.getElementById(`native-note-block-${blockId}`)
      return input?.value?.includes('更新后')
    }, { blockId: targetBlock }, { timeout: 25_000 })
    const stillFound = await waitForNoteTarget(page, 'found')
    const excerpt = await page.locator('[data-search-highlight="excerpt"]').innerText()
    assert.ok(excerpt.includes('更新后') && excerpt.includes(term),
      `内容更新后仍匹配时应刷新高亮原文：${excerpt}`)
    assert.equal(await page.getByText(v2, { exact: true }).count() > 0, true,
      '刷新后版本面板应读回新的当前版本')
    const afterMatch = await waitForStableBox(page, target)
    assert.ok(Math.abs(afterMatch.containerY - before.containerY) <= 120,
      `仍匹配更新不应丢失阅读位置：${JSON.stringify({ before, afterMatch })}`)
    await page.screenshot({ path: resolve(out, '25-reading-updated-highlight.png'), fullPage: true })

    const v3 = await uploadNote(token, {
      noteId,
      title: `甲·阅读连续 ${tag}`,
      blocks: [
        { id: targetBlock, kind: 'markdown', text: '命中段已替换为其他内容。' },
        { id: contextBlock, kind: 'markdown', text: contextText },
      ],
      createdAtMillis: created,
      updatedAtMillis: updated + 120_000,
      rootMillis: updated + 120_000,
      revision: 3,
      baseVersionId: v2,
    })
    const current3 = page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET'
        && url.pathname === `/api/v1/native-notes/${noteId}/current`
    })
    await page.getByRole('button', { name: '刷新版本历史', exact: true })
      .evaluate((button) => button.click())
    assert.equal((await current3).status(), 200)
    await page.waitForFunction(({ blockId }) => {
      const input = document.getElementById(`native-note-block-${blockId}`)
      return input?.value === '命中段已替换为其他内容。'
    }, { blockId: targetBlock }, { timeout: 25_000 })
    const replaced = await waitForNoteTarget(page, 'missing')
    assert.ok(replaced.text.includes('该处已更新'),
      `替换命中词后应明确提示：${replaced.text}`)
    assert.equal(await target.inputValue(), '命中段已替换为其他内容。')
    assert.equal(await page.getByText(v3, { exact: true }).count() > 0, true)
    const afterReplace = await waitForStableBox(page, target)
    assert.ok(Math.abs(afterReplace.containerY - before.containerY) <= 240,
      `替换命中词后应保留阅读位置：${JSON.stringify({ before, afterReplace })}`)
    await page.screenshot({ path: resolve(out, '26-reading-replaced.png'), fullPage: true })

    const v4 = await uploadNote(token, {
      noteId,
      title: `甲·阅读连续 ${tag}`,
      blocks: [{ id: contextBlock, kind: 'markdown', text: contextText }],
      createdAtMillis: created,
      updatedAtMillis: updated + 180_000,
      rootMillis: updated + 180_000,
      revision: 4,
      baseVersionId: v3,
    })
    const current4 = page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET'
        && url.pathname === `/api/v1/native-notes/${noteId}/current`
    })
    await page.getByRole('button', { name: '刷新版本历史', exact: true })
      .evaluate((button) => button.click())
    assert.equal((await current4).status(), 200)
    await page.waitForFunction(({ targetId, contextId, context }) => {
      const target = document.getElementById(`native-note-block-${targetId}`)
      const next = document.getElementById(`native-note-block-${contextId}`)
      return !target && next?.value === context
    }, { targetId: targetBlock, contextId: contextBlock, context: contextText },
    { timeout: 25_000 })
    const deleted = await waitForNoteTarget(page, 'missing')
    assert.ok(deleted.text.includes('该段已删除'),
      `删除命中段落时应明确提示：${deleted.text}`)
    assert.equal(await page.locator(`#native-note-block-${targetBlock}`).count(), 0,
      '删除段落应保持删除后的真实正文')
    assert.equal(await page.getByLabel('正文块 1').inputValue(), contextText)
    assert.equal(await page.getByText(v4, { exact: true }).count() > 0, true)
    const afterDelete = await waitForStableBox(page, page.getByLabel('正文块 1'))
    assert.ok(afterDelete.containerY >= 0
      && afterDelete.containerY + afterDelete.height <= afterDelete.containerHeight + 1,
      `删除后仍应停留在同一笔记的阅读上下文：${JSON.stringify(afterDelete)}`)

    const returned = await searchResponseMatching(
      page,
      { query: term },
      () => page.getByRole('link', { name: '返回搜索结果' }).click(),
    )
    assert.equal(returned.status(), 200)
    await page.waitForURL(/\/search\?/, { timeout: 25_000 })
    await page.getByText('没有找到匹配内容', { exact: true }).waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await card.count(), 0, '返回原查询后应使用新当前版本重判，不再命中被替换内容')
    const returnedUrl = new URL(page.url())
    assert.equal(returnedUrl.searchParams.get('q'), term, '返回后应保留原查询')

    report.readingContinuity = {
      noteId,
      term,
      publishedBy: '独立 HTTP 客户端（同一隔离账号）发布当前版，页面内点击「刷新版本历史」回读',
      versions: { v1, v2, v3, v4 },
      updatedStillMatches: {
        status: stillFound.status,
        excerpt,
        beforeContainerY: before?.containerY ?? null,
        afterContainerY: afterMatch?.containerY ?? null,
        beforeViewportY: before?.y ?? null,
        afterViewportY: afterMatch?.y ?? null,
        beforeScrollTop: before?.scrollContainerTop ?? null,
        afterScrollTop: afterMatch?.scrollContainerTop ?? null,
      },
      replaced: {
        status: replaced.status,
        message: replaced.text,
        beforeContainerY: before?.containerY ?? null,
        afterContainerY: afterReplace?.containerY ?? null,
        beforeViewportY: before?.y ?? null,
        afterViewportY: afterReplace?.y ?? null,
        beforeScrollTop: before?.scrollContainerTop ?? null,
        afterScrollTop: afterReplace?.scrollContainerTop ?? null,
      },
      deleted: { status: deleted.status, message: deleted.text },
      returnedUrl: `${returnedUrl.pathname}${returnedUrl.search}`,
    }
    return report.readingContinuity
  } finally {
    await page.context().close()
  }
}

async function verifyClientDiagnostics(token, otherToken) {
  const term = `诊断词${tag}`
  const parseTerm = `解析失败词${tag}`
  const noteId = randomUUID()
  const saved = utc(2026, 11, 27)
  const versionId = await uploadNote(token, {
    noteId,
    title: `甲·客户端诊断 ${tag}`,
    body: `云端正文包含 ${term}。`,
    createdAtMillis: saved,
    updatedAtMillis: saved,
    rootMillis: saved,
    revision: 1,
  })
  const faults = {
    searchNetworkFailure: { query: term, remaining: 1, hits: [], consoleFailures: [] },
    searchParseFailure: { query: parseTerm, remaining: 10, hits: [], consoleFailures: [] },
    diagnosticSentinel: { query: null, consoleFailures: [] },
  }
  const page = await newContext(token, faults)
  const readDiagnostics = () => page.evaluate(() => {
    const records = []
    for (const [key, value] of Object.entries(localStorage)) {
      if (key !== 'pim.clientDiagnostics.v1'
        && !key.startsWith('pim.clientDiagnostics.v1.')) continue
      try {
        const parsed = JSON.parse(value)
        if (Array.isArray(parsed)) records.push(...parsed)
      } catch {
        // Ignore a damaged unrelated scope; the page under test must still be able to
        // report the current scope's diagnostic record.
      }
    }
    return records
  })
  try {
    await page.goto(`${base}/native-notes?note=${noteId}`, { waitUntil: 'domcontentloaded' })
    await page.waitForFunction(({ id, body }) => Object.entries(localStorage).some(([key, value]) =>
      key.startsWith('pim.nativeNoteSearchCache.v1') && value.includes(id) && value.includes(body)),
    { id: noteId, body: term }, { timeout: 25_000 })

    await page.goto(`${base}/search?q=${encodeURIComponent(term)}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await page.getByText('云端请求失败，已显示本机缓存', { exact: false })
      .waitFor({ state: 'visible', timeout: 25_000 })
    const networkRecord = (await readDiagnostics()).find((record) =>
      record.method === 'GET' && record.path === '/api/v1/search'
      && record.attempts.some((attempt) => attempt.kind === 'network'))
    assert.ok(networkRecord, '网络失败必须先写持久诊断再回退本机缓存')
    assert.match(networkRecord.id, /^web-/)
    assert.equal(networkRecord.attempts[0].outcome, 'failed')
    assert.equal(faults.searchNetworkFailure.hits.length, 1)
    await page.getByText(networkRecord.id, { exact: true }).waitFor({ state: 'visible' })
    const diagnosticHref = await page.getByRole('link', { name: '查看诊断' }).first().getAttribute('href')
    assert.ok(diagnosticHref?.includes(encodeURIComponent(networkRecord.id)),
      `错误 UI 应提供按关联编号回查的入口：${diagnosticHref}`)

    await page.goto(`${base}${diagnosticHref}`, { waitUntil: 'domcontentloaded' })
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.getByText(networkRecord.id, { exact: true }).waitFor({ state: 'visible', timeout: 25_000 })
    assert.ok((await page.locator('body').innerText()).includes('GET /api/v1/search'),
      '刷新后仍应按关联编号回查方法与路径')

    await page.goto(`${base}/search?q=${encodeURIComponent(term)}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await page.waitForFunction((id) => {
      const node = document.querySelector(`a[data-search-result="note|${id}|"]`)
      return node?.textContent?.includes('服务器')
    }, noteId, { timeout: 25_000 })
    await page.goto(`${base}/diagnostics/client?id=${encodeURIComponent(networkRecord.id)}`,
      { waitUntil: 'domcontentloaded' })
    await page.getByText('已恢复', { exact: true }).waitFor({ state: 'visible', timeout: 25_000 })
    const resolvedRecord = await readDiagnostics().then((records) =>
      records.find((record) => record.id === networkRecord.id))
    assert.equal(resolvedRecord?.attempts[0].outcome, 'failed', '首次失败必须保留')
    assert.ok(resolvedRecord?.attempts.some((attempt) => attempt.outcome === 'succeeded'),
      '重试成功后应记录最终结果')

    await page.goto(`${base}/search?q=${encodeURIComponent(parseTerm)}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await page.getByRole('alert').filter({ hasText: /响应不是合法 JSON/ }).first()
      .waitFor({ state: 'visible', timeout: 40_000 })
    const parseRecord = (await readDiagnostics()).find((record) =>
      record.method === 'GET' && record.path === '/api/v1/search'
      && record.attempts.some((attempt) => attempt.kind === 'parse'))
    assert.ok(parseRecord, '响应解析失败必须写持久诊断')
    await page.getByRole('alert').filter({ hasText: parseRecord.id }).first()
      .waitFor({ state: 'visible', timeout: 25_000 })
    await page.goto(`${base}/diagnostics/client?id=${encodeURIComponent(parseRecord.id)}`,
      { waitUntil: 'domcontentloaded' })
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.getByText(parseRecord.id, { exact: true }).waitFor({ state: 'visible', timeout: 25_000 })
    assert.ok((await page.locator('body').innerText()).includes('响应解析失败'),
      '诊断页应显示解析失败类型')

    const sentinelQuery = `诊断哨兵词${tag}`
    faults.diagnosticSentinel.query = sentinelQuery
    const sentinel = `SENTINEL-SERVER-TEXT-${tag}`
    const sentinelCorrelation = `corr-diagnostic-sentinel-${tag}`
    await page.route((url) => url.pathname === '/api/v1/search'
      && url.searchParams.get('q') === sentinelQuery, async (route) => {
      await route.fulfill({
        status: 503,
        json: { code: 50301, message: sentinel },
        headers: { 'x-correlation-id': sentinelCorrelation },
      })
    })
    await page.goto(`${base}/search?q=${encodeURIComponent(sentinelQuery)}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await page.waitForFunction(() => Object.entries(localStorage).some(([key, value]) =>
      (key === 'pim.clientDiagnostics.v1' || key.startsWith('pim.clientDiagnostics.v1.'))
      && value.includes('"kind":"http"')), null, { timeout: 25_000 })
    const sentinelRecord = (await readDiagnostics()).find((record) =>
      record.id === sentinelCorrelation)
    assert.ok(sentinelRecord, 'HTTP 错误必须写入按服务关联编号可回查的持久诊断')
    assert.equal(sentinelRecord.attempts[0].status, 503)
    assert.equal(sentinelRecord.attempts[0].code, 50301)
    const storedDiagnostics = JSON.stringify(await readDiagnostics())
    assert.ok(!storedDiagnostics.includes(sentinel), '诊断存储不得包含服务端自由文本')
    assert.ok(!storedDiagnostics.includes(encodeURIComponent(sentinelQuery)),
      '诊断存储不得包含搜索关键词原文')
    await page.goto(`${base}/diagnostics/client?id=${encodeURIComponent(sentinelCorrelation)}`,
      { waitUntil: 'domcontentloaded' })
    await page.getByText(sentinelCorrelation, { exact: true }).waitFor({ state: 'visible', timeout: 25_000 })
    const sentinelPageText = await page.locator('body').innerText()
    assert.ok(!sentinelPageText.includes(sentinel), '诊断页不得显示服务端自由文本')
    assert.ok(sentinelPageText.includes('服务器返回错误'), '诊断页应只显示固定错误分类')
    assert.ok(faults.diagnosticSentinel.consoleFailures.length >= 1,
      '诊断哨兵 503 应作为预期故障留证')

    // A different account and a different server binding must not read the previous scope.
    let accountScopeIsolated = false
    let serverScopeIsolated = false
    await page.evaluate((other) => {
      localStorage.setItem('pim.qaKeepToken', '1')
      localStorage.setItem('pim.accessToken', other)
    }, otherToken)
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.getByText('未找到该关联编号', { exact: true })
      .waitFor({ state: 'visible', timeout: 25_000 })
    await page.evaluate((original) => localStorage.setItem('pim.accessToken', original), token)
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.getByText(sentinelCorrelation, { exact: true }).waitFor({ state: 'visible', timeout: 25_000 })
    accountScopeIsolated = true
    // The second binding is a distinct real origin for storage scoping. Forward its API
    // traffic to the same isolated backend so the app still authenticates and renders the
    // diagnostics page; the check is the scope key, not a simulated network outage.
    await page.route('https://server-b.example/**', async (route) => {
      const request = route.request()
      const cors = {
        'access-control-allow-origin': base,
        'access-control-allow-headers': 'authorization, content-type',
        'access-control-allow-methods': 'GET, POST, PUT, PATCH, DELETE, OPTIONS',
        'access-control-expose-headers': 'x-correlation-id',
        'access-control-max-age': '600',
      }
      if (request.method() === 'OPTIONS') {
        await route.fulfill({ status: 204, headers: cors })
        return
      }
      const target = new URL(request.url())
      const headers = { ...request.headers() }
      for (const name of ['host', 'content-length', 'connection']) delete headers[name]
      const upstream = await fetch(`${API_BASE}${target.pathname}${target.search}`, {
        method: request.method(),
        headers,
        body: request.postDataBuffer() ?? undefined,
      })
      const responseHeaders = {}
      upstream.headers.forEach((value, name) => {
        if (!['content-length', 'content-encoding', 'transfer-encoding', 'connection']
          .includes(name)) responseHeaders[name] = value
      })
      Object.assign(responseHeaders, cors)
      await route.fulfill({
        status: upstream.status,
        headers: responseHeaders,
        body: Buffer.from(await upstream.arrayBuffer()),
      })
    })
    await page.evaluate(() => localStorage.setItem('pim.apiBase', 'https://server-b.example'))
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.getByText('未找到该关联编号', { exact: true })
      .waitFor({ state: 'visible', timeout: 25_000 })
    await page.evaluate(() => {
      localStorage.removeItem('pim.apiBase')
      localStorage.removeItem('pim.qaKeepToken')
    })
    await page.unroute('https://server-b.example/**')
    await page.reload({ waitUntil: 'domcontentloaded' })
    await page.getByText(sentinelCorrelation, { exact: true }).waitFor({ state: 'visible', timeout: 25_000 })
    serverScopeIsolated = true

    report.clientDiagnostics = {
      noteId,
      versionId,
      network: {
        id: networkRecord.id,
        firstFailure: networkRecord.attempts[0],
        resolvedAttempts: resolvedRecord.attempts.map((attempt) => attempt.outcome),
        injectedHits: faults.searchNetworkFailure.hits.length,
        href: diagnosticHref,
      },
      parse: {
        id: parseRecord.id,
        attempts: parseRecord.attempts.length,
        injectedHits: faults.searchParseFailure.hits.length,
      },
      sentinel: {
        id: sentinelCorrelation,
        storedTextLeaked: storedDiagnostics.includes(sentinel),
        pageTextLeaked: sentinelPageText.includes(sentinel),
        expectedConsoleFailures: faults.diagnosticSentinel.consoleFailures.length,
        accountScopeIsolated,
        serverScopeIsolated,
      },
      timeoutCoverage:
        'A10 场景在真实 Chromium 暂挂首读请求，等待生产 apiFetch 60 秒超时后断言具体文案与就地重试',
    }
    return report.clientDiagnostics
  } finally {
    await page.context().close()
    for (const failure of faults.searchNetworkFailure.consoleFailures) {
      if (failure.url && !failure.url.startsWith(`${base}/api/v1/search`)) {
        report.consoleErrors.push(failure.text)
      }
    }
  }
}

async function verifyOfflineEditClocks(token) {
  const term = `离线时钟词${tag}`
  const fixtures = [
    {
      key: 'unknown',
      noteId: randomUUID(),
      title: `甲·离线时钟未知 ${tag}`,
      createdAt: utc(2026, 11, 14),
      rootAt: utc(2026, 11, 30),
      body: `${term} 未知编辑。`,
    },
    {
      key: 'editedTen',
      noteId: randomUUID(),
      title: `甲·离线时钟十日 ${tag}`,
      createdAt: utc(2026, 11, 1),
      updatedAt: utc(2026, 11, 10),
      rootAt: utc(2026, 11, 11),
      body: `${term} 十日编辑，十一日上传。`,
    },
    {
      key: 'editedThree',
      noteId: randomUUID(),
      title: `甲·离线时钟三日 ${tag}`,
      createdAt: utc(2026, 10, 1),
      updatedAt: utc(2026, 11, 3),
      rootAt: utc(2026, 11, 20),
      body: `${term} 三日编辑，二十日补传。`,
    },
  ]
  for (const fixture of fixtures) {
    fixture.versionId = await uploadNote(token, {
      noteId: fixture.noteId,
      title: fixture.title,
      body: fixture.body,
      createdAtMillis: fixture.createdAt,
      ...(fixture.updatedAt === undefined ? {} : { updatedAtMillis: fixture.updatedAt }),
      rootMillis: fixture.rootAt,
      revision: 1,
    })
  }
  const expectedOrder = fixtures.map((fixture) => fixture.noteId)
  const online = await api(
    'GET',
    `/api/v1/search?q=${encodeURIComponent(term)}&scope=note&sort=recent_edited&page=1&pageSize=20`,
    { token },
  )
  assert.equal(online.status, 200, '在线排序搜索失败')
  const onlineItems = dataOf(online.body)?.items ?? []
  assert.deepEqual(onlineItems.map((item) => item.id), expectedOrder,
    '在线最近编辑应按 11-14 未知编辑、11-10 编辑、11-03 编辑排序')
  assert.equal(onlineItems.find((item) => item.id === fixtures[0].noteId)?.updatedAt ?? null, null,
    '在线未知编辑时间必须保持空，不能用上传时间填补')

  const page = await newContext(token)
  try {
    for (const fixture of fixtures) {
      await page.goto(`${base}/native-notes?note=${fixture.noteId}`,
        { waitUntil: 'domcontentloaded' })
      await page.getByLabel('正文块 1').waitFor({ state: 'visible', timeout: 25_000 })
      await page.waitForFunction(({ id, term: query }) => Object.entries(localStorage).some(([key, value]) =>
        key.startsWith('pim.nativeNoteSearchCache.v1')
        && value.includes(id) && value.includes(query)),
      { id: fixture.noteId, term }, { timeout: 25_000 })
    }
    const cached = await page.evaluate((ids) => {
      const notes = []
      for (const [key, value] of Object.entries(localStorage)) {
        if (!key.startsWith('pim.nativeNoteSearchCache.v1')) continue
        let parsed
        try {
          parsed = JSON.parse(value)
        } catch {
          continue
        }
        for (const note of parsed.notes ?? []) {
          if (ids.includes(note.noteId)) notes.push({ note, schemaVersion: parsed.schemaVersion })
        }
      }
      return notes
    }, expectedOrder)
    const byId = new Map(cached.map(({ note, schemaVersion }) => [note.noteId, { note, schemaVersion }]))
    for (const fixture of fixtures) {
      const entry = byId.get(fixture.noteId)
      assert.ok(entry, `离线缓存缺少 ${fixture.key}`)
      assert.equal(entry.schemaVersion, 2, '离线缓存必须使用三时钟结构')
      assert.ok(sameInstant(entry.note.createdAt, fixture.createdAt),
        `${fixture.key} 创建时间不符`)
      if (fixture.updatedAt === undefined) {
        assert.equal(entry.note.updatedAt, null, `${fixture.key} 编辑时间应为未知`)
      } else {
        assert.ok(sameInstant(entry.note.updatedAt, fixture.updatedAt),
          `${fixture.key} 编辑时间不符`)
      }
      assert.ok(entry.note.uploadedAt, `${fixture.key} 上传时间必须单独保留`)
      if (entry.note.updatedAt) {
        assert.notEqual(entry.note.uploadedAt, entry.note.updatedAt,
          `${fixture.key} 不得用上传时间冒充编辑时间`)
      }
    }

    await page.goto(`${base}/search?q=${encodeURIComponent(term)}&scope=note&sort=recent_edited`,
      { waitUntil: 'domcontentloaded' })
    await page.locator(`a[data-search-result="note|${fixtures[0].noteId}|"]`)
      .waitFor({ state: 'visible', timeout: 25_000 })
    // 先在在线页面完成基线，再由真实离线事件切换本机缓存；离线后不再导航。
    await setPageOffline(page, true)
    await page.getByText('已断网 · 仅搜索本机缓存', { exact: true })
      .waitFor({ state: 'visible', timeout: 25_000 })
    await page.waitForFunction((ids) => {
      const listed = [...document.querySelectorAll('a[data-search-result^="note|"]')]
        .map((node) => node.getAttribute('data-search-result').split('|')[1])
      return listed.length === ids.length && ids.every((id, index) => listed[index] === id)
    }, expectedOrder, { timeout: 25_000 })
    const offlineOrder = await page.$$eval('a[data-search-result^="note|"]', (nodes) =>
      nodes.map((node) => node.getAttribute('data-search-result').split('|')[1]))
    assert.deepEqual(offlineOrder, expectedOrder, '离线最近编辑排序必须与在线一致')
    const unknownCard = page.locator(`a[data-search-result="note|${fixtures[0].noteId}|"]`)
    assert.ok((await unknownCard.innerText()).includes('编辑时间未知'),
      '离线未知编辑时间仍须显示“编辑时间未知”')
    await setPageOffline(page, false)

    report.offlineEditClocks = {
      term,
      onlineOrder: onlineItems.map((item) => item.id),
      offlineOrder,
      clocks: Object.fromEntries(fixtures.map((fixture) => [fixture.key, {
        createdAt: new Date(fixture.createdAt).toISOString(),
        updatedAt: fixture.updatedAt === undefined ? null : new Date(fixture.updatedAt).toISOString(),
        uploadedAt: byId.get(fixture.noteId)?.note.uploadedAt ?? null,
      }])),
      unknownLabel: '编辑时间未知',
    }
    return report.offlineEditClocks
  } finally {
    await page.context().close()
  }
}

async function verifyLiveRefresh(token) {
  const term = `实时刷新词${tag}`
  const stable = { noteId: randomUUID(), updated: utc(2026, 11, 1) }
  const reorder = { noteId: randomUUID(), updated: utc(2026, 11, 2) }
  const target = {
    noteId: randomUUID(),
    updated: utc(2026, 11, 3),
    blockId: randomUUID(),
    contextBlockId: randomUUID(),
  }
  const newcomer = { noteId: randomUUID(), updated: utc(2026, 11, 7) }
  const contextText = '邻块上下文保留，不含查询词。'
  const versions = {}
  versions.stable = await uploadNote(token, {
    noteId: stable.noteId, title: `甲·实时稳定 ${tag}`, body: `${term} 稳定篇。`,
    createdAtMillis: stable.updated, updatedAtMillis: stable.updated, rootMillis: stable.updated, revision: 1,
  })
  versions.reorder = await uploadNote(token, {
    noteId: reorder.noteId, title: `甲·实时排序 ${tag}`, body: `${term} 排序篇。`,
    createdAtMillis: reorder.updated, updatedAtMillis: reorder.updated, rootMillis: reorder.updated, revision: 1,
  })
  versions.target1 = await uploadNote(token, {
    noteId: target.noteId, title: `甲·实时阅读 ${tag}`,
    blocks: [
      { id: target.blockId, kind: 'markdown', text: `${term} 初始正文。` },
      { id: target.contextBlockId, kind: 'markdown', text: contextText },
    ],
    createdAtMillis: target.updated, updatedAtMillis: target.updated, rootMillis: target.updated, revision: 1,
  })

  const observer = await newContext(token)
  const searchWindow = await newContext(token)
  const searchUrl = `${base}/search?q=${encodeURIComponent(term)}&scope=note&sort=recent_edited`
  const listedIds = (page) => page.$$eval('a[data-search-result^="note|"]', (nodes) =>
    nodes.map((node) => node.getAttribute('data-search-result').split('|')[1]))
  const currentReads = []
  observer.on('response', (response) => {
    const url = new URL(response.url())
    if (response.request().method() === 'GET'
      && url.pathname === `/api/v1/native-notes/${target.noteId}/current`) {
      currentReads.push({ at: new Date().toISOString(), status: response.status() })
    }
  })
  try {
    await Promise.all([
      observer.goto(searchUrl, { waitUntil: 'domcontentloaded' }),
      searchWindow.goto(searchUrl, { waitUntil: 'domcontentloaded' }),
    ])
    const initialOrder = [target.noteId, reorder.noteId, stable.noteId]
    await observer.waitForFunction((ids) => {
      const listed = [...document.querySelectorAll('a[data-search-result^="note|"]')]
        .map((node) => node.getAttribute('data-search-result').split('|')[1])
      return ids.every((id, index) => listed[index] === id)
    }, initialOrder, { timeout: 30_000 })
    await searchWindow.waitForFunction((ids) => {
      const listed = [...document.querySelectorAll('a[data-search-result^="note|"]')]
        .map((node) => node.getAttribute('data-search-result').split('|')[1])
      return ids.every((id, index) => listed[index] === id)
    }, initialOrder, { timeout: 30_000 })

    await observer.locator(`a[data-search-result="note|${target.noteId}|"]`).click()
    await observer.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    await waitForNoteTarget(observer, 'found')
    await waitForNoteChrome(observer)
    assert.ok((await observer.locator(`#native-note-block-${target.blockId}`).inputValue()).includes(term))

    versions.target2 = await uploadNote(token, {
      noteId: target.noteId, title: `甲·实时阅读 ${tag}`,
      blocks: [
        { id: target.blockId, kind: 'markdown', text: `${term} 已更新正文。` },
        { id: target.contextBlockId, kind: 'markdown', text: contextText },
      ],
      createdAtMillis: target.updated, updatedAtMillis: target.updated + 3_600_000,
      rootMillis: target.updated + 3_600_000, revision: 2, baseVersionId: versions.target1,
    })
    await observer.waitForFunction(({ blockId }) =>
      document.getElementById(`native-note-block-${blockId}`)?.value?.includes('已更新正文'),
    { blockId: target.blockId }, { timeout: 30_000 })
    await waitForNoteTarget(observer, 'found')
    await observer.waitForFunction(() =>
      document.querySelector('[data-search-highlight="excerpt"]')?.textContent?.includes('已更新'),
    null, { timeout: 25_000 })
    const refreshedExcerpt = await observer.locator('[data-search-highlight="excerpt"]').innerText()
    assert.ok(refreshedExcerpt.includes('已更新'), `自动刷新后仍应刷新高亮：${refreshedExcerpt}`)
    assert.ok(currentReads.length > 0, '阅读页未手动刷新时应由轮询自动读取当前版本')
    await searchWindow.waitForFunction(({ id }) =>
      document.querySelector(`a[data-search-result="note|${id}|"]`)?.textContent?.includes('已更新正文'),
    { id: target.noteId }, { timeout: 30_000 })

    versions.target3 = await uploadNote(token, {
      noteId: target.noteId, title: `甲·实时阅读 ${tag}`,
      blocks: [
        { id: target.blockId, kind: 'markdown', text: '命中段已替换为其他内容。' },
        { id: target.contextBlockId, kind: 'markdown', text: contextText },
      ],
      createdAtMillis: target.updated, updatedAtMillis: target.updated + 7_200_000,
      rootMillis: target.updated + 7_200_000, revision: 3, baseVersionId: versions.target2,
    })
    await observer.waitForFunction(({ blockId }) =>
      document.getElementById(`native-note-block-${blockId}`)?.value === '命中段已替换为其他内容。',
    { blockId: target.blockId }, { timeout: 30_000 })
    const replaced = await waitForNoteTarget(observer, 'missing')
    assert.ok(replaced.text.includes('该处已更新'), `自动替换命中词后应提示：${replaced.text}`)
    assert.equal(await observer.locator(`#native-note-block-${target.contextBlockId}`).inputValue(),
      contextText, '替换后邻块上下文必须保留')
    await searchWindow.waitForFunction(({ id }) =>
      !document.querySelector(`a[data-search-result="note|${id}|"]`),
    { id: target.noteId }, { timeout: 30_000 })
    assert.deepEqual(await listedIds(searchWindow), [reorder.noteId, stable.noteId],
      '另一会话替换命中后搜索页应自动移除该篇并保持其余顺序')

    versions.target4 = await uploadNote(token, {
      noteId: target.noteId, title: `甲·实时阅读 ${tag}`,
      blocks: [{ id: target.contextBlockId, kind: 'markdown', text: contextText }],
      createdAtMillis: target.updated, updatedAtMillis: target.updated + 10_800_000,
      rootMillis: target.updated + 10_800_000, revision: 4, baseVersionId: versions.target3,
    })
    await observer.waitForFunction(({ blockId, contextId, context }) => {
      const removed = document.getElementById(`native-note-block-${blockId}`)
      const next = document.getElementById(`native-note-block-${contextId}`)
      return !removed && next?.value === context
    }, { blockId: target.blockId, contextId: target.contextBlockId, context: contextText },
    { timeout: 30_000 })
    const deleted = await waitForNoteTarget(observer, 'missing')
    assert.ok(deleted.text.includes('该段已删除'), `自动删除命中段后应提示：${deleted.text}`)

    versions.newcomer = await uploadNote(token, {
      noteId: newcomer.noteId, title: `甲·实时新增 ${tag}`, body: `${term} 新增篇。`,
      createdAtMillis: newcomer.updated, updatedAtMillis: newcomer.updated,
      rootMillis: newcomer.updated, revision: 1,
    })
    const finalOrder = [newcomer.noteId, reorder.noteId, stable.noteId]
    await searchWindow.waitForFunction((ids) => {
      const listed = [...document.querySelectorAll('a[data-search-result^="note|"]')]
        .map((node) => node.getAttribute('data-search-result').split('|')[1])
      return listed.length === ids.length && ids.every((id, index) => listed[index] === id)
    }, finalOrder, { timeout: 30_000 })

    const returned = await searchResponseMatching(
      observer,
      { query: term },
      () => observer.getByRole('link', { name: '返回搜索结果' }).click(),
    )
    assert.equal(returned.status(), 200)
    await observer.waitForURL(/\/search\?/, { timeout: 25_000 })
    await observer.waitForFunction((expected) =>
      new URL(location.href).searchParams.get('q') === expected, term, { timeout: 25_000 })
    await observer.waitForFunction(() =>
      document.activeElement?.getAttribute('aria-label') === '全局搜索关键词',
    null, { timeout: 25_000 })
    assert.equal(await observer.locator(`a[data-search-result="note|${target.noteId}|"]`).count(), 0,
      '原命中已退出后返回搜索不得恢复已删除结果')
    assert.deepEqual(await listedIds(observer), finalOrder,
      '返回搜索后应按新当前版重新查询并显示新数量与顺序')

    report.liveRefresh = {
      noteIds: {
        target: target.noteId,
        reorder: reorder.noteId,
        stable: stable.noteId,
        newcomer: newcomer.noteId,
      },
      versions,
      initialOrder,
      finalOrder,
      autoCurrentReads: currentReads.length,
      refreshedExcerpt,
      replaced: replaced.text,
      deleted: deleted.text,
      contextRetained: true,
      returnedFocus: '全局搜索关键词',
      writer: '独立 HTTP 客户端（同隔离账号）发布；两个真实浏览器上下文均未手动刷新',
    }
    return report.liveRefresh
  } finally {
    await observer.context().close()
    await searchWindow.context().close()
  }
}

function recordingFixture(recordingId, noteId, samples, createdAtMillis) {
  return {
    schemaVersion: 1,
    id: recordingId,
    noteId,
    createdAtMillis,
    currentSegment: 1,
    phase: 'Completed',
    chunks: [{
      segment: 1,
      index: 1,
      samples,
      format: 'wav',
      mimeType: 'audio/wav',
    }],
  }
}

async function verifyRecordingSummary(token) {
  const noteId = randomUUID()
  const recording1 = recordingFixture(randomUUID(), noteId, 65 * 16_000, utc(2026, 11, 30, 9))
  const recording2 = recordingFixture(randomUUID(), noteId, 10 * 16_000, utc(2026, 11, 30, 10))
  const created = utc(2026, 11, 30, 9)
  const updated = utc(2026, 11, 30, 10)
  const v1 = await uploadNote(token, {
    noteId,
    title: `甲·录音累计 ${tag}`,
    body: '录音累计正文。',
    recordings: [recording1],
    createdAtMillis: created,
    updatedAtMillis: created,
    rootMillis: created,
    revision: 1,
  })
  let v2

  const page = await newContext(token)
  try {
    await page.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
    const card = page.locator(`article[data-note-id="${noteId}"]`)
    await card.waitFor({ state: 'visible', timeout: 25_000 })
    const before = (await card.innerText()).replace(/\s+/g, ' ')
    assert.ok(before.includes('1 段录音 · 1 分 5 秒'), `单段录音应显示累计 1 分 5 秒：${before}`)
    const silent = (await cardText(page, NOTES.body.noteId))
    assert.ok(silent.includes('无录音'), `无录音笔记应明确表达：${silent}`)

    v2 = await uploadNote(token, {
      noteId,
      title: `甲·录音累计 ${tag}`,
      body: '录音累计正文。',
      recordings: [recording1, recording2],
      createdAtMillis: created,
      updatedAtMillis: updated,
      rootMillis: updated,
      revision: 2,
      baseVersionId: v1,
    })
    const refreshed = page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET'
        && url.pathname === '/api/v1/native-notes/directory'
        && url.searchParams.get('sort') === 'recent_edited'
        && url.searchParams.get('offset') === '0'
        && url.searchParams.get('cursor') === null
    }, { timeout: 25_000 })
    await page.getByRole('button', { name: '刷新笔记库', exact: true }).click()
    assert.equal((await refreshed).status(), 200)
    await page.waitForFunction(({ id }) => {
      const node = document.querySelector(`article[data-note-id="${id}"]`)
      return node?.textContent?.includes('2 段录音 · 1 分 15 秒')
    }, { id: noteId }, { timeout: 25_000 })
    const after = (await card.innerText()).replace(/\s+/g, ' ')
    assert.ok(after.includes('2 段录音 · 1 分 15 秒'), `累计两段录音应显示 1 分 15 秒：${after}`)
    await page.screenshot({ path: resolve(out, '27-recording-summary.png'), fullPage: true })

    report.recordingSummary = {
      noteId,
      versions: { v1, v2 },
      before,
      after,
      silent,
      readFailure: {
        coveredBy: 'verifyListRecovery',
        status: 503,
        code: 50301,
        correlationId: `corr-list-read-${tag}`,
      },
      gaps: {
        recordingInProgressPauseResume: {
          status: 'NOT-VERIFIED',
          reason: '列表音频摘要只有 recordingCount/totalSamples/sampleRate/totalDurationMilliseconds；'
            + '完整材料校验只接受 phase=Completed|Interrupted，没有可观察的录音进行中、暂停或续录时钟字段。',
          observedContract: [
            'GET /api/v1/native-notes → audio: NativeNoteRecordingSummaryDto',
            'POST /api/v1/native-notes/asr-tasks → ASR 任务状态（不是录音暂停/续录时钟）',
          ],
        },
      },
    }
    return report.recordingSummary
  } finally {
    await page.context().close()
  }
}

async function configureFakeAi(token) {
  const baseUrl = `http://127.0.0.1:${process.env.FAKE_AI_PORT ?? '55999'}/v1/`
  const createModel = async (name, capabilities, extra = {}) => {
    const response = await api('POST', '/api/v1/ai/models', {
      token,
      body: {
        name, model: name, baseUrl, enabled: true, capabilities,
        timeoutSeconds: 30, maxOutputTokens: 1024,
        apiKey: randomUUID().replace(/-/g, ''), ...extra,
      },
    })
    assert.equal(response.status, 200,
      `创建模型 ${name} 失败：${response.status} ${JSON.stringify(response.body)?.slice(0, 240)}`)
    return dataOf(response.body).id
  }
  const textModelId = await createModel(`qa-e530-text-${tag}`, ['Text', 'Vision'])
  const asrModelId = await createModel(
    `qa-e530-asr-${tag}`, ['Transcription'],
    { model: 'mimo-v2.5-asr', asrPresetId: 'mimo-asr' })
  const settings = await api('GET', '/api/v1/ai/model-settings', { token })
  assert.equal(settings.status, 200, `读取模型设置失败：${settings.status}`)
  const settingsBody = dataOf(settings.body)
  const saved = await api('PUT', '/api/v1/ai/model-settings', {
    token,
    body: {
      expectedRevision: settingsBody.revision,
      enabled: true,
      textModelId,
      visionModelId: textModelId,
      noteOrganizationModelId: textModelId,
      transcriptionModelId: asrModelId,
    },
  })
  assert.equal(saved.status, 200, `保存模型设置失败：${saved.status} ${JSON.stringify(saved.body)?.slice(0, 240)}`)
  const preferences = await api('GET', '/api/v1/native-notes/processing/preferences', { token })
  assert.equal(preferences.status, 200, `读取处理偏好失败：${preferences.status}`)
  const preferenceSaved = await api('PUT', '/api/v1/native-notes/processing/preferences', {
    token,
    body: {
      expectedRevision: dataOf(preferences.body).revision,
      autoProcessingEnabled: false,
    },
  })
  assert.equal(preferenceSaved.status, 200,
    `保存处理偏好失败：${preferenceSaved.status} ${JSON.stringify(preferenceSaved.body)?.slice(0, 240)}`)
  const routing = await api('GET', '/api/v1/native-notes/asr-routing/config', { token })
  assert.equal(routing.status, 200, `读取 ASR 路由失败：${routing.status}`)
  const routingSaved = await api('PUT', '/api/v1/native-notes/asr-routing/config', {
    token,
    body: {
      expectedRevision: dataOf(routing.body).revision,
      defaultRoute: 'cloud-asr',
      cloudModelId: asrModelId,
      consentVersion: 'qa-e530-loopback',
    },
  })
  assert.equal(routingSaved.status, 200,
    `保存 ASR 路由失败：${routingSaved.status} ${JSON.stringify(routingSaved.body)?.slice(0, 240)}`)
  return { textModelId, asrModelId }
}

async function searchHrefs(page) {
  return page.$$eval(
    'a[href*="/native-notes?note="]',
    (nodes) => nodes.map((node) => node.getAttribute('href')),
  )
}

function relativePositions(hrefs, ids) {
  return ids.map((id) => hrefs.findIndex((href) => href?.includes(id)))
}

async function verifyResumedSaveClock(token) {
  const query = `续录时钟词${tag}`
  const title = `甲·续录时钟 ${tag}`
  const comparisonTitle = `甲·续录对照 ${tag}`
  const noteId = randomUUID()
  const comparisonId = randomUUID()
  const recordingId = randomUUID()
  const created = utc(2026, 11, 27)
  const comparisonCreated = utc(2026, 11, 28)
  const firstSaved = utc(2026, 11, 29)
  const comparisonEdited = utc(2026, 11, 29, 12)
  const packagedAt = utc(2026, 11, 29, 22)
  const resumedSaved = utc(2026, 11, 30)
  const sampleRate = 16_000
  const modelConfiguration = await configureFakeAi(token)

  // 对照篇必须在续录前上传，并与续录篇命中同一查询；编辑时间介于首存与续录保存之间。
  const comparisonVersion = await uploadNote(token, {
    noteId: comparisonId,
    title: comparisonTitle,
    body: `续录对照正文 ${query}。`,
    createdAtMillis: comparisonCreated,
    updatedAtMillis: comparisonEdited,
    rootMillis: comparisonEdited,
    revision: 1,
  })
  const firstRecording = {
    schemaVersion: 1,
    id: recordingId,
    noteId,
    createdAtMillis: created,
    currentSegment: 1,
    phase: 'Completed',
    chunks: [{
      segment: 1, index: 1, samples: 65 * sampleRate, format: 'wav', mimeType: 'audio/wav',
    }],
  }
  const firstVersion = await uploadNote(token, {
    noteId,
    title,
    body: `续录正文 ${query}。`,
    recordings: [firstRecording],
    createdAtMillis: created,
    updatedAtMillis: firstSaved,
    rootMillis: firstSaved,
    revision: 1,
  })
  const firstRead = await api('GET', `/api/v1/native-notes/${noteId}/current`, { token })
  assert.equal(firstRead.status, 200, `首存版读取失败：${firstRead.status}`)
  const firstManifest = JSON.parse(dataOf(firstRead.body).manifestJson)
  const firstAudio = firstManifest.files.filter((file) => file.kind === 'AudioChunk')
  assert.equal(firstAudio.length, 1, '首存版应只有一个音频段')
  const oldSegment = {
    sha256: firstAudio[0].sha256,
    sizeBytes: firstAudio[0].sizeBytes,
    samples: firstAudio[0].samples,
  }

  const page = await newContext(token)
  try {
    await page.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
    const firstCard = await cardText(page, noteId)
    assert.ok(firstCard.includes(`最后编辑 ${await labelFor(page, firstSaved)}`),
      `首存后卡片编辑时间不符：${firstCard}`)
    assert.ok(firstCard.includes('1 段录音 · 1 分 5 秒'), `首存录音摘要不符：${firstCard}`)
    const comparisonCard = await cardText(page, comparisonId)
    assert.ok(comparisonCard.includes(`最后编辑 ${await labelFor(page, comparisonEdited)}`),
      `对照篇编辑时间不符：${comparisonCard}`)
    const beforeListOrder = await listOrder(page)
    const beforePosition = relativePositions(beforeListOrder, [comparisonId, noteId])
    assert.ok(beforePosition.every((index) => index >= 0) && beforePosition[0] < beforePosition[1],
      `首存后最近编辑序应为对照篇在前：${JSON.stringify(beforePosition)}`)
    await page.screenshot({ path: resolve(out, '28-e530-before-resume.png'), fullPage: true })

    await page.goto(
      `${base}/search?q=${encodeURIComponent(query)}&scope=note&sort=recent_edited`,
      { waitUntil: 'domcontentloaded' },
    )
    await page.locator(`a[href*="${noteId}"]`).first().waitFor({ state: 'visible', timeout: 25_000 })
    const beforeSearchPosition = relativePositions(
      await searchHrefs(page), [comparisonId, noteId])
    assert.ok(beforeSearchPosition.every((index) => index >= 0)
      && beforeSearchPosition[0] < beforeSearchPosition[1],
    `首存后搜索最近编辑序应为对照篇在前：${JSON.stringify(beforeSearchPosition)}`)
    const beforeSearchRead = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent(query)}&scope=note&sort=recent_edited&page=1&pageSize=20`,
      { token },
    )
    const beforeSearchItem = (dataOf(beforeSearchRead.body)?.items ?? [])
      .find((item) => item.id === noteId)
    assert.equal(Date.parse(beforeSearchItem?.updatedAt), firstSaved,
      '首存后搜索编辑时间不符')

    const resumedRecording = {
      ...firstRecording,
      currentSegment: 2,
      chunks: [
        firstRecording.chunks[0],
        { segment: 2, index: 1, samples: 10 * sampleRate, format: 'wav', mimeType: 'audio/wav' },
      ],
    }
    const resumedPackage = {}
    const resumedVersion = await uploadNote(token, {
      noteId,
      title,
      body: `续录正文 ${query}。`,
      recordings: [resumedRecording],
      createdAtMillis: created,
      updatedAtMillis: resumedSaved,
      rootMillis: packagedAt,
      revision: 2,
      baseVersionId: firstVersion,
      capture: resumedPackage,
    })
    const resumedRead = await api('GET', `/api/v1/native-notes/${noteId}/current`, { token })
    assert.equal(resumedRead.status, 200, `续录版读取失败：${resumedRead.status}`)
    const resumedBody = dataOf(resumedRead.body)
    assert.equal(resumedBody.upload.versionId, resumedVersion, '续录版 identity 不符')
    assert.equal(resumedBody.upload.currentVersionId, resumedVersion, '续录版应为当前版本')
    assert.equal(resumedBody.upload.isCurrent, true, '续录版 isCurrent 不符')
    const resumedInput = JSON.parse(resumedBody.inputJson)
    assert.equal(resumedInput.createdAtMillis, packagedAt, '续录组包根应为 11-29 22:00')
    assert.equal(resumedInput.note.updatedAtMillis, resumedSaved, '续录保存时钟应为 11-30 00:00')
    const resumedAudio = JSON.parse(resumedBody.manifestJson).files
      .filter((file) => file.kind === 'AudioChunk')
    assert.deepEqual(resumedAudio.map((file) => file.segment).sort(), [1, 2],
      '续录版应保留旧段并新增第 2 段')
    const keptOld = resumedAudio.find((file) => file.segment === 1)
    const addedNew = resumedAudio.find((file) => file.segment === 2)
    assert.deepEqual(
      { sha256: keptOld.sha256, sizeBytes: keptOld.sizeBytes, samples: keptOld.samples },
      oldSegment,
      '续录不得改写旧段字节或样本数',
    )
    assert.equal(addedNew.samples, 10 * sampleRate, '新增段样本数不符')
    assert.ok(addedNew.sizeBytes > 44, '新增段必须包含可解码 WAV 数据')

    // 同一冻结续录包只重走 begin/complete，不重写文件，核幂等回执。
    const repeatBegin = await api('POST', '/api/v1/native-notes/versions', {
      token,
      body: {
        versionId: resumedPackage.versionId,
        noteId,
        baseVersionId: firstVersion,
        inputJson: resumedPackage.inputJson,
        manifestJson: resumedPackage.manifestJson,
        storageConsent: true,
      },
    })
    assert.equal(repeatBegin.status, 200, `续录冻结包补传 begin 失败：${repeatBegin.status}`)
    assert.equal(dataOf(repeatBegin.body).versionId, resumedVersion, '补传 begin 版本 identity 不符')
    const repeatComplete = await api(
      'POST', `/api/v1/native-notes/versions/${resumedVersion}/complete`, { token })
    assert.equal(repeatComplete.status, 200, `续录冻结包补传 complete 失败：${repeatComplete.status}`)
    assert.equal(dataOf(repeatComplete.body).isCurrent, true, '补传完成后续录版仍应为当前版本')

    await page.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
    const resumedCard = await cardText(page, noteId)
    assert.ok(resumedCard.includes(`最后编辑 ${await labelFor(page, resumedSaved)}`),
      `续录后卡片编辑时间不符：${resumedCard}`)
    assert.ok(resumedCard.includes('1 段录音 · 1 分 15 秒'), `续录录音摘要不符：${resumedCard}`)
    const afterListOrder = await listOrder(page)
    const afterPosition = relativePositions(afterListOrder, [noteId, comparisonId])
    assert.ok(afterPosition.every((index) => index >= 0) && afterPosition[0] < afterPosition[1],
      `续录后最近编辑序应翻转为续录篇在前：${JSON.stringify(afterPosition)}`)
    await page.screenshot({ path: resolve(out, '29-e530-after-resume.png'), fullPage: true })

    await page.goto(
      `${base}/search?q=${encodeURIComponent(query)}&scope=note&sort=recent_edited`,
      { waitUntil: 'domcontentloaded' },
    )
    await page.locator(`a[href*="${noteId}"]`).first().waitFor({ state: 'visible', timeout: 25_000 })
    const afterSearchPosition = relativePositions(await searchHrefs(page), [noteId, comparisonId])
    assert.ok(afterSearchPosition.every((index) => index >= 0)
      && afterSearchPosition[0] < afterSearchPosition[1],
    `续录后搜索最近编辑序应翻转为续录篇在前：${JSON.stringify(afterSearchPosition)}`)
    await page.goto(
      `${base}/search?q=${encodeURIComponent(query)}&scope=note&sort=recent_created`,
      { waitUntil: 'domcontentloaded' },
    )
    await page.locator(`a[href*="${noteId}"]`).first().waitFor({ state: 'visible', timeout: 25_000 })
    const createdOrderPosition = relativePositions(
      await searchHrefs(page), [comparisonId, noteId])
    assert.ok(createdOrderPosition.every((index) => index >= 0)
      && createdOrderPosition[0] < createdOrderPosition[1],
    `续录后最近创建序应保持对照篇在前：${JSON.stringify(createdOrderPosition)}`)
    const afterSearchRead = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent(query)}&scope=note&sort=recent_edited&page=1&pageSize=20`,
      { token },
    )
    const afterSearchItem = (dataOf(afterSearchRead.body)?.items ?? [])
      .find((item) => item.id === noteId)
    assert.equal(Date.parse(afterSearchItem?.updatedAt), resumedSaved,
      '续录后搜索编辑时间不符')

    const statePath = `/api/v1/native-notes/processing?noteId=${noteId}&versionId=${resumedVersion}`
    const stateBefore = await api('GET', statePath, { token })
    assert.equal(stateBefore.status, 200, `处理前状态读取失败：${stateBefore.status}`)
    assert.equal(dataOf(stateBefore.body)?.state, 'PendingProcessing',
      '续录版处理前应为待处理')
    const accepted = await api('POST', '/api/v1/native-notes/processing/start', {
      token,
      body: { noteId, versionId: resumedVersion },
    })
    assert.equal(accepted.status, 200,
      `续录版处理入口未受理：${accepted.status} ${JSON.stringify(accepted.body)?.slice(0, 240)}`)
    const acceptedBody = dataOf(accepted.body)
    assert.equal(acceptedBody.noteId, noteId, '处理受理笔记身份不符')
    assert.equal(acceptedBody.versionId, resumedVersion, '处理受理版本身份不符')
    let done
    for (let attempt = 0; attempt < 90; attempt += 1) {
      const state = await api('GET', statePath, { token })
      assert.equal(state.status, 200, `处理状态读取失败：${state.status}`)
      done = dataOf(state.body)
      if (['Completed', 'NeedsAttention'].includes(done?.state)) break
      await new Promise((resolve) => setTimeout(resolve, 2_000))
    }
    assert.equal(done?.state, 'Completed', `续录版处理未完成：${JSON.stringify(done)?.slice(0, 320)}`)
    assert.equal(done.asr?.state, 'Succeeded', `续录版 ASR 未成功：${JSON.stringify(done.asr)}`)
    assert.equal(done.asr?.hasResult, true, '续录版 ASR 应产生结果')
    assert.equal(done.derived?.state, 'Succeeded', `续录版整理未成功：${JSON.stringify(done.derived)}`)
    const completedRead = await api('GET', `/api/v1/native-notes/${noteId}/current`, { token })
    assert.equal(dataOf(completedRead.body).upload.versionId, resumedVersion,
      '处理完成不得改变续录版本身份')

    await page.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
    const completedCard = await cardText(page, noteId)
    assert.ok(completedCard.includes(`最后编辑 ${await labelFor(page, resumedSaved)}`),
      `处理完成后卡片编辑时间不符：${completedCard}`)
    assert.ok(completedCard.includes('1 段录音 · 1 分 15 秒'),
      `处理完成后录音摘要不符：${completedCard}`)
    const completedOrder = relativePositions(await listOrder(page), [noteId, comparisonId])
    assert.ok(completedOrder.every((index) => index >= 0) && completedOrder[0] < completedOrder[1],
      `处理完成后最近编辑序应保持续录篇在前：${JSON.stringify(completedOrder)}`)

    // 真实新会话重开列表与两处搜索，复核处理完成后的卡片与行序。
    const reopened = await newContext(token)
    try {
      await reopened.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
      const reopenedCard = await cardText(reopened, noteId)
      assert.ok(reopenedCard.includes(`最后编辑 ${await labelFor(reopened, resumedSaved)}`),
        `重开后卡片编辑时间不符：${reopenedCard}`)
      const reopenedOrder = relativePositions(
        await listOrder(reopened), [noteId, comparisonId])
      assert.ok(reopenedOrder.every((index) => index >= 0) && reopenedOrder[0] < reopenedOrder[1],
        `重开后最近编辑序应保持续录篇在前：${JSON.stringify(reopenedOrder)}`)
      await reopened.goto(
        `${base}/search?q=${encodeURIComponent(query)}&scope=note&sort=recent_edited`,
        { waitUntil: 'domcontentloaded' },
      )
      await reopened.locator(`a[href*="${noteId}"]`).first()
        .waitFor({ state: 'visible', timeout: 25_000 })
      const reopenedEdited = relativePositions(
        await searchHrefs(reopened), [noteId, comparisonId])
      assert.ok(reopenedEdited.every((index) => index >= 0) && reopenedEdited[0] < reopenedEdited[1],
        `重开后搜索最近编辑序应保持续录篇在前：${JSON.stringify(reopenedEdited)}`)
      await reopened.goto(
        `${base}/search?q=${encodeURIComponent(query)}&scope=note&sort=recent_created`,
        { waitUntil: 'domcontentloaded' },
      )
      await reopened.locator(`a[href*="${noteId}"]`).first()
        .waitFor({ state: 'visible', timeout: 25_000 })
      const reopenedCreated = relativePositions(
        await searchHrefs(reopened), [comparisonId, noteId])
      assert.ok(reopenedCreated.every((index) => index >= 0) && reopenedCreated[0] < reopenedCreated[1],
        `重开后搜索最近创建序应保持对照篇在前：${JSON.stringify(reopenedCreated)}`)
      await reopened.screenshot({ path: resolve(out, '30-e530-reopened.png'), fullPage: true })
    } finally {
      await reopened.context().close()
    }

    report.resumedSaveClock = {
      noteId,
      comparisonNoteId: comparisonId,
      title,
      query,
      versions: {
        comparison: comparisonVersion,
        first: firstVersion,
        resumed: resumedVersion,
      },
      recordingId,
      modelConfiguration,
      oldSegment,
      newSegment: {
        sha256: addedNew.sha256,
        sizeBytes: addedNew.sizeBytes,
        samples: addedNew.samples,
      },
      clocks: {
        firstSaved: new Date(firstSaved).toISOString(),
        comparisonEdited: new Date(comparisonEdited).toISOString(),
        resumedPackagedAt: new Date(packagedAt).toISOString(),
        resumedSavedAt: new Date(resumedSaved).toISOString(),
        acceptedAt: acceptedBody.createdAt,
        completedAt: done.updatedAt,
      },
      tasks: {
        asr: {
          taskId: done.asr.taskId,
          state: done.asr.state,
          revision: done.asr.revision,
          hasResult: done.asr.hasResult,
        },
        derived: {
          taskId: done.derived.taskId,
          state: done.derived.state,
          revision: done.derived.revision,
        },
      },
      order: {
        beforeList: beforeListOrder,
        beforeSearch: beforeSearchPosition,
        afterList: afterListOrder,
        afterSearch: afterSearchPosition,
        afterCreatedSearch: createdOrderPosition,
        completedList: completedOrder,
      },
      screenshots: [
        '28-e530-before-resume.png',
        '29-e530-after-resume.png',
        '30-e530-reopened.png',
      ],
    }
    return report.resumedSaveClock
  } finally {
    await page.context().close()
  }
}

try {
  browser = await chromium.launch()
  await run('E02 上传记录：默认入口、三页快照、单篇范围、首败恢复、账号与服务器隔离', () =>
    verifyE02UploadRecords({
      browser,
      webBase: base,
      primaryBase: API_BASE,
      adminToken: jia.token,
      evidenceDir: out,
      head: report.head,
      tree: spawnSync('git', ['rev-parse', 'HEAD^{tree}'], { encoding: 'utf8' }).stdout.trim(),
    }), { fatal: false })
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
    const materialRepackage = await labelFor(page, NOTES.material.materialRootMillis)
    assert.ok(materialCard.includes(`创建 ${materialCreated}`), `材料篇创建时间不符：${materialCard}`)
    // e139：同一份内容仅重新组包/整理不得把材料包根时间写成最后编辑。
    assert.ok(materialCard.includes(`最后编辑 ${materialCreated}`),
      `材料篇最后编辑应保持内容保存时间：${materialCard}`)
    assert.ok(!materialCard.includes(`最后编辑 ${materialRepackage}`),
      `材料篇不应把包根时间写成最后编辑：${materialCard}`)
    await page.screenshot({ path: resolve(out, '01-list-modified-order.png'), fullPage: true })
    return { bodyCard, materialCard, expected: { created, edited, materialCreated, materialRepackage } }
  }, { fatal: false })

  const cardIds = () => listOrder(page)
  const jiaPosition = (order) => ({
    jia1: order.indexOf(NOTES.jia1.noteId),
    jia2: order.indexOf(NOTES.jia2.noteId),
    jia3: order.indexOf(NOTES.jia3.noteId),
  })
  // 只认与断言目标一致的最后一次列表读，避免焦点回读等额外请求干扰定位。
  // 游标续页也回显 offset=0，所以续页断言必须带「点击之后」的时刻过滤。
  const lastRead = (offset, sort, afterMillis = 0, cursor = undefined) => report.listReads
    .filter((read) => read.offset === offset && read.sort === sort
      && (cursor === undefined || read.cursor === cursor)
      && (afterMillis === 0 || new Date(read.at).getTime() >= afterMillis))
    .at(-1)
  const waitForListResponse = async (sort, expected, afterMillis = 0) => {
    const deadline = Date.now() + 25_000
    while (Date.now() < deadline) {
      const hit = report.listResponses
        .filter((response) => response.sort === sort && response.offset === expected.offset
          && (expected.cursor === undefined || response.cursor === expected.cursor)
          && response.atMillis >= afterMillis)
        .at(-1)
      if (hit) return hit
      await new Promise((done) => setTimeout(done, 100))
    }
    throw new Error(`未等到 sort=${sort} ${JSON.stringify(expected)} 的列表响应：${JSON.stringify(report.listReads)}`)
  }
  const waitForRows = async (noteIds) => {
    await page.waitForFunction((ids) => {
      const rows = [...document.querySelectorAll('article[data-note-id]')]
        .map((node) => node.getAttribute('data-note-id'))
      return ids.every((id, index) => rows[index] === id)
    }, noteIds, { timeout: 25_000 })
  }

  await run('列表初次（最近编辑）：甲一、甲二在首屏，甲二显示编辑时间未知', async () => {
    const response = await waitForListResponse('recent_edited', { offset: 0, cursor: null })
    // 本轮服务端是否已经导出 nextCursor 决定后续用游标还是旧 offset 断言；
    // 两种路径都必须与服务端实际响应一致，不能把缺字段当成末页。
    const cursorContract = response.nextCursor !== undefined
    report.listCursorContract = cursorContract ? 'cursor' : 'legacy-offset'
    await waitForRows(response.noteIds)
    const order = await cardIds()
    assert.deepEqual(order, response.noteIds, '首屏行序应与服务端响应完全一致')
    const position = jiaPosition(order)
    assert.ok(position.jia1 >= 0 && position.jia2 > position.jia1,
      `最近编辑首屏应包含甲一、甲二且甲一在前：${JSON.stringify(position)}`)
    assert.equal(position.jia3, -1, '甲三位于第二页，首屏不应出现')
    const jia2Card = await cardText(page, NOTES.jia2.noteId)
    const jia2Created = await labelFor(page, NOTES.jia2.createdMillis)
    assert.ok(jia2Card.includes(`创建 ${jia2Created}`), `甲二创建时间不符：${jia2Card}`)
    assert.ok(jia2Card.includes('编辑时间未知'), `甲二应显示编辑时间未知：${jia2Card}`)
    assert.ok(!jia2Card.includes(`最后编辑 ${jia2Created}`),
      `甲二不得把创建时间冒充最后编辑：${jia2Card}`)
    const jia1Card = await cardText(page, NOTES.jia1.noteId)
    assert.ok(jia1Card.includes(`最后编辑 ${await labelFor(page, NOTES.jia1.editedMillis)}`),
      `甲一最后编辑应为正文编辑 09-18：${jia1Card}`)
    const read = lastRead(0, 'recent_edited')
    assert.deepEqual({ offset: read?.offset, limit: read?.limit, sort: read?.sort },
      { offset: 0, limit: 50, sort: 'recent_edited' }, `首屏列表请求不符：${JSON.stringify(read)}`)
    await page.screenshot({ path: resolve(out, '02-e139-modified-first-page.png'), fullPage: true })
    return { position, jia2Card, request: read, responseNoteIds: response.noteIds.length }
  })

  await run('展开甲二：明细仍显示原创建时间与「编辑时间未知」', async () => {
    await page.getByRole('button', { name: `展开 ${NOTES.jia2.title} 的处理详情` }).click()
    const card = page.locator(`article[data-note-id="${NOTES.jia2.noteId}"]`)
    const text = (await card.innerText()).replace(/\s+/g, ' ')
    const created = await labelFor(page, NOTES.jia2.createdMillis)
    assert.ok(text.includes(`创建 ${created}`), `展开后应显示原创建时间：${text}`)
    assert.ok(text.includes('编辑时间未知'), `展开后应显示编辑时间未知：${text}`)
    assert.ok(await page.getByRole('button', { name: `收起 ${NOTES.jia2.title} 的处理详情` }).isVisible(),
      '展开状态应可识别')
    await page.screenshot({ path: resolve(out, '03-e139-jia2-expanded.png'), fullPage: true })
    return { text: text.slice(0, 400) }
  })

  await run('翻页（最近编辑）：第二页续读仍按服务端顺序，甲三排在甲二之后', async () => {
    const clickedAt = Date.now()
    await page.getByRole('button', { name: '加载更多笔记' }).click()
    await page.locator(`article[data-note-id="${NOTES.jia3.noteId}"]`).waitFor({ state: 'visible', timeout: 25_000 })
    const firstPage = report.listResponses.find(
      (item) => item.sort === 'recent_edited' && item.offset === 0
        && item.cursor === null)
    const cursorMode = firstPage?.nextCursor !== undefined
    // 新契约：后页沿服务端 nextCursor 续读，请求回显 offset=0 并带同一轮游标；
    // 旧服务端没有游标字段时按 offset 续读。
    const expected = cursorMode
      ? { offset: 0, cursor: firstPage.nextCursor }
      : { offset: 50, cursor: null }
    const response = await waitForListResponse('recent_edited', expected, clickedAt)
    await waitForRows([...(firstPage?.noteIds ?? []), ...response.noteIds])
    const read = lastRead(expected.offset, 'recent_edited', clickedAt,
      cursorMode ? firstPage.nextCursor : null)
    assert.deepEqual({ offset: read?.offset, limit: read?.limit, sort: read?.sort },
      { offset: expected.offset, limit: 50, sort: 'recent_edited' }, `续页列表请求不符：${JSON.stringify(read)}`)
    if (cursorMode) {
      assert.ok(firstPage.nextCursor, `最近编辑首屏应返回可续读 nextCursor：${JSON.stringify(firstPage)}`)
      assert.equal(read?.cursor, firstPage.nextCursor, '续页必须回显首屏返回的同一轮游标')
    } else {
      assert.equal(read?.cursor, null, '旧服务端续页不应凭空带游标')
    }
    const order = await cardIds()
    assert.deepEqual(order, [...(firstPage?.noteIds ?? []), ...response.noteIds],
      '续页后行序应与两页服务端响应拼接完全一致')
    const position = jiaPosition(order)
    assert.ok(position.jia1 >= 0 && position.jia2 > position.jia1 && position.jia3 > position.jia2,
      `最近编辑顺序应为甲一、甲二、甲三：${JSON.stringify(position)}`)
    assert.equal(new Set(order).size, order.length, '续页后不应重复笔记')
    const jia3Card = await cardText(page, NOTES.jia3.noteId)
    assert.ok(jia3Card.includes(`创建 ${await labelFor(page, NOTES.jia3.createdMillis)}`),
      `甲三创建时间不符：${jia3Card}`)
    // 09-20 仅补传同一版本，最后编辑必须保持 09-12，不能推进成包根时间。
    assert.ok(jia3Card.includes(`最后编辑 ${await labelFor(page, NOTES.jia3.editedMillis)}`),
      `甲三最后编辑应保持 09-12：${jia3Card}`)
    assert.ok(!jia3Card.includes(`最后编辑 ${await labelFor(page, NOTES.jia3.repackageMillis)}`),
      `甲三不得把补传包根写成最后编辑：${jia3Card}`)
    await page.screenshot({ path: resolve(out, '04-e139-modified-second-page.png'), fullPage: true })
    return { position, loaded: order.length, jia3Card, request: read, responseNoteIds: response.noteIds.length }
  })

  await run('切换最近创建：首屏甲二、甲三，续页甲一，未知编辑保持', async () => {
    const switchedAt = Date.now()
    await page.getByRole('tablist', { name: '笔记排序' }).getByText('最近创建', { exact: true }).click()
    const firstResponse = await waitForListResponse('recent_created',
      { offset: 0, cursor: null }, switchedAt)
    await waitForRows(firstResponse.noteIds)
    await page.waitForFunction(() => document.body.innerText.includes('最近创建在前'), undefined,
      { timeout: 10_000 })
    const firstRead = lastRead(0, 'recent_created', switchedAt)
    assert.deepEqual({ offset: firstRead?.offset, limit: firstRead?.limit, sort: firstRead?.sort },
      { offset: 0, limit: 50, sort: 'recent_created' }, `最近创建首屏请求不符：${JSON.stringify(firstRead)}`)
    assert.equal(firstRead?.cursor, null, '最近创建首屏不应带游标（新一轮）')
    const cursorMode = firstResponse.nextCursor !== undefined
    if (cursorMode) assert.ok(firstResponse.nextCursor, '最近创建首屏应返回可续读 nextCursor')
    let order = await cardIds()
    assert.deepEqual(order, firstResponse.noteIds, '最近创建首屏行序应与服务端响应完全一致')
    let position = jiaPosition(order)
    assert.ok(position.jia2 >= 0 && position.jia3 > position.jia2,
      `最近创建首屏应先出现甲二、甲三：${JSON.stringify(position)}`)
    assert.equal(position.jia1, -1, '最近创建首屏不应出现甲一（应位于第二页）')
    assert.ok((await cardText(page, NOTES.jia2.noteId)).includes('编辑时间未知'),
      '切换排序后甲二仍应显示编辑时间未知')

    const moreClickedAt = Date.now()
    await page.getByRole('button', { name: '加载更多笔记' }).click()
    await page.locator(`article[data-note-id="${NOTES.jia1.noteId}"]`).waitFor({ state: 'visible', timeout: 25_000 })
    const secondExpected = cursorMode
      ? { offset: 0, cursor: firstResponse.nextCursor }
      : { offset: 50, cursor: null }
    const secondResponse = await waitForListResponse('recent_created', secondExpected, moreClickedAt)
    await waitForRows([...firstResponse.noteIds, ...secondResponse.noteIds])
    const secondRead = lastRead(secondExpected.offset, 'recent_created', moreClickedAt,
      cursorMode ? firstResponse.nextCursor : null)
    assert.deepEqual({ offset: secondRead?.offset, limit: secondRead?.limit, sort: secondRead?.sort },
      { offset: secondExpected.offset, limit: 50, sort: 'recent_created' },
      `最近创建续页请求不符：${JSON.stringify(secondRead)}`)
    if (cursorMode) {
      assert.equal(secondRead?.cursor, firstResponse.nextCursor,
        '最近创建续页必须回显首屏返回的同一轮游标')
    }
    order = await cardIds()
    assert.deepEqual(order, [...firstResponse.noteIds, ...secondResponse.noteIds],
      '最近创建续页后行序应与两页服务端响应拼接完全一致')
    position = jiaPosition(order)
    assert.ok(position.jia2 >= 0 && position.jia3 > position.jia2 && position.jia1 > position.jia3,
      `最近创建顺序应为甲二、甲三、甲一：${JSON.stringify(position)}`)
    assert.equal(new Set(order).size, order.length, '续页后不应重复笔记')
    await page.screenshot({ path: resolve(out, '05-e139-created-second-page.png'), fullPage: true })
    return { position, loaded: order.length, requests: [firstRead, secondRead],
      responseNoteIds: firstResponse.noteIds.length + secondResponse.noteIds.length }
  })

  await run('重开列表：默认最近编辑顺序与甲二未知编辑保持不变', async () => {
    const reopenedAt = Date.now()
    const reopened = await newContext(jia.token)
    try {
      await reopened.goto(`${base}/native-notes`, { waitUntil: 'domcontentloaded' })
      await reopened.locator(`article[data-note-id="${NOTES.jia1.noteId}"]`).waitFor({ state: 'visible', timeout: 25_000 })
      const deadline = Date.now() + 25_000
      let response
      while (Date.now() < deadline && !response) {
        response = report.listResponses
          .filter((item) => item.sort === 'recent_edited' && item.offset === 0
            && item.atMillis >= reopenedAt)
          .at(-1)
        if (!response) await new Promise((done) => setTimeout(done, 100))
      }
      assert.ok(response, '重开后应有真实最近编辑首屏响应')
      await reopened.waitForFunction((ids) => {
        const rows = [...document.querySelectorAll('article[data-note-id]')]
          .map((node) => node.getAttribute('data-note-id'))
        return ids.every((id, index) => rows[index] === id)
      }, response.noteIds, { timeout: 25_000 })
      let order = await reopened.$$eval('article[data-note-id]', (nodes) =>
        nodes.map((node) => node.getAttribute('data-note-id')))
      assert.deepEqual(order, response.noteIds, '重开后首屏行序应与服务端响应完全一致')
      assert.ok(order.indexOf(NOTES.jia2.noteId) > order.indexOf(NOTES.jia1.noteId),
        '重开后最近编辑首屏仍应是甲一在甲二前')
      assert.equal(order.indexOf(NOTES.jia3.noteId), -1, '重开后甲三仍应位于第二页')
      const jia2Card = (await reopened
        .locator(`article[data-note-id="${NOTES.jia2.noteId}"]`).innerText()).replace(/\s+/g, ' ')
      assert.ok(jia2Card.includes('编辑时间未知'), `重开后甲二仍应显示编辑时间未知：${jia2Card}`)
      await reopened.getByRole('button', { name: `展开 ${NOTES.jia2.title} 的处理详情` }).click()
      const expanded = (await reopened
        .locator(`article[data-note-id="${NOTES.jia2.noteId}"]`).innerText()).replace(/\s+/g, ' ')
      assert.ok(expanded.includes('编辑时间未知'), `重开展开后仍应显示编辑时间未知：${expanded}`)

      await reopened.getByRole('button', { name: '加载更多笔记' }).click()
      await reopened.locator(`article[data-note-id="${NOTES.jia3.noteId}"]`).waitFor({ state: 'visible', timeout: 25_000 })
      order = await reopened.$$eval('article[data-note-id]', (nodes) =>
        nodes.map((node) => node.getAttribute('data-note-id')))
      assert.ok(order.indexOf(NOTES.jia1.noteId) < order.indexOf(NOTES.jia2.noteId)
        && order.indexOf(NOTES.jia2.noteId) < order.indexOf(NOTES.jia3.noteId),
        '重开并续页后最近编辑顺序仍应为甲一、甲二、甲三')
      await reopened.screenshot({ path: resolve(out, '06-e139-reopened.png'), fullPage: true })
      return { order: jiaPosition(order), jia2Card: jia2Card.slice(0, 300),
        responseNoteIds: response.noteIds.length }
    } finally {
      await reopened.context().close()
    }
  })

  await run('切换「最近创建」：两种排序行序相反，双时间保持可见', async () => {
    // 前面的 e139 步骤停在最近创建第二页；先切回最近编辑再核对对照两篇。
    await page.getByRole('tablist', { name: '笔记排序' }).getByText('最近编辑', { exact: true }).click()
    await page.waitForFunction(() => document.body.innerText.includes('最近编辑在前'), undefined,
      { timeout: 10_000 })
    await page.waitForFunction(({ older, newer }) => {
      const ids = [...document.querySelectorAll('article[data-note-id]')]
        .map((node) => node.getAttribute('data-note-id'))
      return ids.indexOf(older) >= 0 && ids.indexOf(older) < ids.indexOf(newer)
    }, { older: NOTES.olderLongEdit.noteId, newer: NOTES.newerShortEdit.noteId }, { timeout: 25_000 })
    await page.locator(`article[data-note-id="${NOTES.olderLongEdit.noteId}"]`).waitFor({ state: 'visible', timeout: 25_000 })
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
    await page.waitForFunction(({ older, newer }) => {
      const ids = [...document.querySelectorAll('article[data-note-id]')]
        .map((node) => node.getAttribute('data-note-id'))
      return ids.indexOf(newer) >= 0 && ids.indexOf(newer) < ids.indexOf(older)
    }, { older: NOTES.olderLongEdit.noteId, newer: NOTES.newerShortEdit.noteId }, { timeout: 25_000 })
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
  }, { fatal: false })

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
  }, { fatal: false })

  await run('甲列表看不到乙的私有笔记', async () => {
    const texts = await page.$$eval('article[data-note-id]', (nodes) => nodes.map((node) => node.textContent))
    assert.ok(!texts.some((text) => text?.includes(NOTES.private.title)), '甲列表出现乙私有笔记')
    return { cards: texts.length }
  }, { fatal: false })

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
    const materialCard = cards.find((card) => card.href?.includes(NOTES.material.noteId))
    assert.ok(materialCard, '材料篇应命中')
    assert.ok(materialCard.text?.includes('命中：总结'), `材料篇应标来源总结：${materialCard.text}`)
    assert.ok(materialCard.text?.includes('命中：概览') && materialCard.text?.includes('命中：标签'),
      `同一篇的派生来源应分别列出：${materialCard.text}`)
    assert.ok(!cards.some((card) => card.href?.includes(NOTES.private.noteId)), '甲搜索出现乙私有笔记')
    await search.screenshot({ path: resolve(out, '04-search-results.png'), fullPage: true })
    return { cards }
  })

  await run('从结果打开正确笔记，最终高亮可见，返回后保留查询与已载入结果', async () => {
    await search.getByRole('link', { name: new RegExp(NOTES.body.title) }).click()
    await search.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    const banner = search.locator('div[role="status"]').filter({ hasText: '来自全文搜索' })
    await banner.first().waitFor({ state: 'visible', timeout: 25_000 })
    const opened = new URL(search.url())
    assert.equal(opened.searchParams.get('note'), NOTES.body.noteId, '打开的笔记身份不符')
    assert.equal(opened.searchParams.get('q'), '梯度', '打开后应保留查询')
    assert.equal(opened.searchParams.get('field'), 'body', '应带命中字段')
    assert.equal(opened.searchParams.get('index'), '1', '应带命中块号')
    // 最终状态必须是「已定位」，不能一直停在「正在核对命中位置…」。
    const notice = search.getByRole('status', { name: '全文搜索定位' })
    await search.waitForFunction(() => {
      const node = document.querySelector('[data-search-target-status]')
      return node?.getAttribute('data-search-target-status') === 'found'
    }, undefined, { timeout: 25_000 })
    const bannerText = await banner.first().innerText()
    assert.ok(bannerText.includes('已在当前页面'), `来源横幅应显示已定位：${bannerText}`)
    assert.ok((await notice.innerText()).includes('已定位到命中位置'), '编辑器应显示最终定位状态')
    const hitBlock = search.locator('[data-search-hit="body"]')
    await hitBlock.first().waitFor({ state: 'visible', timeout: 10_000 })
    const marked = await search.$$eval('[data-search-highlight="excerpt"] mark',
      (nodes) => nodes.map((node) => node.textContent))
    assert.ok(marked.includes('梯度'), `可见高亮应标出查询词：${JSON.stringify(marked)}`)
    const selection = await search.getByLabel('正文块 1').evaluate((element) => ({
      start: element.selectionStart,
      end: element.selectionEnd,
      text: element.value.slice(element.selectionStart, element.selectionEnd),
    }))
    assert.equal(selection.text, '梯度', `选中范围应为查询词：${JSON.stringify(selection)}`)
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
    const restored = await search.$eval(
      `a[data-search-result="note|${NOTES.body.noteId}|"]`,
      (node) => ({ current: node.getAttribute('aria-current'), returned: node.getAttribute('data-search-returned') }),
    )
    assert.equal(restored.current, 'true', '返回后应重新标出刚打开的命中')
    assert.equal(restored.returned, 'true', '返回后命中行应有可见标记')
    await search.screenshot({ path: resolve(out, '06-search-returned.png'), fullPage: true })
    return { bannerText, returnedUrl: search.url(), kept, selection, marked, restored }
  })

  await run('总结命中：直达当前版本总结并高亮，返回保留非默认排序/匹配', async () => {
    // 本轮显式使用非默认排序和匹配方式，验证返回后关键词、范围、排序、匹配方式都不丢。
    await search.goto(`${base}/search?q=${encodeURIComponent('梯度')}&scope=note&sort=recent_created&match=any`,
      { waitUntil: 'domcontentloaded' })
    const materialLink = search.locator(`a[href*="${NOTES.material.noteId}"]`).first()
    await materialLink.waitFor({ state: 'visible', timeout: 25_000 })
    const href = new URL(await materialLink.getAttribute('href'), base)
    // 正文不含查询词，首选来源应落到总结。
    assert.equal(href.searchParams.get('field'), 'summary', `派生来源应取总结：${href.search}`)
    assert.equal(href.searchParams.get('index'), null, '总结来源没有块号')
    assert.equal(href.searchParams.get('sort'), 'recent_created', '链接应保留非默认排序')
    assert.equal(href.searchParams.get('match'), 'any', '链接应保留非默认匹配方式')

    // 浏览器所读内容必须与本轮搜索实际报告的来源一致：同样读当前版本 note.summary。
    const materialCurrent = await api(
      'GET',
      `/api/v1/native-notes/${NOTES.material.noteId}/current`,
      { token: jia.token },
    )
    assert.equal(materialCurrent.status, 200, '当前版本应可读回')
    const materialNote = JSON.parse(dataOf(materialCurrent.body).inputJson).note
    assert.ok(materialNote.summary.includes('梯度'), '当前版本总结应含查询词')

    await materialLink.click()
    await search.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    await search.waitForFunction(() => {
      const node = document.querySelector('[data-search-target-status]')
      return node?.getAttribute('data-search-target-status') === 'found'
    }, undefined, { timeout: 25_000 })
    const summaryPanel = search.getByLabel('搜索命中的总结')
    await summaryPanel.waitFor({ state: 'visible', timeout: 10_000 })
    const summaryText = await summaryPanel.innerText()
    assert.ok(summaryText.includes(materialNote.summary),
      `页面应展示当前版本总结原文：${summaryText}`)
    const mark = summaryPanel.locator('mark').filter({ hasText: /^梯度$/ })
    await mark.waitFor({ state: 'visible', timeout: 10_000 })
    const marked = await summaryPanel.locator('mark:visible').allTextContents()
    assert.deepEqual(marked, ['梯度'], '总结来源面板应只高亮命中词')
    assert.equal(await search.locator('[data-search-hit="body"]').count(), 0,
      '总结命中不得伪造成正文命中')
    assert.equal(await search.locator('[data-search-derived="summary"]').count(), 1,
      '应只展示一个总结来源面板')
    const noticeText = await search.getByRole('status', { name: '全文搜索定位' }).innerText()
    assert.ok(noticeText.includes('已定位到命中位置'), `编辑器应显示最终定位：${noticeText}`)
    await search.screenshot({ path: resolve(out, '12-summary-hit.png'), fullPage: true })

    await search.getByRole('link', { name: '返回搜索结果' }).click()
    await search.waitForURL(/\/search\?/, { timeout: 25_000 })
    const returned = new URL(search.url())
    assert.equal(returned.searchParams.get('q'), '梯度', '返回后应保留关键词')
    assert.equal(returned.searchParams.get('scope'), 'note', '返回后应保留范围')
    assert.equal(returned.searchParams.get('sort'), 'recent_created', '返回后应保留非默认排序')
    assert.equal(returned.searchParams.get('match'), 'any', '返回后应保留非默认匹配方式')
    await search.waitForFunction(({ materialId, bodyId }) => {
      const hrefs = [...document.querySelectorAll('a[href*="/native-notes?note="]')]
        .map((node) => node.getAttribute('href') ?? '')
      return hrefs.some((item) => item.includes(materialId))
        && hrefs.some((item) => item.includes(bodyId))
    }, { materialId: NOTES.material.noteId, bodyId: NOTES.body.noteId }, { timeout: 25_000 })
    const returnedRow = await search.$eval(
      `a[data-search-result="note|${NOTES.material.noteId}|"]`,
      (node) => ({ current: node.getAttribute('aria-current'), returned: node.getAttribute('data-search-returned') }),
    )
    assert.equal(returnedRow.current, 'true', '返回后应重新标出总结命中行')
    assert.equal(returnedRow.returned, 'true', '返回后总结命中行应有可见标记')
    await search.screenshot({ path: resolve(out, '12b-summary-returned.png'), fullPage: true })
    const returnedUrl = search.url()

    // 找不到来源时保留既有提示：当前版本没有该总结时不能伪造高亮。
    await search.goto(`${base}/native-notes?note=${NOTES.body.noteId}`
      + `&q=${encodeURIComponent('梯度')}&scope=note&match=all&field=summary`,
    { waitUntil: 'domcontentloaded' })
    await search.waitForFunction(() => {
      const node = document.querySelector('[data-search-target-status]')
      return node?.getAttribute('data-search-target-status') === 'missing'
    }, undefined, { timeout: 25_000 })
    const missingText = await search.getByRole('status', { name: '全文搜索定位' }).innerText()
    assert.ok(missingText.includes('当前内容未找到该搜索词'), `无来源时应保留现有提示：${missingText}`)
    assert.equal(await search.locator('[data-search-derived]').count(), 0, '无来源时不得展示总结面板')
    await search.screenshot({ path: resolve(out, '12c-summary-missing.png'), fullPage: true })

    return {
      href: `${href.pathname}${href.search}`,
      noticeText,
      missingText,
      summary: materialNote.summary,
      marked,
      returnedUrl,
      returnedRow,
    }
  })

  await run('正文命中按稳定块 ID 定位到第 2 块', async () => {
    await search.goto(`${base}/search?q=${encodeURIComponent('学习率')}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    const link = search.locator(`a[href*="${NOTES.multiBlock.noteId}"]`).first()
    await link.waitFor({ state: 'visible', timeout: 25_000 })
    const href = new URL(await link.getAttribute('href'), base)
    assert.equal(href.searchParams.get('field'), 'body', '正文命中应标正文')
    assert.equal(href.searchParams.get('index'), '2', `应带第 2 块：${href.search}`)
    await link.click()
    await search.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    await search.waitForFunction(() => {
      const node = document.querySelector('[data-search-target-status]')
      return node?.getAttribute('data-search-target-status') === 'found'
    }, undefined, { timeout: 25_000 })
    const hitCount = await search.locator('[data-search-hit="body"]').count()
    assert.equal(hitCount, 1, `只应高亮一个块：${hitCount}`)
    const block2 = search.getByLabel('正文块 2')
    const block2Text = await block2.inputValue()
    assert.ok(block2Text.includes('第二块写学习率调度'), `应高亮第 2 块：${block2Text}`)
    const selection = await block2.evaluate((element) => ({
      start: element.selectionStart,
      end: element.selectionEnd,
      text: element.value.slice(element.selectionStart, element.selectionEnd),
    }))
    assert.equal(selection.text, '学习率', `第 2 块应选中查询词：${JSON.stringify(selection)}`)
    await search.screenshot({ path: resolve(out, '13-second-block.png'), fullPage: true })
    await search.getByRole('link', { name: '返回搜索结果' }).click()
    await search.waitForURL(/\/search\?/, { timeout: 25_000 })
    return { href: `${href.pathname}${href.search}`, hitCount, block2Text, selection }
  })

  const failPageTwo = { enabled: true, hits: 0, totalCount: NOTES.paging.length }
  const paging = await newContext(jia.token, { failPageTwo })
  await run('第 2 页失败：保留已载入结果与计数，原位重试后不重复不遗漏', async () => {
    const query = '分页词'
    const firstResponse = await searchPageResponse(paging, query, 1, () =>
      paging.goto(`${base}/search?q=${encodeURIComponent(query)}&scope=note`, { waitUntil: 'domcontentloaded' }))
    assert.equal(firstResponse.status(), 200)
    const { resultSetRevision } = dataOf(await firstResponse.json())
    assert.match(resultSetRevision, /^[a-f0-9]{64}$/)
    // 相关性排序下不假定某一篇落在首页，直接等真实计数「已加载 20 / 22 条」。
    await paging.getByText(/已加载 20 \/ 22 条/).waitFor({ state: 'visible', timeout: 30_000 })
    const firstPage = await paging.$$eval('a[href*="/native-notes?note="]', (nodes) => nodes.length)
    assert.equal(firstPage, 20, `首页应为 20 条：${firstPage}`)

    const failed = await searchPageResponse(paging, query, 2, () =>
      paging.getByRole('button', { name: '加载更多搜索结果' }).click())
    assert.equal(new URL(failed.url()).searchParams.get('resultSetRevision'), resultSetRevision)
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
    const recovered = await searchPageResponse(paging, query, 2, () =>
      paging.getByRole('button', { name: '重试该领域' }).click())
    assert.equal(new URL(recovered.url()).searchParams.get('resultSetRevision'), resultSetRevision)
    assert.equal(recovered.status(), 200)
    assert.equal(dataOf(await recovered.json()).resultSetRevision, resultSetRevision)
    await paging.getByText(/已加载 22 \/ 22 条/).waitFor({ state: 'visible', timeout: 30_000 })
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
    return { firstPage, retained, after: hrefs.length, unique: unique.size, scrollBefore, resultSetRevision }
  })

  const returns = await newContext(jia.token)
  await run('从后页打开：返回恢复已加载页、非零浏览位置，并可继续翻页', async () => {
    await returns.goto(`${base}/search?q=${encodeURIComponent('返回词')}&scope=note`,
      { waitUntil: 'domcontentloaded' })
    await returns.getByText(/已加载 20 \/ 45 条/).waitFor({ state: 'visible', timeout: 30_000 })
    await returns.getByRole('button', { name: '加载更多搜索结果' }).click()
    await returns.getByText(/已加载 40 \/ 45 条/).waitFor({ state: 'visible', timeout: 30_000 })
    assert.equal(new URL(returns.url()).searchParams.get('page'), '2', '加载后页后 URL 应记录第 2 页')

    const scroller = returns.locator('[data-search-results-scroller]')
    await scroller.evaluate((node) => {
      node.scrollTop = node.scrollHeight
    })

    // 相关性排序下第 2 页的具体顺序不固定，从已加载的第 2 页里动态取末尾一条，
    // 既保证「从后页打开」，也与滚动到容器底部后的可见结果一致。
    const loadedHrefs = await returns.$$eval('a[data-search-result^="note|"]',
      (nodes) => nodes.map((node) => node.getAttribute('href') ?? ''))
    assert.equal(loadedHrefs.length, 40, `加载两页后应有 40 条：${loadedHrefs.length}`)
    const targetNoteId = new URL(loadedHrefs.at(-1), base).searchParams.get('note')
    const target = NOTES.returnPaging.find((item) => item.noteId === targetNoteId)
    assert.ok(target, `第 2 页目标笔记应来自返回样本：${targetNoteId}`)
    const targetTitle = target.title
    const targetLink = returns.getByRole('link', { name: new RegExp(targetTitle) })
    // 让浏览器先把目标滚进视口，再量点击瞬间的位置，避免点击自动滚动干扰对照。
    await targetLink.scrollIntoViewIfNeeded()
    const scrollBefore = await scroller.evaluate((node) => node.scrollTop)
    assert.ok(scrollBefore > 0, `点击前必须是非零浏览位置：${scrollBefore}`)
    await targetLink.click()
    await returns.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    const opened = new URL(returns.url())
    assert.equal(opened.searchParams.get('note'), target.noteId, '应打开点击的那一篇')
    assert.equal(opened.searchParams.get('page'), '2', '打开后应保留已加载到第 2 页')
    await returns.waitForFunction(() => {
      const node = document.querySelector('[data-search-target-status]')
      return node?.getAttribute('data-search-target-status') === 'found'
    }, undefined, { timeout: 25_000 })
    const marked = await returns.$$eval('[data-search-highlight="excerpt"] mark',
      (nodes) => nodes.map((node) => node.textContent))
    assert.ok(marked.includes('返回词'), `从后页打开也应最终高亮查询词：${JSON.stringify(marked)}`)

    await returns.getByRole('link', { name: '返回搜索结果' }).click()
    await returns.waitForURL(/\/search\?/, { timeout: 25_000 })
    await returns.getByText(/已加载 40 \/ 45 条/).waitFor({ state: 'visible', timeout: 30_000 })
    const returned = new URL(returns.url())
    assert.equal(returned.searchParams.get('q'), '返回词', '返回后应保留查询')
    assert.equal(returned.searchParams.get('scope'), 'note', '返回后应保留范围')
    assert.equal(returned.searchParams.get('page'), '2', '返回后应保留已加载的第 2 页')
    assert.equal(await returns.getByLabel('全局搜索关键词').inputValue(), '返回词', '返回后输入框应保留查询词')
    await returns.waitForFunction((before) => {
      const node = document.querySelector('[data-search-results-scroller]')
      return node && Math.abs(node.scrollTop - before) <= 80
    }, scrollBefore, { timeout: 10_000 })
    const scrollAfter = await scroller.evaluate((node) => node.scrollTop)
    assert.ok(scrollAfter > 0, `返回后浏览位置应为非零：${scrollAfter}`)
    const anchor = returns.locator(`a[data-search-result="note|${target.noteId}|"]`)
    assert.equal(await anchor.getAttribute('aria-current'), 'true', '返回后应重新标出点击的命中')
    await returns.screenshot({ path: resolve(out, '14-returned-page2-position.png'), fullPage: true })

    await returns.getByRole('button', { name: '加载更多搜索结果' }).click()
    await returns.getByText(/已加载 45 \/ 45 条/).waitFor({ state: 'visible', timeout: 30_000 })
    const hrefs = await returns.$$eval('a[href*="/native-notes?note="]',
      (nodes) => nodes.map((node) => node.getAttribute('href') ?? ''))
    assert.equal(hrefs.length, 45, `返回后应能继续翻到 45 条：${hrefs.length}`)
    assert.equal(new Set(hrefs).size, 45, '继续翻页不应重复')
    assert.equal(new URL(returns.url()).searchParams.get('page'), '3', '继续翻页后 URL 应记录第 3 页')
    report.returnPath = {
      noteId: target.noteId,
      scrollBefore,
      scrollAfter,
      loadedAfterReturn: 40,
      loadedAfterContinue: hrefs.length,
      pageAfterReturn: '2',
      pageAfterContinue: '3',
      marked,
    }
    await returns.screenshot({ path: resolve(out, '15-continued-page3.png'), fullPage: true })
    return report.returnPath
  })

  await run('持久化读回：来源位置、当前版本块身份与跨页稳定 ID', async () => {
    const multi = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent('学习率')}&scope=note&page=1&pageSize=20`,
      { token: jia.token },
    )
    const multiItem = (dataOf(multi.body)?.items ?? []).find((item) => item.id === NOTES.multiBlock.noteId)
    assert.ok(multiItem, `搜索应命中第 2 块笔记：${JSON.stringify(multi.body)?.slice(0, 200)}`)
    assert.deepEqual(
      (multiItem.fieldLocations ?? []).map((location) => [location.field, location.index ?? null]),
      [['body', 2]],
      `搜索来源应为正文第 2 块：${JSON.stringify(multiItem.fieldLocations)}`,
    )
    const current = await api('GET', `/api/v1/native-notes/${NOTES.multiBlock.noteId}/current`,
      { token: jia.token })
    const currentBody = dataOf(current.body)
    const currentNote = JSON.parse(currentBody.inputJson).note
    assert.equal(currentNote.blocks[1].id, NOTES.multiBlock.block2, '第 2 块稳定 ID 应可读回')
    assert.ok(currentNote.blocks[1].text.includes('学习率'), '读回第 2 块应含查询词')
    assert.ok(!currentNote.blocks[0].text.includes('学习率'), '第 1 块不应含查询词')
    // 契约上限 limit=50，目标笔记在填充样本之后：按服务端分页逐页找，别用超界 limit 直接拿 400。
    let listRow
    for (let offset = 0; !listRow; offset += 50) {
      const list = await api('GET', `/api/v1/native-notes?offset=${offset}&limit=50&sort=recent_edited`,
        { token: jia.token })
      assert.equal(list.status, 200, `列表读回失败：${JSON.stringify(list.body)}`)
      const page = dataOf(list.body)
      listRow = (page?.items ?? []).find((item) => item.noteId === NOTES.multiBlock.noteId)
      if (!listRow && (page?.items ?? []).length === 0) break
      if (!listRow && offset + (page?.items ?? []).length >= (page?.total ?? 0)) break
    }
    assert.equal(listRow?.currentVersionId, currentBody.upload.versionId, '列表与当前版本应指向同一版')

    const derived = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent('梯度')}&scope=note&page=1&pageSize=20`,
      { token: jia.token },
    )
    const derivedItem = (dataOf(derived.body)?.items ?? []).find((item) => item.id === NOTES.material.noteId)
    assert.ok(derivedItem, '同词两篇应同时命中正文篇与派生来源篇')
    assert.deepEqual(
      (derivedItem.fieldLocations ?? []).map((location) => location.field),
      ['summary', 'overview', 'tags'],
      `派生来源篇只应命中整理产物：${JSON.stringify(derivedItem.fieldLocations)}`,
    )
    const materialCurrent = await api('GET', `/api/v1/native-notes/${NOTES.material.noteId}/current`,
      { token: jia.token })
    const materialNote = JSON.parse(dataOf(materialCurrent.body).inputJson).note
    assert.ok((materialNote.blocks ?? []).every((block) => !block.text?.includes('梯度')),
      '派生来源篇正文不得含查询词，否则来源隔离不成立')
    assert.ok(materialNote.summary.includes('梯度'), '派生来源篇总结应含查询词')

    const all = []
    for (let pageNo = 1; pageNo <= 3; pageNo += 1) {
      const page = await api(
        'GET',
        `/api/v1/search?q=${encodeURIComponent('返回词')}&scope=note&page=${pageNo}&pageSize=20`,
        { token: jia.token },
      )
      all.push(...(dataOf(page.body)?.items ?? []))
    }
    assert.equal(all.length, 45, `三页应读回 45 条：${all.length}`)
    assert.equal(new Set(all.map((item) => item.id)).size, 45, '跨页读回不应重复')
    assert.ok(all.every((item) => typeof item.sortKey === 'string' && item.sortKey.length > 0),
      '每条结果都应带稳定排序键')
    report.persistence = {
      multiBlock: {
        noteId: NOTES.multiBlock.noteId,
        blockId: NOTES.multiBlock.block2,
        fieldLocations: multiItem.fieldLocations,
        currentVersionId: currentBody.upload.versionId,
      },
      derivedSource: {
        noteId: NOTES.material.noteId,
        fieldLocations: derivedItem.fieldLocations,
      },
      pagedSearch: {
        query: '返回词',
        total: all.length,
        unique: new Set(all.map((item) => item.id)).size,
        firstSortKey: all[0]?.sortKey ?? null,
        lastSortKey: all.at(-1)?.sortKey ?? null,
      },
    }
    return report.persistence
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

  const yi = await newContext(yiToken)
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

  await run('列表续页与刷新失败：保留原卡、原位并按原游标恢复', () =>
    verifyListRecovery(jia.token, NOTES), { fatal: false })
  await verifyA10FirstReadTimeoutAndRefreshRetention(jia.token)
  await run('真实转写段落：匹配当前版本与分片身份，可见高亮，返回后继续搜索', () =>
    verifyTranscriptLocation(page, jia.token), { fatal: false })
  await run('搜索页间增加命中：保留原结果与关联编号，重开后按新顺序完整续读', () =>
    verifySearchRecovery(jia.token, NOTES.paging), { fatal: false })
  await run('六类内容范围：逐项点击、真实 noteFields、只高亮实际命中并返回原位', () =>
    verifyFieldScopes(jia.token), { fatal: false })
  await run('窄屏范围筛选：范围与命中可见、可点击并保持查询', () =>
    verifyNarrowViewport(jia.token), { fatal: false })
  await run('材料来源：materialOnly 照片与手写 exact 卡位、正文原样和原字节', () =>
    verifyMaterialSources(jia.token), { fatal: false })
  await run('断网缓存与待同步：本机缓存、草稿覆盖、回网保存前后来源更新', () =>
    verifyOfflineAndPending(jia.token), { fatal: false })
  await run('在线/离线编辑时钟一致：未知编辑按创建时间，上传时间不伪造编辑', () =>
    verifyOfflineEditClocks(jia.token), { fatal: false })
  await run('账号与服务器缓存隔离：切换后不得读取原身份缓存', () =>
    verifyCacheIsolation(jia.token, yiToken), { fatal: false })
  await run('有效内容更新：仍匹配刷新高亮，替换/删除提示并保持阅读上下文', () =>
    verifyReadingContinuity(jia.token), { fatal: false })
  await run('客户端失败诊断：网络回退与解析失败先落持久记录，刷新后可按编号回查', () =>
    verifyClientDiagnostics(jia.token, yiToken), { fatal: false })
  await run('两个真实浏览器上下文：另一会话替换/删除/排序后自动更新并恢复返回焦点', () =>
    verifyLiveRefresh(jia.token), { fatal: false })
  await run('录音状态：累计时长、无录音、读取失败回执与未证时钟缺口', () =>
    verifyRecordingSummary(jia.token), { fatal: false })
  /* ── 待确认来源：真实 resolve-conflict 与真实 409 ─────────────────── */

  const conflict = {
    noteId: randomUUID(),
    title: `乙·冲突确认 ${tag}`,
    terms: {
      current: `云端保留词${tag}`,
      first: `候选甲词${tag}`,
      second: `候选乙词${tag}`,
    },
    versions: {},
  }
  const conflictCreated = utc(2026, 6, 1)
  const conflictBlock = randomUUID()

  await run('冲突夹具：云端当前版与两个历史父版候选（独立于既有列表断言）', async () => {
    conflict.versions.base = await uploadNote(yiToken, {
      noteId: conflict.noteId, title: conflict.title,
      blocks: [{ id: conflictBlock, kind: 'markdown', text: '冲突基础版，不含检索词。' }],
      createdAtMillis: conflictCreated, updatedAtMillis: conflictCreated,
      rootMillis: conflictCreated, revision: 1,
    })
    conflict.versions.current = await uploadNote(yiToken, {
      noteId: conflict.noteId, title: conflict.title,
      blocks: [{ id: conflictBlock, kind: 'markdown',
        text: `云端当前内容：${conflict.terms.current}。` }],
      createdAtMillis: conflictCreated, updatedAtMillis: conflictCreated + 3_600_000,
      rootMillis: conflictCreated + 3_600_000,
      revision: 2, baseVersionId: conflict.versions.base,
    })
    conflict.versions.first = await uploadNote(yiToken, {
      noteId: conflict.noteId, title: conflict.title,
      blocks: [{ id: conflictBlock, kind: 'markdown',
        text: `第一份待确认内容：${conflict.terms.first}。` }],
      createdAtMillis: conflictCreated, updatedAtMillis: conflictCreated + 7_200_000,
      rootMillis: conflictCreated + 7_200_000,
      revision: 3, baseVersionId: conflict.versions.base,
    })
    conflict.versions.second = await uploadNote(yiToken, {
      noteId: conflict.noteId, title: conflict.title,
      blocks: [{ id: conflictBlock, kind: 'markdown',
        text: `第二份待确认内容：${conflict.terms.second}。${'候选乙完整材料'.repeat(40)}`
          + `复制全文尾部${tag}。` }],
      createdAtMillis: conflictCreated, updatedAtMillis: conflictCreated + 10_800_000,
      rootMillis: conflictCreated + 10_800_000,
      revision: 4, baseVersionId: conflict.versions.base,
    })

    const versionsRead = await api(
      'GET',
      `/api/v1/native-notes/${conflict.noteId}/versions`,
      { token: yiToken },
    )
    assert.equal(versionsRead.status, 200, `冲突版本读回失败：${versionsRead.status}`)
    const rows = dataOf(versionsRead.body)
    assert.ok(Array.isArray(rows), `版本列表形状不符：${JSON.stringify(rows)?.slice(0, 200)}`)
    const byVersion = new Map(rows.map((row) => [row.versionId, row]))
    assert.equal(byVersion.get(conflict.versions.current)?.isCurrent, true, '云端当前版身份不符')
    for (const key of ['first', 'second']) {
      const row = byVersion.get(conflict.versions[key])
      assert.ok(row, `${key} 候选应可读回`)
      assert.equal(row.phase, 'Conflict', `${key} 候选应为待确认：${JSON.stringify(row)}`)
      assert.equal(row.hasConflict, true, `${key} 候选应带冲突标记`)
      assert.equal(row.isCurrent, false, `${key} 候选不得成为当前版`)
    }

    const searchFirst = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent(conflict.terms.first)}&scope=note&page=1&pageSize=20`,
      { token: yiToken },
    )
    assert.equal(searchFirst.status, 200, '待确认候选词搜索失败')
    const firstItem = (dataOf(searchFirst.body)?.items ?? []).find((item) => item.id === conflict.noteId)
    assert.ok(firstItem, `待确认候选词应命中合成篇：${JSON.stringify(searchFirst.body)?.slice(0, 300)}`)
    assert.equal(firstItem.hasConflict, true, '搜索命中应标记本篇含待确认候选')
    const firstLocation = (firstItem.fieldLocations ?? []).find((location) => location.field === 'body')
    assert.equal(firstLocation?.versionId, conflict.versions.first, '搜索来源应是第一份候选版本')
    assert.equal(firstLocation?.pending, true, '搜索来源应标记待确认')

    const bundlesBefore = {
      base: await bundleFor(yiToken, conflict.versions.base),
      current: await bundleFor(yiToken, conflict.versions.current),
      first: await bundleFor(yiToken, conflict.versions.first),
      second: await bundleFor(yiToken, conflict.versions.second),
    }
    for (const key of ['base', 'current', 'first', 'second']) {
      const evidence = bundlesBefore[key]
      assert.equal(evidence.versionId, conflict.versions[key], `${key} 包内版本身份不符`)
      assert.equal(evidence.noteId, conflict.noteId, `${key} 包内笔记身份不符`)
      assert.equal(evidence.manifestVersionId, conflict.versions[key], `${key} 清单版本身份不符`)
      assert.ok(evidence.entryNames.includes('material-version.json'), `${key} 包缺材料版本`)
      assert.ok(evidence.entryNames.includes('materials.json'), `${key} 包缺材料清单`)
    }
    conflict.bundlesBefore = bundlesBefore

    report.conflictFixture = {
      noteId: conflict.noteId,
      title: conflict.title,
      terms: conflict.terms,
      versions: conflict.versions,
      bundlesBefore: Object.fromEntries(Object.entries(bundlesBefore)
        .map(([key, value]) => [key, {
          digest: value.digest,
          containerSha256: value.containerSha256,
          versionId: value.versionId,
          noteId: value.noteId,
          entryNames: value.entryNames,
        }])),
    }
    return report.conflictFixture
  })

  const pending = await newContext(yiToken, { clipboard: true })
  await run('待确认命中：从指定候选词进入比较面板，保留原搜索窗口', async () => {
    const query = conflict.terms.first
    const responsePromise = pending.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET' && url.pathname === '/api/v1/search'
        && url.searchParams.get('q') === query && response.status() === 200
    })
    await pending.goto(
      `${base}/search?q=${encodeURIComponent(query)}&scope=note&sort=recent_created&match=any`,
      { waitUntil: 'domcontentloaded' },
    )
    const response = await responsePromise
    const payload = await response.json()
    const item = (dataOf(payload)?.items ?? []).find((row) => row.id === conflict.noteId)
    assert.ok(item, `待确认词应命中合成篇：${JSON.stringify(payload)?.slice(0, 300)}`)
    assert.equal(item.hasConflict, true, '搜索响应应标记本篇含待确认候选')
    const location = (item.fieldLocations ?? []).find((row) => row.field === 'body')
    assert.equal(location?.versionId, conflict.versions.first, '搜索响应来源应是第一份候选')
    assert.equal(location?.pending, true, '搜索响应来源应标记待确认')

    const card = pending.locator(`a[data-search-result="note|${conflict.noteId}|"]`)
    await card.waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await card.getAttribute('data-search-result-pending'), 'true', '结果卡应标待确认来源')
    const cardText = (await card.innerText()).replace(/\s+/g, ' ')
    assert.ok(cardText.includes('待确认来源'), `结果卡应显示待确认来源：${cardText}`)
    const href = new URL(await card.getAttribute('href'), base)
    assert.equal(href.searchParams.get('sourceVersion'), conflict.versions.first, '链接应带候选版本身份')
    assert.equal(href.searchParams.get('sourcePending'), '1', '链接应带待确认身份')
    assert.equal(href.searchParams.get('field'), 'body', '链接应带命中字段')
    assert.equal(href.searchParams.get('sort'), 'recent_created', '链接应保留非默认排序')
    assert.equal(href.searchParams.get('match'), 'any', '链接应保留非默认匹配方式')

    const scroller = pending.locator('[data-search-results-scroller]')
    const scrollBefore = await scroller.evaluate((node) => node.scrollTop)
    await card.click()
    await pending.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    const opened = new URL(pending.url())
    assert.equal(opened.searchParams.get('note'), conflict.noteId, '打开的笔记身份不符')
    assert.equal(opened.searchParams.get('sourceVersion'), conflict.versions.first, '打开后应保留候选版本身份')
    assert.equal(opened.searchParams.get('sourcePending'), '1', '打开后应保留待确认身份')
    assert.equal(opened.searchParams.get('q'), query, '打开后应保留查询词')

    const panel = pending.locator('#note-conflict-panel')
    await panel.waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await panel.getAttribute('data-note-conflict-panel'), 'pending',
      '搜索命中待确认来源时应打开待确认比较面板')
    await panel.getByText('命中来自待确认版本', { exact: true }).waitFor({ state: 'visible' })
    const firstArticle = panel.locator('article').filter({ hasText: conflict.terms.first })
    const secondArticle = panel.locator('article').filter({ hasText: conflict.terms.second })
    const currentArticle = panel.locator('article').filter({ hasText: conflict.terms.current })
    await firstArticle.waitFor({ state: 'visible', timeout: 25_000 })
    await secondArticle.waitFor({ state: 'visible', timeout: 25_000 })
    await currentArticle.waitFor({ state: 'visible', timeout: 25_000 })
    const firstArticleText = (await firstArticle.innerText()).replace(/\s+/g, ' ')
    const secondArticleText = (await secondArticle.innerText()).replace(/\s+/g, ' ')
    const currentArticleText = (await currentArticle.innerText()).replace(/\s+/g, ' ')

    const firstDetail = await api(
      'GET',
      `/api/v1/native-notes/versions/${conflict.versions.first}`,
      { token: yiToken },
    )
    assert.equal(firstDetail.status, 200, '候选版本应可读回')
    const firstUpload = dataOf(firstDetail.body)
    const firstNote = JSON.parse(firstUpload.inputJson).note
    assert.equal(firstNote.id, conflict.noteId, '候选版本内笔记身份不符')
    assert.equal(firstUpload.upload.versionId, conflict.versions.first, '候选版本身份不符')
    assert.ok(firstNote.blocks.some((block) => block.text.includes(conflict.terms.first)),
      '候选版本正文应含独有词')
    assert.ok(firstArticleText.includes(firstNote.blocks[0].text.trim()),
      `面板候选摘要应来自该版本真实正文：${firstArticleText}`)
    assert.ok(secondArticleText.includes(conflict.terms.second), '另一候选内容应同时可核对')
    assert.ok(currentArticleText.includes(conflict.terms.current), '云端当前内容应同时可核对')

    const secondDetail = await api(
      'GET',
      `/api/v1/native-notes/versions/${conflict.versions.second}`,
      { token: yiToken },
    )
    assert.equal(secondDetail.status, 200, '长候选版本应可读回')
    const secondNote = JSON.parse(dataOf(secondDetail.body).inputJson).note
    const secondFullText = secondNote.blocks
      .filter((block) => block.kind === 'markdown')
      .map((block) => block.text)
      .join('\n\n')
    assert.ok(secondFullText.length > 180, '复制回归的候选正文必须超过 180 字摘要上限')
    await secondArticle.getByRole('button', { name: '复制全文' }).click()
    await secondArticle.getByRole('button', { name: '已复制' })
      .waitFor({ state: 'visible', timeout: 10_000 })
    const clipboardText = await pending.evaluate(() => navigator.clipboard.readText())
    assert.equal(clipboardText, secondFullText, '剪贴板必须得到完整候选正文而不是截断摘要')
    assert.ok(clipboardText.includes(`复制全文尾部${tag}`), '剪贴板不得丢失 180 字之后的内容')
    await pending.screenshot({ path: resolve(out, '16-pending-conflict-panel.png'), fullPage: true })

    report.conflictOpen = {
      noteId: conflict.noteId,
      firstVersionId: conflict.versions.first,
      secondVersionId: conflict.versions.second,
      currentVersionId: conflict.versions.current,
      searchHref: `${href.pathname}${href.search}`,
      openedHref: `${opened.pathname}${opened.search}`,
      scrollBefore,
      panelText: (await panel.innerText()).replace(/\s+/g, ' ').slice(0, 600),
      copiedCandidate: {
        versionId: conflict.versions.second,
        characters: clipboardText.length,
        containsTail: clipboardText.includes(`复制全文尾部${tag}`),
        matchesFullText: clipboardText === secondFullText,
      },
    }
    return report.conflictOpen
  })

  await run('确认云端：真实请求候选路径，成功只关闭指定候选', async () => {
    const panel = pending.locator('#note-conflict-panel')
    const firstArticle = panel.locator('article').filter({ hasText: conflict.terms.first })
    const secondArticle = panel.locator('article').filter({ hasText: conflict.terms.second })
    const confirm = firstArticle.getByRole('button', { name: '确认云端' })
    await confirm.waitFor({ state: 'visible', timeout: 25_000 })

    const requestPromise = pending.waitForRequest((request) => {
      const url = new URL(request.url())
      return request.method() === 'POST'
        && url.pathname === `/api/v1/native-notes/versions/${conflict.versions.first}/resolve-conflict`
    })
    const responsePromise = pending.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'POST'
        && url.pathname === `/api/v1/native-notes/versions/${conflict.versions.first}/resolve-conflict`
    })
    await confirm.click()
    const request = await requestPromise
    assert.deepEqual(request.postDataJSON(), { expectedCurrentVersionId: conflict.versions.current },
      '确认云端必须使用刚读取的云端当前版')
    const response = await responsePromise
    const responseBody = await response.json()
    assert.equal(response.status(), 200, `确认云端应成功：${JSON.stringify(responseBody)?.slice(0, 300)}`)
    const resolved = dataOf(responseBody)
    assert.equal(resolved.versionId, conflict.versions.first, '回执应是路径指定的候选版本')
    assert.equal(resolved.currentVersionId, conflict.versions.current, '回执应仍指向原云端当前版')
    assert.equal(resolved.isCurrent, false, '被确认的候选不得变成当前版')
    assert.equal(resolved.hasConflict, false, '被确认的候选应退出待确认')
    assert.equal(resolved.phase, 'Uploaded', '被确认候选应成为可读历史版本')

    await pending.getByText(/已确认云端；候选独有的兼容修改已合入新的当前版本/).first()
      .waitFor({ state: 'visible', timeout: 25_000 })
    await firstArticle.waitFor({ state: 'detached', timeout: 25_000 })
    await secondArticle.waitFor({ state: 'visible', timeout: 25_000 })
    assert.ok(await secondArticle.getByRole('button', { name: '确认云端' }).isVisible(),
      '另一候选仍应保留确认入口')

    const currentRead = await api(
      'GET',
      `/api/v1/native-notes/${conflict.noteId}/current`,
      { token: yiToken },
    )
    assert.equal(currentRead.status, 200, '当前版应可读回')
    assert.equal(dataOf(currentRead.body).upload.versionId, conflict.versions.current,
      '确认候选后云端当前版不得变化')

    const versionsRead = await api(
      'GET',
      `/api/v1/native-notes/${conflict.noteId}/versions`,
      { token: yiToken },
    )
    assert.equal(versionsRead.status, 200, '确认后版本列表应可读回')
    const afterRows = dataOf(versionsRead.body)
    const afterById = new Map(afterRows.map((row) => [row.versionId, row]))
    const resolvedRow = afterById.get(conflict.versions.first)
    assert.equal(resolvedRow.phase, 'Uploaded', '已确认候选应为 Uploaded')
    assert.equal(resolvedRow.hasConflict, false, '已确认候选不得仍有冲突标记')
    assert.equal(resolvedRow.isCurrent, false, '已确认候选不得成为当前版')
    const otherRow = afterById.get(conflict.versions.second)
    assert.equal(otherRow.phase, 'Conflict', '另一候选应仍待确认')
    assert.equal(otherRow.hasConflict, true, '另一候选应仍带冲突标记')

    const bundlesAfter = {
      first: await bundleFor(yiToken, conflict.versions.first),
      second: await bundleFor(yiToken, conflict.versions.second),
      current: await bundleFor(yiToken, conflict.versions.current),
    }
    for (const key of ['first', 'second']) {
      assert.equal(bundlesAfter[key].digest, conflict.bundlesBefore[key].digest,
        `${key} 候选原始包解压摘要不得变化`)
      assert.equal(bundlesAfter[key].versionId, conflict.versions[key], `${key} 候选原始包身份不得变化`)
    }
    assert.equal(bundlesAfter.current.digest, conflict.bundlesBefore.current.digest,
      '云端当前版原始包摘要不得变化')

    const firstSearch = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent(conflict.terms.first)}&scope=note&page=1&pageSize=20`,
      { token: yiToken },
    )
    assert.equal((dataOf(firstSearch.body)?.items ?? []).filter((item) => item.id === conflict.noteId).length, 0,
      '已确认候选独有词应退出检索')
    const secondSearch = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent(conflict.terms.second)}&scope=note&page=1&pageSize=20`,
      { token: yiToken },
    )
    const secondItem = (dataOf(secondSearch.body)?.items ?? []).find((item) => item.id === conflict.noteId)
    assert.equal(secondItem?.fieldLocations?.find((row) => row.field === 'body')?.versionId,
      conflict.versions.second, '另一候选仍应作为待确认来源命中')
    assert.equal(secondItem?.fieldLocations?.find((row) => row.field === 'body')?.pending, true,
      '另一候选命中仍应标记待确认')

    report.conflictResolve = {
      noteId: conflict.noteId,
      requestPath: new URL(request.url()).pathname,
      expectedCurrentVersionId: request.postDataJSON().expectedCurrentVersionId,
      status: response.status(),
      resolved: {
        versionId: resolved.versionId,
        currentVersionId: resolved.currentVersionId,
        isCurrent: resolved.isCurrent,
        hasConflict: resolved.hasConflict,
        phase: resolved.phase,
      },
      otherCandidate: {
        versionId: conflict.versions.second,
        phase: otherRow.phase,
        hasConflict: otherRow.hasConflict,
        locationPending: true,
      },
      bundleDigests: {
        first: { before: conflict.bundlesBefore.first.digest, after: bundlesAfter.first.digest },
        second: { before: conflict.bundlesBefore.second.digest, after: bundlesAfter.second.digest },
        current: { before: conflict.bundlesBefore.current.digest, after: bundlesAfter.current.digest },
      },
    }
    return report.conflictResolve
  })

  await run('返回搜索：已确认候选退出，另一候选与云端词仍命中各自来源', async () => {
    const query = conflict.terms.first
    const returnedResponse = pending.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET' && url.pathname === '/api/v1/search'
        && url.searchParams.get('q') === query && response.status() === 200
    })
    await pending.getByRole('link', { name: '返回搜索结果' }).click()
    await pending.waitForURL(/\/search\?/, { timeout: 25_000 })
    const returnedPayload = await (await returnedResponse).json()
    await pending.getByText('没有找到匹配内容', { exact: true }).waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal((dataOf(returnedPayload)?.items ?? []).filter((item) => item.id === conflict.noteId).length, 0,
      '返回搜索后已确认候选独有词应无结果')
    assert.equal(await pending.locator(`a[data-search-result="note|${conflict.noteId}|"]`).count(), 0,
      '返回搜索后不应残留已确认候选结果卡')
    const returned = new URL(pending.url())
    assert.equal(returned.searchParams.get('q'), query, '返回后应保留查询词')
    assert.equal(returned.searchParams.get('scope'), 'note', '返回后应保留范围')
    assert.equal(returned.searchParams.get('sort'), 'recent_created', '返回后应保留非默认排序')
    assert.equal(returned.searchParams.get('match'), 'any', '返回后应保留非默认匹配方式')
    await pending.waitForFunction((before) => {
      const node = document.querySelector('[data-search-results-scroller]')
      return node && Math.abs(node.scrollTop - before) <= 80
    }, report.conflictOpen.scrollBefore, { timeout: 10_000 })
    const scrollAfter = await pending.locator('[data-search-results-scroller]')
      .evaluate((node) => node.scrollTop)
    assert.equal(scrollAfter, report.conflictOpen.scrollBefore, '返回后应保留原搜索浏览位置')

    const secondQuery = conflict.terms.second
    const secondResponse = pending.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET' && url.pathname === '/api/v1/search'
        && url.searchParams.get('q') === secondQuery && response.status() === 200
    })
    await pending.goto(
      `${base}/search?q=${encodeURIComponent(secondQuery)}&scope=note&sort=recent_created&match=any`,
      { waitUntil: 'domcontentloaded' },
    )
    const secondPayload = await (await secondResponse).json()
    const secondItem = (dataOf(secondPayload)?.items ?? []).find((item) => item.id === conflict.noteId)
    assert.equal(secondItem?.fieldLocations?.find((row) => row.field === 'body')?.versionId,
      conflict.versions.second, '另一候选仍应命中自身版本')
    assert.equal(secondItem?.fieldLocations?.find((row) => row.field === 'body')?.pending, true,
      '另一候选仍应标记待确认')
    const secondCard = pending.locator(`a[data-search-result="note|${conflict.noteId}|"]`)
    await secondCard.waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await secondCard.getAttribute('data-search-result-pending'), 'true',
      '另一候选结果卡仍应标待确认')
    const secondHref = new URL(await secondCard.getAttribute('href'), base)
    assert.equal(secondHref.searchParams.get('sourceVersion'), conflict.versions.second,
      '另一候选链接应带自身版本身份')
    assert.equal(secondHref.searchParams.get('sourcePending'), '1', '另一候选链接应带待确认身份')

    const currentQuery = conflict.terms.current
    const currentResponse = pending.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET' && url.pathname === '/api/v1/search'
        && url.searchParams.get('q') === currentQuery && response.status() === 200
    })
    await pending.goto(
      `${base}/search?q=${encodeURIComponent(currentQuery)}&scope=note&sort=recent_created&match=any`,
      { waitUntil: 'domcontentloaded' },
    )
    const currentPayload = await (await currentResponse).json()
    const currentItem = (dataOf(currentPayload)?.items ?? []).find((item) => item.id === conflict.noteId)
    assert.equal(currentItem?.fieldLocations?.find((row) => row.field === 'body')?.versionId,
      conflict.versions.current, '云端词仍应命中当前版')
    assert.equal(currentItem?.fieldLocations?.find((row) => row.field === 'body')?.pending, false,
      '云端词不得被标成待确认')
    const currentCard = pending.locator(`a[data-search-result="note|${conflict.noteId}|"]`)
    await currentCard.waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await currentCard.getAttribute('data-search-result-pending'), null,
      '云端词结果卡不应标待确认')
    const currentHref = new URL(await currentCard.getAttribute('href'), base)
    assert.equal(currentHref.searchParams.get('sourceVersion'), conflict.versions.current,
      '云端词链接应带当前版本身份')
    assert.equal(currentHref.searchParams.get('sourcePending'), null, '云端词链接不应带待确认身份')

    await pending.screenshot({ path: resolve(out, '17-conflict-search-after.png'), fullPage: true })
    report.conflictSearchAfter = {
      query,
      returnedUrl: `${returned.pathname}${returned.search}`,
      scrollAfter,
      secondVersionId: secondHref.searchParams.get('sourceVersion'),
      currentVersionId: currentHref.searchParams.get('sourceVersion'),
    }
    return report.conflictSearchAfter
  })

  const compatible = {
    noteId: randomUUID(),
    title: `乙·兼容合流 ${tag}`,
    terms: {
      conflict: `候选冲突日期${tag}`,
      compatible: `候选兼容材料${tag}`,
      added: `候选新增段落${tag}`,
      current: `云端保留日期${tag}`,
    },
    blocks: {
      date: randomUUID(),
      material: randomUUID(),
      added: randomUUID(),
    },
    versions: {},
  }
  const compatibleCreated = utc(2026, 6, 3)

  await run('候选独有兼容修改：确认云端生成新当前版，同时保留冲突段和原包', async () => {
    compatible.versions.base = await uploadNote(yiToken, {
      noteId: compatible.noteId,
      title: compatible.title,
      blocks: [
        { id: compatible.blocks.date, kind: 'markdown', text: '共同日期基线。' },
        { id: compatible.blocks.material, kind: 'markdown', text: '共同材料基线。' },
      ],
      createdAtMillis: compatibleCreated,
      updatedAtMillis: compatibleCreated,
      rootMillis: compatibleCreated,
      revision: 1,
    })
    compatible.versions.current = await uploadNote(yiToken, {
      noteId: compatible.noteId,
      title: compatible.title,
      blocks: [
        { id: compatible.blocks.date, kind: 'markdown',
          text: `共同日期 ${compatible.terms.current}。` },
        { id: compatible.blocks.material, kind: 'markdown', text: '共同材料基线。' },
      ],
      createdAtMillis: compatibleCreated,
      updatedAtMillis: compatibleCreated + 3_600_000,
      rootMillis: compatibleCreated + 3_600_000,
      revision: 2,
      baseVersionId: compatible.versions.base,
    })
    compatible.versions.candidate = await uploadNote(yiToken, {
      noteId: compatible.noteId,
      title: compatible.title,
      blocks: [
        { id: compatible.blocks.date, kind: 'markdown',
          text: `共同日期 ${compatible.terms.conflict}。` },
        { id: compatible.blocks.material, kind: 'markdown',
          text: `材料补充 ${compatible.terms.compatible}。` },
        { id: compatible.blocks.added, kind: 'markdown',
          text: `候选补充 ${compatible.terms.added}。` },
      ],
      createdAtMillis: compatibleCreated,
      updatedAtMillis: compatibleCreated + 7_200_000,
      rootMillis: compatibleCreated + 7_200_000,
      revision: 3,
      baseVersionId: compatible.versions.base,
    })

    const versionsRead = await api(
      'GET',
      `/api/v1/native-notes/${compatible.noteId}/versions`,
      { token: yiToken },
    )
    assert.equal(versionsRead.status, 200, '兼容合流版本列表读取失败')
    const byVersion = new Map(dataOf(versionsRead.body).map((row) => [row.versionId, row]))
    assert.equal(byVersion.get(compatible.versions.current)?.isCurrent, true,
      '兼容合流前当前版身份不符')
    assert.equal(byVersion.get(compatible.versions.candidate)?.phase, 'Conflict',
      '兼容合流候选应为待确认')
    assert.equal(byVersion.get(compatible.versions.candidate)?.hasConflict, true,
      '兼容合流候选应带冲突标记')

    compatible.bundlesBefore = {
      current: await bundleFor(yiToken, compatible.versions.current),
      candidate: await bundleFor(yiToken, compatible.versions.candidate),
    }

    const pendingSearch = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent(compatible.terms.conflict)}`
        + '&scope=note&page=1&pageSize=20',
      { token: yiToken },
    )
    assert.equal(pendingSearch.status, 200, '兼容合流候选检索失败')
    const pendingItem = (dataOf(pendingSearch.body)?.items ?? [])
      .find((item) => item.id === compatible.noteId)
    const pendingLocation = (pendingItem?.fieldLocations ?? [])
      .find((location) => location.field === 'body')
    assert.equal(pendingLocation?.versionId, compatible.versions.candidate,
      '兼容合流候选应从候选原稿命中')
    assert.equal(pendingLocation?.pending, true, '兼容合流候选命中应标记待确认')

    const page = await newContext(yiToken)
    try {
      const searchResponse = page.waitForResponse((response) => {
        const url = new URL(response.url())
        return response.request().method() === 'GET' && url.pathname === '/api/v1/search'
          && url.searchParams.get('q') === compatible.terms.conflict
          && response.status() === 200
      })
      await page.goto(
        `${base}/search?q=${encodeURIComponent(compatible.terms.conflict)}&scope=note`,
        { waitUntil: 'domcontentloaded' },
      )
      await searchResponse
      const card = page.locator(`a[data-search-result="note|${compatible.noteId}|"]`)
      await card.waitFor({ state: 'visible', timeout: 25_000 })
      assert.equal(await card.getAttribute('data-search-result-pending'), 'true',
        '兼容合流候选结果卡应标待确认')
      await card.click()
      await page.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })

      const panel = page.locator('#note-conflict-panel')
      await panel.waitFor({ state: 'visible', timeout: 25_000 })
      const candidateArticle = panel.locator('article')
        .filter({ hasText: compatible.terms.conflict })
      await candidateArticle.waitFor({ state: 'visible', timeout: 25_000 })
      const requestPromise = page.waitForRequest((request) => {
        const url = new URL(request.url())
        return request.method() === 'POST'
          && url.pathname === `/api/v1/native-notes/versions/${compatible.versions.candidate}`
            + '/resolve-conflict'
      })
      const responsePromise = page.waitForResponse((response) => {
        const url = new URL(response.url())
        return response.request().method() === 'POST'
          && url.pathname === `/api/v1/native-notes/versions/${compatible.versions.candidate}`
            + '/resolve-conflict'
      })
      await candidateArticle.getByRole('button', { name: '确认云端' }).click()
      const request = await requestPromise
      assert.deepEqual(request.postDataJSON(),
        { expectedCurrentVersionId: compatible.versions.current },
        '兼容合流确认必须携带打开面板时的当前版')
      const response = await responsePromise
      const resolved = dataOf(await response.json())
      assert.equal(response.status(), 200, '兼容合流确认应成功')
      assert.equal(resolved.versionId, compatible.versions.candidate,
        '确认回执仍应指向被关闭的候选')
      assert.notEqual(resolved.currentVersionId, compatible.versions.current,
        '兼容合流必须生成新的当前版')
      assert.notEqual(resolved.currentVersionId, compatible.versions.candidate,
        '被确认候选不得直接成为当前版')
      assert.equal(resolved.hasConflict, false, '候选应退出待确认')
      assert.equal(resolved.isCurrent, false, '候选本身仍应保留为历史版本')

      await page.getByText(/已确认云端；候选独有的兼容修改已合入新的当前版本/)
        .first().waitFor({ state: 'visible', timeout: 25_000 })

      const mergedVersion = resolved.currentVersionId
      const currentRead = await api(
        'GET',
        `/api/v1/native-notes/${compatible.noteId}/current`,
        { token: yiToken },
      )
      assert.equal(currentRead.status, 200, '兼容合流后的当前版读取失败')
      const currentUpload = dataOf(currentRead.body)
      assert.equal(currentUpload.upload.versionId, mergedVersion,
        '当前指针应指向兼容合流版本')
      const mergedNote = JSON.parse(currentUpload.inputJson).note
      const mergedText = mergedNote.blocks
        .filter((block) => block.kind === 'markdown')
        .map((block) => block.text)
        .join('\n')
      assert.ok(mergedText.includes(compatible.terms.current),
        '双方同块冲突时保留云端正文')
      assert.ok(!mergedText.includes(compatible.terms.conflict),
        '双方同块冲突时不得吸收候选冲突词')
      assert.ok(mergedText.includes(compatible.terms.compatible),
        '候选独有兼容修改应进入新当前版')
      assert.ok(mergedText.includes(compatible.terms.added),
        '候选独有新增段落应进入新当前版')

      const versionsAfter = await api(
        'GET',
        `/api/v1/native-notes/${compatible.noteId}/versions`,
        { token: yiToken },
      )
      assert.equal(versionsAfter.status, 200, '兼容合流后的版本列表读取失败')
      const afterById = new Map(dataOf(versionsAfter.body).map((row) => [row.versionId, row]))
      assert.equal(afterById.get(mergedVersion)?.isCurrent, true,
        '兼容合流版本应为当前版')
      assert.equal(afterById.get(compatible.versions.candidate)?.phase, 'Uploaded',
        '被确认候选应保留为 Uploaded 历史版本')
      assert.equal(afterById.get(compatible.versions.candidate)?.hasConflict, false,
        '被确认候选应清除冲突标记')
      assert.equal(afterById.get(compatible.versions.current)?.isCurrent, false,
        '原云端当前版应保留为历史版本')

      const bundlesAfter = {
        current: await bundleFor(yiToken, compatible.versions.current),
        candidate: await bundleFor(yiToken, compatible.versions.candidate),
      }
      assert.equal(bundlesAfter.current.digest, compatible.bundlesBefore.current.digest,
        '兼容合流不得改写原云端包')
      assert.equal(bundlesAfter.candidate.digest, compatible.bundlesBefore.candidate.digest,
        '兼容合流不得改写候选原包')
      const mergedBundle = await unpackBundle(yiToken, mergedVersion)
      assert.ok(mergedBundle.document.includes(compatible.terms.current),
        '兼容合流包应保留云端冲突段正文')
      assert.ok(mergedBundle.document.includes(compatible.terms.compatible),
        '兼容合流包应保留候选兼容修改')
      assert.ok(mergedBundle.document.includes(compatible.terms.added),
        '兼容合流包应保留候选新增段落')
      assert.ok(!mergedBundle.document.includes(compatible.terms.conflict),
        '兼容合流包不得包含候选冲突词')

      for (const query of [compatible.terms.compatible, compatible.terms.added]) {
        const hit = await api(
          'GET',
          `/api/v1/search?q=${encodeURIComponent(query)}&scope=note&page=1&pageSize=20`,
          { token: yiToken },
        )
        assert.equal(hit.status, 200, `兼容合流关键词检索失败：${query}`)
        const item = (dataOf(hit.body)?.items ?? [])
          .find((row) => row.id === compatible.noteId)
        assert.ok(item, `兼容合流词应可检索：${query}`)
        const location = (item.fieldLocations ?? [])
          .find((row) => row.field === 'body')
        assert.equal(location?.versionId, mergedVersion,
          `兼容合流词应来自新当前版：${query}`)
        assert.equal(location?.pending, false,
          `兼容合流词不得标为待确认：${query}`)
      }
      const conflictSearch = await api(
        'GET',
        `/api/v1/search?q=${encodeURIComponent(compatible.terms.conflict)}`
          + '&scope=note&page=1&pageSize=20',
        { token: yiToken },
      )
      assert.equal((dataOf(conflictSearch.body)?.items ?? [])
        .filter((row) => row.id === compatible.noteId).length, 0,
      '候选冲突词应在确认后退出日常检索')

      await page.goto(
        `${base}/search?q=${encodeURIComponent(compatible.terms.compatible)}&scope=note`,
        { waitUntil: 'domcontentloaded' },
      )
      const mergedCard = page.locator(`a[data-search-result="note|${compatible.noteId}|"]`)
      await mergedCard.waitFor({ state: 'visible', timeout: 25_000 })
      assert.equal(await mergedCard.getAttribute('data-search-result-pending'), null,
        '新当前版的兼容词结果卡不应标待确认')
      const mergedHref = new URL(await mergedCard.getAttribute('href'), base)
      assert.equal(mergedHref.searchParams.get('sourceVersion'), mergedVersion,
        '兼容词结果链接应指向新当前版')
      await mergedCard.click()
      await page.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
      await page.getByText(compatible.terms.compatible, { exact: false })
        .first().waitFor({ state: 'visible', timeout: 25_000 })

      await page.goto(
        `${base}/search?q=${encodeURIComponent(compatible.terms.conflict)}&scope=note`,
        { waitUntil: 'domcontentloaded' },
      )
      await page.getByText('没有找到匹配内容', { exact: true })
        .waitFor({ state: 'visible', timeout: 25_000 })

      report.compatibleMerge = {
        noteId: compatible.noteId,
        title: compatible.title,
        terms: compatible.terms,
        versions: {
          base: compatible.versions.base,
          current: compatible.versions.current,
          candidate: compatible.versions.candidate,
          merged: mergedVersion,
        },
        bundleDigests: {
          currentBefore: compatible.bundlesBefore.current.digest,
          currentAfter: bundlesAfter.current.digest,
          candidateBefore: compatible.bundlesBefore.candidate.digest,
          candidateAfter: bundlesAfter.candidate.digest,
          merged: (await bundleFor(yiToken, mergedVersion)).digest,
        },
        mergedText: mergedNote.blocks.map((block) => block.text),
        searches: {
          conflictRetired: true,
          compatibleHitVersion: mergedVersion,
          addedHitVersion: mergedVersion,
        },
      }
      return report.compatibleMerge
    } finally {
      await page.context().close()
    }
  })

  const stale = {
    noteId: randomUUID(),
    blockId: randomUUID(),
    title: `乙·过期确认 ${tag}`,
    terms: {
      current: `过期云端词${tag}`,
      candidate: `过期候选词${tag}`,
      newer: `过期新云端词${tag}`,
    },
    versions: {},
  }
  const staleCreated = utc(2026, 6, 2)

  await run('过期夹具：云端第二版当前 + 历史父版待确认候选', async () => {
    stale.versions.base = await uploadNote(yiToken, {
      noteId: stale.noteId, title: stale.title,
      blocks: [{ id: stale.blockId, kind: 'markdown', text: '过期基础版，不含检索词。' }],
      createdAtMillis: staleCreated, updatedAtMillis: staleCreated,
      rootMillis: staleCreated, revision: 1,
    })
    stale.versions.current = await uploadNote(yiToken, {
      noteId: stale.noteId, title: stale.title,
      blocks: [{ id: stale.blockId, kind: 'markdown',
        text: `云端第二版：${stale.terms.current}。` }],
      createdAtMillis: staleCreated, updatedAtMillis: staleCreated + 3_600_000,
      rootMillis: staleCreated + 3_600_000,
      revision: 2, baseVersionId: stale.versions.base,
    })
    stale.versions.candidate = await uploadNote(yiToken, {
      noteId: stale.noteId, title: stale.title,
      blocks: [{ id: stale.blockId, kind: 'markdown',
        text: `过期候选内容：${stale.terms.candidate}。` }],
      createdAtMillis: staleCreated, updatedAtMillis: staleCreated + 7_200_000,
      rootMillis: staleCreated + 7_200_000,
      revision: 3, baseVersionId: stale.versions.base,
    })

    const versionsRead = await api(
      'GET',
      `/api/v1/native-notes/${stale.noteId}/versions`,
      { token: yiToken },
    )
    assert.equal(versionsRead.status, 200, '过期夹具版本列表应可读回')
    const byVersion = new Map(dataOf(versionsRead.body).map((row) => [row.versionId, row]))
    assert.equal(byVersion.get(stale.versions.current)?.isCurrent, true, '第二版应为当前版')
    assert.equal(byVersion.get(stale.versions.candidate)?.phase, 'Conflict', '历史父版候选应待确认')
    assert.equal(byVersion.get(stale.versions.candidate)?.hasConflict, true, '历史父版候选应带冲突标记')

    stale.bundlesBefore = {
      current: await bundleFor(yiToken, stale.versions.current),
      candidate: await bundleFor(yiToken, stale.versions.candidate),
    }
    assert.equal(stale.bundlesBefore.current.versionId, stale.versions.current, '过期当前包身份不符')
    assert.equal(stale.bundlesBefore.candidate.versionId, stale.versions.candidate, '过期候选包身份不符')

    const candidateSearch = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent(stale.terms.candidate)}&scope=note&page=1&pageSize=20`,
      { token: yiToken },
    )
    const item = (dataOf(candidateSearch.body)?.items ?? []).find((row) => row.id === stale.noteId)
    const location = (item?.fieldLocations ?? []).find((row) => row.field === 'body')
    assert.equal(location?.versionId, stale.versions.candidate, '过期候选应作为待确认来源命中')
    assert.equal(location?.pending, true, '过期候选命中应标记待确认')

    report.staleFixture = {
      noteId: stale.noteId,
      title: stale.title,
      terms: stale.terms,
      versions: stale.versions,
      bundlesBefore: Object.fromEntries(Object.entries(stale.bundlesBefore)
        .map(([key, value]) => [key, { digest: value.digest, versionId: value.versionId }])),
    }
    return report.staleFixture
  })

  const staleConsole = { consoleFailures: [] }
  const stalePage = await newContext(yiToken, { resolveConflict: staleConsole })
  await run('过期前打开：比较面板已读云端第二版与历史候选', async () => {
    const query = stale.terms.candidate
    const responsePromise = stalePage.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET' && url.pathname === '/api/v1/search'
        && url.searchParams.get('q') === query && response.status() === 200
    })
    await stalePage.goto(
      `${base}/search?q=${encodeURIComponent(query)}&scope=note&sort=recent_created&match=any`,
      { waitUntil: 'domcontentloaded' },
    )
    const payload = await (await responsePromise).json()
    const item = (dataOf(payload)?.items ?? []).find((row) => row.id === stale.noteId)
    assert.equal(item?.fieldLocations?.find((row) => row.field === 'body')?.versionId,
      stale.versions.candidate, '过期候选搜索来源不符')
    const card = stalePage.locator(`a[data-search-result="note|${stale.noteId}|"]`)
    await card.waitFor({ state: 'visible', timeout: 25_000 })
    await card.click()
    await stalePage.waitForURL(/\/native-notes\?.*note=/, { timeout: 25_000 })
    const panel = stalePage.locator('#note-conflict-panel')
    await panel.waitFor({ state: 'visible', timeout: 25_000 })
    assert.equal(await panel.getAttribute('data-note-conflict-panel'), 'pending',
      '过期候选应从待确认命中打开比较面板')
    const currentArticle = panel.locator('article').filter({ hasText: stale.terms.current })
    const candidateArticle = panel.locator('article').filter({ hasText: stale.terms.candidate })
    await currentArticle.waitFor({ state: 'visible', timeout: 25_000 })
    await candidateArticle.waitFor({ state: 'visible', timeout: 25_000 })
    const currentArticleText = (await currentArticle.innerText()).replace(/\s+/g, ' ')
    const candidateArticleText = (await candidateArticle.innerText()).replace(/\s+/g, ' ')
    assert.ok(currentArticleText.includes(stale.terms.current), '云端第二版独有词应可见')
    assert.ok(candidateArticleText.includes(stale.terms.candidate), '历史候选独有词应可见')
    const positionBefore = await readingPosition(stalePage)
    await stalePage.screenshot({ path: resolve(out, '18-stale-conflict-before.png'), fullPage: true })
    report.staleOpen = {
      noteId: stale.noteId,
      currentVersionId: stale.versions.current,
      candidateVersionId: stale.versions.candidate,
      positionBefore,
      panelText: (await panel.innerText()).replace(/\s+/g, ' ').slice(0, 600),
    }
    return report.staleOpen
  })

  await run('过期 current：请求原样放行后收到真实 409/40901，候选未关闭', async () => {
    const panel = stalePage.locator('#note-conflict-panel')
    const candidateArticle = panel.locator('article').filter({ hasText: stale.terms.candidate })
    const confirm = candidateArticle.getByRole('button', { name: '确认云端' })
    await confirm.waitFor({ state: 'visible', timeout: 25_000 })

    let releaseGate
    const gate = new Promise((resolveGate) => { releaseGate = resolveGate })
    let gateReached = false
    let signalGate
    const gateReachedPromise = new Promise((resolveGate) => { signalGate = resolveGate })
    await stalePage.route('**/api/v1/native-notes/versions/*/resolve-conflict', async (route) => {
      if (gateReached) {
        await route.continue()
        return
      }
      gateReached = true
      signalGate()
      await gate
      // The browser request body is untouched; only its send moment moves after another
      // client has genuinely advanced the cloud current version.
      await route.continue()
    })

    const requestPromise = stalePage.waitForRequest((request) => {
      const url = new URL(request.url())
      return request.method() === 'POST'
        && url.pathname === `/api/v1/native-notes/versions/${stale.versions.candidate}/resolve-conflict`
    })
    const responsePromise = stalePage.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'POST'
        && url.pathname === `/api/v1/native-notes/versions/${stale.versions.candidate}/resolve-conflict`
        && response.status() === 409
    })
    await confirm.click()
    await gateReachedPromise

    // Another isolated HTTP session for the same account saves a newer cloud current version
    // while the browser request is paused. This is a real server write, not a mocked response.
    stale.versions.newer = await uploadNote(yiToken, {
      noteId: stale.noteId, title: stale.title,
      blocks: [{ id: stale.blockId, kind: 'markdown',
        text: `新云端内容：${stale.terms.newer}。` }],
      createdAtMillis: staleCreated, updatedAtMillis: staleCreated + 10_800_000,
      rootMillis: staleCreated + 10_800_000,
      revision: 4, baseVersionId: stale.versions.current,
    })
    const newerCurrent = await api(
      'GET',
      `/api/v1/native-notes/${stale.noteId}/current`,
      { token: yiToken },
    )
    assert.equal(newerCurrent.status, 200, '另一会话保存后当前版应可读回')
    assert.equal(dataOf(newerCurrent.body).upload.versionId, stale.versions.newer,
      '另一会话应真实推进云端当前版')

    const currentRefetch = stalePage.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET'
        && url.pathname === `/api/v1/native-notes/${stale.noteId}/current`
    })
    const versionsRefetch = stalePage.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET'
        && url.pathname === `/api/v1/native-notes/${stale.noteId}/versions`
    })
    releaseGate()

    const request = await requestPromise
    assert.deepEqual(request.postDataJSON(), { expectedCurrentVersionId: stale.versions.current },
      '浏览器必须原样提交点击时已读的旧当前版')
    const response = await responsePromise
    const responseBody = await response.json()
    assert.equal(response.status(), 409, `过期确认应返回 409：${JSON.stringify(responseBody)?.slice(0, 300)}`)
    assert.equal(responseBody.code, 40901, '过期确认应返回业务码 40901')
    const correlationId = response.headers()['x-correlation-id'] ?? null
    assert.ok(correlationId, '真实 409 应带关联编号')
    await currentRefetch
    await versionsRefetch

    const notice = stalePage.getByText(/服务器拒绝确认云端/).first()
    await notice.waitFor({ state: 'visible', timeout: 25_000 })
    const noticeText = (await notice.innerText()).replace(/\s+/g, ' ')
    assert.ok(noticeText.includes('HTTP 409'), `提示应保留 HTTP 状态：${noticeText}`)
    assert.ok(noticeText.includes('错误码 40901'), `提示应保留业务码：${noticeText}`)
    assert.ok(noticeText.includes(correlationId), `提示应保留实际关联编号：${noticeText}`)
    assert.ok(noticeText.includes('已重新读取'), `提示应说明已重新读取：${noticeText}`)
    assert.ok(noticeText.includes('两份内容都保留'), `提示应说明两份内容都保留：${noticeText}`)

    const newerArticle = panel.locator('article').filter({ hasText: stale.terms.newer })
    await newerArticle.waitFor({ state: 'visible', timeout: 25_000 })
    await candidateArticle.waitFor({ state: 'visible', timeout: 25_000 })
    assert.ok(await confirm.isVisible(), '409 后候选确认入口不得被关闭')
    const positionAfter = await readingPosition(stalePage)
    assert.equal(positionAfter.scroller, report.staleOpen.positionBefore.scroller,
      '409 后应仍停留在同一阅读滚动区')
    assert.ok(Math.abs(positionAfter.scrollTop - report.staleOpen.positionBefore.scrollTop) <= 400,
      `409 后阅读位置不应跳走：${report.staleOpen.positionBefore.scrollTop} → ${positionAfter.scrollTop}`)
    assert.ok(positionAfter.panelTop !== null && positionAfter.panelTop < positionAfter.viewportHeight
      && positionAfter.panelBottom !== null && positionAfter.panelBottom > 0,
      `409 后比较面板应仍在视口内：${JSON.stringify(positionAfter)}`)
    await stalePage.screenshot({ path: resolve(out, '19-stale-conflict-409.png'), fullPage: true })

    const versionsRead = await api(
      'GET',
      `/api/v1/native-notes/${stale.noteId}/versions`,
      { token: yiToken },
    )
    const afterById = new Map(dataOf(versionsRead.body).map((row) => [row.versionId, row]))
    assert.equal(afterById.get(stale.versions.newer)?.isCurrent, true, '刷新后应显示新的云端当前版')
    assert.equal(afterById.get(stale.versions.candidate)?.phase, 'Conflict', '409 后候选应仍待确认')
    assert.equal(afterById.get(stale.versions.candidate)?.hasConflict, true, '409 后候选不得被关闭')
    assert.equal(afterById.get(stale.versions.current)?.phase, 'Uploaded', '原已读云端版应保留为历史')

    const oldCurrentDetail = await api(
      'GET',
      `/api/v1/native-notes/versions/${stale.versions.current}`,
      { token: yiToken },
    )
    assert.equal(oldCurrentDetail.status, 200, '409 后原已读云端版仍应可读回')
    const oldCurrentNote = JSON.parse(dataOf(oldCurrentDetail.body).inputJson).note
    assert.ok(oldCurrentNote.blocks.some((block) => block.text.includes(stale.terms.current)),
      '409 后原已读云端正文仍应保留')
    const candidateDetail = await api(
      'GET',
      `/api/v1/native-notes/versions/${stale.versions.candidate}`,
      { token: yiToken },
    )
    assert.equal(candidateDetail.status, 200, '409 后候选原稿仍应可读回')
    const candidateNote = JSON.parse(dataOf(candidateDetail.body).inputJson).note
    assert.ok(candidateNote.blocks.some((block) => block.text.includes(stale.terms.candidate)),
      '409 后候选正文仍应保留')

    const bundlesAfter = {
      current: await bundleFor(yiToken, stale.versions.current),
      candidate: await bundleFor(yiToken, stale.versions.candidate),
    }
    assert.equal(bundlesAfter.current.digest, stale.bundlesBefore.current.digest,
      '409 后原已读云端包摘要不得变化')
    assert.equal(bundlesAfter.candidate.digest, stale.bundlesBefore.candidate.digest,
      '409 后候选原包摘要不得变化')

    const candidateSearch = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent(stale.terms.candidate)}&scope=note&page=1&pageSize=20`,
      { token: yiToken },
    )
    const candidateItem = (dataOf(candidateSearch.body)?.items ?? []).find((item) => item.id === stale.noteId)
    const candidateLocation = (candidateItem?.fieldLocations ?? []).find((row) => row.field === 'body')
    assert.equal(candidateLocation?.versionId, stale.versions.candidate, '409 后候选仍应可检索')
    assert.equal(candidateLocation?.pending, true, '409 后候选仍应标记待确认')

    report.staleResolution = {
      noteId: stale.noteId,
      requestPath: new URL(request.url()).pathname,
      expectedCurrentVersionId: request.postDataJSON().expectedCurrentVersionId,
      status: response.status(),
      code: responseBody.code,
      correlationId,
      notice: noticeText,
      newerCurrentVersionId: stale.versions.newer,
      candidateVersionId: stale.versions.candidate,
      candidateStillPending: true,
      positionBefore: report.staleOpen.positionBefore,
      positionAfter,
      bundleDigests: {
        current: { before: stale.bundlesBefore.current.digest, after: bundlesAfter.current.digest },
        candidate: { before: stale.bundlesBefore.candidate.digest, after: bundlesAfter.candidate.digest },
      },
    }
    return report.staleResolution
  })

  await run('过期后重新读取再确认：原候选关闭且当前版保持新云端版', async () => {
    const panel = stalePage.locator('#note-conflict-panel')
    const candidateArticle = panel.locator('article').filter({ hasText: stale.terms.candidate })
    const confirm = candidateArticle.getByRole('button', { name: '确认云端' })
    await confirm.waitFor({ state: 'visible', timeout: 25_000 })
    const requestPromise = stalePage.waitForRequest((request) => {
      const url = new URL(request.url())
      return request.method() === 'POST'
        && url.pathname === `/api/v1/native-notes/versions/${stale.versions.candidate}/resolve-conflict`
    })
    const responsePromise = stalePage.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'POST'
        && url.pathname === `/api/v1/native-notes/versions/${stale.versions.candidate}/resolve-conflict`
    })
    await confirm.click()
    const request = await requestPromise
    assert.deepEqual(request.postDataJSON(), { expectedCurrentVersionId: stale.versions.newer },
      '重新读取后应使用新的云端当前版')
    const response = await responsePromise
    const responseBody = await response.json()
    assert.equal(response.status(), 200, `重新读取后的确认应成功：${JSON.stringify(responseBody)?.slice(0, 300)}`)
    const resolved = dataOf(responseBody)
    assert.equal(resolved.versionId, stale.versions.candidate, '重试回执应是原候选')
    assert.equal(resolved.currentVersionId, stale.versions.newer, '重试不得改变当前版')
    assert.equal(resolved.isCurrent, false, '重试候选不得成为当前版')
    assert.equal(resolved.hasConflict, false, '重试候选应退出待确认')
    await panel.waitFor({ state: 'detached', timeout: 25_000 })

    const versionsRead = await api(
      'GET',
      `/api/v1/native-notes/${stale.noteId}/versions`,
      { token: yiToken },
    )
    const afterById = new Map(dataOf(versionsRead.body).map((row) => [row.versionId, row]))
    assert.equal(afterById.get(stale.versions.newer)?.isCurrent, true, '当前版应保持新云端版')
    assert.equal(afterById.get(stale.versions.candidate)?.hasConflict, false, '候选应已退出待确认')
    assert.equal(afterById.get(stale.versions.candidate)?.phase, 'Uploaded', '候选应成为可读历史')
    assert.equal(afterById.get(stale.versions.candidate)?.isCurrent, false, '候选不得成为当前版')

    const candidateSearch = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent(stale.terms.candidate)}&scope=note&page=1&pageSize=20`,
      { token: yiToken },
    )
    assert.equal((dataOf(candidateSearch.body)?.items ?? []).filter((item) => item.id === stale.noteId).length, 0,
      '重试确认后候选独有词应退出检索')
    const newerSearch = await api(
      'GET',
      `/api/v1/search?q=${encodeURIComponent(stale.terms.newer)}&scope=note&page=1&pageSize=20`,
      { token: yiToken },
    )
    const newerItem = (dataOf(newerSearch.body)?.items ?? []).find((item) => item.id === stale.noteId)
    assert.equal(newerItem?.fieldLocations?.find((row) => row.field === 'body')?.versionId,
      stale.versions.newer, '新云端词仍应命中当前版')
    const newerBundle = await bundleFor(yiToken, stale.versions.newer)
    assert.equal(newerBundle.versionId, stale.versions.newer, '新云端包身份不符')

    report.staleRetry = {
      noteId: stale.noteId,
      requestPath: new URL(request.url()).pathname,
      expectedCurrentVersionId: request.postDataJSON().expectedCurrentVersionId,
      status: response.status(),
      currentVersionId: resolved.currentVersionId,
      candidateVersionId: resolved.versionId,
      newerSearchVersionId: newerItem.fieldLocations.find((row) => row.field === 'body')?.versionId,
    }
    return report.staleRetry
  })

  assert.equal(staleConsole.consoleFailures.length, 1,
    `过期确认应产生一次 409 网络回执：${JSON.stringify(staleConsole.consoleFailures)}`)
  assert.ok(staleConsole.consoleFailures[0].url.endsWith(
    `/versions/${stale.versions.candidate}/resolve-conflict`),
  '409 网络回执应属于原候选路径')
  report.staleConsole = staleConsole.consoleFailures.map(({ url, status }) => ({
    path: new URL(url).pathname,
    status,
  }))

  await run('e530 续录保存：同录音新增样本推进编辑时间，补传/处理/重开后两序保持', () =>
    verifyResumedSaveClock(jia.token), { fatal: false })

  assert.deepEqual(report.consoleErrors, [], `浏览器控制台错误：${JSON.stringify(report.consoleErrors)}`)
  assert.equal(failedSteps, 0, `本轮有 ${failedSteps} 个步骤失败`)
  finish()
  process.stdout.write(`\n全部通过，证据目录：${out}\n`)
} finally {
  finish()
  await browser?.close()
  server.close()
}
