import {
  forwardRef,
  useCallback,
  useEffect,
  useImperativeHandle,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from 'react'
import {
  EditorContent,
  NodeViewContent,
  NodeViewWrapper,
  ReactNodeViewRenderer,
  useEditor,
  type NodeViewProps,
} from '@tiptap/react'
import {
  Extension as TiptapExtension,
  Node as TiptapNode,
  createNodeFromContent,
  type Editor,
} from '@tiptap/core'
import { Image } from '@tiptap/extension-image'
import { Table, TableCell, TableHeader, TableRow } from '@tiptap/extension-table'
import TaskItem from '@tiptap/extension-task-item'
import TaskList from '@tiptap/extension-task-list'
import {
  Fragment,
  type Attrs,
  type Node as ProseMirrorNode,
  type NodeType,
} from '@tiptap/pm/model'
import { EditorState, TextSelection } from '@tiptap/pm/state'
import type { Step } from '@tiptap/pm/transform'
import { closeHistory } from '@tiptap/pm/history'
import StarterKit from '@tiptap/starter-kit'
import { Markdown } from 'tiptap-markdown'
import {
  Bold,
  Code2,
  Camera,
  Eye,
  EyeOff,
  Heading2,
  ImagePlus,
  Italic,
  List,
  ListOrdered,
  ListTodo,
  Mic,
  PenLine,
  Pencil,
  Redo2,
  Quote,
  Trash2,
  Undo2,
  Clipboard,
  Copy,
  Scissors,
  ZoomIn,
  RotateCcw,
  Table2,
} from 'lucide-react'
import type {
  KeyboardEvent as ReactKeyboardEvent,
  MouseEvent as ReactMouseEvent,
  PointerEvent as ReactPointerEvent,
} from 'react'
import { Button, Label, StatusBadge } from '@/components/ui'
import { cn } from '@/lib/utils'
import { InkCanvasEditor, InkStrokeView, type InkDocument } from './ink-canvas-editor'
import { PhotoImageEditor } from './photo-image-editor'
import { parseInkDocument, safeInkRenderDimension } from './ink-document'
import { NoteRecordingPlayer, type NoteRecordingPlayerProps } from './note-recording-player'
import {
  createMaterialId,
  isExistingInkBlock,
  type MaterialDraftBlock,
  type PreservedMaterialFile,
  type SupportedPhotoMime,
} from './material-model'
import {
  createNativeNoteDiagnosticCorrelationId,
  recordNativeNoteDiagnostic,
} from './native-note-diagnostics'

const PHOTO_MIMES = new Set<string>(['image/jpeg', 'image/png', 'image/webp'])
const MAX_PHOTO_BYTES = 32 * 1024 * 1024
const BODY_LABEL = '笔记正文'
const EMPTY_MATERIAL_PREVIEW = 'data:image/gif;base64,R0lGODlhAQABAAD/ACwAAAAAAQABAAACADs='

const NoteDocument = TiptapNode.create({
  name: 'doc',
  topNode: true,
  content: '(markdownBlock | nativeNoteMaterial)+',
})

interface MaterialNodeOptions {
  resolveBlock: (blockId: string, contentRevision: string) => MaterialDraftBlock | undefined
  resolveRecording: (recordingId: string) => unknown | undefined
  resolveRecordingFiles: (recordingId: string) => PreservedMaterialFile[]
  loadRecordingFile?: NoteRecordingPlayerProps['loadFile']
  resolveMaterialSearch: (blockId: string) => MaterialSearchDecoration | null
  subscribeMaterialSearch: (listener: () => void) => () => void
  resolveInkEditor: (blockId: string) => ActiveInkEditor | null
  subscribeInkEditor: (listener: () => void) => () => void
  hasCopiedPhoto: () => boolean
  canRetryInk: () => boolean
  isEditorEditable: () => boolean
  onEditInk: (blockId: string) => void
  onSaveInk: (blockId: string, ink: Record<string, unknown>, bytes: Uint8Array) => void
  onCancelInk: (blockId: string) => void
  onRetryInk: (blockId: string) => Promise<Extract<MaterialDraftBlock, { kind: 'ink' }> | undefined>
  onInkPendingChange: (pending: boolean) => void
  onError: (message: string) => void
  onChange: () => void
  showTechnicalDetails: () => boolean
  onPhotoAction: (action: PhotoAction) => void
}

type PhotoAction =
  | { type: 'copy' | 'cut' | 'paste' | 'clipboard' | 'restore' | 'delete'; blockId: string }
  | { type: 'edit'; blockId: string; bytes: Uint8Array; mimeType: SupportedPhotoMime }
  | { type: 'resize'; blockId: string; width: number }

interface MaterialSearchDecoration {
  field: 'image' | 'handwriting'
  sourceId: string
  versionId: string | null
  evidenceId: string | null
  status: 'found' | 'unavailable'
  excerpt: Array<{ text: string; hit: boolean }> | null
  indexLabel: string
}

interface EditorSelectionPoint {
  from: number
  to: number
}

interface PendingPhotoInsertion {
  position: number
  deleted: boolean
}

interface ActiveInkEditor {
  blockId: string
  ink: Record<string, unknown>
  sessionId: string
  isNew: boolean
  insertionPoint: number
  contentRevision: string
  rollbackDraftInsertion?: () => void
}

interface MarkdownStorage {
  serializer: { serialize: (node: ProseMirrorNode) => string }
  parser: { parse: (markdown: string) => string }
}

export interface ContinuousMaterialEditorHandle {
  getBlocks: () => MaterialDraftBlock[]
  getMarkdownPreview: () => string
  markInkPreviewsSynced: (savedBlocks: MaterialDraftBlock[]) => void
  resetLocalHistory: () => void
  focus: () => void
}

interface ContinuousMaterialEditorProps {
  initialBlocks: MaterialDraftBlock[]
  editable: boolean
  showVersionDetails: boolean
  isSessionActive: () => boolean
  onDirty: () => void
  onContentStateChange: (hasContent: boolean) => void
  onInkEditorChange: (open: boolean) => void
  onInkPendingChange: (pending: boolean) => void
  onRetryInk?: (blockId: string) => Promise<Extract<MaterialDraftBlock, { kind: 'ink' }> | undefined>
  onBlocksChange?: (blocks: MaterialDraftBlock[]) => void
  recordings?: unknown[]
  recordingFiles?: PreservedMaterialFile[]
  loadRecordingFile?: NoteRecordingPlayerProps['loadFile']
  onError: (message: string) => void
  sharedHistoryCanUndo?: boolean
  sharedHistoryCanRedo?: boolean
  sharedHistoryEnabled?: boolean
  sharedHistoryBusy?: boolean
  onSharedHistoryUndo?: () => void
  onSharedHistoryRedo?: () => void
  searchHitBlockId?: string | null
  searchMaterial?: MaterialSearchDecoration | null
}

const MarkdownBlock = TiptapNode.create({
  name: 'markdownBlock',
  group: 'block',
  content: 'block+',
  defining: true,
  isolating: true,
  addAttributes() {
    return {
      blockId: {
        default: null,
        parseHTML: (element) => element.getAttribute('data-pim-markdown-block-id'),
        renderHTML: (attributes) => ({ 'data-pim-markdown-block-id': attributes.blockId }),
      },
      sourceMode: {
        default: false,
        parseHTML: (element) => element.getAttribute('data-pim-markdown-source') === 'true',
        renderHTML: (attributes) => attributes.sourceMode ? { 'data-pim-markdown-source': 'true' } : {},
      },
    }
  },
  parseHTML() {
    return [{ tag: 'div[data-pim-markdown-block-id]' }]
  },
  renderHTML({ HTMLAttributes }) {
    return ['div', { ...HTMLAttributes, class: 'native-note-markdown-block' }, 0]
  },
  addNodeView() {
    return ReactNodeViewRenderer(MarkdownBlockView)
  },
  addStorage() {
    return {
      markdown: {
        serialize(
          state: { renderContent: (node: ProseMirrorNode) => void },
          node: ProseMirrorNode,
        ) {
          state.renderContent(node)
        },
      },
    }
  },
})

function MarkdownBlockView({ node }: NodeViewProps) {
  const sourceMode = node.attrs.sourceMode === true
  return <NodeViewWrapper
    className={cn('native-note-markdown-block', sourceMode && 'rounded-ctl border border-info-border bg-info-soft/30 px-3 py-2')}
    data-pim-markdown-block-id={String(node.attrs.blockId ?? '')}
    data-pim-markdown-source={sourceMode ? 'true' : undefined}
  >
    {sourceMode && <div contentEditable={false} className="mb-2 text-[11px] font-medium text-text-3">
      Markdown 源码保留模式
    </div>}
    <NodeViewContent
      as="div"
      aria-label={sourceMode ? 'Markdown 源码保留块' : undefined}
      data-testid={sourceMode ? 'markdown-source-block' : undefined}
      className={sourceMode ? 'whitespace-pre-wrap break-words [&>p]:my-1' : undefined}
    />
  </NodeViewWrapper>
}

const MaterialNode = TiptapNode.create<MaterialNodeOptions>({
  name: 'nativeNoteMaterial',
  group: 'block',
  atom: true,
  selectable: true,
  draggable: false,
  addOptions() {
    return {
      resolveBlock: () => undefined,
      resolveRecording: () => undefined,
      resolveRecordingFiles: () => [],
      resolveMaterialSearch: () => null,
      subscribeMaterialSearch: () => () => undefined,
      resolveInkEditor: () => null,
      subscribeInkEditor: () => () => undefined,
      hasCopiedPhoto: () => false,
      canRetryInk: () => false,
      isEditorEditable: () => false,
      onEditInk: () => undefined,
      onSaveInk: () => undefined,
      onCancelInk: () => undefined,
      onRetryInk: async () => undefined,
      onInkPendingChange: () => undefined,
      onError: () => undefined,
      onChange: () => undefined,
      showTechnicalDetails: () => false,
      onPhotoAction: () => undefined,
    }
  },
  addAttributes() {
    return {
      blockId: {
        default: null,
        parseHTML: (element) => element.getAttribute('data-pim-material-id'),
        renderHTML: (attributes) => ({ 'data-pim-material-id': attributes.blockId }),
      },
      kind: {
        default: 'photo',
        parseHTML: (element) => element.getAttribute('data-pim-material-kind') ?? 'photo',
        renderHTML: (attributes) => ({ 'data-pim-material-kind': attributes.kind }),
      },
      revision: {
        default: 0,
        rendered: false,
      },
      contentRevision: { default: 'initial', rendered: false },
      draftOnly: { default: false, rendered: false },
      displayWidth: { default: null, rendered: false },
    }
  },
  parseHTML() {
    return [{ tag: 'div[data-pim-material-id]' }]
  },
  renderHTML({ HTMLAttributes }) {
    return ['div', HTMLAttributes]
  },
  addNodeView() {
    return ReactNodeViewRenderer(MaterialNodeView)
  },
  addStorage() {
    return {
      markdown: {
        serialize() {
          // 材料链接由 buildMaterialBundle 按块顺序统一生成。
        },
      },
    }
  },
})

function MaterialNodeView({ node, extension, editor, selected }: NodeViewProps) {
  const options = extension.options as MaterialNodeOptions
  const [, refreshSearch] = useState(0)
  useLayoutEffect(() => options.subscribeMaterialSearch(() => refreshSearch((value) => value + 1)), [options])
  const blockId = String(node.attrs.blockId ?? '')
  const [, refreshInkEditor] = useState(0)
  useLayoutEffect(() => options.subscribeInkEditor(() => refreshInkEditor((value) => value + 1)), [options])
  const contentRevision = String(node.attrs.contentRevision ?? 'initial')
  const block = options.resolveBlock(blockId, contentRevision)
  const existingInkBlock = block?.kind === 'ink' && isExistingInkBlock(block) ? block : null
  const activeInkEditor = options.resolveInkEditor(blockId)
  const search = options.resolveMaterialSearch(blockId)
  const materialOrdinal = getMaterialOrdinal(editor, blockId)
  const documentOrdinal = getDocumentOrdinal(editor, blockId)
  const imageUrl = useObjectUrl(block)
  const vectorPreview = existingInkBlock?.recoveryStage === 'preview'
    ? safeInkPreview(existingInkBlock.ink)
    : null
  const unavailableInkDimensions = block?.kind === 'ink'
    ? safeInkDimensions(block.ink)
    : null
  const editable = options.isEditorEditable() &&
    (!activeInkEditor || activeInkEditor.blockId === blockId)
  const [menuOpen, setMenuOpen] = useState(false)
  const [largeViewOpen, setLargeViewOpen] = useState(false)
  const [photoEditOpen, setPhotoEditOpen] = useState(false)
  const [deleteConfirmOpen, setDeleteConfirmOpen] = useState(false)
  const [retryingInk, setRetryingInk] = useState(false)
  const holdTimerRef = useRef<number | null>(null)
  const holdStartRef = useRef<{ pointerId: number; x: number; y: number } | null>(null)
  const storedWidth = Number(node.attrs.displayWidth) > 0 ? Number(node.attrs.displayWidth) : null
  const [displayWidth, setDisplayWidth] = useState(storedWidth ?? 640)
  const [widthEditing, setWidthEditing] = useState(false)
  const sizingRef = useRef(false)
  const widthAtStartRef = useRef<number | null>(storedWidth)
  const canPastePhoto = options.hasCopiedPhoto()

  useEffect(() => {
    if (!sizingRef.current && !widthEditing) setDisplayWidth(storedWidth ?? 640)
  }, [storedWidth, widthEditing])

  if (node.attrs.draftOnly && !activeInkEditor) return <NodeViewWrapper className="hidden" contentEditable={false} />

  if (!block || block.kind === 'markdown') {
    return <NodeViewWrapper className="my-4 rounded-ctl border border-crit-border bg-crit-soft p-3 text-xs text-crit" contentEditable={false}>
      正文材料未载入，已停止静默丢弃。请刷新后重试。
    </NodeViewWrapper>
  }

  if (block.kind === 'audio') {
    const recording = options.resolveRecording(block.recordingId)
    const recordingFiles = options.resolveRecordingFiles(block.recordingId)
    return <NodeViewWrapper
      className={cn(
        'my-4 flex items-center gap-3 rounded-ctl border bg-bg px-4 py-3',
        selected ? 'border-primary ring-2 ring-primary-ring' : 'border-border',
      )}
      data-pim-material-id={block.id}
      data-pim-material-kind="audio"
      data-material-block-id={block.id}
      data-audio-recording-id={block.recordingId}
      contentEditable={false}
    >
      <span className="grid size-10 shrink-0 place-items-center rounded-full bg-primary-soft text-primary">
        <Mic className="size-5" aria-hidden />
      </span>
      <div className="min-w-0">
        <p className="text-sm font-medium text-text-1">录音材料</p>
        <p className="mt-0.5 truncate text-xs text-text-3">{getRecordingLabel(recording, block.recordingId)}</p>
        {options.showTechnicalDetails() && <p className="mono mt-0.5 break-all text-[10px] text-text-4">{block.id}</p>}
      </div>
      <StatusBadge className="ml-auto shrink-0" tone="info" dot={false}>原始录音</StatusBadge>
      <div className="basis-full">
        <NoteRecordingPlayer recordingId={block.recordingId} files={recordingFiles}
          recordingNumber={materialOrdinal ?? undefined} loadFile={options.loadRecordingFile} />
      </div>
    </NodeViewWrapper>
  }

  const isPersisted = 'sha256' in block
  const clearHoldTimer = () => {
    if (holdTimerRef.current !== null) window.clearTimeout(holdTimerRef.current)
    holdTimerRef.current = null
    holdStartRef.current = null
  }
  const commitDisplayWidth = () => {
    sizingRef.current = false
    setWidthEditing(false)
    if (displayWidth === (widthAtStartRef.current ?? 640)) {
      widthAtStartRef.current = displayWidth
      return
    }
    widthAtStartRef.current = displayWidth
    options.onPhotoAction({ type: 'resize', blockId: block.id, width: displayWidth })
  }
  const retryInk = async () => {
    if (retryingInk) return
    setRetryingInk(true)
    try {
      await options.onRetryInk(block.id)
    } catch (failure) {
      options.onError(failure instanceof Error ? failure.message : '手写原稿恢复失败')
    } finally {
      setRetryingInk(false)
    }
  }
  return <NodeViewWrapper
      className={cn(
      'relative my-4 overflow-hidden rounded-ctl border bg-bg',
      selected || search?.status === 'found' ? 'border-primary ring-2 ring-primary-ring' : 'border-border',
    )}
    data-pim-material-id={block.id}
    data-pim-material-kind={block.kind}
    data-material-block-id={block.id}
    tabIndex={search ? -1 : undefined}
    data-photo-placement={block.kind === 'photo' ? block.placement ?? 'inline' : undefined}
    data-photo-block-id={block.kind === 'photo' ? block.id : undefined}
    data-photo-asset-id={block.kind === 'photo' ? block.assetId : undefined}
    data-search-source-id={search?.sourceId}
    data-search-source-version={search?.versionId ?? undefined}
    data-search-source-evidence={search?.evidenceId ?? undefined}
    data-search-hit={search?.status === 'found' ? search.field : undefined}
    data-search-highlight={search?.status === 'found' ? 'material' : undefined}
    data-search-material-status={search?.status}
    onContextMenu={(event: ReactMouseEvent<HTMLDivElement>) => {
      if (block.kind !== 'photo') return
      event.preventDefault()
      setMenuOpen(true)
    }}
    onPointerDown={(event: ReactPointerEvent<HTMLDivElement>) => {
      if (event.pointerType !== 'touch' || !editable || block.kind !== 'photo') return
      clearHoldTimer()
      holdStartRef.current = { pointerId: event.pointerId, x: event.clientX, y: event.clientY }
      holdTimerRef.current = window.setTimeout(() => {
        if (block.kind === 'photo') setMenuOpen(true)
      }, 550)
    }}
    onPointerMove={(event: ReactPointerEvent<HTMLDivElement>) => {
      const start = holdStartRef.current
      if (!start || start.pointerId !== event.pointerId) return
      if (Math.hypot(event.clientX - start.x, event.clientY - start.y) > 8) clearHoldTimer()
    }}
    onPointerUp={clearHoldTimer}
    onPointerCancel={clearHoldTimer}
    onPointerLeave={clearHoldTimer}
    onKeyDown={(event: ReactKeyboardEvent<HTMLDivElement>) => {
      if (event.key !== 'Escape') return
      setMenuOpen(false)
      setDeleteConfirmOpen(false)
      setLargeViewOpen(false)
    }}
    contentEditable={false}
  >
    {block.bytes.length > 0
      ? <img
          src={imageUrl || EMPTY_MATERIAL_PREVIEW}
          alt={`${block.kind === 'photo' ? '正文照片' : '手写卡片'}${documentOrdinal === null ? '' : ` ${documentOrdinal}`}`}
          aria-busy={!imageUrl}
          className="mx-auto max-h-[min(58vh,34rem)] max-w-full object-contain"
          style={widthEditing || storedWidth !== null ? { width: `${displayWidth}px` } : undefined}
        />
      : vectorPreview
        ? <svg
            role="img"
            aria-label="原稿笔迹预览"
            viewBox={'0 0 ' + vectorPreview.width + ' ' + vectorPreview.height}
            preserveAspectRatio="xMidYMid meet"
            className="mx-auto block h-auto max-h-[min(58vh,34rem)] max-w-full bg-white"
            style={{ width: displayWidth + 'px', aspectRatio: vectorPreview.width / vectorPreview.height }}
          >
            {vectorPreview.strokes.map((stroke, index) => <InkStrokeView
              key={vectorPreview.strokeIds[index]}
              stroke={stroke}
              strokeId={vectorPreview.strokeIds[index]}
            />)}
          </svg>
        : <div
            data-testid={block.kind === 'ink' ? 'ink-preview-unavailable' : undefined}
            className={cn(
              'grid max-w-full place-items-center bg-surface text-xs text-text-3',
              !unavailableInkDimensions && 'min-h-32',
            )}
            style={unavailableInkDimensions
              ? { width: displayWidth, aspectRatio: unavailableInkDimensions.width / unavailableInkDimensions.height }
              : undefined}
          >材料预览不可用，原稿仍保留</div>}
    <div className="flex flex-wrap items-center gap-2 border-t border-divider px-3 py-2">
      <div className="min-w-0">
        <p className="text-xs font-medium text-text-1">{block.kind === 'photo' ? '正文照片' : '手写卡片'}</p>
        {options.showTechnicalDetails() && (
          <p className="mono mt-0.5 break-all text-[10px] text-text-4">{block.id}</p>
        )}
      </div>
      <StatusBadge className="ml-auto" tone={block.kind === 'photo' ? 'info' : 'neutral'} dot={false}>
        {block.kind === 'photo'
          ? (isPersisted ? '原始照片' : '待保存照片')
          : existingInkBlock?.previewNeedsSync
            ? '预览待同步'
            : (isPersisted ? '可编辑手写原稿' : '待保存手写')}
      </StatusBadge>
      {block.kind === 'ink' && (
        <Button
          size="sm"
          variant="ghost"
          aria-label={materialOrdinal === null ? '编辑手写卡片' : `编辑手写卡片 ${materialOrdinal}`}
          disabled={!editable || existingInkBlock?.recoveryReadOnly === true || existingInkBlock?.recoveryStage === 'original'}
          onClick={() => options.onEditInk(block.id)}
        >
          <PenLine className="size-3.5" aria-hidden />编辑手写
        </Button>
      )}
      {block.kind === 'photo' && menuOpen && <div
        role="menu" aria-label="照片操作"
        className="absolute right-3 top-12 z-20 flex max-w-[calc(100%-1.5rem)] flex-wrap gap-1 rounded-ctl border border-border bg-bg p-2 shadow-card"
        onPointerDown={(event) => event.stopPropagation()}
      >
        <Button role="menuitem" size="sm" variant="ghost" onClick={() => { setLargeViewOpen(true); setMenuOpen(false) }}><ZoomIn className="size-3.5" aria-hidden />查看大图</Button>
        <Button role="menuitem" size="sm" variant="ghost" disabled={!editable} onClick={() => { setPhotoEditOpen(true); setMenuOpen(false) }}><Pencil className="size-3.5" aria-hidden />裁剪或圈画</Button>
        <Button role="menuitem" size="sm" variant="ghost" onClick={() => { options.onPhotoAction({ type: 'copy', blockId: block.id }); setMenuOpen(false) }}><Copy className="size-3.5" aria-hidden />复制</Button>
        <Button role="menuitem" size="sm" variant="ghost" disabled={!editable} onClick={() => { options.onPhotoAction({ type: 'cut', blockId: block.id }); setMenuOpen(false) }}><Scissors className="size-3.5" aria-hidden />剪切</Button>
        <Button role="menuitem" size="sm" variant="ghost" onClick={() => { options.onPhotoAction({ type: 'clipboard', blockId: block.id }); setMenuOpen(false) }}><Clipboard className="size-3.5" aria-hidden />复制图片</Button>
        {block.originalBytes && <Button role="menuitem" size="sm" variant="ghost" disabled={!editable} onClick={() => { options.onPhotoAction({ type: 'restore', blockId: block.id }); setMenuOpen(false) }}><RotateCcw className="size-3.5" aria-hidden />恢复原图</Button>}
        <Button role="menuitem" size="sm" variant="ghost" disabled={!editable || !canPastePhoto}
          onClick={() => { options.onPhotoAction({ type: 'paste', blockId: block.id }); setMenuOpen(false) }}>
          <Clipboard className="size-3.5" aria-hidden />在此粘贴
        </Button>
        <Button role="menuitem" size="sm" variant="danger-soft" disabled={!editable} onClick={() => {
          setDeleteConfirmOpen(true)
          setMenuOpen(false)
        }}><Trash2 className="size-3.5" aria-hidden />删除</Button>
        <label className="flex items-center gap-2 px-2 text-xs text-text-2">显示宽度
          <input aria-label="照片显示宽度" type="range" min="80" max="2048" step="20"
            value={displayWidth}
            onPointerDown={() => { sizingRef.current = true; setWidthEditing(true); widthAtStartRef.current = storedWidth }}
            onFocus={() => { sizingRef.current = true; setWidthEditing(true); widthAtStartRef.current = storedWidth }}
            onChange={(event) => setDisplayWidth(Number(event.target.value))}
            onPointerUp={commitDisplayWidth}
            onPointerCancel={() => { sizingRef.current = false; setWidthEditing(false); setDisplayWidth(widthAtStartRef.current ?? 640) }}
            onKeyUp={commitDisplayWidth}
            onBlur={commitDisplayWidth}
            disabled={!editable} />
        </label>
        <Button role="menuitem" size="sm" variant="ghost" onClick={() => setMenuOpen(false)}>完成</Button>
      </div>}
    </div>
    {largeViewOpen && <div
      role="dialog" aria-modal="true" aria-label="照片大图"
      className="fixed inset-0 z-[100] grid place-items-center bg-black/90 p-4"
      onClick={() => setLargeViewOpen(false)}
      onKeyDown={(event) => { if (event.key === 'Escape') setLargeViewOpen(false) }}
    >
      <Button className="absolute right-4 top-4" size="sm" variant="secondary" onClick={() => setLargeViewOpen(false)}>关闭</Button>
      <img src={imageUrl || EMPTY_MATERIAL_PREVIEW} alt="照片大图" className="max-h-[90vh] max-w-[95vw] touch-pan-x touch-pan-y object-contain" onClick={(event) => event.stopPropagation()} />
    </div>}
    {block.kind === 'photo' && deleteConfirmOpen && <div
      role="alertdialog"
      aria-modal="true"
      aria-label="确认删除正文照片"
      className="fixed inset-0 z-[120] grid place-items-center bg-black/45 p-4"
      onClick={() => setDeleteConfirmOpen(false)}
    >
      <section
        className="w-full max-w-sm rounded-card border border-border bg-bg p-4 shadow-card"
        onClick={(event) => event.stopPropagation()}
      >
        <h2 className="text-sm font-semibold text-text-1">删除正文照片？</h2>
        <p className="mt-2 text-xs leading-5 text-text-2">照片会从当前正文移除。原始材料仍保留在历史版本中，操作可用撤销恢复。</p>
        <div className="mt-4 flex justify-end gap-2">
          <Button size="sm" variant="ghost" onClick={() => setDeleteConfirmOpen(false)}>取消</Button>
          <Button size="sm" variant="danger-soft" onClick={() => {
            options.onPhotoAction({ type: 'delete', blockId: block.id })
            setDeleteConfirmOpen(false)
          }}>删除照片</Button>
        </div>
      </section>
    </div>}
    {existingInkBlock?.recoveryError && <div className="border-t border-warn-border bg-warn-soft px-3 py-2">
      <p className="text-xs font-medium text-text-1">
        {existingInkBlock.recoveryStage === 'preview' ? '手写预览图暂不可用，正在显示原稿笔迹' : '手写原稿暂不可编辑'}
      </p>
      <p className="mt-1 text-xs text-text-2">{existingInkBlock.recoveryError}</p>
      <Button size="sm" variant="ghost" className="mt-1" disabled={!editable || retryingInk || !options.canRetryInk()}
        loading={retryingInk} onClick={() => void retryInk()}>重试恢复原稿</Button>
    </div>}
    {block.kind === 'ink' && activeInkEditor && <div className="border-t border-divider p-3">
      <InkCanvasEditor
        key={activeInkEditor.sessionId}
        materialId={block.id}
        initialInk={activeInkEditor.ink}
        disabled={!editable}
        isSessionActive={() => editable && options.resolveInkEditor(blockId) !== null}
        onPendingChange={options.onInkPendingChange}
        onDirty={options.onChange}
        onCancel={() => options.onCancelInk(block.id)}
        onSave={(ink, bytes) => options.onSaveInk(block.id, ink, bytes)}
      />
    </div>}
    {block.kind === 'photo' && photoEditOpen && <PhotoImageEditor
      bytes={block.bytes}
      mimeType={block.mimeType}
      onCancel={() => setPhotoEditOpen(false)}
      onDiagnostic={(event) => recordNativeNoteDiagnostic({
        materialId: block.id,
        operation: 'photo-edit',
        ...event,
      })}
      onSave={(bytes, mimeType) => {
        options.onPhotoAction({ type: 'edit', blockId: block.id, bytes, mimeType })
        setPhotoEditOpen(false)
      }}
    />}
    {search?.status === 'found' && search.excerpt && (
      <div data-search-material-excerpt className="border-t border-divider bg-primary/5 px-3 py-2">
        <p className="text-[11px] font-medium text-text-2">
          搜索命中的{search.field === 'image' ? '图片文字' : '手写文字'}
          {search.indexLabel ? ` · ${search.indexLabel}` : ''}
        </p>
        <p className="mt-1 whitespace-pre-wrap text-xs leading-5 text-text-2">
          {search.excerpt.map((segment, index) => segment.hit
            ? <mark key={index} data-search-highlight-term={segment.text} className="rounded-[3px] bg-warn-soft px-0.5 font-semibold text-text-1">{segment.text}</mark>
            : <span key={index}>{segment.text}</span>)}
        </p>
      </div>
    )}
  </NodeViewWrapper>
}

function safeInkPreview(value: Record<string, unknown>): InkDocument | null {
  try {
    return parseInkDocument(value)
  } catch {
    return null
  }
}

function safeInkDimensions(value: Record<string, unknown>): { width: number; height: number } | null {
  const width = value.width
  const height = value.height
  if (typeof width !== 'number' || !Number.isFinite(width) || width < 80 ||
      typeof height !== 'number' || !Number.isFinite(height) || height < 80) return null
  return { width: safeInkRenderDimension(width), height: safeInkRenderDimension(height) }
}

function useObjectUrl(block: MaterialDraftBlock | undefined) {
  const [url, setUrl] = useState('')
  useEffect(() => {
    if (!block || block.kind === 'markdown' || block.kind === 'audio' || !block.bytes.length) {
      setUrl('')
      return
    }
    const bytes = new Uint8Array(block.bytes.buffer, block.bytes.byteOffset, block.bytes.byteLength)
    const next = URL.createObjectURL(new Blob([bytes as BlobPart], {
      type: block.kind === 'photo' ? block.mimeType : 'image/png',
    }))
    setUrl(next)
    return () => URL.revokeObjectURL(next)
  }, [block])
  return url
}

export const ContinuousMaterialEditor = forwardRef<
  ContinuousMaterialEditorHandle,
  ContinuousMaterialEditorProps
>(function ContinuousMaterialEditor({
  initialBlocks,
  editable,
  showVersionDetails,
  isSessionActive,
  onDirty,
  onContentStateChange,
  onInkEditorChange,
  onInkPendingChange,
  onRetryInk,
  onBlocksChange,
  recordings = [],
  recordingFiles = [],
  loadRecordingFile,
  onError,
  sharedHistoryCanUndo = false,
  sharedHistoryCanRedo = false,
  sharedHistoryEnabled = false,
  sharedHistoryBusy = false,
  onSharedHistoryUndo,
  onSharedHistoryRedo,
  searchHitBlockId = null,
  searchMaterial = null,
}: ContinuousMaterialEditorProps, ref) {
  const snapshotsByRevisionRef = useRef(new Map(initialBlocks.map((block) => [
    materialSnapshotKey(block.id, 'initial'),
    block,
  ])))
  const recordingsRef = useRef(recordings)
  const recordingFilesRef = useRef(recordingFiles)
  const recordingFileLoaderRef = useRef(loadRecordingFile)
  const originalIdsRef = useRef(new Set(initialBlocks.map((block) => block.id)))
  const sourceByIdRef = useRef(new Map(initialBlocks.flatMap((block) =>
    block.kind === 'markdown' && block.source ? [[block.id, block.source] as const] : [])))
  const originalMarkdownRef = useRef(new Map(initialBlocks.flatMap((block) =>
    block.kind === 'markdown' ? [[block.id, block.text] as const] : [])))
  const initialContentRef = useRef(new Map<string, string>())
  const initialDocument = useMemo(() => initialBlocks, [initialBlocks])
  const editableRef = useRef(editable)
  const showTechnicalDetailsRef = useRef(showVersionDetails)
  const sessionActiveRef = useRef(isSessionActive)
  const dirtyCallbackRef = useRef(onDirty)
  const errorCallbackRef = useRef(onError)
  const retryInkCallbackRef = useRef(onRetryInk)
  const inkPendingCallbackRef = useRef(onInkPendingChange)
  const contentStateCallbackRef = useRef(onContentStateChange)
  const inkEditorChangeRef = useRef(onInkEditorChange)
  const blocksChangeRef = useRef(onBlocksChange)
  const materialSearchRef = useRef<MaterialSearchDecoration | null>(searchMaterial)
  const materialSearchListenersRef = useRef(new Set<() => void>())
  const lastSelectionRef = useRef<EditorSelectionPoint>({ from: 1, to: 1 })
  const historyActionRef = useRef<{ undo: () => boolean; redo: () => boolean }>({
    undo: () => false,
    redo: () => false,
  })
  const historyShortcuts = useMemo(() => TiptapExtension.create({
    name: 'sharedNoteHistoryShortcuts',
    priority: 1000,
    addKeyboardShortcuts() {
      return {
        'Mod-z': () => historyActionRef.current.undo(),
        'Mod-y': () => historyActionRef.current.redo(),
        'Mod-Shift-z': () => historyActionRef.current.redo(),
      }
    },
  }), [])
  const mountedRef = useRef(false)
  const pendingPhotoInsertionsRef = useRef(new Map<string, PendingPhotoInsertion>())
  const editorRef = useRef<Editor | null>(null)
  const copiedPhotoRef = useRef<Extract<MaterialDraftBlock, { kind: 'photo' }> | null>(null)
  const hasCopiedPhotoRef = useRef(false)
  const clipboardInFlightRef = useRef(new Set<string>())
  const clipboardFailuresRef = useRef(new Map<string, { attempts: number; correlationId: string }>())
  const inkEditorRef = useRef<ActiveInkEditor | null>(null)
  const inkEditorListenersRef = useRef(new Set<() => void>())
  const [inkEditor, setInkEditor] = useState<ActiveInkEditor | null>(null)
  const [hasCopiedPhoto, setHasCopiedPhoto] = useState(false)
  const [preview, setPreview] = useState<string | null>(null)
  const [compatibilityMarkdown, setCompatibilityMarkdown] = useState(() =>
    initialBlocks
      .filter((block): block is Extract<MaterialDraftBlock, { kind: 'markdown' }> => block.kind === 'markdown')
      .map((block) => ({ id: block.id, text: block.text })))
  const bodyEditable = editable && inkEditor === null

  function setActiveInkEditor(next: ActiveInkEditor | null) {
    inkEditorRef.current = next
    setInkEditor(next)
    inkEditorListenersRef.current.forEach((listener) => listener())
  }

  function rememberBlock(block: MaterialDraftBlock, contentRevision = 'initial') {
    snapshotsByRevisionRef.current.set(materialSnapshotKey(block.id, contentRevision), block)
  }

  const resolveBlock = useCallback((blockId: string, contentRevision: string) =>
    snapshotsByRevisionRef.current.get(materialSnapshotKey(blockId, contentRevision)), [])

  useEffect(() => {
    editableRef.current = editable
  }, [editable])
  useEffect(() => {
    showTechnicalDetailsRef.current = showVersionDetails
  }, [showVersionDetails])
  useEffect(() => {
    sessionActiveRef.current = isSessionActive
    dirtyCallbackRef.current = onDirty
    errorCallbackRef.current = onError
    retryInkCallbackRef.current = onRetryInk
    inkPendingCallbackRef.current = onInkPendingChange
    contentStateCallbackRef.current = onContentStateChange
    inkEditorChangeRef.current = onInkEditorChange
    blocksChangeRef.current = onBlocksChange
  }, [isSessionActive, onDirty, onError, onContentStateChange, onInkEditorChange, onInkPendingChange, onRetryInk, onBlocksChange])
  useEffect(() => {
    recordingsRef.current = recordings
  }, [recordings])
  useEffect(() => {
    recordingFilesRef.current = recordingFiles
    recordingFileLoaderRef.current = loadRecordingFile
  }, [loadRecordingFile, recordingFiles])
  useLayoutEffect(() => {
    if (sameMaterialSearch(materialSearchRef.current, searchMaterial)) return
    materialSearchRef.current = searchMaterial
    materialSearchListenersRef.current.forEach((listener) => listener())
  }, [searchMaterial])
  useEffect(() => {
    inkEditorChangeRef.current(Boolean(inkEditor))
  }, [inkEditor])

  const publishBlocks = useCallback((source: Editor) => {
    try {
      const nextBlocks = serializeMaterialBlocks(
        source,
        (blockId, contentRevision) => resolveBlock(blockId, contentRevision),
        originalMarkdownRef.current,
        initialContentRef.current,
        originalIdsRef.current,
        sourceByIdRef.current,
      )
      setCompatibilityMarkdown(nextBlocks.flatMap((block) =>
        block.kind === 'markdown' ? [{ id: block.id, text: block.text }] : []))
      blocksChangeRef.current?.(nextBlocks)
    } catch (failure) {
      errorCallbackRef.current(
        String(failure instanceof Error ? failure.message : '正文序列化失败') + '。当前草稿仍保留在编辑器中。',
      )
    }
  }, [resolveBlock])

  const editor = useEditor({
    extensions: [
      StarterKit.configure({ document: false, trailingNode: false }),
      NoteDocument,
      Image.configure({ inline: false, allowBase64: false }),
      TaskList,
      TaskItem.configure({ nested: true }),
      Table.configure({ resizable: false, renderWrapper: true }),
      TableRow,
      TableHeader,
      TableCell,
      Markdown.configure({ html: true, linkify: false, breaks: false }),
      MarkdownBlock,
      MaterialNode.configure({
        resolveBlock: (blockId: string, contentRevision: string) => resolveBlock(blockId, contentRevision),
        resolveRecording: (recordingId: string) => recordingsRef.current.find((recording) =>
          recordingIdOf(recording) === recordingId),
        // Keep the complete manifest array so the player can use each file's
        // original manifest index when it calls the version file endpoint.
        resolveRecordingFiles: () => recordingFilesRef.current,
        loadRecordingFile: (fileIndex: number, signal: AbortSignal) =>
          recordingFileLoaderRef.current?.(fileIndex, signal) ?? Promise.reject(new Error('录音文件暂不可用')),
        resolveMaterialSearch: (blockId: string) =>
          materialSearchRef.current && (
            materialSearchRef.current.sourceId === `image:${blockId}` ||
            materialSearchRef.current.sourceId === `handwriting:${blockId}`
          )
            ? materialSearchRef.current
            : null,
        subscribeMaterialSearch: (listener: () => void) => {
          materialSearchListenersRef.current.add(listener)
          return () => materialSearchListenersRef.current.delete(listener)
        },
        resolveInkEditor: (blockId: string) => inkEditorRef.current?.blockId === blockId
          ? inkEditorRef.current
          : null,
        subscribeInkEditor: (listener: () => void) => {
          inkEditorListenersRef.current.add(listener)
          return () => inkEditorListenersRef.current.delete(listener)
        },
        isEditorEditable: () => editableRef.current,
        hasCopiedPhoto: () => hasCopiedPhotoRef.current,
        canRetryInk: () => Boolean(retryInkCallbackRef.current),
        showTechnicalDetails: () => showTechnicalDetailsRef.current,
        onError: (message: string) => errorCallbackRef.current(message),
        onChange: () => dirtyCallbackRef.current(),
        onPhotoAction: (action: PhotoAction) => {
          const activeEditor = editorRef.current
          if (!activeEditor) return
          const contentRevision = materialNodeRevision(activeEditor, action.blockId)
          const block = contentRevision ? resolveBlock(action.blockId, contentRevision) : undefined
          if (!activeEditor || !block || block.kind !== 'photo') return
          if (action.type === 'copy' || action.type === 'cut') {
            copiedPhotoRef.current = clonePhotoForNewBlock(block)
            hasCopiedPhotoRef.current = true
            setHasCopiedPhoto(true)
            if (action.type === 'cut' && editableRef.current) {
              deleteMaterialNode(activeEditor, action.blockId)
            }
            return
          }
          if (action.type === 'paste') {
            const copied = copiedPhotoRef.current
            if (!copied || !editableRef.current) return
            const next = clonePhotoForNewBlock(copied)
            rememberBlock(next)
            const targetPosition = materialNodePosition(activeEditor, action.blockId)
            const targetNode = targetPosition < 0 ? null : activeEditor.state.doc.nodeAt(targetPosition)
            insertMaterialBlocks(activeEditor, [next], targetPosition < 0
              ? lastSelectionRef.current.from
              : targetPosition + (targetNode?.nodeSize ?? 0))
            return
          }
          if (action.type === 'clipboard') {
            if (clipboardInFlightRef.current.has(block.id)) return
            clipboardInFlightRef.current.add(block.id)
            void copyPhotoToSystemClipboard(block.bytes, block.mimeType)
              .then(() => {
                const previousFailure = clipboardFailuresRef.current.get(block.id)
                if (!previousFailure) return
                recordNativeNoteDiagnostic({
                  materialId: block.id,
                  operation: 'photo-clipboard',
                  stage: 'clipboard-write',
                  outcome: 'retry-succeeded',
                  attempt: previousFailure.attempts + 1,
                  correlationId: previousFailure.correlationId,
                })
                clipboardFailuresRef.current.delete(block.id)
              })
              .catch((failure: unknown) => {
                const previousFailure = clipboardFailuresRef.current.get(block.id) ?? {
                  attempts: 0,
                  correlationId: createNativeNoteDiagnosticCorrelationId(),
                }
                const diagnostic = { ...previousFailure, attempts: previousFailure.attempts + 1 }
                clipboardFailuresRef.current.set(block.id, diagnostic)
                recordNativeNoteDiagnostic({
                  materialId: block.id,
                  operation: 'photo-clipboard',
                  stage: 'clipboard-write',
                  outcome: 'failed',
                  attempt: diagnostic.attempts,
                  correlationId: diagnostic.correlationId,
                  error: failure instanceof Error ? failure.message : '浏览器未授权',
                })
                errorCallbackRef.current('图片剪贴板不可用：' + (failure instanceof Error ? failure.message : '浏览器未授权'))
              })
              .finally(() => clipboardInFlightRef.current.delete(block.id))
            return
          }
          if (action.type === 'resize') {
            if (editableRef.current) {
              updateMaterialNodeAttributes(activeEditor, action.blockId, { displayWidth: action.width })
            }
            return
          }
          if (action.type === 'delete') {
            if (!editableRef.current) return
            deleteMaterialNode(activeEditor, action.blockId)
            return
          }
          if (action.type === 'edit') {
            if (!editableRef.current) return
            const next = derivePhoto(block, action.bytes, action.mimeType)
            const nextRevision = createMaterialId()
            rememberBlock(next, nextRevision)
            updateMaterialNodeAttributes(activeEditor, action.blockId, { contentRevision: nextRevision })
            return
          }
          if (action.type === 'restore') {
            if (!editableRef.current || !block.originalBytes || !block.originalAssetId || !block.originalMimeType) return
            const restored = restoreOriginalPhoto(block)
            const nextRevision = createMaterialId()
            rememberBlock(restored, nextRevision)
            updateMaterialNodeAttributes(activeEditor, action.blockId, { contentRevision: nextRevision })
          }
        },
        onEditInk: (blockId: string) => {
          const activeEditor = editorRef.current
          if (!activeEditor || !editableRef.current) return
          const contentRevision = materialNodeRevision(activeEditor, blockId)
          if (!contentRevision) return
          const block = resolveBlock(blockId, contentRevision)
          if (!block || block.kind !== 'ink') return
          setActiveInkEditor({
            blockId,
            ink: block.ink,
            sessionId: createMaterialId(),
            isNew: false,
            insertionPoint: 0,
            contentRevision,
          })
        },
        onSaveInk: saveInkInNode,
        onCancelInk: cancelInkEditor,
        onRetryInk: async (blockId: string) => {
          const activeEditor = editorRef.current
          const startingRevision = activeEditor ? materialNodeRevision(activeEditor, blockId) : undefined
          if (!activeEditor || startingRevision === undefined) return undefined
          const recovered = await retryInkCallbackRef.current?.(blockId)
          if (!recovered || activeEditor.isDestroyed || editorRef.current !== activeEditor ||
              materialNodeRevision(activeEditor, blockId) !== startingRevision) return undefined
          const nextRevision = createMaterialId()
          rememberBlock(recovered, nextRevision)
          updateMaterialNodeAttributes(activeEditor, blockId, { contentRevision: nextRevision }, { addToHistory: false })
          if (isExistingInkBlock(recovered) && recovered.previewNeedsSync) dirtyCallbackRef.current()
          return recovered
        },
        onInkPendingChange: (pending: boolean) => inkPendingCallbackRef.current(pending),
      }),
      historyShortcuts,
    ],
    content: '',
    editable,
    editorProps: {
      attributes: {
        class: cn(
          'native-note-prose min-h-[58vh] max-w-none px-1 pb-24 outline-none',
          'text-[15px] leading-7 text-text-1',
          '[&_h1]:mt-6 [&_h1]:mb-3 [&_h1]:text-2xl [&_h1]:leading-9 [&_h1]:font-semibold',
          '[&_h2]:mt-5 [&_h2]:mb-2 [&_h2]:text-xl [&_h2]:leading-8 [&_h2]:font-semibold',
          '[&_h3]:mt-4 [&_h3]:mb-2 [&_h3]:text-lg [&_h3]:font-semibold',
          '[&_p]:my-3 [&_ul]:my-3 [&_ul]:list-disc [&_ul]:pl-6 [&_ol]:my-3 [&_ol]:list-decimal [&_ol]:pl-6',
          '[&_ul[data-type=taskList]]:list-none [&_ul[data-type=taskList]]:pl-0 [&_ul[data-type=taskList]_li]:my-1',
          '[&_table]:w-full [&_table]:border-collapse [&_th]:border [&_th]:border-border [&_th]:bg-surface-2 [&_th]:px-2 [&_th]:py-1 [&_td]:border [&_td]:border-border [&_td]:px-2 [&_td]:py-1',
          '[&_.tableWrapper]:my-4 [&_.tableWrapper]:max-w-full [&_.tableWrapper]:overflow-x-auto',
          '[&_blockquote]:my-4 [&_blockquote]:border-l-2 [&_blockquote]:border-primary [&_blockquote]:pl-4 [&_blockquote]:text-text-2',
          '[&_pre]:my-4 [&_pre]:overflow-x-auto [&_pre]:rounded-ctl [&_pre]:bg-surface-2 [&_pre]:p-3 [&_pre]:text-xs',
          '[&_code]:rounded [&_code]:bg-surface-2 [&_code]:px-1 [&_code]:text-xs',
          '[&_hr]:my-6 [&_hr]:border-divider',
          '[&_a]:text-primary [&_a]:underline',
          '[&_img]:my-3 [&_img]:max-h-[34rem] [&_img]:max-w-full [&_img]:rounded-ctl [&_img]:object-contain',
          '[&>.native-note-markdown-block:last-child]:min-h-[56vh]',
        ),
        'aria-label': BODY_LABEL,
        'aria-multiline': 'true',
        role: 'textbox',
        spellcheck: 'true',
        'data-testid': 'continuous-note-editor',
      },
      handleKeyDown: (view, event) => {
        if (event.key !== 'Enter') return false
        const resolved = view.state.doc.resolve(view.state.selection.from)
        const depth = findMarkdownContainerDepth(resolved)
        if (depth === null || resolved.node(depth).attrs.sourceMode !== true) return false
        event.preventDefault()
        view.dispatch(view.state.tr.insertText('\n', view.state.selection.from, view.state.selection.to))
        return true
      },
      handleTextInput: (view, from, to, text) => {
        const depth = findMarkdownContainerDepth(view.state.doc.resolve(from))
        if (depth === null || view.state.doc.resolve(from).node(depth).attrs.sourceMode !== true) return false
        view.dispatch(view.state.tr.insertText(text, from, to))
        return true
      },
      handlePaste: (view, event) => {
        const resolved = view.state.doc.resolve(view.state.selection.from)
        const depth = findMarkdownContainerDepth(resolved)
        if (depth === null || resolved.node(depth).attrs.sourceMode !== true) return false
        const clipboardData = event.clipboardData
        if (!clipboardData || clipboardData.files.length > 0) return false
        const text = clipboardData.getData('text/plain')
        if (text === undefined) return false
        event.preventDefault()
        view.dispatch(view.state.tr.insertText(text, view.state.selection.from, view.state.selection.to))
        return true
      },
    },
    onBeforeCreate: ({ editor: created }) => {
      created.options.content = buildMaterialDocument(created, initialDocument).toJSON()
    },
    onCreate: ({ editor: created }) => {
      editorRef.current = created
      initialContentRef.current = snapshotMarkdownBlocks(created)
      lastSelectionRef.current = selectionPoint(created)
      contentStateCallbackRef.current(documentHasContent(created))
      publishBlocks(created)
    },
    onTransaction: ({ transaction }) => {
      if (!transaction.docChanged || pendingPhotoInsertionsRef.current.size === 0) return
      pendingPhotoInsertionsRef.current.forEach((anchor) => {
        const mapped = transaction.mapping.mapResult(anchor.position, 1)
        anchor.position = mapped.pos
        anchor.deleted ||= mapped.deleted
      })
    },
    onUpdate: ({ editor: updated, transaction }) => {
      if (transaction.getMeta('addToHistory') !== false) dirtyCallbackRef.current()
      contentStateCallbackRef.current(documentHasContent(updated))
      lastSelectionRef.current = selectionPoint(updated)
      publishBlocks(updated)
    },
    onSelectionUpdate: ({ editor: updated }) => {
      lastSelectionRef.current = selectionPoint(updated)
    },
  }, [publishBlocks])

  historyActionRef.current = {
    undo: () => {
      if (!bodyEditable || !editor) return false
      if (sharedHistoryEnabled) {
        if (sharedHistoryBusy) return true
        if (sharedHistoryCanUndo) {
          onSharedHistoryUndo?.()
          return true
        }
        return true
      }
      if (editor.can().undo()) {
        editor.chain().focus().undo().run()
        return true
      }
      return false
    },
    redo: () => {
      if (!bodyEditable || !editor) return false
      if (sharedHistoryEnabled) {
        if (sharedHistoryBusy) return true
        if (sharedHistoryCanRedo) {
          onSharedHistoryRedo?.()
          return true
        }
        return true
      }
      if (editor.can().redo()) {
        editor.chain().focus().redo().run()
        return true
      }
      return false
    },
  }

  useEffect(() => {
    if (!editor || editor.options.editable === bodyEditable) return
    editor.setEditable(bodyEditable, false)
  }, [bodyEditable, editor])

  const getBlocks = useCallback(() => {
    if (!editor) return initialBlocks
    return serializeMaterialBlocks(
      editor,
      (blockId, contentRevision) => resolveBlock(blockId, contentRevision),
      originalMarkdownRef.current,
      initialContentRef.current,
      originalIdsRef.current,
      sourceByIdRef.current,
    )
  }, [editor, initialBlocks, resolveBlock])

  const markInkPreviewsSynced = useCallback((savedBlocks: MaterialDraftBlock[]) => {
    if (!editor) return
    const savedInkById = new Map(savedBlocks.flatMap((block) =>
      isExistingInkBlock(block) && block.previewNeedsSync ? [[block.id, block] as const] : []))
    if (!savedInkById.size) return

    const transaction = editor.state.tr
    editor.state.doc.descendants((node, position) => {
      if (node.type.name !== MaterialNode.name) return
      const blockId = String(node.attrs.blockId ?? '')
      const savedBlock = savedInkById.get(blockId)
      if (!savedBlock) return
      const contentRevision = String(node.attrs.contentRevision ?? 'initial')
      const currentBlock = resolveBlock(blockId, contentRevision)
      if (currentBlock !== savedBlock || !isExistingInkBlock(currentBlock)) return

      const syncedBlock = { ...currentBlock }
      delete syncedBlock.previewNeedsSync
      const nextRevision = createMaterialId()
      rememberBlock(syncedBlock, nextRevision)
      transaction.setNodeMarkup(position, undefined, {
        ...node.attrs,
        contentRevision: nextRevision,
      })
    })

    if (!transaction.docChanged) return
    transaction.setMeta('addToHistory', false)
    editor.view.dispatch(transaction)
  }, [editor, resolveBlock])

  const resetLocalHistory = useCallback(() => {
    if (!editor) return
    const state = EditorState.create({
      schema: editor.state.schema,
      doc: editor.state.doc,
      selection: editor.state.selection,
      plugins: editor.state.plugins,
    })
    editor.view.updateState(state)
    lastSelectionRef.current = selectionPoint(editor)
  }, [editor])

  useImperativeHandle(ref, () => ({
    getBlocks,
    getMarkdownPreview: () => projectMaterialMarkdown(getBlocks()),
    markInkPreviewsSynced,
    resetLocalHistory,
    focus: () => editor?.commands.focus(),
  }), [editor, getBlocks, markInkPreviewsSynced, resetLocalHistory])

  function restoreInsertionPoint() {
    if (!editor) return 1
    const point = Math.min(lastSelectionRef.current.from, Math.max(1, editor.state.doc.content.size))
    editor.commands.setTextSelection(point)
    return point
  }

  function changeCompatibilityMarkdown(blockId: string, text: string) {
    if (!editor || !editableRef.current) return
    replaceMarkdownBlock(editor, blockId, text)
  }

  function enableMarkdownSourceMode() {
    if (!editor || !editableRef.current) return
    const { state } = editor
    const depth = findMarkdownContainerDepth(state.selection.$from)
    if (depth === null) {
      errorCallbackRef.current('请先将光标放在需要保留原文的正文块中。')
      return
    }
    const block = state.selection.$from.node(depth)
    if (block.attrs.sourceMode === true) return
    const position = state.selection.$from.before(depth)
    const markdownStorage = (editor.storage as unknown as { markdown: MarkdownStorage }).markdown
    const blockId = String(block.attrs.blockId ?? '')
    const unchanged = initialContentRef.current.get(blockId) === JSON.stringify(block.content.toJSON())
    const source = unchanged
      ? originalMarkdownRef.current.get(blockId) ?? markdownStorage.serializer.serialize(block).trimEnd()
      : markdownStorage.serializer.serialize(block).trimEnd()
    const paragraph = state.schema.nodes.paragraph.create(null, source ? state.schema.text(source) : undefined)
    const next = state.schema.nodes.markdownBlock.create(
      { ...block.attrs, sourceMode: true },
      Fragment.from(paragraph),
    )
    const transaction = closeHistory(state.tr.replaceWith(position, position + block.nodeSize, next))
    editor.view.dispatch(transaction)
    editor.view.dispatch(closeHistory(editor.state.tr))
    editor.view.focus()
  }

  async function addPhotos(files: FileList | null) {
    if (!files?.length || !editable || !editor) return
    const activeEditor = editor
    const anchorId = createMaterialId()
    pendingPhotoInsertionsRef.current.set(anchorId, {
      position: restoreInsertionPoint(),
      deleted: false,
    })
    const accepted: MaterialDraftBlock[] = []
    try {
      for (const file of [...files]) {
        if (!PHOTO_MIMES.has(file.type)) {
          errorCallbackRef.current('Web 材料当前只接受 JPEG/PNG/WebP 照片。')
          continue
        }
        if (file.size > MAX_PHOTO_BYTES) {
          errorCallbackRef.current(`照片 ${file.name} 超过 32 MiB，未加入材料。`)
          continue
        }
        try {
          const bytes = new Uint8Array(await file.arrayBuffer())
          if (!sessionActiveRef.current() || activeEditor.isDestroyed || editorRef.current !== activeEditor) return
          accepted.push({
            kind: 'photo',
            id: createMaterialId(),
            assetId: createMaterialId(),
            mimeType: file.type as SupportedPhotoMime,
            bytes,
          })
        } catch (failure) {
          if (!sessionActiveRef.current() || activeEditor.isDestroyed || editorRef.current !== activeEditor) return
          errorCallbackRef.current(`读取照片 ${file.name} 失败：${failure instanceof Error ? failure.message : '文件暂不可用'}。`)
        }
      }
      if (!accepted.length || !sessionActiveRef.current() || activeEditor.isDestroyed ||
          editorRef.current !== activeEditor || !editableRef.current) return
      const anchor = pendingPhotoInsertionsRef.current.get(anchorId)
      if (!anchor || anchor.deleted) {
        errorCallbackRef.current('照片读取期间，原插入位置已被删除。请重新选择照片并确认插入位置。')
        return
      }
      for (const block of accepted) rememberBlock(block)
      insertMaterialBlocks(activeEditor, accepted, anchor.position)
    } finally {
      pendingPhotoInsertionsRef.current.delete(anchorId)
    }
  }

  function addAudio(recordingId: string) {
    if (!recordingId || !editable || !editor) return
    const recording = recordingsRef.current.find((candidate) => recordingIdOf(candidate) === recordingId)
    if (!recording) {
      errorCallbackRef.current('所选录音不在当前固定材料中，未插入录音块。')
      return
    }
    const block: MaterialDraftBlock = { kind: 'audio', id: createMaterialId(), recordingId }
    rememberBlock(block)
    insertMaterialBlocks(editor, [block], restoreInsertionPoint())
  }

  function openNewInkEditor() {
    if (!editable || !editor) return
    const insertionPoint = restoreInsertionPoint()
    const blockId = createMaterialId()
    const contentRevision = createMaterialId()
    const placeholder: MaterialDraftBlock = {
      id: blockId,
      kind: 'ink',
      ink: { width: 320, height: 240, strokes: [] },
      bytes: new Uint8Array(),
    }
    rememberBlock(placeholder, contentRevision)
    const active: ActiveInkEditor = {
      blockId,
      ink: placeholder.ink,
      sessionId: createMaterialId(),
      isNew: true,
      insertionPoint,
      contentRevision,
    }
    active.rollbackDraftInsertion = insertMaterialBlocks(editor, [placeholder], insertionPoint, {
      draftOnly: true,
      contentRevision,
    })
    setActiveInkEditor(active)
  }

  function pasteCopiedPhoto() {
    const copied = copiedPhotoRef.current
    if (!editor || !copied || !bodyEditable) return
    const next = clonePhotoForNewBlock(copied)
    rememberBlock(next)
    insertMaterialBlocks(editor, [next], restoreInsertionPoint())
  }

  function saveInkInNode(blockId: string, ink: Record<string, unknown>, bytes: Uint8Array) {
    const active = inkEditorRef.current
    const activeEditor = editorRef.current
    if (!activeEditor || active?.blockId !== blockId) return
    if (!sessionActiveRef.current()) {
      cancelInkEditor(blockId)
      return
    }
    const previous = resolveBlock(blockId, active.contentRevision)
    const nextRevision = createMaterialId()
    const next: MaterialDraftBlock = {
      id: blockId,
      kind: 'ink',
      ink,
      bytes,
      ...(previous?.kind === 'ink' && previous.source ? { source: previous.source } : {}),
    }
    rememberBlock(next, nextRevision)
    if (active.isNew) {
      active.rollbackDraftInsertion?.()
      insertMaterialBlocks(activeEditor, [next], active.insertionPoint, { contentRevision: nextRevision })
    } else {
      updateMaterialNodeAttributes(activeEditor, blockId, { contentRevision: nextRevision, draftOnly: false })
    }
    setActiveInkEditor(null)
  }

  function cancelInkEditor(blockId: string) {
    const active = inkEditorRef.current
    if (!active || active.blockId !== blockId) return
    if (active.isNew) active.rollbackDraftInsertion?.()
    setActiveInkEditor(null)
  }

  function togglePreview() {
    if (preview !== null) {
      setPreview(null)
      return
    }
    try {
      setPreview(projectMaterialMarkdown(getBlocks()))
    } catch (failure) {
      errorCallbackRef.current(
        `${failure instanceof Error ? failure.message : '正文序列化失败'}。当前草稿仍保留在本页，未生成预览。`,
      )
    }
  }

  return <div className="space-y-3">
    <div
      data-testid="note-format-toolbar"
      className="sticky z-10 -mx-1 flex flex-wrap items-center gap-1 rounded-ctl border border-border bg-bg/95 px-2 py-1.5 shadow-card backdrop-blur"
      style={{ top: 'calc(var(--note-sticky-top, 0px) + var(--note-sticky-header-height, 4.5rem))' }}
    >
      <span className="px-1 text-[11px] font-medium text-text-3">连续正文</span>
      <Button size="sm" variant="ghost" aria-label="启用 Markdown 源码保留模式" disabled={!bodyEditable}
        onClick={enableMarkdownSourceMode}>源码编辑</Button>
      <Button size="sm" variant="ghost" aria-label="加粗" disabled={!bodyEditable} onClick={() => editor?.chain().focus().toggleBold().run()}>
        <Bold className="size-4" aria-hidden />
      </Button>
      <Button size="sm" variant="ghost" aria-label="斜体" disabled={!bodyEditable} onClick={() => editor?.chain().focus().toggleItalic().run()}>
        <Italic className="size-4" aria-hidden />
      </Button>
      <label className={toolbarSelectClass(bodyEditable)}>
        <Heading2 className="size-4" aria-hidden />
        <select aria-label="标题层级" defaultValue="" disabled={!bodyEditable} onChange={(event) => {
          const value = event.currentTarget.value
          const chain = editor?.chain().focus()
          if (value === 'paragraph') chain?.setParagraph().run()
          else if (value) chain?.toggleHeading({ level: Number(value) as 1 | 2 | 3 | 4 | 5 | 6 }).run()
          event.currentTarget.value = ''
        }}>
          <option value="">标题层级</option>
          <option value="paragraph">正文</option>
          <option value="1">一级标题</option>
          <option value="2">二级标题</option>
          <option value="3">三级标题</option>
          <option value="4">四级标题</option>
          <option value="5">五级标题</option>
          <option value="6">六级标题</option>
        </select>
      </label>
      <Button size="sm" variant="ghost" aria-label="无序列表" disabled={!bodyEditable} onClick={() => editor?.chain().focus().toggleBulletList().run()}>
        <List className="size-4" aria-hidden />
      </Button>
      <Button size="sm" variant="ghost" aria-label="有序列表" disabled={!bodyEditable} onClick={() => editor?.chain().focus().toggleOrderedList().run()}>
        <ListOrdered className="size-4" aria-hidden />
      </Button>
      <Button size="sm" variant="ghost" aria-label="待办列表" disabled={!bodyEditable} onClick={() => editor?.chain().focus().toggleTaskList().run()}>
        <ListTodo className="size-4" aria-hidden />
      </Button>
      <Button size="sm" variant="ghost" aria-label="引用" disabled={!bodyEditable} onClick={() => editor?.chain().focus().toggleBlockquote().run()}>
        <Quote className="size-4" aria-hidden />
      </Button>
      <Button size="sm" variant="ghost" aria-label="撤销" disabled={!bodyEditable || sharedHistoryBusy ||
        (sharedHistoryEnabled ? !sharedHistoryCanUndo : !editor?.can().undo())}
        onClick={() => historyActionRef.current.undo()}>
        <Undo2 className="size-4" aria-hidden />
      </Button>
      <Button size="sm" variant="ghost" aria-label="代码块" disabled={!bodyEditable} onClick={() => editor?.chain().focus().toggleCodeBlock().run()}>
        <Code2 className="size-4" aria-hidden />
      </Button>
      <Button size="sm" variant="ghost" aria-label="插入表格" disabled={!bodyEditable} onClick={() => editor?.chain().focus().insertTable({ rows: 2, cols: 2, withHeaderRow: true }).run()}>
        <Table2 className="size-4" aria-hidden />
      </Button>
      <Button size="sm" variant="ghost" aria-label="重做" disabled={!bodyEditable || sharedHistoryBusy ||
        (sharedHistoryEnabled ? !sharedHistoryCanRedo : !editor?.can().redo())}
        onClick={() => historyActionRef.current.redo()}>
        <Redo2 className="size-4" aria-hidden />
      </Button>
      <span className="mx-1 h-5 w-px bg-divider" />
      <Button size="sm" variant="ghost" aria-label="添加手写卡片" disabled={!bodyEditable} onClick={openNewInkEditor}>
        <PenLine className="size-4" aria-hidden />手写
      </Button>
      <label className={toolbarFileClass(bodyEditable)}>
        <ImagePlus className="size-4" aria-hidden />照片
        <input
          className="hidden"
          type="file"
          aria-label="添加照片"
          accept="image/jpeg,image/png,image/webp"
          multiple
          disabled={!bodyEditable}
          onChange={(event) => {
            void addPhotos(event.currentTarget.files)
            event.currentTarget.value = ''
          }}
        />
      </label>
      <Button size="sm" variant="ghost" disabled={!bodyEditable || !hasCopiedPhoto}
        onClick={pasteCopiedPhoto}><Clipboard className="size-4" aria-hidden />粘贴照片</Button>
      <label className={toolbarSelectClass(bodyEditable)}>
        <Mic className="size-4" aria-hidden />录音
        <select
          aria-label="插入录音材料"
          className="absolute size-px overflow-hidden opacity-0"
          disabled={!bodyEditable || recordings.length === 0}
          value=""
          onChange={(event) => {
            addAudio(event.currentTarget.value)
            event.currentTarget.value = ''
          }}
        >
          <option value="">选择录音</option>
          {recordings.map((recording) => {
            const id = recordingIdOf(recording)
            if (!id) return null
            return <option key={id} value={id}>{getRecordingLabel(recording, id)}</option>
          })}
        </select>
      </label>
      <label className={toolbarFileClass(bodyEditable)}>
        <Camera className="size-4" aria-hidden />拍照
        <input
          className="hidden"
          type="file"
          aria-label="拍照加入笔记"
          accept="image/jpeg,image/png,image/webp"
          capture="environment"
          disabled={!bodyEditable}
          onChange={(event) => {
            void addPhotos(event.currentTarget.files)
            event.currentTarget.value = ''
          }}
        />
      </label>
      <Button className="ml-auto" size="sm" variant="ghost" onClick={togglePreview}>
        {preview === null ? <Eye className="size-4" aria-hidden /> : <EyeOff className="size-4" aria-hidden />}
        {preview === null ? 'Markdown 预览' : '收起预览'}
      </Button>
      <span className="hidden text-[11px] text-text-4 sm:inline">唯一编辑上下文</span>
    </div>

    <div className={cn('rounded-ctl border border-border bg-bg px-4 py-3', !editable && 'bg-surface/60')}>
      <div className="sr-only">
        {compatibilityMarkdown.map((block, index) => (
          <textarea
            key={block.id}
            aria-label={`正文块 ${index + 1}`}
            data-pim-markdown-block-id={block.id}
            data-search-hit={searchHitBlockId === block.id ? 'body' : undefined}
            value={block.text}
            disabled={!editable}
            onChange={(event) => changeCompatibilityMarkdown(block.id, event.target.value)}
          />
        ))}
      </div>
      <EditorContent editor={editor} />
    </div>

    {preview !== null && <section className="rounded-ctl border border-border bg-surface p-4" aria-label="整篇 Markdown 预览">
      <div className="flex flex-wrap items-center gap-2">
        <Label>整篇 Markdown 预览</Label>
        <StatusBadge className="ml-auto" tone="neutral" dot={false}>只读投影</StatusBadge>
      </div>
      <pre className="mono mt-3 max-h-[48vh] overflow-auto whitespace-pre-wrap text-xs leading-6 text-text-2">{preview}</pre>
      <p className="mt-2 text-[11px] leading-5 text-text-3">预览按当前正文、照片和手写顺序生成，不替代服务器上的结构化原稿。</p>
    </section>}
  </div>
})

export function buildMaterialDocument(editor: Editor, blocks: MaterialDraftBlock[]): ProseMirrorNode {
  const schema = editor.schema
  const markdownStorage = (editor.storage as unknown as { markdown: Pick<MarkdownStorage, 'parser'> }).markdown
  const ordered: ProseMirrorNode[] = []
  for (const block of blocks) {
    if (block.kind === 'markdown') {
      const sourceMode = requiresMarkdownSourcePreservation(block.text)
      let content: Fragment
      if (sourceMode) {
        const paragraph = schema.nodes.paragraph.create(null, block.text ? schema.text(block.text) : undefined)
        content = Fragment.from(paragraph)
      } else {
        const html = markdownStorage.parser.parse(block.text)
        const parsed = createNodeFromContent(html, schema, {
          slice: true,
          errorOnInvalidContent: true,
        })
        content = parsed instanceof Fragment ? parsed : Fragment.from(parsed)
      }
      ordered.push(schema.nodes.markdownBlock.create(
        { blockId: block.id, sourceMode },
        content.childCount ? content : Fragment.from(schema.nodes.paragraph.create()),
      ))
      continue
    }
    ordered.push(schema.nodes.nativeNoteMaterial.create({
      blockId: block.id,
      kind: block.kind,
      ...(block.kind === 'photo' && block.displayWidth !== undefined
        ? { displayWidth: block.displayWidth }
        : {}),
    }))
  }
  if (!ordered.length) {
    ordered.push(schema.nodes.markdownBlock.create(
      { blockId: createMaterialId() },
      schema.nodes.paragraph.create(),
    ))
  } else if (ordered[ordered.length - 1]?.type.name !== MarkdownBlock.name) {
    ordered.push(schema.nodes.markdownBlock.create(
      { blockId: createMaterialId() },
      schema.nodes.paragraph.create(),
    ))
  }
  return schema.nodes.doc.create(null, ordered)
}

export function requiresMarkdownSourcePreservation(markdown: string): boolean {
  if (markdown.length > 64 * 1024) return true
  if (/^(?:\uFEFF)?---[ \t]*\r?\n[\s\S]*?\r?\n---[ \t]*(?:\r?\n|$)/.test(markdown)) return true
  if (/<!--[\s\S]*?-->/.test(markdown)) return true
  if (/<\/?[A-Za-z][^>]*>/.test(markdown)) return true
  if (/!\[[^\]\n]*\][ \t]*(?:\([^\n)]*\)|\[[^\]\n]*\])/.test(markdown)) return true
  if (/^ {0,3}\[[^\]\n]+\]:[ \t]*\S+/m.test(markdown)) return true
  return /\[\^[^\]\n]+\](?:[ \t]*:)?/.test(markdown)
}

export function projectMaterialMarkdown(blocks: MaterialDraftBlock[]): string {
  return blocks.map((block) => {
    if (block.kind === 'markdown') return block.text
    if (block.kind === 'audio') return '<!-- audio-block:' + block.id + ':' + block.recordingId + ' -->'
    if (block.kind === 'photo') {
      const extension = block.mimeType === 'image/jpeg' ? 'jpg' : block.mimeType === 'image/webp' ? 'webp' : 'png'
      return `![照片](assets/${block.assetId}.${extension})`
    }
    return `![手写卡片](assets/${block.id}.png)`
  }).join('\n\n')
}

export function serializeMaterialBlocks(
  editor: Editor,
  resolveBlock: (blockId: string, contentRevision: string) => MaterialDraftBlock | undefined,
  originalMarkdown: Map<string, string>,
  initialContent: Map<string, string>,
  originalIds: Set<string>,
  sourceById: Map<string, Record<string, unknown>>,
): MaterialDraftBlock[] {
  const markdownStorage = (editor.storage as unknown as { markdown: MarkdownStorage }).markdown
  const blocks: MaterialDraftBlock[] = []
  const seen = new Set<string>()

  editor.state.doc.forEach((node) => {
    if (node.type.name === MarkdownBlock.name) {
      const blockId = String(node.attrs.blockId ?? '')
      if (!blockId) throw new Error('正文块身份缺失，未提交保存')
      if (seen.has(blockId)) throw new Error('正文块标识重复，未提交保存')
      seen.add(blockId)
      const unchanged = initialContent.get(blockId) === JSON.stringify(node.content.toJSON())
      const text = node.attrs.sourceMode === true
        ? node.textBetween(0, node.content.size, '\n\n')
        : unchanged
          ? originalMarkdown.get(blockId) ?? markdownStorage.serializer.serialize(node)
          : markdownStorage.serializer.serialize(node).trimEnd()
      if (!text.trim() && !originalIds.has(blockId)) return
      blocks.push({
        id: blockId,
        kind: 'markdown',
        text,
        ...(sourceById.has(blockId) ? { source: sourceById.get(blockId) } : {}),
      })
      return
    }
    if (node.type.name === MaterialNode.name) {
      if (node.attrs.draftOnly) return
      const blockId = String(node.attrs.blockId ?? '')
      if (!blockId) throw new Error('正文材料身份缺失，未提交保存')
      if (seen.has(blockId)) throw new Error('正文块标识重复，未提交保存')
      seen.add(blockId)
      const contentRevision = String(node.attrs.contentRevision ?? 'initial')
      const block = resolveBlock(blockId, contentRevision)
      if (!block || block.kind === 'markdown') {
        throw new Error(`正文材料 ${blockId} 未能从编辑上下文还原，未提交保存`)
      }
      if (String(node.attrs.kind ?? '') !== block.kind) {
        throw new Error(`正文材料 ${blockId} 的类型与编辑上下文不一致，未提交保存`)
      }
      blocks.push(block.kind === 'photo'
        ? { ...block, ...(typeof node.attrs.displayWidth === 'number'
          ? { displayWidth: node.attrs.displayWidth }
          : {}) }
        : block)
      return
    }
    throw new Error('连续正文包含未归属段落，未提交保存')
  })

  if (!blocks.length) {
    blocks.push({ id: createMaterialId(), kind: 'markdown', text: '' })
  }
  return blocks
}

function snapshotMarkdownBlocks(editor: Editor): Map<string, string> {
  const result = new Map<string, string>()
  editor.state.doc.forEach((node) => {
    if (node.type.name !== MarkdownBlock.name) return
    const blockId = String(node.attrs.blockId ?? '')
    if (blockId) result.set(blockId, JSON.stringify(node.content.toJSON()))
  })
  return result
}

interface InsertMaterialOptions {
  draftOnly?: boolean
  contentRevision?: string
}

function insertMaterialBlocks(
  editor: Editor,
  blocks: MaterialDraftBlock[],
  insertionPoint: number,
  options: InsertMaterialOptions = {},
): (() => void) | undefined {
  const materials = blocks.filter((block): block is Exclude<MaterialDraftBlock, { kind: 'markdown' }> =>
    block.kind !== 'markdown')
  if (!materials.length) return undefined

  const { state } = editor
  const requestPos = Math.min(
    Math.max(insertionPoint, 1),
    Math.max(1, state.doc.content.size),
  )
  const transaction = state.tr
  const materialNodes = materials.map((block) =>
    state.schema.nodes.nativeNoteMaterial.create({
      blockId: block.id,
      kind: block.kind,
      ...(block.kind === 'photo' && block.displayWidth !== undefined
        ? { displayWidth: block.displayWidth }
        : {}),
      ...(options.contentRevision ? { contentRevision: options.contentRevision } : {}),
      ...(options.draftOnly ? { draftOnly: true } : {}),
    }))

  let insertionPos = requestPos
  let hasRightBlock = false
  const resolved = transaction.doc.resolve(requestPos)
  const containerDepth = findMarkdownContainerDepth(resolved)
  if (containerDepth !== null) {
    const newBlockId = createMaterialId()
    const splitDepth = Math.max(1, resolved.depth)
    const typesAfter: Array<{ type: NodeType; attrs?: Attrs } | null> = []
    typesAfter[0] = {
      type: state.schema.nodes.markdownBlock,
      attrs: {
        blockId: newBlockId,
        sourceMode: resolved.node(containerDepth).attrs.sourceMode === true,
      },
    }
    transaction.split(requestPos, splitDepth, typesAfter)

    const originalId = String(resolved.node(containerDepth).attrs.blockId ?? '')
    const boundary = findSplitBoundary(transaction.doc, originalId, newBlockId)
    if (boundary) {
      const { leftStart, leftNode, rightNode } = boundary
      const leftEmpty = markdownContainerIsEmpty(leftNode)
      const rightEmpty = rightNode ? markdownContainerIsEmpty(rightNode) : true
      const leftEnd = leftStart + leftNode.nodeSize
      if (leftEmpty) {
        transaction.delete(leftStart, leftEnd)
        if (rightNode) {
          transaction.setNodeMarkup(leftStart, undefined, { blockId: originalId })
          insertionPos = leftStart
          hasRightBlock = true
        } else {
          const empty = createEmptyMarkdownBlock(state, originalId)
          transaction.insert(leftStart, empty)
          insertionPos = leftStart
          hasRightBlock = true
        }
      } else if (!rightNode || rightEmpty) {
        if (rightNode) transaction.delete(leftEnd, leftEnd + rightNode.nodeSize)
        insertionPos = leftEnd
      } else {
        insertionPos = leftEnd
        hasRightBlock = true
      }
    }
  }

  const materialSize = materialNodes.reduce((sum, node) => sum + node.nodeSize, 0)
  if (insertionPos < 0 || insertionPos > transaction.doc.content.size) {
    throw new Error('当前光标位置不在连续正文中，未插入材料')
  }
  transaction.insert(insertionPos, materialNodes)
  let selectionPos = insertionPos + materialSize
  if (!hasRightBlock) {
    const empty = createEmptyMarkdownBlock(state, createMaterialId())
    transaction.insert(selectionPos, empty)
  }
  selectionPos = Math.min(selectionPos + 2, transaction.doc.content.size)
  transaction.setSelection(TextSelection.near(transaction.doc.resolve(selectionPos), 1))
  let rollback: (() => void) | undefined
  if (options.draftOnly) {
    transaction.setMeta('addToHistory', false)
    const inverseSteps: Step[] = []
    let intermediate = state.doc
    for (const step of transaction.steps) {
      inverseSteps.unshift(step.invert(intermediate))
      const applied = step.apply(intermediate)
      if (applied.failed || !applied.doc) throw new Error('手写草稿位置无法恢复，未创建临时卡片')
      intermediate = applied.doc
    }
    rollback = () => {
      const current = editor.state
      const revert = current.tr
      for (const step of inverseSteps) revert.step(step)
      revert.setMeta('addToHistory', false)
      editor.view.dispatch(revert)
    }
    editor.view.dispatch(transaction)
  } else {
    closeHistory(transaction)
    editor.view.dispatch(transaction)
    editor.view.dispatch(closeHistory(editor.state.tr))
  }
  editor.view.focus()
  return rollback
}

function replaceMarkdownBlock(editor: Editor, blockId: string, text: string) {
  const { state } = editor
  let blockStart = -1
  let blockNode: ProseMirrorNode | null = null
  state.doc.forEach((node, offset) => {
    if (node.type.name !== MarkdownBlock.name) return
    if (String(node.attrs.blockId ?? '') !== blockId) return
    blockStart = offset
    blockNode = node
  })
  if (blockStart < 0 || !blockNode) return
  const originalBlock = blockNode as ProseMirrorNode

  let content: Fragment
  if (originalBlock.attrs.sourceMode === true) {
    const paragraph = state.schema.nodes.paragraph.create(null, text ? state.schema.text(text) : undefined)
    content = Fragment.from(paragraph)
  } else {
    const markdownStorage = (editor.storage as unknown as { markdown: Pick<MarkdownStorage, 'parser'> }).markdown
    const html = markdownStorage.parser.parse(text)
    const parsed = createNodeFromContent(html, state.schema, {
      slice: true,
      errorOnInvalidContent: true,
    })
    content = parsed instanceof Fragment ? parsed : Fragment.from(parsed)
  }
  const next = state.schema.nodes.markdownBlock.create(
    originalBlock.attrs,
    content.childCount ? content : Fragment.from(state.schema.nodes.paragraph.create()),
  )
  editor.view.dispatch(state.tr.replaceWith(blockStart, blockStart + originalBlock.nodeSize, next))
}

function getMaterialOrdinal(editor: Editor, blockId: string): number | null {
  let ordinal = 0
  let foundOrdinal: number | null = null
  editor.state.doc.forEach((candidate) => {
    if (candidate.type.name !== MaterialNode.name) return
    ordinal += 1
    if (String(candidate.attrs.blockId ?? '') === blockId) foundOrdinal = ordinal
  })
  return foundOrdinal
}

function getDocumentOrdinal(editor: Editor, blockId: string): number | null {
  let ordinal = 0
  let foundOrdinal: number | null = null
  editor.state.doc.forEach((candidate) => {
    ordinal += 1
    if (String(candidate.attrs.blockId ?? '') === blockId) foundOrdinal = ordinal
  })
  return foundOrdinal
}

function sameMaterialSearch(
  left: MaterialSearchDecoration | null,
  right: MaterialSearchDecoration | null | undefined,
): boolean {
  if (left === right) return true
  if (!left || !right) return false
  return left.field === right.field &&
    left.sourceId === right.sourceId &&
    left.versionId === right.versionId &&
    left.evidenceId === right.evidenceId &&
    left.status === right.status &&
    left.indexLabel === right.indexLabel &&
    left.excerpt === right.excerpt
}

function materialNodePosition(editor: Editor, blockId: string): number {
  let result = -1
  editor.state.doc.forEach((node, offset) => {
    if (node.type.name === MaterialNode.name && String(node.attrs.blockId ?? '') === blockId) {
      result = offset
    }
  })
  return result
}

function deleteMaterialNode(editor: Editor, blockId: string) {
  const position = materialNodePosition(editor, blockId)
  const node = position >= 0 ? editor.state.doc.nodeAt(position) : null
  if (node) {
    const transaction = closeHistory(editor.state.tr.delete(position, position + node.nodeSize))
    editor.view.dispatch(transaction)
    editor.view.dispatch(closeHistory(editor.state.tr))
  }
}

async function copyPhotoToSystemClipboard(bytes: Uint8Array, mimeType: SupportedPhotoMime) {
  if (!navigator.clipboard?.write || typeof ClipboardItem === 'undefined') {
    throw new Error('当前浏览器不支持图片剪贴板写入')
  }
  let blob = new Blob([bytes as BlobPart], { type: mimeType })
  if (mimeType !== 'image/png') {
    const bitmap = await createImageBitmap(blob)
    try {
      const canvas = document.createElement('canvas')
      canvas.width = bitmap.width
      canvas.height = bitmap.height
      const context = canvas.getContext('2d')
      if (!context) throw new Error('浏览器无法准备剪贴板图片')
      context.drawImage(bitmap, 0, 0)
      blob = await new Promise<Blob>((resolve, reject) => {
        canvas.toBlob((result) => result ? resolve(result) : reject(new Error('剪贴板图片转换失败')), 'image/png')
      })
    } finally {
      bitmap.close()
    }
  }
  await navigator.clipboard.write([new ClipboardItem({ 'image/png': blob })])
}

function materialSnapshotKey(blockId: string, contentRevision: string) {
  return `${blockId}:${contentRevision}`
}

function materialNodeRevision(editor: Editor, blockId: string): string | undefined {
  const position = materialNodePosition(editor, blockId)
  const node = position < 0 ? null : editor.state.doc.nodeAt(position)
  return node?.type.name === MaterialNode.name
    ? String(node.attrs.contentRevision ?? 'initial')
    : undefined
}

function updateMaterialNodeAttributes(
  editor: Editor,
  blockId: string,
  updates: Record<string, unknown>,
  options: { addToHistory?: boolean } = {},
) {
  const position = materialNodePosition(editor, blockId)
  const node = position < 0 ? null : editor.state.doc.nodeAt(position)
  if (!node || node.type.name !== MaterialNode.name) return
  let transaction = editor.state.tr.setNodeMarkup(position, undefined, {
    ...node.attrs,
    ...updates,
  })
  if (options.addToHistory === false) transaction = transaction.setMeta('addToHistory', false)
  else transaction = closeHistory(transaction)
  editor.view.dispatch(transaction)
  if (options.addToHistory !== false) editor.view.dispatch(closeHistory(editor.state.tr))
}

function clonePhotoForNewBlock(
  block: Extract<MaterialDraftBlock, { kind: 'photo' }>,
): Extract<MaterialDraftBlock, { kind: 'photo' }> {
  return {
    ...block,
    id: createMaterialId(),
    bytes: block.bytes.slice(),
    ...(block.originalBytes ? { originalBytes: block.originalBytes.slice() } : {}),
  }
}

function derivePhoto(
  block: Extract<MaterialDraftBlock, { kind: 'photo' }>,
  bytes: Uint8Array,
  mimeType: SupportedPhotoMime,
): Extract<MaterialDraftBlock, { kind: 'photo' }> {
  const { sha256: _sha256, fileIndex: _fileIndex, ...current } = block as
    Extract<MaterialDraftBlock, { kind: 'photo' }> & { sha256?: string; fileIndex?: number }
  const original = block.originalBytes && block.originalAssetId && block.originalMimeType
    ? {}
    : {
      originalAssetId: block.assetId,
      originalMimeType: block.mimeType,
      originalBytes: block.bytes.slice(),
      ...('sha256' in block ? { originalSha256: block.sha256 } : {}),
    }
  return {
    ...current,
    assetId: createMaterialId(),
    mimeType,
    bytes: bytes.slice(),
    ...original,
  }
}

function restoreOriginalPhoto(
  block: Extract<MaterialDraftBlock, { kind: 'photo' }>,
): Extract<MaterialDraftBlock, { kind: 'photo' }> {
  if (!block.originalAssetId || !block.originalMimeType || !block.originalBytes) return block
  const { sha256: _sha256, fileIndex: _fileIndex, ...current } = block as
    Extract<MaterialDraftBlock, { kind: 'photo' }> & { sha256?: string; fileIndex?: number }
  return {
    ...current,
    assetId: block.originalAssetId,
    mimeType: block.originalMimeType,
    bytes: block.originalBytes.slice(),
  }
}

function findMarkdownContainerDepth(resolved: ReturnType<Editor['state']['doc']['resolve']>): number | null {
  for (let depth = resolved.depth; depth >= 0; depth -= 1) {
    if (resolved.node(depth).type.name === MarkdownBlock.name) return depth
  }
  return null
}

function findSplitBoundary(
  doc: ProseMirrorNode,
  originalId: string,
  newId: string,
): { leftStart: number; leftNode: ProseMirrorNode; rightNode: ProseMirrorNode | null } | null {
  let leftStart = -1
  let leftNode: ProseMirrorNode | null = null
  let rightNode: ProseMirrorNode | null = null
  doc.forEach((node, offset) => {
    if (node.type.name !== MarkdownBlock.name) return
    const blockId = String(node.attrs.blockId ?? '')
    if (blockId === originalId && leftStart < 0) {
      leftStart = offset
      leftNode = node
    } else if (blockId === newId) {
      rightNode = node
    }
  })
  if (!leftNode) return null
  return { leftStart, leftNode, rightNode }
}

function markdownContainerIsEmpty(node: ProseMirrorNode): boolean {
  return node.textContent.trim() === '' &&
    node.childCount === 1 &&
    node.child(0).isTextblock &&
    node.child(0).content.size === 0
}

function createEmptyMarkdownBlock(state: Editor['state'], blockId: string): ProseMirrorNode {
  return state.schema.nodes.markdownBlock.create(
    { blockId },
    state.schema.nodes.paragraph.create(),
  )
}

function documentHasContent(editor: Editor): boolean {
  let hasContent = false
  editor.state.doc.forEach((node) => {
    if (node.type.name === MaterialNode.name) {
      hasContent = true
      return
    }
    if (node.type.name === MarkdownBlock.name && node.textContent.trim()) hasContent = true
  })
  return hasContent
}

function selectionPoint(editor: Editor): EditorSelectionPoint {
  return { from: editor.state.selection.from, to: editor.state.selection.to }
}

function toolbarFileClass(editable: boolean) {
  return cn(
    'inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-ctl px-2 text-xs font-medium text-text-2 transition-colors hover:bg-surface focus-within:outline-2 focus-within:outline-primary-ring',
    !editable && 'pointer-events-none opacity-50',
  )
}

function toolbarSelectClass(editable: boolean) {
  return cn(
    'relative inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-ctl px-2 text-xs font-medium text-text-2 transition-colors hover:bg-surface focus-within:outline-2 focus-within:outline-primary-ring',
    !editable && 'pointer-events-none opacity-50',
  )
}

function recordingIdOf(recording: unknown): string | null {
  if (!recording || typeof recording !== 'object' || Array.isArray(recording)) return null
  const id = (recording as Record<string, unknown>).id
  return typeof id === 'string' && id ? id : null
}

function getRecordingLabel(recording: unknown, fallbackId: string): string {
  if (!recording || typeof recording !== 'object' || Array.isArray(recording)) return '录音 ' + fallbackId
  const value = recording as Record<string, unknown>
  const phase = typeof value.phase === 'string' ? value.phase : ''
  const chunks = Array.isArray(value.chunks) ? value.chunks.length : 0
  return phase || chunks ? (phase || '已保存') + ' · ' + chunks + ' 个音频分片' : '录音 ' + fallbackId
}
