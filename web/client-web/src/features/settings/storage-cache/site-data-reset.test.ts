// @vitest-environment jsdom
import { QueryClient } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

let queryClient: QueryClient

beforeEach(() => {
  vi.resetModules()
  localStorage.clear()
  sessionStorage.clear()
  queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  Object.defineProperties(URL, {
    createObjectURL: { configurable: true, value: vi.fn(() => 'blob:site-reset') },
    revokeObjectURL: { configurable: true, value: vi.fn() },
  })
})

afterEach(() => {
  queryClient.clear()
  localStorage.clear()
  sessionStorage.clear()
  vi.restoreAllMocks()
})

describe('Web 站点数据重置', () => {
  it('清除 PIM 本机数据、登录凭据、服务器地址与缓存，同时保留其他站点的存储项', async () => {
    localStorage.setItem('pim.accessToken', 'access-secret')
    localStorage.setItem('pim.refreshToken', 'refresh-secret')
    localStorage.setItem('pim.apiBase', 'https://pim-a.example')
    localStorage.setItem('pim.apiBaseHistory', JSON.stringify(['https://pim-a.example']))
    localStorage.setItem('pim.noteDerivedDraft.v1/example', 'local-draft')
    localStorage.setItem('pim.noteDerivedHistoryIntent.v1/example', 'local-history-intent')
    localStorage.setItem('another-app.preference', 'keep')
    sessionStorage.setItem('pim:native-notes:return-version:user-a:server-a', 'note-a')
    sessionStorage.setItem('another-app.tab', 'keep')

    queryClient.setQueryData(['site-data'], { value: 'cached' })
    queryClient.getMutationCache().build(queryClient, {
      mutationKey: ['site-data', 'save'],
      mutationFn: async () => 'saved',
    })
    const [resetModule, objectUrls, upload] = await Promise.all([
      import('./site-data-reset'),
      import('@/lib/object-url-cache'),
      import('@/features/files/upload-engine'),
    ])
    objectUrls.putCachedObjectUrl('thumbnail', 'site-thumbnail', new Blob(['image']))
    localStorage.setItem('pim.transferHistory', JSON.stringify([{
      id: 'history-1',
      fileName: 'draft.txt',
      fileSize: 1,
      targetPath: '/',
      fullPath: '/draft.txt',
      status: 'done',
      startedAt: 1,
      finishedAt: 2,
    }]))
    expect(upload.uploadEngine.historyCount()).toBe(1)

    const apiBaseChanged = vi.fn()
    window.addEventListener('pim:api-base-changed', apiBaseChanged)
    const result = await resetModule.resetWebSiteData(queryClient)
    window.removeEventListener('pim:api-base-changed', apiBaseChanged)

    expect(result).toMatchObject({
      sessionStorageEntries: 1,
      queryEntries: 1,
      mutationEntries: 1,
      objectUrlEntries: 1,
    })
    expect(result.localStorageEntries).toBeGreaterThanOrEqual(6)
    expect(localStorage.getItem('another-app.preference')).toBe('keep')
    expect(localStorage.getItem('pim.noteDerivedHistoryIntent.v1/example')).toBeNull()
    expect(localStorage.length).toBe(2)
    expect(sessionStorage.getItem('another-app.tab')).toBe('keep')
    expect(sessionStorage.length).toBe(1)
    expect(queryClient.getQueryCache().getAll()).toHaveLength(0)
    expect(queryClient.getMutationCache().getAll()).toHaveLength(0)
    expect(objectUrls.objectUrlCacheCounts()).toEqual({ thumbnail: 0, player: 0 })
    expect(URL.revokeObjectURL).toHaveBeenCalledWith('blob:site-reset')
    expect(upload.uploadEngine.historyCount()).toBe(0)
    expect(Number(localStorage.getItem('pim.transferHistoryClearEpoch'))).toBe(1)
    expect(apiBaseChanged).toHaveBeenCalledTimes(1)
  })
})
