// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { NoteEditorPane } from './note-material-editor'
import type { NativeNotesClient } from './api'
import type {
  NoteMaterialReceipt,
  NoteMaterialUpload,
  NoteMaterialVersion,
} from './material-model'
import {
  buildMaterialBundle,
  sha256Hex,
  type MaterialDraftBlock,
} from './material-model'
import { resetUnsavedDraftsForTests } from '@/lib/unsaved-drafts'
import {
  NOTE_DRAFT_MAX_AGE_MS,
  buildCandidateDraftExport,
  candidateDraftStorageKey,
  loadCandidateDraft,
  loadNoteDraft,
  prepareFrozenCandidateSnapshot,
  saveCandidateDraft,
  saveNoteDraft,
  type NoteCandidateDraftSnapshot,
  type NoteDraftScope,
} from './note-draft-storage'

const ownerId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const serverBinding = 'https://pim-a.example'
const noteId = '11111111-1111-4111-8111-111111111111'
const versionId = '22222222-2222-4222-8222-222222222222'
const alternateVersionId = '44444444-4444-4444-8444-444444444444'
const oldBaseVersionId = '55555555-5555-4555-8555-555555555555'
const slotCandidateId = '66666666-6666-4666-8666-666666666666'
const blockId = '33333333-3333-4333-8333-333333333333'
const limits = {
  partSizeBytes: 1024,
  maxMetadataCharacters: 8_388_608,
  maxVersionBytes: 64 * 1024 * 1024 * 1024,
  maxUserReservedBytes: 64 * 1024 * 1024 * 1024,
  maxFiles: 100_000,
  maxPendingVersions: 10,
  maxVersionsPerUser: 1000,
  uploadExpiryHours: 1,
}

async function frozenCandidateSnapshot(
  title: string,
  blocks: MaterialDraftBlock[],
  candidateVersionId: string,
  baseVersionId: string | null,
  revision = 2,
) {
  const extensions = { 'image/jpeg': 'jpg', 'image/png': 'png', 'image/webp': 'webp' } as const
  const savedMedia = blocks.filter((block) =>
    block.kind !== 'markdown' && 'sha256' in block)
  const sourceBlocks = blocks.map((block) => {
    if (block.kind === 'markdown') {
      return JSON.stringify({ id: block.id, kind: 'markdown', text: block.text })
    }
    if (block.kind === 'photo') {
      return JSON.stringify({
        id: block.id,
        kind: 'photo',
        assetId: block.assetId,
        mimeType: block.mimeType,
        ...('sha256' in block ? { sha256: block.sha256 } : {}),
      })
    }
    const rawInkJson = 'rawInkJson' in block && block.rawInkJson
      ? block.rawInkJson
      : JSON.stringify(block.ink)
    return `{"id":${JSON.stringify(block.id)},"kind":"ink","ink":${rawInkJson}}`
  })
  const sourceInputJson = savedMedia.length
    ? `{"schemaVersion":1,"createdAtMillis":1,"id":"source-version","note":{"schemaVersion":1,"id":${
      JSON.stringify(noteId)
    },"revision":1,"title":${JSON.stringify(title)},"createdAtMillis":1,"blocks":[${
      sourceBlocks.join(',')
    }]},"recordings":[]}`
    : undefined
  const preservedFiles = savedMedia.flatMap((block) => {
    if (!('sha256' in block)) return []
    if (block.kind === 'photo') {
      return [{
        path: `assets/${block.assetId}.${extensions[block.mimeType]}`,
        kind: 'Photo',
        sha256: block.sha256,
        sizeBytes: block.bytes.length,
        blockId: block.id,
      }]
    }
    return [{
      path: `assets/${block.id}-${block.sha256}.png`,
      kind: 'InkPreview',
      sha256: block.previewSha256!,
      sizeBytes: block.bytes.length,
      blockId: block.id,
    }]
  })
  const bundle = await buildMaterialBundle({
    versionId: candidateVersionId,
    noteId,
    baseVersionId,
    revision,
    title,
    noteCreatedAtMillis: 1,
    createdAtMillis: 2,
    blocks,
    ...(sourceInputJson
      ? { sourceInputJson, preservedFiles, preserveSourceFiles: true }
      : {}),
  })
  const inputSha256 = await sha256Hex(new TextEncoder().encode(bundle.inputJson))
  const normalizedBlocks = blocks.map((block) => {
    if (block.kind === 'markdown') return block
    const kind = block.kind === 'photo' ? 'Photo' : 'InkPreview'
    const index = bundle.files.findIndex((file) =>
      file.blockId === block.id && file.kind === kind)
    return index >= 0 ? { ...block, fileIndex: index } : block
  })
  const prepared = await prepareFrozenCandidateSnapshot(
    { title, blocks: normalizedBlocks, baseVersionId },
    bundle,
    candidateVersionId,
    inputSha256,
  )
  return prepared as NoteCandidateDraftSnapshot
}

beforeEach(() => {
  Object.defineProperties(URL, {
    createObjectURL: { configurable: true, value: vi.fn(() => 'blob:preview-test') },
    revokeObjectURL: { configurable: true, value: vi.fn() },
  })
})

const material: NoteMaterialVersion = {
  inputJson: JSON.stringify({
    schemaVersion: 1,
    createdAtMillis: 1,
    id: versionId,
    note: {
      schemaVersion: 1,
      id: noteId,
      revision: 0,
      title: '课堂笔记',
      createdAtMillis: 1,
      blocks: [{ id: blockId, kind: 'markdown', text: '服务器正文' }],
    },
    recordings: [],
  }),
  manifestJson: JSON.stringify({
    schemaVersion: 1,
    versionId,
    noteId,
    inputSha256: 'a'.repeat(64),
    revision: 0,
    files: [],
  }),
  upload: {
    versionId,
    noteId,
    baseVersionId: null,
    currentVersionId: versionId,
    phase: 'Uploaded',
    createdAt: '2026-11-01T10:00:00Z',
    expiresAt: '2026-11-01T11:00:00Z',
    isCurrent: true,
    hasConflict: false,
    limits,
    files: [],
  },
}

type UploadIntent = {
  material: {
    versionId: string
    noteId: string
    baseVersionId: string
    manifestJson: string
  }
}

function completedUpload(
  body: UploadIntent,
  phase: 'Uploaded' | 'Conflict',
  currentVersionId = versionId,
): NoteMaterialUpload {
  const manifest = JSON.parse(body.material.manifestJson) as {
    files: Array<{ path: string; kind: string; sha256: string; sizeBytes: number }>
  }
  return {
    ...material.upload,
    versionId: body.material.versionId,
    noteId: body.material.noteId,
    baseVersionId: body.material.baseVersionId,
    currentVersionId: phase === 'Uploaded' ? body.material.versionId : currentVersionId,
    phase,
    isCurrent: phase === 'Uploaded',
    hasConflict: phase === 'Conflict',
    files: manifest.files.map((file, index) => ({
      ...file,
      index,
      partCount: Math.ceil(file.sizeBytes / limits.partSizeBytes),
      uploadedParts: Array.from(
        { length: Math.ceil(file.sizeBytes / limits.partSizeBytes) },
        (_, part) => part,
      ),
    })),
  }
}

function versionMaterial(id: string): NoteMaterialVersion {
  const input = JSON.parse(material.inputJson) as Record<string, unknown>
  const manifest = JSON.parse(material.manifestJson) as Record<string, unknown>
  input.id = id
  manifest.versionId = id
  return {
    inputJson: JSON.stringify(input),
    manifestJson: JSON.stringify(manifest),
    upload: {
      ...material.upload,
      versionId: id,
      currentVersionId: id,
      phase: 'Uploaded',
      isCurrent: true,
      hasConflict: false,
    },
  }
}

function receiptUpload(
  version: string,
  baseVersionId: string | null,
  currentVersionId: string,
  phase: 'Uploaded' | 'Conflict',
  isCurrent: boolean,
): NoteMaterialUpload {
  return {
    ...material.upload,
    versionId: version,
    baseVersionId,
    currentVersionId,
    phase,
    isCurrent,
    hasConflict: phase === 'Conflict',
    files: [
      {
        index: 0,
        path: 'note.json',
        kind: 'Document',
        sha256: 'a'.repeat(64),
        sizeBytes: 128,
        partCount: 1,
        uploadedParts: [0],
      },
      {
        index: 1,
        path: 'document.md',
        kind: 'Markdown',
        sha256: 'b'.repeat(64),
        sizeBytes: 64,
        partCount: 1,
        uploadedParts: [0],
      },
    ],
  }
}

function receiptFor(upload: NoteMaterialUpload, inputSha256 = 'c'.repeat(64)): NoteMaterialReceipt {
  const totalBytes = upload.files.reduce((total, file) => total + file.sizeBytes, 0)
  const digest = inputSha256
  return {
    noteId: upload.noteId,
    versionId: upload.versionId,
    baseVersionId: upload.baseVersionId,
    currentVersionId: upload.currentVersionId,
    phase: upload.phase,
    complete: true,
    isCurrent: upload.isCurrent,
    hasConflict: upload.hasConflict,
    savedAt: upload.createdAt,
    expiresAt: upload.expiresAt,
    verifiedAt: upload.createdAt,
    inputSha256: digest,
    manifestSha256: digest,
    fileCount: upload.files.length,
    totalBytes,
    files: upload.files.map((file) => ({
      index: file.index,
      path: file.path,
      kind: file.kind,
      sha256: file.sha256,
      sizeBytes: file.sizeBytes,
      partCount: file.partCount,
      completeParts: file.partCount,
      complete: true,
    })),
    conflicts: upload.hasConflict
      ? [{
        versionId: upload.versionId,
        baseVersionId: upload.baseVersionId,
        savedAt: upload.createdAt,
        readable: true,
        inputSha256: digest,
        manifestSha256: digest,
        fileCount: upload.files.length,
        totalBytes,
        files: [],
      }]
      : [],
    cleanup: {
      eligible: upload.phase === 'Uploaded',
      state: upload.phase === 'Uploaded' ? 'cleanable' : 'conflict-unresolved',
      retainReasons: upload.phase === 'Uploaded' ? [] : ['conflict-unresolved'],
    },
  }
}

function createApi(phase: 'Uploaded' | 'Conflict', serverVersion = versionId) {
  const serverMaterial = versionMaterial(serverVersion)
  const api = {
    version: vi.fn(async () => serverMaterial),
    fileBytes: vi.fn(),
    clone: vi.fn(async (sourceVersionId: string, body: UploadIntent) => ({
      ...material.upload,
      versionId: body.material.versionId,
      noteId: body.material.noteId,
      baseVersionId: body.material.baseVersionId,
      currentVersionId: serverVersion,
      phase: 'Uploading',
      isCurrent: false,
      files: JSON.parse(body.material.manifestJson).files.map((file: {
        path: string
        kind: string
        sha256: string
        sizeBytes: number
        preserved?: boolean
      }, index: number) => ({
        ...file,
        index,
        partCount: Math.ceil(file.sizeBytes / limits.partSizeBytes),
        uploadedParts: (file.preserved || (Boolean(sourceVersionId) &&
          (file.path === 'note.json' || file.path === 'document.md')))
          ? Array.from(
            { length: Math.ceil(file.sizeBytes / limits.partSizeBytes) },
            (_, part) => part,
          )
          : [],
      })),
    }) as NoteMaterialUpload),
    uploadPart: vi.fn(async () => 'ok'),
    complete: vi.fn(async (id: string) => {
      const call = (api.clone.mock.calls.at(-1)?.[1] ?? null) as UploadIntent | null
      if (!call) throw new Error('missing upload intent')
      const upload = completedUpload(
        { material: { ...call.material, versionId: id } },
        phase,
        serverVersion,
      )
      return upload
    }),
    receipt: vi.fn(async (id: string, _signal?: AbortSignal) => {
      const call = api.clone.mock.calls.at(-1)?.[1] as UploadIntent | undefined
      if (call) {
        const completedCandidateId = api.complete.mock.calls.at(-1)?.[0] as string | undefined
        const candidateUpload = completedUpload(
          { material: { ...call.material, versionId: id } },
          phase,
          serverVersion,
        )
        const candidateDigest = (JSON.parse(call.material.manifestJson) as {
          inputSha256?: string
        }).inputSha256
        if (id === serverVersion && phase === 'Conflict') {
          const currentDigest = (JSON.parse(serverMaterial.manifestJson) as {
            inputSha256: string
          }).inputSha256
          const current = receiptFor({
            ...serverMaterial.upload,
            versionId: serverVersion,
            baseVersionId: null,
            currentVersionId: serverVersion,
            phase: 'Uploaded',
            isCurrent: true,
            hasConflict: false,
            files: candidateUpload.files,
          }, currentDigest)
          return {
            ...current,
            conflicts: [{
              versionId: completedCandidateId ?? candidateUpload.versionId,
              baseVersionId: candidateUpload.baseVersionId,
              savedAt: candidateUpload.createdAt,
              readable: true,
              inputSha256: candidateDigest,
              manifestSha256: candidateDigest,
              fileCount: candidateUpload.files.length,
              totalBytes: candidateUpload.files.reduce((total, file) => total + file.sizeBytes, 0),
              files: candidateUpload.files.map((file) => ({
                index: file.index,
                path: file.path,
                kind: file.kind,
                sha256: file.sha256,
                sizeBytes: file.sizeBytes,
                partCount: file.partCount,
                completeParts: file.partCount,
                complete: true,
              })),
            }],
          }
        }
        return receiptFor(candidateUpload, candidateDigest)
      }
      return receiptFor({
          ...serverMaterial.upload,
          versionId: id,
          currentVersionId: serverVersion,
          isCurrent: id === serverVersion,
        })
    }),
  }
  return api
}

function renderEditor(
  api: ReturnType<typeof createApi>,
  onSaved = vi.fn(),
  serverVersion = versionId,
  autoSave = true,
) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
  render(
    <QueryClientProvider client={client}>
      <NoteEditorPane
        ownerId={ownerId}
        serverBinding={serverBinding}
        api={api as unknown as NativeNotesClient}
        autoSave={autoSave}
        autoSaveDelayMs={20}
        showVersionDetails={false}
        versionId={serverVersion}
        onSaved={onSaved}
        promoteInFlight={false}
        promotingVersionId=""
        onPromoteVersion={vi.fn()}
      />
    </QueryClientProvider>,
  )
  return onSaved
}

function draftStorageKey() {
  return `pim.nativeNoteDraft.v1/${ownerId}/${encodeURIComponent(serverBinding)}/${noteId}`
}

afterEach(() => {
  cleanup()
  localStorage.clear()
  resetUnsavedDraftsForTests()
  vi.restoreAllMocks()
})

describe('native note online save', () => {
  it('saves after a pause without a server-consent checkbox and reports 正文已同步', async () => {
    const api = createApi('Uploaded')
    const onSaved = renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')
    expect(screen.queryByLabelText('确认保存到当前服务器')).toBeNull()

    await userEvent.clear(title)
    await userEvent.type(title, '停顿后自动同步')
    await waitFor(() => expect(api.complete).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(await screen.findByText('正文已同步。')).toBeTruthy()
    expect(onSaved).toHaveBeenCalledOnce()
    expect(localStorage.getItem(draftStorageKey())).toBeNull()
  })

  it('keeps the local original and both server copies after a complete Conflict', async () => {
    const api = createApi('Conflict')
    const onSaved = renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')

    await userEvent.clear(title)
    await userEvent.type(title, '冲突时本机原件')
    await waitFor(() => expect(api.complete).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(await screen.findByText(/两份内容和本机原件均已保留/)).toBeTruthy()
    expect(onSaved).toHaveBeenCalledOnce()
    const stored = localStorage.getItem(
      draftStorageKey(),
    )
    expect(stored).toContain('冲突时本机原件')
    expect(api.receipt).toHaveBeenCalledWith(expect.any(String), expect.any(AbortSignal))
  })

  it('does not auto-upload a recovered local draft until the user edits it', async () => {
    localStorage.setItem(draftStorageKey(), JSON.stringify({
      schemaVersion: 1,
      binding: { ownerId, serverBinding, noteId },
      title: '恢复的本机草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '尚未确认的正文' }],
      baseVersionId: versionId,
      updatedAt: new Date().toISOString(),
      localRevision: 1,
      localWriteId: 'restored-draft',
    }))
    const api = createApi('Uploaded')
    renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')
    expect((title as HTMLInputElement).value).toBe('恢复的本机草稿')

    await new Promise((resolve) => window.setTimeout(resolve, 120))
    expect(api.complete).not.toHaveBeenCalled()
    expect(api.clone).not.toHaveBeenCalled()

    await userEvent.type(title, '（已核对）')
    await waitFor(() => expect(api.complete).toHaveBeenCalledOnce(), { timeout: 4000 })
  })

  it('keeps writing a new local draft after an earlier save succeeded', async () => {
    const api = createApi('Uploaded')
    renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')

    await userEvent.clear(title)
    await userEvent.type(title, '第一次同步')
    await waitFor(() => expect(api.complete).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(await screen.findByText('正文已同步。')).toBeTruthy()
    expect(localStorage.getItem(draftStorageKey())).toBeNull()

    api.clone.mockRejectedValueOnce(new Error('网络中断'))
    await userEvent.type(title, '，继续写')
    await waitFor(() => expect(api.clone).toHaveBeenCalledTimes(2), { timeout: 4000 })
    await waitFor(() => {
      expect(localStorage.getItem(draftStorageKey())).toContain('第一次同步，继续写')
    })
  })

  it('在另一会话采用冲突候选后，按完整 Uploaded 回执清理旧基线本机草稿', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    const written = saveNoteDraft(draftScope, {
      title: '课堂笔记',
      blocks: [{ kind: 'markdown', id: blockId, text: '服务器正文' }],
      baseVersionId: oldBaseVersionId,
      candidateVersionId: versionId,
      candidateInputSha256: 'c'.repeat(64),
    })
    expect(written.ok).toBe(true)
    const api = createApi('Uploaded')
    api.receipt.mockResolvedValueOnce(receiptFor(
      receiptUpload(versionId, oldBaseVersionId, versionId, 'Uploaded', true),
    ))
    renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')

    await waitFor(() => expect(localStorage.getItem(draftStorageKey())).toBeNull())
    expect((title as HTMLInputElement).value).toBe('课堂笔记')
    expect(screen.queryByText('本机草稿基于旧版本，未自动载入')).toBeNull()
    expect(api.receipt).toHaveBeenCalledWith(versionId)
  })

  it('冲突回执不可清理时保留旧基线本机草稿', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    const written = saveNoteDraft(draftScope, {
      title: '课堂笔记',
      blocks: [{ kind: 'markdown', id: blockId, text: '服务器正文' }],
      baseVersionId: 'old-base-version',
      candidateVersionId: versionId,
      candidateInputSha256: 'c'.repeat(64),
    })
    expect(written.ok).toBe(true)
    const api = createApi('Uploaded')
    api.receipt.mockResolvedValueOnce({
      ...receiptFor(material.upload),
      versionId,
      currentVersionId: versionId,
      phase: 'Conflict',
      isCurrent: false,
      hasConflict: true,
      cleanup: {
        eligible: false,
        state: 'conflict-unresolved',
        retainReasons: ['conflict-unresolved'],
      },
    })
    renderEditor(api)
    expect(await screen.findByText('本机草稿基于旧版本，未自动载入')).toBeTruthy()
    const stored = localStorage.getItem(draftStorageKey())
    expect(JSON.parse(stored!) as { candidateVersionId?: string }).toMatchObject({
      candidateVersionId: versionId,
    })
  })

  it('旧草稿没有候选标识时即使回执可清理也保全', async () => {
    localStorage.setItem(draftStorageKey(), JSON.stringify({
      schemaVersion: 1,
      binding: { ownerId, serverBinding, noteId },
      title: '课堂笔记',
      blocks: [{ kind: 'markdown', id: blockId, text: '服务器正文' }],
      baseVersionId: 'old-base-version',
      updatedAt: new Date().toISOString(),
      localRevision: 1,
      localWriteId: 'legacy-no-candidate',
    }))
    const api = createApi('Uploaded')
    renderEditor(api)
    expect(await screen.findByText('本机草稿基于旧版本，未自动载入')).toBeTruthy()
    expect(localStorage.getItem(draftStorageKey())).toContain('legacy-no-candidate')
    expect(api.receipt).not.toHaveBeenCalled()
  })

  it('保存完成后回执 GET 失败时保留草稿并记录候选身份', async () => {
    const api = createApi('Uploaded')
    api.receipt.mockRejectedValueOnce(new Error('回执暂时不可读'))
    const onSaved = renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')

    await userEvent.clear(title)
    await userEvent.type(title, '回执失败仍保留')
    await waitFor(() => expect(api.complete).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(await screen.findByText(/服务器尚未确认完整回执/)).toBeTruthy()
    expect(onSaved).not.toHaveBeenCalled()
    const stored = localStorage.getItem(draftStorageKey())
    expect(stored).toContain('回执失败仍保留')
    const parsed = JSON.parse(stored!) as {
      candidateVersionId?: string
      candidateInputSha256?: string
    }
    expect(parsed.candidateVersionId).toBe(api.complete.mock.calls[0]?.[0])
    const frozenManifest = JSON.parse(
      api.clone.mock.calls[0]![1].material.manifestJson,
    ) as { inputSha256: string }
    expect(parsed.candidateInputSha256).toBe(frozenManifest.inputSha256)

    await userEvent.click(screen.getAllByRole('button', { name: '重试同一提交' })[0]!)
    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(api.complete.mock.calls[1]?.[0]).toBe(api.complete.mock.calls[0]?.[0])
    expect(api.clone.mock.calls[1]?.[1].material.versionId)
      .toBe(api.clone.mock.calls[0]?.[1].material.versionId)
    expect(localStorage.getItem(draftStorageKey())).toBeNull()
  })

  it('Conflict 的实际 current 回执材料不完整时不显示两份可恢复并保留本机原件', async () => {
    const api = createApi('Conflict')
    const original = api.receipt.getMockImplementation()
    expect(original).toBeTruthy()
    api.receipt.mockImplementation(async (id, signal) => {
      const receipt = await original!(id, signal)
      return id === versionId
        ? {
          ...receipt,
          complete: false,
          files: receipt.files.map((file, index) => index === 0
            ? { ...file, completeParts: Math.max(0, file.partCount - 1), complete: false }
            : file),
        }
        : receipt
    })
    renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')

    await userEvent.clear(title)
    await userEvent.type(title, '当前版不完整时保留')
    await waitFor(() => expect(api.complete).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(await screen.findByText(/完整证据尚未全部读回/)).toBeTruthy()
    expect(screen.queryByText(/两份内容和本机原件均已保留/)).toBeNull()
    expect(localStorage.getItem(draftStorageKey())).toContain('当前版不完整时保留')
    expect(api.receipt).toHaveBeenCalledTimes(2)
  })

  it('实际 current 回执中的候选摘要不一致时不显示两份可恢复', async () => {
    const api = createApi('Conflict')
    const original = api.receipt.getMockImplementation()
    expect(original).toBeTruthy()
    api.receipt.mockImplementation(async (id, signal) => {
      const receipt = await original!(id, signal)
      return id === versionId
        ? {
          ...receipt,
          conflicts: receipt.conflicts.map((candidate) => ({
            ...candidate,
            inputSha256: 'e'.repeat(64),
          })),
        }
        : receipt
    })
    renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')

    await userEvent.clear(title)
    await userEvent.type(title, '兄弟摘要不一致时保留')
    await waitFor(() => expect(api.complete).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(await screen.findByText(/完整证据尚未全部读回/)).toBeTruthy()
    expect(screen.queryByText(/两份内容和本机原件均已保留/)).toBeNull()
    expect(localStorage.getItem(draftStorageKey())).toContain('兄弟摘要不一致时保留')
  })

  it('保存完成但材料回执校验失败时保留草稿，不提前清理', async () => {
    const api = createApi('Uploaded')
    const original = api.receipt.getMockImplementation()
    expect(original).toBeTruthy()
    let firstReceipt = true
    api.receipt.mockImplementation(async (id, signal) => {
      const receipt = await original!(id, signal)
      if (!firstReceipt) return receipt
      firstReceipt = false
      return {
        ...receipt,
        complete: false,
        files: receipt.files.map((file, index) => index === 0
          ? { ...file, completeParts: Math.max(0, file.partCount - 1), complete: false }
          : file),
      }
    })
    const onSaved = renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')

    await userEvent.clear(title)
    await userEvent.type(title, '材料失败仍保留')
    await waitFor(() => expect(api.complete).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(await screen.findByText(/服务器尚未确认完整回执/)).toBeTruthy()
    expect(onSaved).not.toHaveBeenCalled()
    const stored = localStorage.getItem(draftStorageKey())
    expect(stored).toContain('材料失败仍保留')
    const parsed = JSON.parse(stored!) as { candidateInputSha256?: string }
    const frozenManifest = JSON.parse(
      api.clone.mock.calls[0]![1].material.manifestJson,
    ) as { inputSha256: string }
    expect(parsed.candidateInputSha256).toBe(frozenManifest.inputSha256)

    await userEvent.click(screen.getAllByRole('button', { name: '重试同一提交' })[0]!)
    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(api.complete.mock.calls[1]?.[0]).toBe(api.complete.mock.calls[0]?.[0])
    expect(localStorage.getItem(draftStorageKey())).toBeNull()
  })

  it('首个上传请求发出前已把冻结候选标识与摘要写入本机草稿', async () => {
    const api = createApi('Uploaded')
    const originalClone = api.clone.getMockImplementation()
    expect(originalClone).toBeTruthy()
    let observed: Record<string, unknown> | null = null
    api.clone.mockImplementationOnce(async (sourceVersionId, body) => {
      const stored = localStorage.getItem(draftStorageKey())
      observed = stored ? JSON.parse(stored) as Record<string, unknown> : null
      return originalClone!(sourceVersionId, body)
    })
    renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')

    await userEvent.clear(title)
    await userEvent.type(title, '上传前先绑定候选')
    await waitFor(() => expect(api.clone).toHaveBeenCalledOnce(), { timeout: 4000 })
    const material = api.clone.mock.calls[0]![1].material
    const inputSha256 = (JSON.parse(material.manifestJson) as { inputSha256: string }).inputSha256
    expect(observed).toMatchObject({
      candidateVersionId: material.versionId,
      candidateInputSha256: inputSha256,
      title: '上传前先绑定候选',
    })
  })

  it('冻结候选写入被阻止时在首个上传请求前中止并保留本机草稿', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    const seeded = saveNoteDraft(draftScope, {
      title: '课堂笔记',
      blocks: [{ kind: 'markdown', id: blockId, text: '服务器正文' }],
      baseVersionId: versionId,
    })
    expect(seeded.ok).toBe(true)
    if (!seeded.ok) return
    const api = createApi('Uploaded')
    const onSaved = renderEditor(api, vi.fn(), versionId, false)
    const title = await screen.findByLabelText('笔记标题')

    const otherTab = saveNoteDraft(draftScope, {
      title: '另一标签页更新',
      blocks: [{ kind: 'markdown', id: blockId, text: '另一标签页更新' }],
      baseVersionId: versionId,
    }, seeded.draft.localRevision)
    expect(otherTab.ok).toBe(true)
    await new Promise((resolve) => window.setTimeout(resolve, 700))

    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)
    expect(await screen.findByText(/冻结候选未落盘，尚未开始上传/)).toBeTruthy()
    expect(api.clone).not.toHaveBeenCalled()
    expect(api.uploadPart).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
    expect(onSaved).not.toHaveBeenCalled()
    expect((title as HTMLInputElement).value).toBe('课堂笔记')
    const stored = localStorage.getItem(draftStorageKey())
    expect(stored).toContain('另一标签页更新')
    expect(stored).not.toContain('冻结候选')
  })

  it('持久存储不可用时在 begin/clone 前中止，故障解除后可按同一内容继续', async () => {
    const api = createApi('Uploaded')
    const onSaved = renderEditor(api, vi.fn(), versionId, false)
    const title = await screen.findByLabelText('笔记标题')
    await userEvent.clear(title)
    await userEvent.type(title, '持久存储故障仍保留')

    const setItem = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('quota exceeded')
    })
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)
    expect(await screen.findByText(/冻结候选未落盘，尚未开始上传/)).toBeTruthy()
    expect(api.clone).not.toHaveBeenCalled()
    expect(api.uploadPart).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
    expect(onSaved).not.toHaveBeenCalled()
    expect((title as HTMLInputElement).value).toBe('持久存储故障仍保留')

    setItem.mockRestore()
    await userEvent.click(screen.getAllByRole('button', { name: '重试同一提交' })[0]!)
    await waitFor(() => expect(api.clone).toHaveBeenCalledOnce(), { timeout: 4000 })
    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(api.complete).toHaveBeenCalledOnce()
  })

  it('旧草稿槽为 stale 时把冻结候选写入独立槽，旧草稿仍保留', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    const oldDraft = saveNoteDraft(draftScope, {
      title: '旧版本本机草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '旧版本正文' }],
      baseVersionId: oldBaseVersionId,
    })
    expect(oldDraft.ok).toBe(true)
    const api = createApi('Uploaded')
    const onSaved = renderEditor(api, vi.fn(), versionId, false)
    expect(await screen.findByText('本机草稿基于旧版本，未自动载入')).toBeTruthy()

    let resolveComplete!: (value: NoteMaterialUpload) => void
    api.complete.mockImplementationOnce(() => new Promise<NoteMaterialUpload>((resolve) => {
      resolveComplete = resolve
    }))
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)
    await waitFor(() => expect(api.complete).toHaveBeenCalledOnce(), { timeout: 4000 })
    const candidateId = api.complete.mock.calls[0]![0] as string
    const journal = loadCandidateDraft(draftScope, candidateId)
    expect(journal.status).toBe('ok')
    if (journal.status === 'ok') {
      expect(journal.draft).toMatchObject({
        title: '课堂笔记',
        baseVersionId: versionId,
        candidateVersionId: candidateId,
      })
    }
    expect(loadNoteDraft(draftScope)).toMatchObject({
      status: 'ok',
      draft: { title: '旧版本本机草稿', baseVersionId: oldBaseVersionId },
    })

    const cloneBody = api.clone.mock.calls[0]![1]
    resolveComplete(completedUpload({
      material: { ...cloneBody.material, versionId: candidateId },
    }, 'Uploaded', versionId))
    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce())
    expect(loadCandidateDraft(draftScope, candidateId).status).toBe('none')
    expect(loadNoteDraft(draftScope)).toMatchObject({
      status: 'ok',
      draft: { title: '旧版本本机草稿' },
    })
  })

  it('主槽 stale 时重开可发现并恢复独立候选槽，未确认候选不被清理', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    const mainDraft = saveNoteDraft(draftScope, {
      title: '旧版本本机草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '旧版本正文' }],
      baseVersionId: oldBaseVersionId,
    })
    expect(mainDraft.ok).toBe(true)
    const slot = saveCandidateDraft(draftScope, await frozenCandidateSnapshot(
      '独立候选草稿',
      [{ kind: 'markdown', id: blockId, text: '候选正文' }],
      slotCandidateId,
      versionId,
    ))
    expect(slot.ok).toBe(true)
    const api = createApi('Uploaded')
    api.receipt.mockRejectedValueOnce(new Error('候选尚未形成完整版本'))
    const onSaved = renderEditor(api, vi.fn(), versionId, false)

    expect(await screen.findByText('发现独立的待确认候选草稿')).toBeTruthy()
    expect(await screen.findByText('独立候选草稿')).toBeTruthy()
    expect(api.receipt).toHaveBeenCalledWith(slotCandidateId)
    expect(loadCandidateDraft(draftScope, slotCandidateId).status).toBe('ok')
    expect(loadNoteDraft(draftScope)).toMatchObject({
      status: 'ok',
      draft: { title: '旧版本本机草稿' },
    })
    expect(localStorage.getItem(candidateDraftStorageKey(draftScope, slotCandidateId)!)).not.toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '恢复候选继续编辑' }))
    await waitFor(() => {
      expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('独立候选草稿')
    })
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toBe('候选正文')
    expect(loadCandidateDraft(draftScope, slotCandidateId).status).toBe('ok')
    expect(loadNoteDraft(draftScope).status).toBe('ok')

    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)
    await waitFor(() => expect(api.clone).toHaveBeenCalledOnce(), { timeout: 4000 })
    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(loadCandidateDraft(draftScope, slotCandidateId).status).toBe('ok')
    expect(loadNoteDraft(draftScope)).toMatchObject({
      status: 'ok',
      draft: { title: '旧版本本机草稿' },
    })
  })

  it('独立候选的固定照片身份不完整时，重开仍保留候选并阻止上传', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    expect(saveNoteDraft(draftScope, {
      title: '旧版本本机草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '旧版本正文' }],
      baseVersionId: oldBaseVersionId,
    }).ok).toBe(true)
    localStorage.setItem(candidateDraftStorageKey(draftScope, slotCandidateId)!, JSON.stringify({
      schemaVersion: 1,
      binding: draftScope,
      title: '固定材料不完整候选',
      blocks: [
        { kind: 'markdown', id: blockId, text: '候选正文' },
        { kind: 'photo', id: 'photo-saved', saved: true },
      ],
      baseVersionId: versionId,
      candidateVersionId: slotCandidateId,
      candidateInputSha256: 'd'.repeat(64),
      updatedAt: new Date().toISOString(),
      localRevision: 1,
      localWriteId: 'incomplete-fixed-media',
    }))
    const api = createApi('Uploaded')
    renderEditor(api, vi.fn(), versionId, false)

    expect(await screen.findByText('发现独立的待确认候选草稿')).toBeTruthy()
    await userEvent.click(await screen.findByRole('button', { name: '恢复候选继续编辑' }))
    expect(await screen.findByText(/冻结候选固定材料不完整/)).toBeTruthy()
    expect(screen.getByText(/候选草稿的固定材料不完整/)).toBeTruthy()
    const saveButtons = screen.getAllByRole('button', { name: '保存笔记' })
    expect(saveButtons.every((button) => (button as HTMLButtonElement).disabled)).toBe(true)
    expect(api.clone).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
    expect(localStorage.getItem(candidateDraftStorageKey(draftScope, slotCandidateId)!)).not.toBeNull()
  })

  it('独立候选的固定 ink 原始 JSON 被篡改时，重开保留候选并阻止上传', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    expect(saveNoteDraft(draftScope, {
      title: '旧版本本机草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '旧版本正文' }],
      baseVersionId: oldBaseVersionId,
    }).ok).toBe(true)
    const inkSha256 = '933d5dda1ab50b5e6e5ec96b23e9f421cc49f4fb973bee41a7bbea499c721284'
    const previewSha256 = '787c798e39a5bc1910355bae6d0cd87a36b2e10fd0202a83e3bb6b005da83472'
    expect(saveCandidateDraft(draftScope, await frozenCandidateSnapshot(
      'ink 固定材料候选',
      [
        { kind: 'markdown', id: blockId, text: '候选正文' },
        {
          kind: 'ink',
          id: 'ink-saved',
          ink: { width: 320, height: 240, strokes: [] },
          sha256: inkSha256,
          previewSha256,
          fileIndex: 3,
          bytes: new Uint8Array([4, 5, 6]),
          rawInkJson: '{"width":320,"height":240,"strokes":[]}',
          rawInkJsonSize: 39,
        },
      ],
      slotCandidateId,
      versionId,
    )).ok).toBe(true)
    const key = candidateDraftStorageKey(draftScope, slotCandidateId)!
    const raw = JSON.parse(localStorage.getItem(key)!) as {
      blocks: Array<Record<string, unknown>>
    }
    const inkBlock = raw.blocks.find((block) => block.kind === 'ink')!
    inkBlock.rawInkJson = String(inkBlock.rawInkJson).replace('"width":320', '"width":321')
    localStorage.setItem(key, JSON.stringify(raw))

    const api = createApi('Uploaded')
    renderEditor(api, vi.fn(), versionId, false)

    expect(await screen.findByText('发现独立的待确认候选草稿')).toBeTruthy()
    await userEvent.click(await screen.findByRole('button', { name: '恢复候选继续编辑' }))
    expect(await screen.findByText(/冻结候选固定材料不完整/)).toBeTruthy()
    expect((await screen.findAllByText(/原始 JSON/)).length).toBeGreaterThan(0)
    const saveButtons = screen.getAllByRole('button', { name: '保存笔记' })
    expect(saveButtons.every((button) => (button as HTMLButtonElement).disabled)).toBe(true)
    expect(api.clone).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
    expect(localStorage.getItem(candidateDraftStorageKey(draftScope, slotCandidateId)!)).not.toBeNull()
  })

  it('源 JSON 含 320.0 的冻结 ink 重开恢复导出完整，篡改原 JSON 后阻断并保留候选', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    expect(saveNoteDraft(draftScope, {
      title: '旧版本本机草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '旧版本正文' }],
      baseVersionId: oldBaseVersionId,
    }).ok).toBe(true)
    const rawInkJson = '{"width":320.0,"height":240,"strokes":[]}'
    const rawInkJsonSize = 41
    const inkSha256 = 'f8b4148287777249c024c65dc21fe314c263044554b8907ec66e7124df23af71'
    const previewSha256 = '787c798e39a5bc1910355bae6d0cd87a36b2e10fd0202a83e3bb6b005da83472'
    expect(saveCandidateDraft(draftScope, await frozenCandidateSnapshot(
      '320.0 固定 ink 候选',
      [
        { kind: 'markdown', id: blockId, text: '候选正文' },
        {
          kind: 'ink',
          id: 'ink-320',
          ink: { width: 320, height: 240, strokes: [] },
          sha256: inkSha256,
          previewSha256,
          fileIndex: 3,
          bytes: new Uint8Array([4, 5, 6]),
          rawInkJson,
          rawInkJsonSize,
        },
      ],
      slotCandidateId,
      versionId,
    )).ok).toBe(true)

    const api = createApi('Uploaded')
    api.receipt.mockImplementation(async (id: string) => {
      if (id === slotCandidateId) throw new Error('候选尚未形成完整版本')
      return receiptFor({ ...material.upload, versionId: id }, 'c'.repeat(64))
    })
    renderEditor(api, vi.fn(), versionId, false)

    expect(await screen.findByText('发现独立的待确认候选草稿')).toBeTruthy()
    await userEvent.click(await screen.findByRole('button', { name: '恢复候选继续编辑' }))
    expect(await screen.findByText(/已恢复独立候选草稿及固定原件/)).toBeTruthy()
    const loaded = loadCandidateDraft(draftScope, slotCandidateId)
    if (loaded.status !== 'ok') throw new Error('candidate should stay readable')
    const exported = await buildCandidateDraftExport(loaded.draft)
    expect(exported.verification).toMatchObject({ ok: true, missingBlockCount: 0 })
    const payload = JSON.parse(exported.json) as {
      complete: boolean
      materials: Array<Record<string, unknown>>
    }
    expect(payload.complete).toBe(true)
    const ink = payload.materials.find((item) => item.kind === 'ink')!
    expect(ink).toMatchObject({
      verified: true,
      sha256: inkSha256,
      previewSha256,
      rawInkJson,
      rawInkJsonSize,
      ink: { width: 320, height: 240, strokes: [] },
    })
    expect(api.clone).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()

    cleanup()
    const key = candidateDraftStorageKey(draftScope, slotCandidateId)!
    const tamperedRaw = JSON.parse(localStorage.getItem(key)!) as {
      blocks: Array<Record<string, unknown>>
    }
    tamperedRaw.blocks.find((block) => block.kind === 'ink')!.rawInkJson =
      '{"width":321.0,"height":240,"strokes":[]}'
    localStorage.setItem(key, JSON.stringify(tamperedRaw))
    const tamperedApi = createApi('Uploaded')
    tamperedApi.receipt.mockImplementation(async (id: string) => {
      if (id === slotCandidateId) throw new Error('候选尚未形成完整版本')
      return receiptFor({ ...material.upload, versionId: id }, 'c'.repeat(64))
    })
    renderEditor(tamperedApi, vi.fn(), versionId, false)

    expect(await screen.findByText('发现独立的待确认候选草稿')).toBeTruthy()
    await userEvent.click(await screen.findByRole('button', { name: '恢复候选继续编辑' }))
    expect(await screen.findByText('冻结候选固定材料不完整，已阻止保存')).toBeTruthy()
    expect((await screen.findAllByText(/原始 JSON/)).length).toBeGreaterThan(0)
    const saveButtons = screen.getAllByRole('button', { name: '保存笔记' })
    expect(saveButtons.every((button) => (button as HTMLButtonElement).disabled)).toBe(true)
    expect(tamperedApi.clone).not.toHaveBeenCalled()
    expect(tamperedApi.complete).not.toHaveBeenCalled()
    expect(localStorage.getItem(candidateDraftStorageKey(draftScope, slotCandidateId)!)).not.toBeNull()
  })

  it('独立候选整条手写块缺失时 fail closed、原候选保留且保存前阻断', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    expect(saveNoteDraft(draftScope, {
      title: '旧版本本机草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '旧版本正文' }],
      baseVersionId: oldBaseVersionId,
    }).ok).toBe(true)
    const inkSha256 = '933d5dda1ab50b5e6e5ec96b23e9f421cc49f4fb973bee41a7bbea499c721284'
    const previewSha256 = '787c798e39a5bc1910355bae6d0cd87a36b2e10fd0202a83e3bb6b005da83472'
    expect(saveCandidateDraft(draftScope, await frozenCandidateSnapshot(
      '整块缺失候选',
      [
        { kind: 'markdown', id: blockId, text: '候选正文' },
        {
          kind: 'ink',
          id: 'ink-saved',
          ink: { width: 320, height: 240, strokes: [] },
          sha256: inkSha256,
          previewSha256,
          fileIndex: 2,
          bytes: new Uint8Array([4, 5, 6]),
          rawInkJson: '{"width":320,"height":240,"strokes":[]}',
          rawInkJsonSize: 39,
        },
      ],
      slotCandidateId,
      versionId,
    )).ok).toBe(true)
    const key = candidateDraftStorageKey(draftScope, slotCandidateId)!
    const raw = JSON.parse(localStorage.getItem(key)!) as {
      blocks: Array<Record<string, unknown>>
    }
    raw.blocks = raw.blocks.filter((block) => block.id !== 'ink-saved')
    localStorage.setItem(key, JSON.stringify(raw))

    const api = createApi('Uploaded')
    renderEditor(api, vi.fn(), versionId, false)
    expect(await screen.findByText('发现独立的待确认候选草稿')).toBeTruthy()
    await userEvent.click(await screen.findByRole('button', { name: '恢复候选继续编辑' }))
    expect(await screen.findByText('冻结候选固定材料不完整，已阻止保存')).toBeTruthy()
    expect(screen.getByText(/候选草稿的固定材料不完整/)).toBeTruthy()
    const saveButtons = screen.getAllByRole('button', { name: '保存笔记' })
    expect(saveButtons.every((button) => (button as HTMLButtonElement).disabled)).toBe(true)
    expect(api.clone).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
    expect(localStorage.getItem(candidateDraftStorageKey(draftScope, slotCandidateId)!)).not.toBeNull()
    expect(loadNoteDraft(draftScope)).toMatchObject({
      status: 'ok',
      draft: { title: '旧版本本机草稿' },
    })
  })

  it('满配额时独立候选仍可枚举和恢复，保存被拒绝且解除后按同一内容继续', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    expect(saveCandidateDraft(draftScope, await frozenCandidateSnapshot(
      '满配额候选',
      [{ kind: 'markdown', id: blockId, text: '满配额候选正文' }],
      slotCandidateId,
      versionId,
    )).ok).toBe(true)
    const setItem = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new DOMException('quota exceeded', 'QuotaExceededError')
    })
    const api = createApi('Uploaded')
    const onSaved = renderEditor(api, vi.fn(), versionId, false)

    expect(await screen.findByText('发现独立的待确认候选草稿')).toBeTruthy()
    expect(await screen.findByText('满配额候选')).toBeTruthy()
    await userEvent.click(await screen.findByRole('button', { name: '恢复候选继续编辑' }))
    const title = screen.getByLabelText('笔记标题') as HTMLInputElement
    expect(title.value).toBe('满配额候选')

    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)
    expect(await screen.findByText(/冻结候选未落盘，尚未开始上传/)).toBeTruthy()
    expect(api.clone).not.toHaveBeenCalled()
    expect(api.complete).not.toHaveBeenCalled()
    expect(onSaved).not.toHaveBeenCalled()
    expect(localStorage.getItem(candidateDraftStorageKey(draftScope, slotCandidateId)!)).not.toBeNull()

    setItem.mockRestore()
    await userEvent.click(screen.getAllByRole('button', { name: '重试同一提交' })[0]!)
    await waitFor(() => expect(onSaved).toHaveBeenCalledOnce(), { timeout: 4000 })
    expect(api.clone).toHaveBeenCalledOnce()
    expect(localStorage.getItem(candidateDraftStorageKey(draftScope, slotCandidateId)!)).not.toBeNull()
  })

  it('31 天后只有匹配的完整 Uploaded 回执才清理主槽候选与独立候选槽', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    const staleAt = new Date(Date.now() - NOTE_DRAFT_MAX_AGE_MS - 1)
    expect(saveNoteDraft(draftScope, {
      title: '31 天前的本机候选',
      blocks: [{ kind: 'markdown', id: blockId, text: '本机候选正文' }],
      baseVersionId: oldBaseVersionId,
      candidateVersionId: versionId,
      candidateInputSha256: 'c'.repeat(64),
    }, undefined, staleAt).ok).toBe(true)
    expect(saveCandidateDraft(draftScope, {
      title: '31 天前的独立候选',
      blocks: [{ kind: 'markdown', id: blockId, text: '独立候选正文' }],
      baseVersionId: alternateVersionId,
      candidateVersionId: slotCandidateId,
      candidateInputSha256: 'd'.repeat(64),
    }, staleAt).ok).toBe(true)
    const api = createApi('Uploaded', alternateVersionId)
    api.receipt.mockImplementation(async (id: string) => id === versionId
      ? receiptFor(receiptUpload(versionId, oldBaseVersionId, alternateVersionId, 'Uploaded', false))
      : receiptFor(receiptUpload(slotCandidateId, alternateVersionId, alternateVersionId, 'Uploaded', false), 'd'.repeat(64)))
    renderEditor(api, vi.fn(), alternateVersionId, false)

    await waitFor(() => expect(loadNoteDraft(draftScope).status).toBe('none'))
    await waitFor(() => expect(loadCandidateDraft(draftScope, slotCandidateId).status).toBe('none'))
    expect(api.receipt).toHaveBeenCalledWith(versionId)
    expect(api.receipt).toHaveBeenCalledWith(slotCandidateId)
  })

  it('同内容兄弟候选被采用时，仍按本机 candidateVersionId 保全原候选草稿', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    saveNoteDraft(draftScope, {
      title: '课堂笔记',
      blocks: [{ kind: 'markdown', id: blockId, text: '服务器正文' }],
      baseVersionId: oldBaseVersionId,
      candidateVersionId: versionId,
      candidateInputSha256: 'c'.repeat(64),
    })
    const api = createApi('Uploaded', alternateVersionId)
    api.receipt.mockResolvedValueOnce(receiptFor(
      receiptUpload(versionId, oldBaseVersionId, alternateVersionId, 'Conflict', false),
    ))
    renderEditor(api, vi.fn(), alternateVersionId)

    expect(await screen.findByText('本机草稿基于旧版本，未自动载入')).toBeTruthy()
    expect(localStorage.getItem(draftStorageKey())).toContain('"candidateVersionId":"' + versionId + '"')
    expect(api.receipt).toHaveBeenCalledWith(versionId)
    expect(api.receipt).not.toHaveBeenCalledWith(alternateVersionId)
  })

  it('回执 inputSha256 与本机冻结摘要不一致时保留草稿', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    saveNoteDraft(draftScope, {
      title: '课堂笔记',
      blocks: [{ kind: 'markdown', id: blockId, text: '服务器正文' }],
      baseVersionId: oldBaseVersionId,
      candidateVersionId: versionId,
      candidateInputSha256: 'c'.repeat(64),
    })
    const api = createApi('Uploaded', alternateVersionId)
    api.receipt.mockResolvedValueOnce(receiptFor(
      receiptUpload(versionId, oldBaseVersionId, alternateVersionId, 'Uploaded', false),
      'd'.repeat(64),
    ))
    renderEditor(api, vi.fn(), alternateVersionId)

    expect(await screen.findByText('本机草稿基于旧版本，未自动载入')).toBeTruthy()
    expect(loadNoteDraft(draftScope).status).toBe('ok')
  })

  it('已选候选在后续合法保存成为历史 Uploaded 后，仍按候选身份清理', async () => {
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    saveNoteDraft(draftScope, {
      title: '课堂笔记',
      blocks: [{ kind: 'markdown', id: blockId, text: '服务器正文' }],
      baseVersionId: oldBaseVersionId,
      candidateVersionId: versionId,
      candidateInputSha256: 'c'.repeat(64),
    })
    const api = createApi('Uploaded', alternateVersionId)
    api.receipt.mockResolvedValueOnce(receiptFor(
      receiptUpload(versionId, oldBaseVersionId, alternateVersionId, 'Uploaded', false),
    ))
    renderEditor(api, vi.fn(), alternateVersionId)

    await waitFor(() => expect(localStorage.getItem(draftStorageKey())).toBeNull())
    expect(api.receipt).toHaveBeenCalledWith(versionId)
  })

  it('回执返回前另一标签页更新草稿时，迟到回执不清理较新内容', async () => {
    let releaseReceipt: ((value: NoteMaterialReceipt) => void) | null = null
    const pendingReceipt = new Promise<NoteMaterialReceipt>((resolve) => {
      releaseReceipt = resolve
    })
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    const written = saveNoteDraft(draftScope, {
      title: '课堂笔记',
      blocks: [{ kind: 'markdown', id: blockId, text: '服务器正文' }],
      baseVersionId: oldBaseVersionId,
      candidateVersionId: versionId,
      candidateInputSha256: 'c'.repeat(64),
    })
    expect(written.ok).toBe(true)
    if (!written.ok) return
    const api = createApi('Uploaded', alternateVersionId)
    api.receipt.mockReturnValueOnce(pendingReceipt)
    renderEditor(api, vi.fn(), alternateVersionId)
    await waitFor(() => expect(api.receipt).toHaveBeenCalledWith(versionId))

    const otherTab = saveNoteDraft(draftScope, {
      title: '另一标签页更新',
      blocks: [{ kind: 'markdown', id: blockId, text: '另一标签页更新' }],
      baseVersionId: oldBaseVersionId,
    }, written.draft.localRevision)
    expect(otherTab.ok).toBe(true)
    releaseReceipt!(receiptFor(
      receiptUpload(versionId, oldBaseVersionId, alternateVersionId, 'Uploaded', false),
    ))

    expect(await screen.findByText('本机草稿基于旧版本，未自动载入')).toBeTruthy()
    expect(loadNoteDraft(draftScope)).toMatchObject({
      status: 'ok',
      draft: { title: '另一标签页更新' },
    })
  })

  it('刷新后迟到的旧作用域回执不清理原草稿或另一账号/服务器草稿', async () => {
    let releaseReceipt: ((value: NoteMaterialReceipt) => void) | null = null
    const pendingReceipt = new Promise<NoteMaterialReceipt>((resolve) => {
      releaseReceipt = resolve
    })
    const draftScope: NoteDraftScope = { ownerId, serverBinding, noteId }
    const otherScope: NoteDraftScope = {
      ...draftScope,
      ownerId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
      serverBinding: 'https://pim-b.example',
    }
    saveNoteDraft(draftScope, {
      title: '旧作用域草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '旧作用域草稿' }],
      baseVersionId: oldBaseVersionId,
      candidateVersionId: versionId,
      candidateInputSha256: 'c'.repeat(64),
    })
    saveNoteDraft(otherScope, {
      title: '新作用域草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '新作用域草稿' }],
      baseVersionId: oldBaseVersionId,
      candidateVersionId: versionId,
      candidateInputSha256: 'c'.repeat(64),
    })
    const api = createApi('Uploaded', alternateVersionId)
    api.receipt.mockReturnValueOnce(pendingReceipt)
    renderEditor(api, vi.fn(), alternateVersionId)
    await waitFor(() => expect(api.receipt).toHaveBeenCalledWith(versionId))

    cleanup()
    releaseReceipt!(receiptFor(
      receiptUpload(versionId, oldBaseVersionId, alternateVersionId, 'Uploaded', false),
    ))
    await new Promise((resolve) => window.setTimeout(resolve, 0))
    expect(loadNoteDraft(draftScope).status).toBe('ok')
    expect(loadNoteDraft(otherScope).status).toBe('ok')
  })
})
