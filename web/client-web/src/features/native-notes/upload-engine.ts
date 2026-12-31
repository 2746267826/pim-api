import { ApiError } from '@/api/client'
import type { components } from '@/api/generated/native-notes'
import type { MaterialBundle, MaterialFileSpec, NoteMaterialUpload, NoteMaterialVersion } from './material-model'
import { sha256Hex } from './material-model'

export interface NoteMaterialUploadApi {
  begin(
    body: components['schemas']['BeginNoteMaterialUploadRequest'],
    signal?: AbortSignal,
  ): Promise<NoteMaterialUpload>
  uploadPart(
    versionId: string,
    fileIndex: number,
    partIndex: number,
    body: Blob,
    sha256: string,
    signal?: AbortSignal,
  ): Promise<unknown>
  complete(versionId: string, signal?: AbortSignal): Promise<NoteMaterialUpload>
  fail?(versionId: string, reason: string, signal?: AbortSignal): Promise<NoteMaterialUpload>
  clone?(sourceVersionId: string, body: components['schemas']['CloneNoteMaterialVersionRequest'], signal?: AbortSignal): Promise<NoteMaterialUpload>
  version?(versionId: string, signal?: AbortSignal): Promise<NoteMaterialVersion>
  beginMemberSync?(
    noteId: string,
    body: components['schemas']['BeginNoteMemberSyncRequest'],
    signal?: AbortSignal,
  ): Promise<NoteMaterialUpload>
  uploadMemberPart?(
    versionId: string,
    fileIndex: number,
    partIndex: number,
    body: Blob,
    sha256: string,
    signal?: AbortSignal,
  ): Promise<unknown>
  completeMemberSync?(versionId: string, signal?: AbortSignal): Promise<NoteMaterialUpload>
}

export interface MaterialUploadProgress {
  completedParts: number
  totalParts: number
  currentPath: string
}

export interface MaterialUploadOptions {
  /** Used only by older API implementations that still require per-note confirmation. */
  storageConsent?: boolean
  identityScope?: { ownerId: string; serverBinding: string }
  signal?: AbortSignal
  assertActive?: () => void
  cloneSourceVersionId?: string
  expectedCurrentVersionId?: string | null
  /** Desired actual folder for a brand-new note; existing-note saves must omit it. */
  folderId?: string | null
  onRetry?: (attempt: number, waitMs: number) => void
  onWaitingForNetwork?: (waiting: boolean) => void
}

const MAX_AUTOMATIC_RETRIES = 8
const SHARED_UPLOAD_INTENT_TTL_MS = 30_000
const MAX_REMEMBERED_UPLOAD_INTENTS = 64
const uploadApiScopes = new WeakMap<NoteMaterialUploadApi, number>()
let nextUploadApiScope = 1

interface SharedUploadIntent {
  promise: Promise<NoteMaterialUpload> | null
  expiresAt: number | null
  progressCallbacks: Set<(progress: MaterialUploadProgress) => void>
  inputJson: string | null
  manifestJson: string | null
  fingerprint: string | null
  result: NoteMaterialUpload | null
}

// A recovered draft can re-enter the save flow through a new editor instance.
// Keep its fixed upload identity coordinated until the receipt is observed.
const sharedUploadIntents = new Map<string, SharedUploadIntent>()

export class MaterialUploadRetryExhaustedError extends Error {
  readonly originalFailure: unknown

  constructor(originalFailure: unknown) {
    super(`连续九次暂时性失败，自动重试已暂停，请手动继续。${originalFailure instanceof Error ? originalFailure.message : ''}`)
    this.name = 'MaterialUploadRetryExhaustedError'
    this.originalFailure = originalFailure
  }
}

async function retryTransientRequest<T>(
  operation: () => Promise<T>,
  options: MaterialUploadOptions,
): Promise<T> {
  let retryCount = 0
  while (true) {
    assertUploadActive(options)
    await waitForNetwork(options.signal, options.onWaitingForNetwork)
    try {
      return await operation()
    } catch (failure) {
      assertUploadActive(options)
      if (!isTransientNetworkFailure(failure)) throw failure
      const browserOffline = typeof window !== 'undefined' &&
        typeof navigator !== 'undefined' && navigator.onLine === false
      if (browserOffline) {
        await waitForNetwork(options.signal, options.onWaitingForNetwork)
        continue
      }
      if (retryCount >= MAX_AUTOMATIC_RETRIES) throw new MaterialUploadRetryExhaustedError(failure)
      const backoffMs = Math.min(15_000 * (2 ** retryCount), 5 * 60_000)
      const waitMs = failure instanceof ApiError && failure.retryAfterMs !== null
        ? failure.retryAfterMs
        : backoffMs
      retryCount++
      options.onRetry?.(retryCount, waitMs)
      await delay(waitMs, options.signal)
    }
  }
}

function isTransientNetworkFailure(failure: unknown): boolean {
  if (failure instanceof ApiError) {
    return failure.status === 408 || failure.status === 429 || failure.status >= 500
  }
  return failure instanceof TypeError ||
    (typeof DOMException !== 'undefined' && failure instanceof DOMException &&
      (failure.name === 'NetworkError' || failure.name === 'TimeoutError'))
}

function waitForNetwork(
  signal?: AbortSignal,
  onWaiting?: (waiting: boolean) => void,
): Promise<void> {
  if (typeof navigator === 'undefined' || navigator.onLine !== false) return Promise.resolve()
  if (typeof window === 'undefined') return Promise.resolve()
  onWaiting?.(true)
  return new Promise((resolve, reject) => {
    const onOnline = () => {
      cleanup()
      onWaiting?.(false)
      resolve()
    }
    const onAbort = () => {
      cleanup()
      onWaiting?.(false)
      reject(abortFailure())
    }
    const cleanup = () => {
      window.removeEventListener('online', onOnline)
      signal?.removeEventListener('abort', onAbort)
    }
    window.addEventListener('online', onOnline, { once: true })
    signal?.addEventListener('abort', onAbort, { once: true })
    if (signal?.aborted) onAbort()
    else if (navigator.onLine !== false) onOnline()
  })
}

function delay(milliseconds: number, signal?: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => { cleanup(); resolve() }, milliseconds)
    const onAbort = () => { cleanup(); reject(abortFailure()) }
    const cleanup = () => {
      clearTimeout(timer)
      signal?.removeEventListener('abort', onAbort)
    }
    signal?.addEventListener('abort', onAbort, { once: true })
    if (signal?.aborted) onAbort()
  })
}

function abortFailure(): Error {
  const failure = new Error('材料上传所属会话已结束')
  failure.name = 'AbortError'
  return failure
}

export const MAX_UPLOAD_PART_SIZE_BYTES = 64 * 1024 * 1024

export async function uploadMaterialBundle(
  bundle: MaterialBundle,
  api: NoteMaterialUploadApi,
  options: MaterialUploadOptions,
  onProgress?: (progress: MaterialUploadProgress) => void,
): Promise<NoteMaterialUpload> {
  const identityScope = options.identityScope
  if (!identityScope) return uploadMaterialBundleOnce(bundle, api, options, onProgress)

  let apiScope = uploadApiScopes.get(api)
  if (apiScope === undefined) {
    apiScope = nextUploadApiScope++
    uploadApiScopes.set(api, apiScope)
  }
  const key = JSON.stringify([
    apiScope,
    identityScope.ownerId,
    identityScope.serverBinding,
    bundle.noteId,
    bundle.versionId,
    bundle.baseVersionId,
    options.folderId ?? null,
    options.cloneSourceVersionId ?? null,
    options.expectedCurrentVersionId ?? null,
    options.storageConsent ?? null,
  ])
  const now = Date.now()
  pruneSharedUploadIntents(now)
  const existing = sharedUploadIntents.get(key)
  if (existing?.promise) {
    if (existing.inputJson !== bundle.inputJson || existing.manifestJson !== bundle.manifestJson) {
      throw new Error('同一版本的固定材料与正在提交的内容不同')
    }
    if (onProgress) existing.progressCallbacks.add(onProgress)
    return existing.promise
  }
  const cachedExpiresAt = existing?.expiresAt ?? null
  const cachedFingerprint = existing?.fingerprint ?? null
  const cachedResult = existing?.result ?? null
  if (existing && cachedExpiresAt !== null && cachedExpiresAt > now &&
      cachedFingerprint && cachedResult) {
    const fingerprint = await sharedUploadFingerprint(bundle)
    if (sharedUploadIntents.get(key) !== existing) {
      return uploadMaterialBundle(bundle, api, options, onProgress)
    }
    if (cachedExpiresAt <= Date.now()) {
      sharedUploadIntents.delete(key)
      return uploadMaterialBundle(bundle, api, options, onProgress)
    }
    if (fingerprint !== cachedFingerprint) {
      throw new Error('同一版本的固定材料与已完成提交不同')
    }
    if (api.version) {
      const observed = await retryTransientRequest(
        () => api.version!(bundle.versionId, options.signal), options,
      )
      assertSharedUploadIdentity(bundle, observed)
      if (observed.upload.phase === 'Uploaded' || observed.upload.phase === 'Conflict') {
        const partSize = observed.upload.limits?.partSizeBytes
        if (!Number.isInteger(partSize) || partSize <= 0 || partSize > MAX_UPLOAD_PART_SIZE_BYTES) {
          throw new Error('服务器返回的材料分块大小无效')
        }
        assertCompleteReceipt(bundle.files, observed.upload, partSize)
        return observed.upload
      }
    }
    return cachedResult
  }
  if (existing) sharedUploadIntents.delete(key)

  const intent: SharedUploadIntent = {
    promise: null,
    expiresAt: null,
    progressCallbacks: new Set(onProgress ? [onProgress] : []),
    inputJson: bundle.inputJson,
    manifestJson: bundle.manifestJson,
    fingerprint: null,
    result: null,
  }
  const reportProgress = (progress: MaterialUploadProgress) => {
    for (const callback of intent.progressCallbacks) callback(progress)
  }
  const upload = uploadMaterialBundleOnce(bundle, api, options, reportProgress)
  const promise = upload.then(async (result) => {
    let fingerprint: string
    try {
      fingerprint = await sharedUploadFingerprint(bundle)
    } catch (failure) {
      if (sharedUploadIntents.get(key) === intent) sharedUploadIntents.delete(key)
      intent.progressCallbacks.clear()
      throw failure
    }
    if (sharedUploadIntents.get(key) === intent) {
      intent.promise = null
      intent.expiresAt = Date.now() + SHARED_UPLOAD_INTENT_TTL_MS
      intent.inputJson = null
      intent.manifestJson = null
      intent.fingerprint = fingerprint
      intent.result = result
      intent.progressCallbacks.clear()
      pruneSharedUploadIntents(Date.now())
    }
    return result
  }, (failure: unknown) => {
    if (sharedUploadIntents.get(key) === intent) sharedUploadIntents.delete(key)
    intent.progressCallbacks.clear()
    throw failure
  })
  intent.promise = promise
  sharedUploadIntents.set(key, intent)
  return promise
}

async function sharedUploadFingerprint(bundle: MaterialBundle): Promise<string> {
  const identity = JSON.stringify([bundle.baseVersionId, bundle.inputJson, bundle.manifestJson])
  return sha256Hex(new TextEncoder().encode(identity))
}

function assertSharedUploadIdentity(
  bundle: MaterialBundle,
  observed: NoteMaterialVersion,
): void {
  if (observed.upload.versionId !== bundle.versionId || observed.upload.noteId !== bundle.noteId ||
      observed.upload.baseVersionId !== bundle.baseVersionId ||
      observed.inputJson !== bundle.inputJson || observed.manifestJson !== bundle.manifestJson) {
    throw new Error('同一版本尚未确认或服务端固定输入与本次提交不同')
  }
}

function pruneSharedUploadIntents(now: number): void {
  for (const [key, intent] of sharedUploadIntents) {
    if (!intent.promise && (intent.expiresAt ?? 0) <= now) sharedUploadIntents.delete(key)
  }
  const completed = [...sharedUploadIntents.entries()]
    .filter(([, intent]) => !intent.promise)
    .sort((left, right) => (left[1].expiresAt ?? 0) - (right[1].expiresAt ?? 0))
  while (completed.length > MAX_REMEMBERED_UPLOAD_INTENTS) {
    const [key] = completed.shift()!
    sharedUploadIntents.delete(key)
  }
}

async function uploadMaterialBundleOnce(
  bundle: MaterialBundle,
  api: NoteMaterialUploadApi,
  options: MaterialUploadOptions,
  onProgress?: (progress: MaterialUploadProgress) => void,
): Promise<NoteMaterialUpload> {
  assertUploadActive(options)
  const memberSyncApi = api.beginMemberSync && api.uploadMemberPart && api.completeMemberSync
    ? {
        begin: api.beginMemberSync.bind(api),
        uploadPart: api.uploadMemberPart.bind(api),
        complete: api.completeMemberSync.bind(api),
      }
    : null
  const memberSyncMethods = [api.beginMemberSync, api.uploadMemberPart, api.completeMemberSync]
  if (memberSyncMethods.some(Boolean) && !memberSyncApi) {
    throw new Error('成员同步 API 不完整，未提交材料')
  }
  if (!memberSyncApi && !options.storageConsent) {
    throw new Error('当前服务器尚不支持在线成员同步')
  }
  const memberSyncRequest: components['schemas']['BeginNoteMemberSyncRequest'] = {
    versionId: bundle.versionId,
    baseVersionId: bundle.baseVersionId,
    inputJson: bundle.inputJson,
    manifestJson: bundle.manifestJson,
    ...(options.folderId ? { folderId: options.folderId } : {}),
  }
  const beginRequest = {
    ...memberSyncRequest,
    noteId: bundle.noteId,
    storageConsent: true,
  }
  let began: NoteMaterialUpload
  if (memberSyncApi) {
    try {
      began = await retryTransientRequest(
        () => memberSyncApi.begin(bundle.noteId, memberSyncRequest, options.signal), options,
      )
    } catch (failure) {
      await markTerminalUploadFailure(bundle, api, options, failure, 'begin')
      throw failure
    }
  } else if (options.cloneSourceVersionId) {
    if (options.cloneSourceVersionId !== bundle.baseVersionId) {
      throw new Error('续写来源与固定材料基版本不一致')
    }
    try {
      const clone = requireClone(api)
      const sourceVersionId = options.cloneSourceVersionId
      began = await retryTransientRequest(() => clone(sourceVersionId, {
        expectedCurrentVersionId: options.expectedCurrentVersionId,
        material: beginRequest,
      }, options.signal), options)
    } catch (failure) {
      assertUploadActive(options)
      if (failure instanceof MaterialUploadRetryExhaustedError) {
        await markTerminalUploadFailure(bundle, api, options, failure, 'begin')
        throw failure
      }
      const observed = await recoverIntent(bundle, api, options, failure)
      began = observed.upload
    }
  } else {
    try {
      began = await retryTransientRequest(() => api.begin(beginRequest, options.signal), options)
    } catch (failure) {
      await markTerminalUploadFailure(bundle, api, options, failure, 'begin')
      throw failure
    }
  }
  assertUploadActive(options)
  if (began.noteId !== bundle.noteId || began.versionId !== bundle.versionId) {
    throw new Error('服务器返回的材料版本与提交意图不一致')
  }
  if (began.baseVersionId !== bundle.baseVersionId) {
    throw new Error('服务器返回的材料来源版本与提交意图不一致')
  }
  if (began.files.length !== bundle.files.length) {
    throw new Error('服务器返回的材料文件数量与本地固定清单不一致')
  }

  const partSize = began.limits?.partSizeBytes
  if (!Number.isInteger(partSize) || partSize <= 0 || partSize > MAX_UPLOAD_PART_SIZE_BYTES) {
    throw new Error('服务器返回的材料分块大小无效')
  }
  const totalParts = bundle.files.reduce((total, file) =>
    total + Math.ceil(file.sizeBytes / partSize), 0)
  if (!Number.isSafeInteger(totalParts) || totalParts < 0) {
    throw new Error('服务器返回的材料分块总数无效')
  }
  if (began.phase === 'Uploaded' || began.phase === 'Conflict') {
    assertCompleteReceipt(bundle.files, began, partSize)
    return began
  }
  let completedParts = 0

  for (let fileIndex = 0; fileIndex < bundle.files.length; fileIndex++) {
    assertUploadActive(options)
    const file = bundle.files[fileIndex]!
    const remote = began.files[fileIndex]
    const partCount = Math.ceil(file.sizeBytes / partSize)
    assertSameFile(file, remote, fileIndex, partCount)
    assertUploadedParts(remote.uploadedParts, partCount, file.path)
    if (file.preserved) {
      if (remote.uploadedParts.length !== partCount) {
        throw new Error(`服务器未确认完整复用原材料：${file.path}`)
      }
      completedParts += partCount
      continue
    }
    const uploaded = new Set(remote.uploadedParts)
    for (let partIndex = 0; partIndex < partCount; partIndex++) {
      assertUploadActive(options)
      if (uploaded.has(partIndex)) {
        completedParts++
        onProgress?.({ completedParts, totalParts, currentPath: file.path })
        continue
      }
      const start = partIndex * partSize
      const end = Math.min(file.sizeBytes, start + partSize)
      const bytes = file.bytes.slice(start, end)
      if (bytes.length !== end - start) throw new Error(`材料分块读取不完整：${file.path}`)
      const partHash = await sha256Hex(bytes)
      assertUploadActive(options)
      try {
        const uploadPart = memberSyncApi?.uploadPart ?? api.uploadPart
        await retryTransientRequest(() => uploadPart(
          bundle.versionId,
          fileIndex,
          partIndex,
          new Blob([bytes], { type: 'application/octet-stream' }),
          partHash,
          options.signal,
        ), options)
      } catch (failure) {
        await markTerminalUploadFailure(bundle, api, options, failure, 'part')
        throw failure
      }
      assertUploadActive(options)
      completedParts++
      onProgress?.({ completedParts, totalParts, currentPath: file.path })
    }
  }

  assertUploadActive(options)
  let complete: NoteMaterialUpload
  try {
    const completeMemberSync = memberSyncApi?.complete
    complete = await retryTransientRequest(() => completeMemberSync
      ? completeMemberSync(bundle.versionId, options.signal)
      : api.complete(bundle.versionId, options.signal), options)
  } catch (failure) {
    assertUploadActive(options)
    try {
      complete = await recoverCompletedIntent(bundle, api, options, failure)
    } catch (recoveryFailure) {
      await markTerminalUploadFailure(bundle, api, options, failure, 'complete')
      throw recoveryFailure
    }
  }
  assertUploadActive(options)
  if (complete.versionId !== bundle.versionId || complete.noteId !== bundle.noteId) {
    throw new Error('服务器完成回执与本次材料版本不一致')
  }
  if (complete.baseVersionId !== bundle.baseVersionId) {
    throw new Error('服务器完成回执与本次来源版本不一致')
  }
  if (complete.phase !== 'Uploaded' && complete.phase !== 'Conflict') {
    throw new Error('服务器尚未确认全部材料分块完整')
  }
  assertCompleteReceipt(bundle.files, complete, partSize)
  return complete
}

function requireClone(api: NoteMaterialUploadApi) {
  if (!api.clone) throw new Error('服务器已提供续写能力，但当前 API 客户端缺少 clone 支持')
  return api.clone.bind(api)
}

async function markTerminalUploadFailure(
  bundle: MaterialBundle,
  api: NoteMaterialUploadApi,
  options: MaterialUploadOptions,
  failure: unknown,
  operation: 'begin' | 'part' | 'complete',
): Promise<void> {
  if (!api.fail) return
  const reason = terminalFailureReason(failure, operation)
  if (!reason) return
  assertUploadActive(options)
  try {
    await api.fail(bundle.versionId, reason, options.signal)
  } catch {
    // Keep the original upload error and local draft as the user-visible outcome.
  }
}

function terminalFailureReason(
  failure: unknown,
  operation: 'begin' | 'part' | 'complete',
): string | null {
  if (failure instanceof MaterialUploadRetryExhaustedError) {
    const original = failure.originalFailure
    const diagnostics = original instanceof ApiError
      ? [
          'HTTP ' + original.status,
          original.code >= 0 ? '错误码 ' + original.code : null,
          original.correlationId ? '关联编号 ' + original.correlationId : null,
        ].filter((value): value is string => value !== null)
      : []
    return '连续九次暂时性失败，自动重试已暂停' +
      (diagnostics.length ? '（' + diagnostics.join(' · ') + '）' : '')
  }
  if (!(failure instanceof ApiError)) return null
  const categories: Record<number, string> = {
    40001: '材料格式或完整性校验失败',
    40101: '登录已失效',
    40301: '账号权限不足',
    41301: '服务器容量或材料大小超限',
  }
  const category = categories[failure.code]
    ?? (operation === 'part' && failure.status === 409 && failure.code === 40901
      ? '材料分块完整性冲突'
      : null)
  if (!category) return null
  const diagnostics = [
    'HTTP ' + failure.status,
    failure.code >= 0 ? '错误码 ' + failure.code : null,
    failure.correlationId ? '关联编号 ' + failure.correlationId : null,
  ].filter((value): value is string => value !== null)
  return category + '（' + diagnostics.join(' · ') + '）'
}

async function recoverCompletedIntent(
  bundle: MaterialBundle,
  api: NoteMaterialUploadApi,
  options: MaterialUploadOptions,
  originalFailure: unknown,
): Promise<NoteMaterialUpload> {
  const observed = await recoverIntent(bundle, api, options, originalFailure)
  if (observed.upload.phase !== 'Uploaded' && observed.upload.phase !== 'Conflict') throw originalFailure
  return observed.upload
}

async function recoverIntent(
  bundle: MaterialBundle,
  api: NoteMaterialUploadApi,
  options: MaterialUploadOptions,
  originalFailure: unknown,
): Promise<NoteMaterialVersion> {
  if (!api.version) throw originalFailure
  try {
    const observed = await api.version(bundle.versionId, options.signal)
    assertUploadActive(options)
    if (observed.upload.versionId !== bundle.versionId || observed.upload.noteId !== bundle.noteId ||
        observed.upload.baseVersionId !== bundle.baseVersionId ||
        observed.inputJson !== bundle.inputJson || observed.manifestJson !== bundle.manifestJson) {
      throw new Error('同一版本尚未确认或服务端固定输入与本次提交不同')
    }
    if (!['Uploading', 'Uploaded', 'Conflict'].includes(observed.upload.phase)) {
      throw new Error('同一版本处于不可恢复状态')
    }
    return observed
  } catch {
    assertUploadActive(options)
    throw originalFailure
  }
}

function assertCompleteReceipt(
  files: MaterialFileSpec[],
  receipt: NoteMaterialUpload,
  partSize: number,
): void {
  if (receipt.files.length !== files.length) {
    throw new Error('服务器完成回执的材料文件数量不一致')
  }
  files.forEach((file, index) => {
    const partCount = Math.ceil(file.sizeBytes / partSize)
    const remote = receipt.files[index]
    assertSameFile(file, remote, index, partCount)
    assertUploadedParts(remote.uploadedParts, partCount, file.path)
    if (remote.uploadedParts.length !== partCount) {
      throw new Error(`服务器完成回执未确认全部材料分块：${file.path}`)
    }
  })
}

function assertUploadActive(options: MaterialUploadOptions): void {
  if (options.signal?.aborted) {
    const error = new Error('材料上传所属会话已结束')
    error.name = 'AbortError'
    throw error
  }
  options.assertActive?.()
}

function assertSameFile(
  local: MaterialFileSpec,
  remote: components['schemas']['NoteMaterialUploadFileDto'] | undefined,
  fileIndex: number,
  partCount: number,
) {
  if (!remote) throw new Error(`服务器缺少材料文件序号 ${fileIndex}`)
  if (remote.index !== fileIndex || remote.path !== local.path || remote.kind !== local.kind ||
      remote.sha256 !== local.sha256 || remote.sizeBytes !== local.sizeBytes) {
    throw new Error(`服务器材料清单与本地固定文件不一致：${local.path}`)
  }
  if (!Number.isInteger(remote.partCount) || remote.partCount !== partCount) {
    throw new Error(`服务器返回的分块数与本地固定文件不一致：${local.path}`)
  }
}

function assertUploadedParts(parts: IReadOnlyNumberList, partCount: number, path: string): void {
  if (!Array.isArray(parts)) throw new Error(`服务器返回的已上传分块无效：${path}`)
  const seen = new Set<number>()
  for (const part of parts) {
    if (!Number.isInteger(part) || part < 0 || part >= partCount || seen.has(part)) {
      throw new Error(`服务器返回的已上传分块无效：${path}`)
    }
    seen.add(part)
  }
}

type IReadOnlyNumberList = readonly number[]
