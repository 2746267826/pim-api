// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, Route, Routes } from 'react-router'
import { ApiError, clearTokens, setTokens } from '@/api/client'

const { statusMock, authState } = vi.hoisted(() => ({
  statusMock: vi.fn<() => Promise<{ needsSetup: boolean }>>(),
  authState: { hostChannel: 'browser' as 'browser' | 'host' },
}))

vi.mock('@/api/setup', () => ({
  setupApi: {
    status: statusMock,
    initialize: vi.fn(),
  },
}))

vi.mock('./auth-context', () => ({
  useAuth: () => authState,
}))

import { FirstAdminGate, useFirstAdminGate } from './first-admin-gate'

function renderGate(initialPath: string) {
  return render(
    <MemoryRouter initialEntries={[initialPath]}>
      <Routes>
        <Route element={<FirstAdminGate />}>
          <Route path="/login" element={<div>登录页</div>} />
          <Route path="/first-admin" element={<GateProbe />} />
        </Route>
      </Routes>
    </MemoryRouter>,
  )
}

function GateProbe() {
  useFirstAdminGate()
  return <div>初始化页</div>
}

beforeEach(() => {
  authState.hostChannel = 'browser'
  statusMock.mockReset()
  clearTokens()
})

afterEach(() => cleanup())

describe('Q01 首屏初始化状态守卫', () => {
  it('空库时登录页强制跳转初始化页', async () => {
    statusMock.mockResolvedValue({ needsSetup: true })
    renderGate('/login')

    expect(await screen.findByText('初始化页')).toBeTruthy()
    expect(screen.queryByText('登录页')).toBeNull()
  })

  it('已有库直接进入登录页，初始化页不可达', async () => {
    statusMock.mockResolvedValue({ needsSetup: false })
    renderGate('/first-admin')

    expect(await screen.findByText('登录页')).toBeTruthy()
    expect(screen.queryByText('初始化页')).toBeNull()
  })

  it('状态查询 5xx 展示可重试错误，不误判为空库', async () => {
    statusMock
      .mockRejectedValueOnce(new ApiError('服务暂不可用', 50000, 503))
      .mockResolvedValueOnce({ needsSetup: false })
    renderGate('/login')

    expect(await screen.findByText('无法确认初始化状态')).toBeTruthy()
    expect(screen.queryByText('初始化页')).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '重试' }))
    expect(await screen.findByText('登录页')).toBeTruthy()
    await waitFor(() => expect(statusMock).toHaveBeenCalledTimes(2))
  })

  it('状态查询失败但已有本地会话时放行，保留 L09 离线缓存', async () => {
    setTokens('access-token', 'refresh-token')
    statusMock.mockRejectedValue(new ApiError('服务暂不可用', 50000, 503))
    renderGate('/login')

    expect(await screen.findByText('登录页')).toBeTruthy()
    expect(screen.queryByText('无法确认初始化状态')).toBeNull()
  })

  it('状态查询失败但已有本地会话时，初始化页仍不可达且不崩溃', async () => {
    setTokens('access-token', 'refresh-token')
    statusMock.mockRejectedValue(new ApiError('服务暂不可用', 50000, 503))
    renderGate('/first-admin')

    expect(await screen.findByText('登录页')).toBeTruthy()
    expect(screen.queryByText('初始化页')).toBeNull()
  })

  it('host 通道不查询状态，也不提供初始化入口', () => {
    authState.hostChannel = 'host'
    renderGate('/first-admin')

    expect(screen.getByText('登录页')).toBeTruthy()
    expect(statusMock).not.toHaveBeenCalled()
  })
})
