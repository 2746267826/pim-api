// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { PhotoImageEditor } from './photo-image-editor'

const imageSize = {
  x: 0,
  y: 0,
  left: 0,
  top: 0,
  right: 400,
  bottom: 300,
  width: 400,
  height: 300,
  toJSON: () => ({}),
} as DOMRect

const canvasContext = {
  arc: vi.fn(),
  beginPath: vi.fn(),
  clip: vi.fn(),
  drawImage: vi.fn(),
  fill: vi.fn(),
  lineTo: vi.fn(),
  moveTo: vi.fn(),
  rect: vi.fn(),
  restore: vi.fn(),
  save: vi.fn(),
  stroke: vi.fn(),
  translate: vi.fn(),
  set strokeStyle(_value: string) {},
  set fillStyle(_value: string) {},
  set lineWidth(_value: number) {},
  set lineCap(_value: CanvasLineCap) {},
  set lineJoin(_value: CanvasLineJoin) {},
} as unknown as CanvasRenderingContext2D

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

function prepareImageEditor(onDiagnostic = vi.fn()) {
  Object.defineProperties(URL, {
    createObjectURL: { configurable: true, value: vi.fn(() => 'blob:photo-editor') },
    revokeObjectURL: { configurable: true, value: vi.fn() },
  })
  vi.spyOn(SVGSVGElement.prototype, 'getBoundingClientRect').mockReturnValue(imageSize)
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(canvasContext)
  const toBlob = vi.spyOn(HTMLCanvasElement.prototype, 'toBlob').mockImplementation((callback) => {
    callback(new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 4])], { type: 'image/png' }))
  })
  vi.stubGlobal('Image', class {
    src = ''
    decode() { return Promise.resolve() }
  })

  const onSave = vi.fn()
  render(<PhotoImageEditor bytes={new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1])}
    mimeType="image/png" onCancel={vi.fn()} onSave={onSave} onDiagnostic={onDiagnostic} />)
  const image = screen.getByAltText('待编辑照片') as HTMLImageElement
  Object.defineProperty(image, 'naturalWidth', { configurable: true, value: 400 })
  Object.defineProperty(image, 'naturalHeight', { configurable: true, value: 300 })
  fireEvent.load(image)
  return { onSave, onDiagnostic, toBlob }
}

describe('PhotoImageEditor', () => {
  it('crops to the dragged frame and saves the derived photo bytes', async () => {
    const { onSave } = prepareImageEditor()
    const overlay = screen.getByTestId('photo-edit-overlay')
    const bottomRight = overlay.querySelector('[data-crop-handle="se"]')!
    fireEvent.pointerDown(bottomRight, { pointerId: 3, pointerType: 'mouse', button: 0, clientX: 400, clientY: 300 })
    fireEvent.pointerMove(overlay, { pointerId: 3, pointerType: 'mouse', button: 0, clientX: 200, clientY: 150 })
    fireEvent.pointerUp(overlay, { pointerId: 3, pointerType: 'mouse', button: 0, clientX: 200, clientY: 150 })

    expect(screen.getByTestId('photo-crop-frame').getAttribute('width')).toBe('200')
    expect(screen.getByTestId('photo-crop-frame').getAttribute('height')).toBe('150')
    await userEvent.click(screen.getByRole('button', { name: '保存派生图' }))

    await waitFor(() => expect(onSave).toHaveBeenCalledOnce())
    expect(canvasContext.drawImage).toHaveBeenCalledWith(expect.anything(), 0, 0, 200, 150, 0, 0, 200, 150)
    expect(onSave.mock.calls[0]).toEqual([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 4]), 'image/png'])
  })

  it('keeps a freehand circle mark in the saved derived photo', async () => {
    const { onSave } = prepareImageEditor()
    const overlay = screen.getByTestId('photo-edit-overlay')
    await userEvent.click(screen.getByRole('button', { name: '圈画' }))
    fireEvent.pointerDown(overlay, { pointerId: 4, pointerType: 'pen', button: 0, clientX: 100, clientY: 120 })
    fireEvent.pointerMove(overlay, { pointerId: 4, pointerType: 'pen', button: 0, clientX: 140, clientY: 150 })
    fireEvent.pointerUp(overlay, { pointerId: 4, pointerType: 'pen', button: 0, clientX: 140, clientY: 150 })

    expect(overlay.querySelector('polyline')?.getAttribute('points')).toBe('100,120 140,150')
    await userEvent.click(screen.getByRole('button', { name: '保存派生图' }))

    await waitFor(() => expect(onSave).toHaveBeenCalledOnce())
    expect(canvasContext.moveTo).toHaveBeenCalledWith(100, 120)
    expect(canvasContext.lineTo).toHaveBeenCalledWith(140, 150)
    expect(canvasContext.stroke).toHaveBeenCalledOnce()
  })

  it('records the encoding failure and links a successful retry to the same operation', async () => {
    const { onSave, onDiagnostic, toBlob } = prepareImageEditor()
    toBlob
      .mockImplementationOnce((callback) => callback(null))
      .mockImplementationOnce((callback) => {
        callback(new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 4])], { type: 'image/png' }))
      })

    await userEvent.click(screen.getByRole('button', { name: '保存派生图' }))
    expect(await screen.findByText('照片编辑结果生成失败')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '保存派生图' }))

    await waitFor(() => expect(onSave).toHaveBeenCalledOnce())
    expect(onDiagnostic).toHaveBeenNthCalledWith(1, expect.objectContaining({
      stage: 'photo-encode',
      outcome: 'failed',
      attempt: 1,
      error: '照片编辑结果生成失败',
    }))
    const failed = onDiagnostic.mock.calls[0]?.[0]
    expect(onDiagnostic).toHaveBeenNthCalledWith(2, {
      stage: 'retry-complete',
      outcome: 'retry-succeeded',
      attempt: 2,
      correlationId: failed?.correlationId,
    })
  })
})
