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
 *   - PIM_QA_DB_LABEL 为一次性数据库名（禁止含 prod），用于隔离标识断言；
 *   - PIM_QA_HEAD（可选）为本轮构建的完整 git SHA，用于核 web-version.json。
 * 环境变量：
 *   PIM_QA_BASE            Web preview origin（默认 http://127.0.0.1:4173）
 *   PIM_QA_API_BASE        API origin（默认 PIM_API_TARGET 或 http://127.0.0.1:5999）
 *   PIM_BOOTSTRAP_TOKEN    一次性初始化 token（只进进程内存，绝不打印）
 *   PIM_QA_PASSWORD        合成管理员密码（绝不打印）
 *   PIM_QA_MEMBER_PASSWORD 合成普通用户密码（缺省回落 PIM_QA_PASSWORD）
 *   PIM_QA_ADMIN_USERNAME  默认 qa-q01-lifecycle-admin
 *   PIM_QA_MEMBER_USERNAME 默认 qa-q01-lifecycle-member
 *   PIM_QA_CHROMIUM_EXECUTABLE 可选显式 Chromium 路径
 *
 * 日志只输出具名断言与安全分类字段（方法、路径、HTTP 状态、角色枚举、
 * 用户 ID 布尔匹配、token 是否存在的布尔值、错误计数），不输出 token、
 * 密码、Cookie、响应正文或凭据散列。未知字段一律丢弃。
 * 自检：PIM_QA_SAFE_OUTPUT_SELF_TEST=1 或 --self-test（不启动浏览器，
 * 应打印 status=clean selfTest=q01-auth-lifecycle-output）。
 * 缺失必需环境或非环回地址时以退出码 2 停止（BLOCKED），不降级为 mock。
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
const MEMBER_EMAIL = `${MEMBER_USER}@example.invalid`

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
])
const INT_FIELDS = {
  status: [100, 599],
  count: [0, 1_000_000_000],
  errorCount: [0, 1_000_000],
  consoleErrorCount: [0, 1_000_000],
  userRowCount: [0, 1_000_000],
}
const ENUM_FIELDS = {
  error: new Set(['browser-exception', 'missing-env', 'upstream-response-invalid']),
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

/** 记录某页面后续 /api/v1/auth/me 的状态与角色枚举（不记录正文原值）。 */
function attachMeRecorder(page, store) {
  page.on('response', (response) => {
    void (async () => {
      try {
        if (new URL(response.url()).pathname !== '/api/v1/auth/me') return
        let role = null
        let id = null
        try {
          const body = await response.json()
          if (typeof body?.data?.role === 'string') role = body.data.role
          if (typeof body?.data?.id === 'string') id = body.data.id
        } catch { /* 401 空正文等：只保留状态码 */ }
        store.push({ status: response.status(), role, id })
      } catch { /* 忽略非本页响应 */ }
    })()
  })
}

async function waitForMe(store, predicate, timeoutMs = 20_000) {
  const deadline = Date.now() + timeoutMs
  while (Date.now() < deadline) {
    const hit = store.find(predicate)
    if (hit) return hit
    await new Promise((resolve) => setTimeout(resolve, 200))
  }
  return null
}

async function hasStoredToken(page) {
  return page.evaluate(() => {
    const read = (key) => {
      try { return localStorage.getItem(key) } catch { return null }
    }
    const access = read('pim.accessToken')
    const refresh = read('pim.refreshToken')
    return {
      access: typeof access === 'string' && access.length > 0,
      refresh: typeof refresh === 'string' && refresh.length > 0,
    }
  })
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
if (!isLoopbackOrigin(BASE) || !isLoopbackOrigin(API_BASE)) {
  console.error('BLOCKED non-loopback-origin error=missing-env')
  process.exit(2)
}

let browser = null
const contexts = []
let memberId = null
try {
  browser = await chromium.launch({
    executablePath: process.env.PIM_QA_CHROMIUM_EXECUTABLE || undefined,
  })

  const adminContext = await browser.newContext({ viewport: { width: 1440, height: 900 } })
  contexts.push(adminContext)
  const adminPage = await adminContext.newPage()
  let adminPageErrors = 0
  adminPage.on('pageerror', () => { adminPageErrors += 1 })
  adminPage.on('dialog', (dialog) => void dialog.accept())

  step(CASE_STACK)
  const api = await request.newContext({ baseURL: API_BASE })
  const health = await api.get('/health')
  check('隔离 API /health 可达', health.status() === 200, {
    pathKey: '/health', method: 'GET', status: health.status(), healthOk: health.status() === 200,
  })
  const version = await api.get('/api/version')
  check('隔离 API /api/version 可达', version.status() === 200, {
    pathKey: '/api/version', method: 'GET', status: version.status(), versionOk: version.status() === 200,
  })
  await api.dispose()
  const webVersionResponse = await adminPage.request.get(`${BASE}/web-version.json`)
  let webVersionSha = null
  if (webVersionResponse.status() === 200) {
    try {
      const body = await webVersionResponse.json()
      if (typeof body?.gitSha === 'string') webVersionSha = body.gitSha
    } catch { /* 保持空 */ }
  }
  check('同 head Web 构建产物可达（web-version.json）', webVersionResponse.status() === 200, {
    pathKey: '/web-version.json', method: 'GET', status: webVersionResponse.status(),
    webVersionOk: webVersionResponse.status() === 200,
  })
  if (EXPECTED_HEAD) {
    const gitShaMatch = webVersionSha !== null && EXPECTED_HEAD.startsWith(webVersionSha)
    check('Web 构建 gitSha 与本轮 head 一致', gitShaMatch, { gitShaMatch })
  }
  const loopbackOk = isLoopbackOrigin(BASE) && isLoopbackOrigin(API_BASE)
  const dbLabelValid = /^[A-Za-z0-9_-]{1,64}$/.test(DB_LABEL) && !/prod/i.test(DB_LABEL)
  check('Web 与 API 均为环回隔离 origin', loopbackOk, { loopbackOk })
  check('数据库隔离标识有效且非生产', dbLabelValid, { dbLabelValid })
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
  await adminPage.getByRole('button', { name: '创建管理员' }).click()
  await adminPage.waitForURL('**/login', { timeout: 20_000 })
  await adminPage.getByRole('heading', { name: '登录 PIM' }).waitFor()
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
  check('管理员在用户管理页创建普通用户行', rowText.includes(MEMBER_USER), {
    count: await adminPage.locator('.rounded-card').filter({ hasText: MEMBER_USER }).count(),
  })
  check('新用户初始角色为普通用户', rowText.includes('普通用户'), {})
  check('新用户初始为启用状态', (await memberRow.getByRole('button', { name: '停用', exact: true }).count()) === 1, {})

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
  attachMeRecorder(memberPage, memberMeEvents)
  await memberPage.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await login(memberPage, MEMBER_USER, MEMBER_PASSWORD)
  await memberPage.waitForURL('**/today', { timeout: 20_000 })
  {
    memberMeEvents.length = 0
    await memberPage.reload({ waitUntil: 'domcontentloaded' })
    const baselineMe = await waitForMe(memberMeEvents, (e) => e.status === 200 && e.role === 'user')
    memberId = baselineMe?.id ?? null
    const stored = await hasStoredToken(memberPage)
    check('普通用户登录后 auth/me 返回 200 与 role=user', baselineMe !== null, {
      pathKey: '/api/v1/auth/me', method: 'GET',
      status: baselineMe?.status ?? 0, role: baselineMe?.role ?? undefined,
      hasAccessToken: stored.access,
    })
  }
  await memberPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  await memberPage.getByText('需要管理员权限').waitFor({ timeout: 20_000 })
  const memberUserRowCount = await memberPage.getByRole('button', { name: '停用', exact: true }).count()
    + await memberPage.getByRole('button', { name: '设为管理员' }).count()
  check('普通用户直开 /settings/users 显示管理员权限提示', true, {
    userRowCount: memberUserRowCount,
  })
  check('普通用户不渲染任何用户行', memberUserRowCount === 0, { userRowCount: memberUserRowCount })
  check('普通用户页不出现用户邮箱', (await memberPage.getByText(MEMBER_EMAIL, { exact: true }).count()) === 0, {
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
    memberMeEvents.length = 0
    await memberPage.reload({ waitUntil: 'domcontentloaded' })
    const promotedMe = await waitForMe(memberMeEvents, (e) => e.status === 200 && e.role === 'admin')
    const stored = await hasStoredToken(memberPage)
    check('升为管理员后同会话刷新 auth/me 返回 role=admin', promotedMe !== null, {
      pathKey: '/api/v1/auth/me', method: 'GET',
      status: promotedMe?.status ?? 0, role: promotedMe?.role ?? undefined,
      idMatch: memberId !== null && promotedMe?.id === memberId,
      hasAccessToken: stored.access,
    })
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
    memberMeEvents.length = 0
    await memberPage.reload({ waitUntil: 'domcontentloaded' })
    const demotedMe = await waitForMe(memberMeEvents, (e) => e.status === 200 && e.role === 'user')
    const stored = await hasStoredToken(memberPage)
    check('降为普通用户后同会话刷新 auth/me 返回 role=user', demotedMe !== null, {
      pathKey: '/api/v1/auth/me', method: 'GET',
      status: demotedMe?.status ?? 0, role: demotedMe?.role ?? undefined,
      idMatch: memberId !== null && demotedMe?.id === memberId,
      hasAccessToken: stored.access,
    })
  }
  await memberPage.goto(`${BASE}/settings`, { waitUntil: 'domcontentloaded' })
  await memberPage.getByRole('heading', { name: '设置' }).waitFor({ timeout: 20_000 })
  check('降级后设置中心不再出现用户管理入口', (await memberPage.getByRole('link', { name: /用户管理/ }).count()) === 0, {})
  await memberPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  await memberPage.getByText('需要管理员权限').waitFor({ timeout: 20_000 })
  check('降级后直开 /settings/users 再次被拦截', true, {
    userRowCount: await memberPage.getByRole('button', { name: '停用', exact: true }).count(),
  })

  step(CASE_DISABLE)
  await adminPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  const disableRow = adminPage.locator('.rounded-card').filter({ hasText: MEMBER_USER }).first()
  await disableRow.getByRole('button', { name: '停用', exact: true }).waitFor({ timeout: 20_000 })
  await disableRow.getByRole('button', { name: '停用', exact: true }).click()
  await disableRow.getByText('已停用', { exact: true }).waitFor({ timeout: 20_000 })
  check('管理员通过用户管理页停用普通用户', true, {})
  {
    memberMeEvents.length = 0
    await memberPage.reload({ waitUntil: 'domcontentloaded' })
    const disabledMe = await waitForMe(memberMeEvents, (e) => e.status === 401)
    await memberPage.waitForURL(
      (url) => new URL(url).pathname === '/login',
      { timeout: 20_000 },
    )
    await memberPage.getByRole('heading', { name: '登录 PIM' }).waitFor({ timeout: 20_000 })
    const stored = await hasStoredToken(memberPage)
    const tokensCleared = !stored.access && !stored.refresh
    check('停用后同会话刷新 auth/me 返回 401', disabledMe !== null, {
      pathKey: '/api/v1/auth/me', method: 'GET',
      status: disabledMe?.status ?? 0,
      tokensCleared, hasAccessToken: stored.access,
      errorCount: memberPageErrors, consoleErrorCount: memberConsoleErrors,
    })
    check('停用后页面回到登录页且旧内容消失', new URL(memberPage.url()).pathname === '/login', {
      tokensCleared, hasAccessToken: stored.access,
      count: await memberPage.getByRole('heading', { name: '用户管理' }).count(),
    })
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
  attachMeRecorder(reloginPage, reloginMeEvents)
  await reloginPage.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await login(reloginPage, MEMBER_USER, MEMBER_PASSWORD)
  await reloginPage.waitForURL('**/today', { timeout: 20_000 })
  reloginMeEvents.length = 0
  await reloginPage.reload({ waitUntil: 'domcontentloaded' })
  const reloginMe = await waitForMe(reloginMeEvents, (e) => e.status === 200)
  const reloginStored = await hasStoredToken(reloginPage)
  check('重新启用后同一账号可再次登录', reloginMe !== null, {
    pathKey: '/api/v1/auth/me', method: 'GET',
    status: reloginMe?.status ?? 0, role: reloginMe?.role ?? undefined,
    idMatch: memberId !== null && reloginMe?.id === memberId,
    hasAccessToken: reloginStored.access,
  })
  check('再次登录的身份与原用户 ID 一致', memberId !== null && reloginMe?.id === memberId, {
    idMatch: memberId !== null && reloginMe?.id === memberId,
  })

  step(CASE_NO_REGISTER)
  const anonContext = await browser.newContext({ viewport: { width: 1280, height: 800 } })
  contexts.push(anonContext)
  const anonPage = await anonContext.newPage()
  await anonPage.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await anonPage.getByRole('heading', { name: '登录 PIM' }).waitFor({ timeout: 20_000 })
  const loginRegisterControls = (await anonPage.getByRole('link', { name: /注册/ }).count())
    + (await anonPage.getByRole('button', { name: /注册|创建账号|邮箱注册/ }).count())
  check('登录页无注册或自助创建账号控件', loginRegisterControls === 0, {
    noRegisterControl: loginRegisterControls === 0, count: loginRegisterControls,
    hasAccessToken: (await hasStoredToken(anonPage)).access,
  })
  await reloginPage.goto(`${BASE}/first-admin`, { waitUntil: 'domcontentloaded' })
  await reloginPage.waitForURL(
    (url) => new URL(url).pathname !== '/first-admin',
    { timeout: 20_000 },
  )
  check('初始化关闭后 /first-admin 不可达', new URL(reloginPage.url()).pathname !== '/first-admin', {})
  await reloginPage.goto(`${BASE}/settings`, { waitUntil: 'domcontentloaded' })
  await reloginPage.getByRole('heading', { name: '设置' }).waitFor({ timeout: 20_000 })
  const settingsRegisterControls = (await reloginPage.getByRole('link', { name: /注册/ }).count())
    + (await reloginPage.getByRole('button', { name: /注册|创建账号/ }).count())
  check('普通用户设置入口无自助注册控件', settingsRegisterControls === 0, {
    noRegisterControl: settingsRegisterControls === 0, count: settingsRegisterControls,
  })
  const registerApi = await request.newContext({ baseURL: API_BASE })
  const register = await registerApi.post('/api/v1/auth/register', {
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
} catch {
  failed += 1
  const result = caseResults.get(currentCase)
  if (result) result.failed += 1
  console.log('  ❌ 浏览器流程异常')
  console.log(`       error=browser-exception ${STEPS.has(currentCase) ? `step=${currentCase}` : 'step=start'}`)
} finally {
  for (const context of contexts) await context.close().catch(() => {})
  await browser?.close().catch(() => {})
}

for (const name of CASES) {
  const result = caseResults.get(name)
  const ok = result && result.failed === 0 && result.passed > 0
  console.log(`CASE_RESULT ${name} ${ok ? 'PASS' : 'FAIL'}`)
}
console.log(`\n结果：${passed} passed, ${failed} failed`)
process.exit(failed === 0 ? 0 : 1)
