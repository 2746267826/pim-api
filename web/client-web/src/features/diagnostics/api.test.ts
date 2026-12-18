import { afterEach, describe, expect, it, vi } from 'vitest'
import { bindBrowserRequestSession, clearTokens, setTokens } from '@/api/client'
import { STORAGE_KEYS, setString } from '@/lib/storage'
import { diagnosticsApi } from './api'
import type { DiagnosticEventUploadRequest } from './types'

describe('diagnostics API session binding', () => {
  afterEach(() => {
    clearTokens()
    vi.unstubAllGlobals()
  })

  it('rejects an old browser session before fetch after another tab changes credentials', async () => {
    setTokens('access-token-account-a', 'refresh-token-account-a')
    const accountASession = bindBrowserRequestSession()
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({
      code: 0,
      message: 'ok',
      data: { acceptedCount: 0, skippedCount: 0, rejectedCount: 0, items: [] },
    }), { status: 200, headers: { 'content-type': 'application/json' } }))
    vi.stubGlobal('fetch', fetchMock)

    // Cross-tab storage events replace the shared credentials without rebinding this tab's queue.
    setString(STORAGE_KEYS.accessToken, 'access-token-account-b')
    setString(STORAGE_KEYS.refreshToken, 'refresh-token-account-b')
    const request: DiagnosticEventUploadRequest = {
      deviceId: 'web-device-account-a',
      platform: 'web',
      events: [],
    }

    await expect(diagnosticsApi.uploadBatch(request, undefined, undefined, accountASession))
      .rejects.toMatchObject({ name: 'AbortError' })
    expect(fetchMock).not.toHaveBeenCalled()
  })
})
