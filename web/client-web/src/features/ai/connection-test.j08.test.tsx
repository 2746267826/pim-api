// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { AiSettingsPage } from './ai-settings-page'
import { ConnectionTestDialog } from './connection-test'
import type { Capability, ConnectionTestResult, Model } from './api'

const fixture = vi.hoisted(() => ({
  api: {
    testConnection: vi.fn(),
    connectionTestLatest: vi.fn(),
    models: vi.fn(),
    settings: vi.fn(),
    connections: vi.fn(),
    connectionTests: vi.fn(),
  },
}))

vi.mock('./api', () => ({ aiApi: fixture.api }))
vi.mock('@/features/auth/auth-context', () => ({
  useAuth: () => ({ user: { id: '11111111-1111-4111-8111-111111111111', role: 'admin' } }),
}))
vi.mock('@/lib/notify', () => ({ notifySuccess: vi.fn(), notifyError: vi.fn() }))

const modelId = '11111111-1111-4111-8111-111111111111'
const revision = '22222222-2222-4222-8222-222222222222'
const logId = '33333333-3333-4333-8333-333333333333'
const secret = 'z71-secret-that-must-never-render-or-upload'
const model: Model = {
  id: modelId,
  revision,
  name: '连接测试模型',
  baseUrl: 'https://synthetic-provider.invalid/v1/',
  model: 'synthetic-model',
  enabled: true,
  capabilities: ['Text', 'Vision', 'Transcription'],
  hasApiKey: true,
  timeoutSeconds: 60,
  maxOutputTokens: 1024,
  createdAt: '2026-12-13T00:00:00Z',
  updatedAt: '2026-12-13T00:00:00Z',
}

function result(overrides: Partial<ConnectionTestResult> = {}): ConnectionTestResult {
  return {
    clientRequestId: '44444444-4444-4444-8444-444444444444',
    modelId,
    modelRevision: revision,
    capability: 'Text',
    executionMode: 'Normal',
    status: 'Succeeded',
    probe: 'text-minimal',
    responsePreview: 'OK',
    errorCode: null,
    errorMessage: null,
    logId,
    durationMs: 42,
    replayed: true,
    testedAt: '2026-12-13T00:00:00Z',
    providerAttempted: true,
    ...overrides,
  }
}

function open(value: Model = model) {
  return render(<ConnectionTestDialog model={value} close={() => undefined} />)
}

let pageClient: QueryClient | undefined

function openSettings() {
  pageClient = new QueryClient({
    defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: 0 } },
  })
  return render(
    <MemoryRouter initialEntries={['/settings/ai']}>
      <QueryClientProvider client={pageClient}>
        <AiSettingsPage />
      </QueryClientProvider>
    </MemoryRouter>,
  )
}

beforeEach(() => {
  sessionStorage.clear()
  vi.resetAllMocks()
  fixture.api.connectionTestLatest.mockResolvedValue(null)
  fixture.api.models.mockResolvedValue([model])
  fixture.api.settings.mockResolvedValue({
    revision,
    enabled: true,
    textModelId: modelId,
    visionModelId: null,
    transcriptionModelId: null,
  })
  fixture.api.connections.mockResolvedValue([])
  fixture.api.connectionTests.mockResolvedValue([])
  Object.defineProperties(HTMLElement.prototype, {
    hasPointerCapture: { configurable: true, value: () => false },
    setPointerCapture: { configurable: true, value: () => undefined },
    releasePointerCapture: { configurable: true, value: () => undefined },
    scrollIntoView: { configurable: true, value: () => undefined },
  })
})

afterEach(() => {
  cleanup()
  pageClient?.clear()
  pageClient = undefined
})

describe('J08 连接测试对话框', () => {
  it('按 modelId、revision 与 capability 读取最近结果，切换能力后重新读取', async () => {
    open()

    await waitFor(() => expect(fixture.api.connectionTestLatest)
      .toHaveBeenCalledWith(modelId, revision, 'Text', undefined, 'Normal'))
    await waitFor(() => expect(screen.queryByText(/正在读取当前修订/)).toBeNull())
    await userEvent.click(screen.getByRole('combobox', { name: '测试能力' }))
    await userEvent.click(await screen.findByRole('option', { name: '视觉' }))

    await waitFor(() => expect(fixture.api.connectionTestLatest)
      .toHaveBeenCalledWith(modelId, revision, 'Vision', undefined, 'Normal'))
    expect(fixture.api.connectionTestLatest.mock.calls
      .every(([id, rev]) => id === modelId && rev === revision)).toBe(true)
  })

  it('未勾选明确确认时不 POST，确认后只发送本次请求身份', async () => {
    open()
    await waitFor(() => expect(fixture.api.connectionTestLatest).toHaveBeenCalled())
    const disabled = await screen.findByRole('button', { name: '开始测试' })
    expect((disabled as HTMLButtonElement).disabled).toBe(true)
    await userEvent.click(disabled)
    expect(fixture.api.testConnection).not.toHaveBeenCalled()

    await userEvent.click(screen.getByRole('checkbox', { name: /我已核对模型、地址与能力/ }))
    fixture.api.testConnection.mockResolvedValue(result({ replayed: false }))
    await userEvent.click(screen.getByRole('button', { name: '开始测试' }))

    expect(await screen.findByText('连接成功')).toBeTruthy()
    expect(fixture.api.testConnection).toHaveBeenCalledTimes(1)
    const body = fixture.api.testConnection.mock.calls[0]?.[1] as Record<string, unknown>
    expect(Object.keys(body).sort()).toEqual(['capability', 'clientRequestId', 'executionMode', 'expectedRevision'])
    expect(body.expectedRevision).toBe(revision)
    expect(body.capability).toBe('Text')
    expect(body.executionMode).toBe('Normal')
    expect(String(body.clientRequestId)).toMatch(/^[0-9a-f-]{36}$/)
    expect(JSON.stringify(body)).not.toContain(secret)
    expect(await screen.findByText('服务商请求已实际发出。')).toBeTruthy()
  })

  it('POST 失败后保留新身份，旧成功结果不能冒充新请求', async () => {
    const oldRequestId = '55555555-5555-4555-8555-555555555555'
    fixture.api.connectionTestLatest.mockResolvedValueOnce(result({
      clientRequestId: oldRequestId,
    }))
    open()
    expect(await screen.findByText('连接成功')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '重新测试（新请求）' }))
    await userEvent.click(screen.getByRole('checkbox', { name: /我已核对模型、地址与能力/ }))
    fixture.api.testConnection.mockRejectedValue(new Error('网络中断，结果未确认'))
    await userEvent.click(screen.getByRole('button', { name: '开始测试' }))

    expect(await screen.findByText(/测试请求标识已保留/)).toBeTruthy()
    expect(screen.queryByText('连接成功')).toBeNull()
    const posted = fixture.api.testConnection.mock.calls[0] as
      | [string, { clientRequestId: string }]
      | undefined
    expect(posted).toBeDefined()
    const currentRequestId = posted![1].clientRequestId
    expect(currentRequestId).not.toBe(oldRequestId)

    fixture.api.connectionTestLatest.mockResolvedValueOnce(result({ clientRequestId: oldRequestId }))
    await userEvent.click(screen.getByRole('button', { name: '用同一标识核对' }))
    expect(await screen.findByText(/核对结果与本次请求标识不一致/)).toBeTruthy()
    expect(fixture.api.connectionTestLatest).toHaveBeenLastCalledWith(
      modelId, revision, 'Text', currentRequestId, 'Normal')
    expect(screen.queryByText('连接成功')).toBeNull()

    fixture.api.connectionTestLatest.mockResolvedValueOnce(result({
      clientRequestId: currentRequestId,
      modelRevision: '99999999-9999-4999-8999-999999999999',
    }))
    await userEvent.click(screen.getByRole('button', { name: '用同一标识核对' }))
    expect(await screen.findByText(/核对结果与本次请求标识不一致/)).toBeTruthy()
    expect(screen.queryByText('连接成功')).toBeNull()

    fixture.api.connectionTestLatest.mockResolvedValueOnce(result({
      clientRequestId: currentRequestId,
      status: 'Running',
      responsePreview: null,
      providerAttempted: false,
    }))
    await userEvent.click(screen.getByRole('button', { name: '用同一标识核对' }))
    expect(await screen.findByText('测试进行中')).toBeTruthy()
    expect(screen.getByText('本次未发送服务商请求，不产生服务商费用。')).toBeTruthy()
  })

  it('关闭并重开同一模型、修订与能力时保留待核对身份，旧成功记录不能冒充当前请求', async () => {
    const oldRequestId = '66666666-6666-4666-8666-666666666666'
    const oldSuccess = result({ clientRequestId: oldRequestId, replayed: true })
    fixture.api.connectionTestLatest.mockResolvedValueOnce(null)
    fixture.api.testConnection.mockRejectedValue(new Error('网络中断，结果未确认'))
    openSettings()

    await userEvent.click(await screen.findByRole('button', { name: '测试连接 连接测试模型' }))
    let dialog = screen.getByRole('dialog')
    await waitFor(() => expect(fixture.api.connectionTestLatest)
      .toHaveBeenCalledWith(modelId, revision, 'Text', undefined, 'Normal'))
    await userEvent.click(within(dialog).getByRole('checkbox', {
      name: /我已核对模型、地址与能力/,
    }))
    await userEvent.click(within(dialog).getByRole('button', { name: '开始测试' }))
    expect(await within(dialog).findByText(/测试请求标识已保留/)).toBeTruthy()
    const posted = fixture.api.testConnection.mock.calls[0] as
      | [string, { clientRequestId: string }]
      | undefined
    expect(posted).toBeDefined()
    const currentRequestId = posted![1].clientRequestId
    expect(currentRequestId).not.toBe(oldRequestId)

    await userEvent.click(within(dialog).getAllByRole('button', { name: '关闭' })[0]!)
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    fixture.api.connectionTestLatest.mockImplementation(async (
      _modelId: string, _revision: string, _capability: Capability, requestIdentity?: string,
    ) => requestIdentity ? null : oldSuccess)

    await userEvent.click(screen.getByRole('button', { name: '测试连接 连接测试模型' }))
    dialog = screen.getByRole('dialog')
    await waitFor(() => expect(fixture.api.connectionTestLatest).toHaveBeenCalledTimes(2))
    await waitFor(() => expect(within(dialog).queryByText(/正在读取当前修订/)).toBeNull())
    expect(within(dialog).queryByText('连接成功')).toBeNull()
    expect(await within(dialog).findByText(/测试请求标识已保留/)).toBeTruthy()

    fixture.api.connectionTestLatest.mockResolvedValueOnce(result({
      clientRequestId: currentRequestId,
      status: 'Running',
      responsePreview: null,
      providerAttempted: false,
    }))
    await userEvent.click(within(dialog).getByRole('button', { name: '用同一标识核对' }))
    expect(fixture.api.connectionTestLatest).toHaveBeenLastCalledWith(
      modelId, revision, 'Text', currentRequestId, 'Normal')
    expect(await within(dialog).findByText('测试进行中')).toBeTruthy()
    expect(fixture.api.testConnection).toHaveBeenCalledTimes(1)
  })

  const statuses: Array<{
    status: ConnectionTestResult['status']
    label: string
    attempted: boolean
    probe: string
    probeLabel: string
  }> = [
    { status: 'Succeeded', label: '连接成功', attempted: true, probe: 'text-minimal', probeLabel: '最小文本请求' },
    { status: 'Failed', label: '连接失败', attempted: true, probe: 'text-minimal', probeLabel: '最小文本请求' },
    { status: 'TimedOut', label: '测试超时', attempted: true, probe: 'text-minimal', probeLabel: '最小文本请求' },
    { status: 'Blocked', label: '未发送服务商', attempted: false, probe: 'text-minimal', probeLabel: '最小文本请求' },
    { status: 'CapabilityMismatch', label: '能力不匹配', attempted: false, probe: 'text-minimal', probeLabel: '最小文本请求' },
    { status: 'Running', label: '测试进行中', attempted: true, probe: 'vision-32x32-png', probeLabel: '最小合成图片请求' },
    { status: 'Cancelled', label: '测试已取消', attempted: true, probe: 'vision-32x32-png', probeLabel: '最小合成图片请求' },
    { status: 'Unknown', label: '结果未确认', attempted: true, probe: 'asr-speech-mp3', probeLabel: '内置短语音转写请求' },
  ]

  it.each(statuses)('$status 显示状态、探测类型和 providerAttempted 文案', async ({
    status, label, attempted, probe, probeLabel,
  }) => {
    fixture.api.connectionTestLatest.mockResolvedValue(result({
      status,
      probe,
      responsePreview: status === 'Succeeded' ? 'OK' : null,
      errorCode: status === 'Succeeded' ? null : 'fixture_error',
      errorMessage: status === 'Succeeded' ? null : '合成错误',
      providerAttempted: attempted,
    }))
    open()

    expect(await screen.findByText(label)).toBeTruthy()
    expect(screen.getByText(probeLabel)).toBeTruthy()
    expect(screen.getByText(attempted
      ? '服务商请求已实际发出。'
      : '本次未发送服务商请求，不产生服务商费用。')).toBeTruthy()
  })

  it('页面不接触或回显已保存密钥，POST 正文不含密钥', async () => {
    const privateModel = {
      ...model,
      apiKey: secret,
      apiKeySecret: secret,
      secret,
    } as unknown as Model
    open(privateModel)
    await waitFor(() => expect(fixture.api.connectionTestLatest).toHaveBeenCalled())

    expect(document.body.textContent).not.toContain(secret)
    expect(screen.getByText(/凭据：已保存，服务端解密后使用，不会回显/)).toBeTruthy()
    await userEvent.click(screen.getByRole('checkbox', { name: /我已核对模型、地址与能力/ }))
    fixture.api.testConnection.mockResolvedValue(result({ replayed: false }))
    await userEvent.click(screen.getByRole('button', { name: '开始测试' }))
    expect(await screen.findByText('连接成功')).toBeTruthy()

    const body = fixture.api.testConnection.mock.calls[0]?.[1] as Record<string, unknown>
    expect(JSON.stringify(body)).not.toContain(secret)
    expect(Object.keys(body).sort()).toEqual(['capability', 'clientRequestId', 'executionMode', 'expectedRevision'])
    expect(document.body.textContent).not.toContain(secret)
  })

  it('没有可测试能力时阻止发起请求', async () => {
    fixture.api.connectionTestLatest.mockResolvedValue(null)
    open({ ...model, capabilities: [] as Capability[] })
    await waitFor(() => expect(fixture.api.connectionTestLatest).toHaveBeenCalled())

    expect(await screen.findByText('该配置没有可测试能力，请先编辑并保存能力。')).toBeTruthy()
    expect((screen.getByRole('button', { name: '开始测试' }) as HTMLButtonElement).disabled).toBe(true)
    expect(fixture.api.testConnection).not.toHaveBeenCalled()
  })
})
