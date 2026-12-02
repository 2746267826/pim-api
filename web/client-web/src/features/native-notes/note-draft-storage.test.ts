// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { getString, setString, storageKeys } from '@/lib/storage'
import {
  buildMaterialBundle,
  sha256Hex,
  type ExistingInkInput,
  type ExistingPhotoInput,
  type MaterialDraftBlock,
} from './material-model'
import {
  NOTE_DRAFT_MAX_AGE_MS,
  buildCandidateDraftExport,
  candidateDraftStorageKey,
  clearCandidateDraft,
  clearNoteDraft,
  clearNoteDraftForSnapshot,
  draftRestoreWarning,
  frozenCandidateMaterialContext,
  listCandidateDrafts,
  listNoteDrafts,
  loadCandidateDraft,
  loadNoteDraft,
  noteDraftHasFrozenCandidate,
  noteDraftMatchesCandidate,
  noteDraftStorageKey,
  prepareFrozenCandidateSnapshot,
  preserveAndClearNoteDraft,
  restoreStoredBlocks,
  restoreStoredBlocksVerified,
  saveCandidateDraft,
  saveNoteDraft,
  type NoteCandidateDraftSnapshot,
  type NoteDraftScope,
} from './note-draft-storage'
import { extractJsonValue, splitJsonArrayValues } from './raw-json'

const now = new Date('2026-11-29T08:00:00.000Z')
const scope: NoteDraftScope = {
  ownerId: 'owner-a',
  serverBinding: 'https://pim-a.example',
  noteId: 'note-1',
}
const markdown: MaterialDraftBlock = { kind: 'markdown', id: 'text-1', text: '尚未保存的正文' }
const savedPhoto: { kind: 'photo' } & ExistingPhotoInput = {
  kind: 'photo',
  id: 'photo-saved',
  assetId: 'asset-saved',
  mimeType: 'image/png',
  sha256: '66a6757151f8ee55db127716c7e3dce0be8074b64e20eda542e5c1e46ca9c41e',
  fileIndex: 2,
  bytes: new Uint8Array([7, 8, 9]),
}
const savedInk: { kind: 'ink' } & ExistingInkInput = {
  kind: 'ink',
  id: 'ink-saved',
  ink: { width: 320, height: 240, strokes: [] },
  sha256: '933d5dda1ab50b5e6e5ec96b23e9f421cc49f4fb973bee41a7bbea499c721284',
  previewSha256: '787c798e39a5bc1910355bae6d0cd87a36b2e10fd0202a83e3bb6b005da83472',
  fileIndex: 3,
  bytes: new Uint8Array([4, 5, 6]),
  rawInkJson: '{"width":320,"height":240,"strokes":[]}',
  rawInkJsonSize: 39,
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

async function frozenSnapshot(
  title: string,
  blocks: MaterialDraftBlock[],
  candidateVersionId: string,
  baseVersionId: string | null = 'version-1',
  revision = 2,
) {
  const extensions = { 'image/jpeg': 'jpg', 'image/png': 'png', 'image/webp': 'webp' } as const
  const savedMedia = blocks.filter((block) =>
    block.kind !== 'markdown' && 'sha256' in block)
  const sourceBlocks = blocks.map((block) => {
    if (block.kind === 'markdown') {
      return JSON.stringify({ id: block.id, kind: 'markdown', text: block.text })
    }
    if (block.kind === 'photo') {
      return JSON.stringify({
        id: block.id,
        kind: 'photo',
        assetId: block.assetId,
        mimeType: block.mimeType,
        ...('sha256' in block ? { sha256: block.sha256 } : {}),
      })
    }
    const rawInkJson = 'rawInkJson' in block && block.rawInkJson
      ? block.rawInkJson
      : JSON.stringify(block.ink)
    return `{"id":${JSON.stringify(block.id)},"kind":"ink","ink":${rawInkJson}}`
  })
  const sourceInputJson = savedMedia.length
    ? `{"schemaVersion":1,"createdAtMillis":1,"id":"source-version","note":{"schemaVersion":1,"id":${
      JSON.stringify(scope.noteId)
    },"revision":1,"title":${JSON.stringify(title)},"createdAtMillis":1,"blocks":[${
      sourceBlocks.join(',')
    }]},"recordings":[]}`
    : undefined
  const preservedFiles = savedMedia.flatMap((block) => {
    if (!('sha256' in block)) return []
    if (block.kind === 'photo') {
      return [{
        path: `assets/${block.assetId}.${extensions[block.mimeType]}`,
        kind: 'Photo',
        sha256: block.sha256,
        sizeBytes: block.bytes.length,
        blockId: block.id,
      }]
    }
    return [{
      path: `assets/${block.id}-${block.sha256}.png`,
      kind: 'InkPreview',
      sha256: block.previewSha256!,
      sizeBytes: block.bytes.length,
      blockId: block.id,
    }]
  })
  const bundle = await buildMaterialBundle({
    versionId: candidateVersionId,
    noteId: scope.noteId,
    baseVersionId,
    revision,
    title,
    noteCreatedAtMillis: 1,
    createdAtMillis: 1,
    blocks,
    ...(sourceInputJson
      ? { sourceInputJson, preservedFiles, preserveSourceFiles: true }
      : {}),
  })
  const inputSha256 = await sha256Hex(new TextEncoder().encode(bundle.inputJson))
  const normalizedBlocks = blocks.map((block) => {
    if (block.kind === 'markdown') return block
    const kind = block.kind === 'photo' ? 'Photo' : 'InkPreview'
    const index = bundle.files.findIndex((file) =>
      file.blockId === block.id && file.kind === kind)
    return index >= 0 ? { ...block, fileIndex: index } : block
  })
  const prepared = await prepareFrozenCandidateSnapshot(
    { title, blocks: normalizedBlocks, baseVersionId },
    bundle,
    candidateVersionId,
    inputSha256,
  )
  return prepared as NoteCandidateDraftSnapshot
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
    expect(getString(noteDraftStorageKey(scope)!)).not.toBeNull()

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

  it('已保存附件从固定版本回填，缺失附件计数但从未保存的附件仍在本机草稿内', () => {
    const saved = saveNoteDraft(scope, snapshot('附件草稿', [markdown, newPhoto, savedPhoto]), undefined, now)
    expect(saved.ok).toBe(true)
    const loaded = loadNoteDraft(scope, now)
    if (loaded.status !== 'ok') throw new Error('draft should load')

    const restored = restoreStoredBlocks(loaded.draft, [savedPhoto])
    expect(restored.missingBlockCount).toBe(0)
    expect(restored.blocks[1]).toMatchObject({ kind: 'photo', id: 'photo-new', bytes: new Uint8Array([1, 2, 3]) })
    expect(restored.blocks[2]).toBe(savedPhoto)

    const withoutServerPhoto = restoreStoredBlocks(loaded.draft, [])
    expect(withoutServerPhoto.missingBlockCount).toBe(1)
    expect(withoutServerPhoto.blocks.map((block) => block.id)).toEqual(['text-1', 'photo-new'])
  })

  it('冻结候选绑定固定照片和手写原件，恢复时不用当前版同 ID 块替换', async () => {
    const frozen = await frozenSnapshot(
      '候选固定材料',
      [markdown, savedPhoto, savedInk],
      'candidate-media',
    )
    const saved = saveCandidateDraft(scope, frozen, now)
    expect(saved.ok).toBe(true)
    const journal = loadCandidateDraft(scope, 'candidate-media', now)
    expect(journal.status).toBe('ok')
    if (journal.status !== 'ok') return
    expect(noteDraftHasFrozenCandidate(journal.draft)).toBe(true)
    expect(journal.draft.blocks[1]).toMatchObject({
      kind: 'photo',
      id: 'photo-saved',
      assetId: 'asset-saved',
      materialId: 'asset-saved',
      path: 'assets/asset-saved.png',
      sha256: savedPhoto.sha256,
      sizeBytes: 3,
      fileIndex: 0,
      bytesBase64: 'BwgJ',
    })
    expect(journal.draft.blocks[2]).toMatchObject({
      kind: 'ink',
      id: 'ink-saved',
      materialId: 'assets/ink-saved-933d5dda1ab50b5e6e5ec96b23e9f421cc49f4fb973bee41a7bbea499c721284.png',
      path: 'assets/ink-saved-933d5dda1ab50b5e6e5ec96b23e9f421cc49f4fb973bee41a7bbea499c721284.png',
      sha256: savedInk.sha256,
      previewSha256: savedInk.previewSha256,
      sizeBytes: 3,
      fileIndex: 1,
      bytesBase64: 'BAUG',
    })

    const currentPhoto: MaterialDraftBlock = {
      kind: 'photo',
      id: 'photo-saved',
      assetId: 'asset-after',
      mimeType: 'image/png',
      sha256: '9909ec831e2cf6d0c73fb5480f31945a80987a13faee005704166cb53a26cea',
      fileIndex: 9,
      bytes: new Uint8Array([10, 11, 12]),
    }
    const syncRestored = restoreStoredBlocks(journal.draft, [markdown, currentPhoto])
    expect(syncRestored.missingBlockCount).toBe(0)
    expect(syncRestored.blocks[1]).toMatchObject({
      kind: 'photo',
      id: 'photo-saved',
      assetId: 'asset-saved',
      bytes: new Uint8Array([7, 8, 9]),
    })
    expect(syncRestored.blocks[2]).toMatchObject({
      kind: 'ink',
      id: 'ink-saved',
      bytes: new Uint8Array([4, 5, 6]),
    })

    const verified = await restoreStoredBlocksVerified(journal.draft, [markdown, currentPhoto])
    expect(verified.verification).toMatchObject({ ok: true, missingBlockCount: 0 })
    expect(verified.blocks.map((block) => block.id)).toEqual(['text-1', 'photo-saved', 'ink-saved'])
    expect(verified.blocks[1]).toMatchObject({ kind: 'photo', assetId: 'asset-saved' })

    const withoutCurrentInk = await restoreStoredBlocksVerified(journal.draft, [markdown, currentPhoto])
    expect(withoutCurrentInk.blocks).toHaveLength(3)
    expect(withoutCurrentInk.blocks[2]).toMatchObject({ kind: 'ink', id: 'ink-saved' })
  })

  it('冻结候选缺少固定字段、同长度坏片或摘要变化时判不完整且不回退当前版', async () => {
    const legacyCandidate = {
      schemaVersion: 1,
      binding: scope,
      title: '旧候选只有块 ID',
      blocks: [{ kind: 'photo', id: 'photo-saved', saved: true }],
      baseVersionId: 'version-1',
      candidateVersionId: 'candidate-legacy',
      candidateInputSha256: 'd'.repeat(64),
      updatedAt: now.toISOString(),
      localRevision: 1,
      localWriteId: 'legacy-candidate',
    }
    localStorage.setItem(
      candidateDraftStorageKey(scope, 'candidate-legacy')!,
      JSON.stringify(legacyCandidate),
    )
    const legacy = loadCandidateDraft(scope, 'candidate-legacy', now)
    expect(legacy.status).toBe('ok')
    if (legacy.status !== 'ok') return
    const legacyRestored = await restoreStoredBlocksVerified(legacy.draft, [savedPhoto])
    expect(legacyRestored.verification.ok).toBe(false)
    expect(legacyRestored.missingBlockCount).toBe(1)
    expect(legacyRestored.verification.reason).toContain('photo-saved')
    expect(legacyRestored.blocks).toEqual([])
    expect(loadCandidateDraft(scope, 'candidate-legacy', now).status).toBe('ok')

    localStorage.clear()
    const frozen = await frozenSnapshot(
      '摘要变化的候选',
      [markdown, savedPhoto],
      'candidate-tampered',
    )
    const saved = saveCandidateDraft(scope, frozen, now)
    expect(saved.ok).toBe(true)
    const key = candidateDraftStorageKey(scope, 'candidate-tampered')!
    const raw = JSON.parse(localStorage.getItem(key)!) as {
      blocks: Array<Record<string, unknown>>
    }
    raw.blocks[1]!.sha256 = 'f'.repeat(64)
    localStorage.setItem(key, JSON.stringify(raw))
    const tampered = loadCandidateDraft(scope, 'candidate-tampered', now)
    expect(tampered.status).toBe('ok')
    if (tampered.status !== 'ok') return
    const tamperedRestored = await restoreStoredBlocksVerified(tampered.draft, [savedPhoto])
    expect(tamperedRestored.verification.ok).toBe(false)
    expect(tamperedRestored.verification.reason).toContain('冻结清单不一致')
    expect(tamperedRestored.blocks.map((block) => block.id)).toEqual(['text-1'])
    expect(loadCandidateDraft(scope, 'candidate-tampered', now).status).toBe('ok')

    const sameLengthCorruption = JSON.parse(localStorage.getItem(key)!) as {
      blocks: Array<Record<string, unknown>>
    }
    sameLengthCorruption.blocks[1]!.sha256 = savedPhoto.sha256
    sameLengthCorruption.blocks[1]!.bytesBase64 = 'BwgK'
    localStorage.setItem(key, JSON.stringify(sameLengthCorruption))
    const corrupted = loadCandidateDraft(scope, 'candidate-tampered', now)
    if (corrupted.status !== 'ok') throw new Error('candidate should stay readable')
    const corruptedRestored = await restoreStoredBlocksVerified(corrupted.draft, [savedPhoto])
    expect(corruptedRestored.verification.ok).toBe(false)
    expect(corruptedRestored.verification.reason).toContain('摘要不一致')
    expect(corruptedRestored.blocks.map((block) => block.id)).toEqual(['text-1'])
    expect(loadCandidateDraft(scope, 'candidate-tampered', now).status).toBe('ok')
  })

  it('候选导出 JSON 带固定逐成员摘要和原图/手写原件字节，且不依赖当前版', async () => {
    const frozen = await frozenSnapshot(
      '可导出候选',
      [markdown, savedPhoto, savedInk],
      'candidate-export',
    )
    const saved = saveCandidateDraft(scope, frozen, now)
    expect(saved.ok).toBe(true)
    const journal = loadCandidateDraft(scope, 'candidate-export', now)
    if (journal.status !== 'ok') throw new Error('candidate should load')

    const exported = await buildCandidateDraftExport(journal.draft, now)
    expect(exported.verification).toMatchObject({ ok: true, missingBlockCount: 0 })
    const payload = JSON.parse(exported.json) as {
      complete: boolean
      candidateVersionId: string
      candidateInputSha256: string
      baseVersionId: string
      materials: Array<Record<string, unknown>>
      blocks: Array<Record<string, unknown>>
    }
    expect(payload).toMatchObject({
      complete: true,
      candidateVersionId: 'candidate-export',
      candidateInputSha256: frozen.candidateInputSha256,
      baseVersionId: 'version-1',
    })
    const photo = payload.materials.find((item) => item.kind === 'photo')
    const ink = payload.materials.find((item) => item.kind === 'ink')
    expect(photo).toMatchObject({
      blockId: 'photo-saved',
      source: 'frozen',
      materialId: 'asset-saved',
      path: 'assets/asset-saved.png',
      sha256: savedPhoto.sha256,
      sizeBytes: 3,
      fileIndex: 0,
      verified: true,
    })
    expect([...Buffer.from(String(photo!.bytesBase64), 'base64')]).toEqual([7, 8, 9])
    expect(ink).toMatchObject({
      blockId: 'ink-saved',
      source: 'frozen',
      sha256: savedInk.sha256,
      previewSha256: savedInk.previewSha256,
      sizeBytes: 3,
      fileIndex: 1,
      verified: true,
    })
    expect([...Buffer.from(String(ink!.bytesBase64), 'base64')]).toEqual([4, 5, 6])
    expect(payload.blocks.find((block) => block.id === 'photo-saved')).not.toHaveProperty('bytesBase64')
  })

  it('冻结 ink 原始 JSON 被篡改时恢复和导出均判不完整，且候选槽保留', async () => {
    const frozen = await frozenSnapshot(
      'ink 摘要候选',
      [markdown, savedPhoto, savedInk],
      'candidate-ink-tampered',
    )
    const saved = saveCandidateDraft(scope, frozen, now)
    expect(saved.ok).toBe(true)
    const key = candidateDraftStorageKey(scope, 'candidate-ink-tampered')!
    const raw = JSON.parse(localStorage.getItem(key)!) as {
      blocks: Array<Record<string, unknown>>
    }
    const inkBlock = raw.blocks.find((block) => block.kind === 'ink')!
    inkBlock.rawInkJson = String(inkBlock.rawInkJson).replace('"width":320', '"width":321')
    localStorage.setItem(key, JSON.stringify(raw))

    const loaded = loadCandidateDraft(scope, 'candidate-ink-tampered', now)
    if (loaded.status !== 'ok') throw new Error('candidate should stay readable')
    expect(loaded.draft.blocks.find((block) => block.kind === 'ink')).toMatchObject({
      sha256: savedInk.sha256,
      previewSha256: savedInk.previewSha256,
      bytesBase64: 'BAUG',
      ink: savedInk.ink,
      rawInkJson: '{"width":321,"height":240,"strokes":[]}',
    })

    const restored = await restoreStoredBlocksVerified(loaded.draft, [savedInk])
    expect(restored.verification.ok).toBe(false)
    expect(restored.verification.missingBlockCount).toBe(1)
    expect(restored.verification.reason).toContain('原始 JSON')
    expect(restored.blocks.map((block) => block.id)).toEqual(['text-1', 'photo-saved'])
    expect(loadCandidateDraft(scope, 'candidate-ink-tampered', now).status).toBe('ok')

    const exported = await buildCandidateDraftExport(loaded.draft, now)
    expect(exported.verification).toMatchObject({ ok: false, missingBlockCount: 1 })
    const payload = JSON.parse(exported.json) as {
      complete: boolean
      materials: Array<Record<string, unknown>>
    }
    expect(payload.complete).toBe(false)
    const ink = payload.materials.find((item) => item.kind === 'ink')!
    expect(ink).toMatchObject({
      verified: false,
      sha256: savedInk.sha256,
      previewSha256: savedInk.previewSha256,
      sizeBytes: 3,
      rawInkJson: '{"width":320,"height":240,"strokes":[]}',
      rawInkJsonSize: 39,
    })
    expect([...Buffer.from(String(ink.bytesBase64), 'base64')]).toEqual([4, 5, 6])
    expect(loadCandidateDraft(scope, 'candidate-ink-tampered', now).status).toBe('ok')
  })

  it('源 JSON 含 320.0 的冻结 ink 按原字节恢复导出，篡改原 JSON 或长度即阻断', async () => {
    const rawInkJson = '{"width":320.0,"height":240,"strokes":[]}'
    const rawInkJsonSize = 41
    const nonCanonicalInk: MaterialDraftBlock = {
      kind: 'ink',
      id: 'ink-320',
      ink: { width: 320, height: 240, strokes: [] },
      sha256: 'f8b4148287777249c024c65dc21fe314c263044554b8907ec66e7124df23af71',
      previewSha256: savedInk.previewSha256,
      fileIndex: 4,
      bytes: new Uint8Array([4, 5, 6]),
      rawInkJson,
      rawInkJsonSize,
    }
    const candidateId = 'candidate-ink-320'
    const frozen = await frozenSnapshot(
      '320.0 冻结 ink 候选',
      [markdown, nonCanonicalInk],
      candidateId,
    )
    const saved = saveCandidateDraft(scope, frozen, now)
    expect(saved.ok).toBe(true)

    const loaded = loadCandidateDraft(scope, candidateId, now)
    if (loaded.status !== 'ok') throw new Error('candidate should stay readable')
    const restored = await restoreStoredBlocksVerified(loaded.draft, [])
    expect(restored.verification.ok).toBe(true)
    const exported = await buildCandidateDraftExport(loaded.draft, now)
    expect(exported.verification).toMatchObject({ ok: true, missingBlockCount: 0 })
    const payload = JSON.parse(exported.json) as {
      complete: boolean
      materials: Array<Record<string, unknown>>
    }
    expect(payload.complete).toBe(true)
    const ink = payload.materials.find((item) => item.kind === 'ink')!
    expect(ink).toMatchObject({
      verified: true,
      sha256: nonCanonicalInk.sha256,
      previewSha256: savedInk.previewSha256,
      rawInkJson,
      rawInkJsonSize,
      sizeBytes: 3,
      ink: { width: 320, height: 240, strokes: [] },
    })
    expect([...Buffer.from(String(ink.bytesBase64), 'base64')]).toEqual([4, 5, 6])

    const key = candidateDraftStorageKey(scope, candidateId)!
    const tamperRaw = (raw: string, replacement: string) => {
      const record = JSON.parse(raw) as { blocks: Array<Record<string, unknown>> }
      const block = record.blocks.find((item) => item.kind === 'ink')!
      block.rawInkJson = replacement
      localStorage.setItem(key, JSON.stringify(record))
    }
    tamperRaw(localStorage.getItem(key)!, '{"width":321.0,"height":240,"strokes":[]}')
    const tampered = loadCandidateDraft(scope, candidateId, now)
    if (tampered.status !== 'ok') throw new Error('tampered candidate should stay readable')
    const rejected = await restoreStoredBlocksVerified(tampered.draft, [])
    expect(rejected.verification.ok).toBe(false)
    expect(rejected.verification.reason).toContain('原始 JSON')
    const tamperedExport = await buildCandidateDraftExport(tampered.draft, now)
    expect(JSON.parse(tamperedExport.json)).toMatchObject({ complete: false })
    expect(loadCandidateDraft(scope, candidateId, now).status).toBe('ok')

    tamperRaw(localStorage.getItem(key)!, rawInkJson)
    const record = JSON.parse(localStorage.getItem(key)!) as {
      blocks: Array<Record<string, unknown>>
    }
    record.blocks.find((item) => item.kind === 'ink')!.rawInkJsonSize = rawInkJsonSize + 1
    localStorage.setItem(key, JSON.stringify(record))
    const wrongLength = loadCandidateDraft(scope, candidateId, now)
    if (wrongLength.status !== 'ok') throw new Error('length-tampered candidate should stay readable')
    const lengthRejected = await restoreStoredBlocksVerified(wrongLength.draft, [])
    expect(lengthRejected.verification.ok).toBe(false)
    expect(lengthRejected.verification.reason).toContain('长度')
    expect(loadCandidateDraft(scope, candidateId, now).status).toBe('ok')
  })

  it('冻结候选整条手写块记录缺失时恢复与导出均不完整，并如实增加缺失计数', async () => {
    const candidateId = 'candidate-missing-ink'
    const frozen = await frozenSnapshot(
      '整块缺失候选',
      [markdown, savedPhoto, savedInk],
      candidateId,
    )
    expect(saveCandidateDraft(scope, frozen, now).ok).toBe(true)
    const key = candidateDraftStorageKey(scope, candidateId)!
    const raw = JSON.parse(localStorage.getItem(key)!) as {
      blocks: Array<Record<string, unknown>>
    }
    raw.blocks = raw.blocks.filter((block) => block.id !== savedInk.id)
    localStorage.setItem(key, JSON.stringify(raw))

    const loaded = loadCandidateDraft(scope, candidateId, now)
    if (loaded.status !== 'ok') throw new Error('candidate should stay readable')
    const restored = await restoreStoredBlocksVerified(loaded.draft, [savedPhoto, savedInk])
    expect(restored.verification.ok).toBe(false)
    expect(restored.verification.missingBlockCount).toBe(1)
    expect(restored.verification.reason).toContain(savedInk.id)
    expect(restored.blocks.map((block) => block.id)).toEqual([markdown.id, savedPhoto.id])

    const exported = await buildCandidateDraftExport(loaded.draft, now)
    expect(exported.verification).toMatchObject({ ok: false, missingBlockCount: 1 })
    const payload = JSON.parse(exported.json) as {
      complete: boolean
      materials: Array<Record<string, unknown>>
    }
    expect(payload.complete).toBe(false)
    const ink = payload.materials.find((item) => item.blockId === savedInk.id)!
    expect(ink).toMatchObject({
      verified: false,
      sha256: savedInk.sha256,
      previewSha256: savedInk.previewSha256,
      sizeBytes: 3,
      bytesBase64: null,
    })
    expect(loadCandidateDraft(scope, candidateId, now).status).toBe('ok')
  })

  it('冻结候选出现清单之外的成员块时整份快照 fail closed', async () => {
    const candidateId = 'candidate-extra-member'
    const frozen = await frozenSnapshot(
      '额外成员候选',
      [markdown, savedPhoto, savedInk],
      candidateId,
    )
    expect(saveCandidateDraft(scope, frozen, now).ok).toBe(true)
    const key = candidateDraftStorageKey(scope, candidateId)!
    const raw = JSON.parse(localStorage.getItem(key)!) as {
      blocks: Array<Record<string, unknown>>
    }
    raw.blocks.push({
      kind: 'photo',
      id: 'photo-extra',
      saved: false,
      assetId: 'asset-extra',
      mimeType: 'image/png',
      bytesBase64: 'AQID',
    })
    localStorage.setItem(key, JSON.stringify(raw))

    const loaded = loadCandidateDraft(scope, candidateId, now)
    if (loaded.status !== 'ok') throw new Error('candidate should stay readable')
    const restored = await restoreStoredBlocksVerified(loaded.draft, [savedPhoto, savedInk])
    expect(restored.verification.ok).toBe(false)
    expect(restored.verification.missingBlockCount).toBe(1)
    expect(restored.verification.reason).toContain('冻结清单之外')
    const exported = await buildCandidateDraftExport(loaded.draft, now)
    expect(exported.verification.ok).toBe(false)
    expect(JSON.parse(exported.json)).toMatchObject({ complete: false })
    expect(loadCandidateDraft(scope, candidateId, now).status).toBe('ok')
  })

  it('冻结的新照片同长度或长度变化时恢复与导出均失败并保留真实摘要', async () => {
    const candidateId = 'candidate-new-photo'
    const expectedSha256 = await sha256Hex(new Uint8Array([1, 2, 3]))
    const frozen = await frozenSnapshot(
      '新照片候选',
      [markdown, newPhoto],
      candidateId,
    )
    expect(saveCandidateDraft(scope, frozen, now).ok).toBe(true)
    const key = candidateDraftStorageKey(scope, candidateId)!
    const original = localStorage.getItem(key)!

    const sameLength = JSON.parse(original) as { blocks: Array<Record<string, unknown>> }
    sameLength.blocks[1]!.bytesBase64 = 'AQIE'
    localStorage.setItem(key, JSON.stringify(sameLength))
    const tampered = loadCandidateDraft(scope, candidateId, now)
    if (tampered.status !== 'ok') throw new Error('candidate should stay readable')
    const tamperedRestored = await restoreStoredBlocksVerified(tampered.draft, [])
    expect(tamperedRestored.verification.ok).toBe(false)
    expect(tamperedRestored.verification.missingBlockCount).toBe(1)
    expect(tamperedRestored.verification.reason).toContain('摘要')
    expect(tamperedRestored.blocks.map((block) => block.id)).toEqual([markdown.id])

    const exported = await buildCandidateDraftExport(tampered.draft, now)
    expect(exported.verification.ok).toBe(false)
    const payload = JSON.parse(exported.json) as {
      complete: boolean
      materials: Array<Record<string, unknown>>
    }
    expect(payload.complete).toBe(false)
    const photo = payload.materials.find((item) => item.blockId === newPhoto.id)!
    expect(photo).toMatchObject({
      source: 'new',
      sha256: expectedSha256,
      sizeBytes: 3,
      verified: false,
      bytesBase64: 'AQIE',
    })

    const changedLength = JSON.parse(original) as { blocks: Array<Record<string, unknown>> }
    changedLength.blocks[1]!.bytesBase64 = 'AQIDBA'
    localStorage.setItem(key, JSON.stringify(changedLength))
    const resized = loadCandidateDraft(scope, candidateId, now)
    if (resized.status !== 'ok') throw new Error('candidate should stay readable')
    const resizedRestored = await restoreStoredBlocksVerified(resized.draft, [])
    expect(resizedRestored.verification.ok).toBe(false)
    expect(resizedRestored.verification.reason).toContain('长度')
    expect(loadCandidateDraft(scope, candidateId, now).status).toBe('ok')
  })

  it('恢复固定候选后继续组包只使用冻结原图，不引用当前版同 ID 新照片', async () => {
    const candidateId = 'candidate-continue-photo'
    const frozen = await frozenSnapshot(
      '续写固定照片候选',
      [markdown, savedPhoto, savedInk],
      candidateId,
    )
    expect(saveCandidateDraft(scope, frozen, now).ok).toBe(true)
    const currentPhoto: MaterialDraftBlock = {
      kind: 'photo',
      id: savedPhoto.id,
      assetId: 'asset-after',
      mimeType: 'image/png',
      sha256: '9909ec831e2cf6d0c73fb5480f31945a80987a13faee005704166cb53a26cea',
      fileIndex: 9,
      bytes: new Uint8Array([10, 11, 12]),
    }
    const loaded = loadCandidateDraft(scope, candidateId, now)
    if (loaded.status !== 'ok') throw new Error('candidate should stay readable')
    const restored = await restoreStoredBlocksVerified(loaded.draft, [markdown, currentPhoto])
    expect(restored.verification).toMatchObject({ ok: true, missingBlockCount: 0 })
    const context = frozenCandidateMaterialContext(loaded.draft)
    expect(context).not.toBeNull()
    if (!context) return
    const edited = restored.blocks.map((block) => block.id === markdown.id
      ? { ...block, text: '恢复后继续续写' }
      : block)
    const bundle = await buildMaterialBundle({
      versionId: 'candidate-continue-photo-next',
      noteId: scope.noteId,
      baseVersionId: context.baseVersionId,
      revision: context.revision + 1,
      title: loaded.draft.title,
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: edited,
      preservedFiles: context.preservedFiles,
      preserveSourceFiles: true,
      sourceInputJson: context.sourceInputJson,
    })
    const photoFile = bundle.files.find((file) => file.path === 'assets/asset-saved.png')
    expect(photoFile).toMatchObject({
      kind: 'Photo',
      sha256: savedPhoto.sha256,
      sizeBytes: 3,
    })
    expect(photoFile?.bytes).toEqual(new Uint8Array([7, 8, 9]))
    expect(bundle.files.some((file) => file.path.includes('asset-after'))).toBe(false)
    expect(bundle.inputJson).not.toContain('asset-after')
  })

  it('手写语义不变但当前版 JSON 拼写不同时，恢复后续写仍使用冻结原始 JSON 字节', async () => {
    const rawInkJson = '{"width":320.0,"height":240,"strokes":[]}'
    const rawInkJsonSize = new TextEncoder().encode(rawInkJson).length
    const inkSha256 = 'f8b4148287777249c024c65dc21fe314c263044554b8907ec66e7124df23af71'
    const candidateId = 'candidate-continue-ink'
    const sourceInputJson = JSON.stringify({
      schemaVersion: 1,
      createdAtMillis: 1,
      id: 'version-source',
      note: {
        schemaVersion: 1,
        id: scope.noteId,
        revision: 1,
        title: '当前标题',
        createdAtMillis: 1,
        blocks: [
          { id: markdown.id, kind: 'markdown', text: '当前正文' },
          {
            id: savedPhoto.id,
            kind: 'photo',
            assetId: savedPhoto.assetId,
            mimeType: savedPhoto.mimeType,
            sha256: savedPhoto.sha256,
          },
          { id: savedInk.id, kind: 'ink', ink: JSON.parse(rawInkJson) },
        ],
      },
      recordings: [],
    }).replace(
      '"ink":{"width":320,"height":240,"strokes":[]}',
      `"ink":${rawInkJson}`,
    )
    expect(sourceInputJson).toContain('"width":320.0')
    const preservedFiles = [
      {
        path: 'assets/asset-saved.png',
        kind: 'Photo',
        sha256: savedPhoto.sha256,
        sizeBytes: 3,
        blockId: savedPhoto.id,
      },
      {
        path: `assets/ink-saved-${inkSha256}.png`,
        kind: 'InkPreview',
        sha256: savedInk.previewSha256!,
        sizeBytes: 3,
        blockId: savedInk.id,
      },
    ]
    const sourcePhoto = { ...savedPhoto, fileIndex: 0 }
    const sourceInk = {
      kind: 'ink' as const,
      id: savedInk.id,
      ink: { width: 320, height: 240, strokes: [] },
      sha256: inkSha256,
      previewSha256: savedInk.previewSha256!,
      fileIndex: 1,
      bytes: new Uint8Array([4, 5, 6]),
      rawInkJson,
      rawInkJsonSize,
    }
    const sourceBlocks: MaterialDraftBlock[] = [markdown, sourcePhoto, sourceInk]
    const bundle = await buildMaterialBundle({
      versionId: candidateId,
      noteId: scope.noteId,
      baseVersionId: 'version-1',
      revision: 2,
      title: '保留拼写候选',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: sourceBlocks,
      preservedFiles,
      preserveSourceFiles: true,
      sourceInputJson,
    })
    const inputSha256 = await sha256Hex(new TextEncoder().encode(bundle.inputJson))
    const frozen = await prepareFrozenCandidateSnapshot(
      { title: '保留拼写候选', blocks: sourceBlocks, baseVersionId: 'version-1' },
      bundle,
      candidateId,
      inputSha256,
    ) as NoteCandidateDraftSnapshot
    expect(saveCandidateDraft(scope, frozen, now).ok).toBe(true)

    const currentInk: MaterialDraftBlock = {
      kind: 'ink',
      id: savedInk.id,
      ink: { width: 320, height: 240, strokes: [] },
      sha256: inkSha256,
      previewSha256: savedInk.previewSha256!,
      fileIndex: 1,
      bytes: new Uint8Array([4, 5, 6]),
      rawInkJson: '{"width":320,"height":240,"strokes":[]}',
      rawInkJsonSize: 39,
    }
    const loaded = loadCandidateDraft(scope, candidateId, now)
    if (loaded.status !== 'ok') throw new Error('candidate should stay readable')
    const restored = await restoreStoredBlocksVerified(loaded.draft, [markdown, currentInk])
    expect(restored.verification).toMatchObject({ ok: true, missingBlockCount: 0 })
    const context = frozenCandidateMaterialContext(loaded.draft)
    expect(context).not.toBeNull()
    if (!context) return
    const continuation = await buildMaterialBundle({
      versionId: 'candidate-continue-ink-next',
      noteId: scope.noteId,
      baseVersionId: context.baseVersionId,
      revision: context.revision + 1,
      title: loaded.draft.title,
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: restored.blocks,
      preservedFiles: context.preservedFiles,
      preserveSourceFiles: true,
      sourceInputJson: context.sourceInputJson,
    })
    expect(continuation.inputJson).toContain('"width":320.0')
    const rawBlockJson = splitJsonArrayValues(
      extractJsonValue(continuation.inputJson, ['note', 'blocks']),
    ).find((raw) => (JSON.parse(raw) as { id?: string }).id === savedInk.id)
    expect(rawBlockJson).toBeDefined()
    expect(extractJsonValue(rawBlockJson!, ['ink'])).toBe(rawInkJson)
  })

  it('满配额时旧主槽与候选槽仍可枚举、读取、恢复和导出，新写入被拒绝', async () => {
    const staleAt = new Date(now.getTime() - NOTE_DRAFT_MAX_AGE_MS - 1)
    const mainFrozen = await frozenSnapshot(
      '满配额主槽候选',
      [markdown, savedPhoto],
      'candidate-quota-main',
    )
    const main = saveNoteDraft(scope, mainFrozen, undefined, staleAt)
    expect(main.ok).toBe(true)
    const slotFrozen = await frozenSnapshot(
      '满配额独立候选',
      [markdown, savedPhoto, savedInk],
      'candidate-quota-slot',
      'version-2',
    )
    const slot = saveCandidateDraft(scope, slotFrozen, staleAt)
    expect(slot.ok).toBe(true)

    const setItem = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new DOMException('quota exceeded', 'QuotaExceededError')
    })
    try {
      expect(listNoteDrafts(scope.ownerId, scope.serverBinding, now).map(({ draft }) => draft.title))
        .toContain('满配额主槽候选')
      expect(listCandidateDrafts(scope, now).map(({ versionId }) => versionId))
        .toContain('candidate-quota-slot')
      const loaded = loadCandidateDraft(scope, 'candidate-quota-slot', now)
      expect(loaded.status).toBe('ok')
      if (loaded.status !== 'ok') return
      const restored = await restoreStoredBlocksVerified(loaded.draft, [])
      expect(restored.verification.ok).toBe(true)
      expect(restored.blocks.map((block) => block.id)).toEqual(['text-1', 'photo-saved', 'ink-saved'])
      const exported = await buildCandidateDraftExport(loaded.draft, now)
      expect(JSON.parse(exported.json)).toMatchObject({ complete: true })

      const rejectedMain = saveNoteDraft(scope, {
        title: '满配额时的新主槽候选',
        blocks: [markdown],
        baseVersionId: 'version-1',
        candidateVersionId: 'candidate-quota-new-main',
        candidateInputSha256: 'e'.repeat(64),
      }, undefined, now)
      expect(rejectedMain.ok).toBe(false)
      if (!rejectedMain.ok) expect(rejectedMain.error.code).toBe('write-failed')
      const rejectedSlot = saveCandidateDraft(scope, {
        title: '满配额时的新候选',
        blocks: [markdown],
        baseVersionId: 'version-1',
        candidateVersionId: 'candidate-quota-new-slot',
        candidateInputSha256: 'f'.repeat(64),
      }, now)
      expect(rejectedSlot.ok).toBe(false)
      if (!rejectedSlot.ok) expect(rejectedSlot.error.code).toBe('write-failed')
      expect(loadCandidateDraft(scope, 'candidate-quota-slot', now).status).toBe('ok')
      expect(loadNoteDraft(scope, now)).toMatchObject({
        status: 'ok',
        draft: { title: '满配额主槽候选' },
      })
    } finally {
      setItem.mockRestore()
    }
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

  it('跨标签页 CAS 冲突保留已存草稿并另存恢复副本，不覆盖较新写入', () => {
    expect(saveNoteDraft(scope, snapshot('第一版'), undefined, now).ok).toBe(true)
    const latest = saveNoteDraft(scope, snapshot('第二版'), 1, now)
    expect(latest).toMatchObject({ ok: true, draft: { localRevision: 2 } })

    const conflicted = saveNoteDraft(scope, snapshot('另一标签页的旧内容'), 1, now)
    expect(conflicted.ok).toBe(false)
    if (conflicted.ok) return
    expect(conflicted.error.code).toBe('cross-tab-conflict')
    expect(conflicted.error.recoveryKey).toBeTruthy()
    expect(loadNoteDraft(scope, now)).toMatchObject({ status: 'ok', draft: { title: '第二版', localRevision: 2 } })
    expect(storageKeys(`${noteDraftStorageKey(scope)}/recovery/`).length).toBe(1)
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

  it('持久化候选身份与摘要；后续编辑保留候选身份但不再匹配候选内容', () => {
    const saved = saveNoteDraft(scope, {
      ...snapshot('候选正文'),
      candidateVersionId: 'candidate-1',
      candidateInputSha256: 'd'.repeat(64),
    }, undefined, now)
    expect(saved.ok).toBe(true)
    if (!saved.ok) return
    expect(saved.draft.candidateVersionId).toBe('candidate-1')
    expect(saved.draft.candidateInputSha256).toBe('d'.repeat(64))
    expect(noteDraftMatchesCandidate(saved.draft)).toBe(true)

    const edited = saveNoteDraft(scope, {
      ...snapshot('候选正文被继续修改'),
      candidateVersionId: 'candidate-1',
    }, saved.draft.localRevision, now)
    expect(edited.ok).toBe(true)
    if (!edited.ok) return
    expect(edited.draft.candidateVersionId).toBe('candidate-1')
    expect(edited.draft.candidateInputSha256).toBe('d'.repeat(64))
    expect(noteDraftMatchesCandidate(edited.draft)).toBe(false)
  })

  it('清理必须匹配已持久化的候选身份；无候选标识的旧草稿不匹配候选', () => {
    const saved = saveNoteDraft(scope, {
      ...snapshot('候选正文'),
      candidateVersionId: 'candidate-1',
      candidateInputSha256: 'd'.repeat(64),
    }, undefined, now)
    expect(saved.ok).toBe(true)

    const otherCandidate = clearNoteDraftForSnapshot(scope, {
      ...snapshot('候选正文'),
      candidateVersionId: 'candidate-2',
      candidateInputSha256: 'd'.repeat(64),
    })
    expect(otherCandidate.ok).toBe(false)
    expect(loadNoteDraft(scope, now).status).toBe('ok')

    expect(clearNoteDraftForSnapshot(scope, {
      ...snapshot('候选正文'),
      candidateVersionId: 'candidate-1',
      candidateInputSha256: 'd'.repeat(64),
    })).toMatchObject({ ok: true })
    expect(loadNoteDraft(scope, now).status).toBe('none')

    localStorage.clear()
    const legacy = saveNoteDraft(scope, snapshot('旧草稿'), undefined, now)
    expect(legacy.ok).toBe(true)
    if (legacy.ok) expect(noteDraftMatchesCandidate(legacy.draft)).toBe(false)
  })

  it('旧草稿槽保留时，冻结候选写入独立槽并按候选清理', () => {
    expect(saveNoteDraft(scope, snapshot('旧版本草稿'), undefined, now).ok).toBe(true)
    const saved = saveCandidateDraft(scope, {
      title: '当前服务器版本续写',
      blocks: [{ kind: 'markdown', id: 'text-2', text: '候选正文' }],
      baseVersionId: 'version-2',
      candidateVersionId: 'candidate-1',
      candidateInputSha256: 'd'.repeat(64),
    }, now)
    expect(saved.ok).toBe(true)

    const journal = loadCandidateDraft(scope, 'candidate-1', now)
    expect(journal.status).toBe('ok')
    if (journal.status === 'ok') {
      expect(journal.draft).toMatchObject({
        candidateVersionId: 'candidate-1',
        candidateInputSha256: 'd'.repeat(64),
        baseVersionId: 'version-2',
        title: '当前服务器版本续写',
      })
      expect(noteDraftMatchesCandidate(journal.draft)).toBe(true)
    }
    expect(loadNoteDraft(scope, now)).toMatchObject({
      status: 'ok',
      draft: { title: '旧版本草稿', baseVersionId: 'version-1' },
    })
    expect(listNoteDrafts(scope.ownerId, scope.serverBinding, now).map(({ draft }) => draft.title))
      .toEqual(['旧版本草稿'])
    expect(listCandidateDrafts(scope, now)).toHaveLength(1)

    expect(clearCandidateDraft(scope, 'candidate-1').ok).toBe(true)
    expect(loadCandidateDraft(scope, 'candidate-1', now).status).toBe('none')
    expect(loadNoteDraft(scope, now)).toMatchObject({
      status: 'ok',
      draft: { title: '旧版本草稿' },
    })
  })

  it('31 天后带候选绑定的主槽与独立候选槽仍可枚举恢复，只有对应候选才清理', () => {
    const staleAt = new Date(now.getTime() - NOTE_DRAFT_MAX_AGE_MS - 1)
    const mainCandidateId = 'candidate-main-31d'
    const slotCandidateId = 'candidate-slot-31d'
    const main = saveNoteDraft(scope, {
      title: '31 天前主槽候选',
      blocks: [markdown],
      baseVersionId: 'version-1',
      candidateVersionId: mainCandidateId,
      candidateInputSha256: 'a'.repeat(64),
    }, undefined, staleAt)
    expect(main.ok).toBe(true)
    const slot = saveCandidateDraft(scope, {
      title: '31 天前独立候选',
      blocks: [markdown],
      baseVersionId: 'version-2',
      candidateVersionId: slotCandidateId,
      candidateInputSha256: 'b'.repeat(64),
    }, staleAt)
    expect(slot.ok).toBe(true)

    expect(loadNoteDraft(scope, now)).toMatchObject({
      status: 'ok',
      draft: {
        title: '31 天前主槽候选',
        candidateVersionId: mainCandidateId,
        candidateInputSha256: 'a'.repeat(64),
      },
    })
    expect(listNoteDrafts(scope.ownerId, scope.serverBinding, now)
      .map(({ draft }) => draft.title)).toContain('31 天前主槽候选')
    expect(loadCandidateDraft(scope, slotCandidateId, now)).toMatchObject({
      status: 'ok',
      draft: {
        title: '31 天前独立候选',
        candidateVersionId: slotCandidateId,
        candidateInputSha256: 'b'.repeat(64),
      },
    })
    expect(listCandidateDrafts(scope, now).map(({ versionId }) => versionId))
      .toContain(slotCandidateId)

    expect(clearCandidateDraft(scope, 'another-candidate').ok).toBe(true)
    expect(loadCandidateDraft(scope, slotCandidateId, now).status).toBe('ok')

    expect(clearNoteDraftForSnapshot(scope, {
      title: '31 天前主槽候选',
      blocks: [markdown],
      baseVersionId: 'version-1',
      candidateVersionId: 'another-candidate',
      candidateInputSha256: 'a'.repeat(64),
    }).ok).toBe(false)
    expect(loadNoteDraft(scope, now).status).toBe('ok')

    expect(clearCandidateDraft(scope, slotCandidateId).ok).toBe(true)
    expect(loadCandidateDraft(scope, slotCandidateId, now).status).toBe('none')
    expect(loadNoteDraft(scope, now).status).toBe('ok')

    expect(clearNoteDraftForSnapshot(scope, {
      title: '31 天前主槽候选',
      blocks: [markdown],
      baseVersionId: 'version-1',
      candidateVersionId: mainCandidateId,
      candidateInputSha256: 'a'.repeat(64),
    })).toMatchObject({ ok: true })
    expect(loadNoteDraft(scope, now).status).toBe('none')
  })

  it('过期草稿在读取和列出时清理', () => {
    saveNoteDraft(scope, snapshot('过期草稿'), undefined, new Date(now.getTime() - NOTE_DRAFT_MAX_AGE_MS - 1))
    expect(loadNoteDraft(scope, now).status).toBe('none')
    expect(getString(noteDraftStorageKey(scope)!)).toBeNull()

    saveNoteDraft(scope, snapshot('再次过期'), undefined, new Date(now.getTime() - NOTE_DRAFT_MAX_AGE_MS - 1))
    expect(listNoteDrafts(scope.ownerId, scope.serverBinding, now)).toEqual([])
  })

  it('损坏 JSON 不被自动覆盖，恢复副本可保留并释放草稿键', () => {
    const key = noteDraftStorageKey(scope)!
    setString(key, '{not-json')
    const loaded = loadNoteDraft(scope, now)
    expect(loaded.status).toBe('corrupt')
    if (loaded.status !== 'corrupt') return
    expect(loaded.raw).toBe('{not-json')

    const save = saveNoteDraft(scope, snapshot('新内容'), undefined, now)
    expect(save.ok).toBe(false)
    if (save.ok) return
    expect(save.error.code).toBe('corrupt')
    expect(save.error.recoveryKey).toBeTruthy()
    expect(getString(key)).toBe('{not-json')
    expect(getString(save.error.recoveryKey!)).toBe('{not-json')

    expect(preserveAndClearNoteDraft(scope, now).ok).toBe(true)
    expect(getString(key)).toBeNull()
    expect(storageKeys(`${key}/recovery/`).length).toBeGreaterThanOrEqual(2)
  })

  it('scope 不匹配视为损坏，不跨账号载入', () => {
    const key = noteDraftStorageKey(scope)!
    setString(key, JSON.stringify({
      schemaVersion: 1,
      binding: { ...scope, ownerId: 'other-owner' },
      title: '不应载入',
      blocks: [markdown],
      baseVersionId: 'version-1',
      updatedAt: now.toISOString(),
      localRevision: 1,
      localWriteId: 'write-1',
    }))
    const loaded = loadNoteDraft(scope, now)
    expect(loaded.status).toBe('corrupt')
    if (loaded.status === 'corrupt') expect(loaded.error.code).toBe('scope-mismatch')
  })

  it('兼容缺少 schemaVersion/localRevision 的旧草稿并补为 revision 0', () => {
    const key = noteDraftStorageKey(scope)!
    setString(key, JSON.stringify({
      title: '旧草稿',
      blocks: [markdown],
      baseVersionId: 'version-1',
      updatedAt: now.toISOString(),
    }))
    const loaded = loadNoteDraft(scope, now)
    expect(loaded.status).toBe('ok')
    if (loaded.status !== 'ok') return
    expect(loaded.draft).toMatchObject({
      schemaVersion: 1,
      title: '旧草稿',
      localRevision: 0,
    })
    expect(saveNoteDraft(scope, {
      title: '旧草稿续写',
      blocks: [markdown],
      baseVersionId: 'version-1',
    }, 0, now)).toMatchObject({ ok: true, draft: { localRevision: 1 } })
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
      .toBe('已恢复标题和正文；1 个新附件超过本机存储范围，未写入本机草稿，请尽快保存到服务器。')
  })

  it('冻结候选超过持久预算时明确失败，不降级省略新增附件', () => {
    const candidateSnapshot = {
      title: '超大冻结候选',
      blocks: [markdown, oversizedPhoto('photo-huge', 'asset-huge')],
      baseVersionId: 'version-1',
      candidateVersionId: 'candidate-huge',
      candidateInputSha256: 'c'.repeat(64),
    }
    const main = saveNoteDraft(scope, candidateSnapshot, undefined, now)
    expect(main.ok).toBe(false)
    if (!main.ok) expect(main.error.code).toBe('too-large')
    expect(getString(noteDraftStorageKey(scope)!)).toBeNull()

    const slot = saveCandidateDraft(scope, candidateSnapshot, now)
    expect(slot.ok).toBe(false)
    if (!slot.ok) expect(slot.error.code).toBe('too-large')
    expect(loadCandidateDraft(scope, 'candidate-huge', now).status).toBe('none')
  })

  it('浏览器持久存储不可用时冻结候选写入失败，不产生内存假成功', () => {
    const candidateSnapshot = {
      title: '持久存储不可用候选',
      blocks: [markdown],
      baseVersionId: 'version-1',
      candidateVersionId: 'candidate-unavailable',
      candidateInputSha256: 'e'.repeat(64),
    }
    const setItem = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('quota exceeded')
    })
    const main = saveNoteDraft(scope, candidateSnapshot, undefined, now)
    expect(main.ok).toBe(false)
    if (!main.ok) expect(main.error.code).toBe('write-failed')
    const slot = saveCandidateDraft(scope, candidateSnapshot, now)
    expect(slot.ok).toBe(false)
    if (!slot.ok) expect(slot.error.code).toBe('write-failed')
    expect(localStorage.getItem(noteDraftStorageKey(scope)!)).toBeNull()
    expect(localStorage.getItem(candidateDraftStorageKey(scope, 'candidate-unavailable')!)).toBeNull()
    setItem.mockRestore()
  })

  it('持久存储仅拒绝草稿键时仍失败，不退化为进程内存成功', () => {
    const key = noteDraftStorageKey(scope)!
    const originalSetItem = Storage.prototype.setItem
    const setItem = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(function (
      this: Storage,
      name: string,
      value: string,
    ) {
      if (name === key) throw new DOMException('quota exceeded', 'QuotaExceededError')
      return originalSetItem.call(this, name, value)
    })
    const result = saveNoteDraft(scope, {
      title: '配额错误候选',
      blocks: [markdown],
      baseVersionId: 'version-1',
      candidateVersionId: 'candidate-quota',
      candidateInputSha256: 'f'.repeat(64),
    }, undefined, now)
    expect(result.ok).toBe(false)
    if (!result.ok) expect(result.error.code).toBe('write-failed')
    expect(localStorage.getItem(key)).toBeNull()
    setItem.mockRestore()
  })

  it('写入后无法读回时不报告成功', () => {
    const key = noteDraftStorageKey(scope)!
    const originalGetItem = Storage.prototype.getItem
    let draftReads = 0
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(function (this: Storage, name: string) {
      if (name === key) {
        draftReads += 1
        if (draftReads > 1) return null
      }
      return originalGetItem.call(this, name)
    })
    const result = saveNoteDraft(scope, snapshot('写入后无法读回'), undefined, now)
    expect(result.ok).toBe(false)
    if (!result.ok) expect(result.error.code).toBe('write-failed')
    expect(draftReads).toBeGreaterThan(1)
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

  it('本机草稿 JSON 不包含访问令牌或刷新令牌字段', () => {
    window.localStorage.setItem('pim.accessToken', 'synthetic-access-token')
    window.localStorage.setItem('pim.refreshToken', 'synthetic-refresh-token')
    expect(saveNoteDraft(scope, snapshot('普通正文'), undefined, now).ok).toBe(true)
    const raw = getString(noteDraftStorageKey(scope)!) ?? ''
    expect(raw).not.toContain('synthetic-access-token')
    expect(raw).not.toContain('synthetic-refresh-token')
    expect(raw).not.toContain('accessToken')
    expect(raw).not.toContain('refreshToken')
  })
})
