import { inkStrokeRadius, safeInkRenderDimension, type InkDocument } from './ink-document'

const MAX_PREVIEW_BYTES = 40 * 1024 * 1024
const MAX_PREVIEW_WIDTH = 2048
const MAX_PREVIEW_HEIGHT = 4096

export async function renderInkPreview(ink: InkDocument): Promise<Uint8Array> {
  const renderWidth = safeInkRenderDimension(ink.width)
  const renderHeight = safeInkRenderDimension(ink.height)
  const coordinateScale = Math.min(renderWidth / ink.width, renderHeight / ink.height)
  const previewScale = Math.min(1, MAX_PREVIEW_WIDTH / renderWidth, MAX_PREVIEW_HEIGHT / renderHeight)
  const canvas = document.createElement('canvas')
  canvas.width = Math.max(1, Math.ceil(renderWidth * previewScale))
  canvas.height = Math.max(1, Math.ceil(renderHeight * previewScale))
  const context = canvas.getContext('2d')
  if (!context) throw new Error('浏览器无法创建手写预览画布')
  context.fillStyle = '#fff'
  context.fillRect(0, 0, canvas.width, canvas.height)
  if (previewScale !== 1) context.scale(previewScale, previewScale)
  context.lineCap = 'round'
  context.lineJoin = 'round'
  const projectPoint = (point: InkDocument['strokes'][number]['points'][number]) => ({
    x: renderWidth * (point.x / ink.width),
    y: renderHeight * (point.y / ink.height),
  })
  for (const stroke of ink.strokes) {
    const first = projectPoint(stroke.points[0]!)
    context.beginPath()
    if (stroke.pressureEnabled) {
      context.fillStyle = stroke.color
      for (let index = 0; index < stroke.points.length; index++) {
        const rawPoint = stroke.points[index]!
        const point = projectPoint(rawPoint)
        context.beginPath()
        context.arc(point.x, point.y, inkStrokeRadius(stroke, rawPoint.pressure) * coordinateScale, 0, Math.PI * 2)
        context.fill()
        const rawPrevious = stroke.points[index - 1]
        if (!rawPrevious) continue
        const previous = projectPoint(rawPrevious)
        const dx = point.x - previous.x
        const dy = point.y - previous.y
        const distance = Math.hypot(dx, dy)
        if (!distance) continue
        const nx = -dy / distance
        const ny = dx / distance
        const firstRadius = inkStrokeRadius(stroke, rawPrevious.pressure) * coordinateScale
        const secondRadius = inkStrokeRadius(stroke, rawPoint.pressure) * coordinateScale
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
    context.lineWidth = stroke.width * coordinateScale
    if (stroke.points.length === 1) {
      context.fillStyle = stroke.color
      context.arc(first.x, first.y, stroke.width * coordinateScale / 2, 0, Math.PI * 2)
      context.fill()
    } else {
      context.strokeStyle = stroke.color
      context.moveTo(first.x, first.y)
      for (const point of stroke.points.slice(1)) {
        const projected = projectPoint(point)
        context.lineTo(projected.x, projected.y)
      }
      context.stroke()
    }
  }
  const blob = await new Promise<Blob>((resolve, reject) => {
    canvas.toBlob((result) => result ? resolve(result) : reject(new Error('PNG 手写预览生成失败')), 'image/png')
  })
  if (!blob.size || blob.size > MAX_PREVIEW_BYTES) throw new Error('手写预览为空或超过 40 MiB')
  return new Uint8Array(await blob.arrayBuffer())
}
