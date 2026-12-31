import { expect, it } from 'vitest'
import { presentNoteDerivedIssue } from './issue-presentation'
import type { NoteDerivedTask } from './api'

type Issue = NoteDerivedTask['issues'][number]

const issue = (code: string, stepKey?: string): Issue => ({
  code,
  message: '仅供诊断的原始内容',
  ...(stepKey ? { stepKey } : {}),
})

it('maps confirmed note material and transcription issues to user recovery routes', () => {
  expect(presentNoteDerivedIssue(issue('markdown_unreadable'))).toMatchObject({
    explanation: '这次任务固定的笔记正文无法完整读取，整理未继续。',
    recovery: 'open-note',
  })
  expect(presentNoteDerivedIssue(issue('asr_required'))).toMatchObject({
    explanation: '开始整理前还需要完成这篇笔记的录音转写。',
    recovery: 'open-asr',
  })
})

it('keeps receipt recovery to reconciliation and offers explicit step selection for other failed steps', () => {
  expect(presentNoteDerivedIssue(issue('receipt_unavailable'))).toMatchObject({
    recovery: 'refresh',
    nextStep: expect.stringContaining('不会自动再次发送模型请求'),
  })
  expect(presentNoteDerivedIssue(issue('provider_issue_code', 'record-synthesis'))).toMatchObject({
    recovery: 'retry-step',
    nextStep: expect.stringContaining('可能产生的费用'),
  })
})

it('routes fixed-material and model-target failures to a recovery that can address their cause', () => {
  expect(presentNoteDerivedIssue(issue('material_changed'))).toMatchObject({
    explanation: '任务使用的笔记材料已变化，不能继续沿用旧材料生成结果。',
    recovery: 'open-note',
  })
  expect(presentNoteDerivedIssue(issue('destination_unavailable'))).toMatchObject({
    recovery: 'refresh',
    nextStep: expect.stringContaining('联系管理员'),
  })
  expect(presentNoteDerivedIssue(issue('audio_context_not_allowed'))).toMatchObject({
    recovery: 'refresh',
    explanation: expect.stringContaining('服务端未授权'),
    nextStep: expect.stringContaining('联系管理员'),
  })
})

it('routes initial audio and image planning limits to note-material correction', () => {
  for (const code of [
    'audio_batch_limit',
    'audio_batch_no_valid_slices',
    'audio_evidence_budget_insufficient',
    'audio_slice_limit',
    'audio_total_budget_exceeded',
    'audio_batch_slice_too_large',
    'vision_batch_limit',
    'audio_context_unreadable',
    'audio_context_changed',
    'audio_context_fingerprint_mismatch',
    'audio_context_too_large',
  ]) {
    expect(presentNoteDerivedIssue(issue(code))).toMatchObject({
      recovery: 'open-note',
      nextStep: expect.stringContaining('打开笔记'),
    })
  }
})

it('directs oversized synthesis prompts to the available organization controls', () => {
  expect(presentNoteDerivedIssue(issue('analysis_input_too_large'))).toMatchObject({
    recovery: 'open-organize',
    nextStep: expect.stringContaining('调整本篇整理方式'),
  })
})

it('offers explicit step recovery for oversized model output and safe reconciliation for uncertain receipts', () => {
  expect(presentNoteDerivedIssue(issue('vision_evidence_too_large', 'image-batch:0001'))).toMatchObject({
    recovery: 'retry-step',
    nextStep: expect.stringContaining('可能产生的费用'),
  })
  expect(presentNoteDerivedIssue(issue('synthesis_output_mismatch', 'record-synthesis'))).toMatchObject({
    recovery: 'refresh',
    nextStep: expect.stringContaining('不会自动再次发送模型请求'),
  })
})
