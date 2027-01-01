// @vitest-environment jsdom
import { act, cleanup, renderHook, waitFor } from '@testing-library/react'
import { QueryClient } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { NoteDerivedDraftScope } from '@/features/ai/note-derived/draft-storage'

const scope: NoteDerivedDraftScope = {
  ownerId: '11111111-1111-4111-8111-111111111111',
  serverBinding: 'https://pim-a.example',
  artifactId: '22222222-2222-4222-8222-222222222222',
  sourceVersionId: '33333333-3333-4333-8333-333333333333',
  kind: 'CompleteRecord',
}

const transferHistory = [{
  id: 'history-1',
  fileName: 'a.txt',
  fileSize: 1,
  targetPath: '/',
  fullPath: '/a.txt',
  status: 'done' as const,
  startedAt: 1,
  finishedAt: 2,
}]

let nextUrl = 0
let queryClient: QueryClient

beforeEach(() => {
  vi.resetModules()
  localStorage.clear()
  nextUrl = 0
  Object.defineProperties(URL, {
    createObjectURL: { configurable: true, value: vi.fn(() => `blob:test-${++nextUrl}`) },
    revokeObjectURL: { configurable: true, value: vi.fn() },
  })
})

afterEach(() => {
  cleanup()
  queryClient?.clear()
  vi.restoreAllMocks()
})

async function loadModules() {
  const [cleanup, objectUrls, drafts, unsaved, upload, diagnostics, localErrors] = await Promise.all([
    import('./cache-cleanup'),
    import('@/lib/object-url-cache'),
    import('@/features/ai/note-derived/draft-storage'),
    import('@/lib/unsaved-drafts'),
    import('@/features/files/upload-engine'),
    import('@/lib/client-diagnostics'),
    import('@/features/diagnostics/local-errors'),
  ])
  return {
    ...cleanup,
    objectUrls,
    drafts,
    unsaved,
    uploadEngine: upload.uploadEngine,
    diagnostics,
    localErrors,
  }
}

describe('Web 临时缓存清理', () => {
  it('注入诊断 writer 时只传入脱敏后的失败类别与清理阶段', async () => {
    const modules = await loadModules()
    const writeDiagnostic = vi.fn()
    const failure = Object.assign(new Error(
      'https://pim-a.example?access_token=secret-token note=PRIVATE-NOTE',
    ), { name: 'QuotaExceededError' })
    const scope = 'test-client-scope'

    modules.recordTemporaryCacheClearFailure(failure, { scope, writeDiagnostic })

    expect(writeDiagnostic).toHaveBeenCalledTimes(1)
    expect(writeDiagnostic).toHaveBeenCalledWith({
      method: 'LOCAL',
      path: '/client/storage-cache/clear/quota-exceeded',
      kind: 'storage',
      errorType: 'QuotaExceededError',
      context: '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
      scope,
    })
    const diagnostic = JSON.stringify(writeDiagnostic.mock.calls)
    expect(diagnostic).not.toContain('secret-token')
    expect(diagnostic).not.toContain('PRIVATE-NOTE')
    expect(diagnostic).not.toContain('https://pim-a.example')
  })

  it('默认诊断 writer 按当前 client scope 持久化类型与固定上下文', async () => {
    localStorage.setItem('pim.apiBase', 'https://pim-a.example')
    localStorage.setItem('pim.accessToken', 'secret-access-token')
    const modules = await loadModules()
    const failure = Object.assign(new Error(
      'QuotaExceededError file=/home/alice/private-note.txt https://pim-a.example?access_token=secret-access-token note=PRIVATE-NOTE',
    ), { name: 'QuotaExceededError' })

    modules.recordTemporaryCacheClearFailure(failure)

    expect(modules.localErrors.listLocalCleanupDiagnostics()).toMatchObject([{
      errorType: 'QuotaExceededError',
      context: '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
    }])
    const diagnosticLog = localStorage.getItem(modules.localErrors.localCleanupDiagnosticsStorageKey()) ?? ''
    expect(diagnosticLog).toContain('QuotaExceededError')
    expect(diagnosticLog).toContain('浏览器存储空间不足，清理操作失败')
    expect(diagnosticLog).not.toContain('secret-access-token')
    expect(diagnosticLog).not.toContain('private-note.txt')
    expect(diagnosticLog).not.toContain('https://pim-a.example')
    expect(diagnosticLog).not.toContain('PRIVATE-NOTE')
  })

  it('清理开始时捕获的诊断 scope 在账号或服务器变更后仍被使用', async () => {
    const modules = await loadModules()
    localStorage.setItem('pim.apiBase', 'https://pim-a.example')
    localStorage.setItem('pim.accessToken', 'old-scope-token')
    const capturedScope = modules.diagnostics.captureClientDiagnosticScope()
    localStorage.setItem('pim.apiBase', 'https://pim-b.example')
    localStorage.removeItem('pim.accessToken')
    const failure = Object.assign(new Error('private URL and note details'), { name: 'AbortError' })

    modules.recordTemporaryCacheClearFailure(failure, { scope: capturedScope })

    expect(modules.localErrors.listLocalCleanupDiagnostics(capturedScope)).toMatchObject([{
      errorType: 'AbortError',
      context: '浏览器中止了缓存清理（AbortError）',
    }])
    expect(modules.localErrors.listLocalCleanupDiagnostics()).toEqual([])
    expect(modules.diagnostics.listClientDiagnostics(capturedScope)).toMatchObject([{
      path: '/client/storage-cache/clear/aborted',
    }])
    expect(modules.diagnostics.listClientDiagnostics()).toEqual([])
  })

  it('原型链上的异常名称按未知错误分类并且不写入异常原文', async () => {
    const modules = await loadModules()
    for (const name of ['toString', 'constructor'] as const) {
      const failure = Object.assign(
        new Error('https://private.example/?access_token=secret-access-token note=PRIVATE-NOTE'),
        { name },
      )
      expect(modules.temporaryCacheClearFailureMessage(failure)).toBe(
        '清理临时缓存失败（未知本机错误）',
      )
      modules.recordTemporaryCacheClearFailure(failure)
    }

    const records = modules.diagnostics.listClientDiagnostics()
    expect(records).toHaveLength(1)
    expect(records[0]).toMatchObject({
      method: 'LOCAL',
      path: '/client/storage-cache/clear/unknown',
      attempts: [
        { outcome: 'failed', kind: 'storage' },
        { outcome: 'failed', kind: 'storage' },
      ],
    })
    const diagnosticLog = localStorage.getItem(modules.diagnostics.clientDiagnosticStorageKey()) ?? ''
    expect(diagnosticLog).not.toContain('toString')
    expect(diagnosticLog).not.toContain('constructor')
    expect(diagnosticLog).not.toContain('private.example')
    expect(diagnosticLog).not.toContain('secret-access-token')
    expect(diagnosticLog).not.toContain('PRIVATE-NOTE')
  })

  it('只清理查询、缩略图、播放器和传输历史，保留草稿、令牌与服务器配置', async () => {
    localStorage.setItem('pim.apiBase', 'https://pim-a.example')
    localStorage.setItem('pim.accessToken', 'secret-token')
    localStorage.setItem('pim.refreshToken', 'secret-refresh')
    localStorage.setItem('pim.transferHistory', JSON.stringify(transferHistory))

    const modules = await loadModules()
    const clean = modules.drafts.persistStoredDraft(modules.drafts.createStoredDraft(scope, '已保存正文', 'head-1'))
    expect(clean.ok).toBe(true)
    if (!clean.ok) return
    const edited = modules.drafts.editStoredDraft(clean.value, '尚未保存的人工正文')
    expect(edited.ok).toBe(true)
    if (!edited.ok) return
    expect(modules.drafts.persistStoredDraft(edited.value).ok).toBe(true)
    const otherOwnerScope = { ...scope, ownerId: '99999999-9999-4999-8999-999999999999' }
    const otherOwnerDraft = modules.drafts.editStoredDraft(
      modules.drafts.createStoredDraft(otherOwnerScope, '其他账号已保存正文', 'head-other'),
      '其他账号未保存正文',
    )
    expect(otherOwnerDraft.ok).toBe(true)
    if (otherOwnerDraft.ok) expect(modules.drafts.persistStoredDraft(otherOwnerDraft.value).ok).toBe(true)
    const draftKey = modules.drafts.noteDerivedDraftStorageKey(scope)
    const otherOwnerDraftKey = modules.drafts.noteDerivedDraftStorageKey(otherOwnerScope)
    expect(draftKey).not.toBeNull()
    expect(otherOwnerDraftKey).not.toBeNull()

    modules.unsaved.registerUnsavedDraft({
      id: 'quick-note:draft',
      kind: 'quick-note',
      title: '未保存闪念',
      detail: '正文仍在弹窗中',
      saveHint: '在弹窗底部保存',
    })
    modules.objectUrls.putCachedObjectUrl('thumbnail', 'thumb-1', new Blob(['thumb']))
    modules.objectUrls.putCachedObjectUrl('player', 'player-1', new Blob(['player']))

    queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    queryClient.setQueryData(['q1'], { value: 1 })
    queryClient.setQueryData(['q2'], { value: 2 })
    queryClient.getMutationCache().build(queryClient, { mutationKey: ['save'], mutationFn: async () => 'ok' })

    const before = modules.snapshotTemporaryCache(queryClient, scope.ownerId)
    expect(before).toMatchObject({
      serverBinding: 'https://pim-a.example',
      queryEntries: 2,
      thumbnailEntries: 1,
      playerEntries: 1,
      transferHistoryEntries: 1,
    })
    expect(before.unsavedDrafts).toHaveLength(1)
    expect(before.aiDrafts).toHaveLength(1)

    const result = await modules.clearTemporaryWebCache(queryClient, scope.ownerId)
    expect(result).toMatchObject({
      serverBinding: 'https://pim-a.example',
      queryEntries: 2,
      thumbnailEntries: 1,
      playerEntries: 1,
      transferHistoryEntries: 1,
      preservedUnsavedDrafts: 1,
      preservedAiDrafts: 1,
    })

    expect(queryClient.getQueryCache().getAll()).toHaveLength(0)
    expect(queryClient.getMutationCache().getAll()).toHaveLength(1)
    expect(modules.objectUrls.objectUrlCacheCounts()).toEqual({ thumbnail: 0, player: 0 })
    expect(localStorage.getItem('pim.transferHistory')).toBeNull()
    expect(localStorage.getItem('pim.accessToken')).toBe('secret-token')
    expect(localStorage.getItem('pim.refreshToken')).toBe('secret-refresh')
    expect(localStorage.getItem('pim.apiBase')).toBe('https://pim-a.example')
    expect(draftKey ? localStorage.getItem(draftKey) : null).not.toBeNull()
    expect(otherOwnerDraftKey ? localStorage.getItem(otherOwnerDraftKey) : null).not.toBeNull()

    const after = modules.snapshotTemporaryCache(queryClient, scope.ownerId)
    expect(after.unsavedDrafts).toHaveLength(1)
    expect(after.aiDrafts).toHaveLength(1)
    expect(after.aiDrafts[0]?.binding.sourceVersionId).toBe(scope.sourceVersionId)

    const second = await modules.clearTemporaryWebCache(queryClient, scope.ownerId)
    expect(second).toMatchObject({
      queryEntries: 0,
      thumbnailEntries: 0,
      playerEntries: 0,
      transferHistoryEntries: 0,
      preservedUnsavedDrafts: 1,
      preservedAiDrafts: 1,
    })
    expect(URL.revokeObjectURL).toHaveBeenCalledTimes(2)

    modules.unsaved.resetUnsavedDraftsForTests()
  }, 30_000)

  it('清理回执只统计实际撤销的对象 URL，仍挂载的消费者释放后才撤销', async () => {
    const modules = await loadModules()
    const hook = renderHook(() => modules.objectUrls.useCachedBlobUrl(
      'thumbnail',
      'active-thumbnail',
      async () => new Blob(['thumbnail']),
    ))
    await waitFor(() => expect(hook.result.current.url).not.toBeNull())
    const url = hook.result.current.url!

    queryClient = new QueryClient()
    let result: Awaited<ReturnType<typeof modules.clearTemporaryWebCache>> | undefined
    await act(async () => {
      result = await modules.clearTemporaryWebCache(queryClient)
    })

    expect(result?.thumbnailEntries).toBe(0)
    expect(modules.objectUrls.objectUrlCacheCounts()).toMatchObject({ thumbnail: 1 })
    expect(URL.revokeObjectURL).not.toHaveBeenCalledWith(url)

    act(() => hook.unmount())
    expect(URL.revokeObjectURL).toHaveBeenCalledWith(url)
    expect(modules.objectUrls.objectUrlCacheCounts()).toMatchObject({ thumbnail: 0 })
  })
})
