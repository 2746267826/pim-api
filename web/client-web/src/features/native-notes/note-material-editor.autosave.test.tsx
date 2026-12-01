// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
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
import { resetUnsavedDraftsForTests } from '@/lib/unsaved-drafts'

const ownerId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const serverBinding = 'https://pim-a.example'
const noteId = '11111111-1111-4111-8111-111111111111'
const versionId = '22222222-2222-4222-8222-222222222222'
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

function completedUpload(body: UploadIntent, phase: 'Uploaded' | 'Conflict'): NoteMaterialUpload {
  const manifest = JSON.parse(body.material.manifestJson) as {
    files: Array<{ path: string; kind: string; sha256: string; sizeBytes: number }>
  }
  return {
    ...material.upload,
    versionId: body.material.versionId,
    noteId: body.material.noteId,
    baseVersionId: body.material.baseVersionId,
    currentVersionId: phase === 'Uploaded' ? body.material.versionId : versionId,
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

function receiptFor(upload: NoteMaterialUpload): NoteMaterialReceipt {
  const totalBytes = upload.files.reduce((total, file) => total + file.sizeBytes, 0)
  const digest = 'c'.repeat(64)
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
      }]
      : [],
    cleanup: {
      eligible: upload.phase === 'Uploaded',
      state: upload.phase === 'Uploaded' ? 'cleanable' : 'conflict-unresolved',
      retainReasons: upload.phase === 'Uploaded' ? [] : ['conflict-unresolved'],
    },
  }
}

function createApi(phase: 'Uploaded' | 'Conflict') {
  const api = {
    version: vi.fn(async () => material),
    fileBytes: vi.fn(),
    clone: vi.fn(async (_sourceVersionId: string, body: UploadIntent) => ({
      ...material.upload,
      versionId: body.material.versionId,
      noteId: body.material.noteId,
      baseVersionId: body.material.baseVersionId,
      currentVersionId: versionId,
      phase: 'Uploading',
      isCurrent: false,
      files: JSON.parse(body.material.manifestJson).files.map((file: {
        path: string
        kind: string
        sha256: string
        sizeBytes: number
      }, index: number) => ({
        ...file,
        index,
        partCount: Math.ceil(file.sizeBytes / limits.partSizeBytes),
        uploadedParts: [],
      })),
    }) as NoteMaterialUpload),
    uploadPart: vi.fn(async () => 'ok'),
    complete: vi.fn(async (id: string) => {
      const call = (api.clone.mock.calls.at(-1)?.[1] ?? null) as UploadIntent | null
      if (!call) throw new Error('missing upload intent')
      const upload = completedUpload({ material: { ...call.material, versionId: id } }, phase)
      return upload
    }),
    receipt: vi.fn(async (id: string) => {
      const call = api.clone.mock.calls.at(-1)?.[1] as UploadIntent | undefined
      return call
        ? receiptFor(completedUpload({ material: { ...call.material, versionId: id } }, phase))
        : receiptFor({ ...material.upload, versionId: id })
    }),
  }
  return api
}

function renderEditor(api: ReturnType<typeof createApi>, onSaved = vi.fn()) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
  render(
    <QueryClientProvider client={client}>
      <NoteEditorPane
        ownerId={ownerId}
        serverBinding={serverBinding}
        api={api as unknown as NativeNotesClient}
        autoSave
        autoSaveDelayMs={20}
        showVersionDetails={false}
        versionId={versionId}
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
    localStorage.setItem(draftStorageKey(), JSON.stringify({
      schemaVersion: 1,
      binding: { ownerId, serverBinding, noteId },
      title: '课堂笔记',
      blocks: [{ kind: 'markdown', id: blockId, text: '服务器正文' }],
      baseVersionId: 'old-base-version',
      updatedAt: new Date().toISOString(),
      localRevision: 1,
      localWriteId: 'resolved-conflict-draft',
    }))
    const api = createApi('Uploaded')
    renderEditor(api)
    const title = await screen.findByLabelText('笔记标题')

    await waitFor(() => expect(localStorage.getItem(draftStorageKey())).toBeNull())
    expect((title as HTMLInputElement).value).toBe('课堂笔记')
    expect(screen.queryByText('本机草稿基于旧版本，未自动载入')).toBeNull()
    expect(api.receipt).toHaveBeenCalledWith(versionId)
  })

  it('冲突回执不可清理时保留旧基线本机草稿', async () => {
    localStorage.setItem(draftStorageKey(), JSON.stringify({
      schemaVersion: 1,
      binding: { ownerId, serverBinding, noteId },
      title: '课堂笔记',
      blocks: [{ kind: 'markdown', id: blockId, text: '服务器正文' }],
      baseVersionId: 'old-base-version',
      updatedAt: new Date().toISOString(),
      localRevision: 1,
      localWriteId: 'unresolved-conflict-draft',
    }))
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
    expect(localStorage.getItem(draftStorageKey())).toContain('unresolved-conflict-draft')
  })
})
