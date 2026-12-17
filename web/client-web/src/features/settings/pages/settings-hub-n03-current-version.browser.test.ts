/*
 * N03 当前版本回归验收 · 浏览器层（WO-N03-WEB-SETTINGS，仅测试，不含产品实现）。
 *
 * 复用既有 settings-hub-browser-fixture（一次性 PostgreSQL + 嵌入当前 HEAD 的 Web/API）
 * 与 settings-hub-session.browser 的只读能力：本文件只读取夹具/会话工具与真实登录响应，
 * 不修改 settings-hub-page.tsx、routes.tsx、既有测试、夹具、契约、生成类型或 workflow。
 *
 * 覆盖：合成普通账号与管理员真实登录、设置中心角色可见性、卡片导航落点、
 * 云盘账户子视图及返回、直接打开受限路由（AI 与ASR / 用户管理）、
 * /sync 与 /settings/sync 旧同步重定向、浏览器本地 API 地址按上下文保存且干净上下文不继承。
 *
 * 不判定：第三方 OAuth、外部云盘授权、真实 AI 厂商、推送、生产部署、尚未发布的外观入口。
 * 本套件与既有浏览器套件同门：仅显式 workflow_dispatch（且设置中心路径有差量或 PIM_N03_BROWSER=1）运行，
 * 普通 PR 运行中整组跳过（skip，不冒充 PASS）。
 */
import { randomBytes } from 'node:crypto'
import { existsSync } from 'node:fs'
import { chromium, type Browser, type Locator, type Page } from 'playwright'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { STORAGE_KEYS } from '@/lib/storage'
import { runSettingsAcceptance, startSettingsServers } from './settings-hub-browser-fixture'
import type { SettingsActor } from './settings-hub-session.browser'

type Actor = SettingsActor

function record(step: string, values: Record<string, unknown>) {
  console.info('N03 evidence ' + JSON.stringify({ step, ...values }))
}

function card(page: Page, section: string, name: string): Locator {
  const group = page.getByRole('main').locator('section')
    .filter({ has: page.getByRole('heading', { name: section, exact: true, level: 2 }) })
  return group.getByRole('link').filter({ has: page.getByRole('heading', { name, exact: true }) })
}

async function home(page: Page) {
  await page.getByRole('navigation').getByRole('link', { name: '设置', exact: true }).click()
  await page.getByRole('heading', { level: 1, name: '设置', exact: true }).waitFor()
}

async function signIn(page: Page, username: string, password: string, role: string): Promise<Actor> {
  await page.getByLabel('用户名或邮箱').fill(username)
  const passwordField = page.getByLabel('密码', { exact: true })
  await passwordField.waitFor()
  await passwordField.fill(password).catch(() => { throw new Error('Could not fill isolated login form') })
  const [response] = await Promise.all([
    page.waitForResponse((r) => new URL(r.url()).pathname === '/api/v1/auth/login' && r.request().method() === 'POST'),
    page.getByRole('button', { name: '登录', exact: true }).click(),
  ])
  expect(response.status()).toBe(200)
  const session = (await response.json().catch(() => { throw new Error('Invalid login response JSON') })).data
  const { id, username: name, role: observedRole } = session.user
  expect(name).toBe(username)
  expect(observedRole).toBe(role)
  const actor: Actor = { id, username: name, role: observedRole, server: new URL(response.url()).origin }
  await home(page)
  record('n03-current-login', { actor: actor.username, id: actor.id, role: actor.role, server: actor.server })
  for (const path of ['/api/v1/ai/model-settings', '/api/v1/admin/users']) {
    const read = await fetch(actor.server + path, {
      headers: { Authorization: 'Bearer ' + session.accessToken },
      signal: AbortSignal.timeout(15_000),
    })
    expect(read.status).toBe(role === 'admin' ? 200 : 403)
    record('n03-current-service-permission', { actor: actor.username, role, path, status: read.status })
  }
  return actor
}

async function expectHubVisibility(page: Page, actor: Actor) {
  const main = page.getByRole('main')
  await main.getByRole('heading', { name: '设置', exact: true, level: 1 }).waitFor()
  const sections = await main.locator('section > h2').allTextContents()
  const linkCards = await main.locator('a h3').allTextContents()
  const admin = actor.role === 'admin'
  expect(sections).toEqual(admin
    ? ['账户', '连接', '智能与自动化', '数据', '组织', '板块入口', '关于']
    : ['账户', '连接', '智能与自动化', '数据', '板块入口', '关于'])
  expect(linkCards).toEqual(admin
    ? ['账号安全', '服务器', '云盘账户', 'Outlook 日历同步', '笔记处理', 'AI 与 ASR', 'MCP 连接', '文件存储', '存储与缓存', '数据可信度', '日程数据管理', '日历与任务回收站', 'PC 明细查询', '用户管理', '状态', '设备管理', '应用知识库']
    : ['账号安全', '服务器', '云盘账户', 'Outlook 日历同步', '笔记处理', 'MCP 连接', '文件存储', '存储与缓存', '数据可信度', '日程数据管理', '日历与任务回收站', 'PC 明细查询', '状态', '设备管理', '应用知识库'])
  expect(await card(page, '智能与自动化', 'AI 与 ASR').count()).toBe(admin ? 1 : 0)
  expect(await card(page, '组织', '用户管理').count()).toBe(admin ? 1 : 0)
  expect(await card(page, '账户', '账号安全').count()).toBe(1)
  // 展览馆只作「建设中」占位，不得是可点卡片（外观功能本身不判定）。
  expect(await card(page, '板块入口', '展览馆').count()).toBe(0)
  expect(await main.getByText('建设中', { exact: true }).isVisible()).toBe(true)
  record('n03-current-hub', { actor: actor.username, role: actor.role, sections, linkCards })
}

async function clickCard(page: Page, origin: string, section: string, label: string, path: string, heading: string) {
  await card(page, section, label).click()
  await page.getByRole('main').getByRole('heading', { level: 1, name: heading, exact: true }).waitFor()
  expect(page.url()).toBe(origin + path)
  record('n03-current-navigation', { section, label, path, heading })
  await home(page)
}

async function checkCloudAccounts(page: Page, origin: string, actor: Actor) {
  await card(page, '连接', '云盘账户').click()
  await page.getByRole('heading', { level: 1, name: '云盘账户', exact: true }).waitFor()
  expect(page.url()).toBe(origin + '/settings?view=cloud-accounts')
  record('n03-current-cloud-view', { actor: actor.username, path: '/settings?view=cloud-accounts' })
  for (const [label, path, target] of [
    ['OneDrive', '/settings/microsoft?tab=onedrive', 'OneDrive 绑定'],
    ['Google Drive', '/settings/google', '连接 Google Drive'],
  ] as const) {
    const tile = page.getByRole('main').getByRole('link')
      .filter({ has: page.getByRole('heading', { name: label, exact: true }) })
    await tile.click()
    await page.getByRole('heading', { name: target, exact: true }).waitFor()
    expect(page.url()).toBe(origin + path)
    record('n03-current-cloud-platform', { actor: actor.username, label, path, target })
    await page.goBack()
    await page.getByRole('heading', { level: 1, name: '云盘账户', exact: true }).waitFor()
    expect(page.url()).toBe(origin + '/settings?view=cloud-accounts')
  }
  await page.getByRole('link', { name: '返回设置' }).click()
  await page.getByRole('heading', { level: 1, name: '设置', exact: true }).waitFor()
  expect(page.url()).toBe(origin + '/settings')
  record('n03-current-cloud-return', { actor: actor.username, path: '/settings' })
}

async function checkDirectRestricted(page: Page, origin: string, actor: Actor) {
  const admin = actor.role === 'admin'
  for (const [path, heading] of [
    ['/settings/ai?tab=asr', 'AI 设置'],
    ['/settings/users', '用户管理'],
  ] as const) {
    await page.goto(origin + path)
    if (admin) {
      await page.getByRole('main').getByRole('heading', { name: heading, exact: true, level: 1 }).waitFor()
    } else {
      await page.getByRole('main').getByText('需要管理员权限', { exact: true }).first().waitFor()
      await page.getByText(`当前账户「${actor.username}」为普通用户`, { exact: false }).waitFor()
    }
    record('n03-current-direct', { actor: actor.username, role: actor.role, path, result: admin ? heading : '需要管理员权限' })
  }
  await home(page)
}

async function checkLegacySyncRedirect(page: Page, origin: string, actor: Actor) {
  for (const from of ['/sync', '/settings/sync'] as const) {
    await page.goto(origin + from)
    await page.waitForURL(origin + '/settings/microsoft?tab=outlook')
    await page.getByRole('main').getByRole('heading', { name: 'Microsoft 账户', exact: true, level: 1 }).waitFor()
    await page.getByText('设备码授权、同步操作与历史', { exact: true }).waitFor()
    record('n03-current-sync-redirect', { actor: actor.username, role: actor.role, from, to: '/settings/microsoft?tab=outlook' })
  }
  await home(page)
}

async function checkCommonDestinations(page: Page, origin: string) {
  await clickCard(page, origin, '账户', '账号安全', '/settings/account', '账号安全')
  await card(page, '智能与自动化', '笔记处理').click()
  await page.getByRole('heading', { name: '结束后自动处理笔记' }).waitFor()
  expect(page.url()).toBe(origin + '/settings/note-processing')
  record('n03-current-navigation', { section: '智能与自动化', label: '笔记处理', path: '/settings/note-processing', heading: '结束后自动处理笔记' })
  await home(page)
  await clickCard(page, origin, '数据', '存储与缓存', '/settings/storage', '存储与缓存')
  await clickCard(page, origin, '数据', '文件存储', '/files', '文件')
  await clickCard(page, origin, '数据', '日历与任务回收站', '/settings/recycle-bin', '回收站')
  await clickCard(page, origin, '连接', 'Outlook 日历同步', '/settings/microsoft?tab=outlook', 'Microsoft 账户')
}

describe.skipIf(!runSettingsAcceptance())('N03 当前版本设置中心回归（浏览器双服）', () => {
  let servers: Awaited<ReturnType<typeof startSettingsServers>>
  let browser: Browser
  const adminName = 'n03-current-admin'
  const memberName = 'n03-current-member'
  const adminPassword = 'N03!' + randomBytes(16).toString('hex')
  const memberPassword = 'N03!' + randomBytes(16).toString('hex')
  const newContext = () => browser.newContext({ viewport: { width: 1440, height: 900 }, serviceWorkers: 'block' })

  beforeAll(async () => {
    servers = await startSettingsServers()
    for (const server of [servers.primary, servers.secondary]) {
      const result = await fetch(server.origin + '/api/setup/initialize', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ token: server.bootstrap, username: adminName, password: adminPassword }),
      })
      expect(result.status).toBe(201)
    }
    const seedLogin = await fetch(servers.primary.origin + '/api/v1/auth/login', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: adminName, password: adminPassword }),
    })
    expect(seedLogin.status).toBe(200)
    const administratorToken = (await seedLogin.json()).data.accessToken
    const member = await fetch(servers.primary.origin + '/api/v1/admin/users', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + administratorToken },
      body: JSON.stringify({
        username: memberName, displayName: memberName,
        email: 'n03-current-member@example.invalid', password: memberPassword, role: 'user',
      }),
    })
    expect(member.status).toBe(201)
    record('n03-current-fixture', { primary: servers.primary.origin, secondary: servers.secondary.origin, memberStatus: member.status })

    browser = await chromium.launch({ executablePath: existsSync(chromium.executablePath()) ? chromium.executablePath() : '/usr/bin/google-chrome' })
  }, 20 * 60_000)

  afterAll(async () => {
    try {
      await browser?.close()
    } finally {
      await servers?.close()
    }
  }, 120_000)

  it('AC-N03-CUR-B01 管理员真实登录、分组可见性、卡片导航、云盘子视图与管理员直达', async () => {
    const origin = servers.primary.origin
    const context = await newContext()
    try {
      const page = await context.newPage()
      await page.goto(origin + '/settings')
      const admin = await signIn(page, adminName, adminPassword, 'admin')
      await expectHubVisibility(page, admin)
      await checkCommonDestinations(page, origin)
      await clickCard(page, origin, '智能与自动化', 'AI 与 ASR', '/settings/ai?tab=asr', 'AI 设置')
      await clickCard(page, origin, '组织', '用户管理', '/settings/users', '用户管理')
      await checkCloudAccounts(page, origin, admin)
      await checkDirectRestricted(page, origin, admin)
    } finally {
      await context.close()
    }
  }, 300_000)

  it('AC-N03-CUR-B02 普通账号真实登录、无管理员入口、既有目标导航与受限直达被拒', async () => {
    const origin = servers.primary.origin
    const context = await newContext()
    try {
      const page = await context.newPage()
      await page.goto(origin + '/settings')
      const member = await signIn(page, memberName, memberPassword, 'user')
      await expectHubVisibility(page, member)
      await checkCommonDestinations(page, origin)
      await checkCloudAccounts(page, origin, member)
      await checkDirectRestricted(page, origin, member)
    } finally {
      await context.close()
    }
  }, 300_000)

  it('AC-N03-CUR-B03 /sync 与 /settings/sync 均重定向到 Outlook 同步页（两角色）', async () => {
    const origin = servers.primary.origin
    const context = await newContext()
    try {
      const page = await context.newPage()
      await page.goto(origin + '/settings')
      const admin = await signIn(page, adminName, adminPassword, 'admin')
      await checkLegacySyncRedirect(page, origin, admin)
      await page.getByRole('button', { name: '退出登录', exact: true }).click()
      await page.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
      const member = await signIn(page, memberName, memberPassword, 'user')
      expect(member.id).not.toBe(admin.id)
      await checkLegacySyncRedirect(page, origin, member)
    } finally {
      await context.close()
    }
  }, 300_000)

  it('AC-N03-CUR-B04 浏览器本地 API 地址按上下文保存，干净上下文不继承', async () => {
    const { primary, secondary } = servers
    const context = await newContext()
    try {
      const page = await context.newPage()
      await page.goto(primary.origin + '/settings')
      const admin = await signIn(page, adminName, adminPassword, 'admin')
      expect(admin.server).toBe(primary.origin)
      await card(page, '连接', '服务器').click()
      await page.getByRole('heading', { name: '服务器连接' }).waitFor()
      await page.getByLabel('API 地址').fill(secondary.origin)
      await page.getByRole('button', { name: '保存并重新登录' }).click()
      await page.waitForFunction(
        (key) => localStorage.getItem(key) === location.origin || localStorage.getItem(key) !== null,
        STORAGE_KEYS.apiBase,
      )
      await page.waitForFunction(
        (expected) => localStorage.getItem('pim.apiBase') === expected,
        secondary.origin,
      )
      await page.waitForURL(/\/(settings|login)$/)
      await page.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
      expect(new URL(page.url()).pathname).toBe('/login')
      const savedHere = await page.evaluate(() => localStorage.getItem('pim.apiBase'))
      expect(savedHere).toBe(secondary.origin)

      const clean = await browser.newContext()
      try {
        const other = await clean.newPage()
        await other.goto(primary.origin + '/login')
        const freshValue = await other.evaluate(() => localStorage.getItem('pim.apiBase'))
        expect(freshValue).toBeNull()
        record('n03-current-api-base-context', { savedInContext: savedHere, freshContext: freshValue, secondary: secondary.origin })
      } finally {
        await clean.close()
      }

      const secondAdmin = await signIn(page, adminName, adminPassword, 'admin')
      expect(secondAdmin.server).toBe(secondary.origin)
      expect(secondAdmin.id).not.toBe(admin.id)
      record('n03-current-api-base-login', { from: primary.origin, to: secondary.origin, owner: secondAdmin.id })
    } finally {
      await context.close()
    }
  }, 300_000)
})
