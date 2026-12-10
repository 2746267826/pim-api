import { execFile } from 'node:child_process'
import { existsSync } from 'node:fs'
import { mkdtemp, rm } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'
import { chromium, type Browser, type Page, type Route } from 'playwright'
import { preview, type PreviewServer } from 'vite'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { STORAGE_KEYS } from '@/lib/storage'

const browserPath = [chromium.executablePath(), '/usr/bin/google-chrome'].find(existsSync)
const mePath = '/api/v1/auth/me'
const reminderPath = '/api/v1/calendar/reminders'
const deliveryPath = `${reminderPath}/delivery-log`
const users = {
  a: { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', username: 'a', displayName: 'L06 甲', role: 'user' },
  b: { id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', username: 'b', displayName: 'L06 乙', role: 'user' },
} as const
const credentials = { a: 'l06-fixture-a', b: 'l06-fixture-b', renewal: 'l06-fixture-a-renewed' } as const
type Account = keyof typeof users
type Session = keyof typeof credentials
type SharedStorageGate = {
  hold: boolean
  release: () => { count: number; errors: string[] }
}
type SharedRecorder = {
  record: () => void
  snapshot: () => {
    now: { a: boolean; late: boolean; actions: string[] }
  }
}
const titles = { a: 'L06 甲的忽略项', b: 'L06 乙的忽略项', late: 'L06 甲的迟到项' }
const deliveryLabels = { a: 'L06 甲的发送渠道', b: 'L06 乙的发送渠道' }

function reminder(account: Account, title: string) {
  return {
    id: `${users[account].id.slice(0, -1)}1`,
    relatedObjectType: 'task',
    relatedObjectId: '11111111-1111-4111-8111-111111111111',
    title,
    body: `${title}正文`,
    triggerReason: '',
    riskLevel: 'L1LowRiskAction',
    channels: ['AndroidNotification'],
    doNotDisturbStart: null,
    doNotDisturbEnd: null,
    scheduledAt: '2026-12-10T03:36:55.000Z',
    status: 'Dismissed',
    isMissed: false,
  }
}

function delayResponse() {
  let release!: () => void
  const pending = new Promise<void>(resolve => { release = resolve })
  return { pending, release }
}

async function fixture(browser: Browser, origin: string) {
  const context = await browser.newContext({
    baseURL: origin,
    serviceWorkers: 'block',
    viewport: { width: 1440, height: 900 },
    reducedMotion: 'reduce',
  })
  const retained = await context.newPage()
  const peer = await context.newPage()
  const reads: { tab: 'retained' | 'peer'; path: string; session: Session | undefined }[] = []
  let holdMe: Session | undefined
  let holdBList = false
  let holdBDelivery = false
  let lateA = false
  let renewA = false
  let failRenewalMe = 0
  let renewalMe503Served = 0
  const me = delayResponse()
  const renewalFailure = delayResponse()
  const bList = delayResponse()
  const bDelivery = delayResponse()
  const ok = (route: Route, data: unknown) => route.fulfill({ json: { code: 0, data } })

  await context.route('**/*', async route => {
    const request = route.request()
    const url = new URL(request.url())
    if (url.origin !== origin) return route.abort()
    if (!url.pathname.startsWith('/api/')) return route.continue()
    const tab = request.frame().page() === retained ? 'retained' : 'peer'
    const session = (Object.keys(credentials) as Session[]).find(
      name => request.headers().authorization === `Bearer ${credentials[name]}`,
    )
    const account = session === 'b' ? 'b' : 'a'
    switch (url.pathname) {
      case '/api/setup/status':
        return ok(route, { needsSetup: false })
      case '/api/version':
        return route.fulfill({ json: { version: 'L06-fixture' } })
      case '/api/v1/auth/login': {
        const { username } = request.postDataJSON() as { username: Account }
        return ok(route, {
          user: users[username],
          accessToken: credentials[username],
          refreshToken: `l06-fixture-refresh-${username}`,
        })
      }
      case '/api/v1/auth/refresh':
        if (tab === 'peer' && renewA) return ok(route, {
          accessToken: credentials.renewal,
          refreshToken: 'l06-fixture-refresh-renewed',
        })
        return route.fulfill({ status: 401, json: { code: 401 } })
      case mePath:
      case reminderPath:
      case deliveryPath:
        if (request.method() !== 'GET') return route.fulfill({ status: 405 })
        if (!session) return route.fulfill({ status: 401, json: { code: 401 } })
        reads.push({ tab, path: url.pathname, session })
        if (url.pathname === mePath) {
          if (tab === 'retained' && session === holdMe) {
            if (holdMe === 'renewal' && failRenewalMe > 0) {
              failRenewalMe -= 1
              await renewalFailure.pending
              await route.fulfill({ status: 503, json: { code: 503, message: 'L06 fixture transient identity failure' } })
              renewalMe503Served += 1
              return
            }
            await me.pending
          }
          return ok(route, users[account])
        }
        if (url.pathname === deliveryPath) {
          if (tab === 'retained' && session === 'b' && holdBDelivery) await bDelivery.pending
          return ok(route, [{
            id: users[account].id,
            channel: deliveryLabels[account],
            status: 'Created',
            createdAt: '2026-12-10T03:36:55.000Z',
          }])
        }
        if (tab === 'peer' && session === 'a' && renewA) {
          return route.fulfill({ status: 401, json: { code: 401 } })
        }
        if (tab === 'retained' && session === 'b' && holdBList) await bList.pending
        return ok(route, [reminder(account, tab === 'retained' && account === 'a' && lateA ? titles.late : titles[account])])
      default:
        return ok(route, [])
    }
  })

  return {
    retained,
    peer,
    reads,
    holdLateA: () => { lateA = true },
    waitOnB: () => { holdMe = 'b'; holdBList = true; holdBDelivery = true },
    renewPeer: () => { holdMe = 'renewal'; renewA = true },
    failNextRenewalMe: () => { failRenewalMe = 1 },
    renewalMe503Served: () => renewalMe503Served,
    me,
    renewalFailure,
    bList,
    bDelivery,
    close: async () => {
      me.release()
      renewalFailure.release()
      bList.release()
      bDelivery.release()
      await context.close()
    },
  }
}

async function login(page: Page, account: Account) {
  await page.getByLabel('用户名或邮箱').fill(users[account].username)
  await page.getByLabel('密码', { exact: true }).fill('l06-fixture-value')
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForURL(url => url.pathname !== '/login')
}

async function dismissed(page: Page) {
  await page.getByRole('button', { name: '已忽略', exact: true }).click()
}

function logout(page: Page) {
  return page.locator('button[title^="退出登录"]:visible').click()
}

const nextPaint = (page: Page) => page.evaluate(() =>
  new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))))

// Buffer a successful A response before delaying its delivery to the app, so
// it can still finish with 200 even when the original request is cancelled.
async function delayLateList(page: Page) {
  return page.evaluateHandle(({ reminderPath, access }) => {
    const original = window.fetch
    let buffered = false
    let delivered = false
    let aborted = false
    let release!: () => void
    const wait = new Promise<void>(resolve => { release = resolve })
    window.fetch = async (input, init) => {
      const response = await original(input, init)
      if (new URL(response.url).pathname !== reminderPath ||
          new Headers(init?.headers).get('Authorization') !== `Bearer ${access}`) return response
      const body = await response.text()
      buffered = true
      await wait
      delivered = true
      aborted = init?.signal?.aborted ?? false
      return new Response(body, { status: response.status, headers: response.headers })
    }
    return {
      state: () => ({ buffered, delivered, aborted }),
      release: () => { window.fetch = original; release() },
    }
  }, { reminderPath, access: credentials.a })
}

async function observeSharedChange(page: Page) {
  return page.evaluateHandle(({ key, oldTitle, lateTitle }) => {
    let delivered = false
    let confirmed = false
    let firstEventAt: number | null = null
    let confirmedAt: number | null = null
    const frames: { at: number; a: boolean; late: boolean; actions: string[] }[] = []
    const visible = (element: Element) =>
      element.getClientRects().length > 0 && getComputedStyle(element).visibility === 'visible' && !element.closest('[inert]')
    function sample() {
      const visibleText = Array.from(document.querySelectorAll('main span, main p, main button'))
        .filter(visible).map(element => element.textContent?.trim())
      return {
        a: visibleText.includes(oldTitle) || visibleText.includes(`${oldTitle}正文`),
        late: visibleText.includes(lateTitle) || visibleText.includes(`${lateTitle}正文`),
        actions: ['恢复', '稍后提醒', '忽略'].filter(label => visibleText.includes(label)),
      }
    }
    function record() {
      if (!delivered || confirmed) return
      frames.push({ at: performance.now(), ...sample() })
    }
    const onStorage = (event: StorageEvent) => {
      if (!event.isTrusted || event.key !== key) return
      delivered = true
      if (firstEventAt === null) firstEventAt = performance.now()
    }
    window.addEventListener('storage', onStorage)
    let frame: number
    function paint() {
      record()
      frame = requestAnimationFrame(paint)
    }
    frame = requestAnimationFrame(paint)
    const recorder = {
      snapshot: () => ({ delivered, firstEventAt, confirmedAt, frames, now: sample() }),
      record,
      markConfirmed: () => {
        confirmedAt = performance.now()
        confirmed = true
      },
      stop: () => { cancelAnimationFrame(frame); window.removeEventListener('storage', onStorage) },
    }
    ;(window as Window & { __l06SharedRecorder?: typeof recorder }).__l06SharedRecorder = recorder
    return recorder
  }, { key: STORAGE_KEYS.accessToken, oldTitle: titles.a, lateTitle: titles.late })
}

// Hold the browser's storage notifications until the peer has finished writing
// the replacement credential pair. Replaying the native events afterwards
// models a background tab that only processes its queued notification late.
async function queueSharedStorage(page: Page) {
  await page.addInitScript(() => {
    const nativeAdd = EventTarget.prototype.addEventListener
    const queued: { event: Event; listener: EventListenerOrEventListenerObject }[] = []
    const gate = {
      hold: false,
      release: () => {
        gate.hold = false
        const pending = queued.splice(0)
        const errors: string[] = []
        for (const { event, listener } of pending) {
          try {
            if (typeof listener === 'function') listener.call(window, event)
            else listener.handleEvent(event)
          } catch (error) {
            errors.push(error instanceof Error ? error.message : String(error))
          }
        }
        return { count: pending.length, errors }
      },
    }
    ;(window as Window & { __l06SharedStorage?: typeof gate }).__l06SharedStorage = gate
    EventTarget.prototype.addEventListener = function (
      this: EventTarget,
      type: string,
      listener: EventListenerOrEventListenerObject | null,
      options?: boolean | AddEventListenerOptions,
    ) {
      if (type !== 'storage' || listener === null) {
        return nativeAdd.call(this, type, listener, options)
      }
      const deliver = (event: Event) => {
        if (gate.hold) {
          queued.push({ event, listener })
          return
        }
        if (typeof listener === 'function') listener.call(this, event)
        else listener.handleEvent(event)
      }
      return nativeAdd.call(this, type, deliver, options)
    } as typeof EventTarget.prototype.addEventListener
  })
}

describe.skipIf(!browserPath && !process.env.CI)('L06 跨标签提醒会话 Chromium', () => {
  let outDir: string | undefined
  let server: PreviewServer | undefined
  let browser: Browser
  let origin: string

  beforeAll(async () => {
    if (!browserPath) throw new Error('Chromium is required for the cross-tab reminder checks in CI')
    outDir = await mkdtemp(join(tmpdir(), 'l06-reminders-browser-'))
    const root = fileURLToPath(new URL('../../../../', import.meta.url))
    const vite = createRequire(import.meta.url).resolve('vite/package.json')
    await promisify(execFile)(process.execPath, [
      join(dirname(vite), 'bin/vite.js'), 'build', '--mode', 'production',
      '--outDir', outDir, '--logLevel', 'error',
    ], { cwd: root, env: { ...process.env, NODE_ENV: 'production' } })
    server = await preview({ root, build: { outDir }, logLevel: 'error',
      preview: { host: '127.0.0.1', port: 0 } })
    origin = new URL(server.resolvedUrls!.local[0]!).origin
    browser = await chromium.launch({ executablePath: browserPath })
  }, 120_000)

  afterAll(async () => {
    await browser?.close()
    await server?.close()
    if (outDir) await rm(outDir, { recursive: true, force: true })
  })

  it('hides A on a native shared change, confirms B before GET, and drops A’s late 200', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await retained.clock.install()
      await retained.goto('/reminders')
      await login(retained, 'a')
      await dismissed(retained)
      await retained.getByText(titles.a, { exact: true }).waitFor()
      await retained.getByRole('radio', { name: '发送历史' }).click()
      await retained.getByText(deliveryLabels.a, { exact: true }).waitFor()
      await retained.getByRole('radio', { name: '待提醒' }).click()
      await retained.getByRole('button', { name: '恢复', exact: true }).waitFor()
      const retainedDocument = await retained.evaluate(() => performance.timeOrigin)

      await peer.goto('/reminders')
      await peer.getByRole('heading', { name: '提醒', exact: true }).waitFor()
      const peerDocument = await peer.evaluate(() => performance.timeOrigin)

      await retained.bringToFront()
      app.holdLateA()
      const late = await delayLateList(retained)
      await retained.clock.fastForward(31 * 60_000)
      await expect.poll(() => late.evaluate(gate => gate.state().buffered), { timeout: 8000 }).toBe(true)
      const recorder = await observeSharedChange(retained)
      app.waitOnB()
      await logout(peer)
      await login(peer, 'b')
      await retained.bringToFront()
      await expect.poll(() => recorder.evaluate(rec => rec.snapshot().delivered && rec.snapshot().frames.length > 0),
        { timeout: 8000 }).toBe(true)
      await nextPaint(retained)
      const pending = await recorder.evaluate(rec => rec.snapshot())
      console.info('L06 shared change before confirmation', JSON.stringify({ ...pending.now, frames: pending.frames.length,
        oldHistoryPainted: pending.frames.some(frame => frame.a), reads: reads.filter(read => read.tab === 'retained') }))
      expect.soft(pending.now).toEqual({ a: false, late: false, actions: [] })
      expect.soft(pending.frames.every(frame => !frame.a && !frame.late && frame.actions.length === 0)).toBe(true)
      const bReads = () => reads.filter(read => read.tab === 'retained' && read.session === 'b').map(read => read.path)
      await expect.poll(bReads, { timeout: 8000 }).toEqual([mePath])

      app.me.release()
      await expect.poll(bReads, { timeout: 8000 }).toEqual([mePath, reminderPath])
      await dismissed(retained)
      await nextPaint(retained)
      const waitingForList = await recorder.evaluate(rec => rec.snapshot().now)
      expect(waitingForList).toEqual({ a: false, late: false, actions: [] })
      app.bList.release()
      await retained.getByText(titles.b, { exact: true }).waitFor()
      await late.evaluate(gate => gate.release())
      await expect.poll(() => late.evaluate(gate => gate.state().delivered)).toBe(true)
      await nextPaint(retained)
      const complete = await recorder.evaluate(rec => rec.snapshot())
      expect(complete.frames.every(frame => !frame.a && !frame.late)).toBe(true)
      expect(await retained.getByText(titles.b, { exact: true }).isVisible()).toBe(true)
      const lateState = await late.evaluate(gate => gate.state())
      expect(lateState.aborted).toBe(true)
      await recorder.evaluate(rec => rec.stop())
      await late.dispose()

      await retained.getByRole('radio', { name: '发送历史' }).click()
      await expect.poll(bReads, { timeout: 8000 }).toEqual([mePath, reminderPath, deliveryPath])
      expect(await retained.getByText(deliveryLabels.a, { exact: true }).isVisible()).toBe(false)
      app.bDelivery.release()
      await retained.getByText(deliveryLabels.b, { exact: true }).waitFor()
      expect(await retained.evaluate(() => performance.timeOrigin)).toBe(retainedDocument)
      expect(await peer.evaluate(() => performance.timeOrigin)).toBe(peerDocument)
      console.info('L06 shared session readback', JSON.stringify({ bReads: bReads(), lateState, delivery: deliveryLabels.b,
        firstList: waitingForList, noOldHistoryInFrames: complete.frames.length, sameDocuments: true }))
    } finally {
      await app.close()
    }
  }, 75_000)

  it('covers the live draft during a peer renewal and restores it when A is confirmed', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await retained.goto('/settings/server')
      await login(retained, 'a')
      const address = retained.getByLabel('API 地址', { exact: true })
      const draft = 'https://unsaved-l06.invalid'
      await address.fill(draft)
      const document = await retained.evaluate(() => performance.timeOrigin)
      await peer.goto('/settings/server')
      await peer.getByLabel('API 地址', { exact: true }).waitFor()
      app.renewPeer()
      await peer.locator('nav a[href="/reminders"]:visible').click()
      await expect.poll(() => reads.some(read => read.tab === 'peer' && read.session === 'renewal' && read.path === reminderPath),
        { timeout: 8000 }).toBe(true)
      const confirmation = retained.getByRole('dialog', { name: '正在确认登录身份' })
      await expect.poll(() => reads.some(read => read.tab === 'retained' && read.session === 'renewal' && read.path === mePath),
        { timeout: 8000 }).toBe(true)
      await confirmation.waitFor()
      expect(await address.isVisible()).toBe(false)
      await retained.keyboard.press('Escape')
      expect(await confirmation.isVisible()).toBe(true)
      app.me.release()
      await address.waitFor()
      expect(await address.inputValue()).toBe(draft)
      expect(await retained.evaluate(() => performance.timeOrigin)).toBe(document)
      expect(await retained.evaluate(key => localStorage.getItem(key), STORAGE_KEYS.apiBase)).toBeNull()
      console.info('L06 same identity renewal', JSON.stringify({ draftPreserved: true, overlayBlockedEscape: true,
        confirmedWithRenewedSession: true, sameDocument: true }))
    } finally {
      await app.close()
    }
  }, 55_000)

  it('hides A when a queued shared change arrives after B credentials are written', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await queueSharedStorage(retained)
      await retained.goto('/reminders')
      await login(retained, 'a')
      await dismissed(retained)
      await retained.getByText(titles.a, { exact: true }).waitFor()
      await retained.getByRole('radio', { name: '发送历史' }).click()
      await retained.getByText(deliveryLabels.a, { exact: true }).waitFor()
      await retained.getByRole('radio', { name: '待提醒' }).click()
      await retained.getByRole('button', { name: '恢复', exact: true }).waitFor()

      await peer.goto('/reminders')
      await peer.getByRole('heading', { name: '提醒', exact: true }).waitFor()
      const recorder = await observeSharedChange(retained)
      await retained.bringToFront()
      await retained.evaluate(() => {
        const gate = (window as Window & { __l06SharedStorage?: SharedStorageGate }).__l06SharedStorage
        if (!gate) throw new Error('shared storage gate is unavailable')
        gate.hold = true
      })
      app.waitOnB()
      await logout(peer)
      await login(peer, 'b')
      const written = await peer.evaluate(keys => ({
        access: localStorage.getItem(keys.access),
        refresh: localStorage.getItem(keys.refresh),
      }), { access: STORAGE_KEYS.accessToken, refresh: STORAGE_KEYS.refreshToken })
      expect(written).toEqual({ access: credentials.b, refresh: 'l06-fixture-refresh-b' })
      const before = await recorder.evaluate(rec => rec.snapshot())
      expect(before.delivered).toBe(false)
      expect(before.now.a).toBe(true)
      expect(before.now.actions).toContain('恢复')

      const released = await retained.evaluate(() => {
        const gate = (window as Window & { __l06SharedStorage?: SharedStorageGate }).__l06SharedStorage
        if (!gate) throw new Error('shared storage gate is unavailable')
        const result = gate.release()
        const recorder = (window as Window & { __l06SharedRecorder?: SharedRecorder }).__l06SharedRecorder
        recorder?.record()
        return { ...result, sample: recorder?.snapshot().now }
      })
      expect(released.count).toBeGreaterThan(0)
      expect(released.errors).toEqual([])
      await nextPaint(retained)
      const pending = await recorder.evaluate(rec => rec.snapshot())
      const bReads = () => reads.filter(read => read.tab === 'retained' && read.session === 'b').map(read => read.path)
      await expect.poll(bReads, { timeout: 8000 }).toEqual([mePath])
      console.info('L06 queued shared change', JSON.stringify({
        queued: released.count,
        sampleAtDelivery: released.sample,
        frames: pending.frames.length,
        firstEventAt: pending.firstEventAt,
        dirtyFrames: pending.frames.filter(frame => frame.a || frame.late || frame.actions.length > 0).length,
        bReads: bReads(),
      }))
      expect.soft(released.sample).toEqual({ a: false, late: false, actions: [] })
      expect.soft(pending.frames.length).toBeGreaterThan(0)
      expect.soft(pending.frames.every(frame => !frame.a && !frame.late && frame.actions.length === 0)).toBe(true)

      app.me.release()
      await expect.poll(bReads, { timeout: 8000 }).toEqual([mePath, reminderPath])
      await retained.getByRole('dialog', { name: '正在确认登录身份' }).waitFor({ state: 'hidden' })
      await dismissed(retained)
      await recorder.evaluate(rec => rec.markConfirmed())
      app.bList.release()
      await retained.getByText(titles.b, { exact: true }).waitFor()
      await nextPaint(retained)
      expect(await retained.getByText(titles.b, { exact: true }).isVisible()).toBe(true)
      expect(await retained.getByText(titles.a, { exact: true }).isVisible()).toBe(false)
      await recorder.evaluate(rec => rec.stop())
    } finally {
      await app.close()
    }
  }, 75_000)

  it('keeps the server settings draft covered through a 503 retry and same-identity confirmation', async () => {
    const app = await fixture(browser, origin)
    const { retained, peer, reads } = app
    try {
      await retained.goto('/settings/server')
      await login(retained, 'a')
      const address = retained.getByLabel('API 地址', { exact: true })
      const draft = 'https://unsaved-l06.invalid'
      expect(await retained.evaluate(key => localStorage.getItem(key), STORAGE_KEYS.apiBase)).toBeNull()
      await address.fill(draft)
      const document = await retained.evaluate(() => performance.timeOrigin)

      await peer.goto('/settings/server')
      await peer.getByLabel('API 地址', { exact: true }).waitFor()
      app.failNextRenewalMe()
      app.renewPeer()
      await peer.locator('nav a[href="/reminders"]:visible').click()

      const renewalReads = () =>
        reads.filter(read => read.tab === 'retained' && read.session === 'renewal' && read.path === mePath)
      await expect.poll(() => renewalReads().length, { timeout: 8000 }).toBe(1)
      const confirmation = retained.getByRole('dialog', { name: '正在确认登录身份' })
      await confirmation.waitFor()
      expect(await address.isVisible()).toBe(false)
      expect(await address.inputValue()).toBe(draft)

      app.renewalFailure.release()
      await expect.poll(() => app.renewalMe503Served(), { timeout: 8000 }).toBe(1)
      await nextPaint(retained)
      await retained.waitForTimeout(200)
      const afterFailure = {
        dialog: await confirmation.isVisible(),
        error: await retained.getByText('会话恢复失败', { exact: true }).isVisible().catch(() => false),
        inputAttached: await address.count(),
      }
      const draftAfterFailure = afterFailure.inputAttached > 0 ? await address.inputValue().catch(() => null) : null
      console.info('L06 identity 503 state', JSON.stringify({ ...afterFailure, draftAfterFailure }))
      expect.soft(afterFailure).toEqual({ dialog: true, error: false, inputAttached: 1 })
      expect.soft(draftAfterFailure).toBe(draft)

      const retry = retained.getByRole('button', { name: '重试', exact: true })
      if (await retry.isVisible().catch(() => false)) await retry.click()
      await expect.poll(() => renewalReads().length, { timeout: 8000 }).toBeGreaterThanOrEqual(2)

      await nextPaint(retained)
      const duringRetry = {
        dialog: await confirmation.isVisible(),
        error: await retained.getByText('会话恢复失败', { exact: true }).isVisible().catch(() => false),
        inputAttached: await address.count(),
      }
      const draftDuringRetry = duringRetry.inputAttached > 0 ? await address.inputValue().catch(() => null) : null
      console.info('L06 identity retry state', JSON.stringify({ ...duringRetry, draftDuringRetry }))
      expect.soft(duringRetry).toEqual({ dialog: true, error: false, inputAttached: 1 })
      expect.soft(draftDuringRetry).toBe(draft)

      app.me.release()
      await confirmation.waitFor({ state: 'hidden' })
      await address.waitFor()
      const afterRetry = {
        attempts: renewalReads().length,
        draft: await address.inputValue(),
        effective: await retained.evaluate(key => localStorage.getItem(key), STORAGE_KEYS.apiBase),
        sameDocument: await retained.evaluate(() => performance.timeOrigin) === document,
      }
      console.info('L06 identity retry confirmed', JSON.stringify(afterRetry))
      expect(afterRetry.attempts).toBe(2)
      expect(afterRetry.draft).toBe(draft)
      expect(afterRetry.effective).toBeNull()
      expect(afterRetry.sameDocument).toBe(true)
      expect(await retained.getByText('服务器连接', { exact: true }).isVisible()).toBe(true)
    } finally {
      await app.close()
    }
  }, 75_000)
})
