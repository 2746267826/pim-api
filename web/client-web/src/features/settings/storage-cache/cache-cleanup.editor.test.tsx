// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { NativeNotesClient } from '@/features/native-notes/api'
import type { NoteMaterialVersion } from '@/features/native-notes/material-model'
import { NoteEditorPane } from '@/features/native-notes/note-material-editor'
import { SidebarContent } from '@/app/shell/sidebar'
import { uploadEngine } from '@/features/files/upload-engine'
import { clearObjectUrlCache, objectUrlCacheCounts, putCachedObjectUrl } from '@/lib/object-url-cache'
import { STORAGE_KEYS } from '@/lib/storage'
import { resetUnsavedDraftsForTests } from '@/lib/unsaved-drafts'
import { clearTemporaryWebCache, snapshotTemporaryCache } from './cache-cleanup'
import { StorageCacheLauncher } from './storage-cache-dialog'

const authState = vi.hoisted(() => ({
  user: { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', role: 'user' as const },
}))
vi.mock('@/features/auth/auth-context', () => ({ useAuth: () => authState }))
vi.mock('@/api/version', () => ({ useStatusSummary: () => ({ data: undefined }) }))
vi.mock('@/features/calendar/components/calendar-books-manager', () => ({ CalendarBooksManager: () => null }))

const ownerId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const serverBinding = 'https://pim-a.example'
const noteId = '11111111-1111-4111-8111-111111111111'
const versionId = '22222222-2222-4222-8222-222222222222'
const blockId = '33333333-3333-4333-8333-333333333333'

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
      blocks: [{ id: blockId, kind: 'markdown', text: '服务器上的正文' }],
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

let client: QueryClient
let nextObjectUrl = 0

beforeEach(() => {
  nextObjectUrl = 0
  Object.defineProperties(URL, {
    createObjectURL: { configurable: true, value: vi.fn(() => `blob:test-${++nextObjectUrl}`) },
    revokeObjectURL: { configurable: true, value: vi.fn() },
  })
})

afterEach(() => {
  cleanup()
  client?.clear()
  clearObjectUrlCache()
  resetUnsavedDraftsForTests()
  localStorage.clear()
  vi.restoreAllMocks()
})

describe('临时缓存清理与真实笔记编辑器', () => {
  it('真实编辑器与清理弹窗同屏显示 dirty note 和保存目标，确认前不触碰任一缓存', async () => {
    const user = userEvent.setup()
    localStorage.setItem('pim.apiBase', serverBinding)
    localStorage.setItem('pim.accessToken', 'secret-access-token')
    localStorage.setItem(STORAGE_KEYS.transferHistory, JSON.stringify([{
      id: 'history-1',
      fileName: 'ordinary.txt',
      fileSize: 12,
      targetPath: '/',
      fullPath: '/ordinary.txt',
      status: 'done',
      startedAt: 1,
      finishedAt: 2,
    }]))
    putCachedObjectUrl('thumbnail', 'thumb-1', new Blob(['thumbnail']))
    putCachedObjectUrl('player', 'player-1', new Blob(['player']))

    const api = {
      version: vi.fn(async () => material),
      editHistory: vi.fn(async () => ({
        canUndo: false,
        canRedo: false,
        revision: '44444444-4444-4444-8444-444444444444',
      })),
      fileBytes: vi.fn(),
    } as unknown as NativeNotesClient
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(['inactive-query'], { value: 1 })
    const editor = () => (
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <NoteEditorPane
            ownerId={ownerId}
            serverBinding={serverBinding}
            api={api}
            showVersionDetails
            versionId={versionId}
            onSaved={vi.fn()}
            promoteInFlight={false}
            promotingVersionId=""
            onPromoteVersion={vi.fn()}
          />
          <SidebarContent />
        </MemoryRouter>
      </QueryClientProvider>
    )
    render(editor())

    const textarea = await screen.findByLabelText('正文块 1') as HTMLTextAreaElement
    fireEvent.change(textarea, { target: { value: 'Q07-PRIVATE-NOTE-CONTENT' } })
    await waitFor(() => {
      expect(snapshotTemporaryCache(client, ownerId).unsavedDrafts.some((draft) =>
        draft.id === `note-text:${noteId}`)).toBe(true)
    })

    await user.click(screen.getByRole('button', { name: '存储与缓存' }))
    expect(await screen.findByText('笔记「课堂笔记」')).toBeTruthy()
    const saveLink = screen.getByRole('link', { name: '去保存' })
    expect(saveLink.getAttribute('href')).toBe(`/native-notes?note=${noteId}`)
    const clearButton = screen.getByRole('button', { name: '只清理临时缓存' }) as HTMLButtonElement
    expect(clearButton.disabled).toBe(true)
    expect(screen.queryByText('上次清理回执')).toBeNull()
    expect(client.getQueryCache().find({ queryKey: ['inactive-query'] })).toBeDefined()
    expect(objectUrlCacheCounts()).toEqual({ thumbnail: 1, player: 1 })
    expect(uploadEngine.historyCount()).toBe(1)
    expect(localStorage.getItem(STORAGE_KEYS.transferHistory)).not.toBeNull()
    expect(textarea.value).toBe('Q07-PRIVATE-NOTE-CONTENT')

    await user.click(screen.getByRole('checkbox', { name: '确认保留未保存编辑与 AI 草稿' }))
    await waitFor(() => expect(clearButton.disabled).toBe(false))
    await user.click(clearButton)

    expect(await screen.findByText('上次清理回执')).toBeTruthy()
    expect(client.getQueryCache().find({ queryKey: ['inactive-query'] })).toBeUndefined()
    expect(objectUrlCacheCounts()).toEqual({ thumbnail: 0, player: 0 })
    expect(uploadEngine.historyCount()).toBe(0)
    expect(localStorage.getItem(STORAGE_KEYS.transferHistory)).toBeNull()
    expect(screen.getByLabelText('正文块 1')).toBe(textarea)
    expect(textarea.value).toBe('Q07-PRIVATE-NOTE-CONTENT')
  }, 30_000)

  it('保留 active 编辑器查询、未保存正文与焦点，只移除未观察查询', async () => {
    const api = {
      version: vi.fn(async () => material),
      editHistory: vi.fn(async () => ({
        canUndo: false,
        canRedo: false,
        revision: '44444444-4444-4444-8444-444444444444',
      })),
      fileBytes: vi.fn(),
    } as unknown as NativeNotesClient
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(['inactive-query'], { value: 1 })

    const editor = () => (
      <QueryClientProvider client={client}>
        <NoteEditorPane
          ownerId={ownerId}
          serverBinding={serverBinding}
          api={api}
          showVersionDetails
          versionId={versionId}
          onSaved={vi.fn()}
          promoteInFlight={false}
          promotingVersionId=""
          onPromoteVersion={vi.fn()}
        />
      </QueryClientProvider>
    )
    const view = render(editor())

    const textarea = await screen.findByLabelText('正文块 1') as HTMLTextAreaElement
    textarea.focus()
    fireEvent.change(textarea, { target: { value: '尚未保存的正文' } })

    expect(document.activeElement).toBe(textarea)
    expect(textarea.value).toBe('尚未保存的正文')
    expect(snapshotTemporaryCache(client, ownerId)).toMatchObject({
      queryEntries: 1,
      inUseQueryEntries: 3,
    })
    const editHistoryQuery = client.getQueryCache().find({
      exact: true,
      queryKey: ['native-note-edit-history', ownerId, serverBinding, noteId],
    })
    expect(editHistoryQuery?.getObserversCount()).toBe(1)

    await act(async () => {
      const cleared = await clearTemporaryWebCache(client, ownerId)
      expect(cleared.queryEntries).toBe(1)
    })
    view.rerender(editor())

    expect(screen.getByLabelText('正文块 1')).toBe(textarea)
    expect(document.activeElement).toBe(textarea)
    expect(textarea.value).toBe('尚未保存的正文')
    expect(api.version).toHaveBeenCalledTimes(1)
    expect(api.editHistory).toHaveBeenCalledTimes(1)
    expect(client.getQueryCache().find({ exact: true, queryKey: ['inactive-query'] })).toBeUndefined()
    expect(client.getQueryCache().find({
      exact: true,
      queryKey: ['native-note-material', ownerId, serverBinding, versionId],
    })).toBeDefined()
    expect(client.getQueryCache().find({
      exact: true,
      queryKey: ['native-note-material-hydrated', ownerId, serverBinding, versionId],
    })).toBeDefined()
    expect(client.getQueryCache().find({
      exact: true,
      queryKey: ['native-note-edit-history', ownerId, serverBinding, noteId],
    })?.getObserversCount()).toBe(1)
  }, 30_000)
})
