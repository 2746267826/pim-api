// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { clearTokens } from '@/api/client'
import { AuthProvider, useAuth } from '@/features/auth/auth-context'
import { setApiBase } from '@/lib/apiBase'
import type { ReminderResponse } from '../types'
import { RemindersPage } from './reminders-page'

const remindersPath = '/api/v1/calendar/reminders'
const firstServer = 'http://localhost'
const secondServer = 'https://server-b.synthetic.invalid'
const accounts = {
  a: { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', title: '甲的忽略历史', body: '甲的提醒正文' },
  b: { id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', title: '乙的忽略历史', body: '乙的提醒正文' },
} as const
type Account = keyof typeof accounts

function json(data: unknown) {
  return new Response(JSON.stringify({ code: 0, data }), {
    headers: { 'Content-Type': 'application/json' },
  })
}

function dismissedFor(account: Account): ReminderResponse {
  const { id, title, body } = accounts[account]
  return {
    id: `${id.slice(0, -1)}1`,
    relatedObjectType: 'task',
    relatedObjectId: '22222222-2222-4222-8222-222222222222',
    title,
    body,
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

function deferredResponse() {
  let respond!: (response: Response) => void
  const pending = new Promise<Response>((resolve) => { respond = resolve })
  return { pending, respond }
}

const list = vi.fn<(account: Account, origin: string) => Promise<Response>>()
const requests: { method: string | undefined; account: Account; origin: string; path: string; signal: AbortSignal | null | undefined }[] = []
async function fetchFixture(input: string, init: RequestInit) {
  const { origin, pathname } = new URL(input, firstServer)
  if (pathname === '/api/v1/auth/login' && init.method === 'POST') {
    const { username } = JSON.parse(init.body as string) as { username: Account }
    return json({
      accessToken: `fixture-${username}`,
      refreshToken: `fixture-refresh-${username}`,
      user: { id: accounts[username].id, username, displayName: username, role: 'user' },
    })
  }

  const authorization = new Headers(init.headers).get('Authorization')
  const account = authorization === 'Bearer fixture-a' ? 'a' : authorization === 'Bearer fixture-b' ? 'b' : null
  if (!account) throw new Error('Reminder request is missing its fixture session')
  requests.push({ method: init.method, account, origin, path: pathname, signal: init.signal })
  if (pathname === remindersPath) return list(account, origin)
  if (pathname === `${remindersPath}/delivery-log`) {
    return json([{
      id: accounts[account].id,
      channel: origin === secondServer ? '第二台服务投递' : '第一台服务投递',
      status: 'Created',
      createdAt: '2026-12-10T03:36:55.000Z',
    }])
  }
  throw new Error(`Unexpected fixture request for ${pathname}`)
}

function ReminderEntry() {
  const { login, logout, user } = useAuth()
  if (user) {
    return (
      <>
        <button onClick={logout}>退出登录</button>
        <RemindersPage />
      </>
    )
  }
  return (
    <>
      <button onClick={() => void login('a', 'test-value')}>甲登录</button>
      <button onClick={() => void login('b', 'test-value')}>乙登录</button>
    </>
  )
}

let client: QueryClient

function renderPage() {
  client = new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: 60_000, staleTime: 30_000 },
      mutations: { retry: false },
    },
  })
  return render(
    <QueryClientProvider client={client}>
      <AuthProvider>
        <ReminderEntry />
      </AuthProvider>
    </QueryClientProvider>,
  )
}

async function loginAs(name: '甲' | '乙') {
  await userEvent.click(screen.getByRole('button', { name: `${name}登录` }))
  await screen.findByRole('button', { name: '退出登录' })
}

function openDismissed() {
  fireEvent.click(screen.getByRole('button', { name: '已忽略' }))
}

function listRequests() {
  return requests.filter(({ path }) => path === remindersPath)
}

beforeEach(() => {
  clearTokens()
  setApiBase('')
  requests.length = 0
  list.mockReset()
  list.mockImplementation(async (account) => json([dismissedFor(account)]))
  vi.stubGlobal('fetch', fetchFixture)
})

afterEach(() => {
  cleanup()
  client?.clear()
  clearTokens()
  setApiBase('')
  vi.unstubAllGlobals()
})

describe('RemindersPage account cache isolation', () => {
  it('uses a new authenticated GET for B and hides fresh A history from B’s first frame', async () => {
    renderPage()
    await loginAs('甲')
    openDismissed()
    expect(await screen.findByText(accounts.a.title)).toBeTruthy()
    expect(screen.getByText(accounts.a.body)).toBeTruthy()
    expect(screen.getByRole('button', { name: '恢复' })).toBeTruthy()

    const second = deferredResponse()
    list.mockImplementationOnce(() => second.pending)
    await userEvent.click(screen.getByRole('button', { name: '退出登录' }))
    await loginAs('乙')
    openDismissed()

    expect.soft(screen.queryByText(accounts.a.title)).toBeNull()
    expect.soft(screen.queryByText(accounts.a.body)).toBeNull()
    expect.soft(screen.queryByRole('button', { name: '恢复' })).toBeNull()
    expect(screen.queryByText(accounts.b.title)).toBeNull()
    await waitFor(() => expect(listRequests().map(({ method, account }) => [method, account])).toEqual([
      ['GET', 'a'],
      ['GET', 'b'],
    ]))

    second.respond(json([dismissedFor('b')]))
    expect(await screen.findByText(accounts.b.title)).toBeTruthy()
    expect(screen.getByText(accounts.b.body)).toBeTruthy()
    expect(screen.queryByText(accounts.a.title)).toBeNull()
    expect(screen.queryByText(accounts.a.body)).toBeNull()
  })

  it('drops a late in-flight list from A after switching to B', async () => {
    const first = deferredResponse()
    list.mockImplementationOnce(() => first.pending)
    renderPage()
    await loginAs('甲')
    await waitFor(() => expect(listRequests()).toHaveLength(1))
    const signal = listRequests()[0]?.signal

    await userEvent.click(screen.getByRole('button', { name: '退出登录' }))
    await loginAs('乙')
    openDismissed()
    try {
      expect(await screen.findByText(accounts.b.title)).toBeTruthy()
    } finally {
      // Deliver the late 200 even if the transport was cancelled.
      await act(async () => first.respond(json([dismissedFor('a')])))
    }
    expect(screen.getByText(accounts.b.title)).toBeTruthy()
    expect(screen.queryByText(accounts.a.title)).toBeNull()
    expect(screen.queryByText(accounts.a.body)).toBeNull()
    expect(signal?.aborted).toBe(true)
  })

  it('separates reminder lists and delivery history across servers for the same user ID', async () => {
    const secondTitle = '另一台服务的忽略历史'
    list.mockImplementation(async (account, origin) => json([{
      ...dismissedFor(account),
      title: origin === secondServer ? secondTitle : accounts[account].title,
    }]))
    renderPage()
    await loginAs('甲')
    openDismissed()
    expect(await screen.findByText(accounts.a.title)).toBeTruthy()
    await userEvent.click(screen.getByRole('radio', { name: '发送历史' }))
    expect(await screen.findByText('第一台服务投递')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '退出登录' }))
    act(() => setApiBase(secondServer))
    await loginAs('甲')
    openDismissed()
    expect(await screen.findByText(secondTitle)).toBeTruthy()
    expect(screen.queryByText(accounts.a.title)).toBeNull()
    fireEvent.click(screen.getByRole('radio', { name: '发送历史' }))
    expect(screen.queryByText('第一台服务投递')).toBeNull()
    expect(await screen.findByText('第二台服务投递')).toBeTruthy()
    const reminderRequests = requests.filter(({ path }) =>
      path === remindersPath || path === `${remindersPath}/delivery-log`,
    )
    expect(reminderRequests.map(({ method, origin, path }) => [method, origin, path])).toEqual([
      ['GET', firstServer, remindersPath],
      ['GET', firstServer, `${remindersPath}/delivery-log`],
      ['GET', secondServer, remindersPath],
      ['GET', secondServer, `${remindersPath}/delivery-log`],
    ])
  })
})
