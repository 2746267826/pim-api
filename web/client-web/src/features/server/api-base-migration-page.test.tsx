// @vitest-environment jsdom
import { cleanup, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it } from 'vitest'
import { STORAGE_KEYS } from '@/lib/storage'
import { ApiBaseMigrationPage } from './api-base-migration-page'

afterEach(() => {
  cleanup()
  localStorage.clear()
})

describe('旧远程 HTTP 配置迁移页', () => {
  it('显示已保存的 HTTP 地址并阻断数据请求入口', () => {
    const storedBase = 'http://notes.example.com:5858'
    localStorage.setItem(STORAGE_KEYS.apiBase, storedBase)
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })

    render(
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <ApiBaseMigrationPage
            issue={{
              code: 'legacy-remote-http',
              storedBase,
              message: `已保存的远程服务器地址 ${storedBase} 使用 HTTP。请改为 HTTPS 地址，或留空使用当前同源部署。`,
            }}
          />
        </MemoryRouter>
      </QueryClientProvider>,
    )

    expect(screen.getByRole('heading', { name: '需要更新服务器地址' })).toBeTruthy()
    expect(screen.getAllByRole('alert').map((node) => node.textContent).join('\n')).toContain(storedBase)
    expect((screen.getByLabelText('API 地址') as HTMLInputElement).value).toBe(storedBase)
    expect((screen.getByRole('button', { name: '测试连接' }) as HTMLButtonElement).disabled).toBe(true)
    expect((screen.getByRole('button', { name: '保存并重新登录' }) as HTMLButtonElement).disabled).toBe(true)
  })
})
