// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { zipSync } from 'fflate'
import { ApiError } from '@/api/client'
import type { components } from '@/api/generated/native-notes'

const apiGet = vi.hoisted(() => vi.fn())
const fetchBoundedDownload = vi.hoisted(() => vi.fn())
const enqueueDiagnostic = vi.hoisted(() => vi.fn())

vi.mock('@/api/client', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/api/client')>()
  return { ...actual, apiGet, fetchBoundedDownload }
})
vi.mock('@/features/diagnostics/queue', () => ({
  diagnosticQueue: { enqueue: enqueueDiagnostic },
}))

import { NoteExportDialog } from './note-export-dialog'

const options = {
  noteId: 'note-id',
  title: '研究记录',
  sourceVersionId: 'source-version',
  snapshotId: 'a'.repeat(64),
  sections: [
    { section: 'original', available: true, unavailableReason: null, versionId: 'source-version', partial: false, itemCount: 0, completedItems: 0, totalItems: 0 },
    { section: 'summary', available: true, unavailableReason: null, versionId: 'summary-version', partial: false, itemCount: 0, completedItems: 0, totalItems: 0 },
    { section: 'overview', available: true, unavailableReason: null, versionId: 'overview-version', partial: false, itemCount: 0, completedItems: 0, totalItems: 0 },
    { section: 'transcript', available: false, unavailableReason: '尚未生成可导出的转写内容', versionId: null, partial: false, itemCount: 0, completedItems: 0, totalItems: 0 },
  ],
} satisfies components['schemas']['NoteExportOptionsDto']

beforeEach(() => {
  apiGet.mockReset().mockResolvedValue(options)
  fetchBoundedDownload.mockReset()
  enqueueDiagnostic.mockReset()
  Object.defineProperty(HTMLElement.prototype, 'hasPointerCapture', {
    configurable: true,
    value: () => false,
  })
  Object.defineProperty(HTMLElement.prototype, 'setPointerCapture', {
    configurable: true,
    value: () => undefined,
  })
  Object.defineProperty(HTMLElement.prototype, 'releasePointerCapture', {
    configurable: true,
    value: () => undefined,
  })
  Object.defineProperty(HTMLElement.prototype, 'scrollIntoView', {
    configurable: true,
    value: () => undefined,
  })
  Object.defineProperty(URL, 'createObjectURL', {
    configurable: true,
    value: vi.fn(() => 'blob:note-export-preview'),
  })
  Object.defineProperty(URL, 'revokeObjectURL', { configurable: true, value: vi.fn() })
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined)
})

afterEach(() => {
  cleanup()
  Reflect.deleteProperty(HTMLElement.prototype, 'hasPointerCapture')
  Reflect.deleteProperty(HTMLElement.prototype, 'setPointerCapture')
  Reflect.deleteProperty(HTMLElement.prototype, 'releasePointerCapture')
  Reflect.deleteProperty(HTMLElement.prototype, 'scrollIntoView')
  Reflect.deleteProperty(URL, 'createObjectURL')
  Reflect.deleteProperty(URL, 'revokeObjectURL')
  Reflect.deleteProperty(navigator, 'share')
  Reflect.deleteProperty(navigator, 'canShare')
  vi.restoreAllMocks()
})

describe('note export dialog', () => {
  it('posts the selected snapshot once and reuses its Blob for preview, download, and share', async () => {
    const user = userEvent.setup()
    const pdf = new Blob(['same generated PDF bytes'], { type: 'application/pdf' })
    fetchBoundedDownload.mockResolvedValue({ blob: pdf, filename: 'note-123-export.pdf' })
    const share = vi.fn().mockResolvedValue(undefined)
    const canShare = vi.fn().mockReturnValue(true)
    Object.defineProperty(navigator, 'share', { configurable: true, value: share })
    Object.defineProperty(navigator, 'canShare', { configurable: true, value: canShare })

    render(<NoteExportDialog noteId="note-id" defaultSection="summary" />)
    await user.click(screen.getByRole('button', { name: '导出 / 分享' }))
    await screen.findByText('文件格式')
    await user.click(screen.getByRole('checkbox', { name: '概览' }))
    await user.click(screen.getByRole('button', { name: '生成预览' }))
    await screen.findByTitle('PDF 导出预览')

    expect(fetchBoundedDownload).toHaveBeenCalledWith(
      '/api/v1/native-notes/note-id/exports',
      undefined,
      expect.objectContaining({
        method: 'POST',
        body: JSON.stringify({ snapshotId: options.snapshotId, sections: ['summary', 'overview'], format: 'pdf' }),
        allowedContentTypes: ['application/pdf', 'image/png', 'application/zip', 'text/markdown'],
      }),
    )

    await user.click(screen.getByRole('button', { name: '下载文件' }))
    expect(vi.mocked(URL.createObjectURL)).toHaveBeenCalledWith(pdf)
    await user.click(screen.getByRole('button', { name: '系统分享' }))
    expect(canShare).toHaveBeenCalledOnce()
    expect(share).toHaveBeenCalledOnce()
    const file = share.mock.calls[0]?.[0].files?.[0]
    expect(file).toBeInstanceOf(File)
    await expect(file?.text()).resolves.toBe('same generated PDF bytes')
  })

  it('keeps the draft selection and makes the previous preview available after generation fails', async () => {
    const user = userEvent.setup()
    const pdf = new Blob(['previous preview'], { type: 'application/pdf' })
    fetchBoundedDownload
      .mockResolvedValueOnce({ blob: pdf, filename: 'note-123-export.pdf' })
      .mockRejectedValueOnce(new Error('导出冲突：私人正文和 note-id'))

    render(<NoteExportDialog noteId="note-id" defaultSection="summary" />)
    await user.click(screen.getByRole('button', { name: '导出 / 分享' }))
    await screen.findByText('文件格式')
    await user.click(screen.getByRole('button', { name: '生成预览' }))
    await screen.findByTitle('PDF 导出预览')
    await user.click(screen.getByRole('button', { name: '修改选择' }))
    await user.click(screen.getByRole('checkbox', { name: '概览' }))
    await user.click(screen.getByRole('button', { name: '生成预览' }))

    expect(await screen.findByText(/导出冲突/)).toBeTruthy()
    expect((screen.getByRole('checkbox', { name: '总结' }) as HTMLInputElement).checked).toBe(true)
    expect((screen.getByRole('checkbox', { name: '概览' }) as HTMLInputElement).checked).toBe(true)
    expect(screen.getByText('上次预览仍保留')).toBeTruthy()
    expect(screen.getByTitle('PDF 导出预览')).toBeTruthy()
    expect(enqueueDiagnostic).toHaveBeenCalledWith(expect.objectContaining({
      message: 'Native note export generation failed',
      attributes: expect.objectContaining({ source: 'note-export', event: 'generation', format: 'pdf', sectionCount: '2' }),
    }))
    expect(JSON.stringify(enqueueDiagnostic.mock.calls)).not.toContain('私人正文')
    expect(JSON.stringify(enqueueDiagnostic.mock.calls)).not.toContain('note-id')
  })

  it('refreshes a changed snapshot without losing the draft selection or previous preview', async () => {
    const user = userEvent.setup()
    apiGet
      .mockResolvedValueOnce(options)
      .mockResolvedValueOnce({ ...options, snapshotId: 'b'.repeat(64) })
    fetchBoundedDownload
      .mockResolvedValueOnce({
        blob: new Blob(['previous preview'], { type: 'application/pdf' }),
        filename: 'note-123-export.pdf',
      })
      .mockRejectedValueOnce(new ApiError('导出期间笔记内容发生变化，请重新读取后再生成', 40901, 409))
      .mockResolvedValueOnce({
        blob: new Blob(['refreshed preview'], { type: 'application/pdf' }),
        filename: 'note-123-export.pdf',
      })

    render(<NoteExportDialog noteId="note-id" defaultSection="summary" />)
    await user.click(screen.getByRole('button', { name: '导出 / 分享' }))
    await screen.findByText('文件格式')
    await user.click(screen.getByRole('button', { name: '生成预览' }))
    await screen.findByTitle('PDF 导出预览')
    await user.click(screen.getByRole('button', { name: '修改选择' }))
    await user.click(screen.getByRole('checkbox', { name: '概览' }))
    await user.click(screen.getByRole('button', { name: '生成预览' }))
    await screen.findByRole('button', { name: '重新读取当前内容' })
    expect(screen.getByTitle('PDF 导出预览')).toBeTruthy()

    await user.click(screen.getByRole('button', { name: '重新读取当前内容' }))
    await screen.findByText('文件格式')
    expect((screen.getByRole('checkbox', { name: '总结' }) as HTMLInputElement).checked).toBe(true)
    expect((screen.getByRole('checkbox', { name: '概览' }) as HTMLInputElement).checked).toBe(true)
    expect(screen.getByText('上次预览仍保留')).toBeTruthy()

    await user.click(screen.getByRole('button', { name: '生成预览' }))
    await screen.findByTitle('PDF 导出预览')
    expect(fetchBoundedDownload.mock.calls[2]?.[2]).toEqual(expect.objectContaining({
      body: JSON.stringify({ snapshotId: 'b'.repeat(64), sections: ['summary', 'overview'], format: 'pdf' }),
    }))
  })

  it('keeps the preview when file-share capability probing throws', async () => {
    const user = userEvent.setup()
    fetchBoundedDownload.mockResolvedValue({
      blob: new Blob(['preview'], { type: 'application/pdf' }),
      filename: 'note-123-export.pdf',
    })
    Object.defineProperty(navigator, 'share', { configurable: true, value: vi.fn() })
    Object.defineProperty(navigator, 'canShare', {
      configurable: true,
      value: vi.fn(() => { throw new Error('capability probe failed') }),
    })

    render(<NoteExportDialog noteId="note-id" defaultSection="summary" />)
    await user.click(screen.getByRole('button', { name: '导出 / 分享' }))
    await screen.findByText('文件格式')
    await user.click(screen.getByRole('button', { name: '生成预览' }))
    await screen.findByTitle('PDF 导出预览')
    await user.click(screen.getByRole('button', { name: '系统分享' }))

    expect(await screen.findByText('无法确认当前设备是否支持文件分享，预览仍保留')).toBeTruthy()
    expect(screen.getByTitle('PDF 导出预览')).toBeTruthy()
  })

  it('shares every PNG from the generated image ZIP as an individual file', async () => {
    const user = userEvent.setup()
    const first = new Uint8Array([1, 2, 3])
    const second = new Uint8Array([4, 5, 6])
    const archive = zipSync({
      'note-overview-001.png': second,
      'note-summary-001.png': first,
    })
    fetchBoundedDownload.mockResolvedValue({
      blob: new Blob([archive.buffer as ArrayBuffer], { type: 'application/zip' }),
      filename: 'note-id-images.zip',
    })
    const share = vi.fn().mockResolvedValue(undefined)
    const canShare = vi.fn().mockReturnValue(true)
    Object.defineProperty(navigator, 'share', { configurable: true, value: share })
    Object.defineProperty(navigator, 'canShare', { configurable: true, value: canShare })

    render(<NoteExportDialog noteId="note-id" defaultSection="summary" />)
    await user.click(screen.getByRole('button', { name: '导出 / 分享' }))
    await screen.findByText('文件格式')
    await user.click(screen.getByRole('checkbox', { name: '概览' }))
    await user.click(screen.getByRole('combobox', { name: '文件格式' }))
    await user.click(await screen.findByRole('option', { name: 'PNG 图片' }))
    await user.click(screen.getByRole('button', { name: '生成预览' }))
    await screen.findByText(/note-id-images.zip/)
    await screen.findByRole('img', { name: 'note-summary-001.png' })
    expect(screen.getAllByRole('img').map(image => image.getAttribute('alt'))).toEqual([
      'note-summary-001.png', 'note-overview-001.png',
    ])
    await user.click(screen.getByRole('button', { name: '系统分享' }))

    expect(canShare).toHaveBeenCalledWith(expect.objectContaining({ files: [
      expect.objectContaining({ name: 'note-summary-001.png', type: 'image/png' }),
      expect.objectContaining({ name: 'note-overview-001.png', type: 'image/png' }),
    ] }))
    expect(share).toHaveBeenCalledWith(expect.objectContaining({
      files: expect.arrayContaining([
        expect.objectContaining({ name: 'note-summary-001.png', type: 'image/png' }),
        expect.objectContaining({ name: 'note-overview-001.png', type: 'image/png' }),
      ]),
    }))
    const files = share.mock.calls[0]?.[0].files as File[]
    await expect(files[0]?.arrayBuffer().then(bytes => new Uint8Array(bytes)))
      .resolves.toEqual(first)
    await expect(files[1]?.arrayBuffer().then(bytes => new Uint8Array(bytes)))
      .resolves.toEqual(second)
  })

  it('previews Markdown and its image resources from the generated ZIP', async () => {
    const user = userEvent.setup()
    const archive = zipSync({
      'document.md': new TextEncoder().encode('![课堂板书](assets/board.jpg)\n\n![手写预览](assets/ink.png)'),
      'assets/board.jpg': new Uint8Array([1, 2, 3]),
      'assets/ink.png': new Uint8Array([4, 5, 6]),
    })
    const blob = new Blob([archive.buffer as ArrayBuffer], { type: 'application/zip' })
    fetchBoundedDownload.mockResolvedValue({ blob, filename: 'note-id-markdown.zip' })

    render(<NoteExportDialog noteId="note-id" defaultSection="original" />)
    await user.click(screen.getByRole('button', { name: '导出 / 分享' }))
    await screen.findByText('文件格式')
    await user.click(screen.getByRole('combobox', { name: '文件格式' }))
    await user.click(await screen.findByRole('option', { name: 'Markdown' }))
    await user.click(screen.getByRole('button', { name: '生成预览' }))
    expect(await screen.findByText(/课堂板书/)).toBeTruthy()
    await user.click(screen.getByText('图片资源（2）'))

    expect(screen.getByRole('img', { name: 'assets/board.jpg' })).toBeTruthy()
    expect(screen.getByRole('img', { name: 'assets/ink.png' })).toBeTruthy()
    expect(fetchBoundedDownload).toHaveBeenCalledWith(
      '/api/v1/native-notes/note-id/exports',
      undefined,
      expect.objectContaining({ body: JSON.stringify({
        snapshotId: options.snapshotId,
        sections: ['original'],
        format: 'markdown',
      }) }),
    )
  })

  it('translates an export 401 into a sign-in prompt and keeps an existing preview', async () => {
    const user = userEvent.setup()
    const pdf = new Blob(['existing preview'], { type: 'application/pdf' })
    fetchBoundedDownload
      .mockResolvedValueOnce({ blob: pdf, filename: 'note-123-export.pdf' })
      .mockRejectedValueOnce(new ApiError('Unauthorized', 401, 401))

    render(<NoteExportDialog noteId="note-id" defaultSection="summary" />)
    await user.click(screen.getByRole('button', { name: '导出 / 分享' }))
    await screen.findByText('文件格式')
    await user.click(screen.getByRole('button', { name: '生成预览' }))
    await screen.findByTitle('PDF 导出预览')
    await user.click(screen.getByRole('button', { name: '修改选择' }))
    await user.click(screen.getByRole('button', { name: '生成预览' }))

    expect(await screen.findByText('登录状态已失效，请重新登录后再试')).toBeTruthy()
    expect(screen.getByText('上次预览仍保留')).toBeTruthy()
    expect(screen.getByTitle('PDF 导出预览')).toBeTruthy()
  })

  it('retains checked sections after refresh when a previously available section becomes unavailable', async () => {
    const user = userEvent.setup()
    const unavailableOverview = {
      ...options,
      snapshotId: 'b'.repeat(64),
      sections: options.sections.map(section => section.section === 'overview'
        ? { ...section, available: false, unavailableReason: '当前材料版本没有概览' }
        : section),
    }
    apiGet.mockResolvedValueOnce(options).mockResolvedValueOnce(unavailableOverview)
    fetchBoundedDownload
      .mockResolvedValueOnce({ blob: new Blob(['preview'], { type: 'application/pdf' }), filename: 'note-123-export.pdf' })
      .mockRejectedValueOnce(new ApiError('导出内容发生变化', 40901, 409))

    render(<NoteExportDialog noteId="note-id" defaultSection="summary" />)
    await user.click(screen.getByRole('button', { name: '导出 / 分享' }))
    await screen.findByText('文件格式')
    await user.click(screen.getByRole('button', { name: '生成预览' }))
    await screen.findByTitle('PDF 导出预览')
    await user.click(screen.getByRole('button', { name: '修改选择' }))
    await user.click(screen.getByRole('checkbox', { name: '概览' }))
    await user.click(screen.getByRole('button', { name: '生成预览' }))
    await user.click(await screen.findByRole('button', { name: '重新读取当前内容' }))

    const overviewCheckbox = screen.getByRole('checkbox', { name: '概览' }) as HTMLInputElement
    expect(overviewCheckbox.checked).toBe(true)
    expect(overviewCheckbox.disabled).toBe(false)
    const generateButton = screen.getByRole('button', { name: '生成预览' }) as HTMLButtonElement
    expect(generateButton.disabled).toBe(true)
    await user.click(overviewCheckbox)
    expect(generateButton.disabled).toBe(false)
  })
})
