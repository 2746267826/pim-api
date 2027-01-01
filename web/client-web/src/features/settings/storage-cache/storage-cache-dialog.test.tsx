// @vitest-environment jsdom
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  createStoredDraft,
  editStoredDraft,
  noteDerivedDraftStorageKey,
  persistStoredDraft,
  type NoteDerivedDraftScope,
} from '@/features/ai/note-derived/draft-storage'
import { resetUnsavedDraftsForTests, useUnsavedDraft } from '@/lib/unsaved-drafts'
import { clientDiagnosticStorageKey, listClientDiagnostics } from '@/lib/client-diagnostics'
import { notifySuccess } from '@/lib/notify'
import { listLocalCleanupDiagnostics } from '@/features/diagnostics/local-errors'
import { StorageCacheLauncher } from './storage-cache-dialog'
import * as cacheCleanup from './cache-cleanup'

vi.mock('@/lib/notify', () => ({ notifySuccess: vi.fn(), notifyError: vi.fn() }))

const authState = vi.hoisted(() => ({
  user: { id: '11111111-1111-4111-8111-111111111111', role: 'admin' } as { id: string; role: 'admin' | 'user' } | null,
}))
vi.mock('@/features/auth/auth-context', () => ({ useAuth: () => authState }))

let client: QueryClient

const ownerADraftScope: NoteDerivedDraftScope = {
  ownerId: '11111111-1111-4111-8111-111111111111',
  serverBinding: 'https://pim-a.example',
  artifactId: '22222222-2222-4222-8222-222222222222',
  sourceVersionId: '33333333-3333-4333-8333-333333333333',
  kind: 'CompleteRecord',
  noteId: '44444444-4444-4444-8444-444444444444',
}

function DirtyEditor() {
  useUnsavedDraft(true, {
    id: 'note-text:note-1',
    kind: 'note',
    title: '笔记「课堂笔记」',
    detail: '标题或正文修改仍在当前页面内存中，尚未保存到服务器。',
    saveHint: '返回笔记页后点击“保存笔记”。',
    saveHref: '/native-notes?note=note-1',
  })
  return <div>editor-mounted</div>
}

function renderLauncher() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['q1'], { value: 1 })
  return render(
    <QueryClientProvider client={client}>
      <MemoryRouter>
        <DirtyEditor />
        <StorageCacheLauncher />
      </MemoryRouter>
    </QueryClientProvider>,
  )
}

beforeEach(() => {
  authState.user = { id: ownerADraftScope.ownerId, role: 'admin' }
  localStorage.clear()
  resetUnsavedDraftsForTests()
  Object.defineProperties(HTMLElement.prototype, {
    hasPointerCapture: { configurable: true, value: () => false },
    setPointerCapture: { configurable: true, value: () => undefined },
    releasePointerCapture: { configurable: true, value: () => undefined },
    scrollIntoView: { configurable: true, value: () => undefined },
  })
})

afterEach(() => {
  cleanup()
  client?.clear()
  resetUnsavedDraftsForTests()
  localStorage.clear()
  vi.restoreAllMocks()
})

describe('常驻存储与缓存入口', () => {
  it('编辑器保持挂载时仍能列出未保存草稿，并要求确认后才清理', async () => {
    const user = userEvent.setup()
    localStorage.setItem('pim.accessToken', 'secret-token')
    renderLauncher()

    await user.click(screen.getByRole('button', { name: '存储与缓存' }))
    expect(await screen.findByText('笔记「课堂笔记」')).toBeTruthy()
    const confirm = screen.getByRole('button', { name: '只清理临时缓存' }) as HTMLButtonElement
    expect(confirm.disabled).toBe(true)

    await user.click(screen.getByRole('checkbox', { name: '确认保留未保存编辑与 AI 草稿' }))
    await waitFor(() => expect(confirm.disabled).toBe(false))
    await user.click(confirm)

    expect(await screen.findByText('上次清理回执')).toBeTruthy()
    expect(screen.getByText('editor-mounted')).toBeTruthy()
    expect(client.getQueryCache().getAll()).toHaveLength(0)
    expect(localStorage.getItem('pim.accessToken')).toBe('secret-token')
  }, 30_000)

  it('清理失败显示具体错误并记入脱敏本机诊断，不显示成功回执', async () => {
    const user = userEvent.setup()
    localStorage.setItem('pim.apiBase', 'https://pim-a.example')
    localStorage.setItem('pim.accessToken', 'secret-access-token')
    localStorage.setItem('pim.nativeNoteDraft.v1.sentinel', 'Q07-PRIVATE-NOTE-CONTENT')
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const failure = Object.assign(new Error(
      'QuotaExceededError while clearing https://pim-a.example?access_token=secret-access-token note=Q07-PRIVATE-NOTE-CONTENT',
    ), { name: 'QuotaExceededError' })
    vi.spyOn(cacheCleanup, 'clearTemporaryWebCache').mockRejectedValue(
      failure,
    )
    render(
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <StorageCacheLauncher />
        </MemoryRouter>
      </QueryClientProvider>,
    )

    await user.click(screen.getByRole('button', { name: '存储与缓存' }))
    await user.click(screen.getByRole('button', { name: '只清理临时缓存' }))

    expect(await screen.findByText('浏览器存储空间不足，清理操作失败（QuotaExceededError）')).toBeTruthy()
    expect(screen.queryByText('上次清理回执')).toBeNull()
    expect(notifySuccess).not.toHaveBeenCalled()
    expect(listClientDiagnostics()).toHaveLength(1)
    expect(listClientDiagnostics()[0]).toMatchObject({
      method: 'LOCAL',
      path: '/client/storage-cache/clear/quota-exceeded',
      resolved: false,
      attempts: [{ outcome: 'failed', kind: 'storage' }],
    })
    expect(listLocalCleanupDiagnostics()).toMatchObject([{
      errorType: 'QuotaExceededError',
      context: '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
    }])
    const diagnosticLog = localStorage.getItem(clientDiagnosticStorageKey()) ?? ''
    expect(diagnosticLog).not.toContain('secret-access-token')
    expect(diagnosticLog).not.toContain('Q07-PRIVATE-NOTE-CONTENT')
    expect(diagnosticLog).not.toContain('access_token=')
    expect(diagnosticLog).not.toContain('https://pim-a.example/')
    expect(diagnosticLog).toContain('/client/storage-cache/clear/quota-exceeded')
  })

  it('首次清理成功后再次失败时撤销旧清理回执', async () => {
    const user = userEvent.setup()
    client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const cleanupSpy = vi.spyOn(cacheCleanup, 'clearTemporaryWebCache')
      .mockResolvedValueOnce({
        serverBinding: 'https://pim-a.example',
        queryEntries: 1,
        thumbnailEntries: 1,
        playerEntries: 1,
        transferHistoryEntries: 1,
        preservedUnsavedDrafts: 0,
        preservedAiDrafts: 0,
        clearedAt: '2027-01-01T00:00:00Z',
      })
      .mockRejectedValueOnce(Object.assign(new Error('private detail'), { name: 'SecurityError' }))
    render(
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <StorageCacheLauncher />
        </MemoryRouter>
      </QueryClientProvider>,
    )

    await user.click(screen.getByRole('button', { name: '存储与缓存' }))
    const clearButton = screen.getByRole('button', { name: '只清理临时缓存' })
    await user.click(clearButton)
    expect(await screen.findByText('上次清理回执')).toBeTruthy()
    await waitFor(() => {
      expect((screen.getByRole('button', { name: '只清理临时缓存' }) as HTMLButtonElement).disabled).toBe(false)
    })

    await user.click(clearButton)

    expect(await screen.findByText('浏览器拒绝访问本机缓存（SecurityError）')).toBeTruthy()
    expect(screen.queryByText('上次清理回执')).toBeNull()
    expect(cleanupSpy).toHaveBeenCalledTimes(2)
  })

  it('同一服务器切换到其他账号后，弹窗不显示前一个账号的草稿或保存入口', async () => {
    const user = userEvent.setup()
    localStorage.setItem('pim.apiBase', 'https://pim-a.example')
    const clean = persistStoredDraft(createStoredDraft(ownerADraftScope, 'A 的已保存正文', 'head-a'))
    expect(clean.ok).toBe(true)
    if (!clean.ok) throw new Error('failed to seed draft')
    const edited = editStoredDraft(clean.value, 'A 的未保存正文')
    expect(edited.ok).toBe(true)
    if (!edited.ok) throw new Error('failed to edit draft')
    expect(persistStoredDraft(edited.value).ok).toBe(true)
    const draftKey = noteDerivedDraftStorageKey(ownerADraftScope)
    if (!draftKey) throw new Error('missing draft key')

    authState.user = { id: '99999999-9999-4999-8999-999999999999', role: 'admin' }
    client = new QueryClient()
    render(
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <StorageCacheLauncher />
        </MemoryRouter>
      </QueryClientProvider>,
    )

    await user.click(screen.getByRole('button', { name: '存储与缓存' }))
    expect(await screen.findByText('没有检测到当前账号的未保存编辑或本机 AI 草稿。')).toBeTruthy()
    expect(screen.queryByText('AI 草稿')).toBeNull()
    expect(screen.queryByText('去保存')).toBeNull()
    expect(localStorage.getItem(draftKey)).not.toBeNull()
  })

  it('普通账号的 AI 草稿提供可用的处理页入口，不暴露不可达的历史版本链接', async () => {
    const user = userEvent.setup()
    localStorage.setItem('pim.apiBase', 'https://pim-a.example')
    const ordinaryScope = {
      ...ownerADraftScope,
      artifactVersionId: '55555555-5555-4555-8555-555555555555',
    }
    const clean = persistStoredDraft(createStoredDraft(ordinaryScope, '已保存正文', 'head-a'))
    expect(clean.ok).toBe(true)
    if (!clean.ok) throw new Error('failed to seed draft')
    const edited = editStoredDraft(clean.value, '尚未保存的人工正文')
    expect(edited.ok).toBe(true)
    if (!edited.ok) throw new Error('failed to edit draft')
    expect(persistStoredDraft(edited.value).ok).toBe(true)

    authState.user = { id: ownerADraftScope.ownerId, role: 'user' }
    client = new QueryClient()
    render(
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <StorageCacheLauncher />
        </MemoryRouter>
      </QueryClientProvider>,
    )

    await user.click(screen.getByRole('button', { name: '存储与缓存' }))
    const link = await screen.findByRole('link', { name: '去处理页核对' })
    const target = new URL(link.getAttribute('href') ?? '', 'https://pim-web.example')
    expect(target.pathname).toBe('/native-notes/processing')
    expect(target.searchParams.get('noteId')).toBe(ownerADraftScope.noteId)
    expect(target.searchParams.get('artifactVersionId')).toBe('55555555-5555-4555-8555-555555555555')
    expect(target.searchParams.has('version')).toBe(false)
    expect(screen.queryByText('去保存')).toBeNull()
    expect(screen.queryByText(/来源版本/)).toBeNull()
  })

  it('缺少笔记定位的旧 AI 草稿降级为手动核对入口', async () => {
    const user = userEvent.setup()
    localStorage.setItem('pim.apiBase', 'https://pim-a.example')
    const legacyScope: NoteDerivedDraftScope = {
      ownerId: ownerADraftScope.ownerId,
      serverBinding: ownerADraftScope.serverBinding,
      artifactId: ownerADraftScope.artifactId,
      sourceVersionId: ownerADraftScope.sourceVersionId,
      kind: 'CompleteRecord',
    }
    const clean = persistStoredDraft(createStoredDraft(legacyScope, '旧版已保存正文', 'head-a'))
    expect(clean.ok).toBe(true)
    if (!clean.ok) throw new Error('failed to seed draft')
    const edited = editStoredDraft(clean.value, '旧版未保存正文')
    expect(edited.ok).toBe(true)
    if (!edited.ok) throw new Error('failed to edit draft')
    expect(persistStoredDraft(edited.value).ok).toBe(true)

    authState.user = { id: ownerADraftScope.ownerId, role: 'user' }
    client = new QueryClient()
    render(
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <StorageCacheLauncher />
        </MemoryRouter>
      </QueryClientProvider>,
    )

    await user.click(screen.getByRole('button', { name: '存储与缓存' }))
    const link = await screen.findByRole('link', { name: '去处理页手动核对' })
    expect(link.getAttribute('href')).toBe('/native-notes/processing')
    expect(screen.getByText(/缺少笔记定位信息/)).toBeTruthy()
  })
})
