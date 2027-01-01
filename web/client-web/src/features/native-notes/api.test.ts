// @vitest-environment node
import { beforeEach, describe, expect, it, vi } from 'vitest'

const apiGet = vi.hoisted(() => vi.fn())
const apiPost = vi.hoisted(() => vi.fn())
const apiPut = vi.hoisted(() => vi.fn())
const apiPutBinary = vi.hoisted(() => vi.fn())
const apiDelete = vi.hoisted(() => vi.fn())

vi.mock('@/api/client', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/api/client')>()
  return { ...actual, apiGet, apiPost, apiPut, apiPutBinary, apiDelete }
})

import { bindNativeNotesApi } from './api'

beforeEach(() => {
  apiGet.mockReset()
  apiPost.mockReset()
  apiPut.mockReset()
  apiPutBinary.mockReset()
  apiDelete.mockReset()
})

describe('native notes workspace-bound API', () => {
  it('merges the workspace abort signal into version reads', async () => {
    const controller = new AbortController()
    const assertActive = vi.fn()
    const api = bindNativeNotesApi({ getSignal: () => controller.signal, assertActive })
    apiGet.mockResolvedValue([])

    await expect(api.versions('note-id')).resolves.toEqual([])
    const [path, options] = apiGet.mock.calls[0] as [
      string,
      { signal?: AbortSignal; assertActive?: () => void },
    ]
    expect(path).toBe('/api/v1/native-notes/note-id/versions')
    expect(options.assertActive).toBe(assertActive)
    expect(options.signal).toBeInstanceOf(AbortSignal)
    expect(options.signal?.aborted).toBe(false)

    controller.abort()
    expect(options.signal?.aborted).toBe(true)
  })

  it('refuses version reads and promote after the workspace is no longer active', () => {
    const switched = new Error('workspace switched')
    const api = bindNativeNotesApi({
      assertActive: () => {
        throw switched
      },
    })

    expect(() => api.current('note-id')).toThrow(switched)
    expect(() => api.promote('version-id', 'current-id', 'operation-id')).toThrow(switched)
    expect(() => api.resolveConflict('candidate-id', 'current-id', 'operation-id')).toThrow(switched)
    expect(apiGet).not.toHaveBeenCalled()
    expect(apiPost).not.toHaveBeenCalled()
  })

  it('passes the workspace assertion, expected current version, and operation ID to promote', async () => {
    const assertActive = vi.fn()
    const api = bindNativeNotesApi({ assertActive })
    apiPost.mockResolvedValue({ versionId: 'version-id' })

    await api.promote('version-id', 'current-id', 'operation-id')

    expect(apiPost).toHaveBeenCalledWith(
      '/api/v1/native-notes/versions/version-id/promote',
      { expectedCurrentVersionId: 'current-id', operationId: 'operation-id' },
      expect.objectContaining({ assertActive }),
    )
  })

  it('posts resolve-conflict with the candidate, expected current version, and operation ID', async () => {
    const assertActive = vi.fn()
    const api = bindNativeNotesApi({ assertActive })
    apiPost.mockResolvedValue({ versionId: 'candidate-id' })

    await api.resolveConflict('candidate-id', 'current-id', 'operation-id', [
      { memberId: 'photo-block-id', useCandidate: true },
    ])

    expect(apiPost).toHaveBeenCalledWith(
      '/api/v1/native-notes/versions/candidate-id/resolve-conflict',
      {
        expectedCurrentVersionId: 'current-id',
        operationId: 'operation-id',
        memberResolutions: [{ memberId: 'photo-block-id', useCandidate: true }],
      },
      expect.objectContaining({ assertActive }),
    )
  })

  it('routes online member reads, snapshots, chunk uploads, and completion through the workspace session', async () => {
    const assertActive = vi.fn()
    const api = bindNativeNotesApi({ assertActive })
    const body = {
      versionId: 'version-id',
      baseVersionId: 'base-version-id',
      inputJson: '{}',
      manifestJson: '{}',
    }
    const bytes = new Blob([new Uint8Array([1, 2, 3])])
    apiGet.mockResolvedValue({ versionId: 'version-id', members: [] })
    apiPost.mockResolvedValue({ versionId: 'version-id' })
    apiPutBinary.mockResolvedValue('ok')

    await api.members('note-id')
    await api.beginMemberSync('note-id', body)
    await api.uploadMemberPart('version-id', 2, 3, bytes, 'abc123')
    await api.completeMemberSync('version-id')

    expect(apiGet).toHaveBeenCalledWith(
      '/api/v1/native-notes/note-id/members',
      expect.objectContaining({ assertActive }),
    )
    expect(apiPost).toHaveBeenNthCalledWith(1,
      '/api/v1/native-notes/note-id/member-sync', body, expect.objectContaining({ assertActive }),
    )
    expect(apiPutBinary).toHaveBeenCalledWith(
      '/api/v1/native-notes/member-sync/version-id/members/2/parts/3?sha256=abc123',
      bytes, 'application/octet-stream', expect.objectContaining({ assertActive }),
    )
    expect(apiPost).toHaveBeenNthCalledWith(2,
      '/api/v1/native-notes/member-sync/version-id/complete', {}, expect.objectContaining({ assertActive }),
    )
  })

  it('routes one sealed recording chunk through the recording identity endpoint', async () => {
    const api = bindNativeNotesApi({ assertActive: vi.fn() })
    const body = {
      versionId: 'version-id',
      baseVersionId: 'base-version-id',
      inputJson: '{}',
      manifestJson: '{}',
    }
    apiPost.mockResolvedValue({ versionId: 'version-id' })

    await api.beginRecordingSegment('note-id', 'recording-id', 4, 7, body)

    expect(apiPost).toHaveBeenCalledWith(
      '/api/v1/native-notes/note-id/recordings/recording-id/segments/4/chunks/7/uploads',
      body, expect.objectContaining({ assertActive: expect.any(Function) }),
    )
  })

  it('reads account upload sources with uploading versions and snapshot paging', async () => {
    const assertActive = vi.fn()
    const api = bindNativeNotesApi({ assertActive })
    apiGet.mockResolvedValue({
      total: 0,
      offset: 50,
      items: [],
      snapshotId: 'snapshot-1',
    })

    await api.uploadSources(50, 25, true)

    expect(apiGet).toHaveBeenCalledWith(
      '/api/v1/native-notes/asr-tasks/sources?offset=50&limit=25&includeUploading=true',
      expect.objectContaining({ assertActive }),
    )
  })

  it('uses the confirmed favorites, marker, lease and bulk HTTP contracts', async () => {
    const api = bindNativeNotesApi({ assertActive: () => undefined })
    apiGet.mockResolvedValue({ items: [], total: 0, offset: 0, folders: [], path: [] })
    apiPut.mockResolvedValue({ noteId: 'note-id', sessionId: 'recording-id', active: true })
    apiPost.mockResolvedValue({ folderIds: [], noteIds: [] })
    apiDelete.mockResolvedValue('')

    await api.favorites(0, 50, 'recent_created', null)
    expect(apiGet).toHaveBeenCalledWith(
      '/api/v1/native-notes/favorites?offset=0&limit=50&sort=recent_created',
      expect.any(Object),
    )

    await api.setMarkers('note-id', { isPinned: true })
    expect(apiPut).toHaveBeenCalledWith(
      '/api/v1/native-notes/note-id/markers',
      { isPinned: true },
      expect.any(Object),
    )
    await api.recordingLease('note-id', { sessionId: 'recording-id', active: true, deviceName: '手机' })
    expect(apiPut).toHaveBeenCalledWith(
      '/api/v1/native-notes/note-id/recording-lease',
      { sessionId: 'recording-id', active: true, deviceName: '手机' },
      expect.any(Object),
    )

    apiGet.mockResolvedValue({ noteId: 'note-id', recordingId: 'recording-id', sampleRateHz: 16_000, items: [] })
    await api.recordingMarkers('note-id', 'recording-id')
    expect(apiGet).toHaveBeenCalledWith(
      '/api/v1/native-notes/note-id/recordings/recording-id/markers', expect.any(Object),
    )
    apiPost.mockResolvedValue({ id: 'marker-id', noteId: 'note-id', recordingId: 'recording-id' })
    await api.createRecordingMarker('note-id', 'recording-id', {
      sessionId: 'recording-id', offsetSamples: 16_000, text: '结论',
    })
    expect(apiPost).toHaveBeenCalledWith(
      '/api/v1/native-notes/note-id/recordings/recording-id/markers',
      { sessionId: 'recording-id', offsetSamples: 16_000, text: '结论' }, expect.any(Object),
    )
    apiPut.mockResolvedValue({ id: 'marker-id', text: '修订结论' })
    await api.updateRecordingMarker('note-id', 'recording-id', 'marker-id', { text: '修订结论' })
    expect(apiPut).toHaveBeenCalledWith(
      '/api/v1/native-notes/note-id/recordings/recording-id/markers/marker-id',
      { text: '修订结论' }, expect.any(Object),
    )
    await api.deleteRecordingMarker('note-id', 'recording-id', 'marker-id')
    expect(apiDelete).toHaveBeenCalledWith(
      '/api/v1/native-notes/note-id/recordings/recording-id/markers/marker-id', expect.any(Object),
    )

    const scope = { scope: 'search', q: '课堂', match: 'all', noteFields: 'title,body' } as const
    await api.bulkScope(scope)
    expect(apiPost).toHaveBeenCalledWith('/api/v1/native-notes/bulk/scope', scope, expect.any(Object))

    const preview = { action: 'move', items: [{ kind: 'note', id: 'note-id' }] }
    await api.bulkPreview(preview)
    expect(apiPost).toHaveBeenCalledWith('/api/v1/native-notes/bulk/preview', preview, expect.any(Object))
  })

  it('preserves an inconclusive receipt lookup error for caller recovery', async () => {
    const api = bindNativeNotesApi({ assertActive: () => undefined })
    const notFound = Object.assign(new Error('receipt not found'), { status: 404 })
    apiGet.mockRejectedValue(notFound)

    await expect(api.bulkReceipt('operation-id', 'attempt-id')).rejects.toBe(notFound)
    expect(apiGet).toHaveBeenCalledWith(
      '/api/v1/native-notes/bulk/operation-id/attempt-id',
      expect.any(Object),
    )
  })

  it('binds account sources and note versions to the confirmed browser session', async () => {
    const session = {
      server: 'https://pim.example',
      isCurrent: () => true,
      invalidate: vi.fn(),
    }
    const assertActive = vi.fn()
    const context = {
      assertActive,
      getBrowserSession: () => session,
      requireBrowserSession: true,
    }
    const api = bindNativeNotesApi(context)
    apiGet.mockResolvedValueOnce({
      total: 0,
      offset: 0,
      items: [],
      snapshotId: 'session-snapshot',
    }).mockResolvedValueOnce([])

    await api.uploadSources(0, 50, true)
    await api.versions('note-id')

    expect(apiGet.mock.calls[0]?.[1]).toEqual(expect.objectContaining({
      assertActive,
      browserSession: session,
    }))
    expect(apiGet.mock.calls[1]?.[1]).toEqual(expect.objectContaining({
      assertActive,
      browserSession: session,
    }))
  })

  it('fences a two-tab identity switch while /auth/me is pending, then reads only in the new session', async () => {
    let sessionCurrent = true
    const oldSession = {
      server: 'https://old.example',
      isCurrent: () => sessionCurrent,
      invalidate: vi.fn(),
    }
    let confirmedSession: typeof oldSession | null = oldSession
    const context = {
      assertActive: vi.fn(),
      getBrowserSession: () => confirmedSession,
      requireBrowserSession: true,
    }
    const api = bindNativeNotesApi(context)
    let resolveOld!: (value: unknown) => void
    apiGet.mockImplementationOnce(() => new Promise((resolve) => {
      resolveOld = resolve
    }))

    const inFlight = api.uploadSources(0, 50, true)
    expect(apiGet).toHaveBeenCalledTimes(1)

    // A second tab writes replacement credentials. /auth/me has not confirmed
    // the new identity yet, so the old workspace must not start more reads.
    sessionCurrent = false
    confirmedSession = null
    resolveOld({
      total: 1,
      offset: 0,
      items: [{
        noteId: 'note-id',
        versionId: 'version-id',
        title: '旧身份迟到记录',
        createdAt: '2026-12-11T00:00:00Z',
        isCurrent: true,
        hasConflict: false,
        recordings: 0,
        totalSamples: 0,
        sampleRate: 16_000,
        phase: 'Uploaded',
      }],
      snapshotId: 'old-snapshot',
    })

    await expect(inFlight).rejects.toMatchObject({ name: 'AbortError' })
    expect(() => api.uploadSources(0, 50, true)).toThrow(/会话/)
    expect(() => api.versions('note-id')).toThrow(/会话/)
    expect(apiGet).toHaveBeenCalledTimes(1)

    // /auth/me confirms the replacement identity; only then may the new
    // server/credential scope issue reads.
    const newSession = {
      server: 'https://new.example',
      isCurrent: () => true,
      invalidate: vi.fn(),
    }
    confirmedSession = newSession
    apiGet.mockResolvedValueOnce({
      total: 0,
      offset: 0,
      items: [],
      snapshotId: 'new-snapshot',
    })

    await expect(api.uploadSources(0, 50, true)).resolves.toEqual({
      total: 0,
      offset: 0,
      items: [],
      snapshotId: 'new-snapshot',
    })
    expect(apiGet).toHaveBeenLastCalledWith(
      '/api/v1/native-notes/asr-tasks/sources?offset=0&limit=50&includeUploading=true',
      expect.objectContaining({ browserSession: newSession }),
    )
  })
})
