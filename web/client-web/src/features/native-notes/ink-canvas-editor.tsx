import {
  type PointerEvent as ReactPointerEvent,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from 'react'
import { Check, Eraser, Move, PenLine, Undo2, ZoomIn, ZoomOut, X } from 'lucide-react'
import { Button, Card, InlineAlert } from '@/components/ui'
import { STORAGE_KEYS, getJSON, setJSON } from '@/lib/storage'
import {
  BLUE_COLOR,
  ERASER_RADIUS,
  GREEN_COLOR,
  INK_COLOR,
  MAX_INK_RENDER_DIMENSION,
  MEDIUM_WIDTH,
  RED_COLOR,
  THICK_WIDTH,
  THIN_WIDTH,
  createStrokeId,
  eraseInk,
  inkStrokeRadius,
  parseInkDocument,
  replaceInkStrokes,
  safeInkRenderDimension,
  type InkDocument,
  type InkEraserMode,
  type InkPoint,
  type InkStroke,
  type InkStrokeStyle,
} from './ink-document'
import { renderInkPreview } from './ink-preview'
import {
  recordNativeNoteRecoveryFailure,
  recordNativeNoteRecoveryRetrySuccess,
} from './native-note-diagnostics'

export type { InkDocument, InkPoint, InkStroke } from './ink-document'

interface InkCanvasEditorProps {
  materialId?: string
  initialInk?: Record<string, unknown>
  disabled?: boolean
  isSessionActive?: () => boolean
  onPendingChange?: (pending: boolean) => void
  onDirty?: () => void
  onCancel: () => void
  onSave: (ink: InkDocument, previewBytes: Uint8Array) => void
}

interface BrushPreference extends InkStrokeStyle {}

interface ViewBox {
  x: number
  y: number
  width: number
  height: number
}

type InkTool = 'brush' | 'eraser' | 'move'

type ActiveGesture =
  | {
    kind: 'draw'
    pointerId: number
    pointerType: string
    points: InkPoint[]
    style: InkStrokeStyle
  }
  | {
    kind: 'resize'
    pointerId: number
    baseInk: InkDocument
    startViewBox: ViewBox
    startClientX: number
    startClientY: number
    startWidth: number
    startHeight: number
    scaleX: number
    scaleY: number
    maxWidth: number
  }
  | {
    kind: 'erase'
    pointerId: number
    pointerType: string
    mode: InkEraserMode
    baseInk: InkDocument
    points: InkPoint[]
    changed: boolean
  }
  | {
    kind: 'pan'
    pointerId: number
    pointerType: string
    startClientX: number
    startClientY: number
    startViewBox: ViewBox
    scaleX: number
    scaleY: number
  }
  | {
    kind: 'touchNavigation'
    pointerIds: number[]
    startPoints: Array<{ pointerId: number; clientX: number; clientY: number }>
    startViewBox: ViewBox
    startDistance: number
  }

const DEFAULT_INK: InkDocument = {
  width: 320,
  height: 240,
  strokes: [],
  strokeIds: [],
  strokeStyles: [],
}
const MIN_ZOOM_WIDTH = 48
const MAX_ZOOM_MULTIPLE = 4
const MIN_INK_WIDTH = 80
const MIN_INK_HEIGHT = 80
const MAX_INK_WIDTH = 2048
const MAX_INK_HEIGHT = 4096
const INK_RESIZE_GUTTER = 12

const BRUSH_COLORS = [
  { label: '墨色', color: INK_COLOR },
  { label: '红', color: RED_COLOR },
  { label: '蓝', color: BLUE_COLOR },
  { label: '绿', color: GREEN_COLOR },
] as const

const BRUSH_WIDTHS = [
  { label: '细', width: THIN_WIDTH },
  { label: '中', width: MEDIUM_WIDTH },
  { label: '粗', width: THICK_WIDTH },
] as const

const DEFAULT_BRUSH: BrushPreference = { color: INK_COLOR, width: MEDIUM_WIDTH, pressureEnabled: true }

export function InkCanvasEditor({
  materialId,
  initialInk,
  disabled = false,
  isSessionActive = () => true,
  onPendingChange,
  onDirty,
  onCancel,
  onSave,
}: InkCanvasEditorProps) {
  const parsed = useMemo(() => parseInk(initialInk), [initialInk])
  const [ink, setInkState] = useState<InkDocument>(parsed.ink)
  const inkRef = useRef(ink)
  const [initialUndo, setInitialUndo] = useState<InkDocument | null>(() => {
    if (!parsed.ink.strokes.length) return null
    return replaceInkStrokes(
      parsed.ink,
      parsed.ink.strokes.slice(0, -1),
      parsed.ink.strokeIds.slice(0, -1),
    )
  })
  const [undoStack, setUndoStack] = useState<InkDocument[]>([])
  const editedRef = useRef(false)
  const [viewBox, setViewBox] = useState<ViewBox>(() => ({
    x: 0,
    y: 0,
    width: safeInkRenderDimension(parsed.ink.width),
    height: safeInkRenderDimension(parsed.ink.height),
  }))
  const viewBoxRef = useRef(viewBox)
  const [activePoints, setActivePoints] = useState<InkPoint[]>([])
  const [activeStyle, setActiveStyle] = useState<InkStrokeStyle>(DEFAULT_BRUSH)
  const [eraserPoint, setEraserPoint] = useState<InkPoint | null>(null)
  const [gestureActive, setGestureActive] = useState(false)
  const gestureRef = useRef<ActiveGesture | null>(null)
  const [tool, setTool] = useState<InkTool>('brush')
  const [eraserMode, setEraserMode] = useState<InkEraserMode>('partial')
  const [brush, setBrush] = useState<BrushPreference>(readBrushPreference)
  const brushRef = useRef(brush)
  const [brushPanelOpen, setBrushPanelOpen] = useState(false)
  const [eraserPanelOpen, setEraserPanelOpen] = useState(false)
  const [fingerWriting, setFingerWriting] = useState(readFingerWriting)
  const fingerWritingRef = useRef(fingerWriting)
  const touchPointsRef = useRef(new Map<number, { clientX: number; clientY: number }>())
  const [error, setError] = useState(parsed.error)
  const [saving, setSaving] = useState(false)
  const svgRef = useRef<SVGSVGElement | null>(null)
  const frameViewportRef = useRef<HTMLDivElement | null>(null)
  const mountedRef = useRef(true)
  const disabledRef = useRef(disabled)
  const sessionActiveRef = useRef(isSessionActive)
  const pendingChangeRef = useRef(onPendingChange)

  useLayoutEffect(() => {
    inkRef.current = ink
  }, [ink])

  useLayoutEffect(() => {
    viewBoxRef.current = viewBox
  }, [viewBox])

  useLayoutEffect(() => {
    brushRef.current = brush
  }, [brush])

  useLayoutEffect(() => {
    fingerWritingRef.current = fingerWriting
  }, [fingerWriting])

  useLayoutEffect(() => {
    disabledRef.current = disabled
    sessionActiveRef.current = isSessionActive
    pendingChangeRef.current = onPendingChange
  }, [disabled, isSessionActive, onPendingChange])

  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
      pendingChangeRef.current?.(false)
    }
  }, [])

  useEffect(() => {
    const node = svgRef.current
    if (!node) return
    const handler = (event: WheelEvent) => {
      if (!mountedRef.current || disabledRef.current || !sessionActiveRef.current() || saving) return
      if (gestureRef.current?.kind === 'draw' || gestureRef.current?.kind === 'erase' ||
        gestureRef.current?.kind === 'resize' || gestureRef.current?.kind === 'touchNavigation') return
      event.preventDefault()
      const factor = Math.exp(event.deltaY * 0.0015)
      const bounds = node.getBoundingClientRect()
      const current = viewBoxRef.current
      const safeWidth = safeInkRenderDimension(ink.width)
      const safeHeight = safeInkRenderDimension(ink.height)
      const nextWidth = clamp(
        current.width * factor,
        Math.min(MIN_ZOOM_WIDTH, safeWidth),
        safeWidth * MAX_ZOOM_MULTIPLE,
      )
      const nextHeight = Math.min(safeHeight * MAX_ZOOM_MULTIPLE, nextWidth * current.height / current.width)
      const renderWidth = bounds.width || current.width
      const renderHeight = bounds.height || current.height
      const centerX = current.x + (event.clientX - bounds.left) * current.width / renderWidth
      const centerY = current.y + (event.clientY - bounds.top) * current.height / renderHeight
      applyViewBox({
        x: centerX - (centerX - current.x) * nextWidth / current.width,
        y: centerY - (centerY - current.y) * nextHeight / current.height,
        width: nextWidth,
        height: nextHeight,
      })
    }
    node.addEventListener('wheel', handler, { passive: false })
    return () => node.removeEventListener('wheel', handler)
  }, [ink.height, ink.width, saving])

  useEffect(() => {
    if (!brushPanelOpen && !eraserPanelOpen) return
    const closePanels = (event: KeyboardEvent) => {
      if (event.key !== 'Escape') return
      setBrushPanelOpen(false)
      setEraserPanelOpen(false)
    }
    window.addEventListener('keydown', closePanels)
    return () => window.removeEventListener('keydown', closePanels)
  }, [brushPanelOpen, eraserPanelOpen])

  function sessionIsActive() {
    return mountedRef.current && !disabledRef.current && sessionActiveRef.current()
  }

  function canEdit() {
    return sessionIsActive() && !saving && !parsed.error
  }

  function commitInk(next: InkDocument) {
    inkRef.current = next
    setInkState(next)
  }

  function applyViewBox(next: ViewBox) {
    const safeWidth = safeInkRenderDimension(inkRef.current.width)
    const safeHeight = safeInkRenderDimension(inkRef.current.height)
    const width = clamp(Number.isFinite(next.width) ? next.width : safeWidth,
      Math.min(MIN_ZOOM_WIDTH, safeWidth), safeWidth * MAX_ZOOM_MULTIPLE)
    const height = clamp(Number.isFinite(next.height) ? next.height : safeHeight,
      Math.min(MIN_ZOOM_WIDTH, safeHeight), safeHeight * MAX_ZOOM_MULTIPLE)
    const normalized = {
      x: Number.isFinite(next.x) ? next.x : 0,
      y: Number.isFinite(next.y) ? next.y : 0,
      width,
      height,
    }
    viewBoxRef.current = normalized
    setViewBox(normalized)
  }

  function zoomView(multiplier: number) {
    const current = viewBoxRef.current
    const nextWidth = clamp(
      current.width / multiplier,
      Math.min(MIN_ZOOM_WIDTH, safeInkRenderDimension(inkRef.current.width)),
      safeInkRenderDimension(inkRef.current.width) * MAX_ZOOM_MULTIPLE,
    )
    const scale = nextWidth / current.width
    const nextHeight = current.height * scale
    const centerX = current.x + current.width / 2
    const centerY = current.y + current.height / 2
    applyViewBox({
      x: centerX - nextWidth / 2,
      y: centerY - nextHeight / 2,
      width: nextWidth,
      height: nextHeight,
    })
  }

  function showActualSize() {
    const current = viewBoxRef.current
    const bounds = svgRef.current?.getBoundingClientRect()
    const nextWidth = clamp(
      bounds?.width || safeInkRenderDimension(inkRef.current.width),
      Math.min(MIN_ZOOM_WIDTH, safeInkRenderDimension(inkRef.current.width)),
      safeInkRenderDimension(inkRef.current.width) * MAX_ZOOM_MULTIPLE,
    )
    const nextHeight = nextWidth * safeInkRenderDimension(inkRef.current.height) / safeInkRenderDimension(inkRef.current.width)
    const centerX = current.x + current.width / 2
    const centerY = current.y + current.height / 2
    applyViewBox({
      x: centerX - nextWidth / 2,
      y: centerY - nextHeight / 2,
      width: nextWidth,
      height: nextHeight,
    })
  }

  function recordUndo(previous: InkDocument) {
    if (!editedRef.current) {
      editedRef.current = true
      setInitialUndo(null)
      setUndoStack([previous])
      return
    }
    setUndoStack((current) => [...current, previous])
  }

  function pointerPoint(
    event: ReactPointerEvent<SVGSVGElement>,
    currentViewBox: ViewBox = viewBoxRef.current,
  ): InkPoint {
    const bounds = event.currentTarget.getBoundingClientRect()
    const renderWidth = bounds.width || currentViewBox.width
    const renderHeight = bounds.height || currentViewBox.height
    const pressure = event.pointerType === 'pen' && Number.isFinite(event.pressure)
      ? clamp(event.pressure, 0, 1)
      : 1
    return {
      x: clamp(
        currentViewBox.x + (event.clientX - bounds.left) * currentViewBox.width / renderWidth,
        0,
        safeInkRenderDimension(ink.width),
      ),
      y: clamp(
        currentViewBox.y + (event.clientY - bounds.top) * currentViewBox.height / renderHeight,
        0,
        safeInkRenderDimension(ink.height),
      ),
      pressure,
    }
  }

  function beginDraw(event: ReactPointerEvent<SVGSVGElement>) {
    const points = [pointerPoint(event)]
    gestureRef.current = {
      kind: 'draw',
      pointerId: event.pointerId,
      pointerType: event.pointerType,
      points,
      style: {
        ...brushRef.current,
        pressureEnabled: brushRef.current.pressureEnabled && event.pointerType === 'pen',
      },
    }
    setGestureActive(true)
    setActivePoints(points)
    setActiveStyle({
      ...brushRef.current,
      pressureEnabled: brushRef.current.pressureEnabled && event.pointerType === 'pen',
    })
    pendingChangeRef.current?.(true)
  }

  function beginErase(event: ReactPointerEvent<SVGSVGElement>) {
    const point = pointerPoint(event)
    const baseInk = inkRef.current
    const result = eraseInk(baseInk, eraserMode, [point])
    gestureRef.current = {
      kind: 'erase',
      pointerId: event.pointerId,
      pointerType: event.pointerType,
      mode: eraserMode,
      baseInk,
      points: [point],
      changed: result.changed,
    }
    if (result.changed) commitInk(result.ink)
    setGestureActive(true)
    setEraserPoint(point)
    pendingChangeRef.current?.(true)
  }

  function beginPan(event: ReactPointerEvent<SVGSVGElement>) {
    setEraserPoint(null)
    const bounds = event.currentTarget.getBoundingClientRect()
    gestureRef.current = {
      kind: 'pan',
      pointerId: event.pointerId,
      pointerType: event.pointerType,
      startClientX: event.clientX,
      startClientY: event.clientY,
      startViewBox: viewBoxRef.current,
      scaleX: bounds.width ? viewBoxRef.current.width / bounds.width : 1,
      scaleY: bounds.height ? viewBoxRef.current.height / bounds.height : 1,
    }
    setGestureActive(true)
  }

  function beginResize(event: ReactPointerEvent<HTMLButtonElement>) {
    if (!canEdit() || gestureRef.current) return
    const canvas = svgRef.current
    if (!canvas) return
    const bounds = canvas.getBoundingClientRect()
    const startInk = inkRef.current
    const availableWidth = frameViewportRef.current?.getBoundingClientRect().width ?? 0
    const minimum = minimumInkSize(startInk)
    const maxWidth = availableWidth > 0
      ? clamp(
          Math.floor(startInk.width + Math.max(0, availableWidth - bounds.width) *
            (bounds.width ? startInk.width / bounds.width : 1)),
          minimum.width,
          MAX_INK_WIDTH,
        )
      : MAX_INK_WIDTH
    gestureRef.current = {
      kind: 'resize', pointerId: event.pointerId, baseInk: startInk,
      startViewBox: viewBoxRef.current,
      startClientX: event.clientX, startClientY: event.clientY,
      startWidth: startInk.width, startHeight: startInk.height,
      scaleX: bounds.width ? startInk.width / bounds.width : 1,
      scaleY: bounds.height ? startInk.height / bounds.height : 1,
      maxWidth,
    }
    event.stopPropagation()
    event.currentTarget.setPointerCapture?.(event.pointerId)
    setGestureActive(true)
    pendingChangeRef.current?.(true)
    event.preventDefault()
  }

  function beginGesture(event: ReactPointerEvent<SVGSVGElement>) {
    if (!canEdit()) return
    if (event.pointerType === 'touch') {
      event.preventDefault()
      event.currentTarget.setPointerCapture?.(event.pointerId)
      touchPointsRef.current.set(event.pointerId, { clientX: event.clientX, clientY: event.clientY })
      const active = gestureRef.current
      setEraserPoint(null)
      if ((active?.kind === 'draw' && active.pointerType === 'pen') ||
        (active?.kind === 'erase' && active.pointerType === 'pen')) return
      if (active?.kind === 'touchNavigation') {
        startTouchNavigation()
        return
      }
      if ((active?.kind === 'draw' && active.pointerType === 'touch') ||
        (active?.kind === 'erase' && active.pointerType === 'touch')) {
        finishGesture()
        startTouchNavigation()
        return
      }
      if (active) return
      if (tool === 'move' || !fingerWritingRef.current) {
        startTouchNavigation()
      } else {
        setBrushPanelOpen(false)
        setEraserPanelOpen(false)
        if (tool === 'eraser') beginErase(event)
        else beginDraw(event)
      }
      return
    }
    const active = gestureRef.current
    if (active?.kind === 'touchNavigation') {
      if (event.pointerType !== 'pen') return
    } else if (active) {
      if ((active.kind === 'draw' && active.pointerType === 'touch') ||
        (active.kind === 'erase' && active.pointerType === 'touch')) {
        finishGesture()
      } else {
        return
      }
    }
    setBrushPanelOpen(false)
    setEraserPanelOpen(false)
    if (event.button === 1) {
      event.preventDefault()
      event.currentTarget.setPointerCapture?.(event.pointerId)
      beginPan(event)
      return
    }
    if (event.button !== 0 || (event.pointerType !== 'pen' && !event.isPrimary)) return
    event.preventDefault()
    event.currentTarget.setPointerCapture?.(event.pointerId)
    if (tool === 'eraser') beginErase(event)
    else if (tool === 'move') beginPan(event)
    else beginDraw(event)
  }

  function continueGesture(event: ReactPointerEvent<SVGSVGElement>) {
    if (event.pointerType === 'touch') {
      touchPointsRef.current.set(event.pointerId, { clientX: event.clientX, clientY: event.clientY })
    }
    const gesture = gestureRef.current
    if (!gesture) {
      if (tool === 'eraser' && event.pointerType !== 'touch') {
        setEraserPoint(pointerPoint(event))
      } else if (event.pointerType === 'touch') {
        setEraserPoint(null)
      }
      return
    }
    if (gesture?.kind === 'touchNavigation') {
      if (event.pointerType === 'touch' && gesture.pointerIds.includes(event.pointerId)) {
        event.preventDefault()
        updateTouchNavigation(gesture)
      }
      return
    }
    if (!gesture || gesture.pointerId !== event.pointerId) return
    if (event.pointerType === 'touch' && gesture.kind !== 'draw' && gesture.kind !== 'erase') return
    if (event.pointerType === 'touch' && gesture.kind === 'draw' && gesture.pointerType !== 'touch') return
    if (event.pointerType === 'touch' && gesture.kind === 'erase' && gesture.pointerType !== 'touch') return
    if (gesture.kind === 'pan') {
      event.preventDefault()
      const next: ViewBox = {
        ...gesture.startViewBox,
        x: gesture.startViewBox.x - (event.clientX - gesture.startClientX) * gesture.scaleX,
        y: gesture.startViewBox.y - (event.clientY - gesture.startClientY) * gesture.scaleY,
      }
      applyViewBox(next)
      return
    }
    if (gesture.kind === 'resize') {
      event.preventDefault()
      updateResize(event.clientX, event.clientY)
      return
    }
    if (!canEdit()) return
    event.preventDefault()
    const point = pointerPoint(event)
    if (gesture.kind === 'draw') {
      const points = [...gesture.points, point]
      gesture.points = points
      setActivePoints(points)
      return
    }
    gesture.points = [...gesture.points, point]
    setEraserPoint(point)
    const result = eraseInk(gesture.baseInk, gesture.mode, gesture.points)
    if (result.changed) {
      gesture.changed = true
      commitInk(result.ink)
    }
  }

  function updateResize(clientX: number, clientY: number) {
    const gesture = gestureRef.current
    if (gesture?.kind !== 'resize') return
    const minimum = minimumInkSize(gesture.baseInk)
    const width = clamp(Math.round(finiteResizeDimension(gesture.startWidth,
      (clientX - gesture.startClientX) * gesture.scaleX)), minimum.width, gesture.maxWidth)
    const height = clamp(Math.round(finiteResizeDimension(gesture.startHeight,
      (clientY - gesture.startClientY) * gesture.scaleY)), minimum.height, MAX_INK_HEIGHT)
    commitInk({ ...gesture.baseInk, width, height })
    if (gesture.startViewBox.width === gesture.startWidth && gesture.startViewBox.height === gesture.startHeight &&
      gesture.startViewBox.x === 0 && gesture.startViewBox.y === 0) {
      applyViewBox({ x: 0, y: 0, width, height })
    }
  }

  function finishGesture(pointerId?: number) {
    const gesture = gestureRef.current
    if (!gesture || gesture.kind === 'touchNavigation' || (pointerId !== undefined && pointerId !== gesture.pointerId)) return
    gestureRef.current = null
    setGestureActive(false)
    setActivePoints([])
    setEraserPoint(gesture.kind === 'erase' && gesture.pointerType !== 'touch'
      ? gesture.points.at(-1) ?? null
      : null)
    if (gesture.kind === 'draw' || gesture.kind === 'erase') {
      pendingChangeRef.current?.(false)
    }
    if (gesture.kind === 'resize') pendingChangeRef.current?.(false)

    if (gesture.kind === 'draw') {
      if (gesture.points.length && mountedRef.current) {
        const previous = inkRef.current
        const next = replaceInkStrokes(
          previous,
          [...previous.strokes, {
            points: gesture.points,
            color: gesture.style.color,
            width: gesture.style.width,
            ...(gesture.pointerType === 'pen'
              ? { pressureEnabled: gesture.style.pressureEnabled }
              : {}),
          }],
          [...previous.strokeIds, createStrokeId()],
        )
        recordUndo(previous)
        commitInk(next)
        if (sessionIsActive()) onDirty?.()
      }
    } else if (gesture.kind === 'erase') {
      if (gesture.changed) {
        if (!sessionIsActive()) {
          commitInk(gesture.baseInk)
        } else {
          recordUndo(gesture.baseInk)
          onDirty?.()
        }
      }
    } else if (gesture.kind === 'resize') {
      if (!sessionIsActive()) {
        commitInk(gesture.baseInk)
        if (gesture.startViewBox.width === gesture.startWidth && gesture.startViewBox.height === gesture.startHeight &&
          gesture.startViewBox.x === 0 && gesture.startViewBox.y === 0) {
          applyViewBox({ x: 0, y: 0, width: gesture.startWidth, height: gesture.startHeight })
        }
      } else if (gesture.baseInk.width !== inkRef.current.width || gesture.baseInk.height !== inkRef.current.height) {
        recordUndo(gesture.baseInk)
        onDirty?.()
      }
    }
    if ((gesture.kind === 'draw' || gesture.kind === 'erase') && gesture.pointerType === 'pen' &&
      touchPointsRef.current.size > 0 && !gestureRef.current) {
      startTouchNavigation()
    }
  }

  function discardInkingGesture(pointerId: number) {
    const gesture = gestureRef.current
    if (!gesture || (gesture.kind !== 'draw' && gesture.kind !== 'erase') || gesture.pointerId !== pointerId) return
    gestureRef.current = null
    setGestureActive(false)
    setActivePoints([])
    setEraserPoint(null)
    if (gesture.kind === 'erase' && gesture.changed) commitInk(gesture.baseInk)
    pendingChangeRef.current?.(false)
  }

  function cancelGesture(pointerId: number, pointerType: string) {
    const currentGesture = gestureRef.current
    if (currentGesture?.kind === 'resize' && currentGesture.pointerId === pointerId) {
      gestureRef.current = null
      setGestureActive(false)
      commitInk(currentGesture.baseInk)
      if (currentGesture.startViewBox.width === currentGesture.startWidth &&
        currentGesture.startViewBox.height === currentGesture.startHeight &&
        currentGesture.startViewBox.x === 0 && currentGesture.startViewBox.y === 0) {
        applyViewBox({ x: 0, y: 0, width: currentGesture.startWidth, height: currentGesture.startHeight })
      }
      pendingChangeRef.current?.(false)
      return
    }
    if (pointerType === 'touch') {
      touchPointsRef.current.delete(pointerId)
      const gesture = gestureRef.current
      if (gesture?.kind === 'touchNavigation') {
        rebaseTouchNavigation()
        return
      }
      if ((gesture?.kind === 'draw' && gesture.pointerType === 'touch' && gesture.pointerId === pointerId) ||
        (gesture?.kind === 'erase' && gesture.pointerType === 'touch' && gesture.pointerId === pointerId)) {
        discardInkingGesture(pointerId)
        if (touchPointsRef.current.size) startTouchNavigation()
      }
      return
    }
    if (!currentGesture || currentGesture.kind === 'touchNavigation' || currentGesture.pointerId !== pointerId) return
    discardInkingGesture(pointerId)
    if (pointerType === 'pen' && touchPointsRef.current.size) startTouchNavigation()
  }

  function handlePointerUp(pointerId: number, pointerType: string) {
    if (pointerType === 'touch') {
      touchPointsRef.current.delete(pointerId)
      if (gestureRef.current?.kind === 'touchNavigation') {
        rebaseTouchNavigation()
        return
      }
    }
    finishGesture(pointerId)
  }

  function handleSvgPointerUp(event: ReactPointerEvent<SVGSVGElement>) {
    handlePointerUp(event.pointerId, event.pointerType)
  }

  function handleResizePointerUp(event: ReactPointerEvent<HTMLButtonElement>) {
    handlePointerUp(event.pointerId, event.pointerType)
  }

  function handleResizePointerMove(event: ReactPointerEvent<HTMLButtonElement>) {
    if (gestureRef.current?.kind !== 'resize' || gestureRef.current.pointerId !== event.pointerId) return
    event.preventDefault()
    updateResize(event.clientX, event.clientY)
  }

  function handleSvgPointerCancel(event: ReactPointerEvent<SVGSVGElement>) {
    cancelGesture(event.pointerId, event.pointerType)
  }

  function handleResizePointerCancel(event: ReactPointerEvent<HTMLButtonElement>) {
    cancelGesture(event.pointerId, event.pointerType)
  }

  function startTouchNavigation() {
    const startPoints = [...touchPointsRef.current.entries()].slice(0, 2).map(([pointerId, point]) => ({
      pointerId, clientX: point.clientX, clientY: point.clientY,
    }))
    if (!startPoints.length) {
      gestureRef.current = null
      setGestureActive(false)
      return
    }
    const first = startPoints[0]!
    const second = startPoints[1]
    gestureRef.current = {
      kind: 'touchNavigation',
      pointerIds: startPoints.map((point) => point.pointerId),
      startPoints,
      startViewBox: viewBoxRef.current,
      startDistance: second ? Math.max(1, Math.hypot(second.clientX - first.clientX, second.clientY - first.clientY)) : 0,
    }
    setGestureActive(true)
  }

  function rebaseTouchNavigation() {
    if (!touchPointsRef.current.size) {
      gestureRef.current = null
      setGestureActive(false)
      return
    }
    startTouchNavigation()
  }

  function updateTouchNavigation(gesture: Extract<ActiveGesture, { kind: 'touchNavigation' }>) {
    const points: Array<{
      current: { clientX: number; clientY: number }
      start: { pointerId: number; clientX: number; clientY: number }
    }> = []
    gesture.pointerIds.forEach((pointerId) => {
      const current = touchPointsRef.current.get(pointerId)
      const start = gesture.startPoints.find((point) => point.pointerId === pointerId)
      if (current && start) points.push({ current, start })
    })
    if (!points.length) return
    const bounds = svgRef.current?.getBoundingClientRect()
    if (!bounds) return
    const renderWidth = bounds.width || gesture.startViewBox.width
    const renderHeight = bounds.height || gesture.startViewBox.height
    if (points.length === 1) {
      const { current, start } = points[0]!
      applyViewBox({
        ...gesture.startViewBox,
        x: gesture.startViewBox.x - (current.clientX - start.clientX) * gesture.startViewBox.width / renderWidth,
        y: gesture.startViewBox.y - (current.clientY - start.clientY) * gesture.startViewBox.height / renderHeight,
      })
      return
    }
    const firstPair = points[0]!
    const secondPair = points[1]!
    const first = firstPair.current
    const second = secondPair.current
    const startFirst = firstPair.start
    const startSecond = secondPair.start
    const startCenterX = (startFirst.clientX + startSecond.clientX) / 2
    const startCenterY = (startFirst.clientY + startSecond.clientY) / 2
    const centerX = (first.clientX + second.clientX) / 2
    const centerY = (first.clientY + second.clientY) / 2
    const distance = Math.max(1, Math.hypot(second.clientX - first.clientX, second.clientY - first.clientY))
    const nextWidth = clamp(
      gesture.startViewBox.width * gesture.startDistance / distance,
      Math.min(MIN_ZOOM_WIDTH, safeInkRenderDimension(inkRef.current.width)),
      safeInkRenderDimension(inkRef.current.width) * MAX_ZOOM_MULTIPLE,
    )
    const nextHeight = nextWidth * gesture.startViewBox.height / gesture.startViewBox.width
    const anchorX = gesture.startViewBox.x + (startCenterX - bounds.left) * gesture.startViewBox.width / renderWidth
    const anchorY = gesture.startViewBox.y + (startCenterY - bounds.top) * gesture.startViewBox.height / renderHeight
    applyViewBox({
      x: anchorX - (centerX - bounds.left) * nextWidth / renderWidth,
      y: anchorY - (centerY - bounds.top) * nextHeight / renderHeight,
      width: nextWidth,
      height: nextHeight,
    })
  }

  function undo() {
    if (!canEdit() || gestureRef.current) return
    const previous = undoStack.at(-1) ?? initialUndo
    if (!previous) return
    if (undoStack.length) setUndoStack((current) => current.slice(0, -1))
    else setInitialUndo(null)
    const restoresFullPaperView = viewBoxRef.current.x === 0 && viewBoxRef.current.y === 0 &&
      viewBoxRef.current.width === inkRef.current.width && viewBoxRef.current.height === inkRef.current.height
    commitInk(previous)
    if (restoresFullPaperView) setViewBox({ x: 0, y: 0, width: previous.width, height: previous.height })
    onDirty?.()
  }

  function clearInk() {
    if (!inkRef.current.strokes.length || !canEdit() || gestureRef.current) return
    const previous = inkRef.current
    recordUndo(previous)
    commitInk(replaceInkStrokes(previous, [], []))
    onDirty?.()
  }

  function updateBrush(next: BrushPreference) {
    const preference = { color: next.color, width: next.width, pressureEnabled: next.pressureEnabled }
    brushRef.current = preference
    setBrush(preference)
    setJSON(STORAGE_KEYS.inkBrushPreference, preference)
  }

  function updateFingerWriting(enabled: boolean) {
    fingerWritingRef.current = enabled
    setFingerWriting(enabled)
    setJSON(STORAGE_KEYS.inkFingerWritingPreference, enabled)
  }

  function handleSvgPointerLostCapture(event: ReactPointerEvent<SVGSVGElement>) {
    cancelGesture(event.pointerId, event.pointerType)
  }

  function handleResizePointerLostCapture(event: ReactPointerEvent<HTMLButtonElement>) {
    cancelGesture(event.pointerId, event.pointerType)
  }

  async function save() {
    if (!canEdit() || gestureRef.current) return
    setSaving(true)
    setError('')
    try {
      const validated = parseInkDocument(inkRef.current)
      const preview = await renderInkPreview(validated)
      if (!sessionIsActive()) return
      onSave(validated, preview)
      if (materialId) recordNativeNoteRecoveryRetrySuccess(materialId, 'preview-save')
    } catch (failure) {
      const reason = failure instanceof Error ? failure.message : '手写预览生成失败'
      if (materialId) recordNativeNoteRecoveryFailure(materialId, 'preview-save', failure)
      if (sessionIsActive()) setError(reason)
    } finally {
      if (mountedRef.current) setSaving(false)
    }
  }

  const activeSession = !disabled && isSessionActive()
  const canUseUndo = (undoStack.length > 0 || Boolean(initialUndo)) && activeSession && !saving && !gestureActive
  const currentBrush = BRUSH_COLORS.find((item) => item.color === brush.color)
  return <Card className="relative space-y-3 border-primary/30 p-4" data-testid="ink-canvas-editor" aria-disabled={disabled}>
    <div className="flex flex-wrap items-center gap-2">
      <div className="mr-auto">
        <h3 className="text-sm font-semibold text-text-1">手写卡片</h3>
        <p className="text-xs text-text-3">逐笔保存颜色、粗细、坐标与压力；中键平移，滚轮缩放。</p>
      </div>

      <div className="relative">
        <Button
          size="sm"
          variant={tool === 'brush' ? 'secondary' : 'ghost'}
          disabled={!activeSession || saving || Boolean(parsed.error) || gestureActive}
          aria-pressed={tool === 'brush'}
          aria-expanded={brushPanelOpen}
          onClick={() => {
            setTool('brush')
            setEraserPoint(null)
            setBrushPanelOpen((open) => !open)
            setEraserPanelOpen(false)
          }}
        >
          <span className="size-2.5 rounded-full border border-black/10" style={{ backgroundColor: brush.color }} aria-hidden />
          <PenLine className="size-4" aria-hidden />画笔
        </Button>
        {brushPanelOpen && <div
          role="dialog"
          aria-label="画笔设置"
          className="absolute right-0 top-10 z-20 w-72 space-y-3 rounded-ctl border border-border bg-bg p-3 shadow-card"
        >
          <div>
            <p className="mb-1.5 text-xs font-medium text-text-2">墨色</p>
            <div className="grid grid-cols-4 gap-1.5">
              {BRUSH_COLORS.map((option) => <Button
                key={option.color}
                size="sm"
                variant={brush.color === option.color ? 'secondary' : 'ghost'}
                className="px-1.5"
                aria-label={option.label}
                aria-pressed={brush.color === option.color}
                onClick={() => updateBrush({ ...brush, color: option.color })}
              >
                <span className="size-3 rounded-full border border-black/10" style={{ backgroundColor: option.color }} aria-hidden />
                <span aria-hidden>{option.label}</span>
              </Button>)}
            </div>
          </div>
          <div>
            <p className="mb-1.5 text-xs font-medium text-text-2">粗细</p>
            <div className="grid grid-cols-3 gap-1.5">
              {BRUSH_WIDTHS.map((option) => <Button
                key={option.width}
                size="sm"
                variant={brush.width === option.width ? 'secondary' : 'ghost'}
                aria-label={option.label}
                aria-pressed={brush.width === option.width}
                onClick={() => updateBrush({ ...brush, width: option.width })}
              >
                {option.label}
              </Button>)}
            </div>
          </div>
          <div className="flex items-center justify-between gap-2 border-t border-border pt-2">
            <span className="flex items-center gap-1.5 text-[11px] text-text-3">
              当前：{currentBrush?.label ?? '自定义'} · {brush.width}
            </span>
            <Button size="sm" variant="primary" onClick={() => setBrushPanelOpen(false)}>完成设置</Button>
          </div>
          <Button size="sm" variant={brush.pressureEnabled ? 'secondary' : 'ghost'} className="w-full justify-start"
            aria-pressed={brush.pressureEnabled}
            onClick={() => updateBrush({ ...brushRef.current, pressureEnabled: !brushRef.current.pressureEnabled })}
          >笔压 {brush.pressureEnabled ? '开启' : '关闭'}</Button>
          <Button size="sm" variant={fingerWriting ? 'secondary' : 'ghost'} className="w-full justify-start"
            aria-pressed={fingerWriting}
            disabled={gestureActive}
            onClick={() => updateFingerWriting(!fingerWriting)}
          >手指书写 {fingerWriting ? '开启' : '关闭'}</Button>
        </div>}
      </div>

      <div className="relative">
        <Button
          size="sm"
          variant={tool === 'eraser' ? 'secondary' : 'ghost'}
          disabled={!activeSession || saving || Boolean(parsed.error) || gestureActive}
          aria-pressed={tool === 'eraser'}
          aria-expanded={eraserPanelOpen}
          onClick={() => {
            setTool('eraser')
            setEraserPoint(null)
            setEraserPanelOpen((open) => !open)
            setBrushPanelOpen(false)
          }}
        >
          <Eraser className="size-4" aria-hidden />橡皮
        </Button>
        {eraserPanelOpen && <div
          role="dialog"
          aria-label="橡皮设置"
          className="absolute right-0 top-10 z-20 w-56 space-y-1.5 rounded-ctl border border-border bg-bg p-2 shadow-card"
        >
          <Button
            size="sm"
            variant={eraserMode === 'partial' ? 'secondary' : 'ghost'}
            className="w-full justify-start"
            aria-pressed={eraserMode === 'partial'}
            onClick={() => {
              setTool('eraser')
              setEraserMode('partial')
            }}
          >
            局部擦除
          </Button>
          <Button
            size="sm"
            variant={eraserMode === 'whole' ? 'secondary' : 'ghost'}
            className="w-full justify-start"
            aria-pressed={eraserMode === 'whole'}
            onClick={() => {
              setTool('eraser')
              setEraserMode('whole')
            }}
          >
            整笔擦除
          </Button>
          <p className="px-1 pt-1 text-[11px] leading-4 text-text-3">
            局部擦除切断笔迹并保留两侧；整笔擦除命中即删除。
          </p>
        </div>}
      </div>

      <Button
        size="sm"
        variant="ghost"
        disabled={!canUseUndo}
        onClick={undo}
        aria-label="撤销最近一笔"
      >
        <Undo2 className="size-4" aria-hidden />撤销
      </Button>
      <Button
        size="sm"
        variant="ghost"
        disabled={!ink.strokes.length || !activeSession || saving || gestureActive}
        onClick={clearInk}
        aria-label="清空手写卡片"
      >
        <Eraser className="size-4" aria-hidden />清空
      </Button>
    </div>

    <div ref={frameViewportRef} className="w-full">
      <div
        className="relative mr-auto max-w-full"
        data-testid="ink-canvas-frame"
        style={{ width: `${ink.width}px`, aspectRatio: `${ink.width} / ${ink.height}` }}
      >
    <svg
      ref={svgRef}
      className="block h-full w-full touch-none rounded-ctl border border-border bg-white"
      data-testid="ink-canvas"
      role="img"
      aria-label="手写画布"
      aria-disabled={disabled}
      viewBox={`${viewBox.x} ${viewBox.y} ${viewBox.width} ${viewBox.height}`}
      style={{ pointerEvents: disabled ? 'none' : undefined, cursor: 'crosshair' }}
      onPointerDown={beginGesture}
      onPointerMove={continueGesture}
      onPointerLeave={() => {
        if (gestureRef.current?.kind !== 'erase') setEraserPoint(null)
      }}
      onPointerUp={handleSvgPointerUp}
      onPointerCancel={handleSvgPointerCancel}
      onLostPointerCapture={handleSvgPointerLostCapture}
    >
      <rect width={ink.width} height={ink.height} fill="#fff" />
      {ink.strokes.map((stroke, index) => <InkStrokeView
        key={ink.strokeIds[index] ?? index}
        stroke={stroke}
        strokeId={ink.strokeIds[index]}
      />)}
      {activePoints.length > 0 && <InkStrokeView
        stroke={{ points: activePoints, color: activeStyle.color, width: activeStyle.width,
          pressureEnabled: activeStyle.pressureEnabled }}
      />}
      {eraserPoint && <circle
        cx={eraserPoint.x}
        cy={eraserPoint.y}
        r={ERASER_RADIUS}
        fill="none"
        stroke="#64748b"
        strokeWidth={Math.max(1, viewBox.width / ink.width)}
        strokeDasharray="4 3"
        pointerEvents="none"
      />}
    </svg>
    <button type="button" aria-label="调整手写卡片尺寸"
      disabled={!activeSession || saving || gestureActive || Boolean(parsed.error)}
      className="absolute bottom-0 right-0 z-10 size-11 cursor-se-resize touch-none rounded-tl-ctl border-l border-t border-border bg-bg/90 text-text-2 shadow-card disabled:cursor-not-allowed"
      onPointerDown={beginResize} onPointerMove={handleResizePointerMove}
      onPointerUp={handleResizePointerUp} onPointerCancel={handleResizePointerCancel}
      onLostPointerCapture={handleResizePointerLostCapture}>⤡</button>
      </div>
    </div>

    <div className="flex flex-wrap items-center gap-2 text-[11px] text-text-3">
      <span>{ink.strokes.length} 笔</span>
      <span aria-hidden>·</span>
      <span data-testid="ink-size" aria-live="polite">宽 {formatInkSize(ink.width)} × 高 {formatInkSize(ink.height)}</span>
      <span aria-hidden>·</span>
      <span>中键拖动平移，滚轮缩放</span>
      <div className="ml-auto flex flex-wrap items-center gap-1" role="toolbar" aria-label="手写卡片查看工具">
        <Button size="sm" variant={tool === 'move' ? 'secondary' : 'ghost'}
          aria-pressed={tool === 'move'} aria-label="移动手写卡片" disabled={!activeSession || saving || gestureActive}
          onClick={() => { setTool('move'); setEraserPoint(null); setBrushPanelOpen(false); setEraserPanelOpen(false) }}>
          <Move className="size-4" aria-hidden />移动
        </Button>
        <Button size="sm" variant="ghost" aria-label="缩小手写卡片"
          disabled={!activeSession || saving || gestureActive}
          onClick={() => zoomView(1.25)}><ZoomOut className="size-4" aria-hidden />缩小</Button>
        <Button size="sm" variant="ghost" aria-label="放大手写卡片"
          disabled={!activeSession || saving || gestureActive}
          onClick={() => zoomView(0.8)}><ZoomIn className="size-4" aria-hidden />放大</Button>
        <Button size="sm" variant="ghost" aria-label="手写卡片 100%"
          disabled={!activeSession || saving || gestureActive} onClick={showActualSize}>100%</Button>
        <Button size="sm" variant="ghost" aria-label="适宽显示手写卡片"
          disabled={!activeSession || saving || gestureActive}
          onClick={() => applyViewBox({ x: 0, y: 0, width: safeInkRenderDimension(ink.width), height: safeInkRenderDimension(ink.height) })}>适宽</Button>
      </div>
    </div>

    {parsed.error && <InlineAlert tone="crit" title="手写数据无法安全编辑">{parsed.error}</InlineAlert>}
    {error && !parsed.error && <InlineAlert tone="crit" title="未保存">{error}</InlineAlert>}
    <div className="flex flex-wrap justify-end gap-2">
      <Button size="sm" variant="ghost" disabled={!activeSession || gestureActive} onClick={() => {
        if (sessionIsActive()) onCancel()
      }}><X className="size-4" aria-hidden />取消</Button>
      <Button
        size="sm"
        variant="primary"
        loading={saving}
        disabled={Boolean(parsed.error) || !activeSession || gestureActive}
        onClick={() => void save()}
      >
        <Check className="size-4" aria-hidden />保存手写
      </Button>
    </div>
  </Card>
}

export function InkStrokeView({ stroke, strokeId }: { stroke: InkStroke; strokeId?: string }) {
  const first = stroke.points[0]
  if (!first) return null
  if (stroke.points.length === 1) {
    if (stroke.pressureEnabled) return <circle
      data-stroke-id={strokeId} cx={first.x} cy={first.y}
      r={inkStrokeRadius(stroke, first.pressure)} fill={stroke.color}
    />
    return <circle
      data-stroke-id={strokeId}
      cx={first.x}
      cy={first.y}
      r={inkStrokeRadius(stroke, first.pressure)}
      fill={stroke.color}
    />
  }
  const path = stroke.points.map((point, index) => `${index ? 'L' : 'M'} ${point.x} ${point.y}`).join(' ')
  if (!stroke.pressureEnabled) return <path
    data-stroke-id={strokeId}
    d={path}
    fill="none"
    stroke={stroke.color}
    strokeWidth={stroke.width}
    strokeLinecap="round"
    strokeLinejoin="round"
  />
  return <g data-stroke-id={strokeId} fill={stroke.color}>
    <path d={path} fill="none" stroke={stroke.color} strokeWidth={stroke.width}
      strokeLinecap="round" strokeLinejoin="round" opacity="0" />
    {stroke.points.slice(1).map((point, index) => {
      const previous = stroke.points[index]!
      const dx = point.x - previous.x
      const dy = point.y - previous.y
      const distance = Math.hypot(dx, dy)
      if (!distance) return <circle key={index} cx={point.x} cy={point.y} r={inkStrokeRadius(stroke, point.pressure)} />
      const nx = -dy / distance
      const ny = dx / distance
      const firstRadius = inkStrokeRadius(stroke, previous.pressure)
      const secondRadius = inkStrokeRadius(stroke, point.pressure)
      const outline = 'M ' + (previous.x + nx * firstRadius) + ' ' + (previous.y + ny * firstRadius) +
        ' L ' + (point.x + nx * secondRadius) + ' ' + (point.y + ny * secondRadius) +
        ' L ' + (point.x - nx * secondRadius) + ' ' + (point.y - ny * secondRadius) +
        ' L ' + (previous.x - nx * firstRadius) + ' ' + (previous.y - ny * firstRadius) + ' Z'
      return <path key={index} d={outline} />
    })}
    {stroke.points.map((point, index) => <circle key={'cap-' + index} cx={point.x} cy={point.y} r={inkStrokeRadius(stroke, point.pressure)} />)}
  </g>
}

function parseInk(value?: Record<string, unknown>): { ink: InkDocument; error: string } {
  if (!value) return { ink: { ...DEFAULT_INK, strokes: [], strokeIds: [], strokeStyles: [] }, error: '' }
  try {
    return { ink: parseInkDocument(value), error: '' }
  } catch (failure) {
    return {
      ink: { ...DEFAULT_INK, strokes: [], strokeIds: [], strokeStyles: [] },
      error: failure instanceof Error ? failure.message : '手写数据格式无效',
    }
  }
}

function readBrushPreference(): BrushPreference {
  const saved = getJSON<unknown>(STORAGE_KEYS.inkBrushPreference, null)
  if (!isRecord(saved) || (saved.pressureEnabled !== undefined && typeof saved.pressureEnabled !== 'boolean')) {
    return { ...DEFAULT_BRUSH }
  }
  const color = BRUSH_COLORS.find((option) => option.color === saved.color)?.color
  const width = BRUSH_WIDTHS.find((option) => option.width === saved.width)?.width
  if (!color || width === undefined) return { ...DEFAULT_BRUSH }
  return { color, width, pressureEnabled: saved.pressureEnabled ?? true }
}

function readFingerWriting(): boolean {
  return getJSON<unknown>(STORAGE_KEYS.inkFingerWritingPreference, false) === true
}

function maximumStrokeRadius(stroke: InkStroke) {
  return inkStrokeRadius(stroke, 1)
}

function minimumInkSize(ink: InkDocument): { width: number; height: number } {
  let right = 0
  let bottom = 0
  for (const stroke of ink.strokes) {
    const radius = maximumStrokeRadius(stroke)
    for (const point of stroke.points) {
      right = Math.max(right, point.x + radius)
      bottom = Math.max(bottom, point.y + radius)
    }
  }
  return {
    width: clamp(Math.ceil(right + INK_RESIZE_GUTTER), MIN_INK_WIDTH, MAX_INK_WIDTH),
    height: clamp(Math.ceil(bottom + INK_RESIZE_GUTTER), MIN_INK_HEIGHT, MAX_INK_HEIGHT),
  }
}

function formatInkSize(value: number): string {
  return Number.isInteger(value) ? String(value) : String(Number(value.toFixed(1)))
}

function finiteResizeDimension(start: number, delta: number): number {
  const next = start + delta
  return Number.isFinite(next) ? next : start
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function clamp(value: number, minimum: number, maximum: number) {
  return Math.max(minimum, Math.min(maximum, value))
}
