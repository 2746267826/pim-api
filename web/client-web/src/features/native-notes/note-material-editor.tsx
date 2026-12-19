import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useQueries, useQuery } from '@tanstack/react-query'
import { Camera, Download, ImagePlus, PenLine, Plus, RotateCcw, Save, Trash2 } from 'lucide-react'
import { Button, Card, InlineAlert, Input, Label, PageHeader, Skeleton, StatusBadge, Textarea } from '@/components/ui'
import { formatTime } from '@/lib/datetime'
import { ApiError } from '@/api/client'
import { revealInScrollContainer } from '@/lib/scroll-container'
import {
  buildMaterialBundle,
  createMaterialId,
  hydrateParsedPhotos,
  parseMaterialVersion,
  type MaterialBundle,
  type MaterialDraftBlock,
  type NoteMaterialVersion,
  type NoteMaterialUpload,
  type ParsedNoteMaterial,
  type SupportedPhotoMime,
} from './material-model'
import type { NativeNotesClient } from './api'
import { loadTranscriptSource } from './transcript-source'
import { cacheNoteContent, cacheNoteTranscript } from '@/features/search/local-note-search'
import type { PromoteVersionOutcome } from './note-version-panel'
import { uploadMaterialBundle, type MaterialUploadProgress } from './upload-engine'
import { InkCanvasEditor } from './ink-canvas-editor'
import { exportAndroidNotePackage } from './material-package'
import {
  firstNoteSearchTermPosition,
  noteSearchFieldLabel,
  noteSearchIndexLabel,
  noteSearchExcerpt,
  noteSearchTextMatches,
  type NoteSearchExcerptSegment,
  type NoteSearchTarget,
  type NoteSearchTargetStatus,
} from '@/features/search/note-result-target'
import { useUnsavedDraft } from '@/lib/unsaved-drafts'
import { noteDraftRegistrations } from './note-draft-protection'
import {
  clearNoteDraft,
  clearNoteDraftForSnapshot,
  downloadRawDraft,
  draftRestoreWarning,
  isUsableNoteDraftScope,
  listNoteDrafts,
  loadNoteDraft,
  markNoteDraftDiscarded,
  noteDraftDiscardEpoch,
  preserveAndClearNoteDraft,
  restoreStoredBlocks,
  saveNoteDraft,
  serializeNoteDraftSnapshot,
  type NoteDraftLoadResult,
  type NoteDraftScope,
  type NoteDraftSnapshot,
  type NoteDraftStorageError,
  type RestoredDraftBlocks,
  type StoredNoteDraft,
} from './note-draft-storage'

function normalizeServerInstant(value: string | null | undefined): string | null {
  if (!value) return null
  const parsed = Date.parse(value)
  return Number.isFinite(parsed) ? new Date(parsed).toISOString() : null
}

export interface NoteEditorSeed {
  noteId: string
  title: string
  body: string
  folderId?: string | null
  blocks?: MaterialDraftBlock[]
  legacyNotice?: string
}

const EMPTY_TAGS: string[] = []

export interface NoteEditorPaneProps {
  ownerId: string
  serverBinding: string
  api: NativeNotesClient
  showVersionDetails: boolean
  versionId?: string
  seed?: NoteEditorSeed
  /** Server summary edit time for the current note, when the API has one. */
  noteUpdatedAt?: string | null
  searchTarget?: NoteSearchTarget | null
  /**
   * False while the note list or version panel above the editor is still
   * loading. Revealing a search hit before that layout settles makes the
   * target move out of view again when those panels grow.
   */
  surroundingLayoutReady?: boolean
  onSearchTargetStatus?: (status: NoteSearchTargetStatus) => void
  onDirtyChange?: (dirty: boolean) => void
  onSaved: (upload: NoteMaterialUpload) => void
  onSaveFailed?: (noteId: string, reason: string) => void
  promoteInFlight: boolean
  promotingVersionId: string
  onPromoteVersion: (versionId: string) => Promise<PromoteVersionOutcome>
  onRecoverDraft?: (draft: StoredNoteDraft) => void
  onLocalDraftChange?: () => void
}

interface LoadedEditorProps {
  ownerId: string
  noteId: string
  title: string
  blocks: MaterialDraftBlock[]
  revision: number
  noteCreatedAtMillis: number
  noteUpdatedAt?: string | null
  baseVersionId: string | null
  isCurrent: boolean
  preservedRecordings?: unknown[]
  preservedFiles?: ParsedNoteMaterial['manifestFiles']
  sourceInputJson?: string
  legacyNotice?: string
  searchTarget?: NoteSearchTarget | null
  surroundingLayoutReady?: boolean
  onSearchTargetStatus?: (status: NoteSearchTargetStatus) => void
  serverBinding: string
  api: NativeNotesClient
  showVersionDetails: boolean
  onDirtyChange?: (dirty: boolean) => void
  onSaved: (upload: NoteMaterialUpload) => void
  onSaveFailed?: (noteId: string, reason: string) => void
  promoteInFlight: boolean
  promotingVersionId: string
  onPromoteVersion: (versionId: string) => Promise<PromoteVersionOutcome>
  onLocalDraftChange?: () => void
  serverTitle?: string
  serverBlocks?: MaterialDraftBlock[]
  draftScope?: NoteDraftScope
  initialDraftGate?: DraftGate
  /** 当前版本原稿里的整理产物，用于全文搜索总结/概览/标签命中定位。 */
  derivedSummary?: string
  derivedOverview?: string
  derivedTags?: string[]
  /** 同一笔记、同一搜索目标此前已核实的正文块身份，跨当前版本重挂保留。 */
  rememberedTargetBlockId?: string | null
  onTargetBlockResolved?: (blockId: string) => void
  folderId?: string | null
}

interface AcceptedEditorLoad {
  versionId: string
  material: NoteMaterialVersion
  hydrated: {
    parsed: ParsedNoteMaterial
    blocks: MaterialDraftBlock[]
  }
}

type DraftGate =
  | { kind: 'none' }
  | { kind: 'restored'; draft: StoredNoteDraft; warning: string; missingBlockCount: number }
  | { kind: 'stale'; draft: StoredNoteDraft }
  | { kind: 'corrupt'; error: NoteDraftStorageError; raw: string }

export function NoteEditorPane({
  ownerId,
  serverBinding,
  api,
  showVersionDetails,
  versionId,
  seed,
  noteUpdatedAt = null,
  searchTarget,
  surroundingLayoutReady = true,
  onSearchTargetStatus,
  onDirtyChange,
  onSaved,
  onSaveFailed,
  promoteInFlight,
  promotingVersionId,
  onPromoteVersion,
  onRecoverDraft,
  onLocalDraftChange,
}: NoteEditorPaneProps) {
  const scrollMemoryKey = `pim:native-notes:editor-scroll:${ownerId}:${serverBinding}:${seed?.noteId ?? versionId ?? ''}`
  useEffect(() => {
    if (!scrollMemoryKey.endsWith(':') || typeof window === 'undefined') return
    let frame: number | null = null
    let storage: Storage | null = null
    try {
      storage = window.sessionStorage
    } catch {
      storage = null
    }
    const saved = Number(storage?.getItem(scrollMemoryKey) ?? '')
    if (Number.isFinite(saved) && saved > 0) {
      const restore = () => {
        window.scrollTo(0, saved)
      }
      frame = window.requestAnimationFrame
        ? window.requestAnimationFrame(restore)
        : window.setTimeout(restore, 0)
    }
    const remember = () => {
      try {
        storage?.setItem(scrollMemoryKey, String(window.scrollY))
      } catch {
        // Reading position is best-effort; storage denial must not break the editor.
      }
    }
    window.addEventListener('scroll', remember, { passive: true })
    return () => {
      if (frame !== null) {
        if (window.cancelAnimationFrame) window.cancelAnimationFrame(frame)
        else window.clearTimeout(frame)
      }
      remember()
      window.removeEventListener('scroll', remember)
    }
  }, [scrollMemoryKey])
  const material = useQuery({
    queryKey: ['native-note-material', ownerId, serverBinding, versionId],
    queryFn: ({ signal }) => api.version(versionId!, signal),
    enabled: Boolean(versionId),
  })
  const hydrated = useQuery({
    queryKey: ['native-note-material-hydrated', ownerId, serverBinding, versionId],
    queryFn: async ({ signal }) => {
      const loaded = material.data
      if (!loaded) throw new Error('笔记尚未载入')
      const parsed = parseMaterialVersion(loaded)
      const blocks = await hydrateParsedPhotos(
        parsed,
        loaded,
        (id, fileIndex) => api.fileBytes(id, fileIndex, signal),
      )
      return { parsed, blocks }
    },
    enabled: Boolean(material.data),
  })
  const dirtyRef = useRef(false)
  const [acceptedLoad, setAcceptedLoad] = useState<AcceptedEditorLoad | null>(null)
  const [bodyTargetBlocks, setBodyTargetBlocks] = useState<Record<string, string>>({})
  const bodyTargetMemoryKey = (() => {
    if (searchTarget?.field !== 'body' || searchTarget.index === null || !searchTarget.query) return ''
    return JSON.stringify([
      ownerId,
      serverBinding,
      acceptedLoad?.hydrated.parsed.noteId ?? seed?.noteId ?? material.data?.upload.noteId ?? '',
      searchTarget.field,
      searchTarget.index,
      searchTarget.query,
      searchTarget.sourceVersionId ?? '',
      searchTarget.sourceEvidenceId ?? '',
      searchTarget.sourcePending ? 'pending' : '',
    ])
  })()
  const rememberBodyTargetBlock = useCallback((blockId: string) => {
    if (!bodyTargetMemoryKey) return
    setBodyTargetBlocks((current) => current[bodyTargetMemoryKey] === blockId
      ? current
      : { ...current, [bodyTargetMemoryKey]: blockId })
  }, [bodyTargetMemoryKey])
  const rememberedTargetBlockId = bodyTargetMemoryKey
    ? bodyTargetBlocks[bodyTargetMemoryKey] ?? null
    : null

  useEffect(() => {
    if (!versionId || !material.data || !hydrated.data) return
    if (material.data.upload.isCurrent) {
      const parsed = hydrated.data.parsed
      cacheNoteContent({ ownerId, serverBinding }, {
        noteId: parsed.noteId,
        versionId,
        title: parsed.title,
        createdAt: new Date(parsed.createdAtMillis).toISOString(),
        // The package's updatedAtMillis is client-provided. Only the server-resolved clock or an
        // explicit unknown state may drive recent-edit ordering and the visible edit time.
        updatedAt: normalizeServerInstant(
          material.data.upload.lastModifiedAt ?? noteUpdatedAt ?? null),
        uploadedAt: material.data.upload.createdAt,
        blocks: hydrated.data.blocks,
        summary: parsed.summary,
        overview: parsed.overview,
        tags: parsed.tags,
      })
    }
    setAcceptedLoad((current) => {
      if (current?.versionId === versionId && dirtyRef.current) return current
      if (current?.versionId === versionId &&
          current.material === material.data && current.hydrated === hydrated.data) {
        return current
      }
      return { versionId, material: material.data, hydrated: hydrated.data }
    })
  }, [hydrated.data, material.data, noteUpdatedAt, ownerId, serverBinding, versionId])

  const updateDirty = useCallback((dirty: boolean) => {
    dirtyRef.current = dirty
    onDirtyChange?.(dirty)
  }, [onDirtyChange])

  if (!versionId) {
    if (!seed) return <EmptyEditor
      ownerId={ownerId}
      serverBinding={serverBinding}
      onRecoverDraft={onRecoverDraft}
    />
    return <DraftAwareEditor
      key={`seed/${seed.noteId}`}
      ownerId={ownerId}
      noteId={seed.noteId}
      title={seed.title}
      blocks={seed.blocks ?? [{ id: createMaterialId(), kind: 'markdown', text: seed.body }]}
      folderId={seed.folderId ?? null}
      revision={0}
      noteCreatedAtMillis={Date.now()}
      baseVersionId={null}
      isCurrent
      legacyNotice={seed.legacyNotice}
      searchTarget={searchTarget}
      surroundingLayoutReady={surroundingLayoutReady}
      onSearchTargetStatus={onSearchTargetStatus}
      rememberedTargetBlockId={rememberedTargetBlockId}
      onTargetBlockResolved={rememberBodyTargetBlock}
      serverBinding={serverBinding}
      api={api}
      showVersionDetails={showVersionDetails}
      onDirtyChange={updateDirty}
      onSaved={onSaved}
      onSaveFailed={onSaveFailed}
      promoteInFlight={promoteInFlight}
      promotingVersionId={promotingVersionId}
      onPromoteVersion={onPromoteVersion}
      onLocalDraftChange={onLocalDraftChange}
    />
  }

  const acceptedForVersion = acceptedLoad?.versionId === versionId ? acceptedLoad : null
  // A current-version refresh changes versionId in place. Keep the previous
  // accepted content visible until the new version is ready instead of
  // collapsing the page to a skeleton, which would clamp the app scroller and
  // lose the reader's anchor.
  const displayedLoad = acceptedForVersion ?? acceptedLoad
  if (!displayedLoad) {
    if (material.isError) {
      return <LoadFailureCard
        title="笔记读取失败"
        detail={errorText(material.error)}
        retrying={material.isFetching}
        onRetry={() => void material.refetch()}
      />
    }
    if (hydrated.isError) {
      return <LoadFailureCard
        title={showVersionDetails ? '材料原字节核对失败' : '笔记内容读取失败'}
        detail={errorText(hydrated.error)}
        retrying={hydrated.isFetching}
        onRetry={() => void hydrated.refetch()}
      />
    }
    return <Card className="space-y-3 p-5"><Skeleton className="h-9 w-2/3" /><Skeleton className="h-56" /><p className="text-xs text-text-3">{showVersionDetails ? '正在核对固定材料、正文块和图片原字节…' : '正在载入笔记内容…'}</p></Card>
  }

  const parsed = displayedLoad.hydrated.parsed
  const refreshFailures = [
    material.isError ? `版本：${errorText(material.error)}` : '',
    hydrated.isError ? `正文材料：${errorText(hydrated.error)}` : '',
  ].filter(Boolean)

  async function retryRefresh() {
    if (material.isError) {
      const result = await material.refetch()
      if (result.isError) return
    }
    if (hydrated.isError) await hydrated.refetch()
  }

  return <>
    {refreshFailures.length > 0 && <InlineAlert className="mb-3" tone="crit" title="笔记刷新失败，本机草稿已保留">
      <p>{refreshFailures.join('；')}。当前正文、材料节点和未确认提交仍保留在本页，没有被替换。</p>
      <Button
        className="mt-2"
        size="sm"
        variant="secondary"
        loading={material.isFetching || hydrated.isFetching}
        onClick={() => void retryRefresh()}
      >
        就地重试
      </Button>
    </InlineAlert>}
    <DraftAwareEditor
      key={`${parsed.versionId}/${parsed.revision}`}
      ownerId={ownerId}
      noteId={parsed.noteId}
      title={parsed.title}
      blocks={displayedLoad.hydrated.blocks}
      revision={parsed.revision}
      noteCreatedAtMillis={parsed.createdAtMillis}
      noteUpdatedAt={material.data?.upload.lastModifiedAt ?? noteUpdatedAt ?? null}
      baseVersionId={parsed.versionId}
      isCurrent={displayedLoad.material.upload.isCurrent}
      preservedRecordings={parsed.recordingEntries}
      preservedFiles={parsed.manifestFiles}
      sourceInputJson={parsed.sourceInputJson}
      derivedSummary={parsed.summary}
      derivedOverview={parsed.overview}
      derivedTags={parsed.tags}
      searchTarget={searchTarget}
      surroundingLayoutReady={surroundingLayoutReady}
      onSearchTargetStatus={onSearchTargetStatus}
      rememberedTargetBlockId={rememberedTargetBlockId}
      onTargetBlockResolved={rememberBodyTargetBlock}
      serverBinding={serverBinding}
      api={api}
      showVersionDetails={showVersionDetails}
      onDirtyChange={updateDirty}
      onSaved={onSaved}
      onSaveFailed={onSaveFailed}
      promoteInFlight={promoteInFlight}
      promotingVersionId={promotingVersionId}
      onPromoteVersion={onPromoteVersion}
      onLocalDraftChange={onLocalDraftChange}
    />
  </>
}

function EmptyEditor({
  ownerId,
  serverBinding,
  onRecoverDraft,
}: {
  ownerId: string
  serverBinding: string
  onRecoverDraft?: (draft: StoredNoteDraft) => void
}) {
  const [drafts] = useState(() => listNoteDrafts(ownerId, serverBinding))
  return <Card className="min-h-[30rem] p-8">
    <div className="mx-auto flex max-w-sm flex-col items-center justify-center py-20 text-center">
      <span className="grid size-14 place-items-center rounded-full bg-surface-2 text-primary"><ImagePlus className="size-6" aria-hidden /></span>
      <h2 className="mt-4 text-lg font-semibold text-text-1">选一篇笔记或新建笔记</h2>
      <p className="mt-2 text-sm leading-6 text-text-3">写好标题和内容后保存。未保存内容会作为本机草稿保留；保存遇到问题时可重试。</p>
      {drafts.length > 0 && onRecoverDraft && <section className="mt-6 w-full space-y-2 border-t border-divider pt-5 text-left" aria-labelledby="local-draft-heading">
        <h3 id="local-draft-heading" className="text-sm font-semibold text-text-1">本机未提交草稿</h3>
        <p className="text-xs leading-5 text-text-3">这些内容只保存在当前浏览器，尚未保存到服务器。</p>
        {drafts.map(({ draft }) => <button
          key={draft.binding.noteId}
          type="button"
          className="flex w-full items-center gap-3 rounded-ctl border border-border bg-surface px-3 py-2 text-left hover:border-border-strong"
          onClick={() => onRecoverDraft(draft)}
        >
          <span className="min-w-0 flex-1">
            <span className="block truncate text-sm font-medium text-text-1">{draft.title.trim() || '未命名笔记'}</span>
            <span className="mt-0.5 block text-[11px] text-text-4">本机草稿 · {formatTime(draft.updatedAt)}</span>
          </span>
          <span className="text-xs text-primary">继续编辑</span>
        </button>)}
      </section>}
    </div>
  </Card>
}

function LoadFailureCard({
  title,
  detail,
  retrying,
  onRetry,
}: {
  title: string
  detail: string
  retrying: boolean
  onRetry: () => void
}) {
  return <Card className="space-y-3 p-5">
    <InlineAlert tone="crit" title={title}>{detail}</InlineAlert>
    <Button size="sm" variant="secondary" loading={retrying} onClick={onRetry}>就地重试</Button>
  </Card>
}

function DraftAwareEditor(props: LoadedEditorProps) {
  const scope = useMemo<NoteDraftScope>(() => ({
    ownerId: props.ownerId,
    serverBinding: props.serverBinding,
    noteId: props.noteId,
  }), [props.noteId, props.ownerId, props.serverBinding])
  const [initialLoad] = useState<NoteDraftLoadResult>(() =>
    isUsableNoteDraftScope(scope) ? loadNoteDraft(scope) : { status: 'none' })
  const restored = useMemo<{ draft: StoredNoteDraft; blocks: RestoredDraftBlocks } | null>(() => {
    if (initialLoad.status !== 'ok') return null
    if (initialLoad.draft.baseVersionId !== props.baseVersionId) return null
    return {
      draft: initialLoad.draft,
      blocks: restoreStoredBlocks(initialLoad.draft, props.blocks),
    }
  }, [initialLoad, props.baseVersionId, props.blocks])
  const initialGate = useMemo<DraftGate>(() => {
    if (initialLoad.status === 'none') return { kind: 'none' }
    if (initialLoad.status === 'corrupt') {
      return { kind: 'corrupt', error: initialLoad.error, raw: initialLoad.raw }
    }
    if (initialLoad.draft.baseVersionId !== props.baseVersionId) {
      return { kind: 'stale', draft: initialLoad.draft }
    }
    const missingBlockCount = restored?.blocks.missingBlockCount ?? 0
    return {
      kind: 'restored',
      draft: initialLoad.draft,
      missingBlockCount,
      warning: draftRestoreWarning(initialLoad.draft, missingBlockCount),
    }
  }, [initialLoad, props.baseVersionId, restored])

  return <LoadedEditor
    {...props}
    title={restored?.draft.title ?? props.title}
    blocks={restored?.blocks.blocks ?? props.blocks}
    serverTitle={props.title}
    serverBlocks={props.blocks}
    draftScope={scope}
    initialDraftGate={initialGate}
  />
}

function LoadedEditor({
  ownerId,
  noteId,
  title: initialTitle,
  blocks: initialBlocks,
  revision,
  noteCreatedAtMillis,
  baseVersionId: initialBaseVersionId,
  isCurrent,
  preservedRecordings = [],
  preservedFiles = [],
  sourceInputJson,
  derivedSummary = '',
  derivedOverview = '',
  derivedTags = EMPTY_TAGS,
  legacyNotice,
  searchTarget,
  surroundingLayoutReady = true,
  onSearchTargetStatus,
  serverBinding,
  api,
  showVersionDetails,
  onDirtyChange,
  onSaved,
  onSaveFailed,
  promoteInFlight,
  promotingVersionId,
  onPromoteVersion,
  onLocalDraftChange,
  serverTitle: serverDisplayTitle = initialTitle,
  serverBlocks: serverDisplayBlocks = initialBlocks,
  draftScope,
  initialDraftGate = { kind: 'none' },
  rememberedTargetBlockId = null,
  onTargetBlockResolved,
  folderId,
}: LoadedEditorProps) {
  const initialRestoredDraft = initialDraftGate.kind === 'restored' ? initialDraftGate.draft : null
  const [baseVersionId, setBaseVersionId] = useState(initialBaseVersionId)
  const [title, setTitle] = useState(initialTitle)
  const [blocks, setBlocks] = useState<MaterialDraftBlock[]>(initialBlocks)
  const [versionId, setVersionId] = useState(createMaterialId)
  const [frozen, setFrozen] = useState<MaterialBundle | null>(null)
  const [progress, setProgress] = useState<MaterialUploadProgress | null>(null)
  const [busy, setBusy] = useState(false)
  const [exporting, setExporting] = useState(false)
  const [downloading, setDownloading] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [storageConsent, setStorageConsent] = useState(false)
  const [dirty, setDirty] = useState(Boolean(initialRestoredDraft))
  const [textDirty, setTextDirty] = useState(Boolean(initialRestoredDraft))
  const [inkPending, setInkPending] = useState(false)
  const [draftGate, setDraftGate] = useState<DraftGate>(initialDraftGate)
  const [draftStorageError, setDraftStorageError] = useState<NoteDraftStorageError | null>(null)
  const [draftLocalSavedAt, setDraftLocalSavedAt] = useState<string | null>(initialRestoredDraft?.updatedAt ?? null)
  const [draftOmittedCount, setDraftOmittedCount] = useState(initialRestoredDraft?.omittedAttachmentCount ?? 0)
  const [draftWritesPaused, setDraftWritesPaused] = useState(false)
  const [inkEditor, setInkEditor] = useState<{ id: string; ink: Record<string, unknown>; sessionId: string } | null>(null)
  const inkEditorRef = useRef<{ id: string; ink: Record<string, unknown>; sessionId: string } | null>(null)
  const inkSessionIdRef = useRef<string | null>(null)
  const uploadSessionRef = useRef<EditorUploadSession | null>(null)
  const draftRevisionRef = useRef(initialRestoredDraft?.localRevision ?? 0)
  const draftSnapshotRef = useRef<NoteDraftSnapshot>({
    title: initialTitle,
    blocks: initialBlocks,
    baseVersionId,
    folderId: folderId ?? null,
  })
  const draftDirtyRef = useRef(Boolean(initialRestoredDraft))
  const draftGateRef = useRef<DraftGate>(initialDraftGate)
  const draftWritesBlockedRef = useRef(false)
  const draftDiscardEpochAtMountRef = useRef(draftScope ? noteDraftDiscardEpoch(draftScope) : 0)
  const editGenerationRef = useRef(0)
  const recordEdit = useCallback(() => {
    editGenerationRef.current += 1
  }, [])
  const editable = !exporting && isCurrent && (!frozen || busy)
  const editableRef = useRef(editable)
  useEffect(() => {
    editableRef.current = editable
  }, [editable])
  const titleRef = useRef<HTMLInputElement>(null)
  const blockRefs = useRef(new Map<string, HTMLTextAreaElement>())
  const materialRefs = useRef(new Map<string, HTMLDivElement>())
  const editorSurfaceRef = useRef<HTMLDivElement>(null)
  const mobileActionDockRef = useRef<HTMLDivElement>(null)
  const [keyboardInset, setKeyboardInset] = useState(0)
  const targetNoticeRef = useRef<HTMLDivElement>(null)
  const revealFrameRef = useRef<number | null>(null)
  const revealGenerationRef = useRef(0)
  const cancelScheduledReveal = useCallback(() => {
    revealGenerationRef.current += 1
    const frame = revealFrameRef.current
    revealFrameRef.current = null
    if (frame === null || typeof window === 'undefined') return
    if (window.cancelAnimationFrame) window.cancelAnimationFrame(frame)
    else window.clearTimeout(frame)
  }, [])
  const revealAfterCommit = useCallback((element: HTMLElement | null | undefined) => {
    if (!element || !surroundingLayoutReady || typeof window === 'undefined') return
    cancelScheduledReveal()
    const generation = revealGenerationRef.current
    const run = () => {
      revealFrameRef.current = null
      if (generation === revealGenerationRef.current && element.isConnected) {
        revealInScrollContainer(element)
      }
    }
    if (window.requestAnimationFrame) {
      revealFrameRef.current = window.requestAnimationFrame(() => {
        revealFrameRef.current = window.requestAnimationFrame(run)
      })
    } else {
      revealFrameRef.current = window.setTimeout(run, 0)
    }
  }, [cancelScheduledReveal, surroundingLayoutReady])
  useEffect(() => cancelScheduledReveal, [cancelScheduledReveal])
  const [targetStatus, setTargetStatus] = useState<NoteSearchTargetStatus>('idle')
  const [targetExcerpt, setTargetExcerpt] = useState<NoteSearchExcerptSegment[] | null>(null)
  const [targetBlockId, setTargetBlockId] = useState<string | null>(null)
  const [targetTitle, setTargetTitle] = useState(false)
  const [targetDerivedField, setTargetDerivedField] = useState<string | null>(null)
  const [targetMaterialBlockId, setTargetMaterialBlockId] = useState<string | null>(null)
  const [targetSourceMessage, setTargetSourceMessage] = useState<string | null>(null)
  const foundTargetRef = useRef('')
  const targetQuery = searchTarget?.query ?? ''
  const targetField = searchTarget?.field ?? ''
  const targetIndex = searchTarget?.index ?? null
  const targetIdentity = `${targetField}|${targetIndex ?? ''}|${targetQuery}`
  const transcriptTarget = searchTarget?.field === 'transcript' ? searchTarget : null
  const materialTarget = targetField === 'image' || targetField === 'handwriting'
    ? searchTarget
    : null
  const transcriptQueries = transcriptTarget && baseVersionId ? [{
    queryKey: [
      'native-note-transcript',
      ownerId,
      serverBinding,
      noteId,
      baseVersionId,
      transcriptTarget.query,
      transcriptTarget.index,
      transcriptTarget.sourceVersionId ?? null,
      transcriptTarget.sourceTaskId ?? null,
      transcriptTarget.sourceSegmentIndex ?? null,
      transcriptTarget.sourceEvidenceId ?? null,
    ],
    queryFn: ({ signal }: { signal: AbortSignal }) => loadTranscriptSource(api, {
      noteId,
      versionId: baseVersionId,
      target: transcriptTarget,
    }, signal),
    staleTime: 15_000,
    // A source read failure must surface its status/code/correlation immediately;
    // a hidden retry leaves the reader on "正在核对" past the actionable error.
    retry: false,
  }] : []
  const [transcriptQuery] = useQueries({ queries: transcriptQueries })

  // 总结/概览/标签不在正文编辑区，但属于当前版本原稿的可见整理产物：
  // 用同一来源文本定位，再在本页展示并高亮命中片段，避免把用户丢到“elsewhere”。
  const derivedTagsText = useMemo(() => derivedTags.join('、'), [derivedTags])
  const transcriptSource = transcriptQuery?.data
  const transcriptText = transcriptSource?.status === 'ok' ? transcriptSource.text : ''
  const derivedSources = useMemo<Record<string, string>>(() => ({
    summary: derivedSummary,
    overview: derivedOverview,
    tags: derivedTagsText,
    transcript: transcriptText,
  }), [derivedOverview, derivedSummary, derivedTagsText, transcriptText])
  const derivedRef = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (targetStatus !== 'found' || !targetDerivedField) return
    derivedRef.current?.focus?.({ preventScroll: true })
    revealAfterCommit(derivedRef.current)
  }, [revealAfterCommit, targetDerivedField, targetStatus])

  useEffect(() => {
    if (targetField === 'transcript' || targetField === 'image' || targetField === 'handwriting') return
    setTargetExcerpt(null)
    setTargetBlockId(null)
    setTargetTitle(false)
    setTargetDerivedField(null)
    setTargetMaterialBlockId(null)
    setTargetSourceMessage(null)
    if (!targetField || !targetQuery) {
      setTargetStatus('idle')
      onSearchTargetStatus?.('idle')
      return
    }
    let cancelled = false
    let frame: number | null = null
    let timeout: ReturnType<typeof setTimeout> | null = null
    let attempts = 0
    const finish = (status: NoteSearchTargetStatus, message: string | null = null) => {
      if (cancelled) return
      setTargetStatus(status)
      if (message !== null) setTargetSourceMessage(message)
      onSearchTargetStatus?.(status)
    }
    if (searchTarget?.sourcePending) {
      const sourceVersionId = searchTarget.sourceVersionId ?? null
      if (!sourceVersionId) {
        finish('unavailable')
        setTargetSourceMessage(
          '该命中标记为待确认来源，但缺少可核对的版本标识；未在正文中伪造定位。',
        )
        return
      }
      if (!baseVersionId) {
        finish('unavailable')
        setTargetSourceMessage('当前编辑器不是已保存版本，无法按版本身份核对命中来源。')
        return
      }
      if (sourceVersionId !== baseVersionId) {
        finish('unavailable')
        setTargetSourceMessage(
          '该命中属于待确认或历史版本，当前载入版本不是命中版本；未在正文中伪造定位，请在冲突处理区核对后再判断。',
        )
        return
      }
    }
    const schedule = (locate: () => boolean) => {
      const step = () => {
        if (cancelled) return
        if (locate()) return
        attempts += 1
        // 正文块可能晚于外层容器一帧挂载；只做有界重试，避免永远停在“正在核对”。
        if (attempts > 40) {
          finish('missing')
          revealAfterCommit(targetNoticeRef.current)
          return
        }
        frame = window.requestAnimationFrame
          ? window.requestAnimationFrame(step)
          : (timeout = setTimeout(step, 16), null)
      }
      step()
    }
    const field = targetField
    const focusElement = (element: HTMLElement | null | undefined) => {
      if (!element) return false
      element.focus({ preventScroll: true })
      revealAfterCommit(element)
      return true
    }
    const locate = (): boolean => {
      if (field === 'title') {
        const element = titleRef.current
        const found = element && noteSearchTextMatches(
          element.value,
          targetQuery,
        )
        if (!element) return false
        const matched = Boolean(found && focusElement(element))
        finish(matched ? 'found' : 'missing')
        if (found && element) {
          setTargetTitle(true)
          setTargetExcerpt(noteSearchExcerpt(element.value, targetQuery))
          const term = firstNoteSearchTermPosition(element.value, targetQuery)
          if (term) element.setSelectionRange(term.at, term.at + term.term.length)
        } else {
          revealAfterCommit(targetNoticeRef.current)
        }
        return true
      }
      if (field === 'body') {
        if (targetIndex === null) {
          revealAfterCommit(targetNoticeRef.current)
          finish('missing')
          return true
        }
        const rememberedBlock = rememberedTargetBlockId
          ? initialBlocks.find((item) => item.id === rememberedTargetBlockId) ?? null
          : null
        if (rememberedTargetBlockId && (!rememberedBlock || rememberedBlock.kind !== 'markdown')) {
          finish('missing', '该段已删除')
          return true
        }
        const rawBlock = rememberedBlock ?? initialBlocks[targetIndex - 1]
        const block = rawBlock?.kind === 'markdown' ? rawBlock : null
        const element = block ? blockRefs.current.get(block.id) : null
        if (!element) return false
        const found = noteSearchTextMatches(
          element.value,
          targetQuery,
        )
        finish(found ? 'found' : 'missing',
          found || !rememberedTargetBlockId ? null : '该处已更新')
        if (found && element) {
          setTargetBlockId(block!.id)
          setTargetExcerpt(noteSearchExcerpt(element.value, targetQuery))
          focusElement(element)
          onTargetBlockResolved?.(block!.id)
          const term = firstNoteSearchTermPosition(element.value, targetQuery)
          if (term) element.setSelectionRange(term.at, term.at + term.term.length)
        } else if (!rememberedTargetBlockId) {
          revealAfterCommit(targetNoticeRef.current)
        }
        return true
      }
      if (field === 'summary' || field === 'overview' || field === 'tags') {
        const text = derivedSources[field]
        // 当前版本没有这份整理产物时不能说“已定位”，也不能编造高亮。
        if (!text) {
          revealAfterCommit(targetNoticeRef.current)
          finish('missing')
          return true
        }
        const found = noteSearchTextMatches(text, targetQuery)
        if (!found) {
          revealAfterCommit(targetNoticeRef.current)
          finish('missing')
          return true
        }
        setTargetDerivedField(field)
        setTargetExcerpt(noteSearchExcerpt(text, targetQuery))
        finish('found')
        revealAfterCommit(targetNoticeRef.current)
        return true
      }
      revealAfterCommit(targetNoticeRef.current)
      finish('elsewhere')
      return true
    }
    schedule(locate)
    return () => {
      cancelled = true
      if (frame !== null && window.cancelAnimationFrame) window.cancelAnimationFrame(frame)
      if (timeout !== null) window.clearTimeout(timeout)
    }
  }, [
    baseVersionId,
    derivedSources,
    initialBlocks,
    onSearchTargetStatus,
    onTargetBlockResolved,
    revealAfterCommit,
    rememberedTargetBlockId,
    searchTarget?.sourcePending,
    searchTarget?.sourceVersionId,
    targetField,
    targetIndex,
    targetQuery,
  ])

  useEffect(() => {
    if (!materialTarget) return
    setTargetBlockId(null)
    setTargetTitle(false)
    setTargetDerivedField(null)
    setTargetMaterialBlockId(null)
    setTargetExcerpt(null)
    setTargetSourceMessage(null)
    if (!targetField || !targetQuery) {
      setTargetStatus('idle')
      onSearchTargetStatus?.('idle')
      return
    }
    let cancelled = false
    let frame: number | null = null
    let attempts = 0
    const finish = (status: NoteSearchTargetStatus, message: string | null = null) => {
      if (cancelled) return
      setTargetStatus(status)
      setTargetSourceMessage(message)
      onSearchTargetStatus?.(status)
    }
    const sourceVersionId = materialTarget.sourceVersionId ?? null
    if (sourceVersionId && !baseVersionId) {
      finish('unavailable', '当前编辑器不是已保存版本，无法按版本身份核对材料来源。')
      return
    }
    if (sourceVersionId && baseVersionId && sourceVersionId !== baseVersionId) {
      finish('unavailable',
        '该命中属于待确认或历史版本，当前载入版本不是命中版本；未在正文中伪造定位，请在冲突处理区核对后再判断。')
      return
    }
    const expectedKind = targetField === 'image' ? 'photo' : 'ink'
    const prefix = `${targetField}:`
    const sourceId = materialTarget.sourceMaterialId ?? ''
    if (!sourceId) {
      finish('unavailable',
        '搜索响应缺少可核对的材料来源标识（sourceId），未执行定位；这不是“没有匹配”。')
      return
    }
    if (!sourceId.startsWith(prefix) || sourceId.length === prefix.length) {
      finish('unavailable',
        '材料来源标识与卡片类型不一致，未执行定位；这不是“没有匹配”。')
      return
    }
    const materialBlockId = sourceId.slice(prefix.length)
    const block = blocks.find((item) => item.id === materialBlockId)
    if (!block) {
      revealAfterCommit(targetNoticeRef.current)
      finish('missing', '当前载入版本没有对应的材料卡；未执行定位，请按关键词核对。')
      return
    }
    if (block.kind !== expectedKind) {
      finish('unavailable',
        '材料来源标识与卡片类型不一致，未执行定位；这不是“没有匹配”。')
      return
    }
    const locate = (): boolean => {
      if (cancelled) return true
      const element = materialRefs.current.get(materialBlockId)
      if (!element) {
        attempts += 1
        if (attempts > 40) {
          finish('unavailable', '材料卡尚未完成挂载，未执行高亮；这不是“没有匹配”。')
          return true
        }
        frame = window.requestAnimationFrame
          ? window.requestAnimationFrame(locate)
          : (setTimeout(locate, 16) as unknown as number)
        return false
      }
      setTargetMaterialBlockId(materialBlockId)
      element.focus?.({ preventScroll: true })
      revealAfterCommit(element)
      const excerpt = materialTarget.sourceExcerpt
        ? noteSearchExcerpt(materialTarget.sourceExcerpt, targetQuery)
        : null
      if (!excerpt) {
        finish('unavailable',
          '已定位到材料卡，但搜索响应没有提供包含该词的可核对识别摘录，因此未显示高亮；这不是“没有匹配”。')
        return true
      }
      setTargetExcerpt(excerpt)
      finish('found')
      return true
    }
    locate()
    return () => {
      cancelled = true
      if (frame !== null && window.cancelAnimationFrame) window.cancelAnimationFrame(frame)
    }
  }, [
    baseVersionId,
    blocks,
    materialTarget,
    onSearchTargetStatus,
    revealAfterCommit,
    targetField,
    targetQuery,
  ])

  useEffect(() => {
    if (!transcriptTarget) return
    setTargetBlockId(null)
    setTargetTitle(false)
    setTargetExcerpt(null)
    setTargetDerivedField(null)
    setTargetSourceMessage(null)
    if (!baseVersionId) {
      setTargetStatus('unavailable')
      setTargetSourceMessage('当前编辑器不是已保存版本，无法核对转写来源。')
      onSearchTargetStatus?.('unavailable')
      return
    }
    if (transcriptQuery?.isPending) {
      setTargetStatus('idle')
      onSearchTargetStatus?.('idle')
      return
    }
    if (transcriptQuery?.isError) {
      setTargetStatus('unavailable')
      setTargetSourceMessage(`转写来源读取失败：${errorText(transcriptQuery.error)}`)
      onSearchTargetStatus?.('unavailable')
      return
    }
    const result = transcriptSource
    if (!result) return
    if (result.status === 'ok') {
      if (baseVersionId) {
        cacheNoteTranscript({ ownerId, serverBinding }, {
          noteId,
          versionId: baseVersionId,
          text: result.text,
        })
      }
      const excerpt = noteSearchExcerpt(result.text, transcriptTarget.query)
      if (!excerpt) {
        setTargetStatus('missing')
        onSearchTargetStatus?.('missing')
        return
      }
      setTargetExcerpt(excerpt)
      setTargetDerivedField('transcript')
      setTargetStatus('found')
      onSearchTargetStatus?.('found')
      return
    }
    setTargetStatus(result.status === 'no_match' ? 'missing' : 'unavailable')
    setTargetSourceMessage(result.message)
    onSearchTargetStatus?.(result.status === 'no_match' ? 'missing' : 'unavailable')
  }, [
    baseVersionId,
    onSearchTargetStatus,
    ownerId,
    serverBinding,
    noteId,
    transcriptQuery?.error,
    transcriptQuery?.isError,
    transcriptQuery?.isPending,
    transcriptSource,
    transcriptTarget,
  ])
  useEffect(() => {
    if (!targetField || !targetQuery) return
    if (targetStatus !== 'found' && targetStatus !== 'missing') return
    if (targetStatus === 'found') foundTargetRef.current = targetIdentity
    const wasFound = targetStatus === 'found' || foundTargetRef.current === targetIdentity
    const timer = window.setTimeout(() => {
      const finishLost = (message: string) => {
        if (!wasFound) return
        setTargetStatus('missing')
        setTargetSourceMessage(message)
        setTargetExcerpt(null)
        onSearchTargetStatus?.('missing')
      }
      if (targetField === 'title') {
        if (!noteSearchTextMatches(title, targetQuery)) {
          finishLost('该处已更新')
          return
        }
        setTargetStatus('found')
        setTargetSourceMessage(null)
        setTargetExcerpt(noteSearchExcerpt(title, targetQuery))
        onSearchTargetStatus?.('found')
        return
      }
      if (targetField === 'body') {
        if (!targetBlockId) return
        const block = blocks.find((item) => item.id === targetBlockId)
        if (!block || block.kind !== 'markdown') {
          finishLost('该段已删除')
          return
        }
        if (!noteSearchTextMatches(block.text, targetQuery)) {
          finishLost('该处已更新')
          return
        }
        setTargetStatus('found')
        setTargetSourceMessage(null)
        setTargetExcerpt(noteSearchExcerpt(block.text, targetQuery))
        onSearchTargetStatus?.('found')
        return
      }
      if (targetField === 'summary' || targetField === 'overview' || targetField === 'tags' || targetField === 'transcript') {
        const text = derivedSources[targetField]
        if (!text) {
          finishLost('该段已删除')
          return
        }
        if (!noteSearchTextMatches(text, targetQuery)) {
          finishLost('该处已更新')
          return
        }
        setTargetDerivedField(targetField)
        setTargetStatus('found')
        setTargetSourceMessage(null)
        setTargetExcerpt(noteSearchExcerpt(text, targetQuery))
        onSearchTargetStatus?.('found')
        return
      }
      if (targetField === 'image' || targetField === 'handwriting') {
        if (!targetMaterialBlockId) return
        const expectedKind = targetField === 'image' ? 'photo' : 'ink'
        const block = blocks.find((item) => item.id === targetMaterialBlockId)
        if (!block || block.kind !== expectedKind) {
          finishLost('该材料卡已删除')
          return
        }
        // The recognized material text is a server source field. Without a fresh
        // excerpt in the URL/response, keep the verified card identity and the
        // last visible mark instead of guessing new OCR content.
      }
    }, 250)
    return () => window.clearTimeout(timer)
  }, [
    blocks,
    derivedSources,
    onSearchTargetStatus,
    targetBlockId,
    targetField,
    targetMaterialBlockId,
    targetQuery,
    targetIdentity,
    targetStatus,
    title,
  ])
  useLayoutEffect(() => {
    draftSnapshotRef.current = { title, blocks, baseVersionId, folderId: folderId ?? null }
  }, [baseVersionId, blocks, folderId, title])
  useLayoutEffect(() => {
    draftDirtyRef.current = dirty || inkPending
  }, [dirty, inkPending])
  useLayoutEffect(() => {
    draftGateRef.current = draftGate
  }, [draftGate])
  const draftWritesEnabled = Boolean(
    draftScope && isUsableNoteDraftScope(draftScope) &&
    (draftGate.kind === 'none' || draftGate.kind === 'restored') &&
    !draftWritesPaused,
  )
  const persistDraft = useCallback((snapshot?: NoteDraftSnapshot, force = false, notify = true) => {
    if (!draftScope || !isUsableNoteDraftScope(draftScope)) return
    if (noteDraftDiscardEpoch(draftScope) !== draftDiscardEpochAtMountRef.current) return
    if (draftWritesBlockedRef.current) return
    const gate = draftGateRef.current
    if (gate.kind === 'stale' || gate.kind === 'corrupt') return
    if (!draftDirtyRef.current && !force) return
    const current = snapshot ?? draftSnapshotRef.current
    const result = saveNoteDraft(draftScope, current, draftRevisionRef.current)
    if (result.ok) {
      draftRevisionRef.current = result.draft.localRevision
      if (notify) {
        setDraftStorageError(null)
        setDraftLocalSavedAt(result.draft.updatedAt)
        setDraftOmittedCount(result.draft.omittedAttachmentCount ?? 0)
        onLocalDraftChange?.()
      }
      return
    }
    if (notify) setDraftStorageError(result.error)
    if (result.error.code === 'cross-tab-conflict') {
      draftWritesBlockedRef.current = true
      if (notify) setDraftWritesPaused(true)
    }
  }, [draftScope, onLocalDraftChange])
  const persistDraftRef = useRef(persistDraft)
  useLayoutEffect(() => {
    persistDraftRef.current = persistDraft
  }, [persistDraft])
  const persistOnUnmount = useCallback(() => {
    if (!draftScope) return
    if (noteDraftDiscardEpoch(draftScope) !== draftDiscardEpochAtMountRef.current) return
    persistDraftRef.current(undefined, false, false)
  }, [draftScope])

  useEffect(() => {
    if (!dirty || !draftWritesEnabled) return
    const timer = window.setTimeout(() => persistDraftRef.current(), 450)
    return () => window.clearTimeout(timer)
  }, [blocks, dirty, draftWritesEnabled, title])

  useEffect(() => {
    const flush = () => persistDraftRef.current()
    const onVisibilityChange = () => {
      if (document.visibilityState === 'hidden') flush()
    }
    window.addEventListener('pagehide', flush)
    window.addEventListener('beforeunload', flush)
    document.addEventListener('visibilitychange', onVisibilityChange)
    return () => {
      window.removeEventListener('pagehide', flush)
      window.removeEventListener('beforeunload', flush)
      document.removeEventListener('visibilitychange', onVisibilityChange)
      persistOnUnmount()
    }
  }, [persistOnUnmount])
  const canSubmit = !busy && !exporting && isCurrent &&
    blocks.length > 0 && storageConsent && !inkEditor && !inkPending
  useEffect(() => {
    if (typeof window === 'undefined') return
    const viewport = window.visualViewport
    if (!viewport) return
    const updateKeyboardInset = () => {
      const visibleBottom = viewport.height + viewport.offsetTop
      setKeyboardInset(Math.max(0, Math.round(window.innerHeight - visibleBottom)))
    }
    updateKeyboardInset()
    viewport.addEventListener('resize', updateKeyboardInset)
    viewport.addEventListener('scroll', updateKeyboardInset)
    return () => {
      viewport.removeEventListener('resize', updateKeyboardInset)
      viewport.removeEventListener('scroll', updateKeyboardInset)
    }
  }, [])
  useEffect(() => {
    const surface = editorSurfaceRef.current
    if (!surface || typeof window === 'undefined') return
    let frame: number | null = null
    const keepFocusedControlVisible = (event: FocusEvent) => {
      const target = event.target
      if (!(target instanceof HTMLElement)) return
      const reveal = () => {
        frame = null
        if (!target.isConnected) return
        const viewportHeight = window.visualViewport?.height ?? window.innerHeight
        const dockHeight = mobileActionDockRef.current?.getBoundingClientRect().height ?? 0
        const visibleBottom = viewportHeight - dockHeight - 8
        if (target.getBoundingClientRect().bottom > visibleBottom) {
          target.scrollIntoView({ block: 'center', behavior: 'auto' })
        }
      }
      if (window.requestAnimationFrame) frame = window.requestAnimationFrame(reveal)
      else reveal()
    }
    surface.addEventListener('focusin', keepFocusedControlVisible)
    return () => {
      surface.removeEventListener('focusin', keepFocusedControlVisible)
      if (frame !== null && window.cancelAnimationFrame) window.cancelAnimationFrame(frame)
    }
  }, [])
  const noteDrafts = noteDraftRegistrations({
    noteId,
    title,
    baseVersionId,
    textDirty,
    dirty,
    blocks,
    inkPending,
    inkEditorOpen: Boolean(inkEditor),
  })
  useUnsavedDraft(noteDrafts.text.active, noteDrafts.text.descriptor)
  useUnsavedDraft(noteDrafts.photos.active, noteDrafts.photos.descriptor)
  useUnsavedDraft(noteDrafts.ink.active, noteDrafts.ink.descriptor)
  useUnsavedDraft(noteDrafts.material.active, noteDrafts.material.descriptor)

  function downloadCurrentDraft() {
    if (!draftScope) return
    downloadRawDraft(serializeNoteDraftSnapshot(draftScope, draftSnapshotRef.current), noteId)
  }

  function downloadGateDraft(gate: Extract<DraftGate, { kind: 'restored' | 'stale' | 'corrupt' }>) {
    if (gate.kind === 'corrupt') {
      downloadRawDraft(gate.raw, noteId)
      return
    }
    downloadRawDraft(JSON.stringify(gate.draft), noteId)
  }

  function discardGateDraft(gate: Extract<DraftGate, { kind: 'restored' | 'stale' }>) {
    if (!draftScope || !window.confirm('确认删除这份仅保存在本机的未提交草稿？删除后不能从本机恢复。')) return
    const result = clearNoteDraft(draftScope, gate.draft.localRevision)
    if (!result.ok) {
      setDraftStorageError(result.error)
      return
    }
    draftRevisionRef.current = 0
    draftWritesBlockedRef.current = false
    draftGateRef.current = { kind: 'none' }
    setDraftWritesPaused(false)
    setDraftGate({ kind: 'none' })
    setDraftStorageError(null)
    setDraftOmittedCount(0)
    setDraftLocalSavedAt(null)
    if (gate.kind === 'restored') {
      setTitle(serverDisplayTitle)
      setBlocks(serverDisplayBlocks)
      setDirty(false)
      draftDirtyRef.current = false
      setTextDirty(false)
      setFrozen(null)
      setProgress(null)
      setMessage('已删除本机未提交草稿，编辑器已回到服务器当前内容。')
    } else {
      setMessage('已删除基于旧版本的本机草稿。当前编辑器仍显示服务器当前内容，后续修改会重新写入本机草稿。')
    }
    onLocalDraftChange?.()
  }

  function clearCorruptDraft(gate: Extract<DraftGate, { kind: 'corrupt' }>) {
    if (!draftScope || !window.confirm('将损坏草稿另存为本机恢复副本并释放草稿键。原始内容仍会保留在恢复副本中，是否继续？')) return
    const result = preserveAndClearNoteDraft(draftScope)
    if (!result.ok) {
      setDraftStorageError(result.error)
      return
    }
    draftRevisionRef.current = 0
    draftWritesBlockedRef.current = false
    draftGateRef.current = { kind: 'none' }
    setDraftWritesPaused(false)
    setDraftGate({ kind: 'none' })
    setDraftStorageError(null)
    setDraftOmittedCount(0)
    setDraftLocalSavedAt(null)
    setMessage('损坏草稿已另存为恢复副本，草稿键已释放；当前编辑器内容尚未保存到服务器。')
    onLocalDraftChange?.()
    const raw = gate.raw
    window.setTimeout(() => downloadRawDraft(raw, noteId), 0)
  }

  function retryDraftWrite() {
    draftWritesBlockedRef.current = false
    setDraftWritesPaused(false)
    setDraftStorageError(null)
    persistDraftRef.current(undefined, true)
  }

  const requireUploadSession = useCallback(() => {
    const session = uploadSessionRef.current
    if (!session || session.noteId !== noteId || session.baseVersionId !== baseVersionId ||
        session.controller.signal.aborted) {
      const failure = new Error('当前笔记编辑会话已结束，已停止旧材料上传')
      failure.name = 'AbortError'
      throw failure
    }
    return session
  }, [baseVersionId, noteId])

  const assertUploadSessionActive = useCallback((session: EditorUploadSession) => {
    if (uploadSessionRef.current !== session || session.controller.signal.aborted) {
      const failure = new Error('当前笔记编辑会话已结束，已停止旧材料上传')
      failure.name = 'AbortError'
      throw failure
    }
  }, [])

  const isUploadSessionActive = (session: EditorUploadSession) =>
    uploadSessionRef.current === session && !session.controller.signal.aborted

  function isInkSessionActive(sessionId: string) {
    const session = uploadSessionRef.current
    return inkSessionIdRef.current === sessionId && inkEditorRef.current?.sessionId === sessionId &&
      editableRef.current && session !== null && !session.controller.signal.aborted &&
      session.noteId === noteId && session.baseVersionId === baseVersionId
  }

  function openInkEditor(id: string, ink: Record<string, unknown>) {
    const sessionId = createMaterialId()
    inkSessionIdRef.current = sessionId
    const next = { id, ink, sessionId }
    inkEditorRef.current = next
    setInkEditor(next)
    setInkPending(false)
  }

  function closeInkEditor(sessionId: string) {
    if (inkSessionIdRef.current !== sessionId) return
    inkSessionIdRef.current = null
    inkEditorRef.current = null
    setInkEditor(null)
    setInkPending(false)
  }

  useEffect(() => {
    const controller = new AbortController()
    uploadSessionRef.current = { noteId, baseVersionId, controller }
    return () => {
      inkSessionIdRef.current = null
      if (uploadSessionRef.current?.controller === controller) uploadSessionRef.current = null
      controller.abort()
    }
  }, [baseVersionId, noteId])

  useEffect(() => {
    onDirtyChange?.(dirty || inkPending)
  }, [dirty, inkPending, onDirtyChange])

  const lockedReason = !isCurrent
    ? '这是一份历史版本，仅供查看。请从当前版本继续编辑。'
    : frozen && !busy
      ? '保存尚未确认完成。重试会继续核对同一次保存，不会另建一份。'
      : ''

  async function save() {
    if (busy || inkEditor || inkPending || !isCurrent || !blocks.length || !storageConsent) return
    const submittedGeneration = editGenerationRef.current
    let session: EditorUploadSession
    try {
      session = requireUploadSession()
    } catch {
      return
    }
    setBusy(true)
    setError('')
    setMessage('')
    persistDraftRef.current({ title, blocks, baseVersionId, folderId: folderId ?? null }, true)
    draftWritesBlockedRef.current = true
    const savedAt = Date.now()
    try {
      let batch = frozen
      if (!batch) {
        batch = await buildMaterialBundle({
          versionId,
          noteId,
          baseVersionId,
          revision: revision + 1,
          title,
          noteCreatedAtMillis,
          noteUpdatedAtMillis: savedAt,
          createdAtMillis: savedAt,
          blocks,
          recordings: preservedRecordings,
          preservedRecordings,
          preservedFiles,
          preserveSourceFiles: Boolean(baseVersionId),
          sourceInputJson,
        })
        if (!isUploadSessionActive(session)) return
        setFrozen(batch)
        setDirty(true)
      }
      const upload = await uploadMaterialBundle(
        batch,
        api,
        {
          storageConsent,
          signal: session.controller.signal,
          assertActive: () => assertUploadSessionActive(session),
          cloneSourceVersionId: baseVersionId ?? undefined,
          expectedCurrentVersionId: baseVersionId,
          folderId: folderId ?? null,
        },
        setProgress,
      )
      assertUploadSessionActive(session)
      const gate = draftGateRef.current
      const draftSlotBelongsToThisEditor = gate.kind === 'none' || gate.kind === 'restored'
      if (draftSlotBelongsToThisEditor && draftScope && isUsableNoteDraftScope(draftScope)) {
        const cleared = clearNoteDraftForSnapshot(draftScope,
          { title, blocks, baseVersionId, folderId: folderId ?? null })
        if (cleared.ok) {
          markNoteDraftDiscarded(draftScope)
          draftRevisionRef.current = 0
          draftWritesBlockedRef.current = true
          draftGateRef.current = { kind: 'none' }
          setDraftWritesPaused(false)
          setDraftGate({ kind: 'none' })
          setDraftLocalSavedAt(null)
          setDraftOmittedCount(0)
          setDraftStorageError(null)
          onLocalDraftChange?.()
        } else {
          setDraftStorageError(cleared.error)
          setDraftWritesPaused(true)
        }
      } else {
        draftWritesBlockedRef.current = false
      }
      draftDirtyRef.current = false
      // The confirmed server version is now the accepted content for this
      // account/server; keep the offline cache in step so a former pending hit
      // stays readable instead of falling back to a cloud miss.
      if (upload.isCurrent) {
        cacheNoteContent({ ownerId, serverBinding }, {
          noteId,
          versionId: upload.versionId,
          title,
          createdAt: new Date(noteCreatedAtMillis).toISOString(),
          updatedAt: normalizeServerInstant(upload.lastModifiedAt),
          uploadedAt: upload.createdAt,
          blocks,
          summary: derivedSummary,
          overview: derivedOverview,
          tags: derivedTags,
        })
      }
      if (editGenerationRef.current !== submittedGeneration) {
        const nextBaseVersionId = upload.isCurrent ? upload.versionId : baseVersionId
        const currentSnapshot = {
          ...draftSnapshotRef.current,
          baseVersionId: nextBaseVersionId,
        }
        setBaseVersionId(nextBaseVersionId)
        setVersionId(createMaterialId())
        setFrozen(null)
        setProgress(null)
        draftWritesBlockedRef.current = false
        draftDirtyRef.current = true
        persistDraftRef.current(currentSnapshot, true)
        setMessage(upload.hasConflict
          ? '本次内容已保存，但服务器存在冲突；上传期间的新修改仍保留在页面中，请先处理冲突再保存。'
          : '本次内容已保存，上传期间的新修改仍保留在页面中，请再次点击保存。')
        setDirty(true)
        setBusy(false)
        return
      }
      setMessage(upload.hasConflict
        ? '内容已完整保存，但另一端也保存了修改；两份内容均已保留，请选择采用哪一份。'
        : '正文已同步。')
      setDirty(false)
      setTextDirty(false)
      onSaved(upload)
    } catch (failure) {
      if (!isUploadSessionActive(session)) return
      draftWritesBlockedRef.current = false
      const reason = errorText(failure)
      const changedDuringUpload = editGenerationRef.current !== submittedGeneration
      const failureSnapshot = changedDuringUpload
        ? draftSnapshotRef.current
        : { title, blocks, baseVersionId, folderId: folderId ?? null }
      persistDraftRef.current(failureSnapshot, true)
      setError(`${reason}。本次提交状态已保留，可在本页重试。`)
      onSaveFailed?.(noteId, reason)
      if (changedDuringUpload) {
        setFrozen(null)
        setProgress(null)
        setVersionId(createMaterialId())
        setMessage('保存失败，但上传期间的新修改仍保留在页面中；请重新保存当前内容。')
      }
    } finally {
      if (isUploadSessionActive(session)) setBusy(false)
    }
  }

  async function exportPackage() {
    if (busy || exporting || inkEditor || inkPending) return
    let session: EditorUploadSession
    try {
      session = requireUploadSession()
    } catch {
      return
    }
    setExporting(true)
    setError('')
    try {
      const bundle = await buildMaterialBundle({
        versionId,
        noteId,
        baseVersionId,
        revision: revision + (dirty || !baseVersionId ? 1 : 0),
        title,
        noteCreatedAtMillis,
        createdAtMillis: Date.now(),
        blocks,
        recordings: preservedRecordings,
        preservedRecordings,
        preservedFiles,
        preserveSourceFiles: Boolean(baseVersionId),
        sourceInputJson,
      })
      assertUploadSessionActive(session)
      const archive = await exportAndroidNotePackage(bundle)
      assertUploadSessionActive(session)
      const url = URL.createObjectURL(new Blob([archive as BlobPart], { type: 'application/zip' }))
      const link = document.createElement('a')
      link.href = url
      link.download = `${safePackageName(title)}.zip`
      link.click()
      window.setTimeout(() => URL.revokeObjectURL(url), 1_000)
      setMessage('已导出 Android schema-v1 笔记包，包含正文、原图、可编辑笔迹与 PNG 预览；不含录音。')
    } catch (failure) {
      if (isUploadSessionActive(session)) setError(`${errorText(failure)}。未导出不完整笔记包。`)
    } finally {
      if (isUploadSessionActive(session)) setExporting(false)
    }
  }

  async function downloadOriginalBundle() {
    if (!baseVersionId || downloading) return
    let session: EditorUploadSession
    try {
      session = requireUploadSession()
    } catch {
      return
    }
    setDownloading(true)
    setError('')
    try {
      const download = await api.downloadBundle(baseVersionId, session.controller.signal)
      assertUploadSessionActive(session)
      const url = URL.createObjectURL(download.blob)
      try {
        assertUploadSessionActive(session)
        const link = document.createElement('a')
        link.href = url
        link.download = download.filename
        link.click()
      } finally {
        window.setTimeout(() => URL.revokeObjectURL(url), 1_000)
      }
      setMessage('已下载该固定版本的完整原始材料包。下载不修改材料，也不开放录音编辑。')
    } catch (failure) {
      if (isUploadSessionActive(session)) {
        setError(`${errorText(failure)}。未创建下载；本机草稿保持不变。`)
      }
    } finally {
      if (isUploadSessionActive(session)) setDownloading(false)
    }
  }

  async function promote() {
    if (!baseVersionId || busy || promoteInFlight) return
    setError('')
    setMessage('')
    try {
      const outcome = await onPromoteVersion(baseVersionId)
      if (outcome.status === 'adopted') {
        setMessage(outcome.message)
      } else {
        setError(outcome.message)
      }
    } catch (failure) {
      setError(`${errorText(failure)}。未确认本次选择是否成功，请刷新核对。`)
    }
  }

  async function addPhotos(files: FileList | null) {
    if (!files?.length || !editable) return
    let session: EditorUploadSession
    try {
      session = requireUploadSession()
    } catch {
      return
    }
    setError('')
    const accepted: MaterialDraftBlock[] = []
    for (const file of [...files]) {
      if (file.type !== 'image/jpeg' && file.type !== 'image/png' && file.type !== 'image/webp') {
        setError('Web 材料当前只接受 JPEG/PNG/WebP 照片。')
        continue
      }
      if (file.size > 32 * 1024 * 1024) {
        setError(`照片 ${file.name} 超过 32 MiB，未加入材料。`)
        continue
      }
      accepted.push({
        kind: 'photo',
        id: createMaterialId(),
        assetId: createMaterialId(),
        mimeType: file.type as SupportedPhotoMime,
        bytes: new Uint8Array(await file.arrayBuffer()),
      })
    }
    if (!isUploadSessionActive(session)) return
    if (accepted.length) {
      recordEdit()
      setBlocks((current) => [...current, ...accepted])
      setDirty(true)
    }
  }

  function editMarkdown(id: string, text: string) {
    if (!editable) return
    recordEdit()
    setBlocks((current) => current.map((block) => block.id === id && block.kind === 'markdown'
      ? { ...block, text }
      : block))
    setTextDirty(true)
    setDirty(true)
  }

  function createBlankVersion() {
    if (busy) return
    setFrozen(null)
    setProgress(null)
    setVersionId(createMaterialId())
    setError('')
    setMessage('已放弃本页的提交尝试；部分未完成上传会由服务端按策略过期清理。再次保存会重新提交。')
  }

  const mobileDockBottom = `calc(${keyboardInset}px + env(safe-area-inset-bottom))`
  const editorPaddingBottom = keyboardInset > 0
    ? `calc(6rem + ${keyboardInset}px + env(safe-area-inset-bottom))`
    : undefined

  return <div ref={editorSurfaceRef} className="relative">
    <Card className="overflow-hidden">
    <div className="border-b border-divider bg-[linear-gradient(120deg,var(--color-surface),var(--color-bg))] px-5 py-4">
      <PageHeader className="mb-0" title={baseVersionId ? '继续写这篇笔记' : '新建笔记'} subtitle={baseVersionId ? '标题、正文、照片与手写内容按原顺序编辑。' : '先写下内容，再决定是否保存到当前服务器。'} actions={
        <div className="flex items-center gap-2">
          {dirty && <StatusBadge tone="warn" dot={false}>有未保存更改</StatusBadge>}
          <Button size="sm" variant="primary" loading={busy} disabled={!canSubmit} onClick={() => void save()}>
            <Save className="size-4" aria-hidden />{busy ? '正在保存…' : '保存笔记'}
          </Button>
        </div>
      } />
    </div>

    <div
      className="space-y-4 p-5 pb-24 lg:pb-5"
      style={editorPaddingBottom ? { paddingBottom: editorPaddingBottom } : undefined}
    >
      {legacyNotice && <InlineAlert tone="warn" title="旧闪念兼容副本">{legacyNotice}</InlineAlert>}
      {draftGate.kind === 'restored' && <InlineAlert tone="warn" title="已恢复本机未提交草稿">
        <p>
          这是 {formatTime(draftGate.draft.updatedAt)} 保存在当前浏览器的草稿，尚未保存到服务器；页面显示的内容不是服务器已保存版本。
        </p>
        {draftGate.warning && <p className="mt-1">{draftGate.warning}</p>}
        <div className="mt-2 flex flex-wrap items-center gap-2">
          <Button size="sm" variant="secondary" onClick={() => downloadGateDraft(draftGate)}>下载原始草稿</Button>
          <Button size="sm" variant="ghost" onClick={() => discardGateDraft(draftGate)}>放弃本机草稿</Button>
        </div>
      </InlineAlert>}
      {draftGate.kind === 'stale' && <InlineAlert tone="warn" title="本机草稿基于旧版本，未自动载入">
        <p>
          服务器上的当前内容已经变化。为避免把旧版本附件混入新版本，编辑器没有自动载入本机草稿；草稿仍完整保留在本机。
          在下载或放弃它之前，本页对服务器内容的新修改不会覆盖这份草稿槽。
        </p>
        <div className="mt-2 flex flex-wrap items-center gap-2">
          <Button size="sm" variant="secondary" onClick={() => downloadGateDraft(draftGate)}>下载原始草稿</Button>
          <Button size="sm" variant="ghost" onClick={() => discardGateDraft(draftGate)}>放弃本机草稿</Button>
        </div>
      </InlineAlert>}
      {draftGate.kind === 'corrupt' && <InlineAlert tone="crit" title="本机草稿损坏，未自动覆盖">
        <p>{draftGate.error.message} 损坏原文仍保留在本机，可先下载或另存恢复副本。</p>
        <div className="mt-2 flex flex-wrap items-center gap-2">
          <Button size="sm" variant="secondary" onClick={() => downloadGateDraft(draftGate)}>下载损坏草稿</Button>
          <Button size="sm" variant="ghost" onClick={() => clearCorruptDraft(draftGate)}>备份并释放草稿键</Button>
        </div>
      </InlineAlert>}
      {lockedReason && <InlineAlert tone={!isCurrent ? 'warn' : 'info'}>{lockedReason}</InlineAlert>}
      {searchTarget && (
        <div
          ref={targetNoticeRef}
          role="status"
          aria-label="全文搜索定位"
          tabIndex={-1}
          data-search-target-status={targetStatus}
          data-search-target-field={searchTarget.field}
          data-search-target-index={searchTarget.index ?? undefined}
          className="rounded-ctl border border-info-border bg-info-soft px-3 py-2 text-xs leading-5 text-text-2 outline-none focus-visible:ring-2 focus-visible:ring-primary"
        >
          全文搜索命中：{noteSearchFieldLabel(searchTarget.field)}
          {searchTarget.index !== null
            ? ` · ${noteSearchIndexLabel(searchTarget.field, searchTarget.index)}`
            : ''}。
          {targetStatus === 'missing'
            ? ` ${targetSourceMessage || '当前内容未找到该搜索词，或命中位置已过期；未执行定位，请按关键词核对。'}`
            : targetStatus === 'elsewhere'
              ? ' 该内容不在当前正文编辑区展示，已保留命中来源，请到对应处理页面查看。'
              : targetStatus === 'unavailable'
                ? ` ${targetSourceMessage || '目标来源暂时无法读取或无法唯一核对，未执行定位；这不是“没有匹配”。'}`
              : targetStatus === 'found'
                ? ' 已定位到命中位置。'
                : ' 正在核对命中位置…'}
          {targetStatus === 'found' && targetExcerpt && (
            <span
              data-search-highlight="excerpt"
              className="mt-1 block rounded-ctl bg-primary-soft px-2 py-1 text-[11px] leading-5 text-text-2"
            >
              {targetExcerpt.map((segment, index) => segment.hit
                ? <mark
                  key={index}
                  data-search-highlight-term={segment.text}
                  className="rounded-[3px] bg-warn-soft px-0.5 font-semibold text-text-1"
                >{segment.text}</mark>
                : <span key={index}>{segment.text}</span>)}
            </span>
          )}
        </div>
      )}
      {targetDerivedField && targetStatus === 'found' && (
        <section
          ref={derivedRef}
          tabIndex={-1}
          data-search-derived={targetDerivedField}
          data-search-hit={targetDerivedField}
          data-search-highlight="derived"
          aria-label={`搜索命中的${noteSearchFieldLabel(targetDerivedField)}`}
          className="rounded-ctl border border-primary bg-primary/5 p-3 ring-2 ring-primary/30"
        >
          <div className="mb-1 flex items-center gap-2">
            <StatusBadge tone="info" dot={false} size="xs">搜索命中</StatusBadge>
            <h3 className="text-xs font-semibold text-text-1">
              当前版本的{noteSearchFieldLabel(targetDerivedField)}
            </h3>
          </div>
          <p className="whitespace-pre-wrap text-sm leading-6 text-text-2">
            {(derivedSources[targetDerivedField] ?? '').length > 0
              ? (targetExcerpt ?? []).map((segment, index) => segment.hit
                ? <mark
                  key={index}
                  data-search-highlight-term={segment.text}
                  className="rounded-[3px] bg-warn-soft px-0.5 font-semibold text-text-1"
                >{segment.text}</mark>
                : <span key={index}>{segment.text}</span>)
              : '当前版本没有可展示的整理产物。'}
          </p>
        </section>
      )}
      {showVersionDetails && (
        <section className="rounded-ctl border border-border bg-surface p-3" aria-labelledby="note-save-identity">
          <div className="flex flex-wrap items-center gap-2">
            <h2 id="note-save-identity" className="text-xs font-semibold text-text-1">本次保存回执</h2>
            <StatusBadge tone={isCurrent ? 'ok' : 'warn'} dot={false}>{isCurrent ? '可编辑' : '只读历史版本'}</StatusBadge>
            <StatusBadge className="ml-auto" tone="neutral" dot={false}>修订 {revision}</StatusBadge>
          </div>
          <dl className="mt-2 grid gap-x-4 gap-y-1 text-[11px] leading-5 sm:grid-cols-[8rem_minmax(0,1fr)]">
            <dt className="text-text-4">笔记 ID</dt>
            <dd className="mono break-all text-text-2">{noteId}</dd>
            <dt className="text-text-4">当前载入版本 ID</dt>
            <dd className="mono break-all text-text-2">{baseVersionId ?? '尚未保存'}</dd>
            <dt className="text-text-4">本次保存编号</dt>
            <dd className="mono break-all text-text-2">{versionId}</dd>
            <dt className="text-text-4">本次保存来源版本</dt>
            <dd className="mono break-all text-text-2">{baseVersionId ?? '新建笔记'}</dd>
          </dl>
          <p className="mt-2 text-[11px] leading-5 text-text-3">
            保存编号在提交后由服务器固定为版本 ID；历史版本只读，不能覆盖当前版本。
          </p>
        </section>
      )}
      <div>
        <Label htmlFor="native-note-title">笔记标题</Label>
        <Input ref={titleRef} id="native-note-title" aria-label="笔记标题"
          data-search-hit={targetTitle && targetStatus === 'found' ? 'title' : undefined}
          className={targetTitle && targetStatus === 'found' ? 'mt-1 ring-2 ring-primary/50' : 'mt-1'}
          maxLength={500} value={title}
          disabled={!editable} onChange={(event) => {
            recordEdit()
            setTitle(event.target.value)
            setTextDirty(true)
            setDirty(true)
          }} />
      </div>

      <div className="space-y-3">
        {baseVersionId && <InlineAlert tone="info">已有录音、照片和手写材料会完整保留。当前支持续写正文及追加照片/手写；已有照片或手写原件不能替换或删除。</InlineAlert>}
        {inkEditor && <InkCanvasEditor
          key={inkEditor.sessionId}
          initialInk={inkEditor.ink}
          disabled={!editable}
          isSessionActive={() => isInkSessionActive(inkEditor.sessionId)}
          onPendingChange={(pending) => {
            if (inkSessionIdRef.current === inkEditor.sessionId) setInkPending(pending)
          }}
          onDirty={() => {
            if (isInkSessionActive(inkEditor.sessionId)) {
              recordEdit()
              setDirty(true)
            }
          }}
          onCancel={() => closeInkEditor(inkEditor.sessionId)}
          onSave={(ink, bytes) => {
            if (!isInkSessionActive(inkEditor.sessionId)) return
            recordEdit()
            const inkBlockId = inkEditor.id
            const next = { id: inkBlockId, kind: 'ink' as const, ink, bytes }
            setBlocks((current) => current.some((block) => block.kind === 'ink' && block.id === inkBlockId)
              ? current.map((block) => block.kind === 'ink' && block.id === inkBlockId ? next : block)
              : [...current, next])
            closeInkEditor(inkEditor.sessionId)
            setDirty(true)
          }}
        />}
        {blocks.map((block, index) => block.kind === 'markdown'
          ? <div
            key={block.id}
            data-search-hit={targetBlockId === block.id && targetStatus === 'found' ? 'body' : undefined}
            className={targetBlockId === block.id && targetStatus === 'found'
              ? 'rounded-ctl border border-primary bg-primary/5 p-3 ring-2 ring-primary/30'
              : 'rounded-ctl border border-border bg-bg p-3'}
          >
            <div className="mb-2 flex items-center justify-between gap-2">
              <Label htmlFor={`native-note-block-${block.id}`}>正文块 {index + 1}</Label>
              <span className="flex items-center gap-2">
                {targetBlockId === block.id && targetStatus === 'found' && (
                  <StatusBadge tone="info" dot={false} size="xs">搜索命中</StatusBadge>
                )}
                <span className="text-[11px] text-text-4">Markdown · {block.text.length.toLocaleString()} 字符</span>
              </span>
            </div>
            <Textarea ref={(element) => {
              if (element) blockRefs.current.set(block.id, element)
              else blockRefs.current.delete(block.id)
            }} id={`native-note-block-${block.id}`} aria-label={`正文块 ${index + 1}`} className="min-h-64 font-sans text-sm leading-6"
              value={block.text} disabled={!editable} onChange={(event) => editMarkdown(block.id, event.target.value)} />
          </div>
          : <MaterialImageBlock key={block.id} block={block} index={index} showTechnicalDetails={showVersionDetails} editable={editable && !('sha256' in block)}
            registerRef={(element) => {
              if (element) materialRefs.current.set(block.id, element)
              else materialRefs.current.delete(block.id)
            }}
            searchHit={targetMaterialBlockId === block.id &&
              (targetStatus === 'found' || targetStatus === 'unavailable')
              ? {
                field: targetField as 'image' | 'handwriting',
                sourceId: searchTarget?.sourceMaterialId ?? `${targetField}:${block.id}`,
                versionId: searchTarget?.sourceVersionId ?? null,
                evidenceId: searchTarget?.sourceEvidenceId ?? null,
                status: targetStatus,
                excerpt: targetExcerpt,
                indexLabel: noteSearchIndexLabel(targetField, targetIndex),
              }
              : null}
            onEdit={block.kind === 'ink' && !('sha256' in block) ? () => openInkEditor(block.id, block.ink) : undefined}
            onRemove={block.kind === 'photo' && !('sha256' in block)
              ? () => {
                recordEdit()
                setBlocks((current) => current.filter((item) => item.id !== block.id))
                setDirty(true)
              }
              : undefined} />)}
      </div>

      <div className="flex flex-wrap items-center gap-2 rounded-ctl bg-surface p-3">
        <Button size="sm" disabled={!editable} onClick={() => {
          recordEdit()
          setBlocks((current) => [
            ...current,
            { id: createMaterialId(), kind: 'markdown', text: '' },
          ])
          setDirty(true)
        }}><Plus className="size-4" aria-hidden />添加正文段</Button>
        <Button size="sm" disabled={!editable || Boolean(inkEditor)} onClick={() => openInkEditor(
          createMaterialId(),
          { width: 320, height: 240, strokes: [] },
        )}><PenLine className="size-4" aria-hidden />添加手写卡片</Button>
        <label className={fileLabelClass(editable)}>
          <ImagePlus className="size-4" aria-hidden />添加照片
          <input className="hidden" type="file" aria-label="添加照片" accept="image/jpeg,image/png,image/webp" multiple disabled={!editable}
            onChange={(event) => { void addPhotos(event.target.files); event.currentTarget.value = '' }} />
        </label>
        <label className={fileLabelClass(editable)}>
          <Camera className="size-4" aria-hidden />拍照加入
          <input className="hidden" type="file" aria-label="拍照加入笔记" accept="image/jpeg,image/png,image/webp" capture="environment" disabled={!editable}
            onChange={(event) => { void addPhotos(event.target.files); event.currentTarget.value = '' }} />
        </label>
      </div>

      <section className="space-y-3 rounded-card border border-border bg-surface p-4" aria-labelledby="note-save-heading">
        <div>
          <h2 id="note-save-heading" className="text-sm font-semibold text-text-1">保存与同步</h2>
          <p className="mt-1 text-xs leading-5 text-text-3">
            未保存内容会自动写入当前浏览器的本机草稿，离开或刷新后可在同一账号和服务器下恢复；本机草稿不等于服务器已保存。
          </p>
        </div>
        <label className="flex items-start gap-2 rounded-ctl border border-border bg-bg p-3 text-xs leading-5 text-text-2">
          <input
            type="checkbox"
            className="mt-0.5 size-4 shrink-0"
            aria-label="确认保存到当前服务器"
            checked={storageConsent}
            disabled={!editable || !isCurrent}
            onChange={(event) => setStorageConsent(event.target.checked)}
          />
          <span>
            <span className="block font-medium text-text-1">确认保存到当前服务器</span>
            我确认将本次笔记材料保存到 {serverBinding}。当前账号及该服务器管理员可读取。
          </span>
        </label>
        <div className="flex flex-wrap items-center gap-2">
          <Button size="sm" variant="primary" loading={busy} disabled={!canSubmit} onClick={() => void save()}>
            <Save className="size-4" aria-hidden />{busy ? '正在保存…' : frozen ? '重试同一提交' : '保存笔记'}
          </Button>
          {dirty && <StatusBadge tone="warn" dot={false}>有未保存更改</StatusBadge>}
          {!dirty && baseVersionId && (
            <StatusBadge tone="ok" dot={false}>{showVersionDetails ? '已从服务器载入' : '无未保存更改'}</StatusBadge>
          )}
          {!dirty && !baseVersionId && <StatusBadge tone="neutral" dot={false}>尚未保存</StatusBadge>}
        </div>
        {progress && <div className="rounded-ctl border border-info-border bg-info-soft p-3 text-xs text-text-2">
          <p className="font-medium text-text-1">正在同步笔记</p>
          <p className="mt-1 break-all">
            {progress.completedParts} / {progress.totalParts}
            {showVersionDetails ? ` · ${progress.currentPath}` : ''}
          </p>
        </div>}
        {dirty && draftWritesEnabled && <p className="text-xs leading-5 text-text-3">
          本机草稿：{draftStorageError
            ? '写入失败，当前页面内容仍在'
            : draftLocalSavedAt
              ? `已于 ${formatTime(draftLocalSavedAt)} 写入浏览器，尚未保存到服务器`
              : '等待写入浏览器'}
        </p>}
        {draftOmittedCount > 0 && <InlineAlert tone="warn" title="部分新附件未写入本机草稿">
          {draftOmittedCount} 个新附件超过浏览器本机存储范围。它们仍保留在当前页面，请尽快保存到服务器。
        </InlineAlert>}
        {draftStorageError && <InlineAlert tone="warn" title="本机草稿写入遇到问题">
          <p>{draftStorageError.message}</p>
          {draftStorageError.recoveryKey && <p className="mt-1 break-all text-[11px]">恢复副本键：<span className="mono">{draftStorageError.recoveryKey}</span></p>}
          <div className="mt-2 flex flex-wrap items-center gap-2">
            {draftStorageError.code !== 'cross-tab-conflict' && <Button size="sm" variant="secondary" onClick={retryDraftWrite}>重试写入本机草稿</Button>}
            <Button size="sm" variant="ghost" onClick={downloadCurrentDraft}>下载本页草稿</Button>
          </div>
          {draftStorageError.code === 'cross-tab-conflict' && <p className="mt-1 text-xs">
            为免覆盖另一标签页更新，本页已停止自动写入本机草稿。当前页面内容仍在，可直接保存到服务器。
          </p>}
        </InlineAlert>}
        {error && <InlineAlert tone="crit" title="未完成">{error}</InlineAlert>}
        {message && <InlineAlert tone={message.includes('选择采用哪一份') ? 'warn' : 'ok'}>{message}</InlineAlert>}
      </section>

      <details className="rounded-ctl border border-border px-3 py-2 text-xs leading-5 text-text-3">
        <summary className="cursor-pointer">{showVersionDetails ? '更多：历史材料、下载、导出与诊断' : '更多：下载、导出与诊断'}</summary>
        <div className="mt-3 flex flex-wrap items-center gap-2">
          {showVersionDetails && baseVersionId && !isCurrent && (
            <Button
              size="sm"
              loading={promoteInFlight && promotingVersionId === baseVersionId}
              disabled={promoteInFlight}
              onClick={() => void promote()}
            >
              明确设为当前版本
            </Button>
          )}
          {showVersionDetails && baseVersionId && <Button size="sm" variant="secondary" disabled={downloading} loading={downloading} onClick={() => void downloadOriginalBundle()}>
            <Download className="size-4" aria-hidden />下载完整原始材料包
          </Button>}
          <Button size="sm" variant="ghost" disabled={busy || exporting || Boolean(inkEditor) || inkPending} loading={exporting} onClick={() => void exportPackage()}>
            <Download className="size-4" aria-hidden />导出 Android 笔记包
          </Button>
          {frozen && <Button size="sm" variant="ghost" disabled={busy} onClick={createBlankVersion}><RotateCcw className="size-4" aria-hidden />重新开始保存</Button>}
        </div>
        {showVersionDetails && baseVersionId && <p className="mt-2">原始材料包下载上限为 128 MiB。</p>}
        <p className="mt-2">正文、照片、手写和已有录音材料保持在同一顺序。</p>
      </details>
    </div>
    </Card>
    <div
      ref={mobileActionDockRef}
      role="toolbar"
      aria-label="笔记编辑操作"
      data-native-note-keyboard-dock
      className="fixed inset-x-0 z-40 border-t border-divider bg-bg/95 px-3 py-2 shadow-overlay backdrop-blur lg:hidden"
      style={{ bottom: mobileDockBottom, paddingBottom: 'max(0.5rem, env(safe-area-inset-bottom))' }}
    >
      <div className="mx-auto flex max-w-3xl items-center gap-2">
        <span className="min-w-0 flex-1 truncate text-xs text-text-3">
          {dirty ? '有未保存更改' : baseVersionId ? '已从服务器载入' : '尚未保存'}
        </span>
        <Button size="sm" variant="primary" loading={busy} disabled={!canSubmit} onClick={() => void save()}>
          <Save className="size-4" aria-hidden />{busy ? '正在保存…' : '保存笔记'}
        </Button>
      </div>
    </div>
  </div>
}

function MaterialImageBlock({
  block,
  index,
  showTechnicalDetails,
  editable,
  registerRef,
  searchHit,
  onEdit,
  onRemove,
}: {
  block: Extract<MaterialDraftBlock, { kind: 'photo' | 'ink' }>
  index: number
  showTechnicalDetails: boolean
  editable: boolean
  registerRef?: (element: HTMLDivElement | null) => void
  searchHit?: {
    field: 'image' | 'handwriting'
    sourceId: string
    versionId: string | null
    evidenceId: string | null
    status: 'found' | 'unavailable'
    excerpt: NoteSearchExcerptSegment[] | null
    indexLabel: string
  } | null
  onEdit?: () => void
  onRemove?: () => void
}) {
  return <div
    ref={registerRef}
    tabIndex={searchHit ? -1 : undefined}
    data-photo-placement={block.kind === 'photo' ? block.placement ?? 'inline' : undefined}
    data-photo-block-id={block.kind === 'photo' ? block.id : undefined}
    data-photo-asset-id={block.kind === 'photo' ? block.assetId : undefined}
    data-search-source-id={searchHit?.sourceId}
    data-search-source-version={searchHit?.versionId ?? undefined}
    data-search-source-evidence={searchHit?.evidenceId ?? undefined}
    data-search-hit={searchHit?.status === 'found' ? searchHit.field : undefined}
    data-search-highlight={searchHit?.status === 'found' ? 'material' : undefined}
    data-search-material-status={searchHit?.status}
    className={`overflow-hidden rounded-ctl border bg-bg outline-none ${searchHit?.status === 'found'
      ? 'border-primary ring-2 ring-primary/30'
      : 'border-border'}`}
  >
    <PreviewImage bytes={block.bytes} mimeType={block.kind === 'photo' ? block.mimeType : 'image/png'}
      alt={block.kind === 'photo' ? `正文照片 ${index + 1}` : `手写卡片 ${index + 1}`} />
    <div className="flex flex-wrap items-center gap-2 border-t border-divider px-3 py-2">
      <div>
        <p className="text-xs font-medium text-text-1">{block.kind === 'photo' ? `照片 ${index + 1}` : `手写卡片 ${index + 1}`}</p>
        {showTechnicalDetails && (
          <p className="break-all text-[11px] text-text-4">{block.kind === 'photo' ? block.assetId : '原始向量、尺寸与身份随 note.json 保留'}</p>
        )}
      </div>
      <StatusBadge className="ml-auto" tone={block.kind === 'photo' ? 'info' : 'neutral'} dot={false}>
        {block.kind === 'photo' ? '照片原字节' : '可编辑向量'}
      </StatusBadge>
      {searchHit?.status === 'found' && (
        <StatusBadge tone="info" dot={false} size="xs">搜索命中</StatusBadge>
      )}
      {onEdit && <Button size="sm" variant="ghost" disabled={!editable} onClick={onEdit} aria-label={`编辑手写卡片 ${index + 1}`}>
        <PenLine className="size-3.5" aria-hidden />编辑
      </Button>}
      {onRemove && <Button size="sm" variant="danger-soft" disabled={!editable} onClick={onRemove} aria-label={`移除照片 ${index + 1}`}>
        <Trash2 className="size-3.5" aria-hidden />
      </Button>}
    </div>
    {searchHit?.status === 'found' && searchHit.excerpt && (
      <div data-search-material-excerpt className="border-t border-divider bg-primary/5 px-3 py-2">
        <p className="text-[11px] font-medium text-text-2">
          搜索命中的{searchHit.field === 'image' ? '图片文字' : '手写文字'}
          {searchHit.indexLabel ? ` · ${searchHit.indexLabel}` : ''}
        </p>
        <p className="mt-1 whitespace-pre-wrap text-xs leading-5 text-text-2">
          {searchHit.excerpt.map((segment, segmentIndex) => segment.hit
            ? <mark
              key={segmentIndex}
              data-search-highlight-term={segment.text}
              className="rounded-[3px] bg-warn-soft px-0.5 font-semibold text-text-1"
            >{segment.text}</mark>
            : <span key={segmentIndex}>{segment.text}</span>)}
        </p>
      </div>
    )}
    {searchHit?.status === 'unavailable' && (
      <p data-search-material-unavailable className="border-t border-divider px-3 py-2 text-[11px] leading-5 text-text-3">
        已定位到这张材料卡，但搜索响应没有可核对的识别摘录，未显示高亮；这不是“没有匹配”。
      </p>
    )}
  </div>
}

function PreviewImage({ bytes, mimeType, alt }: { bytes: Uint8Array; mimeType: string; alt: string }) {
  const [url, setUrl] = useState('')
  useEffect(() => {
    const next = URL.createObjectURL(new Blob([bytes as BlobPart], { type: mimeType }))
    setUrl(next)
    return () => URL.revokeObjectURL(next)
  }, [bytes, mimeType])
  return url
    ? <img src={url} alt={alt} className="max-h-72 w-full object-contain bg-surface" />
    : <div className="h-40 bg-surface" aria-hidden />
}

function safePackageName(value: string) {
  const normalized = value.trim().replace(/[\\/:*?"<>|\u0000-\u001f]/g, '_').replace(/[. ]+$/g, '').slice(0, 80)
  return normalized || 'PIM-note'
}

function fileLabelClass(enabled: boolean) {
  return `inline-flex h-8 cursor-pointer items-center justify-center gap-1.5 rounded-ctl border border-border bg-bg px-3 text-[13px] font-medium text-text-1 hover:border-border-strong hover:bg-surface ${enabled ? '' : 'pointer-events-none opacity-50'}`
}

function errorText(error: unknown) {
  if (error instanceof ApiError) {
    return [
      error.message,
      error.status > 0 ? `HTTP ${error.status}` : null,
      error.code >= 0 ? `错误码 ${error.code}` : null,
      error.correlationId ? `关联编号 ${error.correlationId}` : null,
    ].filter(Boolean).join(' · ')
  }
  return error instanceof Error ? error.message : '请求失败，请刷新核对'
}

interface EditorUploadSession {
  noteId: string
  baseVersionId: string | null
  controller: AbortController
}
