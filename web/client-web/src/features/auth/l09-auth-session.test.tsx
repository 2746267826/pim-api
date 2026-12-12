// @vitest-environment jsdom
/*
 * L09 Web 会话与账号隔离验收片（合成账号 / 运行时合成令牌）。
 *
 * 该文件只验证 Web 现有会话语义，不连接任何真实 API：
 * - 启动恢复只走 /auth/me，不先登录或续期；
 * - 401 清当前 server 令牌并回登录页；
 * - 503 / 网络失败保留可重试 bootError，不误踢已登录用户；
 * - 两个标签分次写入 access/refresh 时合并成同一完整凭据对再确认；
 * - 切 server 立即遮住旧页、忽略迟到旧 /auth/me、清理旧身份查询缓存；
 * - A/B server 各自登录不同账号后只恢复各自身份；
 * - 登出只清当前绑定的令牌，保留 server、历史和草稿。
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
import { clearTokens, resetRefreshState } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import { STORAGE_KEYS } from '@/lib/storage'
import { AuthProvider, useAuth } from './auth-context'
import { LoginPage } from './pages/login-page'
import { RequireAuth } from '@/app/guards'

type AccountId = 'alpha' | 'beta'
type MeBehavior = 'ok' | '401' | '503' | 'network' | 'hold'
type RefreshBehavior = 'ok' | '401' | '503' | 'network'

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

interface RequestCall {
  server: string
  method: string
  path: string
  account: AccountId | 'anonymous' | 'unknown'
  refreshAccount: AccountId | 'absent' | 'unknown'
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

  private readonly accessTokens = new Map<string, AccountId>()
  private readonly refreshTokens = new Map<string, AccountId>()
  private readonly meBehaviors = new Map<AccountId, MeBehavior[]>()
  private readonly refreshBehaviors = new Map<AccountId, RefreshBehavior[]>()
  private readonly holds: (() => void)[] = []
  private serial = 0

  constructor() {
    for (const account of Object.values(this.accounts)) {
      this.secrets.add(account.password)
    }
  }

  issue(accountId: AccountId): TokenPair {
    const serial = ++this.serial
    const accessToken = runtimeValue(`l09-access-${accountId}-${serial}`)
    const refreshToken = runtimeValue(`l09-refresh-${accountId}-${serial}`)
    this.accessTokens.set(accessToken, accountId)
    this.refreshTokens.set(refreshToken, accountId)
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

  private async handle(url: URL, init?: RequestInit): Promise<Response> {
    const method = init?.method ?? 'GET'
    const header = new Headers(init?.headers).get('authorization')
    const accessToken = header?.startsWith('Bearer ') ? header.slice('Bearer '.length) : undefined
    const accountId = accessToken ? this.accessTokens.get(accessToken) : undefined
    const storedRefresh = localStorage.getItem(refreshKey)
    const refreshAccount = storedRefresh
      ? (this.refreshTokens.get(storedRefresh) ?? 'unknown')
      : 'absent'
    const account = accountId ?? (accessToken ? 'unknown' : 'anonymous')

    if (url.pathname === '/api/v1/auth/login' && method === 'POST') {
      const body = JSON.parse(String(init?.body ?? '{}')) as {
        username?: string
        password?: string
      }
      const matched = Object.values(this.accounts).find(item =>
        item.username === body.username && item.password === body.password)
      if (!matched) {
        this.record({ server: url.origin, method, path: url.pathname, account: 'anonymous', refreshAccount, status: 401 })
        return json(401, { code: 40101, message: '用户名或密码错误' })
      }
      const pair = this.issue(matched.id)
      this.record({ server: url.origin, method, path: url.pathname, account: matched.id, refreshAccount, status: 200 })
      return json(200, envelope({
        user: this.user(matched.id),
        accessToken: pair.accessToken,
        refreshToken: pair.refreshToken,
        expiresAt: '2027-12-13T00:00:00.000Z',
      }))
    }

    if (url.pathname === '/api/v1/auth/me' && method === 'GET') {
      if (!accountId) {
        this.record({ server: url.origin, method, path: url.pathname, account, refreshAccount, status: 401 })
        return json(401, { code: 40100, message: 'unauthorized' })
      }
      const behavior = this.next(this.meBehaviors, accountId)
      if (behavior === '401') {
        this.record({ server: url.origin, method, path: url.pathname, account, refreshAccount, status: 401 })
        return json(401, { code: 40100, message: 'unauthorized' })
      }
      if (behavior === '503') {
        this.record({ server: url.origin, method, path: url.pathname, account, refreshAccount, status: 503 })
        return json(503, { code: 50300, message: 'temporary unavailable' })
      }
      if (behavior === 'network') {
        this.record({ server: url.origin, method, path: url.pathname, account, refreshAccount, status: 0 })
        throw new TypeError('synthetic network failure')
      }
      if (behavior === 'hold') {
        await new Promise<void>((resolve) => { this.holds.push(resolve) })
      }
      this.record({ server: url.origin, method, path: url.pathname, account, refreshAccount, status: 200 })
      return json(200, envelope(this.user(accountId)))
    }

    if (url.pathname === '/api/v1/auth/refresh' && method === 'POST') {
      const body = JSON.parse(String(init?.body ?? '{}')) as { refreshToken?: string }
      const refreshAccountId = body.refreshToken ? this.refreshTokens.get(body.refreshToken) : undefined
      if (!refreshAccountId) {
        this.record({
          server: url.origin,
          method,
          path: url.pathname,
          account: 'unknown',
          refreshAccount,
          status: 401,
        })
        return json(401, { code: 40100, message: 'unauthorized' })
      }
      const behavior = this.next(this.refreshBehaviors, refreshAccountId)
      if (behavior === '401') {
        this.record({
          server: url.origin,
          method,
          path: url.pathname,
          account: refreshAccountId,
          refreshAccount,
          status: 401,
        })
        return json(401, { code: 40100, message: 'unauthorized' })
      }
      if (behavior === '503') {
        this.record({
          server: url.origin,
          method,
          path: url.pathname,
          account: refreshAccountId,
          refreshAccount,
          status: 503,
        })
        return json(503, { code: 50300, message: 'temporary unavailable' })
      }
      if (behavior === 'network') {
        this.record({
          server: url.origin,
          method,
          path: url.pathname,
          account: refreshAccountId,
          refreshAccount,
          status: 0,
        })
        throw new TypeError('synthetic network failure')
      }
      const pair = this.issue(refreshAccountId)
      this.record({
        server: url.origin,
        method,
        path: url.pathname,
        account: refreshAccountId,
        refreshAccount,
        status: 200,
      })
      return json(200, envelope({
        accessToken: pair.accessToken,
        refreshToken: pair.refreshToken,
      }))
    }

    this.record({ server: url.origin, method, path: url.pathname, account, refreshAccount, status: 404 })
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
  const pair = fixture.issue(accountId)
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
    expect(meCalls[0]).toMatchObject({ server: serverA, account: 'alpha', status: 200 })
    expect(fixture.calls.some(call =>
      call.path === '/api/v1/auth/login' || call.path === '/api/v1/auth/refresh')).toBe(false)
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
      call.path === '/api/v1/auth/refresh' && call.refreshAccount === 'alpha')).toBe(true)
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

    await userEvent.click(screen.getByRole('button', { name: '重试' }))
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    expect(fixture.calls.filter(call => call.path === '/api/v1/auth/me')).toHaveLength(2)
  })

  it('L09_SplitCredentialWrites_CoalesceIntoOneCompletePair', async () => {
    const fixture = new L09Fixture()
    const first = seedSession(fixture, serverA, 'alpha')
    vi.stubGlobal('fetch', fixture.fetch)

    renderApp()
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()

    const second = fixture.issue('beta')
    const before = fixture.calls.length
    await act(async () => {
      const refreshWritten = new Promise<void>((resolve) => {
        setTimeout(() => {
          localStorage.setItem(refreshKey, second.refreshToken)
          dispatchStorage(refreshKey, second.refreshToken, first.refreshToken)
          resolve()
        }, 5)
      })
      localStorage.setItem(accessKey, second.accessToken)
      dispatchStorage(accessKey, second.accessToken, first.accessToken)
      await refreshWritten
    })

    expect(await screen.findByText('L09 合成乙')).toBeTruthy()
    const meCalls = fixture.calls.slice(before).filter(call => call.path === '/api/v1/auth/me')
    expect(meCalls).toHaveLength(1)
    expect(meCalls[0]).toMatchObject({ account: 'beta', refreshAccount: 'beta', status: 200 })
    expect(fixture.matchesStoredPair(second)).toBe(true)
  })

  it('L09_ServerSwitch_MasksOldPageDropsLateMeAndClearsOldCache', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    vi.stubGlobal('fetch', fixture.fetch)
    const client = renderApp()
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    client.setQueryData(['l09-old-account'], { owner: 'alpha' })

    const rotated = fixture.issue('alpha')
    fixture.setMeBehavior('alpha', ['hold'])
    await act(async () => {
      localStorage.setItem(accessKey, rotated.accessToken)
      dispatchStorage(accessKey, rotated.accessToken, null)
      localStorage.setItem(refreshKey, rotated.refreshToken)
      dispatchStorage(refreshKey, rotated.refreshToken, null)
    })
    await waitFor(() => expect(fixture.pendingHolds()).toBe(1))

    expect(screen.getByTestId('identity').closest('[aria-hidden="true"]')).not.toBeNull()

    await act(async () => {
      setApiBase(serverB)
      clearTokens()
    })

    await screen.findByRole('heading', { name: '登录 PIM' })
    expect(screen.queryByTestId('identity')).toBeNull()
    await act(async () => {
      fixture.releaseHolds()
      await new Promise(resolve => setTimeout(resolve, 0))
    })
    expect(screen.queryByText('L09 合成甲')).toBeNull()
    expect(loginHeading()).not.toBeNull()
    expect(fixture.calls.filter(call => call.server === serverB)).toHaveLength(0)

    await signIn(fixture.accounts.beta)
    expect(await screen.findByText('L09 合成乙')).toBeTruthy()
    expect(client.getQueryCache().getAll()).toHaveLength(0)
    expect(fixture.calls.some(call =>
      call.server === serverB && call.account === 'unknown')).toBe(false)
    expect(fixture.calls.some(call =>
      call.server === serverB && call.account === 'alpha')).toBe(false)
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

    await act(async () => {
      setApiBase(serverA)
      clearTokens()
    })
    await screen.findByRole('heading', { name: '登录 PIM' })
    await signIn(fixture.accounts.alpha)
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    expect(screen.queryByText('L09 合成乙')).toBeNull()

    expect(fixture.calls.some(call =>
      call.server === serverB && call.account === 'alpha')).toBe(false)
    expect(fixture.calls.some(call =>
      call.server === serverA && call.account === 'beta')).toBe(false)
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
  })

  it('L09_Redaction_NoSyntheticSecretInConsoleDomOrDiagnostics', async () => {
    const fixture = new L09Fixture()
    seedSession(fixture, serverA, 'alpha')
    vi.stubGlobal('fetch', fixture.fetch)
    const consoleLines: string[] = []
    const methods = ['log', 'info', 'warn', 'error', 'debug'] as const
    const spies = methods.map(method =>
      vi.spyOn(console, method).mockImplementation((...args: unknown[]) => {
        consoleLines.push(args.map(value =>
          typeof value === 'string' ? value : String(value)).join(' '))
      }))

    renderApp()
    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
    await act(async () => {
      setApiBase(serverB)
      clearTokens()
    })
    await screen.findByRole('heading', { name: '登录 PIM' })
    await signIn(fixture.accounts.beta)
    expect(await screen.findByText('L09 合成乙')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: 'probe-logout' }))
    await screen.findByRole('heading', { name: '登录 PIM' })

    for (const spy of spies) spy.mockRestore()
    const diagnostic = localStorage.getItem(STORAGE_KEYS.clientDiagnosticLog) ?? ''
    expect(containsSecret(consoleLines.join('\n'), fixture)).toBe(false)
    expect(containsSecret(document.body.innerHTML, fixture)).toBe(false)
    expect(containsSecret(diagnostic, fixture)).toBe(false)
  })
})
