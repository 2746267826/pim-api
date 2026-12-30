// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderInkPreview } from './ink-preview'
import type { InkDocument } from './ink-document'

const canvasContext = {
  arc: vi.fn(),
  beginPath: vi.fn(),
  closePath: vi.fn(),
  fill: vi.fn(),
  fillRect: vi.fn(),
  lineTo: vi.fn(),
  moveTo: vi.fn(),
  scale: vi.fn(),
  stroke: vi.fn(),
  set fillStyle(_value: string) {},
  set lineCap(_value: CanvasLineCap) {},
  set lineJoin(_value: CanvasLineJoin) {},
  set lineWidth(_value: number) {},
  set strokeStyle(_value: string) {},
} as unknown as CanvasRenderingContext2D

afterEach(() => {
  vi.restoreAllMocks()
})

function largeInk(): InkDocument {
  return {
    width: 4096,
    height: 8192,
    strokes: [{
      color: '#252b35',
      width: 2.5,
      points: [{ x: 4095, y: 8191, pressure: 1 }],
    }],
    strokeIds: ['11111111-1111-4111-8111-111111111111'],
    strokeStyles: [{ color: '#252b35', width: 2.5 }],
  }
}

describe('ink preview rendering', () => {
  it('bounds the derived canvas while preserving large source dimensions', async () => {
    const createElement = vi.spyOn(document, 'createElement')
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(canvasContext)
    vi.spyOn(HTMLCanvasElement.prototype, 'toBlob').mockImplementation((callback) => {
      callback(new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1])], { type: 'image/png' }))
    })

    await renderInkPreview(largeInk())

    const canvas = createElement.mock.results[0]?.value as HTMLCanvasElement
    expect(canvas.width).toBeLessThanOrEqual(2048)
    expect(canvas.height).toBeLessThanOrEqual(4096)
    expect(canvas.width * canvas.height).toBeLessThanOrEqual(2048 * 4096)
    expect(canvasContext.scale).toHaveBeenCalledWith(0.5, 0.5)
    expect(canvasContext.fillRect).toHaveBeenCalledWith(0, 0, 2048, 4096)
  })

  it('keeps extreme finite source dimensions within the derived canvas budget', async () => {
    const createElement = vi.spyOn(document, 'createElement')
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(canvasContext)
    vi.spyOn(HTMLCanvasElement.prototype, 'toBlob').mockImplementation((callback) => {
      callback(new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1])], { type: 'image/png' }))
    })

    await renderInkPreview({
      ...largeInk(),
      width: Number.MAX_VALUE,
      height: Number.MAX_VALUE,
      strokes: [{
        color: '#252b35',
        width: 2.5,
        points: [{ x: Number.MAX_VALUE, y: Number.MAX_VALUE, pressure: 1 }],
      }],
    })

    const canvas = createElement.mock.results[0]?.value as HTMLCanvasElement
    expect(canvas.width).toBeLessThanOrEqual(2048)
    expect(canvas.height).toBeLessThanOrEqual(4096)
    expect(canvas.width * canvas.height).toBeLessThanOrEqual(2048 * 4096)
  })
})
