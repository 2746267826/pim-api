#!/usr/bin/env node
/*
 * A05 directory acceptance against a real Test API and a real Chromium page.
 *
 * This script is intentionally manual-only: it is invoked from
 * .github/workflows/api-acceptance.yml after that workflow has created a
 * disposable PostgreSQL database, a disposable native-note storage root and a
 * preview build. It never talks to a production host.
 *
 * The script creates two synthetic accounts, drives the real notes page, and
 * records the note/folder identities and the immutable material digest before
 * and after moves. Tokens and the generated password are never written to the
 * artifact directory or printed.
 */
import { execFileSync } from 'node:child_process'
import { createHash, randomUUID } from 'node:crypto'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const API = (process.env.A05_API_BASE ?? 'http://127.0.0.1:5999').replace(/\/+$/, '')
const WEB = (process.env.A05_WEB_BASE ?? 'http://127.0.0.1:4173').replace(/\/+$/, '')
const ARTIFACT = process.env.A05_ARTIFACT_DIR ?? '/tmp/a05-browser'
const PASSWORD = process.env.A05_ACCEPTANCE_PASSWORD ?? ''
const ADMIN_USERNAME = process.env.A05_ADMIN_USERNAME ?? ''
const ADMIN_PASSWORD = process.env.A05_ADMIN_PASSWORD ?? ''
const REPO_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..')

const checks = []
const startedAt = new Date().toISOString()
const suffix = randomUUID().replaceAll('-', '').slice(0, 8)
const accountA = `a05-a-${suffix}`
const accountB = `a05-b-${suffix}`
const emailA = `${accountA}@example.invalid`
const emailB = `${accountB}@example.invalid`
let activePage = null

const RUN_CORRELATION = (() => {
  const id = String(process.env.GITHUB_RUN_ID ?? '').replace(/\D/g, '').slice(0, 20) || 'local'
  const attempt = String(process.env.GITHUB_RUN_ATTEMPT ?? '').replace(/\D/g, '').slice(0, 4) || '0'
  return `${id}-${attempt}`
})()

const FIXED_CATEGORIES = new Set([
  'scenario-error', 'scenario-exception', 'runtime-error', 'transport-error',
])
const BUSINESS_CODE_LABELS = new Map([
  [40000, 'bad-request'],
  [40002, 'invalid-cursor'],
  [40010, 'invalid-arguments'],
  [40011, 'invalid-arguments'],
  [40100, 'unauthorized'],
  [40300, 'forbidden'],
  [40301, 'forbidden'],
  [40400, 'not-found'],
  [40401, 'not-found'],
  [40900, 'conflict'],
  [40901, 'conflict'],
  [42900, 'rate-limited'],
  [50000, 'server-error'],
])
const SAFE_STRING_DETAILS = new Set(['root', 'note-not-found', 'undefined', 'true', 'false'])
const INTEGER_DETAIL_KEYS = new Set(['total', 'items', 'count', 'bytes', 'expected', 'actual'])
const SESSION_LABELS = new Set(['session-a', 'session-a2', 'session-b'])
const CHECK_NAMES = new Set([
  '输出自检响应失败',
  '输出自检解析失败',
  '输出自检 detail 未知键不回显',
  '输出自检恶意 folderId 名称被拒绝',
  '输出自检恶意 folderId 使用固定目录标签',
  '输出自检合法 file.index 使用固定标签',
  '输出自检非法 file.index 请求前失败关闭',
  '输出自检检查名称为固定登记文本',
  '输出自检场景异常',
  'A05 管理员登录',
  'A05 管理员取得 accessToken',
  '管理员创建合成账号甲',
  '合成账号甲登录',
  '合成账号甲取得 accessToken',
  '管理员创建合成账号乙',
  '合成账号乙登录',
  '合成账号乙取得 accessToken',
  '读取目录索引',
  '读取目录范围',
  '读取根目录范围',
  '目录索引包含目标目录',
  '原包文件序号有效',
  '读取笔记当前版本',
  '原包文件清单可用',
  '读取原包文件',
  '原包文件长度与清单一致',
  '原包文件 SHA-256 与清单一致',
  'API 将笔记移入回收站',
  'API 从回收站恢复笔记',
  '新建文件夹使用独立悬浮窗',
  '保存后 URL 含 noteId',
  '长按对象在真实 Chromium 中可定位',
  '单篇移动使用独立悬浮窗',
  '存在回收笔记时笔记库正常加载',
  '不显示已回收笔记',
  '目录范围先排除回收笔记再计数分页',
  '根目录当前层文件夹先于笔记',
  '根目录显示直属笔记',
  '根目录直属笔记路径为根目录',
  '根目录不显示项目内笔记',
  '根目录不显示子目录笔记',
  'API 根目录只返回直属笔记',
  'API 根目录 folders 为当前层顶层目录',
  'Test Swagger 的上传入口声明 404 目录错误',
  'API 同层首个目录创建成功',
  'API 新建目录名称去首尾空白',
  'API 同层英文大小写重名被拒绝',
  'API 移动限制父目录创建成功',
  'API 移动限制子目录创建成功',
  'API 拒绝目录移动到自身',
  'API 拒绝目录移动到后代',
  '新建文件夹 Escape 后焦点回到新建入口',
  '新建空目录列表显示空态',
  '目录内新建笔记实际归属子目录',
  '子笔记显示实际路径',
  '父目录默认汇总后代笔记',
  '父目录直属笔记路径',
  '父目录后代笔记显示完整路径',
  '仅本层排除后代笔记',
  '仅本层仍显示当前层文件夹',
  '长按目录打开对象管理菜单',
  '文件夹改名 Escape 后焦点回到原目录',
  '目录改名后 folderId 不变',
  'Shift+F10 打开目录对象管理菜单',
  '目录对象菜单 Escape 后焦点回到原目录',
  '移动文件夹取消后焦点回到原目录',
  '取消移动保留原父级和文件夹身份',
  '文件夹移出当前视图后焦点落到目录工具栏入口',
  '目录移动后子笔记路径更新',
  '目录移动后子笔记 folderId 稳定',
  '目录移动后子目录父级不变',
  '单篇移动后实际归属归档',
  '单篇移动后路径为归档',
  '单篇移动后原 noteId、版本与原包内容不变',
  '归档默认汇总直属与后代笔记',
  '归档默认视图显示后代完整路径',
  '归档仅本层只剩直属笔记',
  '笔记对象菜单 Escape 后焦点回到打开按钮',
  '单篇移动 Escape 后焦点回到打开按钮',
  '单篇笔记移出当前视图后焦点落到目录工具栏入口',
  '命名目录重开根草稿后回到根目录',
  '根草稿重开后编辑器恢复原标题',
  '根草稿首次保存生成 noteId',
  '根草稿首次保存请求已捕获',
  '根草稿首次保存不发送命名目录归属',
  '根草稿首次保存后实际归属根目录',
  '重复 complete 成功',
  '重复 complete 不改变实际归属',
  '移动后原 noteId、版本与原包内容不变',
  '重复 complete 后原包内容不变',
  '同账号第二会话读回同一 noteId',
  '同账号第二会话读回同一 folderId',
  '同账号第二会话读回同一实际路径',
  '账号乙根目录看不到甲的归档',
  '账号乙根目录看不到甲的根笔记',
  '账号乙根目录看不到甲的子笔记',
  '账号乙目录索引为空',
  '账号乙不能读取甲目录',
  '账号乙不能移动甲笔记',
  '账号乙不能把目录建到甲目录下',
  '账号乙不能移动甲目录',
  '延迟改名 Escape 后焦点回到原目录',
  '旧改名回包不关闭随后打开的新建窗',
  '旧改名回包不清空新弹窗名称',
  '旧改名回包不抢走新弹窗焦点',
  '回收根笔记恢复后仍实际归属根目录',
  '回收目录笔记恢复后仍实际归属归档',
  '回收恢复后原 noteId、版本与原包内容不变',
  '目录浏览器验收场景完成',
])
const DIRECTORY_SCOPE_LABELS = {
  root: '读取根目录范围',
  folder: '读取目录范围',
}
const MAX_MATERIAL_FILES = 10_000
let materialFileFetchAttempts = 0
const SELF_TEST_EXPECTED_FAILURES = new Set([
  '输出自检响应失败',
  '输出自检解析失败',
  '输出自检场景异常',
])
const SELF_TEST_REQUIRED_PASSES = new Set([
  '输出自检 detail 未知键不回显',
  '输出自检恶意 folderId 名称被拒绝',
  '输出自检恶意 folderId 使用固定目录标签',
  '输出自检合法 file.index 使用固定标签',
  '输出自检非法 file.index 请求前失败关闭',
  '输出自检检查名称为固定登记文本',
])

function boundedInteger(value) {
  return Number.isInteger(value) && value >= 0 && value <= 1_000_000_000
    ? String(value)
    : 'invalid'
}

function safeCheckName(name) {
  if (typeof name === 'string' && CHECK_NAMES.has(name)) {
    return { name, registered: true }
  }
  return { name: '未登记检查项', registered: false }
}

function directoryScopeLabel(folderId) {
  return folderId ? DIRECTORY_SCOPE_LABELS.folder : DIRECTORY_SCOPE_LABELS.root
}

function validateFileIndex(value, fileCount) {
  if (!Number.isSafeInteger(value)) return null
  if (!Number.isSafeInteger(fileCount) || fileCount < 0 || fileCount > MAX_MATERIAL_FILES) return null
  if (value < 0 || value >= fileCount) return null
  return value
}

function materialFileIndexLabel(value, fileCount) {
  return validateFileIndex(value, fileCount) === null ? null : '读取原包文件'
}

// 扫描前控制台只允许固定类型、固定分类、固定业务码和关联号。
// 响应正文、解析结果、上游 message、异常消息一律不能作为 detail 进入这里。
function formatDetail(detail) {
  if (typeof detail === 'string') {
    return SAFE_STRING_DETAILS.has(detail) ? ` :: ${detail}` : ''
  }
  if (!detail || typeof detail !== 'object' || Array.isArray(detail)) return ''
  const parts = []
  for (const [key, value] of Object.entries(detail)) {
    if (key === 'status') {
      parts.push(`status=${Number.isInteger(value) && value >= 0 && value <= 999 ? value : 'invalid'}`)
    } else if (INTEGER_DETAIL_KEYS.has(key)) {
      parts.push(`${key}=${boundedInteger(value)}`)
    } else if (key === 'match') {
      parts.push(`match=${value === true ? 'true' : value === false ? 'false' : 'invalid'}`)
    } else if (key === 'code') {
      parts.push(`code=${BUSINESS_CODE_LABELS.get(value) ?? 'unmapped'}`)
    } else if (key === 'category') {
      parts.push(`category=${FIXED_CATEGORIES.has(value) ? value : 'other'}`)
    } else if (key === 'run') {
      parts.push(`run=${typeof value === 'string' && /^[0-9-]{1,32}$/.test(value) ? value : 'invalid'}`)
    } else if (key === 'scope') {
      parts.push(`scope=${value === 'root' || value === 'folder' ? value : 'invalid'}`)
    } else {
      parts.push('field=invalid')
    }
  }
  return parts.length ? ` :: ${parts.join(' ')}` : ''
}

function check(name, ok, detail = '') {
  const label = safeCheckName(name)
  const suffix = formatDetail(detail)
  const passed = label.registered && ok === true
  checks.push({ name: label.name, ok: passed, detail: suffix })
  console.log(`${passed ? 'PASS' : 'FAIL'} ${label.name}${suffix}`)
  return passed
}

function must(name, ok, detail = '') {
  if (!check(name, ok, detail)) throw new Error('scenario-failed')
}

function sha256(bytes) {
  return createHash('sha256').update(bytes).digest('hex')
}

function git(args) {
  return execFileSync('git', args, { cwd: REPO_ROOT, encoding: 'utf8' }).trim()
}

function fileIdentity(relativePath) {
  try {
    return {
      path: relativePath,
      gitBlob: git(['hash-object', relativePath]),
      sha256: sha256(readFileSync(path.join(REPO_ROOT, relativePath))),
    }
  } catch {
    return { path: relativePath, gitBlob: null, sha256: null, error: 'identity-unavailable' }
  }
}

function sourceIdentity() {
  let head = process.env.GITHUB_SHA ?? ''
  let status = ''
  try {
    head ||= git(['rev-parse', 'HEAD'])
    status = git(['status', '--porcelain'])
  } catch { /* metadata is evidence, not a scenario prerequisite */ }
  return {
    head,
    dirty: status.length > 0,
    contract: fileIdentity('contract/modules/native-notes.json'),
    generatedTypes: fileIdentity('web/client-web/src/api/generated/native-notes.ts'),
  }
}

function dataOf(payload) {
  return payload && typeof payload === 'object' && 'data' in payload ? payload.data : payload
}

function safeError(response) {
  const payload = response?.json
  const container = payload && typeof payload === 'object' && !Array.isArray(payload) ? payload : {}
  const data = dataOf(payload)
  const dataContainer = data && typeof data === 'object' && !Array.isArray(data) ? data : {}
  const code = container.code ?? container.errorCode ??
    dataContainer.code ?? dataContainer.errorCode
  return { status: response?.status, code }
}

function resultPayload(errorText, selfTest = null) {
  const passed = checks.filter((item) => item.ok).length
  const failed = checks.length - passed
  return {
    startedAt,
    finishedAt: new Date().toISOString(),
    runId: process.env.GITHUB_RUN_ID ?? '',
    source: sourceIdentity(),
    apiBase: API,
    webBase: WEB,
    passed,
    failed,
    total: checks.length,
    error: errorText,
    checks,
    ...(selfTest ? { selfTest } : {}),
  }
}

function writeResultFile(errorText, selfTest = null) {
  mkdirSync(ARTIFACT, { recursive: true })
  writeFileSync(
    path.join(ARTIFACT, 'result.json'),
    JSON.stringify(resultPayload(errorText, selfTest), null, 2))
}

function auditCheckNameLiterals() {
  const source = readFileSync(fileURLToPath(import.meta.url), 'utf8')
  const pattern = /(^|[^.\w])(check|must)\(/g
  let match
  let seen = 0
  while ((match = pattern.exec(source)) !== null) {
    const callStart = match.index + match[1].length
    const before = source.slice(Math.max(0, callStart - 16), callStart)
    if (/function\s+$/.test(before)) continue
    let i = pattern.lastIndex
    while (i < source.length && /\s/.test(source[i])) i += 1
    if (source.startsWith('name, ok, detail', i)) continue
    const quote = source[i]
    if (quote !== "'" && quote !== '"') return { ok: false, seen }
    let value = ''
    i += 1
    while (i < source.length && source[i] !== quote) {
      if (source[i] === '\\') {
        value += source[i + 1]
        i += 2
      } else {
        value += source[i]
        i += 1
      }
    }
    seen += 1
    if (!CHECK_NAMES.has(value)) return { ok: false, seen }
  }
  return { ok: seen > 0, seen }
}

function evaluateSelfTest(audit) {
  const passed = checks.filter((item) => item.ok).length
  const failed = checks.length - passed
  const failedNames = new Set(checks.filter((item) => !item.ok).map((item) => item.name))
  const expectedFailures = [...SELF_TEST_EXPECTED_FAILURES]
  const requiredPasses = [...SELF_TEST_REQUIRED_PASSES]
  const expectedFailuresMissing = expectedFailures.filter((name) => !failedNames.has(name))
  const expectedFailuresPassed = expectedFailures.filter((name) =>
    checks.some((item) => item.name === name && item.ok))
  const requiredNotOk = requiredPasses.filter((name) =>
    !checks.some((item) => item.name === name && item.ok))
  const unexpectedFailures = [...failedNames]
    .filter((name) => !SELF_TEST_EXPECTED_FAILURES.has(name))
  return {
    schema: 'a05-self-test-v1',
    ok: checks.length === 9 && passed === 6 && failed === 3 &&
      expectedFailuresMissing.length === 0 &&
      expectedFailuresPassed.length === 0 &&
      requiredNotOk.length === 0 &&
      unexpectedFailures.length === 0,
    total: checks.length,
    passed,
    failed,
    registeredCheckNames: CHECK_NAMES.size,
    auditedCallSites: audit?.seen ?? 0,
    expectedFailures,
    requiredPasses,
    expectedFailuresMissing,
    expectedFailuresPassed,
    requiredNotOk,
    unexpectedFailures,
  }
}

if (process.env.A05_SAFE_OUTPUT_SELF_TEST === '1') {
  // 扫描前输出自检：响应 message、解析结果、异常消息和任意自由文本
  // 都不得进入 stdout/stderr。只有固定分类、数字和关联号可以出现。
  const sentinel = process.env.A05_SELF_TEST_SENTINEL || 'A05-SELF-SECRET'
  const fake = {
    status: 500,
    json: {
      code: 49999,
      message: `response ${sentinel}`,
      data: { code: 49998, message: `nested ${sentinel}` },
    },
  }
  check('输出自检响应失败', false, safeError(fake))
  check('输出自检解析失败', false, `parsed ${sentinel}`)
  const detailProbe = formatDetail({ [`key-${sentinel}`]: sentinel })
  check('输出自检 detail 未知键不回显',
    detailProbe === ' :: field=invalid', { match: detailProbe === ' :: field=invalid' })

  const maliciousFolderId = `A05-FOLDER-${sentinel}`
  const rejectedName = safeCheckName(`读取目录范围 ${maliciousFolderId}`)
  check('输出自检恶意 folderId 名称被拒绝',
    rejectedName.registered === false && rejectedName.name === '未登记检查项',
    { match: rejectedName.registered === false })
  const folderLabel = directoryScopeLabel(maliciousFolderId)
  check('输出自检恶意 folderId 使用固定目录标签',
    folderLabel === '读取目录范围', { match: folderLabel === '读取目录范围' })

  const validIndexLabel = materialFileIndexLabel(0, 3)
  check('输出自检合法 file.index 使用固定标签',
    validIndexLabel === '读取原包文件' && !/[0-9]/.test(validIndexLabel),
    { match: validIndexLabel === '读取原包文件' && !/[0-9]/.test(validIndexLabel) })
  const invalidIndexes = [
    '1', '1.0', 1.5, -1, 3, 1_000_001, NaN, Infinity, null, undefined, true, false,
    {}, [], `1-${sentinel}`,
  ]
  const attemptsBefore = materialFileFetchAttempts
  const rejectedIndexes = invalidIndexes.map((value) => prepareMaterialFile(value, 3))
  check('输出自检非法 file.index 请求前失败关闭',
    rejectedIndexes.every((value) => value === null) &&
    materialFileFetchAttempts === attemptsBefore,
    {
      match: rejectedIndexes.every((value) => value === null) &&
        materialFileFetchAttempts === attemptsBefore,
    })

  const audit = auditCheckNameLiterals()
  check('输出自检检查名称为固定登记文本',
    audit.ok, { match: audit.ok, count: audit.seen })

  try {
    must('输出自检场景异常', false, safeError(fake))
  } catch {
    console.error(`输出自检异常路径 category=scenario-exception run=${RUN_CORRELATION}`)
  }
  const selfTest = evaluateSelfTest(audit)
  writeResultFile(null, selfTest)
  console.log(`A05 output self-test: ${selfTest.passed} PASS / ${selfTest.failed} FAIL / ${selfTest.total} total run=${RUN_CORRELATION}`)
  if (!selfTest.ok) {
    for (const name of selfTest.requiredNotOk) {
      console.error(`::error::A05 输出自检 required-not-ok ${name}`)
    }
    for (const name of selfTest.expectedFailuresMissing) {
      console.error(`::error::A05 输出自检 expected-failure-missing ${name}`)
    }
    for (const name of selfTest.expectedFailuresPassed) {
      console.error(`::error::A05 输出自检 expected-failure-passed ${name}`)
    }
    if (selfTest.unexpectedFailures.length > 0) {
      console.error('::error::A05 输出自检 unexpected-failure')
    }
    console.error(`::error::A05 输出自检关键断言失败 category=self-test run=${RUN_CORRELATION}`)
    process.exit(1)
  }
  console.log(`status=clean selfTest=a05-output run=${RUN_CORRELATION}`)
  process.exit(0)
}

if (!PASSWORD || !ADMIN_USERNAME || !ADMIN_PASSWORD) {
  console.error(`A05 缺少必要环境变量 category=configuration run=${RUN_CORRELATION}`)
  process.exit(2)
}
mkdirSync(ARTIFACT, { recursive: true })

async function api(method, requestPath, options = {}) {
  const headers = { Accept: 'application/json' }
  if (options.body !== undefined) headers['Content-Type'] = 'application/json'
  if (options.token) headers.Authorization = `Bearer ${options.token}`
  try {
    const response = await fetch(API + requestPath, {
      method,
      headers,
      body: options.body === undefined ? undefined : JSON.stringify(options.body),
    })
    const bytes = Buffer.from(await response.arrayBuffer())
    if (options.raw) return { status: response.status, bytes, headers: response.headers }
    let json = null
    if (bytes.length > 0) {
      try { json = JSON.parse(bytes.toString('utf8')) } catch { /* non-JSON response */ }
    }
    return { status: response.status, json, bytes, headers: response.headers }
  } catch {
    return { status: 0, json: null, bytes: Buffer.alloc(0), transportError: 'transport-error' }
  }
}

function tokenOf(response) {
  const data = dataOf(response?.json)
  return data?.accessToken ?? data?.access_token ?? null
}

async function loginAdmin() {
  const login = await api('POST', '/api/v1/auth/login', {
    body: { username: ADMIN_USERNAME, password: ADMIN_PASSWORD },
  })
  must('A05 管理员登录', login.status === 200, safeError(login))
  const token = tokenOf(login)
  must('A05 管理员取得 accessToken', Boolean(token))
  return token
}

async function createAccountA(adminToken) {
  const response = await api('POST', '/api/v1/admin/users', {
    token: adminToken,
    body: {
      username: accountA,
      email: emailA,
      password: PASSWORD,
      displayName: 'A05 合成甲',
      role: 'user',
    },
  })
  must('管理员创建合成账号甲', response.status === 201, safeError(response))
  const login = await api('POST', '/api/v1/auth/login', {
    body: { username: accountA, password: PASSWORD },
  })
  must('合成账号甲登录', login.status === 200, safeError(login))
  const token = tokenOf(login)
  must('合成账号甲取得 accessToken', Boolean(token))
  return token
}

async function createSecondAccount(adminToken) {
  const response = await api('POST', '/api/v1/admin/users', {
    token: adminToken,
    body: {
      username: accountB,
      email: emailB,
      displayName: 'A05 合成乙',
      password: PASSWORD,
      role: 'user',
    },
  })
  must('管理员创建合成账号乙', response.status === 201, safeError(response))
  const login = await api('POST', '/api/v1/auth/login', {
    body: { username: accountB, password: PASSWORD },
  })
  must('合成账号乙登录', login.status === 200, safeError(login))
  const token = tokenOf(login)
  must('合成账号乙取得 accessToken', Boolean(token))
  return token
}

async function listFolders(token) {
  const response = await api('GET', '/api/v1/native-notes/folders', { token })
  must('读取目录索引', response.status === 200, safeError(response))
  return dataOf(response.json) ?? []
}

async function listDirectory(token, folderId, includeDescendants = true) {
  const query = new URLSearchParams({
    includeDescendants: String(includeDescendants),
    offset: '0',
    limit: '50',
  })
  if (folderId) query.set('folderId', folderId)
  const response = await api('GET', `/api/v1/native-notes/directory?${query}`, { token })
  if (folderId) must('读取目录范围', response.status === 200, safeError(response))
  else must('读取根目录范围', response.status === 200, safeError(response))
  return dataOf(response.json)
}

function findFolder(folders, name, parentFolderId = null) {
  return folders.find((folder) =>
    folder.name === name && (folder.parentFolderId ?? null) === parentFolderId)
}

async function resolveFolder(token, name, parentFolderId = null) {
  const folder = findFolder(await listFolders(token), name, parentFolderId)
  must('目录索引包含目标目录', Boolean(folder))
  return folder
}

function prepareMaterialFile(rawIndex, fileCount) {
  const fileIndex = validateFileIndex(rawIndex, fileCount)
  if (fileIndex !== null) materialFileFetchAttempts += 1
  return fileIndex
}

async function readMaterialFile(token, versionId, rawIndex, fileCount) {
  const fileIndex = prepareMaterialFile(rawIndex, fileCount)
  must('原包文件序号有效', fileIndex !== null, { match: fileIndex !== null })
  const response = await api(
    'GET', `/api/v1/native-notes/versions/${versionId}/files/${fileIndex}`,
    { token, raw: true })
  return { fileIndex, response }
}

async function materialIdentity(token, noteId) {
  const current = await api('GET', `/api/v1/native-notes/${noteId}/current`, { token })
  must('读取笔记当前版本', current.status === 200, safeError(current))
  const version = dataOf(current.json)
  const versionId = version.upload.versionId
  const uploadFiles = version.upload.files
  must('原包文件清单可用',
    Array.isArray(uploadFiles) && uploadFiles.length <= MAX_MATERIAL_FILES,
    { count: Array.isArray(uploadFiles) ? uploadFiles.length : 0 })
  const hash = createHash('sha256')
  hash.update(version.inputJson)
  hash.update('\n')
  hash.update(version.manifestJson)
  const files = []
  for (const file of uploadFiles) {
    const { fileIndex, response: downloaded } = await readMaterialFile(
      token, versionId, file?.index, uploadFiles.length)
    must('读取原包文件', downloaded.status === 200,
      { status: downloaded.status })
    must('原包文件长度与清单一致',
      downloaded.bytes.length === file.sizeBytes,
      { expected: file.sizeBytes, actual: downloaded.bytes.length })
    must('原包文件 SHA-256 与清单一致',
      sha256(downloaded.bytes) === file.sha256,
      { match: sha256(downloaded.bytes) === file.sha256 })
    hash.update(`\n${fileIndex}:${file.sha256}:${downloaded.bytes.length}:`)
    hash.update(downloaded.bytes)
    files.push({
      index: fileIndex,
      path: file.path,
      kind: file.kind,
      sha256: file.sha256,
      sizeBytes: file.sizeBytes,
    })
  }
  return {
    noteId,
    versionId,
    inputSha256: sha256(Buffer.from(version.inputJson, 'utf8')),
    manifestSha256: sha256(Buffer.from(version.manifestJson, 'utf8')),
    contentSha256: hash.digest('hex'),
    files,
  }
}

async function recycleNoteViaApi(token, noteId) {
  const response = await api('POST',
    `/api/v1/native-notes/mcp/notes/${noteId}/recycle`, {
      token,
      body: { requestId: randomUUID(), expectedRevision: null },
    })
  must('API 将笔记移入回收站', response.status === 200, safeError(response))
  return dataOf(response.json)
}

async function restoreNoteViaApi(token, noteId) {
  const response = await api('POST',
    `/api/v1/native-notes/mcp/notes/${noteId}/restore`, {
      token,
      body: { requestId: randomUUID(), expectedRevision: null },
    })
  must('API 从回收站恢复笔记', response.status === 200, safeError(response))
  return dataOf(response.json)
}

function browserContext(browser) {
  return browser.newContext({ viewport: { width: 1440, height: 1100 }, hasTouch: true })
}

async function openBrowserPage(browser, label) {
  const safeLabel = SESSION_LABELS.has(label) ? label : 'session-unknown'
  const context = await browserContext(browser)
  await context.addInitScript(({ base }) => {
    localStorage.setItem('pim.apiBase', base)
  }, { base: API })
  const page = await context.newPage()
  page.setDefaultTimeout(30_000)
  page.on('pageerror', () => console.error(
    `pageerror category=runtime-error ${safeLabel} run=${RUN_CORRELATION}`))
  page.on('dialog', (dialog) => void dialog.accept())
  return { context, page }
}

async function login(page, username) {
  activePage = page
  await page.goto(`${WEB}/native-notes`, { waitUntil: 'domcontentloaded' })
  await page.getByLabel('用户名或邮箱').waitFor()
  await page.getByLabel('用户名或邮箱').fill(username)
  await page.getByLabel('密码').fill(PASSWORD)
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForURL(/\/(native-notes|today)/, { timeout: 30_000 })
  if (!page.url().includes('/native-notes')) {
    await page.goto(`${WEB}/native-notes`, { waitUntil: 'domcontentloaded' })
  }
  await page.getByRole('heading', { name: '根目录', exact: true }).waitFor()
}

async function screenshot(page, name) {
  await page.screenshot({ path: path.join(ARTIFACT, name), fullPage: true })
}

async function createFolderViaUi(page, name) {
  await page.getByRole('button', { name: '新建文件夹', exact: true }).click()
  const dialog = page.getByRole('dialog')
  await dialog.waitFor()
  must('新建文件夹使用独立悬浮窗',
    await dialog.getByRole('heading', { name: '新建文件夹', exact: true }).count() === 1)
  await dialog.getByLabel('新建文件夹名称').fill(name)
  await dialog.getByRole('button', { name: '创建文件夹', exact: true }).click()
  await page.getByText(`已新建文件夹“${name}”。`).waitFor()
  await dialog.waitFor({ state: 'detached' })
}

async function enterFolder(page, name) {
  await page.getByRole('button', { name, exact: true }).click()
  await page.getByRole('heading', { name, exact: true }).waitFor()
}

async function createNoteViaUi(page, title, body) {
  await page.getByRole('button', { name: '新建笔记', exact: true }).first().click()
  await page.getByRole('heading', { name: '新建笔记', exact: true }).waitFor()
  await page.getByLabel('笔记标题', { exact: true }).fill(title)
  await page.getByLabel('正文块 1', { exact: true }).fill(body)
  await page.getByLabel('确认保存到当前服务器', { exact: true }).check()
  await page.getByRole('button', { name: '保存笔记', exact: true }).first().click()
  await page.waitForURL(/[?&]note=/, { timeout: 60_000 })
  const noteId = new URL(page.url()).searchParams.get('note')
  must('保存后 URL 含 noteId', Boolean(noteId))
  await page.locator(`article[data-note-id="${noteId}"]`).waitFor()
  return noteId
}

async function openFolderById(page, folderId, expectedName) {
  await page.goto(`${WEB}/native-notes?folder=${folderId}`, { waitUntil: 'domcontentloaded' })
  await page.getByRole('heading', { name: expectedName, exact: true }).waitFor()
}

async function openObjectMenuByRightClick(page, locator) {
  await locator.click({ button: 'right' })
  await page.getByRole('menu').waitFor()
}

async function openObjectMenuByKeyboard(page, locator) {
  await locator.focus()
  await page.keyboard.press('Shift+F10')
  await page.getByRole('menu').waitFor()
}

async function longPressObject(page, locator) {
  const box = await locator.boundingBox()
  must('长按对象在真实 Chromium 中可定位', Boolean(box))
  const client = await page.context().newCDPSession(page)
  const x = box.x + box.width / 2
  const y = box.y + box.height / 2
  await client.send('Input.dispatchTouchEvent', {
    type: 'touchStart',
    touchPoints: [{ x, y }],
  })
  await page.waitForTimeout(700)
  await client.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] })
  await page.getByRole('menu').waitFor({ timeout: 5_000 })
  await client.detach()
}

async function chooseObjectMenu(page, name) {
  await page.getByRole('menu').getByRole('menuitem', { name, exact: true }).click()
}

async function focusIsOn(locator) {
  await locator.page().waitForTimeout(100)
  return locator.evaluate((element) => element === document.activeElement)
}

async function moveFolderViaObjectMenu(page, folderName, targetLabel) {
  await openObjectMenuByRightClick(page, page.getByRole('button', { name: folderName, exact: true }))
  await chooseObjectMenu(page, '移动文件夹')
  const dialog = page.getByRole('dialog')
  await dialog.waitFor()
  await dialog.getByLabel('移动文件夹到').selectOption({ label: targetLabel })
  await dialog.getByRole('button', { name: '移动文件夹', exact: true }).click()
  await page.getByText(`已移动文件夹“${folderName}”，其子目录和笔记保持原身份。`).waitFor()
  await dialog.waitFor({ state: 'detached' })
}

async function moveNoteViaUi(page, noteId, title, targetLabel) {
  const card = page.locator(`article[data-note-id="${noteId}"]`)
  await card.waitFor()
  await openObjectMenuByRightClick(page, card)
  await chooseObjectMenu(page, '移动笔记')
  const dialog = page.getByRole('dialog')
  await dialog.waitFor()
  must('单篇移动使用独立悬浮窗', await dialog.getByText(title, { exact: false }).count() > 0)
  await dialog.getByLabel('移动笔记到').selectOption({ label: targetLabel })
  await dialog.getByRole('button', { name: '移动笔记', exact: true }).click()
  await page.getByText(/已移动笔记/).waitFor()
  await dialog.waitFor({ state: 'detached' })
}

async function cardSnapshot(page, noteId) {
  const card = page.locator(`article[data-note-id="${noteId}"]`)
  await card.waitFor()
  return {
    noteId,
    folderId: (await card.getAttribute('data-note-folder-id')) || null,
    actualPath: await card.getByText(/^实际位置：/).innerText(),
  }
}

async function assertDirectoryLoadsWithRecycledNote(page, token, folderId, folderName,
  activeNoteId, recycledNoteId, screenshotName) {
  if (folderId) await openFolderById(page, folderId, folderName)
  else {
    await page.goto(`${WEB}/native-notes`, { waitUntil: 'domcontentloaded' })
    await page.getByRole('heading', { name: '根目录', exact: true }).waitFor()
  }
  await page.locator(`article[data-note-id="${activeNoteId}"]`).waitFor()
  const scope = folderId ? 'folder' : 'root'
  check('存在回收笔记时笔记库正常加载',
    await page.getByText('笔记库读取失败', { exact: true }).count() === 0 &&
    await page.getByText('笔记库更新失败', { exact: true }).count() === 0,
    { scope })
  check('不显示已回收笔记',
    await page.locator(`article[data-note-id="${recycledNoteId}"]`).count() === 0,
    { scope })
  const directory = await listDirectory(token, folderId, false)
  check('目录范围先排除回收笔记再计数分页',
    directory.total === directory.items.length &&
    directory.items.every((item) => item.noteId !== recycledNoteId) &&
    directory.items.some((item) => item.noteId === activeNoteId),
    { scope, total: directory.total, items: directory.items.length })
  await screenshot(page, screenshotName)
}

async function checkRootScope(page, token, folderIds, noteIds) {
  await page.goto(`${WEB}/native-notes`, { waitUntil: 'domcontentloaded' })
  await page.getByRole('heading', { name: '根目录', exact: true }).waitFor()
  await page.getByRole('button', { name: '归档', exact: true }).waitFor()
  check('根目录当前层文件夹先于笔记', await page
    .getByRole('button', { name: '归档', exact: true })
    .evaluate((folder, noteId) => {
      const note = document.querySelector(`article[data-note-id="${noteId}"]`)
      return Boolean(note &&
        (folder.compareDocumentPosition(note) & Node.DOCUMENT_POSITION_FOLLOWING))
    }, noteIds.root))
  const rootNote = await cardSnapshot(page, noteIds.root)
  check('根目录显示直属笔记', rootNote.folderId === null)
  check('根目录直属笔记路径为根目录', rootNote.actualPath === '实际位置：根目录')
  check('根目录不显示项目内笔记',
    await page.locator(`article[data-note-id="${noteIds.project}"]`).count() === 0)
  check('根目录不显示子目录笔记',
    await page.locator(`article[data-note-id="${noteIds.child}"]`).count() === 0)
  const rootPage = await listDirectory(token, null, false)
  check('API 根目录只返回直属笔记',
    rootPage.total === 1 && rootPage.items[0]?.noteId === noteIds.root,
    { total: rootPage.total })
  check('API 根目录 folders 为当前层顶层目录',
    rootPage.folders.some((folder) => folder.folderId === folderIds.archive))
  await screenshot(page, '01-root.png')
}

async function runEdgeApiChecks(token) {
  const swagger = await api('GET', '/swagger/v1/swagger.json')
  const beginResponses = swagger.json?.paths?.['/api/v1/native-notes/versions']?.post?.responses ?? {}
  check('Test Swagger 的上传入口声明 404 目录错误',
    Boolean(beginResponses['404']), { status: swagger.status })

  const duplicateName = `同层重名-${suffix}`
  const first = await api('POST', '/api/v1/native-notes/folders', {
    token, body: { name: `  ${duplicateName}  ` },
  })
  must('API 同层首个目录创建成功', first.status === 200, safeError(first))
  const firstFolder = dataOf(first.json)
  check('API 新建目录名称去首尾空白', firstFolder?.name === duplicateName,
    { match: firstFolder?.name === duplicateName })
  const duplicate = await api('POST', '/api/v1/native-notes/folders', {
    token, body: { name: duplicateName.toUpperCase() },
  })
  check('API 同层英文大小写重名被拒绝', duplicate.status === 409, safeError(duplicate))

  const parent = await api('POST', '/api/v1/native-notes/folders', {
    token, body: { name: `移动限制-${suffix}` },
  })
  must('API 移动限制父目录创建成功', parent.status === 200, safeError(parent))
  const parentFolder = dataOf(parent.json)
  const child = await api('POST', '/api/v1/native-notes/folders', {
    token, body: { name: `移动限制子-${suffix}`, parentFolderId: parentFolder.folderId },
  })
  must('API 移动限制子目录创建成功', child.status === 200, safeError(child))
  const childFolder = dataOf(child.json)

  const selfMove = await api(
    'POST', `/api/v1/native-notes/folders/${parentFolder.folderId}/move`,
    { token, body: { parentFolderId: parentFolder.folderId } })
  check('API 拒绝目录移动到自身', selfMove.status === 400, safeError(selfMove))
  const descendantMove = await api(
    'POST', `/api/v1/native-notes/folders/${parentFolder.folderId}/move`,
    { token, body: { parentFolderId: childFolder.folderId } })
  check('API 拒绝目录移动到后代', descendantMove.status === 400, safeError(descendantMove))
}

async function run() {
  // 自检模式必须先于 Playwright 加载：workflow 静态门禁 job 不安装
  // node_modules，但必须能验证扫描前输出边界。
  const { chromium } = await import('playwright')
  const adminToken = await loginAdmin()
  const tokenA = await createAccountA(adminToken)
  const tokenB = await createSecondAccount(adminToken)
  const browser = await chromium.launch({ headless: true })
  try {
    const sessionA = await openBrowserPage(browser, 'session-a')
    const page = sessionA.page
    await login(page, accountA)

    const newFolderButton = page.getByRole('button', { name: '新建文件夹', exact: true })
    await newFolderButton.focus()
    await newFolderButton.click()
    const createEscapeDialog = page.getByRole('dialog')
    await createEscapeDialog.waitFor()
    await page.keyboard.press('Escape')
    await createEscapeDialog.waitFor({ state: 'detached' })
    check('新建文件夹 Escape 后焦点回到新建入口', await focusIsOn(newFolderButton))

    await createFolderViaUi(page, '项目')
    const project = await resolveFolder(tokenA, '项目')
    await enterFolder(page, '项目')
    await createFolderViaUi(page, '子目录')
    const childFolder = await resolveFolder(tokenA, '子目录', project.folderId)
    await enterFolder(page, '子目录')
    await page.getByText('这个文件夹还没有笔记', { exact: true }).waitFor()
    check('新建空目录列表显示空态',
      await page.getByText('这个文件夹还没有笔记', { exact: true }).count() === 1)
    const childNoteId = await createNoteViaUi(page, '子笔记', '子目录里的正文')
    const childIdentityBefore = await materialIdentity(tokenA, childNoteId)
    const childCardBefore = await cardSnapshot(page, childNoteId)
    check('目录内新建笔记实际归属子目录',
      childCardBefore.folderId === childFolder.folderId,
      { match: childCardBefore.folderId === childFolder.folderId })
    check('子笔记显示实际路径',
      childCardBefore.actualPath === '实际位置：项目 / 子目录',
      { match: childCardBefore.actualPath === '实际位置：项目 / 子目录' })

    await openFolderById(page, project.folderId, '项目')
    const projectNoteId = await createNoteViaUi(page, '项目笔记', '项目里的正文')
    const projectIdentityBefore = await materialIdentity(tokenA, projectNoteId)
    await page.goto(`${WEB}/native-notes`, { waitUntil: 'domcontentloaded' })
    await page.getByRole('heading', { name: '根目录', exact: true }).waitFor()
    const rootNoteId = await createNoteViaUi(page, '根笔记', '根目录正文')
    await page.goto(`${WEB}/native-notes`, { waitUntil: 'domcontentloaded' })
    await page.getByRole('heading', { name: '根目录', exact: true }).waitFor()

    await createFolderViaUi(page, '归档')
    const archive = await resolveFolder(tokenA, '归档')

    await openFolderById(page, project.folderId, '项目')
    const parentPage = await listDirectory(tokenA, project.folderId, true)
    check('父目录默认汇总后代笔记', parentPage.total === 2,
      { total: parentPage.total })
    const projectCard = await cardSnapshot(page, projectNoteId)
    const childCardInProject = await cardSnapshot(page, childNoteId)
    check('父目录直属笔记路径', projectCard.actualPath === '实际位置：项目',
      { match: projectCard.actualPath === '实际位置：项目' })
    check('父目录后代笔记显示完整路径',
      childCardInProject.actualPath === '实际位置：项目 / 子目录',
      { match: childCardInProject.actualPath === '实际位置：项目 / 子目录' })
    await screenshot(page, '02-parent-default.png')

    // Controlled checkbox: click and wait for the resulting directory read instead of
    // Playwright's synchronous state assertion, which can race the route update.
    await page.getByLabel('包含子文件夹笔记', { exact: true }).click()
    await page.waitForURL(/[?&]subtree=0(?:&|$)/)
    await page.locator(`article[data-note-id="${childNoteId}"]`)
      .waitFor({ state: 'detached' })
    const directPage = await listDirectory(tokenA, project.folderId, false)
    check('仅本层排除后代笔记', directPage.total === 1 &&
      directPage.items[0]?.noteId === projectNoteId, { total: directPage.total })
    check('仅本层仍显示当前层文件夹',
      directPage.folders.some((folder) => folder.folderId === childFolder.folderId))
    await screenshot(page, '03-only-layer.png')
    await page.getByLabel('包含子文件夹笔记', { exact: true }).click()
    await page.waitForURL((url) => !url.search.includes('subtree=0'))
    await page.locator(`article[data-note-id="${childNoteId}"]`).waitFor()

    await page.getByRole('navigation', { name: '目录位置' })
      .getByRole('button', { name: '笔记库', exact: true }).click()
    await page.getByRole('heading', { name: '根目录', exact: true }).waitFor()

    // Touch long-press is the confirmed mobile entry; the same object menu also
    // opens from right-click and keyboard below.
    await longPressObject(page, page.getByRole('button', { name: '项目', exact: true }))
    check('长按目录打开对象管理菜单',
      await page.getByRole('menu').getByRole('menuitem', { name: '文件夹改名', exact: true }).count() === 1)
    await chooseObjectMenu(page, '文件夹改名')
    const renameEscapeDialog = page.getByRole('dialog')
    await renameEscapeDialog.waitFor()
    await page.keyboard.press('Escape')
    await renameEscapeDialog.waitFor({ state: 'detached' })
    check('文件夹改名 Escape 后焦点回到原目录',
      await focusIsOn(page.getByRole('button', { name: '项目', exact: true })))
    await openObjectMenuByRightClick(page, page.getByRole('button', { name: '项目', exact: true }))
    await chooseObjectMenu(page, '文件夹改名')
    const renameDialog = page.getByRole('dialog')
    await renameDialog.waitFor()
    await renameDialog.getByLabel('文件夹名称').fill('项目改名')
    await renameDialog.getByRole('button', { name: '保存名称', exact: true }).click()
    await page.getByText('已将文件夹改名为“项目改名”。').waitFor()
    await renameDialog.waitFor({ state: 'detached' })
    await page.getByRole('button', { name: '项目改名', exact: true }).waitFor()
    const renamedProject = await resolveFolder(tokenA, '项目改名')
    check('目录改名后 folderId 不变', renamedProject.folderId === project.folderId)

    await openObjectMenuByKeyboard(page, page.getByRole('button', { name: '项目改名', exact: true }))
    check('Shift+F10 打开目录对象管理菜单',
      await page.getByRole('menu').getByRole('menuitem', { name: '移动文件夹', exact: true }).count() === 1)
    await page.keyboard.press('Escape')
    await page.getByRole('menu').waitFor({ state: 'detached' })
    check('目录对象菜单 Escape 后焦点回到原目录',
      await focusIsOn(page.getByRole('button', { name: '项目改名', exact: true })))

    await openObjectMenuByRightClick(page, page.getByRole('button', { name: '项目改名', exact: true }))
    await chooseObjectMenu(page, '移动文件夹')
    const cancelledMoveDialog = page.getByRole('dialog')
    await cancelledMoveDialog.waitFor()
    await cancelledMoveDialog.getByRole('button', { name: '取消', exact: true }).click()
    await cancelledMoveDialog.waitFor({ state: 'detached' })
    check('移动文件夹取消后焦点回到原目录',
      await focusIsOn(page.getByRole('button', { name: '项目改名', exact: true })))
    const afterCancel = await listFolders(tokenA)
    check('取消移动保留原父级和文件夹身份',
      afterCancel.find((folder) => folder.folderId === project.folderId)?.parentFolderId === null)

    await moveFolderViaObjectMenu(page, '项目改名', '归档')
    await page.getByRole('button', { name: '项目改名', exact: true })
      .waitFor({ state: 'detached' })
    check('文件夹移出当前视图后焦点落到目录工具栏入口',
      await focusIsOn(page.getByRole('button', { name: '新建文件夹', exact: true })))
    await enterFolder(page, '归档')
    await page.getByRole('heading', { name: '归档', exact: true }).waitFor()
    const movedChildCard = await cardSnapshot(page, childNoteId)
    check('目录移动后子笔记路径更新',
      movedChildCard.actualPath === '实际位置：归档 / 项目改名 / 子目录',
      { match: movedChildCard.actualPath === '实际位置：归档 / 项目改名 / 子目录' })
    check('目录移动后子笔记 folderId 稳定',
      movedChildCard.folderId === childFolder.folderId)
    const foldersAfterMove = await listFolders(tokenA)
    check('目录移动后子目录父级不变',
      foldersAfterMove.find((folder) => folder.folderId === childFolder.folderId)
        ?.parentFolderId === project.folderId)
    await screenshot(page, '04-folder-moved.png')

    await moveNoteViaUi(page, projectNoteId, '项目笔记', '归档')
    const archivePage = await listDirectory(tokenA, archive.folderId, true)
    const movedProjectNote = archivePage.items.find((item) => item.noteId === projectNoteId)
    check('单篇移动后实际归属归档',
      movedProjectNote?.folderId === archive.folderId,
      { match: movedProjectNote?.folderId === archive.folderId })
    check('单篇移动后路径为归档',
      movedProjectNote?.folderPath?.map((segment) => segment.name).join(' / ') === '归档')
    const projectIdentityAfter = await materialIdentity(tokenA, projectNoteId)
    check('单篇移动后原 noteId、版本与原包内容不变',
      projectIdentityAfter.contentSha256 === projectIdentityBefore.contentSha256 &&
      projectIdentityAfter.versionId === projectIdentityBefore.versionId,
      { match: projectIdentityAfter.contentSha256 === projectIdentityBefore.contentSha256 })

    await openFolderById(page, archive.folderId, '归档')
    await page.getByRole('heading', { name: '归档', exact: true }).waitFor()
    const archiveDefault = await listDirectory(tokenA, archive.folderId, true)
    check('归档默认汇总直属与后代笔记', archiveDefault.total === 2,
      { total: archiveDefault.total })
    const childCardFinal = await cardSnapshot(page, childNoteId)
    check('归档默认视图显示后代完整路径',
      childCardFinal.actualPath === '实际位置：归档 / 项目改名 / 子目录',
      { match: childCardFinal.actualPath === '实际位置：归档 / 项目改名 / 子目录' })
    await page.getByLabel('包含子文件夹笔记', { exact: true }).click()
    await page.waitForURL(/[?&]subtree=0(?:&|$)/)
    await page.locator(`article[data-note-id="${childNoteId}"]`)
      .waitFor({ state: 'detached' })
    const archiveOnly = await listDirectory(tokenA, archive.folderId, false)
    check('归档仅本层只剩直属笔记', archiveOnly.total === 1 &&
      archiveOnly.items[0]?.noteId === projectNoteId, { total: archiveOnly.total })
    await page.getByLabel('包含子文件夹笔记', { exact: true }).click()
    await page.waitForURL((url) => !url.search.includes('subtree=0'))
    await page.locator(`article[data-note-id="${childNoteId}"]`).waitFor()

    await checkRootScope(page, tokenA, {
      project: project.folderId,
      child: childFolder.folderId,
      archive: archive.folderId,
    }, {
      root: rootNoteId,
      project: projectNoteId,
      child: childNoteId,
    })

    const rootOpenButton = page.locator(`article[data-note-id="${rootNoteId}"]`).locator('button').first()
    await rootOpenButton.focus()
    await page.keyboard.press('Shift+F10')
    await page.getByRole('menu').waitFor()
    await page.keyboard.press('Escape')
    await page.getByRole('menu').waitFor({ state: 'detached' })
    check('笔记对象菜单 Escape 后焦点回到打开按钮', await focusIsOn(rootOpenButton))

    await rootOpenButton.focus()
    await page.keyboard.press('Shift+F10')
    await chooseObjectMenu(page, '移动笔记')
    const noteMoveEscapeDialog = page.getByRole('dialog')
    await noteMoveEscapeDialog.waitFor()
    await page.keyboard.press('Escape')
    await noteMoveEscapeDialog.waitFor({ state: 'detached' })
    check('单篇移动 Escape 后焦点回到打开按钮', await focusIsOn(rootOpenButton))

    await moveNoteViaUi(page, rootNoteId, '根笔记', '归档')
    await page.locator(`article[data-note-id="${rootNoteId}"]`)
      .waitFor({ state: 'detached' })
    check('单篇笔记移出当前视图后焦点落到目录工具栏入口',
      await focusIsOn(page.getByRole('button', { name: '新建文件夹', exact: true })))

    // Regression for the reviewed root-draft bug: a draft created with no folder
    // must stay root even when reopened while a named folder is current.
    const rootDraftTitle = `根草稿跨目录-${suffix}`
    const beginBodies = []
    page.on('request', (request) => {
      if (request.method() !== 'POST') return
      try {
        if (new URL(request.url()).pathname === '/api/v1/native-notes/versions') {
          beginBodies.push(request.postDataJSON())
        }
      } catch { /* non-JSON request is not the begin call */ }
    })
    await page.getByRole('button', { name: /新建笔记/ }).first().click()
    await page.getByRole('heading', { name: '新建笔记', exact: true }).waitFor()
    await page.getByLabel('笔记标题', { exact: true }).fill(rootDraftTitle)
    await page.getByLabel('正文块 1').fill('根草稿在命名目录重开后仍应归根')
    await page.waitForFunction((title) =>
      Object.entries(localStorage).some(([key, value]) =>
        key.includes('nativeNoteDraft') && String(value).includes(title)), rootDraftTitle)
    await page.getByRole('button', { name: '归档', exact: true }).click()
    await page.getByRole('heading', { name: '归档', exact: true }).waitFor()
    const rootDraftCard = page.locator(`[data-draft-title="${rootDraftTitle}"]`)
    await rootDraftCard.waitFor()
    await rootDraftCard.getByRole('button', { name: '继续编辑', exact: true }).click()
    await page.waitForURL((url) => !url.search.includes('folder='))
    await page.getByRole('heading', { name: '根目录', exact: true }).waitFor()
    check('命名目录重开根草稿后回到根目录',
      !new URL(page.url()).searchParams.has('folder'))
    check('根草稿重开后编辑器恢复原标题',
      await page.getByLabel('笔记标题', { exact: true }).inputValue() === rootDraftTitle)
    await page.getByLabel('确认保存到当前服务器', { exact: true }).check()
    await page.getByRole('button', { name: '保存笔记', exact: true }).first().click()
    await page.waitForURL(/[?&]note=/, { timeout: 60_000 })
    const savedRootDraftNoteId = new URL(page.url()).searchParams.get('note')
    must('根草稿首次保存生成 noteId', Boolean(savedRootDraftNoteId))
    check('根草稿首次保存请求已捕获', beginBodies.length === 1,
      { count: beginBodies.length })
    const savedRootDraftBody = beginBodies.at(-1) ?? {}
    check('根草稿首次保存不发送命名目录归属',
      savedRootDraftBody.folderId == null,
      { match: savedRootDraftBody.folderId == null })
    const rootAfterDraft = await listDirectory(tokenA, null, false)
    const savedRootDraft = rootAfterDraft.items.find((item) =>
      item.noteId === savedRootDraftNoteId)
    check('根草稿首次保存后实际归属根目录',
      savedRootDraft?.folderId == null && savedRootDraft?.noteId === savedRootDraftNoteId,
      { match: savedRootDraft?.folderId == null })
    await page.locator(`article[data-note-id="${savedRootDraftNoteId}"]`).waitFor()
    await screenshot(page, '07-root-draft-regression.png')

    const childIdentityAfter = await materialIdentity(tokenA, childNoteId)
    const repeatedComplete = await api(
      'POST', `/api/v1/native-notes/versions/${childIdentityBefore.versionId}/complete`,
      { token: tokenA })
    check('重复 complete 成功', repeatedComplete.status === 200, safeError(repeatedComplete))
    const afterRepeatedComplete = await listDirectory(tokenA, childFolder.folderId, false)
    check('重复 complete 不改变实际归属',
      afterRepeatedComplete.total === 1 &&
      afterRepeatedComplete.items[0]?.noteId === childNoteId &&
      afterRepeatedComplete.items[0]?.folderId === childFolder.folderId,
      {
        total: afterRepeatedComplete.total,
        match: afterRepeatedComplete.items[0]?.folderId === childFolder.folderId,
      })
    const childIdentityAfterComplete = await materialIdentity(tokenA, childNoteId)
    check('移动后原 noteId、版本与原包内容不变',
      childIdentityAfter.contentSha256 === childIdentityBefore.contentSha256 &&
      childIdentityAfter.versionId === childIdentityBefore.versionId,
      { match: childIdentityAfter.contentSha256 === childIdentityBefore.contentSha256 })
    check('重复 complete 后原包内容不变',
      childIdentityAfterComplete.contentSha256 === childIdentityBefore.contentSha256 &&
      childIdentityAfterComplete.versionId === childIdentityBefore.versionId)

    const sessionA2 = await openBrowserPage(browser, 'session-a2')
    await login(sessionA2.page, accountA)
    await openFolderById(sessionA2.page, archive.folderId, '归档')
    const secondRead = await cardSnapshot(sessionA2.page, childNoteId)
    check('同账号第二会话读回同一 noteId', secondRead.noteId === childNoteId)
    check('同账号第二会话读回同一 folderId',
      secondRead.folderId === childFolder.folderId,
      { match: secondRead.folderId === childFolder.folderId })
    check('同账号第二会话读回同一实际路径',
      secondRead.actualPath === '实际位置：归档 / 项目改名 / 子目录',
      { match: secondRead.actualPath === '实际位置：归档 / 项目改名 / 子目录' })
    await screenshot(sessionA2.page, '05-second-session.png')

    const sessionB = await openBrowserPage(browser, 'session-b')
    await login(sessionB.page, accountB)
    await sessionB.page.getByText('还没有原生笔记', { exact: true }).waitFor()
    check('账号乙根目录看不到甲的归档',
      await sessionB.page.getByRole('button', { name: '归档', exact: true }).count() === 0)
    check('账号乙根目录看不到甲的根笔记',
      await sessionB.page.locator(`article[data-note-id="${rootNoteId}"]`).count() === 0)
    check('账号乙根目录看不到甲的子笔记',
      await sessionB.page.locator(`article[data-note-id="${childNoteId}"]`).count() === 0)
    await screenshot(sessionB.page, '06-account-b.png')
    const foldersB = await listFolders(tokenB)
    check('账号乙目录索引为空', foldersB.length === 0, { count: foldersB.length })
    const foreignFolder = await api(
      'GET', `/api/v1/native-notes/directory?folderId=${archive.folderId}`, { token: tokenB })
    check('账号乙不能读取甲目录', foreignFolder.status === 404,
      safeError(foreignFolder))
    const foreignMove = await api(
      'PUT', `/api/v1/native-notes/${childNoteId}/folder`,
      { token: tokenB, body: { folderId: null } })
    check('账号乙不能移动甲笔记', foreignMove.status === 404, safeError(foreignMove))
    const foreignCreate = await api('POST', '/api/v1/native-notes/folders', {
      token: tokenB, body: { name: '入侵目录', parentFolderId: archive.folderId },
    })
    check('账号乙不能把目录建到甲目录下', foreignCreate.status === 404,
      safeError(foreignCreate))
    const foreignFolderMove = await api(
      'POST', `/api/v1/native-notes/folders/${archive.folderId}/move`,
      { token: tokenB, body: { parentFolderId: null } })
    check('账号乙不能移动甲目录', foreignFolderMove.status === 404,
      safeError(foreignFolderMove))

    // A delayed rename response must not close the dialog opened after the old
    // rename window was dismissed. Playwright holds the real PATCH response
    // until the newer create dialog is open and typed into.
    await page.goto(`${WEB}/native-notes`, { waitUntil: 'domcontentloaded' })
    await page.getByRole('heading', { name: '根目录', exact: true }).waitFor()
    const delayedFolderName = `延迟目录-${suffix}`
    const delayedRenameName = `延迟目录改名-${suffix}`
    await createFolderViaUi(page, delayedFolderName)
    let releaseRename = () => {}
    let signalRenameArrived = () => {}
    const renameArrived = new Promise((resolve) => { signalRenameArrived = resolve })
    const renameHeld = new Promise((resolve) => { releaseRename = resolve })
    const renamePattern = '**/api/v1/native-notes/folders/*'
    await page.route(renamePattern, async (route) => {
      if (route.request().method() !== 'PATCH') return route.fallback()
      const response = await route.fetch()
      signalRenameArrived()
      await renameHeld
      await route.fulfill({ response })
    })
    await openObjectMenuByRightClick(page,
      page.getByRole('button', { name: delayedFolderName, exact: true }))
    await chooseObjectMenu(page, '文件夹改名')
    const delayedRenameDialog = page.getByRole('dialog')
    await delayedRenameDialog.waitFor()
    await delayedRenameDialog.getByLabel('文件夹名称').fill(delayedRenameName)
    await delayedRenameDialog.getByRole('button', { name: '保存名称', exact: true }).click()
    await renameArrived
    await page.keyboard.press('Escape')
    await delayedRenameDialog.waitFor({ state: 'detached' })
    check('延迟改名 Escape 后焦点回到原目录',
      await focusIsOn(page.getByRole('button', { name: delayedFolderName, exact: true })))
    await page.getByRole('button', { name: '新建文件夹', exact: true }).click()
    const newerCreateDialog = page.getByRole('dialog')
    await newerCreateDialog.waitFor()
    const newerFolderName = `后续新建-${suffix}`
    await newerCreateDialog.getByLabel('新建文件夹名称').fill(newerFolderName)
    await newerCreateDialog.getByLabel('新建文件夹名称').focus()
    releaseRename()
    await page.getByText(`已将文件夹改名为“${delayedRenameName}”。`).waitFor()
    check('旧改名回包不关闭随后打开的新建窗', await newerCreateDialog.isVisible())
    check('旧改名回包不清空新弹窗名称',
      await newerCreateDialog.getByLabel('新建文件夹名称').inputValue() === newerFolderName)
    check('旧改名回包不抢走新弹窗焦点',
      await newerCreateDialog.getByLabel('新建文件夹名称')
        .evaluate((element) => element === document.activeElement))
    await newerCreateDialog.getByRole('button', { name: '取消', exact: true }).click()
    await newerCreateDialog.waitFor({ state: 'detached' })
    await page.unroute(renamePattern)

    // Recycled notes must be filtered before directory totals and paging; otherwise
    // opening a directory that still contains one shows "笔记库读取失败".
    const recycledRootTitle = `回收根笔记-${suffix}`
    const recycledRootNoteId = await createNoteViaUi(page, recycledRootTitle,
      '这篇根笔记会被回收，但活动笔记必须仍能加载')
    await recycleNoteViaApi(tokenA, recycledRootNoteId)
    await assertDirectoryLoadsWithRecycledNote(page, tokenA, null, null,
      savedRootDraftNoteId, recycledRootNoteId, '08-root-with-recycled.png')
    await restoreNoteViaApi(tokenA, recycledRootNoteId)
    await page.goto(`${WEB}/native-notes`, { waitUntil: 'domcontentloaded' })
    await page.getByRole('heading', { name: '根目录', exact: true }).waitFor()
    const restoredRootCard = await cardSnapshot(page, recycledRootNoteId)
    check('回收根笔记恢复后仍实际归属根目录',
      restoredRootCard.folderId === null &&
      restoredRootCard.actualPath === '实际位置：根目录',
      { match: restoredRootCard.folderId === null && restoredRootCard.actualPath === '实际位置：根目录' })

    await openFolderById(page, archive.folderId, '归档')
    const recycledArchiveTitle = `回收归档笔记-${suffix}`
    const recycledArchiveNoteId = await createNoteViaUi(page, recycledArchiveTitle,
      '这篇归档笔记会被回收，但活动笔记必须仍能加载')
    const recycledArchiveIdentity = await materialIdentity(tokenA, recycledArchiveNoteId)
    await recycleNoteViaApi(tokenA, recycledArchiveNoteId)
    await assertDirectoryLoadsWithRecycledNote(page, tokenA, archive.folderId, '归档',
      projectNoteId, recycledArchiveNoteId, '09-folder-with-recycled.png')
    await restoreNoteViaApi(tokenA, recycledArchiveNoteId)
    await openFolderById(page, archive.folderId, '归档')
    const restoredArchiveCard = await cardSnapshot(page, recycledArchiveNoteId)
    check('回收目录笔记恢复后仍实际归属归档',
      restoredArchiveCard.folderId === archive.folderId &&
      restoredArchiveCard.actualPath === '实际位置：归档',
      { match: restoredArchiveCard.folderId === archive.folderId && restoredArchiveCard.actualPath === '实际位置：归档' })
    const recycledArchiveAfter = await materialIdentity(tokenA, recycledArchiveNoteId)
    check('回收恢复后原 noteId、版本与原包内容不变',
      recycledArchiveAfter.versionId === recycledArchiveIdentity.versionId &&
      recycledArchiveAfter.contentSha256 === recycledArchiveIdentity.contentSha256)

    await runEdgeApiChecks(tokenA)

    writeFileSync(path.join(ARTIFACT, 'identities.json'), JSON.stringify({
      accounts: { a: accountA, b: accountB },
      folders: {
        project: project.folderId,
        child: childFolder.folderId,
        archive: archive.folderId,
      },
      notes: {
        root: rootNoteId,
        project: projectNoteId,
        child: childNoteId,
        rootDraft: savedRootDraftNoteId,
        recycledRoot: recycledRootNoteId,
        recycledArchive: recycledArchiveNoteId,
      },
      projectIdentityBefore,
      projectIdentityAfter,
      childIdentityBefore,
      childIdentityAfter,
      childIdentityAfterComplete,
      childCardBefore,
      childCardFinal,
      secondRead,
      rootDraftBeginBody: savedRootDraftBody,
      recycledArchiveIdentity,
    }, null, 2))
  } finally {
    await browser.close()
  }
}

let scenarioError = null
try {
  await run()
} catch (error) {
  scenarioError = error
  check('目录浏览器验收场景完成', false, { category: 'scenario-error' })
  try {
    if (activePage) await screenshot(activePage, '99-failure.png')
  } catch { /* screenshot is best effort */ }
} finally {
  const passed = checks.filter((item) => item.ok).length
  const failed = checks.length - passed
  writeResultFile(scenarioError ? 'scenario-failed' : null)
  console.log(`\nA05 browser acceptance: ${passed} PASS / ${failed} FAIL / ${checks.length} total run=${RUN_CORRELATION}`)
  process.exitCode = failed === 0 && scenarioError === null ? 0 : 1
}
