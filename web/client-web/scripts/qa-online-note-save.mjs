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
import { createHash } from 'node:crypto'
import { mkdirSync, writeFileSync } from 'node:fs'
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
  for (const file of manifest.files ?? []) {
    const bytes = files[file.path]
    assert(bytes, `${label}: missing member ${file.path}`)
    const digest = sha256(Buffer.from(bytes))
    assert(digest === file.sha256, `${label}: ${file.path} sha ${digest} != ${file.sha256}`)
    assert(bytes.length === file.sizeBytes, `${label}: ${file.path} size ${bytes.length} != ${file.sizeBytes}`)
    members.push({ path: file.path, sha256: digest, sizeBytes: bytes.length })
  }
  return { input, manifest, members }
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

async function waitForNoDraft(page, noteId) {
  await page.waitForFunction((noteId) => !Object.keys(localStorage).some((key) =>
    key.startsWith('pim.nativeNoteDraft.v1/') && key.endsWith(`/${noteId}`)), noteId, { timeout: 30000 })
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
