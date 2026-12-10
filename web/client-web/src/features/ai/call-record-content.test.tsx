// @vitest-environment jsdom
import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import type { CallDetail } from './api'
import { CallRecordContent } from './call-record-content'

vi.mock('./asr-call', () => ({ CallAudio: ({ label }: { label: string }) => <span>{label}</span> }))
vi.mock('./asr-result-insights', () => ({ AsrResultInsights: () => null }))
const row: CallDetail = {
  id: 'j03-log', userId: 'j03-owner', model: '合成模型', purpose: 'ai.text-call', module: 'system',
  sourceObjectType: 'note', sourceObjectId: '合成笔记', provider: 'fixture', correlationId: 'j03',
  status: 'Failed', attemptNumber: 1, maxAttempts: 1, startedAt: '2026-12-01T00:00:00Z',
  requestMessagesJson: '[{"role":"user","content":"合成提示"}]', requestPayloadJson: '{"n":9007199254740993}',
  responseText: '已保存的部分内容', responseRawJson: '{"partial":true}', metadataJson: '{}',
  schemaValidationErrorsJson: '[]', usage: {},
}
afterEach(cleanup)

it.each([
  ['{', '请求正文捕获：未记录 · 回复完整性：未记录'],
  ['{"requestBodyCaptured":true,"responseBodyComplete":false}', '请求正文捕获：已捕获 · 回复完整性：未完整保存'],
  ['{"requestBodyCaptured":false,"responseTooLarge":true}', '请求正文捕获：未捕获 · 回复完整性：超过 4 MiB，未完整保存'],
])('按捕获证据展示状态，并保留已有回复和原始数据 %s', (metadataJson, expected) => {
  render(<CallRecordContent row={{ ...row, metadataJson }} viewer="j03-owner" />)
  expect(screen.getByText(expected)).toBeTruthy()
  expect((screen.getByLabelText('实际回复') as HTMLTextAreaElement).value).toBe(row.responseText)
  expect(screen.getByText(row.requestPayloadJson)).toBeTruthy()
})

it('URL 预检与持久 ASR 任务分别标记快照来源', () => {
  const metadataJson = JSON.stringify({ requestBodyCaptured: true, responseBodyComplete: true,
    urlPreflightVerified: true, providerFetchVerified: false, urlPreflightSha256: 'a'.repeat(64) })
  const view = render(<CallRecordContent row={{ ...row, purpose: 'ai.asr-url-call', metadataJson }} viewer="j03-owner" />)
  expect(screen.getByText(/PIM 预检：已核验 · 服务商读取字节：未核验/)).toBeTruthy()
  expect(screen.getByText('PIM 预检音频')).toBeTruthy()
  expect(screen.getByText(/解析快照，未保存原始正文/)).toBeTruthy()
  view.rerender(<CallRecordContent row={{ ...row, purpose: 'ai.asr-job', metadataJson }} viewer="j03-owner" />)
  expect(screen.getByText(/任务意图快照，实际请求正文未确认 · 回复完整性：原始回复完整性未确认/)).toBeTruthy()
})
