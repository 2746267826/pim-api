// @vitest-environment node
import { describe, expect, it } from 'vitest'
import { Zip, ZipDeflate, unzipSync, zipSync } from 'fflate'
import { buildMaterialBundle, isExistingInkBlock, jsonValuesEqual, sha256Hex, type MaterialBundle } from './material-model'
import {
  assertAndroidNotePackageSize,
  exportAndroidNotePackage,
  importAndroidNotePackage,
  MAX_ANDROID_NOTE_PACKAGE_BYTES,
} from './material-package'

const noteId = '11111111-1111-4111-8111-111111111111'
const versionId = '22222222-2222-4222-8222-222222222222'
const markdownId = '33333333-3333-4333-8333-333333333333'
const photoBlockId = '44444444-4444-4444-8444-444444444444'
const assetId = '55555555-5555-4555-8555-555555555555'
const originalAssetId = '88888888-8888-4888-8888-888888888888'
const inkId = '66666666-6666-4666-8666-666666666666'
const inkStrokeId = '77777777-7777-4777-8777-777777777777'

async function mixedArchive() {
  const bundle = await buildMaterialBundle({
    versionId,
    noteId,
    baseVersionId: null,
    revision: 2,
    title: '跨端混合笔记',
    noteCreatedAtMillis: 10,
    createdAtMillis: 20,
    blocks: [
      { id: markdownId, kind: 'markdown', text: '图像在中间' },
      {
        id: photoBlockId,
        kind: 'photo',
        assetId,
        mimeType: 'image/webp',
        bytes: new Uint8Array([0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50, 7]),
      },
      { id: inkId, kind: 'ink', ink: {
        width: 320,
        height: 240,
        rootExtension: { keep: true },
        strokeIds: [inkStrokeId],
        strokeStyles: [{ color: '#263b85', width: 2.5, styleExtension: { keep: true } }],
        strokes: [{
          color: '#263b85',
          width: 2.5,
          strokeExtension: 'keep-stroke',
          points: [{
            x: 12,
            y: 20,
            pressure: 0.4,
            pointExtension: 'keep-point',
          }, { x: 90, y: 110, pressure: 0.9 }],
        }],
      }, bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 9]) },
      { id: '77777777-7777-4777-8777-777777777777', kind: 'markdown', text: '图像之后' },
    ],
  })
  return { bundle, archive: await exportAndroidNotePackage(bundle) }
}

function streamingZip(files: Array<{ path: string; bytes: Uint8Array }>) {
  const chunks: Uint8Array[] = []
  let failure: Error | null = null
  const zip = new Zip((error, chunk) => {
    if (error) failure = error
    else if (chunk) chunks.push(chunk)
  })
  for (const file of files) {
    const entry = new ZipDeflate(file.path, { level: 6 })
    zip.add(entry)
    entry.push(file.bytes, true)
  }
  zip.end()
  if (failure) throw failure
  const length = chunks.reduce((sum, chunk) => sum + chunk.length, 0)
  const result = new Uint8Array(length)
  let offset = 0
  for (const chunk of chunks) {
    result.set(chunk, offset)
    offset += chunk.length
  }
  return result
}

async function inkArchive(inkJson: string, blockId = inkId) {
  const inkSha = await sha256Hex(new TextEncoder().encode(inkJson))
  const path = `assets/${blockId}-${inkSha}.png`
  const noteJson = `{"schemaVersion":1,"id":"${noteId}","revision":0,"title":"D04","createdAtMillis":1,"blocks":[{"id":"${blockId}","kind":"ink","ink":${inkJson}}]}`
  const document = `![手写卡片](${path})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->`
  return zipSync({
    'note.json': new TextEncoder().encode(noteJson),
    'document.md': new TextEncoder().encode(document),
    [path]: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 5]),
  }, { level: 0, mtime: new Date('1980-01-01T00:00:00Z') })
}

function underdeclareEntrySize(archive: Uint8Array, path: string, declaredSize: number) {
  const view = new DataView(archive.buffer, archive.byteOffset, archive.byteLength)
  const end = archive.length - 22
  const directoryOffset = view.getUint32(end + 16, true)
  const entryCount = view.getUint16(end + 10, true)
  let cursor = directoryOffset
  for (let index = 0; index < entryCount; index++) {
    const nameLength = view.getUint16(cursor + 28, true)
    const extraLength = view.getUint16(cursor + 30, true)
    const commentLength = view.getUint16(cursor + 32, true)
    const name = new TextDecoder().decode(archive.subarray(cursor + 46, cursor + 46 + nameLength))
    if (name === path) {
      const localStart = view.getUint32(cursor + 42, true)
      view.setUint32(cursor + 24, declaredSize, true)
      view.setUint32(localStart + 22, declaredSize, true)
      return
    }
    cursor += 46 + nameLength + extraLength + commentLength
  }
  throw new Error(`ZIP entry not found: ${path}`)
}

describe('Android schema-v1 note package', () => {
  it('compares canonical ink by JSON value instead of property order', () => {
    expect(jsonValuesEqual(
      { width: 320, strokeStyles: [{ color: '#263b85', width: 2.5 }] },
      { strokeStyles: [{ width: 2.5, color: '#263b85' }], width: 320 },
    )).toBe(true)
    expect(jsonValuesEqual({ width: 320 }, { width: 321 })).toBe(false)
  })

  it('round-trips ordered Markdown, WebP bytes, editable ink, and PNG preview', async () => {
    const { bundle, archive } = await mixedArchive()
    const imported = await importAndroidNotePackage(archive)

    expect(imported.title).toBe('跨端混合笔记')
    expect(imported.blocks.map((block) => block.kind)).toEqual(['markdown', 'photo', 'ink', 'markdown'])
    expect(imported.blocks[1]).toMatchObject({ kind: 'photo', assetId, mimeType: 'image/webp' })
    expect(imported.blocks[1]?.kind === 'photo' && imported.blocks[1].bytes).toEqual(bundle.files.find((file) => file.kind === 'Photo')?.bytes)
    expect(imported.blocks[2]).toMatchObject({
      kind: 'ink',
      ink: {
        width: 320,
        height: 240,
        rootExtension: { keep: true },
        strokeIds: [inkStrokeId],
        strokeStyles: [{ color: '#263b85', width: 2.5, styleExtension: { keep: true } }],
        strokes: [{
          color: '#263b85',
          width: 2.5,
          strokeExtension: 'keep-stroke',
          points: [{
            x: 12,
            y: 20,
            pressure: 0.4,
            pointExtension: 'keep-point',
          }, { x: 90, y: 110, pressure: 0.9 }],
        }],
      },
    })
    expect(imported.blocks[2]?.kind === 'ink' && imported.blocks[2].bytes).toEqual(bundle.files.find((file) => file.kind === 'InkPreview')?.bytes)
  })

  it('round-trips a materialOnly photo without adding a document.md image link', async () => {
    const photoBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 7])
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 3,
      title: '材料照片',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [
        { id: markdownId, kind: 'markdown', text: '只有正文' },
        {
          id: photoBlockId,
          kind: 'photo',
          assetId,
          mimeType: 'image/png',
          bytes: photoBytes,
          placement: 'materialOnly',
        },
      ],
    })
    const archive = await exportAndroidNotePackage(bundle)
    const unzipped = unzipSync(archive)
    expect(new TextDecoder().decode(unzipped['document.md'])).toBe('只有正文')

    const imported = await importAndroidNotePackage(archive)
    expect(imported.blocks[1]).toMatchObject({
      kind: 'photo',
      id: photoBlockId,
      assetId,
      placement: 'materialOnly',
    })
    expect(imported.blocks[1]?.kind === 'photo' && imported.blocks[1].bytes).toEqual(photoBytes)
  })

  it('round-trips a derived photo together with its original image bytes', async () => {
    const displayBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 7])
    const originalBytes = new Uint8Array([0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50, 9])
    const bundle = await buildMaterialBundle({
      versionId,
      noteId,
      baseVersionId: null,
      revision: 4,
      title: '保留照片原图',
      noteCreatedAtMillis: 10,
      createdAtMillis: 20,
      blocks: [
        { id: markdownId, kind: 'markdown', text: '裁剪后的正文照片' },
        {
          id: photoBlockId,
          kind: 'photo',
          assetId,
          mimeType: 'image/png',
          bytes: displayBytes,
          displayWidth: 120,
          originalAssetId,
          originalMimeType: 'image/webp',
          originalBytes,
        },
      ],
    })
    const archive = await exportAndroidNotePackage(bundle)
    const entries = unzipSync(archive)
    const originalPath = `originals/${originalAssetId}.webp`
    expect(entries[originalPath]).toEqual(originalBytes)

    const imported = await importAndroidNotePackage(archive)
    expect(imported.blocks[1]).toMatchObject({
      kind: 'photo',
      id: photoBlockId,
      assetId,
      displayWidth: 120,
      originalAssetId,
      originalMimeType: 'image/webp',
    })
    expect(imported.blocks[1]?.kind === 'photo' && imported.blocks[1].bytes).toEqual(displayBytes)
    expect(imported.blocks[1]?.kind === 'photo' && imported.blocks[1].originalBytes).toEqual(originalBytes)
  })

  it('round-trips an ink block whose preview is unavailable without inventing a PNG', async () => {
    const ink = { width: 320.0, height: 240.0, strokes: [] }
    const note = {
      schemaVersion: 1,
      id: noteId,
      revision: 1,
      title: '缺失手写预览',
      createdAtMillis: 1,
      blocks: [{ id: inkId, kind: 'ink', ink, previewUnavailable: true }],
    }
    const noteJson = JSON.stringify(note)
    const archive = zipSync({
      'note.json': new TextEncoder().encode(noteJson),
      'document.md': new TextEncoder().encode('手写卡片预览暂不可用（可编辑原稿保存在 note.json 中）'),
    }, { level: 0, mtime: new Date('1980-01-01T00:00:00Z') })

    const imported = await importAndroidNotePackage(archive)
    const importedBlock = imported.blocks[0]
    expect(importedBlock).toMatchObject({
      kind: 'ink',
      fileIndex: -1,
      recoveryStage: 'preview',
      recoveryReadOnly: false,
      source: { previewUnavailable: true },
    })
    if (!importedBlock || !isExistingInkBlock(importedBlock)) {
      throw new Error('预期导入缺少预览的手写块仍保留原稿身份')
    }
    expect(importedBlock.bytes).toEqual(new Uint8Array())
    expect(importedBlock.rawInkJson).toBe(JSON.stringify(ink))

    const rebuilt = await buildMaterialBundle({
      versionId: '99999999-9999-4999-8999-999999999999',
      noteId,
      baseVersionId: null,
      revision: 2,
      title: imported.title,
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: imported.blocks,
    })
    expect(rebuilt.files.filter((file) => file.kind === 'InkPreview')).toHaveLength(0)
    expect(JSON.parse(rebuilt.inputJson).note.blocks[0]).toMatchObject({
      ink,
      previewUnavailable: true,
    })
    await expect(exportAndroidNotePackage(rebuilt)).resolves.toBeInstanceOf(Uint8Array)
  })

  it('keeps the ink hash aligned when Android formats the raw ink JSON', async () => {
    const inkJson = `{
      \"width\": 320.0,
      \"height\": 240.0,
      \"strokes\": []
    }`
    const noteJson = '{"schemaVersion":1,"id":"' + noteId + '","revision":0,"title":"D04","createdAtMillis":1,"blocks":[{"id":"' + inkId + '","kind":"ink","ink":' + inkJson + ',"previewUnavailable":true}]}'
    const archive = zipSync({
      'note.json': new TextEncoder().encode(noteJson),
      'document.md': new TextEncoder().encode('手写卡片预览暂不可用（可编辑原稿保存在 note.json 中）'),
    }, { level: 0, mtime: new Date('1980-01-01T00:00:00Z') })
    const imported = await importAndroidNotePackage(archive)
    const block = imported.blocks[0]

    expect(block?.kind).toBe('ink')
    if (!block || !isExistingInkBlock(block)) {
      throw new Error('预期原稿向量以 ExistingInkBlock 返回')
    }
    expect(block.rawInkJson).toBe('{\"width\":320.0,\"height\":240.0,\"strokes\":[]}')
    const rebuilt = await buildMaterialBundle({
      versionId: '99999999-9999-4999-8999-999999999999',
      noteId,
      baseVersionId: null,
      revision: 2,
      title: imported.title,
      noteCreatedAtMillis: 1,
      createdAtMillis: 2,
      blocks: imported.blocks,
    })

    await expect(exportAndroidNotePackage(rebuilt)).resolves.toBeInstanceOf(Uint8Array)
  })

  it('round-trips an exported package through unzip, note.json decode, rezip, and import', async () => {
    const { archive } = await mixedArchive()
    const unzipped = unzipSync(archive)
    const note = JSON.parse(new TextDecoder().decode(unzipped['note.json'])) as {
      blocks: Array<{ kind: string; ink?: { strokeStyles?: unknown[]; strokes?: unknown[] } }>
    }
    const encodedInk = note.blocks.find((block) => block.kind === 'ink')?.ink
    expect(encodedInk?.strokeStyles).toEqual([
      { color: '#263b85', width: 2.5, styleExtension: { keep: true } },
    ])
    expect(encodedInk?.strokes).toHaveLength(1)

    const rezipped = zipSync(unzipped, { level: 0, mtime: new Date('1980-01-01T00:00:00Z') })
    const imported = await importAndroidNotePackage(rezipped)

    expect(imported.title).toBe('跨端混合笔记')
    expect(imported.blocks.map((block) => block.kind)).toEqual(['markdown', 'photo', 'ink', 'markdown'])
    expect(imported.blocks[2]).toMatchObject({
      kind: 'ink',
      ink: {
        strokeIds: [inkStrokeId],
        strokeStyles: [{ color: '#263b85', width: 2.5, styleExtension: { keep: true } }],
      },
    })
  })

  it('reads streaming DEFLATE entries with data descriptors like Android ZipOutputStream', async () => {
    const { bundle } = await mixedArchive()
    const archive = streamingZip(bundle.files)
    const flags = new DataView(archive.buffer, archive.byteOffset, archive.byteLength).getUint16(6, true)
    expect(flags & 8).toBe(8)
    const imported = await importAndroidNotePackage(archive)
    expect(imported.blocks.map((block) => block.kind)).toEqual(['markdown', 'photo', 'ink', 'markdown'])
  })

  it('rejects DEFLATE output beyond the declared entry size before retaining it', async () => {
    const expanded = new TextEncoder().encode('A'.repeat(4 * 1024 * 1024))
    const archive = zipSync({
      'note.json': new TextEncoder().encode('{}'),
      'document.md': expanded,
    }, { level: 6, mtime: new Date('1980-01-01T00:00:00Z') })
    underdeclareEntrySize(archive, 'document.md', 1_024)

    await expect(importAndroidNotePackage(archive)).rejects.toThrow('实际解压字节超过目录声明')
  })


  it('imports Kotlin-style float JSON without rewriting its content-addressed ink path', async () => {
    const noteId = '88888888-8888-4888-8888-888888888888'
    const blockId = '99999999-9999-4999-8999-999999999999'
    const inkJson = '{"width":320.0,"height":240.0,"strokes":[{"points":[{"x":12.0,"y":20.0,"pressure":0.4}],"width":2.5}]}'
    const inkSha = await sha256Hex(new TextEncoder().encode(inkJson))
    const path = `assets/${blockId}-${inkSha}.png`
    const noteJson = `{"schemaVersion":1,"id":"${noteId}","revision":0,"title":"Kotlin floats","createdAtMillis":1,"blocks":[{"id":"${blockId}","kind":"ink","ink":${inkJson}}]}`
    const document = `![手写卡片](${path})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->`
    const archive = zipSync({
      'note.json': new TextEncoder().encode(noteJson),
      'document.md': new TextEncoder().encode(document),
      [path]: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 4]),
    }, { level: 0, mtime: new Date('1980-01-01T00:00:00Z') })

    const imported = await importAndroidNotePackage(archive)
    expect(imported.blocks[0]).toMatchObject({
      kind: 'ink',
      ink: {
        width: 320,
        height: 240,
        strokeStyles: [{ color: '#263b85', width: 2.5 }],
        strokes: [{
          color: '#263b85',
          width: 2.5,
          points: [{ x: 12, y: 20, pressure: 0.4 }],
        }],
      },
    })
    const importedInk = imported.blocks[0]?.kind === 'ink' ? imported.blocks[0].ink : undefined
    expect(importedInk?.strokeIds).toEqual([expect.stringMatching(
      /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/,
    )])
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
      name: 'misaligned strokeStyles',
      ink: {
        width: 320,
        height: 240,
        strokeStyles: [{ color: '#263b85', width: 2.5 }],
        strokes: [{ points: [{ x: 1, y: 1 }] }, { points: [{ x: 2, y: 2 }] }],
      },
      message: '数量必须与笔画一致',
    },
    {
      name: 'invalid color',
      ink: {
        width: 320,
        height: 240,
        strokes: [{ color: 'navy', points: [{ x: 1, y: 1 }] }],
      },
      message: '笔迹颜色无效',
    },
    {
      name: 'inline and style conflict',
      ink: {
        width: 320,
        height: 240,
        strokeStyles: [{ color: '#263b85', width: 2.5 }],
        strokes: [{ color: '#b8373c', width: 2.5, points: [{ x: 1, y: 1 }] }],
      },
      message: '笔迹颜色与样式数组不一致',
    },
    {
      name: 'empty points',
      ink: {
        width: 320,
        height: 240,
        strokes: [{ points: [] }],
      },
      message: '笔画必须包含坐标点',
    },
    {
      name: 'pressure outside range',
      ink: {
        width: 320,
        height: 240,
        strokes: [{ points: [{ x: 1, y: 1, pressure: 1.1 }] }],
      },
      message: '笔迹坐标或压力超出 schema-v1 范围',
    },
  ])('rejects imported ink with $name', async ({ ink, message }) => {
    const archive = await inkArchive(JSON.stringify(ink))
    await expect(importAndroidNotePackage(archive)).rejects.toThrow(message)
  })

  it('exports valid uppercase colors and stroke IDs without rejecting their raw source', async () => {
    const encoder = new TextEncoder()
    const uppercaseStrokeId = inkStrokeId.toUpperCase()
    const inkJson = `{"width":320.0,"height":240.0,"rootExtension":{"keep":true},"strokeIds":["${uppercaseStrokeId}"],"strokeStyles":[{"color":"#B8373C","width":2.5,"styleExtension":"keep"}],"strokes":[{"color":"#B8373C","width":2.5,"points":[{"x":12.0,"y":20.0,"pressure":0.4,"pointExtension":"keep"}],"strokeExtension":"keep"}]}`
    const inkHash = await sha256Hex(encoder.encode(inkJson))
    const inkPath = `assets/${inkId}-${inkHash}.png`
    const previewBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 5])
    const noteJson = `{"schemaVersion":1,"id":"${noteId}","revision":1,"title":"Uppercase D04","createdAtMillis":1,"blocks":[{"id":"${inkId}","kind":"ink","ink":${inkJson}}]}`
    const document = `![手写卡片](${inkPath})\n<!-- 可编辑笔迹、身份和尺寸保存在同包 note.json 中 -->`
    const noteBytes = encoder.encode(noteJson)
    const documentBytes = encoder.encode(document)
    const previewHash = await sha256Hex(previewBytes)
    const bundle: MaterialBundle = {
      versionId,
      noteId,
      baseVersionId: null,
      revision: 1,
      inputJson: `{"schemaVersion":1,"id":"${versionId}","createdAtMillis":2,"note":${noteJson},"recordings":[]}`,
      manifestJson: '{}',
      recordedAudio: 0,
      files: [
        { path: 'note.json', kind: 'Document', bytes: noteBytes, sha256: await sha256Hex(noteBytes), sizeBytes: noteBytes.length },
        { path: 'document.md', kind: 'Markdown', bytes: documentBytes, sha256: await sha256Hex(documentBytes), sizeBytes: documentBytes.length },
        { path: inkPath, kind: 'InkPreview', bytes: previewBytes, sha256: previewHash, sizeBytes: previewBytes.length, blockId: inkId },
      ],
    }

    const archive = await exportAndroidNotePackage(bundle)
    const unzipped = unzipSync(archive)
    const exportedNote = new TextDecoder().decode(unzipped['note.json'])
    expect(exportedNote).toContain(`"strokeIds":["${uppercaseStrokeId}"]`)
    expect(exportedNote).toContain('"color":"#B8373C"')

    const imported = await importAndroidNotePackage(archive)
    expect(imported.blocks[0]).toMatchObject({
      kind: 'ink',
      ink: {
        rootExtension: { keep: true },
        strokeIds: [inkStrokeId],
        strokeStyles: [{ color: '#b8373c', width: 2.5, styleExtension: 'keep' }],
        strokes: [{
          color: '#b8373c',
          width: 2.5,
          strokeExtension: 'keep',
          points: [{ x: 12, y: 20, pressure: 0.4, pointExtension: 'keep' }],
        }],
      },
    })
    const rebuilt = await buildMaterialBundle({
      versionId: '99999999-9999-4999-8999-999999999999',
      noteId,
      baseVersionId: null,
      revision: 2,
      title: imported.title,
      noteCreatedAtMillis: 1,
      createdAtMillis: 3,
      blocks: imported.blocks,
    })
    await expect(exportAndroidNotePackage(rebuilt)).resolves.toBeInstanceOf(Uint8Array)
  })

  it('rejects exporting a note whose ink fails strict D04 validation', async () => {
    const { bundle } = await mixedArchive()
    const files = bundle.files.map((file) => ({ ...file }))
    const noteFile = files.find((file) => file.path === 'note.json')!
    const note = JSON.parse(new TextDecoder().decode(noteFile.bytes)) as {
      blocks: Array<{ kind: string; ink?: { strokeStyles?: unknown[] } }>
    }
    note.blocks.find((block) => block.kind === 'ink')!.ink!.strokeStyles = [{
      color: '#263b85',
      width: 2.5,
    }, {
      color: '#b8373c',
      width: 2.5,
    }]
    noteFile.bytes = new TextEncoder().encode(JSON.stringify(note))
    noteFile.sha256 = await sha256Hex(noteFile.bytes)
    noteFile.sizeBytes = noteFile.bytes.length

    await expect(exportAndroidNotePackage({ ...bundle, files }))
      .rejects.toThrow('数量必须与笔画一致')
  })

  it('rejects ZIP entry paths that can escape the package root', async () => {
    const archive = zipSync({ '../note.json': new TextEncoder().encode('{}') })
    await expect(importAndroidNotePackage(archive)).rejects.toThrow('路径无效')
  })

  it('rejects binary corruption before exposing imported blocks', async () => {
    const { archive } = await mixedArchive()
    const corrupted = archive.slice()
    const view = new DataView(corrupted.buffer, corrupted.byteOffset, corrupted.byteLength)
    const nameLength = view.getUint16(26, true)
    const extraLength = view.getUint16(28, true)
    corrupted[30 + nameLength + extraLength] ^= 0xff
    await expect(importAndroidNotePackage(corrupted)).rejects.toThrow('CRC 不匹配')
  })

  it('rejects an ink preview whose content-addressed path does not match its vector', async () => {
    const { bundle } = await mixedArchive()
    const files = Object.fromEntries(bundle.files.map((file) => [file.path, file.bytes])) as Record<string, Uint8Array>
    const note = JSON.parse(new TextDecoder().decode(files['note.json'])) as {
      blocks: Array<{ kind: string; ink?: { strokes: Array<{ points: Array<{ x: number }> }> } }>
    }
    const ink = note.blocks.find((block) => block.kind === 'ink')!
    ink.ink!.strokes[0]!.points[0]!.x += 1
    files['note.json'] = new TextEncoder().encode(JSON.stringify(note))
    const archive = zipSync(files, { level: 0, mtime: new Date('1980-01-01T00:00:00Z') })
    await expect(importAndroidNotePackage(archive)).rejects.toThrow('SHA-256 匹配的 PNG 预览')
  })

  it('rejects Windows packages rather than guessing their distinct schema', async () => {
    const archive = zipSync({
      'note.md': new TextEncoder().encode('Windows package'),
      'version.json': new TextEncoder().encode('{}'),
      'bundle-manifest.json': new TextEncoder().encode('{}'),
    })
    await expect(importAndroidNotePackage(archive)).rejects.toThrow('不属于 Android schema-v1')
  })

  it('enforces a finite archive-size budget before allocating file bytes', () => {
    expect(() => assertAndroidNotePackageSize(22)).not.toThrow()
    expect(() => assertAndroidNotePackageSize(MAX_ANDROID_NOTE_PACKAGE_BYTES)).not.toThrow()
    expect(() => assertAndroidNotePackageSize(MAX_ANDROID_NOTE_PACKAGE_BYTES + 1)).toThrow('160 MiB')
    expect(() => assertAndroidNotePackageSize(Number.POSITIVE_INFINITY)).toThrow('160 MiB')
  })
})
