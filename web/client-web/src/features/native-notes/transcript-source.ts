import type { NoteSearchTarget } from '@/features/search/note-result-target'
import { noteSearchTextMatches } from '@/features/search/note-result-target'
import type { NativeNotesClient, NoteAsrSegments, NoteAsrTask } from './api'

export interface TranscriptSourceInput {
  noteId: string
  versionId: string
  target: NoteSearchTarget
}

export interface TranscriptSourceOk {
  status: 'ok'
  taskId: string
  segmentIndex: number
  evidenceId: string | null
  text: string
}

export interface TranscriptSourceUnavailable {
  status: 'unavailable'
  taskId: string | null
  message: string
}

export interface TranscriptSourceNoMatch {
  status: 'no_match'
  taskId: string | null
  message: string
}

export type TranscriptSourceResult =
  | TranscriptSourceOk
  | TranscriptSourceUnavailable
  | TranscriptSourceNoMatch

type TaskResolution =
  | { status: 'ok'; task: NoteAsrTask }
  | { status: 'unavailable'; taskId: string | null; message: string }

const SEGMENT_PAGE_SIZE = 20

/**
 * Resolve a transcript search hit to the exact current-version ASR segment.
 *
 * New locations carry taskId + zero-based segmentIndex. Legacy locations only
 * carry index=0, which the provider may use for multiple successful segments;
 * in that case we only locate a segment when the current task exposes exactly
 * one readable transcript containing the query. Anything else is reported as
 * unavailable instead of guessing or claiming the note has no match.
 */
export async function loadTranscriptSource(
  api: NativeNotesClient,
  input: TranscriptSourceInput,
  signal?: AbortSignal,
): Promise<TranscriptSourceResult> {
  const task = await resolveTask(api, input, signal)
  if (task.status !== 'ok') return task

  if (input.target.sourceSegmentIndex !== undefined && input.target.sourceSegmentIndex !== null) {
    const segment = await readSegment(api, task.task.taskId, input.target.sourceSegmentIndex, signal)
    if (!segment) {
      return unavailable(task.task.taskId, '命中的转写分片已不存在；未执行定位。')
    }
    return locateSegment(segment, input.target, task.task.taskId)
  }

  const legacyIndex = input.target.index
  if (legacyIndex !== null && legacyIndex > 0) {
    const segment = await readSegment(api, task.task.taskId, legacyIndex - 1, signal)
    if (!segment) {
      return unavailable(task.task.taskId, '命中的转写分片已不存在；未执行定位。')
    }
    return locateSegment(segment, input.target, task.task.taskId)
  }

  const segments = await readAllSegments(api, task.task.taskId, signal)
  const readable = segments.filter((segment) => Boolean(segment.transcript?.trim()))
  if (!readable.length) {
    return unavailable(task.task.taskId, '当前版本的转写任务没有可读取的分片文字。')
  }

  if (input.target.sourceEvidenceId) {
    const evidence = readable.find((segment) => segment.evidenceId === input.target.sourceEvidenceId)
    if (!evidence) {
      return unavailable(task.task.taskId, '命中的转写回执身份与当前分片不一致；未执行定位。')
    }
    return locateSegment(evidence, input.target, task.task.taskId)
  }

  const matching = readable.filter((segment) =>
    noteSearchTextMatches(segment.transcript ?? '', input.target.query))
  if (matching.length === 1) {
    return locateSegment(matching[0]!, input.target, task.task.taskId)
  }
  if (matching.length > 1) {
    return unavailable(
      task.task.taskId,
      `旧命中的 index=0 可对应 ${matching.length} 个转写分片，缺少来源身份，无法唯一定位。`,
    )
  }
  return {
    status: 'no_match',
    taskId: task.task.taskId,
    message: '当前版本的转写已不包含该关键词，命中位置可能已更新。',
  }
}

async function resolveTask(
  api: NativeNotesClient,
  input: TranscriptSourceInput,
  signal?: AbortSignal,
): Promise<TaskResolution> {
  if (input.target.sourceVersionId && input.target.sourceVersionId !== input.versionId) {
    return unavailable(null, '命中来自另一个内容版本，当前阅读版本已更新；请按当前内容核对。')
  }

  if (input.target.sourceTaskId) {
    const task = await api.asrTask(input.target.sourceTaskId, signal)
    if (task.noteId !== input.noteId || task.versionId !== input.versionId) {
      return unavailable(task.taskId, '命中的转写任务不属于当前笔记版本；未执行定位。')
    }
    return { status: 'ok', task }
  }

  const processing = await api.processingStatus(input.noteId, input.versionId, signal)
  if (processing.asr?.taskId) {
    const task = await api.asrTask(processing.asr.taskId, signal)
    if (task.noteId !== input.noteId || task.versionId !== input.versionId) {
      return unavailable(task.taskId, '当前版本的转写任务身份不一致；未执行定位。')
    }
    return { status: 'ok', task }
  }

  const tasks = await api.asrTasks(signal)
  const exact = tasks.filter((task) =>
    task.noteId === input.noteId && task.versionId === input.versionId)
  if (exact.length === 1) return { status: 'ok', task: exact[0]! }
  if (exact.length > 1) {
    return unavailable(null, '当前版本有多个转写任务且命中未带任务身份，无法唯一定位。')
  }
  return unavailable(null, '当前版本没有可核对的转写任务。')
}

function locateSegment(
  segment: NoteAsrSegments['items'][number],
  target: NoteSearchTarget,
  taskId: string,
): TranscriptSourceResult {
  if (target.sourceEvidenceId && segment.evidenceId !== target.sourceEvidenceId) {
    return unavailable(taskId, '命中的转写回执身份与当前分片不一致；未执行定位。')
  }
  const text = segment.transcript ?? ''
  if (!text.trim()) {
    return unavailable(taskId, '命中的转写分片没有可读取的文字；未执行定位。')
  }
  if (!noteSearchTextMatches(text, target.query)) {
    return {
      status: 'no_match',
      taskId,
      message: '当前转写分片已不包含该关键词，命中位置可能已更新。',
    }
  }
  return {
    status: 'ok',
    taskId,
    segmentIndex: segment.index,
    evidenceId: segment.evidenceId ?? null,
    text,
  }
}

async function readSegment(
  api: NativeNotesClient,
  taskId: string,
  segmentIndex: number,
  signal?: AbortSignal,
): Promise<NoteAsrSegments['items'][number] | null> {
  const page = await api.asrSegments(taskId, segmentIndex, 1, signal)
  return page.items.find((segment) => segment.index === segmentIndex) ?? null
}

async function readAllSegments(
  api: NativeNotesClient,
  taskId: string,
  signal?: AbortSignal,
): Promise<NoteAsrSegments['items']> {
  const items: NoteAsrSegments['items'] = []
  let offset = 0
  for (let pageCount = 0; pageCount < 10_000; pageCount += 1) {
    const page = await api.asrSegments(taskId, offset, SEGMENT_PAGE_SIZE, signal)
    items.push(...page.items)
    offset += page.items.length
    if (page.items.length === 0 || offset >= page.total) break
  }
  return items
}

function unavailable(
  taskId: string | null,
  message: string,
): TranscriptSourceUnavailable {
  return { status: 'unavailable', taskId, message }
}
