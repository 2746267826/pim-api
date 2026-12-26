import type { components } from '@/api/generated/native-notes'
import { deriveStrokeId, parseInkDocument, type InkDocument } from './ink-document'
import { renderInkPreview } from './ink-preview'
import { extractJsonValue, replaceJsonObjectProperties, splitJsonArrayValues } from './raw-json'

export type NoteMaterialVersion = components['schemas']['NoteMaterialVersionDto']
export type NoteMaterialUpload = components['schemas']['NoteMaterialUploadDto']
export type NoteMaterialUploadFile = components['schemas']['NoteMaterialUploadFileDto']

export type SupportedPhotoMime = 'image/jpeg' | 'image/png' | 'image/webp'
export type PhotoPlacement = 'inline' | 'materialOnly'

export interface NewPhotoInput {
  id: string
  assetId: string
  mimeType: SupportedPhotoMime
  bytes: Uint8Array
  placement?: PhotoPlacement
  displayWidth?: number
  originalAssetId?: string
  originalMimeType?: SupportedPhotoMime
  originalSha256?: string
  originalFileIndex?: number
  originalBytes?: Uint8Array
  source?: Record<string, unknown>
}
export interface ExistingPhotoInput {
  id: string
  assetId: string
  mimeType: SupportedPhotoMime
  sha256: string
  fileIndex: number
  bytes: Uint8Array
  placement?: PhotoPlacement
  displayWidth?: number
  originalAssetId?: string
  originalMimeType?: SupportedPhotoMime
  originalSha256?: string
  originalFileIndex?: number
  originalBytes?: Uint8Array
  source?: Record<string, unknown>
}
export interface ExistingInkInput {
  id: string
  ink: Record<string, unknown>
  sha256: string
  fileIndex: number
  bytes: Uint8Array
  path?: string
  previewSha256?: string
  rawInkJson?: string
  recoveryError?: string
  recoveryStage?: 'original' | 'preview'
  recoveryReadOnly?: boolean
  previewNeedsSync?: boolean
  source?: Record<string, unknown>
}

export interface NewInkInput {
  id: string
  ink: Record<string, unknown>
  bytes: Uint8Array
  source?: Record<string, unknown>
}

export interface AudioBlockInput {
  id: string
  recordingId: string
  source?: Record<string, unknown>
}

export type MaterialDraftBlock =
  | { kind: 'markdown'; id: string; text: string; source?: Record<string, unknown> }
  | ({ kind: 'photo' } & (NewPhotoInput | ExistingPhotoInput))
  | ({ kind: 'ink' } & (ExistingInkInput | NewInkInput))
  | ({ kind: 'audio' } & AudioBlockInput)

export interface ParsedPhotoBlock {
  id: string
  kind: 'photo'
  assetId: string
  mimeType: SupportedPhotoMime
  sha256: string
  path: string
  fileIndex: number
  placement: PhotoPlacement
  displayWidth?: number
  originalAssetId?: string
  originalMimeType?: SupportedPhotoMime
  originalSha256?: string
  originalPath?: string
  originalFileIndex?: number
  source: Record<string, unknown>
}

export interface ParsedInkBlock {
  id: string
  kind: 'ink'
  ink: Record<string, unknown>
  path: string
  fileIndex: number
  previewSha256: string
  rawInkJson?: string
  recoveryError?: string
  recoveryStage?: 'original' | 'preview'
  recoveryReadOnly?: boolean
  source: Record<string, unknown>
}

export interface ParsedAudioBlock {
  id: string
  kind: 'audio'
  recordingId: string
  source: Record<string, unknown>
}

export type ParsedMaterialBlock =
  | { id: string; kind: 'markdown'; text: string; source: Record<string, unknown> }
  | ParsedPhotoBlock
  | ParsedInkBlock
  | ParsedAudioBlock

export interface ParsedNoteMaterial {
  versionId: string
  noteId: string
  title: string
  revision: number
  createdAtMillis: number
  /** Trusted note-content edit time carried by the frozen package, when present. */
  updatedAtMillis: number | null
  /** 原稿内保存的整理产物；全文搜索的总结/概览/标签来源按当前版本读回。 */
  summary: string
  overview: string
  tags: string[]
  blocks: ParsedMaterialBlock[]
  recordings: number
  recordingEntries: unknown[]
  manifestFiles: PreservedMaterialFile[]
  sourceInputJson: string
}

export interface MaterialFileSpec {
  path: string
  kind: string
  bytes: Uint8Array
  sha256: string
  sizeBytes: number
  blockId?: string
  recordingId?: string
  segment?: number
  chunkIndex?: number
  samples?: number
  preserved?: boolean
}

export interface PreservedMaterialFile {
  path: string
  kind: string
  sha256: string
  sizeBytes: number
  blockId?: string
  recordingId?: string
  segment?: number
  chunkIndex?: number
  samples?: number
}

export interface MaterialBundle {
  versionId: string
  noteId: string
  baseVersionId: string | null
  revision: number
  inputJson: string
  manifestJson: string
  files: MaterialFileSpec[]
  recordedAudio: number
}

export interface BuildMaterialInput {
  versionId: string
  noteId: string
  baseVersionId: string | null
  revision: number
  title: string
  noteCreatedAtMillis: number
  /** Optional trusted note-content edit time for this save. */
  noteUpdatedAtMillis?: number
  createdAtMillis: number
  blocks: MaterialDraftBlock[]
  recordings?: unknown[]
  preservedRecordings?: unknown[]
  preservedFiles?: PreservedMaterialFile[]
  preserveSourceFiles?: boolean
  sourceInputJson?: string
  recordingMarkers?: Record<string, Array<{
    id: string
    offsetSamples: number
    text: string
    createdAtMillis: number
    updatedAtMillis: number
  }>>
}

const encoder = new TextEncoder()
const photoExtensions: Record<SupportedPhotoMime, string> = {
  'image/jpeg': 'jpg',
  'image/png': 'png',
  'image/webp': 'webp',
}

function normalizePhotoPlacement(value: unknown): PhotoPlacement {
  if (value == null) return 'inline'
  if (value === 'inline' || value === 'materialOnly') return value
  throw new Error('照片落点无效')
}

export function createMaterialId(): string {
  const value = globalThis.crypto
  if (typeof value?.randomUUID === 'function') return value.randomUUID()
  const bytes = value.getRandomValues(new Uint8Array(16))
  bytes[6] = (bytes[6]! & 15) | 64
  bytes[8] = (bytes[8]! & 63) | 128
  const hex = [...bytes].map((part) => part.toString(16).padStart(2, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}

export async function sha256Hex(bytes: Uint8Array): Promise<string> {
  const copy = new Uint8Array(bytes.length)
  copy.set(bytes)
  const digest = new Uint8Array(await globalThis.crypto.subtle.digest('SHA-256', copy.buffer))
  return [...digest].map((part) => part.toString(16).padStart(2, '0')).join('')
}

export async function buildMaterialBundle(input: BuildMaterialInput): Promise<MaterialBundle> {
  const title = input.title.trim()
  if (!title) throw new Error('标题不能为空')
  if (title.length > 500) throw new Error('标题不能超过 500 个字符')
  if (!input.blocks.length) throw new Error('笔记至少需要一个正文块')

  const sourceInput = input.sourceInputJson
  const recordings = (input.preservedRecordings ?? input.recordings ?? []).map((recording) => {
    if (!recording || typeof recording !== 'object' || Array.isArray(recording)) return recording
    const value = recording as Record<string, unknown>
    const id = value.id
    if (typeof id !== 'string' || !input.recordingMarkers ||
        !Object.prototype.hasOwnProperty.call(input.recordingMarkers, id)) return recording
    return { ...value, markers: input.recordingMarkers[id] }
  })
  const recordingIds = new Set(recordings.flatMap((recording) => {
    if (!recording || typeof recording !== 'object' || Array.isArray(recording)) return []
    const id = (recording as Record<string, unknown>).id
    return typeof id === 'string' && id ? [id] : []
  }))
  const sourceNoteJson = sourceInput ? extractJsonValue(sourceInput, ['note']) : undefined
  const sourceBlockJsonById = new Map<string, string>()
  if (sourceNoteJson) {
    for (const rawBlock of splitJsonArrayValues(extractJsonValue(sourceNoteJson, ['blocks']))) {
      const parsedBlock = JSON.parse(rawBlock) as { id?: string; kind?: string }
      if (parsedBlock.id && parsedBlock.kind) sourceBlockJsonById.set(parsedBlock.id, rawBlock)
    }
  }
  const noteBlocks: Record<string, unknown>[] = []
  const rawNoteBlocks: string[] = []
  const rendered: string[] = []
  const files: MaterialFileSpec[] = []
  const blockIds = new Set<string>()
  const supersededPaths = new Set<string>()

  for (const block of input.blocks) {
    if (!block.id || blockIds.has(block.id)) throw new Error('正文块标识重复，请刷新后重试')
    blockIds.add(block.id)
    if (block.kind === 'markdown') {
      const next = { ...(block.source ?? {}), id: block.id, kind: 'markdown', text: block.text }
      noteBlocks.push(next)
      rawNoteBlocks.push(replaceJsonObjectProperties(sourceBlockJsonById.get(block.id) ?? JSON.stringify(block.source ?? {}), { id: JSON.stringify(block.id), kind: '"markdown"', text: JSON.stringify(block.text) }))
      rendered.push(block.text)
      continue
    }
    if (block.kind === 'audio') {
      if (!recordingIds.has(block.recordingId)) {
        throw new Error('录音块引用的录音不在当前固定材料中')
      }
      const next = { ...(block.source ?? {}), id: block.id, kind: 'audio', recordingId: block.recordingId }
      noteBlocks.push(next)
      rawNoteBlocks.push(replaceJsonObjectProperties(
        sourceBlockJsonById.get(block.id) ?? JSON.stringify(block.source ?? {}),
        { id: JSON.stringify(block.id), kind: '"audio"', recordingId: JSON.stringify(block.recordingId) },
      ))
      rendered.push('<!-- audio-block:' + block.id + ':' + block.recordingId + ' -->')
      continue
    }
    if (block.kind === 'photo') {
      const extension = photoExtensions[block.mimeType]
      if (!extension) throw new Error('Web 目前只支持 JPEG/PNG/WebP 照片')
      if (!block.bytes.length) throw new Error('照片内容为空')
      if (block.bytes.length > 32 * 1024 * 1024) throw new Error('单张照片不能超过 32 MiB')
      const placement = normalizePhotoPlacement(block.placement ?? block.source?.placement)
      if (block.displayWidth !== undefined &&
          (!Number.isFinite(block.displayWidth) || block.displayWidth < 80 || block.displayWidth > 2048)) {
        throw new Error('照片显示宽度超出范围')
      }
      const hash = await sha256Hex(block.bytes)
      if (block.kind === 'photo' && 'sha256' in block && block.sha256 !== hash) {
        throw new Error('已保存照片的摘要发生变化，未创建新版本')
      }
      const hasOriginal = block.originalAssetId !== undefined || block.originalMimeType !== undefined ||
        block.originalBytes !== undefined || block.originalSha256 !== undefined
      if (hasOriginal && (!block.originalAssetId || !block.originalMimeType || !block.originalBytes?.length)) {
        throw new Error('照片原图信息不完整，未创建新版本')
      }
      if (block.originalBytes && block.originalBytes.length > 32 * 1024 * 1024) {
        throw new Error('照片原图不能超过 32 MiB')
      }
      const originalExtension = block.originalMimeType ? photoExtensions[block.originalMimeType] : undefined
      if (block.originalMimeType && !originalExtension) throw new Error('照片原图格式不受支持')
      const originalHash = block.originalBytes ? await sha256Hex(block.originalBytes) : undefined
      if (block.originalSha256 && block.originalSha256 !== originalHash) {
        throw new Error('照片原图的摘要发生变化，未创建新版本')
      }
      const path = `assets/${block.assetId}.${extension}`
      const originalPath = block.originalAssetId && originalExtension
        ? `originals/${block.originalAssetId}.${originalExtension}`
        : undefined
      const next = { ...(block.source ?? {}),
        id: block.id,
        kind: 'photo',
        assetId: block.assetId,
        mimeType: block.mimeType,
        sha256: hash,
        placement,
        ...(block.displayWidth === undefined ? {} : { displayWidth: block.displayWidth }),
        ...(block.originalAssetId && block.originalMimeType && originalHash
          ? { originalAssetId: block.originalAssetId, originalMimeType: block.originalMimeType, originalSha256: originalHash }
          : {}),
      }
      // Older Android packages omit placement for inline photos. Keep that
      // original shape unless the source made placement explicit; a new
      // materialOnly photo still needs its placement written.
      const writePlacement = Boolean(block.source && Object.hasOwn(block.source, 'placement')) ||
        placement !== 'inline'
      const rawPlacement: Record<string, string> = {}
      if (writePlacement) rawPlacement.placement = JSON.stringify(placement)
      noteBlocks.push(next)
      rawNoteBlocks.push(replaceJsonObjectProperties(sourceBlockJsonById.get(block.id) ?? JSON.stringify(block.source ?? {}), {
        id: JSON.stringify(block.id),
        kind: '"photo"',
        assetId: JSON.stringify(block.assetId),
        mimeType: JSON.stringify(block.mimeType),
        sha256: JSON.stringify(hash),
        ...(block.displayWidth === undefined ? {} : { displayWidth: JSON.stringify(block.displayWidth) }),
        ...(block.originalAssetId && block.originalMimeType && originalHash ? {
          originalAssetId: JSON.stringify(block.originalAssetId),
          originalMimeType: JSON.stringify(block.originalMimeType),
          originalSha256: JSON.stringify(originalHash),
        } : {}),
        ...rawPlacement,
      }))
      if (placement === 'inline') rendered.push(`![照片](${path})`)
      files.push({
        path,
        kind: 'Photo',
        bytes: block.bytes,
        sha256: hash,
        sizeBytes: block.bytes.length,
        blockId: block.id,
      })
      if (originalPath && originalHash && block.originalBytes) {
        files.push({
          path: originalPath,
          kind: 'PhotoOriginal',
          bytes: block.originalBytes,
          sha256: originalHash,
          sizeBytes: block.originalBytes.length,
          blockId: block.id,
        })
      }
      continue
    }

    const sourceBlockJson = sourceBlockJsonById.get(block.id)
    const sourceBlockKind = sourceBlockJson ? (JSON.parse(sourceBlockJson) as { kind?: string }).kind : undefined
    const sourceInkJson = sourceBlockKind === 'ink' && sourceBlockJson ? extractJsonValue(sourceBlockJson, ['ink']) : undefined
    if (block.recoveryError && block.rawInkJson) {
      const inkHash = await sha256Hex(encoder.encode(block.rawInkJson))
      const path = block.path || `assets/${block.id}-${inkHash}.png`
      if (path !== `assets/${block.id}-${inkHash}.png`) {
        throw new Error('异常手写卡片的原稿与预览图路径不一致')
      }
      const preservedPreview = input.preservedFiles?.find((file) =>
        file.kind === 'InkPreview' && file.path === path && file.blockId === block.id)
      if (!preservedPreview) throw new Error('异常手写卡片缺少可保全的原始预览材料')
      noteBlocks.push({ ...(block.source ?? {}), id: block.id, kind: 'ink', ink: block.ink })
      rawNoteBlocks.push(replaceJsonObjectProperties(sourceBlockJson ?? JSON.stringify(block.source ?? {}), {
        id: JSON.stringify(block.id), kind: '"ink"', ink: block.rawInkJson,
      }))
      rendered.push(`![手写卡片](${path})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->`)
      files.push({
        path,
        kind: 'InkPreview',
        bytes: block.bytes,
        sha256: preservedPreview.sha256,
        sizeBytes: preservedPreview.sizeBytes,
        blockId: block.id,
        preserved: true,
      })
      continue
    }
    const normalizedInk = parseInkDocument(block.ink, (index) => deriveStrokeId(block.id, index))
    let sourceNormalized: InkDocument | undefined
    if (sourceInkJson) {
      sourceNormalized = parseInkDocument(
        JSON.parse(sourceInkJson) as Record<string, unknown>,
        (index) => deriveStrokeId(block.id, index),
      )
    }
    const sourceUnchanged = sourceNormalized !== undefined &&
      jsonValuesEqual(sourceNormalized, normalizedInk)
    const inkJson = sourceUnchanged
      ? input.preserveSourceFiles
        ? sourceInkJson!
        : preserveSourceInkJson(sourceInkJson!, normalizedInk)
      : JSON.stringify(normalizedInk)
    if (sourceUnchanged) {
      parseInkDocument(JSON.parse(inkJson) as Record<string, unknown>, (index) => deriveStrokeId(block.id, index))
    }
    const hash = await sha256Hex(encoder.encode(inkJson))
    const sourceHash = sourceInkJson
      ? await sha256Hex(encoder.encode(sourceInkJson))
      : undefined
    if ('sha256' in block) {
      const currentHash = await sha256Hex(encoder.encode(JSON.stringify(block.ink)))
      if (block.sha256 !== sourceHash && block.sha256 !== currentHash) {
        throw new Error('已保存手写卡片的摘要发生变化，未创建新版本')
      }
    }
    if (block.bytes.length > 40 * 1024 * 1024) throw new Error('单张手写预览不能超过 40 MiB')
    const path = `assets/${block.id}-${hash}.png`
    const previousPreviewHash = sourceHash ?? ('sha256' in block ? block.sha256 : undefined)
    if (previousPreviewHash && previousPreviewHash !== hash) {
      supersededPaths.add(`assets/${block.id}-${previousPreviewHash}.png`)
    }
    noteBlocks.push({ ...(block.source ?? {}), id: block.id, kind: 'ink', ink: normalizedInk })
    rawNoteBlocks.push(replaceJsonObjectProperties(sourceBlockJson ?? JSON.stringify(block.source ?? {}), { id: JSON.stringify(block.id), kind: '"ink"', ink: inkJson }))
    rendered.push(`![手写卡片](${path})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->`)
    files.push({
      path,
      kind: 'InkPreview',
      bytes: block.bytes,
      sha256: await sha256Hex(block.bytes),
      sizeBytes: block.bytes.length,
      blockId: block.id,
    })
  }

  const sourceNote = sourceNoteJson ? JSON.parse(sourceNoteJson) as Record<string, unknown> : undefined
  const note = {
    ...(sourceNote ?? {}),
    schemaVersion: 1,
    id: input.noteId,
    revision: input.revision,
    title,
    createdAtMillis: input.noteCreatedAtMillis,
    ...(input.noteUpdatedAtMillis != null ? { updatedAtMillis: input.noteUpdatedAtMillis } : {}),
    blocks: noteBlocks,
  }
  const noteJson = sourceNoteJson
    ? replaceJsonObjectProperties(sourceNoteJson, {
      schemaVersion: '1', id: JSON.stringify(input.noteId), revision: String(input.revision), title: JSON.stringify(title),
      createdAtMillis: String(input.noteCreatedAtMillis),
      ...(input.noteUpdatedAtMillis != null
        ? { updatedAtMillis: String(input.noteUpdatedAtMillis) }
        : {}),
      blocks: `[${rawNoteBlocks.join(',')}]`,
    })
    : JSON.stringify(note)
  const sourceRecordingsJson = sourceInput ? extractJsonValue(sourceInput, ['recordings']) : undefined
  const recordingsJson = sourceRecordingsJson && JSON.stringify(JSON.parse(sourceRecordingsJson)) === JSON.stringify(recordings)
    ? sourceRecordingsJson : JSON.stringify(recordings)
  const inputJson = sourceInput
    ? replaceJsonObjectProperties(sourceInput, { schemaVersion: '1', createdAtMillis: String(input.createdAtMillis), id: JSON.stringify(input.versionId), note: noteJson, recordings: recordingsJson })
    : JSON.stringify({ schemaVersion: 1, createdAtMillis: input.createdAtMillis, id: input.versionId, note, recordings })
  const documentMarkdown = rendered.join('\n\n')

  const documentBytes = encoder.encode(documentMarkdown)
  const noteBytes = encoder.encode(noteJson)
  const metadataFiles: MaterialFileSpec[] = [
    {
      path: 'note.json',
      kind: 'Document',
      bytes: noteBytes,
      sha256: await sha256Hex(noteBytes),
      sizeBytes: noteBytes.length,
    },
    {
      path: 'document.md',
      kind: 'Markdown',
      bytes: documentBytes,
      sha256: await sha256Hex(documentBytes),
      sizeBytes: documentBytes.length,
    },
  ]
  const sourceByPath = new Map((input.preservedFiles ?? []).map((file) => [file.path, file]))
  const generatedByPath = new Map<string, MaterialFileSpec>()
  for (const file of [...metadataFiles, ...files]) {
    const previous = generatedByPath.get(file.path)
    if (!previous) {
      generatedByPath.set(file.path, file)
      continue
    }
    if (previous.kind !== file.kind || previous.sha256 !== file.sha256 || previous.sizeBytes !== file.sizeBytes ||
        !['Photo', 'PhotoOriginal'].includes(file.kind)) {
      throw new Error(`多个材料引用了不一致的文件：${file.path}`)
    }
    generatedByPath.set(file.path, { ...previous, blockId: undefined })
  }
  const preservedFiles = input.preservedFiles ?? []
  const orderedFiles: MaterialFileSpec[] = []
  const preservedPaths = new Set<string>()
  for (const preserved of preservedFiles) {
    if (preservedPaths.has(preserved.path)) throw new Error(`原版本包含重复材料路径：${preserved.path}`)
    preservedPaths.add(preserved.path)
    if (supersededPaths.has(preserved.path)) continue
    const generated = generatedByPath.get(preserved.path)
    if (generated) {
      if (generated.kind === preserved.kind && generated.sha256 === preserved.sha256 &&
          generated.sizeBytes === preserved.sizeBytes &&
          (generated.blockId === undefined || nullishEqual(generated.blockId, preserved.blockId)) &&
          nullishEqual(generated.recordingId, preserved.recordingId) && nullishEqual(generated.segment, preserved.segment) &&
          nullishEqual(generated.chunkIndex, preserved.chunkIndex) && nullishEqual(generated.samples, preserved.samples)) {
        const source = sourceByPath.get(preserved.path) ?? preserved
        orderedFiles.push({ ...source, ...generated, bytes: generated.bytes, preserved: true })
      } else if (input.preserveSourceFiles && (preserved.kind === 'Photo' || preserved.kind === 'PhotoOriginal' || preserved.kind === 'InkPreview')) {
        throw new Error(`续写附件与原版本不匹配：${preserved.path}`)
      } else {
        orderedFiles.push(generated)
      }
      generatedByPath.delete(preserved.path)
    } else {
      if (input.preserveSourceFiles && (preserved.kind === 'Photo' || preserved.kind === 'PhotoOriginal' || preserved.kind === 'InkPreview')) {
        throw new Error(`续写正文未引用原版本附件：${preserved.path}`)
      }
      if (preserved.kind === 'Photo' || preserved.kind === 'PhotoOriginal' || preserved.kind === 'InkPreview') continue
      orderedFiles.push({ ...preserved, bytes: new Uint8Array(), preserved: true })
    }
  }
  orderedFiles.push(...generatedByPath.values())
  files.splice(0, files.length, ...orderedFiles)

  const manifest = {
    schemaVersion: 1,
    versionId: input.versionId,
    noteId: input.noteId,
    inputSha256: await sha256Hex(encoder.encode(inputJson)),
    revision: input.revision,
    files: files.map((file) => ({
      path: file.path,
      kind: file.kind,
      sha256: file.sha256,
      sizeBytes: file.sizeBytes,
      blockId: file.blockId,
      recordingId: file.recordingId,
      segment: file.segment,
      chunkIndex: file.chunkIndex,
      samples: file.samples,
    })),
  }

  return {
    versionId: input.versionId,
    noteId: input.noteId,
    baseVersionId: input.baseVersionId,
    revision: input.revision,
    inputJson,
    manifestJson: JSON.stringify(manifest),
    files,
    recordedAudio: (input.preservedRecordings ?? input.recordings)?.length ?? 0,
  }
}

export function parseMaterialVersion(material: NoteMaterialVersion): ParsedNoteMaterial {
  const input = JSON.parse(material.inputJson) as {
    id?: string
    createdAtMillis?: number
    note?: {
      id?: string
      title?: string
      revision?: number
      createdAtMillis?: number
      summary?: unknown
      overview?: unknown
      tags?: unknown
      updatedAtMillis?: number
      blocks?: Array<Record<string, unknown>>
    }
    recordings?: unknown[]
  }
  const manifest = JSON.parse(material.manifestJson) as {
    versionId?: string
    noteId?: string
    revision?: number
    files?: Array<{
      path?: string
      kind?: string
      sha256?: string
      sizeBytes?: number
      blockId?: string | null
      recordingId?: string | null
      segment?: number | null
      chunkIndex?: number | null
      samples?: number | null
    }>
  }
  if (!input.note || input.note.id !== material.upload.noteId || input.id !== material.upload.versionId) {
    throw new Error('固定材料来源与版本标识不一致')
  }
  const revision = Number(input.note.revision ?? 0)
  if (manifest.versionId !== material.upload.versionId ||
      manifest.noteId !== material.upload.noteId ||
      Number(manifest.revision) !== revision) {
    throw new Error('固定材料清单与原笔记身份或修订号不一致')
  }
  const files = manifest.files ?? []
  const preservedFiles: PreservedMaterialFile[] = files.map((file) => {
    if (typeof file.path !== 'string' || !file.path ||
        typeof file.kind !== 'string' || !file.kind ||
        typeof file.sha256 !== 'string' || !file.sha256 ||
        typeof file.sizeBytes !== 'number' || !Number.isSafeInteger(file.sizeBytes) || file.sizeBytes < 0) {
      throw new Error('固定材料清单包含不完整文件描述')
    }
    return {
      path: file.path,
      kind: file.kind,
      sha256: file.sha256,
      sizeBytes: file.sizeBytes,
      ...(file.blockId != null ? { blockId: file.blockId } : {}),
      ...(file.recordingId != null ? { recordingId: file.recordingId } : {}),
      ...(file.segment != null ? { segment: file.segment } : {}),
      ...(file.chunkIndex != null ? { chunkIndex: file.chunkIndex } : {}),
      ...(file.samples != null ? { samples: file.samples } : {}),
    }
  })
  const fileIndex = (path: string, expectedKind: string) => {
    const index = preservedFiles.findIndex((file) => file.path === path && file.kind === expectedKind)
    if (index < 0) throw new Error(`固定材料缺少 ${path}`)
    return index
  }
  const sourceBlockJsonById = new Map<string, string>()
  for (const rawBlockJson of splitJsonArrayValues(extractJsonValue(material.inputJson, ['note', 'blocks']))) {
    const rawBlock = JSON.parse(rawBlockJson) as { id?: string }
    if (rawBlock.id) sourceBlockJsonById.set(rawBlock.id, rawBlockJson)
  }

  const blocks = (input.note.blocks ?? []).map((raw): ParsedMaterialBlock => {
    const id = String(raw.id ?? '')
    if (!id) throw new Error('固定材料包含无效正文块')
    const kind = String(raw.kind ?? '')
    if (kind === 'markdown') return { id, kind, text: String(raw.text ?? ''), source: { ...raw } }
    if (kind === 'photo') {
      const assetId = String(raw.assetId ?? '')
      const mimeType = String(raw.mimeType ?? '') as SupportedPhotoMime
      const extension = photoExtensions[mimeType]
      if (!assetId || !extension) throw new Error('固定材料包含不受支持的照片')
      const placement = normalizePhotoPlacement(raw.placement)
      if (raw.displayWidth !== undefined &&
          (typeof raw.displayWidth !== 'number' || !Number.isFinite(raw.displayWidth) ||
            raw.displayWidth < 80 || raw.displayWidth > 2048)) {
        throw new Error('固定材料包含无效照片显示宽度')
      }
      const path = `assets/${assetId}.${extension}`
      const originalAssetId = raw.originalAssetId === undefined ? undefined : String(raw.originalAssetId)
      const originalMimeType = raw.originalMimeType === undefined
        ? undefined
        : String(raw.originalMimeType) as SupportedPhotoMime
      const originalSha256 = raw.originalSha256 === undefined ? undefined : String(raw.originalSha256)
      if (Boolean(originalAssetId) !== Boolean(originalMimeType) || Boolean(originalAssetId) !== Boolean(originalSha256)) {
        throw new Error('固定材料包含不完整照片原图信息')
      }
      const originalExtension = originalMimeType ? photoExtensions[originalMimeType] : undefined
      if (originalMimeType && !originalExtension) throw new Error('固定材料包含不受支持的照片原图')
      const originalPath = originalAssetId && originalExtension
        ? `originals/${originalAssetId}.${originalExtension}`
        : undefined
      return {
        id,
        kind,
        assetId,
        mimeType,
        sha256: String(raw.sha256 ?? ''),
        path,
        fileIndex: fileIndex(path, 'Photo'),
        placement,
        ...(typeof raw.displayWidth === 'number' && Number.isFinite(raw.displayWidth)
          ? { displayWidth: raw.displayWidth }
          : {}),
        ...(originalAssetId && originalMimeType && originalSha256 && originalPath
          ? { originalAssetId, originalMimeType, originalSha256, originalPath,
            originalFileIndex: fileIndex(originalPath, 'PhotoOriginal') }
          : {}),
        source: { ...raw },
      }
    }
    if (kind === 'ink') {
      const ink = raw.ink
      const parsedInk = ink && typeof ink === 'object' && !Array.isArray(ink)
        ? ink as Record<string, unknown>
        : { width: 320, height: 240, strokes: [] }
      let recoveryError = ''
      try {
        if (parsedInk !== ink) throw new Error('固定材料包含无效手写卡片')
        parseInkDocument(parsedInk, (index) => deriveStrokeId(id, index))
      } catch (failure) {
        recoveryError = failure instanceof Error ? failure.message : '手写原稿格式无效'
      }
      const sourceBlockJson = sourceBlockJsonById.get(id)
      const rawInkJson = sourceBlockJson ? extractJsonValue(sourceBlockJson, ['ink']) : undefined
      const index = preservedFiles.findIndex((file) => file.kind === 'InkPreview' && file.blockId === id)
      const file = preservedFiles[index]
      const previewError = index < 0 || !file?.path ? '固定材料缺少手写预览图' : ''
      return {
        id,
        kind,
        ink: parsedInk,
        path: file?.path ?? '',
        fileIndex: index,
        previewSha256: String(file?.sha256 ?? ''),
        ...(rawInkJson ? { rawInkJson } : {}),
        ...(recoveryError || previewError ? {
          recoveryError: [recoveryError && `原稿：${recoveryError}`, previewError && `预览：${previewError}`]
            .filter(Boolean).join('；'),
          recoveryStage: recoveryError ? 'original' as const : 'preview' as const,
          recoveryReadOnly: Boolean(recoveryError),
        } : {}),
        source: { ...raw },
      }
    }
    if (kind === 'audio') {
      const recordingId = String(raw.recordingId ?? '')
      if (!recordingId) throw new Error('固定材料包含无效录音块')
      if (!Array.isArray(input.recordings) || !input.recordings.some((recording) => {
        if (!recording || typeof recording !== 'object' || Array.isArray(recording)) return false
        return (recording as Record<string, unknown>).id === recordingId
      })) {
        throw new Error('固定材料录音块没有对应录音')
      }
      return { id, kind, recordingId, source: { ...raw } }
    }
    throw new Error(`Web 暂不能编辑未知正文块：${kind || 'unknown'}`)
  })

  const summaryText = typeof input.note.summary === 'string' ? input.note.summary : ''
  const overviewText = typeof input.note.overview === 'string' ? input.note.overview : ''
  const tagValues = Array.isArray(input.note.tags)
    ? input.note.tags.filter((tag): tag is string => typeof tag === 'string')
    : []

  return {
    versionId: material.upload.versionId,
    noteId: material.upload.noteId,
    title: String(input.note.title ?? ''),
    revision,
    createdAtMillis: Number(input.note.createdAtMillis ?? 0),
    updatedAtMillis: Number.isSafeInteger(input.note.updatedAtMillis) && Number(input.note.updatedAtMillis) >= 0
      ? Number(input.note.updatedAtMillis)
      : null,
    summary: summaryText,
    overview: overviewText,
    tags: tagValues,
    blocks,
    recordings: input.recordings?.length ?? 0,
    recordingEntries: input.recordings ?? [],
    manifestFiles: preservedFiles,
    sourceInputJson: material.inputJson,
  }
}

function nullishEqual(left: unknown, right: unknown): boolean {
  return (left ?? null) === (right ?? null)
}

export function jsonValuesEqual(left: unknown, right: unknown): boolean {
  if (left === right) return true
  if (Array.isArray(left) || Array.isArray(right)) {
    return Array.isArray(left) && Array.isArray(right) &&
      left.length === right.length &&
      left.every((value, index) => jsonValuesEqual(value, right[index]))
  }
  if (typeof left !== 'object' || typeof right !== 'object' || left === null || right === null) return false
  const leftRecord = left as Record<string, unknown>
  const rightRecord = right as Record<string, unknown>
  const leftKeys = Object.keys(leftRecord)
  const rightKeys = Object.keys(rightRecord)
  return leftKeys.length === rightKeys.length &&
    leftKeys.every((key) => hasOwn(rightRecord, key) && jsonValuesEqual(leftRecord[key], rightRecord[key]))
}

function preserveSourceInkJson(sourceJson: string, normalized: InkDocument): string {
  const source = JSON.parse(sourceJson) as Record<string, unknown>
  const sourceStrokes = Array.isArray(source.strokes)
    ? source.strokes as Array<Record<string, unknown>>
    : []
  const rootReplacements: Record<string, string> = {}
  if (!hasOwn(source, 'strokeIds')) rootReplacements.strokeIds = JSON.stringify(normalized.strokeIds)
  if (!hasOwn(source, 'strokeStyles')) rootReplacements.strokeStyles = JSON.stringify(normalized.strokeStyles)
  let result = Object.keys(rootReplacements).length
    ? replaceJsonObjectProperties(sourceJson, rootReplacements)
    : sourceJson

  let strokesChanged = false
  const patchedStrokes = splitJsonArrayValues(extractJsonValue(result, ['strokes'])).map((strokeJson, index) => {
    const sourceStroke = sourceStrokes[index] ?? {}
    const normalizedStroke = normalized.strokes[index]!
    const strokeReplacements: Record<string, string> = {}
    if (!hasOwn(sourceStroke, 'color')) strokeReplacements.color = JSON.stringify(normalizedStroke.color)
    if (!hasOwn(sourceStroke, 'width')) strokeReplacements.width = JSON.stringify(normalizedStroke.width)
    let next = Object.keys(strokeReplacements).length
      ? replaceJsonObjectProperties(strokeJson, strokeReplacements)
      : strokeJson
    if (Object.keys(strokeReplacements).length) strokesChanged = true

    const sourcePoints = Array.isArray(sourceStroke.points)
      ? sourceStroke.points as Array<Record<string, unknown>>
      : []
    let pointsChanged = false
    const patchedPoints = splitJsonArrayValues(extractJsonValue(next, ['points'])).map((pointJson, pointIndex) => {
      if (hasOwn(sourcePoints[pointIndex] ?? {}, 'pressure')) return pointJson
      pointsChanged = true
      return replaceJsonObjectProperties(pointJson, { pressure: '1' })
    })
    if (pointsChanged) {
      next = replaceJsonObjectProperties(next, { points: `[${patchedPoints.join(',')}]` })
      strokesChanged = true
    }
    return next
  })
  if (strokesChanged) {
    result = replaceJsonObjectProperties(result, { strokes: `[${patchedStrokes.join(',')}]` })
  }
  return result
}

function hasOwn(value: object, key: string): boolean {
  return Object.prototype.hasOwnProperty.call(value, key)
}

export async function hydrateParsedPhotos(
  parsed: ParsedNoteMaterial,
  material: NoteMaterialVersion,
  readFile: (versionId: string, fileIndex: number) => Promise<Uint8Array>,
  renderPreview: (ink: InkDocument) => Promise<Uint8Array> = renderInkPreview,
): Promise<MaterialDraftBlock[]> {
  const rawBlocksById = new Map<string, string>()
  if (parsed.sourceInputJson) {
    for (const rawBlock of splitJsonArrayValues(extractJsonValue(parsed.sourceInputJson, ['note', 'blocks']))) {
      const value = JSON.parse(rawBlock) as { id?: string; kind?: string }
      if (value.id && value.kind) rawBlocksById.set(value.id, rawBlock)
    }
  }
  const result: MaterialDraftBlock[] = []
  for (const block of parsed.blocks) {
    if (block.kind === 'markdown') {
      result.push(block)
      continue
    }
    if (block.kind === 'audio') {
      result.push(block)
      continue
    }
    if (block.kind === 'photo') {
      const bytes = await readFile(material.upload.versionId, block.fileIndex)
      if (await sha256Hex(bytes) !== block.sha256) {
        throw new Error('已保存照片的原字节摘要不匹配，未进入编辑')
      }
      const originalBytes = block.originalFileIndex === undefined
        ? undefined
        : await readFile(material.upload.versionId, block.originalFileIndex)
      if (originalBytes && await sha256Hex(originalBytes) !== block.originalSha256) {
        throw new Error('已保存照片原图摘要不匹配，未进入编辑')
      }
      result.push({ ...block, kind: 'photo', bytes, ...(originalBytes ? { originalBytes } : {}) })
      continue
    }
    if (block.kind === 'ink') {
      const rawInk = rawBlocksById.get(block.id)
      const rawInkKind = rawInk ? (JSON.parse(rawInk) as { kind?: string }).kind : undefined
      const rawInkJson = rawInkKind === 'ink' && rawInk ? extractJsonValue(rawInk, ['ink']) : block.rawInkJson
      const source = rawInk ? JSON.parse(rawInk) as Record<string, unknown> : block.source
      const hydrated = await hydrateInkMaterialBlock(
        { ...block, source, ...(rawInkJson ? { rawInkJson } : {}) },
        (fileIndex) => readFile(material.upload.versionId, fileIndex),
        renderPreview,
      )
      result.push(hydrated)
      continue
    }
    throw new Error('固定材料包含未知正文块')
  }
  return result
}

export async function hydrateInkMaterialBlock(
  block: ParsedInkBlock | (ExistingInkInput & { kind: 'ink' }),
  readFile: (fileIndex: number) => Promise<Uint8Array>,
  renderPreview: (ink: InkDocument) => Promise<Uint8Array> = renderInkPreview,
): Promise<Extract<MaterialDraftBlock, { kind: 'ink' }>> {
  const rawInkJson = block.rawInkJson ?? JSON.stringify(block.ink)
  const actualInkHash = await sha256Hex(encoder.encode(rawInkJson))
  let validInk: InkDocument | null = null
  let originalError = ''
  if (block.recoveryReadOnly && block.recoveryStage === 'original') {
    originalError = block.recoveryError || '手写原稿格式无效'
  } else {
    try {
      validInk = parseInkDocument(block.ink, (index) => deriveStrokeId(block.id, index))
      if (block.path && block.path !== `assets/${block.id}-${actualInkHash}.png`) {
        throw new Error('手写卡片原始笔迹与预览图路径不一致')
      }
    } catch (failure) {
      originalError = failure instanceof Error ? failure.message : '手写原稿格式无效'
      validInk = null
    }
  }

  let previewBytes: Uint8Array | null = null
  let previewError = ''
  if (block.fileIndex >= 0) {
    try {
      const bytes = await readFile(block.fileIndex)
      const expectedHash = block.previewSha256 ?? ''
      if (!expectedHash || await sha256Hex(bytes) !== expectedHash) {
        throw new Error('手写预览图原字节摘要不匹配')
      }
      previewBytes = bytes
    } catch (failure) {
      previewError = failure instanceof Error ? failure.message : '手写预览图读取失败'
    }
  } else {
    previewError = '固定材料缺少手写预览图'
  }

  if (!validInk) {
    return {
      ...block,
      kind: 'ink',
      sha256: actualInkHash,
      bytes: previewBytes ?? new Uint8Array(),
      rawInkJson,
      recoveryError: [
        `原稿阶段：${originalError || block.recoveryError || '笔迹数据无法解析'}`,
        previewError ? `预览阶段：${previewError}` : '',
      ].filter(Boolean).join('；'),
      recoveryStage: 'original',
      recoveryReadOnly: true,
    }
  }

  if (previewBytes) {
    return {
      ...block,
      kind: 'ink',
      ink: block.ink,
      sha256: actualInkHash,
      bytes: previewBytes,
      rawInkJson,
      recoveryError: undefined,
      recoveryStage: undefined,
      recoveryReadOnly: false,
    }
  }

  try {
    const rebuiltPreview = await renderPreview(validInk)
    return {
      ...block,
      kind: 'ink',
      ink: block.ink,
      sha256: actualInkHash,
      bytes: rebuiltPreview,
      previewSha256: await sha256Hex(rebuiltPreview),
      rawInkJson,
      previewNeedsSync: true,
      recoveryError: undefined,
      recoveryStage: undefined,
      recoveryReadOnly: false,
    }
  } catch (failure) {
    const rebuildError = failure instanceof Error ? failure.message : '手写预览重建失败'
    return {
      ...block,
      kind: 'ink',
      ink: block.ink,
      sha256: actualInkHash,
      bytes: new Uint8Array(),
      rawInkJson,
      recoveryError: `原稿阶段：已恢复；预览阶段：${rebuildError}`,
      recoveryStage: 'preview',
      recoveryReadOnly: false,
    }
  }
}
