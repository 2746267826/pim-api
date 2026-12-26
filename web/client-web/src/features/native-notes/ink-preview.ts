import type { InkDocument, InkStroke } from './ink-document'

const MAX_PREVIEW_BYTES = 40 * 1024 * 1024

export async function renderInkPreview(ink: InkDocument): Promise<Uint8Array> {
  const canvas = document.createElement('canvas')
  canvas.width = Math.ceil(ink.width)
  canvas.height = Math.ceil(ink.height)
  const context = canvas.getContext('2d')
  if (!context) throw new Error('浏览器无法创建手写预览画布')
  context.fillStyle = '#fff'
  context.fillRect(0, 0, canvas.width, canvas.height)
  context.lineCap = 'round'
  context.lineJoin = 'round'
  for (const stroke of ink.strokes) {
    const first = stroke.points[0]!
    context.beginPath()
    if (stroke.pressureEnabled) {
      context.fillStyle = stroke.color
      for (let index = 0; index < stroke.points.length; index++) {
        const point = stroke.points[index]!
        context.beginPath()
        context.arc(point.x, point.y, strokeRadius(stroke, point.pressure), 0, Math.PI * 2)
        context.fill()
        const previous = stroke.points[index - 1]
        if (!previous) continue
        const dx = point.x - previous.x
        const dy = point.y - previous.y
        const distance = Math.hypot(dx, dy)
        if (!distance) continue
        const nx = -dy / distance
        const ny = dx / distance
        const firstRadius = strokeRadius(stroke, previous.pressure)
        const secondRadius = strokeRadius(stroke, point.pressure)
        context.beginPath()
        context.moveTo(previous.x + nx * firstRadius, previous.y + ny * firstRadius)
        context.lineTo(point.x + nx * secondRadius, point.y + ny * secondRadius)
        context.lineTo(point.x - nx * secondRadius, point.y - ny * secondRadius)
        context.lineTo(previous.x - nx * firstRadius, previous.y - firstRadius * ny)
        context.closePath()
        context.fill()
      }
      continue
    }
    context.lineWidth = stroke.width
    if (stroke.points.length === 1) {
      context.fillStyle = stroke.color
      context.arc(first.x, first.y, stroke.width / 2, 0, Math.PI * 2)
      context.fill()
    } else {
      context.strokeStyle = stroke.color
      context.moveTo(first.x, first.y)
      for (const point of stroke.points.slice(1)) context.lineTo(point.x, point.y)
      context.stroke()
    }
  }
  const blob = await new Promise<Blob>((resolve, reject) => {
    canvas.toBlob((result) => result ? resolve(result) : reject(new Error('PNG 手写预览生成失败')), 'image/png')
  })
  if (!blob.size || blob.size > MAX_PREVIEW_BYTES) throw new Error('手写预览为空或超过 40 MiB')
  return new Uint8Array(await blob.arrayBuffer())
}

function strokeRadius(stroke: InkStroke, pressure: number) {
  return stroke.width * (0.4 + 1.2 * clamp(pressure, 0, 1)) / 2
}

function clamp(value: number, minimum: number, maximum: number) {
  return Math.max(minimum, Math.min(maximum, value))
}
