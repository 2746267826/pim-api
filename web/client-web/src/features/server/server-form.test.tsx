// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter, Route, Routes } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { strFromU8, unzipSync } from 'fflate'
import {
  createStoredDraft,
  editStoredDraft,
  noteDerivedDraftStorageKey,
  persistStoredDraft,
  type NoteDerivedDraftScope,
} from '@/features/ai/note-derived/draft-storage'
import { clearObjectUrlCache, objectUrlCacheCounts, putCachedObjectUrl } from '@/lib/object-url-cache'
import { listUnsavedDrafts, registerUnsavedDraft, resetUnsavedDraftsForTests } from '@/lib/unsaved-drafts'
import { STORAGE_KEYS, remove } from '@/lib/storage'
import {
  clientDiagnosticScope,
  clientDiagnosticStorageKey,
  listClientDiagnostics,
} from '@/lib/client-diagnostics'
import { listLocalCleanupDiagnostics, localCleanupDiagnosticsStorageKey } from '@/features/diagnostics/local-errors'
import { buildLocalDiagnosticZip } from '@/features/diagnostics/local-export'
import { ServerForm } from './server-form'
import * as cacheCleanup from '@/features/settings/storage-cache/cache-cleanup'
import { notifyError, notifySuccess } from '@/lib/notify'

vi.mock('@/lib/notify', () => ({ notifyError: vi.fn(), notifySuccess: vi.fn() }))

const scope: NoteDerivedDraftScope = {
  ownerId: '11111111-1111-4111-8111-111111111111',
  serverBinding: 'https://pim-a.example',
  artifactId: '22222222-2222-4222-8222-222222222222',
  sourceVersionId: '33333333-3333-4333-8333-333333333333',
  kind: 'CompleteRecord',
}

let client: QueryClient

function seedDirtyAiDraft(): string {
  const clean = persistStoredDraft(createStoredDraft(scope, '已保存正文', 'head-1'))
  expect(clean.ok).toBe(true)
  if (!clean.ok) throw new Error('failed to seed clean draft')
  const edited = editStoredDraft(clean.value, '尚未保存的人工正文')
  expect(edited.ok).toBe(true)
  if (!edited.ok) throw new Error('failed to edit draft')
  expect(persistStoredDraft(edited.value).ok).toBe(true)
  const key = noteDerivedDraftStorageKey(scope)
  if (!key) throw new Error('missing draft key')
  return key
}

function renderForm() {
  client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <MemoryRouter>
      <QueryClientProvider client={client}>
        <ServerForm mode="settings" />
      </QueryClientProvider>
    </MemoryRouter>,
  )
}

beforeEach(() => {
  localStorage.clear()
  resetUnsavedDraftsForTests()
  clearObjectUrlCache()
  Object.defineProperties(URL, {
    createObjectURL: { configurable: true, value: vi.fn(() => `blob:server-switch-${Math.random()}`) },
    revokeObjectURL: { configurable: true, value: vi.fn() },
  })
})

afterEach(() => {
  cleanup()
  client?.clear()
  resetUnsavedDraftsForTests()
  clearObjectUrlCache()
  localStorage.clear()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('服务器切换', () => {
  it('保存归一化后相同的服务器地址时保留会话与页面缓存', async () => {
    const user = userEvent.setup()
    const transferHistory = [{
      id: 'h1',
      fileName: 'a.txt',
      fileSize: 1,
      targetPath: '/',
      fullPath: '/a.txt',
      status: 'done',
      startedAt: 1,
      finishedAt: 2,
    }]
    localStorage.setItem(STORAGE_KEYS.apiBase, 'https://pim-a.example')
    localStorage.setItem(STORAGE_KEYS.accessToken, 'current-access')
    localStorage.setItem(STORAGE_KEYS.refreshToken, 'current-refresh')
    localStorage.setItem(STORAGE_KEYS.transferHistory, JSON.stringify(transferHistory))

    renderForm()
    client.setQueryData(['retained'], { value: 'current-server-data' })

    const input = screen.getByLabelText('API 地址')
    await user.clear(input)
    await user.type(input, 'https://pim-a.example/api/v1/')
    await user.click(screen.getByRole('button', { name: '保存并重新登录' }))

    expect(screen.getByLabelText('API 地址')).toBeTruthy()
    expect(localStorage.getItem(STORAGE_KEYS.apiBase)).toBe('https://pim-a.example')
    expect(localStorage.getItem(STORAGE_KEYS.accessToken)).toBe('current-access')
    expect(localStorage.getItem(STORAGE_KEYS.refreshToken)).toBe('current-refresh')
    expect(localStorage.getItem(STORAGE_KEYS.transferHistory)).toBe(JSON.stringify(transferHistory))
    expect(client.getQueryData(['retained'])).toEqual({ value: 'current-server-data' })
  }, 30_000)

  it('清理上一服务器的临时缓存并要求重新登录，同时保留 AI 草稿和未保存编辑', async () => {
    const user = userEvent.setup()
    localStorage.setItem(STORAGE_KEYS.apiBase, 'https://pim-a.example')
    localStorage.setItem(STORAGE_KEYS.accessToken, 'old-access')
    localStorage.setItem(STORAGE_KEYS.refreshToken, 'old-refresh')
    localStorage.setItem(STORAGE_KEYS.transferHistory, JSON.stringify([{ id: 'h1', fileName: 'a.txt', fileSize: 1, targetPath: '/', fullPath: '/a.txt', status: 'done', startedAt: 1, finishedAt: 2 }]))
    const draftKey = seedDirtyAiDraft()
    registerUnsavedDraft({
      id: 'quick-note:draft',
      kind: 'quick-note',
      title: '未保存闪念',
      detail: '正文仍在弹窗中',
      saveHint: '在弹窗底部保存',
    })
    putCachedObjectUrl('thumbnail', 'thumb-1', new Blob(['thumb']))
    putCachedObjectUrl('player', 'player-1', new Blob(['player']))

    client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(['files'], [{ id: 'f1' }])

    render(
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/settings/server']}>
          <Routes>
            <Route path="/settings/server" element={<ServerForm mode="settings" />} />
            <Route path="/settings" element={<p>settings-arrived</p>} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>,
    )

    const input = screen.getByLabelText('API 地址')
    await user.clear(input)
    await user.type(input, 'https://pim-b.example')
    await user.click(screen.getByRole('button', { name: '保存并重新登录' }))

    expect(await screen.findByText('settings-arrived')).toBeTruthy()
    expect(localStorage.getItem(STORAGE_KEYS.apiBase)).toBe('https://pim-b.example')
    expect(localStorage.getItem(STORAGE_KEYS.accessToken)).toBeNull()
    expect(localStorage.getItem(STORAGE_KEYS.refreshToken)).toBeNull()
    expect(localStorage.getItem(STORAGE_KEYS.transferHistory)).toBeNull()
    expect(client.getQueryCache().getAll()).toHaveLength(0)
    expect(objectUrlCacheCounts()).toEqual({ thumbnail: 0, player: 0 })
    expect(localStorage.getItem(draftKey)).not.toBeNull()
    expect(listUnsavedDrafts()).toHaveLength(1)
  }, 30_000)

  it('服务器切换清理失败使用清理启动时 scope，并排除原始异常内容', async () => {
    const user = userEvent.setup()
    localStorage.setItem(STORAGE_KEYS.apiBase, 'https://pim-a.example')
    localStorage.setItem(STORAGE_KEYS.accessToken, 'old-access-secret')
    const previousScope = clientDiagnosticScope()
    const failure = Object.assign(new Error(
      'https://pim-a.example/private?access_token=old-access-secret file=/private/note.txt body=PRIVATE-NOTE',
    ), { name: 'QuotaExceededError' })
    let rejectCleanup: ((reason: unknown) => void) | undefined
    vi.spyOn(cacheCleanup, 'clearTemporaryWebCache').mockImplementation(() => new Promise((_, reject) => {
      rejectCleanup = reject
    }))
    renderForm()
    client.setQueryData(['awaiting-cleanup'], { value: 'old cache' })

    const input = screen.getByLabelText('API 地址')
    await user.clear(input)
    await user.type(input, 'https://pim-b.example')
    await user.click(screen.getByRole('button', { name: '保存并重新登录' }))

    await waitFor(() => expect(rejectCleanup).toBeDefined())
    const cleanupScope = clientDiagnosticScope()
    localStorage.setItem(STORAGE_KEYS.apiBase, 'https://pim-c.example')
    localStorage.setItem(STORAGE_KEYS.accessToken, 'new-account-secret')
    rejectCleanup?.(failure)
    await waitFor(() => expect(listLocalCleanupDiagnostics(cleanupScope)).toHaveLength(1))
    await waitFor(() => expect(client.getQueryData(['awaiting-cleanup'])).toBeUndefined())
    const currentScope = clientDiagnosticScope()
    expect(listLocalCleanupDiagnostics(cleanupScope)).toMatchObject([{
      errorType: 'QuotaExceededError',
      context: '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
    }])
    const storedCleanup = localStorage.getItem(localCleanupDiagnosticsStorageKey(cleanupScope)) ?? ''
    const storedClientDiagnostics = localStorage.getItem(clientDiagnosticStorageKey(cleanupScope)) ?? ''
    expect(listClientDiagnostics(cleanupScope)).toMatchObject([{
      method: 'LOCAL',
      path: '/client/storage-cache/clear/quota-exceeded',
    }])
    expect(localStorage.getItem(localCleanupDiagnosticsStorageKey(previousScope))).toBeNull()
    expect(localStorage.getItem(clientDiagnosticStorageKey(previousScope))).toBeNull()
    expect(localStorage.getItem(localCleanupDiagnosticsStorageKey(currentScope))).toBeNull()
    expect(localStorage.getItem(clientDiagnosticStorageKey(currentScope))).toBeNull()
    for (const stored of [storedCleanup, storedClientDiagnostics]) {
      expect(stored).not.toContain('old-access-secret')
      expect(stored).not.toContain('new-account-secret')
      expect(stored).not.toContain('/private/note.txt')
      expect(stored).not.toContain('PRIVATE-NOTE')
      expect(stored).not.toContain('https://pim-a.example/private')
    }
  }, 30_000)

  it('服务器切换清理失败显示具体错误，重新登录后仍可从本机诊断导出', async () => {
    const user = userEvent.setup()
    localStorage.setItem(STORAGE_KEYS.apiBase, 'https://pim-a.example')
    localStorage.setItem(STORAGE_KEYS.accessToken, 'old-access-secret')
    const failure = Object.assign(new Error(
      'https://pim-a.example/private?access_token=old-access-secret file=/private/note.txt body=PRIVATE-NOTE',
    ), { name: 'SecurityError' })
    vi.spyOn(cacheCleanup, 'clearTemporaryWebCache').mockRejectedValue(failure)
    renderForm()

    const input = screen.getByLabelText('API 地址')
    await user.clear(input)
    await user.type(input, 'https://pim-b.example')
    await user.click(screen.getByRole('button', { name: '保存并重新登录' }))

    await waitFor(() => expect(notifyError).toHaveBeenCalledWith(
      '服务器地址已保存，但临时缓存清理失败',
      { description: '浏览器拒绝访问本机缓存（SecurityError）' },
    ))
    expect(notifySuccess).not.toHaveBeenCalledWith('服务器地址已保存')
    expect(localStorage.getItem(STORAGE_KEYS.apiBase)).toBe('https://pim-b.example')

    const anonymousScope = clientDiagnosticScope()
    expect(anonymousScope).toBe('https://pim-b.example|anonymous')
    expect(listLocalCleanupDiagnostics(anonymousScope)).toMatchObject([{
      errorType: 'SecurityError',
      context: '浏览器拒绝访问本机缓存（SecurityError）',
    }])

    localStorage.setItem(STORAGE_KEYS.accessToken, 'new-account-token')
    expect(clientDiagnosticScope()).not.toBe(anonymousScope)
    const blob = await buildLocalDiagnosticZip()
    const archive = unzipSync(new Uint8Array(await blob.arrayBuffer()))
    const cleanupErrors = strFromU8(archive['cleanup-errors.json']!)
    expect(cleanupErrors).toContain('SecurityError')
    expect(cleanupErrors).toContain('浏览器拒绝访问本机缓存（SecurityError）')
    expect(cleanupErrors).not.toContain('old-access-secret')
    expect(cleanupErrors).not.toContain('/private/note.txt')
    expect(cleanupErrors).not.toContain('PRIVATE-NOTE')
    expect(cleanupErrors).not.toContain('https://pim-a.example/private')
  }, 30_000)
})

describe('服务器连接表单传输门禁（Q04）', () => {
  beforeEach(() => {
    remove(STORAGE_KEYS.apiBase)
    remove(STORAGE_KEYS.apiBaseHistory)
  })

  it('远程 HTTP 在测试连接与保存前即被禁用并显示原因', async () => {
    renderForm()

    const input = screen.getByLabelText('API 地址')
    fireEvent.change(input, { target: { value: 'http://notes.example.com:5858' } })

    expect(screen.getByRole('alert').textContent).toContain('远程服务器必须使用 HTTPS')
    expect((screen.getByRole('button', { name: '测试连接' }) as HTMLButtonElement).disabled).toBe(true)
    expect((screen.getByRole('button', { name: '保存并重新登录' }) as HTMLButtonElement).disabled).toBe(true)
  })

  it('同源默认与 HTTPS 地址仍可测试和保存', async () => {
    renderForm()

    expect((screen.getByRole('button', { name: '测试连接' }) as HTMLButtonElement).disabled).toBe(false)

    const input = screen.getByLabelText('API 地址')
    fireEvent.change(input, { target: { value: 'https://notes.example.com' } })

    expect((screen.getByRole('button', { name: '测试连接' }) as HTMLButtonElement).disabled).toBe(false)
    expect((screen.getByRole('button', { name: '保存并重新登录' }) as HTMLButtonElement).disabled).toBe(false)
  })

  it('HTTPS 连接失败时提示核对证书链、域名与有效期', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')))
    renderForm()

    fireEvent.change(screen.getByLabelText('API 地址'), { target: { value: 'https://notes.example.com' } })
    fireEvent.click(screen.getByRole('button', { name: '测试连接' }))

    const alert = await screen.findByText(/HTTPS 连接被浏览器阻止/)
    expect(alert.textContent).toContain('证书链')
    expect(alert.textContent).toContain('域名')
    expect(alert.textContent).toContain('有效期')
  })

  it('已保存的旧远程 HTTP 地址显示迁移阻断而不是静默同源', () => {
    localStorage.setItem(STORAGE_KEYS.apiBase, 'http://notes.example.com:5858')
    renderForm()

    expect((screen.getByLabelText('API 地址') as HTMLInputElement).value)
      .toBe('http://notes.example.com:5858')
    expect(screen.getAllByRole('alert').map((node) => node.textContent).join('\n'))
      .toContain('已保存的远程服务器地址')
    expect((screen.getByRole('button', { name: '测试连接' }) as HTMLButtonElement).disabled).toBe(true)
    expect((screen.getByRole('button', { name: '保存并重新登录' }) as HTMLButtonElement).disabled).toBe(true)
  })
})
