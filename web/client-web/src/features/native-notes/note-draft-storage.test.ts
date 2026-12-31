// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { getString } from '@/lib/storage'
import type { MaterialDraftBlock } from './material-model'
import {
  NOTE_DRAFT_MAX_AGE_MS,
  clearNoteDraft,
  clearNoteDraftForConfirmedUpload,
  clearNoteDraftForSnapshot,
  draftRestoreWarning,
  listNoteDrafts,
  loadNoteDraft,
  noteDraftStorageKey,
  preserveAndClearNoteDraft,
  restoreStoredBlocks,
  saveNoteDraft,
  type StoredNoteDraft,
  type NoteDraftScope,
} from './note-draft-storage'

const now = new Date('2026-11-29T08:00:00.000Z')
const scope: NoteDraftScope = {
  ownerId: 'owner-a',
  serverBinding: 'https://pim-a.example',
  noteId: 'note-1',
}
const markdown: MaterialDraftBlock = { kind: 'markdown', id: 'text-1', text: '尚未保存的正文' }
const savedPhoto: MaterialDraftBlock = {
  kind: 'photo',
  id: 'photo-saved',
  assetId: 'asset-saved',
  mimeType: 'image/png',
  sha256: 'a'.repeat(64),
  fileIndex: 2,
  bytes: new Uint8Array([7, 8, 9]),
}
const newPhoto: MaterialDraftBlock = {
  kind: 'photo',
  id: 'photo-new',
  assetId: 'asset-new',
  mimeType: 'image/png',
  bytes: new Uint8Array([1, 2, 3]),
}
const newInk: MaterialDraftBlock = {
  kind: 'ink',
  id: 'ink-new',
  ink: { width: 320, height: 240, strokes: [] },
  bytes: new Uint8Array([4, 5, 6]),
}
const editedPhotoWithOriginal: MaterialDraftBlock = {
  kind: 'photo',
  id: 'photo-edited',
  assetId: 'asset-derived',
  mimeType: 'image/png',
  sha256: 'b'.repeat(64),
  fileIndex: 4,
  bytes: new Uint8Array([10, 11, 12]),
  placement: 'inline',
  displayWidth: 120,
  originalAssetId: 'asset-original',
  originalMimeType: 'image/webp',
  originalSha256: 'c'.repeat(64),
  originalFileIndex: 5,
  originalBytes: new Uint8Array([20, 21, 22]),
  source: { originalExtension: 'webp' },
}
const importedPreviewUnavailableInk: MaterialDraftBlock = {
  kind: 'ink',
  id: 'ink-recovery',
  ink: { width: 4096, height: 8192, strokes: [] },
  sha256: 'd'.repeat(64),
  fileIndex: -1,
  bytes: new Uint8Array(),
  path: 'assets/ink-recovery-d.png',
  rawInkJson: '{"width":4096.0,"height":8192.0,"strokes":[]}',
  recoveryError: '手写预览暂不可用',
  recoveryStage: 'preview',
  recoveryReadOnly: false,
  source: { previewUnavailable: true },
}

function snapshot(title = '标题', blocks: MaterialDraftBlock[] = [markdown]) {
  return { title, blocks, baseVersionId: 'version-1' as string | null }
}

function oversizedPhoto(id: string, assetId: string): MaterialDraftBlock {
  return {
    kind: 'photo',
    id,
    assetId,
    mimeType: 'image/png',
    bytes: new Uint8Array(3_050_000),
  }
}

beforeEach(() => {
  localStorage.clear()
  vi.restoreAllMocks()
})

describe('原生笔记本机草稿存储', () => {
  it('按 owner/server/note 生成隔离键并恢复标题、正文、新照片和新手写', () => {
    const encodedScope = { ...scope, ownerId: 'owner/a', serverBinding: 'https://pim/a' }
    const key = noteDraftStorageKey(encodedScope)
    expect(key).toBe('pim.nativeNoteDraft.v1/owner%2Fa/https%3A%2F%2Fpim%2Fa/note-1')

    const saved = saveNoteDraft(scope, snapshot('可恢复草稿', [markdown, newPhoto, newInk]), undefined, now)
    expect(saved.ok).toBe(true)
    expect(localStorage.getItem(noteDraftStorageKey(scope)!)).not.toBeNull()

    const loaded = loadNoteDraft(scope, now)
    expect(loaded.status).toBe('ok')
    if (loaded.status !== 'ok') return
    expect(loaded.draft.title).toBe('可恢复草稿')
    expect(loaded.draft.baseVersionId).toBe('version-1')
    expect(loaded.draft.localRevision).toBe(1)
    const restored = restoreStoredBlocks(loaded.draft, [])
    expect(restored.missingBlockCount).toBe(0)
    expect(restored.blocks).toHaveLength(3)
    expect(restored.blocks[1]).toMatchObject({
      kind: 'photo',
      id: 'photo-new',
      assetId: 'asset-new',
      mimeType: 'image/png',
      bytes: new Uint8Array([1, 2, 3]),
    })
    expect(restored.blocks[2]).toMatchObject({
      kind: 'ink',
      id: 'ink-new',
      ink: { width: 320, height: 240, strokes: [] },
      bytes: new Uint8Array([4, 5, 6]),
    })
  })

  it('恢复同一服务器保存意向和上传版本身份以便刷新后续传', () => {
    const pendingUpload = {
      versionId: '22222222-2222-4222-8222-222222222222',
      revision: 3,
      savedAtMillis: now.getTime(),
    }
    const noteCreatedAtMillis = now.getTime() - 24 * 60 * 60 * 1_000
    const saved = saveNoteDraft(scope, {
      ...snapshot(),
      noteCreatedAtMillis,
      storageConsent: true,
      pendingUpload,
    }, undefined, now)
    expect(saved.ok).toBe(true)

    const loaded = loadNoteDraft(scope, now)
    expect(loaded.status).toBe('ok')
    if (loaded.status !== 'ok') return
    expect(loaded.draft.storageConsent).toBe(true)
    expect(loaded.draft.noteCreatedAtMillis).toBe(noteCreatedAtMillis)
    expect(loaded.draft.pendingUpload).toEqual(pendingUpload)
  })

  it('本机草稿保留编辑后照片的派生图、显示宽度和 PhotoOriginal 原图', () => {
    const saved = saveNoteDraft(
      scope,
      snapshot('照片编辑草稿', [editedPhotoWithOriginal]),
      undefined,
      now,
    )
    expect(saved.ok).toBe(true)
    if (!saved.ok) return

    expect(saved.draft.blocks[0]).toMatchObject({
      kind: 'photo',
      saved: false,
      displayWidth: 120,
      originalAssetId: 'asset-original',
      originalMimeType: 'image/webp',
      originalSha256: 'c'.repeat(64),
    })

    const loaded = loadNoteDraft(scope, now)
    if (loaded.status !== 'ok') throw new Error('draft should load')
    const restored = restoreStoredBlocks(loaded.draft, [])

    expect(restored.missingBlockCount).toBe(0)
    expect(restored.blocks[0]).toMatchObject({
      kind: 'photo',
      id: 'photo-edited',
      assetId: 'asset-derived',
      sha256: 'b'.repeat(64),
      fileIndex: 4,
      displayWidth: 120,
      originalAssetId: 'asset-original',
      originalMimeType: 'image/webp',
      originalSha256: 'c'.repeat(64),
      originalFileIndex: 5,
      bytes: new Uint8Array([10, 11, 12]),
      originalBytes: new Uint8Array([20, 21, 22]),
    })
  })

  it('新笔记暂存保留 previewUnavailable 手写原稿和恢复状态，无服务器块时也不丢失', () => {
    const saved = saveNoteDraft(
      scope,
      { ...snapshot('手写恢复草稿', [importedPreviewUnavailableInk]), baseVersionId: null },
      undefined,
      now,
    )
    expect(saved.ok).toBe(true)
    if (!saved.ok) return

    expect(saved.draft.blocks[0]).toMatchObject({
      kind: 'ink',
      saved: false,
      bytesBase64: '',
      sha256: 'd'.repeat(64),
      fileIndex: -1,
      recoveryStage: 'preview',
      recoveryReadOnly: false,
      source: { previewUnavailable: true },
    })

    const loaded = loadNoteDraft(scope, now)
    if (loaded.status !== 'ok') throw new Error('draft should load')
    const restored = restoreStoredBlocks(loaded.draft, [])

    expect(restored.missingBlockCount).toBe(0)
    expect(restored.blocks[0]).toMatchObject({
      kind: 'ink',
      id: 'ink-recovery',
      ink: { width: 4096, height: 8192, strokes: [] },
      sha256: 'd'.repeat(64),
      fileIndex: -1,
      bytes: new Uint8Array(),
      rawInkJson: '{"width":4096.0,"height":8192.0,"strokes":[]}',
      recoveryError: '手写预览暂不可用',
      recoveryStage: 'preview',
      recoveryReadOnly: false,
      source: { previewUnavailable: true },
    })
  })

  it('保存失败后重开仍保留录音块的顺序和身份', () => {
    const audio: MaterialDraftBlock = {
      kind: 'audio',
      id: 'audio-block-1',
      recordingId: 'recording-1',
    }
    const saved = saveNoteDraft(scope, snapshot('录音草稿', [markdown, audio, newInk]), undefined, now)
    expect(saved.ok).toBe(true)
    const loaded = loadNoteDraft(scope, now)
    if (loaded.status !== 'ok') throw new Error('draft should load')

    const restored = restoreStoredBlocks(loaded.draft, [])

    expect(restored.missingBlockCount).toBe(0)
    expect(restored.blocks.map((block) => block.id)).toEqual(['text-1', 'audio-block-1', 'ink-new'])
    expect(restored.blocks[1]).toEqual(audio)
  })

  it('不同 owner 或不同 server 的草稿互不可见', () => {
    saveNoteDraft(scope, snapshot('owner-a 的草稿'), undefined, now)
    const otherOwner = { ...scope, ownerId: 'owner-b' }
    const otherServer = { ...scope, serverBinding: 'https://pim-b.example' }
    saveNoteDraft(otherOwner, snapshot('owner-b 的草稿'), undefined, now)
    saveNoteDraft(otherServer, snapshot('另一个服务器的草稿'), undefined, now)

    expect(loadNoteDraft(scope, now)).toMatchObject({ status: 'ok', draft: { title: 'owner-a 的草稿' } })
    expect(loadNoteDraft(otherOwner, now)).toMatchObject({ status: 'ok', draft: { title: 'owner-b 的草稿' } })
    expect(loadNoteDraft(otherServer, now)).toMatchObject({ status: 'ok', draft: { title: '另一个服务器的草稿' } })
    expect(listNoteDrafts(scope.ownerId, scope.serverBinding, now).map(({ draft }) => draft.title))
      .toEqual(['owner-a 的草稿'])
  })

  it('根草稿显式保留 folderId:null，命名目录草稿保留目录身份', () => {
    const root = saveNoteDraft(scope, { ...snapshot('根草稿'), folderId: null }, undefined, now)
    expect(root.ok).toBe(true)
    expect(loadNoteDraft(scope, now)).toMatchObject({
      status: 'ok',
      draft: { folderId: null },
    })

    const named = saveNoteDraft(scope, {
      ...snapshot('目录草稿'),
      folderId: 'folder-a',
    }, 1, now)
    expect(named.ok).toBe(true)
    expect(loadNoteDraft(scope, now)).toMatchObject({
      status: 'ok',
      draft: { folderId: 'folder-a' },
    })
  })

  it('页面重载后仍可恢复之前保存的本机草稿', () => {
    expect(saveNoteDraft(scope, snapshot('仅页面内'), undefined, now).ok).toBe(true)
    expect(loadNoteDraft(scope, now)).toMatchObject({ status: 'ok', draft: { title: '仅页面内' } })
  })

  it('已保存附件从固定版本回填，缺失附件计数但新附件仍在本机草稿内', () => {
    const saved = saveNoteDraft(scope, snapshot('附件草稿', [markdown, newPhoto, savedPhoto]), undefined, now)
    expect(saved.ok).toBe(true)
    const loaded = loadNoteDraft(scope, now)
    if (loaded.status !== 'ok') throw new Error('draft should load')

    const restored = restoreStoredBlocks(loaded.draft, [savedPhoto])
    expect(restored.missingBlockCount).toBe(0)
    expect(restored.blocks[1]).toMatchObject({ kind: 'photo', id: 'photo-new', bytes: new Uint8Array([1, 2, 3]) })
    expect(restored.blocks[2]).toMatchObject({
      kind: 'photo',
      id: savedPhoto.id,
      assetId: savedPhoto.assetId,
      sha256: savedPhoto.sha256,
      bytes: savedPhoto.bytes,
    })

    const withoutServerPhoto = restoreStoredBlocks(loaded.draft, [])
    expect(withoutServerPhoto.missingBlockCount).toBe(1)
    expect(withoutServerPhoto.blocks.map((block) => block.id)).toEqual(['text-1', 'photo-new'])
  })

  it('固定版本回填时保留暂存的照片派生显示和原图元数据', () => {
    const draft: StoredNoteDraft = {
      schemaVersion: 1,
      binding: scope,
      title: '照片元数据恢复',
      blocks: [{
        kind: 'photo',
        id: savedPhoto.id,
        saved: true,
        displayWidth: 180,
        originalAssetId: 'draft-original',
        originalMimeType: 'image/webp',
        originalSha256: 'b'.repeat(64),
        originalFileIndex: 8,
      }],
      baseVersionId: 'version-1',
      folderId: null,
      storageConsent: false,
      updatedAt: now.toISOString(),
      localRevision: 1,
      localWriteId: 'draft-write',
    }
    const restored = restoreStoredBlocks(draft, [{
      ...savedPhoto,
      displayWidth: 640,
      originalAssetId: 'server-original',
      originalMimeType: 'image/png',
      originalSha256: 'c'.repeat(64),
      originalFileIndex: 3,
    }])

    expect(restored.missingBlockCount).toBe(0)
    expect(restored.blocks[0]).toMatchObject({
      displayWidth: 180,
      originalAssetId: 'draft-original',
      originalMimeType: 'image/webp',
      originalSha256: 'b'.repeat(64),
      originalFileIndex: 8,
      bytes: savedPhoto.bytes,
    })
  })

  it('可恢复的新照片和新手写不产生“未写入本机草稿”恢复警告', () => {
    const saved = saveNoteDraft(scope, snapshot('可恢复附件草稿', [markdown, newPhoto, newInk]), undefined, now)
    expect(saved.ok).toBe(true)
    const loaded = loadNoteDraft(scope, now)
    if (loaded.status !== 'ok') throw new Error('draft should load')

    const restored = restoreStoredBlocks(loaded.draft, [])
    expect(restored.missingBlockCount).toBe(0)
    expect(restored.blocks.map((block) => block.id)).toEqual(['text-1', 'photo-new', 'ink-new'])
    expect(draftRestoreWarning(loaded.draft, restored.missingBlockCount)).toBe('')
  })

  it('保留新照片的 materialOnly 落点', () => {
    const materialOnlyPhoto: MaterialDraftBlock = {
      kind: 'photo',
      id: 'photo-material-only',
      assetId: 'asset-material-only',
      mimeType: 'image/png',
      bytes: new Uint8Array([9, 9, 9]),
      placement: 'materialOnly',
    }
    expect(saveNoteDraft(scope, snapshot('材料照片草稿', [markdown, materialOnlyPhoto]), undefined, now).ok)
      .toBe(true)
    const loaded = loadNoteDraft(scope, now)
    if (loaded.status !== 'ok') throw new Error('draft should load')
    const restored = restoreStoredBlocks(loaded.draft, [])
    expect(restored.blocks[1]).toMatchObject({
      kind: 'photo',
      id: 'photo-material-only',
      assetId: 'asset-material-only',
      placement: 'materialOnly',
      bytes: new Uint8Array([9, 9, 9]),
    })

  })

  it('可恢复的新附件与缺失的原版本附件并存时，只警告缺失的原版本附件', () => {
    const saved = saveNoteDraft(scope, snapshot('混合附件草稿', [markdown, newPhoto, savedPhoto]), undefined, now)
    expect(saved.ok).toBe(true)
    const loaded = loadNoteDraft(scope, now)
    if (loaded.status !== 'ok') throw new Error('draft should load')

    const restored = restoreStoredBlocks(loaded.draft, [])
    expect(restored.missingBlockCount).toBe(1)
    expect(restored.blocks.map((block) => block.id)).toEqual(['text-1', 'photo-new'])
    expect(draftRestoreWarning(loaded.draft, restored.missingBlockCount))
      .toBe('已恢复标题和正文；1 个原版本附件无法从固定版本还原，请核对后再保存。')
  })

  it('旧 revision 写入不能覆盖本页较新的暂存', () => {
    expect(saveNoteDraft(scope, snapshot('第一版'), undefined, now).ok).toBe(true)
    const latest = saveNoteDraft(scope, snapshot('第二版'), 1, now)
    expect(latest).toMatchObject({ ok: true, draft: { localRevision: 2 } })

    const conflicted = saveNoteDraft(scope, snapshot('另一标签页的旧内容'), 1, now)
    expect(conflicted.ok).toBe(false)
    if (conflicted.ok) return
    expect(conflicted.error.code).toBe('cross-tab-conflict')
    expect(loadNoteDraft(scope, now)).toMatchObject({ status: 'ok', draft: { title: '第二版', localRevision: 2 } })
  })

  it('内容未变化时允许使用旧 revision 幂等写入；清理只接受匹配 revision', () => {
    expect(saveNoteDraft(scope, snapshot('保持不变'), undefined, now).ok).toBe(true)
    const same = saveNoteDraft(scope, snapshot('保持不变'), 0, now)
    expect(same).toMatchObject({ ok: true, draft: { localRevision: 2 } })

    const staleClear = clearNoteDraft(scope, 1)
    expect(staleClear.ok).toBe(false)
    if (!staleClear.ok) expect(staleClear.error.code).toBe('cross-tab-conflict')
    expect(loadNoteDraft(scope, now).status).toBe('ok')

    expect(clearNoteDraft(scope, 2).ok).toBe(true)
    expect(loadNoteDraft(scope, now).status).toBe('none')
  })

  it('收到保存回执后，同内容草稿即使被防抖推进 revision 也可安全清理', () => {
    expect(saveNoteDraft(scope, snapshot('服务器已收到'), undefined, now).ok).toBe(true)
    expect(saveNoteDraft(scope, snapshot('服务器已收到'), 0, now).ok).toBe(true)

    expect(clearNoteDraftForSnapshot(scope, snapshot('服务器已收到'))).toMatchObject({ ok: true })
    expect(loadNoteDraft(scope, now).status).toBe('none')
  })

  it('收到保存回执后，内容不同的草稿不会被误删', () => {
    expect(saveNoteDraft(scope, snapshot('另一标签页的新内容'), undefined, now).ok).toBe(true)

    const cleared = clearNoteDraftForSnapshot(scope, snapshot('本页刚保存的内容'))
    expect(cleared.ok).toBe(false)
    if (!cleared.ok) expect(cleared.error.code).toBe('cross-tab-conflict')
    expect(loadNoteDraft(scope, now)).toMatchObject({ status: 'ok', draft: { title: '另一标签页的新内容' } })
  })

  it('服务器确认同一上传版本后按内容清理草稿，重试元数据变化不影响确认', () => {
    const versionId = '22222222-2222-4222-8222-222222222222'
    const original = {
      ...snapshot('服务器已收到'),
      pendingUpload: { versionId, revision: 3, savedAtMillis: now.getTime() },
    }
    const saved = saveNoteDraft(scope, original, undefined, now)
    expect(saved.ok).toBe(true)
    if (!saved.ok) return

    const confirmed = {
      ...original,
      pendingUpload: { versionId, revision: 4, savedAtMillis: now.getTime() + 1 },
    }
    expect(clearNoteDraftForConfirmedUpload(scope, confirmed, versionId, saved.draft.localWriteId))
      .toMatchObject({ ok: true })
    expect(loadNoteDraft(scope, now).status).toBe('none')
  })

  it('服务器确认后仍保留同上传版本下另一标签页的内容修改', () => {
    const versionId = '22222222-2222-4222-8222-222222222222'
    const submitted = saveNoteDraft(scope, {
      ...snapshot('本页刚保存的内容'),
      pendingUpload: { versionId, revision: 3, savedAtMillis: now.getTime() },
    }, undefined, now)
    expect(submitted.ok).toBe(true)
    if (!submitted.ok) return

    const otherTabWrite = saveNoteDraft(scope, {
      ...snapshot('另一标签页的新内容'),
      pendingUpload: { versionId, revision: 3, savedAtMillis: now.getTime() },
    }, submitted.draft.localRevision, now)
    expect(otherTabWrite.ok).toBe(true)
    if (!otherTabWrite.ok) return
    expect(otherTabWrite.draft.localWriteId).not.toBe(submitted.draft.localWriteId)

    const cleared = clearNoteDraftForConfirmedUpload(scope, {
      ...snapshot('本页刚保存的内容'),
      pendingUpload: { versionId, revision: 3, savedAtMillis: now.getTime() },
    }, versionId, submitted.draft.localWriteId)
    expect(cleared.ok).toBe(false)
    if (!cleared.ok) expect(cleared.error.code).toBe('cross-tab-conflict')
    expect(loadNoteDraft(scope, now)).toMatchObject({ status: 'ok', draft: { title: '另一标签页的新内容' } })
  })

  it('服务器确认后保留另一标签页对同内容的后续写入', () => {
    const versionId = '22222222-2222-4222-8222-222222222222'
    const original = {
      ...snapshot('同一内容'),
      pendingUpload: { versionId, revision: 3, savedAtMillis: now.getTime() },
    }
    const submitted = saveNoteDraft(scope, original, undefined, now)
    expect(submitted.ok).toBe(true)
    if (!submitted.ok) return

    const otherTabWrite = saveNoteDraft(scope, original, submitted.draft.localRevision, now)
    expect(otherTabWrite.ok).toBe(true)
    if (!otherTabWrite.ok) return
    expect(otherTabWrite.draft.localWriteId).not.toBe(submitted.draft.localWriteId)

    const cleared = clearNoteDraftForConfirmedUpload(scope, original, versionId, submitted.draft.localWriteId)
    expect(cleared.ok).toBe(false)
    if (!cleared.ok) expect(cleared.error.code).toBe('cross-tab-conflict')
    expect(loadNoteDraft(scope, now)).toMatchObject({ status: 'ok', draft: { title: '同一内容' } })
  })

  it('服务器确认其他上传版本时不清理当前草稿', () => {
    const versionId = '22222222-2222-4222-8222-222222222222'
    const saved = saveNoteDraft(scope, {
      ...snapshot('待续传草稿'),
      pendingUpload: { versionId, revision: 3, savedAtMillis: now.getTime() },
    }, undefined, now)
    expect(saved.ok).toBe(true)
    if (!saved.ok) return

    const cleared = clearNoteDraftForConfirmedUpload(scope, {
      ...snapshot('待续传草稿'),
      pendingUpload: { versionId, revision: 3, savedAtMillis: now.getTime() },
    }, '33333333-3333-4333-8333-333333333333', saved.draft.localWriteId)
    expect(cleared.ok).toBe(false)
    expect(loadNoteDraft(scope, now)).toMatchObject({ status: 'ok', draft: { title: '待续传草稿' } })
  })

  it('过期草稿在读取和列出时清理', () => {
    saveNoteDraft(scope, snapshot('过期草稿'), undefined, new Date(now.getTime() - NOTE_DRAFT_MAX_AGE_MS - 1))
    expect(loadNoteDraft(scope, now).status).toBe('none')
    expect(loadNoteDraft(scope, now).status).toBe('none')

    saveNoteDraft(scope, snapshot('再次过期'), undefined, new Date(now.getTime() - NOTE_DRAFT_MAX_AGE_MS - 1))
    expect(listNoteDrafts(scope.ownerId, scope.serverBinding, now)).toEqual([])
  })

  it('读取过期草稿时保留另一标签页已经写入的新草稿', () => {
    const key = noteDraftStorageKey(scope)!
    saveNoteDraft(scope, snapshot('过期草稿'), undefined, new Date(now.getTime() - NOTE_DRAFT_MAX_AGE_MS - 1))
    let replaced = false
    const nativeGetItem = Storage.prototype.getItem
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(function (this: Storage, storageKey: string) {
      const raw = nativeGetItem.call(this, storageKey)
      if (storageKey === key && !replaced) {
        replaced = true
        saveNoteDraft(scope, snapshot('另一标签页的新草稿'), 1, now)
      }
      return raw
    })

    expect(loadNoteDraft(scope, now)).toMatchObject({
      status: 'ok',
      draft: { title: '另一标签页的新草稿' },
    })
    expect(getString(key)).toContain('另一标签页的新草稿')
  })

  it('列出过期草稿时保留另一标签页已经写入的新草稿', () => {
    const key = noteDraftStorageKey(scope)!
    saveNoteDraft(scope, snapshot('过期草稿'), undefined, new Date(now.getTime() - NOTE_DRAFT_MAX_AGE_MS - 1))
    let replaced = false
    const nativeGetItem = Storage.prototype.getItem
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(function (this: Storage, storageKey: string) {
      const raw = nativeGetItem.call(this, storageKey)
      if (storageKey === key && !replaced) {
        replaced = true
        saveNoteDraft(scope, snapshot('另一标签页的新草稿'), 1, now)
      }
      return raw
    })

    expect(listNoteDrafts(scope.ownerId, scope.serverBinding, now).map(({ draft }) => draft.title))
      .toEqual(['另一标签页的新草稿'])
    expect(getString(key)).toContain('另一标签页的新草稿')
  })

  it('损坏 JSON 不被自动覆盖，恢复副本可保留并释放草稿键', () => {
    const key = noteDraftStorageKey(scope)!
    const corrupt = '{not-json'
    localStorage.setItem(key, corrupt)
    const loaded = loadNoteDraft(scope, now)
    expect(loaded).toMatchObject({ status: 'corrupt', raw: corrupt, error: { code: 'corrupt' } })

    const save = saveNoteDraft(scope, snapshot('新内容'), undefined, now)
    expect(save.ok).toBe(false)
    if (save.ok) return
    expect(save.error.code).toBe('corrupt')
    expect(save.error.recoveryKey).toBeDefined()
    const recoveryKey = save.error.recoveryKey!
    expect(localStorage.getItem(key)).toBe(corrupt)
    expect(localStorage.getItem(recoveryKey)).toBe(corrupt)

    expect(preserveAndClearNoteDraft(scope, now)).toMatchObject({ ok: true })
    expect(localStorage.getItem(key)).toBeNull()
    expect(localStorage.getItem(recoveryKey)).toBe(corrupt)

    const replacement = saveNoteDraft(scope, snapshot('新内容'), undefined, now)
    expect(replacement).toMatchObject({ ok: true, draft: { title: '新内容' } })
    expect(loadNoteDraft(scope, now)).toMatchObject({ status: 'ok', draft: { title: '新内容' } })
  })

  it('超出存储预算时省略新附件但保留正文，并记录未持久附件数', () => {
    const hugePhoto = oversizedPhoto('photo-huge', 'asset-huge')
    const result = saveNoteDraft(scope, snapshot('大附件草稿', [markdown, hugePhoto]), undefined, now)
    expect(result.ok).toBe(true)
    if (!result.ok) return
    expect(result.draft.omittedAttachmentCount).toBe(1)
    expect(result.draft.blocks.map((block) => block.kind)).toEqual(['markdown'])
    const loaded = loadNoteDraft(scope, now)
    expect(loaded.status).toBe('ok')
    if (loaded.status === 'ok') {
      expect(restoreStoredBlocks(loaded.draft, []).blocks.map((block) => block.kind)).toEqual(['markdown'])
    }
  })

  it('真实超预算省略附件仍产生恢复警告', () => {
    const result = saveNoteDraft(
      scope,
      snapshot('大附件草稿', [markdown, oversizedPhoto('photo-huge', 'asset-huge')]),
      undefined,
      now,
    )
    expect(result).toMatchObject({ ok: true, draft: { omittedAttachmentCount: 1 } })
    if (!result.ok) return

    expect(draftRestoreWarning(result.draft, 0))
      .toBe('已恢复标题和正文；1 个新附件超过本机草稿范围，未写入本机草稿，请尽快保存到服务器。')
  })

  it('超预算省略附件后，完整快照的成功回执仍能清理本机草稿', () => {
    const oversized = snapshot('大附件草稿', [markdown, oversizedPhoto('photo-huge', 'asset-huge')])
    expect(saveNoteDraft(scope, oversized, undefined, now)).toMatchObject({
      ok: true,
      draft: { omittedAttachmentCount: 1 },
    })
    expect(loadNoteDraft(scope, now).status).toBe('ok')

    expect(clearNoteDraftForSnapshot(scope, oversized)).toMatchObject({ ok: true })
    expect(loadNoteDraft(scope, now).status).toBe('none')
  })

  it('超预算降级后，另一标签页改写正文仍会保留其草稿', () => {
    const thisTab = snapshot('本页大附件草稿', [markdown, oversizedPhoto('photo-a', 'asset-a')])
    expect(saveNoteDraft(scope, thisTab, undefined, now).ok).toBe(true)
    const otherTab = snapshot('另一标签页大附件草稿', [
      { kind: 'markdown', id: 'text-1', text: '另一标签页正文' },
      oversizedPhoto('photo-b', 'asset-b'),
    ])
    expect(saveNoteDraft(scope, otherTab, 1, now)).toMatchObject({
      ok: true,
      draft: { localRevision: 2, omittedAttachmentCount: 1 },
    })

    const cleared = clearNoteDraftForSnapshot(scope, thisTab)
    expect(cleared.ok).toBe(false)
    if (!cleared.ok) expect(cleared.error.code).toBe('cross-tab-conflict')
    expect(loadNoteDraft(scope, now)).toMatchObject({
      status: 'ok',
      draft: { title: '另一标签页大附件草稿', localRevision: 2 },
    })
  })

  it('超预算降级后，省略附件数量变化仍视为跨标签冲突', () => {
    const oneAttachment = snapshot('同一正文', [markdown, oversizedPhoto('photo-a', 'asset-a')])
    expect(saveNoteDraft(scope, oneAttachment, undefined, now).ok).toBe(true)
    const twoAttachments = snapshot('同一正文', [
      markdown,
      oversizedPhoto('photo-a', 'asset-a'),
      oversizedPhoto('photo-b', 'asset-b'),
    ])
    expect(saveNoteDraft(scope, twoAttachments, 1, now)).toMatchObject({
      ok: true,
      draft: { localRevision: 2, omittedAttachmentCount: 2 },
    })

    const cleared = clearNoteDraftForSnapshot(scope, oneAttachment)
    expect(cleared.ok).toBe(false)
    if (!cleared.ok) expect(cleared.error.code).toBe('cross-tab-conflict')
    expect(loadNoteDraft(scope, now)).toMatchObject({
      status: 'ok',
      draft: { localRevision: 2, omittedAttachmentCount: 2 },
    })
  })

  it('超预算降级后，相同完整快照的旧 revision 仍允许幂等写入', () => {
    const oversized = snapshot('大附件草稿', [markdown, oversizedPhoto('photo-huge', 'asset-huge')])
    expect(saveNoteDraft(scope, oversized, undefined, now).ok).toBe(true)

    expect(saveNoteDraft(scope, oversized, 0, now)).toMatchObject({
      ok: true,
      draft: { localRevision: 2, omittedAttachmentCount: 1 },
    })
  })

  it('本机草稿内容不包含认证令牌', () => {
    window.localStorage.setItem('pim.accessToken', 'synthetic-access-token')
    window.localStorage.setItem('pim.refreshToken', 'synthetic-refresh-token')
    expect(saveNoteDraft(scope, snapshot('普通正文'), undefined, now).ok).toBe(true)
    const storedDraft = localStorage.getItem(noteDraftStorageKey(scope)!)
    expect(storedDraft).not.toBeNull()
    expect(storedDraft).not.toContain('synthetic-access-token')
    expect(storedDraft).not.toContain('synthetic-refresh-token')
    expect(localStorage.getItem('pim.accessToken')).toBe('synthetic-access-token')
    expect(localStorage.getItem('pim.refreshToken')).toBe('synthetic-refresh-token')
  })
})
