import { createHash, randomBytes } from 'node:crypto'
import { existsSync } from 'node:fs'
import { chromium, type Browser, type Locator, type Page, type Response } from 'playwright'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { STORAGE_KEYS } from '@/lib/storage'
import { runSettingsAcceptance, startSettingsServers } from './settings-hub-browser-fixture'
import {
  checkAdminUsersAfterSwitch, checkDraftAfterTransientConfirmationFailure, checkDraftDuringRefresh,
  checkKeyboardRetryAfterTransientConfirmationFailure, checkPeerIdentity, checkRecycleEntry, createRecycledCalendar, holdAdminUsers,
  holdCurrentCalendarFilter, holdGet, readSettingsActor, type SettingsActor,
} from './settings-hub-session.browser'

const preferences = '/api/v1/native-notes/processing/preferences'
type Preference = { autoProcessingEnabled: boolean; revision: string }
type Actor = SettingsActor
const browserSessions = new WeakMap<Page, string>()

function record(step: string, values: Record<string, unknown>) {
  console.info('N03 evidence ' + JSON.stringify({ step, ...values }))
}

// Keep only the verified hub and personal preference panels in the run log.
// Login forms, request headers and browser storage are never captured.
async function capturePanel(main: Locator, label: string) {
  const jpeg = await main.screenshot({ type: 'jpeg', quality: 50, animations: 'disabled' })
  for (const [index, part] of (jpeg.toString('base64').match(/.{1,4096}/g) ?? []).entries()) {
    console.info(`N03 screenshot ${label} ${index} ${part}`)
  }
  return createHash('sha256').update(jpeg).digest('hex')
}

async function captureHub(page: Page, role: string) {
  const main = page.getByRole('main')
  expect(new URL(page.url()).pathname).toBe('/settings')
  await main.getByRole('heading', { name: '设置', exact: true, level: 1 }).waitFor()
  record('hub', { role, url: page.url(), sections: await main.locator('section > h2').allTextContents(),
    cards: await main.locator('a h3').allTextContents(), screenshotSha256: await capturePanel(main, role) })
}

async function capturePreference(page: Page, actor: Actor, value: Preference) {
  const main = page.getByRole('main')
  expect(new URL(page.url()).pathname).toBe('/settings/note-processing')
  await main.getByRole('heading', { name: '结束后自动处理笔记', exact: true }).waitFor()
  expect(await autoSwitch(page).isChecked()).toBe(value.autoProcessingEnabled)
  const label = actor.role + '-preference'
  record('preference-screen', { label, owner: actor.id, url: page.url(), ...value,
    screenshotSha256: await capturePanel(main, label) })
}

async function home(page: Page) {
  await page.getByRole('navigation').getByRole('link', { name: '设置', exact: true }).click()
  await page.getByRole('heading', { level: 1, name: '设置', exact: true }).waitFor()
}

function card(page: Page, section: string, name: string): Locator {
  const group = page.getByRole('main').locator('section')
    .filter({ has: page.getByRole('heading', { name: section, exact: true, level: 2 }) })
  return group.getByRole('link').filter({ has: page.getByRole('heading', { name, exact: true }) })
}

async function signIn(page: Page, username: string, password: string, role: string): Promise<Actor> {
  await page.getByLabel('用户名或邮箱').fill(username)
  const passwordField = page.getByLabel('密码', { exact: true })
  await passwordField.waitFor()
  await passwordField.fill(password).catch(() => { throw new Error('Could not fill isolated login form') })
  const [response] = await Promise.all([
    page.waitForResponse(r => new URL(r.url()).pathname === '/api/v1/auth/login' && r.request().method() === 'POST'),
    page.getByRole('button', { name: '登录', exact: true }).click(),
  ])
  expect(response.status()).toBe(200)
  const session = (await response.json().catch(() => { throw new Error('Invalid login response JSON') })).data
  const { id, username: name, role: observedRole } = session.user
  expect(name).toBe(username)
  expect(observedRole).toBe(role)
  const actor = { id, username: name, role: observedRole, server: new URL(response.url()).origin }
  browserSessions.set(page, 'Bearer ' + session.accessToken)
  await home(page)
  record('login', actor)
  for (const path of ['/api/v1/ai/model-settings', '/api/v1/admin/users']) {
    // Use fetch for credentialed service probes: Playwright's request error
    // diagnostics can include the outgoing headers in the Actions log.
    const read = await fetch(actor.server + path, {
      headers: { Authorization: 'Bearer ' + session.accessToken },
      signal: AbortSignal.timeout(15_000),
    })
    expect(read.status).toBe(role === 'admin' ? 200 : 403)
    record('service-permission', { actor: username, role, server: actor.server, path, status: read.status })
  }
  return actor
}

async function signOut(page: Page) {
  await page.getByRole('button', { name: '退出登录', exact: true }).click()
  await page.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
}

async function checkDestinations(page: Page, actor: Actor, screenshot = true) {
  const accountResources = new Set(['/api/v1/files/providers', '/api/v1/calendar/outlook/settings',
    '/api/v1/mcp/clients', '/api/v1/calendar/recycle-bin'])
  const reads: Promise<{ path: string; server: string; status: number; sameSession: boolean }>[] = []
  const observe = (response: Response) => {
    const path = new URL(response.url()).pathname
    if (accountResources.has(path) && response.request().method() === 'GET') {
      reads.push(response.request().headerValue('authorization').then(header => ({
        path, server: new URL(response.url()).origin, status: response.status(), sameSession: header === browserSessions.get(page),
      })))
    }
  }
  page.on('response', observe)
  if (screenshot) await captureHub(page, actor.role)
  const admin = actor.role === 'admin'
  expect(await card(page, '智能与自动化', 'AI 与 ASR').count()).toBe(admin ? 1 : 0)
  expect(await card(page, '组织', '用户管理').count()).toBe(admin ? 1 : 0)
  expect(await page.getByRole('heading', { level: 2, name: '组织', exact: true }).count()).toBe(admin ? 1 : 0)

  const routes = [
    ['账户', '账号安全', '/settings/account', '账号安全'],
    ['连接', '服务器', '/settings/server', '服务器连接'],
    ['连接', 'Outlook 日历同步', '/settings/microsoft?tab=outlook', 'Microsoft 账户'],
    ['智能与自动化', 'MCP 连接', '/settings/mcp', 'MCP 设置'],
    ['数据', '文件存储', '/files', '文件'],
    ['数据', '存储与缓存', '/settings/storage', '存储与缓存'],
    ['数据', '数据可信度', '/settings/data-reliability', '数据可信度'],
    ['数据', '日程数据管理', '/settings/calendar-data', '日程数据管理'],
    ['数据', '日历与任务回收站', '/settings/recycle-bin', '回收站'],
    ['数据', 'PC 明细查询', '/settings/pc-data', 'PC 明细查询'],
    ['板块入口', '状态', '/status', '状态'],
    ['板块入口', '设备管理', '/devices', '设备管理'],
    ['板块入口', '应用知识库', '/app-knowledge-base', '应用知识库'],
  ]
  if (admin) routes.push(['智能与自动化', 'AI 与 ASR', '/settings/ai?tab=asr', 'AI 设置'],
    ['组织', '用户管理', '/settings/users', '用户管理'])
  const origin = new URL(page.url()).origin
  for (const [group, label, path, heading] of routes) {
    await card(page, group, label).click()
    await page.getByRole('main').getByRole('heading', { level: 1, name: heading, exact: true }).waitFor()
    expect(page.url()).toBe(origin + path)
    if (label === 'Outlook 日历同步') await page.getByText('设备码授权、同步操作与历史', { exact: true }).waitFor()
    record('navigation', { actor: actor.username, group, label, path, heading })
    if (label === 'AI 与 ASR') {
      await page.getByRole('tablist').getByText('调用记录', { exact: true }).click()
      await page.getByRole('heading', { name: '调用记录', exact: true }).waitFor()
      expect(new URL(page.url()).searchParams.get('tab')).toBe('history')
      record('admin-history', { actor: actor.username, url: page.url(),
        retentionEntryVisible: await page.getByRole('main').getByText('保留与清理', { exact: true }).isVisible() })
    }
    await home(page)
  }
  await card(page, '连接', '云盘账户').click()
  await page.getByRole('heading', { level: 1, name: '云盘账户', exact: true }).waitFor()
  expect(page.url()).toBe(origin + '/settings?view=cloud-accounts')
  for (const [label, path, target] of [
    ['OneDrive', '/settings/microsoft?tab=onedrive', 'OneDrive 绑定'],
    ['Google Drive', '/settings/google', '连接 Google Drive'],
  ]) {
    await page.getByRole('main').getByRole('link').filter({ has: page.getByRole('heading', { name: label, exact: true }) }).click()
    await page.getByRole('heading', { name: target, exact: true }).waitFor()
    expect(page.url()).toBe(origin + path)
    record('cloud-account', { actor: actor.username, label, path, target })
    await page.goBack()
    await page.getByRole('heading', { level: 1, name: '云盘账户', exact: true }).waitFor()
    expect(page.url()).toBe(origin + '/settings?view=cloud-accounts')
  }
  await page.getByRole('link', { name: '返回设置' }).click()
  for (const [path, heading] of [['/settings/ai?tab=asr', 'AI 设置'], ['/settings/users', '用户管理']]) {
    await page.goto(origin + path)
    const result = admin ? heading : '需要管理员权限'
    await page.getByRole('main').getByText(result, { exact: true }).first().waitFor()
    if (!admin) await page.getByText(`当前账户「${actor.username}」为普通用户`, { exact: false }).waitFor()
    record('direct', { actor: actor.username, path, result })
  }
  page.off('response', observe)
  const observed = await Promise.all(reads)
  const unobserved = [...accountResources].filter(path => !observed.some(read => read.path === path))
  record('account-resource-reads', { actor: actor.username, userId: actor.id, server: actor.server, observed, unobserved })
  expect(unobserved).toEqual([])
  expect(observed.every(read => read.sameSession && read.status === 200 && read.server === actor.server)).toBe(true)
  await home(page)
}

function waitPreference(page: Page, method: string) {
  return page.waitForResponse(r => new URL(r.url()).pathname === preferences && r.request().method() === method)
}

async function readPreference(response: Response, actor: Actor, step: string): Promise<Preference> {
  expect(response.status()).toBe(200)
  expect(new URL(response.url()).origin).toBe(actor.server)
  const { data, code } = await response.json()
  expect(code).toBe(0)
  expect(typeof data.autoProcessingEnabled).toBe('boolean')
  expect(data.revision).toMatch(/^[0-9a-f-]{36}$/i)
  const value = { autoProcessingEnabled: data.autoProcessingEnabled, revision: data.revision }
  record(step, { actor: actor.username, userId: actor.id, server: actor.server, method: response.request().method(), path: preferences,
    status: response.status(), ...value })
  return value
}

const autoSwitch = (page: Page) => page.getByRole('main').getByRole('switch')

async function openPreference(page: Page, actor: Actor) {
  await card(page, '智能与自动化', '笔记处理').click()
  await page.getByRole('heading', { name: '结束后自动处理笔记' }).waitFor()
  await autoSwitch(page).waitFor()
  const [response] = await Promise.all([waitPreference(page, 'GET'), page.getByRole('button', { name: '刷新', exact: true }).click()])
  const value = await readPreference(response, actor, 'personal-read')
  expect(await autoSwitch(page).isChecked()).toBe(value.autoProcessingEnabled)
  record('personal-call-entry', { actor: actor.username, role: actor.role,
    visible: await page.getByRole('main').getByText('我的调用记录', { exact: true }).isVisible() })
  return value
}

async function saveAndReload(page: Page, actor: Actor, old: Preference) {
  const [write] = await Promise.all([waitPreference(page, 'PUT'), autoSwitch(page).click()])
  const saved = await readPreference(write, actor, 'personal-save')
  expect(write.request().postDataJSON()).toEqual({ expectedRevision: old.revision, autoProcessingEnabled: !old.autoProcessingEnabled })
  expect(saved.autoProcessingEnabled).toBe(!old.autoProcessingEnabled)
  expect(saved.revision).not.toBe(old.revision)
  const [get, me] = await Promise.all([waitPreference(page, 'GET'),
    page.waitForResponse(r => new URL(r.url()).pathname === '/api/v1/auth/me'), page.reload()])
  expect(me.status()).toBe(200)
  expect((await me.json()).data.id).toBe(actor.id)
  expect(await readPreference(get, actor, 'personal-reload')).toEqual(saved)
  await autoSwitch(page).waitFor()
  expect(await autoSwitch(page).isChecked()).toBe(saved.autoProcessingEnabled)
  return saved
}

async function selectServer(page: Page, destination: string) {
  await home(page)
  await card(page, '连接', '服务器').click()
  await page.getByLabel('API 地址').fill(destination)
  await page.getByRole('button', { name: '保存并重新登录' }).click()
  await page.waitForFunction(base => localStorage.getItem('pim.apiBase') === base, destination)
  // Wait for the login screen without a reload or a second navigation.
  await page.waitForURL(/\/(settings|login)$/)
  const immediatePath = new URL(page.url()).pathname
  await page.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
  expect(new URL(page.url()).pathname).toBe('/login')
  record('server-selection', { destination, immediatePath, automaticLogin: true })
}

describe.skipIf(!runSettingsAcceptance())('N03 双服设置验收', () => {
  let servers: Awaited<ReturnType<typeof startSettingsServers>>
  let browser: Browser
  let administrator: string
  let primaryMemberId: string
  const adminName = 'n03-admin'
  const memberName = 'n03-member'
  const secondaryMemberName = 'n03-member-b'
  const adminPassword = 'N03!' + randomBytes(16).toString('hex')
  const memberPassword = 'N03!' + randomBytes(16).toString('hex')
  const post = (path: string, body: object, token?: string) => fetch(servers.primary.origin + path, {
    method: 'POST', headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: 'Bearer ' + token } : {}) },
    body: JSON.stringify(body),
  })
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
    const seedLogin = await post('/api/v1/auth/login', { username: adminName, password: adminPassword })
    expect(seedLogin.status).toBe(200)
    administrator = (await seedLogin.json()).data.accessToken
    const firstMember = await post('/api/v1/admin/users', { username: memberName, displayName: memberName,
      email: 'n03-member@example.invalid', password: memberPassword, role: 'user' }, administrator)
    expect(firstMember.status).toBe(201)
    primaryMemberId = (await firstMember.json()).data.id

    const secondLogin = await fetch(servers.secondary.origin + '/api/v1/auth/login', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: adminName, password: adminPassword }),
    })
    expect(secondLogin.status).toBe(200)
    const secondarySession = (await secondLogin.json()).data
    const secondMember = await fetch(servers.secondary.origin + '/api/v1/admin/users', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + secondarySession.accessToken },
      body: JSON.stringify({ username: secondaryMemberName, displayName: secondaryMemberName,
        email: 'n03-member-b@example.invalid', password: memberPassword, role: 'user' }),
    })
    expect(secondMember.status).toBe(201)
    record('admin-fixture', { server: servers.secondary.origin, owner: secondarySession.user.id,
      status: secondMember.status, sample: secondaryMemberName, sampleId: (await secondMember.json()).data.id })

    browser = await chromium.launch({ executablePath: existsSync(chromium.executablePath()) ? chromium.executablePath() : '/usr/bin/google-chrome' })
  }, 20 * 60_000)

  afterAll(async () => {
    try {
      await browser?.close()
    } finally {
      await servers?.close()
    }
  }, 120_000)

  it('设置壳在同一浏览器切换身份、导航并独立读回双方的服务端偏好', async () => {
    const { primary, secondary } = servers
    const origin = primary.origin
    const context = await newContext()
    try {
      const page = await context.newPage()
      await page.goto(origin + '/settings')
      const admin = await signIn(page, adminName, adminPassword, 'admin')
      await checkDestinations(page, admin)
      const adminBefore = await openPreference(page, admin)
      await signOut(page)
      const member = await signIn(page, memberName, memberPassword, 'user')
      expect(member.id).not.toBe(admin.id)
      await checkDestinations(page, member)
      await card(page, '账户', '账号安全').click()
      await page.getByRole('heading', { name: '账号安全', level: 1 }).waitFor()
      await page.setViewportSize({ width: 390, height: 844 })
      await page.getByRole('button', { name: '打开导航' }).click()
      await home(page)
      await page.getByRole('dialog').waitFor({ state: 'hidden' })
      await captureHub(page, 'user-mobile')
      await page.setViewportSize({ width: 1440, height: 900 })
      const before = await openPreference(page, member)
      const stale = await context.newPage()
      await stale.goto(page.url())
      await autoSwitch(stale).waitFor()
      const memberSaved = await saveAndReload(page, member, before)
      // Both tabs read the old revision before the first save.
      const [conflict, current] = await Promise.all([waitPreference(stale, 'PUT'), waitPreference(stale, 'GET'), autoSwitch(stale).click()])
      expect(conflict.status()).toBe(409)
      expect((await conflict.json()).code).toBe(40901)
      expect(conflict.request().postDataJSON().expectedRevision).toBe(before.revision)
      expect(await readPreference(current, member, 'after-stale-save')).toEqual(memberSaved)
      await stale.getByText('笔记处理设置已变化，请刷新后重试', { exact: true }).waitFor()
      record('duplicate-old-revision', { actor: member.username, status: 409, code: 40901, preservedRevision: memberSaved.revision })
      await stale.close()
      await signOut(page)
      expect((await signIn(page, adminName, adminPassword, 'admin')).id).toBe(admin.id)
      const control = await openPreference(page, admin)
      expect(control).toEqual(adminBefore)
      const adminEnabled = await saveAndReload(page, admin, control)
      const adminSaved = await saveAndReload(page, admin, adminEnabled)
      expect(adminSaved.autoProcessingEnabled).not.toBe(memberSaved.autoProcessingEnabled)
      expect(adminSaved.revision).not.toBe(memberSaved.revision)
      await capturePreference(page, admin, adminSaved)
      await signOut(page)
      expect((await signIn(page, memberName, memberPassword, 'user')).id).toBe(member.id)
      expect(await openPreference(page, member)).toEqual(memberSaved)
      await capturePreference(page, member, memberSaved)
      record('account-isolation', { member: member.id, memberSaved, administrator: admin.id, adminBefore, adminSaved })

      const rolePath = `/api/v1/admin/users/${member.id}/role`
      expect((await post(rolePath, { role: 'admin' }, administrator)).status).toBe(200)
      await signOut(page)
      expect((await signIn(page, memberName, memberPassword, 'admin')).id).toBe(member.id)
      await card(page, '组织', '用户管理').click()
      await page.getByRole('heading', { level: 1, name: '用户管理' }).waitFor()
      expect((await post(rolePath, { role: 'user' }, administrator)).status).toBe(200)
      const [roleRead] = await Promise.all([page.waitForResponse(r => new URL(r.url()).pathname === '/api/v1/auth/me'), page.reload()])
      const updated = (await roleRead.json()).data
      expect([updated.id, updated.role]).toEqual([member.id, 'user'])
      await page.getByRole('main').getByText('需要管理员权限', { exact: true }).waitFor()
      record('demotion', { actor: member.username, userId: member.id, role: updated.role, blocked: '/settings/users' })
      await home(page)
      expect(await card(page, '智能与自动化', 'AI 与 ASR').count()).toBe(0)
      const statusPath = `/api/v1/admin/users/${member.id}/status`
      expect((await post(statusPath, { isActive: false }, administrator)).status).toBe(200)
      const [unauthorized] = await Promise.all([page.waitForResponse(r =>
        new URL(r.url()).pathname === '/api/v1/auth/me' && r.status() === 401), page.reload()])
      await page.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
      record('invalid-session', { source: 'account-disabled', actor: member.username, status: unauthorized.status(), path: new URL(page.url()).pathname })
      expect((await post(statusPath, { isActive: true }, administrator)).status).toBe(200)
      expect((await signIn(page, memberName, memberPassword, 'user')).id).toBe(member.id)
      expect(await openPreference(page, member)).toEqual(memberSaved)

      await selectServer(page, secondary.origin)
      const secondAdmin = await signIn(page, adminName, adminPassword, 'admin')
      expect(secondAdmin.server).toBe(secondary.origin)
      expect(secondAdmin.id).not.toBe(admin.id)
      await checkDestinations(page, secondAdmin, false)
      const secondBefore = await openPreference(page, secondAdmin)
      expect(secondBefore.autoProcessingEnabled).toBe(false)
      const secondSaved = await saveAndReload(page, secondAdmin, secondBefore)
      await selectServer(page, primary.origin)
      const returned = await signIn(page, adminName, adminPassword, 'admin')
      expect(returned).toEqual(admin)
      expect(await openPreference(page, returned)).toEqual(adminSaved)
      record('server-switch', { primary: { origin, owner: admin.id, ...adminSaved },
        secondary: { origin: secondary.origin, owner: secondAdmin.id, ...secondSaved } })
      await home(page)
      await card(page, '连接', '服务器').click()
      expect(await page.getByLabel('API 地址').inputValue()).toBe(origin)
      const clean = await browser.newContext()
      const other = await clean.newPage()
      await other.goto(origin + '/login')
      expect(await other.evaluate(() => localStorage.getItem('pim.apiBase'))).toBeNull()
      record('browser-local-server', { valueAfterAccountSwitch: origin, freshContext: null })
      await clean.close()
      await servers.verifyOwners('primary', [
        { owner: admin.id, enabled: adminSaved.autoProcessingEnabled, revision: adminSaved.revision },
        { owner: member.id, enabled: memberSaved.autoProcessingEnabled, revision: memberSaved.revision },
      ])
      await servers.verifyOwners('secondary', [
        { owner: secondAdmin.id, enabled: secondSaved.autoProcessingEnabled, revision: secondSaved.revision },
      ])
    } finally {
      await context.close()
    }
  }, 5 * 60_000)

  it('R1 回收站首帧、占位和在途列表按服务与当前账号显示', async () => {
    const context = await newContext()
    try {
      const page = await context.newPage()
      await page.goto(servers.primary.origin + '/settings')
      const documentStart = await page.evaluate(() => performance.timeOrigin)
      const admin = await signIn(page, adminName, adminPassword, 'admin')
      const adminSession = browserSessions.get(page)!
      const adminItem = await createRecycledCalendar(admin, adminSession, 'N03 主服管理员日历')
      const started = performance.now()
      await checkRecycleEntry(page, admin, adminSession, adminItem)
      const releaseFilter = await holdCurrentCalendarFilter(page, admin, adminSession, adminItem)

      await signOut(page)
      const member = await signIn(page, memberName, memberPassword, 'user')
      const memberSession = browserSessions.get(page)!
      const memberItem = await createRecycledCalendar(member, memberSession, 'N03 主服成员日历')
      expect(memberItem.id).not.toBe(adminItem.id)
      await checkRecycleEntry(page, member, memberSession, memberItem, releaseFilter)
      const elapsedMs = Math.ceil(performance.now() - started)
      expect(elapsedMs).toBeLessThan(30_000)
      record('recycle-account-switch', { from: admin.id, to: member.id, server: member.server, elapsedMs })

      await signOut(page)
      const returned = await signIn(page, adminName, adminPassword, 'admin')
      expect(returned).toEqual(admin)
      await checkRecycleEntry(page, returned, browserSessions.get(page)!, adminItem)

      await selectServer(page, servers.secondary.origin)
      const second = await signIn(page, adminName, adminPassword, 'admin')
      expect(second.server).toBe(servers.secondary.origin)
      const secondSession = browserSessions.get(page)!
      const secondItem = await createRecycledCalendar(second, secondSession, 'N03 次服管理员日历')
      await checkRecycleEntry(page, second, secondSession, secondItem)
      expect(await page.evaluate(() => performance.timeOrigin)).toBe(documentStart)
    } finally {
      await context.close()
    }
  }, 120_000)

  it('R2 同源保留标签在换号与切服后自行核对身份、设置入口和管理员直达', async () => {
    const context = await newContext()
    try {
      const writer = await context.newPage()
      await writer.goto(servers.primary.origin + '/settings')
      const first = await signIn(writer, adminName, adminPassword, 'admin')
      const peer = await context.newPage()
      const [initial] = await Promise.all([
        peer.waitForResponse(r => r.url() === first.server + '/api/v1/auth/me'),
        peer.goto(first.server + '/settings'),
      ])
      expect((await initial.json()).data.id).toBe(first.id)
      const peerDocument = await peer.evaluate(() => performance.timeOrigin)
      await card(peer, '组织', '用户管理').click()
      await peer.getByRole('heading', { level: 1, name: '用户管理' }).waitFor()
      await home(peer)

      const member = await checkPeerIdentity(peer, first.server, async () => {
        await signOut(writer)
        return signIn(writer, memberName, memberPassword, 'user')
      }, peerDocument)
      expect(member.id).not.toBe(first.id)
      const second = await checkPeerIdentity(peer, servers.secondary.origin, async () => {
        await selectServer(writer, servers.secondary.origin)
        return signIn(writer, adminName, adminPassword, 'admin')
      }, peerDocument)
      expect(second.id).not.toBe(first.id)
    } finally {
      await context.close()
    }
  }, 120_000)

  it('R2-A 保留管理员标签切服后的首帧、真实列表与迟到结果属于当前服务', async () => {
    const context = await newContext()
    try {
      const writer = await context.newPage()
      await writer.goto(servers.primary.origin + '/settings')
      const primary = await signIn(writer, adminName, adminPassword, 'admin')
      const peer = await context.newPage()
      await peer.goto(servers.primary.origin + '/settings')
      const peerDocument = await peer.evaluate(() => performance.timeOrigin)
      await peer.getByRole('heading', { name: '设置', exact: true, level: 1 }).waitFor()
      const openUsers = () => card(peer, '组织', '用户管理').click()
      const held = await holdAdminUsers(peer, primary, browserSessions.get(writer)!, memberName, openUsers)

      const meGate = await holdGet(peer, servers.secondary.origin, '/api/v1/auth/me')
      const confirm = peer.waitForResponse(r => r.url() === servers.secondary.origin + '/api/v1/auth/me' &&
        r.request().method() === 'GET' && r.status() === 200)
      await selectServer(writer, servers.secondary.origin)
      const secondary = await signIn(writer, adminName, adminPassword, 'admin')
      const me = await confirm
      const authorization = browserSessions.get(writer)!
      expect(secondary.id).not.toBe(primary.id)
      await readSettingsActor(me, secondary, authorization)
      await meGate.wait()
      await peer.getByRole('heading', { name: '登录 PIM', exact: true }).waitFor()
      const pending = { url: new URL(peer.url()).pathname,
        oldMember: await peer.getByText(memberName, { exact: true }).count(),
        oldRoute: await peer.getByRole('heading', { name: '用户管理', exact: true }).count() }
      expect(pending).toEqual({ url: '/login', oldMember: 0, oldRoute: 0 })
      record('admin-pending-identity', { server: secondary.server, owner: secondary.id, confirmed: true, ...pending })
      await checkAdminUsersAfterSwitch(peer, secondary, authorization, held, secondaryMemberName, meGate.release)
      expect(await peer.evaluate(() => performance.timeOrigin)).toBe(peerDocument)
    } finally {
      await context.close()
      const restored = await post(`/api/v1/admin/users/${primaryMemberId}/status`, { isActive: true }, administrator)
      expect(restored.status).toBe(200)
    }
  }, 120_000)

  it('R2-B 保留标签同一身份续期时遮挡操作并保留服务器地址草稿', async () => {
    const context = await newContext()
    try {
      const writer = await context.newPage()
      await writer.goto(servers.primary.origin + '/settings')
      await signIn(writer, adminName, adminPassword, 'admin')
      await selectServer(writer, servers.secondary.origin)
      const secondary = await signIn(writer, adminName, adminPassword, 'admin')
      const peer = await context.newPage()
      await peer.goto(servers.primary.origin + '/settings/server')
      await checkDraftDuringRefresh(peer, writer, secondary, browserSessions.get(writer)!,
        servers.primary.origin, () => card(writer, '组织', '用户管理').click())
    } finally {
      await context.close()
    }
  }, 120_000)

  it('R2-B2 同身份续期首次重核 503 后重试仍保留服务器地址草稿', async () => {
    const context = await newContext()
    try {
      const writer = await context.newPage()
      await writer.goto(servers.primary.origin + '/settings')
      await signIn(writer, adminName, adminPassword, 'admin')
      await selectServer(writer, servers.secondary.origin)
      const secondary = await signIn(writer, adminName, adminPassword, 'admin')
      const peer = await context.newPage()
      await peer.goto(servers.primary.origin + '/settings/server')
      await checkDraftAfterTransientConfirmationFailure(peer, writer, secondary, browserSessions.get(writer)!,
        servers.primary.origin, () => card(writer, '组织', '用户管理').click())
    } finally {
      await context.close()
    }
  }, 120_000)

  it('R2-B2K 同身份续期暂时失败后可用键盘重试并保留服务器地址草稿', async () => {
    const context = await newContext()
    try {
      const writer = await context.newPage()
      await writer.goto(servers.primary.origin + '/settings')
      await signIn(writer, adminName, adminPassword, 'admin')
      await selectServer(writer, servers.secondary.origin)
      const secondary = await signIn(writer, adminName, adminPassword, 'admin')
      const peer = await context.newPage()
      await peer.goto(servers.primary.origin + '/settings/server')
      await checkKeyboardRetryAfterTransientConfirmationFailure(peer, writer, secondary, browserSessions.get(writer)!,
        servers.primary.origin, () => card(writer, '组织', '用户管理').click())
    } finally {
      await context.close()
    }
  }, 120_000)

  it('R2 保留标签直接换号后丢弃原身份的服务器地址草稿', async () => {
    const context = await newContext()
    try {
      const { primary, secondary } = servers
      const writer = await context.newPage()
      await writer.goto(primary.origin + '/settings')
      const administrator = await signIn(writer, adminName, adminPassword, 'admin')
      const peer = await context.newPage()
      await peer.goto(primary.origin + '/settings/server')
      const peerDocument = await peer.evaluate(() => performance.timeOrigin)
      const input = peer.getByLabel('API 地址')
      const readBase = () => peer.evaluate(key => localStorage.getItem(key), STORAGE_KEYS.apiBase)
      const saved = await input.inputValue()
      const effective = await readBase()
      await input.fill(secondary.origin)
      expect(await input.inputValue()).toBe(secondary.origin)

      const gate = await holdGet(peer, primary.origin, '/api/v1/auth/me')
      await peer.bringToFront()
      const loginPath = '/api/v1/auth/login'
      // Commit a real login's credential pair together. This exercises the
      // retained page without an intervening unauthenticated render.
      const [login, confirmation] = await Promise.all([
        writer.waitForResponse(r => r.url() === primary.origin + loginPath && r.request().method() === 'POST'),
        peer.waitForResponse(r => r.url() === primary.origin + '/api/v1/auth/me' && r.request().method() === 'GET'),
        writer.evaluate(async ({ path, credentials, accessKey, refreshKey }) => {
          const response = await fetch(path, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(credentials),
          })
          if (!response.ok) throw new Error(`Could not switch the isolated login (${response.status})`)
          const { data } = await response.json()
          localStorage.setItem(accessKey, data.accessToken)
          localStorage.setItem(refreshKey, data.refreshToken)
        }, { path: loginPath, credentials: { username: memberName, password: memberPassword },
          accessKey: STORAGE_KEYS.accessToken, refreshKey: STORAGE_KEYS.refreshToken }),
      ])
      expect(login.status()).toBe(200)
      const { data } = await login.json()
      const member = { id: data.user.id, username: memberName, role: 'user', server: primary.origin }
      expect(member.id).not.toBe(administrator.id)
      await readSettingsActor(confirmation, member, 'Bearer ' + data.accessToken)
      await gate.wait()
      await input.waitFor({ state: 'hidden' })
      await gate.release()
      await input.waitFor()
      const after = await input.inputValue()
      const effectiveAfter = await readBase()
      const sameDocument = await peer.evaluate(() => performance.timeOrigin) === peerDocument
      await home(peer)
      const adminEntry = await card(peer, '组织', '用户管理').count()
      record('account-switch-draft', { server: member.server, from: administrator.id, owner: member.id,
        role: member.role, me: confirmation.status(), sameSession: true, draft: secondary.origin, saved,
        after, effective, effectiveAfter, sameDocument, adminEntry })
      expect(after).toBe(saved)
      expect(effectiveAfter).toBe(effective)
      expect(sameDocument).toBe(true)
      expect(adminEntry).toBe(0)
    } finally {
      await context.close()
    }
  }, 120_000)
})
