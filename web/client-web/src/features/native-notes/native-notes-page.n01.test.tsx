// @vitest-environment jsdom
/*
 * N01 Web-only 专测（WO-N01-WEB-NOTES，仅测试，不含产品实现）。
 *
 * 只核原生笔记页对既有只读与本地保护语义的消费边界：
 * 1. 笔记库列表来自服务端读回，文件夹过滤与分页状态不靠本地伪造数据冒充已同步；
 * 2. 本地草稿每次进入笔记页都会恢复为未保存状态，列表刷新不覆盖未提交草稿；
 *    无草稿时核页面提示与读回状态一致；
 * 3. 版本面板只读打开，版本历史来自读回值，不在本片新增恢复写入语义；
 * 4. 加载失败时给出可重试的错误状态，不以旧列表冒充本次读回成功。
 *
 * 真实跨端同步、真实浏览器视觉、真实部署和生产 smoke 记 NOT-VERIFIED，
 * 不在本文件判定范围内。本文件与既有 native-notes-page.test.tsx 互补，
 * 只断言 N01 四项边界，不重复实现产品功能。
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { createMemoryRouter, RouterProvider } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { setApiBase } from '@/lib/apiBase'
import { NativeNotesPage } from './native-notes-page'
import type { NativeNoteSummary } from './api'
import type { NoteMaterialVersion } from './material-model'
import { noteDraftRegistrations } from './note-draft-protection'
import { listNoteDrafts, noteDraftStorageKey, saveNoteDraft } from './note-draft-storage'
import { nativeNotesRoutes } from './routes'

const nativeApi = vi.hoisted(() => ({
  limits: vi.fn(),
  notes: vi.fn(),
  directory: vi.fn(),
  folders: vi.fn(),
  createFolder: vi.fn(),
  renameFolder: vi.fn(),
  moveFolder: vi.fn(),
  moveNote: vi.fn(),
  tags: vi.fn(),
  taggedNotes: vi.fn(),
  noteTags: vi.fn(),
  setNoteTags: vi.fn(),
  tagRenamePreview: vi.fn(),
  renameTag: vi.fn(),
  deleteTag: vi.fn(),
  folderDeletePreview: vi.fn(),
  deleteFolder: vi.fn(),
  current: vi.fn(),
  processingStatus: vi.fn(),
  asrTasks: vi.fn(),
  asrTask: vi.fn(),
  asrSegments: vi.fn(),
  recordingMarkers: vi.fn(),
  updateRecordingMarker: vi.fn(),
  deleteRecordingMarker: vi.fn(),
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
  hostChannel: 'browser' as 'browser' | 'host',
  browserSession: null as null | {
    server: string
    isCurrent: () => boolean
    invalidate: () => void
  },
}))
const bindNativeNotesApiMock = vi.hoisted(() => vi.fn())
vi.mock('./api', () => ({
  bindNativeNotesApi: bindNativeNotesApiMock,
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
    hostChannel: authState.hostChannel,
    browserSession: authState.browserSession,
  }),
}))

const noteId = '11111111-1111-4111-8111-111111111111'
const versionId = '22222222-2222-4222-8222-222222222222'
const historyVersionId = '77777777-7777-4777-8777-777777777777'
const blockId = '33333333-3333-4333-8333-333333333333'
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
const historyInput = JSON.parse(inputJson) as { id: string; note: { title: string } }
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

function summary(overrides: Partial<NativeNoteSummary> & Record<string, unknown> = {}): NativeNoteSummary {
  return {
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
    ...(overrides as Partial<NativeNoteSummary>),
  } as NativeNoteSummary
}

let client: QueryClient
let testRouter: ReturnType<typeof createMemoryRouter>

function page(initialEntry = '/native-notes') {
  client = new QueryClient({
    defaultOptions: {
      queries: { retry: false, retryDelay: 0, gcTime: 0 },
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
    { path: '/native-notes/processing', element: <p>处理页</p> },
    { path: '/search', element: <p>搜索页</p> },
    { path: '/quick-notes', element: <p>旧记录页</p> },
  ], { initialEntries: [initialEntry] })
  return render(<RouterProvider router={testRouter} />)
}

/** 目录读请求的实际参数；`signal` 不参与比较。 */
function directoryCalls() {
  return nativeApi.directory.mock.calls.map((call) => ({
    folderId: call[0] as string | null,
    includeDescendants: call[1] as boolean,
    offset: call[2] as number,
    limit: call[3] as number,
    order: call[4] as string,
    cursor: (call[5] as string | null | undefined) ?? null,
  }))
}

const cardIds = () => Array.from(document.querySelectorAll('[data-note-id]'))
  .map((card) => card.getAttribute('data-note-id'))

beforeEach(() => {
  vi.resetAllMocks()
  localStorage.clear()
  sessionStorage.clear()
  Object.defineProperties(Element.prototype, {
    hasPointerCapture: { configurable: true, value: () => false },
    setPointerCapture: { configurable: true, value: () => undefined },
    releasePointerCapture: { configurable: true, value: () => undefined },
    scrollIntoView: { configurable: true, value: () => undefined },
  })
  if (!globalThis.ResizeObserver) {
    vi.stubGlobal('ResizeObserver', class {
      observe() {}
      unobserve() {}
      disconnect() {}
    })
  }
  authState.userId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
  authState.role = 'admin'
  authState.hostChannel = 'browser'
  authState.browserSession = null
  bindNativeNotesApiMock.mockReturnValue(nativeApi)
  Object.defineProperties(URL, {
    createObjectURL: { configurable: true, value: vi.fn(() => 'blob:synthetic-note-image') },
    revokeObjectURL: { configurable: true, value: vi.fn() },
  })
  nativeApi.notes.mockResolvedValue({ total: 1, offset: 0, items: [summary()] })
  nativeApi.directory.mockImplementation(async (
    _folderId: string | null,
    _includeDescendants: boolean,
    offset: number,
    limit: number,
    order?: string,
    cursor?: string | null,
  ) => {
    const read = await nativeApi.notes(offset, limit, order, cursor)
    return { folder: null, path: [], folders: [], ...read }
  })
  nativeApi.folders.mockResolvedValue([])
  nativeApi.tags.mockResolvedValue([])
  nativeApi.taggedNotes.mockImplementation(async (tagId: string, offset: number, limit: number, order: string, cursor: string | null) => {
    const page = await nativeApi.notes(offset, limit, order, cursor)
    return {
      tag: { tagId, name: '合成标签', noteCount: page.total, recycledNoteCount: 0, createdAt: '2026-11-01T10:00:00Z', updatedAt: '2026-11-01T10:00:00Z' },
      ...page,
      folder: null,
      path: [],
      folders: [],
    }
  })
  nativeApi.noteTags.mockImplementation(async (id: string) => ({ noteId: id, tags: [] }))
  nativeApi.setNoteTags.mockImplementation(async (id: string, names: string[]) => ({
    noteId: id,
    tags: names.map((name, index) => ({ tagId: '66666666-6666-4666-8666-' + String(index + 1).padStart(12, '0'), name })),
  }))
  nativeApi.tagRenamePreview.mockImplementation(async (tagId: string, name: string) => ({
    sourceTagId: tagId, sourceName: '合成标签', targetTagId: null, targetName: null,
    sourceNoteCount: 1, sourceRecycledNoteCount: 0, targetNoteCount: 0, targetRecycledNoteCount: 0,
    requiresMergeConfirmation: false, previewToken: 'synthetic-preview', proposedName: name,
  }))
  nativeApi.renameTag.mockImplementation(async (tagId: string, name: string) => ({
    tagId, name, noteCount: 1, recycledNoteCount: 0, createdAt: '2026-11-01T10:00:00Z', updatedAt: '2026-11-01T10:00:00Z',
  }))
  nativeApi.deleteTag.mockImplementation(async (tagId: string) => ({
    tagId, name: '合成标签', deletedAt: '2026-11-01T10:00:00Z', associatedNoteCount: 1, changed: true,
  }))
  nativeApi.folderDeletePreview.mockImplementation(async (folderId: string) => ({
    folderId, name: '项目', path: [{ folderId, name: '项目' }], folderCount: 1, noteCount: 1, previewToken: 'synthetic-folder-preview',
  }))
  nativeApi.deleteFolder.mockImplementation(async (folderId: string) => ({
    folderId, name: '项目', deletedAt: '2026-11-01T10:00:00Z', folderCount: 1, noteCount: 1, changed: true,
  }))
  nativeApi.createFolder.mockResolvedValue({
    folderId: '55555555-5555-4555-8555-555555555555',
    parentFolderId: null,
    name: '项目',
    createdAt: '2026-11-01T10:00:00Z',
    updatedAt: '2026-11-01T10:00:00Z',
  })
  nativeApi.renameFolder.mockResolvedValue({
    folderId: '55555555-5555-4555-8555-555555555555',
    parentFolderId: null,
    name: '项目',
    createdAt: '2026-11-01T10:00:00Z',
    updatedAt: '2026-11-01T10:00:00Z',
  })
  nativeApi.moveFolder.mockResolvedValue({
    folderId: '55555555-5555-4555-8555-555555555555',
    parentFolderId: null,
    name: '项目',
    createdAt: '2026-11-01T10:00:00Z',
    updatedAt: '2026-11-01T10:00:00Z',
  })
  nativeApi.moveNote.mockResolvedValue({ noteId, folderId: null, folderPath: [] })
  nativeApi.current.mockResolvedValue(material)
  nativeApi.recordingMarkers.mockImplementation(async (requestedNoteId: string, recordingId: string) => ({
    noteId: requestedNoteId, recordingId, sampleRateHz: 16_000, items: [],
  }))
  nativeApi.updateRecordingMarker.mockRejectedValue(new Error('N01 只读边界：本片不修改录音标记'))
  nativeApi.deleteRecordingMarker.mockRejectedValue(new Error('N01 只读边界：本片不删除录音标记'))
  nativeApi.processingStatus.mockResolvedValue({ asr: { taskId: null } })
  nativeApi.asrTasks.mockResolvedValue([])
  nativeApi.asrTask.mockRejectedValue(new Error('合成测试未配置转写任务'))
  nativeApi.asrSegments.mockResolvedValue({ total: 0, offset: 0, items: [] })
  nativeApi.versions.mockResolvedValue([material.upload])
  nativeApi.uploadSources.mockResolvedValue({
    total: 0,
    offset: 0,
    items: [],
    snapshotId: 'empty-snapshot',
  })
  nativeApi.version.mockImplementation(async (id: string) =>
    id === historyVersionId ? historyMaterial : material)
  nativeApi.begin.mockRejectedValue(new Error('N01 只读边界：本片不发起保存'))
  nativeApi.clone.mockRejectedValue(new Error('N01 只读边界：本片不发起保存'))
  nativeApi.uploadPart.mockRejectedValue(new Error('N01 只读边界：本片不发起保存'))
  nativeApi.complete.mockRejectedValue(new Error('N01 只读边界：本片不发起保存'))
  nativeApi.promote.mockRejectedValue(new Error('N01 只读边界：本片不设为当前版本'))
  nativeApi.resolveConflict.mockRejectedValue(new Error('N01 只读边界：本片不确认冲突'))
  quickApi.list.mockResolvedValue({
    items: [],
    totalCount: 0,
    page: 1,
    pageSize: 20,
    totalPages: 1,
  })
  quickApi.get.mockRejectedValue(new Error('N01 本片不读取旧闪念详情'))
})

afterEach(() => {
  cleanup()
  client?.clear()
  setApiBase('')
  vi.restoreAllMocks()
})

describe('AC-N01-01 路由与服务端读回列表', () => {
  it('nativeNotesRoutes 固定原生笔记路由 path', () => {
    expect(nativeNotesRoutes.map((route) => route.path)).toEqual([
      'native-notes',
      'native-notes/processing',
    ])
  })

  it('进入笔记页后列表来自服务端读回而非本地伪造，同步徽标与读回一致', async () => {
    page()

    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    expect(await screen.findByText('正文已同步')).toBeTruthy()
    expect(screen.getByText(/共 1 篇/)).toBeTruthy()
    expect(directoryCalls()).toEqual([
      { folderId: null, includeDescendants: false, offset: 0, limit: 50, order: 'recent_edited', cursor: null },
    ])
    expect(screen.queryByText('待同步')).toBeNull()
    expect(screen.queryByText('同步需重试')).toBeNull()
    expect(nativeApi.begin).not.toHaveBeenCalled()
    expect(nativeApi.promote).not.toHaveBeenCalled()
  })

  it('文件夹过滤走服务端 directory 参数而非本地过滤冒充同步结果', async () => {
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
      order?: string,
      cursor?: string | null,
    ) => {
      if (requestedFolderId === folderId) {
        return {
          folder,
          path: [folder],
          folders: [],
          total: 1,
          offset,
          items: [summary({ folderId, folderPath: [folder] })],
          nextCursor: null,
        }
      }
      const read = await nativeApi.notes(offset, limit, order, cursor)
      return { folder: null, path: [], folders: [folder], ...read }
    })

    page()
    expect(await screen.findByRole('button', { name: '项目' })).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '项目' }))

    expect(await screen.findByRole('heading', { name: '项目' })).toBeTruthy()
    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    expect(directoryCalls().at(-1)).toEqual({
      folderId, includeDescendants: true, offset: 0, limit: 50, order: 'recent_edited', cursor: null,
    })
    expect(screen.getByText(/实际位置：项目/)).toBeTruthy()
  })

  it('分页沿服务端 nextCursor 续读，末页 null 后不再请求', async () => {
    const first = summary({ title: '分页·首页' })
    const lastNoteId = '66666666-6666-4666-8666-866666666666'
    const second = summary({ noteId: lastNoteId, title: '分页·末页' })
    nativeApi.notes.mockImplementation(
      async (_offset: number, _limit: number, _order: string, cursor: string | null) => {
        if (!cursor) return { total: 2, offset: 0, items: [first], nextCursor: 'n01-round-1' }
        if (cursor === 'n01-round-1') return { total: 2, offset: 0, items: [second], nextCursor: null }
        throw new Error(`不应再请求：${cursor}`)
      })

    page()
    expect(await screen.findByText('分页·首页')).toBeTruthy()
    expect(cardIds()).toEqual([noteId])

    await userEvent.click(screen.getByRole('button', { name: '加载更多笔记' }))
    expect(await screen.findByText('分页·末页')).toBeTruthy()
    expect(cardIds()).toEqual([noteId, lastNoteId])
    expect(screen.queryByRole('button', { name: '加载更多笔记' })).toBeNull()
    expect(directoryCalls()).toEqual([
      { folderId: null, includeDescendants: false, offset: 0, limit: 50, order: 'recent_edited', cursor: null },
      { folderId: null, includeDescendants: false, offset: 0, limit: 50, order: 'recent_edited', cursor: 'n01-round-1' },
    ])
  })
})

describe('AC-N01-02 本地草稿保护边界', () => {
  it('进入笔记页恢复本机草稿为未保存状态，列表刷新不覆盖未提交草稿', async () => {
    saveNoteDraft({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    }, {
      title: '本机未提交草稿',
      blocks: [{ kind: 'markdown', id: blockId, text: '草稿正文不应被列表刷新覆盖' }],
      baseVersionId: versionId,
    })

    page(`/native-notes?note=${noteId}`)
    expect(await screen.findByText('已恢复本机未提交草稿')).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('本机未提交草稿')
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toBe('草稿正文不应被列表刷新覆盖')
    expect(screen.getAllByText('有未保存更改').length).toBeGreaterThan(0)
    expect(screen.queryByText('正文已同步。')).toBeNull()

    const before = directoryCalls().length
    await userEvent.click(screen.getByRole('button', { name: '刷新笔记库' }))
    await waitFor(() => expect(directoryCalls().length).toBeGreaterThan(before))
    // 刷新只重读服务端列表，不应把编辑器里的未提交草稿替换回服务端正文。
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('本机未提交草稿')
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toBe('草稿正文不应被列表刷新覆盖')
    expect(localStorage.getItem(noteDraftStorageKey({
      ownerId: authState.userId,
      serverBinding: window.location.origin,
      noteId,
    })!)).toContain('本机未提交草稿')
    expect(nativeApi.begin).not.toHaveBeenCalled()
  })

  it('无草稿时页面提示与服务端读回状态一致', async () => {
    page(`/native-notes?note=${noteId}`)

    expect(await screen.findByLabelText('笔记标题')).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).value).toBe('课堂笔记')
    // 管理员打开时编辑器徽标为「已从服务器载入」；普通账号为「无未保存更改」。
    // 本用例默认管理员会话，核对与服务端读回一致的已载入徽标，不把草稿恢复提示冒充成功。
    expect(await screen.findByText('已从服务器载入')).toBeTruthy()
    expect(screen.queryByText('无未保存更改')).toBeNull()
    expect(screen.queryByText('有未保存更改')).toBeNull()
    expect(screen.queryByText('已恢复本机未提交草稿')).toBeNull()
    expect(screen.queryByText('本机未提交草稿')).toBeNull()
    expect(listNoteDrafts(authState.userId, window.location.origin)).toEqual([])
  })

  it('草稿保护登记在有未提交修改时激活、干净状态时不激活', () => {
    const base = {
      noteId,
      title: '课堂笔记',
      baseVersionId: versionId,
      inkPending: false,
      inkEditorOpen: false,
      blocks: [{ kind: 'markdown' as const, id: blockId, text: '正文' }],
    }
    const dirty = noteDraftRegistrations({ ...base, textDirty: true, dirty: true })
    expect(dirty.text.active).toBe(true)
    expect(dirty.text.descriptor.id).toBe(`note-text:${noteId}`)
    expect(dirty.text.descriptor.saveHref).toBe(`/native-notes?note=${noteId}`)

    const clean = noteDraftRegistrations({ ...base, textDirty: false, dirty: false })
    expect(clean.text.active).toBe(false)
    expect(clean.photos.active).toBe(false)
    expect(clean.ink.active).toBe(false)
    expect(clean.material.active).toBe(false)
  })
})

describe('AC-N01-03 版本面板只读打开', () => {
  it('管理员打开笔记后版本历史来自读回值且不触发恢复写入', async () => {
    nativeApi.versions.mockResolvedValue([material.upload, historyMaterial.upload])

    page(`/native-notes?note=${noteId}`)
    expect(await screen.findByRole('heading', { name: '版本与保存编号' })).toBeTruthy()
    expect(await screen.findByRole('list', { name: '版本历史列表' })).toBeTruthy()
    expect(screen.getAllByText('当前版').length).toBeGreaterThan(0)
    expect(screen.getAllByText('历史版').length).toBeGreaterThan(0)
    expect(screen.getAllByText(versionId).length).toBeGreaterThan(0)
    expect(screen.getAllByText(historyVersionId).length).toBeGreaterThan(0)
    expect(screen.queryByText(/1 个版本 · 0 个冲突候选/)).toBeNull()
    expect(screen.getByText(/2 个版本/)).toBeTruthy()
    // 只读打开不发起设为当前版本或上传保存。
    expect(nativeApi.promote).not.toHaveBeenCalled()
    expect(nativeApi.begin).not.toHaveBeenCalled()
    expect(nativeApi.complete).not.toHaveBeenCalled()
  })

  it('打开历史版本只读查看，不自动恢复写入且不调用 promote', async () => {
    nativeApi.versions.mockResolvedValue([material.upload, historyMaterial.upload])

    page(`/native-notes?note=${noteId}`)
    await screen.findByRole('list', { name: '版本历史列表' })
    const historyButton = await screen.findByRole('button', { name: new RegExp(`查看版本 .*历史版.*${historyVersionId}`) })
    await userEvent.click(historyButton)

    expect((await screen.findByLabelText('笔记标题') as HTMLInputElement).value).toBe('历史版本笔记')
    expect(await screen.findByText(/这是一份历史版本，仅供查看/)).toBeTruthy()
    expect((screen.getByLabelText('笔记标题') as HTMLInputElement).disabled).toBe(true)
    await waitFor(() => expect(nativeApi.version).toHaveBeenCalledWith(historyVersionId, expect.any(AbortSignal)))
    expect(nativeApi.promote).not.toHaveBeenCalled()
    expect(nativeApi.begin).not.toHaveBeenCalled()
  })

  it('普通账号不展示版本历史与内部保存编号', async () => {
    authState.role = 'user'
    nativeApi.versions.mockResolvedValue([material.upload, historyMaterial.upload])

    page(`/native-notes?note=${noteId}`)
    expect(await screen.findByRole('heading', { name: '继续写这篇笔记' })).toBeTruthy()
    expect(screen.queryByRole('heading', { name: '版本与保存编号' })).toBeNull()
    expect(screen.queryByText('版本历史')).toBeNull()
    expect(screen.queryByText(versionId)).toBeNull()
    expect(screen.queryByText(historyVersionId)).toBeNull()
  })
})

describe('AC-N01-04 加载失败可重试', () => {
  it('首读失败给出错误状态与重试，不以空列表或旧数据冒充成功', async () => {
    nativeApi.notes.mockRejectedValueOnce(new Error('合成笔记库读取失败'))

    page()
    expect(await screen.findByText('笔记库读取失败')).toBeTruthy()
    expect(screen.getByText('合成笔记库读取失败')).toBeTruthy()
    expect(screen.queryByText('还没有原生笔记')).toBeNull()
    expect(screen.queryByText('正文已同步')).toBeNull()
    expect(document.querySelector('[data-note-id]')).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '重试读取' }))
    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    expect(screen.queryByText('笔记库读取失败')).toBeNull()
  })

  it('续页失败保留已读列表并给出可重试状态，不冒充续页成功', async () => {
    const secondId = '66666666-6666-4666-8666-866666666666'
    let failContinuation = true
    nativeApi.notes.mockImplementation(
      async (_offset: number, _limit: number, _order: string, cursor: string | null) => {
        if (!cursor) return { total: 2, offset: 0, items: [summary()], nextCursor: 'n01-retry-1' }
        if (cursor === 'n01-retry-1') {
          if (failContinuation) {
            failContinuation = false
            throw new Error('合成续页暂时失败')
          }
          return { total: 2, offset: 0, items: [summary({ noteId: secondId, title: '续页·重试后' })], nextCursor: null }
        }
        throw new Error(`不应再请求：${cursor}`)
      })

    page()
    expect(await screen.findByText('课堂笔记')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '加载更多笔记' }))

    expect(await screen.findByText('笔记库更新失败')).toBeTruthy()
    expect(screen.getByText(/已保留当前列表与浏览位置/)).toBeTruthy()
    expect(cardIds()).toEqual([noteId])
    expect(screen.queryByText('续页·重试后')).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '重试更新' }))
    expect(await screen.findByText('续页·重试后')).toBeTruthy()
    expect(cardIds()).toEqual([noteId, secondId])
    expect(within(document.body).queryByText('笔记库更新失败')).toBeNull()
  })
})
