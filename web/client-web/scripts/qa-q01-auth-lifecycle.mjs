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
 * 同实例证明只用现有真实 API 表面（无虚构路由/回显头，裁决第 1 项）：
 * 脚本先只读核直连与代理两路的版本/webSha 与空库状态（needsSetup 两路一致），
 * 再经 preview 真实初始化页用一次性 bootstrap token 建首个管理员，并以
 * `POST /api/setup/initialize` 消费回执 `201` 为绑定证据——令牌只存在于
 * 启动实例所写的一次性库，消费成功即证明预览代理与直连同实例同库；
 * 随后以新管理员经两路重复登录取得同一用户 ID、且 proxy 路 `needsSetup`
 * 已关闭作交叉核。同版异实例在建号前因状态/版本/工件不一致按 BLOCKED
 * （退出码 2）停写，绝不以版本相等冒充同实例。
 * 环境变量：
 *   PIM_QA_BASE            Web preview origin（默认 http://127.0.0.1:4173）
 *   PIM_QA_API_BASE        API origin（默认 PIM_API_TARGET 或 http://127.0.0.1:5999）
 *   PIM_BOOTSTRAP_TOKEN    一次性初始化 token（只进进程内存，绝不打印）
 *   PIM_QA_PASSWORD        合成管理员密码（绝不打印）
 *   PIM_QA_MEMBER_PASSWORD 合成普通用户密码（缺省回落 PIM_QA_PASSWORD）
 *   PIM_QA_HEAD            本轮完整 git SHA（必填，40 位十六进制）
 *   PIM_QA_EXPECTED_API_VERSION 启动回执中的 API 版本串（必填）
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
const MEMBER_EMAIL = `${MEMBER_USER}@example.invalid`
let blocked = false

let failed = 0
let passed = 0
let currentCase = 'start'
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
    'stack-mismatch', 'refresh-unbound',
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
    const safe = renderFields(fields)
    console.log(`  ❌ ${name}${safe ? ` ${safe}` : ''}`)
  }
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
 * 写前只读预检（裁决第 1 项，只用现有真实 API 表面）：核两路版本与期望一致、
 * 两路 webSha 一致、两路空库状态一致（均须为待初始化的新鲜隔离库）、Web 构建
 * gitSha 与必填 head 一致、环回与非生产标签。任一不符抛 `stack-mismatch`，
 * 外层按 BLOCKED（退出码 2）停写。同实例同库的最终证明在建号回执链完成
 * （见 CASE_CREATE：preview 消费一次性令牌 201 + 两路状态关闭 + 两路登录同 ID）。
 * 同版异实例若直连/代理状态或版本不一致，在此即停；状态同为待初始化但令牌
 * 不属于代理实例时，消费回执非 201 在回执链停写——均不以版本相等冒充证明。
 */
async function assertIsolatedStackPrecheck() {
  const api = await request.newContext({ baseURL: API_BASE })
  let directVersion = null
  let proxyVersion = null
  let directSha = null
  let proxySha = null
  let directNeeds = null
  let proxyNeeds = null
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
    }
    const proxyVersionMatch = proxy.status() === 200
      && proxyVersion !== null && proxyVersion === EXPECTED_API_VERSION
    check('经 preview 代理的 API 版本等于期望版本', proxyVersionMatch, {
      pathKey: '/api/version', method: 'GET', status: proxy.status(),
      versionOk: proxyVersionMatch, proxyVersionMatch,
    })
    const webShaAgree = directSha !== null && proxySha !== null && directSha === proxySha
    check('两路内嵌 Web 工件标识一致', webShaAgree, { webVersionOk: webShaAgree })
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
    const samePrecheck = directVersionMatch && proxyVersionMatch && webShaAgree && bothNeedSetup
    check('写前双路表面一致（版本/工件/库状态）', samePrecheck, { sameInstance: samePrecheck })
    if (!samePrecheck) throw new Error('stack-mismatch')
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
}

/** 把错误分类为安全枚举：只回显固定分类，不回显异常消息原值。 */
function safeErrorKind(error) {
  const message = error instanceof Error ? error.message : ''
  if (message === 'stack-mismatch') return 'stack-mismatch'
  if (message === 'refresh-unbound') return 'refresh-unbound'
  return 'browser-exception'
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
  emitMe(VERIFIED_ORIGIN, 25, 'admin', 'order-b')
  emitMe(VERIFIED_ORIGIN, 5, 'admin', 'order-a')
  emitMe('http://127.0.0.1:5999', 5, 'admin', 'foreign-member')
  await new Promise((resolve) => setTimeout(resolve, 120))
  const settled = fakeStore.filter((e) => e.settled)
  const lateRejected = settled.some((e) => e.id === 'late-member' && !boundControls(e))
  const freshAccepted = settled.filter((e) => boundControls(e)).length >= 2
    && settled.some((e) => e.id === 'order-a' && boundControls(e))
    && settled.some((e) => e.id === 'order-b' && boundControls(e))
  const foreignRejected = settled.some((e) => e.id === 'foreign-member' && !boundControls(e))
  if (!lateRejected || !freshAccepted || !foreignRejected) {
    console.error('::error::刷新代次绑定自检失败')
    process.exit(1)
  }
  // 同版不同实例负对照（逻辑层）：回执链任一环不匹配必须拒——直连/代理状态不一致、
  // 版本不一致、消费回执非 201、两路登录 ID 不一致，任一出现即 BLOCKED 停写。
  const receiptOk = (s) => s.directNeedsSetup === true && s.proxyNeedsSetup === true
    && s.directVersion === s.proxyVersion && s.consumeStatus === 201
    && s.directLoginId !== null && s.directLoginId === s.proxyLoginId
  if (receiptOk({ directNeedsSetup: true, proxyNeedsSetup: false, directVersion: 'v1', proxyVersion: 'v1', consumeStatus: 201, directLoginId: 'u1', proxyLoginId: 'u1' })
    || receiptOk({ directNeedsSetup: true, proxyNeedsSetup: true, directVersion: 'v1', proxyVersion: 'v2', consumeStatus: 201, directLoginId: 'u1', proxyLoginId: 'u1' })
    || receiptOk({ directNeedsSetup: true, proxyNeedsSetup: true, directVersion: 'v1', proxyVersion: 'v1', consumeStatus: 200, directLoginId: 'u1', proxyLoginId: 'u1' })
    || receiptOk({ directNeedsSetup: true, proxyNeedsSetup: true, directVersion: 'v1', proxyVersion: 'v1', consumeStatus: 201, directLoginId: 'u1', proxyLoginId: 'u2' })
    || !receiptOk({ directNeedsSetup: true, proxyNeedsSetup: true, directVersion: 'v1', proxyVersion: 'v1', consumeStatus: 201, directLoginId: 'u1', proxyLoginId: 'u1' })) {
    console.error('::error::实例绑定对照失败')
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
if (!/^[0-9a-f]{40}$/.test(EXPECTED_HEAD) || !EXPECTED_API_VERSION || !DB_LABEL) {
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
  // 同实例证明（裁决第 1 项，只用现有真实 API 表面）：只读双路核版本/工件/空库状态，
  // 再经 preview 真实初始化消费一次性令牌（201 回执）作同实例同库绑定证据，
  // 并以两路重复登录同一用户 ID 交叉核。任一不符 BLOCKED 停写（退出码 2）。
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
  // 消费回执绑定：令牌只存在于启动实例的一次性库，经 preview 消费成功(201 等价
  // 的页面落地 + 直连状态关闭）才认定同实例；此为全流程唯一一次写回执，不重放。
  let consumeStatus = 0
  adminPage.on('response', (response) => {
    try {
      if (new URL(response.url()).pathname === '/api/setup/initialize'
        && response.request().method() === 'POST') consumeStatus = response.status()
    } catch { /* 忽略 */ }
  })
  await adminPage.getByRole('button', { name: '创建管理员' }).click()
  await adminPage.waitForURL('**/login', { timeout: 20_000 })
  await adminPage.getByRole('heading', { name: '登录 PIM' }).waitFor()
  {
    // 回执交叉核：直连与代理两路均已关闭初始化、且两路登录同一管理员 ID。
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
      const dl = await probe.post('/api/setup/status', { data: {} }).catch(() => null)
      void dl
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
    if (!receiptBound || !crossRouteLoginMatch) throw new Error('stack-mismatch')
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
} catch (error) {
  const kind = safeErrorKind(error)
  if (kind === 'stack-mismatch') {
    // 已识别的栈不符按工单分类 BLOCKED，以安全方式（退出码 2）结束，不落入 FAIL 汇总。
    blocked = true
    console.log('  ❌ 同次隔离启动核验不符，停写')
    console.log(`       BLOCKED error=stack-mismatch ${STEPS.has(currentCase) ? `step=${currentCase}` : 'step=start'}`)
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

for (const name of CASES) {
  const result = caseResults.get(name)
  const ok = result && result.failed === 0 && result.passed > 0
  console.log(`CASE_RESULT ${name} ${ok ? 'PASS' : 'FAIL'}`)
}
if (blocked) {
  console.log('\n结果：BLOCKED stack-mismatch（未执行写操作）')
  process.exit(2)
}
console.log(`\n结果：${passed} passed, ${failed} failed`)
process.exit(failed === 0 ? 0 : 1)
