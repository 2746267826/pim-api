// @vitest-environment node
import { beforeEach, describe, expect, it, vi } from 'vitest'

const apiGet = vi.hoisted(() => vi.fn())
const apiPost = vi.hoisted(() => vi.fn())

vi.mock('@/api/client', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/api/client')>()
  return { ...actual, apiGet, apiPost }
})

import { bindNativeNotesApi } from './api'

beforeEach(() => {
  apiGet.mockReset()
  apiPost.mockReset()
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
    expect(() => api.promote('version-id', 'current-id')).toThrow(switched)
    expect(() => api.resolveConflict('candidate-id', 'current-id')).toThrow(switched)
    expect(apiGet).not.toHaveBeenCalled()
    expect(apiPost).not.toHaveBeenCalled()
  })

  it('passes the workspace assertion and expected current version to promote', async () => {
    const assertActive = vi.fn()
    const api = bindNativeNotesApi({ assertActive })
    apiPost.mockResolvedValue({ versionId: 'version-id' })

    await api.promote('version-id', 'current-id')

    expect(apiPost).toHaveBeenCalledWith(
      '/api/v1/native-notes/versions/version-id/promote',
      { expectedCurrentVersionId: 'current-id' },
      expect.objectContaining({ assertActive }),
    )
  })

  it('posts resolve-conflict with the candidate path and expected current version', async () => {
    const assertActive = vi.fn()
    const api = bindNativeNotesApi({ assertActive })
    apiPost.mockResolvedValue({ versionId: 'candidate-id' })

    await api.resolveConflict('candidate-id', 'current-id')

    expect(apiPost).toHaveBeenCalledWith(
      '/api/v1/native-notes/versions/candidate-id/resolve-conflict',
      { expectedCurrentVersionId: 'current-id' },
      expect.objectContaining({ assertActive }),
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
})
