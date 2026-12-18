/*
 * Q01 / WO-Q01-AUTH-SCOPE Web-only 认证与用户生命周期验收（characterization acceptance）：
 * 在一次性 PostgreSQL + 同 head API + 同 head Web 构建上，用两个真实 Chromium
 * 上下文验证管理员创建普通用户、普通用户越权拦截、角色升降后同会话刷新
 * `/api/v1/auth/me` 权限变化、停用后 401 回登录页、重新启用后再次登录，
 * 以及无自助注册入口。
 *
 * 与 qa-first-admin.mjs 的分工：既有脚本覆盖首次管理员、创建第二账号和
 * 停用后独立上下文登录；本脚本保留普通用户浏览器上下文，逐一验证角色
 * 升降后的 auth/me 刷新、同会话权限收起/授予、停用后的 401 会话清理
 * 和重新启用后的恢复登录。产品行为直接通过时本片按 characterization
 * acceptance 交付（产品差量为零）；任一具名行为失败即保留 RED 输出，
 * 不修改产品源码来让脚本变绿。
 *
 * 运行前（隔离环境，禁止指向生产库 pim_prod）：
 *   - 真 API + 真空 PostgreSQL 已启动，preview 以 PIM_API_TARGET 指向该 API；
 *   - 空库启动日志里的 bootstrap token 已提取到 PIM_BOOTSTRAP_TOKEN；
 *   - PIM_QA_PASSWORD / PIM_QA_MEMBER_PASSWORD 为本轮合成密码（600 文件或进程内存）；
 *   - PIM_QA_DB_LABEL 为一次性数据库名（禁止含 prod），仅作隔离标识回显；
 *   - PIM_QA_HEAD 为本轮构建的完整 40 位 git SHA（必填），用于核 web-version.json；
 *   - PIM_QA_EXPECTED_API_VERSION 为同次隔离启动回执里的 API 版本串（必填）。
 * 同实例证明（第五轮裁决 Important 1）：写前必须持有与本轮启动绑定的可信
 * 回执（PIM_QA_INSTANCE_RECEIPT），才能证明直连 API、preview 转发目标与随
 * 后初始化 POST 同在一次进程实例与同一实际数据库上。版本、checkedAt 快照
 * 时刻与 needsSetup 都不是实例/数据库身份：同版、同快照、两路空库的不同
 * 实例在这些字段上可以完全相同。无回执、回执不完整、或回执与双路只读表面
 * （版本/webSha/webBuiltAt/空库状态/web-version gitSha/环回）任一不符时，
 * 在填凭据、发出初始化 POST 之前即 BLOCKED（退出码 2）停写、初始化请求数
 * 为零——绝不以版本相等冒充同实例。本脚本不虚构匿名回执端点或回显头；
 * 回执的产生面与归属由 Home 裁决（回执契约见 assertIsolatedStackPrecheck）。
 * 环境变量：
 *   PIM_QA_BASE            Web preview origin（默认 http://127.0.0.1:4173）
 *   PIM_QA_API_BASE        API origin（默认 PIM_API_TARGET 或 http://127.0.0.1:5999）
 *   PIM_BOOTSTRAP_TOKEN    一次性初始化 token（只进进程内存，绝不打印）
 *   PIM_QA_PASSWORD        合成管理员密码（绝不打印）
 *   PIM_QA_MEMBER_PASSWORD 合成普通用户密码（缺省回落 PIM_QA_PASSWORD）
 *   PIM_QA_HEAD            本轮完整 git SHA（必填，40 位十六进制）
 *   PIM_QA_EXPECTED_API_VERSION 启动回执中的 API 版本串（必填）
 *   PIM_QA_INSTANCE_RECEIPT 同次隔离启动回执 JSON（必填，见上文回执契约）
 *   PIM_QA_EXPECTED_INSTANCE_ID 本轮期望实例标识（必填，须与回执一致）
 *   PIM_QA_DB_LABEL 为本轮期望实际数据库名（必填，须与回执一致）
 *   PIM_QA_ADMIN_USERNAME  默认 qa-q01-lifecycle-admin
 *   PIM_QA_MEMBER_USERNAME 默认 qa-q01-lifecycle-member
 *   PIM_QA_CHROMIUM_EXECUTABLE 可选显式 Chromium 路径
 *
 * 日志只输出具名断言与安全分类字段（方法、路径、HTTP 状态、角色枚举、
 * 用户 ID 布尔匹配、token 是否存在的布尔值、错误计数），不输出 token、
 * 密码、Cookie、响应正文、实例绑定值或凭据散列。未知字段一律丢弃。
 * 自检：PIM_QA_SAFE_OUTPUT_SELF_TEST=1 或 --self-test（不启动浏览器，
 * 应打印 status=clean selfTest=q01-auth-lifecycle-output）。
 * 缺失必需环境、非环回地址或已识别的栈不符（同版不同实例/错 DB）时，
 * 一律以退出码 2 按 BLOCKED 停止，不降级为 mock，也不落入通用 FAIL。
 */
import { chromium, request } from 'playwright'

const BASE = (process.env.PIM_QA_BASE ?? 'http://127.0.0.1:4173').replace(/\/+$/, '')
const API_BASE = (process.env.PIM_QA_API_BASE ?? process.env.PIM_API_TARGET ?? 'http://127.0.0.1:5999').replace(/\/+$/, '')
const TOKEN = process.env.PIM_BOOTSTRAP_TOKEN ?? ''
const ADMIN_USER = process.env.PIM_QA_ADMIN_USERNAME ?? 'qa-q01-lifecycle-admin'
const MEMBER_USER = process.env.PIM_QA_MEMBER_USERNAME ?? 'qa-q01-lifecycle-member'
const ADMIN_PASSWORD = process.env.PIM_QA_PASSWORD ?? ''
const MEMBER_PASSWORD = process.env.PIM_QA_MEMBER_PASSWORD ?? ADMIN_PASSWORD
const DB_LABEL = process.env.PIM_QA_DB_LABEL ?? ''
const EXPECTED_HEAD = process.env.PIM_QA_HEAD ?? ''
const EXPECTED_API_VERSION = process.env.PIM_QA_EXPECTED_API_VERSION ?? ''
const INSTANCE_RECEIPT_RAW = process.env.PIM_QA_INSTANCE_RECEIPT ?? ''
const EXPECTED_INSTANCE_ID = process.env.PIM_QA_EXPECTED_INSTANCE_ID ?? ''
const MEMBER_EMAIL = `${MEMBER_USER}@example.invalid`
let blocked = false

let failed = 0
let passed = 0
let currentCase = 'start'
let caseFailureRecorded = false
let createLifecycleStarted = false
const caseResults = new Map()

// 具名验收（与任务书逐字一致）
const CASE_STACK = 'Q01_WEB_AUTH_LIFECYCLE_current_head_isolated_stack'
const CASE_CREATE = 'Q01_WEB_AUTH_LIFECYCLE_admin_creates_member_through_users_page'
const CASE_MEMBER_ROUTE = 'Q01_WEB_AUTH_LIFECYCLE_member_direct_users_route_fails_closed'
const CASE_PROMOTE = 'Q01_WEB_AUTH_LIFECYCLE_promotion_refresh_grants_admin_ui'
const CASE_DEMOTE = 'Q01_WEB_AUTH_LIFECYCLE_demotion_refresh_removes_admin_ui'
const CASE_DISABLE = 'Q01_WEB_AUTH_LIFECYCLE_disable_401_clears_session_to_login'
const CASE_REENABLE = 'Q01_WEB_AUTH_LIFECYCLE_reenable_allows_login'
const CASE_NO_REGISTER = 'Q01_WEB_AUTH_LIFECYCLE_no_self_registration_entry'
const CASES = new Set([
  CASE_STACK, CASE_CREATE, CASE_MEMBER_ROUTE, CASE_PROMOTE,
  CASE_DEMOTE, CASE_DISABLE, CASE_REENABLE, CASE_NO_REGISTER,
])

// 诊断输出只接受调用端按字段类型构造的值：真布尔、有限范围整数、
// 显式枚举字符串。响应正文、令牌、Cookie 和任意上游文本都不打印。
const BOOL_FIELDS = new Set([
  'needsSetup', 'cacheControlNoStore', 'statusOk', 'hasAccessToken',
  'loopbackOk', 'dbLabelValid', 'webVersionOk', 'gitShaMatch',
  'tokensCleared', 'noRegisterControl', 'idMatch', 'bootTokenInDom',
  'webRootOk', 'healthOk', 'versionOk',
  'sameInstance', 'directVersionMatch', 'proxyVersionMatch', 'headValid',
  'preTokensPresent', 'bothTokensCleared', 'oldContentGone', 'boundToRefresh',
  'tokenReadOk',
  'instanceEchoMatch', 'dbProbeMatch', 'dbLabelEchoMatch', 'receiptBound',
  'crossRouteLoginMatch', 'needsSetupClosed',
  'tokenReadFailed', 'lateExcluded', 'landedMounted',
  'instanceFingerprintMatch', 'instanceFingerprintPresent', 'writeAttempted',
  'preWriteBlocked', 'postWriteVerified',
  'instanceReceiptPresent', 'instanceReceiptBound', 'writeCommitted',
  'writeUnknown', 'initializeRejected', 'originOk', 'requestBoundOk',
])
const INT_FIELDS = {
  status: [100, 599],
  count: [0, 1_000_000_000],
  errorCount: [0, 1_000_000],
  consoleErrorCount: [0, 1_000_000],
  userRowCount: [0, 1_000_000],
}
const ENUM_FIELDS = {
  error: new Set([
    'browser-exception', 'missing-env', 'upstream-response-invalid',
    'stack-mismatch', 'refresh-unbound', 'initialize-rejected',
    'initialize-unknown', 'initialize-unexpected', 'post-write-verify-failed',
  ]),
  role: new Set(['admin', 'user']),
  method: new Set(['GET', 'POST']),
  pathKey: new Set([
    '/api/v1/auth/me', '/api/v1/auth/register', '/api/setup/status',
    '/api/version', '/health', '/web-version.json',
  ]),
}
const STEPS = new Set(['start', ...CASES])

function renderBool(value) {
  return typeof value === 'boolean' ? String(value) : '<invalid>'
}

function renderInt(key, value) {
  if (!Number.isInteger(value)) return '<invalid>'
  const [low, high] = INT_FIELDS[key]
  return value >= low && value <= high ? String(value) : '<invalid>'
}

function renderEnum(key, value) {
  return typeof value === 'string' && ENUM_FIELDS[key].has(value) ? value : '<invalid>'
}

function renderFields(fields = {}) {
  if (fields === null || typeof fields !== 'object' || Array.isArray(fields)) return ''
  const pairs = []
  for (const [key, value] of Object.entries(fields)) {
    if (pairs.length >= 14) break
    if (BOOL_FIELDS.has(key)) pairs.push(`${key}=${renderBool(value)}`)
    else if (Object.hasOwn(INT_FIELDS, key)) pairs.push(`${key}=${renderInt(key, value)}`)
    else if (Object.hasOwn(ENUM_FIELDS, key)) pairs.push(`${key}=${renderEnum(key, value)}`)
  }
  return pairs.join(' ')
}

function step(name) {
  currentCase = name
  caseFailureRecorded = false
  if (name === CASE_CREATE) createLifecycleStarted = true
  if (CASES.has(name) && !caseResults.has(name)) caseResults.set(name, { passed: 0, failed: 0 })
  console.log(`== ${name} ==`)
}

function check(name, ok, fields = {}) {
  const result = caseResults.get(currentCase)
  if (ok) {
    passed += 1
    if (result) result.passed += 1
    console.log(`  ✅ ${name}`)
  } else {
    failed += 1
    if (result) result.failed += 1
    if (currentCase === CASE_CREATE) caseFailureRecorded = true
    const safe = renderFields(fields)
    console.log(`  ❌ ${name}${safe ? ` ${safe}` : ''}`)
  }
}

function recordCaseFailure(name, label, fields = {}) {
  const result = caseResults.get(name)
  if (!result || result.failed > 0) return
  failed += 1
  result.failed += 1
  if (name === CASE_CREATE) caseFailureRecorded = true
  const safe = renderFields(fields)
  console.log(`  ❌ ${label}${safe ? ` ${safe}` : ''}`)
}

function renderCaseResults(results, names = CASES) {
  const rows = []
  for (const name of names) {
    const result = results.get(name)
    const ok = result && result.failed === 0 && result.passed > 0
    rows.push(`CASE_RESULT ${name} ${ok ? 'PASS' : 'FAIL'}`)
  }
  return rows
}

function isLoopbackOrigin(value) {
  try {
    const url = new URL(value)
    return url.protocol === 'http:' && ['127.0.0.1', 'localhost', '::1'].includes(url.hostname)
  } catch {
    return false
  }
}

async function login(page, username, password) {
  await page.getByLabel('用户名或邮箱').fill(username)
  await page.getByLabel('密码').fill(password)
  await page.getByRole('button', { name: '登录', exact: true }).click()
}

/** 已核 origin（脚本启动时固定）：记录与其比对，不接受其它源冒充。 */
const VERIFIED_ORIGIN = (() => {
  try { return new URL(BASE).origin } catch { return '' }
})()

/**
 * 记录某页面后续的 GET /api/v1/auth/me 状态与角色枚举（不记录正文原值）。
 *
 * 代次在请求发起时固定（裁决第 3 项）：`request` 事件到达时立即分配
 * seq/gen 并绑定已核 origin 与请求 URL，后续响应只回填状态/角色/ID。
 * 刷新前已发起的请求迟到或迟解析时，仍保留旧 gen 与旧序号，绝不取得
 * 本轮代次；beginRefresh 开启新代次后，只有发起于本代次的 GET 记录
 * 才能通过 bound 谓词。响应完成解析才入列，错代记录入列后依然被拒。
 */
function attachMeRecorder(page, store) {
  let seq = 0
  const byRequest = new WeakMap()
  page.on('request', (req) => {
    try {
      if (req.method() !== 'GET') return
      if (new URL(req.url()).pathname !== '/api/v1/auth/me') return
      seq += 1
      const entry = {
        seq,
        gen: store.gen ?? 0,
        origin: new URL(req.url()).origin,
        reqSeq: seq,
        status: null,
        role: null,
        id: null,
        settled: false,
      }
      byRequest.set(req, entry)
      store.push(entry)
    } catch { /* 忽略非本页请求 */ }
  })
  page.on('response', (response) => {
    void (async () => {
      try {
        const entry = byRequest.get(response.request())
        if (!entry || entry.settled) return
        entry.status = response.status()
        try {
          const body = await response.json()
          if (typeof body?.data?.role === 'string') entry.role = body.data.role
          if (typeof body?.data?.id === 'string') entry.id = body.data.id
        } catch { /* 401 空正文等：只保留状态码 */ }
        entry.settled = true
      } catch { /* 未登记响应（错配/异源冒充）在此被拒 */ }
    })()
  })
  return () => seq
}

/**
 * 发起一次刷新代次：递增 gen 并记住当前已发起序号水位，返回 bound 谓词，
 * 只命中「请求发起于本代次（gen 相等且 reqSeq 大于水位）且 origin 为已核
 * 源」的 GET 记录。origin 不符的同路径响应（异源冒充）一律拒绝。
 */
function beginRefresh(store, seqNow) {
  store.gen = (store.gen ?? 0) + 1
  const afterSeq = seqNow()
  const gen = store.gen
  return (entry) => entry.gen === gen && entry.reqSeq > afterSeq
    && entry.origin === VERIFIED_ORIGIN
}

async function waitForMe(store, bound, predicate, timeoutMs = 20_000) {
  const deadline = Date.now() + timeoutMs
  while (Date.now() < deadline) {
    const hit = store.find((entry) => bound(entry) && predicate(entry))
    if (hit) return hit
    await new Promise((resolve) => setTimeout(resolve, 200))
  }
  return null
}

/**
 * 读本页 access/refresh 状态并三态区分（裁决第 2 项）：
 * - 'present'：键存在且非空；
 * - 'absent'：键确不存在（getItem 返回 null 且无异常）；
 * - 'unreadable'：getItem 抛错或 evaluate 整体失败，绝不映射为 absent。
 * 调用方只有在两枚均为 'absent' 时才可认定已清除；'unreadable' 一律不通过。
 * 只回布尔存在性，不回凭据值。
 */
async function hasStoredToken(page) {
  try {
    const result = await page.evaluate(() => {
      const readState = (key) => {
        try {
          const value = localStorage.getItem(key)
          if (value === null) return 'absent'
          return value.length > 0 ? 'present' : 'absent'
        } catch {
          return 'unreadable'
        }
      }
      return {
        accessState: readState('pim.accessToken'),
        refreshState: readState('pim.refreshToken'),
      }
    })
    const shapeOk = result !== null && typeof result === 'object'
      && ['present', 'absent', 'unreadable'].includes(result.accessState)
      && ['present', 'absent', 'unreadable'].includes(result.refreshState)
    return {
      ok: shapeOk,
      unreadable: !shapeOk || result.accessState === 'unreadable' || result.refreshState === 'unreadable',
      access: shapeOk && result.accessState === 'present',
      refresh: shapeOk && result.refreshState === 'present',
    }
  } catch {
    return { ok: false, unreadable: true, access: false, refresh: false }
  }
}

/**
 * 数页面上真实渲染的用户行（裁决第 3 项「按完整名单查零」）：命中条件是
 * 产品用户行结构本身——`.rounded-card` 且含「注册于」与启停/角色行内标记
 * （停用/启用/设为管理员/移除管理员/已停用/管理员/普通用户）。
 * 不依赖本成员用户名/邮箱；另一账号（如合成管理员）的只读行同样计入，
 * 拒绝页若与任意用户行同时渲染返回 > 0。全名单查零才通过。
 */
async function countRenderedUserRows(page) {
  const cards = page.locator('.rounded-card')
  const total = await cards.count()
  let rows = 0
  for (let index = 0; index < total; index += 1) {
    const text = await cards.nth(index).innerText()
    const rowLike = text.includes('注册于')
      && /(停用|启用|设为管理员|移除管理员|已停用|管理员|普通用户|重置密码)/.test(text)
    if (rowLike) rows += 1
  }
  return rows
}

/** 统计链接或按钮中命中自助注册词（注册/创建账号/邮箱注册）的控件数。 */
async function countRegisterControls(page) {
  const names = /注册|创建账号|邮箱注册/
  return (await page.getByRole('link', { name: names }).count())
    + (await page.getByRole('button', { name: names }).count())
}

/**
 * 写前只读预检（第五轮裁决第 1 项）：在填凭据、发出初始化 POST 之前，先核
 * 启动回执存在且完整，再核双路只读表面（版本/webSha/webBuiltAt/空库状态/
 * web-version gitSha/环回）与回执逐项一致。checkedAt 仅作附带记录字段：
 * 两路快照时刻可以同为某一时刻而属于不同实例，它不参与放行判定。
 */
/**
 * 解析启动回执（第五轮 Important 1）：只接受结构完整且可与双路只读表面逐项
 * 比对的回执。回执由 Home 获准的隔离装配在同次启动时产出，必须同时给出：
 * instanceId（本进程实例标识）、databaseName（实际数据库标识）、apiOrigin
 * （直连 API origin）、previewOrigin（Web preview origin，即转发目标）、
 * version（API 版本串）、webSha、webBuiltAt、head（本轮完整 git SHA）。
 * 本函数只回错误分类（stack-mismatch）或归一化回执对象，绝不回显原值：
 * 调用方只输出布尔匹配结果。
 */
function parseInstanceReceipt(raw) {
  let parsed = null
  try { parsed = JSON.parse(raw) } catch { return null }
  if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) return null
  const str = (v) => (typeof v === 'string' && v.length > 0 ? v : null)
  const receipt = {
    instanceId: str(parsed.instanceId),
    databaseName: str(parsed.databaseName),
    apiOrigin: str(parsed.apiOrigin),
    previewOrigin: str(parsed.previewOrigin),
    version: str(parsed.version),
    webSha: str(parsed.webSha),
    webBuiltAt: str(parsed.webBuiltAt),
    head: str(parsed.head),
  }
  const complete = Object.values(receipt).every((v) => v !== null)
    && /^[0-9a-f]{40}$/.test(receipt.head ?? '')
    && !/prod/i.test(receipt.databaseName ?? '')
    && /^[A-Za-z0-9_-]{1,128}$/.test(receipt.databaseName ?? '')
  return complete ? receipt : null
}

/**
 * 写前双绑定判定（第五轮 Important 1）：回执缺失/不完整，或回执任一字段与
 * 双路只读表面不符（实例/库标识、双 origin、版本、webSha、webBuiltAt、head
 * 前缀、环回，两路都须为空库）即拒。checkedAt 只作附带一致性记录，不参与
 * 放行——它既不是实例身份，同快照的两实例可以完全一致。
 */
function preWriteGateOk(s) {
  if (!s.receipt) return false
  const r = s.receipt
  let apiOriginOk = false
  let previewOriginOk = false
  try { apiOriginOk = new URL(r.apiOrigin).origin === new URL(s.apiBase).origin } catch { /* 保持 false */ }
  try { previewOriginOk = new URL(r.previewOrigin).origin === new URL(s.base).origin } catch { /* 保持 false */ }
  return apiOriginOk && previewOriginOk
    && r.version === s.directVersion && r.version === s.proxyVersion
    && r.version === (s.expectedVersion ?? EXPECTED_API_VERSION)
    && r.instanceId === s.expectedInstanceId && r.instanceId.length > 0
    && r.databaseName === s.expectedDatabaseName && r.databaseName.length > 0
    && r.webSha !== null && r.webSha === s.directSha && r.webSha === s.proxySha
    && r.webBuiltAt !== null && r.webBuiltAt === s.directBuiltAt && r.webBuiltAt === s.proxyBuiltAt
    && r.head === (s.expectedHead ?? EXPECTED_HEAD)
    && s.directNeedsSetup === true && s.proxyNeedsSetup === true
    && s.loopbackOk && s.webVersionGitShaMatch
}

/**
 * 写入结果三态（第五轮 Important 2）：not-executed（未发出 POST）、
 * rejected（明确 400/404/429，服务端事务未提交）、unknown（已发出 POST 但无
 * 回执/超时，管理员行与 token 消费可能已提交，绝不写“初始化未成功”）、
 * committed（明确 201）。
 */
function writeOutcomeClass(input) {
  if (!input.postSent) return 'not-executed'
  if (input.status === 201) return 'committed'
  if (input.status === 400 || input.status === 404 || input.status === 429) return 'rejected'
  if (input.status === null || input.status === undefined) return 'unknown'
  return 'unexpected'
}

/**
 * 汇总分类与安全文案（第五轮 Important 2/3）：由同一函数从控制流状态合成，
 * 自检与主流程共用同一路径。exitCode：写前/明确拒绝/无回执/写后失败均 2。
 * 文案只描述已确定的事实，不预判未知。
 */
function summarizeOutcome(state) {
  const stepName = STEPS.has(state.currentCase) ? state.currentCase : 'start'
  // 201 后任何未走完的阶段都归写后核验失败：postWriteVerified 只在全流程
  // 无异常走完后置 true；若流程中途抛错进到这里，verified 尚未置位。
  // lateAfterVerified 专记写后交叉核已过、后续迟到抛错仍须归写后失败，
  // 不得落到 browser-exception 退出 1 而丢弃已写入分类。
  if (state.writePhase === 'committed'
    && (!state.postWriteVerified || state.lateAfterVerified)) {
    return {
      kind: 'post-write-verify-failed', exitCode: 2, stepName,
      summary: '已写入后核验失败（管理员已创建，后置核验未通过）',
    }
  }
  if (state.writePhase === 'unexpected') {
    return {
      kind: 'initialize-unexpected', exitCode: 2, stepName,
      summary: '初始化返回非预期状态（请求已发出，管理员是否已创建未知）',
    }
  }
  if (state.writePhase === 'unknown') {
    return {
      kind: 'initialize-unknown', exitCode: 2, stepName,
      summary: '写入结果未知（初始化请求已发出但未取得回执，管理员可能已创建）',
    }
  }
  if (state.writePhase === 'rejected') {
    return {
      kind: 'initialize-rejected', exitCode: 2, stepName,
      summary: '初始化被明确拒绝（未建普通用户）',
    }
  }
  if (state.writePhase === 'not-executed') {
    return {
      kind: 'stack-mismatch', exitCode: 2, stepName,
      summary: '写入前停止，未发出初始化 POST',
    }
  }
  return {
    kind: 'browser-exception', exitCode: 1, stepName,
    summary: '流程异常（见上方具名断言）',
  }
}

/**
 * 写前只读预检正文，见上注：任一不符抛 `stack-mismatch` 停写（零写入）。
 */
async function assertIsolatedStackPrecheck() {
  const api = await request.newContext({ baseURL: API_BASE })
  let directVersion = null
  let proxyVersion = null
  let directSha = null
  let proxySha = null
  let directCheckedAt = null
  let proxyCheckedAt = null
  let directBuiltAt = null
  let proxyBuiltAt = null
  let directNeeds = null
  let proxyNeeds = null
  let surfaceAgree = false
  try {
    const health = await api.get('/health')
    check('隔离 API /health 可达', health.status() === 200, {
      pathKey: '/health', method: 'GET', status: health.status(), healthOk: health.status() === 200,
    })
    if (health.status() !== 200) throw new Error('stack-mismatch')
    const direct = await api.get('/api/version')
    if (direct.status() === 200) {
      const body = await direct.json().catch(() => null)
      if (typeof body?.version === 'string' && body.version.length > 0) directVersion = body.version
      if (typeof body?.webSha === 'string' && body.webSha.length > 0) directSha = body.webSha
      if (typeof body?.checkedAt === 'string' && body.checkedAt.length > 0) directCheckedAt = body.checkedAt
      if (typeof body?.webBuiltAt === 'string' && body.webBuiltAt.length > 0) directBuiltAt = body.webBuiltAt
    }
    const directVersionMatch = direct.status() === 200
      && directVersion !== null && directVersion === EXPECTED_API_VERSION
    check('直连 API 版本等于启动回执期望版本', directVersionMatch, {
      pathKey: '/api/version', method: 'GET', status: direct.status(),
      versionOk: directVersionMatch, directVersionMatch,
    })
    const proxy = await api.get(`${BASE}/api/version`)
    if (proxy.status() === 200) {
      const body = await proxy.json().catch(() => null)
      if (typeof body?.version === 'string' && body.version.length > 0) proxyVersion = body.version
      if (typeof body?.webSha === 'string' && body.webSha.length > 0) proxySha = body.webSha
      if (typeof body?.checkedAt === 'string' && body.checkedAt.length > 0) proxyCheckedAt = body.checkedAt
      if (typeof body?.webBuiltAt === 'string' && body.webBuiltAt.length > 0) proxyBuiltAt = body.webBuiltAt
    }
    const proxyVersionMatch = proxy.status() === 200
      && proxyVersion !== null && proxyVersion === EXPECTED_API_VERSION
    check('经 preview 代理的 API 版本等于期望版本', proxyVersionMatch, {
      pathKey: '/api/version', method: 'GET', status: proxy.status(),
      versionOk: proxyVersionMatch, proxyVersionMatch,
    })
    const webShaAgree = directSha !== null && proxySha !== null && directSha === proxySha
    check('两路内嵌 Web 工件标识一致', webShaAgree, { webVersionOk: webShaAgree })
    // checkedAt 仅附带记录（不参与放行、不计失败）：同快照的两实例可以完全
    // 一致；只输出布尔诊断，不改变回执门结论。
    console.log(`  · 两路版本快照时刻一致（附带记录，不作实例证明）`
      + ` instanceFingerprintMatch=${directCheckedAt !== null && directCheckedAt === proxyCheckedAt}`)
    const builtAtAgree = directBuiltAt !== null && proxyBuiltAt !== null
      && directBuiltAt === proxyBuiltAt
    check('两路 Web 构建时间一致（同工件通道）', builtAtAgree, {
      webVersionOk: builtAtAgree,
    })
    const ds = await api.get('/api/setup/status')
    directNeeds = ds.status() === 200 ? (await ds.json().catch(() => null))?.needsSetup : null
    const ps = await api.get(`${BASE}/api/setup/status`)
    proxyNeeds = ps.status() === 200 ? (await ps.json().catch(() => null))?.needsSetup : null
    const bothNeedSetup = directNeeds === true && proxyNeeds === true
    check('两路同见新鲜空库（needsSetup 同为 true）', bothNeedSetup, {
      pathKey: '/api/setup/status', method: 'GET', status: ds.status(),
      needsSetup: directNeeds === true, cacheControlNoStore:
        (ds.headers()['cache-control'] ?? '').toLowerCase().includes('no-store'),
    })
    // 双路表面一致（版本/工件/空库）只说明两路看得到同类新鲜栈；
    // 它本身不证明同实例——证明来自随后的回执双绑定门。
    surfaceAgree = directVersionMatch && proxyVersionMatch && webShaAgree
      && builtAtAgree && bothNeedSetup
    check('写前双路表面一致（版本/工件/库状态）', surfaceAgree, { sameInstance: surfaceAgree })
    if (!surfaceAgree) throw new Error('stack-mismatch')
  } finally {
    await api.dispose()
  }
  const webVersionResponse = await adminPage.request.get(`${BASE}/web-version.json`)
  let webVersionSha = null
  if (webVersionResponse.status() === 200) {
    try {
      const body = await webVersionResponse.json()
      if (typeof body?.gitSha === 'string' && body.gitSha.length > 0) webVersionSha = body.gitSha
    } catch { /* 保持空 */ }
  }
  const headValid = /^[0-9a-f]{40}$/.test(EXPECTED_HEAD)
  check('本轮 head 为完整 40 位 SHA', headValid, { headValid })
  const gitShaMatch = headValid && webVersionSha !== null
    && webVersionSha.length >= 7 && EXPECTED_HEAD.startsWith(webVersionSha)
  check('Web 构建 gitSha 非空且与本轮 head 一致', gitShaMatch, {
    pathKey: '/web-version.json', method: 'GET', status: webVersionResponse.status(),
    webVersionOk: webVersionResponse.status() === 200, gitShaMatch,
  })
  const loopbackOk = isLoopbackOrigin(BASE) && isLoopbackOrigin(API_BASE)
  check('Web 与 API 均为环回隔离 origin', loopbackOk, { loopbackOk })
  const dbLabelValid = /^[A-Za-z0-9_-]{1,64}$/.test(DB_LABEL) && !/prod/i.test(DB_LABEL)
  check('数据库隔离标签有效且非生产', dbLabelValid, { dbLabelValid })
  if (!gitShaMatch || !loopbackOk || !dbLabelValid) throw new Error('stack-mismatch')
  // 回执双绑定门（写前最后判定）：回执必须存在、完整，且实例/库标识、双
  // origin、版本、webSha、webBuiltAt、head 与当前双路只读表面逐项一致。
  // 到此为止尚未填凭据、尚未发出初始化 POST；不合格即停写、请求数为零。
  const receipt = parseInstanceReceipt(INSTANCE_RECEIPT_RAW)
  check('同次启动绑定回执存在且完整', receipt !== null, {
    instanceReceiptPresent: receipt !== null,
  })
  if (receipt === null) throw new Error('stack-mismatch')
  const gateSurface = {
    receipt,
    apiBase: API_BASE,
    base: BASE,
    // 用本轮实际双路读值复核回执字段（不取回执自填）：版本/工件/空库任一
    // 与回执不符即拒；实例/库期望取自调用方独立注入，非回执自证。
    directVersion,
    proxyVersion,
    expectedVersion: EXPECTED_API_VERSION,
    expectedHead: EXPECTED_HEAD,
    expectedInstanceId: EXPECTED_INSTANCE_ID,
    expectedDatabaseName: DB_LABEL,
    directSha,
    proxySha,
    directBuiltAt,
    proxyBuiltAt,
    directNeedsSetup: directNeeds,
    proxyNeedsSetup: proxyNeeds,
    loopbackOk,
    webVersionGitShaMatch: gitShaMatch,
  }
  const receiptBound = preWriteGateOk(gateSurface)
  check('回执与双路只读表面绑定一致（实例/库/双目标）', receiptBound, {
    instanceReceiptBound: receiptBound,
  })
  if (!receiptBound) throw new Error('stack-mismatch')
}

/** 把错误分类为安全枚举：只回显固定分类，不回显异常消息原值。 */
function safeErrorKind(error) {
  const message = error instanceof Error ? error.message : ''
  if (message === 'stack-mismatch') return 'stack-mismatch'
  if (message === 'refresh-unbound') return 'refresh-unbound'
  if (message === 'initialize-rejected') return 'initialize-rejected'
  if (message === 'initialize-unknown') return 'initialize-unknown'
  if (message === 'initialize-unexpected') return 'initialize-unexpected'
  if (message === 'post-write-verify-failed') return 'post-write-verify-failed'
  return 'browser-exception'
}

/**
 * 初始化响应关联谓词（第五轮 Minor 1、第六轮 Minor 1）：除路径与 POST 外，
 * 必须同为已验证 preview origin，且响应须归属本轮记录到的 Request 对象
 * 身份（同一发起请求的响应才计入；异源或无关请求的同路径响应一律不计）。
 * expectedRequestRef 尚无登记（本轮 POST 尚未发出）时 fail closed，登记前
 * 同源同路径响应绝不计入本轮回执。
 */
function makeInitializePredicate(page, expectedRequestRef) {
  return (response) => {
    try {
      const url = new URL(response.url())
      if (url.origin !== VERIFIED_ORIGIN) return false
      if (url.pathname !== '/api/setup/initialize') return false
      const request = response.request()
      if (request.method() !== 'POST') return false
      if (expectedRequestRef.current === null) return false
      if (request !== expectedRequestRef.current) return false
      return true
    } catch { return false }
  }
}

/**
 * 记录本轮初始化请求的身份（第五轮 Minor 1 前置）：监听本页 POST 请求，
 * 在下一次提交时以 WeakMap 身份登记为 expectedRequestRef，仅响应回填时
 * 精确命中同一对象。无关请求的响应不进入写入结果判定。
 */
function trackInitializeRequest(page, registry, onSent) {
  page.on('request', (req) => {
    try {
      const url = new URL(req.url())
      if (url.origin === VERIFIED_ORIGIN
        && url.pathname === '/api/setup/initialize'
        && req.method() === 'POST') {
        registry.current = req
        if (typeof onSent === 'function') onSent(req)
      }
    } catch { /* 忽略非本页请求 */ }
  })
}

/**
 * 初始化提交与回执归类共用同一控制流（第六轮 Important 2/3、Minor 2）：
 * 主流程与自检共用本函数。deps.click 发起点击；deps.waitStatus 以有界
 * 等待返回该请求响应状态或 null（未取得回执）。onObserve 在观察到响应
 * 的同一时刻回调，供主流程立即保留 committed；请求是否真实发出由
 * deps.postSent 回填登记（点击前为 false，请求事件到达时置 true）。
 * 点击在请求发出前失败 → not-executed；已发出无回执 → unknown；观察到
 * 201 后点击抛错 → committed 且透传 clickError（绝不内部吞掉，调用方须
 * 归 post-write-verify-failed）。返回 {phase, status, clickError}，状态
 * 分类只由真实发出与真实回执更新，不在点击前预置。
 */
async function submitInitialize(deps, state) {
  const postRef = { sent: false }
  const markSent = () => { postRef.sent = true }
  if (typeof deps.onSentReady === 'function') deps.onSentReady(markSent)
  const onObserve = deps.onObserve ?? (() => {})
  const observe = async () => {
    const status = await deps.waitStatus()
    if (status !== null) onObserve(status)
    return status
  }
  let clickError = null
  const clickPromise = (async () => {
    try { await deps.click(postRef, markSent) } catch (error) { clickError = error }
  })()
  const status = await observe()
  await clickPromise
  if (state.writePhase === 'committed') return { phase: 'committed', status, clickError }
  if (clickError !== null && !postRef.sent) {
    state.writePhase = 'not-executed'
    return { phase: 'not-executed', status, clickError }
  }
  const phase = writeOutcomeClass({ postSent: postRef.sent, status })
  state.writePhase = phase
  return { phase, status, clickError }
}

/**
 * 驱动一次控制流场景（第五轮 Minor 2、第六轮 Minor 2）：预检 → 经共用
 * submitInitialize 发起真实点击 → 同一观察与外层汇总顺序。deps 注入隔离
 * 栈双路表面、click 行为（发出请求/点击前失败/201 后抛错）与观察回执。
 * 返回 {initializePostCount, errorKind, caseOk, caseResult, outcome}：
 * 计数只在请求真实发出后递增；caseOk/caseResult 镜像主流程 CASE_CREATE
 * 判读（blocked 分支 result===null 必须 FAIL，exit 2 与 PASS 不并存）。
 */
async function runPreWriteAndSubmit(deps) {
  let initializePostCount = 0
  let errorKind = null
  let caseOk = false
  let caseRegistered = false
  const gate = {
    receipt: deps.receipt,
    apiBase: deps.apiBase,
    base: deps.base,
    directVersion: deps.directVersion,
    proxyVersion: deps.proxyVersion,
    directSha: deps.directSha,
    proxySha: deps.proxySha,
    directBuiltAt: deps.directBuiltAt,
    proxyBuiltAt: deps.proxyBuiltAt,
    directNeedsSetup: deps.directNeedsSetup,
    proxyNeedsSetup: deps.proxyNeedsSetup,
    loopbackOk: deps.loopbackOk,
    webVersionGitShaMatch: deps.webVersionGitShaMatch,
    expectedVersion: deps.expectedVersion,
    expectedHead: deps.expectedHead,
    expectedInstanceId: deps.expectedInstanceId,
    expectedDatabaseName: deps.expectedDatabaseName,
  }
  const state = {
    currentCase: CASE_CREATE,
    writePhase: 'not-executed',
    postWriteVerified: false,
  }
  if (!preWriteGateOk(gate)) {
    return {
      initializePostCount, errorKind: 'stack-mismatch', caseOk, caseResult: 'FAIL',
      outcome: summarizeOutcome(state),
    }
  }
  const { phase, status, clickError } = await submitInitialize({
    click: async (postRef, markSent) => {
      await deps.click(postRef, () => { markSent(); initializePostCount += 1 })
    },
    waitStatus: async () => {
      const observed = await deps.observeInitialize()
      return observed === null ? null : observed.status
    },
    onObserve: (observedStatus) => {
      if (observedStatus === 201) state.writePhase = 'committed'
    },
  }, state)
  if (phase === 'rejected' || phase === 'unexpected') {
    errorKind = phase === 'rejected' ? 'initialize-rejected' : 'initialize-unexpected'
    return {
      initializePostCount, errorKind, caseOk, caseResult: 'FAIL',
      outcome: summarizeOutcome(state),
    }
  }
  if (phase !== 'committed') {
    errorKind = phase === 'unknown' ? 'initialize-unknown' : 'stack-mismatch'
    return {
      initializePostCount, errorKind, caseOk, caseResult: 'FAIL',
      outcome: summarizeOutcome(state),
    }
  }
  // 第七轮 Minor 1：201 先到、click 后抛错时仍执行配置的写后核验；无论
  // 核验成功或失败，clickError 都使最终结果归 post-write-verify-failed。
  // 这保证 deferred 时序不会因提前 return 而跳过后置核验。
  let verifyError = null
  if (state.writePhase === 'committed') {
    try {
      state.postWriteVerified = await deps.verifyAfterWrite({ phase, status })
      if (!state.postWriteVerified) state.writePhase = 'committed'
    } catch (error) {
      state.postWriteVerified = false
      verifyError = error
      errorKind = 'post-write-verify-failed'
    }
  }
  if (clickError !== null || verifyError !== null) {
    errorKind = 'post-write-verify-failed'
    state.lateAfterVerified = clickError !== null && state.postWriteVerified
  } else if (state.postWriteVerified === false && errorKind === null) {
    errorKind = 'post-write-verify-failed'
  }
  if (errorKind === null) {
    caseOk = true
    caseRegistered = true
  }
  const caseResult = caseRegistered && caseOk && errorKind === null ? 'PASS' : 'FAIL'
  return {
    initializePostCount, errorKind, caseOk, caseResult, outcome: summarizeOutcome(state),
  }
}

if (process.env.PIM_QA_SAFE_OUTPUT_SELF_TEST === '1' || process.argv.includes('--self-test')) {
  const sentinel = `private-${Date.now()}-${Math.random().toString(16).slice(2)}`
  const wrongValues = ['false', 'true', { value: sentinel }, [sentinel], sentinel.repeat(64)]
  const rendered = []
  for (const wrong of wrongValues) {
    rendered.push(renderFields({
      needsSetup: wrong,
      tokensCleared: wrong,
      message: sentinel,
      cacheControl: `no-store, token=${sentinel}`,
    }))
  }
  rendered.push(renderFields({
    error: sentinel,
    role: sentinel,
    method: sentinel,
    pathKey: `/api/v1/auth/me?token=${sentinel}`,
    status: `500 ${sentinel}`,
    count: sentinel,
  }))
  // 负对照必须走真实 recorder 入列路径且 fake 请求无 `.on`（与真实 Playwright
  // Request 一致）：迟到（旧代）、并发乱序、异源同路径三条来源经同一 WeakMap
  // 登记与精确回填后，断言迟到/异源被拒、乱序后到仍按发起代次归属（RED→GREEN）。
  const fakeStore = []
  const { EventEmitter } = await import('node:events')
  const fakePage = new EventEmitter()
  const fakeSeqNow = attachMeRecorder(fakePage, fakeStore)
  const emitMe = (origin, delayMs, role, id) => {
    const req = { method: () => 'GET', url: () => `${origin}/api/v1/auth/me` }
    fakePage.emit('request', req)
    setTimeout(() => {
      const response = {
        status: () => 200,
        request: () => req,
        json: async () => ({ data: { role, id } }),
      }
      fakePage.emit('response', response)
    }, delayMs)
  }
  emitMe(VERIFIED_ORIGIN, 30, 'user', 'late-member')
  await new Promise((resolve) => setTimeout(resolve, 5))
  const boundControls = beginRefresh(fakeStore, fakeSeqNow)
  // 并发乱序：B 先发起、A 后发起，但响应 A 先到、B 后到；精确回填须各归其代。
  const seqBeforeB = fakeSeqNow()
  emitMe(VERIFIED_ORIGIN, 25, 'admin', 'order-b')
  const seqBeforeA = fakeSeqNow()
  emitMe(VERIFIED_ORIGIN, 5, 'admin', 'order-a')
  emitMe('http://127.0.0.1:5999', 5, 'admin', 'foreign-member')
  await new Promise((resolve) => setTimeout(resolve, 120))
  const settled = fakeStore.filter((e) => e.settled)
  const lateRejected = settled.some((e) => e.id === 'late-member' && !boundControls(e))
  const freshAccepted = settled.filter((e) => boundControls(e)).length >= 2
    && settled.some((e) => e.id === 'order-a' && boundControls(e))
    && settled.some((e) => e.id === 'order-b' && boundControls(e))
  const foreignRejected = settled.some((e) => e.id === 'foreign-member' && !boundControls(e))
  // 逐请求断言（第四轮 Minor 1）：同代乱序的每个用户 ID 必须与其发起请求序号
  // 一一对应——A 的序号大于 B 的序号（A 后发起），且回填后的 ID 仍归原请求，
  // 不只确认两条都已回填。序号取自真实 recorder 登记值，不取落库顺序。
  const entryA = settled.find((e) => e.id === 'order-a')
  const entryB = settled.find((e) => e.id === 'order-b')
  const perRequestPairing = entryA !== undefined && entryB !== undefined
    && boundControls(entryA) && boundControls(entryB)
    && entryA.reqSeq === seqBeforeA + 1 && entryB.reqSeq === seqBeforeB + 1
    && entryA.reqSeq > entryB.reqSeq
    && entryA.seq === entryA.reqSeq && entryB.seq === entryB.reqSeq
  if (!lateRejected || !freshAccepted || !foreignRejected || !perRequestPairing) {
    console.error('::error::刷新代次绑定自检失败')
    process.exit(1)
  }
  // 第五轮合成对照：驱动真实预检→提交→回执→汇总路径（runPreWriteAndSubmit），
  // 记录初始化请求计数、退出码与安全文案，不再只测另写谓词/纯函数枚举。
  // 对照组：两路版本/webSha/构建时间/空库状态与 checkedAt 快照完全相同，
  // 仅实例或数据库回执不同 → 必须在 POST 前停写（计数为零、退出 2、写前文案）。
  const selfReceipt = {
    instanceId: 'self-instance-a', databaseName: 'pim_qa_selftest_db',
    apiOrigin: API_BASE, previewOrigin: BASE,
    version: 'self-v1', webSha: 'self-web-a', webBuiltAt: '2026-01-01T00:00:00Z',
    head: 'a'.repeat(40),
  }
  const selfBase = {
    receipt: selfReceipt,
    apiBase: API_BASE, base: BASE,
    expectedVersion: 'self-v1', expectedHead: 'a'.repeat(40),
    expectedInstanceId: 'self-instance-a', expectedDatabaseName: 'pim_qa_selftest_db',
    directVersion: 'self-v1', proxyVersion: 'self-v1',
    directSha: 'self-web-a', proxySha: 'self-web-a',
    directBuiltAt: '2026-01-01T00:00:00Z', proxyBuiltAt: '2026-01-01T00:00:00Z',
    directNeedsSetup: true, proxyNeedsSetup: true,
    loopbackOk: true, webVersionGitShaMatch: true,
  }
  const forbiddenSubmit = async () => { throw new Error('不应发出初始化提交') }
  // 合成点击：正常发出登记；点击前失败不登记、直接抛错；201 后抛错先登记再抛。
  const sendClick = async (_postRef, markSent) => { markSent() }
  const preClickFail = async () => { throw new Error('click failed before request') }
  const post201ClickThrow = async (_postRef, markSent) => {
    markSent()
    throw new Error('click failed after 201 observed')
  }
  const alienInstance = await runPreWriteAndSubmit({
    ...selfBase,
    receipt: { ...selfReceipt, instanceId: 'self-instance-b' },
    click: forbiddenSubmit,
    observeInitialize: forbiddenSubmit, verifyAfterWrite: async () => true,
  })
  const alienDatabase = await runPreWriteAndSubmit({
    ...selfBase,
    receipt: { ...selfReceipt, databaseName: 'pim_qa_other_db' },
    apiBase: 'http://127.0.0.1:5998',
    click: forbiddenSubmit,
    observeInitialize: forbiddenSubmit, verifyAfterWrite: async () => true,
  })
  const missingReceipt = await runPreWriteAndSubmit({
    ...selfBase, receipt: null,
    click: forbiddenSubmit,
    observeInitialize: forbiddenSubmit, verifyAfterWrite: async () => true,
  })
  const gateOk = (r) => r.initializePostCount === 0 && r.outcome.exitCode === 2
    && r.outcome.kind === 'stack-mismatch'
    && r.outcome.summary.includes('写入前停止') && r.outcome.summary.includes('未发出初始化 POST')
  if (!gateOk(alienInstance) || !gateOk(alienDatabase) || !gateOk(missingReceipt)) {
    console.error('::error::写前双绑定控制流对照失败')
    process.exit(1)
  }
  // 点击前失败（请求未发出）：not-executed、计数 0、写前文案、CASE 不记 PASS。
  const preClickFlow = await runPreWriteAndSubmit({
    ...selfBase,
    click: preClickFail,
    observeInitialize: async () => null,
    verifyAfterWrite: async () => true,
  })
  const preClickOk = preClickFlow.initializePostCount === 0
    && preClickFlow.outcome.exitCode === 2 && preClickFlow.outcome.kind === 'stack-mismatch'
    && preClickFlow.outcome.summary.includes('写入前停止')
    && preClickFlow.outcome.summary.includes('未发出初始化 POST')
    && preClickFlow.caseOk === false && preClickFlow.errorKind === 'stack-mismatch'
    && preClickFlow.caseResult === 'FAIL'
  // 400 明确拒绝：真实路径记 FAIL 后 BLOCKED 退出 2，不得记 PASS。
  const rejectedFlow = await runPreWriteAndSubmit({
    ...selfBase,
    click: sendClick,
    observeInitialize: async () => ({ status: 400 }),
    verifyAfterWrite: async () => true,
  })
  // 已发出 POST 但无回执：unknown，三分文案不得写“初始化未成功”。
  const unknownFlow = await runPreWriteAndSubmit({
    ...selfBase,
    click: sendClick,
    observeInitialize: async () => null,
    verifyAfterWrite: async () => true,
  })
  // 非预期状态（如 500）：已发出但不得误记 PASS，单列 unexpected 退出 2。
  const unexpectedFlow = await runPreWriteAndSubmit({
    ...selfBase,
    click: sendClick,
    observeInitialize: async () => ({ status: 500 }),
    verifyAfterWrite: async () => true,
  })
  const unexpectedOk = unexpectedFlow.initializePostCount === 1
    && unexpectedFlow.outcome.exitCode === 2
    && unexpectedFlow.outcome.kind === 'initialize-unexpected'
    && unexpectedFlow.outcome.summary.includes('非预期状态')
    && unexpectedFlow.caseOk === false
    && unexpectedFlow.errorKind === 'initialize-unexpected'
  // deferred 时序：click 先登记请求并挂起，观察器先返回 201，再释放 click
  // 让其抛错；分别核验后置成功/失败都保留 committed 并归写后失败。
  let releaseClickAfter201 = null
  let verifyAfter201SuccessRan = false
  const post201ThrowFlow = await runPreWriteAndSubmit({
    ...selfBase,
    click: async (_postRef, markSent) => {
      markSent()
      await new Promise((resolve) => { releaseClickAfter201 = resolve })
      throw new Error('click failed after deferred 201')
    },
    observeInitialize: async () => {
      await Promise.resolve()
      releaseClickAfter201?.()
      return { status: 201 }
    },
    verifyAfterWrite: async () => { verifyAfter201SuccessRan = true; return true },
  })
  const post201Ok = post201ThrowFlow.initializePostCount === 1
    && post201ThrowFlow.outcome.exitCode === 2
    && post201ThrowFlow.outcome.kind === 'post-write-verify-failed'
    && post201ThrowFlow.outcome.summary.includes('已写入后核验失败')
    && post201ThrowFlow.errorKind === 'post-write-verify-failed'
    && post201ThrowFlow.caseOk === false && verifyAfter201SuccessRan
  let releaseClickAfter201Failure = null
  let verifyAfter201FailureRan = false
  let verifyAfter201FailureThrew = false
  const post201VerifyFailureFlow = await runPreWriteAndSubmit({
    ...selfBase,
    click: async (_postRef, markSent) => {
      markSent()
      await new Promise((resolve) => { releaseClickAfter201Failure = resolve })
      throw new Error('click failed after deferred 201')
    },
    observeInitialize: async () => {
      await Promise.resolve()
      releaseClickAfter201Failure?.()
      return { status: 201 }
    },
    verifyAfterWrite: async () => {
      verifyAfter201FailureRan = true
      verifyAfter201FailureThrew = true
      throw new Error('post-write probe failed')
    },
  })
  const post201VerifyFailureOk = post201VerifyFailureFlow.initializePostCount === 1
    && post201VerifyFailureFlow.outcome.exitCode === 2
    && post201VerifyFailureFlow.outcome.kind === 'post-write-verify-failed'
    && post201VerifyFailureFlow.outcome.summary.includes('已写入后核验失败')
    && post201VerifyFailureFlow.errorKind === 'post-write-verify-failed'
    && post201VerifyFailureFlow.caseOk === false
    && verifyAfter201FailureRan && verifyAfter201FailureThrew
  // 201 后导航超时：写后失败。
  const navTimeoutFlow = await runPreWriteAndSubmit({
    ...selfBase,
    click: sendClick,
    observeInitialize: async () => ({ status: 201 }),
    verifyAfterWrite: async () => { throw new Error('navigation timeout') },
  })
  // 201 后核验接口抛错：写后失败。
  const verifyThrowFlow = await runPreWriteAndSubmit({
    ...selfBase,
    click: sendClick,
    observeInitialize: async () => ({ status: 201 }),
    verifyAfterWrite: async () => { throw new Error('probe failed') },
  })
  // 写后交叉核已过、后续阶段迟到抛错：仍归写后失败退出 2。
  // 直接驱动 summarizeOutcome 的迟到分支（主流程 catch 同一路径），
  // 断言它不得落到 browser-exception 退出 1 而丢失已写入分类。
  const lateAfterCommitted = summarizeOutcome({
    currentCase: CASE_CREATE, writePhase: 'committed',
    postWriteVerified: true, lateAfterVerified: true,
  })
  const lateFlowOk = lateAfterCommitted.exitCode === 2
    && lateAfterCommitted.kind === 'post-write-verify-failed'
    && lateAfterCommitted.summary.includes('已写入后核验失败')
  const flowOk = (r, kind, summaryPart) => r.initializePostCount === 1
    && r.outcome.exitCode === 2 && r.outcome.kind === kind
    && r.outcome.summary.includes(summaryPart)
    && r.caseResult === 'FAIL' && r.caseOk === false
  // 主聚合负对照：实际走全局 caseResults/passed/failed 与 recordCaseFailure，
  // 再经主流程共用的 renderCaseResults 生成末尾行。unknown 先登记一个通过
  // 检查模拟“分类检查已过”，随后经 recordCaseFailure 补失败；committed 后
  // 异常用同一路径。断言最终 CREATE 行、聚合计数、退出码与文案一致。
  const savedCurrentCase = currentCase
  const savedPassed = passed
  const savedFailed = failed
  const savedFailureRecorded = caseFailureRecorded
  const savedCreateStarted = createLifecycleStarted
  const savedCreateResult = caseResults.get(CASE_CREATE)
    ? { ...caseResults.get(CASE_CREATE) } : null
  const runMainAggregate = (phase) => {
    // 模拟主流程已通过的四态检查：全局 passed 与 CASE 聚合各记 1。
    caseResults.set(CASE_CREATE, { passed: 1, failed: 0 })
    currentCase = CASE_CREATE
    createLifecycleStarted = true
    caseFailureRecorded = false
    passed += 1
    const failedBefore = failed
    const caseFailedBefore = caseResults.get(CASE_CREATE).failed
    recordCaseFailure(CASE_CREATE, '初始化生命周期进入 BLOCKED，CASE_CREATE 不得 PASS', {
      preWriteBlocked: true,
      writeCommitted: phase === 'committed',
      writeUnknown: phase === 'unknown',
    })
    const result = caseResults.get(CASE_CREATE)
    const rows = renderCaseResults(caseResults, [CASE_CREATE])
    const outcome = summarizeOutcome({
      currentCase: CASE_CREATE, writePhase: phase, postWriteVerified: false,
    })
    // 恢复本路临时全局增量前先记录断言需要的总体计数；自检结束后统一恢复。
    passed -= 1
    return {
      result: { ...result }, rows, outcome,
      failedIncreased: result.failed === caseFailedBefore + 1 && failed === failedBefore + 1,
    }
  }
  const unknownAggregate = runMainAggregate('unknown', 1)
  const committedAggregate = runMainAggregate('committed', 1)
  const mainAggregateOk = unknownAggregate.failedIncreased
    && committedAggregate.failedIncreased
    && unknownAggregate.result.passed === 1 && unknownAggregate.result.failed === 1
    && committedAggregate.result.passed === 1 && committedAggregate.result.failed === 1
    && unknownAggregate.rows[0] === `CASE_RESULT ${CASE_CREATE} FAIL`
    && committedAggregate.rows[0] === `CASE_RESULT ${CASE_CREATE} FAIL`
    && unknownAggregate.outcome.kind === 'initialize-unknown'
    && unknownAggregate.outcome.exitCode === 2
    && unknownAggregate.outcome.summary.includes('写入结果未知')
    && committedAggregate.outcome.kind === 'post-write-verify-failed'
    && committedAggregate.outcome.exitCode === 2
    && committedAggregate.outcome.summary.includes('已写入后核验失败')
  currentCase = savedCurrentCase
  passed = savedPassed
  failed = savedFailed
  caseFailureRecorded = savedFailureRecorded
  createLifecycleStarted = savedCreateStarted
  if (savedCreateResult === null) caseResults.delete(CASE_CREATE)
  else caseResults.set(CASE_CREATE, savedCreateResult)
  if (!preClickOk || !flowOk(rejectedFlow, 'initialize-rejected', '初始化被明确拒绝')
    || !flowOk(unknownFlow, 'initialize-unknown', '写入结果未知')
    || unknownFlow.outcome.summary.includes('初始化未成功')
    || !unexpectedOk || !post201Ok || !post201VerifyFailureOk
    || !flowOk(navTimeoutFlow, 'post-write-verify-failed', '已写入后核验失败')
    || !flowOk(verifyThrowFlow, 'post-write-verify-failed', '已写入后核验失败')
    || !lateFlowOk || !mainAggregateOk) {
    console.error('::error::初始化控制流对照失败')
    process.exit(1)
  }
  // Minor 1 响应关联：登记前（current=null）fail closed；登记后已验证
  // origin + 同一 Request 身份才计入；异源与无关 Request 都不计。
  const selfReqRef = { current: null }
  const selfPage = new EventEmitter()
  trackInitializeRequest(selfPage, selfReqRef)
  const predicate = makeInitializePredicate(selfPage, selfReqRef)
  const fakeReq = { method: () => 'POST', url: () => `${VERIFIED_ORIGIN}/api/setup/initialize` }
  const fakeOtherReq = { method: () => 'POST', url: () => `${VERIFIED_ORIGIN}/api/setup/initialize` }
  const respOf = (req, origin) => ({ url: () => `${origin}/api/setup/initialize`, request: () => req })
  const preRegisterRejected = !predicate(respOf(fakeReq, VERIFIED_ORIGIN))
  selfPage.emit('request', fakeReq)
  if (!preRegisterRejected
    || !predicate(respOf(fakeReq, VERIFIED_ORIGIN))
    || predicate(respOf(fakeOtherReq, VERIFIED_ORIGIN))
    || predicate(respOf(fakeReq, 'http://127.0.0.1:5999'))) {
    console.error('::error::初始化响应关联自检失败')
    process.exit(1)
  }
  // 凭据三态对照：unreadable 绝不等于 absent/cleared。
  const clearedOnly = (s) => s.accessState === 'absent' && s.refreshState === 'absent'
  if (clearedOnly({ accessState: 'unreadable', refreshState: 'absent' })
    || !clearedOnly({ accessState: 'absent', refreshState: 'absent' })) {
    console.error('::error::凭据三态对照失败')
    process.exit(1)
  }
  if (!/^[0-9a-f]{40}$/.test('a'.repeat(40)) || /^[0-9a-f]{40}$/.test('short')) {
    console.error('::error::head 完整性自检失败')
    process.exit(1)
  }
  const joined = rendered.join(' ')
  const leaks = joined.includes(sentinel)
    || joined.includes('needsSetup=true') || joined.includes('needsSetup=false')
    || joined.includes('tokensCleared=true') || joined.includes('tokensCleared=false')
    || !joined.includes('needsSetup=<invalid>')
    || !joined.includes('role=<invalid>')
    || !joined.includes('pathKey=<invalid>')
    || !STEPS.has(CASE_PROMOTE)
    || !ENUM_FIELDS.role.has('admin')
  if (leaks) {
    console.error('::error::Q01 lifecycle 浏览器输出脱敏自检失败')
    process.exit(1)
  }
  console.log('status=clean selfTest=q01-auth-lifecycle-output')
  process.exit(0)
}

if (!TOKEN || !ADMIN_PASSWORD || !MEMBER_PASSWORD) {
  console.error('BLOCKED missing-env error=missing-env')
  process.exit(2)
}
if (!/^[0-9a-f]{40}$/.test(EXPECTED_HEAD) || !EXPECTED_API_VERSION || !DB_LABEL
  || !EXPECTED_INSTANCE_ID || !INSTANCE_RECEIPT_RAW) {
  console.error('BLOCKED missing-env error=missing-env')
  process.exit(2)
}
if (!isLoopbackOrigin(BASE) || !isLoopbackOrigin(API_BASE)) {
  console.error('BLOCKED non-loopback-origin error=missing-env')
  process.exit(2)
}

let browser = null
const contexts = []
let memberId = null
let adminPage = null
let createdMemberId = null
// 写入三态（第五轮 Important 2/3）：not-executed → rejected/unknown（已发出
// POST）→ committed（明确认到 201）。一旦进入 committed，后续任何导航/挂载/
// 核验异常都保留 committed 并归 post-write-verify-failed，不得丢失已写入事实。
const flowState = { writePhase: 'not-executed', postWriteVerified: false }
try {
  browser = await chromium.launch({
    executablePath: process.env.PIM_QA_CHROMIUM_EXECUTABLE || undefined,
  })

  const adminContext = await browser.newContext({ viewport: { width: 1440, height: 900 } })
  contexts.push(adminContext)
  adminPage = await adminContext.newPage()
  let adminPageErrors = 0
  adminPage.on('pageerror', () => { adminPageErrors += 1 })
  adminPage.on('dialog', (dialog) => void dialog.accept())

  step(CASE_STACK)
  // 写前双绑定门（第五轮裁决第 1 项）：回执缺失/不完整或与双路只读表面不符
  // 时在打开初始化页、填凭据与发出 POST 之前即 BLOCKED（退出码 2）、零写入。
  await assertIsolatedStackPrecheck()
  await adminPage.goto(`${BASE}/`, { waitUntil: 'domcontentloaded' })
  await adminPage.getByRole('heading', { name: '首次管理员初始化' }).waitFor({ timeout: 20_000 })
  check('同 head Web 在空库打开进入初始化页', new URL(adminPage.url()).pathname === '/first-admin', {
    webRootOk: new URL(adminPage.url()).pathname === '/first-admin',
  })

  step(CASE_CREATE)
  await adminPage.getByLabel('初始化 token').fill(TOKEN)
  await adminPage.getByLabel('管理员用户名').fill(ADMIN_USER)
  await adminPage.getByLabel('管理员密码').fill(ADMIN_PASSWORD)
  const bootTokenInDom = (await adminPage.locator('body').innerText()).includes(TOKEN)
  check('页面不回显初始化 token 明文', !bootTokenInDom, { bootTokenInDom })
  // 初始化提交与回执归类（第六轮 Important 2/3、Minor 1/2）：经共用
  // submitInitialize 发起点击。点击前不预置 writePhase；请求真实发出由
  // 本页 request 事件回填。观察器一旦确认匹配 201 的同一时刻回调立即记
  // committed（不等 click 返回），其后 click 抛错仍保留已写入事实。
  // 谓词在 Request 尚未登记时 fail closed；明确 400/404/429 为 rejected，
  // 无回执为 unknown，非预期状态单列 unexpected，均不得误记 CASE_CREATE PASS。
  const initializeRequestRef = { current: null }
  let markInitializeSent = () => {}
  trackInitializeRequest(adminPage, initializeRequestRef, () => markInitializeSent())
  const initializeResponsePromise = adminPage.waitForResponse(
    makeInitializePredicate(adminPage, initializeRequestRef),
    { timeout: 20_000 },
  ).then((response) => response.status()).catch(() => null)
  const { phase: initializePhase, status: consumeStatus, clickError: initializeClickError } = await submitInitialize({
    click: async () => { await adminPage.getByRole('button', { name: '创建管理员' }).click() },
    waitStatus: () => initializeResponsePromise,
    onSentReady: (markSent) => { markInitializeSent = markSent },
    onObserve: (observedStatus) => {
      if (observedStatus === 201) flowState.writePhase = 'committed'
    },
  }, flowState)
  if (flowState.writePhase !== 'committed') flowState.writePhase = initializePhase
  const rejectedOutcome = flowState.writePhase === 'rejected'
  const unknownOutcome = flowState.writePhase === 'unknown'
  const unexpectedOutcome = flowState.writePhase === 'unexpected'
  const notExecutedOutcome = flowState.writePhase === 'not-executed'
  const clickFailedAfter201 = initializePhase === 'committed' && initializeClickError !== null
  check('初始化写入结果已三分（明确拒绝/无回执未知/已提交）',
    !notExecutedOutcome && !clickFailedAfter201
      && (flowState.writePhase === 'committed' || initializePhase === 'rejected'
        || initializePhase === 'unknown' || initializePhase === 'unexpected'), {
    pathKey: '/api/setup/status', method: 'POST', status: consumeStatus ?? 0,
    writeAttempted: true, initializeRejected: rejectedOutcome, writeUnknown: unknownOutcome,
    writeCommitted: flowState.writePhase === 'committed',
  })
  // 明确拒绝（400 等）：本用例记 FAIL 后以 BLOCKED 退出 2（不得记 PASS）。
  if (rejectedOutcome) {
    check('初始化被明确拒绝（400 等），本用例不得记 PASS', false, {
      pathKey: '/api/setup/status', method: 'POST', status: consumeStatus ?? 0,
      initializeRejected: true, writeUnknown: false,
    })
    throw new Error('initialize-rejected')
  }
  // 非预期 HTTP 状态（非 201/400/404/429）：先记 FAIL 再 BLOCKED，不得记 PASS。
  if (unexpectedOutcome) {
    check('初始化返回非预期状态，本用例不得记 PASS', false, {
      pathKey: '/api/setup/status', method: 'POST', status: consumeStatus ?? 0,
      initializeRejected: false, writeUnknown: false,
    })
    throw new Error('initialize-unexpected')
  }
  // 点击在请求发出前失败：先登记失败使 CASE_CREATE=FAIL，再 BLOCKED 停写；
  // 不得出现退出 2 与用例 PASS 并存（第七轮 Important 2）。
  if (notExecutedOutcome) {
    check('点击在请求发出前失败（未执行），本用例不得记 PASS', false, {
      pathKey: '/api/setup/status', method: 'POST', status: consumeStatus ?? 0,
      writeAttempted: false, initializeRejected: false, writeUnknown: false,
    })
    throw new Error('stack-mismatch')
  }
  // 201 已观察但 click 本身抛错：已写入事实保留，归写后失败退出 2；
  // 即使后续页面本可成功也不继续（第七轮 Important 3）。
  if (clickFailedAfter201) {
    check('201 已观察但点击随后抛错，已写入后核验按失败登记', false, {
      pathKey: '/api/setup/status', method: 'POST', status: consumeStatus ?? 0,
      writeCommitted: true, writeAttempted: true,
    })
    throw new Error('post-write-verify-failed')
  }
  // 已发出 POST 但无回执：结果未知（可能已提交），文案绝不写“初始化未成功”。
  if (unknownOutcome) throw new Error('initialize-unknown')
  // 到此 writePhase === 'committed'：201 已确认。下列等待/挂载/核验若抛错，
  // 由 catch 按 flowState 保留 committed 并归 post-write-verify-failed。
  await adminPage.waitForURL('**/login', { timeout: 20_000 })
  await adminPage.getByRole('heading', { name: '登录 PIM' }).waitFor()
  {
    // 写后交叉核（只作收敛校验）：直连与代理两路均已关闭初始化、且两路
    // 登录同一管理员 ID。此段抛错同样由外层归写后失败（committed 已保留）。
    const probe = await request.newContext({ baseURL: API_BASE })
    let directClosed = false
    let proxyClosed = false
    let directLoginId = null
    let proxyLoginId = null
    try {
      const ds = await probe.get('/api/setup/status')
      directClosed = ds.status() === 200 && (await ds.json().catch(() => null))?.needsSetup === false
      const ps = await probe.get(`${BASE}/api/setup/status`)
      proxyClosed = ps.status() === 200 && (await ps.json().catch(() => null))?.needsSetup === false
      const directLogin = await probe.post('/api/v1/auth/login', {
        data: { username: ADMIN_USER, password: ADMIN_PASSWORD },
      })
      if (directLogin.status() === 200) {
        const body = await directLogin.json().catch(() => null)
        if (typeof body?.data?.user?.id === 'string') directLoginId = body.data.user.id
      }
      const proxyLogin = await probe.post(`${BASE}/api/v1/auth/login`, {
        data: { username: ADMIN_USER, password: ADMIN_PASSWORD },
      })
      if (proxyLogin.status() === 200) {
        const body = await proxyLogin.json().catch(() => null)
        if (typeof body?.data?.user?.id === 'string') proxyLoginId = body.data.user.id
      }
    } finally {
      await probe.dispose()
    }
    const receiptBound = consumeStatus === 201 && directClosed && proxyClosed
    check('初始化消费回执绑定同实例（201 且两路状态关闭）', receiptBound, {
      receiptBound, needsSetupClosed: directClosed && proxyClosed, status: consumeStatus,
    })
    const crossRouteLoginMatch = directLoginId !== null && directLoginId === proxyLoginId
    check('两路重复登录同一管理员 ID（同库交叉核）', crossRouteLoginMatch, {
      crossRouteLoginMatch, idMatch: crossRouteLoginMatch,
    })
    if (!receiptBound || !crossRouteLoginMatch) {
      throw new Error('post-write-verify-failed')
    }
  }
  await login(adminPage, ADMIN_USER, ADMIN_PASSWORD)
  await adminPage.waitForURL('**/today', { timeout: 20_000 })
  await adminPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  await adminPage.getByRole('heading', { name: '用户管理' }).waitFor({ timeout: 20_000 })
  await adminPage.getByRole('button', { name: '新建用户' }).click()
  const dialog = adminPage.getByRole('dialog')
  await dialog.waitFor()
  await dialog.getByLabel('用户名').fill(MEMBER_USER)
  await dialog.getByLabel('邮箱').fill(MEMBER_EMAIL)
  await dialog.getByLabel('初始密码').fill(MEMBER_PASSWORD)
  await dialog.getByRole('button', { name: '创建', exact: true }).click()
  await dialog.waitFor({ state: 'detached', timeout: 20_000 })
  const memberRow = adminPage.locator('.rounded-card').filter({ hasText: MEMBER_USER }).first()
  await memberRow.waitFor({ timeout: 20_000 })
  const rowText = await memberRow.innerText()
  // 成员 ID 独立回执：登录管理员后经只读列表回执取得创建成员 ID，
  // 后续所有 auth/me 比对都以它为准，不取首个命中的 /auth/me。
  {
    const adminToken = await adminPage.evaluate(() => {
      try { return localStorage.getItem('pim.accessToken') } catch { return null }
    })
    if (typeof adminToken === 'string' && adminToken.length > 0) {
      const listResponse = await adminPage.request.get(`${BASE}/api/v1/admin/users`, {
        headers: { Authorization: `Bearer ${adminToken}` },
      })
      if (listResponse.status() === 200) {
        try {
          const body = await listResponse.json()
          const rows = Array.isArray(body?.data) ? body.data : []
          const found = rows.find((u) => u?.username === MEMBER_USER)
          if (typeof found?.id === 'string' && found.id.length > 0) createdMemberId = found.id
        } catch { /* 保持空，后续硬断言会失败 */ }
      }
    }
  }
  check('管理员在用户管理页创建普通用户行', rowText.includes(MEMBER_USER), {
    count: await adminPage.locator('.rounded-card').filter({ hasText: MEMBER_USER }).count(),
  })
  check('新用户初始角色为普通用户', rowText.includes('普通用户'), {})
  check('新用户初始为启用状态', (await memberRow.getByRole('button', { name: '停用', exact: true }).count()) === 1, {})
  check('建号独立回执已取得成员 ID', createdMemberId !== null, {
    idMatch: createdMemberId !== null,
  })
  if (createdMemberId === null) throw new Error('refresh-unbound')
  memberId = createdMemberId

  step(CASE_MEMBER_ROUTE)
  const memberContext = await browser.newContext({ viewport: { width: 1280, height: 800 } })
  contexts.push(memberContext)
  const memberPage = await memberContext.newPage()
  let memberPageErrors = 0
  let memberConsoleErrors = 0
  memberPage.on('pageerror', () => { memberPageErrors += 1 })
  memberPage.on('console', (message) => { if (message.type() === 'error') memberConsoleErrors += 1 })
  memberPage.on('dialog', (d) => void d.accept())
  const memberMeEvents = []
  const memberSeqNow = attachMeRecorder(memberPage, memberMeEvents)
  await memberPage.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await login(memberPage, MEMBER_USER, MEMBER_PASSWORD)
  await memberPage.waitForURL('**/today', { timeout: 20_000 })
  {
    const boundToRefresh = beginRefresh(memberMeEvents, memberSeqNow)
    await memberPage.reload({ waitUntil: 'domcontentloaded' })
    const baselineMe = await waitForMe(memberMeEvents, boundToRefresh, (e) => e.status === 200 && e.role === 'user')
    const stored = await hasStoredToken(memberPage)
    const baselineOk = baselineMe !== null && memberId !== null && baselineMe.id === memberId
      && stored.ok && !stored.unreadable && stored.access && stored.refresh
    check('普通用户登录后本次刷新 auth/me 返回 200 与 role=user', baselineOk, {
      pathKey: '/api/v1/auth/me', method: 'GET',
      status: baselineMe?.status ?? 0, role: baselineMe?.role ?? undefined,
      boundToRefresh: baselineMe !== null, tokenReadOk: stored.ok,
      idMatch: baselineMe?.id === memberId, tokenReadFailed: stored.unreadable,
      hasAccessToken: stored.access,
    })
    if (!baselineOk) throw new Error('refresh-unbound')
  }
  await memberPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  await memberPage.getByText('需要管理员权限').waitFor({ timeout: 20_000 })
  const memberUserRowCount = await countRenderedUserRows(memberPage)
  check('普通用户直开 /settings/users 显示管理员权限提示且无真实用户行', memberUserRowCount === 0, {
    userRowCount: memberUserRowCount,
  })
  check('普通用户页没有新建用户按钮', (await memberPage.getByRole('button', { name: '新建用户' }).count()) === 0, {})

  step(CASE_PROMOTE)
  await adminPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  const promoteRow = adminPage.locator('.rounded-card').filter({ hasText: MEMBER_USER }).first()
  await promoteRow.getByRole('button', { name: '设为管理员' }).waitFor({ timeout: 20_000 })
  await promoteRow.getByRole('button', { name: '设为管理员' }).click()
  await promoteRow.getByRole('button', { name: '移除管理员' }).waitFor({ timeout: 20_000 })
  {
    const boundToRefresh = beginRefresh(memberMeEvents, memberSeqNow)
    await memberPage.reload({ waitUntil: 'domcontentloaded' })
    const promotedMe = await waitForMe(memberMeEvents, boundToRefresh, (e) => e.status === 200 && e.role === 'admin')
    const stored = await hasStoredToken(memberPage)
    const promoteOk = promotedMe !== null && memberId !== null && promotedMe.id === memberId
      && stored.ok && stored.access
    check('升为管理员后同会话本次刷新 auth/me 返回 role=admin 且身份一致', promoteOk, {
      pathKey: '/api/v1/auth/me', method: 'GET',
      status: promotedMe?.status ?? 0, role: promotedMe?.role ?? undefined,
      boundToRefresh: promotedMe !== null, tokenReadOk: stored.ok,
      idMatch: memberId !== null && promotedMe?.id === memberId,
      hasAccessToken: stored.access,
    })
    if (!promoteOk) throw new Error('refresh-unbound')
  }
  await memberPage.goto(`${BASE}/settings`, { waitUntil: 'domcontentloaded' })
  await memberPage.getByRole('link', { name: /用户管理/ }).waitFor({ timeout: 20_000 })
  check('刷新后设置中心出现用户管理入口', (await memberPage.getByRole('link', { name: /用户管理/ }).count()) > 0, {})
  await memberPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  await memberPage.getByRole('heading', { name: '用户管理' }).waitFor({ timeout: 20_000 })
  check('已提升会话可进入用户管理页', (await memberPage.getByRole('button', { name: '新建用户' }).count()) === 1, {})

  step(CASE_DEMOTE)
  await adminPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  const demoteRow = adminPage.locator('.rounded-card').filter({ hasText: MEMBER_USER }).first()
  await demoteRow.getByRole('button', { name: '移除管理员' }).waitFor({ timeout: 20_000 })
  await demoteRow.getByRole('button', { name: '移除管理员' }).click()
  await demoteRow.getByRole('button', { name: '设为管理员' }).waitFor({ timeout: 20_000 })
  {
    const boundToRefresh = beginRefresh(memberMeEvents, memberSeqNow)
    await memberPage.reload({ waitUntil: 'domcontentloaded' })
    const demotedMe = await waitForMe(memberMeEvents, boundToRefresh, (e) => e.status === 200 && e.role === 'user')
    const stored = await hasStoredToken(memberPage)
    const demoteOk = demotedMe !== null && memberId !== null && demotedMe.id === memberId
      && stored.ok && stored.access
    check('降为普通用户后同会话本次刷新 auth/me 返回 role=user 且身份一致', demoteOk, {
      pathKey: '/api/v1/auth/me', method: 'GET',
      status: demotedMe?.status ?? 0, role: demotedMe?.role ?? undefined,
      boundToRefresh: demotedMe !== null, tokenReadOk: stored.ok,
      idMatch: memberId !== null && demotedMe?.id === memberId,
      hasAccessToken: stored.access,
    })
    if (!demoteOk) throw new Error('refresh-unbound')
  }
  await memberPage.goto(`${BASE}/settings`, { waitUntil: 'domcontentloaded' })
  await memberPage.getByRole('heading', { name: '设置' }).waitFor({ timeout: 20_000 })
  check('降级后设置中心不再出现用户管理入口', (await memberPage.getByRole('link', { name: /用户管理/ }).count()) === 0, {})
  await memberPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  await memberPage.getByText('需要管理员权限').waitFor({ timeout: 20_000 })
  const demotedRowCount = await countRenderedUserRows(memberPage)
  check('降级后直开 /settings/users 再次被拦截且无真实用户行', demotedRowCount === 0, {
    userRowCount: demotedRowCount,
  })

  step(CASE_DISABLE)
  // 停用写入前在原上下文记录双凭据真实存在状态（裁决：取样必须在点击停用之前）。
  const preStored = await hasStoredToken(memberPage)
  const preTokensPresent = preStored.ok && !preStored.unreadable
    && preStored.access && preStored.refresh
  check('停用写入前原会话双凭据真实存在', preTokensPresent, {
    tokenReadOk: preStored.ok, tokenReadFailed: preStored.unreadable,
    preTokensPresent, hasAccessToken: preStored.access,
  })
  if (!preTokensPresent) throw new Error('refresh-unbound')
  await adminPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  const disableRow = adminPage.locator('.rounded-card').filter({ hasText: MEMBER_USER }).first()
  await disableRow.getByRole('button', { name: '停用', exact: true }).waitFor({ timeout: 20_000 })
  await disableRow.getByRole('button', { name: '停用', exact: true }).click()
  await disableRow.getByText('已停用', { exact: true }).waitFor({ timeout: 20_000 })
  check('管理员通过用户管理页停用普通用户', true, {})
  {
    const boundToRefresh = beginRefresh(memberMeEvents, memberSeqNow)
    await memberPage.reload({ waitUntil: 'domcontentloaded' })
    const disabledMe = await waitForMe(memberMeEvents, boundToRefresh, (e) => e.status === 401)
    await memberPage.waitForURL(
      (url) => new URL(url).pathname === '/login',
      { timeout: 20_000 },
    )
    await memberPage.getByRole('heading', { name: '登录 PIM' }).waitFor({ timeout: 20_000 })
    const stored = await hasStoredToken(memberPage)
    // 三态区分：双枚均 absent 且无 unreadable 才算清除；unreadable 一律不通过。
    const bothTokensCleared = stored.ok && !stored.unreadable
      && !stored.access && !stored.refresh
    const oldContentGone = (await memberPage.getByRole('heading', { name: '用户管理' }).count()) === 0
      && (await memberPage.getByText('需要管理员权限').count()) === 0
    const onLoginPage = new URL(memberPage.url()).pathname === '/login'
    check('停用后同会话本次刷新 auth/me 返回 401', disabledMe !== null && onLoginPage, {
      pathKey: '/api/v1/auth/me', method: 'GET',
      status: disabledMe?.status ?? 0,
      boundToRefresh: disabledMe !== null, tokenReadOk: stored.ok,
      tokenReadFailed: stored.unreadable,
      tokensCleared: bothTokensCleared, hasAccessToken: stored.access,
      errorCount: memberPageErrors, consoleErrorCount: memberConsoleErrors,
    })
    check('停用后双凭据被清除且已离开认证界面', bothTokensCleared && onLoginPage, {
      tokenReadOk: stored.ok, tokenReadFailed: stored.unreadable,
      bothTokensCleared, tokensCleared: bothTokensCleared,
      hasAccessToken: stored.access,
    })
    check('停用后旧认证内容不再渲染', oldContentGone, {
      oldContentGone, tokenReadOk: stored.ok, tokenReadFailed: stored.unreadable,
      bothTokensCleared,
      count: await memberPage.getByRole('heading', { name: '用户管理' }).count(),
    })
    if (disabledMe === null || !bothTokensCleared || !oldContentGone || !onLoginPage) {
      throw new Error('refresh-unbound')
    }
  }

  step(CASE_REENABLE)
  await adminPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  const enableRow = adminPage.locator('.rounded-card').filter({ hasText: MEMBER_USER }).first()
  await enableRow.getByRole('button', { name: '启用' }).waitFor({ timeout: 20_000 })
  await enableRow.getByRole('button', { name: '启用' }).click()
  await enableRow.getByRole('button', { name: '停用', exact: true }).waitFor({ timeout: 20_000 })
  check('管理员重新启用普通用户', true, {})
  const reloginContext = await browser.newContext({ viewport: { width: 1280, height: 800 } })
  contexts.push(reloginContext)
  const reloginPage = await reloginContext.newPage()
  reloginPage.on('dialog', (d) => void d.accept())
  const reloginMeEvents = []
  const reloginSeqNow = attachMeRecorder(reloginPage, reloginMeEvents)
  await reloginPage.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await login(reloginPage, MEMBER_USER, MEMBER_PASSWORD)
  await reloginPage.waitForURL('**/today', { timeout: 20_000 })
  const boundToRefresh = beginRefresh(reloginMeEvents, reloginSeqNow)
  await reloginPage.reload({ waitUntil: 'domcontentloaded' })
  const reloginMe = await waitForMe(reloginMeEvents, boundToRefresh, (e) => e.status === 200 && e.role === 'user')
  const reloginStored = await hasStoredToken(reloginPage)
  const reloginOk = reloginMe !== null && memberId !== null && reloginMe.id === memberId
    && reloginStored.ok && !reloginStored.unreadable && reloginStored.access && reloginStored.refresh
  check('重新启用后同一账号可再次登录且双凭据齐备', reloginOk, {
    pathKey: '/api/v1/auth/me', method: 'GET',
    status: reloginMe?.status ?? 0, role: reloginMe?.role ?? undefined,
    boundToRefresh: reloginMe !== null, tokenReadOk: reloginStored.ok,
    tokenReadFailed: reloginStored.unreadable,
    idMatch: memberId !== null && reloginMe?.id === memberId,
    hasAccessToken: reloginStored.access,
  })
  check('再次登录的身份与原用户 ID 一致', memberId !== null && reloginMe?.id === memberId, {
    idMatch: memberId !== null && reloginMe?.id === memberId,
  })
  if (!reloginOk) throw new Error('refresh-unbound')

  step(CASE_NO_REGISTER)
  const anonContext = await browser.newContext({ viewport: { width: 1280, height: 800 } })
  contexts.push(anonContext)
  const anonPage = await anonContext.newPage()
  await anonPage.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await anonPage.getByRole('heading', { name: '登录 PIM' }).waitFor({ timeout: 20_000 })
  const loginRegisterControls = await countRegisterControls(anonPage)
  check('登录页无注册或自助创建账号控件', loginRegisterControls === 0, {
    noRegisterControl: loginRegisterControls === 0, count: loginRegisterControls,
    hasAccessToken: (await hasStoredToken(anonPage)).access,
  })
  await reloginPage.goto(`${BASE}/first-admin`, { waitUntil: 'domcontentloaded' })
  // 等最终同源落地页挂载完成再核（裁决第 4 项）：已登录用户经 /login 中转到
  // /today，等待 pathname 为 /today 且该页已渲染标志（标题「今日」）出现，
  // 未挂载的中转页计数为零不能证明最终落地页无入口。
  await reloginPage.waitForURL(
    (url) => new URL(url).origin === VERIFIED_ORIGIN && new URL(url).pathname === '/today',
    { timeout: 20_000 },
  )
  await reloginPage.getByRole('heading', { name: '今日' }).waitFor({ timeout: 20_000 })
  const landedPath = new URL(reloginPage.url()).pathname
  const landedMounted = landedPath === '/today'
    && (await reloginPage.getByRole('heading', { name: '今日' }).count()) > 0
  const landedRegisterControls = await countRegisterControls(reloginPage)
  check('初始化关闭后最终落地页已挂载且无自助注册控件', landedMounted && landedRegisterControls === 0, {
    landedMounted, noRegisterControl: landedRegisterControls === 0, count: landedRegisterControls,
  })
  if (!landedMounted) throw new Error('refresh-unbound')
  await reloginPage.goto(`${BASE}/settings`, { waitUntil: 'domcontentloaded' })
  await reloginPage.getByRole('heading', { name: '设置' }).waitFor({ timeout: 20_000 })
  const settingsRegisterControls = await countRegisterControls(reloginPage)
  check('普通用户设置入口无自助注册控件', settingsRegisterControls === 0, {
    noRegisterControl: settingsRegisterControls === 0, count: settingsRegisterControls,
  })
  const registerApi = await request.newContext({ baseURL: API_BASE })
  // maxRedirects: 0 取原始响应：最终页面 404 不等于原端点 404（裁决第 4 项）。
  const register = await registerApi.post('/api/v1/auth/register', {
    maxRedirects: 0,
    data: {
      username: 'self-service-q01-lifecycle',
      email: 'self-service-q01-lifecycle@example.invalid',
      password: MEMBER_PASSWORD,
    },
  })
  check('POST /api/v1/auth/register 返回 404', register.status() === 404, {
    pathKey: '/api/v1/auth/register', method: 'POST', status: register.status(),
  })
  await registerApi.dispose()

  check('管理员页面无未捕获异常', adminPageErrors === 0, { errorCount: adminPageErrors })
  check('成员页面无未捕获异常', memberPageErrors === 0, {
    errorCount: memberPageErrors, consoleErrorCount: memberConsoleErrors,
  })
  // 全流程无异常走到末尾才认定写后核验完成：此前只确认了初始化与写后
  // 交叉核，后续任一阶段抛错都仍归 post-write-verify-failed、退出 2。
  flowState.postWriteVerified = true
} catch (error) {
  // 第五轮 Important 3：201 已确认后（writePhase === 'committed'），导航、
  // 挂载、核验接口等任何抛错都统一升级为 post-write-verify-failed，退出 2
  // 并用写后文案；只有 committed 之前才按原分类（stack/rejected/unknown）。
  const rawKind = safeErrorKind(error)
  const alreadyCommitted = flowState.writePhase === 'committed'
  const kind = alreadyCommitted ? 'post-write-verify-failed' : rawKind
  const blockedKinds = new Set([
    'stack-mismatch', 'initialize-rejected', 'initialize-unknown', 'initialize-unexpected',
    'post-write-verify-failed',
  ])
  if (blockedKinds.has(kind)) {
    // Important 2：BLOCKED 不是成功的 CASE_CREATE。无回执、201 后导航/挂载/
    // 核验异常和未执行分支均必须让生命周期用例最终为 FAIL，不能只改进程
    // 退出码而留下 passed>0、failed===0 的 PASS 汇总。
    if (currentCase === CASE_CREATE || flowState.writePhase !== 'not-executed') {
      recordCaseFailure(CASE_CREATE, '初始化生命周期进入 BLOCKED，CASE_CREATE 不得 PASS', {
        preWriteBlocked: true,
        writeCommitted: flowState.writePhase === 'committed',
        writeUnknown: flowState.writePhase === 'unknown',
      })
    }
    // 已识别的栈/初始化分类按 BLOCKED 语义结束（退出码 2）。文案与退出码由
    // summarizeOutcome 从同一 flowState 合成，与自检驱动路径共用同一函数。
    blocked = true
    // committed 后任何异常都必须是写后失败；verified 只在全流程末尾置 true，
    // 抛错时它仍为 false。若此处为 true 只可能是非 committed 异常被误升，
    // 仍统一走写后条目，避免落到 browser-exception 退出 1。
    const lateAfterVerified = alreadyCommitted && flowState.postWriteVerified
    const outcomeNow = summarizeOutcome({
      currentCase, writePhase: flowState.writePhase, postWriteVerified: flowState.postWriteVerified,
      lateAfterVerified,
    })
    const phaseWord = outcomeNow.kind
    console.log(`  ❌ 隔离栈/初始化分类停写 phase=${phaseWord}`)
    console.log(`       BLOCKED error=${outcomeNow.kind} step=${outcomeNow.stepName}`)
  } else {
    failed += 1
    const result = caseResults.get(currentCase)
    if (result) result.failed += 1
    console.log('  ❌ 浏览器流程异常')
    console.log(`       error=${kind} ${STEPS.has(currentCase) ? `step=${currentCase}` : 'step=start'}`)
  }
} finally {
  for (const context of contexts) await context.close().catch(() => {})
  await browser?.close().catch(() => {})
}

for (const row of renderCaseResults(caseResults)) console.log(row)
if (blocked) {
  const finalOutcome = summarizeOutcome({
    currentCase, writePhase: flowState.writePhase, postWriteVerified: flowState.postWriteVerified,
    lateAfterVerified: flowState.writePhase === 'committed' && flowState.postWriteVerified,
  })
  console.log(`\n结果：BLOCKED ${finalOutcome.summary}`)
  process.exit(finalOutcome.exitCode)
}
console.log(`\n结果：${passed} passed, ${failed} failed`)
process.exit(failed === 0 ? 0 : 1)
