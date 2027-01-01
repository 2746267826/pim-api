// @vitest-environment node
import { describe, expect, it, vi } from 'vitest'
import { ApiError } from '@/api/client'
import { buildMaterialBundle, sha256Hex, type NoteMaterialUpload } from './material-model'
import {
  MaterialUploadRetryExhaustedError,
  uploadMaterialBundle,
  type NoteMaterialUploadApi,
} from './upload-engine'

const noteId = '11111111-1111-4111-8111-111111111111'
const versionId = '22222222-2222-4222-8222-222222222222'

function remoteFrom(bundle: Awaited<ReturnType<typeof buildMaterialBundle>>, partSize: number, uploaded: number[] = []) {
  return {
    versionId: bundle.versionId,
    noteId: bundle.noteId,
    baseVersionId: bundle.baseVersionId,
    currentVersionId: null,
    phase: 'Uploading',
    createdAt: '2026-11-01T10:00:00Z',
    expiresAt: '2026-11-01T11:00:00Z',
    isCurrent: false,
    hasConflict: false,
    conflicts: [],
    limits: {
      partSizeBytes: partSize,
      maxMetadataCharacters: 8_388_608,
      maxVersionBytes: 64 * 1024 * 1024 * 1024,
      maxUserReservedBytes: 64 * 1024 * 1024 * 1024,
      maxFiles: 100_000,
      maxPendingVersions: 10,
      maxVersionsPerUser: 1000,
      uploadExpiryHours: 1,
    },
    files: bundle.files.map((file, index) => ({
      index,
      path: file.path,
      kind: file.kind,
      sha256: file.sha256,
      sizeBytes: file.sizeBytes,
      partCount: Math.ceil(file.sizeBytes / partSize),
      uploadedParts: index === 0 ? uploaded : [],
    })),
  } satisfies NoteMaterialUpload
}

function completeReceipt(bundle: Awaited<ReturnType<typeof buildMaterialBundle>>, partSize: number) {
  const receipt = remoteFrom(bundle, partSize)
  receipt.phase = 'Uploaded'
  receipt.files.forEach((file) => {
    file.uploadedParts = Array.from({ length: file.partCount }, (_, part) => part)
  })
  return receipt
}

describe('native note upload engine', () => {
  it('records permanent material errors but leaves transient service failures retryable', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '上传失败诊断',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '正文'.repeat(20) }],
    })
    const pending = remoteFrom(bundle, 8)
    const terminalFailure = new ApiError('quota', 41301, 413, null, null, 'request-123')
    const terminalApi = {
      begin: vi.fn(async () => pending),
      uploadPart: vi.fn(async () => { throw terminalFailure }),
      complete: vi.fn(async () => pending),
      fail: vi.fn(async () => pending),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, terminalApi, { storageConsent: true }))
      .rejects.toBe(terminalFailure)
    expect(terminalApi.fail).toHaveBeenCalledWith(versionId,
      '服务器容量或材料大小超限（HTTP 413 · 错误码 41301 · 关联编号 request-123）', undefined)

    const transientFailure = new ApiError('service unavailable', -1, 503)
    const transientApi = {
      begin: vi.fn(async () => pending),
      uploadPart: vi.fn(async () => { throw transientFailure }),
      complete: vi.fn(async () => pending),
      fail: vi.fn(async () => pending),
    } satisfies NoteMaterialUploadApi

    const retryDelays: Array<{ attempt: number; waitMs: number }> = []
    let retryObserved = Promise.resolve()
    let signalRetryObserved!: () => void
    const resetRetrySignal = () => {
      retryObserved = new Promise<void>((resolve) => { signalRetryObserved = resolve })
    }
    resetRetrySignal()
    vi.useFakeTimers()
    try {
      const retryingUpload = uploadMaterialBundle(bundle, transientApi, {
        storageConsent: true,
        onRetry: (attempt, waitMs) => {
          retryDelays.push({ attempt, waitMs })
          signalRetryObserved()
        },
      })
      const exhaustedUpload = expect(retryingUpload).rejects.toMatchObject({
        name: 'MaterialUploadRetryExhaustedError',
        originalFailure: transientFailure,
      } satisfies Partial<MaterialUploadRetryExhaustedError>)
      for (let attempt = 0; attempt < 8; attempt++) {
        await retryObserved
        const waitMs = retryDelays[attempt]!.waitMs
        resetRetrySignal()
        await vi.advanceTimersByTimeAsync(waitMs)
      }
      await exhaustedUpload
    } finally {
      vi.useRealTimers()
    }
    expect(transientApi.uploadPart).toHaveBeenCalledTimes(9)
    expect(retryDelays).toHaveLength(8)
    expect(retryDelays[0]).toEqual({ attempt: 1, waitMs: 15_000 })
    expect(retryDelays[1]).toEqual({ attempt: 2, waitMs: 30_000 })
    expect(transientApi.fail).toHaveBeenCalledWith(
      versionId, expect.stringContaining('连续九次暂时性失败，自动重试已暂停'), undefined,
    )
  })

  it('only records a known chunk-integrity conflict and keeps unknown 4xx retryable', async () => {
    const bundle = await testBundle()
    const pending = remoteFrom(bundle, 8)
    const integrityFailure = new ApiError('chunk conflict', 40901, 409)
    const integrityApi = {
      begin: vi.fn(async () => pending),
      uploadPart: vi.fn(async () => { throw integrityFailure }),
      complete: vi.fn(async () => pending),
      fail: vi.fn(async () => pending),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, integrityApi, { storageConsent: true }))
      .rejects.toBe(integrityFailure)
    expect(integrityApi.fail).toHaveBeenCalledWith(
      versionId, '材料分块完整性冲突（HTTP 409 · 错误码 40901）', undefined,
    )

    const unknownFailure = new ApiError('deployment route mismatch', -1, 404)
    const unknownApi = {
      begin: vi.fn(async () => pending),
      uploadPart: vi.fn(async () => { throw unknownFailure }),
      complete: vi.fn(async () => pending),
      fail: vi.fn(async () => pending),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, unknownApi, { storageConsent: true }))
      .rejects.toBe(unknownFailure)
    expect(unknownApi.fail).not.toHaveBeenCalled()
  })

  it('keeps a completed version conflict selectable instead of recording upload failure', async () => {
    const bundle = await testBundle()
    const conflict = { ...completeReceipt(bundle, 8), phase: 'Conflict' as const, hasConflict: true }
    const api = {
      begin: vi.fn(async () => remoteFrom(bundle, 8)),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => conflict),
      fail: vi.fn(async () => conflict),
    } satisfies NoteMaterialUploadApi

    const result = await uploadMaterialBundle(bundle, api, { storageConsent: true })

    expect(result.phase).toBe('Conflict')
    expect(result.hasConflict).toBe(true)
    expect(api.fail).not.toHaveBeenCalled()
  })

  it('resumes from server-recorded parts and posts exact binary hashes before completion', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '分块恢复',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '正文'.repeat(20) }],
    })
    const partSize = 8
    const uploading = remoteFrom(bundle, partSize, [0])
    const completed = { ...completeReceipt(bundle, partSize), isCurrent: true }
    const api = {
      begin: vi.fn(async () => uploading),
      uploadPart: vi.fn(async (
        _versionId: string,
        _fileIndex: number,
        _partIndex: number,
        _body: Blob,
        _sha256: string,
      ) => 'ok'),
      complete: vi.fn(async () => completed),
    } satisfies NoteMaterialUploadApi
    const progress: number[] = []

    const result = await uploadMaterialBundle(
      bundle,
      api,
      { storageConsent: true },
      (value) => {
        progress.push(value.completedParts)
      },
    )

    expect(result.phase).toBe('Uploaded')
    expect(api.begin).toHaveBeenCalledOnce()
    expect(api.complete).toHaveBeenCalledWith(versionId, undefined)
    expect(api.uploadPart).not.toHaveBeenCalledWith(versionId, 0, 0, expect.anything(), expect.anything())
    expect(api.uploadPart).toHaveBeenCalled()
    const first = api.uploadPart.mock.calls[0]!
    const bytes = new Uint8Array(await (first[3] as Blob).arrayBuffer())
    expect(first[4]).toBe(await sha256Hex(bytes))
    expect(progress.at(-1)).toBe(bundle.files.reduce((sum, file) => sum + Math.ceil(file.sizeBytes / partSize), 0))
  })

  it('shares a fixed upload across restored editor instances and reuses its completed receipt', async () => {
    const bundle = await testBundle()
    const partSize = 1024 * 1024
    const uploading = remoteFrom(bundle, partSize)
    const completed = completeReceipt(bundle, partSize)
    const latest = { ...completed, phase: 'Conflict' as const, hasConflict: true, isCurrent: false }
    const api = {
      begin: vi.fn(async () => uploading),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => completed),
      version: vi.fn(async () => ({
        inputJson: bundle.inputJson,
        manifestJson: bundle.manifestJson,
        upload: latest,
      })),
    } satisfies NoteMaterialUploadApi
    const options = {
      storageConsent: true,
      identityScope: {
        ownerId: 'owner-restored-draft',
        serverBinding: 'https://restored-draft.example.test',
      },
    }

    const firstSave = uploadMaterialBundle(bundle, api, options)
    const restoredEditorSave = uploadMaterialBundle(bundle, api, options)
    const [firstReceipt, restoredReceipt] = await Promise.all([firstSave, restoredEditorSave])

    expect(restoredReceipt).toEqual(firstReceipt)
    expect(api.begin).toHaveBeenCalledOnce()
    expect(api.complete).toHaveBeenCalledOnce()

    const reopenedReceipt = await uploadMaterialBundle(bundle, api, options)
    expect(reopenedReceipt).toEqual(latest)
    expect(api.version).toHaveBeenCalledOnce()
    expect(api.begin).toHaveBeenCalledOnce()
    expect(api.complete).toHaveBeenCalledOnce()

    const changedBundle = await buildMaterialBundle({
      versionId: bundle.versionId,
      noteId: bundle.noteId,
      baseVersionId: bundle.baseVersionId,
      revision: bundle.revision,
      title: '同一版本上的不同固定内容',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '不同正文' }],
    })
    await expect(uploadMaterialBundle(changedBundle, api, options))
      .rejects.toThrow('同一版本的固定材料与已完成提交不同')
    expect(api.begin).toHaveBeenCalledOnce()
    expect(api.complete).toHaveBeenCalledOnce()

    const newSessionApi = {
      begin: vi.fn(async () => uploading),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => completed),
    } satisfies NoteMaterialUploadApi
    const newSessionReceipt = await uploadMaterialBundle(bundle, newSessionApi, options)
    expect(newSessionReceipt).toEqual(completed)
    expect(newSessionApi.begin).toHaveBeenCalledOnce()
    expect(newSessionApi.complete).toHaveBeenCalledOnce()
  })

  it('uses the online member-sync endpoints and skips parts already acknowledged after refresh', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '刷新后续传',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '可恢复的正文'.repeat(8) }],
    })
    const partSize = 8
    const pending = remoteFrom(bundle, partSize, [0])
    const completed = { ...completeReceipt(bundle, partSize), isCurrent: true }
    const api = {
      begin: vi.fn(async () => { throw new Error('legacy begin must not be used') }),
      uploadPart: vi.fn(async () => { throw new Error('legacy part upload must not be used') }),
      complete: vi.fn(async () => { throw new Error('legacy completion must not be used') }),
      beginMemberSync: vi.fn(async () => pending),
      uploadMemberPart: vi.fn(async (
        _uploadVersionId: string,
        _fileIndex: number,
        _partIndex: number,
        _body: Blob,
        _sha256: string,
      ) => 'ok'),
      completeMemberSync: vi.fn(async () => completed),
    } satisfies NoteMaterialUploadApi

    const result = await uploadMaterialBundle(bundle, api, { storageConsent: false })
    const acknowledgedPartCount = pending.files.reduce((total, file) => total + file.uploadedParts.length, 0)
    const expectedPartUploads = pending.files.reduce((total, file) => total + file.partCount, 0) - acknowledgedPartCount

    expect(result).toBe(completed)
    expect(api.beginMemberSync).toHaveBeenCalledWith(noteId, expect.objectContaining({
      versionId,
      baseVersionId: null,
      inputJson: bundle.inputJson,
      manifestJson: bundle.manifestJson,
    }), undefined)
    expect(api.uploadMemberPart).toHaveBeenCalledTimes(expectedPartUploads)
    expect(api.completeMemberSync).toHaveBeenCalledWith(versionId, undefined)
    expect(api.begin).not.toHaveBeenCalled()
    expect(api.uploadPart).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()

    for (const [uploadVersionId, fileIndex, partIndex, body, checksum] of api.uploadMemberPart.mock.calls) {
      const file = bundle.files[fileIndex]!
      const start = partIndex * partSize
      const bytes = file.bytes.slice(start, Math.min(file.sizeBytes, start + partSize))

      expect(uploadVersionId).toBe(versionId)
      expect(pending.files[fileIndex]?.uploadedParts).not.toContain(partIndex)
      expect(new Uint8Array(await body.arrayBuffer())).toEqual(bytes)
      expect(checksum).toBe(await sha256Hex(bytes))
    }
  })

  it('clears the waiting state when an offline queued upload is cancelled', async () => {
    const bundle = await testBundle()
    const controller = new AbortController()
    const waitingStates: boolean[] = []
    const api = {
      begin: vi.fn(async () => remoteFrom(bundle, 8)),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => completeReceipt(bundle, 8)),
    } satisfies NoteMaterialUploadApi

    vi.stubGlobal('navigator', { onLine: false })
    vi.stubGlobal('window', new EventTarget())
    try {
      const upload = uploadMaterialBundle(bundle, api, {
        storageConsent: true,
        signal: controller.signal,
        onWaitingForNetwork: (waiting) => waitingStates.push(waiting),
      })

      expect(waitingStates).toEqual([true])
      controller.abort()

      await expect(upload).rejects.toMatchObject({ name: 'AbortError' })
      expect(waitingStates).toEqual([true, false])
      expect(api.begin).not.toHaveBeenCalled()
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it('fails closed before upload if Begin returns a different fixed file', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '摘要不一致',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '正文' }],
    })
    const changed = remoteFrom(bundle, 8)
    changed.files[0]!.sha256 = '0'.repeat(64)
    const api = {
      begin: vi.fn(async () => changed),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => changed),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, api, { storageConsent: true }))
      .rejects.toThrow('服务器材料清单与本地固定文件不一致')
    expect(api.uploadPart).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
  })

  it('fails closed when Begin adds a file or changes the fixed part count', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '清单数量核对',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '正文' }],
    })
    const withExtraFile = remoteFrom(bundle, 8)
    withExtraFile.files.push({
      ...withExtraFile.files[0]!,
      index: withExtraFile.files.length,
      path: 'assets/unexpected.png',
    })
    const extraApi = {
      begin: vi.fn(async () => withExtraFile),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => withExtraFile),
    } satisfies NoteMaterialUploadApi
    await expect(uploadMaterialBundle(bundle, extraApi, { storageConsent: true }))
      .rejects.toThrow('服务器返回的材料文件数量与本地固定清单不一致')
    expect(extraApi.uploadPart).not.toHaveBeenCalled()

    const changedParts = remoteFrom(bundle, 8)
    changedParts.files[0]!.partCount += 1
    const partsApi = {
      begin: vi.fn(async () => changedParts),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => changedParts),
    } satisfies NoteMaterialUploadApi
    await expect(uploadMaterialBundle(bundle, partsApi, { storageConsent: true }))
      .rejects.toThrow('服务器返回的分块数与本地固定文件不一致')
    expect(partsApi.uploadPart).not.toHaveBeenCalled()
  })

  it('rejects a clone receipt that omits any source attachment', async () => {
    const photoBytes = new Uint8Array([9, 8, 7, 6])
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: versionId,
      revision: 1,
      title: '续写附件校验',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [
        { id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '正文' },
        {
          id: '44444444-4444-4444-8444-444444444444',
          kind: 'photo',
          assetId: '55555555-5555-4555-8555-555555555555',
          mimeType: 'image/png',
          bytes: photoBytes,
        },
      ],
    })
    const incomplete = remoteFrom(bundle, 1024)
    const omitted = bundle.files.findIndex((file) => file.kind === 'Photo')
    incomplete.files.splice(omitted, 1)
    incomplete.files.forEach((file, index) => { file.index = index })
    const api = {
      begin: vi.fn(async () => incomplete),
      clone: vi.fn(async () => incomplete),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => incomplete),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, api, {
      storageConsent: true,
      cloneSourceVersionId: versionId,
      expectedCurrentVersionId: versionId,
    })).rejects.toThrow('服务器返回的材料文件数量与本地固定清单不一致')
    expect(api.uploadPart).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
  })

  it('rejects a clone receipt that does not confirm every preserved source chunk', async () => {
    const recordingId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
    const recording = {
      id: recordingId,
      noteId,
      schemaVersion: 1,
      currentSegment: 1,
      phase: 'Completed',
      createdAtMillis: 1,
      chunks: [{ segment: 1, index: 1, samples: 1 }],
    }
    const recordingBytes = new TextEncoder().encode(JSON.stringify(recording))
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: versionId,
      revision: 1,
      title: '续写分块校验',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '正文' }],
      recordings: [recording],
      preservedRecordings: [recording],
      preservedFiles: [
        {
          path: `recordings/${recordingId}/manifest.json`,
          kind: 'RecordingManifest',
          sha256: await sha256Hex(recordingBytes),
          sizeBytes: recordingBytes.length,
          recordingId,
        },
        {
          path: `recordings/${recordingId}/s0001-c000001.wav`,
          kind: 'AudioChunk',
          sha256: 'a'.repeat(64),
          sizeBytes: 46,
          recordingId,
          segment: 1,
          chunkIndex: 1,
          samples: 1,
        },
      ],
      preserveSourceFiles: true,
    })
    const audioChunk = bundle.files.find((file) => file.kind === 'AudioChunk')!
    audioChunk.preserved = true
    const incomplete = remoteFrom(bundle, 1024)
    incomplete.files.forEach((file, index) => {
      if (bundle.files[index]?.kind === 'RecordingManifest') file.uploadedParts = [0]
    })
    const api = {
      begin: vi.fn(async () => incomplete),
      clone: vi.fn(async () => incomplete),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => incomplete),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, api, {
      storageConsent: true,
      cloneSourceVersionId: versionId,
      expectedCurrentVersionId: versionId,
    })).rejects.toThrow(`服务器未确认完整复用原材料：${audioChunk.path}`)
    expect(api.uploadPart).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
  })

  it('rejects recovery state whose source base version differs from the frozen intent', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: versionId,
      revision: 1,
      title: '恢复基版本校验',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '正文' }],
    })
    const differentBase = remoteFrom(bundle, 1024)
    differentBase.baseVersionId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
    const cloneFailure = new Error('clone request timed out')
    const api = {
      begin: vi.fn(async () => differentBase),
      clone: vi.fn(async () => { throw cloneFailure }),
      version: vi.fn(async () => ({
        inputJson: bundle.inputJson,
        manifestJson: bundle.manifestJson,
        upload: differentBase,
      })),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => differentBase),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, api, {
      storageConsent: true,
      cloneSourceVersionId: versionId,
      expectedCurrentVersionId: versionId,
    })).rejects.toThrow('clone request timed out')
    expect(api.version).toHaveBeenCalledWith(versionId, undefined)
    expect(api.uploadPart).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
  })

  it('rejects a clone whose confirmed terminal receipt has a missing file or chunk', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: versionId,
      revision: 1,
      title: '终态回执校验',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '正文' }],
    })
    const incomplete = remoteFrom(bundle, 1024)
    incomplete.phase = 'Uploaded'
    incomplete.files[0]!.uploadedParts = []
    const api = {
      begin: vi.fn(async () => incomplete),
      clone: vi.fn(async () => incomplete),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => incomplete),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, api, {
      storageConsent: true,
      cloneSourceVersionId: versionId,
      expectedCurrentVersionId: versionId,
    })).rejects.toThrow('服务器完成回执未确认全部材料分块：note.json')
    expect(api.uploadPart).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
  })

  it('reports that an older server does not yet support online member sync', async () => {
    const bundle = await testBundle()
    const api = {
      begin: vi.fn(async () => remoteFrom(bundle, 8)),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => remoteFrom(bundle, 8)),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, api, { storageConsent: false }))
      .rejects.toThrow('当前服务器尚不支持在线成员同步')
    expect(api.begin).not.toHaveBeenCalled()
  })

  it.each([0, -1, 1.5, 64 * 1024 * 1024 + 1])(
    'rejects an invalid server part size: %s',
    async (partSize) => {
      const bundle = await testBundle()
      const api = {
        begin: vi.fn(async () => remoteFrom(bundle, partSize)),
        uploadPart: vi.fn(async () => 'ok'),
        complete: vi.fn(async () => remoteFrom(bundle, partSize)),
      } satisfies NoteMaterialUploadApi

      await expect(uploadMaterialBundle(bundle, api, { storageConsent: true }))
        .rejects.toThrow('服务器返回的材料分块大小无效')
      expect(api.uploadPart).not.toHaveBeenCalled()
      expect(api.complete).not.toHaveBeenCalled()
    },
  )

  it.each([
    ['duplicate', [0, 0]],
    ['negative', [-1]],
    ['out-of-range', [99]],
  ])('rejects %s uploaded part receipts before sending material', async (_name, uploaded) => {
    const bundle = await testBundle()
    const began = remoteFrom(bundle, 8, uploaded)
    const api = {
      begin: vi.fn(async () => began),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => ({ ...began, phase: 'Uploaded' })),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, api, { storageConsent: true }))
      .rejects.toThrow('服务器返回的已上传分块无效')
    expect(api.uploadPart).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
  })

  it('does not report success while Complete still says Uploading', async () => {
    const bundle = await testBundle()
    const began = remoteFrom(bundle, 1024 * 1024)
    const api = {
      begin: vi.fn(async () => began),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => began),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, api, { storageConsent: true }))
      .rejects.toThrow('服务器尚未确认全部材料分块完整')
    expect(api.complete).toHaveBeenCalledOnce()
  })

  it('stops before the next request when the workspace fence changes', async () => {
    const bundle = await testBundle()
    let active = true
    const uploading = remoteFrom(bundle, 8)
    const api = {
      begin: vi.fn(async () => {
        active = false
        return uploading
      }),
      uploadPart: vi.fn(async () => 'ok'),
      complete: vi.fn(async () => ({ ...uploading, phase: 'Uploaded' })),
    } satisfies NoteMaterialUploadApi

    await expect(uploadMaterialBundle(bundle, api, {
      storageConsent: true,
      assertActive: () => {
        if (!active) {
          const error = new Error('workspace changed')
          error.name = 'AbortError'
          throw error
        }
      },
    })).rejects.toMatchObject({ name: 'AbortError' })
    expect(api.uploadPart).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
  })
})

async function testBundle() {
  return buildMaterialBundle({
    versionId,
    noteId,
    baseVersionId: null,
    revision: 0,
    title: '围栏测试',
    noteCreatedAtMillis: 1,
    createdAtMillis: 2,
    blocks: [{ id: '33333333-3333-4333-8333-333333333333', kind: 'markdown', text: '正文'.repeat(20) }],
  })
}
