import { Label, Textarea } from '@/components/ui'
import { useMemo } from 'react'
import type { CallDetail } from './api'
import { CallAudio } from './asr-call'
import { AsrResultInsights } from './asr-result-insights'
import { CallImages } from './vision-call'

function jsonObject(json: string | null | undefined): Record<string, unknown> {
  if (!json) return {}
  try {
    const value: unknown = JSON.parse(json)
    return value !== null && typeof value === 'object' && !Array.isArray(value) ? value as Record<string, unknown> : {}
  } catch {
    return {}
  }
}
const flag = (value: unknown, yes: string, no: string) =>
  value === true ? yes : value === false ? no : '—'
const field = (value: unknown) => typeof value === 'string' || typeof value === 'number' ? value : '—'

const roleNames: Record<string, string> = { system: '系统提示', developer: '开发者提示', user: '用户提示', assistant: '助手消息', tool: '工具消息' }
const batchSubmissionNames: Record<string, string> = {
  uploading: '上传输入文件', creating: '创建批次', accepted: '已受理', polled: '等待结果',
  terminal: '已结束', unknown: '创建结果未确认', rejected: '创建被拒绝', not_submitted: '未创建批次',
}

export function BatchCallControl({ metadataJson }: { metadataJson: string | null | undefined }) {
  const meta = jsonObject(metadataJson)
  if (meta.probe !== 'asr-batch-single-audio') return null
  const submissionState = typeof meta.submissionState === 'string' ? meta.submissionState : ''
  return <section aria-label="Batch 提交信息" className="space-y-1 rounded-ctl border border-border p-3 text-xs text-text-3">
    <h3 className="text-sm font-semibold text-text-1">Batch 提交信息</h3>
    <p>状态：{batchSubmissionNames[submissionState] ?? (submissionState || '未知')}</p>
    <p className="break-all">批次名称：{field(meta.batchName)} · 输入文件 ID：{field(meta.inputFileId)}</p>
    {typeof meta.batchId === 'string' && <p className="break-all">服务商批次 ID：{meta.batchId}</p>}
    {submissionState === 'unknown' && <p>保留这些原提交标识以便在服务商控制台核对。请勿用新请求标识重复提交。</p>}
  </section>
}

function readMessages(json: string | null | undefined) {
  if (!json) return null
  try {
    const values: unknown = JSON.parse(json)
    if (!Array.isArray(values) || values.length === 0) return null
    const messages: { role: string; parts: string[] }[] = []
    for (const message of values) {
      if (typeof message?.role !== 'string') return null
      const parts: string[] = []
      if (typeof message.content === 'string') parts.push(message.content)
      else if (Array.isArray(message.content)) {
        for (const part of message.content) {
          if (part?.type === 'text' && typeof part.text === 'string') parts.push(part.text)
          else if (part?.type === 'image_url' && typeof part.image_url?.url === 'string' &&
              part.image_url.url.startsWith('pim-ai-image:')) parts.push('图片引用 ' + part.image_url.url)
          else if (part?.type === 'input_audio' && typeof part.input_audio?.data === 'string' &&
              part.input_audio.data.startsWith('pim-ai-audio:')) parts.push('音频引用 ' + part.input_audio.data)
          else return null
        }
      } else return null
      messages.push({ role: message.role, parts })
    }
    return messages
  } catch {
    return null
  }
}

function capture(row: CallDetail, meta: Record<string, unknown>) {
  if (row.purpose === 'ai.asr-url-call') {
    return { request: '脱敏请求快照', response: '解析快照，未保存原始正文' }
  }
  if (row.purpose === 'ai.asr-job') {
    const captureState = (value: unknown) => value === true ? '已捕获' : value === false ? '未捕获' : '历史记录未核实'
    return { request: captureState(meta.requestBodyCaptured), response: meta.responseTooLarge === true
      ? '超过 4 MiB，未完整保存' : captureState(meta.responseBodyComplete) }
  }
  return {
    request: flag(meta.requestBodyCaptured, '已捕获', '未捕获'),
    response: meta.responseTooLarge === true ? '超过 4 MiB，未完整保存'
      : flag(meta.responseBodyComplete, '完整', '未完整保存'),
  }
}

export function CallRecordContent({ row, viewer, allowMaterials = true }: {
  row: CallDetail
  viewer: string
  allowMaterials?: boolean
}) {
  const messages = useMemo(() => readMessages(row.requestMessagesJson), [row.requestMessagesJson])
  const meta = jsonObject(row.metadataJson)
  const evidence = capture(row, meta)
  const isUrl = row.purpose === 'ai.asr-url-call'
  const asr = isUrl || row.purpose === 'ai.asr-call' || row.purpose === 'ai.asr-job'
  const vision = row.purpose === 'ai.vision-call' || meta.recordFormat === 'sdk-vision-v1'
  const running = row.status === 'Running'
  return <>
    <BatchCallControl metadataJson={row.metadataJson} />
    <p className="break-all text-xs text-text-3">用途：{row.purpose} · 记录格式：{field(meta.recordFormat)}</p>
    <p className="text-xs text-text-3">请求正文捕获：{evidence.request} · 回复完整性：{evidence.response}</p>
    <p className="text-xs text-text-3">尝试发送：{flag(meta.providerAttempted, '是', '否')} · 结束原因：{row.finishReason ?? '—'}</p>
    {row.errorMessage && <p role="alert" className="rounded-ctl bg-surface p-3 text-sm text-text-2">{row.errorMessage}</p>}
    {row.contentRedacted && <p className="text-xs text-text-3">本条记录已遮盖敏感内容。</p>}
    <section aria-label="提示词与材料" className="space-y-2">
      <h3 className="text-sm font-semibold">提示词与材料</h3>
      <p className="break-all text-xs text-text-3">来源：{row.sourceObjectType || '—'} · {row.sourceObjectId || '—'}</p>
      {messages ? messages.map((message, i) => <div key={i} className="space-y-1">
        <h4 className="text-xs font-medium text-text-2">{Object.hasOwn(roleNames, message.role) ? roleNames[message.role] : message.role}</h4>
        {message.parts.map((part, j) => <pre key={j} className="max-h-64 overflow-auto whitespace-pre-wrap break-words text-sm">{part}</pre>)}
      </div>) : <pre className="max-h-64 overflow-auto whitespace-pre-wrap break-words text-sm">{row.requestMessagesJson || '—'}</pre>}
      {vision && allowMaterials && <CallImages logId={row.id} owner={row.userId} viewer={viewer} running={running} />}
      {isUrl && <p className="break-all text-xs text-text-3">PIM 预检：{flag(meta.urlPreflightVerified, '已核验', '未核验')} · 服务商读取字节：{flag(meta.providerFetchVerified, '已核验', '未核验')} · 预检 SHA256：{field(meta.urlPreflightSha256)}</p>}
      {asr && allowMaterials && <CallAudio key={`${row.id}/${running}`} logId={row.id} owner={row.userId} viewer={viewer}
        running={running} label={isUrl ? 'PIM 预检音频' : '本次原音频'} />}
      {meta.recordFormat === 'sdk-audio-v1' && Array.isArray(meta.audioInputsSha256) && <div className="text-xs text-text-3">
        <p className="break-all">来源笔记 {field(meta.audioContextNoteId)} · 材料版本 {field(meta.audioContextSourceVersionId)}</p>
        <ol className="list-decimal pl-5">{meta.audioInputsSha256.map((hash, index) =>
          <li key={index} className="break-all">来源 SHA256 {field(hash)}</li>)}</ol>
        <p>此记录仅提供有序来源指纹。</p>
      </div>}
    </section>
    <section className="space-y-2">
      <h3 className="text-sm font-semibold">模型回复</h3>
      <Label htmlFor="ai-record-reply">实际回复</Label>
      <Textarea id="ai-record-reply" readOnly rows={6} value={row.responseText ?? '—'} />
      {asr && <>
        <p className="text-xs text-text-3">ASR 预设 {field(meta.asrPresetId)} · 版本 {field(meta.asrPresetVersion)} · 语言 {field(meta.language)} · 服务商报告时长 {typeof meta.reportedAudioSeconds === 'number' ? `${meta.reportedAudioSeconds} 秒` : '未知'}</p>
        <p className="text-xs text-text-3">中断来源 {field(meta.abortSource)} · 结果已知 {flag(meta.outcomeKnown, '是', '否')} · 网关状态 {field(meta.gatewayStatus)} · 服务商状态 {field(meta.upstreamStatus)} · 输出上限 {field(meta.maxOutputTokens)} token</p>
        {!isUrl && <AsrResultInsights rawJson={row.responseRawJson} metadataJson={row.metadataJson} />}
      </>}
    </section>
    <details className="text-xs text-text-3">
      <summary className="cursor-pointer">原始数据</summary>
      <div className="mt-2 space-y-2">
        <p className="break-all">模型 {row.model} · 配置修订 {row.modelRevision ?? '—'} · {row.modelEndpoint ?? '—'}</p>
        <p className="break-all">客户端请求标识：{row.clientRequestId ?? '—'} · 尝试 {row.attemptNumber ?? '—'} / {row.maxAttempts ?? '—'}</p>
        <Label htmlFor="ai-record-messages">请求消息与上下文</Label>
        <Textarea id="ai-record-messages" className="font-mono text-xs" readOnly rows={5} value={row.requestMessagesJson || '—'} />
        <h4>已保存的请求快照</h4>
        <pre className="max-h-64 overflow-auto whitespace-pre-wrap break-words">{row.requestPayloadJson || '—'}</pre>
        <h4>已保存的回复快照</h4>
        <pre className="max-h-64 overflow-auto whitespace-pre-wrap break-words">{row.responseRawJson || '—'}</pre>
      </div>
    </details>
  </>
}
