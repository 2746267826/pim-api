// @vitest-environment jsdom
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { afterEach, expect, it, vi } from 'vitest'
import type { CallDetail } from './api'
import { AiSettingsPage } from './ai-settings-page'
import { AdminAiRequestDetailPage } from './my-ai-calls-page'
import { CallRecordContent } from './call-record-content'

const auth = vi.hoisted(() => ({ user: { id: '99999999-9999-4999-8999-999999999999', role: 'admin' } }))

vi.mock('@/features/auth/auth-context', () => ({ useAuth: () => ({ user: auth.user }) }))
vi.mock('./asr-call', () => ({
  AsrCall: () => null,
  CallAudio: ({ label }: { label: string }) => <span>{label}</span>,
}))
vi.mock('./asr-result-insights', () => ({ AsrResultInsights: () => null }))
const row: CallDetail = {
  id: 'j03-log', userId: 'j03-owner', model: '合成模型', purpose: 'ai.text-call', module: 'system',
  sourceObjectType: 'note', sourceObjectId: '合成笔记', provider: 'fixture', correlationId: 'j03',
  status: 'Failed', attemptNumber: 1, maxAttempts: 1, startedAt: '2026-12-01T00:00:00Z',
  requestMessagesJson: '[{"role":"user","content":"合成提示"}]', requestPayloadJson: '{"n":9007199254740993}',
  responseText: '已保存的部分内容', responseRawJson: '{"partial":true}', metadataJson: '{}',
  schemaValidationErrorsJson: '[]', usage: {},
}
afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

it.each([
  ['{', '请求正文捕获：— · 回复完整性：—'],
  ['{"requestBodyCaptured":true,"responseBodyComplete":false}', '请求正文捕获：已捕获 · 回复完整性：未完整保存'],
  ['{"requestBodyCaptured":false,"responseTooLarge":true}', '请求正文捕获：未捕获 · 回复完整性：超过 4 MiB，未完整保存'],
])('按捕获证据展示状态，并保留已有回复和原始数据 %s', (metadataJson, expected) => {
  render(<CallRecordContent row={{ ...row, metadataJson }} viewer="j03-owner" />)
  expect(screen.getByText(expected)).toBeTruthy()
  expect((screen.getByLabelText('实际回复') as HTMLTextAreaElement).value).toBe('已保存的部分内容')
  expect(screen.getByText('{"n":9007199254740993}')).toBeTruthy()
})

it('缺省字段保持可选并在缺少内容时显示破折号', () => {
  render(<CallRecordContent row={{
    ...row, requestMessagesJson: undefined, requestPayloadJson: undefined, responseRawJson: undefined,
    responseText: undefined, metadataJson: undefined, sourceObjectId: undefined, sourceObjectType: undefined,
    attemptNumber: undefined, maxAttempts: undefined,
  }} viewer="j03-owner" />)
  expect(screen.getByText('请求正文捕获：— · 回复完整性：—')).toBeTruthy()
  expect(screen.getByText('来源：— · —')).toBeTruthy()
  expect(screen.getByText('客户端请求标识：— · 尝试 — / —')).toBeTruthy()
  expect(screen.getByText('模型 合成模型 · 配置修订 — · —')).toBeTruthy()
  expect((screen.getByLabelText('请求消息与上下文') as HTMLTextAreaElement).value).toBe('—')
  expect((screen.getByLabelText('实际回复') as HTMLTextAreaElement).value).toBe('—')
})

it('省略的 HTTP 200 响应经正式详情请求路径显示破折号', async () => {
  const logId = '11111111-1111-4111-8111-111111111111'
  const modelId = '22222222-2222-4222-8222-222222222222'
  const revision = '33333333-3333-4333-8333-333333333333'
  const webOmittedEnvelope = {
    code: 0,
    message: 'success',
    data: {
      id: logId,
      model: 'synthetic-model',
      purpose: 'ai.text-call',
      startedAt: '2026-12-11T05:00:00+00:00',
      status: 'Succeeded',
      usage: { promptTokens: 7, completionTokens: 11, totalTokens: 18, estimatedCost: 0.000123, currency: 'USD' },
      userId: auth.user.id,
    },
    timestamp: '2026-12-11T05:00:00+00:00',
  }
  const json = (data: unknown) => new Response(JSON.stringify({
    code: 0, message: 'success', data, timestamp: '2026-12-11T05:00:00+00:00',
  }), { status: 200, headers: { 'content-type': 'application/json' } })
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const raw = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url
    const path = new URL(raw, 'http://localhost').pathname
    if (path === `/api/v1/ai/requests/${logId}`)
      return new Response(JSON.stringify(webOmittedEnvelope), { status: 200, headers: { 'content-type': 'application/json' } })
    if (path === '/api/v1/ai/requests')
      return json({ items: [{
        id: logId, startedAt: '2026-12-11T05:00:00+00:00', module: 'system', purpose: 'ai.text-call',
        model: 'synthetic-model', modelProfileName: '合成模型', status: 'Succeeded', totalTokens: 18,
        durationMs: null, sourceObjectType: 'note', sourceObjectId: 'synthetic-note', errorSummary: null,
      }], totalCount: 1, page: 1, pageSize: 20, totalPages: 1 })
    if (path === '/api/v1/ai/models')
      return json([{ id: modelId, revision, name: '合成模型', baseUrl: 'https://fixture.invalid/v1/',
        model: 'synthetic-model', enabled: true, capabilities: ['Text'], hasApiKey: true, timeoutSeconds: 60,
        maxOutputTokens: 1024, createdAt: '2026-12-11T05:00:00+00:00', updatedAt: '2026-12-11T05:00:00+00:00' }])
    if (path === '/api/v1/ai/model-settings')
      return json({ revision, enabled: true, textModelId: modelId, visionModelId: null, transcriptionModelId: null })
    if (path === '/api/v1/ai/connections') return json([])
    if (path === '/api/v1/ai/models/connection-tests/latest') return json([])
    return json({})
  })
  vi.stubGlobal('fetch', fetchMock)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: 0 } } })
  render(<MemoryRouter initialEntries={['/settings/ai?tab=history']}>
    <QueryClientProvider client={client}><Routes>
      <Route path="/settings/ai" element={<AiSettingsPage />} />
      <Route path="/settings/ai/requests/:requestId" element={<AdminAiRequestDetailPage />} />
    </Routes></QueryClientProvider>
  </MemoryRouter>)

  await userEvent.click(await screen.findByRole('button', { name: /合成模型/ }))
  await screen.findByRole('heading', { name: 'AI 调用详情' })
  expect(await screen.findByText('请求正文捕获：— · 回复完整性：—')).toBeTruthy()
  expect(screen.getByText('来源：— · —')).toBeTruthy()
  expect(screen.getByText('客户端请求标识：— · 尝试 — / —')).toBeTruthy()
  expect((screen.getByLabelText('请求消息与上下文') as HTMLTextAreaElement).value).toBe('—')
  expect((screen.getByLabelText('实际回复') as HTMLTextAreaElement).value).toBe('—')
  expect(document.body.textContent).not.toContain('undefined')
  expect(screen.queryByText('仅显示排障信息')).toBeNull()
  await waitFor(() => expect(fetchMock.mock.calls.some(([input]) => {
    const raw = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url
    return new URL(raw, 'http://localhost').pathname === `/api/v1/ai/requests/${logId}`
  })).toBe(true))
  client.clear()
})

it('跨账号诊断响应在正式详情页显示固定原因和破折号且不请求材料', async () => {
  const logId = '44444444-4444-4444-8444-444444444444'
  const ownerId = '55555555-5555-4555-8555-555555555555'
  const modelId = '22222222-2222-4222-8222-222222222222'
  const revision = '33333333-3333-4333-8333-333333333333'
  const reason = 'AI 服务当前限流，请稍后重试。'
  const json = (data: unknown) => new Response(JSON.stringify({
    code: 0, message: 'success', data, timestamp: '2026-12-11T05:00:00+00:00',
  }), { status: 200, headers: { 'content-type': 'application/json' } })
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const raw = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url
    const path = new URL(raw, 'http://localhost').pathname
    if (path === `/api/v1/ai/requests/${logId}`)
      return json({
        id: logId, userId: ownerId, purpose: 'ai.vision-call', model: 'synthetic-model',
        status: 'Failed', startedAt: '2026-12-11T05:00:00+00:00',
        initiatedAt: '2026-12-11T04:59:59+00:00', finishedAt: '2026-12-11T05:00:02+00:00',
        durationMs: 25, usage: { promptTokens: 4, completionTokens: 1, totalTokens: 5 },
        errorCode: 'upstream_http_429', errorMessage: reason,
      })
    if (path === '/api/v1/ai/requests')
      return json({ items: [{
        id: logId, startedAt: '2026-12-11T05:00:00+00:00', module: 'system', purpose: 'ai.vision-call',
        model: 'synthetic-model', modelProfileName: '合成模型', status: 'Failed', totalTokens: 5,
        durationMs: 25, sourceObjectType: 'note', sourceObjectId: 'synthetic-note', errorSummary: null,
      }], totalCount: 1, page: 1, pageSize: 20, totalPages: 1 })
    if (path === '/api/v1/ai/models')
      return json([{ id: modelId, revision, name: '合成模型', baseUrl: 'https://fixture.invalid/v1/',
        model: 'synthetic-model', enabled: true, capabilities: ['Text'], hasApiKey: true, timeoutSeconds: 60,
        maxOutputTokens: 1024, createdAt: '2026-12-11T05:00:00+00:00', updatedAt: '2026-12-11T05:00:00+00:00' }])
    if (path === '/api/v1/ai/model-settings')
      return json({ revision, enabled: true, textModelId: modelId, visionModelId: null, transcriptionModelId: null })
    if (path === '/api/v1/ai/connections') return json([])
    if (path === '/api/v1/ai/models/connection-tests/latest') return json([])
    return json({})
  })
  vi.stubGlobal('fetch', fetchMock)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: 0 } } })
  render(<MemoryRouter initialEntries={['/settings/ai?tab=history']}>
    <QueryClientProvider client={client}><Routes>
      <Route path="/settings/ai" element={<AiSettingsPage />} />
      <Route path="/settings/ai/requests/:requestId" element={<AdminAiRequestDetailPage />} />
    </Routes></QueryClientProvider>
  </MemoryRouter>)

  await userEvent.click(await screen.findByRole('button', { name: /合成模型/ }))
  await screen.findByRole('heading', { name: 'AI 调用详情' })
  expect(await screen.findByText(reason)).toBeTruthy()
  expect(screen.getByText(/用途 ai\.vision-call/)).toBeTruthy()
  expect(screen.getByText('归属账号 ' + ownerId)).toBeTruthy()
  expect(screen.getByText(/错误代码：upstream_http_429/)).toBeTruthy()
  expect(screen.getByText(/总 Token 5/)).toBeTruthy()
  expect(screen.getByText('仅显示排障信息')).toBeTruthy()
  expect(screen.queryByText('提示词与材料')).toBeNull()
  expect(document.body.textContent).not.toContain('undefined')
  expect(document.body.textContent).not.toContain('private-marker')
  const paths = fetchMock.mock.calls.map(([input]) => {
    const raw = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url
    return new URL(raw, 'http://localhost').pathname
  })
  expect(paths.some(path => path.includes('/images') || path.includes('/audio'))).toBe(false)
  client.clear()
})

it('跨账号未知错误码在正式详情页不出现，已知公开码仍显示', async () => {
  const unknownLogId = '66666666-6666-4666-8666-666666666666'
  const knownLogId = '77777777-7777-4777-8777-777777777777'
  const ownerId = '55555555-5555-4555-8555-555555555555'
  const modelId = '22222222-2222-4222-8222-222222222222'
  const revision = '33333333-3333-4333-8333-333333333333'
  const fallbackReason = 'AI 调用未成功，请稍后重试。'
  const json = (data: unknown) => new Response(JSON.stringify({
    code: 0, message: 'success', data, timestamp: '2026-12-11T05:00:00+00:00',
  }), { status: 200, headers: { 'content-type': 'application/json' } })
  const detailFor = (id: string, errorCode: string | null, errorMessage: string) => ({
    id, userId: ownerId, purpose: 'ai.asr-call', model: 'synthetic-model',
    status: 'Failed', startedAt: '2026-12-11T05:00:00+00:00',
    initiatedAt: '2026-12-11T04:59:59+00:00', finishedAt: '2026-12-11T05:00:02+00:00',
    durationMs: 25, usage: { promptTokens: 4, completionTokens: 1, totalTokens: 5 },
    ...(errorCode === null ? {} : { errorCode }),
    errorMessage,
  })
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const raw = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url
    const path = new URL(raw, 'http://localhost').pathname
    if (path === `/api/v1/ai/requests/${unknownLogId}`)
      // The server must never emit this unknown code cross-account; if it
      // (or an older server) does, the page must drop it, not render it.
      return json(detailFor(unknownLogId, 'vendor_audio_private_500', fallbackReason))
    if (path === `/api/v1/ai/requests/${knownLogId}`)
      return json(detailFor(knownLogId, 'upstream_http_429', 'AI 服务当前限流，请稍后重试。'))
    if (path === '/api/v1/ai/requests')
      return json({ items: [
        { id: unknownLogId, startedAt: '2026-12-11T05:00:00+00:00', module: 'system', purpose: 'ai.asr-call',
          model: 'synthetic-model', modelProfileName: '合成模型', status: 'Failed', totalTokens: 5,
          durationMs: 25, sourceObjectType: 'note', sourceObjectId: 'synthetic-note', errorSummary: null },
        { id: knownLogId, startedAt: '2026-12-11T05:00:00+00:00', module: 'system', purpose: 'ai.asr-call',
          model: 'synthetic-model', modelProfileName: '合成模型', status: 'Failed', totalTokens: 5,
          durationMs: 25, sourceObjectType: 'note', sourceObjectId: 'synthetic-note', errorSummary: null },
      ], totalCount: 2, page: 1, pageSize: 20, totalPages: 1 })
    if (path === '/api/v1/ai/models')
      return json([{ id: modelId, revision, name: '合成模型', baseUrl: 'https://fixture.invalid/v1/',
        model: 'synthetic-model', enabled: true, capabilities: ['Text'], hasApiKey: true, timeoutSeconds: 60,
        maxOutputTokens: 1024, createdAt: '2026-12-11T05:00:00+00:00', updatedAt: '2026-12-11T05:00:00+00:00' }])
    if (path === '/api/v1/ai/model-settings')
      return json({ revision, enabled: true, textModelId: modelId, visionModelId: null, transcriptionModelId: null })
    if (path === '/api/v1/ai/connections') return json([])
    if (path === '/api/v1/ai/models/connection-tests/latest') return json([])
    return json({})
  })
  vi.stubGlobal('fetch', fetchMock)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: 0 } } })
  render(<MemoryRouter initialEntries={['/settings/ai?tab=history']}>
    <QueryClientProvider client={client}><Routes>
      <Route path="/settings/ai" element={<AiSettingsPage />} />
      <Route path="/settings/ai/requests/:requestId" element={<AdminAiRequestDetailPage />} />
    </Routes></QueryClientProvider>
  </MemoryRouter>)

  const historyButtons = await screen.findAllByRole('button', { name: /合成模型/ })
  await userEvent.click(historyButtons[0]!)
  await screen.findByRole('heading', { name: 'AI 调用详情' })
  expect(await screen.findByText(fallbackReason)).toBeTruthy()
  expect(document.body.textContent).not.toContain('vendor_audio_private_500')
  expect(document.body.textContent).not.toContain('错误代码')
  expect(screen.getByText('仅显示排障信息')).toBeTruthy()
  expect(document.querySelector('textarea, img, audio')).toBeNull()
  await userEvent.click(screen.getByRole('button', { name: '返回调用记录' }))

  await userEvent.click((await screen.findAllByRole('button', { name: /合成模型/ }))[1]!)
  await screen.findByRole('heading', { name: 'AI 调用详情' })
  expect(await screen.findByText(/错误代码：upstream_http_429/)).toBeTruthy()
  expect(screen.getByText('AI 服务当前限流，请稍后重试。')).toBeTruthy()
  expect(document.querySelector('textarea, img, audio')).toBeNull()
  const paths = fetchMock.mock.calls.map(([input]) => {
    const raw = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url
    return new URL(raw, 'http://localhost').pathname
  })
  expect(paths.some(path => path.includes('/images') || path.includes('/audio'))).toBe(false)
  client.clear()
})

it('URL 预检与持久 ASR 任务分别标记快照来源', () => {
  const metadataJson = JSON.stringify({ requestBodyCaptured: true, responseBodyComplete: true,
    urlPreflightVerified: true, providerFetchVerified: false, urlPreflightSha256: 'a'.repeat(64) })
  const view = render(<CallRecordContent row={{ ...row, purpose: 'ai.asr-url-call', metadataJson }} viewer="j03-owner" />)
  expect(screen.getByText(/PIM 预检：已核验 · 服务商读取字节：未核验/)).toBeTruthy()
  expect(screen.getByText('PIM 预检音频')).toBeTruthy()
  expect(screen.getByText(/解析快照，未保存原始正文/)).toBeTruthy()
  view.rerender(<CallRecordContent row={{ ...row, purpose: 'ai.asr-job', metadataJson }} viewer="j03-owner" />)
  expect(screen.getByText(/请求正文捕获：已捕获 · 回复完整性：已捕获/)).toBeTruthy()
})
