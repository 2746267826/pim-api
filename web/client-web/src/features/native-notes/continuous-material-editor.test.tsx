// @vitest-environment jsdom
import { useRef, useState } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import {
  ContinuousMaterialEditor,
  type ContinuousMaterialEditorHandle,
  projectMaterialMarkdown,
  requiresMarkdownSourcePreservation,
  serializeMaterialBlocks,
} from './continuous-material-editor'
import { isExistingInkBlock, type MaterialDraftBlock } from './material-model'
import { insertTextAtEndOfProseMirrorEditor, installProseMirrorLayoutStubs } from '@/test-utils/prosemirror-layout'
import { configureDiagnosticQueue, diagnosticQueue } from '@/features/diagnostics/queue'

const clipboardDiagnosticScope = 'test|native-note-clipboard'
const clipboardDiagnosticHistoryKey = 'pim.diagnostics.queue.v1.' + encodeURIComponent(clipboardDiagnosticScope) + '.history'
let savedClipboardDescriptor: PropertyDescriptor | undefined

const markdownA = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const photoId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
const markdownB = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'
const inkId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
const audioId = 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee'
const recordingId = 'ffffffff-ffff-4fff-8fff-ffffffffffff'

const blocks: MaterialDraftBlock[] = [
  {
    id: markdownA,
    kind: 'markdown',
    text: '# 第一段\n\n照片之前',
    source: { vendor: { keep: true }, text: '# 第一段\n\n照片之前' },
  },
  {
    id: photoId,
    kind: 'photo',
    assetId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
    mimeType: 'image/png',
    bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1]),
    source: { photoExtension: 'keep' },
  },
  {
    id: markdownB,
    kind: 'markdown',
    text: '照片之后 **继续写**',
    source: { vendor: 'second-block' },
  },
  {
    id: inkId,
    kind: 'ink',
    ink: { width: 320, height: 240, strokes: [] },
    bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 2]),
    source: { inkExtension: { keep: true } },
  },
]

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  diagnosticQueue.detach()
  localStorage.removeItem(clipboardDiagnosticHistoryKey)
  if (savedClipboardDescriptor) Object.defineProperty(navigator, 'clipboard', savedClipboardDescriptor)
  else Reflect.deleteProperty(navigator, 'clipboard')
  savedClipboardDescriptor = undefined
})

beforeEach(() => {
  installProseMirrorLayoutStubs()
  Object.defineProperties(URL, {
    createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
    revokeObjectURL: { configurable: true, value: vi.fn() },
  })
})

function Harness({
  initial = blocks,
  recordings = [],
  onDirty = () => undefined,
  sharedHistoryEnabled = false,
  sharedHistoryCanUndo = false,
  sharedHistoryCanRedo = false,
  onSharedHistoryUndo = () => undefined,
  onSharedHistoryRedo = () => undefined,
  onError = () => undefined,
}: {
  initial?: MaterialDraftBlock[]
  recordings?: unknown[]
  onDirty?: () => void
  sharedHistoryEnabled?: boolean
  sharedHistoryCanUndo?: boolean
  sharedHistoryCanRedo?: boolean
  onSharedHistoryUndo?: () => void
  onSharedHistoryRedo?: () => void
  onError?: (message: string) => void
}) {
  const ref = useRef<ContinuousMaterialEditorHandle>(null)
  const [read, setRead] = useState<MaterialDraftBlock[]>([])
  return <div>
    <ContinuousMaterialEditor
      ref={ref}
      initialBlocks={initial}
      editable
      showVersionDetails
      isSessionActive={() => true}
      onDirty={onDirty}
      onContentStateChange={() => undefined}
      onInkEditorChange={() => undefined}
      onInkPendingChange={() => undefined}
      recordings={recordings}
      onError={onError}
      sharedHistoryEnabled={sharedHistoryEnabled}
      sharedHistoryCanUndo={sharedHistoryCanUndo}
      sharedHistoryCanRedo={sharedHistoryCanRedo}
      onSharedHistoryUndo={onSharedHistoryUndo}
      onSharedHistoryRedo={onSharedHistoryRedo}
    />
    <button type="button" onClick={() => setRead(ref.current?.getBlocks() ?? [])}>读取正文原稿</button>
    <button type="button" onClick={() => ref.current?.markInkPreviewsSynced(ref.current.getBlocks())}>
      确认手写预览已同步
    </button>
    <pre data-testid="read-blocks">{JSON.stringify(read, (_key, value: unknown) =>
      value instanceof Uint8Array ? Array.from(value) : value)}</pre>
  </div>
}

describe('continuous native-note material editor', () => {
  it('routes clean document undo and redo through note-level history', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    const undo = vi.fn()
    const redo = vi.fn()
    render(<Harness
      sharedHistoryEnabled
      sharedHistoryCanUndo
      sharedHistoryCanRedo
      onSharedHistoryUndo={undo}
      onSharedHistoryRedo={redo}
    />)

    await screen.findByLabelText('笔记正文')
    await userEvent.click(screen.getByRole('button', { name: '撤销' }))
    await userEvent.click(screen.getByRole('button', { name: '重做' }))

    expect(undo).toHaveBeenCalledTimes(1)
    expect(redo).toHaveBeenCalledTimes(1)
  })

  it('uses server history after save even when local body and media history remains', async () => {
    const undo = vi.fn()
    const redo = vi.fn()
    const view = render(<Harness onSharedHistoryUndo={undo} onSharedHistoryRedo={redo} />)
    const body = await screen.findByLabelText('笔记正文')

    insertTextAtEndOfProseMirrorEditor(body, '已保存正文修改')
    const photo = new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 6])], 'history.png', { type: 'image/png' })
    await userEvent.upload(screen.getByLabelText('添加照片'), photo)
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(2))
    await userEvent.click(screen.getByRole('button', { name: '撤销' }))
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(1))
    expect(body.textContent).toContain('已保存正文修改')

    view.rerender(<Harness
      sharedHistoryEnabled
      sharedHistoryCanUndo
      sharedHistoryCanRedo
      onSharedHistoryUndo={undo}
      onSharedHistoryRedo={redo}
    />)
    await userEvent.click(screen.getByRole('button', { name: '撤销' }))
    await userEvent.click(screen.getByRole('button', { name: '重做' }))

    expect(undo).toHaveBeenCalledOnce()
    expect(redo).toHaveBeenCalledOnce()
    expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(1)
    expect(body.textContent).toContain('已保存正文修改')
  })
  it.each([
    ['front matter', '---\ntitle: retained\n---\n\n正文'],
    ['raw HTML', '正文<div data-source="kept">HTML</div>'],
    ['Markdown image', '![原图](assets/source.png)'],
    ['reference definition', '[文档]: https://example.invalid/docs'],
    ['footnote', '正文[^source]\n\n[^source]: 注释'],
    ['long leaf', 'x'.repeat(64 * 1024 + 1)],
  ])('routes unsupported %s content to raw Markdown source mode', (_name, markdown) => {
    expect(requiresMarkdownSourcePreservation(markdown)).toBe(true)
  })

  it('preserves and edits unsupported Markdown in the same source-mode body block', async () => {
    const source = '---\ntitle: retained\n---\n\n<div data-source="kept">原始 HTML</div>\n\n[文档]: https://example.invalid/docs'
    const initial: MaterialDraftBlock[] = [{ id: markdownA, kind: 'markdown', text: source }]
    render(<Harness initial={initial} />)

    const sourceBlock = await screen.findByTestId('markdown-source-block')
    expect(sourceBlock.getAttribute('aria-label')).toBe('Markdown 源码保留块')
    expect(sourceBlock.textContent).toBe(source)

    const compatibilityInput = screen.getByLabelText('正文块 1')
    const editedSource = source + '\n追加保留文本'
    fireEvent.change(compatibilityInput, { target: { value: editedSource } })
    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => expect(screen.getByTestId('read-blocks').textContent).toContain('追加保留文本'))
    const result = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]
    expect(result).toEqual([{ id: markdownA, kind: 'markdown', text: editedSource }])
  })

  it('retains the available handwriting dimensions in the unavailable-preview placeholder', async () => {
    const unavailable: MaterialDraftBlock = {
      id: inkId,
      kind: 'ink',
      ink: { width: 800, height: 500, strokes: [{ points: [] }] },
      bytes: new Uint8Array(),
      recoveryError: '原稿数据无法解析',
      recoveryStage: 'original',
      recoveryReadOnly: true,
    }
    render(<Harness initial={[unavailable]} />)

    const placeholder = await screen.findByTestId('ink-preview-unavailable')
    expect(placeholder.style.width).toBe('640px')
    const [ratioWidth, ratioHeight = 1] = placeholder.style.aspectRatio.split('/').map(Number)
    expect(ratioWidth! / ratioHeight!).toBeCloseTo(1.6)
  })

  it('clears the pending preview state after the corresponding ink snapshot is saved', async () => {
    const previewNeedsSync: MaterialDraftBlock = {
      id: inkId,
      kind: 'ink',
      ink: { width: 320, height: 240, strokes: [] },
      sha256: 'a'.repeat(64),
      fileIndex: 0,
      previewSha256: 'b'.repeat(64),
      bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1]),
      previewNeedsSync: true,
    }
    render(<Harness initial={[previewNeedsSync]} />)

    expect(await screen.findByText('预览待同步')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '确认手写预览已同步' }))

    await waitFor(() => expect(screen.getByText('可编辑手写原稿')).toBeTruthy())
    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    const [saved] = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]
    expect(saved && isExistingInkBlock(saved) ? saved.previewNeedsSync : undefined).toBeUndefined()
  })

  it('keeps one continuous document and round-trips markdown, photo and ink identities in order', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    render(<Harness />)

    expect(await screen.findByLabelText('笔记正文')).toBeTruthy()
    expect((screen.getByLabelText('正文块 1') as HTMLTextAreaElement).value).toBe('# 第一段\n\n照片之前')
    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => expect(screen.getByTestId('read-blocks').textContent).not.toBe('[]'))

    const result = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]
    expect(result.map((block) => [block.kind, block.id])).toEqual([
      ['markdown', markdownA],
      ['photo', photoId],
      ['markdown', markdownB],
      ['ink', inkId],
    ])
    expect(result[0]).toMatchObject({ source: { vendor: { keep: true } } })
    expect(result[1]).toMatchObject({ source: { photoExtension: 'keep' } })
    expect(result[2]).toMatchObject({ source: { vendor: 'second-block' } })
    expect(result[3]).toMatchObject({ source: { inkExtension: { keep: true } } })
    expect(result[0]?.kind === 'markdown' ? result[0].text : '').toContain('照片之前')
    expect(result[0]?.kind === 'markdown' ? result[0].text : '').toContain('# 第一段')
    expect(result[2]?.kind === 'markdown' ? result[2].text : '').toContain('照片之后')
    expect(result[2]?.kind === 'markdown' ? result[2].text : '').toContain('**继续写**')
  })

  it('keeps the same reading order in the continuous editor and the Markdown projection', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    render(<Harness />)

    const body = await screen.findByLabelText('笔记正文')
    const text = body.textContent ?? ''
    expect(text.indexOf('照片之前')).toBeLessThan(text.indexOf('照片之后'))
    expect(body.querySelector(`[data-pim-markdown-block-id="${markdownA}"]`)).toBeTruthy()
    expect(body.querySelector(`[data-pim-markdown-block-id="${markdownB}"]`)).toBeTruthy()
    expect(body.querySelector(`[data-pim-material-id="${photoId}"]`)).toBeTruthy()
    expect(body.querySelector(`[data-pim-material-id="${inkId}"]`)).toBeTruthy()

    const projection = projectMaterialMarkdown(blocks)
    expect(projection.indexOf('照片之前')).toBeLessThan(projection.indexOf('assets/'))
    expect(projection.indexOf('assets/')).toBeLessThan(projection.indexOf('照片之后'))
  })

  it('keeps an audio block identity and recording reference in order', async () => {
    const initial: MaterialDraftBlock[] = [
      { id: markdownA, kind: 'markdown', text: '录音之前' },
      { id: audioId, kind: 'audio', recordingId },
      { id: markdownB, kind: 'markdown', text: '录音之后' },
    ]
    render(<Harness initial={initial} recordings={[{ id: recordingId, phase: 'Completed', chunks: [{ index: 1 }] }]} />)

    const body = await screen.findByLabelText('笔记正文')
    expect(body.querySelector('[data-pim-material-id="' + audioId + '"]')?.getAttribute('data-pim-material-kind')).toBe('audio')
    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => expect(screen.getByTestId('read-blocks').textContent).not.toBe('[]'))

    const result = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]
    expect(result.map((block) => [block.kind, block.id])).toEqual([
      ['markdown', markdownA],
      ['audio', audioId],
      ['markdown', markdownB],
    ])
    expect(result[1]).toMatchObject({ kind: 'audio', id: audioId, recordingId })
    expect(projectMaterialMarkdown(result)).toContain('<!-- audio-block:' + audioId + ':' + recordingId + ' -->')
  })

  it('inserts a selected recording at the current caret and keeps its identity', async () => {
    render(<Harness recordings={[{ id: recordingId, phase: 'Completed', chunks: [{ index: 1 }] }]} />)

    const body = await screen.findByLabelText('笔记正文')
    body.focus()
    await userEvent.keyboard('{ArrowRight}{ArrowRight}{ArrowRight}')
    await userEvent.selectOptions(screen.getByLabelText('插入录音材料'), recordingId)
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="audio"]')).toHaveLength(1))

    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => expect(screen.getByTestId('read-blocks').textContent).not.toBe('[]'))
    const result = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]
    const inserted = result.find((block) => block.kind === 'audio')
    expect(inserted).toMatchObject({ kind: 'audio', recordingId })
    expect(result.findIndex((block) => block.id === inserted?.id)).toBeGreaterThan(0)
  })

  it('maps an asynchronous photo insertion point while the user keeps editing', async () => {
    let finishRead: ((bytes: ArrayBuffer) => void) | undefined
    const photo = new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 9])], 'async.png', { type: 'image/png' })
    Object.defineProperty(photo, 'arrayBuffer', {
      value: () => new Promise<ArrayBuffer>((resolve) => { finishRead = resolve }),
    })
    render(<Harness />)

    const body = await screen.findByLabelText('笔记正文')
    body.focus()
    await userEvent.upload(screen.getByLabelText('添加照片'), photo)
    await waitFor(() => expect(finishRead).toBeTypeOf('function'))

    body.focus()
    await userEvent.keyboard('上传期间继续编辑')
    finishRead?.(new Uint8Array([0x89, 0x50, 0x4e, 0x47, 9]).buffer as ArrayBuffer)
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(2))

    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => expect(screen.getByTestId('read-blocks').textContent).not.toBe('[]'))
    const result = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]
    const insertedPhotoIndex = result.findIndex((block) => block.kind === 'photo' && block.id !== photoId)
    const precedingMarkdown = result.slice(0, insertedPhotoIndex).filter((block) => block.kind === 'markdown').at(-1)
    expect(insertedPhotoIndex).toBeGreaterThan(0)
    expect(precedingMarkdown?.kind === 'markdown' ? precedingMarkdown.text : '').toContain('上传期间继续编辑')
  })

  it('copies a photo into a new body block while sharing its display and original files', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    const originalBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 7, 8, 9])
    const originalPhoto: MaterialDraftBlock = {
      id: photoId,
      kind: 'photo',
      assetId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
      mimeType: 'image/png',
      bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1]),
      originalAssetId: '77777777-7777-4777-8777-777777777777',
      originalMimeType: 'image/png',
      originalBytes,
    }
    render(<Harness initial={[blocks[0]!, originalPhoto, blocks[2]!]} />)

    const photo = await screen.findByRole('img', { name: '正文照片 2' })
    fireEvent.contextMenu(photo.closest('[data-pim-material-id]')!)
    await userEvent.click(screen.getByRole('menuitem', { name: '复制' }))
    await userEvent.click(screen.getByRole('button', { name: '粘贴照片' }))

    const body = screen.getByLabelText('笔记正文')
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(2))
    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => expect(screen.getByTestId('read-blocks').textContent).not.toBe('[]'))

    const photos = (JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[])
      .filter((block): block is Extract<MaterialDraftBlock, { kind: 'photo' }> => block.kind === 'photo')
    expect(photos).toHaveLength(2)
    expect(photos[0]?.id).not.toBe(photos[1]?.id)
    expect(photos[0]?.assetId).toBe(photos[1]?.assetId)
    expect(photos[0]?.originalAssetId).toBe(photos[1]?.originalAssetId)
    expect(Array.from(photos[0]?.originalBytes ?? [])).toEqual(Array.from(originalBytes))
    expect(Array.from(photos[1]?.originalBytes ?? [])).toEqual(Array.from(originalBytes))
  })

  it('does not open the photo menu after long-pressing a handwriting block', async () => {
    render(<Harness initial={[blocks[3]!]} />)

    const body = await screen.findByLabelText('笔记正文')
    const inkNode = body.querySelector('[data-pim-material-id="' + inkId + '"]')
    expect(inkNode).toBeTruthy()
    vi.useFakeTimers()
    try {
      fireEvent.pointerDown(inkNode!, {
        pointerId: 7,
        pointerType: 'touch',
        clientX: 20,
        clientY: 20,
      })
      vi.advanceTimersByTime(600)
      expect(screen.queryByRole('menu', { name: '照片操作' })).toBeNull()
    } finally {
      vi.useRealTimers()
    }
  })

  it('records clipboard failure and links a successful retry to the same material operation', async () => {
    localStorage.removeItem(clipboardDiagnosticHistoryKey)
    configureDiagnosticQueue({
      ownerScope: clipboardDiagnosticScope,
      appVersion: 'test',
      autoFlush: false,
    })
    savedClipboardDescriptor = Object.getOwnPropertyDescriptor(navigator, 'clipboard')
    const write = vi.fn()
      .mockRejectedValueOnce(new Error('clipboard permission denied'))
      .mockResolvedValueOnce(undefined)
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { write } })
    vi.stubGlobal('ClipboardItem', class {
      constructor(_items: Record<string, Blob>) {}
    })
    render(<Harness />)

    const photo = await screen.findByRole('img', { name: '正文照片 2' })
    const photoNode = photo.closest('[data-pim-material-id]')!
    fireEvent.contextMenu(photoNode)
    await userEvent.click(screen.getByRole('menuitem', { name: '复制图片' }))
    await waitFor(() => expect(diagnosticQueue.getLocalEvents()).toHaveLength(1))
    const failed = diagnosticQueue.getLocalEvents()[0]!
    const failedAttributes = failed.attributes
    if (!failedAttributes) throw new Error('expected a diagnostic event with attributes')
    expect(failed.message).toContain('clipboard permission denied')
    expect(failedAttributes).toMatchObject({
      materialId: photoId,
      operation: 'photo-clipboard',
      stage: 'clipboard-write',
      outcome: 'failed',
      attempt: '1',
    })

    fireEvent.contextMenu(photoNode)
    await userEvent.click(screen.getByRole('menuitem', { name: '复制图片' }))
    await waitFor(() => expect(diagnosticQueue.getLocalEvents()).toHaveLength(2))
    const retried = diagnosticQueue.getLocalEvents()[1]!
    expect(retried.attributes).toMatchObject({
      materialId: photoId,
      operation: 'photo-clipboard',
      stage: 'clipboard-write',
      outcome: 'retry-succeeded',
      attempt: '2',
      correlationId: failedAttributes.correlationId,
    })
  })

  it('cuts a photo as one document-history step and restores it with undo', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    render(<Harness />)

    const body = await screen.findByLabelText('笔记正文')
    fireEvent.contextMenu(body.querySelector(`[data-pim-material-id="${photoId}"]`)!)
    await userEvent.click(screen.getByRole('menuitem', { name: '剪切' }))
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(0))

    await userEvent.click(screen.getByRole('button', { name: '撤销' }))
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(1))
    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => {
      const restored = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]
      expect(restored.map((block) => block.id)).toEqual(blocks.map((block) => block.id))
    })
  })

  it('requires deletion confirmation and restores a deleted photo with one undo', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    render(<Harness />)

    const body = await screen.findByLabelText('笔记正文')
    fireEvent.contextMenu(body.querySelector('[data-pim-material-id="' + photoId + '"]')!)
    await userEvent.click(screen.getByRole('menuitem', { name: '删除' }))
    expect(screen.getByRole('alertdialog', { name: '确认删除正文照片' })).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '删除照片' }))
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(0))

    await userEvent.click(screen.getByRole('button', { name: '撤销' }))
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(1))
  })

  it('restores a photo original without changing the body block identity', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    const originalBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 7, 8, 9])
    const editedPhoto: MaterialDraftBlock = {
      id: photoId,
      kind: 'photo',
      assetId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
      mimeType: 'image/png',
      bytes: new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1]),
      originalAssetId: '77777777-7777-4777-8777-777777777777',
      originalMimeType: 'image/png',
      originalBytes,
    }
    render(<Harness initial={[editedPhoto]} />)

    const body = await screen.findByLabelText('笔记正文')
    fireEvent.contextMenu(body.querySelector('[data-pim-material-id="' + photoId + '"]')!)
    await userEvent.click(screen.getByRole('menuitem', { name: '恢复原图' }))
    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => expect(screen.getByTestId('read-blocks').textContent).not.toBe('[]'))

    const [restored] = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]
    expect(restored?.id).toBe(photoId)
    expect(restored?.kind === 'photo' ? restored.assetId : undefined).toBe(editedPhoto.originalAssetId)
    expect(Array.from(restored?.kind === 'photo' ? restored.bytes : [])).toEqual(Array.from(originalBytes))
  })

  it('keeps previously saved display widths below 160 pixels adjustable', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    const narrowPhoto: Extract<MaterialDraftBlock, { kind: 'photo' }> = {
      ...blocks[1] as Extract<MaterialDraftBlock, { kind: 'photo' }>,
      displayWidth: 100,
    }
    render(<Harness initial={[narrowPhoto]} />)

    const body = await screen.findByLabelText('笔记正文')
    fireEvent.contextMenu(body.querySelector('[data-pim-material-id="' + photoId + '"]')!)
    const width = screen.getByLabelText('照片显示宽度') as HTMLInputElement
    expect(width.min).toBe('80')
    expect(width.value).toBe('100')
    fireEvent.focus(width)
    fireEvent.pointerDown(width, { pointerId: 9, button: 0 })
    fireEvent.change(width, { target: { value: '120' } })
    fireEvent.pointerUp(width, { pointerId: 9, button: 0 })

    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => {
      const [saved] = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]
      expect(saved?.kind === 'photo' ? saved.displayWidth : undefined).toBe(120)
    })
  })

  it('keeps nested Markdown intact when a material boundary splits a list', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    render(<Harness initial={[{
      id: markdownA,
      kind: 'markdown',
      text: '- 上层条目\n  - 嵌套 **重点**\n\n> 引用段落',
    }]} />)

    const body = await screen.findByLabelText('笔记正文')
    body.focus()
    await userEvent.keyboard('{ArrowRight}{ArrowRight}')
    const photo = new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 4])], 'nested.png', { type: 'image/png' })
    await userEvent.upload(screen.getByLabelText('添加照片'), photo)
    await waitFor(() =>
      expect(body.querySelectorAll('[data-material-block-id]')).toHaveLength(1))

    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => expect(screen.getByTestId('read-blocks').textContent).not.toBe('[]'))
    const result = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]

    expect(result.filter((block) => block.kind === 'photo')).toHaveLength(1)
    expect(new Set(result.map((block) => block.id)).size).toBe(result.length)
    expect(result.filter((block) => block.kind === 'markdown').map((block) =>
      block.kind === 'markdown' ? block.text : '').join('\n')).toContain('嵌套 **重点**')
    expect(result.filter((block) => block.kind === 'markdown').map((block) =>
      block.kind === 'markdown' ? block.text : '').join('\n')).toContain('引用段落')
  })

  it('rejects missing or duplicate block identities before an incomplete submission', () => {
    const markdownNode = (id: string) => ({
      type: { name: 'markdownBlock' },
      attrs: { blockId: id },
      content: { toJSON: () => ({ type: 'paragraph' }) },
    })
    const materialNode = (id: string) => ({
      type: { name: 'nativeNoteMaterial' },
      attrs: { blockId: id, kind: 'photo' },
    })
    const editorFor = (nodes: Array<ReturnType<typeof markdownNode> | ReturnType<typeof materialNode>>) => ({
      state: {
        doc: {
          forEach: (visit: (node: unknown, offset: number) => void) =>
            nodes.forEach((node, offset) => visit(node, offset)),
        },
      },
      storage: { markdown: { serializer: { serialize: () => '' } } },
    }) as unknown as Parameters<typeof serializeMaterialBlocks>[0]
    const noMaterial = () => undefined

    expect(() => serializeMaterialBlocks(
      editorFor([materialNode('missing')]),
      noMaterial,
      new Map(),
      new Map(),
      new Set(),
      new Map(),
    )).toThrow(/未能从编辑上下文还原/)

    expect(() => serializeMaterialBlocks(
      editorFor([markdownNode('duplicate'), markdownNode('duplicate')]),
      noMaterial,
      new Map([['duplicate', '原稿']]),
      new Map([['duplicate', '{}']]),
      new Set(['duplicate']),
      new Map(),
    )).toThrow(/正文块标识重复/)
  })

  it('does not emit a dirty change when saved source is loaded into the editor', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    const onDirty = vi.fn()
    render(<Harness onDirty={onDirty} />)

    expect(await screen.findByLabelText('笔记正文')).toBeTruthy()
    await new Promise((resolve) => setTimeout(resolve, 20))
    expect(onDirty).not.toHaveBeenCalled()
  })

  it('splits the markdown container at the caret and keeps the right side with a new identity', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    render(<Harness />)

    const body = await screen.findByLabelText('笔记正文')
    body.focus()
    await userEvent.keyboard('{ArrowRight}{ArrowRight}{ArrowRight}')
    const photo = new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 3])], 'middle.png', { type: 'image/png' })
    await userEvent.upload(screen.getByLabelText('添加照片'), photo)
    await waitFor(() =>
      expect(body.querySelectorAll('[data-material-block-id]')).toHaveLength(3))

    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => expect(screen.getByTestId('read-blocks').textContent).not.toBe('[]'))
    const result = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]

    expect(result.map((block) => block.kind)).toEqual([
      'markdown',
      'photo',
      'markdown',
      'photo',
      'markdown',
      'ink',
    ])
    expect(result[0]?.id).toBe(markdownA)
    const splitMarkdown = result[2]
    expect(splitMarkdown?.kind).toBe('markdown')
    expect(splitMarkdown?.id).not.toBe(markdownA)
    expect(result[3]?.id).toBe(photoId)
    expect(result[4]?.id).toBe(markdownB)
    expect(result[5]?.id).toBe(inkId)

    await userEvent.click(screen.getByRole('button', { name: '撤销' }))
    await waitFor(() => expect(body.querySelectorAll('[data-material-block-id]')).toHaveLength(2))
    await userEvent.click(screen.getByRole('button', { name: '重做' }))
    await waitFor(() => expect(body.querySelectorAll('[data-material-block-id]')).toHaveLength(3))
    await userEvent.click(screen.getByRole('button', { name: '读取正文原稿' }))
    await waitFor(() => {
      const restored = JSON.parse(screen.getByTestId('read-blocks').textContent ?? '[]') as MaterialDraftBlock[]
      expect(restored.map((block) => block.id)).toEqual(result.map((block) => block.id))
    })
  })

  it('undoes interleaved text and photo insertion in one document-wide order', async () => {
    Object.defineProperties(URL, {
      createObjectURL: { configurable: true, value: vi.fn(() => 'blob:continuous-material') },
      revokeObjectURL: { configurable: true, value: vi.fn() },
    })
    const onDirty = vi.fn()
    render(<Harness onDirty={onDirty} />)

    const body = await screen.findByLabelText('笔记正文')
    insertTextAtEndOfProseMirrorEditor(body, '跨块撤销文字')
    await waitFor(() => expect(onDirty).toHaveBeenCalledOnce())
    expect(body.textContent).toContain('跨块撤销文字')
    const photo = new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 5])], 'history.png', { type: 'image/png' })
    await userEvent.upload(screen.getByLabelText('添加照片'), photo)
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(2))

    await userEvent.click(screen.getByRole('button', { name: '撤销' }))
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(1))
    expect(body.textContent).toContain('跨块撤销文字')
    await userEvent.click(screen.getByRole('button', { name: '撤销' }))
    await waitFor(() => expect(body.textContent).not.toContain('跨块撤销文字'))

    await userEvent.click(screen.getByRole('button', { name: '重做' }))
    await waitFor(() => expect(body.textContent).toContain('跨块撤销文字'))
    await userEvent.click(screen.getByRole('button', { name: '重做' }))
    await waitFor(() => expect(body.querySelectorAll('[data-pim-material-kind="photo"]')).toHaveLength(2))
  })
})
