import { STORAGE_KEYS, getString, remove, setString, storageKeys } from '@/lib/storage'
import type { MaterialDraftBlock, PhotoPlacement, SupportedPhotoMime } from './material-model'

export interface NoteDraftScope {
  readonly ownerId: string
  readonly serverBinding: string
  readonly noteId: string
}

export interface NoteDraftSnapshot {
  readonly title: string
  readonly blocks: readonly MaterialDraftBlock[]
  readonly baseVersionId: string | null
  /** Stable creation clock for a new note, reused by the same pending upload after reload. */
  readonly noteCreatedAtMillis?: number
  /** Folder context for a brand-new note; null/undefined means the actual root. */
  readonly folderId?: string | null
  /** The user has confirmed server storage for this owner/server/note draft. */
  readonly storageConsent?: boolean
  /** Immutable identity and clocks for an upload that may need to resume after reload. */
  readonly pendingUpload?: PendingNoteUpload
}

export interface PendingNoteUpload {
  readonly versionId: string
  readonly revision: number
  readonly savedAtMillis: number
  readonly manualRetryRequired?: boolean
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
  readonly displayWidth?: number
  readonly originalAssetId?: string
  readonly originalMimeType?: SupportedPhotoMime
  readonly originalSha256?: string
  readonly originalFileIndex?: number
}

type NewPhotoDraftBlock = {
  readonly kind: 'photo'
  readonly id: string
  readonly saved: false
  readonly assetId: string
  readonly mimeType: SupportedPhotoMime
  readonly placement?: PhotoPlacement
  readonly displayWidth?: number
  readonly sha256?: string
  readonly fileIndex?: number
  readonly originalAssetId?: string
  readonly originalMimeType?: SupportedPhotoMime
  readonly originalSha256?: string
  readonly originalFileIndex?: number
  readonly originalBytesBase64?: string
  readonly source?: Record<string, unknown>
  readonly bytesBase64: string
}

type SavedInkDraftBlock = {
  readonly kind: 'ink'
  readonly id: string
  readonly saved: true
  readonly sha256?: string
  readonly fileIndex?: number
  readonly path?: string
  readonly previewSha256?: string
  readonly rawInkJson?: string
  readonly recoveryError?: string
  readonly recoveryStage?: 'original' | 'preview'
  readonly recoveryReadOnly?: boolean
  readonly previewNeedsSync?: boolean
  readonly source?: Record<string, unknown>
}

type AudioDraftBlock = {
  readonly kind: 'audio'
  readonly id: string
  readonly recordingId: string
}

type NewInkDraftBlock = {
  readonly kind: 'ink'
  readonly id: string
  readonly saved: false
  readonly ink: Record<string, unknown>
  readonly bytesBase64: string
  readonly sha256?: string
  readonly fileIndex?: number
  readonly path?: string
  readonly previewSha256?: string
  readonly rawInkJson?: string
  readonly recoveryError?: string
  readonly recoveryStage?: 'original' | 'preview'
  readonly recoveryReadOnly?: boolean
  readonly previewNeedsSync?: boolean
  readonly source?: Record<string, unknown>
}

export type StoredNoteDraftBlock =
  | SavedMarkdownDraftBlock
  | SavedPhotoDraftBlock
  | NewPhotoDraftBlock
  | SavedInkDraftBlock
  | NewInkDraftBlock
  | AudioDraftBlock

export interface StoredNoteDraft {
  readonly schemaVersion: 1
  readonly binding: NoteDraftScope
  readonly title: string
  readonly blocks: readonly StoredNoteDraftBlock[]
  readonly baseVersionId: string | null
  readonly noteCreatedAtMillis?: number
  /** Actual folder at the time the draft was written; null is the root, not "unknown". */
  readonly folderId: string | null
  readonly storageConsent: boolean
  readonly pendingUpload?: PendingNoteUpload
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

export type NoteDraftClearResult =
  | { readonly ok: true }
  | { readonly ok: false; readonly error: NoteDraftStorageError }

export interface RestoredDraftBlocks {
  readonly blocks: MaterialDraftBlock[]
  readonly missingBlockCount: number
}

export interface NoteDraftSummary {
  readonly draft: StoredNoteDraft
  readonly storageKey: string
}

export const NOTE_DRAFT_MAX_AGE_MS = 30 * 24 * 60 * 60 * 1_000
export const NOTE_DRAFT_MAX_CHARACTERS = 4_000_000
const RECOVERY_SEGMENT = 'recovery'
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
  try {
    setString(key, value)
    return true
  } catch {
    return false
  }
}

function safeGet(key: string): string | null {
  try {
    return getString(key)
  } catch {
    return null
  }
}

function safeRemove(key: string): boolean {
  try {
    remove(key)
    return true
  } catch {
    return false
  }
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return Boolean(value) && typeof value === 'object' && !Array.isArray(value)
}

function isBase64(value: unknown): value is string {
  return typeof value === 'string' && value.length > 0 && /^[A-Za-z0-9+/]+={0,2}$/.test(value)
}

function isOptionalFiniteNumber(value: unknown): boolean {
  return value === undefined || (typeof value === 'number' && Number.isFinite(value))
}

function isOptionalRecord(value: unknown): boolean {
  return value === undefined || isRecord(value)
}

function isRecoveryStage(value: unknown): value is 'original' | 'preview' | undefined {
  return value === undefined || value === 'original' || value === 'preview'
}

function isValidDraftInkBytes(value: unknown, source: unknown): value is string {
  return isBase64(value) || (value === '' && isRecord(source) && source.previewUnavailable === true)
}

function isStoredBlock(value: unknown): value is StoredNoteDraftBlock {
  if (!isRecord(value) || typeof value.id !== 'string' || !value.id) return false
  if (value.kind === 'markdown') return typeof value.text === 'string'
  if (value.kind === 'photo') {
    if (typeof value.saved !== 'boolean') return false
    if (value.saved) return true
    return typeof value.assetId === 'string' && value.assetId.length > 0 &&
      (value.mimeType === 'image/jpeg' || value.mimeType === 'image/png' || value.mimeType === 'image/webp') &&
      (value.placement === undefined || value.placement === 'inline' || value.placement === 'materialOnly') &&
      isOptionalFiniteNumber(value.displayWidth) &&
      (value.sha256 === undefined || typeof value.sha256 === 'string') &&
      isOptionalFiniteNumber(value.fileIndex) &&
      (value.originalAssetId === undefined || typeof value.originalAssetId === 'string') &&
      (value.originalMimeType === undefined || value.originalMimeType === 'image/jpeg' ||
        value.originalMimeType === 'image/png' || value.originalMimeType === 'image/webp') &&
      (value.originalSha256 === undefined || typeof value.originalSha256 === 'string') &&
      isOptionalFiniteNumber(value.originalFileIndex) &&
      (value.originalBytesBase64 === undefined || isBase64(value.originalBytesBase64)) &&
      isOptionalRecord(value.source) &&
      isBase64(value.bytesBase64)
  }
  if (value.kind === 'ink') {
    if (typeof value.saved !== 'boolean') return false
    if (value.saved) return true
    return isRecord(value.ink) &&
      isValidDraftInkBytes(value.bytesBase64, value.source) &&
      (value.sha256 === undefined || typeof value.sha256 === 'string') &&
      isOptionalFiniteNumber(value.fileIndex) &&
      (value.path === undefined || typeof value.path === 'string') &&
      (value.previewSha256 === undefined || typeof value.previewSha256 === 'string') &&
      (value.rawInkJson === undefined || typeof value.rawInkJson === 'string') &&
      (value.recoveryError === undefined || typeof value.recoveryError === 'string') &&
      isRecoveryStage(value.recoveryStage) &&
      (value.recoveryReadOnly === undefined || typeof value.recoveryReadOnly === 'boolean') &&
      (value.previewNeedsSync === undefined || typeof value.previewNeedsSync === 'boolean') &&
      isOptionalRecord(value.source)
  }
  if (value.kind === 'audio') return typeof value.recordingId === 'string' && value.recordingId.length > 0
  return false
}

function normalizeStoredDraft(value: unknown): StoredNoteDraft | null {
  if (!isRecord(value) || value.schemaVersion !== 1) return null
  if (!isRecord(value.binding) ||
      typeof value.binding.ownerId !== 'string' ||
      typeof value.binding.serverBinding !== 'string' ||
      typeof value.binding.noteId !== 'string') return null
  if (typeof value.title !== 'string' ||
      !Array.isArray(value.blocks) ||
      !value.blocks.every(isStoredBlock) ||
      (value.baseVersionId !== null && typeof value.baseVersionId !== 'string') ||
      (value.noteCreatedAtMillis !== undefined &&
        (!Number.isSafeInteger(value.noteCreatedAtMillis) || Number(value.noteCreatedAtMillis) < 0)) ||
      (value.folderId !== undefined && value.folderId !== null && typeof value.folderId !== 'string') ||
      typeof value.updatedAt !== 'string' ||
      (value.storageConsent !== undefined && typeof value.storageConsent !== 'boolean') ||
      !Number.isSafeInteger(value.localRevision) ||
      Number(value.localRevision) < 0 ||
      typeof value.localWriteId !== 'string' ||
      !value.localWriteId) return null
  if (value.omittedAttachmentCount !== undefined &&
      (!Number.isSafeInteger(value.omittedAttachmentCount) || Number(value.omittedAttachmentCount) < 0)) return null
  let pendingUpload: PendingNoteUpload | undefined
  if (value.pendingUpload !== undefined) {
    if (!isRecord(value.pendingUpload) ||
        typeof value.pendingUpload.versionId !== 'string' || !value.pendingUpload.versionId ||
        !Number.isSafeInteger(value.pendingUpload.revision) || Number(value.pendingUpload.revision) < 1 ||
        !Number.isSafeInteger(value.pendingUpload.savedAtMillis) || Number(value.pendingUpload.savedAtMillis) < 0 ||
        (value.pendingUpload.manualRetryRequired !== undefined &&
          typeof value.pendingUpload.manualRetryRequired !== 'boolean')) return null
    pendingUpload = {
      versionId: value.pendingUpload.versionId,
      revision: Number(value.pendingUpload.revision),
      savedAtMillis: Number(value.pendingUpload.savedAtMillis),
      ...(value.pendingUpload.manualRetryRequired === true ? { manualRetryRequired: true } : {}),
    }
  }
  return {
    schemaVersion: 1,
    binding: value.binding as unknown as NoteDraftScope,
    title: value.title,
    blocks: value.blocks as StoredNoteDraftBlock[],
    baseVersionId: value.baseVersionId as string | null,
    ...(value.noteCreatedAtMillis !== undefined
      ? { noteCreatedAtMillis: value.noteCreatedAtMillis as number }
      : {}),
    folderId: typeof value.folderId === 'string' ? value.folderId : null,
    storageConsent: value.storageConsent === true,
    ...(pendingUpload ? { pendingUpload } : {}),
    updatedAt: value.updatedAt,
    localRevision: value.localRevision as number,
    localWriteId: value.localWriteId,
    ...(value.omittedAttachmentCount !== undefined
      ? { omittedAttachmentCount: value.omittedAttachmentCount as number }
      : {}),
  }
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
    folderId: null,
    storageConsent: false,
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
  const normalized = normalizeLegacyDraft(parsed, scope) ?? normalizeStoredDraft(parsed)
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

function readNonExpiredDraft(
  scope: NoteDraftScope,
  key: string,
  now: Date,
): NoteDraftLoadResult {
  const raw = safeGet(key)
  if (raw == null) return { status: 'none' }
  const loaded = readDraft(scope, key, raw)
  if (loaded.status !== 'ok') return loaded
  if (Date.parse(loaded.draft.updatedAt) + NOTE_DRAFT_MAX_AGE_MS >= now.getTime()) return loaded

  // Re-read before removing an expired draft so a newer write from another tab survives.
  const currentRaw = safeGet(key)
  if (currentRaw == null) return { status: 'none' }
  const current = readDraft(scope, key, currentRaw)
  if (current.status !== 'ok' ||
      current.draft.localRevision !== loaded.draft.localRevision ||
      current.draft.localWriteId !== loaded.draft.localWriteId) return current
  return safeRemove(key) ? { status: 'none' } : loaded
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
  return readNonExpiredDraft(scope, key, now)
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
  for (const key of storageKeys(prefix)) {
    if (!key.startsWith(prefix)) continue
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
    const loaded = readNonExpiredDraft(scope, key, now)
    if (loaded.status !== 'ok') continue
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

function serializeBlock(
  block: MaterialDraftBlock,
  omitNewAttachments: boolean,
): StoredNoteDraftBlock | null {
  if (block.kind === 'markdown') {
    return { kind: 'markdown', id: block.id, text: block.text }
  }
  if (block.kind === 'audio') {
    return { kind: 'audio', id: block.id, recordingId: block.recordingId }
  }
  if (block.kind === 'photo') {
    const hasOriginal = Boolean(block.originalAssetId && block.originalMimeType && block.originalBytes?.length)
    if ('sha256' in block && block.displayWidth === undefined && !hasOriginal) {
      return { kind: 'photo', id: block.id, saved: true }
    }
    if (omitNewAttachments) {
      if (!('sha256' in block)) return null
      return {
        kind: 'photo',
        id: block.id,
        saved: true,
        ...(block.displayWidth === undefined ? {} : { displayWidth: block.displayWidth }),
        ...(block.originalAssetId === undefined ? {} : { originalAssetId: block.originalAssetId }),
        ...(block.originalMimeType === undefined ? {} : { originalMimeType: block.originalMimeType }),
        ...(block.originalSha256 === undefined ? {} : { originalSha256: block.originalSha256 }),
        ...(block.originalFileIndex === undefined ? {} : { originalFileIndex: block.originalFileIndex }),
      }
    }
    return {
      kind: 'photo',
      id: block.id,
      saved: false,
      assetId: block.assetId,
      mimeType: block.mimeType,
      placement: block.placement ?? 'inline',
      ...(block.displayWidth === undefined ? {} : { displayWidth: block.displayWidth }),
      ...('sha256' in block ? { sha256: block.sha256, fileIndex: block.fileIndex } : {}),
      ...(block.originalAssetId === undefined ? {} : { originalAssetId: block.originalAssetId }),
      ...(block.originalMimeType === undefined ? {} : { originalMimeType: block.originalMimeType }),
      ...(block.originalSha256 === undefined ? {} : { originalSha256: block.originalSha256 }),
      ...(block.originalFileIndex === undefined ? {} : { originalFileIndex: block.originalFileIndex }),
      ...(block.originalBytes === undefined ? {} : { originalBytesBase64: bytesToBase64(block.originalBytes) }),
      ...(block.source === undefined ? {} : { source: block.source }),
      bytesBase64: bytesToBase64(block.bytes),
    }
  }
  if (block.kind === 'ink' && 'sha256' in block && block.source?.previewUnavailable === true) {
    if (omitNewAttachments) {
      return {
        kind: 'ink',
        id: block.id,
        saved: true,
        ...(block.sha256 === undefined ? {} : { sha256: block.sha256 }),
        ...(block.fileIndex === undefined ? {} : { fileIndex: block.fileIndex }),
        ...(block.path === undefined ? {} : { path: block.path }),
        ...(block.previewSha256 === undefined ? {} : { previewSha256: block.previewSha256 }),
        ...(block.rawInkJson === undefined ? {} : { rawInkJson: block.rawInkJson }),
        ...(block.recoveryError === undefined ? {} : { recoveryError: block.recoveryError }),
        ...(block.recoveryStage === undefined ? {} : { recoveryStage: block.recoveryStage }),
        ...(block.recoveryReadOnly === undefined ? {} : { recoveryReadOnly: block.recoveryReadOnly }),
        ...(block.previewNeedsSync === undefined ? {} : { previewNeedsSync: block.previewNeedsSync }),
        ...(block.source === undefined ? {} : { source: block.source }),
      }
    }
    return {
      kind: 'ink',
      id: block.id,
      saved: false,
      ink: block.ink,
      ...(block.sha256 === undefined ? {} : { sha256: block.sha256 }),
      ...(block.fileIndex === undefined ? {} : { fileIndex: block.fileIndex }),
      ...(block.path === undefined ? {} : { path: block.path }),
      ...(block.previewSha256 === undefined ? {} : { previewSha256: block.previewSha256 }),
      ...(block.rawInkJson === undefined ? {} : { rawInkJson: block.rawInkJson }),
      ...(block.recoveryError === undefined ? {} : { recoveryError: block.recoveryError }),
      ...(block.recoveryStage === undefined ? {} : { recoveryStage: block.recoveryStage }),
      ...(block.recoveryReadOnly === undefined ? {} : { recoveryReadOnly: block.recoveryReadOnly }),
      ...(block.previewNeedsSync === undefined ? {} : { previewNeedsSync: block.previewNeedsSync }),
      ...(block.source === undefined ? {} : { source: block.source }),
      bytesBase64: bytesToBase64(block.bytes),
    }
  }
  if ('sha256' in block) {
    return { kind: block.kind, id: block.id, saved: true }
  }
  if (omitNewAttachments) return null
  return {
    kind: 'ink',
    id: block.id,
    saved: false,
    ink: block.ink,
    bytesBase64: bytesToBase64(block.bytes),
  }
}

function serializeSnapshot(
  snapshot: NoteDraftSnapshot,
  omitNewAttachments: boolean,
): { blocks: StoredNoteDraftBlock[]; omittedAttachmentCount: number } {
  const blocks: StoredNoteDraftBlock[] = []
  let omittedAttachmentCount = 0
  for (const block of snapshot.blocks) {
    const serialized = serializeBlock(block, omitNewAttachments)
    if (serialized) blocks.push(serialized)
    else omittedAttachmentCount += 1
  }
  return { blocks, omittedAttachmentCount }
}

function storedDraftContentMatchesSnapshot(draft: StoredNoteDraft, snapshot: NoteDraftSnapshot): boolean {
  if (draft.title !== snapshot.title || draft.baseVersionId !== (snapshot.baseVersionId ?? null) ||
      draft.noteCreatedAtMillis !== snapshot.noteCreatedAtMillis ||
      draft.folderId !== (snapshot.folderId ?? null) ||
      draft.storageConsent !== (snapshot.storageConsent ?? false)) return false
  const omittedAttachmentCount = draft.omittedAttachmentCount ?? 0
  const serialized = serializeSnapshot(snapshot, omittedAttachmentCount > 0)
  if (serialized.omittedAttachmentCount === omittedAttachmentCount &&
      JSON.stringify(serialized.blocks) === JSON.stringify(draft.blocks)) return true
  if (omittedAttachmentCount > 0) return false
  const fallback = serializeSnapshot(snapshot, true)
  return fallback.omittedAttachmentCount === 0 && JSON.stringify(fallback.blocks) === JSON.stringify(draft.blocks)
}

function storedDraftMatchesSnapshot(draft: StoredNoteDraft, snapshot: NoteDraftSnapshot): boolean {
  return storedDraftContentMatchesSnapshot(draft, snapshot) &&
    JSON.stringify(draft.pendingUpload ?? null) === JSON.stringify(snapshot.pendingUpload ?? null)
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
): StoredNoteDraft {
  const serialized = serializeSnapshot(snapshot, omitNewAttachments)
  return {
    schemaVersion: 1,
    binding: scope,
    title: snapshot.title,
    blocks: serialized.blocks,
    baseVersionId: snapshot.baseVersionId,
    ...(snapshot.noteCreatedAtMillis !== undefined
      ? { noteCreatedAtMillis: snapshot.noteCreatedAtMillis }
      : {}),
    folderId: snapshot.folderId ?? null,
    storageConsent: snapshot.storageConsent ?? false,
    ...(snapshot.pendingUpload ? { pendingUpload: snapshot.pendingUpload } : {}),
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
    message: '本机草稿超过可保留范围；当前编辑内容仍在页面内，请尽快保存到服务器。',
  }
}

export function saveNoteDraft(
  scope: NoteDraftScope,
  snapshot: NoteDraftSnapshot,
  expectedRevision?: number,
  now = new Date(),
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
  if (expectedRevision !== undefined && expectedRevision !== revision &&
      (!previous || !storedDraftMatchesSnapshot(previous, snapshot))) {
    const recovery = preserveRecovery(key, JSON.stringify({
      schemaVersion: 1,
      binding: scope,
      title: snapshot.title,
      blocks: serializeSnapshot(snapshot, false).blocks,
      baseVersionId: snapshot.baseVersionId,
      ...(snapshot.noteCreatedAtMillis !== undefined
        ? { noteCreatedAtMillis: snapshot.noteCreatedAtMillis }
        : {}),
      folderId: snapshot.folderId ?? null,
      storageConsent: snapshot.storageConsent ?? false,
      ...(snapshot.pendingUpload ? { pendingUpload: snapshot.pendingUpload } : {}),
      updatedAt: nowIso(now),
      localRevision: revision,
      localWriteId: newWriteId(),
    }), now)
    return {
      ok: false,
      error: {
        code: 'cross-tab-conflict',
        message: '页面中的另一编辑器已更新暂存内容；本次编辑未覆盖它，已另存恢复副本，请先核对再保存。',
        ...(recovery ? { recoveryKey: recovery } : {}),
      },
    }
  }

  let next = recordFor(scope, snapshot, previous, now, false)
  let serialized = JSON.stringify(next)
  if (serialized.length > NOTE_DRAFT_MAX_CHARACTERS) {
    const fallback = recordFor(scope, { ...snapshot, blocks: snapshot.blocks }, previous, now, true)
    const fallbackJson = JSON.stringify(fallback)
    if (fallbackJson.length > NOTE_DRAFT_MAX_CHARACTERS) {
      return { ok: false, error: tooLargeError() }
    }
    if (raw != null) preserveRecovery(key, raw, now)
    next = fallback
    serialized = fallbackJson
  }
  if (!safeSet(key, serialized)) {
    return {
      ok: false,
      error: { code: 'write-failed', message: '本机草稿写入失败；当前编辑内容仍在，可稍后重试。' },
    }
  }
  return { ok: true, draft: next }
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
        message: '页面中的另一编辑器已更新暂存内容；为免误删，本页没有清理它。',
      },
    }
  }
  if (!safeRemove(key)) {
    return {
      ok: false,
      error: { code: 'write-failed', message: '本机草稿清理失败；当前编辑内容仍在。' },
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
  return clearMatchingNoteDraft(scope,
    (draft) => storedDraftMatchesSnapshot(draft, snapshot),
    '本机草稿内容已与本次保存不同，未自动清理，请核对后再决定。')
}

/**
 * Clear the submitted local write after the server confirms its pending upload version.
 * The local write ID acts as a compare-and-swap token so a later tab write survives even
 * when it happens to contain the same content. A write without a returned token is kept.
 */
export function clearNoteDraftForConfirmedUpload(
  scope: NoteDraftScope,
  snapshot: NoteDraftSnapshot,
  confirmedVersionId: string,
  expectedLocalWriteId: string,
): NoteDraftClearResult {
  return clearMatchingNoteDraft(scope,
    (draft) => draft.pendingUpload?.versionId === confirmedVersionId &&
      snapshot.pendingUpload?.versionId === confirmedVersionId &&
      draft.localWriteId === expectedLocalWriteId,
    '本机草稿内容或上传版本已与服务器确认的提交不同，未自动清理，请核对后再决定。')
}

function clearMatchingNoteDraft(
  scope: NoteDraftScope,
  matches: (draft: StoredNoteDraft) => boolean,
  conflictMessage: string,
): NoteDraftClearResult {
  const key = noteDraftStorageKey(scope)
  if (!key) {
    return { ok: false, error: { code: 'unbound', message: '当前账号、服务器或笔记尚未绑定，未清理本机草稿。' } }
  }
  const raw = safeGet(key)
  if (raw == null) return { ok: true }
  const loaded = readDraft(scope, key, raw)
  if (loaded.status !== 'ok') return { ok: false, error: loaded.error }
  if (!matches(loaded.draft)) {
    return {
      ok: false,
      error: { code: 'cross-tab-conflict', message: conflictMessage },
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
): RestoredDraftBlocks {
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
    if (stored.kind === 'audio') {
      blocks.push({ kind: 'audio', id: stored.id, recordingId: stored.recordingId })
      continue
    }
    if (stored.saved) {
      const source = serverById.get(stored.id)
      if (source?.kind === 'photo' && stored.kind === 'photo') {
        blocks.push({
          ...source,
          ...(stored.displayWidth === undefined ? {} : { displayWidth: stored.displayWidth }),
          ...(stored.originalAssetId === undefined ? {} : { originalAssetId: stored.originalAssetId }),
          ...(stored.originalMimeType === undefined ? {} : { originalMimeType: stored.originalMimeType }),
          ...(stored.originalSha256 === undefined ? {} : { originalSha256: stored.originalSha256 }),
          ...(stored.originalFileIndex === undefined ? {} : { originalFileIndex: stored.originalFileIndex }),
        })
      } else if (source?.kind === 'ink' && stored.kind === 'ink') {
        blocks.push({
          ...source,
          ...(stored.sha256 === undefined ? {} : { sha256: stored.sha256 }),
          ...(stored.fileIndex === undefined ? {} : { fileIndex: stored.fileIndex }),
          ...(stored.path === undefined ? {} : { path: stored.path }),
          ...(stored.previewSha256 === undefined ? {} : { previewSha256: stored.previewSha256 }),
          ...(stored.rawInkJson === undefined ? {} : { rawInkJson: stored.rawInkJson }),
          ...(stored.recoveryError === undefined ? {} : { recoveryError: stored.recoveryError }),
          ...(stored.recoveryStage === undefined ? {} : { recoveryStage: stored.recoveryStage }),
          ...(stored.recoveryReadOnly === undefined ? {} : { recoveryReadOnly: stored.recoveryReadOnly }),
          ...(stored.previewNeedsSync === undefined ? {} : { previewNeedsSync: stored.previewNeedsSync }),
          ...(stored.source === undefined ? {} : { source: stored.source }),
        })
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
        placement: stored.placement ?? 'inline',
        ...(stored.displayWidth === undefined ? {} : { displayWidth: stored.displayWidth }),
        ...(stored.sha256 === undefined ? {} : { sha256: stored.sha256, fileIndex: stored.fileIndex ?? -1 }),
        ...(stored.originalAssetId === undefined ? {} : { originalAssetId: stored.originalAssetId }),
        ...(stored.originalMimeType === undefined ? {} : { originalMimeType: stored.originalMimeType }),
        ...(stored.originalSha256 === undefined ? {} : { originalSha256: stored.originalSha256 }),
        ...(stored.originalFileIndex === undefined ? {} : { originalFileIndex: stored.originalFileIndex }),
        ...(stored.originalBytesBase64 === undefined ? {} : { originalBytes: base64ToBytes(stored.originalBytesBase64) }),
        ...(stored.source === undefined ? {} : { source: stored.source }),
        bytes: base64ToBytes(stored.bytesBase64),
      })
    } else {
      blocks.push({
        kind: 'ink',
        id: stored.id,
        ink: stored.ink,
        bytes: base64ToBytes(stored.bytesBase64),
        ...(stored.sha256 === undefined ? {} : { sha256: stored.sha256, fileIndex: stored.fileIndex ?? -1 }),
        ...(stored.path === undefined ? {} : { path: stored.path }),
        ...(stored.previewSha256 === undefined ? {} : { previewSha256: stored.previewSha256 }),
        ...(stored.rawInkJson === undefined ? {} : { rawInkJson: stored.rawInkJson }),
        ...(stored.recoveryError === undefined ? {} : { recoveryError: stored.recoveryError }),
        ...(stored.recoveryStage === undefined ? {} : { recoveryStage: stored.recoveryStage }),
        ...(stored.recoveryReadOnly === undefined ? {} : { recoveryReadOnly: stored.recoveryReadOnly }),
        ...(stored.previewNeedsSync === undefined ? {} : { previewNeedsSync: stored.previewNeedsSync }),
        ...(stored.source === undefined ? {} : { source: stored.source }),
      })
    }
  }
  return { blocks, missingBlockCount }
}

/** Serialize the current editor snapshot for a user-requested local backup. */
export function serializeNoteDraftSnapshot(
  scope: NoteDraftScope,
  snapshot: NoteDraftSnapshot,
  now = new Date(),
): string {
  return JSON.stringify(recordFor(scope, snapshot, null, now, false))
}

export function draftRestoreWarning(draft: StoredNoteDraft, missingBlockCount: number): string {
  // New photo/ink blocks are restored from the draft itself; only the count recorded at save
  // time describes attachments that were truly left out of local storage.
  const omitted = draft.omittedAttachmentCount ?? 0
  if (omitted > 0 && missingBlockCount > 0) {
    return `已恢复标题和正文；${omitted} 个新附件与 ${missingBlockCount} 个原版本附件未写入本机草稿，请尽快保存到服务器。`
  }
  if (omitted > 0) {
    return `已恢复标题和正文；${omitted} 个新附件超过本机草稿范围，未写入本机草稿，请尽快保存到服务器。`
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
