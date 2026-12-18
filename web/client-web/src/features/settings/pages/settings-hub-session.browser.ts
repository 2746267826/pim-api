import type { Page, Response } from 'playwright'
import { expect } from 'vitest'

export type SettingsActor = { id: string; username: string; role: string; server: string }
type BinItem = { id: string; title: string }
type AdminMember = { id: string; username: string; displayName: string | null; isActive: boolean }
type MemberCard = { label: string; mine: boolean }
const binPath = '/api/v1/recycle-bin'
const mePath = '/api/v1/auth/me'
const usersPath = '/api/v1/admin/users'

function evidence(step: string, fields: Record<string, unknown>) {
  console.info('N03 evidence ' + JSON.stringify({ step, ...fields }))
}

// Delay delivery only after the actual service has responded. Playwright still sees
// the original HTTP response; the browser uses its own credentials and response body.
export async function holdGet(page: Page, server: string, path: string, queryName?: string, queryValue?: string) {
  if (new URL(server).hostname !== '127.0.0.1') throw new Error('Expected the disposable settings Test server')
  const gate = await page.evaluateHandle(({ server, path, queryName, queryValue }) => {
    const original = window.fetch
    let release!: () => void
    const wait = new Promise<void>(resolve => { release = resolve })
    let held = 0
    const wrapped: typeof fetch = async (...args) => {
      const response = await original.apply(window, args)
      const url = new URL(response.url)
      if ((args[1]?.method ?? 'GET') === 'GET' &&
        response.ok && url.origin === server && url.pathname === path &&
        (!queryName || url.searchParams.get(queryName) === queryValue)) {
        held++
        await wait
      }
      return response
    }
    window.fetch = wrapped
    return { count: () => held, release: () => {
      release()
      if (window.fetch === wrapped) window.fetch = original
    } }
  }, { server, path, queryName, queryValue })
  return {
    wait: () => expect.poll(() => gate.evaluate(g => g.count()), { timeout: 10_000 }).toBeGreaterThan(0),
    release: async () => { await gate.evaluate(g => g.release()); await gate.dispose() },
  }
}

export async function readSettingsActor(response: Response, expected: SettingsActor, authorization: string) {
  const { id, username, role } = (await response.json()).data
  expect({ id, username, role, server: new URL(response.url()).origin }).toEqual(expected)
  expect(response.status()).toBe(200)
  expect(await response.request().headerValue('authorization') === authorization).toBe(true)
}

export async function createRecycledCalendar(actor: SettingsActor, authorization: string, title: string): Promise<BinItem> {
  const calendars = actor.server + '/api/v1/calendar/calendars'
  const headers = { Authorization: authorization, 'Content-Type': 'application/json' }
  const me = await fetch(actor.server + mePath, { headers })
  expect(me.status).toBe(200)
  expect((await me.json()).data.id).toBe(actor.id)
  const created = await fetch(calendars, { method: 'POST', headers, body: JSON.stringify({ name: title }) })
  expect(created.status).toBe(201)
  const { id } = (await created.json()).data
  const removed = await fetch(calendars + '/' + id, { method: 'DELETE', headers })
  expect(removed.status).toBe(200)
  evidence('recycle-fixture', { server: actor.server, owner: actor.id, id, title, created: 201, deleted: 200 })
  return { id, title }
}

async function checkListResponse(response: Response, actor: SettingsActor, authorization: string, item: BinItem) {
  expect(new URL(response.url()).origin).toBe(actor.server)
  expect(response.status()).toBe(200)
  // Assert the boolean only: no credential ever becomes assertion output.
  expect(await response.request().headerValue('authorization') === authorization).toBe(true)
  const { data } = await response.json()
  const items = data.items.map(({ id, title }: BinItem) => ({ id, title }))
  expect(items).toEqual([item])
  return items as BinItem[]
}

const nextPaint = (page: Page) => page.evaluate(() =>
  new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))))

export async function checkRecycleEntry(page: Page, actor: SettingsActor, authorization: string, item: BinItem,
  releasePrevious?: () => Promise<void>) {
  await page.bringToFront()
  const frames = await page.evaluateHandle(() => {
    const states: string[][] = []
    let paints = 0
    let firstPaint: string[] | undefined
    function sample() {
      if (location.pathname !== '/settings/recycle-bin' || document.querySelector('main h1')?.textContent !== '回收站') return
      const rows = Array.from(document.querySelectorAll<HTMLElement>('main tbody tr td:nth-child(3)'))
        .filter(cell => cell.getClientRects().length && getComputedStyle(cell).visibility === 'visible')
        .map(cell => cell.innerText.trim())
      if (JSON.stringify(states.at(-1)) !== JSON.stringify(rows)) states.push(rows)
      return rows
    }
    const changes = new MutationObserver(sample)
    changes.observe(document.body, { childList: true, characterData: true, subtree: true })
    let animation: number
    const frame = () => {
      const rows = sample()
      if (rows) {
        firstPaint ??= rows
        paints++
      }
      animation = requestAnimationFrame(frame)
    }
    animation = requestAnimationFrame(frame)
    return { stop: () => { sample(); changes.disconnect(); cancelAnimationFrame(animation); return { states, paints, firstPaint } } }
  })
  const gate = await holdGet(page, actor.server, binPath, 'domain', 'all')
  const [response] = await Promise.all([
    page.waitForResponse(r => new URL(r.url()).pathname === binPath && new URL(r.url()).searchParams.get('domain') === 'all'),
    page.getByRole('main').getByRole('link', { name: /统一回收站/ }).click(),
  ])
  const items = await checkListResponse(response, actor, authorization, item)
  await gate.wait()
  await page.getByRole('heading', { name: '回收站', exact: true, level: 1 }).waitFor()
  await nextPaint(page)
  await gate.release()
  await page.getByRole('cell', { name: item.title, exact: true }).waitFor()
  if (releasePrevious) await releasePrevious()
  await nextPaint(page)
  const { states, paints, firstPaint } = await frames.evaluate(f => f.stop())
  await frames.dispose()
  expect(paints).toBeGreaterThan(0)
  expect(states.length).toBeGreaterThan(0)
  expect(states.every(rows => rows.every(title => title === item.title))).toBe(true)
  expect(states.at(-1)).toEqual([item.title])
  evidence('recycle-visible-members', { server: actor.server, owner: actor.id, role: actor.role,
    path: new URL(response.url()).pathname + new URL(response.url()).search, sameSession: true,
    response: items, first: firstPaint, displayed: states, paints, latePreviousResponse: Boolean(releasePrevious) })
}

export async function holdCurrentCalendarFilter(page: Page, actor: SettingsActor, authorization: string, item: BinItem) {
  const gate = await holdGet(page, actor.server, binPath, 'domain', 'calendar')
  const [response] = await Promise.all([
    page.waitForResponse(r => new URL(r.url()).pathname === binPath && new URL(r.url()).searchParams.get('domain') === 'calendar'),
    page.getByRole('button', { name: '日历', exact: true }).click(),
  ])
  const items = await checkListResponse(response, actor, authorization, item)
  await gate.wait()
  evidence('recycle-pending-filter', { server: actor.server, owner: actor.id, response: items })
  return gate.release
}

async function pendingView(peer: Page) {
  await nextPaint(peer)
  const view = {
    path: new URL(peer.url()).pathname,
    settingsHeading: await peer.getByRole('heading', { name: '设置', exact: true, level: 1 }).isVisible(),
    ai: await peer.getByRole('link', { name: /AI 与 ASR/ }).isVisible(),
    organization: await peer.getByRole('heading', { name: '组织', exact: true }).isVisible(),
    users: await peer.getByRole('heading', { name: '用户管理', exact: true, level: 1 }).isVisible(),
  }
  expect([view.settingsHeading, view.ai, view.organization, view.users]).toEqual([false, false, false, false])
  return view
}

// Revisit both routes through the retained document's own history while its
// real identity response is pending, then revisit the admin route after confirmation.
export async function checkPeerIdentity(peer: Page, server: string, switchAccount: () => Promise<SettingsActor>,
  initialDocument: number): Promise<SettingsActor> {
  const gate = await holdGet(peer, server, mePath)
  const [me, actor] = await Promise.all([
    peer.waitForResponse(r => r.url() === server + mePath && r.status() === 200),
    switchAccount(),
  ])
  const { id, username, role } = (await me.json()).data
  expect({ id, username, role, server: new URL(me.url()).origin }).toEqual(actor)
  await gate.wait()
  await peer.bringToFront()
  await peer.goBack()
  await peer.waitForURL('**/settings/users')
  const directPending = await pendingView(peer)
  await peer.goBack()
  await peer.waitForURL('**/settings')
  const hubPending = await pendingView(peer)
  await gate.release()
  await peer.getByRole('heading', { name: '设置', level: 1, exact: true }).waitFor()
  const ai = await peer.getByRole('link', { name: /AI 与 ASR/ }).isVisible()
  const users = await peer.getByRole('link', { name: /用户管理/ }).isVisible()
  const organization = await peer.getByRole('heading', { name: '组织', exact: true }).isVisible()
  expect([ai, users, organization]).toEqual(Array(3).fill(role === 'admin'))
  await peer.goForward()
  await peer.waitForURL('**/settings/users')
  const directResult = role === 'admin' ? '用户管理' : '需要管理员权限'
  await peer.getByRole('main').getByText(directResult, { exact: true }).first().waitFor()
  if (role !== 'admin') await peer.getByText(`当前账户「${username}」为普通用户`, { exact: false }).waitFor()
  await peer.getByRole('navigation').getByRole('link', { name: '设置', exact: true }).click()
  await peer.getByRole('heading', { name: '设置', exact: true, level: 1 }).waitFor()
  expect(await peer.evaluate(() => performance.timeOrigin)).toBe(initialDocument)
  evidence('peer-confirmation', { webOrigin: new URL(peer.url()).origin, server, id, username, role, sameDocument: true,
    pending: [directPending, hubPending], ai, users, organization, directResult })
  return actor
}

async function adminList(response: Response, actor: SettingsActor, authorization: string) {
  expect(new URL(response.url()).origin).toBe(actor.server)
  expect(response.request().method()).toBe('GET')
  expect(response.status()).toBe(200)
  expect(await response.request().headerValue('authorization') === authorization).toBe(true)
  const { data } = await response.json() as { data: AdminMember[] }
  return data.map(({ id, username, displayName, isActive }) => ({ id, username, displayName, isActive }))
}

function expectedCards(members: AdminMember[], owner: string): MemberCard[] {
  return members.map(member => ({ label: member.displayName || member.username, mine: member.id === owner }))
}

async function observeUserCards(page: Page) {
  return page.evaluateHandle(() => {
    const states: MemberCard[][] = []
    let first: MemberCard[] | undefined
    let paints = 0
    let frame: number
    function sample() {
      const heading = document.querySelector('main h1')
      if (location.pathname !== '/settings/users' || heading?.textContent !== '用户管理' ||
          !heading.getClientRects().length) return
      const cards = Array.from(document.querySelectorAll('main button'))
        .filter(button => button.textContent?.trim() === '重置密码' && button.getClientRects().length)
        .map(button => {
          const identity = button.parentElement?.previousElementSibling
          return {
            label: identity?.querySelector('span.truncate')?.textContent ?? '',
            mine: Array.from(identity?.querySelectorAll('span') ?? []).some(span => span.textContent === '我'),
          }
        })
      if (JSON.stringify(states.at(-1)) !== JSON.stringify(cards)) states.push(cards)
      return cards
    }
    const changes = new MutationObserver(sample)
    changes.observe(document.body, { childList: true, characterData: true, subtree: true })
    function paint() {
      const cards = sample()
      if (cards) {
        first ??= cards
        paints++
      }
      frame = requestAnimationFrame(paint)
    }
    frame = requestAnimationFrame(paint)
    return {
      snapshot: () => ({ first, states, paints }),
      stop() { changes.disconnect(); cancelAnimationFrame(frame) },
    }
  })
}

export async function holdAdminUsers(page: Page, actor: SettingsActor, authorization: string,
  sample: string, open: () => Promise<void>) {
  const path = actor.server + usersPath
  const [initial] = await Promise.all([
    page.waitForResponse(r => r.url() === path && r.request().method() === 'GET'),
    open(),
  ])
  const members = await adminList(initial, actor, authorization)
  expect(members.some(member => member.username === sample)).toBe(true)
  const card = page.getByText(sample, { exact: true })
  await card.waitFor()
  const mine = page.getByText('我', { exact: true })
  await mine.waitFor()
  const firstReadAt = performance.now()

  const gate = await holdGet(page, actor.server, usersPath)
  page.once('dialog', dialog => void dialog.accept())
  const [older] = await Promise.all([
    page.waitForResponse(r => r.url() === path && r.request().method() === 'GET'),
    card.locator('xpath=../../..').getByRole('button', { name: '停用', exact: true }).click(),
  ])
  const heldMembers = await adminList(older, actor, authorization)
  expect(heldMembers.find(member => member.username === sample)?.isActive).toBe(false)
  await gate.wait()
  evidence('admin-old-list', { server: actor.server, owner: actor.id, status: older.status(),
    sameSession: true, members, heldMembers, sample, mineVisible: await mine.isVisible() })
  return { members, sample, firstReadAt, release: gate.release }
}

export async function checkAdminUsersAfterSwitch(page: Page, actor: SettingsActor, authorization: string,
  oldList: Awaited<ReturnType<typeof holdAdminUsers>>, sample: string, releaseIdentity: () => Promise<void>) {
  const frames = await observeUserCards(page)
  const gate = await holdGet(page, actor.server, usersPath)
  const read = page.waitForResponse(r => r.url() === actor.server + usersPath &&
    r.request().method() === 'GET' && r.status() === 200)
  const ownRead = page.waitForResponse(r => r.url() === actor.server + mePath && r.request().method() === 'GET')
  await page.bringToFront()
  await releaseIdentity()
  await page.getByRole('heading', { name: '用户管理', exact: true, level: 1 }).waitFor()
  expect(await page.getByText(oldList.sample, { exact: true }).count()).toBe(0)
  expect(await page.getByText('我', { exact: true }).count()).toBe(0)
  const [response, ownResponse] = await Promise.all([read, ownRead])
  await readSettingsActor(ownResponse, actor, authorization)
  const members = await adminList(response, actor, authorization)
  expect(members.some(member => member.username === sample)).toBe(true)
  const expected = expectedCards(members, actor.id)
  expect(expected.filter(card => card.mine)).toHaveLength(1)
  expect(members.some(member => oldList.members.some(old => old.id === member.id))).toBe(false)
  await gate.wait()
  await nextPaint(page)
  const first = await frames.evaluate(observed => observed.snapshot())
  expect(first.first).toEqual([])
  expect(first.states.flat().some(card => card.label === oldList.sample)).toBe(false)
  evidence('admin-first-paint', { server: actor.server, owner: actor.id,
    responseServer: new URL(response.url()).origin, responseMembers: members, first: first.first,
    displayed: first.states })
  await gate.release()
  await page.getByText('我', { exact: true }).waitFor()
  await oldList.release()
  await nextPaint(page)
  const states = await frames.evaluate(observed => {
    const snapshot = observed.snapshot()
    observed.stop()
    return snapshot
  })
  await frames.dispose()
  expect(states.states.flat().every(card => expected.some(wanted => wanted.label === card.label &&
    (card.mine ? wanted.mine : true)))).toBe(true)
  expect(states.states.at(-1)).toEqual(expected)
  expect(states.states.flat().some(card => card.label === oldList.sample)).toBe(false)
  expect(states.states.filter(cards => cards.length > 0).every(cards =>
    cards.filter(card => card.mine).length === 1)).toBe(true)
  const elapsedMs = Math.ceil(performance.now() - oldList.firstReadAt)
  expect(elapsedMs).toBeLessThan(30_000)
  evidence('admin-new-list', { server: actor.server, owner: actor.id, role: actor.role, status: response.status(),
    sameSession: true, members, first: states.first, displayed: states.states, paints: states.paints,
    elapsedMs, releasedPrevious: true })
}

export async function checkDraftDuringRefresh(peer: Page, writer: Page, actor: SettingsActor,
  originalAuthorization: string, draft: string, openWriterUsers: () => Promise<void>) {
  const input = peer.getByLabel('API 地址')
  const readBase = () => peer.evaluate(() => localStorage.getItem('pim.apiBase'))
  const effective = await readBase()
  expect(effective).toBe(actor.server)
  expect(await input.inputValue()).toBe(effective)
  const documentStart = await peer.evaluate(() => performance.timeOrigin)
  await input.fill(draft)
  const save = peer.getByRole('button', { name: '保存并重新登录' })
  const testConnection = peer.getByRole('button', { name: '测试连接' })
  expect(await save.isEnabled()).toBe(true)
  expect(await testConnection.isEnabled()).toBe(true)
  await peer.setViewportSize({ width: 390, height: 844 })
  await peer.getByRole('button', { name: '打开导航' }).click()
  const closeDrawer = peer.getByRole('button', { name: '关闭', exact: true, includeHidden: true })
  const drawerReceivesPointer = () => closeDrawer.evaluate(button => {
    const rect = button.getBoundingClientRect()
    return button.contains(document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2))
  })
  await expect.poll(drawerReceivesPointer).toBe(true)
  const gate = await holdGet(peer, actor.server, mePath)

  // Trigger the app's ordinary 401 → refresh → replay against the isolated
  // service without waiting for the real access token to expire.
  await writer.route(actor.server + usersPath, async route => {
    const headers = { ...route.request().headers() }
    delete headers.authorization
    await route.continue({ headers })
  }, { times: 1 })
  const [denied, refreshed, replayed, me] = await Promise.all([
    writer.waitForResponse(r => r.url() === actor.server + usersPath && r.status() === 401),
    writer.waitForResponse(r => r.url() === actor.server + '/api/v1/auth/refresh' && r.request().method() === 'POST'),
    writer.waitForResponse(r => r.url() === actor.server + usersPath && r.status() === 200),
    peer.waitForResponse(r => r.url() === actor.server + mePath && r.status() === 200),
    openWriterUsers(),
  ])
  expect(denied.request().method()).toBe('GET')
  expect(refreshed.status()).toBe(200)
  const authorization = 'Bearer ' + (await refreshed.json()).data.accessToken
  expect(authorization !== originalAuthorization).toBe(true)
  expect(await replayed.request().headerValue('authorization') === authorization).toBe(true)
  expect(await me.request().headerValue('authorization') === authorization).toBe(true)
  await readSettingsActor(me, actor, authorization)
  await gate.wait()
  await peer.bringToFront()
  await nextPaint(peer)
  const pending = { input: await input.isVisible(), testConnection: await testConnection.isVisible(),
    save: await save.isVisible(), effective: await readBase() }
  const drawerBlocked = !(await drawerReceivesPointer())
  expect(pending).toEqual({ input: false, testConnection: false, save: false, effective })
  await peer.keyboard.press('Escape')
  await peer.keyboard.type('blocked')
  await gate.release()
  await peer.getByRole('dialog', { name: '正在确认登录身份' }).waitFor({ state: 'hidden' })
  await input.waitFor()
  const after = await input.inputValue()
  evidence('same-identity-draft', { server: actor.server, owner: actor.id, role: actor.role, denied: denied.status(),
    refresh: refreshed.status(), replay: replayed.status(), me: me.status(), currentSession: true,
    draft, before: effective, pending, drawerBlocked, after, effectiveAfter: await readBase(),
    sameDocument: await peer.evaluate(() => performance.timeOrigin) === documentStart })
  expect(drawerBlocked).toBe(true)
  expect(after).toBe(draft)
  expect(await readBase()).toBe(effective)
  expect(await peer.evaluate(() => performance.timeOrigin)).toBe(documentStart)
}

export async function checkDraftAfterTransientConfirmationFailure(peer: Page, writer: Page, actor: SettingsActor,
  originalAuthorization: string, draft: string, openWriterUsers: () => Promise<void>) {
  const input = peer.getByLabel('API 地址')
  const readBase = () => peer.evaluate(() => localStorage.getItem('pim.apiBase'))
  const effective = await readBase()
  expect(effective).toBe(actor.server)
  expect(await input.inputValue()).toBe(effective)
  const documentStart = await peer.evaluate(() => performance.timeOrigin)
  await input.fill(draft)

  await peer.route(actor.server + mePath, async route => {
    await route.fulfill({
      status: 503,
      contentType: 'application/json',
      body: JSON.stringify({ code: 50300, message: 'temporary identity confirmation failure' }),
    })
  }, { times: 1 })

  // Trigger the app's ordinary 401 → refresh → replay. The refreshed credential
  // pair causes the retained page to request /auth/me, whose first response is
  // deliberately transient.
  await writer.route(actor.server + usersPath, async route => {
    const headers = { ...route.request().headers() }
    delete headers.authorization
    await route.continue({ headers })
  }, { times: 1 })
  const [denied, refreshed, replayed, failedMe] = await Promise.all([
    writer.waitForResponse(r => r.url() === actor.server + usersPath && r.status() === 401),
    writer.waitForResponse(r => r.url() === actor.server + '/api/v1/auth/refresh' &&
      r.request().method() === 'POST'),
    writer.waitForResponse(r => r.url() === actor.server + usersPath && r.status() === 200),
    peer.waitForResponse(r => r.url() === actor.server + mePath &&
      r.request().method() === 'GET' && r.status() === 503),
    openWriterUsers(),
  ])
  const authorization = 'Bearer ' + (await refreshed.json()).data.accessToken
  expect(denied.request().method()).toBe('GET')
  expect(refreshed.status()).toBe(200)
  expect(authorization !== originalAuthorization).toBe(true)
  expect(await replayed.request().headerValue('authorization') === authorization).toBe(true)
  expect(await failedMe.request().headerValue('authorization') === authorization).toBe(true)

  const dialog = peer.getByRole('dialog', { name: '正在确认登录身份' })
  await dialog.getByText('身份确认暂时失败', { exact: true }).waitFor()
  const blocked = {
    input: await input.isVisible(),
    testConnection: await peer.getByRole('button', { name: '测试连接' }).isVisible(),
    save: await peer.getByRole('button', { name: '保存并重新登录' }).isVisible(),
    effective: await readBase(),
  }
  const wrappedByHiddenOrInert = await input.evaluate(element => {
    let node: Element | null = element
    while (node) {
      if ((node instanceof HTMLElement && node.inert) || node.getAttribute('aria-hidden') === 'true') return true
      node = node.parentElement
    }
    return false
  })
  expect(blocked).toEqual({ input: false, testConnection: false, save: false, effective })
  expect(wrappedByHiddenOrInert).toBe(true)

  const retryResponse = peer.waitForResponse(r => r.url() === actor.server + mePath &&
    r.request().method() === 'GET' && r.status() === 200)
  await dialog.getByRole('button', { name: '重试' }).click()
  const retriedMe = await retryResponse
  await readSettingsActor(retriedMe, actor, authorization)
  await dialog.waitFor({ state: 'hidden' })
  await input.waitFor()
  const after = await input.inputValue()
  const effectiveAfter = await readBase()
  const sameDocument = await peer.evaluate(() => performance.timeOrigin) === documentStart
  evidence('same-identity-transient-confirmation', {
    server: actor.server,
    owner: actor.id,
    role: actor.role,
    denied: denied.status(),
    refresh: refreshed.status(),
    replay: replayed.status(),
    firstMe: failedMe.status(),
    retryMe: retriedMe.status(),
    blocked,
    wrappedByHiddenOrInert,
    draft,
    before: effective,
    after,
    effectiveAfter,
    sameDocument,
  })
  expect(after).toBe(draft)
  expect(effectiveAfter).toBe(effective)
  expect(sameDocument).toBe(true)
}

export async function checkKeyboardRetryAfterTransientConfirmationFailure(peer: Page, writer: Page, actor: SettingsActor,
  originalAuthorization: string, draft: string, openWriterUsers: () => Promise<void>) {
  const input = peer.getByLabel('API 地址')
  const readBase = () => peer.evaluate(() => localStorage.getItem('pim.apiBase'))
  const effective = await readBase()
  expect(effective).toBe(actor.server)
  expect(await input.inputValue()).toBe(effective)
  const documentStart = await peer.evaluate(() => performance.timeOrigin)
  await input.fill(draft)

  await peer.setViewportSize({ width: 390, height: 844 })
  await peer.getByRole('button', { name: '打开导航' }).click()
  const closeDrawer = peer.getByRole('button', { name: '关闭', exact: true, includeHidden: true })
  const drawerReceivesPointer = () => closeDrawer.evaluate(button => {
    const rect = button.getBoundingClientRect()
    return button.contains(document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2))
  })
  await expect.poll(drawerReceivesPointer).toBe(true)

  await peer.route(actor.server + mePath, async route => {
    await route.fulfill({
      status: 503,
      contentType: 'application/json',
      body: JSON.stringify({ code: 50300, message: 'temporary identity confirmation failure' }),
    })
  }, { times: 1 })

  await writer.route(actor.server + usersPath, async route => {
    const headers = { ...route.request().headers() }
    delete headers.authorization
    await route.continue({ headers })
  }, { times: 1 })
  const [denied, refreshed, replayed, failedMe] = await Promise.all([
    writer.waitForResponse(r => r.url() === actor.server + usersPath && r.status() === 401),
    writer.waitForResponse(r => r.url() === actor.server + '/api/v1/auth/refresh' &&
      r.request().method() === 'POST'),
    writer.waitForResponse(r => r.url() === actor.server + usersPath && r.status() === 200),
    peer.waitForResponse(r => r.url() === actor.server + mePath &&
      r.request().method() === 'GET' && r.status() === 503),
    openWriterUsers(),
  ])
  const authorization = 'Bearer ' + (await refreshed.json()).data.accessToken
  expect(denied.request().method()).toBe('GET')
  expect(refreshed.status()).toBe(200)
  expect(authorization !== originalAuthorization).toBe(true)
  expect(await replayed.request().headerValue('authorization') === authorization).toBe(true)
  expect(await failedMe.request().headerValue('authorization') === authorization).toBe(true)

  const dialog = peer.getByRole('dialog', { name: '正在确认登录身份' })
  await dialog.getByText('身份确认暂时失败', { exact: true }).waitFor()
  const retry = dialog.getByRole('button', { name: '重试' })
  const focusState = () => peer.evaluate(() => {
    const active = document.activeElement
    const modal = document.querySelector('dialog')
    return {
      tag: active?.tagName ?? null,
      text: active?.textContent?.trim() ?? '',
      insideDialog: Boolean(active && modal?.contains(active)),
      visible: Boolean(active instanceof HTMLElement && active.getClientRects().length &&
        getComputedStyle(active).visibility !== 'hidden'),
    }
  })
  const retryFocused = () => retry.evaluate(button => document.activeElement === button)
  const initialFocus = await focusState()
  evidence('same-identity-keyboard-focus-start', {
    server: actor.server,
    owner: actor.id,
    initialFocus,
  })
  const blocked = {
    input: await input.isVisible(),
    testConnection: await peer.getByRole('button', { name: '测试连接' }).isVisible(),
    save: await peer.getByRole('button', { name: '保存并重新登录' }).isVisible(),
    drawerReceivesPointer: await drawerReceivesPointer(),
    effective: await readBase(),
  }
  const wrappedByHiddenOrInert = await input.evaluate(element => {
    let node: Element | null = element
    while (node) {
      if ((node instanceof HTMLElement && node.inert) || node.getAttribute('aria-hidden') === 'true') return true
      node = node.parentElement
    }
    return false
  })
  expect(blocked).toEqual({
    input: false,
    testConnection: false,
    save: false,
    drawerReceivesPointer: false,
    effective,
  })
  expect(wrappedByHiddenOrInert).toBe(true)

  await peer.keyboard.press('Tab')
  await expect.poll(retryFocused).toBe(true)
  const tabFocus = await focusState()
  expect(tabFocus).toMatchObject({ text: '重试', insideDialog: true, visible: true })

  await peer.keyboard.press('Shift+Tab')
  await expect.poll(retryFocused).toBe(true)
  const shiftTabFocus = await focusState()
  expect(shiftTabFocus).toMatchObject({ text: '重试', insideDialog: true, visible: true })

  const backgroundFocusBlocked = await closeDrawer.evaluate(button => {
    button.focus()
    return document.activeElement !== button
  })
  expect(backgroundFocusBlocked).toBe(true)

  // Keep the keyboard path testable for both activation keys. Enter receives a
  // second transient failure, then Space performs the successful retry.
  await peer.route(actor.server + mePath, async route => {
    await route.fulfill({
      status: 503,
      contentType: 'application/json',
      body: JSON.stringify({ code: 50300, message: 'temporary identity confirmation failure' }),
    })
  }, { times: 1 })
  const enterResponse = peer.waitForResponse(r => r.url() === actor.server + mePath &&
    r.request().method() === 'GET' && r.status() === 503)
  await peer.keyboard.press('Enter')
  const enterRetry = await enterResponse
  expect(await enterRetry.request().headerValue('authorization') === authorization).toBe(true)
  await dialog.getByText('身份确认暂时失败', { exact: true }).waitFor()

  await peer.keyboard.press('Tab')
  await expect.poll(retryFocused).toBe(true)
  const spaceFocus = await focusState()
  const spaceResponse = peer.waitForResponse(r => r.url() === actor.server + mePath &&
    r.request().method() === 'GET' && r.status() === 200)
  await peer.keyboard.press('Space')
  const retriedMe = await spaceResponse
  expect(await retriedMe.request().headerValue('authorization') === authorization).toBe(true)
  await readSettingsActor(retriedMe, actor, authorization)
  await dialog.waitFor({ state: 'hidden' })
  await input.waitFor()

  const after = await input.inputValue()
  const effectiveAfter = await readBase()
  const sameDocument = await peer.evaluate(() => performance.timeOrigin) === documentStart
  evidence('same-identity-keyboard-retry', {
    server: actor.server,
    owner: actor.id,
    role: actor.role,
    denied: denied.status(),
    refresh: refreshed.status(),
    replay: replayed.status(),
    firstMe: failedMe.status(),
    enterRetry: enterRetry.status(),
    spaceRetry: retriedMe.status(),
    blocked,
    wrappedByHiddenOrInert,
    backgroundFocusBlocked,
    focus: { initial: initialFocus, tab: tabFocus, shiftTab: shiftTabFocus, beforeSpace: spaceFocus },
    draft,
    before: effective,
    after,
    effectiveAfter,
    sameDocument,
  })
  expect(after).toBe(draft)
  expect(effectiveAfter).toBe(effective)
  expect(sameDocument).toBe(true)
}
