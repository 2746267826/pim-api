import type { Page, Response } from 'playwright'
import { expect } from 'vitest'

export type SettingsActor = { id: string; username: string; role: string; server: string }
type BinItem = { id: string; title: string }
const binPath = '/api/v1/calendar/recycle-bin'
const mePath = '/api/v1/auth/me'

function evidence(step: string, fields: Record<string, unknown>) {
  console.info('N03 evidence ' + JSON.stringify({ step, ...fields }))
}

// Delay delivery only after the actual service has responded. Playwright still sees
// the original HTTP response; the browser uses its own credentials and response body.
async function holdGet(page: Page, server: string, path: typeof binPath | typeof mePath, type?: string) {
  if (new URL(server).hostname !== '127.0.0.1') throw new Error('Expected the disposable settings Test server')
  const gate = await page.evaluateHandle(({ server, path, type }) => {
    const original = window.fetch
    let release!: () => void
    const wait = new Promise<void>(resolve => { release = resolve })
    let held = 0
    const wrapped: typeof fetch = async (...args) => {
      const response = await original.apply(window, args)
      const url = new URL(response.url)
      if (response.ok && url.origin === server && url.pathname === path &&
        (!type || url.searchParams.get('type') === type)) {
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
  }, { server, path, type })
  return {
    wait: () => expect.poll(() => gate.evaluate(g => g.count()), { timeout: 10_000 }).toBeGreaterThan(0),
    release: async () => { await gate.evaluate(g => g.release()); await gate.dispose() },
  }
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
      const rows = Array.from(document.querySelectorAll<HTMLElement>('main tbody tr td:nth-child(2)'))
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
  const gate = await holdGet(page, actor.server, binPath, 'all')
  const [response] = await Promise.all([
    page.waitForResponse(r => new URL(r.url()).pathname === binPath && new URL(r.url()).searchParams.get('type') === 'all'),
    page.getByRole('main').getByRole('link', { name: /日历与任务回收站/ }).click(),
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
  const gate = await holdGet(page, actor.server, binPath, 'calendar')
  const [response] = await Promise.all([
    page.waitForResponse(r => new URL(r.url()).pathname === binPath && new URL(r.url()).searchParams.get('type') === 'calendar'),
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
