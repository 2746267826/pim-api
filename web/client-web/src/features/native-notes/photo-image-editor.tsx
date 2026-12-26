import { useEffect, useRef, useState, type PointerEvent as ReactPointerEvent, type SyntheticEvent } from 'react'
import { Check, Crop, Pencil, X } from 'lucide-react'
import { Button, InlineAlert } from '@/components/ui'
import type { SupportedPhotoMime } from './material-model'
import {
  createNativeNoteDiagnosticCorrelationId,
  type NativeNoteDiagnosticOutcome,
} from './native-note-diagnostics'

interface PhotoImageEditorProps {
  bytes: Uint8Array
  mimeType: SupportedPhotoMime
  onCancel: () => void
  onSave: (bytes: Uint8Array, mimeType: SupportedPhotoMime) => void
  onDiagnostic?: (event: {
    stage: string
    outcome: NativeNoteDiagnosticOutcome
    attempt: number
    correlationId: string
    error?: string
  }) => void
}

interface CropRect {
  x: number
  y: number
  width: number
  height: number
}

interface PhotoMark {
  points: Array<{ x: number; y: number }>
}

type CropHandle = 'nw' | 'ne' | 'sw' | 'se'
type PhotoTool = 'crop' | 'draw'

type ActiveDrag =
  | { kind: 'move' | 'resize'; pointerId: number; startX: number; startY: number; rect: CropRect; handle?: CropHandle }
  | { kind: 'draw'; pointerId: number; points: Array<{ x: number; y: number }> }

const MIN_CROP_SIZE = 32
const MAX_PHOTO_BYTES = 32 * 1024 * 1024

export function PhotoImageEditor({ bytes, mimeType, onCancel, onSave, onDiagnostic }: PhotoImageEditorProps) {
  const [sourceUrl, setSourceUrl] = useState('')
  const [imageSize, setImageSize] = useState({ width: 0, height: 0 })
  const [crop, setCrop] = useState<CropRect | null>(null)
  const [marks, setMarks] = useState<PhotoMark[]>([])
  const [tool, setTool] = useState<PhotoTool>('crop')
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const overlayRef = useRef<SVGSVGElement | null>(null)
  const dragRef = useRef<ActiveDrag | null>(null)
  const marksRef = useRef<PhotoMark[]>([])
  const diagnosticAttemptRef = useRef(0)
  const diagnosticCorrelationIdRef = useRef<string | null>(null)

  useEffect(() => {
    const url = URL.createObjectURL(new Blob([bytes as BlobPart], { type: mimeType }))
    setSourceUrl(url)
    return () => URL.revokeObjectURL(url)
  }, [bytes, mimeType])

  function onImageLoad(event: SyntheticEvent<HTMLImageElement>) {
    const width = event.currentTarget.naturalWidth
    const height = event.currentTarget.naturalHeight
    if (!width || !height) {
      setError('照片尺寸无法读取，原图保持不变。')
      return
    }
    setImageSize({ width, height })
    setCrop((current) => current ?? { x: 0, y: 0, width, height })
  }

  function pointFromEvent(event: ReactPointerEvent<SVGSVGElement>) {
    const bounds = event.currentTarget.getBoundingClientRect()
    const scaleX = bounds.width ? imageSize.width / bounds.width : 1
    const scaleY = bounds.height ? imageSize.height / bounds.height : 1
    return {
      x: clamp((event.clientX - bounds.left) * scaleX, 0, imageSize.width),
      y: clamp((event.clientY - bounds.top) * scaleY, 0, imageSize.height),
    }
  }

  function beginEdit(event: ReactPointerEvent<SVGSVGElement>) {
    if (!crop || saving || !imageSize.width || !imageSize.height || event.button !== 0) return
    const point = pointFromEvent(event)
    event.currentTarget.setPointerCapture?.(event.pointerId)
    if (tool === 'draw') {
      const next = [...marksRef.current, { points: [point] }]
      marksRef.current = next
      setMarks(next)
      dragRef.current = { kind: 'draw', pointerId: event.pointerId, points: [point] }
      return
    }
    const handle = (event.target as SVGElement).getAttribute('data-crop-handle') as CropHandle | null
    const inCrop = point.x >= crop.x && point.x <= crop.x + crop.width &&
      point.y >= crop.y && point.y <= crop.y + crop.height
    if (!handle && !inCrop) return
    dragRef.current = {
      kind: handle ? 'resize' : 'move',
      pointerId: event.pointerId,
      startX: point.x,
      startY: point.y,
      rect: crop,
      ...(handle ? { handle } : {}),
    }
  }

  function continueEdit(event: ReactPointerEvent<SVGSVGElement>) {
    const drag = dragRef.current
    if (!drag || drag.pointerId !== event.pointerId || !crop) return
    const point = pointFromEvent(event)
    if (drag.kind === 'draw') {
      drag.points = [...drag.points, point]
      const next = [...marksRef.current]
      next[next.length - 1] = { points: drag.points }
      marksRef.current = next
      setMarks(next)
      return
    }
    const dx = point.x - drag.startX
    const dy = point.y - drag.startY
    if (drag.kind === 'move') {
      setCrop({
        ...drag.rect,
        x: clamp(drag.rect.x + dx, 0, imageSize.width - drag.rect.width),
        y: clamp(drag.rect.y + dy, 0, imageSize.height - drag.rect.height),
      })
      return
    }
    setCrop(resizeCrop(drag.rect, drag.handle!, dx, dy, imageSize.width, imageSize.height))
  }

  function finishEdit(event: ReactPointerEvent<SVGSVGElement>) {
    if (dragRef.current?.pointerId !== event.pointerId) return
    dragRef.current = null
  }

  async function save() {
    if (!sourceUrl || !crop || saving) return
    setSaving(true)
    setError('')
    let stage = 'source-decode'
    const attempt = diagnosticAttemptRef.current + 1
    diagnosticAttemptRef.current = attempt
    try {
      const image = new Image()
      image.src = sourceUrl
      await image.decode()
      stage = 'canvas-prepare'
      const canvas = document.createElement('canvas')
      canvas.width = Math.max(1, Math.round(crop.width))
      canvas.height = Math.max(1, Math.round(crop.height))
      const context = canvas.getContext('2d')
      if (!context) throw new Error('浏览器无法创建照片编辑画布')
      stage = 'photo-render'
      context.drawImage(image, crop.x, crop.y, crop.width, crop.height, 0, 0, canvas.width, canvas.height)
      context.strokeStyle = '#e11d48'
      context.fillStyle = '#e11d48'
      context.lineWidth = Math.max(3, Math.min(canvas.width, canvas.height) / 180)
      context.lineCap = 'round'
      context.lineJoin = 'round'
      context.save()
      context.beginPath()
      context.rect(0, 0, canvas.width, canvas.height)
      context.clip()
      context.translate(-crop.x, -crop.y)
      for (const mark of marksRef.current) {
        const points = mark.points
        if (!points.length) continue
        context.beginPath()
        context.moveTo(points[0]!.x, points[0]!.y)
        for (const point of points.slice(1)) context.lineTo(point.x, point.y)
        if (points.length === 1) {
          context.arc(points[0]!.x, points[0]!.y, context.lineWidth / 2, 0, Math.PI * 2)
          context.fill()
        } else {
          context.stroke()
        }
      }
      context.restore()
      stage = 'photo-encode'
      const output = await new Promise<Blob>((resolve, reject) => {
        canvas.toBlob((result) => result ? resolve(result) : reject(new Error('照片编辑结果生成失败')), mimeType,
          mimeType === 'image/png' ? undefined : 0.92)
      })
      stage = 'output-validate'
      if (!output.size || output.size > MAX_PHOTO_BYTES) throw new Error('编辑后的照片为空或超过 32 MiB')
      const outputMime = output.type as SupportedPhotoMime
      if (outputMime !== 'image/jpeg' && outputMime !== 'image/png' && outputMime !== 'image/webp') {
        throw new Error('浏览器生成了不支持的照片格式')
      }
      stage = 'material-publish'
      onSave(new Uint8Array(await output.arrayBuffer()), outputMime)
      if (diagnosticCorrelationIdRef.current) {
        onDiagnostic?.({
          stage: 'retry-complete',
          outcome: 'retry-succeeded',
          attempt,
          correlationId: diagnosticCorrelationIdRef.current,
        })
        diagnosticCorrelationIdRef.current = null
      }
    } catch (failure) {
      const reason = failure instanceof Error ? failure.message : '照片编辑失败，原图保持不变。'
      diagnosticCorrelationIdRef.current ??= createNativeNoteDiagnosticCorrelationId()
      onDiagnostic?.({
        stage,
        outcome: 'failed',
        attempt,
        correlationId: diagnosticCorrelationIdRef.current,
        error: reason,
      })
      setError(reason)
    } finally {
      setSaving(false)
    }
  }

  return <div
    role="dialog"
    aria-modal="true"
    aria-label="编辑照片"
    className="fixed inset-0 z-[110] grid place-items-center overflow-y-auto bg-black/90 p-3 sm:p-6"
  >
    <section className="w-full max-w-5xl rounded-card border border-border bg-bg p-3 shadow-card sm:p-5">
      <div className="flex flex-wrap items-center gap-2">
        <h2 className="mr-auto text-sm font-semibold text-text-1">编辑照片</h2>
        <Button size="sm" variant={tool === 'crop' ? 'secondary' : 'ghost'} aria-pressed={tool === 'crop'} onClick={() => setTool('crop')}>
          <Crop className="size-4" aria-hidden />裁剪
        </Button>
        <Button size="sm" variant={tool === 'draw' ? 'secondary' : 'ghost'} aria-pressed={tool === 'draw'} onClick={() => setTool('draw')}>
          <Pencil className="size-4" aria-hidden />圈画
        </Button>
        <Button size="sm" variant="ghost" aria-label="撤销圈画" disabled={!marks.length || saving}
          onClick={() => { const next = marksRef.current.slice(0, -1); marksRef.current = next; setMarks(next) }}>
          撤销圈画
        </Button>
        <Button size="sm" variant="ghost" aria-label="取消编辑照片" disabled={saving} onClick={onCancel}>
          <X className="size-4" aria-hidden />取消
        </Button>
        <Button size="sm" variant="primary" loading={saving} onClick={() => void save()}>
          <Check className="size-4" aria-hidden />保存派生图
        </Button>
      </div>
      <p className="my-2 text-xs text-text-3">拖动裁剪框可移动，拖四角调整范围；切换到圈画后可在照片上自由标记。</p>
      {error && <InlineAlert tone="crit" title="照片编辑未保存">{error}</InlineAlert>}
      <div className="relative mx-auto mt-3 w-fit max-w-full">
        {sourceUrl && <img src={sourceUrl} alt="待编辑照片" onLoad={onImageLoad}
          className="block max-h-[68vh] max-w-[calc(100vw-2rem)] rounded-ctl object-contain" />}
        {crop && imageSize.width > 0 && <svg
          ref={overlayRef}
          data-testid="photo-edit-overlay"
          className={tool === 'crop' ? 'absolute inset-0 h-full w-full touch-none cursor-move' : 'absolute inset-0 h-full w-full touch-none cursor-crosshair'}
          viewBox={`0 0 ${imageSize.width} ${imageSize.height}`}
          preserveAspectRatio="none"
          onPointerDown={beginEdit}
          onPointerMove={continueEdit}
          onPointerUp={finishEdit}
          onPointerCancel={finishEdit}
          onLostPointerCapture={finishEdit}
        >
          {tool === 'crop' && <>
            <path d={`M0 0H${imageSize.width}V${imageSize.height}H0Z M${crop.x} ${crop.y}H${crop.x + crop.width}V${crop.y + crop.height}H${crop.x}Z`}
              fill="rgba(0,0,0,.58)" fillRule="evenodd" pointerEvents="none" />
            <rect data-testid="photo-crop-frame" x={crop.x} y={crop.y} width={crop.width} height={crop.height}
              fill="transparent" stroke="white" strokeWidth={Math.max(imageSize.width / 480, 1)} strokeDasharray="8 5" />
            {(['nw', 'ne', 'sw', 'se'] as const).map((handle) => {
              const x = handle.includes('w') ? crop.x : crop.x + crop.width
              const y = handle.includes('n') ? crop.y : crop.y + crop.height
              return <rect key={handle} data-crop-handle={handle} x={x - imageSize.width / 80}
                y={y - imageSize.height / 80} width={imageSize.width / 40} height={imageSize.height / 40}
                rx={imageSize.width / 160} fill="white" stroke="#0f172a" strokeWidth={Math.max(imageSize.width / 720, 1)} />
            })}
          </>}
          {marks.map((mark, index) => <polyline key={index} points={mark.points.map((point) => `${point.x},${point.y}`).join(' ')}
            fill="none" stroke="#e11d48" strokeWidth={Math.max(imageSize.width / 180, 3)}
            strokeLinecap="round" strokeLinejoin="round" pointerEvents="none" />)}
        </svg>}
      </div>
    </section>
  </div>
}

function resizeCrop(rect: CropRect, handle: CropHandle, dx: number, dy: number, width: number, height: number): CropRect {
  const minimum = Math.min(MIN_CROP_SIZE, width, height)
  const left = handle.includes('w')
  const top = handle.includes('n')
  const fixedX = left ? rect.x + rect.width : rect.x
  const fixedY = top ? rect.y + rect.height : rect.y
  const movingX = clamp((left ? rect.x : rect.x + rect.width) + dx, 0, width)
  const movingY = clamp((top ? rect.y : rect.y + rect.height) + dy, 0, height)
  const nextLeft = left ? Math.min(movingX, fixedX - minimum) : fixedX
  const nextRight = left ? fixedX : Math.max(movingX, fixedX + minimum)
  const nextTop = top ? Math.min(movingY, fixedY - minimum) : fixedY
  const nextBottom = top ? fixedY : Math.max(movingY, fixedY + minimum)
  const x = clamp(nextLeft, 0, width - minimum)
  const y = clamp(nextTop, 0, height - minimum)
  return { x, y, width: clamp(nextRight - x, minimum, width - x),
    height: clamp(nextBottom - y, minimum, height - y) }
}

function clamp(value: number, minimum: number, maximum: number) {
  return Math.max(minimum, Math.min(maximum, value))
}
