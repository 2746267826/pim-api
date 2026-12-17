// @vitest-environment jsdom
/*
 * L09 Web 会话与账号隔离验收片（合成账号 / 运行时合成令牌）。
 *
 * 该文件只验证 Web 现有会话语义，不连接任何真实 API：
 * - 启动恢复只走 /auth/me，不先登录或续期；
 * - 401 清当前 server 令牌并回登录页；
 * - 503 / 网络失败保留可重试 bootError，不误踢已登录用户；
 * - access 过期而 refresh 仍有效时，续期临时失败必须保留两枚原凭据；
 * - 续期 fetch 必须使用上层取消信号，上层取消后不能继续等待；
 * - 两个标签分次写入 access/refresh 时，完整凭据对到齐后才确认身份；
 * - 切 server 立即遮住旧页、忽略迟到旧 /auth/me、清理旧身份查询缓存；
 * - A/B server 各自登录不同账号后只恢复各自身份；
 * - 登出只清当前绑定，另一 server 的独立会话仍可读回；
 * - 无凭据冷启动直接进入登录页且不发起 /auth/me。
 *
 * 所有密码与令牌均在运行时生成，只存在于测试进程内存；fixture、断言、
 * console、report 和页面 DOM 均不写原值。
 */
import { randomBytes } from 'node:crypto'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, Route, Routes } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { apiGet, clearTokens, resetRefreshState } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import { STORAGE_KEYS } from '@/lib/storage'
import { AuthProvider, useAuth } from './auth-context'
import { LoginPage } from './pages/login-page'
import { RequireAuth } from '@/app/guards'

type AccountId = 'alpha' | 'beta'
type ServerLabel = 'A' | 'B'
type OriginLabel = ServerLabel | 'unknown' | 'absent'
type MeBehavior = 'ok' | '401' | '503' | 'network' | 'hold'
type RefreshBehavior = 'ok' | '401' | '503' | 'network' | 'hold'

interface Account {
  id: AccountId
  username: string
  displayName: string
  password: string
}

interface TokenPair {
  accessToken: string
  refreshToken: string
}

interface TokenOwner {
  account: AccountId
  server: ServerLabel
}

interface RequestCall {
  server: ServerLabel
  method: string
  path: string
  accessPresent: boolean
  accessServer: OriginLabel
  accessAccount: AccountId | 'unknown' | 'absent'
  refreshPresent: boolean
  refreshServer: OriginLabel
  refreshAccount: AccountId | 'unknown' | 'absent'
  storedRefreshPresent: boolean
  storedRefreshServer: OriginLabel
  storedRefreshAccount: AccountId | 'unknown' | 'absent'
  loginAccount: AccountId | 'absent'
  status: number
}

const serverA = 'https://l09-alpha.example'
const serverB = 'https://l09-beta.example'
const accessKey = STORAGE_KEYS.accessToken
const refreshKey = STORAGE_KEYS.refreshToken
const baseKey = STORAGE_KEYS.apiBase

function runtimeValue(prefix: string) {
  return `${prefix}.${randomBytes(24).toString('base64url')}`
}

function json(status: number, body: unknown) {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'content-type': 'application/json' },
  })
}

function envelope<T>(data: T) {
  return { code: 0, message: 'ok', data, timestamp: '2026-12-13T00:00:00.000Z' }
}

function labelOf(server: string): ServerLabel {
  return server === serverB ? 'B' : 'A'
}

function formatCall(call: RequestCall) {
  return `${call.method} ${call.server}${call.path} access=${call.accessServer}/${call.accessAccount} ` +
    `refresh=${call.refreshServer}/${call.refreshAccount} ` +
    `storedRefresh=${call.storedRefreshServer}/${call.storedRefreshAccount} ` +
    `login=${call.loginAccount} status=${call.status}`
}

function requestSequence(calls: RequestCall[]) {
  return calls.length === 0 ? '<no requests>' : calls.map(formatCall).join('\n')
}

class L09Fixture {
  readonly accounts: Record<AccountId, Account> = {
    alpha: {
      id: 'alpha',
      username: 'l09-alpha-user',
      displayName: 'L09 合成甲',
      password: runtimeValue('l09-password-alpha'),
    },
    beta: {
      id: 'beta',
      username: 'l09-beta-user',
      displayName: 'L09 合成乙',
      password: runtimeValue('l09-password-beta'),
    },
  }

  readonly calls: RequestCall[] = []
  readonly secrets = new Set<string>()
  readonly signals: { path: string; signal?: AbortSignal }[] = []

  private readonly accessTokens = new Map<string, TokenOwner>()
  private readonly refreshTokens = new Map<string, TokenOwner>()
  private readonly meBehaviors = new Map<AccountId, MeBehavior[]>()
  private readonly refreshBehaviors = new Map<AccountId, RefreshBehavior[]>()
  private readonly holds: (() => void)[] = []
  private serial = 0

  constructor() {
    for (const account of Object.values(this.accounts)) {
      this.secrets.add(account.password)
    }
  }

  issue(accountId: AccountId, server: ServerLabel): TokenPair {
    const serial = ++this.serial
    const accessToken = runtimeValue(`l09-access-${accountId}-${serial}`)
    const refreshToken = runtimeValue(`l09-refresh-${accountId}-${serial}`)
    this.accessTokens.set(accessToken, { account: accountId, server })
    this.refreshTokens.set(refreshToken, { account: accountId, server })
    this.secrets.add(accessToken)
    this.secrets.add(refreshToken)
    return { accessToken, refreshToken }
  }

  setMeBehavior(accountId: AccountId, behaviors: MeBehavior[]) {
    this.meBehaviors.set(accountId, [...behaviors])
  }

  setRefreshBehavior(accountId: AccountId, behaviors: RefreshBehavior[]) {
    this.refreshBehaviors.set(accountId, [...behaviors])
  }

  pendingHolds() {
    return this.holds.length
  }

  releaseHolds() {
    const pending = this.holds.splice(0)
    for (const release of pending) release()
  }

  signalFor(path: string) {
    const matches = this.signals.filter(entry => entry.path === path)
    return matches.at(-1)?.signal
  }

  matchesStoredPair(pair: TokenPair) {
    return localStorage.getItem(accessKey) === pair.accessToken &&
      localStorage.getItem(refreshKey) === pair.refreshToken
  }

  readonly fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const url = input instanceof Request ? input.url : String(input)
    return this.handle(new URL(url, 'https://l09.invalid'), init)
  })

  private next<T extends string>(queue: Map<AccountId, T[]>, accountId: AccountId): T {
    return queue.get(accountId)?.shift() ?? 'ok' as T
  }

  private user(accountId: AccountId) {
    const account = this.accounts[accountId]
    return {
      id: account.id,
      username: account.username,
      displayName: account.displayName,
      role: 'user' as const,
    }
  }

  private record(call: RequestCall) {
    this.calls.push(call)
  }

  private holdUntilReleased(signal?: AbortSignal | null): Promise<void> {
    return new Promise<void>((resolve, reject) => {
      let settled = false
      const cleanup = () => signal?.removeEventListener('abort', onAbort)
      const onAbort = () => {
        if (settled) return
        settled = true
        cleanup()
        reject(new DOMException('synthetic request aborted', 'AbortError'))
      }
      if (signal?.aborted) {
        onAbort()
        return
      }
      signal?.addEventListener('abort', onAbort, { once: true })
      this.holds.push(() => {
        if (settled) return
        settled = true
        cleanup()
        resolve()
      })
    })
  }

  private async handle(url: URL, init?: RequestInit): Promise<Response> {
    const method = init?.method ?? 'GET'
    const target = labelOf(url.origin)
    const authorization = new Headers(init?.headers).get('authorization')
    const accessToken = authorization?.startsWith('Bearer ')
      ? authorization.slice('Bearer '.length)
      : undefined
    const accessOwner = accessToken ? this.accessTokens.get(accessToken) : undefined
    const storedRefresh = localStorage.getItem(refreshKey) ?? undefined
    const storedRefreshOwner = storedRefresh ? this.refreshTokens.get(storedRefresh) : undefined
    const base: Omit<RequestCall, 'status'> = {
      server: target,
      method,
      path: url.pathname,
      accessPresent: Boolean(accessToken),
      accessServer: accessToken ? (accessOwner?.server ?? 'unknown') : 'absent',
      accessAccount: accessToken ? (accessOwner?.account ?? 'unknown') : 'absent',
      refreshPresent: false,
      refreshServer: 'absent',
      refreshAccount: 'absent',
      storedRefreshPresent: Boolean(storedRefresh),
      storedRefreshServer: storedRefresh ? (storedRefreshOwner?.server ?? 'unknown') : 'absent',
      storedRefreshAccount: storedRefresh ? (storedRefreshOwner?.account ?? 'unknown') : 'absent',
      loginAccount: 'absent',
    }
    this.signals.push({ path: url.pathname, signal: init?.signal ?? undefined })

    if (url.pathname === '/api/v1/auth/login' && method === 'POST') {
      const body = JSON.parse(String(init?.body ?? '{}')) as {
        username?: string
        password?: string
      }
      const matched = Object.values(this.accounts).find(item =>
        item.username === body.username && item.password === body.password)
      if (!matched) {
        this.record({ ...base, status: 401 })
        return json(401, { code: 40101, message: '用户名或密码错误' })
      }
      const pair = this.issue(matched.id, target)
      this.record({ ...base, loginAccount: matched.id, status: 200 })
      return json(200, envelope({
        user: this.user(matched.id),
        accessToken: pair.accessToken,
        refreshToken: pair.refreshToken,
        expiresAt: '2027-12-13T00:00:00.000Z',
      }))
    }

    if (url.pathname === '/api/v1/auth/me' && method === 'GET') {
      if (!accessOwner) {
        this.record({ ...base, status: 401 })
        return json(401, { code: 40100, message: 'unauthorized' })
      }
      const accountId = accessOwner.account
      const behavior = this.next(this.meBehaviors, accountId)
      if (behavior === '401') {
        this.record({ ...base, status: 401 })
        return json(401, { code: 40100, message: 'unauthorized' })
      }
      if (behavior === '503') {
        this.record({ ...base, status: 503 })
        return json(503, { code: 50300, message: 'temporary unavailable' })
      }
      if (behavior === 'network') {
        this.record({ ...base, status: 0 })
        throw new TypeError('synthetic network failure')
      }
      if (behavior === 'hold') {
        const pending = { ...base, status: -1 }
        this.calls.push(pending)
        await new Promise<void>((resolve) => { this.holds.push(resolve) })
        pending.status = 200
        return json(200, envelope(this.user(accountId)))
      }
      this.record({ ...base, status: 200 })
      return json(200, envelope(this.user(accountId)))
    }

    if (url.pathname === '/api/v1/auth/refresh' && method === 'POST') {
      const body = JSON.parse(String(init?.body ?? '{}')) as { refreshToken?: string }
      const refreshToken = typeof body.refreshToken === 'string' ? body.refreshToken : undefined
      const refreshOwner = refreshToken ? this.refreshTokens.get(refreshToken) : undefined
      const refreshBase: Omit<RequestCall, 'status'> = {
        ...base,
        refreshPresent: Boolean(refreshToken),
        refreshServer: refreshToken ? (refreshOwner?.server ?? 'unknown') : 'absent',
        refreshAccount: refreshToken ? (refreshOwner?.account ?? 'unknown') : 'absent',
      }
      if (!refreshOwner) {
        this.record({ ...refreshBase, status: 401 })
        return json(401, { code: 40100, message: 'unauthorized' })
      }
      const behavior = this.next(this.refreshBehaviors, refreshOwner.account)
      if (behavior === '401') {
        this.record({ ...refreshBase, status: 401 })
        return json(401, { code: 40100, message: 'unauthorized' })
      }
      if (behavior === '503') {
        this.record({ ...refreshBase, status: 503 })
        return json(503, { code: 50300, message: 'temporary unavailable' })
      }
      if (behavior === 'network') {
        this.record({ ...refreshBase, status: 0 })
        throw new TypeError('synthetic network failure')
      }
      if (behavior === 'hold') {
        const pending = { ...refreshBase, status: -1 }
        this.calls.push(pending)
        try {
          await this.holdUntilReleased(init?.signal)
        } catch (error) {
          pending.status = 0
          throw error
        }
        const pair = this.issue(refreshOwner.account, target)
        pending.status = 200
        return json(200, envelope({
          accessToken: pair.accessToken,
          refreshToken: pair.refreshToken,
        }))
      }
      const pair = this.issue(refreshOwner.account, target)
      this.record({ ...refreshBase, status: 200 })
      return json(200, envelope({
        accessToken: pair.accessToken,
        refreshToken: pair.refreshToken,
      }))
    }

    this.record({ ...base, status: 404 })
    return json(404, { code: 40400, message: 'not found' })
  }
}

function dispatchStorage(key: string, newValue: string | null, oldValue: string | null) {
  const event = new Event('storage')
  Object.defineProperties(event, {
    key: { value: key },
    newValue: { value: newValue },
    oldValue: { value: oldValue },
    storageArea: { value: window.localStorage },
  })
  window.dispatchEvent(event)
}

function seedSession(fixture: L09Fixture, server: string, accountId: AccountId) {
  const pair = fixture.issue(accountId, labelOf(server))
  localStorage.setItem(baseKey, server)
  localStorage.setItem(accessKey, pair.accessToken)
  localStorage.setItem(refreshKey, pair.refreshToken)
  return pair
}

function SessionProbe() {
  const { user, logout } = useAuth()
  return (
    <div>
      <div data-testid="identity">{user?.displayName ?? 'none'}</div>
      <button type="button" onClick={logout}>probe-logout</button>
    </div>
  )
}

function renderApp(client = new QueryClient({
  defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
})) {
  render(
    <QueryClientProvider client={client}>
      <AuthProvider>
        <MemoryRouter initialEntries={['/protected']}>
          <Routes>
            <Route path="/login" element={<LoginPage />} />
            <Route element={<RequireAuth />}>
              <Route path="/protected" element={<SessionProbe />} />
            </Route>
          </Routes>
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  )
  return client
}

async function signIn(account: Account) {
  const user = userEvent.setup()
  await user.type(await screen.findByLabelText('用户名或邮箱'), account.username)
  await user.type(screen.getByLabelText('密码'), account.password)
  await user.click(screen.getByRole('button', { name: '登录' }))
}

function loginHeading() {
  return screen.queryByRole('heading', { name: '登录 PIM' })
}

function containsSecret(text: string, fixture: L09Fixture) {
  for (const secret of fixture.secrets) {
    if (text.includes(secret)) return true
  }
  return false
}

function pageEvidence() {
  const values = [document.body.innerHTML, document.body.innerText]
  for (const input of document.querySelectorAll('input,textarea,select')) {
    values.push(String((input as HTMLInputElement).value ?? ''))
  }
  const attributes = ['aria-label', 'title', 'placeholder', 'alt', 'data-testid', 'value']
  for (const element of document.querySelectorAll(
    '[aria-label],[title],[placeholder],[alt],[data-testid],[value]',
  )) {
    for (const attribute of attributes) {
      const value = element.getAttribute(attribute)
      if (value) values.push(value)
    }
  }
  return values.join('\n')
}

function expectNoSecretsInDom(fixture: L09Fixture) {
  expect(containsSecret(pageEvidence(), fixture)).toBe(false)
}

function assertNoCrossServerTokens(fixture: L09Fixture, target: ServerLabel) {
  const failures: string[] = []
  for (const call of fixture.calls.filter(item => item.server === target)) {
    if (call.accessServer === 'unknown' || call.accessAccount === 'unknown' ||
        call.refreshServer === 'unknown' || call.refreshAccount === 'unknown' ||
        call.storedRefreshServer === 'unknown' || call.storedRefreshAccount === 'unknown') {
      failures.push(`unknown origin: ${formatCall(call)}`)
      continue
    }
    if (call.accessPresent && call.accessServer !== target) {
      failures.push(`access from ${call.accessServer}: ${formatCall(call)}`)
    }
    if (call.refreshPresent && call.refreshServer !== target) {
      failures.push(`refresh from ${call.refreshServer}: ${formatCall(call)}`)
    }
    if (call.storedRefreshPresent && call.storedRefreshServer !== target) {
      failures.push(`stored refresh from ${call.storedRefreshServer}: ${formatCall(call)}`)
    }
  }
  expect(failures).toEqual([])
}

function serialize(value: unknown, seen = new WeakSet<object>()): string {
  if (typeof value === 'string') return value
  if (value === null) return 'null'
  if (typeof value !== 'object') return String(value)
  if (seen.has(value)) return '[circular]'
  seen.add(value)
  if (Array.isArray(value)) return `[${value.map(item => serialize(item, seen)).join(',')}]`
  if (value instanceof Error) return `${value.name}:${value.message}`
  if (value instanceof Date) return value.toISOString()
  if (value instanceof Map) {
    const entries = [...value].map(([key, item]) =>
      `${serialize(key, seen)}=>${serialize(item, seen)}`).join(',')
    return `Map(${entries})`
  }
  if (value instanceof Set) return `Set(${[...value].map(item => serialize(item, seen)).join(',')})`
  const entries = Object.entries(value as Record<string, unknown>)
    .map(([key, item]) => `${key}:${serialize(item, seen)}`).join(',')
  return `{${entries}}`
}

function trackUnauthorized() {
  let count = 0
  const listener = () => { count += 1 }
  window.addEventListener('pim:unauthorized', listener)
  return {
    get count() { return count },
    dispose: () => window.removeEventListener('pim:unauthorized', listener),
  }
}

beforeAll(() => {
  const proto = HTMLDialogElement.prototype
  proto.showModal = function showModal() { this.open = true }
  proto.close = function close() { this.open = false }
})

beforeEach(() => {
  localStorage.clear()
  clearTokens()
  resetRefreshState()
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
  resetRefreshState()
  localStorage.clear()
})

describe('L09 Web 会话与账号隔离', () => {
  it('L09_ValidSession_StartupOnlyMeRestoresPage', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    vi.stubGlobal('fetch', fixture.fetch)

    renderApp()

    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    expect(loginHeading()).toBeNull()
    const meCalls = fixture.calls.filter(call => call.path === '/api/v1/auth/me')
    expect(meCalls).toHaveLength(1)
    expect(meCalls[0]).toMatchObject({
      server: 'A',
      accessServer: 'A',
      accessAccount: 'alpha',
      storedRefreshServer: 'A',
      storedRefreshAccount: 'alpha',
      status: 200,
    })
    expect(fixture.calls.some(call =>
      call.path === '/api/v1/auth/login' || call.path === '/api/v1/auth/refresh')).toBe(false)
    assertNoCrossServerTokens(fixture, 'A')
    expectNoSecretsInDom(fixture)
  })

  it('L09_401_ClearsCurrentServerTokensAndEntersLogin', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    fixture.setMeBehavior('alpha', ['401'])
    fixture.setRefreshBehavior('alpha', ['401'])
    vi.stubGlobal('fetch', fixture.fetch)

    renderApp()

    await screen.findByRole('heading', { name: '登录 PIM' })
    await waitFor(() => {
      expect(localStorage.getItem(accessKey)).toBeNull()
      expect(localStorage.getItem(refreshKey)).toBeNull()
    })
    expect(localStorage.getItem(baseKey)).toBe(serverA)
    expect(fixture.calls.some(call =>
      call.path === '/api/v1/auth/refresh' && call.refreshServer === 'A' &&
      call.refreshAccount === 'alpha' && call.status === 401)).toBe(true)
    assertNoCrossServerTokens(fixture, 'A')
    expectNoSecretsInDom(fixture)
  })

  it.each([
    ['503', '503'],
    ['network', 'network'],
  ] as const)('L09_Transient%s_KeepsRetryableBootError', async (_label, behavior) => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    fixture.setMeBehavior('alpha', [behavior])
    vi.stubGlobal('fetch', fixture.fetch)

    renderApp()

    await screen.findByText('会话恢复失败')
    expect(loginHeading()).toBeNull()
    expect(Boolean(localStorage.getItem(accessKey))).toBe(true)
    expect(Boolean(localStorage.getItem(refreshKey))).toBe(true)
    expectNoSecretsInDom(fixture)

    await userEvent.click(screen.getByRole('button', { name: '重试' }))
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    expect(fixture.calls.filter(call => call.path === '/api/v1/auth/me')).toHaveLength(2)
    assertNoCrossServerTokens(fixture, 'A')
    expectNoSecretsInDom(fixture)
  })

  it('L09_ExpiredAccess_Refresh503_PreservesPairAndRetryableBootError', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    fixture.setMeBehavior('alpha', ['401', '401'])
    fixture.setRefreshBehavior('alpha', ['503'])
    vi.stubGlobal('fetch', fixture.fetch)
    const unauthorized = trackUnauthorized()
    try {
      renderApp()
      const outcome = await screen.findByText('会话恢复失败')
        .then(() => 'retryable', () => 'not-retryable')
      const snapshot = {
        outcome,
        accessRetained: Boolean(localStorage.getItem(accessKey)),
        refreshRetained: Boolean(localStorage.getItem(refreshKey)),
        unauthorizedCount: unauthorized.count,
        loginVisible: Boolean(loginHeading()),
        calls: fixture.calls.map(formatCall),
      }
      expect(snapshot, requestSequence(fixture.calls)).toMatchObject({
        outcome: 'retryable',
        accessRetained: true,
        refreshRetained: true,
        unauthorizedCount: 0,
        loginVisible: false,
      })
      await userEvent.click(screen.getByRole('button', { name: '重试' }))
      expect(await screen.findByText('L09 合成甲')).toBeTruthy()
      assertNoCrossServerTokens(fixture, 'A')
      expectNoSecretsInDom(fixture)
    } finally {
      unauthorized.dispose()
    }
  })

  it('L09_ExpiredAccess_RefreshNetworkFailure_PreservesPairAndRetryableBootError', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    fixture.setMeBehavior('alpha', ['401', '401'])
    fixture.setRefreshBehavior('alpha', ['network'])
    vi.stubGlobal('fetch', fixture.fetch)
    const unauthorized = trackUnauthorized()
    try {
      renderApp()
      const outcome = await screen.findByText('会话恢复失败')
        .then(() => 'retryable', () => 'not-retryable')
      const snapshot = {
        outcome,
        accessRetained: Boolean(localStorage.getItem(accessKey)),
        refreshRetained: Boolean(localStorage.getItem(refreshKey)),
        unauthorizedCount: unauthorized.count,
        loginVisible: Boolean(loginHeading()),
        calls: fixture.calls.map(formatCall),
      }
      expect(snapshot, requestSequence(fixture.calls)).toMatchObject({
        outcome: 'retryable',
        accessRetained: true,
        refreshRetained: true,
        unauthorizedCount: 0,
        loginVisible: false,
      })
      await userEvent.click(screen.getByRole('button', { name: '重试' }))
      expect(await screen.findByText('L09 合成甲')).toBeTruthy()
      assertNoCrossServerTokens(fixture, 'A')
      expectNoSecretsInDom(fixture)
    } finally {
      unauthorized.dispose()
    }
  })

  it('L09_ExpiredAccess_RefreshTimeout_UsesCallerAbortSignal', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    fixture.setMeBehavior('alpha', ['401'])
    fixture.setRefreshBehavior('alpha', ['hold'])
    vi.stubGlobal('fetch', fixture.fetch)
    const timeoutSignal = AbortSignal.timeout(250)
    const request = apiGet('/api/v1/auth/me', { signal: timeoutSignal })
    const settled = request.then(
      () => 'fulfilled',
      (error: unknown) => `rejected:${error instanceof Error ? error.name : 'Error'}`,
    )
    try {
      await waitFor(() => expect(fixture.pendingHolds()).toBe(1))
      const meSignal = fixture.signalFor('/api/v1/auth/me')
      const refreshSignal = fixture.signalFor('/api/v1/auth/refresh')
      const snapshot = {
        refreshSignalPresent: Boolean(refreshSignal),
        refreshAbortedBefore: refreshSignal?.aborted ?? null,
      }
      const outcome = await Promise.race([
        settled,
        new Promise<string>((resolve) => setTimeout(() => resolve('pending'), 750)),
      ])
      expect({
        ...snapshot,
        outcome,
        meAborted: meSignal?.aborted ?? null,
        refreshAborted: refreshSignal?.aborted ?? null,
        accessRetained: Boolean(localStorage.getItem(accessKey)),
        refreshRetained: Boolean(localStorage.getItem(refreshKey)),
      }, requestSequence(fixture.calls)).toMatchObject({
        refreshSignalPresent: true,
        outcome: 'rejected:AbortError',
        refreshAborted: true,
        accessRetained: true,
        refreshRetained: true,
      })
    } finally {
      fixture.releaseHolds()
      await settled.catch(() => undefined)
    }
  })

  it('L09_SharedRefresh_FirstCallerAbort_PreservesSecondWaiter', async () => {
    const fixture = new L09Fixture()
    const initialPair = seedSession(fixture, serverA, 'alpha')
    fixture.setMeBehavior('alpha', ['401', '401', 'ok'])
    fixture.setRefreshBehavior('alpha', ['hold'])
    vi.stubGlobal('fetch', fixture.fetch)
    const unauthorized = trackUnauthorized()
    const callerA = new AbortController()
    const callerB = new AbortController()

    const settle = (request: Promise<unknown>) => request.then(
      (value) => ({
        outcome: 'fulfilled',
        displayName: (value as { displayName?: string }).displayName ?? null,
      }),
      (error: unknown) => ({
        outcome: `rejected:${error instanceof Error ? error.name : 'Error'}`,
        displayName: error instanceof Error ? error.message : String(error),
      }),
    )
    const requestA = settle(apiGet('/api/v1/auth/me', { signal: callerA.signal }))
    let requestB: ReturnType<typeof settle> | undefined
    try {
      await waitFor(() => expect(fixture.pendingHolds()).toBe(1))
      expect(fixture.calls.filter(call =>
        call.path === '/api/v1/auth/refresh')).toHaveLength(1)

      requestB = settle(apiGet('/api/v1/auth/me', { signal: callerB.signal }))
      await waitFor(() => expect(fixture.calls.filter(call =>
        call.path === '/api/v1/auth/me' && call.status === 401)).toHaveLength(2))
      expect(fixture.calls.filter(call =>
        call.path === '/api/v1/auth/refresh')).toHaveLength(1)

      callerA.abort()
      const a = await requestA
      fixture.releaseHolds()
      const b = await requestB
      const rotatedPairPresent = !fixture.matchesStoredPair(initialPair) &&
        Boolean(localStorage.getItem(accessKey)) &&
        Boolean(localStorage.getItem(refreshKey))
      const replayMe = fixture.calls.filter(call =>
        call.path === '/api/v1/auth/me' && call.status === 200 &&
        call.accessServer === 'A' && call.accessAccount === 'alpha')
      const snapshot = {
        callerA: a.outcome,
        callerB: b.outcome,
        callerBIdentity: b.displayName,
        refreshCalls: fixture.calls.filter(call =>
          call.path === '/api/v1/auth/refresh').length,
        meCalls: fixture.calls.filter(call =>
          call.path === '/api/v1/auth/me').length,
        replayMeCalls: replayMe.length,
        replayStoredRefresh: replayMe[0]?.storedRefreshServer ?? 'absent',
        rotatedPairPresent,
        unauthorizedCount: unauthorized.count,
        requests: fixture.calls.map(formatCall),
      }
      expect(snapshot, requestSequence(fixture.calls)).toMatchObject({
        callerA: 'rejected:AbortError',
        callerB: 'fulfilled',
        callerBIdentity: 'L09 合成甲',
        refreshCalls: 1,
        meCalls: 3,
        replayMeCalls: 1,
        replayStoredRefresh: 'A',
        rotatedPairPresent: true,
        unauthorizedCount: 0,
      })
      assertNoCrossServerTokens(fixture, 'A')
      expectNoSecretsInDom(fixture)
    } finally {
      callerB.abort()
      fixture.releaseHolds()
      await requestA.catch(() => undefined)
      await requestB?.catch(() => undefined)
      unauthorized.dispose()
    }
  })

  it('L09_SplitCredentialWrites_LatchPastCoalescingWindow_NoEarlyConfirmation', async () => {
    const fixture = new L09Fixture()
    const first = seedSession(fixture, serverA, 'alpha')
    vi.stubGlobal('fetch', fixture.fetch)

    renderApp()
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()

    const second = fixture.issue('beta', 'A')
    const marker = fixture.calls.length
    let refreshWritten = false
    const writeRefresh = () => {
      if (refreshWritten) return
      refreshWritten = true
      localStorage.setItem(refreshKey, second.refreshToken)
      dispatchStorage(refreshKey, second.refreshToken, first.refreshToken)
    }
    try {
      localStorage.setItem(accessKey, second.accessToken)
      dispatchStorage(accessKey, second.accessToken, first.accessToken)
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 100))
      })
      const early = fixture.calls.slice(marker).filter(call => call.path === '/api/v1/auth/me')
      expect({
        earlyMeCount: early.length,
        calls: fixture.calls.slice(marker).map(formatCall),
      }, requestSequence(fixture.calls.slice(marker))).toMatchObject({ earlyMeCount: 0 })

      await act(async () => {
        writeRefresh()
        await Promise.resolve()
      })
      expect(await screen.findByText('L09 合成乙')).toBeTruthy()
      const betaMe = fixture.calls.slice(marker).filter(call =>
        call.path === '/api/v1/auth/me' && call.accessAccount === 'beta')
      expect(betaMe).toHaveLength(1)
      expect(betaMe[0]).toMatchObject({
        accessServer: 'A',
        accessAccount: 'beta',
        storedRefreshServer: 'A',
        storedRefreshAccount: 'beta',
        status: 200,
      })
      expect(fixture.matchesStoredPair(second)).toBe(true)
      assertNoCrossServerTokens(fixture, 'A')
      expectNoSecretsInDom(fixture)
    } finally {
      if (!refreshWritten) {
        await act(async () => {
          writeRefresh()
          await Promise.resolve()
        })
        await screen.findByText('L09 合成乙').catch(() => undefined)
      }
    }
  })

  it('L09_ServerSwitch_MasksOldPageDropsLateMeAndClearsOldCache', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    vi.stubGlobal('fetch', fixture.fetch)
    const client = renderApp()
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    client.setQueryData(['l09-old-account'], { owner: 'alpha' })

    const rotated = fixture.issue('alpha', 'A')
    fixture.setMeBehavior('alpha', ['hold'])
    await act(async () => {
      localStorage.setItem(accessKey, rotated.accessToken)
      dispatchStorage(accessKey, rotated.accessToken, null)
      localStorage.setItem(refreshKey, rotated.refreshToken)
      dispatchStorage(refreshKey, rotated.refreshToken, null)
    })
    await waitFor(() => expect(fixture.pendingHolds()).toBe(1))

    expect(screen.getByTestId('identity').closest('[aria-hidden="true"]')).not.toBeNull()
    expectNoSecretsInDom(fixture)

    await act(async () => {
      setApiBase(serverB)
      clearTokens()
    })

    await screen.findByRole('heading', { name: '登录 PIM' })
    expect(screen.queryByTestId('identity')).toBeNull()
    await act(async () => {
      fixture.releaseHolds()
      await new Promise((resolve) => setTimeout(resolve, 0))
    })
    expect(screen.queryByText('L09 合成甲')).toBeNull()
    expect(loginHeading()).not.toBeNull()
    expect(fixture.calls.filter(call => call.server === 'B')).toHaveLength(0)

    await signIn(fixture.accounts.beta)
    expect(await screen.findByText('L09 合成乙')).toBeTruthy()
    expect(client.getQueryCache().getAll()).toHaveLength(0)
    assertNoCrossServerTokens(fixture, 'B')
    expectNoSecretsInDom(fixture)
  })

  it('L09_ABServers_RestoreOnlyTheirOwnIdentity', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    vi.stubGlobal('fetch', fixture.fetch)

    renderApp()
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()

    await act(async () => {
      setApiBase(serverB)
      clearTokens()
    })
    await screen.findByRole('heading', { name: '登录 PIM' })
    await signIn(fixture.accounts.beta)
    expect(await screen.findByText('L09 合成乙')).toBeTruthy()
    expect(screen.queryByText('L09 合成甲')).toBeNull()
    assertNoCrossServerTokens(fixture, 'B')
    expectNoSecretsInDom(fixture)

    await act(async () => {
      setApiBase(serverA)
      clearTokens()
    })
    await screen.findByRole('heading', { name: '登录 PIM' })
    await signIn(fixture.accounts.alpha)
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    expect(screen.queryByText('L09 合成乙')).toBeNull()
    assertNoCrossServerTokens(fixture, 'A')
    expect(fixture.calls.filter(call =>
      call.path === '/api/v1/auth/login' && call.loginAccount === 'beta' && call.server === 'B')).toHaveLength(1)
    expect(fixture.calls.filter(call =>
      call.path === '/api/v1/auth/login' && call.loginAccount === 'alpha' && call.server === 'A')).toHaveLength(1)
    expectNoSecretsInDom(fixture)
  })

  it('L09_Logout_ClearsOnlyCurrentBinding', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    vi.stubGlobal('fetch', fixture.fetch)
    const draftKey = 'pim.nativeNoteDraft.v1.l09-other-server'
    localStorage.setItem(STORAGE_KEYS.apiBaseHistory, JSON.stringify([serverA, serverB]))
    localStorage.setItem(draftKey, 'other-server-draft')

    renderApp()
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: 'probe-logout' }))

    await screen.findByRole('heading', { name: '登录 PIM' })
    expect(localStorage.getItem(accessKey)).toBeNull()
    expect(localStorage.getItem(refreshKey)).toBeNull()
    expect(localStorage.getItem(baseKey)).toBe(serverA)
    expect(localStorage.getItem(STORAGE_KEYS.apiBaseHistory)).toBe(JSON.stringify([serverA, serverB]))
    expect(localStorage.getItem(draftKey)).toBe('other-server-draft')
    expect(fixture.calls.some(call => call.path === '/api/v1/auth/logout')).toBe(false)
    expectNoSecretsInDom(fixture)
  })

  it('L09_Logout_PreservesOtherServerSessionAndRestoresIt', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    const betaPair = fixture.issue('beta', 'B')
    vi.stubGlobal('fetch', fixture.fetch)

    renderApp()
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: 'probe-logout' }))
    await screen.findByRole('heading', { name: '登录 PIM' })
    expect(localStorage.getItem(accessKey)).toBeNull()
    expect(localStorage.getItem(refreshKey)).toBeNull()

    cleanup()
    localStorage.setItem(baseKey, serverB)
    localStorage.setItem(accessKey, betaPair.accessToken)
    localStorage.setItem(refreshKey, betaPair.refreshToken)
    renderApp()
    expect(await screen.findByText('L09 合成乙')).toBeTruthy()
    expect(screen.queryByText('L09 合成甲')).toBeNull()
    assertNoCrossServerTokens(fixture, 'B')
    expectNoSecretsInDom(fixture)
  })

  it('L09_ColdStart_NoCredentialsShowsLoginWithoutMe', async () => {
    const fixture = new L09Fixture()
    localStorage.setItem(baseKey, serverA)
    vi.stubGlobal('fetch', fixture.fetch)

    renderApp()

    await screen.findByRole('heading', { name: '登录 PIM' })
    expect(screen.queryByText('会话恢复失败')).toBeNull()
    expect(fixture.calls.filter(call => call.path === '/api/v1/auth/me')).toHaveLength(0)
    expectNoSecretsInDom(fixture)
  })

  it('L09_Redaction_NoSyntheticSecretInConsoleDomOrDiagnostics', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    vi.stubGlobal('fetch', fixture.fetch)
    const consoleLines: string[] = []
    const methods = ['log', 'info', 'warn', 'error', 'debug'] as const
    const spies = methods.map(method =>
      vi.spyOn(console, method).mockImplementation((...args: unknown[]) => {
        consoleLines.push(args.map(value => serialize(value)).join(' '))
      }))

    renderApp()
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    expectNoSecretsInDom(fixture)
    await act(async () => {
      setApiBase(serverB)
      clearTokens()
    })
    await screen.findByRole('heading', { name: '登录 PIM' })
    expectNoSecretsInDom(fixture)
    await signIn(fixture.accounts.beta)
    expect(await screen.findByText('L09 合成乙')).toBeTruthy()
    expectNoSecretsInDom(fixture)
    await userEvent.click(screen.getByRole('button', { name: 'probe-logout' }))
    await screen.findByRole('heading', { name: '登录 PIM' })
    expectNoSecretsInDom(fixture)

    for (const spy of spies) spy.mockRestore()
    const diagnostic = localStorage.getItem(STORAGE_KEYS.clientDiagnosticLog) ?? ''
    expect(containsSecret(consoleLines.join('\n'), fixture)).toBe(false)
    expect(containsSecret(pageEvidence(), fixture)).toBe(false)
    expect(containsSecret(diagnostic, fixture)).toBe(false)
  })
})
