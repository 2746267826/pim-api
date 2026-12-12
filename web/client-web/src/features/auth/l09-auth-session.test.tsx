// @vitest-environment jsdom
/*
 * L09 RED：先固定验收断言，合成 API 夹具尚未接线。
 *
 * 有效 access/refresh 会话启动时必须只经 /auth/me 恢复页面；当前夹具还没有
 * 任何 /auth/me 响应，因此这里应真实失败。密码和令牌只在运行时生成。
 */
import { randomBytes } from 'node:crypto'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { STORAGE_KEYS } from '@/lib/storage'
import { AuthProvider } from './auth-context'
import { LoginPage } from './pages/login-page'
import { RequireAuth } from '@/app/guards'

function runtimeValue(prefix: string) {
  return `${prefix}.${randomBytes(24).toString('base64url')}`
}

beforeEach(() => {
  localStorage.clear()
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  localStorage.clear()
})

describe('L09 启动会话恢复', () => {
  it('L09_RED_ValidSession_OnlyMeRestoresPage', async () => {
    localStorage.setItem(STORAGE_KEYS.apiBase, 'https://l09-red.example')
    localStorage.setItem(STORAGE_KEYS.accessToken, runtimeValue('l09-red-access'))
    localStorage.setItem(STORAGE_KEYS.refreshToken, runtimeValue('l09-red-refresh'))
    vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 404 })))

    const client = new QueryClient({
      defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
    })
    render(
      <QueryClientProvider client={client}>
        <AuthProvider>
          <MemoryRouter initialEntries={['/protected']}>
            <Routes>
              <Route path="/login" element={<LoginPage />} />
              <Route element={<RequireAuth />}>
                <Route path="/protected" element={<div>L09 合成甲</div>} />
              </Route>
            </Routes>
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    )

    expect(await screen.findByText('L09 合成甲')).toBeTruthy()
  })
})
