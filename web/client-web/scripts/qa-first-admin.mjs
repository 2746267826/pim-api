/*
 * Q01 / e377 浏览器验收（隔离 Actions runner）：
 *   空库 -> Web 自动进初始化页 -> token/用户名/密码建首个管理员 -> 回到登录
 *   -> 登录 -> 用户管理新增第二账号 -> 改角色 -> 停用 -> 普通用户权限限制
 *   -> 初始化页/旧注册入口关闭。
 *
 * 运行前：
 *   - 真 API + 真 PostgreSQL 已启动，preview 以 PIM_API_TARGET 指向该 API；
 *   - 空库启动日志里的 bootstrap token 已提取到 PIM_BOOTSTRAP_TOKEN。
 *
 * 注意：日志只输出断言名，不输出 token、密码或访问令牌。
 */
import { chromium, request } from 'playwright'

const BASE = (process.env.PIM_QA_BASE ?? 'http://127.0.0.1:4173').replace(/\/+$/, '')
const TOKEN = process.env.PIM_BOOTSTRAP_TOKEN ?? ''
const ADMIN_USER = process.env.PIM_QA_ADMIN_USERNAME ?? 'qa-first-admin'
const MEMBER_USER = process.env.PIM_QA_MEMBER_USERNAME ?? 'qa-member'
const PASSWORD = process.env.PIM_QA_PASSWORD ?? ''

let failed = 0
let passed = 0
let currentStep = 'start'

// 扫描前诊断只接受调用端按字段类型构造的值：真布尔、有限范围整数、
// 显式枚举字符串。响应正文、响应头原值、异常消息和任意上游文本都不打印。
const BOOL_FIELDS = new Set([
  'needsSetup', 'cacheControlNoStore', 'hasAccessToken', 'statusOk',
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
  '首次打开：自动进入初始化页',
  '创建首个管理员',
  '再次打开：不再出现初始化页',
  '管理员登录并进入用户管理',
  '新增第二账号',
  '普通用户权限限制',
  '改角色 / 停用',
  '停用后无法登录',
  '初始化与旧注册入口关闭',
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

async function login(page, username, password) {
  await page.getByLabel('用户名或邮箱').fill(username)
  await page.getByLabel('密码').fill(password)
  await page.getByRole('button', { name: '登录', exact: true }).click()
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
    console.error('::error::浏览器输出脱敏自检失败')
    process.exit(1)
  }
  if (!joined.includes('needsSetup=<invalid>')) {
    console.error('::error::浏览器输出自检缺少固定 invalid 标记')
    process.exit(1)
  }
  if (joined.includes('needsSetup=false') || joined.includes('needsSetup=true')) {
    console.error('::error::浏览器输出自检把错型布尔当文本回显')
    process.exit(1)
  }
  if (!STEPS.has('首次打开：自动进入初始化页')
    || !ENUM_FIELDS.error.has('browser-exception')) {
    console.error('::error::浏览器输出自检枚举缺失')
    process.exit(1)
  }
  console.log('status=clean selfTest=browser-output')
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

  step('首次打开：自动进入初始化页')
  await page.goto(`${BASE}/`, { waitUntil: 'domcontentloaded' })
  await page.getByRole('heading', { name: '首次管理员初始化' }).waitFor({ timeout: 20_000 })
  check('空库打开 Web 自动进入初始化页', new URL(page.url()).pathname === '/first-admin')
  await page.waitForTimeout(300)
  check(
    'setup/status 响应禁止缓存',
    statusHeaders.some((value) => value.toLowerCase().includes('no-store')),
    { cacheControlNoStore: statusHeaders.some((value) => value.toLowerCase().includes('no-store')) },
  )

  step('创建首个管理员')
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

  step('再次打开：不再出现初始化页')
  await page.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await page.getByRole('heading', { name: '登录 PIM' }).waitFor()
  check('已有库直接显示登录页', (await page.getByRole('heading', { name: '首次管理员初始化' }).count()) === 0)
  check('登录页没有注册入口', (await page.getByRole('link', { name: /注册/ }).count()) === 0)

  step('管理员登录并进入用户管理')
  await login(page, ADMIN_USER, PASSWORD)
  await page.waitForURL('**/today', { timeout: 20_000 })
  await page.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  await page.getByRole('heading', { name: '用户管理' }).waitFor({ timeout: 20_000 })
  check('首个管理员可进入用户管理', true)

  step('新增第二账号')
  await page.getByRole('button', { name: '新建用户' }).click()
  const dialog = page.getByRole('dialog')
  await dialog.waitFor()
  await dialog.getByLabel('用户名').fill(MEMBER_USER)
  await dialog.getByLabel('邮箱').fill(`${MEMBER_USER}@example.invalid`)
  await dialog.getByLabel('初始密码').fill(PASSWORD)
  await dialog.getByRole('button', { name: '创建', exact: true }).click()
  await dialog.waitFor({ state: 'detached', timeout: 20_000 })
  await page.getByText(MEMBER_USER, { exact: true }).waitFor({ timeout: 20_000 })
  check('管理员在用户管理新增第二账号', true)

  step('普通用户权限限制')
  const memberContext = await browser.newContext({ viewport: { width: 1280, height: 800 } })
  const memberPage = await memberContext.newPage()
  memberPage.on('dialog', (d) => void d.accept())
  await memberPage.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await login(memberPage, MEMBER_USER, PASSWORD)
  await memberPage.waitForURL('**/today', { timeout: 20_000 })
  await memberPage.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  await memberPage.getByText('需要管理员权限').waitFor({ timeout: 20_000 })
  check('普通用户被管理员页面拦截', (await memberPage.getByRole('button', { name: '新建用户' }).count()) === 0)
  check('普通用户看不到数据中心入口', (await memberPage.getByRole('link', { name: '数据中心' }).count()) === 0)

  await memberPage.goto(`${BASE}/first-admin`, { waitUntil: 'domcontentloaded' })
  await memberPage.waitForURL(
    (url) => new URL(url).pathname !== '/first-admin',
    { timeout: 20_000 },
  )
  check('初始化页对普通用户不可达', new URL(memberPage.url()).pathname !== '/first-admin')
  check('第二账号没有自助注册路径',
    (await memberPage.getByRole('button', { name: /注册|创建管理员/ }).count()) === 0)
  await memberContext.close()

  step('改角色 / 停用')
  await page.goto(`${BASE}/settings/users`, { waitUntil: 'domcontentloaded' })
  const row = page.locator('.rounded-card').filter({ hasText: MEMBER_USER }).first()
  await row.getByRole('button', { name: '设为管理员' }).click()
  await row.getByRole('button', { name: '移除管理员' }).waitFor({ timeout: 20_000 })
  check('管理员可把第二账号设为管理员', true)

  await row.getByRole('button', { name: '移除管理员' }).click()
  await row.getByRole('button', { name: '设为管理员' }).waitFor({ timeout: 20_000 })
  check('管理员可把第二账号降为普通用户', true)

  await row.getByRole('button', { name: '停用', exact: true }).click()
  await row.getByText('已停用', { exact: true }).waitFor({ timeout: 20_000 })
  check('管理员可停用第二账号', true)

  step('停用后无法登录')
  const disabledContext = await browser.newContext()
  const disabledPage = await disabledContext.newPage()
  await disabledPage.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await login(disabledPage, MEMBER_USER, PASSWORD)
  await disabledPage.getByText('账号已停用，请联系管理员').waitFor({ timeout: 20_000 })
  check('停用账号被拒登录', new URL(disabledPage.url()).pathname === '/login')
  await disabledContext.close()

  step('初始化与旧注册入口关闭')
  const api = await request.newContext({ baseURL: BASE })
  const status = await api.get('/api/setup/status')
  const statusBody = await status.json()
  check('API needsSetup=false', status.ok() && statusBody.needsSetup === false, {
    status: status.status(),
    needsSetup: statusBody?.needsSetup,
  })
  check('API 状态仍禁止缓存',
    (status.headers()['cache-control'] ?? '').toLowerCase().includes('no-store'),
    { cacheControlNoStore: (status.headers()['cache-control'] ?? '').toLowerCase().includes('no-store') })
  const register = await api.post('/api/v1/auth/register', {
    data: { username: 'self-service', email: 'self-service@example.invalid', password: PASSWORD },
  })
  check('旧注册入口 404', register.status() === 404, { status: register.status() })
  const initialize = await api.post('/api/setup/initialize', {
    data: { token: TOKEN, username: 'second-admin', password: PASSWORD },
  })
  check('初始化入口 404', initialize.status() === 404, { status: initialize.status() })
  await api.dispose()

  check('页面无未捕获异常', pageErrorCount === 0, { errorCount: pageErrorCount })
} catch (error) {
  failed += 1
  console.log('  ❌ 浏览器流程异常')
  console.log(`       error=browser-exception ${STEPS.has(currentStep) ? `step=${currentStep}` : 'step=start'}`)
} finally {
  await context?.close().catch(() => {})
  await browser?.close().catch(() => {})
}

console.log(`\n结果：${passed} passed, ${failed} failed`)
process.exit(failed === 0 ? 0 : 1)
