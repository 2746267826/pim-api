import {
  STORAGE_KEYS,
  getPersistentString,
  persistentStorageKeys,
  removePersistentString,
  setPersistentString,
} from '@/lib/storage'
import {
  jsonValuesEqual,
  sha256Hex,
  type ExistingInkInput,
  type ExistingPhotoInput,
  type MaterialBundle,
  type MaterialDraftBlock,
  type PreservedMaterialFile,
  type SupportedPhotoMime,
} from './material-model'
import { extractJsonValue, splitJsonArrayValues } from './raw-json'

export interface NoteDraftScope {
  readonly ownerId: string
  readonly serverBinding: string
  readonly noteId: string
}

export interface NoteDraftSnapshot {
  readonly title: string
  readonly blocks: readonly MaterialDraftBlock[]
  readonly baseVersionId: string | null
  readonly candidateVersionId?: string | null
  readonly candidateInputSha256?: string | null
  readonly frozenMembers?: readonly FrozenCandidateMember[]
  readonly frozenSourceInputJson?: string
  readonly frozenPreservedFiles?: readonly PreservedMaterialFile[]
  readonly frozenRevision?: number
}

type SavedMarkdownDraftBlock = {
  readonly kind: 'markdown'
  readonly id: string
  readonly text: string
}

type SavedPhotoDraftBlock = {
  readonly kind: 'photo'
  readonly id: string
  readonly saved: true
  readonly assetId?: string
  readonly materialId?: string
  readonly mimeType?: SupportedPhotoMime
  readonly path?: string
  readonly sha256?: string
  readonly sizeBytes?: number
  readonly bytesBase64?: string
  readonly fileIndex?: number
}

type NewPhotoDraftBlock = {
  readonly kind: 'photo'
  readonly id: string
  readonly saved: false
  readonly assetId: string
  readonly mimeType: SupportedPhotoMime
  readonly bytesBase64: string
}

type SavedInkDraftBlock = {
  readonly kind: 'ink'
  readonly id: string
  readonly saved: true
  readonly materialId?: string
  readonly path?: string
  readonly sha256?: string
  readonly previewSha256?: string
  readonly rawInkJson?: string
  readonly rawInkJsonSize?: number
  readonly sizeBytes?: number
  readonly bytesBase64?: string
  readonly ink?: Record<string, unknown>
  readonly fileIndex?: number
}

type NewInkDraftBlock = {
  readonly kind: 'ink'
  readonly id: string
  readonly saved: false
  readonly ink: Record<string, unknown>
  readonly bytesBase64: string
  readonly rawInkJson?: string
  readonly rawInkJsonSize?: number
}

export type StoredNoteDraftBlock =
  | SavedMarkdownDraftBlock
  | SavedPhotoDraftBlock
  | NewPhotoDraftBlock
  | SavedInkDraftBlock
  | NewInkDraftBlock

export interface StoredNoteDraft {
  readonly schemaVersion: 1
  readonly binding: NoteDraftScope
  readonly title: string
  readonly blocks: readonly StoredNoteDraftBlock[]
  readonly baseVersionId: string | null
  /** Immutable server candidate that this local draft was last submitted as. */
  readonly candidateVersionId?: string | null
  /** inputSha256 from the local frozen manifest that was submitted as this candidate. */
  readonly candidateInputSha256?: string | null
  /** Local projection fingerprint at submission time; later edits make it differ. */
  readonly candidateFingerprint?: string
  /** Exact media membership frozen with the candidate; later edits must not erase it. */
  readonly frozenMembers?: readonly FrozenCandidateMember[]
  /** Exact candidate input JSON, used as the material source for continued editing. */
  readonly frozenSourceInputJson?: string
  /** Files declared by the candidate manifest, without relying on the current server version. */
  readonly frozenPreservedFiles?: readonly PreservedMaterialFile[]
  /** Revision inside frozenSourceInputJson. */
  readonly frozenRevision?: number
  readonly updatedAt: string
  /** Local compare-and-swap revision; stale writers must not overwrite a newer tab. */
  readonly localRevision: number
  readonly localWriteId: string
  /** Attachments beyond the local-storage budget were omitted, never reported as saved. */
  readonly omittedAttachmentCount?: number
}

export type NoteDraftStorageErrorCode =
  | 'unbound'
  | 'scope-mismatch'
  | 'corrupt'
  | 'too-large'
  | 'write-failed'
  | 'cross-tab-conflict'

export interface NoteDraftStorageError {
  readonly code: NoteDraftStorageErrorCode
  readonly message: string
  readonly recoveryKey?: string
}

export type NoteDraftLoadResult =
  | { readonly status: 'none' }
  | { readonly status: 'ok'; readonly draft: StoredNoteDraft }
  | { readonly status: 'corrupt'; readonly error: NoteDraftStorageError; readonly raw: string }

export type NoteDraftSaveResult =
  | { readonly ok: true; readonly draft: StoredNoteDraft }
  | { readonly ok: false; readonly error: NoteDraftStorageError }

export interface NoteDraftSaveOptions {
  /**
   * Reject a snapshot that cannot be persisted in full. Used before the first upload request:
   * silently omitting an attachment or falling back to process memory is not a durable binding.
   */
  readonly requireComplete?: boolean
}

export type NoteDraftClearResult =
  | { readonly ok: true }
  | { readonly ok: false; readonly error: NoteDraftStorageError }

export interface RestoredDraftBlocks {
  readonly blocks: MaterialDraftBlock[]
  readonly missingBlockCount: number
}

export interface RestoreStoredBlockOptions {
  /**
   * Candidate-bound drafts must restore only from their frozen material snapshot.
   * Current-version blocks are not an acceptable substitute for a missing frozen original.
   */
  readonly fixedMediaOnly?: boolean
}

export interface StoredDraftMaterialVerification {
  readonly ok: boolean
  readonly missingBlockCount: number
  readonly reason?: string
}

export interface VerifiedRestoredDraftBlocks extends RestoredDraftBlocks {
  readonly verification: StoredDraftMaterialVerification
}

export interface FrozenDraftMaterialExport {
  readonly blockId: string
  readonly kind: 'photo' | 'ink'
  readonly source: 'frozen' | 'new'
  readonly materialId: string | null
  readonly path: string | null
  readonly mimeType?: SupportedPhotoMime
  readonly sha256: string | null
  readonly previewSha256?: string | null
  readonly sizeBytes: number | null
  readonly fileIndex: number | null
  readonly bytesBase64: string | null
  readonly ink?: Record<string, unknown>
  readonly rawInkJson?: string | null
  readonly rawInkJsonSize?: number | null
  readonly verified: boolean
  readonly error?: string
}

export interface FrozenCandidateMember {
  readonly blockId: string
  readonly kind: 'photo' | 'ink'
  readonly source: 'frozen' | 'new'
  readonly materialId: string | null
  readonly path: string | null
  readonly mimeType?: SupportedPhotoMime
  readonly sha256: string
  readonly previewSha256?: string | null
  readonly sizeBytes: number
  readonly fileIndex: number | null
  readonly rawInkJson?: string | null
  readonly rawInkJsonSize?: number | null
}

export interface FrozenCandidateMaterialContext {
  readonly sourceInputJson: string
  readonly preservedFiles: readonly PreservedMaterialFile[]
  readonly baseVersionId: string
  readonly revision: number
}

export interface CandidateDraftExportResult {
  readonly json: string
  readonly verification: StoredDraftMaterialVerification
}

export interface NoteDraftSummary {
  readonly draft: StoredNoteDraft
  readonly storageKey: string
}

export interface NoteCandidateDraftSnapshot extends NoteDraftSnapshot {
  readonly candidateVersionId: string
  readonly candidateInputSha256: string
}

export interface NoteCandidateDraftSummary {
  readonly versionId: string
  readonly draft: StoredNoteDraft
  readonly storageKey: string
}

export const NOTE_DRAFT_MAX_AGE_MS = 30 * 24 * 60 * 60 * 1_000
export const NOTE_DRAFT_MAX_CHARACTERS = 4_000_000
const RECOVERY_SEGMENT = 'recovery'
const CANDIDATE_SEGMENT = 'candidate'
const discardedDraftEpochs = new Map<string, number>()

function nonEmpty(value: string): boolean {
  return value.trim().length > 0
}

export function isUsableNoteDraftScope(scope: NoteDraftScope): boolean {
  return nonEmpty(scope.ownerId) && nonEmpty(scope.serverBinding) && nonEmpty(scope.noteId)
}

/** Dynamic draft keys are registered by prefix in STORAGE_KEYS and encode every identity segment. */
export function noteDraftStorageKey(scope: NoteDraftScope): string | null {
  if (!isUsableNoteDraftScope(scope)) return null
  return [
    STORAGE_KEYS.nativeNoteDraftPrefix,
    encodeURIComponent(scope.ownerId),
    encodeURIComponent(scope.serverBinding),
    encodeURIComponent(scope.noteId),
  ].join('/')
}

/**
 * A stale or corrupt primary draft must never be overwritten. This sibling slot keeps the
 * frozen candidate identity and its local projection for that upload only, so a reopened page
 * can verify the receipt without disturbing the older draft the user still needs.
 */
export function candidateDraftStorageKey(
  scope: NoteDraftScope,
  versionId: string,
): string | null {
  const base = noteDraftStorageKey(scope)
  if (!base || !versionId.trim()) return null
  return `${base}/${CANDIDATE_SEGMENT}/${encodeURIComponent(versionId)}`
}

/** Parent flows that deliberately delete a local draft must suppress the editor's unmount flush. */
export function noteDraftDiscardEpoch(scope: NoteDraftScope): number {
  const key = noteDraftStorageKey(scope)
  return key ? discardedDraftEpochs.get(key) ?? 0 : 0
}

export function markNoteDraftDiscarded(scope: NoteDraftScope): void {
  const key = noteDraftStorageKey(scope)
  if (!key) return
  discardedDraftEpochs.set(key, (discardedDraftEpochs.get(key) ?? 0) + 1)
}

function sameScope(left: NoteDraftScope, right: NoteDraftScope): boolean {
  return left.ownerId === right.ownerId &&
    left.serverBinding === right.serverBinding &&
    left.noteId === right.noteId
}

function newWriteId(): string {
  const crypto = (globalThis as { crypto?: { randomUUID?: () => string } }).crypto
  if (typeof crypto?.randomUUID === 'function') return crypto.randomUUID()
  return `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 12)}`
}

function nowIso(now: Date): string {
  return now.toISOString()
}

function safeSet(key: string, value: string): boolean {
  return setPersistentString(key, value)
}

function safeGet(key: string): string | null {
  return getPersistentString(key)
}

function safeRemove(key: string): boolean {
  return removePersistentString(key)
}

function hasFrozenCandidateBinding(draft: StoredNoteDraft): boolean {
  return Boolean(
    draft.candidateVersionId ||
    draft.candidateInputSha256 ||
    draft.candidateFingerprint,
  )
}

export function noteDraftHasFrozenCandidate(draft: StoredNoteDraft): boolean {
  return hasFrozenCandidateBinding(draft)
}
function isRecord(value: unknown): value is Record<string, unknown> {
  return Boolean(value) && typeof value === 'object' && !Array.isArray(value)
}

function isBase64(value: unknown): value is string {
  return typeof value === 'string' && value.length > 0 && /^[A-Za-z0-9+/]+={0,2}$/.test(value)
}

function isPreservedMaterialFile(value: unknown): value is PreservedMaterialFile {
  if (!isRecord(value) ||
      typeof value.path !== 'string' || !value.path ||
      typeof value.kind !== 'string' || !value.kind ||
      !isSha256Hex(value.sha256) ||
      !isNonNegativeInteger(value.sizeBytes)) return false
  for (const key of ['blockId', 'recordingId'] as const) {
    if (value[key] !== undefined && value[key] !== null && typeof value[key] !== 'string') return false
  }
  for (const key of ['segment', 'chunkIndex', 'samples'] as const) {
    if (value[key] !== undefined && value[key] !== null && !isNonNegativeInteger(value[key])) return false
  }
  return true
}

function isFrozenCandidateMember(value: unknown): value is FrozenCandidateMember {
  if (!isRecord(value) ||
      typeof value.blockId !== 'string' || !value.blockId ||
      (value.kind !== 'photo' && value.kind !== 'ink') ||
      (value.source !== 'frozen' && value.source !== 'new') ||
      !isSha256Hex(value.sha256) ||
      !isNonNegativeInteger(value.sizeBytes)) return false
  if (value.materialId !== null && typeof value.materialId !== 'string') return false
  if (value.path !== null && typeof value.path !== 'string') return false
  if (value.fileIndex !== null && !isNonNegativeInteger(value.fileIndex)) return false
  if (value.kind === 'photo') {
    if (value.mimeType !== undefined && !isSupportedPhotoMime(value.mimeType)) return false
    if (value.previewSha256 !== undefined && value.previewSha256 !== null) return false
    return value.rawInkJson === undefined || value.rawInkJson === null
  }
  if (!isSha256Hex(value.previewSha256)) return false
  if (value.mimeType !== undefined) return false
  if (typeof value.rawInkJson !== 'string' || !value.rawInkJson) return false
  if (!isNonNegativeInteger(value.rawInkJsonSize)) return false
  return storedDraftEncoder.encode(value.rawInkJson).length === value.rawInkJsonSize
}

function isStoredBlock(value: unknown): value is StoredNoteDraftBlock {
  if (!isRecord(value) || typeof value.id !== 'string' || !value.id) return false
  if (value.kind === 'markdown') return typeof value.text === 'string'
  if (value.kind === 'photo') {
    if (typeof value.saved !== 'boolean') return false
    if (value.saved) return true
    return typeof value.assetId === 'string' && value.assetId.length > 0 &&
      (value.mimeType === 'image/jpeg' || value.mimeType === 'image/png' || value.mimeType === 'image/webp') &&
      isBase64(value.bytesBase64)
  }
  if (value.kind === 'ink') {
    if (typeof value.saved !== 'boolean') return false
    if (value.saved) return true
    return isRecord(value.ink) && isBase64(value.bytesBase64) &&
      (value.rawInkJson === undefined ||
        (typeof value.rawInkJson === 'string' && Boolean(value.rawInkJson) &&
          isNonNegativeInteger(value.rawInkJsonSize)))
  }
  return false
}

function isStoredDraft(value: unknown): value is StoredNoteDraft {
  if (!isRecord(value) || value.schemaVersion !== 1) return false
  if (!isRecord(value.binding) ||
      typeof value.binding.ownerId !== 'string' ||
      typeof value.binding.serverBinding !== 'string' ||
      typeof value.binding.noteId !== 'string') return false
  if (typeof value.title !== 'string' ||
      !Array.isArray(value.blocks) ||
      !value.blocks.every(isStoredBlock) ||
      (value.baseVersionId !== null && typeof value.baseVersionId !== 'string') ||
      (value.candidateVersionId !== undefined &&
        value.candidateVersionId !== null && typeof value.candidateVersionId !== 'string') ||
      (value.candidateInputSha256 !== undefined &&
        value.candidateInputSha256 !== null && typeof value.candidateInputSha256 !== 'string') ||
      (value.candidateFingerprint !== undefined && typeof value.candidateFingerprint !== 'string') ||
      (value.frozenMembers !== undefined &&
        (!Array.isArray(value.frozenMembers) || !value.frozenMembers.every(isFrozenCandidateMember))) ||
      (value.frozenSourceInputJson !== undefined && typeof value.frozenSourceInputJson !== 'string') ||
      (value.frozenPreservedFiles !== undefined &&
        (!Array.isArray(value.frozenPreservedFiles) ||
          !value.frozenPreservedFiles.every(isPreservedMaterialFile))) ||
      (value.frozenRevision !== undefined && !isNonNegativeInteger(value.frozenRevision)) ||
      typeof value.updatedAt !== 'string' ||
      !Number.isSafeInteger(value.localRevision) ||
      Number(value.localRevision) < 0 ||
      typeof value.localWriteId !== 'string' ||
      !value.localWriteId) return false
  if (value.omittedAttachmentCount !== undefined &&
      (!Number.isSafeInteger(value.omittedAttachmentCount) || Number(value.omittedAttachmentCount) < 0)) return false
  return true
}

function normalizeLegacyDraft(
  value: unknown,
  scope: NoteDraftScope,
): StoredNoteDraft | null {
  if (!isRecord(value) || (value.schemaVersion !== undefined && value.schemaVersion !== 0)) return null
  if (typeof value.title !== 'string' ||
      !Array.isArray(value.blocks) ||
      !value.blocks.every(isStoredBlock) ||
      (value.baseVersionId !== undefined && value.baseVersionId !== null && typeof value.baseVersionId !== 'string') ||
      typeof value.updatedAt !== 'string') return null
  return {
    schemaVersion: 1,
    binding: scope,
    title: value.title,
    blocks: value.blocks,
    baseVersionId: value.baseVersionId ?? null,
    candidateVersionId: null,
    candidateInputSha256: null,
    updatedAt: value.updatedAt,
    localRevision: 0,
    localWriteId: `legacy-${newWriteId()}`,
  }
}

function corruptResult(raw: string, key: string): Exclude<NoteDraftLoadResult, { status: 'none' }> {
  return {
    status: 'corrupt',
    raw,
    error: {
      code: 'corrupt',
      message: '本机草稿数据损坏，原始内容已保留且不会被自动覆盖。',
      recoveryKey: key,
    },
  }
}

function readDraft(
  scope: NoteDraftScope,
  key: string,
  raw: string,
): Exclude<NoteDraftLoadResult, { status: 'none' }> {
  let parsed: unknown
  try {
    parsed = JSON.parse(raw)
  } catch {
    return corruptResult(raw, key)
  }
  const normalized = normalizeLegacyDraft(parsed, scope) ?? (isStoredDraft(parsed) ? parsed : null)
  if (!normalized) return corruptResult(raw, key)
  if (!sameScope(normalized.binding, scope)) {
    return {
      status: 'corrupt',
      raw,
      error: {
        code: 'scope-mismatch',
        message: '本机草稿与当前账号、服务器或笔记不一致，未载入。',
        recoveryKey: key,
      },
    }
  }
  if (!Number.isFinite(Date.parse(normalized.updatedAt))) return corruptResult(raw, key)
  return { status: 'ok', draft: normalized }
}

export function loadNoteDraft(scope: NoteDraftScope, now = new Date()): NoteDraftLoadResult {
  const key = noteDraftStorageKey(scope)
  if (!key) {
    return {
      status: 'corrupt',
      raw: '',
      error: { code: 'unbound', message: '当前账号、服务器或笔记尚未绑定，不能读取本机草稿。' },
    }
  }
  const raw = safeGet(key)
  if (raw == null) return { status: 'none' }
  const loaded = readDraft(scope, key, raw)
  if (loaded.status !== 'ok') return loaded
  // A frozen candidate is not an ordinary autosave. It stays until the exact candidate receipt
  // authorizes cleanup (or the user explicitly releases it), even after the normal age window.
  if (!hasFrozenCandidateBinding(loaded.draft) &&
      Date.parse(loaded.draft.updatedAt) + NOTE_DRAFT_MAX_AGE_MS < now.getTime()) {
    safeRemove(key)
    return { status: 'none' }
  }
  return loaded
}

function scopedDraftPrefix(ownerId: string, serverBinding: string): string | null {
  if (!nonEmpty(ownerId) || !nonEmpty(serverBinding)) return null
  return [
    STORAGE_KEYS.nativeNoteDraftPrefix,
    encodeURIComponent(ownerId),
    encodeURIComponent(serverBinding),
  ].join('/') + '/'
}

/** List recoverable drafts for one owner/server without reading another account's keys. */
export function listNoteDrafts(
  ownerId: string,
  serverBinding: string,
  now = new Date(),
): NoteDraftSummary[] {
  const prefix = scopedDraftPrefix(ownerId, serverBinding)
  if (!prefix) return []
  const summaries: NoteDraftSummary[] = []
  for (const key of persistentStorageKeys(prefix)) {
    if (key.includes(`/${RECOVERY_SEGMENT}/`)) continue
    const noteSegment = key.slice(prefix.length)
    if (!noteSegment || noteSegment.includes('/')) continue
    let noteId: string
    try {
      noteId = decodeURIComponent(noteSegment)
    } catch {
      continue
    }
    const scope = { ownerId, serverBinding, noteId }
    if (noteDraftStorageKey(scope) !== key) continue
    const raw = safeGet(key)
    if (raw == null) continue
    const loaded = readDraft(scope, key, raw)
    if (loaded.status !== 'ok') continue
    if (!hasFrozenCandidateBinding(loaded.draft) &&
        Date.parse(loaded.draft.updatedAt) + NOTE_DRAFT_MAX_AGE_MS < now.getTime()) {
      safeRemove(key)
      continue
    }
    summaries.push({ draft: loaded.draft, storageKey: key })
  }
  return summaries.sort((left, right) =>
    Date.parse(right.draft.updatedAt) - Date.parse(left.draft.updatedAt))
}

function bytesToBase64(bytes: Uint8Array): string {
  let binary = ''
  const chunk = 0x8000
  for (let offset = 0; offset < bytes.length; offset += chunk) {
    binary += String.fromCharCode(...bytes.subarray(offset, Math.min(bytes.length, offset + chunk)))
  }
  return btoa(binary)
}

function base64ToBytes(value: string): Uint8Array {
  const binary = atob(value)
  const bytes = new Uint8Array(binary.length)
  for (let index = 0; index < binary.length; index += 1) {
    bytes[index] = binary.charCodeAt(index)
  }
  return bytes
}

const SHA256_HEX_PATTERN = /^[0-9a-f]{64}$/
const PHOTO_FILE_EXTENSIONS: Record<SupportedPhotoMime, string> = {
  'image/jpeg': 'jpg',
  'image/png': 'png',
  'image/webp': 'webp',
}

function isSupportedPhotoMime(value: unknown): value is SupportedPhotoMime {
  return value === 'image/jpeg' || value === 'image/png' || value === 'image/webp'
}

function isSha256Hex(value: unknown): value is string {
  return typeof value === 'string' && SHA256_HEX_PATTERN.test(value)
}

function isNonNegativeInteger(value: unknown): value is number {
  return Number.isSafeInteger(value) && Number(value) >= 0
}

function decodeBase64Bytes(value: unknown): Uint8Array | null {
  if (!isBase64(value)) return null
  try {
    return base64ToBytes(value)
  } catch {
    return null
  }
}

function photoMaterialPath(assetId: string, mimeType: SupportedPhotoMime): string {
  return `assets/${assetId}.${PHOTO_FILE_EXTENSIONS[mimeType]}`
}

function inkMaterialPath(blockId: string, sha256: string): string {
  return `assets/${blockId}-${sha256}.png`
}

const storedDraftEncoder = new TextEncoder()

/**
 * Persist the exact material object that was frozen for an upload, not only its block id.
 * A later current version may reuse the same block id with a different photo or without the
 * original ink preview, so a candidate-bound draft must be self-contained.
 */
function fixedPhotoPayload(
  block: { kind: 'photo' } & ExistingPhotoInput,
): SavedPhotoDraftBlock | null {
  if (!block.assetId || !isSupportedPhotoMime(block.mimeType) || !isSha256Hex(block.sha256)) return null
  if (!isNonNegativeInteger(block.fileIndex) || !block.bytes.length) return null
  const path = photoMaterialPath(block.assetId, block.mimeType)
  if (block.path !== undefined && block.path !== path) return null
  return {
    kind: 'photo',
    id: block.id,
    saved: true,
    assetId: block.assetId,
    materialId: block.assetId,
    mimeType: block.mimeType,
    path,
    sha256: block.sha256,
    sizeBytes: block.bytes.length,
    bytesBase64: bytesToBase64(block.bytes),
    fileIndex: block.fileIndex,
  }
}

function fixedInkPayload(
  block: { kind: 'ink' } & ExistingInkInput,
): SavedInkDraftBlock | null {
  if (!isRecord(block.ink) || !isSha256Hex(block.sha256) || !isSha256Hex(block.previewSha256)) return null
  if (!isNonNegativeInteger(block.fileIndex) || !block.bytes.length) return null
  const path = inkMaterialPath(block.id, block.sha256)
  if (block.path !== undefined && block.path !== path) return null
  const rawInkJson = block.rawInkJson ?? JSON.stringify(block.ink)
  const rawInkJsonSize = storedDraftEncoder.encode(rawInkJson).length
  if (!rawInkJsonSize) return null
  return {
    kind: 'ink',
    id: block.id,
    saved: true,
    materialId: path,
    path,
    sha256: block.sha256,
    previewSha256: block.previewSha256,
    sizeBytes: block.bytes.length,
    bytesBase64: bytesToBase64(block.bytes),
    ink: block.ink,
    rawInkJson,
    rawInkJsonSize,
    fileIndex: block.fileIndex,
  }
}

function storedPhotoInput(stored: SavedPhotoDraftBlock): ExistingPhotoInput | null {
  if (typeof stored.assetId !== 'string' || !stored.assetId) return null
  if (stored.materialId !== stored.assetId) return null
  if (!isSupportedPhotoMime(stored.mimeType)) return null
  if (!isSha256Hex(stored.sha256)) return null
  if (!isNonNegativeInteger(stored.sizeBytes) || !isNonNegativeInteger(stored.fileIndex)) return null
  const path = photoMaterialPath(stored.assetId, stored.mimeType)
  if (stored.path !== path) return null
  const bytes = decodeBase64Bytes(stored.bytesBase64)
  if (!bytes || bytes.length !== stored.sizeBytes) return null
  return {
    id: stored.id,
    assetId: stored.assetId,
    mimeType: stored.mimeType,
    sha256: stored.sha256,
    fileIndex: stored.fileIndex,
    bytes,
    path,
  }
}

function storedInkInput(stored: SavedInkDraftBlock): ExistingInkInput | null {
  if (!isRecord(stored.ink)) return null
  if (!isSha256Hex(stored.sha256) || !isSha256Hex(stored.previewSha256)) return null
  if (typeof stored.rawInkJson !== 'string' || !stored.rawInkJson) return null
  if (!isNonNegativeInteger(stored.rawInkJsonSize)) return null
  const rawInkJsonBytes = storedDraftEncoder.encode(stored.rawInkJson)
  if (rawInkJsonBytes.length !== stored.rawInkJsonSize) return null
  try {
    JSON.parse(stored.rawInkJson)
  } catch {
    return null
  }
  if (!isNonNegativeInteger(stored.sizeBytes) || !isNonNegativeInteger(stored.fileIndex)) return null
  const path = inkMaterialPath(stored.id, stored.sha256)
  if (stored.path !== path || stored.materialId !== path) return null
  const bytes = decodeBase64Bytes(stored.bytesBase64)
  if (!bytes || bytes.length !== stored.sizeBytes) return null
  return {
    id: stored.id,
    ink: stored.ink,
    sha256: stored.sha256,
    fileIndex: stored.fileIndex,
    bytes,
    path,
    previewSha256: stored.previewSha256,
    rawInkJson: stored.rawInkJson,
    rawInkJsonSize: stored.rawInkJsonSize,
  }
}

async function verifyStoredFixedMember(
  kind: 'photo' | 'ink',
  input: ExistingPhotoInput | ExistingInkInput,
): Promise<{ ok: boolean; error?: string }> {
  try {
    if (kind === 'photo') {
      const actual = await sha256Hex(input.bytes)
      return actual === input.sha256
        ? { ok: true }
        : { ok: false, error: `成员摘要不一致（${actual} != ${input.sha256}）` }
    }
    const ink = input as ExistingInkInput
    if (typeof ink.rawInkJson !== 'string' || !ink.rawInkJson ||
        !isNonNegativeInteger(ink.rawInkJsonSize)) {
      return { ok: false, error: '缺少冻结 ink 原始 JSON 或长度' }
    }
    const inkJsonBytes = storedDraftEncoder.encode(ink.rawInkJson)
    if (inkJsonBytes.length !== ink.rawInkJsonSize) {
      return {
        ok: false,
        error: `ink 原始 JSON 长度不一致（${inkJsonBytes.length} != ${ink.rawInkJsonSize}）`,
      }
    }
    const inkActual = await sha256Hex(inkJsonBytes)
    if (inkActual !== ink.sha256) {
      return {
        ok: false,
        error: `ink 摘要不一致（${inkActual} != ${ink.sha256}）`,
      }
    }
    let parsedRawInk: unknown
    try {
      parsedRawInk = JSON.parse(ink.rawInkJson)
    } catch {
      return { ok: false, error: 'ink 原始 JSON 无法解析' }
    }
    if (!jsonValuesEqual(parsedRawInk, ink.ink)) {
      return { ok: false, error: 'ink 解析对象与原始 JSON 不一致' }
    }
    const previewActual = await sha256Hex(ink.bytes)
    if (previewActual !== ink.previewSha256) {
      return {
        ok: false,
        error: `预览摘要不一致（${previewActual} != ${ink.previewSha256}）`,
      }
    }
    return { ok: true }
  } catch {
    return { ok: false, error: '固定材料摘要无法计算' }
  }
}

function preservedFileFromBundle(file: MaterialBundle['files'][number]): PreservedMaterialFile {
  return {
    path: file.path,
    kind: file.kind,
    sha256: file.sha256,
    sizeBytes: file.sizeBytes,
    ...(file.blockId !== undefined ? { blockId: file.blockId } : {}),
    ...(file.recordingId !== undefined ? { recordingId: file.recordingId } : {}),
    ...(file.segment !== undefined ? { segment: file.segment } : {}),
    ...(file.chunkIndex !== undefined ? { chunkIndex: file.chunkIndex } : {}),
    ...(file.samples !== undefined ? { samples: file.samples } : {}),
  }
}

/**
 * Turn a just-built candidate bundle into a self-contained frozen draft: exact member manifest,
 * exact input JSON and exact manifest files. Later current versions are never consulted.
 */
export async function prepareFrozenCandidateSnapshot(
  snapshot: NoteDraftSnapshot,
  bundle: MaterialBundle,
  candidateVersionId: string,
  candidateInputSha256: string,
): Promise<NoteDraftSnapshot> {
  if (bundle.versionId !== candidateVersionId) {
    throw new Error('冻结候选版本与本地材料包不一致')
  }
  const inputSha256 = await sha256Hex(storedDraftEncoder.encode(bundle.inputJson))
  if (inputSha256 !== candidateInputSha256) {
    throw new Error('冻结候选输入摘要与本地材料包不一致')
  }
  let parsedInput: {
    note?: { revision?: unknown; blocks?: unknown }
  }
  try {
    parsedInput = JSON.parse(bundle.inputJson) as typeof parsedInput
  } catch {
    throw new Error('冻结候选输入 JSON 无法解析')
  }
  const rawBlockJsonById = new Map<string, string>()
  const rawBlocks = splitJsonArrayValues(
    extractJsonValue(bundle.inputJson, ['note', 'blocks']),
  )
  for (const rawBlock of rawBlocks) {
    const parsed = JSON.parse(rawBlock) as { id?: unknown }
    if (typeof parsed.id === 'string' && parsed.id) rawBlockJsonById.set(parsed.id, rawBlock)
  }
  const fileIndexByPath = new Map(bundle.files.map((file, index) => [file.path, index]))
  const frozenMembers: FrozenCandidateMember[] = []
  const frozenBlocks: MaterialDraftBlock[] = []
  for (const block of snapshot.blocks) {
    if (block.kind === 'markdown') {
      frozenBlocks.push(block)
      continue
    }
    const fileKind = block.kind === 'photo' ? 'Photo' : 'InkPreview'
    const file = bundle.files.find((candidate) =>
      candidate.blockId === block.id && candidate.kind === fileKind)
    if (!file) throw new Error(`冻结候选缺少${block.kind === 'photo' ? '照片' : '手写预览'}成员 ${block.id}`)
    const rawBlockJson = rawBlockJsonById.get(block.id)
    if (!rawBlockJson) throw new Error(`冻结候选输入缺少成员 ${block.id}`)
    const bytesSha256 = await sha256Hex(block.bytes)
    if (bytesSha256 !== file.sha256) throw new Error(`冻结候选成员 ${block.id} 摘要与材料包不一致`)
    if (block.bytes.length !== file.sizeBytes) throw new Error(`冻结候选成员 ${block.id} 长度与材料包不一致`)
    const source = 'sha256' in block ? 'frozen' : 'new'
    if (block.kind === 'photo') {
      const expectedPath = photoMaterialPath(block.assetId, block.mimeType)
      if (file.path !== expectedPath) throw new Error(`冻结候选照片路径与材料包不一致：${block.id}`)
      frozenMembers.push({
        blockId: block.id,
        kind: 'photo',
        source,
        materialId: block.assetId,
        path: file.path,
        mimeType: block.mimeType,
        sha256: file.sha256,
        sizeBytes: file.sizeBytes,
        fileIndex: fileIndexByPath.get(file.path) ?? null,
      })
      frozenBlocks.push(block)
      continue
    }
    const rawInkJson = extractJsonValue(rawBlockJson, ['ink'])
    if (!rawInkJson) throw new Error(`冻结候选输入缺少原始 ink JSON：${block.id}`)
    let parsedInk: unknown
    try {
      parsedInk = JSON.parse(rawInkJson)
    } catch {
      throw new Error(`冻结候选原始 ink JSON 无法解析：${block.id}`)
    }
    if (!isRecord(parsedInk)) throw new Error(`冻结候选原始 ink JSON 不是对象：${block.id}`)
    const rawInkBytes = storedDraftEncoder.encode(rawInkJson)
    const inkSha256 = await sha256Hex(rawInkBytes)
    frozenMembers.push({
      blockId: block.id,
      kind: 'ink',
      source,
      materialId: file.path,
      path: file.path,
      sha256: inkSha256,
      previewSha256: file.sha256,
      sizeBytes: file.sizeBytes,
      fileIndex: fileIndexByPath.get(file.path) ?? null,
      rawInkJson,
      rawInkJsonSize: rawInkBytes.length,
    })
    frozenBlocks.push({
      ...block,
      rawInkJson,
      rawInkJsonSize: rawInkBytes.length,
    })
  }
  const revision = Number(parsedInput.note?.revision ?? 0)
  if (!Number.isSafeInteger(revision) || revision < 0) {
    throw new Error('冻结候选修订号无效')
  }
  return {
    ...snapshot,
    blocks: frozenBlocks,
    candidateVersionId,
    candidateInputSha256,
    frozenMembers,
    frozenSourceInputJson: bundle.inputJson,
    frozenPreservedFiles: bundle.files.map(preservedFileFromBundle),
    frozenRevision: revision,
  }
}

function snapshotMissingFixedMedia(snapshot: NoteDraftSnapshot): string | null {
  for (const block of snapshot.blocks) {
    if (block.kind === 'markdown' || !('sha256' in block)) continue
    const fixed = block.kind === 'photo'
      ? fixedPhotoPayload(block)
      : fixedInkPayload(block)
    if (!fixed) return block.kind === 'photo' ? '照片' : '手写卡片'
  }
  return null
}

function draftUsesFixedMedia(draft: StoredNoteDraft): boolean {
  return hasFrozenCandidateBinding(draft) || draft.blocks.some((block) =>
    block.kind !== 'markdown' && block.saved && typeof block.bytesBase64 === 'string')
}

function serializeBlock(
  block: MaterialDraftBlock,
  omitNewAttachments: boolean,
  includeFixedMedia: boolean,
): StoredNoteDraftBlock | null {
  if (block.kind === 'markdown') {
    return { kind: 'markdown', id: block.id, text: block.text }
  }
  if ('sha256' in block) {
    if (block.kind === 'photo') {
      if (includeFixedMedia) {
        const fixed = fixedPhotoPayload(block)
        if (fixed) return fixed
      }
      return { kind: 'photo', id: block.id, saved: true }
    }
    if (includeFixedMedia) {
      const fixed = fixedInkPayload(block)
      if (fixed) return fixed
    }
    return { kind: 'ink', id: block.id, saved: true }
  }
  if (omitNewAttachments) return null
  if (block.kind === 'photo') {
    return {
      kind: 'photo',
      id: block.id,
      saved: false,
      assetId: block.assetId,
      mimeType: block.mimeType,
      bytesBase64: bytesToBase64(block.bytes),
    }
  }
  return {
    kind: 'ink',
    id: block.id,
    saved: false,
    ink: block.ink,
    bytesBase64: bytesToBase64(block.bytes),
    ...(block.rawInkJson ? { rawInkJson: block.rawInkJson } : {}),
    ...(isNonNegativeInteger(block.rawInkJsonSize)
      ? { rawInkJsonSize: block.rawInkJsonSize }
      : {}),
  }
}

function serializeSnapshot(
  snapshot: NoteDraftSnapshot,
  omitNewAttachments: boolean,
  includeFixedMedia: boolean,
): { blocks: StoredNoteDraftBlock[]; omittedAttachmentCount: number } {
  const blocks: StoredNoteDraftBlock[] = []
  let omittedAttachmentCount = 0
  for (const block of snapshot.blocks) {
    const serialized = serializeBlock(block, omitNewAttachments, includeFixedMedia)
    if (serialized) blocks.push(serialized)
    else omittedAttachmentCount += 1
  }
  return { blocks, omittedAttachmentCount }
}

function storedDraftMatchesSnapshot(draft: StoredNoteDraft, snapshot: NoteDraftSnapshot): boolean {
  if (draft.title !== snapshot.title || draft.baseVersionId !== snapshot.baseVersionId) return false
  if (Object.prototype.hasOwnProperty.call(snapshot, 'candidateVersionId') &&
      (draft.candidateVersionId ?? null) !== (snapshot.candidateVersionId ?? null)) return false
  if (Object.prototype.hasOwnProperty.call(snapshot, 'candidateInputSha256') &&
      (draft.candidateInputSha256 ?? null) !== (snapshot.candidateInputSha256 ?? null)) return false
  const omittedAttachmentCount = draft.omittedAttachmentCount ?? 0
  const serialized = serializeSnapshot(
    snapshot,
    omittedAttachmentCount > 0,
    draftUsesFixedMedia(draft),
  )
  return serialized.omittedAttachmentCount === omittedAttachmentCount &&
    JSON.stringify(serialized.blocks) === JSON.stringify(draft.blocks)
}

/** True only when the persisted draft contains every material in the snapshot, with no omission. */
export function noteDraftFullyMatchesSnapshot(
  draft: StoredNoteDraft,
  snapshot: NoteDraftSnapshot,
): boolean {
  if ((draft.omittedAttachmentCount ?? 0) !== 0 ||
      !storedDraftMatchesSnapshot(draft, snapshot)) return false
  if (snapshot.frozenMembers &&
      JSON.stringify(draft.frozenMembers) !== JSON.stringify(snapshot.frozenMembers)) return false
  if (snapshot.frozenSourceInputJson !== undefined &&
      draft.frozenSourceInputJson !== snapshot.frozenSourceInputJson) return false
  if (snapshot.frozenPreservedFiles &&
      JSON.stringify(draft.frozenPreservedFiles) !== JSON.stringify(snapshot.frozenPreservedFiles)) return false
  if (snapshot.frozenRevision !== undefined && draft.frozenRevision !== snapshot.frozenRevision) return false
  return true
}

/**
 * Small local fingerprint over the persisted draft projection. This is not a security hash:
 * it only proves that the user has not changed the draft since the candidate was submitted.
 */
function localFingerprint(value: string): string {
  let left = 0xdeadbeef
  let right = 0x41c6ce57
  for (let index = 0; index < value.length; index += 1) {
    const code = value.charCodeAt(index)
    left = Math.imul(left ^ code, 2_654_435_761)
    right = Math.imul(right ^ code, 1_597_334_677)
  }
  left = Math.imul(left ^ (left >>> 16), 2_246_822_507) ^
    Math.imul(right ^ (right >>> 13), 3_266_489_909)
  right = Math.imul(right ^ (right >>> 16), 2_246_822_507) ^
    Math.imul(left ^ (left >>> 13), 3_266_489_909)
  return `${(right >>> 0).toString(16).padStart(8, '0')}${(left >>> 0).toString(16).padStart(8, '0')}`
}

function candidateFingerprint(
  title: string,
  baseVersionId: string | null,
  blocks: readonly StoredNoteDraftBlock[],
): string {
  return localFingerprint(JSON.stringify({ title, baseVersionId, blocks }))
}

/** True only when the persisted draft still matches what was submitted as its candidate. */
export function noteDraftMatchesCandidate(draft: StoredNoteDraft): boolean {
  return Boolean(draft.candidateVersionId &&
    draft.candidateFingerprint &&
    draft.candidateFingerprint === candidateFingerprint(draft.title, draft.baseVersionId, draft.blocks))
}

function recoveryKey(key: string, now: Date): string {
  return `${key}/${RECOVERY_SEGMENT}/${now.getTime()}-${newWriteId()}`
}

function preserveRecovery(key: string, raw: string, now: Date): string | undefined {
  const target = recoveryKey(key, now)
  return safeSet(target, raw) ? target : undefined
}

function recordFor(
  scope: NoteDraftScope,
  snapshot: NoteDraftSnapshot,
  previous: StoredNoteDraft | null,
  now: Date,
  omitNewAttachments: boolean,
  includeFixedMedia: boolean,
): StoredNoteDraft {
  const serialized = serializeSnapshot(snapshot, omitNewAttachments, includeFixedMedia)
  const candidateSpecified = Object.prototype.hasOwnProperty.call(snapshot, 'candidateVersionId')
  const candidateVersionId = candidateSpecified
    ? snapshot.candidateVersionId ?? null
    : previous?.candidateVersionId ?? null
  const sameCandidate = Boolean(candidateVersionId) &&
    previous?.candidateVersionId === candidateVersionId
  const candidateInputSha256 = sameCandidate
    ? snapshot.candidateInputSha256 ?? previous?.candidateInputSha256 ?? null
    : snapshot.candidateInputSha256 ?? null
  const fingerprint = candidateVersionId
    ? sameCandidate && previous?.candidateFingerprint
      ? previous.candidateFingerprint
      : candidateFingerprint(snapshot.title, snapshot.baseVersionId, serialized.blocks)
    : undefined
  const keepPreviousFrozen = Boolean(candidateVersionId) && sameCandidate
  const frozenMembers = snapshot.frozenMembers ??
    (keepPreviousFrozen ? previous?.frozenMembers : undefined)
  const frozenSourceInputJson = snapshot.frozenSourceInputJson ??
    (keepPreviousFrozen ? previous?.frozenSourceInputJson : undefined)
  const frozenPreservedFiles = snapshot.frozenPreservedFiles ??
    (keepPreviousFrozen ? previous?.frozenPreservedFiles : undefined)
  const frozenRevision = snapshot.frozenRevision ??
    (keepPreviousFrozen ? previous?.frozenRevision : undefined)
  return {
    schemaVersion: 1,
    binding: scope,
    title: snapshot.title,
    blocks: serialized.blocks,
    baseVersionId: snapshot.baseVersionId,
    candidateVersionId,
    candidateInputSha256,
    ...(fingerprint ? { candidateFingerprint: fingerprint } : {}),
    ...(frozenMembers ? { frozenMembers } : {}),
    ...(frozenSourceInputJson ? { frozenSourceInputJson } : {}),
    ...(frozenPreservedFiles ? { frozenPreservedFiles } : {}),
    ...(frozenRevision !== undefined ? { frozenRevision } : {}),
    updatedAt: nowIso(now),
    localRevision: (previous?.localRevision ?? 0) + 1,
    localWriteId: newWriteId(),
    ...(serialized.omittedAttachmentCount > 0
      ? { omittedAttachmentCount: serialized.omittedAttachmentCount }
      : {}),
  }
}

function tooLargeError(): NoteDraftStorageError {
  return {
    code: 'too-large',
    message: '本机草稿超过浏览器存储上限，未覆盖已保存草稿；请尽快保存到服务器。',
  }
}

function frozenCandidateTooLargeError(): NoteDraftStorageError {
  return {
    code: 'too-large',
    message: '冻结候选包含的新增附件超过浏览器持久存储上限，未开始上传；请减少新增附件或清理本机存储后重试。',
  }
}

function durableWriteFailedError(): NoteDraftStorageError {
  return {
    code: 'write-failed',
    message: '浏览器持久存储不可用或写入后无法读回，冻结候选尚未保存，未开始上传；请允许本站使用本机存储后重试。',
  }
}

function fixedMediaIdentityError(): NoteDraftStorageError {
  return {
    code: 'write-failed',
    message: '冻结候选缺少已保存照片或手写的固定材料身份（材料类型、材料标识、块标识、摘要或长度），未开始上传；请关闭并重新打开该版本后重试。',
  }
}

export function saveNoteDraft(
  scope: NoteDraftScope,
  snapshot: NoteDraftSnapshot,
  expectedRevision?: number,
  now = new Date(),
  options: NoteDraftSaveOptions = {},
): NoteDraftSaveResult {
  const key = noteDraftStorageKey(scope)
  if (!key) {
    return {
      ok: false,
      error: { code: 'unbound', message: '当前账号、服务器或笔记尚未绑定，未写入本机草稿。' },
    }
  }
  const raw = safeGet(key)
  let previous: StoredNoteDraft | null = null
  if (raw != null) {
    const loaded = readDraft(scope, key, raw)
    if (loaded.status !== 'ok') {
      const recovery = preserveRecovery(key, raw, now)
      return {
        ok: false,
        error: {
          ...loaded.error,
          message: `${loaded.error.message} 新内容未覆盖该键，已另存恢复副本。`,
          ...(recovery ? { recoveryKey: recovery } : {}),
        },
      }
    }
    previous = loaded.draft
  }
  const revision = previous?.localRevision ?? 0
  const candidateBound = Boolean(
    snapshot.candidateVersionId ||
    snapshot.candidateInputSha256 ||
    previous?.candidateVersionId ||
    previous?.candidateInputSha256,
  )
  if (candidateBound || options.requireComplete) {
    const missing = snapshotMissingFixedMedia(snapshot)
    if (missing) return { ok: false, error: fixedMediaIdentityError() }
  }
  if (expectedRevision !== undefined && expectedRevision !== revision &&
      (!previous || !storedDraftMatchesSnapshot(previous, snapshot))) {
    const recovery = preserveRecovery(key, JSON.stringify({
      schemaVersion: 1,
      binding: scope,
      title: snapshot.title,
      blocks: serializeSnapshot(snapshot, false, candidateBound).blocks,
      baseVersionId: snapshot.baseVersionId,
      updatedAt: nowIso(now),
      localRevision: revision,
      localWriteId: newWriteId(),
    }), now)
    return {
      ok: false,
      error: {
        code: 'cross-tab-conflict',
        message: '另一标签页已更新本机草稿；本页内容未覆盖它，已另存恢复副本，请先核对再保存。',
        ...(recovery ? { recoveryKey: recovery } : {}),
      },
    }
  }

  let next = recordFor(scope, snapshot, previous, now, false, candidateBound)
  let serialized = JSON.stringify(next)
  if (serialized.length > NOTE_DRAFT_MAX_CHARACTERS) {
    if (candidateBound || options.requireComplete) {
      return { ok: false, error: frozenCandidateTooLargeError() }
    }
    const fallback = recordFor(scope, { ...snapshot, blocks: snapshot.blocks }, previous, now, true, false)
    const fallbackJson = JSON.stringify(fallback)
    if (fallbackJson.length > NOTE_DRAFT_MAX_CHARACTERS) {
      return { ok: false, error: tooLargeError() }
    }
    if (raw != null) preserveRecovery(key, raw, now)
    next = fallback
    serialized = fallbackJson
  }
  if (!safeSet(key, serialized)) {
    if (raw != null) safeSet(key, raw)
    else safeRemove(key)
    return {
      ok: false,
      error: candidateBound || options.requireComplete
        ? durableWriteFailedError()
        : { code: 'write-failed', message: '浏览器未允许写入本机草稿；当前页面内容仍在，可稍后重试。' },
    }
  }
  return { ok: true, draft: next }
}

export function saveCandidateDraft(
  scope: NoteDraftScope,
  snapshot: NoteCandidateDraftSnapshot,
  now = new Date(),
): NoteDraftSaveResult {
  const key = candidateDraftStorageKey(scope, snapshot.candidateVersionId)
  if (!key) {
    return {
      ok: false,
      error: { code: 'unbound', message: '当前账号、服务器或笔记尚未绑定，未写入候选草稿。' },
    }
  }
  const raw = safeGet(key)
  let previous: StoredNoteDraft | null = null
  if (raw != null) {
    const loaded = readDraft(scope, key, raw)
    if (loaded.status !== 'ok') {
      const recovery = preserveRecovery(key, raw, now)
      return {
        ok: false,
        error: {
          ...loaded.error,
          message: `${loaded.error.message} 新候选未覆盖该槽，已另存恢复副本。`,
          ...(recovery ? { recoveryKey: recovery } : {}),
        },
      }
    }
    previous = loaded.draft
  }
  const missing = snapshotMissingFixedMedia(snapshot)
  if (missing) return { ok: false, error: fixedMediaIdentityError() }
  const next = recordFor(scope, snapshot, previous, now, false, true)
  const serialized = JSON.stringify(next)
  if (serialized.length > NOTE_DRAFT_MAX_CHARACTERS) {
    return { ok: false, error: frozenCandidateTooLargeError() }
  }
  if (!safeSet(key, serialized)) {
    if (raw != null) safeSet(key, raw)
    else safeRemove(key)
    return {
      ok: false,
      error: durableWriteFailedError(),
    }
  }
  return { ok: true, draft: next }
}

export function loadCandidateDraft(
  scope: NoteDraftScope,
  versionId: string,
  _now = new Date(),
): NoteDraftLoadResult {
  const key = candidateDraftStorageKey(scope, versionId)
  if (!key) {
    return {
      status: 'corrupt',
      raw: '',
      error: { code: 'unbound', message: '当前账号、服务器或笔记尚未绑定，不能读取候选草稿。' },
    }
  }
  const raw = safeGet(key)
  if (raw == null) return { status: 'none' }
  const loaded = readDraft(scope, key, raw)
  if (loaded.status !== 'ok') return loaded
  // Candidate slots are intentionally not age-expired: only a matching Uploaded receipt or an
  // explicit user action may release the frozen local copy.
  return loaded
}

export function clearCandidateDraft(
  scope: NoteDraftScope,
  versionId: string,
  expectedRevision?: number,
): NoteDraftClearResult {
  const key = candidateDraftStorageKey(scope, versionId)
  if (!key) {
    return { ok: false, error: { code: 'unbound', message: '当前账号、服务器或笔记尚未绑定，未清理候选草稿。' } }
  }
  const raw = safeGet(key)
  if (raw == null) return { ok: true }
  const loaded = readDraft(scope, key, raw)
  if (loaded.status !== 'ok') return { ok: false, error: loaded.error }
  if (expectedRevision !== undefined && loaded.draft.localRevision !== expectedRevision) {
    return {
      ok: false,
      error: {
        code: 'cross-tab-conflict',
        message: '候选草稿已被另一标签页更新；为免误删，本页没有清理它。',
      },
    }
  }
  if (!safeRemove(key)) {
    return {
      ok: false,
      error: { code: 'write-failed', message: '浏览器未允许清理候选草稿；当前内容仍保留在本机。' },
    }
  }
  return { ok: true }
}

export function listCandidateDrafts(
  scope: NoteDraftScope,
  _now = new Date(),
): NoteCandidateDraftSummary[] {
  const base = noteDraftStorageKey(scope)
  if (!base) return []
  const prefix = `${base}/${CANDIDATE_SEGMENT}/`
  const summaries: NoteCandidateDraftSummary[] = []
  for (const key of persistentStorageKeys(prefix)) {
    if (!key.startsWith(prefix)) continue
    const segment = key.slice(prefix.length)
    if (!segment || segment.includes('/')) continue
    let versionId: string
    try {
      versionId = decodeURIComponent(segment)
    } catch {
      continue
    }
    const raw = safeGet(key)
    if (raw == null) continue
    const loaded = readDraft(scope, key, raw)
    if (loaded.status !== 'ok') continue
    summaries.push({ versionId, draft: loaded.draft, storageKey: key })
  }
  return summaries.sort((left, right) =>
    Date.parse(right.draft.updatedAt) - Date.parse(left.draft.updatedAt))
}

export function clearNoteDraft(
  scope: NoteDraftScope,
  expectedRevision?: number,
): NoteDraftClearResult {
  const key = noteDraftStorageKey(scope)
  if (!key) {
    return { ok: false, error: { code: 'unbound', message: '当前账号、服务器或笔记尚未绑定，未清理本机草稿。' } }
  }
  const raw = safeGet(key)
  if (raw == null) return { ok: true }
  const loaded = readDraft(scope, key, raw)
  if (loaded.status !== 'ok') {
    return { ok: false, error: loaded.error }
  }
  if (expectedRevision !== undefined && loaded.draft.localRevision !== expectedRevision) {
    return {
      ok: false,
      error: {
        code: 'cross-tab-conflict',
        message: '另一标签页已更新本机草稿；为免误删，本页没有清理它。',
      },
    }
  }
  if (!safeRemove(key)) {
    return {
      ok: false,
      error: { code: 'write-failed', message: '浏览器未允许清理本机草稿；当前内容仍保留在本机。' },
    }
  }
  return { ok: true }
}

/**
 * Clear a draft only when its stored content still matches the snapshot that just reached the server.
 * A debounce may advance localRevision after the pre-save write; content equality makes that safe.
 * Over-budget drafts persist only the title/body projection, so compare that projection instead of
 * the full attachment snapshot; a different projection from another tab is preserved.
 */
export function clearNoteDraftForSnapshot(
  scope: NoteDraftScope,
  snapshot: NoteDraftSnapshot,
): NoteDraftClearResult {
  const key = noteDraftStorageKey(scope)
  if (!key) {
    return { ok: false, error: { code: 'unbound', message: '当前账号、服务器或笔记尚未绑定，未清理本机草稿。' } }
  }
  const raw = safeGet(key)
  if (raw == null) return { ok: true }
  const loaded = readDraft(scope, key, raw)
  if (loaded.status !== 'ok') return { ok: false, error: loaded.error }
  if (!storedDraftMatchesSnapshot(loaded.draft, snapshot)) {
    return {
      ok: false,
      error: {
        code: 'cross-tab-conflict',
        message: '本机草稿内容已与本次保存不同，未自动清理，请核对后再决定。',
      },
    }
  }
  return clearNoteDraft(scope, loaded.draft.localRevision)
}

/**
 * Explicitly release a corrupt draft slot after preserving its raw bytes under a recovery key.
 * This is only called after the user chooses recovery; automatic writes never overwrite corruption.
 */
export function preserveAndClearNoteDraft(
  scope: NoteDraftScope,
  now = new Date(),
): NoteDraftClearResult {
  const key = noteDraftStorageKey(scope)
  if (!key) {
    return { ok: false, error: { code: 'unbound', message: '当前账号、服务器或笔记尚未绑定，不能清理本机草稿。' } }
  }
  const raw = safeGet(key)
  if (raw == null) return { ok: true }
  const recovery = preserveRecovery(key, raw, now)
  if (!recovery) {
    return {
      ok: false,
      error: { code: 'write-failed', message: '未能另存损坏草稿的恢复副本，因此没有清理原数据。' },
    }
  }
  if (!safeRemove(key)) {
    return {
      ok: false,
      error: { code: 'write-failed', message: '恢复副本已保存，但浏览器拒绝清理原草稿。' },
    }
  }
  return { ok: true }
}

export function restoreStoredBlocks(
  draft: StoredNoteDraft,
  serverBlocks: readonly MaterialDraftBlock[],
  options: RestoreStoredBlockOptions = {},
): RestoredDraftBlocks {
  const fixedMediaOnly = options.fixedMediaOnly ?? hasFrozenCandidateBinding(draft)
  const serverById = new Map(serverBlocks.map((block) => [block.id, block]))
  const blocks: MaterialDraftBlock[] = []
  let missingBlockCount = 0
  for (const stored of draft.blocks) {
    if (stored.kind === 'markdown') {
      const source = serverById.get(stored.id)
      blocks.push({
        kind: 'markdown',
        id: stored.id,
        text: stored.text,
        ...(source?.kind === 'markdown' && source.source ? { source: source.source } : {}),
      })
      continue
    }
    if (stored.saved) {
      if (fixedMediaOnly) {
        if (stored.kind === 'photo') {
          const fixed = storedPhotoInput(stored)
          if (fixed) blocks.push({ kind: 'photo', ...fixed })
          else missingBlockCount += 1
        } else {
          const fixed = storedInkInput(stored)
          if (fixed) blocks.push({ kind: 'ink', ...fixed })
          else missingBlockCount += 1
        }
        continue
      }
      const source = serverById.get(stored.id)
      if (source?.kind === stored.kind) {
        blocks.push(source)
      } else {
        missingBlockCount += 1
      }
      continue
    }
    if (stored.kind === 'photo') {
      blocks.push({
        kind: 'photo',
        id: stored.id,
        assetId: stored.assetId,
        mimeType: stored.mimeType,
        bytes: base64ToBytes(stored.bytesBase64),
      })
    } else {
      blocks.push({
        kind: 'ink',
        id: stored.id,
        ink: stored.ink,
        bytes: base64ToBytes(stored.bytesBase64),
      })
    }
  }
  return { blocks, missingBlockCount }
}

async function verifyFrozenMemberBlock(
  member: FrozenCandidateMember,
  block: StoredNoteDraftBlock | undefined,
): Promise<{ ok: true; block: MaterialDraftBlock } | { ok: false; error: string }> {
  if (!block) return { ok: false, error: '成员块记录缺失' }
  if (member.source === 'frozen') {
    if (member.kind === 'photo') {
      if (block.kind !== 'photo' || !block.saved) {
        return { ok: false, error: '冻结照片成员被缺失或未保存内容替换' }
      }
      const input = storedPhotoInput(block)
      if (!input ||
          block.materialId !== member.materialId ||
          input.path !== member.path ||
          input.mimeType !== member.mimeType ||
          input.fileIndex !== member.fileIndex ||
          input.sha256 !== member.sha256 ||
          input.bytes.length !== member.sizeBytes) {
        return { ok: false, error: '固定照片身份、路径、长度或摘要与冻结清单不一致' }
      }
      const verification = await verifyStoredFixedMember('photo', input)
      return verification.ok
        ? { ok: true, block: { kind: 'photo', ...input } }
        : { ok: false, error: verification.error ?? '固定照片摘要不一致' }
    }
    if (block.kind !== 'ink' || !block.saved) {
      return { ok: false, error: '冻结手写成员被缺失或未保存内容替换' }
    }
    const input = storedInkInput(block)
    if (!input ||
        block.materialId !== member.materialId ||
        input.path !== member.path ||
        input.fileIndex !== member.fileIndex ||
        input.sha256 !== member.sha256 ||
        input.previewSha256 !== member.previewSha256 ||
        input.bytes.length !== member.sizeBytes ||
        input.rawInkJson !== member.rawInkJson ||
        input.rawInkJsonSize !== member.rawInkJsonSize) {
      return { ok: false, error: '固定手写身份、原始 JSON、长度或摘要与冻结清单不一致' }
    }
    const verification = await verifyStoredFixedMember('ink', input)
    return verification.ok
      ? { ok: true, block: { kind: 'ink', ...input } }
      : { ok: false, error: verification.error ?? '固定手写摘要不一致' }
  }
  if (member.kind === 'photo') {
    if (block.kind !== 'photo' || block.saved) {
      return { ok: false, error: '新增照片成员被缺失或固定材料记录替换' }
    }
    if (!block.assetId || !isSupportedPhotoMime(block.mimeType) ||
        member.materialId !== block.assetId ||
        member.path !== photoMaterialPath(block.assetId, block.mimeType) ||
        member.mimeType !== block.mimeType) {
      return { ok: false, error: '新增照片身份或路径与冻结清单不一致' }
    }
    const bytes = decodeBase64Bytes(block.bytesBase64)
    if (!bytes || bytes.length !== member.sizeBytes) {
      return { ok: false, error: '新增照片长度与冻结清单不一致' }
    }
    const digest = await sha256Hex(bytes)
    if (digest !== member.sha256) return { ok: false, error: '新增照片摘要不一致' }
    return {
      ok: true,
      block: {
        kind: 'photo',
        id: block.id,
        assetId: block.assetId,
        mimeType: block.mimeType,
        bytes,
      },
    }
  }
  if (block.kind !== 'ink' || block.saved) {
    return { ok: false, error: '新增手写成员被缺失或固定材料记录替换' }
  }
  if (!isRecord(block.ink) ||
      block.rawInkJson !== member.rawInkJson ||
      block.rawInkJsonSize !== member.rawInkJsonSize ||
      typeof member.rawInkJson !== 'string' ||
      !isNonNegativeInteger(member.rawInkJsonSize)) {
    return { ok: false, error: '新增手写原始 JSON 与冻结清单不一致' }
  }
  let parsedRawInk: unknown
  try {
    parsedRawInk = JSON.parse(member.rawInkJson)
  } catch {
    return { ok: false, error: '新增手写原始 JSON 无法解析' }
  }
  if (!jsonValuesEqual(parsedRawInk, block.ink)) {
    return { ok: false, error: '新增手写解析对象与冻结原始 JSON 不一致' }
  }
  const rawInkBytes = storedDraftEncoder.encode(member.rawInkJson)
  if (rawInkBytes.length !== member.rawInkJsonSize ||
      await sha256Hex(rawInkBytes) !== member.sha256) {
    return { ok: false, error: '新增手写摘要或长度不一致' }
  }
  const bytes = decodeBase64Bytes(block.bytesBase64)
  if (!bytes || bytes.length !== member.sizeBytes ||
      await sha256Hex(bytes) !== member.previewSha256) {
    return { ok: false, error: '新增手写预览摘要或长度不一致' }
  }
  return {
    ok: true,
    block: {
      kind: 'ink',
      id: block.id,
      ink: block.ink,
      bytes,
      rawInkJson: member.rawInkJson,
      rawInkJsonSize: member.rawInkJsonSize,
    },
  }
}

async function verifyFrozenCandidateSnapshot(draft: StoredNoteDraft): Promise<{
  verification: StoredDraftMaterialVerification
  restoredById: Map<string, MaterialDraftBlock>
}> {
  const failures: string[] = []
  let missingBlockCount = 0
  const restoredById = new Map<string, MaterialDraftBlock>()
  const manifest = draft.frozenMembers
  if (!manifest) {
    const mediaBlocks = draft.blocks.filter((block) => block.kind !== 'markdown')
    return {
      verification: {
        ok: false,
        missingBlockCount: mediaBlocks.length,
        reason: `缺少冻结候选成员清单，无法确认全体照片与手写成员${
          mediaBlocks.length ? `：${mediaBlocks.map((block) => block.id).join('、')}` : ''
        }`,
      },
      restoredById,
    }
  }
  if (!draft.frozenSourceInputJson ||
      !draft.frozenPreservedFiles ||
      draft.frozenRevision === undefined ||
      !draft.baseVersionId) {
    return {
      verification: {
        ok: false,
        missingBlockCount: manifest.length,
        reason: '缺少冻结候选材料上下文（输入 JSON、文件清单、基线或修订号）',
      },
      restoredById,
    }
  }
  const sourceBytes = storedDraftEncoder.encode(draft.frozenSourceInputJson)
  if (await sha256Hex(sourceBytes) !== draft.candidateInputSha256) {
    return {
      verification: {
        ok: false,
        missingBlockCount: manifest.length,
        reason: '冻结候选输入 JSON 摘要与候选身份不一致',
      },
      restoredById,
    }
  }
  let sourceInput: {
    id?: unknown
    note?: { blocks?: unknown }
  }
  try {
    sourceInput = JSON.parse(draft.frozenSourceInputJson) as typeof sourceInput
  } catch {
    return {
      verification: {
        ok: false,
        missingBlockCount: manifest.length,
        reason: '冻结候选输入 JSON 无法解析',
      },
      restoredById,
    }
  }
  if (sourceInput.id !== draft.candidateVersionId) {
    return {
      verification: {
        ok: false,
        missingBlockCount: manifest.length,
        reason: '冻结候选输入 JSON 的版本身份不一致',
      },
      restoredById,
    }
  }
  const sourceBlockById = new Map<string, string>()
  for (const rawBlock of splitJsonArrayValues(
    extractJsonValue(draft.frozenSourceInputJson, ['note', 'blocks']),
  )) {
    const id = (JSON.parse(rawBlock) as { id?: unknown }).id
    if (typeof id === 'string' && id) sourceBlockById.set(id, rawBlock)
  }
  const preservedByPath = new Map(draft.frozenPreservedFiles.map((file) => [file.path, file]))
  const manifestIds = new Set(manifest.map((member) => member.blockId))
  if (manifestIds.size !== manifest.length) {
    return {
      verification: {
        ok: false,
        missingBlockCount: manifest.length,
        reason: '冻结候选成员清单包含重复块身份',
      },
      restoredById,
    }
  }
  const blocksById = new Map<string, StoredNoteDraftBlock>()
  for (const block of draft.blocks) {
    if (block.kind === 'markdown') continue
    if (blocksById.has(block.id)) {
      failures.push(`成员块 ${block.id} 重复`)
      missingBlockCount += 1
      continue
    }
    blocksById.set(block.id, block)
    if (!manifestIds.has(block.id)) {
      failures.push(`出现冻结清单之外的${block.kind === 'photo' ? '照片' : '手写卡片'}块 ${block.id}`)
      missingBlockCount += 1
    }
  }
  for (const member of manifest) {
    const label = member.kind === 'photo' ? '照片' : '手写卡片'
    const sourceBlockJson = sourceBlockById.get(member.blockId)
    const preserved = member.path ? preservedByPath.get(member.path) : undefined
    if (!sourceBlockJson) {
      failures.push(`${label}块 ${member.blockId} 不在冻结候选输入中`)
      missingBlockCount += 1
      continue
    }
    if (!preserved ||
        preserved.kind !== (member.kind === 'photo' ? 'Photo' : 'InkPreview') ||
        preserved.sha256 !== (member.kind === 'photo' ? member.sha256 : member.previewSha256) ||
        preserved.sizeBytes !== member.sizeBytes ||
        (preserved.blockId ?? null) !== member.blockId) {
      failures.push(`${label}块 ${member.blockId} 的冻结文件清单不完整`)
      missingBlockCount += 1
      continue
    }
    if (member.kind === 'ink') {
      const rawInkJson = extractJsonValue(sourceBlockJson, ['ink'])
      if (rawInkJson !== member.rawInkJson ||
          storedDraftEncoder.encode(rawInkJson ?? '').length !== member.rawInkJsonSize) {
        failures.push(`手写卡片块 ${member.blockId} 的原始 JSON 与冻结候选输入不一致`)
        missingBlockCount += 1
        continue
      }
    }
    const verified = await verifyFrozenMemberBlock(member, blocksById.get(member.blockId))
    if (!verified.ok) {
      failures.push(`${label}块 ${member.blockId} ${verified.error}`)
      missingBlockCount += 1
      continue
    }
    restoredById.set(member.blockId, verified.block)
  }
  return {
    verification: {
      ok: failures.length === 0,
      missingBlockCount,
      ...(failures.length ? { reason: failures.join('；') } : {}),
    },
    restoredById,
  }
}

/**
 * Restore a candidate-bound draft only from its own frozen material snapshot and verify every
 * member digest/length. The current version's same-id blocks are never a substitute for a
 * missing original; an incomplete frozen record is reported so the editor can block saving.
 */
export async function restoreStoredBlocksVerified(
  draft: StoredNoteDraft,
  serverBlocks: readonly MaterialDraftBlock[],
  options: RestoreStoredBlockOptions = {},
): Promise<VerifiedRestoredDraftBlocks> {
  const fixedMediaOnly = options.fixedMediaOnly ?? hasFrozenCandidateBinding(draft)
  if (fixedMediaOnly) {
    const frozen = await verifyFrozenCandidateSnapshot(draft).catch((failure): {
      verification: StoredDraftMaterialVerification
      restoredById: Map<string, MaterialDraftBlock>
    } => ({
      verification: {
        ok: false,
        missingBlockCount: draft.frozenMembers?.length ?? 0,
        reason: `固定材料校验失败：${failure instanceof Error ? failure.message : String(failure)}`,
      },
      restoredById: new Map(),
    }))
    const serverById = new Map(serverBlocks.map((block) => [block.id, block]))
    const blocks: MaterialDraftBlock[] = []
    for (const stored of draft.blocks) {
      if (stored.kind === 'markdown') {
        const source = serverById.get(stored.id)
        blocks.push({
          kind: 'markdown',
          id: stored.id,
          text: stored.text,
          ...(source?.kind === 'markdown' && source.source ? { source: source.source } : {}),
        })
        continue
      }
      const restored = frozen.restoredById.get(stored.id)
      if (restored) blocks.push(restored)
    }
    return {
      blocks,
      missingBlockCount: frozen.verification.missingBlockCount,
      verification: frozen.verification,
    }
  }
  const serverById = new Map(serverBlocks.map((block) => [block.id, block]))
  const blocks: MaterialDraftBlock[] = []
  const failures: string[] = []
  let missingBlockCount = 0
  if (fixedMediaOnly) {
    if (!draft.candidateVersionId) failures.push('缺少冻结候选版本 ID')
    if (!isSha256Hex(draft.candidateInputSha256)) failures.push('缺少冻结候选输入摘要')
    if ((draft.omittedAttachmentCount ?? 0) > 0) {
      failures.push(`${draft.omittedAttachmentCount} 个附件未写入本机草稿`)
    }
  }
  const fail = (stored: { id: string; kind: 'photo' | 'ink' }, reason: string) => {
    missingBlockCount += 1
    failures.push(`${stored.kind === 'photo' ? '照片' : '手写卡片'}块 ${stored.id} ${reason}`)
  }
  for (const stored of draft.blocks) {
    if (stored.kind === 'markdown') {
      const source = serverById.get(stored.id)
      blocks.push({
        kind: 'markdown',
        id: stored.id,
        text: stored.text,
        ...(source?.kind === 'markdown' && source.source ? { source: source.source } : {}),
      })
      continue
    }
    if (stored.saved) {
      if (fixedMediaOnly) {
        const photo = stored.kind === 'photo' ? storedPhotoInput(stored) : null
        const ink = stored.kind === 'ink' ? storedInkInput(stored) : null
        const fixed = photo ?? ink
        if (!fixed) {
          fail(stored, '缺少完整的固定材料身份、原件字节或长度不一致')
          continue
        }
        const memberVerification = await verifyStoredFixedMember(stored.kind, fixed)
        if (!memberVerification.ok) {
          fail(stored, memberVerification.error ?? '固定材料摘要不一致')
          continue
        }
        if (photo) blocks.push({ kind: 'photo', ...photo })
        else blocks.push({ kind: 'ink', ...ink! })
        continue
      }
      const source = serverById.get(stored.id)
      if (source?.kind === stored.kind) {
        blocks.push(source)
      } else {
        missingBlockCount += 1
      }
      continue
    }
    if (stored.kind === 'photo') {
      blocks.push({
        kind: 'photo',
        id: stored.id,
        assetId: stored.assetId,
        mimeType: stored.mimeType,
        bytes: base64ToBytes(stored.bytesBase64),
      })
    } else {
      blocks.push({
        kind: 'ink',
        id: stored.id,
        ink: stored.ink,
        bytes: base64ToBytes(stored.bytesBase64),
      })
    }
  }
  const ok = true
  return {
    blocks,
    missingBlockCount,
    verification: {
      ok,
      missingBlockCount,
      ...(failures.length ? { reason: failures.join('；') } : {}),
    },
  }
}

export async function verifyStoredDraftMaterials(
  draft: StoredNoteDraft,
): Promise<StoredDraftMaterialVerification> {
  const restored = await restoreStoredBlocksVerified(draft, [], { fixedMediaOnly: true })
  return restored.verification
}

export function frozenCandidateMaterialContext(
  draft: StoredNoteDraft,
): FrozenCandidateMaterialContext | null {
  if (!draft.frozenSourceInputJson ||
      !draft.frozenPreservedFiles ||
      draft.frozenRevision === undefined ||
      !draft.baseVersionId) return null
  return {
    sourceInputJson: draft.frozenSourceInputJson,
    preservedFiles: draft.frozenPreservedFiles,
    baseVersionId: draft.baseVersionId,
    revision: draft.frozenRevision,
  }
}

function strippedExportBlock(block: StoredNoteDraftBlock): StoredNoteDraftBlock {
  if (block.kind === 'markdown') return block
  if (!block.saved) {
    const { bytesBase64: _bytes, ...rest } = block
    return rest as StoredNoteDraftBlock
  }
  const { bytesBase64: _bytes, ...rest } = block
  return rest as StoredNoteDraftBlock
}

/**
 * A candidate backup must carry the frozen member identities and the original photo/ink bytes;
 * a consumer can restore the candidate without reading the current server version.
 */
export async function buildCandidateDraftExport(
  draft: StoredNoteDraft,
  now = new Date(),
): Promise<CandidateDraftExportResult> {
  const verified = await restoreStoredBlocksVerified(draft, [], { fixedMediaOnly: true })
  const materials: FrozenDraftMaterialExport[] = []
  if (draft.frozenMembers) {
    for (const member of draft.frozenMembers) {
      const stored = draft.blocks.find((block) =>
        block.kind === member.kind && block.id === member.blockId)
      const memberVerification = await verifyFrozenMemberBlock(member, stored).catch((failure) => ({
        ok: false as const,
        error: failure instanceof Error ? failure.message : String(failure),
      }))
      const bytesBase64 = stored && stored.kind !== 'markdown' &&
        typeof stored.bytesBase64 === 'string' ? stored.bytesBase64 : null
      const ink = stored?.kind === 'ink' && isRecord(stored.ink) ? stored.ink : undefined
      materials.push({
        blockId: member.blockId,
        kind: member.kind,
        source: member.source,
        materialId: member.materialId,
        path: member.path,
        ...(member.kind === 'photo' && member.mimeType ? { mimeType: member.mimeType } : {}),
        sha256: member.sha256,
        ...(member.kind === 'ink' ? { previewSha256: member.previewSha256 ?? null } : {}),
        sizeBytes: member.sizeBytes,
        fileIndex: member.fileIndex,
        bytesBase64,
        ...(member.kind === 'ink'
          ? {
            ...(ink ? { ink } : {}),
            rawInkJson: member.rawInkJson ?? null,
            rawInkJsonSize: member.rawInkJsonSize ?? null,
          }
          : {}),
        verified: memberVerification.ok,
        ...(memberVerification.ok
          ? {}
          : { error: memberVerification.error ?? '固定材料摘要不一致' }),
      })
    }
  } else {
    for (const stored of draft.blocks) {
      if (stored.kind === 'markdown') continue
      const bytesBase64 = typeof stored.bytesBase64 === 'string' ? stored.bytesBase64 : null
      const sizeBytes = bytesBase64 ? base64ToBytes(bytesBase64).length : null
      materials.push({
        blockId: stored.id,
        kind: stored.kind,
        source: stored.saved ? 'frozen' : 'new',
        materialId: stored.saved && typeof stored.materialId === 'string'
          ? stored.materialId
          : null,
        path: stored.saved && typeof stored.path === 'string' ? stored.path : null,
        ...(stored.kind === 'photo' && isSupportedPhotoMime(stored.mimeType)
          ? { mimeType: stored.mimeType }
          : {}),
        sha256: stored.saved && isSha256Hex(stored.sha256) ? stored.sha256 : null,
        ...(stored.kind === 'ink' && stored.saved && isSha256Hex(stored.previewSha256)
          ? { previewSha256: stored.previewSha256 }
          : {}),
        sizeBytes,
        fileIndex: stored.saved && isNonNegativeInteger(stored.fileIndex)
          ? stored.fileIndex
          : null,
        bytesBase64,
        ...(stored.kind === 'ink' ? { ink: stored.ink } : {}),
        ...(stored.kind === 'ink' && typeof stored.rawInkJson === 'string'
          ? {
            rawInkJson: stored.rawInkJson,
            rawInkJsonSize: typeof stored.rawInkJsonSize === 'number'
              ? stored.rawInkJsonSize
              : null,
          }
          : {}),
        verified: false,
        error: '缺少冻结候选成员清单，不能确认该成员完整性',
      })
    }
  }
  const payload = {
    schemaVersion: 1,
    exportedAt: now.toISOString(),
    binding: draft.binding,
    title: draft.title,
    baseVersionId: draft.baseVersionId,
    candidateVersionId: draft.candidateVersionId ?? null,
    candidateInputSha256: draft.candidateInputSha256 ?? null,
    complete: verified.verification.ok,
    verification: verified.verification,
    blocks: draft.blocks.map(strippedExportBlock),
    materials,
  }
  return { json: JSON.stringify(payload, null, 2), verification: verified.verification }
}

/** Serialize the current editor snapshot for a user-requested local backup. */
export function serializeNoteDraftSnapshot(
  scope: NoteDraftScope,
  snapshot: NoteDraftSnapshot,
  now = new Date(),
): string {
  return JSON.stringify(recordFor(scope, snapshot, null, now, false, true))
}

export function draftRestoreWarning(draft: StoredNoteDraft, missingBlockCount: number): string {
  // New photo/ink blocks are restored from the draft itself; only the count recorded at save
  // time describes attachments that were truly left out of local storage.
  const omitted = draft.omittedAttachmentCount ?? 0
  if (omitted > 0 && missingBlockCount > 0) {
    return `已恢复标题和正文；${omitted} 个新附件与 ${missingBlockCount} 个原版本附件未写入本机草稿，请尽快保存到服务器。`
  }
  if (omitted > 0) {
    return `已恢复标题和正文；${omitted} 个新附件超过本机存储范围，未写入本机草稿，请尽快保存到服务器。`
  }
  if (missingBlockCount > 0) {
    return `已恢复标题和正文；${missingBlockCount} 个原版本附件无法从固定版本还原，请核对后再保存。`
  }
  return ''
}

export function downloadRawDraft(raw: string, noteId: string): void {
  const url = URL.createObjectURL(new Blob([raw], { type: 'application/json' }))
  try {
    const link = document.createElement('a')
    link.href = url
    link.download = `pim-note-draft-${noteId}.json`
    link.click()
  } finally {
    window.setTimeout(() => URL.revokeObjectURL(url), 1_000)
  }
}
