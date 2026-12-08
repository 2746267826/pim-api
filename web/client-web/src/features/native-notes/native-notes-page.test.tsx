// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider, useLocation, useNavigate } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { navGroupsForRole } from '@/app/nav'
import { ApiError } from '@/api/client'
import { queryRetry } from '@/app/query-retry'
import { setApiBase } from '@/lib/apiBase'
import { NativeNotesPage } from './native-notes-page'
import type { NativeNoteSummary, NativeNoteUploadSource } from './api'
import { buildMaterialBundle, sha256Hex, type NoteMaterialUpload, type NoteMaterialVersion } from './material-model'
import { exportAndroidNotePackage } from './material-package'
import { readLocalNoteCache } from '@/features/search/local-note-search'
import { listNoteDrafts, noteDraftStorageKey, saveNoteDraft } from './note-draft-storage'

const nativeApi = vi.hoisted(() => ({
  limits: vi.fn(),
  notes: vi.fn(),
  directory: vi.fn(),
  folders: vi.fn(),
  createFolder: vi.fn(),
  renameFolder: vi.fn(),
  moveFolder: vi.fn(),
  moveNote: vi.fn(),
  current: vi.fn(),
  processingStatus: vi.fn(),
  asrTasks: vi.fn(),
  asrTask: vi.fn(),
  asrSegments: vi.fn(),
  versions: vi.fn(),
  uploadSources: vi.fn(),
  version: vi.fn(),
  begin: vi.fn(),
  clone: vi.fn(),
  uploadPart: vi.fn(),
  complete: vi.fn(),
  promote: vi.fn(),
  resolveConflict: vi.fn(),
  fileBytes: vi.fn(),
  downloadBundle: vi.fn(),
}))
const quickApi = vi.hoisted(() => ({
  list: vi.fn(),
  get: vi.fn(),
}))
const authState = vi.hoisted(() => ({
  userId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  role: 'admin' as 'admin' | 'user',
}))
vi.mock('./api', () => ({
  bindNativeNotesApi: () => nativeApi,
}))
vi.mock('@/features/quick-notes/api', () => ({ quickNotesApi: quickApi }))
vi.mock('@/features/auth/auth-context', () => ({
  useAuth: () => ({
    user: {
      id: authState.userId,
      username: 'synthetic',
      displayName: '合成用户',
      role: authState.role,
    },
  }),
}))

const noteId = '11111111-1111-4111-8111-111111111111'
const versionId = '22222222-2222-4222-8222-222222222222'
const conflictVersionId = '99999999-9999-4999-8999-999999999999'
const historyVersionId = '77777777-7777-4777-8777-777777777777'
const blockId = '33333333-3333-4333-8333-333333333333'
const source = {
  noteId,
  title: '课堂笔记',
  currentVersionId: versionId,
  hasConflict: false,
  createdAt: '2026-10-20T09:30:00Z',
  lastModifiedAt: '2026-10-31T12:00:00Z',
  audio: {
    recordingCount: 1,
    totalSamples: 1_040_000,
    sampleRate: 16_000,
    totalDurationMilliseconds: 65_000,
  },
  processing: {
    uploadPhase: 'Uploaded',
    uploadCreatedAt: '2026-11-01T10:00:00Z',
    state: 'Completed' as const,
    transcriptionState: 'Succeeded' as const,
    organizationState: 'Succeeded' as const,
    transcriptionUpdatedAt: '2026-11-01T10:05:00Z',
    organizationUpdatedAt: '2026-11-01T10:07:00Z',
  },
}
const inputJson = JSON.stringify({
  schemaVersion: 1,
  createdAtMillis: 1,
  id: versionId,
  note: {
    schemaVersion: 1,
    id: noteId,
    revision: 0,
    title: '课堂笔记',
    createdAtMillis: 1,
    blocks: [{ id: blockId, kind: 'markdown', text: '# 第一课\n\n保留原文。' }],
  },
  recordings: [],
})
const material: NoteMaterialVersion = {
  inputJson,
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
    limits: {
      partSizeBytes: 1024 * 1024,
      maxMetadataCharacters: 8_388_608,
      maxVersionBytes: 64 * 1024 * 1024 * 1024,
      maxUserReservedBytes: 64 * 1024 * 1024 * 1024,
      maxFiles: 100_000,
      maxPendingVersions: 10,
      maxVersionsPerUser: 1000,
      uploadExpiryHours: 1,
    },
    files: [],
  },
}
function completeMaterialUpload(id: string): NoteMaterialUpload {
  const begin = nativeApi.begin.mock.calls.at(-1)?.[0] as {
    noteId?: string
    baseVersionId?: string | null
    manifestJson?: string
  } | undefined
  const manifest = begin?.manifestJson
    ? JSON.parse(begin.manifestJson) as {
      files: Array<{ path: string; kind: string; sha256: string; sizeBytes: number }>
    }
    : { files: [] }
  const partSize = material.upload.limits.partSizeBytes
  return {
    ...material.upload,
    versionId: id,
    noteId: begin?.noteId ?? noteId,
    baseVersionId: begin?.baseVersionId ?? null,
    currentVersionId: id,
    phase: 'Uploaded',
    isCurrent: true,
    files: manifest.files.map((file, index) => {
      const partCount = Math.ceil(file.sizeBytes / partSize)
      return {
        ...file,
        index,
        partCount,
        uploadedParts: Array.from({ length: partCount }, (_, part) => part),
      }
    }),
  }
}
const conflictInput = JSON.parse(inputJson) as {
  id: string
  note: { title: string }
}
conflictInput.id = conflictVersionId
conflictInput.note.title = '冲突候选笔记'
const conflictManifest = JSON.parse(material.manifestJson) as { versionId: string }
conflictManifest.versionId = conflictVersionId
const conflictMaterial: NoteMaterialVersion = {
  ...material,
  inputJson: JSON.stringify(conflictInput),
  manifestJson: JSON.stringify(conflictManifest),
  upload: {
    ...material.upload,
    versionId: conflictVersionId,
    currentVersionId: versionId,
    isCurrent: false,
    hasConflict: true,
  },
}
const historyInput = JSON.parse(inputJson) as {
  id: string
  note: { title: string }
}
historyInput.id = historyVersionId
historyInput.note.title = '历史版本笔记'
const historyManifest = JSON.parse(material.manifestJson) as { versionId: string }
historyManifest.versionId = historyVersionId
const historyMaterial: NoteMaterialVersion = {
  ...material,
  inputJson: JSON.stringify(historyInput),
  manifestJson: JSON.stringify(historyManifest),
  upload: {
    ...material.upload,
    versionId: historyVersionId,
    currentVersionId: versionId,
    isCurrent: false,
    hasConflict: false,
  },
}

function accountUploadSource({
  versionId: sourceVersionId,
  title,
  phase,
  isCurrent = false,
  hasConflict = false,
  recordings = 0,
  totalSamples = 0,
  noteId: sourceNoteId = noteId,
  createdAt = '2026-11-01T10:00:00Z',
}: {
  versionId: string
  title: string
  phase: string
  isCurrent?: boolean
  hasConflict?: boolean
  recordings?: number
  totalSamples?: number
  noteId?: string
  createdAt?: string
}): NativeNoteUploadSource {
  return {
    noteId: sourceNoteId,
    versionId: sourceVersionId,
    title,
    createdAt,
    isCurrent,
    hasConflict,
    recordings,
    totalSamples,
    sampleRate: 16_000,
    phase,
  }
}

const photoBlockId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
const inkBlockId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'
const photoAssetId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'

async function materialWithAttachments(): Promise<{
  material: NoteMaterialVersion
  photoBytes: Uint8Array
  previewBytes: Uint8Array
}> {
  const photoBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1])
  const previewBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 2])
  const ink = { width: 320, height: 240, strokes: [] }
  const photoSha = await sha256Hex(photoBytes)
  const inkJson = JSON.stringify(ink)
  const inkSha = await sha256Hex(new TextEncoder().encode(inkJson))
  const previewSha = await sha256Hex(previewBytes)
  const input = {
    schemaVersion: 1,
    createdAtMillis: 1,
    id: versionId,
    note: {
      schemaVersion: 1,
      id: noteId,
      revision: 0,
      title: '材料笔记',
      createdAtMillis: 1,
      blocks: [
        { id: blockId, kind: 'markdown', text: '# 第一课\n\n保留原文。' },
        {
          id: photoBlockId,
          kind: 'photo',
          assetId: photoAssetId,
          mimeType: 'image/png',
          sha256: photoSha,
          placement: 'materialOnly',
        },
        { id: inkBlockId, kind: 'ink', ink },
      ],
    },
    recordings: [],
  }
  const manifest = {
    schemaVersion: 1,
    versionId,
    noteId,
    inputSha256: 'b'.repeat(64),
    revision: 0,
    files: [
      {
        path: `assets/${photoAssetId}.png`,
        kind: 'Photo',
        sha256: photoSha,
        sizeBytes: photoBytes.length,
        blockId: photoBlockId,
      },
      {
        path: `assets/${inkBlockId}-${inkSha}.png`,
        kind: 'InkPreview',
        sha256: previewSha,
        sizeBytes: previewBytes.length,
        blockId: inkBlockId,
      },
    ],
  }
  return {
    material: {
      ...material,
      inputJson: JSON.stringify(input),
      manifestJson: JSON.stringify(manifest),
      upload: material.upload,
    },
    photoBytes,
    previewBytes,
  }
}

let client: QueryClient
let testRouter: ReturnType<typeof createMemoryRouter>

function ProcessingPage() {
  const navigate = useNavigate()
  const query = new URLSearchParams(testRouter.state.location.search)
  return <div>
    <p>处理页</p>
    <p>{query.get('noteId')}</p>
    <p>{query.get('versionId')}</p>
    <p>{query.get('action')}</p>
    <button type="button" onClick={() => navigate('/native-notes')}>返回笔记库</button>
  </div>
}

function SearchPage() {
  const location = useLocation()
  return <p>搜索页 {location.pathname}{location.search}</p>
}

function page(
  initialEntry = '/native-notes',
  retry: false | number | ((failureCount: number, error: unknown) => boolean) = false,
) {
  client = new QueryClient({
    defaultOptions: {
      queries: { retry, retryDelay: 0, gcTime: 0 },
      mutations: { retry: false },
    },
  })
  testRouter = createMemoryRouter([
    {
      path: '/native-notes',
      element:
      <QueryClientProvider client={client}>
        <NativeNotesPage />
      </QueryClientProvider>,
    },
    { path: '/native-notes/processing', element: <ProcessingPage /> },
    { path: '/search', element: <SearchPage /> },
    { path: '/quick-notes', element: <p>旧记录页</p> },
  ], { initialEntries: [initialEntry] })
  return render(<RouterProvider router={testRouter} />)
}

/** 列表读请求的实际参数；`signal` 不参与比较，只核 offset / limit / sort / cursor。 */
function queryCalls() {
  return nativeApi.notes.mock.calls.map((call) => ({
    offset: call[0] as number,
    limit: call[1] as number,
    order: call[2] as string,
    cursor: (call[3] as string | null | undefined) ?? null,
  }))
}

beforeEach(() => {
  vi.resetAllMocks()
  localStorage.clear()
  sessionStorage.clear()
  authState.userId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
  authState.role = 'admin'
  Object.defineProperties(URL, {
    createObjectURL: { configurable: true, value: vi.fn(() => 'blob:synthetic-note-image') },
    revokeObjectURL: { configurable: true, value: vi.fn() },
  })
  nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [source] })
  nativeApi.directory.mockImplementation(async (
    _folderId: string | null,
    _includeDescendants: boolean,
    offset: number,
    limit: number,
    order?: string,
    cursor?: string | null,
  ) => {
    const page = await nativeApi.notes(offset, limit, order, cursor)
    return { folder: null, path: [], folders: [], ...page }
  })
  nativeApi.folders.mockResolvedValue([])
  nativeApi.createFolder.mockImplementation(async (body: {
    name: string
    parentFolderId: string | null
    folderId?: string
  }) => ({
    folderId: body.folderId ?? '55555555-5555-4555-8555-555555555555',
    parentFolderId: body.parentFolderId,
    name: body.name,
    createdAt: '2026-11-01T10:00:00Z',
    updatedAt: '2026-11-01T10:00:00Z',
  }))
  nativeApi.renameFolder.mockImplementation(async (folderId: string, body: { name: string }) => ({
    folderId,
    parentFolderId: null,
    name: body.name,
    createdAt: '2026-11-01T10:00:00Z',
    updatedAt: '2026-11-01T10:00:00Z',
  }))
  nativeApi.moveFolder.mockImplementation(async (folderId: string, parentFolderId: string | null) => ({
    folderId,
    parentFolderId,
    name: '项目',
    createdAt: '2026-11-01T10:00:00Z',
    updatedAt: '2026-11-01T10:00:00Z',
  }))
  nativeApi.moveNote.mockImplementation(async (noteId: string, folderId: string | null) => ({
    noteId,
    folderId,
    folderPath: folderId ? [{ folderId, name: '目标' }] : [],
  }))
  nativeApi.current.mockResolvedValue({ ...material, upload: material.upload })
  nativeApi.processingStatus.mockResolvedValue({ asr: { taskId: null } })
  nativeApi.asrTasks.mockResolvedValue([])
  nativeApi.asrTask.mockRejectedValue(new Error('合成测试未配置转写任务'))
  nativeApi.asrSegments.mockResolvedValue({ total: 0, offset: 0, items: [] })
  nativeApi.versions.mockResolvedValue([material.upload])
  nativeApi.uploadSources.mockResolvedValue({ total: 0, offset: 0, items: [] })
  nativeApi.version.mockImplementation(async (id: string) =>
    id === conflictVersionId ? conflictMaterial : id === historyVersionId ? historyMaterial : material)
  nativeApi.begin.mockImplementation(async (body: {
    versionId: string
    noteId: string
    baseVersionId: string | null
    manifestJson: string
  }) => {
    const manifest = JSON.parse(body.manifestJson) as {
      files: Array<{ path: string; kind: string; sha256: string; sizeBytes: number }>
    }
    return {
      ...material.upload,
      versionId: body.versionId,
      noteId: body.noteId,
      baseVersionId: body.baseVersionId,
      currentVersionId: null,
      phase: 'Uploading',
      isCurrent: false,
      files: manifest.files.map((file, index) => ({
        ...file,
        index,
        partCount: Math.ceil(file.sizeBytes / (1024 * 1024)),
        uploadedParts: [],
      })),
    } satisfies NoteMaterialUpload
  })
  nativeApi.clone.mockImplementation(async (_sourceVersionId: string, body: {
    material: { versionId: string; noteId: string; baseVersionId: string | null; manifestJson: string }
  }) => nativeApi.begin(body.material))
  nativeApi.uploadPart.mockResolvedValue('ok')
  nativeApi.complete.mockImplementation(async (id: string) => ({
    ...material.upload,
    versionId: id,
    phase: 'Uploaded',
    isCurrent: true,
  }))
  nativeApi.promote.mockImplementation(async (id: string) => ({
    ...material.upload,
    versionId: id,
    currentVersionId: id,
    isCurrent: true,
    hasConflict: false,
  }))
  nativeApi.resolveConflict.mockImplementation(async (id: string) => ({
    ...material.upload,
    versionId: id,
    currentVersionId: versionId,
    isCurrent: false,
    hasConflict: false,
  }))
  quickApi.list.mockResolvedValue({
    items: [{
      id: '44444444-4444-4444-8444-444444444444',
      contentPreview: '旧标题\n旧内容',
      status: 'inbox',
      source: 'web',
      attachmentCount: 0,
      attachments: null,
      createdAt: '2026-10-01T10:00:00Z',
      updatedAt: '2026-10-01T10:00:00Z',
      archivedAt: null,
    }],
    totalCount: 1,
    page: 1,
    pageSize: 20,
    totalPages: 1,
  })
  quickApi.get.mockResolvedValue({
    id: '44444444-4444-4444-8444-444444444444',
    contentPreview: '旧标题\n旧内容',
    contentMarkdown: '<h1>旧标题</h1><p>旧内容 <strong>保留</strong></p>',
    metadataJson: '{}',
    status: 'inbox',
    source: 'web',
    attachmentCount: 0,
    attachments: null,
    createdAt: '2026-10-01T10:00:00Z',
    updatedAt: '2026-10-01T10:00:00Z',
    archivedAt: null,
  })
})

afterEach(() => {
  cleanup()
  client?.clear()
  setApiBase('')
  vi.restoreAllMocks()
})

async function consentToStorage() {
  await userEvent.click(screen.getByLabelText('确认保存到当前服务器'))
}

async function openUploadRecords() {
  await userEvent.click(screen.getByRole('button', { name: '更多' }))
  await userEvent.click(await screen.findByRole('menuitem', { name: '上传记录' }))
}

describe('NativeNotesPage', () => {
  it('keeps notes as the sole collection entry and hides admin governance from ordinary users', () => {
    const collection = navGroupsForRole('user').find((group) => group.label === '收集')
    expect(collection?.items).toContainEqual(expect.objectContaining({ to: '/native-notes', label: '笔记' }))
    expect(collection?.items.some((item) => item.to === '/quick-notes')).toBe(false)
    const ordinaryGovernance = navGroupsForRole('user').find((group) => group.label === '治理')
    expect(ordinaryGovernance?.items.some((item) => item.to === '/data-center')).toBe(false)
    const adminGovernance = navGroupsForRole('admin').find((group) => group.label === '治理')
    expect(adminGovernance?.items).toContainEqual(expect.objectContaining({ to: '/data-center', label: '数据中心' }))
  })

  it('keeps daily note actions primary and labels offline restore as optional', async () => {
    page()
    await screen.findByText('课堂笔记')
    expect(screen.getByRole('button', { name: /新建笔记/ })).toBeTruthy()
    expect(screen.getByRole('textbox', { name: '筛选已加载笔记标题' })).toBeTruthy()
    const more = screen.getByText(/更多：旧记录与导入/).closest('details')
    expect(more?.open).toBe(false)

    await userEvent.click(screen.getByText(/更多：旧记录与导入/))
    expect(more?.open).toBe(true)
    expect(screen.getByText('旧快速记录')).toBeTruthy()
    expect(screen.getByRole('heading', { name: '从 Android 导入' })).toBeTruthy()
    expect(screen.getByText(/云端笔记会直接显示在笔记列表中，无需导入/)).toBeTruthy()
    expect(screen.getByText(/仅用于可选的 Android 文件交换或备份恢复/)).toBeTruthy()
    expect(screen.getByRole('button', { name: '选择笔记包' })).toBeTruthy()
    expect(screen.getByText(/不会自动合并、覆盖或删除旧记录/)).toBeTruthy()
  })

  it('keeps full upload records out of the default note list and opens them from More', async () => {
    page()

    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    expect(screen.queryByRole('heading', { name: '上传记录' })).toBeNull()
    expect(nativeApi.uploadSources).not.toHaveBeenCalled()
    expect(screen.queryByText('已提交')).toBeNull()

    await openUploadRecords()

    expect(await screen.findByRole('heading', { name: '上传记录' })).toBeTruthy()
    expect(nativeApi.uploadSources).toHaveBeenCalledWith(0, 50, true, expect.any(AbortSignal))
  })

  it('shows mixed uploading, uploaded, and conflict phases for the current account and server binding', async () => {
    const uploadingVersionId = '88888888-8888-4888-8888-888888888888'
    nativeApi.uploadSources.mockResolvedValue({
      total: 3,
      offset: 0,
      items: [
        accountUploadSource({
          versionId: uploadingVersionId,
          title: '进行中的上传',
          phase: 'Uploading',
          recordings: 1,
          totalSamples: 16_000,
        }),
        accountUploadSource({
          versionId,
          title: '课堂笔记',
          phase: 'Uploaded',
          isCurrent: true,
          recordings: 1,
          totalSamples: 16_000,
        }),
        accountUploadSource({
          versionId: conflictVersionId,
          title: '冲突上传',
          phase: 'Conflict',
        }),
      ],
    })
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()

    const list = await screen.findByRole('list', { name: '上传记录列表' })
    const records = within(list).getAllByRole('listitem')
    expect(records).toHaveLength(3)
    const uploading = list.querySelector(`[data-upload-record="${noteId}/${uploadingVersionId}"]`) as HTMLElement
    const uploaded = list.querySelector(`[data-upload-record="${noteId}/${versionId}"]`) as HTMLElement
    const conflict = list.querySelector(`[data-upload-record="${noteId}/${conflictVersionId}"]`) as HTMLElement
    expect(within(uploading).getByText('未完成上传')).toBeTruthy()
    expect(within(uploading).getByText('上传中')).toBeTruthy()
    expect(within(uploaded).getByText('当前版')).toBeTruthy()
    expect(within(uploaded).getByText('已提交')).toBeTruthy()
    expect(within(conflict).getByText('冲突候选')).toBeTruthy()
    expect(within(conflict).getByText('等待选择')).toBeTruthy()
    expect(within(uploading).getByText('1 段录音')).toBeTruthy()
    expect(nativeApi.uploadSources).toHaveBeenCalledWith(0, 50, true, expect.any(AbortSignal))
    expect(nativeApi.versions).not.toHaveBeenCalled()
  })

  it('pages through uploading and submitted account records without duplicates or gaps', async () => {
    const versionIdFor = (index: number) =>
      `00000000-0000-4000-8000-${index.toString(16).padStart(12, '0')}`
    const allSources = Array.from({ length: 52 }, (_, index) => {
      const number = index + 1
      return accountUploadSource({
        versionId: versionIdFor(number),
        title: `分页上传 ${number}`,
        phase: number === 1 || number === 52
          ? 'Uploading'
          : number === 51 ? 'Conflict' : 'Uploaded',
        isCurrent: number === 2,
      })
    })
    nativeApi.uploadSources.mockImplementation(async (offset: number) => {
      if (offset === 0) return { total: 52, offset, items: allSources.slice(0, 50) }
      if (offset === 50) return { total: 52, offset, items: allSources.slice(50) }
      throw new Error(`unexpected upload records offset ${offset}`)
    })
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)
    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await within(list).findByText('分页上传 52')).toBeTruthy()
    const expectedKeys = allSources.map((item) => `${item.noteId}/${item.versionId}`).sort()
    const renderedKeys = within(list)
      .getAllByRole('listitem')
      .map((item) => item.getAttribute('data-upload-record'))
      .sort()
    expect(renderedKeys).toEqual(expectedKeys)
    expect(new Set(renderedKeys).size).toBe(52)

    const firstUploading = list.querySelector(
      `[data-upload-record="${noteId}/${allSources[0].versionId}"]`,
    ) as HTMLElement
    const secondPageUploading = list.querySelector(
      `[data-upload-record="${noteId}/${allSources[51].versionId}"]`,
    ) as HTMLElement
    const secondPageConflict = list.querySelector(
      `[data-upload-record="${noteId}/${allSources[50].versionId}"]`,
    ) as HTMLElement
    expect(within(firstUploading).getByText('上传中')).toBeTruthy()
    expect(within(secondPageUploading).getByText('上传中')).toBeTruthy()
    expect(within(secondPageConflict).getByText('等待选择')).toBeTruthy()
    expect(nativeApi.uploadSources).toHaveBeenNthCalledWith(
      1, 0, 50, true, expect.any(AbortSignal))
    expect(nativeApi.uploadSources).toHaveBeenNthCalledWith(
      2, 0, 50, true, expect.any(AbortSignal))
    expect(nativeApi.uploadSources).toHaveBeenNthCalledWith(
      3, 50, 50, true, expect.any(AbortSignal))
    expect(nativeApi.uploadSources).toHaveBeenNthCalledWith(
      4, 0, 50, true, expect.any(AbortSignal))
    expect(nativeApi.uploadSources).toHaveBeenNthCalledWith(
      5, 50, 50, true, expect.any(AbortSignal))
  })

  it('updates displayed phase and current state after a successful continuation with stable keys', async () => {
    const versionIdFor = (index: number) =>
      `00000000-0000-4000-8000-${index.toString(16).padStart(12, '0')}`
    const initialSources = Array.from({ length: 52 }, (_, index) => {
      const number = index + 1
      return accountUploadSource({
        versionId: versionIdFor(number),
        title: `续页迁移 V${number}`,
        phase: number === 1 ? 'Uploading' : 'Uploaded',
        isCurrent: number === 51,
      })
    })
    let currentSources = initialSources
    nativeApi.uploadSources.mockImplementation(async (offset: number) => ({
      total: currentSources.length,
      offset,
      items: currentSources.slice(offset, offset + 50),
    }))
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)
    const firstVersionId = versionIdFor(1)
    const previousCurrentVersionId = versionIdFor(51)
    const firstVersion = list.querySelector(
      `[data-upload-record="${noteId}/${firstVersionId}"]`,
    ) as HTMLElement
    expect(within(firstVersion).getByText('未完成上传')).toBeTruthy()
    expect(within(firstVersion).getByText('上传中')).toBeTruthy()

    currentSources = initialSources.map((source, index) => index === 0
      ? { ...source, phase: 'Uploaded', isCurrent: true }
      : index === 50 ? { ...source, isCurrent: false } : source)
    expect(currentSources.map((source) => `${source.noteId}/${source.versionId}`)).toEqual(
      initialSources.map((source) => `${source.noteId}/${source.versionId}`),
    )

    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await within(list).findByText('续页迁移 V52')).toBeTruthy()
    expect(within(list).getAllByRole('listitem')).toHaveLength(52)
    const updatedFirstVersion = list.querySelector(
      `[data-upload-record="${noteId}/${firstVersionId}"]`,
    ) as HTMLElement
    const previousCurrentVersion = list.querySelector(
      `[data-upload-record="${noteId}/${previousCurrentVersionId}"]`,
    ) as HTMLElement
    expect(within(updatedFirstVersion).getByText('当前版')).toBeTruthy()
    expect(within(updatedFirstVersion).getByText('已提交')).toBeTruthy()
    expect(within(updatedFirstVersion).queryByText('未完成上传')).toBeNull()
    expect(within(updatedFirstVersion).queryByText('上传中')).toBeNull()
    expect(within(previousCurrentVersion).getByText('历史版')).toBeTruthy()
    expect(within(previousCurrentVersion).getByText('已提交')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '加载更多上传记录' })).toBeNull()
    expect(within(list).getAllByRole('listitem').map((item) => item.getAttribute('data-upload-record')))
      .toEqual(currentSources.map((source) => `${source.noteId}/${source.versionId}`))
    expect(nativeApi.uploadSources.mock.calls.map((call) => call[0]))
      .toEqual([0, 0, 50, 0, 50])
  })

  it('re-reads an already displayed prefix that contains multiple current versions for one note', async () => {
    const firstVersion = accountUploadSource({
      versionId: '00000000-0000-4000-8000-000000000001',
      title: '前缀当前 A',
      phase: 'Uploaded',
      isCurrent: true,
    })
    const secondVersion = accountUploadSource({
      versionId: '00000000-0000-4000-8000-000000000002',
      title: '前缀当前 B',
      phase: 'Uploaded',
      isCurrent: true,
    })
    nativeApi.uploadSources
      .mockResolvedValueOnce({ total: 2, offset: 0, items: [firstVersion, secondVersion] })
      .mockResolvedValueOnce({
        total: 2,
        offset: 0,
        items: [
          { ...firstVersion, isCurrent: false },
          { ...secondVersion, isCurrent: true },
        ],
      })
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()

    const list = await screen.findByRole('list', { name: '上传记录列表' })
    const firstRow = list.querySelector(`[data-upload-record="${noteId}/${firstVersion.versionId}"]`) as HTMLElement
    const secondRow = list.querySelector(`[data-upload-record="${noteId}/${secondVersion.versionId}"]`) as HTMLElement
    expect(within(firstRow).getByText('历史版')).toBeTruthy()
    expect(within(secondRow).getByText('当前版')).toBeTruthy()
    expect(within(list).getAllByText('当前版')).toHaveLength(1)
    expect(screen.queryByRole('button', { name: '加载更多上传记录' })).toBeNull()
    expect(screen.queryByRole('button', { name: '重新读取上传记录' })).toBeNull()
    expect(nativeApi.uploadSources.mock.calls.map((call) => call[0])).toEqual([0, 0])
  })

  it('rebuilds interleaved cross-page current states and preserves continuation and end-of-list controls', async () => {
    const versionIdFor = (index: number) =>
      `00000000-0000-4000-8000-${index.toString(16).padStart(12, '0')}`
    const initialSources = Array.from({ length: 102 }, (_, index) => accountUploadSource({
      versionId: versionIdFor(index + 1),
      title: `交错上传 V${index + 1}`,
      phase: 'Uploaded',
    }))
    const currentByCall = [0, 0, 50, 0, 50, 50, 50, 50, 50, 50, 50]
    let callCount = 0
    nativeApi.uploadSources.mockImplementation(async (offset: number) => {
      const currentIndex = currentByCall[callCount] ?? 50
      callCount += 1
      const currentSources = initialSources.map((source, index) => ({
        ...source,
        isCurrent: index === currentIndex,
      }))
      return {
        total: currentSources.length,
        offset,
        items: currentSources.slice(offset, offset + 50),
      }
    })
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)
    expect(screen.getByRole('button', { name: '加载更多上传记录' })).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await within(list).findByText('交错上传 V100')).toBeTruthy()
    expect(within(list).getAllByRole('listitem')).toHaveLength(100)
    expect(within(list).getAllByText('当前版')).toHaveLength(1)
    const firstVersion = list.querySelector(`[data-upload-record="${noteId}/${versionIdFor(1)}"]`) as HTMLElement
    const secondPageCurrent = list.querySelector(`[data-upload-record="${noteId}/${versionIdFor(51)}"]`) as HTMLElement
    expect(within(firstVersion).getByText('历史版')).toBeTruthy()
    expect(within(secondPageCurrent).getByText('当前版')).toBeTruthy()
    expect(screen.getByRole('button', { name: '加载更多上传记录' })).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await within(list).findByText('交错上传 V102')).toBeTruthy()
    expect(within(list).getAllByRole('listitem')).toHaveLength(102)
    expect(within(list).getAllByText('当前版')).toHaveLength(1)
    expect(screen.queryByRole('button', { name: '加载更多上传记录' })).toBeNull()
    expect(screen.queryByRole('button', { name: '重新读取上传记录' })).toBeNull()
    const offsets = nativeApi.uploadSources.mock.calls.map((call) => call[0])
    expect(offsets).toEqual([0, 0, 50, 0, 50, 50, 0, 50, 50, 0, 50, 0, 50, 100, 0, 50, 100])
    expect(offsets.filter((offset) => offset === 50).length).toBeGreaterThanOrEqual(6)
    expect(offsets).toContain(100)
  })

  it('rebuilds a shifted continuation with duplicate boundary keys before reaching the end', async () => {
    const sources = Array.from({ length: 52 }, (_, index) => accountUploadSource({
      versionId: `00000000-0000-4000-8000-${(index + 1).toString(16).padStart(12, '0')}`,
      title: `边界漂移上传 V${index + 1}`,
      phase: 'Uploaded',
    }))
    let callCount = 0
    nativeApi.uploadSources.mockImplementation(async (offset: number) => {
      const callIndex = callCount
      callCount += 1
      const items = callIndex < 5 && offset === 50
        ? sources.slice(49, 51)
        : sources.slice(offset, offset + 50)
      return { total: sources.length, offset, items }
    })
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)
    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await within(list).findByText('边界漂移上传 V52')).toBeTruthy()
    const renderedKeys = within(list)
      .getAllByRole('listitem')
      .map((item) => item.getAttribute('data-upload-record'))
    expect(renderedKeys).toHaveLength(52)
    expect(new Set(renderedKeys).size).toBe(52)
    expect(screen.queryByRole('button', { name: '加载更多上传记录' })).toBeNull()
    expect(screen.queryByRole('button', { name: '重新读取上传记录' })).toBeNull()
    expect(nativeApi.uploadSources.mock.calls.map((call) => call[0]))
      .toEqual([0, 0, 50, 0, 50, 50, 0, 50])
  })

  it('hides unconfirmed duplicate current markers and offers a full reread when interleaving never settles', async () => {
    const sources = Array.from({ length: 52 }, (_, index) => accountUploadSource({
      versionId: `00000000-0000-4000-8000-${(index + 1).toString(16).padStart(12, '0')}`,
      title: `未收敛上传 V${index + 1}`,
      phase: 'Uploaded',
    }))
    nativeApi.uploadSources.mockImplementation(async (offset: number) => {
      const currentIndex = offset === 0 ? 0 : 50
      const currentSources = sources.map((source, index) => ({
        ...source,
        isCurrent: index === currentIndex,
      }))
      return {
        total: currentSources.length,
        offset,
        items: currentSources.slice(offset, offset + 50),
      }
    })
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getByText('未收敛上传 V1')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await screen.findByText('上传记录分页尚未稳定')).toBeTruthy()
    expect(within(list).getByText('未收敛上传 V1')).toBeTruthy()
    expect(within(list).getByText('当前状态待核对')).toBeTruthy()
    expect(within(list).queryByText('当前版')).toBeNull()
    const firstRow = list.querySelector(`[data-upload-record="${noteId}/${sources[0].versionId}"]`) as HTMLElement
    expect(within(firstRow).queryByText('历史版')).toBeNull()
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)
    expect(screen.getByRole('button', { name: '重新读取上传记录' })).toBeTruthy()
    expect(screen.queryByRole('button', { name: '加载更多上传记录' })).toBeNull()
  })

  it('hides a candidate current marker when confirmation stays on another page state', async () => {
    const sources = Array.from({ length: 52 }, (_, index) => accountUploadSource({
      versionId: `00000000-0000-4000-8000-${(index + 1).toString(16).padStart(12, '0')}`,
      title: `未确认候选 V${index + 1}`,
      phase: 'Uploaded',
    }))
    const currentByCall = [0, 0, 50, 0, 0, 50, 0, 0, 50, 0, 0]
    let callCount = 0
    nativeApi.uploadSources.mockImplementation(async (offset: number) => {
      const currentIndex = currentByCall[callCount] ?? 0
      callCount += 1
      const currentSources = sources.map((source, index) => ({
        ...source,
        isCurrent: index === currentIndex,
      }))
      return {
        total: currentSources.length,
        offset,
        items: currentSources.slice(offset, offset + 50),
      }
    })
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await screen.findByText('上传记录分页尚未稳定')).toBeTruthy()
    const firstVersion = list.querySelector(`[data-upload-record="${noteId}/${sources[0].versionId}"]`) as HTMLElement
    expect(within(firstVersion).getByText('当前状态待核对')).toBeTruthy()
    expect(within(firstVersion).queryByText('当前版')).toBeNull()
    expect(within(firstVersion).queryByText('历史版')).toBeNull()
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)
    expect(screen.getByRole('button', { name: '重新读取上传记录' })).toBeTruthy()
    expect(screen.queryByRole('button', { name: '加载更多上传记录' })).toBeNull()
    expect(nativeApi.uploadSources.mock.calls.map((call) => call[0]))
      .toEqual([0, 0, 50, 0, 50, 50, 0, 50, 50, 0, 50])
  })

  it('rebuilds a consistent account upload snapshot when records change between pages', async () => {
    const versionIdFor = (index: number) =>
      `00000000-0000-4000-8000-${index.toString(16).padStart(12, '0')}`
    const initialSources = Array.from({ length: 52 }, (_, index) => {
      const number = index + 1
      return accountUploadSource({
        versionId: versionIdFor(number),
        title: `分页上传 ${number}`,
        phase: number === 1 || number === 52
          ? 'Uploading'
          : number === 51 ? 'Conflict' : 'Uploaded',
        isCurrent: number === 2,
      })
    })
    let currentSources = initialSources
    nativeApi.uploadSources.mockImplementation(async (offset: number) => ({
      total: currentSources.length,
      offset,
      items: currentSources.slice(offset, offset + 50),
    }))
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)
    expect(within(list).getByText('分页上传 1')).toBeTruthy()

    // 首页读取后顶部新增一条，同时让旧第一条过期：总数仍为 52，只有 keys 会变化。
    const added = accountUploadSource({
      versionId: versionIdFor(99),
      title: '页间新增上传',
      phase: 'Uploading',
      createdAt: '2026-11-02T10:00:00Z',
    })
    currentSources = [added, ...currentSources.slice(1)]

    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await within(list).findByText('页间新增上传')).toBeTruthy()
    expect(within(list).queryByText('分页上传 1')).toBeNull()
    const expectedKeys = currentSources.map((item) => `${item.noteId}/${item.versionId}`).sort()
    const renderedKeys = within(list)
      .getAllByRole('listitem')
      .map((item) => item.getAttribute('data-upload-record'))
      .sort()
    expect(renderedKeys).toEqual(expectedKeys)
    expect(new Set(renderedKeys).size).toBe(52)
    expect(within(list).getAllByRole('listitem')).toHaveLength(52)
    expect(screen.queryByRole('button', { name: '加载更多上传记录' })).toBeNull()
    expect(nativeApi.uploadSources.mock.calls.map((call) => call[0]))
      .toEqual([0, 0, 50, 0, 50])
  })

  it('rebuilds from the post-continuation snapshot when a record expires before the offset page loads', async () => {
    const versionIdFor = (index: number) =>
      `00000000-0000-4000-8000-${index.toString(16).padStart(12, '0')}`
    const initialSources = Array.from({ length: 52 }, (_, index) => {
      const number = index + 1
      return accountUploadSource({
        versionId: versionIdFor(number),
        title: `窗口上传 ${number}`,
        phase: number === 1 || number === 52
          ? 'Uploading'
          : number === 51 ? 'Conflict' : 'Uploaded',
        isCurrent: number === 2,
      })
    })
    let expired = false
    nativeApi.uploadSources.mockImplementation(async (offset: number) => {
      // 续页前的首页校验仍看到 V1；真正读取 offset=50 前 V1 过期，
      // 后端对剩余 V2…V52 执行 Skip(50)，只返回 V52 / total=51。
      if (offset === 50 && !expired) expired = true
      const currentSources = expired ? initialSources.slice(1) : initialSources
      return {
        total: currentSources.length,
        offset,
        items: currentSources.slice(offset, offset + 50),
      }
    })
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)
    expect(within(list).getByText('窗口上传 1')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await within(list).findByText('窗口上传 52')).toBeTruthy()
    const renderedKeys = within(list)
      .getAllByRole('listitem')
      .map((item) => item.getAttribute('data-upload-record'))
    const expectedKeys = initialSources.slice(1)
      .map((item) => `${item.noteId}/${item.versionId}`)
    expect(renderedKeys).toEqual(expectedKeys)
    expect(renderedKeys).toHaveLength(51)
    expect(new Set(renderedKeys).size).toBe(51)
    expect(renderedKeys).not.toContain(`${noteId}/${initialSources[0].versionId}`)
    expect(renderedKeys).toContain(`${noteId}/${initialSources[50].versionId}`)
    expect(renderedKeys).toContain(`${noteId}/${initialSources[51].versionId}`)
    expect(screen.queryByRole('button', { name: '加载更多上传记录' })).toBeNull()
    expect(nativeApi.uploadSources.mock.calls.map((call) => call[0]))
      .toEqual([0, 0, 50, 0, 50, 50, 0, 50])
  })

  it('rebuilds three-page history when an earlier page changes without changing the first page or total', async () => {
    const versionIdFor = (index: number) =>
      `00000000-0000-4000-8000-${index.toString(16).padStart(12, '0')}`
    const initialSources = Array.from({ length: 102 }, (_, index) => {
      const number = index + 1
      return accountUploadSource({
        versionId: versionIdFor(number),
        title: `三页上传 V${number}`,
        phase: number === 1 || number === 75 ? 'Uploading' : 'Uploaded',
        isCurrent: number === 1,
      })
    })
    const expiredVersion = initialSources[74]
    const restoredNoteId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    let currentSources = initialSources
    nativeApi.uploadSources.mockImplementation(async (offset: number) => ({
      total: currentSources.length,
      offset,
      items: currentSources.slice(offset, offset + 50),
    }))
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)
    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))
    expect(await within(list).findByText('三页上传 V100')).toBeTruthy()
    expect(within(list).getAllByRole('listitem')).toHaveLength(100)

    const restored = accountUploadSource({
      noteId: restoredNoteId,
      versionId: versionIdFor(103),
      title: '恢复的旧版本 R',
      phase: 'Uploaded',
      createdAt: '2026-10-01T10:00:00Z',
    })
    currentSources = [...initialSources.filter((source) => source !== expiredVersion), restored]
    expect(currentSources).toHaveLength(102)

    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await within(list).findByText('恢复的旧版本 R')).toBeTruthy()
    const renderedKeys = within(list)
      .getAllByRole('listitem')
      .map((item) => item.getAttribute('data-upload-record'))
    const expectedKeys = currentSources.map((item) => `${item.noteId}/${item.versionId}`)
    expect(renderedKeys).toEqual(expectedKeys)
    expect(renderedKeys).toHaveLength(102)
    expect(renderedKeys).toContain(`${noteId}/${versionIdFor(101)}`)
    expect(renderedKeys).toContain(`${restoredNoteId}/${versionIdFor(103)}`)
    expect(renderedKeys).not.toContain(`${noteId}/${expiredVersion.versionId}`)
    expect(screen.queryByRole('button', { name: '加载更多上传记录' })).toBeNull()
    expect(nativeApi.uploadSources.mock.calls.map((call) => call[0]))
      .toEqual([0, 0, 50, 0, 50, 0, 50, 50, 0, 50, 100, 0, 50, 100])
  })

  it('keeps an explicit retry entry when paging cannot settle on a consistent snapshot', async () => {
    const generation = (round: number) => Array.from({ length: 52 }, (_, index) => {
      const number = index + 1
      return accountUploadSource({
        versionId: `0000000${round}-0000-4000-8000-${number.toString(16).padStart(12, '0')}`,
        title: `第${round}代上传 ${number}`,
        phase: 'Uploaded',
        isCurrent: number === 1,
      })
    })
    const generations = [0, 1, 2, 3, 4].map(generation)
    let callCount = 0
    nativeApi.uploadSources.mockImplementation(async (offset: number) => {
      callCount += 1
      const round = callCount <= 11
        ? [0, 0, 0, 1, 1, 2, 3, 3, 3, 4, 4][callCount - 1]
        : 4
      const sources = generations[round]
      return { total: sources.length, offset, items: sources.slice(offset, offset + 50) }
    })
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)

    await userEvent.click(screen.getByRole('button', { name: '加载更多上传记录' }))

    expect(await screen.findByText('上传记录分页尚未稳定')).toBeTruthy()
    expect(screen.getByRole('button', { name: '重新读取上传记录' })).toBeTruthy()
    expect(screen.queryByRole('button', { name: '加载更多上传记录' })).toBeNull()
    expect(within(list).getAllByRole('listitem')).toHaveLength(50)
    expect(within(list).getByText('第4代上传 1')).toBeTruthy()
    expect(nativeApi.uploadSources.mock.calls.map((call) => call[0]))
      .toEqual([0, 0, 50, 0, 50, 50, 0, 50, 50, 0, 50])

    await userEvent.click(screen.getByRole('button', { name: '重新读取上传记录' }))

    expect(await within(list).findByText('第4代上传 52')).toBeTruthy()
    await waitFor(() => expect(screen.queryByText('上传记录分页尚未稳定')).toBeNull())
    expect(within(list).getAllByRole('listitem')).toHaveLength(52)
    expect(within(list).getByText('第4代上传 1')).toBeTruthy()
    expect(within(list).getByText('第4代上传 52')).toBeTruthy()
  })

  it('keeps account upload records scoped to the current account and server binding', async () => {
    const accountAVersionId = 'a0000000-0000-4000-8000-000000000001'
    const accountBVersionId = 'b0000000-0000-4000-8000-000000000002'
    const serverBVersionId = 'c0000000-0000-4000-8000-000000000003'
    nativeApi.uploadSources
      .mockResolvedValueOnce({
        total: 1,
        offset: 0,
        items: [accountUploadSource({
          versionId: accountAVersionId,
          title: '账号甲记录',
          phase: 'Uploaded',
          isCurrent: true,
        })],
      })
      .mockResolvedValueOnce({
        total: 1,
        offset: 0,
        items: [accountUploadSource({
          versionId: accountBVersionId,
          title: '账号乙记录',
          phase: 'Uploading',
        })],
      })
      .mockResolvedValueOnce({
        total: 1,
        offset: 0,
        items: [accountUploadSource({
          versionId: serverBVersionId,
          title: '服务器乙记录',
          phase: 'Uploaded',
          isCurrent: true,
        })],
      })
    const view = page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()
    expect(await screen.findByText('账号甲记录')).toBeTruthy()
    expect(screen.queryByText('账号乙记录')).toBeNull()

    authState.userId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    const nextRouter = createMemoryRouter([{
      path: '/native-notes',
      element: <QueryClientProvider client={client}><NativeNotesPage /></QueryClientProvider>,
    }], { initialEntries: ['/native-notes'] })
    testRouter = nextRouter
    view.rerender(<RouterProvider key={authState.userId} router={nextRouter} />)
    await waitFor(() => expect(screen.queryByRole('heading', { name: '上传记录' })).toBeNull())
    await screen.findByText('课堂笔记')
    await openUploadRecords()
    expect(await screen.findByText('账号乙记录')).toBeTruthy()
    expect(within(await screen.findByRole('list', { name: '上传记录列表' })).getByText('上传中')).toBeTruthy()
    expect(screen.queryByText('账号甲记录')).toBeNull()

    setApiBase('https://other-server.synthetic.invalid')
    await waitFor(() => expect(screen.queryByRole('heading', { name: '上传记录' })).toBeNull())
    await screen.findByText('课堂笔记')
    await openUploadRecords()
    expect(await screen.findByText('服务器乙记录')).toBeTruthy()
    expect(screen.queryByText('账号乙记录')).toBeNull()
    expect(nativeApi.uploadSources).toHaveBeenCalledTimes(3)
  })

  it('opens only the related upload versions from an abnormal note status', async () => {
    const abnormalNoteId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    const abnormalVersionId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'
    const abnormalSource: NativeNoteSummary = {
      ...source,
      noteId: abnormalNoteId,
      title: '异常笔记',
      currentVersionId: abnormalVersionId,
      processing: {
        ...source.processing,
        state: 'NeedsAttention',
        transcriptionState: 'NeedsAttention',
      },
    }
    const abnormalUpload: NoteMaterialUpload = {
      ...material.upload,
      noteId: abnormalNoteId,
      versionId: abnormalVersionId,
      currentVersionId: abnormalVersionId,
      isCurrent: true,
    }
    const conflictUpload: NoteMaterialUpload = {
      ...abnormalUpload,
      versionId: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
      isCurrent: false,
      hasConflict: true,
      phase: 'Conflict',
    }
    nativeApi.notes.mockResolvedValue({ total: 2, offset: 0, items: [source, abnormalSource] })
    nativeApi.versions.mockResolvedValue([abnormalUpload, conflictUpload])
    page()

    await screen.findByText('异常笔记')
    const card = document.querySelector(`[data-note-id="${abnormalNoteId}"]`) as HTMLElement
    await userEvent.click(within(card).getByRole('button', { name: /展开 异常笔记/ }))
    expect(within(card).getByText('处理异常')).toBeTruthy()
    await userEvent.click(within(card).getByRole('button', { name: '查看本篇上传记录' }))

    expect(await screen.findByRole('heading', { name: '上传记录' })).toBeTruthy()
    expect(screen.getByText('仅显示《异常笔记》关联的上传版本；不会混入其他笔记、账号或服务器绑定。')).toBeTruthy()
    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getAllByRole('listitem')).toHaveLength(2)
    expect(within(list).getByText('当前版')).toBeTruthy()
    expect(within(list).getByText('冲突候选')).toBeTruthy()
    expect(within(list).queryByText('课堂笔记')).toBeNull()
    expect(nativeApi.versions).toHaveBeenCalledWith(abnormalNoteId, expect.any(AbortSignal))
    expect(nativeApi.uploadSources).not.toHaveBeenCalled()
  })

  it('keeps the first read failure and retry entry reviewable after a successful retry', async () => {
    nativeApi.uploadSources
      .mockRejectedValueOnce(new ApiError(
        '上传记录首次读取失败：服务器暂不可用',
        50301,
        503,
        null,
        null,
        'corr-e02-upload-records',
      ))
      .mockResolvedValueOnce({
        total: 1,
        offset: 0,
        items: [{
          noteId,
          versionId,
          title: '课堂笔记',
          createdAt: '2026-11-01T10:00:00Z',
          isCurrent: true,
          hasConflict: false,
          recordings: 1,
          totalSamples: 16_000,
          sampleRate: 16_000,
          phase: 'Uploaded',
        }],
      })
    page()

    await screen.findByText('课堂笔记')
    await openUploadRecords()

    expect(await screen.findByText('上传记录读取失败')).toBeTruthy()
    expect(screen.getByText(/上传记录首次读取失败：服务器暂不可用/)).toBeTruthy()
    expect(screen.getAllByText(/HTTP 503 · 错误码 50301 · 关联编号 corr-e02-upload-records/).length)
      .toBeGreaterThan(0)
    await userEvent.click(screen.getByRole('button', { name: '重试读取' }))

    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getByText('课堂笔记')).toBeTruthy()
    expect(screen.queryByText('上传记录读取失败')).toBeNull()
    const retained = screen.getByText('上次读取失败（已恢复，仍可回看）').closest('details')
    expect(retained?.open).toBe(false)
    expect(retained?.textContent).toContain('上传记录首次读取失败：服务器暂不可用')
    expect(retained?.textContent).toContain('HTTP 503 · 错误码 50301 · 关联编号 corr-e02-upload-records')
    expect(nativeApi.uploadSources).toHaveBeenCalledTimes(2)
  })

  it('keeps the first failure reviewable when the initial automatic retry succeeds', async () => {
    nativeApi.uploadSources
      .mockRejectedValueOnce(new ApiError(
        '上传记录首次读取失败 A：服务器暂不可用',
        50301,
        503,
        null,
        null,
        'corr-e02-first-auto-success',
      ))
      .mockResolvedValueOnce({
        total: 1,
        offset: 0,
        items: [accountUploadSource({
          versionId,
          title: '课堂笔记',
          phase: 'Uploaded',
          isCurrent: true,
        })],
      })
    page('/native-notes', queryRetry)

    await screen.findByText('课堂笔记')
    await openUploadRecords()

    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getByText('课堂笔记')).toBeTruthy()
    expect(nativeApi.uploadSources).toHaveBeenCalledTimes(2)
    const retained = screen.getByText('上次读取失败（已恢复，仍可回看）').closest('details')
    expect(retained).toBeTruthy()
    await userEvent.click(screen.getByText('上次读取失败（已恢复，仍可回看）'))
    expect(retained?.open).toBe(true)
    expect(retained?.textContent).toContain('上传记录首次读取失败 A：服务器暂不可用')
    expect(retained?.textContent).toContain(
      'HTTP 503 · 错误码 50301 · 关联编号 corr-e02-first-auto-success',
    )
  })

  it('keeps the first and latest read failures reviewable when tab return auto-refetches successfully', async () => {
    nativeApi.uploadSources
      .mockRejectedValueOnce(new ApiError(
        '上传记录首次读取失败：503 暂不可用',
        50301,
        503,
        null,
        null,
        'corr-e02-auto-first',
      ))
      .mockRejectedValueOnce(new ApiError(
        '上传记录自动重试失败：503 仍不可用',
        50301,
        503,
        null,
        null,
        'corr-e02-auto-retry',
      ))
      .mockRejectedValueOnce(new ApiError(
        '上传记录末次读取失败：503 重试耗尽',
        50301,
        503,
        null,
        null,
        'corr-e02-auto-latest',
      ))
      .mockResolvedValueOnce({
        total: 1,
        offset: 0,
        items: [{
          noteId,
          versionId,
          title: '课堂笔记',
          createdAt: '2026-11-01T10:00:00Z',
          isCurrent: true,
          hasConflict: false,
          recordings: 1,
          totalSamples: 16_000,
          sampleRate: 16_000,
          phase: 'Uploaded',
        }],
      })
    page('/native-notes', queryRetry)

    await screen.findByText('课堂笔记')
    await openUploadRecords()

    expect(await screen.findByText('上传记录读取失败')).toBeTruthy()
    expect(await screen.findByText(/上传记录末次读取失败：503 重试耗尽/)).toBeTruthy()
    expect(screen.getAllByText(/HTTP 503 · 错误码 50301 · 关联编号 corr-e02-auto-latest/).length)
      .toBeGreaterThan(0)
    const firstFailure = screen.getByText('首次读取失败（自动重试前，仍可回看）').closest('details')
    expect(firstFailure?.textContent).toContain('上传记录首次读取失败：503 暂不可用')
    expect(firstFailure?.textContent).toContain('关联编号 corr-e02-auto-first')
    expect(nativeApi.uploadSources).toHaveBeenCalledTimes(3)

    fireEvent(window, new Event('visibilitychange'))

    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getByText('课堂笔记')).toBeTruthy()
    expect(nativeApi.uploadSources).toHaveBeenCalledTimes(4)
    expect(screen.queryByText('上传记录读取失败')).toBeNull()
    const retained = screen.getByText('上次读取失败（已恢复，仍可回看）').closest('details')
    expect(retained?.textContent).toContain('上传记录首次读取失败：503 暂不可用')
    expect(retained?.textContent).toContain('关联编号 corr-e02-auto-first')
    expect(retained?.textContent).toContain('上传记录末次读取失败：503 重试耗尽')
    expect(retained?.textContent).toContain('HTTP 503 · 错误码 50301 · 关联编号 corr-e02-auto-latest')
  })

  it('shows the exhausted last retry failure and keeps the first failure after manual recovery', async () => {
    nativeApi.uploadSources
      .mockRejectedValueOnce(new ApiError(
        '上传记录首次读取失败：503 暂不可用',
        50301,
        503,
        null,
        null,
        'corr-e02-manual-first',
      ))
      .mockRejectedValueOnce(new ApiError(
        '上传记录自动重试失败：503 仍不可用',
        50301,
        503,
        null,
        null,
        'corr-e02-manual-retry',
      ))
      .mockRejectedValueOnce(new ApiError(
        '上传记录末次读取失败：503 重试耗尽',
        50301,
        503,
        null,
        null,
        'corr-e02-manual-latest',
      ))
      .mockResolvedValueOnce({
        total: 1,
        offset: 0,
        items: [{
          noteId,
          versionId,
          title: '课堂笔记',
          createdAt: '2026-11-01T10:00:00Z',
          isCurrent: true,
          hasConflict: false,
          recordings: 1,
          totalSamples: 16_000,
          sampleRate: 16_000,
          phase: 'Uploaded',
        }],
      })
    page('/native-notes', queryRetry)

    await screen.findByText('课堂笔记')
    await openUploadRecords()

    expect(await screen.findByText('上传记录读取失败')).toBeTruthy()
    expect(await screen.findByText(/上传记录末次读取失败：503 重试耗尽/)).toBeTruthy()
    expect(screen.getAllByText(/HTTP 503 · 错误码 50301 · 关联编号 corr-e02-manual-latest/).length)
      .toBeGreaterThan(0)
    const firstFailure = screen.getByText('首次读取失败（自动重试前，仍可回看）').closest('details')
    expect(firstFailure?.textContent).toContain('上传记录首次读取失败：503 暂不可用')
    expect(firstFailure?.textContent).toContain('关联编号 corr-e02-manual-first')
    expect(nativeApi.uploadSources).toHaveBeenCalledTimes(3)

    await userEvent.click(screen.getByRole('button', { name: '重试读取' }))

    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getByText('课堂笔记')).toBeTruthy()
    expect(screen.queryByText('上传记录读取失败')).toBeNull()
    const retained = screen.getByText('上次读取失败（已恢复，仍可回看）').closest('details')
    expect(retained?.textContent).toContain('最近一次失败')
    expect(retained?.textContent).toContain('上传记录末次读取失败：503 重试耗尽')
    expect(retained?.textContent).toContain('HTTP 503 · 错误码 50301 · 关联编号 corr-e02-manual-latest')
    expect(retained?.textContent).toContain('首次失败')
    expect(retained?.textContent).toContain('上传记录首次读取失败：503 暂不可用')
    expect(retained?.textContent).toContain('关联编号 corr-e02-manual-first')
    expect(nativeApi.uploadSources).toHaveBeenCalledTimes(4)
  })

  it('keeps the displayed terminal failure when a recovery batch absorbs a transient failure', async () => {
    nativeApi.uploadSources
      .mockRejectedValueOnce(new ApiError(
        '上传记录首次读取失败 A：503 暂不可用',
        50301,
        503,
        null,
        null,
        'corr-e02-batch-a',
      ))
      .mockRejectedValueOnce(new ApiError(
        '上传记录自动重试失败 B：503 仍不可用',
        50301,
        503,
        null,
        null,
        'corr-e02-batch-b',
      ))
      .mockRejectedValueOnce(new ApiError(
        '上传记录末次读取失败 C：503 重试耗尽',
        50301,
        503,
        null,
        null,
        'corr-e02-batch-c',
      ))
      .mockRejectedValueOnce(new ApiError(
        '上传记录恢复批次临时失败 D：503 可重试',
        50301,
        503,
        null,
        null,
        'corr-e02-batch-d',
      ))
      .mockResolvedValueOnce({
        total: 1,
        offset: 0,
        items: [accountUploadSource({
          versionId,
          title: '课堂笔记',
          phase: 'Uploaded',
          isCurrent: true,
          recordings: 1,
          totalSamples: 16_000,
        })],
      })
    page('/native-notes', queryRetry)

    await screen.findByText('课堂笔记')
    await openUploadRecords()

    expect(await screen.findByText('上传记录读取失败')).toBeTruthy()
    expect(await screen.findByText(/上传记录末次读取失败 C：503 重试耗尽/)).toBeTruthy()
    expect(screen.getAllByText(/HTTP 503 · 错误码 50301 · 关联编号 corr-e02-batch-c/).length)
      .toBeGreaterThan(0)
    const firstFailure = screen.getByText('首次读取失败（自动重试前，仍可回看）').closest('details')
    expect(firstFailure?.textContent).toContain('上传记录首次读取失败 A：503 暂不可用')
    expect(firstFailure?.textContent).toContain('关联编号 corr-e02-batch-a')
    expect(nativeApi.uploadSources).toHaveBeenCalledTimes(3)

    await userEvent.click(screen.getByRole('button', { name: '重试读取' }))

    const list = await screen.findByRole('list', { name: '上传记录列表' })
    expect(within(list).getByText('课堂笔记')).toBeTruthy()
    expect(nativeApi.uploadSources).toHaveBeenCalledTimes(5)
    const retained = screen.getByText('上次读取失败（已恢复，仍可回看）').closest('details')
    expect(retained?.textContent).toContain('最近一次失败')
    expect(retained?.textContent).toContain('上传记录末次读取失败 C：503 重试耗尽')
    expect(retained?.textContent).toContain('HTTP 503 · 错误码 50301 · 关联编号 corr-e02-batch-c')
    expect(retained?.textContent).toContain('首次失败')
    expect(retained?.textContent).toContain('上传记录首次读取失败 A：503 暂不可用')
    expect(retained?.textContent).toContain('关联编号 corr-e02-batch-a')
    expect(retained?.textContent).not.toContain('恢复批次临时失败 D')
    expect(retained?.textContent).not.toContain('corr-e02-batch-d')
  })

  it('hands the loaded-title filter to server full-text search with note scope', async () => {
    page()
    await screen.findByText('课堂笔记')
    await userEvent.type(screen.getByLabelText('筛选已加载笔记标题'), '梯度')
    await userEvent.click(screen.getByRole('button', { name: '全文搜索' }))

    await waitFor(() => expect(testRouter.state.location.pathname).toBe('/search'))
    expect(testRouter.state.location.search).toBe('?scope=note&q=%E6%A2%AF%E5%BA%A6')
    expect(await screen.findByText(/搜索页/)).toBeTruthy()
  })

  it('locates a server-declared body block and keeps the return search conditions', async () => {
    page(`/native-notes?note=${noteId}&q=%E4%BF%9D%E7%95%99&field=body&index=1&scope=note&match=any&sort=recent_created`)

    expect(await screen.findByText(/全文搜索命中：正文 · 第 1 块/)).toBeTruthy()
    const block = screen.getByLabelText('正文块 1') as HTMLTextAreaElement
    await waitFor(() => expect(document.activeElement).toBe(block))
    expect(block.selectionStart).toBe(block.value.indexOf('保留'))
    // 定位成功后页面必须给出最终状态，而不是一直停在「正在核对命中位置…」。
    expect(await screen.findByText(/已定位到命中位置/)).toBeTruthy()
    expect(screen.getByRole('status', { name: '全文搜索定位' })
      .getAttribute('data-search-target-status')).toBe('found')
    const marked = document.querySelectorAll('[data-search-highlight="excerpt"] mark')
    expect(marked.length).toBeGreaterThan(0)
    expect([...marked].map((node) => node.textContent)).toContain('保留')
    expect(screen.getByRole('link', { name: '返回搜索结果' }).getAttribute('href'))
      .toBe('/search?q=%E4%BF%9D%E7%95%99&scope=note&match=any&sort=recent_created')
  })

  it('refuses to mark the current body when the hit belongs to another pending version', async () => {
    page(
      `/native-notes?note=${noteId}&q=${encodeURIComponent('保留')}`
      + `&field=body&index=1&scope=note&sourceVersion=${conflictVersionId}&sourcePending=1&sourceConflict=1`,
    )

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('unavailable'))
    expect(status.textContent).toContain('待确认或历史版本')
    expect(document.querySelector('[data-search-hit="body"]')).toBeNull()
    expect(document.querySelectorAll('[data-search-highlight="excerpt"] mark')).toHaveLength(0)
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toContain('保留原文')
  })

  it('locates a current body hit when the search snapshot names its previous version', async () => {
    page(
      `/native-notes?note=${noteId}&q=${encodeURIComponent('保留')}`
      + `&field=body&index=1&scope=note&sourceVersion=${historyVersionId}&match=all`,
    )

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('found'))
    expect(document.querySelector('[data-search-hit="body"]')).toBeTruthy()
    expect([...document.querySelectorAll('[data-search-highlight="excerpt"] mark')]
      .map((node) => node.textContent)).toContain('保留')
  })

  it('locates a current title hit when the search snapshot names its previous version', async () => {
    page(
      `/native-notes?note=${noteId}&q=${encodeURIComponent('课堂')}`
      + `&field=title&scope=note&sourceVersion=${historyVersionId}&match=all`,
    )

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('found'))
    expect(document.querySelector('[data-search-hit="title"]')).toBeTruthy()
    expect(document.activeElement).toBe(screen.getByLabelText('笔记标题'))
  })

  it('keeps a body hit highlighted while it still matches and flags replacement in place', async () => {
    page(`/native-notes?note=${noteId}&q=%E4%BF%9D%E7%95%99&field=body&index=1&scope=note&match=all`)

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('found'))
    const block = screen.getByLabelText('正文块 1') as HTMLTextAreaElement

    await userEvent.clear(block)
    await userEvent.type(block, '保留 但已经换到新的上下文')
    await waitFor(
      () => expect(status.getAttribute('data-search-target-status')).toBe('found'),
      { timeout: 5_000 },
    )
    expect(document.querySelectorAll('[data-search-highlight="excerpt"] mark').length)
      .toBeGreaterThan(0)

    await userEvent.clear(block)
    await userEvent.type(block, '这段已经完全替换')
    await waitFor(
      () => expect(status.getAttribute('data-search-target-status')).toBe('missing'),
      { timeout: 5_000 },
    )
    expect(await screen.findByText(/该处已更新/)).toBeTruthy()
    expect(document.querySelectorAll('[data-search-highlight="excerpt"] mark')).toHaveLength(0)
    // The edited block stays in place; losing the hit never navigates or remounts it.
    expect(block.isConnected).toBe(true)
    expect(screen.getByLabelText('正文块 1')).toBe(block)
  })

  it('keeps the verified body block identity across current-version remounts', async () => {
    const nextV2 = '55555555-5555-4555-8555-555555555551'
    const nextV3 = '55555555-5555-4555-8555-555555555552'
    const nextV4 = '55555555-5555-4555-8555-555555555553'
    const replacementBlockId = '55555555-5555-4555-8555-555555555554'
    function versionAt(
      id: string,
      revision: number,
      blocks: Array<{ id: string; kind: 'markdown'; text: string }>,
      baseVersionId: string,
    ): NoteMaterialVersion {
      const input = JSON.parse(inputJson) as {
        id: string
        note: { revision: number; blocks: Array<Record<string, unknown>> }
      }
      input.id = id
      input.note.revision = revision
      input.note.blocks = blocks
      const manifest = JSON.parse(material.manifestJson) as { versionId: string; revision: number }
      manifest.versionId = id
      manifest.revision = revision
      return {
        ...material,
        inputJson: JSON.stringify(input),
        manifestJson: JSON.stringify(manifest),
        upload: {
          ...material.upload,
          versionId: id,
          baseVersionId,
          currentVersionId: id,
          isCurrent: true,
        },
      }
    }
    const v2 = versionAt(nextV2, 1, [
      { id: blockId, kind: 'markdown', text: '# 第一课\n\n保留原文。版本已更新。' },
    ], versionId)
    const v3 = versionAt(nextV3, 2, [
      { id: blockId, kind: 'markdown', text: '这段已经完全替换。' },
    ], nextV2)
    const v4 = versionAt(nextV4, 3, [
      { id: replacementBlockId, kind: 'markdown', text: '新的第一段也包含保留一词。' },
    ], nextV3)
    nativeApi.version.mockImplementation(async (id: string) =>
      id === nextV2 ? v2 : id === nextV3 ? v3 : id === nextV4 ? v4 : material)

    page(`/native-notes?note=${noteId}&q=%E4%BF%9D%E7%95%99&field=body&index=1&scope=note&match=all`)
    const target = () => screen.getByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(target().getAttribute('data-search-target-status')).toBe('found'))
    expect(document.querySelector('[data-search-hit="body"]')).toBeTruthy()

    async function refreshTo(next: NoteMaterialVersion, uploads: NoteMaterialUpload[], text: string) {
      nativeApi.current.mockResolvedValue(next)
      nativeApi.versions.mockResolvedValue(uploads)
      await userEvent.click(screen.getByRole('button', { name: '刷新版本历史' }))
      await waitFor(() => {
        expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toBe(text)
      })
    }

    await refreshTo(v2, [v2.upload, material.upload], '# 第一课\n\n保留原文。版本已更新。')
    await waitFor(() => expect(target().getAttribute('data-search-target-status')).toBe('found'))
    expect(document.querySelector('[data-search-highlight="excerpt"]')?.textContent)
      .toContain('版本已更新')
    expect(document.querySelector('[data-search-hit="body"]')).toBeTruthy()

    await refreshTo(v3, [v3.upload, v2.upload, material.upload], '这段已经完全替换。')
    await waitFor(() => expect(target().getAttribute('data-search-target-status')).toBe('missing'))
    expect(screen.getByText(/该处已更新/)).toBeTruthy()
    expect(document.querySelector('[data-search-hit="body"]')).toBeNull()
    expect(document.querySelectorAll('[data-search-highlight="excerpt"] mark')).toHaveLength(0)

    await refreshTo(v4, [v4.upload, v3.upload, v2.upload, material.upload], '新的第一段也包含保留一词。')
    await waitFor(() => expect(target().getAttribute('data-search-target-status')).toBe('missing'))
    expect(screen.getByText(/该段已删除/)).toBeTruthy()
    expect(document.querySelector('[data-search-hit="body"]')).toBeNull()
    expect(document.querySelectorAll('[data-search-highlight="excerpt"] mark')).toHaveLength(0)
  })

  it('locates a title hit only after the current title still contains the query term', async () => {
    page(`/native-notes?note=${noteId}&q=%E8%AF%BE%E5%A0%82&field=title&scope=note&match=all`)

    expect(await screen.findByText(/全文搜索命中：标题/)).toBeTruthy()
    const title = screen.getByLabelText('笔记标题') as HTMLInputElement
    await waitFor(() => expect(document.activeElement).toBe(title))
    expect(title.selectionStart).toBe(0)
    expect(screen.getByText(/已在当前页面试定位并把焦点带到命中位置/)).toBeTruthy()
  })

  it('reports a missing target when the indexed body block no longer contains the query term', async () => {
    page(`/native-notes?note=${noteId}&q=%E4%B8%8D%E5%AD%98%E5%9C%A8&field=body&index=1&scope=note&match=all`)

    expect(await screen.findByText(/当前内容未找到该搜索词/)).toBeTruthy()
    expect(screen.getByText(/当前内容未找到该关键词/)).toBeTruthy()
    const block = screen.getByLabelText('正文块 1') as HTMLTextAreaElement
    await waitFor(() => expect(document.activeElement).not.toBe(block))
  })

  it('reports a missing target when a title hit is no longer present in the current title', async () => {
    page(`/native-notes?note=${noteId}&q=%E4%B8%8D%E5%AD%98%E5%9C%A8&field=title&scope=note&match=all`)

    expect(await screen.findByText(/当前内容未找到该关键词/)).toBeTruthy()
    const title = screen.getByLabelText('笔记标题') as HTMLInputElement
    await waitFor(() => expect(document.activeElement).not.toBe(title))
  })

  it('opens the current version summary for a summary hit and marks the query in place', async () => {
    const summaryMaterial = {
      ...material,
      inputJson: JSON.stringify({
        ...JSON.parse(inputJson),
        note: {
          ...JSON.parse(inputJson).note,
          summary: '材料总结：梯度裁剪参数。',
          overview: '概览：梯度概览。',
          tags: ['梯度'],
        },
      }),
    }
    nativeApi.version.mockImplementation(async (id: string) =>
      id === conflictVersionId ? conflictMaterial
        : id === historyVersionId ? historyMaterial : summaryMaterial)

    page(`/native-notes?note=${noteId}&q=%E6%A2%AF%E5%BA%A6&field=summary&scope=note&match=all`)

    expect(await screen.findByText(/全文搜索命中：总结/)).toBeTruthy()
    // 目标页必须展示当前版本的总结本身，而不是把用户留在正文编辑器再提示“另去处理页”。
    const summaryPanel = await screen.findByLabelText('搜索命中的总结')
    expect(summaryPanel.textContent).toContain('材料总结：梯度裁剪参数。')
    const hit = document.querySelector('[data-search-hit="summary"]')
    expect(hit).toBeTruthy()
    expect(screen.getByRole('status', { name: '全文搜索定位' })
      .getAttribute('data-search-target-status')).toBe('found')
    const marked = document.querySelectorAll('[data-search-highlight="excerpt"] mark')
    expect([...marked].map((node) => node.textContent)).toContain('梯度')
    expect(screen.queryByText(/该内容不在当前正文编辑区展示/)).toBeNull()
    expect(screen.getByRole('link', { name: '返回搜索结果' }).getAttribute('href'))
      .toBe('/search?q=%E6%A2%AF%E5%BA%A6&scope=note')
  })

  it('keeps the retained-source hint when the current version has no summary', async () => {
    page(`/native-notes?note=${noteId}&q=%E4%BF%9D%E7%95%99&field=summary&scope=note&match=all`)

    expect(await screen.findByText(/全文搜索命中：总结/)).toBeTruthy()
    // 当前版本没有该整理产物：必须明确说“找不到”，而不是伪造高亮。
    expect(await screen.findByText(/当前内容未找到该搜索词/)).toBeTruthy()
    expect(screen.queryByLabelText('搜索命中的总结')).toBeNull()
    expect(screen.getByRole('status', { name: '全文搜索定位' })
      .getAttribute('data-search-target-status')).toBe('missing')
  })

  it('opens the current-version transcript segment from its task and marks the actual text', async () => {
    const transcriptTaskId = '88888888-8888-4888-8888-888888888888'
    const segment = {
      index: 1,
      transcript: '复核结论：梯度裁剪参数需要保留。',
      evidenceId: 'ev-transcript-1',
    }
    nativeApi.processingStatus.mockResolvedValue({ asr: { taskId: transcriptTaskId } })
    nativeApi.asrTask.mockResolvedValue({
      taskId: transcriptTaskId,
      noteId,
      versionId,
    })
    nativeApi.asrSegments.mockImplementation(async (
      _taskId: string, offset: number,
    ) => ({ total: 2, offset, items: offset === 1 ? [segment] : [] }))

    page(
      `/native-notes?note=${noteId}&q=${encodeURIComponent('梯度')}`
      + '&field=transcript&index=2&scope=note&match=any&sort=recent_created'
      + `&sourceVersion=${versionId}&sourceTask=${transcriptTaskId}`
      + '&sourceSegment=1&sourceEvidence=ev-transcript-1',
    )

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    expect(status.textContent).toContain('全文搜索命中：转写 · 第 2 段')
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('found'))
    const panel = await screen.findByLabelText('搜索命中的转写')
    expect(panel.textContent).toContain('梯度裁剪参数需要保留')
    expect(panel.getAttribute('data-search-hit')).toBe('transcript')
    const marked = panel.querySelectorAll('mark')
    expect([...marked].map((node) => node.textContent)).toContain('梯度')
    expect(nativeApi.asrSegments).toHaveBeenCalledWith(
      transcriptTaskId, 1, 1, expect.any(AbortSignal),
    )
    expect(screen.getByRole('link', { name: '返回搜索结果' }).getAttribute('href'))
      .toBe('/search?q=%E6%A2%AF%E5%BA%A6&scope=note&match=any&sort=recent_created')
  })

  it('locates a legacy transcript index=0 only when one readable segment contains the query', async () => {
    const transcriptTaskId = '99999999-9999-4999-8999-999999999998'
    nativeApi.processingStatus.mockResolvedValue({ asr: { taskId: transcriptTaskId } })
    nativeApi.asrTask.mockResolvedValue({ taskId: transcriptTaskId, noteId, versionId })
    nativeApi.asrSegments.mockResolvedValue({
      total: 2,
      offset: 0,
      items: [
        { index: 0, transcript: '开场没有该词', evidenceId: null },
        { index: 1, transcript: '第二段出现梯度', evidenceId: null },
      ],
    })

    page(`/native-notes?note=${noteId}&q=${encodeURIComponent('梯度')}&field=transcript&index=0&scope=note`)

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    expect(status.textContent).toContain('全文搜索命中：转写 · 转写全文')
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('found'))
    const panel = await screen.findByLabelText('搜索命中的转写')
    expect(panel.textContent).toContain('第二段出现梯度')
    expect(nativeApi.asrSegments).toHaveBeenCalledWith(
      transcriptTaskId, 0, 20, expect.any(AbortSignal),
    )
  })

  it('refuses to guess a legacy transcript index=0 shared by multiple segments', async () => {
    const transcriptTaskId = '99999999-9999-4999-8999-999999999997'
    nativeApi.processingStatus.mockResolvedValue({ asr: { taskId: transcriptTaskId } })
    nativeApi.asrTask.mockResolvedValue({ taskId: transcriptTaskId, noteId, versionId })
    nativeApi.asrSegments.mockResolvedValue({
      total: 2,
      offset: 0,
      items: [
        { index: 0, transcript: '前段也有梯度', evidenceId: null },
        { index: 1, transcript: '后段还有梯度', evidenceId: null },
      ],
    })

    page(`/native-notes?note=${noteId}&q=${encodeURIComponent('梯度')}&field=transcript&index=0&scope=note`)

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('unavailable'))
    expect(status.textContent).toContain('无法唯一定位')
    expect(screen.queryByLabelText('搜索命中的转写')).toBeNull()
    expect(document.querySelectorAll('[data-search-highlight="excerpt"] mark')).toHaveLength(0)
  })

  it('rejects a transcript task bound to another version before reading its segment', async () => {
    const staleTaskId = '99999999-9999-4999-8999-999999999996'
    nativeApi.processingStatus.mockResolvedValue({ asr: { taskId: staleTaskId } })
    nativeApi.asrTask.mockResolvedValue({
      taskId: staleTaskId,
      noteId,
      versionId: historyVersionId,
    })

    page(
      `/native-notes?note=${noteId}&q=${encodeURIComponent('梯度')}`
      + `&field=transcript&index=0&sourceTask=${staleTaskId}&sourceVersion=${versionId}`,
    )

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('unavailable'))
    expect(status.textContent).toContain('不属于当前笔记版本')
    expect(nativeApi.asrSegments).not.toHaveBeenCalled()
    expect(screen.queryByLabelText('搜索命中的转写')).toBeNull()
  })

  it('keeps transcript read failure status, code and correlation id in the source notice', async () => {
    const transcriptTaskId = '99999999-9999-4999-8999-999999999995'
    nativeApi.asrTask.mockResolvedValue({ taskId: transcriptTaskId, noteId, versionId })
    nativeApi.asrSegments.mockRejectedValue(
      new ApiError('转写分片读取失败', 50401, 504, null, null, 'corr-asr-fail'),
    )

    page(
      `/native-notes?note=${noteId}&q=${encodeURIComponent('梯度')}`
      + `&field=transcript&index=0&sourceVersion=${versionId}&sourceTask=${transcriptTaskId}`,
    )

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('unavailable'))
    expect(status.textContent).toContain('转写分片读取失败')
    expect(status.textContent).toContain('HTTP 504')
    expect(status.textContent).toContain('50401')
    expect(status.textContent).toContain('corr-asr-fail')
    expect(screen.queryByLabelText('搜索命中的转写')).toBeNull()
  })

  it('opens the exact image card by sourceId and marks the server-provided excerpt', async () => {
    const fixture = await materialWithAttachments()
    nativeApi.current.mockResolvedValue(fixture.material)
    nativeApi.version.mockResolvedValue(fixture.material)
    nativeApi.versions.mockResolvedValue([fixture.material.upload])
    nativeApi.fileBytes.mockImplementation(async (_version: string, index: number) =>
      index === 0 ? fixture.photoBytes : fixture.previewBytes)

    page(
      `/native-notes?note=${noteId}&q=${encodeURIComponent('梯度')}`
      + `&field=image&index=1&scope=note&sourceVersion=${versionId}`
      + `&sourceMaterial=${encodeURIComponent(`image:${photoBlockId}`)}`
      + `&sourceEvidence=ev-image-1`
      + `&sourceExcerpt=${encodeURIComponent('图片上的说明：梯度裁剪参数。')}`,
    )

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('found'))
    expect(await screen.findByAltText(/正文照片/)).toBeTruthy()
    const card = document.querySelector(`[data-search-source-id="image:${photoBlockId}"]`)
    expect(card).toBeTruthy()
    expect(card?.getAttribute('data-search-hit')).toBe('image')
    expect(card?.getAttribute('data-search-highlight')).toBe('material')
    expect(card?.getAttribute('data-photo-placement')).toBe('materialOnly')
    expect(card?.getAttribute('data-photo-block-id')).toBe(photoBlockId)
    expect(card?.getAttribute('data-photo-asset-id')).toBe(photoAssetId)
    expect(card?.getAttribute('data-search-source-version')).toBe(versionId)
    expect(card?.getAttribute('data-search-source-evidence')).toBe('ev-image-1')
    const marked = [...(card?.querySelectorAll('mark') ?? [])].map((node) => node.textContent)
    expect(marked).toContain('梯度')
    expect(document.querySelector('[data-search-material-excerpt]')?.textContent)
      .toContain('图片文字')
  })

  it('opens the exact handwriting card by sourceId and marks the server-provided excerpt', async () => {
    const fixture = await materialWithAttachments()
    nativeApi.current.mockResolvedValue(fixture.material)
    nativeApi.version.mockResolvedValue(fixture.material)
    nativeApi.versions.mockResolvedValue([fixture.material.upload])
    nativeApi.fileBytes.mockImplementation(async (_version: string, index: number) =>
      index === 0 ? fixture.photoBytes : fixture.previewBytes)

    page(
      `/native-notes?note=${noteId}&q=${encodeURIComponent('梯度')}`
      + `&field=handwriting&index=2&scope=note&sourceVersion=${versionId}`
      + `&sourceMaterial=${encodeURIComponent(`handwriting:${inkBlockId}`)}`
      + `&sourceExcerpt=${encodeURIComponent('手写内容：梯度下降。')}`,
    )

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('found'))
    expect(await screen.findByAltText(/手写卡片/)).toBeTruthy()
    const card = document.querySelector(`[data-search-source-id="handwriting:${inkBlockId}"]`)
    expect(card).toBeTruthy()
    expect(card?.getAttribute('data-search-hit')).toBe('handwriting')
    expect(card?.getAttribute('data-search-highlight')).toBe('material')
    const marked = [...(card?.querySelectorAll('mark') ?? [])].map((node) => node.textContent)
    expect(marked).toContain('梯度')
  })

  it('refuses a material sourceId whose prefix does not match the declared field', async () => {
    const fixture = await materialWithAttachments()
    nativeApi.current.mockResolvedValue(fixture.material)
    nativeApi.version.mockResolvedValue(fixture.material)
    nativeApi.fileBytes.mockImplementation(async (_version: string, index: number) =>
      index === 0 ? fixture.photoBytes : fixture.previewBytes)

    page(
      `/native-notes?note=${noteId}&q=${encodeURIComponent('梯度')}&field=image&scope=note`
      + `&sourceMaterial=${encodeURIComponent(`handwriting:${photoBlockId}`)}`
      + `&sourceExcerpt=${encodeURIComponent('手写内容：梯度下降。')}`,
    )

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('unavailable'))
    expect(status.textContent).toContain('材料来源标识与卡片类型不一致')
    expect(document.querySelector('[data-search-hit="image"]')).toBeNull()
    expect(document.querySelectorAll('[data-search-highlight="material"] mark')).toHaveLength(0)
  })

  it('routes a pending material hit to the existing conflict panel without marking current content', async () => {
    const fixture = await materialWithAttachments()
    nativeApi.current.mockResolvedValue(fixture.material)
    nativeApi.version.mockImplementation(async (id: string) =>
      id === conflictVersionId ? conflictMaterial : fixture.material)
    nativeApi.versions.mockResolvedValue([fixture.material.upload, conflictMaterial.upload])
    nativeApi.fileBytes.mockImplementation(async (_version: string, index: number) =>
      index === 0 ? fixture.photoBytes : fixture.previewBytes)

    page(
      `/native-notes?note=${noteId}&q=${encodeURIComponent('梯度')}`
      + `&field=image&index=1&scope=note&sourceVersion=${conflictVersionId}`
      + `&sourceMaterial=${encodeURIComponent(`image:${photoBlockId}`)}`
      + `&sourcePending=1&sourceConflict=1`
      + `&sourceExcerpt=${encodeURIComponent('图片上的说明：梯度裁剪参数。')}`,
    )

    const status = await screen.findByRole('status', { name: '全文搜索定位' })
    await waitFor(() => expect(status.getAttribute('data-search-target-status')).toBe('unavailable'))
    expect(status.textContent).toContain('待确认或历史版本')
    expect(await screen.findByText('命中来自待确认版本')).toBeTruthy()
    expect(document.querySelector('[data-note-conflict-panel="pending"]')).toBeTruthy()
    expect(document.querySelector('[data-search-hit="image"]')).toBeNull()
    expect(document.querySelectorAll('[data-search-highlight="material"] mark')).toHaveLength(0)
  })

  it('does not block reading when upload limits or processing configuration are unavailable', async () => {
    nativeApi.limits.mockRejectedValue(new Error('未配置处理目标'))
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [source] })
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByRole('heading', { name: '继续写这篇笔记' })).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).disabled).toBe(false)
    expect(screen.getByRole('button', { name: '下载完整原始材料包' }).hasAttribute('disabled')).toBe(false)
    expect(screen.getByRole('button', { name: '整理笔记' }).hasAttribute('disabled')).toBe(false)
    expect(screen.queryByRole('button', { name: '转写录音' })).toBeNull()
  })

  it('opens transcription before organization for recordings and keeps the exact source version', async () => {
    nativeApi.current.mockResolvedValue({ ...material, inputJson: JSON.stringify({ ...JSON.parse(inputJson), recordings: [{ id: 'recording' }] }) })
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await userEvent.click(await screen.findByRole('button', { name: '转写录音' }))

    expect(screen.getByText('处理页')).toBeTruthy()
    expect(testRouter.state.location.search).toBe(`?noteId=${noteId}&versionId=${versionId}&action=transcribe`)
  })

  it('does not expose a version id when ordinary users open processing', async () => {
    authState.role = 'user'
    nativeApi.current.mockResolvedValue({ ...material, inputJson: JSON.stringify({ ...JSON.parse(inputJson), recordings: [{ id: 'recording' }] }) })
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await userEvent.click(await screen.findByRole('button', { name: '转写录音' }))

    expect(screen.getByText('处理页')).toBeTruthy()
    expect(testRouter.state.location.search).toBe(`?noteId=${noteId}&action=transcribe`)
  })

  it('opens organization directly for text and image notes', async () => {
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByRole('button', { name: '整理笔记' })).toBeTruthy()
    expect(screen.queryByRole('button', { name: '转写录音' })).toBeNull()
  })

  it('opens a direct note URL after current loads even while the library is still pending', async () => {
    let releaseNotes!: (value: { total: number; offset: number; items: typeof source[] }) => void
    nativeApi.notes.mockReturnValue(new Promise((resolve) => { releaseNotes = resolve }))
    page(`/native-notes?note=${noteId}`)

    expect(await screen.findByRole('button', { name: '整理笔记' })).toBeTruthy()
    expect(await screen.findByRole('heading', { name: '继续写这篇笔记' })).toBeTruthy()

    releaseNotes({ total: 1, offset: 0, items: [source] })
    await waitFor(() => expect(screen.getByText('课堂笔记')).toBeTruthy())
  })

  it('saves first, then opens processing for the exact note and version', async () => {
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await userEvent.click(await screen.findByRole('button', { name: '整理笔记' }))
    expect(screen.getByText('处理页')).toBeTruthy()
    expect(testRouter.state.location.search).toBe(`?noteId=${noteId}&versionId=${versionId}&action=organize`)
    expect(sessionStorage.getItem(`pim:native-notes:return-version:${authState.userId}:${window.location.origin}`)).toBe(noteId)
    await userEvent.click(screen.getByRole('button', { name: '返回笔记库' }))
    expect(await screen.findByRole('heading', { name: '继续写这篇笔记' })).toBeTruthy()
    expect(testRouter.state.location.search).toBe(`?note=${noteId}`)
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('课堂笔记')
  })

  it('does not send a dirty draft to processing before the user saves it', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await userEvent.clear(await screen.findByLabelText('笔记标题'))
    await userEvent.type(screen.getByLabelText('笔记标题'), '尚未保存的标题')
    const organize = await screen.findByRole('button', { name: '整理笔记' })
    expect((organize as HTMLButtonElement).disabled).toBe(true)
    await userEvent.click(organize)
    expect(testRouter.state.location.pathname).toBe('/native-notes')
    expect(confirm).not.toHaveBeenCalled()
  })

  it('允许含录音的固定版本下载原始包，但不启用重建导出', async () => {
    nativeApi.downloadBundle.mockResolvedValue({
      blob: new Blob([new Uint8Array([1, 2, 3])], { type: 'application/zip' }),
      filename: `${versionId}.pimnote.zip`,
    })
    const anchorClick = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined)
    page()
    await userEvent.click((await screen.findByText('课堂笔记')).closest('button')!)
    const downloadButton = await screen.findByRole('button', { name: '下载完整原始材料包' })
    expect(downloadButton.hasAttribute('disabled')).toBe(false)
    expect(screen.getByText(/128 MiB/)).toBeTruthy()

    await userEvent.click(downloadButton)
    await waitFor(() => expect(nativeApi.downloadBundle).toHaveBeenCalledWith(versionId, expect.any(AbortSignal)))
    await waitFor(() => expect(anchorClick).toHaveBeenCalledOnce())
    expect(URL.createObjectURL).toHaveBeenCalledWith(expect.objectContaining({ type: 'application/zip' }))
  })

  it('服务器切换后丢弃晚到的旧下载，不创建 URL 或触发下载', async () => {
    let resolveDownload!: (value: { blob: Blob; filename: string }) => void
    nativeApi.downloadBundle.mockImplementationOnce(() => new Promise((resolve) => { resolveDownload = resolve }))
    const createUrl = vi.mocked(URL.createObjectURL)
    const anchorClick = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined)
    page()
    await userEvent.click((await screen.findByText('课堂笔记')).closest('button')!)
    await userEvent.click(await screen.findByRole('button', { name: '下载完整原始材料包' }))
    await waitFor(() => expect(nativeApi.downloadBundle).toHaveBeenCalledOnce())
    const oldSignal = nativeApi.downloadBundle.mock.calls[0]?.[1] as AbortSignal
    const createUrlCalls = createUrl.mock.calls.length

    setApiBase('https://new-server.synthetic.invalid')
    await waitFor(() => expect(oldSignal.aborted).toBe(true))
    resolveDownload({
      blob: new Blob([new Uint8Array([1])], { type: 'application/zip' }),
      filename: `${versionId}.pimnote.zip`,
    })
    await Promise.resolve()

    expect(createUrl).toHaveBeenCalledTimes(createUrlCalls)
    expect(anchorClick).not.toHaveBeenCalled()
  })

  it('账号切换后丢弃晚到的旧下载，不创建 URL 或触发下载', async () => {
    let resolveDownload!: (value: { blob: Blob; filename: string }) => void
    nativeApi.downloadBundle.mockImplementationOnce(() => new Promise((resolve) => { resolveDownload = resolve }))
    const createUrl = vi.mocked(URL.createObjectURL)
    const anchorClick = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined)
    const view = page()
    await userEvent.click((await screen.findByText('课堂笔记')).closest('button')!)
    await userEvent.click(await screen.findByRole('button', { name: '下载完整原始材料包' }))
    await waitFor(() => expect(nativeApi.downloadBundle).toHaveBeenCalledOnce())
    const oldSignal = nativeApi.downloadBundle.mock.calls[0]?.[1] as AbortSignal
    const createUrlCalls = createUrl.mock.calls.length

    authState.userId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    const nextRouter = createMemoryRouter([
      {
        path: '/native-notes',
        element: <QueryClientProvider client={client}><NativeNotesPage /></QueryClientProvider>,
      },
    ], { initialEntries: ['/native-notes'] })
    view.rerender(<RouterProvider router={nextRouter} />)
    await waitFor(() => expect(oldSignal.aborted).toBe(true))
    resolveDownload({
      blob: new Blob([new Uint8Array([1])], { type: 'application/zip' }),
      filename: `${versionId}.pimnote.zip`,
    })
    await Promise.resolve()

    expect(createUrl).toHaveBeenCalledTimes(createUrlCalls)
    expect(anchorClick).not.toHaveBeenCalled()
  })

  it('下载失败时保留本机编辑稿并明确不生成文件', async () => {
    nativeApi.downloadBundle.mockRejectedValueOnce(new Error('响应 MIME 不匹配'))
    page()
    await userEvent.click((await screen.findByText('课堂笔记')).closest('button')!)
    const title = await screen.findByLabelText('笔记标题') as HTMLInputElement
    await userEvent.clear(title)
    await userEvent.type(title, '本机稿保留')
    await userEvent.click(await screen.findByRole('button', { name: '下载完整原始材料包' }))

    expect(await screen.findByText(/本机草稿保持不变/)).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('本机稿保留')
    expect(URL.createObjectURL).not.toHaveBeenCalled()
  })

  it('shows the note library and reopens the exact fixed material version', async () => {
    page()
    expect(await screen.findByText('课堂笔记')).toBeTruthy()

    await userEvent.click(screen.getByText('课堂笔记').closest('button')!)
    expect(await screen.findByRole('heading', { name: '继续写这篇笔记' })).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('课堂笔记')
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toContain('保留原文')
    expect(screen.getByText('当前载入版本 ID')).toBeTruthy()
    expect(screen.getByText('本次保存编号')).toBeTruthy()
    expect(screen.getByText('本次保存来源版本')).toBeTruthy()
    expect(nativeApi.version).toHaveBeenCalledWith(versionId, expect.any(AbortSignal))
    expect(client.getQueryData([
      'native-note-material',
      'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      window.location.origin,
      versionId,
    ])).toEqual(material)
    expect(client.getQueryCache().find({
      exact: true,
      queryKey: ['native-note-material', versionId],
    })).toBeUndefined()
  })

  it('creates a legacy quick-note copy only after an explicit user action', async () => {
    page()
    await screen.findByText('课堂笔记')
    await userEvent.click(screen.getByText(/更多：旧记录与导入/))
    expect(screen.getByText(/不会自动合并、覆盖或删除旧记录/)).toBeTruthy()
    expect(quickApi.get).not.toHaveBeenCalled()

    await userEvent.click(await screen.findByRole('button', { name: '纯文本副本' }))
    await waitFor(() => expect(quickApi.get).toHaveBeenCalledWith('44444444-4444-4444-8444-444444444444'))
    expect(await screen.findByRole('heading', { name: '新建笔记' })).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('旧标题')
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toBe('旧标题\n旧内容 保留')
    expect(nativeApi.begin).not.toHaveBeenCalled()
  })

  it('resets editor identity when a copied legacy note replaces another new draft', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    page()
    await userEvent.click(await screen.findByRole('button', { name: /新建笔记/ }))
    await userEvent.type(screen.getByLabelText('笔记标题'), '尚未保存的第一份草稿')
    await userEvent.click(await screen.findByRole('button', { name: '纯文本副本' }))

    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('当前编辑内容尚未保存'))
    expect(await screen.findByRole('heading', { name: '新建笔记' })).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('旧标题')
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toBe('旧标题\n旧内容 保留')
  })

  it('shows both conflict sides for admins and only promotes after an explicit choice', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByRole('heading', { name: '版本与保存编号' })).toBeTruthy()
    expect(await screen.findByRole('heading', { name: '发现内容冲突' })).toBeTruthy()
    expect(screen.getAllByText(versionId).length).toBeGreaterThan(0)
    expect(screen.getAllByText(conflictVersionId).length).toBeGreaterThan(0)
    expect(screen.getByText('服务器当前内容')).toBeTruthy()
    expect(screen.getByText('另一份已保存内容')).toBeTruthy()
    expect(screen.getByText(/冲突候选笔记/)).toBeTruthy()
    expect(nativeApi.promote).not.toHaveBeenCalled()

    await userEvent.click(screen.getByRole('button', { name: '采用这份内容' }))
    await waitFor(() => expect(nativeApi.promote).toHaveBeenCalledWith(conflictVersionId, versionId, expect.any(AbortSignal)))
    expect((await screen.findAllByText(/已采用所选内容/)).length).toBeGreaterThan(0)
  })

  it('confirms the cloud side through resolve-conflict and leaves another candidate open', async () => {
    const secondConflictVersionId = '88888888-8888-4888-8888-888888888888'
    const secondConflictInput = JSON.parse(inputJson) as { id: string; note: { title: string } }
    secondConflictInput.id = secondConflictVersionId
    secondConflictInput.note.title = '第二个冲突候选'
    const secondConflictManifest = JSON.parse(material.manifestJson) as { versionId: string }
    secondConflictManifest.versionId = secondConflictVersionId
    const secondConflictMaterial: NoteMaterialVersion = {
      ...material,
      inputJson: JSON.stringify(secondConflictInput),
      manifestJson: JSON.stringify(secondConflictManifest),
      upload: {
        ...material.upload,
        versionId: secondConflictVersionId,
        currentVersionId: versionId,
        isCurrent: false,
        hasConflict: true,
      },
    }
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.version.mockImplementation(async (id: string) =>
      id === secondConflictVersionId
        ? secondConflictMaterial
        : id === conflictVersionId ? conflictMaterial : material)
    nativeApi.versions
      .mockResolvedValueOnce([material.upload, conflictMaterial.upload, secondConflictMaterial.upload])
      .mockResolvedValue([
        material.upload,
        { ...conflictMaterial.upload, hasConflict: false },
        secondConflictMaterial.upload,
      ])
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByRole('heading', { name: '发现内容冲突' })).toBeTruthy()
    await waitFor(() => expect(screen.getAllByRole('button', { name: '确认云端' })).toHaveLength(2))
    await userEvent.click(screen.getAllByRole('button', { name: '确认云端' })[0]!)

    await waitFor(() => expect(nativeApi.resolveConflict).toHaveBeenCalledWith(
      conflictVersionId,
      versionId,
      expect.any(AbortSignal),
    ))
    expect(nativeApi.promote).not.toHaveBeenCalled()
    expect((await screen.findAllByText(/已确认云端/)).length).toBeGreaterThan(0)
    await waitFor(() => expect(screen.getAllByRole('button', { name: '确认云端' })).toHaveLength(1))
    expect(screen.getByText(/第二个冲突候选/)).toBeTruthy()
    expect(screen.queryByText(/冲突候选笔记/)).toBeNull()
  })

  it('keeps both conflict sides and shows the error envelope when resolve-conflict is stale', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    nativeApi.resolveConflict.mockRejectedValue(
      new ApiError('服务器当前版本已变化', 40901, 409, null, null, 'corr-resolve-409'),
    )
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByRole('heading', { name: '发现内容冲突' })).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '确认云端' }))

    const stale = await screen.findByText(/服务器拒绝确认云端/)
    expect(stale.textContent).toContain('HTTP 409')
    expect(stale.textContent).toContain('错误码 40901')
    expect(stale.textContent).toContain('关联编号 corr-resolve-409')
    expect(screen.getByText('服务器当前内容')).toBeTruthy()
    expect(screen.getByText(/冲突候选笔记/)).toBeTruthy()
    expect(nativeApi.promote).not.toHaveBeenCalled()
  })

  it('hides version history and internal save identifiers from ordinary users', async () => {
    authState.role = 'user'
    page()
    expect(await screen.findByText('正文已同步')).toBeTruthy()
    expect(screen.queryByText('当前版')).toBeNull()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByRole('heading', { name: '继续写这篇笔记' })).toBeTruthy()
    expect(screen.getByText('无未保存更改')).toBeTruthy()
    expect(screen.queryByRole('heading', { name: '版本与保存编号' })).toBeNull()
    expect(screen.queryByText('版本历史')).toBeNull()
    expect(screen.queryByText('当前载入版本 ID')).toBeNull()
    expect(screen.queryByText('本次保存编号')).toBeNull()
    expect(screen.queryByText('本次保存来源版本')).toBeNull()
    expect(screen.queryByText(versionId)).toBeNull()
    expect(screen.queryByRole('button', { name: '下载完整原始材料包' })).toBeNull()
  })

  it('does not let ordinary users open an arbitrary saved version by URL', async () => {
    authState.role = 'user'
    page(`/native-notes?note=${noteId}&version=${historyVersionId}&versionId=${historyVersionId}`)

    expect(await screen.findByRole('heading', { name: '继续写这篇笔记' })).toBeTruthy()
    await waitFor(() => expect(testRouter.state.location.search).toBe(`?note=${noteId}`))
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('课堂笔记')
    expect(screen.queryByText('历史版本笔记')).toBeNull()
    expect(screen.queryByText(historyVersionId)).toBeNull()
  })

  it('shows ordinary conflict content without exposing internal version codes', async () => {
    authState.role = 'user'
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByRole('heading', { name: '发现内容冲突' })).toBeTruthy()
    expect(screen.getByText('服务器当前内容')).toBeTruthy()
    expect(screen.getByText('另一份已保存内容')).toBeTruthy()
    expect(screen.getByText(/冲突候选笔记/)).toBeTruthy()
    expect(screen.queryByText(versionId)).toBeNull()
    expect(screen.queryByText(conflictVersionId)).toBeNull()
    expect(screen.queryByText('版本 ID')).toBeNull()
    expect(screen.queryByText(/版本历史/)).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '采用这份内容' }))
    await waitFor(() => expect(nativeApi.promote).toHaveBeenCalledWith(conflictVersionId, versionId, expect.any(AbortSignal)))
    expect((await screen.findAllByText(/已采用这份内容/)).length).toBeGreaterThan(0)
    expect(screen.queryByText(/版本历史/)).toBeNull()
  })

  it('lets a user cancel a conflict without changing the current version', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    await screen.findByRole('heading', { name: '发现内容冲突' })
    await userEvent.click(screen.getByRole('button', { name: '保留当前内容' }))

    expect(nativeApi.promote).not.toHaveBeenCalled()
    expect(await screen.findByText(/还有 1 个冲突候选待处理/)).toBeTruthy()
    expect(screen.getByRole('button', { name: '查看冲突' })).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '查看冲突' }))
    expect(await screen.findByRole('heading', { name: '发现内容冲突' })).toBeTruthy()
  })

  it('refreshes both sides and explains a stale version choice instead of pretending success', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    nativeApi.promote.mockRejectedValue(new ApiError('服务器当前版本已变化', 40901, 409))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    await screen.findByRole('heading', { name: '发现内容冲突' })
    const currentCalls = nativeApi.current.mock.calls.length
    const versionCalls = nativeApi.versions.mock.calls.length
    await userEvent.click(screen.getByRole('button', { name: '采用这份内容' }))

    expect(await screen.findByText(/服务器拒绝了本次版本选择；已重新读取当前内容和冲突候选/)).toBeTruthy()
    await waitFor(() => expect(nativeApi.current.mock.calls.length).toBeGreaterThan(currentCalls))
    await waitFor(() => expect(nativeApi.versions.mock.calls.length).toBeGreaterThan(versionCalls))
    expect(screen.getByRole('heading', { name: '发现内容冲突' })).toBeTruthy()
    expect(screen.queryByText(/已采用所选内容/)).toBeNull()
  })

  it('hides stale conflict choices when only part of the 409 recovery can be refreshed', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    nativeApi.promote.mockRejectedValue(new ApiError('服务器当前版本已变化', 40901, 409))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await screen.findByRole('heading', { name: '发现内容冲突' })

    nativeApi.current.mockRejectedValueOnce(new ApiError('当前版本刷新失败', 50301, 503))
    nativeApi.versions.mockRejectedValueOnce(new ApiError('版本历史刷新失败', 50302, 503))
    nativeApi.version.mockRejectedValueOnce(new ApiError('候选材料刷新失败', 50303, 503))
    await userEvent.click(screen.getByRole('button', { name: '采用这份内容' }))

    expect(await screen.findByText(/未能重新读取当前版本、版本历史、冲突候选材料/)).toBeTruthy()
    expect(screen.queryByRole('heading', { name: '发现内容冲突' })).toBeNull()
    expect(screen.queryByText(/已重新读取当前内容和冲突候选/)).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '重新读取并核对' }))
    expect(await screen.findByRole('heading', { name: '发现内容冲突' })).toBeTruthy()
  })

  it('shows ordinary users a visible retry when the first conflict-state read fails', async () => {
    authState.role = 'user'
    nativeApi.versions.mockRejectedValueOnce(new Error('冲突列表读取失败'))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByText('冲突状态读取失败')).toBeTruthy()
    expect(screen.getByText(/冲突列表读取失败/)).toBeTruthy()
    expect(screen.queryByText(versionId)).toBeNull()
    await userEvent.click(screen.getByRole('button', { name: '重新读取并核对' }))
    await waitFor(() => expect(nativeApi.versions).toHaveBeenCalledTimes(2))
    await waitFor(() => expect(screen.queryByText('冲突状态读取失败')).toBeNull())
  })

  it('does not claim the current version is unchanged for an unconfirmed promote failure', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    nativeApi.promote.mockRejectedValue(new ApiError('网关在确认前超时', 50401, 504))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await screen.findByRole('heading', { name: '发现内容冲突' })
    const currentCalls = nativeApi.current.mock.calls.length
    const versionCalls = nativeApi.versions.mock.calls.length

    await userEvent.click(screen.getByRole('button', { name: '采用这份内容' }))

    expect(await screen.findByText(/未确认本次选择是否成功，请刷新核对后再选择/)).toBeTruthy()
    await waitFor(() => expect(nativeApi.current.mock.calls.length).toBeGreaterThan(currentCalls))
    await waitFor(() => expect(nativeApi.versions.mock.calls.length).toBeGreaterThan(versionCalls))
    expect(screen.getByText(/已重新读取当前版本和冲突候选/)).toBeTruthy()
    expect(screen.queryByText(/当前版本没有改变/)).toBeNull()
    expect(screen.queryByText(/已采用所选内容/)).toBeNull()
  })

  it('disables cancellation while a promote request is in flight', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    let resolvePromote!: (value: NoteMaterialUpload) => void
    nativeApi.promote.mockImplementationOnce(() => new Promise<NoteMaterialUpload>((resolve) => {
      resolvePromote = resolve
    }))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await screen.findByRole('heading', { name: '发现内容冲突' })

    await userEvent.click(screen.getByRole('button', { name: '采用这份内容' }))
    await waitFor(() => expect(nativeApi.promote).toHaveBeenCalledOnce())
    const keepCurrent = screen.getByRole('button', { name: '保留当前内容' }) as HTMLButtonElement
    const later = screen.getByRole('button', { name: '稍后处理' }) as HTMLButtonElement
    expect(keepCurrent.disabled).toBe(true)
    expect(later.disabled).toBe(true)
    await userEvent.click(keepCurrent)
    await userEvent.click(later)
    expect(screen.queryByText(/已保留服务器当前版本/)).toBeNull()

    resolvePromote({
      ...material.upload,
      versionId: conflictVersionId,
      currentVersionId: conflictVersionId,
      isCurrent: true,
      hasConflict: false,
    })
    expect((await screen.findAllByText(/已采用所选内容/)).length).toBeGreaterThan(0)
    expect(screen.queryByText(/已保留服务器当前版本/)).toBeNull()
  })

  it('keeps the current note selected while a promote request is in flight', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    let resolvePromote!: (value: NoteMaterialUpload) => void
    nativeApi.promote.mockImplementationOnce(() => new Promise<NoteMaterialUpload>((resolve) => {
      resolvePromote = resolve
    }))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await screen.findByRole('heading', { name: '发现内容冲突' })
    const initialSearch = testRouter.state.location.search

    await userEvent.click(screen.getByRole('button', { name: '采用这份内容' }))
    await waitFor(() => expect(nativeApi.promote).toHaveBeenCalledOnce())
    await userEvent.click(screen.getByRole('button', { name: /新建笔记/ }))

    expect(await screen.findByText(/正在提交版本选择/)).toBeTruthy()
    expect(testRouter.state.location.search).toBe(initialSearch)
    expect(screen.queryByRole('heading', { name: '新建笔记' })).toBeNull()

    resolvePromote({
      ...material.upload,
      versionId: conflictVersionId,
      currentVersionId: conflictVersionId,
      isCurrent: true,
      hasConflict: false,
    })
    expect((await screen.findAllByText(/已采用所选内容/)).length).toBeGreaterThan(0)
  })

  it('aborts an in-flight promote and ignores its late success after the account changes', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    let resolvePromote!: (value: NoteMaterialUpload) => void
    nativeApi.promote.mockImplementationOnce(() => new Promise<NoteMaterialUpload>((resolve) => {
      resolvePromote = resolve
    }))
    const view = page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await screen.findByRole('heading', { name: '发现内容冲突' })

    await userEvent.click(screen.getByRole('button', { name: '采用这份内容' }))
    await waitFor(() => expect(nativeApi.promote).toHaveBeenCalledOnce())
    const signal = nativeApi.promote.mock.calls[0]?.[2] as AbortSignal

    await testRouter.navigate('/native-notes')
    authState.userId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    view.rerender(<RouterProvider key={authState.userId} router={testRouter} />)
    await waitFor(() => expect(signal.aborted).toBe(true))
    expect(await screen.findByText('课堂笔记')).toBeTruthy()

    resolvePromote({
      ...material.upload,
      versionId: conflictVersionId,
      currentVersionId: conflictVersionId,
      isCurrent: true,
      hasConflict: false,
    })
    await Promise.resolve()
    await Promise.resolve()

    expect(testRouter.state.location.search).toBe('')
    expect(screen.queryByText(/已采用所选内容/)).toBeNull()
    expect(screen.getByText('课堂笔记')).toBeTruthy()
  })

  it('keeps candidate adoption disabled until its safe summary is loaded', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    let resolveCandidate!: (value: NoteMaterialVersion) => void
    nativeApi.version.mockImplementation((id: string) => id === conflictVersionId
      ? new Promise<NoteMaterialVersion>((resolve) => { resolveCandidate = resolve })
      : Promise.resolve(material))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await screen.findByRole('heading', { name: '发现内容冲突' })

    const adopt = screen.getByRole('button', { name: '采用这份内容' }) as HTMLButtonElement
    expect(adopt.disabled).toBe(true)
    expect(screen.getByText('另一份内容读取中，暂不能采用。')).toBeTruthy()
    expect(nativeApi.promote).not.toHaveBeenCalled()

    resolveCandidate(conflictMaterial)
    await waitFor(() => expect((screen.getByRole('button', { name: '采用这份内容' }) as HTMLButtonElement).disabled).toBe(false))
    expect(screen.getByText('冲突候选笔记')).toBeTruthy()
  })

  it('keeps candidate adoption disabled when its summary cannot be read', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    nativeApi.version.mockImplementation((id: string) => id === conflictVersionId
      ? Promise.reject(new ApiError('候选材料读取失败', 50304, 503))
      : Promise.resolve(material))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByText('候选材料读取失败')).toBeTruthy()
    expect((screen.getByRole('button', { name: '采用这份内容' }) as HTMLButtonElement).disabled).toBe(true)
    expect(screen.getByText(/内容暂未读取，暂不能采用/)).toBeTruthy()
    expect(nativeApi.promote).not.toHaveBeenCalled()
  })

  it('opens a conflict candidate for reading without silently promoting it to the current version', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload])
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await userEvent.click(await screen.findByRole('button', { name: /查看版本 .*冲突候选/ }))

    await waitFor(() => expect(nativeApi.version).toHaveBeenCalledWith(conflictVersionId, expect.any(AbortSignal)))
    expect((await screen.findByLabelText('笔记标题') as HTMLInputElement).value).toBe('冲突候选笔记')
    expect(screen.getByText(/这是一份历史版本，仅供查看/)).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).disabled).toBe(true)
    expect((screen.getByLabelText('确认保存到当前服务器') as HTMLInputElement).disabled).toBe(true)
    expect(screen.getByRole('button', { name: '明确设为当前版本' })).toBeTruthy()
    expect(nativeApi.promote).not.toHaveBeenCalled()
  })

  it('promotes a history version through the page handler and refreshes shared version state', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload, historyMaterial.upload])
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await userEvent.click(await screen.findByRole('button', { name: /查看版本 .*历史版/ }))

    const promoteButton = await screen.findByRole('button', { name: '明确设为当前版本' })
    const currentCalls = nativeApi.current.mock.calls.length
    const versionCalls = nativeApi.versions.mock.calls.length
    await userEvent.click(promoteButton)

    await waitFor(() => expect(nativeApi.promote).toHaveBeenCalledWith(
      historyVersionId,
      versionId,
      expect.any(AbortSignal),
    ))
    expect((await screen.findAllByText(/已采用所选内容/)).length).toBeGreaterThan(0)
    await waitFor(() => expect(nativeApi.current.mock.calls.length).toBeGreaterThan(currentCalls))
    await waitFor(() => expect(nativeApi.versions.mock.calls.length).toBeGreaterThan(versionCalls))
    expect(testRouter.state.location.search).toBe(`?note=${noteId}`)
  })

  it('refreshes shared version state and explains a stale history promotion', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload, historyMaterial.upload])
    nativeApi.promote.mockRejectedValue(new ApiError('服务器当前版本已变化', 40901, 409))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await userEvent.click(await screen.findByRole('button', { name: /查看版本 .*历史版/ }))

    const currentCalls = nativeApi.current.mock.calls.length
    const versionCalls = nativeApi.versions.mock.calls.length
    await userEvent.click(await screen.findByRole('button', { name: '明确设为当前版本' }))

    expect(await screen.findByText(/服务器拒绝了本次版本选择；已重新读取当前内容和冲突候选/)).toBeTruthy()
    await waitFor(() => expect(nativeApi.current.mock.calls.length).toBeGreaterThan(currentCalls))
    await waitFor(() => expect(nativeApi.versions.mock.calls.length).toBeGreaterThan(versionCalls))
    expect(screen.queryByText(/当前选用版本没有改变/)).toBeNull()
    expect(screen.queryByText(/已明确将此版本设为当前版本/)).toBeNull()
  })

  it('does not claim a history promotion changed anything when the result is unknown', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload, historyMaterial.upload])
    nativeApi.promote.mockRejectedValue(new ApiError('网关在确认前超时', 50401, 504))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await userEvent.click(await screen.findByRole('button', { name: /查看版本 .*历史版/ }))

    await userEvent.click(await screen.findByRole('button', { name: '明确设为当前版本' }))

    expect(await screen.findByText(/未确认本次选择是否成功，请刷新核对后再选择/)).toBeTruthy()
    expect(screen.queryByText(/当前选用版本没有改变/)).toBeNull()
    expect(screen.queryByText(/已明确将此版本设为当前版本/)).toBeNull()
  })

  it('disables the conflict entry while a history promotion is in flight', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload, historyMaterial.upload])
    let resolvePromote!: (value: NoteMaterialUpload) => void
    nativeApi.promote.mockImplementationOnce(() => new Promise<NoteMaterialUpload>((resolve) => {
      resolvePromote = resolve
    }))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await userEvent.click(await screen.findByRole('button', { name: /查看版本 .*历史版/ }))
    await screen.findByRole('heading', { name: '发现内容冲突' })

    const adopt = screen.getByRole('button', { name: '采用这份内容' }) as HTMLButtonElement
    await waitFor(() => expect(adopt.disabled).toBe(false))
    await userEvent.click(await screen.findByRole('button', { name: '明确设为当前版本' }))
    await waitFor(() => expect(nativeApi.promote).toHaveBeenCalledOnce())
    expect(adopt.disabled).toBe(true)
    await userEvent.click(adopt)
    expect(nativeApi.promote).toHaveBeenCalledOnce()

    resolvePromote({
      ...material.upload,
      versionId: historyVersionId,
      currentVersionId: historyVersionId,
      isCurrent: true,
      hasConflict: false,
    })
    expect((await screen.findAllByText(/已采用所选内容/)).length).toBeGreaterThan(0)
  })

  it('disables the history entry while a conflict promotion is in flight', async () => {
    nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [{ ...source, hasConflict: true }] })
    nativeApi.versions.mockResolvedValue([material.upload, conflictMaterial.upload, historyMaterial.upload])
    let resolvePromote!: (value: NoteMaterialUpload) => void
    nativeApi.promote.mockImplementationOnce(() => new Promise<NoteMaterialUpload>((resolve) => {
      resolvePromote = resolve
    }))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await userEvent.click(await screen.findByRole('button', { name: /查看版本 .*历史版/ }))
    await screen.findByRole('heading', { name: '发现内容冲突' })

    const adopt = screen.getByRole('button', { name: '采用这份内容' }) as HTMLButtonElement
    await waitFor(() => expect(adopt.disabled).toBe(false))
    await userEvent.click(screen.getByRole('button', { name: '采用这份内容' }))
    await waitFor(() => expect(nativeApi.promote).toHaveBeenCalledOnce())
    const promoteFromHistory = screen.getByRole('button', { name: '明确设为当前版本' }) as HTMLButtonElement
    expect(promoteFromHistory.disabled).toBe(true)
    await userEvent.click(promoteFromHistory)
    expect(nativeApi.promote).toHaveBeenCalledOnce()

    resolvePromote({
      ...material.upload,
      versionId: conflictVersionId,
      currentVersionId: conflictVersionId,
      isCurrent: true,
      hasConflict: false,
    })
    expect((await screen.findAllByText(/已采用所选内容/)).length).toBeGreaterThan(0)
  })

  it('shows version history read errors without hiding the editable current version', async () => {
    nativeApi.versions.mockRejectedValue(new ApiError('当前账号无权读取此笔记', 40301, 403))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByText('版本历史读取失败')).toBeTruthy()
    expect(screen.getByText(/当前账号无权读取此笔记/)).toBeTruthy()
    expect(await screen.findByRole('heading', { name: '继续写这篇笔记' })).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).disabled).toBe(false)
  })

  it('loads version history when the first current-version read fails', async () => {
    const historyUpload: NoteMaterialUpload = {
      ...material.upload,
      versionId: '77777777-7777-4777-8777-777777777777',
      isCurrent: false,
    }
    nativeApi.current.mockRejectedValueOnce(new ApiError('当前版本首次读取失败', 50301, 503))
    nativeApi.versions.mockResolvedValue([material.upload, historyUpload])
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect((await screen.findAllByText('当前版本读取失败')).length).toBeGreaterThan(0)
    expect(screen.getAllByText(/当前版本首次读取失败/).length).toBeGreaterThan(0)
    expect(await screen.findByRole('list', { name: '版本历史列表' })).toBeTruthy()
    expect(screen.getByText('历史版')).toBeTruthy()
    expect(screen.queryByText('版本历史读取失败')).toBeNull()
  })

  it('distinguishes pending, failed and truly empty history when current fails first', async () => {
    nativeApi.current.mockRejectedValueOnce(new ApiError('当前版本首次读取失败', 50301, 503))
    let resolveVersions!: (value: NoteMaterialUpload[]) => void
    nativeApi.versions.mockImplementationOnce(() => new Promise((resolve) => {
      resolveVersions = resolve
    }))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    await waitFor(() => expect(nativeApi.versions).toHaveBeenCalledOnce())
    expect((await screen.findAllByText('当前版本读取失败')).length).toBeGreaterThan(0)
    expect(screen.queryByText('还没有历史版本。')).toBeNull()
    expect(screen.queryByText('版本历史读取失败')).toBeNull()

    resolveVersions([])
    expect(await screen.findByText('还没有历史版本。')).toBeTruthy()
    expect(screen.getByText('0 个版本 · 0 个冲突候选')).toBeTruthy()
  })

  it('shows history read failure rather than an empty list when current fails first', async () => {
    nativeApi.current.mockRejectedValueOnce(new ApiError('当前版本首次读取失败', 50301, 503))
    nativeApi.versions.mockRejectedValueOnce(new ApiError('历史版本首次读取失败', 50302, 503))
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect((await screen.findAllByText('当前版本读取失败')).length).toBeGreaterThan(0)
    expect(await screen.findByText('版本历史读取失败')).toBeTruthy()
    expect(screen.getByText(/历史版本首次读取失败/)).toBeTruthy()
    expect(screen.queryByText('还没有历史版本。')).toBeNull()
  })

  it('keeps the loaded version history visible when refreshing the current version fails', async () => {
    const historyUpload: NoteMaterialUpload = {
      ...material.upload,
      versionId: '77777777-7777-4777-8777-777777777777',
      isCurrent: false,
    }
    nativeApi.versions.mockResolvedValue([material.upload, historyUpload])
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    expect(await screen.findByText('历史版')).toBeTruthy()
    const versionCalls = nativeApi.versions.mock.calls.length

    nativeApi.current.mockRejectedValueOnce(new ApiError('当前版本暂时不可读取', 50301, 503))
    await userEvent.click(screen.getByRole('button', { name: '刷新版本历史' }))

    expect((await screen.findAllByText('当前版本读取失败')).length).toBeGreaterThan(0)
    await waitFor(() => expect(nativeApi.versions.mock.calls.length).toBeGreaterThan(versionCalls))
    expect(screen.getByRole('list', { name: '版本历史列表' })).toBeTruthy()
    expect(screen.getByText('历史版')).toBeTruthy()
    expect(screen.queryByText('版本历史读取失败')).toBeNull()
  })

  it('shows an explicit empty version history instead of a blank panel', async () => {
    nativeApi.versions.mockResolvedValue([])
    page()
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))

    expect(await screen.findByText('还没有历史版本。')).toBeTruthy()
    expect(screen.getByText('0 个版本 · 0 个冲突候选')).toBeTruthy()
  })

  it('publishes a new noteId through Begin, binary parts, and complete without generated-contract changes', async () => {
    page()
    await userEvent.click(screen.getByRole('button', { name: /新建笔记/ }))
    expect(await screen.findByRole('heading', { name: '新建笔记' })).toBeTruthy()
    await userEvent.type(screen.getByLabelText('笔记标题'), '合成新笔记')
    await userEvent.clear(screen.getByLabelText('正文块 1'))
    await userEvent.type(screen.getByLabelText('正文块 1'), '正文与照片走同一固定版本')
    expect((screen.getAllByRole('button', { name: '保存笔记' })[0]! as HTMLButtonElement).disabled).toBe(true)
    await consentToStorage()
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)

    await waitFor(() => expect(nativeApi.complete).toHaveBeenCalledOnce())
    expect(nativeApi.begin).toHaveBeenCalledOnce()
    const body = nativeApi.begin.mock.calls[0]![0]
    expect(body.baseVersionId).toBeNull()
    expect(body.storageConsent).toBe(true)
    expect(body.noteId).not.toBe(noteId)
    expect(JSON.parse(body.inputJson).note).toMatchObject({
      id: body.noteId,
      title: '合成新笔记',
      blocks: [{ kind: 'markdown', text: '正文与照片走同一固定版本' }],
    })
    expect(nativeApi.uploadPart).toHaveBeenCalled()
    expect(nativeApi.complete).toHaveBeenCalledWith(body.versionId, expect.any(AbortSignal))
  })

  it('renders current-layer folders before notes and shows each note actual path', async () => {
    const parentId = '55555555-5555-4555-8555-555555555555'
    const childId = '66666666-6666-4666-8666-666666666666'
    const parent = {
      folderId: parentId,
      parentFolderId: null,
      name: '项目',
      createdAt: '2026-11-01T10:00:00Z',
      updatedAt: '2026-11-01T10:00:00Z',
    }
    const child = {
      ...parent,
      folderId: childId,
      parentFolderId: parentId,
      name: '子目录',
    }
    nativeApi.folders.mockResolvedValue([parent, child])
    nativeApi.directory.mockResolvedValue({
      folder: parent,
      path: [parent],
      folders: [child],
      total: 1,
      offset: 0,
      items: [{
        ...source,
        folderId: childId,
        folderPath: [parent, child],
      }],
    })

    page(`/native-notes?folder=${parentId}`)
    const childButton = await screen.findByRole('button', { name: '子目录' })
    const noteTitle = await screen.findByText('课堂笔记')
    expect(screen.getByText(/实际位置：项目 \/ 子目录/)).toBeTruthy()
    expect(childButton.compareDocumentPosition(noteTitle.closest('article')!) &
      Node.DOCUMENT_POSITION_FOLLOWING).not.toBe(0)
  })

  it('keeps the current folder when creating a note and moves a listed note by its stable id', async () => {
    const folderId = '55555555-5555-4555-8555-555555555555'
    const targetId = '66666666-6666-4666-8666-666666666666'
    const folder = {
      folderId,
      parentFolderId: null,
      name: '项目',
      createdAt: '2026-11-01T10:00:00Z',
      updatedAt: '2026-11-01T10:00:00Z',
    }
    const target = { ...folder, folderId: targetId, name: '目标' }
    nativeApi.folders.mockResolvedValue([folder, target])
    nativeApi.directory.mockResolvedValue({
      folder,
      path: [folder],
      folders: [],
      total: 0,
      offset: 0,
      items: [],
    })
    page(`/native-notes?folder=${folderId}`)

    await userEvent.click(screen.getAllByRole('button', { name: /新建笔记/ })[0]!)
    await userEvent.type(screen.getByLabelText('笔记标题'), '目录内新笔记')
    await userEvent.clear(screen.getByLabelText('正文块 1'))
    await userEvent.type(screen.getByLabelText('正文块 1'), '保存到当前目录')
    await consentToStorage()
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)

    await waitFor(() => expect(nativeApi.begin).toHaveBeenCalledOnce())
    const begin = nativeApi.begin.mock.calls[0]![0] as {
      noteId: string
      versionId: string
      folderId?: string | null
    }
    expect(begin.folderId).toBe(folderId)
    expect(testRouter.state.location.search).toContain(`folder=${folderId}`)

    nativeApi.directory.mockResolvedValue({
      folder,
      path: [folder],
      folders: [target],
      total: 1,
      offset: 0,
      items: [{
        ...source,
        noteId: begin.noteId,
        currentVersionId: begin.versionId,
        folderId,
        folderPath: [folder],
      }],
    })
    cleanup()
    page(`/native-notes?folder=${folderId}`)
    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    const reopened = document.querySelector(`[data-note-id="${begin.noteId}"]`)
    expect(reopened).toBeTruthy()

    const card = document.querySelector(`article[data-note-id="${begin.noteId}"]`)!
    fireEvent.contextMenu(card, { clientX: 24, clientY: 32 })
    await userEvent.click(await screen.findByRole('menuitem', { name: '移动笔记' }))
    const dialog = await screen.findByRole('dialog')
    await userEvent.selectOptions(within(dialog).getByLabelText('移动笔记到'), targetId)
    await userEvent.click(within(dialog).getByRole('button', { name: '移动笔记' }))
    await waitFor(() => expect(nativeApi.moveNote).toHaveBeenCalledWith(
      begin.noteId,
      targetId,
      expect.any(AbortSignal),
    ))
    expect(await screen.findByText(/已移动笔记/)).toBeTruthy()
  })

  it('creates, renames and moves folders through the real notes page', async () => {
    const folderId = '55555555-5555-4555-8555-555555555555'
    const folder = {
      folderId,
      parentFolderId: null,
      name: '项目',
      createdAt: '2026-11-01T10:00:00Z',
      updatedAt: '2026-11-01T10:00:00Z',
    }
    nativeApi.folders.mockResolvedValue([folder])
    nativeApi.directory.mockResolvedValue({
      folder,
      path: [folder],
      folders: [],
      total: 0,
      offset: 0,
      items: [],
    })
    page(`/native-notes?folder=${folderId}`)

    await userEvent.click(await screen.findByRole('button', { name: '新建文件夹' }))
    const createDialog = await screen.findByRole('dialog')
    await userEvent.type(within(createDialog).getByLabelText('新建文件夹名称'), '子目录')
    await userEvent.click(within(createDialog).getByRole('button', { name: '创建文件夹' }))
    await waitFor(() => expect(nativeApi.createFolder).toHaveBeenCalledWith({
      name: '子目录',
      parentFolderId: folderId,
      folderId: expect.any(String),
    }, expect.any(AbortSignal)))
    expect(await screen.findByText('已新建文件夹“子目录”。')).toBeTruthy()

    nativeApi.directory.mockResolvedValue({
      folder: null,
      path: [],
      folders: [folder],
      total: 0,
      offset: 0,
      items: [],
    })
    cleanup()
    page()
    const folderRow = await screen.findByRole('button', { name: '项目' })
    fireEvent.keyDown(folderRow, { key: 'F10', shiftKey: true })
    await userEvent.click(await screen.findByRole('menuitem', { name: '文件夹改名' }))
    const renameDialog = await screen.findByRole('dialog')
    const nameInput = within(renameDialog).getByLabelText('文件夹名称')
    await userEvent.clear(nameInput)
    await userEvent.type(nameInput, '项目改名')
    await userEvent.click(within(renameDialog).getByRole('button', { name: '保存名称' }))
    await waitFor(() => expect(nativeApi.renameFolder).toHaveBeenCalledWith(
      folderId,
      { name: '项目改名' },
      expect.any(AbortSignal),
    ))
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())

    fireEvent.contextMenu(await screen.findByRole('button', { name: '项目' }))
    await userEvent.click(await screen.findByRole('menuitem', { name: '移动文件夹' }))
    const cancelled = await screen.findByRole('dialog')
    await userEvent.click(within(cancelled).getByRole('button', { name: '取消' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    expect(nativeApi.moveFolder).not.toHaveBeenCalled()

    fireEvent.contextMenu(await screen.findByRole('button', { name: '项目' }))
    await userEvent.click(await screen.findByRole('menuitem', { name: '移动文件夹' }))
    const moveDialog = await screen.findByRole('dialog')
    await userEvent.selectOptions(within(moveDialog).getByLabelText('移动文件夹到'), '__root__')
    await userEvent.click(within(moveDialog).getByRole('button', { name: '移动文件夹' }))
    await waitFor(() => expect(nativeApi.moveFolder).toHaveBeenCalledWith(
      folderId,
      null,
      expect.any(AbortSignal),
    ))
  })

  it('restores focus to the real trigger after object menus and directory dialogs close', async () => {
    const folderId = '55555555-5555-4555-8555-555555555555'
    const folder = {
      folderId,
      parentFolderId: null,
      name: '项目',
      createdAt: '2026-11-01T10:00:00Z',
      updatedAt: '2026-11-01T10:00:00Z',
    }
    nativeApi.folders.mockResolvedValue([folder])
    nativeApi.directory.mockResolvedValue({
      folder: null,
      path: [],
      folders: [folder],
      total: 1,
      offset: 0,
      items: [{ ...source, folderId: null, folderPath: [] }],
    })
    page()

    const expectFocus = async (element: HTMLElement) => {
      await waitFor(() => expect(document.activeElement).toBe(element))
    }
    const openFolderMenu = async (row: HTMLElement) => {
      row.focus()
      fireEvent.keyDown(row, { key: 'F10', shiftKey: true })
      await screen.findByRole('menu')
    }

    const createButton = await screen.findByRole('button', { name: '新建文件夹' })
    createButton.focus()
    await userEvent.click(createButton)
    await screen.findByRole('dialog')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    await expectFocus(createButton)

    const folderRow = await screen.findByRole('button', { name: '项目' })
    await openFolderMenu(folderRow)
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(screen.queryByRole('menu')).toBeNull())
    await expectFocus(folderRow)

    await openFolderMenu(folderRow)
    await userEvent.click(await screen.findByRole('menuitem', { name: '文件夹改名' }))
    await screen.findByRole('dialog')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    await expectFocus(folderRow)

    await openFolderMenu(folderRow)
    await userEvent.click(await screen.findByRole('menuitem', { name: '移动文件夹' }))
    const moveFolderDialog = await screen.findByRole('dialog')
    await userEvent.click(within(moveFolderDialog).getByRole('button', { name: '取消' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    await expectFocus(folderRow)

    const noteCard = document.querySelector<HTMLElement>(`article[data-note-id="${noteId}"]`)
    expect(noteCard).toBeTruthy()
    const noteOpenButton = within(noteCard!).getAllByRole('button')[0] as HTMLButtonElement
    noteOpenButton.focus()
    fireEvent.keyDown(noteOpenButton, { key: 'F10', shiftKey: true })
    await screen.findByRole('menu')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(screen.queryByRole('menu')).toBeNull())
    await expectFocus(noteOpenButton)

    noteOpenButton.focus()
    fireEvent.keyDown(noteOpenButton, { key: 'F10', shiftKey: true })
    await userEvent.click(await screen.findByRole('menuitem', { name: '移动笔记' }))
    await screen.findByRole('dialog')
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    await expectFocus(noteOpenButton)
  })

  it('falls back to the directory toolbar when a moved folder leaves the current view', async () => {
    const projectId = '55555555-5555-4555-8555-555555555555'
    const archiveId = '66666666-6666-4666-8666-666666666666'
    const project = {
      folderId: projectId,
      parentFolderId: null,
      name: '项目',
      createdAt: '2026-11-01T10:00:00Z',
      updatedAt: '2026-11-01T10:00:00Z',
    }
    const archive = {
      folderId: archiveId,
      parentFolderId: null,
      name: '归档',
      createdAt: '2026-11-01T10:00:00Z',
      updatedAt: '2026-11-01T10:00:00Z',
    }
    let folders = [project, archive]
    let items: Array<typeof source & { folderId: string | null; folderPath: never[] }> =
      [{ ...source, folderId: null, folderPath: [] }]
    nativeApi.directory.mockImplementation(async () => ({
      folder: null,
      path: [],
      folders,
      total: items.length,
      offset: 0,
      items,
    }))
    nativeApi.folders.mockResolvedValue([project, archive])
    nativeApi.moveFolder.mockImplementation(async (folderId: string, parentFolderId: string | null) => {
      folders = [archive]
      items = []
      return { ...project, folderId, parentFolderId }
    })
    page()

    const fallback = await screen.findByRole('button', { name: '新建文件夹' })
    const projectRow = await screen.findByRole('button', { name: '项目' })
    projectRow.focus()
    fireEvent.keyDown(projectRow, { key: 'F10', shiftKey: true })
    await userEvent.click(await screen.findByRole('menuitem', { name: '移动文件夹' }))
    const dialog = await screen.findByRole('dialog')
    await userEvent.selectOptions(within(dialog).getByLabelText('移动文件夹到'), archiveId)
    await userEvent.click(within(dialog).getByRole('button', { name: '移动文件夹' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    await waitFor(() => expect(screen.queryByRole('button', { name: '项目' })).toBeNull())
    await waitFor(() => expect(document.activeElement).toBe(fallback))
  })

  it('falls back to the directory toolbar when a moved note leaves the current view', async () => {
    const archiveId = '66666666-6666-4666-8666-666666666666'
    const archive = {
      folderId: archiveId,
      parentFolderId: null,
      name: '归档',
      createdAt: '2026-11-01T10:00:00Z',
      updatedAt: '2026-11-01T10:00:00Z',
    }
    let items: Array<typeof source & { folderId: string | null; folderPath: never[] }> =
      [{ ...source, folderId: null, folderPath: [] }]
    nativeApi.directory.mockImplementation(async () => ({
      folder: null,
      path: [],
      folders: [archive],
      total: items.length,
      offset: 0,
      items,
    }))
    nativeApi.folders.mockResolvedValue([archive])
    nativeApi.moveNote.mockImplementation(async (movedNoteId: string, folderId: string | null) => {
      items = []
      return { noteId: movedNoteId, folderId, folderPath: [archive] }
    })
    page()

    const fallback = await screen.findByRole('button', { name: '新建文件夹' })
    await waitFor(() =>
      expect(document.querySelector(`article[data-note-id="${noteId}"]`)).toBeTruthy())
    const card = document.querySelector<HTMLElement>(`article[data-note-id="${noteId}"]`)!
    fireEvent.contextMenu(card)
    await userEvent.click(await screen.findByRole('menuitem', { name: '移动笔记' }))
    const dialog = await screen.findByRole('dialog')
    await userEvent.selectOptions(within(dialog).getByLabelText('移动笔记到'), archiveId)
    await userEvent.click(within(dialog).getByRole('button', { name: '移动笔记' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    await waitFor(() =>
      expect(document.querySelector(`article[data-note-id="${noteId}"]`)).toBeNull())
    await waitFor(() => expect(document.activeElement).toBe(fallback))
  })

  it('does not let a delayed rename response close a newer directory dialog', async () => {
    const folderId = '55555555-5555-4555-8555-555555555555'
    const folder = {
      folderId,
      parentFolderId: null,
      name: '项目',
      createdAt: '2026-11-01T10:00:00Z',
      updatedAt: '2026-11-01T10:00:00Z',
    }
    nativeApi.folders.mockResolvedValue([folder])
    nativeApi.directory.mockResolvedValue({
      folder: null,
      path: [],
      folders: [folder],
      total: 0,
      offset: 0,
      items: [],
    })
    let resolveRename!: (value: typeof folder) => void
    nativeApi.renameFolder.mockImplementation(() => new Promise((resolve) => {
      resolveRename = resolve
    }))
    page()

    const folderRow = await screen.findByRole('button', { name: '项目' })
    folderRow.focus()
    fireEvent.keyDown(folderRow, { key: 'F10', shiftKey: true })
    await userEvent.click(await screen.findByRole('menuitem', { name: '文件夹改名' }))
    const renameDialog = await screen.findByRole('dialog')
    await userEvent.type(within(renameDialog).getByLabelText('文件夹名称'), '改名')
    await userEvent.click(within(renameDialog).getByRole('button', { name: '保存名称' }))
    await waitFor(() => expect(nativeApi.renameFolder).toHaveBeenCalledOnce())
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
    await waitFor(() => expect(document.activeElement).toBe(folderRow))

    await userEvent.click(screen.getByRole('button', { name: '新建文件夹' }))
    const createDialog = await screen.findByRole('dialog')
    const nameInput = within(createDialog).getByLabelText('新建文件夹名称')
    await userEvent.type(nameInput, '新窗口名称')
    expect(document.activeElement).toBe(nameInput)

    resolveRename({ ...folder, name: '项目改名' })
    expect(await screen.findByText('已将文件夹改名为“项目改名”。')).toBeTruthy()
    expect(screen.getByRole('dialog')).toBeTruthy()
    expect(within(createDialog).getByLabelText('新建文件夹名称')).toBe(nameInput)
    expect((nameInput as HTMLInputElement).value).toBe('新窗口名称')
    expect(document.activeElement).toBe(nameInput)
  })

  it('publishes a selected photo in the same frozen manifest as the Markdown body', async () => {
    page()
    await userEvent.click(await screen.findByRole('button', { name: /新建笔记/ }))
    await userEvent.type(screen.getByLabelText('笔记标题'), '混合材料笔记')
    await userEvent.clear(screen.getByLabelText('正文块 1'))
    await userEvent.type(screen.getByLabelText('正文块 1'), '照片与正文一起冻结')
    await consentToStorage()
    const photo = new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1, 2, 3])], 'board.png', { type: 'image/png' })
    await userEvent.upload(screen.getByLabelText('添加照片'), photo)
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)

    await waitFor(() => expect(nativeApi.complete).toHaveBeenCalledOnce())
    const body = nativeApi.begin.mock.calls[0]![0]
    const manifest = JSON.parse(body.manifestJson) as {
      files: Array<{ kind: string; blockId?: string; sha256: string }>
    }
    const photoFile = manifest.files.find((file) => file.kind === 'Photo')
    expect(photoFile).toMatchObject({
      kind: 'Photo',
      blockId: expect.any(String),
      sha256: expect.stringMatching(/^[0-9a-f]{64}$/),
    })
    expect(JSON.parse(body.inputJson).note.blocks).toContainEqual(expect.objectContaining({
      kind: 'photo',
      assetId: expect.any(String),
      sha256: photoFile?.sha256,
    }))
  })

  it('publishes authored handwriting vectors and a matching preview in one fixed version', async () => {
    const context = {
      arc: vi.fn(), beginPath: vi.fn(), fill: vi.fn(), fillRect: vi.fn(),
      lineTo: vi.fn(), moveTo: vi.fn(), stroke: vi.fn(),
    }
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(context as unknown as CanvasRenderingContext2D)
    vi.spyOn(HTMLCanvasElement.prototype, 'toBlob').mockImplementation((callback) => {
      callback(new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1])], { type: 'image/png' }))
    })
    page()
    await userEvent.click(screen.getByRole('button', { name: /新建笔记/ }))
    await userEvent.type(screen.getByLabelText('笔记标题'), '笔迹往返')
    await consentToStorage()
    await userEvent.click(screen.getByRole('button', { name: '添加手写卡片' }))

    const canvas = screen.getByTestId('ink-canvas')
    fireEvent.pointerDown(canvas, { pointerId: 1, pointerType: 'pen', isPrimary: true, clientX: 20, clientY: 30, pressure: 0.5 })
    fireEvent.pointerMove(canvas, { pointerId: 1, pointerType: 'pen', isPrimary: true, clientX: 80, clientY: 90, pressure: 0.8 })
    fireEvent.pointerUp(canvas, { pointerId: 1, pointerType: 'pen', isPrimary: true })
    await userEvent.click(screen.getByRole('button', { name: '保存手写' }))
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)

    await waitFor(() => expect(nativeApi.complete).toHaveBeenCalledOnce())
    const body = nativeApi.begin.mock.calls[0]![0]
    const vector = JSON.parse(body.inputJson).note.blocks.find((block: { kind: string }) => block.kind === 'ink')
    const preview = JSON.parse(body.manifestJson).files.find((file: { kind: string }) => file.kind === 'InkPreview')
    expect(vector.ink).toMatchObject({
      width: 320,
      height: 240,
      strokes: [{ points: [{ x: 20, y: 30 }, { x: 80, y: 90 }] }],
    })
    expect(preview).toMatchObject({ kind: 'InkPreview', blockId: vector.id, sizeBytes: 5 })
    expect(nativeApi.uploadPart).toHaveBeenCalled()
  })

  it('does not apply a late preview save to a newly opened ink block', async () => {
    const preview = new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1])], { type: 'image/png' })
    let deferNextPreview = false
    let finishDeferredPreview: ((blob: Blob | null) => void) | undefined
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue({
      arc: vi.fn(), beginPath: vi.fn(), fill: vi.fn(), fillRect: vi.fn(),
      lineTo: vi.fn(), moveTo: vi.fn(), stroke: vi.fn(),
    } as unknown as CanvasRenderingContext2D)
    vi.spyOn(HTMLCanvasElement.prototype, 'toBlob').mockImplementation((callback) => {
      if (deferNextPreview) {
        deferNextPreview = false
        finishDeferredPreview = callback
        return
      }
      callback(preview)
    })
    page()
    await userEvent.click(screen.getByRole('button', { name: /新建笔记/ }))

    async function addInkStroke(x: number) {
      await userEvent.click(screen.getByRole('button', { name: '添加手写卡片' }))
      const canvas = screen.getByTestId('ink-canvas')
      fireEvent.pointerDown(canvas, { pointerId: x, pointerType: 'pen', isPrimary: true, clientX: x, clientY: 20, pressure: 0.5 })
      fireEvent.pointerMove(canvas, { pointerId: x, pointerType: 'pen', isPrimary: true, clientX: x + 20, clientY: 40, pressure: 0.8 })
      fireEvent.pointerUp(canvas, { pointerId: x, pointerType: 'pen', isPrimary: true })
      await userEvent.click(screen.getByRole('button', { name: '保存手写' }))
    }

    await addInkStroke(20)
    await addInkStroke(60)
    const editButtons = screen.getAllByRole('button', { name: /编辑手写卡片/ })
    expect(editButtons).toHaveLength(2)

    await userEvent.click(editButtons[0]!)
    const firstCanvas = screen.getByTestId('ink-canvas')
    fireEvent.pointerDown(firstCanvas, { pointerId: 90, pointerType: 'pen', isPrimary: true, clientX: 30, clientY: 60, pressure: 0.5 })
    fireEvent.pointerMove(firstCanvas, { pointerId: 90, pointerType: 'pen', isPrimary: true, clientX: 50, clientY: 80, pressure: 0.8 })
    fireEvent.pointerUp(firstCanvas, { pointerId: 90, pointerType: 'pen', isPrimary: true })
    deferNextPreview = true
    await userEvent.click(screen.getByRole('button', { name: '保存手写' }))
    await waitFor(() => expect(finishDeferredPreview).toBeTypeOf('function'))

    await userEvent.click(screen.getByRole('button', { name: '取消' }))
    await userEvent.click(screen.getByRole('button', { name: /编辑手写卡片 2/ }))
    finishDeferredPreview!(preview)
    await new Promise((resolve) => setTimeout(resolve, 0))
    expect(screen.getByTestId('ink-canvas-editor')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '取消' }))
    await userEvent.click(screen.getByRole('button', { name: /编辑手写卡片 2/ }))
    expect(screen.getByTestId('ink-canvas').querySelectorAll('path')).toHaveLength(1)
  })

  it('imports an Android package into a local draft and still requires server-storage consent', async () => {
    const packageBundle = await buildMaterialBundle({
      versionId: '88888888-8888-4888-8888-888888888888',
      noteId: '99999999-9999-4999-8999-999999999999',
      baseVersionId: null,
      revision: 4,
      title: '从 Android 导入',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [
        { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', kind: 'markdown', text: '混排正文' },
        {
          id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
          kind: 'photo',
          assetId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
          mimeType: 'image/png',
          bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
        },
        {
          id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
          kind: 'ink',
          ink: { width: 320, height: 240, strokes: [{ width: 2, points: [{ x: 12, y: 18, pressure: 0.7 }] }] },
          bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
        },
      ],
    })
    const archive = await exportAndroidNotePackage(packageBundle)
    page()
    const zipFile = new File([archive as BlobPart], 'android-note.zip', { type: 'application/zip' })
    await userEvent.upload(screen.getByLabelText('选择 Android 笔记包'), zipFile)

    expect(await screen.findByRole('heading', { name: '新建笔记' })).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('从 Android 导入')
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toBe('混排正文')
    expect(screen.getByAltText('正文照片 2').getAttribute('src')).toBe('blob:synthetic-note-image')
    expect(screen.getByAltText('手写卡片 3').getAttribute('src')).toBe('blob:synthetic-note-image')
    expect(await screen.findByText(/尚未上传；保存时仍需明确确认服务器存储/)).toBeTruthy()
    expect((screen.getByLabelText('确认保存到当前服务器') as HTMLInputElement).checked).toBe(false)
    expect(nativeApi.begin).not.toHaveBeenCalled()

    await consentToStorage()
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)
    await waitFor(() => expect(nativeApi.complete).toHaveBeenCalledOnce())
    const body = nativeApi.begin.mock.calls[0]![0]
    expect(body.baseVersionId).toBeNull()
    expect(JSON.parse(body.inputJson).note.blocks.map((block: { kind: string }) => block.kind)).toEqual(['markdown', 'photo', 'ink'])
  })

  it('keeps the dirty draft when a note switch is cancelled and warns before unload', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
    page()
    await screen.findByText('课堂笔记')
    await userEvent.click(screen.getByRole('button', { name: /新建笔记/ }))
    await userEvent.type(screen.getByLabelText('笔记标题'), '不可静默丢弃')

    const unload = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(unload)
    expect(unload.defaultPrevented).toBe(true)

    await userEvent.click(screen.getByText('课堂笔记').closest('button')!)
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('当前编辑内容尚未保存'))
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('不可静默丢弃')
    expect(screen.getByRole('heading', { name: '新建笔记' })).toBeTruthy()
  })

  it('blocks route navigation while dirty and keeps the editor when cancelled', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
    page()
    await userEvent.click(await screen.findByRole('button', { name: /新建笔记/ }))
    await userEvent.type(screen.getByLabelText('笔记标题'), '路由切换前先确认')

    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await waitFor(() => expect(confirm).toHaveBeenCalledWith(expect.stringContaining('当前编辑内容尚未保存')))
    expect(screen.queryByText('处理页')).toBeNull()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('路由切换前先确认')
  })

  it('guards route changes during ink input and keeps completed ink edits dirty after closing', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
    page()
    await userEvent.click(await screen.findByRole('button', { name: /新建笔记/ }))
    await userEvent.click(screen.getByRole('button', { name: '添加手写卡片' }))

    fireEvent.pointerDown(screen.getByTestId('ink-canvas'), {
      pointerId: 14,
      pointerType: 'pen',
      isPrimary: true,
      clientX: 18,
      clientY: 22,
      pressure: 0.6,
    })
    expect((screen.getAllByRole('button', { name: '保存笔记' })[0]! as HTMLButtonElement).disabled).toBe(true)

    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await waitFor(() => expect(confirm).toHaveBeenCalledWith(expect.stringContaining('当前编辑内容尚未保存')))
    expect(screen.queryByText('处理页')).toBeNull()

    fireEvent.pointerMove(screen.getByTestId('ink-canvas'), {
      pointerId: 14,
      pointerType: 'pen',
      isPrimary: true,
      clientX: 60,
      clientY: 72,
      pressure: 0.8,
    })
    fireEvent.pointerUp(screen.getByTestId('ink-canvas'), { pointerId: 14, pointerType: 'pen', isPrimary: true })
    await userEvent.click(screen.getByRole('button', { name: '取消' }))
    await userEvent.click(await screen.findByText('课堂笔记').then((node) => node.closest('button')!))
    await waitFor(() => expect(confirm).toHaveBeenCalledTimes(2))
    expect(screen.queryByText('处理页')).toBeNull()
    expect(screen.getByRole('heading', { name: '新建笔记' })).toBeTruthy()
  })

  it('keeps failed-save content dirty so the next switch requires confirmation', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
    nativeApi.begin.mockRejectedValueOnce(new Error('合成网络失败'))
    page()
    await screen.findByText('课堂笔记')
    await userEvent.click(screen.getByRole('button', { name: /新建笔记/ }))
    await userEvent.type(screen.getByLabelText('笔记标题'), '保存失败仍在内存')
    await consentToStorage()
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)
    expect(await screen.findByText(/合成网络失败/)).toBeTruthy()

    await userEvent.click(screen.getByText('课堂笔记').closest('button')!)
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('当前编辑内容尚未保存'))
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('保存失败仍在内存')
  })

  it('restores the local draft after reload and never labels it as server-synced', async () => {
    const view = page()
    await userEvent.click((await screen.findByText('课堂笔记')).closest('button')!)
    const title = await screen.findByLabelText('笔记标题') as HTMLInputElement
    await userEvent.clear(title)
    await userEvent.type(title, '刷新后仍要保留')
    const body = screen.getByLabelText('正文块 1') as HTMLTextAreaElement
    await userEvent.clear(body)
    await userEvent.type(body, '保存在本机，而不是服务器')

    window.dispatchEvent(new Event('pagehide'))
    const key = noteDraftStorageKey({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    })!
    await waitFor(() => expect(localStorage.getItem(key)).toContain('刷新后仍要保留'))
    view.unmount()

    page(`/native-notes?note=${noteId}`)
    expect(await screen.findByText('已恢复本机未提交草稿')).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('刷新后仍要保留')
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toContain('保存在本机，而不是服务器')
    expect(screen.getAllByText('有未保存更改').length).toBeGreaterThan(0)
    expect(screen.queryByText('无未保存更改')).toBeNull()
    expect(screen.queryByText('正文已同步。')).toBeNull()
  })

  it('restores locatable new photo and ink drafts without a missing-local-draft warning', async () => {
    saveNoteDraft({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    }, {
      title: '照片和手写都在本机',
      blocks: [
        { kind: 'markdown', id: blockId, text: '# 第一课\n\n保留原文。' },
        {
          kind: 'photo',
          id: '55555555-5555-4555-8555-555555555555',
          assetId: 'asset-photo-new',
          mimeType: 'image/png',
          bytes: new Uint8Array([1, 2, 3]),
        },
        {
          kind: 'ink',
          id: '66666666-6666-4666-8666-666666666666',
          ink: { width: 320, height: 240, strokes: [] },
          bytes: new Uint8Array([4, 5, 6]),
        },
      ],
      baseVersionId: versionId,
    })

    page(`/native-notes?note=${noteId}`)
    expect(await screen.findByText('已恢复本机未提交草稿')).toBeTruthy()
    expect((await screen.findByAltText(/正文照片/)).getAttribute('src')).toContain('blob:')
    expect(await screen.findByAltText(/手写卡片/)).toBeTruthy()
    expect(screen.queryByText(/未写入本机草稿/)).toBeNull()
    expect(screen.queryByText(/超过本机存储范围/)).toBeNull()
  })

  it('keeps the missing-original-attachment warning for a genuinely incomplete draft', async () => {
    saveNoteDraft({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    }, {
      title: '原附件无法还原',
      blocks: [
        { kind: 'markdown', id: blockId, text: '# 第一课\n\n保留原文。' },
        {
          kind: 'photo',
          id: '88888888-8888-4888-8888-888888888888',
          assetId: 'asset-photo-saved-missing',
          mimeType: 'image/png',
          sha256: 'b'.repeat(64),
          fileIndex: 1,
          bytes: new Uint8Array([7, 8, 9]),
        },
      ],
      baseVersionId: versionId,
    })

    page(`/native-notes?note=${noteId}`)
    expect(await screen.findByText('已恢复本机未提交草稿')).toBeTruthy()
    expect(await screen.findByText('已恢复标题和正文；1 个原版本附件无法从固定版本还原，请核对后再保存。')).toBeTruthy()
    expect(screen.queryByText(/个新附件/)).toBeNull()
  })

  it('does not restore another owner draft for the same note id', async () => {
    const view = page()
    await userEvent.click((await screen.findByText('课堂笔记')).closest('button')!)
    await userEvent.type(await screen.findByLabelText('笔记标题'), '只属于账号 A')
    window.dispatchEvent(new Event('pagehide'))
    const ownerAKey = noteDraftStorageKey({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    })!
    await waitFor(() => expect(localStorage.getItem(ownerAKey)).toContain('只属于账号 A'))
    view.unmount()

    authState.userId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    page(`/native-notes?note=${noteId}`)
    expect((await screen.findByLabelText('笔记标题') as HTMLInputElement).value).toBe('课堂笔记')
    expect(screen.queryByText('已恢复本机未提交草稿')).toBeNull()
    expect(noteDraftStorageKey({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    })).not.toBe(ownerAKey)
  })

  it('keeps the draft after an upload failure and restores it for retry', async () => {
    nativeApi.clone.mockRejectedValueOnce(new Error('合成上传中断'))
    const view = page()
    await userEvent.click((await screen.findByText('课堂笔记')).closest('button')!)
    const title = await screen.findByLabelText('笔记标题') as HTMLInputElement
    await userEvent.clear(title)
    await userEvent.type(title, '上传失败也不能丢')
    await consentToStorage()
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)

    expect(await screen.findByText(/合成上传中断/)).toBeTruthy()
    expect(screen.getByRole('button', { name: '重试同一提交' })).toBeTruthy()
    const card = within((await screen.findByText('课堂笔记')).closest('article')!)
    expect(card.getByText('同步需重试')).toBeTruthy()
    expect(card.queryByText('正文已同步')).toBeNull()
    await userEvent.click(card.getByRole('button', { name: '展开 课堂笔记 的处理详情' }))
    expect(card.getByText('合成上传中断')).toBeTruthy()
    expect(card.getByRole('link', { name: '查看保存与同步' }).getAttribute('href')).toBe('#note-save-heading')
    const key = noteDraftStorageKey({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    })!
    await waitFor(() => expect(localStorage.getItem(key)).toContain('上传失败也不能丢'))
    view.unmount()

    page(`/native-notes?note=${noteId}`)
    expect(await screen.findByText('已恢复本机未提交草稿')).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('上传失败也不能丢')
  })

  it('keeps the loaded editor and local draft when a version refresh fails', async () => {
    page()
    await userEvent.click((await screen.findByText('课堂笔记')).closest('button')!)
    const title = await screen.findByLabelText('笔记标题') as HTMLInputElement
    await userEvent.clear(title)
    await userEvent.type(title, '刷新失败仍在编辑器')
    window.dispatchEvent(new Event('pagehide'))

    nativeApi.current.mockRejectedValueOnce(new ApiError('合成当前版本刷新失败', 50301, 503))
    nativeApi.version.mockRejectedValueOnce(new ApiError('合成材料刷新失败', 50302, 503))
    await userEvent.click(screen.getByRole('button', { name: '刷新版本历史' }))

    expect(await screen.findByText('笔记刷新失败，本机草稿已保留')).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('刷新失败仍在编辑器')
    expect(localStorage.getItem(noteDraftStorageKey({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    })!)).toContain('刷新失败仍在编辑器')
  })

  it('keeps the reading editor mounted while a newer current version loads', async () => {
    const nextVersionId = '55555555-5555-4555-8555-555555555555'
    const nextInput = JSON.parse(inputJson) as {
      id: string
      note: { revision: number; blocks: Array<{ id: string; text: string }> }
    }
    nextInput.id = nextVersionId
    nextInput.note.revision = 1
    nextInput.note.blocks[0].text = '# 第一课\n\n保留原文。版本已更新。'
    const nextManifest = JSON.parse(material.manifestJson) as { versionId: string; revision: number }
    nextManifest.versionId = nextVersionId
    nextManifest.revision = 1
    const nextMaterial: NoteMaterialVersion = {
      ...material,
      inputJson: JSON.stringify(nextInput),
      manifestJson: JSON.stringify(nextManifest),
      upload: {
        ...material.upload,
        versionId: nextVersionId,
        baseVersionId: versionId,
        currentVersionId: nextVersionId,
      },
    }
    let resolveNextMaterial!: (value: NoteMaterialVersion) => void

    page(`/native-notes?note=${noteId}`)
    expect(await screen.findByLabelText('笔记标题')).toBeTruthy()
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value)
      .toContain('保留原文')

    nativeApi.current.mockResolvedValue(nextMaterial)
    nativeApi.versions.mockResolvedValue([nextMaterial.upload, material.upload])
    nativeApi.version.mockImplementation((id: string) =>
      id === nextVersionId
        ? new Promise<NoteMaterialVersion>((resolve) => { resolveNextMaterial = resolve })
        : Promise.resolve(material))

    await userEvent.click(screen.getByRole('button', { name: '刷新版本历史' }))
    await waitFor(() => expect(nativeApi.version).toHaveBeenCalledWith(nextVersionId, expect.any(AbortSignal)))

    // The old reader stays mounted while the new version is in flight; a
    // skeleton here would collapse the page and lose the scroll anchor.
    expect(screen.queryByText('正在核对固定材料、正文块和图片原字节…')).toBeNull()
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value)
      .toContain('保留原文')

    resolveNextMaterial(nextMaterial)
    await waitFor(() => expect(
      (screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value,
    ).toContain('版本已更新'))
  })

  it('does not silently replace a local draft whose base version is older than the server', async () => {
    saveNoteDraft({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    }, {
      title: '旧版本本机草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '旧版本正文' }],
      baseVersionId: 'older-version',
    })

    page(`/native-notes?note=${noteId}`)
    expect(await screen.findByText('本机草稿基于旧版本，未自动载入')).toBeTruthy()
    expect((await screen.findByLabelText('笔记标题') as HTMLInputElement).value).toBe('课堂笔记')
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toBe('# 第一课\n\n保留原文。')

    const title = screen.getByLabelText('笔记标题') as HTMLInputElement
    await userEvent.clear(title)
    await userEvent.type(title, '没有覆盖旧草稿槽')
    window.dispatchEvent(new Event('pagehide'))
    const raw = localStorage.getItem(noteDraftStorageKey({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    })!) ?? ''
    expect(raw).toContain('旧版本本机草稿')
    expect(raw).not.toContain('没有覆盖旧草稿槽')
  })

  it('keeps an older local draft when the current server version is saved', async () => {
    saveNoteDraft({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    }, {
      title: '旧版本本机草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '旧版本正文' }],
      baseVersionId: 'older-version',
    })

    page(`/native-notes?note=${noteId}`)
    expect(await screen.findByText('本机草稿基于旧版本，未自动载入')).toBeTruthy()
    await consentToStorage()
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)
    await waitFor(() => expect(nativeApi.complete).toHaveBeenCalledOnce())

    const raw = localStorage.getItem(noteDraftStorageKey({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    })!) ?? ''
    expect(raw).toContain('旧版本本机草稿')
    expect(raw).toContain('旧版本正文')
  })

  it('clears the persisted draft only after the server save receipt', async () => {
    let resolveComplete!: (upload: NoteMaterialUpload) => void
    nativeApi.complete.mockImplementationOnce(() => new Promise<NoteMaterialUpload>((resolve) => {
      resolveComplete = resolve
    }))
    page()
    await userEvent.click((await screen.findByText('课堂笔记')).closest('button')!)
    const title = await screen.findByLabelText('笔记标题') as HTMLInputElement
    await userEvent.clear(title)
    await userEvent.type(title, '保存成功后清理本机草稿')
    window.dispatchEvent(new Event('pagehide'))
    const key = noteDraftStorageKey({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    })!
    await waitFor(() => expect(localStorage.getItem(key)).toContain('保存成功后清理本机草稿'))

    await consentToStorage()
    const saveButton = screen.getAllByRole('button', { name: '保存笔记' })[0] as HTMLButtonElement
    expect(saveButton.disabled).toBe(false)
    await userEvent.click(saveButton)
    await waitFor(() => expect(nativeApi.complete).toHaveBeenCalledOnce())
    expect(localStorage.getItem(key)).toContain('保存成功后清理本机草稿')
    resolveComplete(completeMaterialUpload(nativeApi.complete.mock.calls[0]![0] as string))
    await waitFor(() => expect(localStorage.getItem(key)).toBeNull())
  })

  it('recovers an unsaved new-note draft from the library after refresh', async () => {
    const view = page()
    await userEvent.click(await screen.findByRole('button', { name: /新建笔记/ }))
    await userEvent.type(screen.getByLabelText('笔记标题'), '刷新后新建草稿')
    await userEvent.type(screen.getByLabelText('正文块 1'), '新笔记正文也要保留')
    window.dispatchEvent(new Event('pagehide'))
    view.unmount()

    page()
    const recover = await screen.findAllByRole('button', { name: /继续编辑/ })
    expect(recover.length).toBeGreaterThan(0)
    await userEvent.click(recover[0]!)
    expect((await screen.findByLabelText('笔记标题') as HTMLInputElement).value).toBe('刷新后新建草稿')
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toBe('新笔记正文也要保留')
    expect(screen.getByText('已从当前浏览器恢复未提交草稿。内容尚未保存到服务器。')).toBeTruthy()
  })

  it('restores a root draft into root when reopened from a named folder and keeps root on first save', async () => {
    const folderId = '55555555-5555-4555-8555-555555555555'
    const folder = {
      folderId,
      parentFolderId: null,
      name: '项目',
      createdAt: '2026-11-01T10:00:00Z',
      updatedAt: '2026-11-01T10:00:00Z',
    }
    nativeApi.folders.mockResolvedValue([folder])
    nativeApi.directory.mockImplementation(async (
      requestedFolderId: string | null,
      _includeDescendants: boolean,
      offset: number,
      limit: number,
    ) => {
      if (requestedFolderId === folderId) {
        return { folder, path: [folder], folders: [], total: 0, offset, items: [] }
      }
      const page = await nativeApi.notes(offset, limit)
      return { folder: null, path: [], folders: [], ...page }
    })

    const view = page()
    await userEvent.click(await screen.findByRole('button', { name: /新建笔记/ }))
    await userEvent.type(screen.getByLabelText('笔记标题'), '根目录草稿')
    await userEvent.type(screen.getByLabelText('正文块 1'), '根目录正文')
    window.dispatchEvent(new Event('pagehide'))
    const [summary] = listNoteDrafts(authState.userId, window.location.origin)
    expect(summary).toBeTruthy()
    expect(JSON.parse(localStorage.getItem(summary!.storageKey)!)).toMatchObject({ folderId: null })
    view.unmount()

    page(`/native-notes?folder=${folderId}`)
    await screen.findByRole('heading', { name: '项目' })
    const draftRow = await waitFor(() => {
      const row = document.querySelector(`[data-draft-note-id="${summary!.draft.binding.noteId}"]`)
      expect(row).toBeTruthy()
      return row as HTMLElement
    })
    await userEvent.click(within(draftRow).getByRole('button', { name: /继续编辑/ }))
    await waitFor(() => expect(testRouter.state.location.search).not.toContain(`folder=${folderId}`))
    expect(await screen.findByRole('heading', { name: '根目录' })).toBeTruthy()
    expect((await screen.findByLabelText('笔记标题') as HTMLInputElement).value).toBe('根目录草稿')

    await consentToStorage()
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)
    await waitFor(() => expect(nativeApi.begin).toHaveBeenCalledOnce())
    const body = nativeApi.begin.mock.calls[0]![0] as { folderId?: string | null }
    expect(body.folderId).toBeUndefined()
  })

  it('aborts the previous upload closure before it can send later parts after a switch', async () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    let resolveBegin!: (value: NoteMaterialUpload) => void
    let beginSignal: AbortSignal | undefined
    nativeApi.begin.mockImplementationOnce((_body: { versionId: string; noteId: string }, signal?: AbortSignal) => {
      beginSignal = signal
      return new Promise<NoteMaterialUpload>((resolve) => {
        resolveBegin = resolve
      })
    })
    page()
    await screen.findByText('课堂笔记')
    await userEvent.click(screen.getByRole('button', { name: /新建笔记/ }))
    await userEvent.type(screen.getByLabelText('笔记标题'), '切换前正在上传')
    await consentToStorage()
    await userEvent.click(screen.getAllByRole('button', { name: '保存笔记' })[0]!)
    await waitFor(() => expect(nativeApi.begin).toHaveBeenCalledOnce())

    const body = nativeApi.begin.mock.calls[0]![0] as { versionId: string; noteId: string }
    await userEvent.click(screen.getByText('课堂笔记').closest('button')!)
    await screen.findByRole('heading', { name: '继续写这篇笔记' })
    await waitFor(() => expect(beginSignal?.aborted).toBe(true))

    resolveBegin({
      ...material.upload,
      versionId: body.versionId,
      noteId: body.noteId,
      phase: 'Uploading',
      files: [],
    })
    await waitFor(() => expect(nativeApi.uploadPart).not.toHaveBeenCalled())
    expect(nativeApi.complete).not.toHaveBeenCalled()
  })

  it('shows title, last modification time, cumulative recording duration and per-note processing states', async () => {
    page()
    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    expect(screen.getByText(/创建 10-20/)).toBeTruthy()
    expect(screen.getByText(/最后编辑 10-31/)).toBeTruthy()
    expect(screen.getByText('1 段录音 · 1 分 5 秒')).toBeTruthy()
    expect(screen.getByText('正文已同步')).toBeTruthy()
    expect(screen.getByText('处理完成')).toBeTruthy()
    expect(screen.getByText('上传完成')).toBeTruthy()
    expect(screen.getByText('转写：已完成')).toBeTruthy()
    expect(screen.getByText('整理：已完成')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '展开 课堂笔记 的处理详情' }))
    expect(screen.getByText('创建')).toBeTruthy()
    expect(screen.getByText('最后编辑')).toBeTruthy()
    expect(screen.getByText('上传开始')).toBeTruthy()
    expect(screen.getByText('转写任务更新')).toBeTruthy()
    expect(screen.getByText('整理任务更新')).toBeTruthy()
  })

  it('keeps upload, transcription, organization and conflict state attached to each note', async () => {
    const completedId = '55555555-5555-4555-8555-555555555555'
    const runningId = '66666666-6666-4666-8666-666666666666'
    const completed = {
      ...source,
      noteId: completedId,
      title: '已完成笔记',
      lastModifiedAt: '2026-11-03T10:00:00Z',
    }
    const running = {
      ...source,
      noteId: runningId,
      title: '处理中笔记',
      hasConflict: true,
      lastModifiedAt: '2026-11-02T10:00:00Z',
      processing: {
        ...source.processing,
        state: 'Processing' as const,
        transcriptionState: 'Running' as const,
        organizationState: 'WaitingForAsr' as const,
        transcriptionUpdatedAt: '2026-11-02T10:03:00Z',
        organizationUpdatedAt: null,
      },
    }
    nativeApi.notes.mockResolvedValue({ total: 2, offset: 0, items: [running, completed] })
    page()

    expect(await screen.findByText('已完成笔记')).toBeTruthy()
    const completedCard = document.querySelector(`[data-note-id="${completedId}"]`) as HTMLElement
    const runningCard = document.querySelector(`[data-note-id="${runningId}"]`) as HTMLElement
    expect(within(completedCard).getByText('正文已同步')).toBeTruthy()
    expect(within(completedCard).getByText('处理完成')).toBeTruthy()
    expect(within(completedCard).getByText('转写：已完成')).toBeTruthy()
    expect(within(completedCard).getByText('整理：已完成')).toBeTruthy()
    expect(within(runningCard).getByText('有待处理冲突')).toBeTruthy()
    expect(within(runningCard).getByText('处理中')).toBeTruthy()
    expect(within(runningCard).getByText('转写：进行中')).toBeTruthy()
    expect(within(runningCard).getByText('整理：等待转写')).toBeTruthy()
    expect(within(runningCard).queryByText('转写：已完成')).toBeNull()
    expect(within(completedCard).queryByText('有待处理冲突')).toBeNull()
  })

  it('keeps a scoped draft pending alongside a processing failure and removes synced wording offline', async () => {
    const pendingNote = {
      ...source,
      processing: {
        ...source.processing,
        state: 'NeedsAttention' as const,
        organizationState: 'NeedsAttention' as const,
      },
    }
    const otherNote = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '另一篇笔记',
      processing: { ...source.processing, state: 'Processing' as const },
    }
    nativeApi.notes.mockResolvedValue({ total: 2, offset: 0, items: [pendingNote, otherNote] })
    const draft = { title: '本机改动', blocks: [{ kind: 'markdown' as const, id: blockId, text: '待同步正文' }], baseVersionId: versionId }
    expect(saveNoteDraft({ ownerId: authState.userId, serverBinding: window.location.origin, noteId }, draft).ok).toBe(true)
    expect(saveNoteDraft({ ownerId: 'another-owner', serverBinding: window.location.origin, noteId: otherNote.noteId }, draft).ok).toBe(true)
    const online = vi.spyOn(window.navigator, 'onLine', 'get').mockReturnValue(true)

    page()
    const pending = within((await screen.findByText('课堂笔记')).closest('article')!)
    const synced = within(screen.getByText('另一篇笔记').closest('article')!)
    expect(pending.getByText('待同步')).toBeTruthy()
    expect(pending.getByText('处理异常')).toBeTruthy()
    expect(pending.queryByText('正文已同步')).toBeNull()
    expect(synced.getByText('正文已同步')).toBeTruthy()
    expect(synced.getByText('处理中')).toBeTruthy()

    online.mockReturnValue(false)
    fireEvent(window, new Event('offline'))
    expect(pending.getByText('断网 · 待同步')).toBeTruthy()
    expect(pending.getByText('处理异常')).toBeTruthy()
    expect(synced.getByText('已断网')).toBeTruthy()
    expect(screen.queryByText('正文已同步')).toBeNull()

    online.mockReturnValue(true)
    fireEvent(window, new Event('online'))
    expect(pending.getByText('待同步')).toBeTruthy()
    expect(synced.getByText('正文已同步')).toBeTruthy()
  })

  it('renders the cumulative recording duration across multiple recordings', async () => {
    nativeApi.notes.mockResolvedValue({
      total: 1,
      offset: 0,
      items: [{
        ...source,
        audio: {
          recordingCount: 2,
          totalSamples: 2_080_000,
          sampleRate: 16_000,
          totalDurationMilliseconds: 130_000,
        },
      }],
    })
    page()

    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    expect(screen.getByText('2 段录音 · 2 分 10 秒')).toBeTruthy()
  })

  it('keeps the server page order instead of re-sorting the loaded rows', async () => {
    const newerEdit = {
      ...source,
      noteId: '55555555-5555-4555-8555-555555555555',
      title: '服务端先返回·编辑更晚',
      createdAt: '2026-10-01T09:30:00Z',
      lastModifiedAt: '2026-11-03T10:00:00Z',
    }
    const olderEdit = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '服务端后返回·编辑更早',
      createdAt: '2026-10-30T09:30:00Z',
      lastModifiedAt: '2026-10-30T09:30:00Z',
    }
    // 故意让页序与本地时间比较相反：客户端若再对已加载集合排序，行序就会颠倒。
    nativeApi.notes.mockResolvedValue({
      total: 2,
      offset: 0,
      items: [olderEdit, newerEdit],
    })
    page()

    expect(await screen.findByText('服务端后返回·编辑更早')).toBeTruthy()
    const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
      .map((card) => card.getAttribute('data-note-id'))
    expect(cardIds()).toEqual([olderEdit.noteId, newerEdit.noteId])
    expect(queryCalls()).toEqual([
      { offset: 0, limit: 50, order: 'recent_edited', cursor: null },
    ])
  })

  it('requests each order from the server, appends later pages in page order and keeps the unknown edit label', async () => {
    const jia1 = {
      ...source,
      noteId: '55555555-5555-4555-8555-555555555555',
      title: '甲一',
      createdAt: '2026-09-01T00:00:00Z',
      lastModifiedAt: '2026-09-18T02:00:00Z',
    }
    const jia2 = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '甲二',
      createdAt: '2026-09-14T00:00:00Z',
      lastModifiedAt: null,
    }
    const jia3 = {
      ...source,
      noteId: '77777777-7777-4777-8777-777777777777',
      title: '甲三',
      createdAt: '2026-09-05T00:00:00Z',
      lastModifiedAt: '2026-09-12T00:00:00Z',
    }
    const orders: Record<string, NativeNoteSummary[]> = {
      recent_edited: [jia1, jia2, jia3],
      recent_created: [jia2, jia3, jia1],
    }
    // jsdom 里页面固定请求 limit=50；这里让 mock 每页只回两条（total 仍为 3），
    // 用 offset 续读来核「服务端整组排序后分页」下的追加与切换，不代表线上页大小。
    nativeApi.notes.mockImplementation(async (offset: number, _limit: number, order: string) => {
      const items = orders[order] ?? orders.recent_edited!
      return { total: items.length, offset, items: items.slice(offset, offset + 2) }
    })
    page()

    const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
      .map((card) => card.getAttribute('data-note-id'))

    expect(await screen.findByText('甲一')).toBeTruthy()
    expect(cardIds()).toEqual([jia1.noteId, jia2.noteId])
    expect(queryCalls()).toEqual([
      { offset: 0, limit: 50, order: 'recent_edited', cursor: null },
    ])

    // 折叠行：创建时间照常显示，编辑未知显式标出。
    const unknownCard = () => document.querySelector(`[data-note-id="${jia2.noteId}"]`) as HTMLElement
    expect(within(unknownCard()).getByText(/创建 09-14/)).toBeTruthy()
    expect(within(unknownCard()).getByText('编辑时间未知')).toBeTruthy()

    // 展开后仍显示原创建时间，编辑时间同样为未知，而不是回落的创建时间。
    await userEvent.click(within(unknownCard()).getByRole('button', { name: /展开 甲二/ }))
    expect(within(unknownCard()).getAllByText(/09-14/).length).toBeGreaterThan(1)
    expect(within(unknownCard()).getAllByText('编辑时间未知')).toHaveLength(2)

    await userEvent.click(screen.getByRole('button', { name: '加载更多笔记' }))
    expect(cardIds()).toEqual([jia1.noteId, jia2.noteId, jia3.noteId])
    expect(queryCalls()).toEqual([
      { offset: 0, limit: 50, order: 'recent_edited', cursor: null },
      { offset: 2, limit: 50, order: 'recent_edited', cursor: null },
    ])

    await userEvent.click(within(screen.getByRole('tablist', { name: '笔记排序' })).getByText('最近创建'))
    await waitFor(() => expect(cardIds()).toEqual([jia2.noteId, jia3.noteId]))
    expect(queryCalls().at(-1)).toEqual({
      offset: 0, limit: 50, order: 'recent_created', cursor: null,
    })
    // 切到最近创建后首屏从甲二开始，未知编辑标识与创建时间都在。
    expect(within(unknownCard()).getAllByText('编辑时间未知').length).toBeGreaterThan(0)
    expect(within(unknownCard()).getByText(/创建 09-14/)).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '加载更多笔记' }))
    expect(cardIds()).toEqual([jia2.noteId, jia3.noteId, jia1.noteId])
    expect(queryCalls().at(-1)).toEqual({
      offset: 2, limit: 50, order: 'recent_created', cursor: null,
    })

    // 重开列表：按同一服务端顺序重新取首屏，甲二仍为未知编辑。
    cleanup()
    page()
    expect(await screen.findByText('甲一')).toBeTruthy()
    expect(cardIds()).toEqual([jia1.noteId, jia2.noteId])
    expect(within(unknownCard()).getByText('编辑时间未知')).toBeTruthy()
    expect(within(unknownCard()).getByText(/创建 09-14/)).toBeTruthy()
  })

  it('continues a cursor round and stops on the explicit null last page', async () => {
    // 新契约：整组排好的一轮由服务端 nextCursor 续读；末页显式 null 表示结束。
    // 51 篇取 50/1 时，续页回显 offset=0，不能被误算成下一页 offset=1。
    const first = {
      ...source,
      noteId: '55555555-5555-4555-8555-555555555555',
      title: '游标·首页',
      createdAt: '2026-09-01T00:00:00Z',
      lastModifiedAt: '2026-09-18T00:00:00Z',
    }
    const later = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '游标·续页',
      createdAt: '2026-09-14T00:00:00Z',
      lastModifiedAt: null,
    }
    const last = {
      ...source,
      noteId: '77777777-7777-4777-8777-777777777777',
      title: '游标·末页',
    }
    nativeApi.notes.mockImplementation(
      async (_offset: number, _limit: number, _order: string, cursor: string | null) => {
        if (!cursor) return { total: 3, offset: 0, items: [first, later], nextCursor: 'round-1' }
        if (cursor === 'round-1') {
          return { total: 3, offset: 0, items: [last], nextCursor: null }
        }
        throw new Error(`不应再请求：${cursor}`)
      })
    page()

    const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
      .map((card) => card.getAttribute('data-note-id'))

    expect(await screen.findByText('游标·首页')).toBeTruthy()
    expect(cardIds()).toEqual([first.noteId, later.noteId])
    // 列表双时间与编辑未知在游标路径同样成立。
    const firstCard = document.querySelector(`[data-note-id="${first.noteId}"]`) as HTMLElement
    expect(within(firstCard).getByText(/创建 09-01/)).toBeTruthy()
    expect(within(firstCard).getByText(/最后编辑 09-18/)).toBeTruthy()
    const laterCard = document.querySelector(`[data-note-id="${later.noteId}"]`) as HTMLElement
    expect(within(laterCard).getByText('编辑时间未知')).toBeTruthy()
    expect(queryCalls()).toEqual([
      { offset: 0, limit: 50, order: 'recent_edited', cursor: null },
    ])

    await userEvent.click(screen.getByRole('button', { name: '加载更多笔记' }))
    expect(await screen.findByText('游标·末页')).toBeTruthy()
    await waitFor(() => expect(queryCalls()).toEqual([
      { offset: 0, limit: 50, order: 'recent_edited', cursor: null },
      { offset: 0, limit: 50, order: 'recent_edited', cursor: 'round-1' },
    ]))
    expect(cardIds()).toEqual([first.noteId, later.noteId, last.noteId])
    expect(new Set(cardIds()).size).toBe(cardIds().length)
    // 末页 null 结束本轮：按钮消失，也不会再发一次 offset 续读。
    expect(screen.queryByRole('button', { name: '加载更多笔记' })).toBeNull()
    expect(queryCalls()).toHaveLength(2)
  })

  it('keeps the legacy offset fallback only when the response omits nextCursor', async () => {
    const first = {
      ...source,
      noteId: '55555555-5555-4555-8555-555555555555',
      title: '旧接口·首页',
    }
    const last = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '旧接口·续页',
    }
    nativeApi.notes.mockImplementation(async (offset: number) =>
      offset === 0
        ? { total: 2, offset: 0, items: [first] }
        : { total: 2, offset, items: [last] })
    page()

    const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
      .map((card) => card.getAttribute('data-note-id'))
    expect(await screen.findByText('旧接口·首页')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多笔记' }))
    expect(await screen.findByText('旧接口·续页')).toBeTruthy()
    expect(cardIds()).toEqual([first.noteId, last.noteId])
    // 旧服务端没有 nextCursor 字段：只能按 offset 续读，且不能凭空带游标。
    expect(queryCalls()).toEqual([
      { offset: 0, limit: 50, order: 'recent_edited', cursor: null },
      { offset: 1, limit: 50, order: 'recent_edited', cursor: null },
    ])
    expect(screen.queryByRole('button', { name: '加载更多笔记' })).toBeNull()
  })

  it('deduplicates a note repeated across cursor pages and keeps its first server position', async () => {
    const first = {
      ...source,
      noteId: '55555555-5555-4555-8555-555555555555',
      title: '重复·首页',
    }
    const second = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '重复·续页',
    }
    nativeApi.notes.mockImplementation(async (
      _offset: number, _limit: number, _order: string, cursor: string | null,
    ) => cursor
      ? { total: 2, offset: 0, items: [second, first], nextCursor: null }
      : { total: 2, offset: 0, items: [first, second], nextCursor: 'dup-1' })
    page()

    const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
      .map((card) => card.getAttribute('data-note-id'))
    expect(await screen.findByText('重复·首页')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多笔记' }))
    await waitFor(() => expect(queryCalls()).toHaveLength(2))
    // 页间排序键移动会让同一 noteId 再出现一次：只保留首次出现的行序。
    expect(cardIds()).toEqual([first.noteId, second.noteId])
    expect(screen.getAllByText('重复·首页')).toHaveLength(1)
    expect(screen.queryByRole('button', { name: '加载更多笔记' })).toBeNull()
  })

  it('retries a failed later cursor page without duplicating the rows already loaded', async () => {
    const jia1 = {
      ...source,
      noteId: '55555555-5555-4555-8555-555555555555',
      title: '重试·首页',
    }
    const jia2 = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '重试·续页',
    }
    let failSecondPage = true
    nativeApi.notes.mockImplementation(
      async (_offset: number, _limit: number, _order: string, cursor: string | null) => {
        if (!cursor) return { total: 3, offset: 0, items: [jia1], nextCursor: 'retry-1' }
        if (cursor === 'retry-1') {
          if (failSecondPage) {
            failSecondPage = false
            throw new Error('续页暂时失败')
          }
          return { total: 3, offset: 0, items: [jia2], nextCursor: null }
        }
        throw new Error(`不应再请求：${cursor}`)
      })
    page()

    const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
      .map((card) => card.getAttribute('data-note-id'))
    expect(await screen.findByText('重试·首页')).toBeTruthy()
    expect(cardIds()).toEqual([jia1.noteId])

    await userEvent.click(screen.getByRole('button', { name: '加载更多笔记' }))
    expect(await screen.findByText('笔记库更新失败')).toBeTruthy()
    expect(screen.getByText(/已保留当前列表与浏览位置/)).toBeTruthy()
    expect(cardIds()).toEqual([jia1.noteId])
    const scroller = document.querySelector('[data-note-list-scroller]') as HTMLElement
    expect(within(scroller).queryByText('笔记库更新失败')).toBeNull()
    expect(screen.queryByRole('button', { name: '加载更多笔记' })).toBeNull()

    // 重试必须从同一轮游标继续，且不能把已加载的首页重复追加。
    await userEvent.click(screen.getByRole('button', { name: '重试更新' }))
    expect(await screen.findByText('重试·续页')).toBeTruthy()
    expect(cardIds()).toEqual([jia1.noteId, jia2.noteId])
    expect(new Set(cardIds()).size).toBe(2)
    expect(screen.queryByRole('button', { name: '加载更多笔记' })).toBeNull()
    expect(queryCalls()).toHaveLength(3)
    // 续页失败只能从失败游标重试该页，不能重读已成功的首页。
    const afterRetry = queryCalls().slice(2)
    expect(afterRetry).toEqual([
      { offset: 0, limit: 50, order: 'recent_edited', cursor: 'retry-1' },
    ])
  })

  it('keeps read rows and starts a fresh cursor round when the continuation snapshot is rejected', async () => {
    const first = {
      ...source,
      noteId: '55555555-5555-4555-8555-555555555555',
      title: '快照·首页',
    }
    const second = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '快照·新页',
    }
    let rejected = false
    nativeApi.notes.mockImplementation(
      async (_offset: number, _limit: number, _order: string, cursor: string | null) => {
        if (!cursor) {
          return rejected
            ? { total: 2, offset: 0, items: [first, second], nextCursor: null }
            : { total: 2, offset: 0, items: [first], nextCursor: 'snap-1' }
        }
        rejected = true
        throw new ApiError('列表快照已变化，请重新加载', 40901, 409)
      })
    page()

    const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
      .map((card) => card.getAttribute('data-note-id'))
    expect(await screen.findByText('快照·首页')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多笔记' }))

    expect(await screen.findByText('列表已变化，旧游标不能继续')).toBeTruthy()
    expect(screen.getByText(/HTTP 409/)).toBeTruthy()
    expect(screen.getByText(/40901/)).toBeTruthy()
    // 重新加载前，已读行和它们的顺序仍在；页面不能用空结果替换。
    expect(cardIds()).toEqual([first.noteId])
    expect(queryCalls()).toHaveLength(2)
    const scroller = document.querySelector('[data-note-list-scroller]') as HTMLElement
    expect(within(scroller).queryByText('列表已变化，旧游标不能继续')).toBeNull()
    expect(screen.queryByRole('button', { name: '加载更多笔记' })).toBeNull()
    expect(screen.getByRole('button', { name: '重新加载列表' })).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '重新加载列表' }))
    expect(await screen.findByText('快照·新页')).toBeTruthy()
    expect(cardIds()).toEqual([first.noteId, second.noteId])
    expect(new Set(cardIds()).size).toBe(2)
    expect(queryCalls().at(-1)).toEqual({
      offset: 0, limit: 50, order: 'recent_edited', cursor: null,
    })
    expect(screen.queryByRole('button', { name: '加载更多笔记' })).toBeNull()
  })

  it('starts a fresh cursor round when the order changes and when the list is reopened', async () => {
    const editedFirst = {
      ...source,
      noteId: '55555555-5555-4555-8555-555555555555',
      title: '换序·编辑在前',
    }
    const createdFirst = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '换序·创建在前',
    }
    const roundFor = (order: string) => order === 'recent_created'
      ? { items: [createdFirst], nextCursor: 'created-1' }
      : { items: [editedFirst], nextCursor: 'edited-1' }
    nativeApi.notes.mockImplementation(
      async (_offset: number, _limit: number, order: string, cursor: string | null) => {
        if (!cursor) return { total: 2, offset: 0, ...roundFor(order) }
        return { total: 2, offset: 0, items: order === 'recent_created' ? [editedFirst] : [createdFirst], nextCursor: null }
      })
    page()

    const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
      .map((card) => card.getAttribute('data-note-id'))
    expect(await screen.findByText('换序·编辑在前')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多笔记' }))
    expect(await screen.findByText('换序·创建在前')).toBeTruthy()
    expect(queryCalls().at(-1)).toEqual({
      offset: 0, limit: 50, order: 'recent_edited', cursor: 'edited-1',
    })

    await userEvent.click(within(screen.getByRole('tablist', { name: '笔记排序' })).getByText('最近创建'))
    await waitFor(() => expect(cardIds()).toEqual([createdFirst.noteId]))
    // 换序是新的一轮：首个请求不带上一轮的游标。
    const switched = queryCalls().at(-1)
    expect(switched).toEqual({ offset: 0, limit: 50, order: 'recent_created', cursor: null })

    const beforeReopen = queryCalls().length
    cleanup()
    page()
    expect(await screen.findByText('换序·编辑在前')).toBeTruthy()
    expect(queryCalls().slice(beforeReopen)).toEqual([{
      offset: 0, limit: 50, order: 'recent_edited', cursor: null,
    }])
  })

  it('switches between recent-edited and recent-created order while keeping both times visible', async () => {
    const earlyCreatedLateEdited = {
      ...source,
      noteId: '55555555-5555-4555-8555-555555555555',
      title: '甲·早创建晚编辑',
      createdAt: '2026-10-01T09:30:00Z',
      lastModifiedAt: '2026-11-03T10:00:00Z',
    }
    const lateCreatedUnedited = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '乙·晚创建未编辑',
      createdAt: '2026-10-30T09:30:00Z',
      lastModifiedAt: '2026-10-30T09:30:00Z',
    }
    const orders: Record<string, NativeNoteSummary[]> = {
      recent_edited: [earlyCreatedLateEdited, lateCreatedUnedited],
      recent_created: [lateCreatedUnedited, earlyCreatedLateEdited],
    }
    nativeApi.notes.mockImplementation(async (offset: number, limit: number, order: string) => {
      const items = orders[order] ?? orders.recent_edited!
      return { total: items.length, offset, items: items.slice(offset, offset + limit) }
    })
    page()

    const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
      .map((card) => card.getAttribute('data-note-id'))

    expect(await screen.findByText('甲·早创建晚编辑')).toBeTruthy()
    const earlyCard = document.querySelector(`[data-note-id="${earlyCreatedLateEdited.noteId}"]`) as HTMLElement
    const lateCard = document.querySelector(`[data-note-id="${lateCreatedUnedited.noteId}"]`) as HTMLElement
    // 同一行分别核两个标签及对应值。
    expect(within(earlyCard).getByText(/创建 10-01/)).toBeTruthy()
    expect(within(earlyCard).getByText(/最后编辑 11-03/)).toBeTruthy()
    expect(within(lateCard).getByText(/创建 10-30/)).toBeTruthy()
    expect(within(lateCard).getByText(/最后编辑 10-30/)).toBeTruthy()

    expect(cardIds()).toEqual([earlyCreatedLateEdited.noteId, lateCreatedUnedited.noteId])

    await userEvent.click(within(earlyCard).getByRole('button', { name: /展开 甲·早创建晚编辑/ }))
    expect(within(earlyCard).getByRole('button', { name: /收起 甲·早创建晚编辑/ })).toBeTruthy()

    await userEvent.click(within(screen.getByRole('tablist', { name: '笔记排序' })).getByText('最近创建'))
    expect(cardIds()).toEqual([lateCreatedUnedited.noteId, earlyCreatedLateEdited.noteId])
    expect(screen.getByText('最近创建在前')).toBeTruthy()
    // 切换排序不改变每行的时间值，也不收起已展开的处理详情。
    expect(within(earlyCard).getByText(/创建 10-01/)).toBeTruthy()
    expect(within(earlyCard).getByText(/最后编辑 11-03/)).toBeTruthy()
    expect(within(lateCard).getByText(/创建 10-30/)).toBeTruthy()
    expect(within(lateCard).getByText(/最后编辑 10-30/)).toBeTruthy()
    expect(within(earlyCard).getByRole('button', { name: /收起 甲·早创建晚编辑/ })).toBeTruthy()
  })

  it('shows the empty state only after the server successfully returns no notes', async () => {
    nativeApi.notes.mockResolvedValue({ total: 0, offset: 0, items: [] })
    page()

    expect(await screen.findByText('还没有原生笔记')).toBeTruthy()
    expect(screen.queryByText('笔记库读取失败')).toBeNull()
  })

  it('uses a compact loading placeholder while the first list read is pending', async () => {
    let release!: (value: { total: number; offset: number; items: typeof source[] }) => void
    nativeApi.notes.mockReturnValue(new Promise((resolve) => { release = resolve }))
    page()

    expect(await screen.findByRole('status', { name: '正在读取笔记库' })).toBeTruthy()
    expect(screen.getByText('正在读取笔记库…')).toBeTruthy()
    expect(screen.queryByText('还没有原生笔记')).toBeNull()

    release({ total: 0, offset: 0, items: [] })
    expect(await screen.findByText('还没有原生笔记')).toBeTruthy()
  })

  it('shows the concrete first-read failure and retries in place', async () => {
    nativeApi.notes.mockRejectedValueOnce(new Error('合成网络不可用'))
    page()

    expect(await screen.findByText('笔记库读取失败')).toBeTruthy()
    expect(screen.getByText('合成网络不可用')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '重试读取' }))

    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    expect(screen.queryByText('笔记库读取失败')).toBeNull()
    expect(nativeApi.notes).toHaveBeenCalledTimes(2)
  })

  it('shows a permission failure and recovers through the same retry action', async () => {
    nativeApi.notes.mockRejectedValueOnce(new ApiError('当前账号无权读取笔记库', 40301, 403))
    page()

    expect(await screen.findByText('笔记库读取失败')).toBeTruthy()
    expect(screen.getByText(/当前账号无权读取笔记库/)).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '重试读取' }))

    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    expect(screen.queryByText('笔记库读取失败')).toBeNull()
  })

  it('keeps first-read failure details behind on-demand disclosure and links the diagnostic record', async () => {
    nativeApi.notes.mockRejectedValueOnce(new ApiError(
      '笔记列表的存储记录格式无效，请稍后重试',
      50301,
      503,
      null,
      null,
      'corr-a10-first-read',
    ))
    page()

    expect(await screen.findByText('笔记库读取失败')).toBeTruthy()
    expect(screen.getByText('笔记列表的存储记录格式无效，请稍后重试')).toBeTruthy()
    const disclosure = screen.getByText('查看错误详情').closest('details')
    expect(disclosure?.open).toBe(false)

    await userEvent.click(screen.getByText('查看错误详情'))
    expect(disclosure?.open).toBe(true)
    expect(screen.getByText(/HTTP 503 · 错误码 50301 · 关联编号 corr-a10-first-read/)).toBeTruthy()
    expect(screen.getByText('查看诊断').getAttribute('href'))
      .toBe('/diagnostics/client?id=corr-a10-first-read')
  })

  it('keeps existing rows and their DOM when refresh fails, then recovers with retry', async () => {
    page()
    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    const row = document.querySelector(`[data-note-id="${noteId}"]`)
    expect(row).toBeTruthy()

    nativeApi.notes.mockRejectedValueOnce(new ApiError(
      '刷新暂时失败',
      50301,
      503,
      null,
      null,
      'corr-a10-refresh',
    ))
    await userEvent.click(screen.getByRole('button', { name: '刷新笔记库' }))

    expect(await screen.findByText('笔记库更新失败')).toBeTruthy()
    expect(screen.getByText(/已保留当前列表与浏览位置/)).toBeTruthy()
    expect(screen.getByText('课堂笔记')).toBeTruthy()
    expect(document.querySelector(`[data-note-id="${noteId}"]`)).toBe(row)
    const scroller = document.querySelector('[data-note-list-scroller]') as HTMLElement
    expect(within(scroller).queryByText('笔记库更新失败')).toBeNull()
    await userEvent.click(screen.getByText('查看错误详情'))
    expect(screen.getByText(/HTTP 503 · 错误码 50301 · 关联编号 corr-a10-refresh/)).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '重试更新' }))
    await waitFor(() => expect(screen.queryByText('笔记库更新失败')).toBeNull())
    expect(screen.getByText('课堂笔记')).toBeTruthy()
    expect(document.querySelector(`[data-note-id="${noteId}"]`)).toBe(row)
  })

  it('renders old-server rows with explicit unknown time, audio and processing state', async () => {
    nativeApi.notes.mockResolvedValue({
      total: 1,
      offset: 0,
      items: [{ noteId, title: '旧服务笔记', currentVersionId: versionId, hasConflict: false }],
    })
    page()

    expect(await screen.findByText('旧服务笔记')).toBeTruthy()
    expect(screen.getByText('创建 未知')).toBeTruthy()
    expect(screen.getByText('编辑时间未知')).toBeTruthy()
    expect(screen.getByText('录音时长未知')).toBeTruthy()
    expect(screen.getByText('状态未知')).toBeTruthy()
    expect(screen.getByText('处理状态未知')).toBeTruthy()
  })

  it('caches the server edit clock instead of the package timestamp', async () => {
    const packageInput = JSON.parse(inputJson) as {
      note: { updatedAtMillis?: number }
    }
    packageInput.note.updatedAtMillis = Date.parse('2026-11-20T12:00:00Z')
    nativeApi.version.mockImplementation(async (id: string) => id === versionId
      ? {
        ...material,
        inputJson: JSON.stringify(packageInput),
        upload: {
          ...material.upload,
          lastModifiedAt: '2026-11-20T00:00:00Z',
        },
      }
      : id === conflictVersionId ? conflictMaterial
        : id === historyVersionId ? historyMaterial : material)
    page(`/native-notes?note=${noteId}`)

    expect((await screen.findByLabelText('笔记标题') as HTMLInputElement).value)
      .toBe('课堂笔记')
    await waitFor(() => {
      const cached = readLocalNoteCache({
        ownerId: authState.userId,
        serverBinding: window.location.origin,
      }).find((note) => note.noteId === noteId)
      expect(cached?.updatedAt).toBe('2026-11-20T00:00:00.000Z')
      expect(cached?.uploadedAt).toBe(material.upload.createdAt)
    })
  })

  it('distinguishes a search with no matches from a successfully empty library', async () => {
    page()
    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    await userEvent.type(screen.getByRole('textbox', { name: '筛选已加载笔记标题' }), '不存在的标题')

    expect(screen.getByText('没有匹配标题')).toBeTruthy()
    expect(screen.queryByText('还没有原生笔记')).toBeNull()
  })

  it('isolates cached list queries by owner and server binding', async () => {
    const view = page()
    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    const oldOwner = authState.userId
    const origin = window.location.origin
    expect(client.getQueryData([
      'native-notes', oldOwner, origin, 'directory', '', true, 'modified',
    ])).toBeTruthy()

    let releaseOther!: (value: { total: number; offset: number; items: typeof source[] }) => void
    nativeApi.notes.mockReturnValueOnce(new Promise((resolve) => { releaseOther = resolve }))
    nativeApi.notes.mockResolvedValue({
      total: 1,
      offset: 0,
      items: [{ ...source, noteId: '99999999-9999-4999-8999-999999999999', title: '另一账号的笔记' }],
    })
    authState.userId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    const nextRouter = createMemoryRouter([{
      path: '/native-notes',
      element: <QueryClientProvider client={client}><NativeNotesPage /></QueryClientProvider>,
    }], { initialEntries: ['/native-notes'] })
    view.rerender(<RouterProvider router={nextRouter} />)

    expect(await screen.findByRole('status', { name: '正在读取笔记库' })).toBeTruthy()
    expect(screen.queryByText('课堂笔记')).toBeNull()
    releaseOther({
      total: 1,
      offset: 0,
      items: [{ ...source, noteId: '99999999-9999-4999-8999-999999999999', title: '另一账号的笔记' }],
    })
    expect(await screen.findByText('另一账号的笔记')).toBeTruthy()
    expect(client.getQueryData<{ pages: Array<{ items: Array<{ title: string }> }> }>([
      'native-notes',
      authState.userId,
      origin,
      'directory',
      '',
      true,
      'modified',
    ])?.pages[0]?.items[0]?.title).toBe('另一账号的笔记')

    setApiBase('https://other-server.synthetic.invalid')
    await waitFor(() => expect(client.getQueryData<{
      pages: Array<{ items: Array<{ title: string }> }>
    }>([
      'native-notes',
      authState.userId,
      'https://other-server.synthetic.invalid',
      'directory',
      '',
      true,
      'modified',
    ])?.pages[0]?.items[0]?.title).toBe('另一账号的笔记'))
    expect(nativeApi.notes).toHaveBeenCalledTimes(3)
  })
})
