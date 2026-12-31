import type { NoteDerivedTask } from './api'

type NoteDerivedIssue = NoteDerivedTask['issues'][number]

export type NoteDerivedIssueRecovery =
  | 'refresh'
  | 'open-note'
  | 'open-asr'
  | 'open-organize'
  | 'retry-step'

export interface NoteDerivedIssuePresentation {
  explanation: string
  nextStep: string
  recovery: NoteDerivedIssueRecovery
}

const fixedAudioIssueCodes = new Set([
  'audio_context_invalid',
  'audio_context_unavailable',
  'audio_context_unreadable',
  'audio_context_changed',
  'audio_context_fingerprint_mismatch',
  'audio_context_duplicate',
  'audio_context_duplicate_ordinal',
  'audio_batch_no_valid_slices',
])

const audioLimitIssueCodes = new Set([
  'audio_batch_limit',
  'audio_evidence_budget_insufficient',
  'audio_slice_limit',
  'audio_slice_too_large',
  'audio_context_too_large',
  'audio_total_budget_exceeded',
  'audio_batch_slice_too_large',
  'audio_batch_too_large',
  'audio_batch_invalid',
  'audio_batch_prompt_too_large',
])

const imageLimitIssueCodes = new Set([
  'vision_batch_limit',
  'vision_batch_too_large',
  'vision_batch_invalid',
  'vision_prompt_too_large',
  'image_size_limit',
])

export function presentNoteDerivedIssue(issue: NoteDerivedIssue): NoteDerivedIssuePresentation {
  const code = issue.code.toLowerCase()
  if (code === 'asr_required') {
    return {
      explanation: '开始整理前还需要完成这篇笔记的录音转写。',
      nextStep: '完成或恢复转写后，返回此页刷新任务状态。',
      recovery: 'open-asr',
    }
  }
  if (code === 'audio_batch_output_mismatch') {
    return {
      explanation: '录音整理结果未通过完整性核对，这一步没有被标记为成功。',
      nextStep: '可选择对应失败步骤恢复；发送前请确认处理范围和可能产生的费用。',
      recovery: 'retry-step',
    }
  }
  if (code.includes('output_too_large') || code.includes('evidence_too_large') ||
      code === 'derived_content_too_large') {
    return {
      explanation: '整理步骤返回的内容超过保存范围，已有结果没有被截断。',
      nextStep: '可选择对应失败步骤恢复；发送前请确认处理范围和可能产生的费用。',
      recovery: 'retry-step',
    }
  }
  if (code === 'ai_output_empty') {
    return {
      explanation: '生成服务没有返回可用内容，因此这部分结果没有生成。',
      nextStep: '可选择对应失败步骤恢复；发送前请检查范围并确认可能产生的费用。',
      recovery: 'retry-step',
    }
  }
  if (code === 'audio_context_not_allowed') {
    return {
      explanation: '当前服务端未授权所选生成目标读取这篇笔记的原始录音，相关整理未继续。',
      nextStep: '请联系管理员检查服务端原始录音授权；确认配置后刷新任务状态。',
      recovery: 'refresh',
    }
  }
  if (code.startsWith('asr_') || code.startsWith('transcript_')) {
    return {
      explanation: '录音转写结果与当前笔记材料未能核对完整。',
      nextStep: '查看这篇笔记的转写任务，处理未完成片段后刷新整理状态。',
      recovery: 'open-asr',
    }
  }
  if (code === 'destination_unavailable' || code === 'destination_changed' ||
      code === 'owner_inactive') {
    return {
      explanation: code === 'owner_inactive'
        ? '发起任务的账号当前不可用，处理没有继续。'
        : '当前生成目标不可用或配置已变化，处理没有继续。',
      nextStep: '请联系管理员检查生成目标；配置恢复后刷新任务状态。',
      recovery: 'refresh',
    }
  }
  if (code === 'material_changed' || code === 'material_unavailable' ||
      code.startsWith('markdown_') || code.startsWith('record_version_')) {
    return {
      explanation: code === 'material_changed'
        ? '任务使用的笔记材料已变化，不能继续沿用旧材料生成结果。'
        : code.startsWith('markdown_')
          ? '这次任务固定的笔记正文无法完整读取，整理未继续。'
        : '这次任务使用的笔记材料当前未能完整读取。',
      nextStep: '打开笔记核对并保存当前内容，再用最新内容发起整理。',
      recovery: 'open-note',
    }
  }
  if (fixedAudioIssueCodes.has(code)) {
    return {
      explanation: '笔记中固定的录音材料未能完整读取或核对，整理没有使用不完整的录音。',
      nextStep: '打开笔记检查录音是否完整保存；修复或重新上传录音后，用最新材料发起整理。',
      recovery: 'open-note',
    }
  }
  if (audioLimitIssueCodes.has(code)) {
    return {
      explanation: '录音或关联图片材料超过这次任务可处理的范围，系统没有截断材料。',
      nextStep: '打开笔记核对录音、照片和手写内容，精简不需要的材料后再发起整理。',
      recovery: 'open-note',
    }
  }
  if (imageLimitIssueCodes.has(code)) {
    return {
      explanation: '照片或手写材料超出这次任务可处理的范围，系统没有减少或截断图片。',
      nextStep: '打开笔记核对照片和手写材料；精简材料后再发起整理。',
      recovery: 'open-note',
    }
  }
  if (code === 'record_input_too_large' || code === 'analysis_input_too_large') {
    return {
      explanation: '笔记内容或整理要求超过当前处理输入范围，系统没有截断材料。',
      nextStep: '可调整本篇整理方式或缩短补充要求；需要精简正文时请先打开笔记，再发起新任务。',
      recovery: 'open-organize',
    }
  }
  if (code === 'audio_replayed_in_synthesis' || code === 'audio_replay_unverifiable') {
    return {
      explanation: '录音证据未能通过整理结果核对，这一步没有被标记为成功。',
      nextStep: '可选择对应失败步骤恢复；发送前请确认处理范围和可能产生的费用。',
      recovery: 'retry-step',
    }
  }
  if (code === 'evidence_step_limit') {
    return {
      explanation: '这次整理所需的材料超过当前处理范围，系统没有截断材料。',
      nextStep: '打开笔记检查能否精简或修正材料，再发起新的整理任务。',
      recovery: 'open-note',
    }
  }
  if (code.startsWith('image_') || code === 'vision_image_not_stored' ||
      code.startsWith('ink_preview_')) {
    return {
      explanation: '照片或手写材料当前未能完整读取，整理无法继续。',
      nextStep: '打开笔记核对相关照片或手写内容，再用已保存的材料重新发起整理。',
      recovery: 'open-note',
    }
  }
  if (code.startsWith('audio_context_')) {
    return {
      explanation: '笔记中固定的录音材料未能完整读取或核对。',
      nextStep: '打开笔记检查录音材料；修复后用最新内容发起整理。',
      recovery: 'open-note',
    }
  }
  if (code.includes('receipt') || code.includes('wire') || code.includes('mismatch') ||
      code.includes('checkpoint') || code.startsWith('synthesis_') ||
      code === 'ai_outcome_unknown' || code === 'analysis_record_missing') {
    return {
      explanation: '已保存的处理结果或回执未能通过完整性核对，当前内容不能标记为完整。',
      nextStep: '刷新会重新核对已保存结果，不会自动再次发送模型请求。',
      recovery: 'refresh',
    }
  }
  if (code === 'record_coverage_incomplete') {
    return {
      explanation: '生成总结所需的正文、转写或图片材料尚未全部处理完成。',
      nextStep: '刷新任务状态并处理未完成的前序步骤，再核对生成结果。',
      recovery: 'refresh',
    }
  }
  if (issue.stepKey) {
    return {
      explanation: '生成服务未能完成这一步，已保存的其他内容仍会保留。',
      nextStep: '可选择下方的失败步骤恢复；发送前仍需检查范围并确认可能产生的费用。',
      recovery: 'retry-step',
    }
  }
  return {
    explanation: '笔记处理中的一项材料或结果需要进一步核对，已保存内容仍会保留。',
    nextStep: '刷新任务状态以核对最新结果；若问题仍在，请将诊断信息提供给管理员。',
    recovery: 'refresh',
  }
}
