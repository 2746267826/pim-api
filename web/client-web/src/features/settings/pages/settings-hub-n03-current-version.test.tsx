// @vitest-environment jsdom
/*
 * N03 当前版本回归验收（WO-N03-WEB-SETTINGS，仅测试，不含产品实现）。
 *
 * 原 N03 设置中心已于 2026-12-11 经 PR #660（13d668ae）合入 master；
 * 本文件只验证当前主线未回退：设置中心分组与目的地、账号安全对普通账号可见、
 * AI 与 ASR 与组织用户管理仅管理员可见、云盘账户子视图及返回、
 * /settings/account、/settings/note-processing、/settings/storage、/files、
 * /settings/recycle-bin 等既有目标，以及 /sync 与 /settings/sync 的 Outlook 重定向。
 *
 * 固定源码位置：分组与卡片在 settings-hub-page.tsx；同步重定向与管理员路由在 routes.tsx；
 * /files 路由在 features/files/routes.tsx。第三方 OAuth、外部云盘授权、真实 AI 厂商、
 * 推送与尚未发布的外观入口不在本文件判定范围内。
 */
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router'

const authState = { user: { id: 'u1', username: 'someone', displayName: null, role: 'user' } as { role: string } | null }

vi.mock('@/features/auth/auth-context', () => ({
  useAuth: () => authState,
}))

vi.mock('@/api/version', () => ({
  useVersionInfo: () => ({ data: undefined }),
  APP_VERSION: '0.0.0-test',
}))

vi.mock('@/lib/apiBase', () => ({ getApiBase: () => '' }))

import { SettingsHubPage } from './settings-hub-page'
import { settingsAdminRoutes, settingsRoutes } from '../routes'
import { filesRoutes } from '@/features/files/routes'

function renderHub(initialEntry = '/settings') {
  return render(<MemoryRouter initialEntries={[initialEntry]}><SettingsHubPage /></MemoryRouter>)
}

/** 当前 DOM 中每个二级分组标题及其卡片标题（顺序即页面顺序）。 */
function sectionsInDom(): { label: string; cards: (string | null)[] }[] {
  return screen.getAllByRole('heading', { level: 2 }).map((heading) => {
    const section = heading.closest('section')
    const cards = section ? [...section.querySelectorAll('h3')].map((card) => card.textContent) : []
    return { label: heading.textContent ?? '', cards }
  })
}

function hrefOf(label: string): string | null {
  return screen.getByText(label).closest('a')?.getAttribute('href') ?? null
}

function StubPage() {
  const location = useLocation()
  return <h1>{`stub:${location.pathname}${location.search}`}</h1>
}

const syncRoute = settingsRoutes.find((route) => route.path === 'sync')
const settingsSyncRoute = settingsRoutes.find((route) => route.path === 'settings/sync')

function renderHubWithStubRoutes(initialEntry = '/settings') {
  return render(
    <MemoryRouter initialEntries={[initialEntry]}>
      <Routes>
        <Route path="/settings" element={<SettingsHubPage />} />
        <Route path="/sync" element={syncRoute?.element} />
        <Route path="/settings/sync" element={settingsSyncRoute?.element} />
        <Route path="/settings/account" element={<StubPage />} />
        <Route path="/settings/note-processing" element={<StubPage />} />
        <Route path="/settings/storage" element={<StubPage />} />
        <Route path="/settings/microsoft" element={<StubPage />} />
        <Route path="/settings/google" element={<StubPage />} />
        <Route path="/settings/ai" element={<StubPage />} />
        <Route path="/settings/users" element={<StubPage />} />
        <Route path="/files" element={<StubPage />} />
        <Route path="/settings/recycle-bin" element={<StubPage />} />
      </Routes>
    </MemoryRouter>,
  )
}

describe('AC-N03-CUR-08 路由定义固定位置', () => {
  afterEach(() => cleanup())

  it('settings/routes.tsx 与 files/routes.tsx 含本片声称的既有目标与管理员路由', () => {
    const paths = settingsRoutes.map((route) => route.path)
    expect(paths).toContain('settings')
    expect(paths).toContain('settings/account')
    expect(paths).toContain('settings/note-processing')
    expect(paths).toContain('settings/storage')
    expect(paths).toContain('settings/recycle-bin')
    expect(paths).toContain('settings/sync')
    expect(paths).toContain('sync')
    expect(paths).toContain('settings/ai/my-calls')
    expect(paths).toContain('settings/ai/my-calls/:requestId')
    expect(settingsAdminRoutes.map((route) => route.path)).toEqual([
      'settings/ai', 'settings/ai/requests/:requestId', 'settings/users',
    ])
    expect(filesRoutes.map((route) => route.path)).toEqual(['files'])
    expect(syncRoute).toBeDefined()
    expect(settingsSyncRoute).toBeDefined()
  })
})

describe('AC-N03-CUR-01/02 设置中心分组与目的地（当前主线）', () => {
  afterEach(() => cleanup())

  it('AC-N03-CUR-01 普通账号看到的分组、卡片与目的地逐项一致', () => {
    authState.user = { role: 'user' }
    renderHub()

    expect(sectionsInDom()).toEqual([
      { label: '账户', cards: ['账号安全'] },
      { label: '连接', cards: ['服务器', '云盘账户', 'Outlook 日历同步'] },
      { label: '智能与自动化', cards: ['笔记处理', '通知', '我的 AI 调用记录', 'MCP 连接'] },
      { label: '数据', cards: ['文件存储', '存储与缓存', '数据可信度', '日程数据管理', '统一回收站', 'PC 明细查询'] },
      { label: '板块入口', cards: ['展览馆', '状态', '诊断', '设备管理', '应用知识库'] },
      { label: '关于', cards: [] },
    ])

    for (const [label, href] of [
      ['账号安全', '/settings/account'],
      ['服务器', '/settings/server'],
      ['云盘账户', '/settings?view=cloud-accounts'],
      ['Outlook 日历同步', '/settings/microsoft?tab=outlook'],
      ['笔记处理', '/settings/note-processing'],
      ['通知', '/settings/notifications'],
      ['MCP 连接', '/settings/mcp'],
      ['文件存储', '/files'],
      ['存储与缓存', '/settings/storage'],
      ['数据可信度', '/settings/data-reliability'],
      ['日程数据管理', '/settings/calendar-data'],
      ['统一回收站', '/settings/recycle-bin'],
      ['PC 明细查询', '/settings/pc-data'],
      ['状态', '/status'],
      ['诊断', '/diagnostics'],
      ['设备管理', '/devices'],
      ['应用知识库', '/app-knowledge-base'],
    ] as const) {
      expect(hrefOf(label), label).toBe(href)
    }
  })

  it('AC-N03-CUR-02 管理员额外看到 AI 与 ASR 与组织/用户管理，其余分组与目的地不变', () => {
    authState.user = { role: 'admin' }
    renderHub()

    expect(sectionsInDom()).toEqual([
      { label: '账户', cards: ['账号安全'] },
      { label: '连接', cards: ['服务器', '云盘账户', 'Outlook 日历同步'] },
      { label: '智能与自动化', cards: ['笔记处理', '通知', 'AI 与 ASR', '我的 AI 调用记录', 'MCP 连接'] },
      { label: '数据', cards: ['文件存储', '存储与缓存', '数据可信度', '日程数据管理', '统一回收站', 'PC 明细查询'] },
      { label: '组织', cards: ['用户管理'] },
      { label: '板块入口', cards: ['展览馆', '状态', '诊断', '设备管理', '应用知识库'] },
      { label: '关于', cards: [] },
    ])
    expect(hrefOf('AI 与 ASR')).toBe('/settings/ai?tab=asr')
    expect(hrefOf('用户管理')).toBe('/settings/users')
    expect(hrefOf('账号安全')).toBe('/settings/account')
    expect(hrefOf('笔记处理')).toBe('/settings/note-processing')
    expect(hrefOf('通知')).toBe('/settings/notifications')
    expect(hrefOf('文件存储')).toBe('/files')
    expect(hrefOf('统一回收站')).toBe('/settings/recycle-bin')
  })

  it('AC-N03-CUR-03 账号安全对普通账号可见且归属「账户」而非管理员专属分组', () => {
    authState.user = { role: 'user' }
    renderHub()

    const accountSecurity = sectionsInDom().find((section) => section.cards.includes('账号安全'))
    expect(accountSecurity?.label).toBe('账户')
    expect(screen.getByText('修改登录密码')).toBeTruthy()
    expect(hrefOf('账号安全')).toBe('/settings/account')
  })

  it('AC-N03-CUR-04 AI 与 ASR、组织与用户管理仅管理员可见', () => {
    authState.user = { role: 'user' }
    const ordinary = renderHub()
    expect(screen.queryByText('AI 与 ASR')).toBeNull()
    expect(screen.queryByText('用户管理')).toBeNull()
    expect(screen.queryByText('组织')).toBeNull()
    ordinary.unmount()

    authState.user = { role: 'admin' }
    renderHub()
    expect(screen.getByText('AI 与 ASR')).toBeTruthy()
    expect(screen.getByText('用户管理')).toBeTruthy()
    expect(screen.getByText('组织')).toBeTruthy()
  })

  it('AC-N03-CUR-09 展览馆仅为「建设中」不可点占位（不判定外观功能本身）', () => {
    authState.user = { role: 'admin' }
    renderHub()

    expect(screen.getByText('建设中')).toBeTruthy()
    expect(screen.getByText('展览馆').closest('a')).toBeNull()
  })
})

describe('AC-N03-CUR-05/06 卡片点击落点与云盘子视图', () => {
  afterEach(() => cleanup())

  it.each(['user', 'admin'] as const)(
    'AC-N03-CUR-06 %s 点击既有目标卡后落到对应路径',
    async (role) => {
      authState.user = { role }
      const user = userEvent.setup()
      for (const [label, landed] of [
        ['账号安全', 'stub:/settings/account'],
        ['笔记处理', 'stub:/settings/note-processing'],
        ['存储与缓存', 'stub:/settings/storage'],
        ['文件存储', 'stub:/files'],
        ['统一回收站', 'stub:/settings/recycle-bin'],
        ['Outlook 日历同步', 'stub:/settings/microsoft?tab=outlook'],
      ] as const) {
        const view = renderHubWithStubRoutes()
        await user.click(screen.getByRole('link', { name: new RegExp(label) }))
        expect(screen.getByRole('heading', { level: 1 }).textContent, label).toBe(landed)
        view.unmount()
      }
    },
  )

  it('AC-N03-CUR-05 云盘账户子视图含 OneDrive 与 Google Drive 平台卡且可返回设置', async () => {
    authState.user = { role: 'user' }
    const user = userEvent.setup()
    renderHubWithStubRoutes('/settings?view=cloud-accounts')

    expect(screen.getByRole('heading', { level: 1 }).textContent).toBe('云盘账户')
    expect(hrefOf('OneDrive')).toBe('/settings/microsoft?tab=onedrive')
    expect(hrefOf('Google Drive')).toBe('/settings/google')

    await user.click(screen.getByRole('link', { name: /OneDrive/ }))
    expect(screen.getByRole('heading', { level: 1 }).textContent).toBe('stub:/settings/microsoft?tab=onedrive')
  })

  it('AC-N03-CUR-05 设置总览点云盘账户进入子视图，子视图「返回设置」回到总览', async () => {
    authState.user = { role: 'admin' }
    const user = userEvent.setup()
    renderHubWithStubRoutes()

    await user.click(screen.getByRole('link', { name: /云盘账户/ }))
    expect(screen.getByRole('heading', { level: 1, name: '云盘账户' })).toBeTruthy()
    await user.click(screen.getByRole('link', { name: /Google Drive/ }))
    expect(screen.getByRole('heading', { level: 1 }).textContent).toBe('stub:/settings/google')
  })

  it('AC-N03-CUR-05 云盘子视图「返回设置」链接回到总览设置页', async () => {
    authState.user = { role: 'user' }
    const user = userEvent.setup()
    renderHub('/settings?view=cloud-accounts')

    await user.click(screen.getByRole('link', { name: '返回设置' }))
    expect(screen.getByRole('heading', { level: 1, name: '设置' })).toBeTruthy()
    expect(screen.getByText('账号安全')).toBeTruthy()
  })
})

describe('AC-N03-CUR-07 旧同步入口重定向', () => {
  afterEach(() => cleanup())

  it.each(['/sync', '/settings/sync'])('%s 重定向到 /settings/microsoft?tab=outlook', (legacyPath) => {
    renderHubWithStubRoutes(legacyPath)

    expect(screen.getByRole('heading', { level: 1 }).textContent).toBe('stub:/settings/microsoft?tab=outlook')
  })
})
