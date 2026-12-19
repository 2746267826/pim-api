import { ApiError, type BrowserRequestSession } from '@/api/client'
import { noteDerivedApi } from '@/features/ai/note-derived/api'
import { bindNativeNotesApi } from '@/features/native-notes/api'
import { parseMaterialVersion, sha256Hex, type NoteMaterialUpload, type ParsedNoteMaterial } from '@/features/native-notes/material-model'
import { getHostSession } from '@/lib/host-session'
import { getNativeNoteDetail, type NativeNoteDetail, type UnifiedRecycleBinItem } from './api'

export type RecycledArtifact = NativeNoteDetail['derivedArtifacts'][number]
export type RecycledNoteReader = ReturnType<typeof bindRecycledNoteReader>
export type RecycledMaterial = { upload: NoteMaterialUpload; parsed: ParsedNoteMaterial }
export type TranscriptTask = { taskId: string; attemptId?: string | null }

const mediaTypes = new Map([
  ['Photo:jpg', 'image/jpeg'], ['Photo:png', 'image/png'], ['Photo:webp', 'image/webp'],
  ['InkPreview:png', 'image/png'], ['AudioChunk:wav', 'audio/wav'], ['AudioChunk:opus', 'audio/ogg'],
])

// A server head remains authoritative even if a newer generation candidate exists.
export function displayedResult(artifact: RecycledArtifact, currentVersionId?: string | null) {
  if (artifact.headVersionId) {
    return artifact.versions.find((version) => version.versionId === artifact.headVersionId && version.isHead)
  }
  return artifact.versions.find((version) => version.sourceVersionId === currentVersionId
    && version.author === 'Model' && !version.hasConflict && !version.isHead)
}

export function bindRecycledNoteReader(item: UnifiedRecycleBinItem, session: BrowserRequestSession | null) {
  const handshake = session ? null : getHostSession()?.handshake
  function assertActive() {
    const active = session ? session.isCurrent() : handshake?.authenticated && getHostSession()?.handshake === handshake
    if (!active) throw new DOMException('登录会话已切换', 'AbortError')
  }
  const api = bindNativeNotesApi({ assertActive, getBrowserSession: () => session })

  return {
    async detail(signal: AbortSignal) {
      const note = await getNativeNoteDetail(item.id, true, {
        signal, assertActive, browserSession: session ?? undefined,
      })
      if (note.noteId !== item.id || note.status !== 'Recycled' || (item.revision && note.revision !== item.revision)) {
        throw new ApiError('回收项已变化', 40901, 409)
      }
      // MCP always includes the current version in its bounded window. A first upload
      // can instead have only its saved input and manifest, with no current version.
      const source = note.currentVersionId
        ? note.current ?? note.versions.find((version) => version.versionId === note.currentVersionId)
        : note.versions[0]
      if (source && (source.noteId !== item.id || (note.currentVersionId && source.versionId !== note.currentVersionId))) {
        throw new ApiError('材料与回收项不一致', 40901, 409)
      }
      return { note, versionId: note.currentVersionId ?? source?.versionId }
    },

    async material(versionId: string, signal: AbortSignal) {
      const material = await api.version(versionId, signal)
      const { upload } = material
      if (upload.noteId !== item.id || upload.versionId !== versionId
        || !['Uploaded', 'Conflict', 'Uploading'].includes(upload.phase)) {
        throw new Error('原稿与回收项不一致')
      }
      return { upload, parsed: parseMaterialVersion(material) }
    },

    async media({ upload, parsed }: RecycledMaterial, index: number, signal: AbortSignal) {
      const file = upload.files[index]
      const expected = parsed.manifestFiles[index]
      if (upload.noteId !== item.id || upload.phase === 'Uploading' || file?.index !== index || !expected
        || file.path !== expected.path || file.kind !== expected.kind || file.sha256 !== expected.sha256
        || file.sizeBytes !== expected.sizeBytes) {
        throw new Error('材料尚不可读')
      }
      const type = mediaTypes.get(file.kind + ':' + file.path.split('.').at(-1)?.toLowerCase())
      if (!type) throw new Error('暂不支持预览此材料')
      const bytes = await api.fileBytes(upload.versionId, index, signal)
      if (bytes.length !== file.sizeBytes || await sha256Hex(bytes) !== file.sha256.toLowerCase()) {
        throw new Error('材料校验失败')
      }
      assertActive()
      return new Blob([bytes.buffer], { type })
    },

    async result(artifact: RecycledArtifact, version: RecycledArtifact['versions'][number], signal: AbortSignal) {
      assertActive()
      const result = await noteDerivedApi.version(artifact.artifactId, version.versionId, signal)
      assertActive()
      if (result.artifactId !== artifact.artifactId || result.kind !== artifact.kind
        || result.versionId !== version.versionId || result.sourceVersionId !== version.sourceVersionId
        || result.contentSha256 !== version.contentSha256 || result.isHead !== version.isHead
        || result.author !== version.author || result.hasConflict !== version.hasConflict) {
        throw new Error('整理结果已变化')
      }
      if (await sha256Hex(new TextEncoder().encode(result.contentMarkdown)) !== result.contentSha256.toLowerCase()) {
        throw new Error('整理结果校验失败')
      }
      assertActive()
      return result.contentMarkdown
    },

    async transcriptTask(versionId: string, signal: AbortSignal): Promise<TranscriptTask | null> {
      // The MCP chain omits task identifiers. Only use the canonical task for this note and material.
      const tasks = await api.asrTasks(signal)
      const task = tasks.find((candidate) => candidate.noteId === item.id && candidate.versionId === versionId
        && candidate.isCanonicalInitial && (!candidate.canonicalInitialTaskId || candidate.canonicalInitialTaskId === candidate.taskId))
      return task ? { taskId: task.taskId, attemptId: task.attemptId } : null
    },

    async transcriptPage({ taskId, attemptId }: TranscriptTask, offset: number, signal: AbortSignal) {
      const page = await api.asrSegments(taskId, offset, 20, signal)
      const next = offset + page.items.length
      if (page.offset !== offset || next > page.total || (next === offset && next < page.total)) {
        throw new Error('转写分页已变化')
      }
      return {
        // Routed tasks require accepted evidence. Only legacy tasks rely on the succeeded log alone.
        segments: page.items.filter((segment) => segment.status === 'Succeeded'
          && (!attemptId || segment.evidenceId) && segment.transcript?.trim())
          .map(({ index, transcript }) => ({ index, transcript })),
        next: next < page.total ? next : undefined,
      }
    },
  }
}
