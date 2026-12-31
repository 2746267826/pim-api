/// <reference types="node" />

// @vitest-environment node
import { describe, expect, it, vi } from 'vitest'
import { readFileSync } from 'node:fs'
import path from 'node:path'
import {
  buildMaterialBundle,
  hydrateInkMaterialBlock,
  hydrateParsedPhotos,
  isExistingInkBlock,
  parseMaterialVersion,
  sha256Hex,
  type MaterialDraftBlock,
  type NoteMaterialVersion,
} from './material-model'
import { configureDiagnosticQueue, diagnosticQueue } from '@/features/diagnostics/queue'
import { extractJsonValue } from './raw-json'
import {
  recordNativeNoteRecoveryFailure,
  recordNativeNoteRecoveryRetrySuccess,
} from './native-note-diagnostics'

const noteId = '11111111-1111-4111-8111-111111111111'
const versionId = '22222222-2222-4222-8222-222222222222'
const assetId = '33333333-3333-4333-8333-333333333333'
const inkStrokeId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const encoder = new TextEncoder()

function stubDiagnosticLocalStorage(): void {
  const values = new Map<string, string>()
  vi.stubGlobal('localStorage', {
    getItem: (key: string) => values.get(key) ?? null,
    setItem: (key: string, value: string) => { values.set(key, value) },
    removeItem: (key: string) => { values.delete(key) },
  })
}

function asMaterialVersion(bundle: Awaited<ReturnType<typeof buildMaterialBundle>>): NoteMaterialVersion {
  return {
    inputJson: bundle.inputJson,
    manifestJson: bundle.manifestJson,
    upload: {
      versionId: bundle.versionId,
      noteId: bundle.noteId,
      baseVersionId: bundle.baseVersionId,
      currentVersionId: bundle.noteId,
      phase: 'Uploaded',
      createdAt: '2026-11-01T10:00:00Z',
      expiresAt: '2026-11-01T11:00:00Z',
      isCurrent: true,
      hasConflict: false,
      conflicts: [],
      limits: {
        partSizeBytes: 1024,
        maxMetadataCharacters: 8_388_608,
        maxVersionBytes: 64 * 1024 * 1024 * 1024,
        maxUserReservedBytes: 64 * 1024 * 1024 * 1024,
        maxFiles: 100_000,
        maxPendingVersions: 10,
        maxVersionsPerUser: 1000,
        uploadExpiryHours: 1,
      },
      files: bundle.files.map((file, index) => ({
        index,
        path: file.path,
        kind: file.kind,
        sha256: file.sha256,
        sizeBytes: file.sizeBytes,
        partCount: 1,
        uploadedParts: [0],
      })),
    },
  }
}

describe('native note material model', () => {
  it('records handwriting recovery failures and links a later retry to the same operation', async () => {
    const diagnosticScope = 'material-model-ink-recovery-test'
    stubDiagnosticLocalStorage()
    configureDiagnosticQueue({ ownerScope: diagnosticScope, appVersion: 'test', autoFlush: false })
    try {
      const ink = { width: 320, height: 240, strokes: [{ points: [{ x: 10, y: 12 }] }] }
      const inkPath = `assets/88888888-8888-4888-8888-888888888888-${await sha256Hex(encoder.encode(JSON.stringify(ink)))}.png`
      const first = await hydrateInkMaterialBlock(
        { id: '88888888-8888-4888-8888-888888888888', kind: 'ink', ink, path: inkPath, fileIndex: -1, previewSha256: '', source: {} },
        async () => new Uint8Array(),
        async () => { throw new Error('PNG 重建失败') },
      )
      expect(first.recoveryStage).toBe('preview')
      expect(diagnosticQueue.getLocalEvents()).toHaveLength(2)
      const failed = diagnosticQueue.getLocalEvents()[0]!

      const preview = new Uint8Array([1, 2, 3])
      const retried = await hydrateInkMaterialBlock(
        { id: first.id, kind: 'ink', ink, path: inkPath, fileIndex: 0, previewSha256: await sha256Hex(preview), source: {} },
        async () => preview,
      )
      expect(retried.recoveryError).toBeUndefined()
      expect(diagnosticQueue.getLocalEvents()).toHaveLength(3)
      expect(diagnosticQueue.getLocalEvents()[2]!.attributes).toMatchObject({
        materialId: first.id,
        operation: 'ink-recovery',
        outcome: 'retry-succeeded',
        correlationId: failed.attributes?.correlationId,
      })
    } finally {
      diagnosticQueue.detach()
      vi.unstubAllGlobals()
    }
  })

  it('shares handwriting recovery diagnostics with a later editor save failure', () => {
    const diagnosticScope = 'material-model-ink-recovery-shared-test'
    stubDiagnosticLocalStorage()
    configureDiagnosticQueue({ ownerScope: diagnosticScope, appVersion: 'test', autoFlush: false })
    try {
      const materialId = '99999999-9999-4999-8999-999999999999'
      const restoreFailure = recordNativeNoteRecoveryFailure(materialId, 'preview-read', new Error('预览缺失'))
      const saveFailure = recordNativeNoteRecoveryFailure(materialId, 'preview-save', new Error('预览生成失败'))

      expect(saveFailure).toEqual({
        correlationId: restoreFailure.correlationId,
        attempt: restoreFailure.attempt + 1,
      })
      expect(diagnosticQueue.getLocalEvents().map((event) => event.attributes?.correlationId)).toEqual([
        restoreFailure.correlationId,
        restoreFailure.correlationId,
      ])

      recordNativeNoteRecoveryRetrySuccess(materialId, 'preview-save')
      expect(diagnosticQueue.getLocalEvents()[2]!.attributes).toMatchObject({
        outcome: 'retry-succeeded',
        correlationId: restoreFailure.correlationId,
        attempt: String(saveFailure.attempt + 1),
      })
    } finally {
      diagnosticQueue.detach()
      vi.unstubAllGlobals()
    }
  })

  it('carries the trusted note edit clock separately from the upload time', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '编辑时钟',
      noteCreatedAtMillis: 100,
      noteUpdatedAtMillis: 900,
      createdAtMillis: 200,
      blocks: [{ id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '# 时钟' }],
    })
    const input = JSON.parse(bundle.inputJson) as {
      createdAtMillis: number
      note: { createdAtMillis: number; updatedAtMillis?: number }
    }
    expect(input.createdAtMillis).toBe(200)
    expect(input.note.createdAtMillis).toBe(100)
    expect(input.note.updatedAtMillis).toBe(900)

    const parsed = parseMaterialVersion(asMaterialVersion(bundle))
    expect(parsed.createdAtMillis).toBe(100)
    expect(parsed.updatedAtMillis).toBe(900)
  })

  it('keeps an unknown edit clock unknown instead of copying the upload time', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '旧记录',
      noteCreatedAtMillis: 100,
      createdAtMillis: 200,
      blocks: [{ id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '# 旧' }],
    })
    const input = JSON.parse(bundle.inputJson) as { note: { updatedAtMillis?: number } }
    expect(input.note).not.toHaveProperty('updatedAtMillis')
    expect(parseMaterialVersion(asMaterialVersion(bundle)).updatedAtMillis).toBeNull()
  })

  it('builds a backend-valid fixed version for markdown and photo blocks', async () => {
    const photo = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1, 2, 3, 4])
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '  课堂笔记  ',
      noteCreatedAtMillis: 100,
      createdAtMillis: 200,
      blocks: [
        { id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '# 第一节' },
        {
          id: '55555555-5555-4555-8555-555555555555',
          kind: 'photo',
          assetId,
          mimeType: 'image/png',
          bytes: photo,
        },
      ],
    })

    const input = JSON.parse(bundle.inputJson)
    const manifest = JSON.parse(bundle.manifestJson)
    expect(input.note).toMatchObject({
      schemaVersion: 1,
      id: noteId,
      revision: 0,
      title: '课堂笔记',
      blocks: [
        { kind: 'markdown', text: '# 第一节' },
        { kind: 'photo', assetId, mimeType: 'image/png' },
      ],
    })
    expect(input.note.blocks[1].sha256).toBe(await sha256Hex(photo))
    expect(manifest.inputSha256).toBe(await sha256Hex(encoder.encode(bundle.inputJson)))
    expect(manifest.files).toContainEqual(expect.objectContaining({
      path: `assets/${assetId}.png`,
      kind: 'Photo',
      sha256: await sha256Hex(photo),
      sizeBytes: photo.length,
    }))
    const markdownFile = bundle.files.find((file) => file.kind === 'Markdown')
    expect(new TextDecoder().decode(markdownFile?.bytes)).toBe(`# 第一节\n\n![照片](assets/${assetId}.png)`)
  })

  it('saves and reloads an audio block with stable identity and ordered marker', async () => {
    const blockId = '66666666-6666-4666-8666-666666666666'
    const recordingId = '77777777-7777-4777-8777-777777777777'
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '录音块',
      noteCreatedAtMillis: 100,
      createdAtMillis: 200,
      blocks: [
        { id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '前文' },
        { id: blockId, kind: 'audio', recordingId },
        { id: '55555555-5555-4555-8555-555555555555', kind: 'markdown', text: '后文' },
      ],
      recordings: [{ id: recordingId, phase: 'Completed', chunks: [{ index: 1 }] }],
    })

    const input = JSON.parse(bundle.inputJson) as {
      note: { blocks: Array<Record<string, unknown>> }
    }
    expect(input.note.blocks[1]).toMatchObject({ id: blockId, kind: 'audio', recordingId })
    expect(new TextDecoder().decode(bundle.files.find((file) => file.path === 'document.md')!.bytes))
      .toBe('前文\n\n<!-- audio-block:' + blockId + ':' + recordingId + ' -->\n\n后文')

    const material = asMaterialVersion(bundle)
    const parsed = parseMaterialVersion(material)
    expect(parsed.blocks[1]).toMatchObject({ id: blockId, kind: 'audio', recordingId })
    const hydrated = await hydrateParsedPhotos(parsed, material, async () => {
      throw new Error('audio blocks must not read an attachment file')
    })
    expect(hydrated[1]).toMatchObject({ id: blockId, kind: 'audio', recordingId })
  })

  it('rejects an audio block whose recording is absent from the fixed material', async () => {
    await expect(buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '无录音引用',
      noteCreatedAtMillis: 100,
      createdAtMillis: 200,
      blocks: [{ id: '44444444-4444-4444-8444-444444444444', kind: 'audio', recordingId: '88888888-8888-4888-8888-888888888888' }],
      recordings: [],
    })).rejects.toThrow('录音块引用的录音不在当前固定材料中')
  })

  it('writes a materialOnly photo without a document.md link and keeps its identity on continuation', async () => {
    const photoId = '55555555-5555-4555-8555-555555555555'
    const photoBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 9, 8, 7])
    const sourceMarkdown = '# 原文\n\n只保留正文。'
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '材料落点',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [
        { id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: sourceMarkdown },
        {
          id: photoId,
          kind: 'photo',
          assetId,
          mimeType: 'image/png',
          bytes: photoBytes,
          placement: 'materialOnly',
        },
      ],
    })
    const input = JSON.parse(bundle.inputJson) as {
      note: { blocks: Array<Record<string, unknown>> }
    }
    expect(input.note.blocks[1]).toMatchObject({
      id: photoId,
      kind: 'photo',
      assetId,
      placement: 'materialOnly',
    })
    expect(new TextDecoder().decode(bundle.files.find((file) => file.path === 'document.md')!.bytes))
      .toBe(sourceMarkdown)

    const material = asMaterialVersion(bundle)
    const parsed = parseMaterialVersion(material)
    expect(parsed.blocks[1]).toMatchObject({
      id: photoId,
      kind: 'photo',
      assetId,
      placement: 'materialOnly',
      sha256: await sha256Hex(photoBytes),
    })
    const blocks = await hydrateParsedPhotos(parsed, material, async () => photoBytes)
    expect(blocks[1]).toMatchObject({
      id: photoId,
      kind: 'photo',
      assetId,
      placement: 'materialOnly',
      bytes: photoBytes,
    })

    const next = await buildMaterialBundle({
      versionId: '88888888-8888-4888-8888-888888888888',
      noteId,
      baseVersionId: versionId,
      revision: 1,
      title: '续写后的材料落点',
      noteCreatedAtMillis: 10,
      createdAtMillis: 30,
      blocks: [...blocks, { id: '99999999-9999-4999-8999-999999999999', kind: 'markdown', text: '新增正文' }],
      sourceInputJson: bundle.inputJson,
      preservedFiles: parsed.manifestFiles,
      preserveSourceFiles: true,
    })
    const nextInput = JSON.parse(next.inputJson) as {
      note: { blocks: Array<Record<string, unknown>> }
    }
    expect(nextInput.note.blocks[1]).toMatchObject({
      id: photoId,
      kind: 'photo',
      assetId,
      placement: 'materialOnly',
      sha256: await sha256Hex(photoBytes),
    })
    expect(new TextDecoder().decode(next.files.find((file) => file.path === 'document.md')!.bytes))
      .toBe(`${sourceMarkdown}\n\n新增正文`)
    expect(next.files.find((file) => file.path === `assets/${assetId}.png`)).toMatchObject({
      kind: 'Photo',
      sha256: await sha256Hex(photoBytes),
      sizeBytes: photoBytes.length,
      blockId: photoId,
      preserved: true,
    })
  })

  it('shares one Photo and PhotoOriginal manifest entry when a photo block is copied', async () => {
    const photoBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 9, 8, 7])
    const originalBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1, 2, 3])
    const originalAssetId = '77777777-7777-4777-8777-777777777777'
    const firstId = '55555555-5555-4555-8555-555555555555'
    const secondId = '66666666-6666-4666-8666-666666666666'
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '复制照片',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [firstId, secondId].map((id) => ({
        id,
        kind: 'photo' as const,
        assetId,
        mimeType: 'image/png' as const,
        bytes: photoBytes.slice(),
        originalAssetId,
        originalMimeType: 'image/png' as const,
        originalBytes: originalBytes.slice(),
      })),
    })

    const manifest = JSON.parse(bundle.manifestJson) as {
      files: Array<{ path: string; kind: string; blockId?: string }>
    }
    const photoFiles = bundle.files.filter((file) => file.kind === 'Photo')
    const originalFiles = bundle.files.filter((file) => file.kind === 'PhotoOriginal')

    expect(photoFiles).toHaveLength(1)
    expect(originalFiles).toHaveLength(1)
    expect(manifest.files.find((file) => file.kind === 'Photo')?.blockId).toBeUndefined()
    expect(manifest.files.find((file) => file.kind === 'PhotoOriginal')?.blockId).toBeUndefined()
  })

  it('rejects a photo original larger than the server file limit before hashing it', async () => {
    const oversizedOriginal = new Uint8Array(32 * 1024 * 1024 + 1)

    await expect(buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '超大原图',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [{
        id: '55555555-5555-4555-8555-555555555555',
        kind: 'photo',
        assetId,
        mimeType: 'image/png',
        bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 9]),
        originalAssetId: '77777777-7777-4777-8777-777777777777',
        originalMimeType: 'image/png',
        originalBytes: oversizedOriginal,
      }],
    })).rejects.toThrow('照片原图不能超过 32 MiB')
  })

  it('treats a legacy photo without placement as inline when reading and rewriting it', async () => {
    const photoBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 6, 5, 4])
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '旧照片',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [{
        id: '55555555-5555-4555-8555-555555555555',
        kind: 'photo',
        assetId,
        mimeType: 'image/png',
        bytes: photoBytes,
      }],
    })
    const material = asMaterialVersion(bundle)
    const input = JSON.parse(material.inputJson) as {
      note: { blocks: Array<Record<string, unknown>> }
    }
    delete input.note.blocks[0]!.placement
    material.inputJson = JSON.stringify(input)
    const manifest = JSON.parse(material.manifestJson) as { inputSha256: string }
    manifest.inputSha256 = await sha256Hex(encoder.encode(material.inputJson))
    material.manifestJson = JSON.stringify(manifest)

    const parsed = parseMaterialVersion(material)
    expect(parsed.blocks[0]).toMatchObject({ kind: 'photo', placement: 'inline' })
    const blocks = await hydrateParsedPhotos(parsed, material, async () => photoBytes)
    const next = await buildMaterialBundle({
      versionId: '88888888-8888-4888-8888-888888888889',
      noteId,
      baseVersionId: versionId,
      revision: 1,
      title: '旧照片续写',
      noteCreatedAtMillis: 10,
      createdAtMillis: 30,
      blocks,
      sourceInputJson: material.inputJson,
      preservedFiles: parsed.manifestFiles,
      preserveSourceFiles: true,
    })
    const nextInput = JSON.parse(next.inputJson) as {
      note: { blocks: Array<Record<string, unknown>> }
    }
    expect(nextInput.note.blocks[0]).toMatchObject({ kind: 'photo' })
    expect(Object.hasOwn(nextInput.note.blocks[0]!, 'placement')).toBe(false)
    expect(new TextDecoder().decode(next.files.find((file) => file.path === 'document.md')!.bytes))
      .toBe(`![照片](assets/${assetId}.png)`)
  })

  it('publishes editable schema-v1 ink vectors with a bounded PNG preview file', async () => {
    const ink = {
      width: 320,
      height: 240,
      strokes: [{
        width: 2.5,
        points: [{ x: 12, y: 18, pressure: 0.4 }, { x: 50, y: 60, pressure: 0.9 }],
      }],
    }
    const previewBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1])
    const inkId = '66666666-6666-4666-8666-666666666666'
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '手写草图',
      noteCreatedAtMillis: 100,
      createdAtMillis: 200,
      blocks: [
        { id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '图示' },
        { id: inkId, kind: 'ink', ink, bytes: previewBytes },
      ],
    })
    const input = JSON.parse(bundle.inputJson)
    const manifest = JSON.parse(bundle.manifestJson)
    const normalizedInk = input.note.blocks[1].ink
    const inkHash = await sha256Hex(encoder.encode(JSON.stringify(normalizedInk)))
    const previewHash = await sha256Hex(previewBytes)

    expect(normalizedInk).toMatchObject({
      width: 320,
      height: 240,
      strokeStyles: [{ color: '#263b85', width: 2.5 }],
      strokes: [{
        color: '#263b85',
        width: 2.5,
        points: [
          { x: 12, y: 18, pressure: 0.4 },
          { x: 50, y: 60, pressure: 0.9 },
        ],
      }],
    })
    expect(normalizedInk.strokeIds).toEqual([expect.stringMatching(
      /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/,
    )])
    expect(input.note.blocks[1]).toEqual({ id: inkId, kind: 'ink', ink: normalizedInk })
    expect(manifest.files).toContainEqual(expect.objectContaining({
      path: `assets/${inkId}-${inkHash}.png`,
      kind: 'InkPreview',
      blockId: inkId,
      sha256: previewHash,
      sizeBytes: previewBytes.length,
    }))
    expect(bundle.files.find((file) => file.kind === 'InkPreview')?.bytes).toEqual(previewBytes)
  })

  it('builds canonical D04 ink and preserves every extension field', async () => {
    const ink = {
      width: 320,
      height: 240,
      rootExtension: { keep: true },
      strokeIds: [inkStrokeId],
      strokeStyles: [{
        color: '#b8373c',
        width: 1.8,
        styleExtension: { source: 'android', keep: true },
      }],
      strokes: [{
        color: '#b8373c',
        width: 1.8,
        strokeExtension: 'keep-stroke',
        points: [{
          x: 12,
          y: 18,
          pressure: 0.4,
          pointExtension: { keep: true },
        }],
      }],
    }
    const previewBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 2])
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: 'D04 扩展',
      noteCreatedAtMillis: 100,
      createdAtMillis: 200,
      blocks: [{ id: assetId, kind: 'ink', ink, bytes: previewBytes }],
    })
    const input = JSON.parse(bundle.inputJson)
    const outputInk = input.note.blocks[0].ink
    const outputJson = JSON.stringify(outputInk)

    expect(outputInk).toEqual(ink)
    expect(JSON.parse(bundle.manifestJson).files).toContainEqual(expect.objectContaining({
      path: `assets/${assetId}-${await sha256Hex(encoder.encode(outputJson))}.png`,
      kind: 'InkPreview',
      blockId: assetId,
    }))
  })

  it('normalizes a legacy ink snapshot on first material write', async () => {
    const legacy = {
      width: 320,
      height: 240,
      rootExtension: 'keep-root',
      strokes: [{
        strokeExtension: 'keep-stroke',
        points: [{
          x: 12,
          y: 18,
          pointExtension: 'keep-point',
        }],
      }],
    }
    const previewBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 3])
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '旧手写',
      noteCreatedAtMillis: 100,
      createdAtMillis: 200,
      blocks: [{ id: assetId, kind: 'ink', ink: legacy, bytes: previewBytes }],
    })
    const input = JSON.parse(bundle.inputJson)
    const ink = input.note.blocks[0].ink
    const inkHash = await sha256Hex(encoder.encode(JSON.stringify(ink)))

    expect(ink.rootExtension).toBe('keep-root')
    expect(ink.strokeIds).toEqual([expect.stringMatching(
      /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/,
    )])
    expect(ink.strokeStyles).toEqual([{ color: '#263b85', width: 2.5 }])
    expect(ink.strokes).toEqual([{
      color: '#263b85',
      width: 2.5,
      strokeExtension: 'keep-stroke',
      points: [{ x: 12, y: 18, pressure: 1, pointExtension: 'keep-point' }],
    }])
    expect(JSON.parse(bundle.manifestJson).files).toContainEqual(expect.objectContaining({
      path: `assets/${assetId}-${inkHash}.png`,
      kind: 'InkPreview',
      blockId: assetId,
    }))
  })

  it('normalizes a legacy ink snapshot deterministically for retries', async () => {
    const legacy = {
      width: 320,
      height: 240,
      strokes: [{
        points: [{ x: 12, y: 18 }],
      }],
    }
    const previewBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 4])
    const build = () => buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '旧手写重试',
      noteCreatedAtMillis: 100,
      createdAtMillis: 200,
      blocks: [{ id: assetId, kind: 'ink', ink: legacy, bytes: previewBytes }],
    })

    const first = await build()
    const second = await build()
    expect(second.inputJson).toBe(first.inputJson)
    expect(second.manifestJson).toBe(first.manifestJson)
  })

  it('keeps an already canonical source ink byte-for-byte when only other blocks change', async () => {
    const previewBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 5])
    const source = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 3,
      title: '源手写',
      noteCreatedAtMillis: 100,
      createdAtMillis: 200,
      blocks: [{
        id: assetId,
        kind: 'ink',
        ink: {
          width: 320,
          height: 240,
          strokeIds: [inkStrokeId],
          strokeStyles: [{ color: '#263b85', width: 2.5, styleExtension: 'keep' }],
          strokes: [{ color: '#263b85', width: 2.5, points: [{ x: 12, y: 18, pressure: 1 }] }],
        },
        bytes: previewBytes,
      }],
    })
    const floatInput = source.inputJson
      .replace('"width":320', '"width":320.0')
      .replace('"x":12', '"x":12.0')
    const sourceBlock = JSON.parse(floatInput).note.blocks[0] as {
      id: string
      ink: Record<string, unknown>
    }
    const sourceInk = extractJsonValue(floatInput, ['note', 'blocks', 0, 'ink'])

    const next = await buildMaterialBundle({
      versionId: '99999999-9999-4999-8999-999999999999',
      noteId,
      baseVersionId: versionId,
      revision: 4,
      title: '源手写续写',
      noteCreatedAtMillis: 100,
      createdAtMillis: 300,
      blocks: [{
        id: sourceBlock.id,
        kind: 'ink',
        ink: sourceBlock.ink,
        sha256: await sha256Hex(encoder.encode(sourceInk)),
        bytes: previewBytes,
      }],
      sourceInputJson: floatInput,
    })

    expect(extractJsonValue(next.inputJson, ['note', 'blocks', 0, 'ink'])).toBe(sourceInk)
    expect(next.inputJson).toContain('"width":320.0')
    expect(next.inputJson).toContain('"x":12.0')
  })

  it('keeps legacy source ink JSON byte-for-byte when another block changes', async () => {
    const sourceInkJson = '{"width":320.0,"height":240.0,"rootExtension":{"keep":true},"strokes":[{"strokeExtension":"keep","points":[{"x":12.0,"y":18.0,"pointExtension":"keep"}]}]}'
    const sourceHash = await sha256Hex(encoder.encode(sourceInkJson))
    const sourceNoteJson = '{"schemaVersion":1,"id":"' + noteId +
      '","revision":3,"title":"源手写","createdAtMillis":1,"blocks":[{"id":"' + assetId +
      '","kind":"ink","ink":' + sourceInkJson + '}]}'
    const sourceInputJson = '{"schemaVersion":1,"id":"' + versionId +
      '","createdAtMillis":2,"note":' + sourceNoteJson + ',"recordings":[]}'
    const previewBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 5])
    const next = await buildMaterialBundle({
      versionId: '99999999-9999-4999-8999-999999999999',
      noteId,
      baseVersionId: versionId,
      revision: 4,
      title: '源手写续写',
      noteCreatedAtMillis: 1,
      createdAtMillis: 3,
      blocks: [
        {
          id: assetId,
          kind: 'ink',
          ink: JSON.parse(sourceInkJson),
          bytes: previewBytes,
          sha256: sourceHash,
        },
        { id: '88888888-8888-4888-8888-888888888888', kind: 'markdown', text: '新增正文' },
      ],
      sourceInputJson,
      preserveSourceFiles: false,
    })

    expect(extractJsonValue(next.inputJson, ['note', 'blocks', 0, 'ink'])).toBe(sourceInkJson)
    expect(next.files.find((file) => file.kind === 'InkPreview')?.path).toBe('assets/' + assetId + '-' + sourceHash + '.png')
  })

  it.each([
    {
      name: 'duplicate stroke IDs',
      ink: {
        width: 320,
        height: 240,
        strokeIds: [inkStrokeId, inkStrokeId.toUpperCase()],
        strokes: [
          { points: [{ x: 1, y: 1 }] },
          { points: [{ x: 2, y: 2 }] },
        ],
      },
      message: '笔迹身份',
    },
    {
      name: 'invalid stroke ID',
      ink: {
        width: 320,
        height: 240,
        strokeIds: ['invalid'],
        strokes: [{ points: [{ x: 1, y: 1 }] }],
      },
      message: '笔迹身份',
    },
    {
      name: 'misaligned strokeStyles',
      ink: {
        width: 320,
        height: 240,
        strokeStyles: [{ color: '#b8373c', width: 2 }],
        strokes: [{ points: [{ x: 1, y: 1 }] }, { points: [{ x: 2, y: 2 }] }],
      },
      message: '数量必须与笔画一致',
    },
    {
      name: 'invalid inline color',
      ink: {
        width: 320,
        height: 240,
        strokes: [{ color: '#xyzxyz', points: [{ x: 1, y: 1 }] }],
      },
      message: '笔迹颜色无效',
    },
    {
      name: 'inline and style conflict',
      ink: {
        width: 320,
        height: 240,
        strokeStyles: [{ color: '#b8373c', width: 2 }],
        strokes: [{ color: '#245fba', width: 2, points: [{ x: 1, y: 1 }] }],
      },
      message: '笔迹颜色与样式数组不一致',
    },
  ])('rejects $name before building a material bundle', async ({ ink, message }) => {
    await expect(buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '无效 D04',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: assetId, kind: 'ink', ink, bytes: new Uint8Array([1]) }],
    })).rejects.toThrow(message)
  })

  it('rejects ink coordinates outside the shared native schema', async () => {
    await expect(buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '无效笔迹',
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: [{ id: '44444444-4444-4444-8444-444444444444', kind: 'ink',
        ink: { width: 320, height: 240, strokes: [{ points: [{ x: 321, y: 2 }] }] }, bytes: new Uint8Array([1]) }],
    })).rejects.toThrow('笔迹坐标或压力超出 schema-v1 范围')
  })

  it('parses the exact fixed note.json hash and remote file indexes', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 3,
      title: '来源核对',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [{ id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '正文' }],
    })
    const parsed = parseMaterialVersion(asMaterialVersion(bundle))
    expect(parsed).toMatchObject({
      versionId,
      noteId,
      title: '来源核对',
      revision: 3,
      recordings: 0,
      blocks: [{ kind: 'markdown', text: '正文' }],
    })
  })

  it('keeps malformed ink local to its card and preserves its raw vector and preview', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: 'D04 读取校验',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [{
        id: assetId,
        kind: 'ink',
        ink: {
          width: 320,
          height: 240,
          strokes: [{ points: [{ x: 10, y: 10 }] }],
        },
        bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47]),
      }],
    })
    const material = asMaterialVersion(bundle)
    const input = JSON.parse(material.inputJson) as {
      note: { blocks: Array<{ kind: string; ink?: Record<string, unknown> }> }
    }
    const inkBlock = input.note.blocks.find((block) => block.kind === 'ink')!
    inkBlock.ink = {
      width: 320,
      height: 240,
      strokeStyles: [{ color: '#b8373c', width: 2 }],
      strokes: [{ points: [{ x: 10, y: 10 }] }, { points: [{ x: 20, y: 20 }] }],
    }
    material.inputJson = JSON.stringify(input)

    const parsed = parseMaterialVersion(material)
    const ink = parsed.blocks.find((block) => block.kind === 'ink')
    expect(ink).toMatchObject({ kind: 'ink', recoveryReadOnly: true })
    if (!ink || ink.kind !== 'ink') throw new Error('expected an ink block')
    const preview = bundle.files.find((file) => file.kind === 'InkPreview')!.bytes
    const hydrated = await hydrateParsedPhotos(parsed, material, async () => preview)
    const recovered = hydrated.find((block) => block.kind === 'ink')
    expect(recovered).toMatchObject({
      id: assetId,
      kind: 'ink',
      recoveryReadOnly: true,
      bytes: preview,
    })
    if (!recovered || !isExistingInkBlock(recovered)) throw new Error('expected a hydrated ink block')
    expect(recovered.rawInkJson).toContain('strokeStyles')
    expect(recovered.rawInkJson).toContain('"x":20')
  })

  it('rebuilds a broken ink preview from a valid original without blocking the note', async () => {
    const vector = {
      width: 320,
      height: 240,
      strokes: [{ color: '#b8373c', width: 2.5, points: [{ x: 10, y: 10 }] }],
    }
    const sourcePreview = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1])
    const rebuiltPreview = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 2])
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '损坏预览恢复',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [
        { id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '前文仍可编辑' },
        { id: assetId, kind: 'ink', ink: vector, bytes: sourcePreview },
        { id: '55555555-5555-4555-8555-555555555555', kind: 'markdown', text: '后文仍可编辑' },
      ],
    })
    const material = asMaterialVersion(bundle)
    const parsed = parseMaterialVersion(material)
    const hydrated = await hydrateParsedPhotos(parsed, material, async () => new Uint8Array([0]), async () => rebuiltPreview)
    const ink = hydrated.find((block) => block.kind === 'ink')
    expect(ink).toMatchObject({
      id: assetId,
      kind: 'ink',
      bytes: rebuiltPreview,
      recoveryError: undefined,
      previewNeedsSync: true,
    })
    expect(hydrated.map((block) => block.kind)).toEqual(['markdown', 'ink', 'markdown'])

    const saved = await buildMaterialBundle({
      versionId: '66666666-6666-4666-8666-666666666666',
      noteId,
      baseVersionId: versionId,
      revision: 1,
      title: '损坏预览恢复',
      noteCreatedAtMillis: 10,
      createdAtMillis: 30,
      blocks: hydrated,
      preservedFiles: parsed.manifestFiles,
      preserveSourceFiles: false,
      sourceInputJson: material.inputJson,
    })
    expect(saved.files.find((file) => file.kind === 'InkPreview')?.bytes).toEqual(rebuiltPreview)
  })

  it('keeps valid ink editable and marks a failed preview rebuild unavailable', async () => {
    const preview = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1])
    const inkDocument = { width: 320, height: 240, strokes: [{ points: [{ x: 10, y: 10 }] }] }
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '预览重建重试',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [{
        id: assetId,
        kind: 'ink',
        ink: inkDocument,
        bytes: preview,
      }],
    })
    const material = asMaterialVersion(bundle)
    const parsed = parseMaterialVersion(material)
    const hydrated = await hydrateParsedPhotos(
      parsed,
      material,
      async () => new Uint8Array([0]),
      async () => { throw new Error('画布不可用') },
    )
    expect(hydrated[0]).toMatchObject({
      kind: 'ink',
      recoveryStage: 'preview',
      recoveryReadOnly: false,
      recoveryError: '原稿阶段：已恢复；预览阶段：画布不可用',
      bytes: new Uint8Array(),
    })

    const saved = await buildMaterialBundle({
      versionId: '66666666-6666-4666-8666-666666666666',
      noteId,
      baseVersionId: versionId,
      revision: 1,
      title: '预览重建重试',
      noteCreatedAtMillis: 10,
      createdAtMillis: 30,
      blocks: hydrated,
      preservedFiles: parsed.manifestFiles,
      preserveSourceFiles: false,
      sourceInputJson: material.inputJson,
    })
    const savedInput = JSON.parse(saved.inputJson) as { note: { blocks: Array<Record<string, unknown>> } }
    expect(savedInput.note.blocks[0]).toMatchObject({
      kind: 'ink',
      ink: expect.objectContaining({
        width: 320,
        height: 240,
        strokes: [expect.objectContaining({
          points: [expect.objectContaining({ x: 10, y: 10 })],
        })],
      }),
      previewUnavailable: true,
    })
    expect(saved.files.filter((file) => file.kind === 'InkPreview')).toHaveLength(0)
    expect(new TextDecoder().decode(saved.files.find((file) => file.kind === 'Markdown')!.bytes))
      .toContain('手写卡片预览暂不可用（可编辑原稿保存在 note.json 中）')
  })

  it('saves other edits while marking a missing ink preview unavailable', async () => {
    const beforeId = '44444444-4444-4444-8444-444444444444'
    const inkId = '55555555-5555-4555-8555-555555555555'
    const afterId = '66666666-6666-4666-8666-666666666666'
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '手写预览缺失',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [
        { id: beforeId, kind: 'markdown', text: '修改前的正文' },
        {
          id: inkId,
          kind: 'ink',
          ink: { width: 320, height: 240, strokes: [{ points: [{ x: 10, y: 10 }] }] },
          bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1]),
        },
        { id: afterId, kind: 'markdown', text: '仍然可编辑的后文' },
      ],
    })
    const material = asMaterialVersion(bundle)
    const parsed = parseMaterialVersion(material)
    const hydrated = await hydrateParsedPhotos(
      parsed,
      material,
      async (_sourceVersionId, fileIndex) => {
        if (parsed.manifestFiles[fileIndex]?.kind === 'InkPreview') {
          throw new Error('预览对象已不可读')
        }
        return new Uint8Array()
      },
      async () => { throw new Error('画布不可用') },
    )
    const edited = hydrated.map((block) => block.id === beforeId && block.kind === 'markdown'
      ? { ...block, text: '已修改并保存的正文' }
      : block)

    const saved = await buildMaterialBundle({
      versionId: '77777777-7777-4777-8777-777777777777',
      noteId,
      baseVersionId: versionId,
      revision: 1,
      title: '手写预览缺失',
      noteCreatedAtMillis: 10,
      createdAtMillis: 30,
      blocks: edited,
      preservedFiles: parsed.manifestFiles,
      preserveSourceFiles: false,
      sourceInputJson: material.inputJson,
    })
    const input = JSON.parse(saved.inputJson) as { note: { blocks: Array<Record<string, unknown>> } }
    const savedInk = input.note.blocks.find((block) => block.id === inkId)

    expect(input.note.blocks.find((block) => block.id === beforeId)?.text).toBe('已修改并保存的正文')
    expect(input.note.blocks.find((block) => block.id === afterId)?.text).toBe('仍然可编辑的后文')
    expect(savedInk).toMatchObject({ kind: 'ink', previewUnavailable: true })
    expect(saved.files.filter((file) => file.kind === 'InkPreview')).toHaveLength(0)
    expect(new TextDecoder().decode(saved.files.find((file) => file.kind === 'Markdown')!.bytes))
      .toContain('手写卡片预览暂不可用（可编辑原稿保存在 note.json 中）')
    expect(parseMaterialVersion(asMaterialVersion(saved)).blocks.find((block) => block.id === inkId))
      .toMatchObject({ kind: 'ink', fileIndex: -1, recoveryStage: 'preview', recoveryReadOnly: false })
  })

  it('deduplicates shared photo assets while preserving each body block identity', async () => {
    const bytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 7])
    const firstId = '44444444-4444-4444-8444-444444444444'
    const secondId = '55555555-5555-4555-8555-555555555555'
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '复制照片',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [
        { id: firstId, kind: 'photo', assetId, mimeType: 'image/png', bytes },
        { id: secondId, kind: 'photo', assetId, mimeType: 'image/png', bytes: bytes.slice() },
      ],
    })
    const input = JSON.parse(bundle.inputJson) as { note: { blocks: Array<{ id: string; assetId: string }> } }
    const photoFiles = bundle.files.filter((file) => file.kind === 'Photo')
    expect(input.note.blocks.map((block) => block.id)).toEqual([firstId, secondId])
    expect(input.note.blocks.map((block) => block.assetId)).toEqual([assetId, assetId])
    expect(photoFiles).toHaveLength(1)
    expect(photoFiles[0]).toMatchObject({ path: 'assets/' + assetId + '.png', blockId: undefined })
  })

  it('round-trips unknown block fields and preserves mixed recording and attachment descriptors on append', async () => {
    const photoBytes = new Uint8Array([9, 8, 7, 6])
    const photoHash = await sha256Hex(photoBytes)
    const recordingId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
    const recording = {
      id: recordingId,
      noteId,
      schemaVersion: 1,
      currentSegment: 1,
      phase: 'Completed',
      createdAtMillis: 15,
      chunks: [{ segment: 1, index: 1, samples: 1, vendorChunk: { keep: true } }],
      vendorRecording: { keep: true },
    }
    const markdown = {
      id: '44444444-4444-4444-8444-444444444444',
      kind: 'markdown',
      text: '原文',
      vendorBlock: { keep: true },
    }
    const photo = {
      id: '55555555-5555-4555-8555-555555555555',
      kind: 'photo',
      assetId,
      mimeType: 'image/png',
      sha256: photoHash,
      placement: 'inline',
      vendorBlock: { keep: true },
    }
    const ink = {
      width: 120,
      height: 160,
      strokeIds: [],
      strokeStyles: [],
      strokes: [],
    }
    const inkId = '66666666-6666-4666-8666-666666666666'
    const inkHash = await sha256Hex(encoder.encode(JSON.stringify(ink)))
    const inkBytes = new Uint8Array([5, 4, 3, 2, 1])
    const inkPreviewHash = await sha256Hex(inkBytes)
    const inkBlock = { id: inkId, kind: 'ink', ink, vendorBlock: { keep: true } }
    const note = {
      schemaVersion: 1,
      id: noteId,
      revision: 4,
      title: '原始混合笔记',
      createdAtMillis: 10,
      blocks: [markdown, photo, inkBlock],
      vendorNote: { keep: true },
    }
    const inputJson = JSON.stringify({
      schemaVersion: 1,
      createdAtMillis: 20,
      id: versionId,
      note,
      recordings: [recording],
      vendorEnvelope: { keep: true },
    })
    const rendered = [
      '原文',
      `![照片](assets/${assetId}.png)`,
      `![手写卡片](assets/${inkId}-${inkHash}.png)\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->`,
    ].join('\n\n')
    const noteBytes = encoder.encode(JSON.stringify(note))
    const recordingBytes = encoder.encode(JSON.stringify(recording))
    const sourceFiles = [
      { path: 'note.json', kind: 'Document', sha256: await sha256Hex(noteBytes), sizeBytes: noteBytes.length },
      { path: 'document.md', kind: 'Markdown', sha256: await sha256Hex(encoder.encode(rendered)), sizeBytes: encoder.encode(rendered).length },
      { path: `assets/${assetId}.png`, kind: 'Photo', sha256: photoHash, sizeBytes: photoBytes.length, blockId: photo.id },
      { path: `assets/${inkId}-${inkHash}.png`, kind: 'InkPreview', sha256: inkPreviewHash, sizeBytes: inkBytes.length, blockId: inkId },
      { path: `recordings/${recordingId}/manifest.json`, kind: 'RecordingManifest', sha256: await sha256Hex(recordingBytes), sizeBytes: recordingBytes.length, recordingId },
      {
        path: `recordings/${recordingId}/s0001-c000001.wav`,
        kind: 'AudioChunk',
        sha256: 'a'.repeat(64),
        sizeBytes: 46,
        recordingId,
        segment: 1,
        chunkIndex: 1,
        samples: 1,
      },
    ]
    const manifestJson = JSON.stringify({
      schemaVersion: 1,
      versionId,
      noteId,
      inputSha256: await sha256Hex(encoder.encode(inputJson)),
      revision: 4,
      files: sourceFiles,
    })
    const material: NoteMaterialVersion = {
      inputJson,
      manifestJson,
      upload: {
        ...asMaterialVersion(await buildMaterialBundle({
          versionId, noteId, baseVersionId: null, revision: 0, title: 'fixture',
          noteCreatedAtMillis: 0, createdAtMillis: 0,
          blocks: [{ id: '77777777-7777-4777-8777-777777777777', kind: 'markdown', text: 'fixture' }],
        })).upload,
        baseVersionId: versionId,
        files: sourceFiles.map((file, index) => ({
          index,
          ...file,
          partCount: 1,
          uploadedParts: [0],
        })),
      },
    }

    const parsed = parseMaterialVersion(material)
    expect(parsed.blocks[0]).toMatchObject({ source: { vendorBlock: { keep: true } } })
    const blocks = await hydrateParsedPhotos(parsed, material, async (_sourceVersionId, index) => {
      const path = sourceFiles[index]?.path
      if (path === `assets/${assetId}.png`) return photoBytes
      if (path === `assets/${inkId}-${inkHash}.png`) return inkBytes
      throw new Error(`unexpected block attachment ${path}`)
    })
    const next = await buildMaterialBundle({
      versionId: '88888888-8888-4888-8888-888888888888',
      noteId,
      baseVersionId: versionId,
      revision: 5,
      title: '续写后的笔记',
      noteCreatedAtMillis: 10,
      createdAtMillis: 30,
      blocks: [...blocks, { id: '99999999-9999-4999-8999-999999999999', kind: 'markdown', text: '新增内容' }],
      sourceInputJson: inputJson,
      preservedRecordings: parsed.recordingEntries,
      preservedFiles: parsed.manifestFiles,
      preserveSourceFiles: true,
    })
    const nextInput = JSON.parse(next.inputJson)
    const nextManifest = JSON.parse(next.manifestJson)
    expect(nextInput.vendorEnvelope).toEqual({ keep: true })
    expect(nextInput.note.vendorNote).toEqual({ keep: true })
    expect(nextInput.recordings).toEqual([recording])
    expect(next.recordedAudio).toBe(1)
    expect(nextInput.note.blocks.slice(0, 3)).toEqual([markdown, photo, inkBlock])
    expect(nextManifest.files.slice(2)).toEqual(sourceFiles.slice(2))
    expect(next.files.slice(2).map(({ path, kind, sha256, sizeBytes, blockId, recordingId: owner, segment, chunkIndex, samples }) => ({
      path, kind, sha256, sizeBytes, blockId, recordingId: owner, segment, chunkIndex, samples,
    }))).toEqual(sourceFiles.slice(2))
    expect(next.files.slice(2).every((file) => file.preserved)).toBe(true)
  })

  it('fails closed when the fixed manifest identifies a different note version', async () => {
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 3,
      title: '来源核对',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [{ id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '正文' }],
    })
    const material = asMaterialVersion(bundle)
    const manifest = JSON.parse(material.manifestJson) as { versionId: string }
    manifest.versionId = '99999999-9999-4999-8999-999999999999'
    material.manifestJson = JSON.stringify(manifest)

    expect(() => parseMaterialVersion(material)).toThrow('固定材料清单与原笔记身份或修订号不一致')
  })

  it('preserves an existing vector ink block and its preview bytes when creating a new version', async () => {
    const ink = {
      width: 120,
      height: 160,
      strokeIds: [],
      strokeStyles: [],
      strokes: [],
    }
    const inkJson = JSON.stringify(ink)
    const inkHash = await sha256Hex(encoder.encode(inkJson))
    const blockId = '66666666-6666-4666-8666-666666666666'
    const preview = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 9, 8, 7])
    const previewHash = await sha256Hex(preview)
    const note = {
      schemaVersion: 1,
      id: noteId,
      revision: 2,
      title: '手写保持',
      createdAtMillis: 10,
      blocks: [{ id: blockId, kind: 'ink', ink }],
    }
    const inputJson = JSON.stringify({
      schemaVersion: 1,
      createdAtMillis: 20,
      id: versionId,
      note,
      recordings: [],
    })
    const noteBytes = encoder.encode(JSON.stringify(note))
    const document = `![手写卡片](assets/${blockId}-${inkHash}.png)\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->`
    const manifestJson = JSON.stringify({
      schemaVersion: 1,
      versionId,
      noteId,
      inputSha256: await sha256Hex(encoder.encode(inputJson)),
      revision: 2,
      files: [
        { path: 'note.json', kind: 'Document', sha256: await sha256Hex(noteBytes), sizeBytes: noteBytes.length },
        { path: 'document.md', kind: 'Markdown', sha256: await sha256Hex(encoder.encode(document)), sizeBytes: encoder.encode(document).length },
        { path: `assets/${blockId}-${inkHash}.png`, kind: 'InkPreview', sha256: previewHash, sizeBytes: preview.length, blockId },
      ],
    })
    const material: NoteMaterialVersion = {
      inputJson,
      manifestJson,
      upload: {
        ...asMaterialVersion(await buildMaterialBundle({
          versionId, noteId, baseVersionId: null, revision: 0, title: 'fixture',
          noteCreatedAtMillis: 0, createdAtMillis: 0,
          blocks: [{ id: '77777777-7777-4777-8777-777777777777', kind: 'markdown', text: '' }],
        })).upload,
        files: [
          { index: 0, path: 'note.json', kind: 'Document', sha256: 'a', sizeBytes: 1, partCount: 1, uploadedParts: [0] },
          { index: 1, path: 'document.md', kind: 'Markdown', sha256: 'b', sizeBytes: 1, partCount: 1, uploadedParts: [0] },
          { index: 2, path: `assets/${blockId}-${inkHash}.png`, kind: 'InkPreview', sha256: previewHash, sizeBytes: preview.length, partCount: 1, uploadedParts: [0] },
        ],
      },
    }

    const parsed = parseMaterialVersion(material)
    const blocks = await hydrateParsedPhotos(parsed, material, async () => preview) as MaterialDraftBlock[]
    expect(blocks).toContainEqual(expect.objectContaining({
      kind: 'ink',
      id: blockId,
      sha256: inkHash,
      bytes: preview,
    }))
    const next = await buildMaterialBundle({
      versionId: '88888888-8888-4888-8888-888888888888',
      noteId,
      baseVersionId: versionId,
      revision: 3,
      title: '手写保持',
      noteCreatedAtMillis: 10,
      createdAtMillis: 30,
      blocks,
    })
    expect(next.files).toContainEqual(expect.objectContaining({
      path: `assets/${blockId}-${inkHash}.png`,
      kind: 'InkPreview',
      sha256: previewHash,
    }))
    expect(JSON.parse(next.inputJson).note.blocks[0].ink).toEqual(ink)
  })

  it('preserves legacy source ink and its original preview path when continuing the Android mixed-material golden', async () => {
    const fixtureDirectory = path.resolve(process.cwd(), '../../tests/Pim.UnitTests/Fixtures/notes/mixed-material-v1')
    const inputJson = new TextDecoder().decode(new Uint8Array(readFileSync(path.join(fixtureDirectory, 'input.json'))))
    const manifestJson = new TextDecoder().decode(new Uint8Array(readFileSync(path.join(fixtureDirectory, 'manifest.json'))))
    const input = JSON.parse(inputJson) as { id: string; note: { id: string; title: string; revision: number; createdAtMillis: number; blocks: Array<Record<string, unknown>> }; recordings: unknown[] }
    const manifest = JSON.parse(manifestJson) as { files: Array<{ path: string; kind: string; sha256: string; sizeBytes: number; blockId?: string; recordingId?: string; segment?: number; chunkIndex?: number; samples?: number }>; revision: number; versionId: string; noteId: string }
    const material: NoteMaterialVersion = {
      inputJson,
      manifestJson,
      upload: {
        ...asMaterialVersion(await buildMaterialBundle({ versionId, noteId, baseVersionId: null, revision: 0, title: 'fixture', noteCreatedAtMillis: 1, createdAtMillis: 2, blocks: [{ id: 'fixture', kind: 'markdown', text: 'fixture' }] })).upload,
        versionId: manifest.versionId,
        noteId: manifest.noteId,
        files: manifest.files.map((file, index) => ({ index, path: file.path, kind: file.kind, sha256: file.sha256, sizeBytes: file.sizeBytes, ...(file.blockId ? { blockId: file.blockId } : {}), ...(file.recordingId ? { recordingId: file.recordingId } : {}), ...(file.segment ? { segment: file.segment } : {}), ...(file.chunkIndex ? { chunkIndex: file.chunkIndex } : {}), ...(file.samples ? { samples: file.samples } : {}), partCount: 1, uploadedParts: [0] })),
      },
    }
    const parsed = parseMaterialVersion(material)
    const blocks = await hydrateParsedPhotos(parsed, material, async (_versionId, index) => {
      const file = manifest.files[index]!
      return new Uint8Array(readFileSync(path.join(fixtureDirectory, file.path)))
    })
    const next = await buildMaterialBundle({
      versionId: '99999999-9999-4999-8999-999999999999', noteId: input.note.id, baseVersionId: input.id,
      revision: input.note.revision + 1, title: 'Canonical mixed materials edited', noteCreatedAtMillis: input.note.createdAtMillis,
      createdAtMillis: 1735689603000, blocks: blocks.map((block) => block.id === '33333333-3333-4333-8333-333333333333' && block.kind === 'markdown' ? { ...block, text: 'edited\n' } : block),
      sourceInputJson: inputJson, preservedRecordings: parsed.recordingEntries, preservedFiles: parsed.manifestFiles, preserveSourceFiles: true,
    })
    const nextNote = extractJsonValue(next.inputJson, ['note'])
    const nextNoteValue = JSON.parse(nextNote) as {
      revision: number
      blocks: Array<{ id: string; kind: string; ink?: Record<string, unknown> }>
    }
    const inkBlock = nextNoteValue.blocks.find((block) => block.kind === 'ink')!
    expect(nextNoteValue.revision).toBe(8)
    const sourceInkJson = extractJsonValue(inputJson, ['note', 'blocks', 2, 'ink'])
    const nextInkIndex = nextNoteValue.blocks.findIndex((block) => block.kind === 'ink')
    expect(extractJsonValue(nextNote, ['blocks', nextInkIndex, 'ink'])).toBe(sourceInkJson)
    expect(inkBlock.ink).toEqual(JSON.parse(sourceInkJson))
    expect(next.inputJson).toContain('320.0')
    expect(next.inputJson).toContain('12.0')
    expect(next.inputJson).toContain(new TextDecoder().decode(new Uint8Array(readFileSync(path.join(fixtureDirectory, 'recordings/77777777-7777-4777-8777-777777777777/manifest.json')))))
    const oldPreview = manifest.files.find((file) => file.kind === 'InkPreview')!
    expect(next.files.filter((file) => file.kind === 'InkPreview')).toEqual([expect.objectContaining({
      path: oldPreview.path,
      kind: 'InkPreview',
      blockId: inkBlock.id,
      sha256: oldPreview.sha256,
      sizeBytes: oldPreview.sizeBytes,
    })])
    const documentFile = next.files.find((file) => file.path === 'document.md')!
    expect(new TextDecoder().decode(documentFile.bytes)).toContain(oldPreview.path)
    expect(JSON.parse(next.manifestJson).files).toContainEqual(expect.objectContaining({
      path: oldPreview.path,
      kind: 'InkPreview',
      blockId: inkBlock.id,
      sha256: oldPreview.sha256,
      sizeBytes: oldPreview.sizeBytes,
    }))
    for (const sourceFile of manifest.files.filter((file) =>
      file.path !== 'note.json' && file.path !== 'document.md' && file.kind !== 'InkPreview')) {
      expect(next.files).toContainEqual(expect.objectContaining({
        path: sourceFile.path,
        kind: sourceFile.kind,
        sha256: sourceFile.sha256,
        sizeBytes: sourceFile.sizeBytes,
      }))
    }

    const ink = parsed.blocks.find((block) => block.kind === 'ink')!
    const badPath = { ...parsed, blocks: parsed.blocks.map((block) => block === ink ? { ...block, path: `${block.path}.bad` } : block) }
    const recoveredBadPath = await hydrateParsedPhotos(
      badPath,
      material,
      async (_versionId, index) => new Uint8Array(readFileSync(path.join(fixtureDirectory, manifest.files[index]!.path))),
      async () => new Uint8Array([0x89, 0x50, 0x4e, 0x47, 8]),
    )
    expect(recoveredBadPath.find((block) => block.kind === 'ink')).toMatchObject({
      kind: 'ink',
      recoveryStage: 'original',
      recoveryReadOnly: true,
      recoveryError: expect.stringContaining('路径不一致'),
    })

    const recoveredBadPreview = await hydrateParsedPhotos(
      parsed,
      material,
      async (_versionId, index) => {
        const bytes = new Uint8Array(readFileSync(path.join(fixtureDirectory, manifest.files[index]!.path)))
        if (manifest.files[index]!.kind === 'InkPreview') bytes[0] ^= 1
        return bytes
      },
      async () => new Uint8Array([0x89, 0x50, 0x4e, 0x47, 9]),
    )
    expect(recoveredBadPreview.find((block) => block.kind === 'ink')).toMatchObject({
      kind: 'ink',
      previewNeedsSync: true,
      recoveryReadOnly: false,
      bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 9]),
    })
  })

  it('treats uppercase colors and stroke IDs as unchanged source and keeps the original preview path', async () => {
    const blockId = '66666666-6666-4666-8666-666666666666'
    const sourceInkJson = `{"width":320.0,"height":240.0,"rootExtension":{"keep":true},"strokeIds":["${inkStrokeId.toUpperCase()}"],"strokeStyles":[{"color":"#B8373C","width":2.5,"styleExtension":"keep"}],"strokes":[{"color":"#B8373C","width":2.5,"points":[{"x":12.0,"y":18.0,"pressure":1.0,"pointExtension":"keep"}],"strokeExtension":"keep"}]}`
    const sourceHash = await sha256Hex(encoder.encode(sourceInkJson))
    const preview = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 6])
    const previewHash = await sha256Hex(preview)
    const previewPath = `assets/${blockId}-${sourceHash}.png`
    const sourceNoteJson = `{"schemaVersion":1,"id":"${noteId}","revision":1,"title":"Uppercase","createdAtMillis":1,"blocks":[{"id":"${blockId}","kind":"ink","ink":${sourceInkJson}}]}`
    const sourceInputJson = `{"schemaVersion":1,"id":"${versionId}","createdAtMillis":2,"note":${sourceNoteJson},"recordings":[]}`

    const next = await buildMaterialBundle({
      versionId: '99999999-9999-4999-8999-999999999999',
      noteId,
      baseVersionId: versionId,
      revision: 2,
      title: 'Uppercase renamed',
      noteCreatedAtMillis: 1,
      createdAtMillis: 3,
      blocks: [{
        id: blockId,
        kind: 'ink',
        ink: JSON.parse(sourceInkJson) as Record<string, unknown>,
        sha256: sourceHash,
        fileIndex: 2,
        bytes: preview,
      }],
      sourceInputJson,
      preservedFiles: [{
        path: previewPath,
        kind: 'InkPreview',
        sha256: previewHash,
        sizeBytes: preview.length,
        blockId,
      }],
      preserveSourceFiles: true,
    })

    expect(extractJsonValue(next.inputJson, ['note', 'blocks', 0, 'ink'])).toBe(sourceInkJson)
    expect(next.files).toContainEqual(expect.objectContaining({
      path: previewPath,
      kind: 'InkPreview',
      sha256: previewHash,
      sizeBytes: preview.length,
      blockId,
    }))
    expect(next.files.filter((file) => file.kind === 'InkPreview')).toHaveLength(1)
  })
})
