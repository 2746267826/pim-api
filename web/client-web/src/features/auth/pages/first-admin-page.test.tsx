// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, Route, Routes } from 'react-router'
import { ApiError } from '@/api/client'

const { statusMock, initializeMock, notifyMock, authState } = vi.hoisted(() => ({
  statusMock: vi.fn<() => Promise<{ needsSetup: boolean }>>(),
  initializeMock: vi.fn<(input: {
    token: string
    username: string
    password: string
  }) => Promise<string>>(),
  notifyMock: { success: vi.fn(), info: vi.fn() },
  authState: { hostChannel: 'browser' as 'browser' | 'host' },
}))

vi.mock('@/api/setup', () => ({
  setupApi: {
    status: statusMock,
    initialize: initializeMock,
  },
}))

vi.mock('@/features/auth/auth-context', () => ({
  useAuth: () => authState,
}))

vi.mock('@/lib/notify', () => ({
  notifySuccess: notifyMock.success,
  notifyInfo: notifyMock.info,
}))

import { FirstAdminGate } from '../first-admin-gate'
import { FirstAdminPage } from './first-admin-page'

function renderPage() {
  return render(
    <MemoryRouter initialEntries={['/first-admin']}>
      <Routes>
        <Route element={<FirstAdminGate />}>
          <Route path="/first-admin" element={<FirstAdminPage />} />
          <Route path="/login" element={<div>登录页</div>} />
        </Route>
      </Routes>
    </MemoryRouter>,
  )
}

async function fillAndSubmit(password = 'first-admin-pass') {
  await userEvent.type(await screen.findByLabelText('初始化 token'), 'bootstrap-token')
  await userEvent.type(screen.getByLabelText('管理员用户名'), 'admin')
  await userEvent.type(screen.getByLabelText('管理员密码'), password)
  await userEvent.click(screen.getByRole('button', { name: '创建管理员' }))
}

beforeEach(() => {
  authState.hostChannel = 'browser'
  statusMock.mockReset()
  initializeMock.mockReset()
  notifyMock.success.mockReset()
  notifyMock.info.mockReset()
  statusMock.mockResolvedValue({ needsSetup: true })
})

afterEach(() => cleanup())

describe('Q01 首次管理员初始化页', () => {
  it('提交 token、用户名、密码后在成功回执上回到登录页', async () => {
    initializeMock.mockResolvedValue('管理员已创建')
    renderPage()

    await fillAndSubmit()

    expect(await screen.findByText('登录页')).toBeTruthy()
    expect(initializeMock).toHaveBeenCalledWith({
      token: 'bootstrap-token',
      username: 'admin',
      password: 'first-admin-pass',
    })
    expect(notifyMock.success).toHaveBeenCalled()
  })

  it('凭据失败显示服务端统一文案并留在初始化页', async () => {
    initializeMock.mockRejectedValue(new ApiError('token 或参数无效', 40010, 400))
    renderPage()

    await fillAndSubmit()

    expect(await screen.findByText('token 或参数无效')).toBeTruthy()
    expect(screen.queryByText('登录页')).toBeNull()
  })

  it('库已被另一请求初始化时（404）回到登录页', async () => {
    initializeMock.mockRejectedValue(new ApiError('请求失败（HTTP 404）', -1, 404))
    renderPage()

    await fillAndSubmit()

    expect(await screen.findByText('登录页')).toBeTruthy()
    expect(notifyMock.info).toHaveBeenCalled()
  })

  it('限流时透出服务端 Retry-After', async () => {
    initializeMock.mockRejectedValue(new ApiError('请求过于频繁', 42900, 429, 15 * 60_000))
    renderPage()

    await fillAndSubmit()

    expect(await screen.findByText(/15 分钟后再试/)).toBeTruthy()
    expect(screen.queryByText('登录页')).toBeNull()
  })

  it('密码不足 8 位时客户端不发送请求', async () => {
    renderPage()

    await fillAndSubmit('short')

    expect(await screen.findByText('密码至少 8 个字符')).toBeTruthy()
    expect(initializeMock).not.toHaveBeenCalled()
  })
})
