// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { AiSettingsPage } from './ai-settings-page'
import type { Model, ModelSettings } from './api'

// J02: 管理员 AI 设置页对既有模型设置读回与保存语义的消费边界（Web 专测）。
// 只核页面如何消费服务端读回值与 revision，不改任何 API 语义。
const fixture = vi.hoisted(() => ({
  user: { id: '11111111-1111-4111-8111-111111111111', role: 'admin' } as { id: string; role: string } | null,
  api: {
    models: vi.fn(), settings: vi.fn(), connections: vi.fn(), connectionTests: vi.fn(),
    asrPresets: vi.fn(), saveSettings: vi.fn(), saveModel: vi.fn(), removeModel: vi.fn(),
    call: vi.fn(), visionCall: vi.fn(), history: vi.fn(), usage: vi.fn(), detail: vi.fn(),
    testConnection: vi.fn(), connectionTestLatest: vi.fn(),
    noteAsrSources: vi.fn(), noteAsrTasks: vi.fn(),
  },
  notifySuccess: vi.fn(),
  notifyError: vi.fn(),
}))
vi.mock('./api', () => ({ aiApi: fixture.api }))
vi.mock('@/features/auth/auth-context', () => ({ useAuth: () => ({ user: fixture.user }) }))
vi.mock('@/lib/notify', () => ({ notifySuccess: fixture.notifySuccess, notifyError: fixture.notifyError }))

const textAId = '22222222-2222-4222-8222-222222222222'
const textBId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const visionCId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
const asrDId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'
const rev1 = '33333333-3333-4333-8333-333333333333'
const rev2 = '44444444-4444-4444-8444-444444444444'
const rev3 = '55555555-5555-4555-8555-555555555555'
const revConflict = '66666666-6666-4666-8666-666666666666'
const modelRevision = '77777777-7777-4777-8777-777777777777'

function model(overrides: Partial<Model>): Model {
  return {
    id: textAId, revision: modelRevision, name: 'J02 文本甲', baseUrl: 'https://j02.fixture/v1/',
    model: 'j02-model', enabled: true, capabilities: ['Text'], hasApiKey: true,
    timeoutSeconds: 60, maxOutputTokens: 1024,
    createdAt: '2026-12-13T00:00:00Z', updatedAt: '2026-12-13T00:00:00Z',
    ...overrides,
  }
}

let models: Model[]
let serverSettings: ModelSettings
let client: QueryClient

function open(path = '/settings/ai') {
  client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: 0 } } })
  return render(
    <MemoryRouter initialEntries={[path]}>
      <QueryClientProvider client={client}><AiSettingsPage /></QueryClientProvider>
    </MemoryRouter>,
  )
}

beforeEach(() => {
  vi.resetAllMocks()
  fixture.user = { id: '11111111-1111-4111-8111-111111111111', role: 'admin' }
  Object.defineProperties(HTMLElement.prototype, {
    hasPointerCapture: { configurable: true, value: () => false },
    setPointerCapture: { configurable: true, value: () => undefined },
    releasePointerCapture: { configurable: true, value: () => undefined },
    scrollIntoView: { configurable: true, value: () => undefined },
  })
  models = [
    model({ id: textAId, name: 'J02 文本甲' }),
    model({ id: textBId, name: 'J02 文本乙' }),
    model({ id: visionCId, name: 'J02 视觉丙', capabilities: ['Text', 'Vision'] }),
    model({ id: asrDId, name: 'J02 转写丁', capabilities: ['Transcription'] }),
  ]
  serverSettings = {
    revision: rev1, enabled: false,
    textModelId: textBId, visionModelId: visionCId, transcriptionModelId: asrDId,
    noteOrganizationModelId: textBId, noteTodoModelId: null, calendarPlanningModelId: null,
  }
  fixture.api.models.mockImplementation(async () => [...models])
  fixture.api.settings.mockImplementation(async () => ({ ...serverSettings }))
  fixture.api.connections.mockResolvedValue([])
  fixture.api.connectionTests.mockResolvedValue([])
  fixture.api.asrPresets.mockResolvedValue([])
  fixture.api.noteAsrSources.mockResolvedValue({ items: [], offset: 0, total: 0 })
  fixture.api.noteAsrTasks.mockResolvedValue([])
  fixture.api.saveModel.mockResolvedValue(models[0])
  fixture.api.history.mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 20, totalPages: 0 })
  fixture.api.usage.mockResolvedValue({
    requestCount: 0, successCount: 0, failureCount: 0, runningCount: 0,
    promptTokens: 0, completionTokens: 0, totalTokens: 0, estimatedCost: 0,
    byModel: [], byModule: [], byPurpose: [], byStatus: [],
    unknownTokenUsageCount: 0, knownCostRequestCount: 0, averageDurationMs: null,
  })
})
afterEach(() => { cleanup(); client?.clear() })

describe('J02 管理员模型设置读回与保存消费边界', () => {
  it('设置 pending 窗口：模型列表已到而设置未回时无伪造默认控件，释放后按可区分读回值展示', async () => {
    // 可区分读回：三处按用途默认分别指向不同模型，避免均为 null 时字段互换仍通过。
    serverSettings = {
      revision: rev1, enabled: false,
      textModelId: textBId, visionModelId: visionCId, transcriptionModelId: asrDId,
      noteOrganizationModelId: textAId, noteTodoModelId: textBId, calendarPlanningModelId: textAId,
    }
    let releaseSettings!: (value: ModelSettings) => void
    const settingsGate = new Promise<ModelSettings>((resolve) => { releaseSettings = resolve })
    fixture.api.settings.mockImplementation(() => settingsGate)
    open()
    // 先等挂起的 settings 确实已发起（而不是尚在挂载瞬间），再证明 models 已单独完成。
    await waitFor(() => expect(fixture.api.settings).toHaveBeenCalled())
    await waitFor(() => expect(fixture.api.models).toHaveBeenCalled())
    // React Query 在 settings pending 时仍无 data：页面只渲染骨架屏，
    // 开关与六个默认下拉（含转写默认）都不得以伪造已保存状态出现。
    expect(screen.queryByRole('switch', { name: '启用 SDK 直连' })).toBeNull()
    expect(screen.queryByRole('combobox', { name: '默认文本模型' })).toBeNull()
    expect(screen.queryByRole('combobox', { name: '默认视觉模型' })).toBeNull()
    expect(screen.queryByRole('combobox', { name: '默认语音转写模型' })).toBeNull()
    expect(screen.queryByRole('combobox', { name: '笔记整理默认模型' })).toBeNull()
    expect(screen.queryByRole('combobox', { name: '提取待办默认模型' })).toBeNull()
    expect(screen.queryByRole('combobox', { name: '日历排程默认模型' })).toBeNull()
    expect(screen.queryByRole('button', { name: '添加模型' })).toBeNull()
    expect(screen.queryByRole('button', { name: '编辑 J02 文本甲' })).toBeNull()
    expect(screen.queryByText('J02 文本甲')).toBeNull()
    expect(fixture.api.saveSettings).not.toHaveBeenCalled()

    releaseSettings({ ...serverSettings })
    const enabledSwitch = await screen.findByRole('switch', { name: '启用 SDK 直连' })
    // 读回 enabled=false：若页面本地伪造默认 true，这里会立刻露馅。
    expect(enabledSwitch.getAttribute('aria-checked')).toBe('false')
    // 文本 / 视觉 / 转写默认与三项按用途默认都按各自读回字段展示（用途字段取可区分值）。
    expect(screen.getByRole('combobox', { name: '默认文本模型' }).textContent).toContain('J02 文本乙')
    expect(screen.getByRole('combobox', { name: '默认文本模型' }).textContent).not.toContain('J02 文本甲')
    expect(screen.getByRole('combobox', { name: '默认视觉模型' }).textContent).toContain('J02 视觉丙')
    expect(screen.getByRole('combobox', { name: '默认语音转写模型' }).textContent).toContain('J02 转写丁')
    expect(screen.getByRole('combobox', { name: '笔记整理默认模型' }).textContent).toContain('J02 文本甲')
    expect(screen.getByRole('combobox', { name: '笔记整理默认模型' }).textContent).not.toContain('J02 文本乙')
    expect(screen.getByRole('combobox', { name: '提取待办默认模型' }).textContent).toContain('J02 文本乙')
    expect(screen.getByRole('combobox', { name: '提取待办默认模型' }).textContent).not.toContain('J02 文本甲')
    expect(screen.getByRole('combobox', { name: '日历排程默认模型' }).textContent).toContain('J02 文本甲')
    expect(screen.getByRole('combobox', { name: '日历排程默认模型' }).textContent).not.toContain('沿用类型默认')
    // 模型清单同样来自读回列表（同一名称还会出现在调用区下拉选项文字中，故用 getAllByText）。
    expect(screen.getAllByText('J02 文本甲').length).toBeGreaterThan(0)
    expect(screen.getAllByText('J02 转写丁').length).toBeGreaterThan(0)
    expect(screen.getByRole('button', { name: '编辑 J02 转写丁' })).toBeTruthy()
    // 纯读回不发出任何保存请求。
    expect(fixture.api.saveSettings).not.toHaveBeenCalled()
  })

  it('保存采纳服务端回包：回包改写字段与新 revision 均被界面及下一次保存采纳', async () => {
    // 服务端回包与提交快照至少一字段不同：本次提交把文本默认改为甲，
    // 服务端规范化回包却把笔记整理默认改写为视觉丙（合法 Text+Vision 模型），
    // 且返回独立新 revision rev2；第二次保存须同时携带 rev2 与回包的整理字段。
    const serverRewrittenNoteOrganizationModelId = visionCId
    let saveCount = 0
    fixture.api.saveSettings.mockImplementation(async (body) => {
      saveCount += 1
      if (saveCount === 1) {
        serverSettings = {
          revision: rev2, enabled: body.enabled,
          textModelId: body.textModelId, visionModelId: body.visionModelId,
          transcriptionModelId: body.transcriptionModelId,
          noteOrganizationModelId: serverRewrittenNoteOrganizationModelId,
          noteTodoModelId: body.noteTodoModelId, calendarPlanningModelId: body.calendarPlanningModelId,
        }
      } else {
        const { expectedRevision: _expectedRevision, ...fields } = body
        serverSettings = { ...serverSettings, ...fields, revision: rev3 }
      }
      return { ...serverSettings }
    })
    open()
    await screen.findByRole('switch', { name: '启用 SDK 直连' })

    // 第一次保存：改文本默认模型，必须携带读回的 rev1 且保留其余读回字段。
    await userEvent.click(screen.getByRole('combobox', { name: '默认文本模型' }))
    await userEvent.click(await screen.findByRole('option', { name: 'J02 文本甲' }))
    await waitFor(() => expect(fixture.api.saveSettings).toHaveBeenCalledTimes(1))
    expect(fixture.api.saveSettings).toHaveBeenCalledWith(expect.objectContaining({
      expectedRevision: rev1,
      enabled: false,
      textModelId: textAId,
      visionModelId: visionCId,
      transcriptionModelId: asrDId,
      noteOrganizationModelId: textBId,
      noteTodoModelId: null,
      calendarPlanningModelId: null,
    }))
    await waitFor(() => expect(fixture.notifySuccess).toHaveBeenCalledWith('模型设置已保存'))
    // 成功后界面以服务端回包为准：文本默认是本次提交的甲，
    // 笔记整理却是回包改写的丙，而不是刚提交的乙——若页面仍持本地提交值，此处必红。
    await waitFor(() => expect(screen.getByRole('combobox', { name: '默认文本模型' }).textContent).toContain('J02 文本甲'))
    expect(screen.getByRole('combobox', { name: '笔记整理默认模型' }).textContent).toContain('J02 视觉丙')
    expect(screen.getByRole('combobox', { name: '笔记整理默认模型' }).textContent).not.toContain('J02 文本乙')
    expect(screen.getByRole('combobox', { name: '默认视觉模型' }).textContent).toContain('J02 视觉丙')
    expect(screen.getByRole('combobox', { name: '默认语音转写模型' }).textContent).toContain('J02 转写丁')

    // 第二次保存：切换启用开关（不覆盖整理字段），请求须携带回包 rev2
    // 与回包改写的整理字段丙，而不是只复制上次提交的乙或沿用旧 rev1。
    await userEvent.click(screen.getByRole('switch', { name: '启用 SDK 直连' }))
    await waitFor(() => expect(fixture.api.saveSettings).toHaveBeenCalledTimes(2))
    expect(fixture.api.saveSettings).toHaveBeenLastCalledWith(expect.objectContaining({
      expectedRevision: rev2,
      enabled: true,
      textModelId: textAId,
      noteOrganizationModelId: serverRewrittenNoteOrganizationModelId,
    }))
    await waitFor(() => expect(screen.getByRole('switch', { name: '启用 SDK 直连' }).getAttribute('aria-checked')).toBe('true'))
    expect(fixture.notifySuccess).toHaveBeenCalledTimes(2)
    expect(fixture.notifyError).not.toHaveBeenCalled()
  })

  it('保存冲突时提示错误并刷新到服务端现状，不把陈旧尝试冒充为已保存', async () => {
    const conflictMessage = 'J02 冲突：模型设置已变更，请刷新后重试'
    fixture.api.saveSettings.mockRejectedValue(new Error(conflictMessage))
    open()
    await screen.findByRole('switch', { name: '启用 SDK 直连' })
    expect(screen.getByRole('switch', { name: '启用 SDK 直连' }).getAttribute('aria-checked')).toBe('false')
    const settingsCallsBefore = fixture.api.settings.mock.calls.length

    // 另一会话已先行保存：服务端变为 enabled=true、文本乙、revConflict。
    serverSettings = {
      revision: revConflict, enabled: true,
      textModelId: textBId, visionModelId: visionCId, transcriptionModelId: asrDId,
      noteOrganizationModelId: null, noteTodoModelId: null, calendarPlanningModelId: null,
    }
    // 本页仍持有 rev1 的旧读回，尝试改文本默认时应按旧 revision 发出并被冲突拒绝。
    await userEvent.click(screen.getByRole('combobox', { name: '默认文本模型' }))
    await userEvent.click(await screen.findByRole('option', { name: 'J02 文本甲' }))
    await waitFor(() => expect(fixture.api.saveSettings).toHaveBeenCalledWith(expect.objectContaining({
      expectedRevision: rev1, textModelId: textAId,
    })))

    // 冲突必须走可恢复的错误提示，绝不能报“已保存”成功。
    await waitFor(() => expect(fixture.notifyError).toHaveBeenCalledWith(conflictMessage))
    expect(fixture.notifySuccess).not.toHaveBeenCalled()

    // 失败后页面刷新读回服务端现状：开关回到 true、文本默认回到乙、整理用途回到沿用类型默认。
    await waitFor(() => expect(fixture.api.settings.mock.calls.length).toBeGreaterThan(settingsCallsBefore))
    await waitFor(() => expect(screen.getByRole('switch', { name: '启用 SDK 直连' }).getAttribute('aria-checked')).toBe('true'))
    expect(screen.getByRole('combobox', { name: '默认文本模型' }).textContent).toContain('J02 文本乙')
    expect(screen.getByRole('combobox', { name: '笔记整理默认模型' }).textContent).toContain('沿用类型默认')
  })

  it.each([
    ['普通用户', { id: '99999999-9999-4999-8999-999999999999', role: 'user' }],
    ['无当前用户会话', null],
  ] as const)('%s时管理写入口不可用且不发出任何读取或保存请求', async (_label, user) => {
    fixture.user = user
    open()
    expect(await screen.findByText('需要管理员权限')).toBeTruthy()
    expect(screen.queryByRole('switch', { name: '启用 SDK 直连' })).toBeNull()
    expect(screen.queryByRole('combobox', { name: '默认文本模型' })).toBeNull()
    expect(screen.queryByRole('button', { name: '添加模型' })).toBeNull()
    expect(screen.queryByRole('button', { name: /编辑 J02/ })).toBeNull()
    expect(fixture.api.models).not.toHaveBeenCalled()
    expect(fixture.api.settings).not.toHaveBeenCalled()
    expect(fixture.api.saveSettings).not.toHaveBeenCalled()
    expect(fixture.api.saveModel).not.toHaveBeenCalled()
    expect(fixture.api.call).not.toHaveBeenCalled()
    expect(fixture.api.history).not.toHaveBeenCalled()
  })
})
