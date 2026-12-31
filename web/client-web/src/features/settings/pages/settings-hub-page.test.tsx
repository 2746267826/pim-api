// @vitest-environment jsdom
/*
 * REQ-14（AC-14.1 / AC-14.5）：设置中心「账号安全」卡对**所有已登录用户**可见。
 *
 * 这是工单点名「最容易做偏」的一条：卡若被放进管理员专属分组，
 * 普通用户就看不到入口，Q2「用户可自行更换密码」直接失效。
 *
 * 本文件只含测试，不含产品实现。
 */
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router'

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

function renderHub(initialEntry = '/settings') {
  return render(<MemoryRouter initialEntries={[initialEntry]}><SettingsHubPage /></MemoryRouter>)
}

/** 返回承载该文案的分组标题（设置中心里卡片都包在 <section><h2>分组名</h2> 内） */
function sectionOf(label: string): string | null {
  const el = screen.getByText(label)
  return el.closest('section')?.querySelector('h2')?.textContent ?? null
}

describe('REQ-14 设置中心「账号安全」卡', () => {
  afterEach(() => cleanup())

  it('AC-14.1 普通用户（role=user）也能看到「账号安全」卡，且卡片文案逐字一致', () => {
    authState.user = { role: 'user' }
    renderHub()

    expect(screen.getByText('账号安全')).toBeTruthy()
    expect(screen.getByText('修改登录密码')).toBeTruthy()

    // 必须可点开（是一个指向该页面的链接，而不是「建设中」那种不可点的占位卡）
    const link = screen.getByText('账号安全').closest('a')
    expect(link).not.toBeNull()
    expect(link?.getAttribute('href')).toBe('/settings/account')
  })

  it('AC-14.1 账号安全卡不与管理员专属分组「组织 / 用户管理」同组', () => {
    authState.user = { role: 'admin' }
    renderHub()

    const securitySection = sectionOf('账号安全')
    const usersSection = sectionOf('用户管理')
    expect(securitySection).not.toBeNull()
    expect(usersSection).toBe('组织')
    expect(securitySection).not.toBe(usersSection)
  })

  it('AC-14.5 既有分组与卡片不被破坏：连接 / 智能与自动化 / 数据 仍在', () => {
    authState.user = { role: 'user' }
    renderHub()

    expect(sectionOf('服务器')).toBe('连接')
    expect(sectionOf('MCP 连接')).toBe('智能与自动化')
    expect(sectionOf('我的 AI 调用记录')).toBe('智能与自动化')
    expect(screen.getByText('我的 AI 调用记录').closest('a')?.getAttribute('href')).toBe('/settings/ai/my-calls')
    expect(sectionOf('数据可信度')).toBe('数据')

    // 普通用户不该看到管理员专属入口
    expect(screen.queryByText('用户管理')).toBeNull()
  })

  it('AC-14.5 管理员仍能看到「组织」分组里的「用户管理」入口', () => {
    authState.user = { role: 'admin' }
    renderHub()

    expect(sectionOf('用户管理')).toBe('组织')
    expect(screen.getByText('账号安全')).toBeTruthy()
  })

  it('管理员可从设置中心直达 ASR 配置，普通用户不显示该入口', () => {
    authState.user = { role: 'admin' }
    const admin = renderHub()
    const link = screen.getByText('AI 与 ASR').closest('a')
    expect(link?.getAttribute('href')).toBe('/settings/ai?tab=asr')
    expect(screen.getByText('ASR 转写、模型与调用记录')).toBeTruthy()
    admin.unmount()

    authState.user = { role: 'user' }
    renderHub()
    expect(screen.queryByText('AI 与 ASR')).toBeNull()
  })

  it('数据分组提供「存储与缓存」入口', () => {
    authState.user = { role: 'user' }
    renderHub()

    expect(sectionOf('存储与缓存')).toBe('数据')
    expect(screen.getByText('清理查询、缩略图、播放器与传输历史')).toBeTruthy()
    expect(screen.getByText('存储与缓存').closest('a')?.getAttribute('href')).toBe('/settings/storage')
  })
})

describe('N03 设置首页导航', () => {
  afterEach(cleanup)

  it('云盘平台选择页可直接打开、选平台并返回设置', async () => {
    const user = userEvent.setup()
    renderHub('/settings?view=cloud-accounts')
    expect(screen.getByRole('link', { name: /OneDrive/ }).getAttribute('href')).toBe('/settings/microsoft?tab=onedrive')
    expect(screen.getByRole('link', { name: /Google Drive/ }).getAttribute('href')).toBe('/settings/google')
    await user.click(screen.getByRole('link', { name: '返回设置' }))
    expect(screen.getByRole('heading', { name: '设置', level: 1 })).toBeTruthy()
    await user.click(screen.getByRole('link', { name: /云盘账户/ }))
    expect(screen.getByRole('heading', { name: '云盘账户', level: 1 })).toBeTruthy()
  })

  it.each(['user', 'admin'])('%s 从对应分组进入云盘账户、Outlook、文件存储和统一回收站', (role) => {
    authState.user = { role }
    renderHub()

    for (const [label, group, to] of [
      ['云盘账户', '连接', '/settings?view=cloud-accounts'],
      ['Outlook 日历同步', '连接', '/settings/microsoft?tab=outlook'],
      ['文件存储', '数据', '/files'],
      ['统一回收站', '数据', '/settings/recycle-bin'],
      ['笔记处理', '智能与自动化', '/settings/note-processing'],
    ]) {
      expect(sectionOf(label)).toBe(group)
      expect(screen.getByText(label).closest('a')?.getAttribute('href')).toBe(to)
    }
  })
})
