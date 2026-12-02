// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider, useLocation, useNavigate } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { navGroupsForRole } from '@/app/nav'
import { ApiError } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import { NativeNotesPage } from './native-notes-page'
import { buildMaterialBundle, type NoteMaterialUpload, type NoteMaterialVersion } from './material-model'
import { exportAndroidNotePackage } from './material-package'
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
  versions: vi.fn(),
  version: vi.fn(),
  begin: vi.fn(),
  clone: vi.fn(),
  uploadPart: vi.fn(),
  complete: vi.fn(),
  promote: vi.fn(),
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

function page(initialEntry = '/native-notes') {
  client = new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: 0 },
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
  ) => {
    const page = await nativeApi.notes(offset, limit)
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
  nativeApi.versions.mockResolvedValue([material.upload])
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
    expect(screen.getByRole('link', { name: '返回搜索结果' }).getAttribute('href'))
      .toBe('/search?q=%E4%BF%9D%E7%95%99&scope=note&match=any&sort=recent_created')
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

  it('keeps a non-editor field as a source hint without pretending to locate it', async () => {
    page(`/native-notes?note=${noteId}&q=%E4%BF%9D%E7%95%99&field=summary&scope=note&match=all`)

    expect(await screen.findByText(/全文搜索命中：总结/)).toBeTruthy()
    expect(await screen.findByText(/该内容不在当前正文编辑区展示/)).toBeTruthy()
    expect(screen.getByText(/当前编辑页不展示该内容时/)).toBeTruthy()
    expect(screen.queryByText(/已在当前页面试定位/)).toBeNull()
    const title = screen.getByLabelText('笔记标题') as HTMLInputElement
    const block = screen.getByLabelText('正文块 1') as HTMLTextAreaElement
    await waitFor(() => expect(document.activeElement).not.toBe(title))
    expect(document.activeElement).not.toBe(block)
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

  it('hides version history and internal save identifiers from ordinary users', async () => {
    authState.role = 'user'
    page()
    expect(await screen.findByText('已同步')).toBeTruthy()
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
    expect(screen.getByText(/最后修改 10-31/)).toBeTruthy()
    expect(screen.getByText('1 段录音 · 1 分 5 秒')).toBeTruthy()
    expect(screen.getByText('已同步')).toBeTruthy()
    expect(screen.getByText('上传完成')).toBeTruthy()
    expect(screen.getByText('转写：已完成')).toBeTruthy()
    expect(screen.getByText('整理：已完成')).toBeTruthy()

    await userEvent.click(screen.getByRole('button', { name: '展开 课堂笔记 的处理详情' }))
    expect(screen.getByText('创建')).toBeTruthy()
    expect(screen.getByText('最后修改')).toBeTruthy()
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
    expect(within(completedCard).getByText('已同步')).toBeTruthy()
    expect(within(completedCard).getByText('转写：已完成')).toBeTruthy()
    expect(within(completedCard).getByText('整理：已完成')).toBeTruthy()
    expect(within(runningCard).getByText('有待处理冲突')).toBeTruthy()
    expect(within(runningCard).getByText('转写：进行中')).toBeTruthy()
    expect(within(runningCard).getByText('整理：等待转写')).toBeTruthy()
    expect(within(runningCard).queryByText('转写：已完成')).toBeNull()
    expect(within(completedCard).queryByText('有待处理冲突')).toBeNull()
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

  it('orders notes by last modification time, independent of creation and upload time', async () => {
    const recentlyModified = {
      ...source,
      noteId: '55555555-5555-4555-8555-555555555555',
      title: '旧创建后修改',
      createdAt: '2026-10-01T09:30:00Z',
      lastModifiedAt: '2026-11-03T10:00:00Z',
      processing: { ...source.processing, uploadCreatedAt: '2026-11-01T10:00:00Z' },
    }
    const recentlyCreated = {
      ...source,
      noteId: '66666666-6666-4666-8666-666666666666',
      title: '新创建未修改',
      createdAt: '2026-10-30T09:30:00Z',
      lastModifiedAt: '2026-10-30T09:30:00Z',
      processing: { ...source.processing, uploadCreatedAt: '2026-11-04T10:00:00Z' },
    }
    nativeApi.notes.mockResolvedValue({
      total: 2,
      offset: 0,
      items: [recentlyCreated, recentlyModified],
    })
    page()

    expect(await screen.findByText('旧创建后修改')).toBeTruthy()
    const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
      .map((card) => card.getAttribute('data-note-id'))
    expect(cardIds()).toEqual([recentlyModified.noteId, recentlyCreated.noteId])
    expect(screen.getByText('按最后修改时间排列')).toBeTruthy()
    expect(screen.queryByRole('combobox', { name: '笔记排序' })).toBeNull()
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
    expect(screen.getByText('当前账号无权读取笔记库')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '重试读取' }))

    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    expect(screen.queryByText('笔记库读取失败')).toBeNull()
  })

  it('keeps existing rows and their DOM when refresh fails, then recovers with retry', async () => {
    page()
    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    const row = document.querySelector(`[data-note-id="${noteId}"]`)
    expect(row).toBeTruthy()

    nativeApi.notes.mockRejectedValueOnce(new Error('刷新暂时失败'))
    await userEvent.click(screen.getByRole('button', { name: '刷新笔记库' }))

    expect(await screen.findByText('笔记库更新失败')).toBeTruthy()
    expect(screen.getByText(/已保留当前列表与浏览位置/)).toBeTruthy()
    expect(screen.getByText('课堂笔记')).toBeTruthy()
    expect(document.querySelector(`[data-note-id="${noteId}"]`)).toBe(row)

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
    expect(screen.getByText('最后修改 未知')).toBeTruthy()
    expect(screen.getByText('录音时长未知')).toBeTruthy()
    expect(screen.getByText('状态未知')).toBeTruthy()
    expect(screen.getByText('处理状态未知')).toBeTruthy()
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
      'native-notes', oldOwner, origin, 'directory', '', true,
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
    ])?.pages[0]?.items[0]?.title).toBe('另一账号的笔记'))
    expect(nativeApi.notes).toHaveBeenCalledTimes(3)
  })
})
