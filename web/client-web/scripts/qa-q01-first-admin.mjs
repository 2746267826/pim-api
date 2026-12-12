/*
 * Q01 / WO-Q01-AUTH-SCOPE 未交验收片：真实浏览器首屏初始化回归。
 *
 * 与 qa-first-admin.mjs 的分工：本脚本只做「空库状态 → 一次性初始化 →
 * 回到登录入口」这一段首屏证据，绑定实际合并基线
 * 35d7002069cd09be894b78520d420af4c3ca4147（auth 读取 f10d70e1，
 * contract/modules/auth.json blob d4896a8c… 在三处一致）。
 * 第二账号管理 / 改角色 / 停用 / 普通用户受限的浏览器全链路仍由
 * qa-first-admin.mjs 承担；API 侧对应断言在本片同步补入
 * first-admin-multiprocess-acceptance.py、first-admin-rate-limit-acceptance.py
 * 与 FirstAdminSetupE2ETests.cs。
 *
 * 具名 Android / Windows 真机首启不在本脚本范围，记 NOT-VERIFIED，
 * 不得用本脚本结果冒充真机证据。
 *
 * 运行前（隔离 Actions runner，禁止指向生产库）：
 *   - 真 API + 真 PostgreSQL 已启动且为空库，preview 以 PIM_API_TARGET
 *     指向该 API；
 *   - 空库启动日志里的 bootstrap token 已提取到 PIM_BOOTSTRAP_TOKEN；
 *   - PIM_QA_PASSWORD 为本轮合成管理员密码（runner 600 文件）。
 *
 * 日志只输出断言名与白名单类型化字段，不输出 token、密码或访问令牌。
 * 自检：PIM_QA_SAFE_OUTPUT_SELF_TEST=1（不启动浏览器，应打印
 * status=clean selfTest=q01-browser-output）。
 */
import { chromium, request } from 'playwright'

const BASE = (process.env.PIM_QA_BASE ?? 'http://127.0.0.1:4173').replace(/\/+$/, '')
const TOKEN = process.env.PIM_BOOTSTRAP_TOKEN ?? ''
const ADMIN_USER = process.env.PIM_QA_ADMIN_USERNAME ?? 'qa-first-admin'
const PASSWORD = process.env.PIM_QA_PASSWORD ?? ''

let failed = 0
let passed = 0
let currentStep = 'start'

// 扫描前诊断只接受调用端按字段类型构造的值：真布尔、有限范围整数、
// 显式枚举字符串。响应正文、响应头原值、异常消息和任意上游文本都不打印。
const BOOL_FIELDS = new Set([
  'needsSetup', 'cacheControlNoStore', 'statusOk', 'hasAccessToken',
])
const INT_FIELDS = {
  status: [100, 599],
  code: [0, 99999],
  count: [0, 1_000_000_000],
  errorCount: [0, 1_000_000],
}
const ENUM_FIELDS = {
  error: new Set([
    'browser-exception',
    'cache-control-missing',
    'upstream-response-invalid',
  ]),
}
const STEPS = new Set([
  'start',
  '空库状态',
  '一次性初始化',
  '初始化后回到登录入口',
  '初始化入口关闭',
])

function renderBool(value) {
  return typeof value === 'boolean' ? String(value) : '<invalid>'
}

function renderInt(key, value) {
  if (!Number.isInteger(value)) return '<invalid>'
  const [low, high] = INT_FIELDS[key]
  return value >= low && value <= high ? String(value) : '<invalid>'
}

function renderEnum(key, value) {
  return typeof value === 'string' && ENUM_FIELDS[key].has(value)
    ? value
    : '<invalid>'
}

function renderFields(fields = {}) {
  if (fields === null || typeof fields !== 'object' || Array.isArray(fields)) return ''
  const pairs = []
  for (const [key, value] of Object.entries(fields)) {
    if (pairs.length >= 12) break
    if (BOOL_FIELDS.has(key)) pairs.push(`${key}=${renderBool(value)}`)
    else if (Object.hasOwn(INT_FIELDS, key)) pairs.push(`${key}=${renderInt(key, value)}`)
    else if (Object.hasOwn(ENUM_FIELDS, key)) pairs.push(`${key}=${renderEnum(key, value)}`)
    // 未知字段一律丢弃，绝不回显原值。
  }
  return pairs.join(' ')
}

function step(name) {
  currentStep = name
  console.log(`== ${name} ==`)
}

function check(name, ok, fields = {}) {
  if (ok) {
    passed += 1
    console.log(`  ✅ ${name}`)
  } else {
    failed += 1
    const safe = renderFields(fields)
    console.log(`  ❌ ${name}${safe ? ` ${safe}` : ''}`)
  }
}

if (process.env.PIM_QA_SAFE_OUTPUT_SELF_TEST === '1') {
  const sentinel = `private-${Date.now()}-${Math.random().toString(16).slice(2)}`
  const wrongBoolValues = ['false', 'true', { value: sentinel }, [sentinel], sentinel.repeat(64)]
  const rendered = []
  for (const wrong of wrongBoolValues) {
    rendered.push(renderFields({
      needsSetup: wrong,
      message: sentinel,
      cacheControl: `no-store, token=${sentinel}`,
    }))
  }
  rendered.push(renderFields({
    error: sentinel,
    status: `500 ${sentinel}`,
    count: sentinel,
  }))
  const joined = rendered.join(' ')
  if (joined.includes(sentinel)) {
    console.error('::error::Q01 浏览器输出脱敏自检失败')
    process.exit(1)
  }
  if (!joined.includes('needsSetup=<invalid>')) {
    console.error('::error::Q01 浏览器输出自检缺少固定 invalid 标记')
    process.exit(1)
  }
  if (joined.includes('needsSetup=false') || joined.includes('needsSetup=true')) {
    console.error('::error::Q01 浏览器输出自检把错型布尔当文本回显')
    process.exit(1)
  }
  if (!STEPS.has('空库状态') || !ENUM_FIELDS.error.has('browser-exception')) {
    console.error('::error::Q01 浏览器输出自检枚举缺失')
    process.exit(1)
  }
  console.log('status=clean selfTest=q01-browser-output')
  process.exit(0)
}

if (!TOKEN || !PASSWORD) {
  console.error('缺少 PIM_BOOTSTRAP_TOKEN 或 PIM_QA_PASSWORD')
  process.exit(2)
}

let browser = null
let context = null
try {
  browser = await chromium.launch()
  context = await browser.newContext({ viewport: { width: 1440, height: 900 } })
  const page = await context.newPage()
  let pageErrorCount = 0
  page.on('pageerror', () => { pageErrorCount += 1 })
  page.on('dialog', (dialog) => void dialog.accept())

  const statusHeaders = []
  page.on('response', (response) => {
    if (response.url().includes('/api/setup/status')) {
      statusHeaders.push(response.headers()['cache-control'] ?? '')
    }
  })

  step('空库状态')
  await page.goto(`${BASE}/`, { waitUntil: 'domcontentloaded' })
  await page.getByRole('heading', { name: '首次管理员初始化' }).waitFor({ timeout: 20_000 })
  check('空库打开 Web 自动进入初始化页', new URL(page.url()).pathname === '/first-admin')
  await page.waitForTimeout(300)
  check(
    'setup/status 响应禁止缓存',
    statusHeaders.some((value) => value.toLowerCase().includes('no-store')),
    { cacheControlNoStore: statusHeaders.some((value) => value.toLowerCase().includes('no-store')) },
  )
  check(
    '初始化页没有自助注册入口',
    (await page.getByRole('link', { name: /注册/ }).count()) === 0,
  )

  step('一次性初始化')
  await page.getByLabel('初始化 token').fill(TOKEN)
  await page.getByLabel('管理员用户名').fill(ADMIN_USER)
  await page.getByLabel('管理员密码').fill(PASSWORD)
  check(
    '页面不显示初始化 token 明文',
    !(await page.locator('body').innerText()).includes(TOKEN),
  )
  await page.getByRole('button', { name: '创建管理员' }).click()
  await page.waitForURL('**/login', { timeout: 20_000 })
  await page.getByRole('heading', { name: '登录 PIM' }).waitFor()
  check('初始化成功回到可登录入口', new URL(page.url()).pathname === '/login')

  step('初始化后回到登录入口')
  await page.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await page.getByRole('heading', { name: '登录 PIM' }).waitFor()
  check('已有库直接显示登录页', (await page.getByRole('heading', { name: '首次管理员初始化' }).count()) === 0)
  check('登录页没有注册入口', (await page.getByRole('link', { name: /注册/ }).count()) === 0)
  await page.getByLabel('用户名或邮箱').fill(ADMIN_USER)
  await page.getByLabel('密码').fill(PASSWORD)
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForURL('**/today', { timeout: 20_000 })
  check('初始化管理员登录进入主界面', new URL(page.url()).pathname.startsWith('/today'))
  await page.goto(`${BASE}/first-admin`, { waitUntil: 'domcontentloaded' })
  await page.waitForURL(
    (url) => new URL(url).pathname !== '/first-admin',
    { timeout: 20_000 },
  )
  check('初始化页对已登录管理员不可达', new URL(page.url()).pathname !== '/first-admin')

  step('初始化入口关闭')
  const api = await request.newContext({ baseURL: BASE })
  const status = await api.get('/api/setup/status')
  const statusBody = await status.json()
  check('API needsSetup=false', status.ok() && statusBody?.needsSetup === false, {
    status: status.status(),
    needsSetup: statusBody?.needsSetup,
  })
  check('API 状态仍禁止缓存',
    (status.headers()['cache-control'] ?? '').toLowerCase().includes('no-store'),
    { cacheControlNoStore: (status.headers()['cache-control'] ?? '').toLowerCase().includes('no-store') })
  const register = await api.post('/api/v1/auth/register', {
    data: { username: 'self-service-q01', email: 'self-service-q01@example.invalid', password: PASSWORD },
  })
  check('旧注册入口 404', register.status() === 404, { status: register.status() })
  const initialize = await api.post('/api/setup/initialize', {
    data: { token: TOKEN, username: 'second-admin-q01', password: PASSWORD },
  })
  check('初始化入口 404（token 不可复用）', initialize.status() === 404, { status: initialize.status() })
  await api.dispose()

  check('页面无未捕获异常', pageErrorCount === 0, { errorCount: pageErrorCount })
} catch {
  failed += 1
  console.log('  ❌ 浏览器流程异常')
  console.log(`       error=browser-exception ${STEPS.has(currentStep) ? `step=${currentStep}` : 'step=start'}`)
} finally {
  await context?.close().catch(() => {})
  await browser?.close().catch(() => {})
}

console.log(`\n结果：${passed} passed, ${failed} failed`)
process.exit(failed === 0 ? 0 : 1)
