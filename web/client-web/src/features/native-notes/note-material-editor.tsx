import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useQueries, useQuery } from '@tanstack/react-query'
import { Download, ImagePlus, RotateCcw, Save } from 'lucide-react'
import { Button, Card, InlineAlert, Input, Label, PageHeader, Skeleton, StatusBadge } from '@/components/ui'
import { formatTime } from '@/lib/datetime'
import { ApiError } from '@/api/client'
import { revealInScrollContainer } from '@/lib/scroll-container'
import {
  buildMaterialBundle,
  createMaterialId,
  hydrateInkMaterialBlock,
  hydrateParsedPhotos,
  isExistingInkBlock,
  parseMaterialVersion,
  type MaterialBundle,
  type MaterialDraftBlock,
  type NoteMaterialVersion,
  type NoteMaterialUpload,
  type ParsedNoteMaterial,
} from './material-model'
import type {
  NativeNoteEditHistoryOperation,
  NativeNotesClient,
} from './api'
import { loadTranscriptSource } from './transcript-source'
import { cacheNoteContent, cacheNoteTranscript } from '@/features/search/local-note-search'
import type { PromoteVersionOutcome } from './note-version-panel'
import {
  MaterialUploadRetryExhaustedError,
  uploadMaterialBundle,
  type MaterialUploadProgress,
} from './upload-engine'
import { ContinuousMaterialEditor, type ContinuousMaterialEditorHandle } from './continuous-material-editor'
import { exportAndroidNotePackage } from './material-package'
import { NoteExportDialog } from './note-export-dialog'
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
  recordNativeNoteRecoveryFailure,
  recordNativeNoteRecoveryRetrySuccess,
} from './native-note-diagnostics'
import {
  clearNoteDraft,
  clearNoteDraftForConfirmedUpload,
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

export type EndWithoutSaveReason = 'unchanged' | 'empty'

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
  onSaved: (upload: NoteMaterialUpload, outcome?: 'save' | 'end', background?: boolean) => void
  onEnded?: (reason: EndWithoutSaveReason) => void
  onSaveFailed?: (noteId: string, reason: string) => void
  promoteInFlight: boolean
  promotingVersionId: string
  onPromoteVersion: (versionId: string) => Promise<PromoteVersionOutcome>
  onRecoverDraft?: (draft: StoredNoteDraft) => void
  onLocalDraftChange?: () => void
  onEditHistoryChanged?: () => Promise<unknown>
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
  onSaved: (upload: NoteMaterialUpload, outcome?: 'save' | 'end', background?: boolean) => void
  onEnded?: (reason: EndWithoutSaveReason) => void
  onSaveFailed?: (noteId: string, reason: string) => void
  promoteInFlight: boolean
  promotingVersionId: string
  onPromoteVersion: (versionId: string) => Promise<PromoteVersionOutcome>
  onLocalDraftChange?: () => void
  onEditHistoryChanged?: () => Promise<unknown>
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
  onEnded,
  onSaveFailed,
  promoteInFlight,
  promotingVersionId,
  onPromoteVersion,
  onRecoverDraft,
  onLocalDraftChange,
  onEditHistoryChanged,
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
      onEnded={onEnded}
      onSaveFailed={onSaveFailed}
      promoteInFlight={promoteInFlight}
      promotingVersionId={promotingVersionId}
      onPromoteVersion={onPromoteVersion}
      onLocalDraftChange={onLocalDraftChange}
      onEditHistoryChanged={onEditHistoryChanged}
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
      onEnded={onEnded}
      onSaveFailed={onSaveFailed}
      promoteInFlight={promoteInFlight}
      promotingVersionId={promotingVersionId}
      onPromoteVersion={onPromoteVersion}
      onLocalDraftChange={onLocalDraftChange}
      onEditHistoryChanged={onEditHistoryChanged}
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
        <p className="text-xs leading-5 text-text-3">这些内容保存在当前浏览器，尚未保存到服务器。</p>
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
    if (initialLoad.draft.baseVersionId !== props.baseVersionId &&
        !initialLoad.draft.pendingUpload) return null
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
    if (initialLoad.draft.baseVersionId !== props.baseVersionId &&
        !initialLoad.draft.pendingUpload) {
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

  if (initialLoad.status === 'ok' && initialLoad.draft.baseVersionId !== props.baseVersionId) {
    return <DraftBaseRecoveryEditor props={props} draft={initialLoad.draft} />
  }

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

function DraftBaseRecoveryEditor({ props, draft }: { props: LoadedEditorProps; draft: StoredNoteDraft }) {
  const baseVersionId = draft.baseVersionId
  const material = useQuery({
    queryKey: ['native-note-material-draft-base', props.ownerId, props.serverBinding, baseVersionId],
    queryFn: ({ signal }) => props.api.version(baseVersionId!, signal),
    enabled: Boolean(baseVersionId),
  })
  const hydrated = useQuery({
    queryKey: ['native-note-material-draft-base-hydrated', props.ownerId, props.serverBinding, baseVersionId],
    queryFn: async ({ signal }) => {
      const loaded = material.data
      if (!loaded) throw new Error('本机草稿基版本尚未载入')
      const parsed = parseMaterialVersion(loaded)
      const blocks = await hydrateParsedPhotos(
        parsed,
        loaded,
        (versionId, fileIndex) => props.api.fileBytes(versionId, fileIndex, signal),
      )
      return { parsed, blocks }
    },
    enabled: Boolean(material.data),
  })

  if (!baseVersionId) {
    const emptyBlocks: MaterialDraftBlock[] = [{
      id: createMaterialId(),
      kind: 'markdown',
      text: '',
    }]
    return <DraftAwareEditor
      {...props}
      key={`local-new/${draft.binding.noteId}`}
      title=""
      blocks={emptyBlocks}
      baseVersionId={null}
      isCurrent
      folderId={draft.folderId}
    />
  }

  if (material.isError || hydrated.isError) {
    return <LoadFailureCard
      title="本机草稿基版本读取失败"
      detail={errorText(material.error ?? hydrated.error)}
      retrying={material.isFetching || hydrated.isFetching}
      onRetry={() => {
        if (material.isError) void material.refetch()
        if (hydrated.isError) void hydrated.refetch()
      }}
    />
  }
  if (!material.data || !hydrated.data) {
    return <Card className="space-y-3 p-5"><Skeleton className="h-9 w-2/3" /><Skeleton className="h-56" /><p className="text-xs text-text-3">正在读取本机草稿所依据的服务器版本…</p></Card>
  }

  const parsed = hydrated.data.parsed
  if (parsed.noteId !== props.noteId || parsed.versionId !== baseVersionId) {
    return <LoadFailureCard
      title="本机草稿基版本不匹配"
      detail="服务器返回的材料与本机草稿绑定不一致。草稿仍保存在当前浏览器中。"
      retrying={false}
      onRetry={() => void material.refetch()}
    />
  }

  return <DraftAwareEditor
    {...props}
    key={`draft-base/${baseVersionId}`}
    title={parsed.title}
    blocks={hydrated.data.blocks}
    revision={parsed.revision}
    noteCreatedAtMillis={parsed.createdAtMillis}
    noteUpdatedAt={material.data.upload.lastModifiedAt}
    baseVersionId={parsed.versionId}
    isCurrent
    preservedRecordings={parsed.recordingEntries}
    preservedFiles={parsed.manifestFiles}
    sourceInputJson={parsed.sourceInputJson}
    derivedSummary={parsed.summary}
    derivedOverview={parsed.overview}
    derivedTags={parsed.tags}
  />
}

function LoadedEditor({
  ownerId,
  noteId,
  title: initialTitle,
  blocks: initialBlocks,
  revision,
  noteCreatedAtMillis: initialNoteCreatedAtMillis,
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
  onEnded,
  onSaveFailed,
  promoteInFlight,
  promotingVersionId,
  onPromoteVersion,
  onLocalDraftChange,
  onEditHistoryChanged,
  serverTitle: serverDisplayTitle = initialTitle,
  serverBlocks: serverDisplayBlocks = initialBlocks,
  draftScope,
  initialDraftGate = { kind: 'none' },
  rememberedTargetBlockId = null,
  onTargetBlockResolved,
  folderId,
}: LoadedEditorProps) {
  const initialRestoredDraft = initialDraftGate.kind === 'restored' ? initialDraftGate.draft : null
  const previewRepairPending = isCurrent && initialBlocks.some((block) =>
    isExistingInkBlock(block) && block.previewNeedsSync === true)
  const [noteCreatedAtMillis] = useState(
    () => initialRestoredDraft?.noteCreatedAtMillis ?? initialNoteCreatedAtMillis,
  )
  const [baseVersionId, setBaseVersionId] = useState(
    initialRestoredDraft?.baseVersionId ?? initialBaseVersionId,
  )
  const [title, setTitle] = useState(initialTitle)
  const [blocks, setBlocks] = useState<MaterialDraftBlock[]>(initialBlocks)
  const [versionId, setVersionId] = useState(
    () => initialRestoredDraft?.pendingUpload?.versionId ?? createMaterialId(),
  )
  const [frozen, setFrozen] = useState<MaterialBundle | null>(null)
  const [progress, setProgress] = useState<MaterialUploadProgress | null>(null)
  const [busy, setBusy] = useState(false)
  const saveInProgressRef = useRef(false)
  const [editHistoryBusy, setEditHistoryBusy] = useState(false)
  const [editHistoryActionError, setEditHistoryActionError] = useState('')
  const [exporting, setExporting] = useState(false)
  const [downloading, setDownloading] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  // Online note contents are part of the authenticated native-note workflow.
  // Keep the legacy draft field populated for older server/API compatibility.
  const storageConsent = true
  const [dirty, setDirty] = useState(Boolean(initialRestoredDraft) || previewRepairPending)
  const [textDirty, setTextDirty] = useState(Boolean(initialRestoredDraft) || previewRepairPending)
  const [inkPending, setInkPending] = useState(false)
  const [continuousInkOpen, setContinuousInkOpen] = useState(false)
  const [hasEditorContent, setHasEditorContent] = useState(initialBlocks.some((block) =>
    block.kind !== 'markdown' || block.text.trim().length > 0))
  const editHistory = useQuery({
    queryKey: ['native-note-edit-history', ownerId, serverBinding, noteId],
    queryFn: ({ signal }) => api.editHistory(noteId, signal),
    enabled: Boolean(initialBaseVersionId && isCurrent),
    refetchOnWindowFocus: true,
  })
  const [draftGate, setDraftGate] = useState<DraftGate>(initialDraftGate)
  const [draftStorageError, setDraftStorageError] = useState<NoteDraftStorageError | null>(null)
  const [draftLocalSavedAt, setDraftLocalSavedAt] = useState<string | null>(initialRestoredDraft?.updatedAt ?? null)
  const [draftOmittedCount, setDraftOmittedCount] = useState(initialRestoredDraft?.omittedAttachmentCount ?? 0)
  const [draftWritesPaused, setDraftWritesPaused] = useState(false)
  const uploadSessionRef = useRef<EditorUploadSession | null>(null)
  const editorMountedRef = useRef(true)
  const pendingUploadRef = useRef(initialRestoredDraft?.pendingUpload ?? null)
  const saveRef = useRef<(() => Promise<boolean>) | null>(null)
  const autoSyncRestoredDraftRef = useRef(Boolean(
    initialRestoredDraft && !initialRestoredDraft.pendingUpload?.manualRetryRequired,
  ))
  const autoSaveBlockedGenerationRef = useRef<number | null>(null)
  const followUpAutoSaveRef = useRef(false)
  const draftRevisionRef = useRef(initialRestoredDraft?.localRevision ?? 0)
  const draftSnapshotRef = useRef<NoteDraftSnapshot>({
    title: initialTitle,
    blocks: initialBlocks,
    baseVersionId,
    noteCreatedAtMillis,
    folderId: folderId ?? null,
    storageConsent,
    ...(pendingUploadRef.current ? { pendingUpload: pendingUploadRef.current } : {}),
  })
  const draftDirtyRef = useRef(Boolean(initialRestoredDraft) || previewRepairPending)
  const draftGateRef = useRef<DraftGate>(initialDraftGate)
  const draftWritesBlockedRef = useRef(false)
  const draftDiscardEpochAtMountRef = useRef(draftScope ? noteDraftDiscardEpoch(draftScope) : 0)
  const onLocalDraftChangeRef = useRef(onLocalDraftChange)
  const editGenerationRef = useRef(0)
  const continuousEditorRef = useRef<ContinuousMaterialEditorHandle>(null)
  const recordEdit = useCallback(() => {
    editGenerationRef.current += 1
    autoSaveBlockedGenerationRef.current = null
    draftWritesBlockedRef.current = false
    if (pendingUploadRef.current) {
      pendingUploadRef.current = null
      setVersionId(createMaterialId())
      setFrozen(null)
    }
  }, [])
  async function applySharedEditHistory(action: 'undo' | 'redo') {
    if (editHistoryBusy || dirty || busy || !baseVersionId || !isCurrent) return
    setEditHistoryBusy(true)
    setEditHistoryActionError('')
    try {
      const latest = await api.editHistory(noteId)
      if (action === 'undo' ? !latest.canUndo : !latest.canRedo) {
        await editHistory.refetch()
        return
      }
      const request: NativeNoteEditHistoryOperation = {
        operationId: createMaterialId(),
        expectedUserId: ownerId,
        expectedHistoryRevision: latest.revision,
      }
      if (action === 'undo') await api.undoEditHistory(noteId, request)
      else await api.redoEditHistory(noteId, request)
      await editHistory.refetch()
      setMessage(action === 'undo' ? '已撤销上一步笔记修改。' : '已重做上一步笔记修改。')
      if (onEditHistoryChanged) {
        try {
          await onEditHistoryChanged()
        } catch (refreshFailure) {
          setEditHistoryActionError('修改已提交，但页面回读失败：' + errorText(refreshFailure))
        }
      }
    } catch (failure) {
      setEditHistoryActionError((action === 'undo' ? '撤销' : '重做') +
        '状态未确认：' + errorText(failure))
      await editHistory.refetch()
      if (onEditHistoryChanged) {
        try {
          await onEditHistoryChanged()
        } catch {
          // The operation result remains uncertain. The visible error keeps the user in place.
        }
      }
    } finally {
      setEditHistoryBusy(false)
    }
  }
  const editable = !exporting && isCurrent && (!frozen || busy)
  const titleRef = useRef<HTMLInputElement>(null)
  const editorSurfaceRef = useRef<HTMLDivElement>(null)
  const mobileActionDockRef = useRef<HTMLDivElement>(null)
  const [keyboardInset, setKeyboardInset] = useState(0)
  const useSharedEditHistory = Boolean(baseVersionId && isCurrent && !dirty && !busy && !frozen)
  const loadRecordingFile = useCallback(async (fileIndex: number, signal: AbortSignal) => {
    if (!baseVersionId) throw new Error('当前笔记没有可读取的固定录音版本')
    return api.fileBytes(baseVersionId, fileIndex, signal)
  }, [api, baseVersionId])
  const editHistoryReadError = editHistoryActionError ||
    (editHistory.isError ? errorText(editHistory.error) : '')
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
        const element = block
          ? editorSurfaceRef.current?.querySelector<HTMLElement>(
            'textarea[data-pim-markdown-block-id="' + block.id + '"], [data-pim-markdown-block-id="' + block.id + '"]',
          ) ?? null
          : null
        if (!element) return false
        const elementText = element instanceof HTMLTextAreaElement
          ? element.value
          : element.textContent ?? ''
        const found = noteSearchTextMatches(
          elementText,
          targetQuery,
        )
        finish(found ? 'found' : 'missing',
          found || !rememberedTargetBlockId ? null : '该处已更新')
        if (found && element) {
          setTargetBlockId(block!.id)
          setTargetExcerpt(noteSearchExcerpt(elementText, targetQuery))
          focusElement(element)
          const term = firstNoteSearchTermPosition(elementText, targetQuery)
          if (term && (element instanceof HTMLTextAreaElement || element instanceof HTMLInputElement)) {
            element.setSelectionRange(term.at, term.at + term.term.length)
          }
          onTargetBlockResolved?.(block!.id)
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
      const element = editorSurfaceRef.current?.querySelector<HTMLElement>(
        '[data-material-block-id="' + materialBlockId + '"]',
      ) ?? null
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
    draftSnapshotRef.current = {
      title, blocks, baseVersionId, noteCreatedAtMillis, folderId: folderId ?? null, storageConsent,
      ...(pendingUploadRef.current ? { pendingUpload: pendingUploadRef.current } : {}),
    }
  }, [baseVersionId, blocks, folderId, noteCreatedAtMillis, title])
  useLayoutEffect(() => {
    draftDirtyRef.current = dirty || inkPending
  }, [dirty, inkPending])
  useLayoutEffect(() => {
    draftGateRef.current = draftGate
  }, [draftGate])
  useLayoutEffect(() => {
    onLocalDraftChangeRef.current = onLocalDraftChange
  }, [onLocalDraftChange])
  const draftWritesEnabled = Boolean(
    draftScope && isUsableNoteDraftScope(draftScope) &&
    (draftGate.kind === 'none' || draftGate.kind === 'restored') &&
    !draftWritesPaused,
  )
  const persistDraft = useCallback((snapshot?: NoteDraftSnapshot, force = false, notify = true) => {
    if (!draftScope || !isUsableNoteDraftScope(draftScope)) return null
    if (noteDraftDiscardEpoch(draftScope) !== draftDiscardEpochAtMountRef.current) return null
    if (draftWritesBlockedRef.current) return null
    const gate = draftGateRef.current
    if (gate.kind === 'stale' || gate.kind === 'corrupt') return null
    if (!draftDirtyRef.current && !force) return null
    const current = snapshot ?? draftSnapshotRef.current
    const pendingUpload = pendingUploadRef.current
    const persistedSnapshot: NoteDraftSnapshot = {
      ...current,
      storageConsent,
      ...(pendingUpload ? { pendingUpload } : { pendingUpload: undefined }),
    }
    const result = saveNoteDraft(draftScope, persistedSnapshot, draftRevisionRef.current)
    if (result.ok) {
      draftRevisionRef.current = result.draft.localRevision
      if (notify) {
        setDraftStorageError(null)
        setDraftLocalSavedAt(result.draft.updatedAt)
        setDraftOmittedCount(result.draft.omittedAttachmentCount ?? 0)
        onLocalDraftChange?.()
      }
      return result
    }
    if (notify) setDraftStorageError(result.error)
    if (result.error.code === 'cross-tab-conflict') {
      draftWritesBlockedRef.current = true
      if (notify) setDraftWritesPaused(true)
    }
    return result
  }, [draftScope, onLocalDraftChange])
  const persistDraftRef = useRef(persistDraft)
  useLayoutEffect(() => {
    persistDraftRef.current = persistDraft
  }, [persistDraft])
  const persistOnUnmount = useCallback(() => {
    if (!draftScope) return
    persistDraftRef.current(undefined, false, false)
    onLocalDraftChangeRef.current?.()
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
    (blocks.length > 0 || hasEditorContent) && !continuousInkOpen && !inkPending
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
        const viewport = window.visualViewport
        const viewportHeight = viewport?.height ?? window.innerHeight
        const dockHeight = mobileActionDockRef.current?.getBoundingClientRect().height ?? 0
        const visibleBottom = viewportHeight + (viewport?.offsetTop ?? 0) - dockHeight - 8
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
    inkEditorOpen: continuousInkOpen,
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
    if (session.controller.signal.aborted) {
      const failure = new Error('当前笔记编辑会话已结束，已停止旧材料上传')
      failure.name = 'AbortError'
      throw failure
    }
  }, [])

  async function retryInkMaterial(blockId: string) {
    const expectedVersionId = baseVersionId
    if (!expectedVersionId) return undefined
    const session = uploadSessionRef.current
    if (!session || session.noteId !== noteId || session.baseVersionId !== expectedVersionId ||
        session.controller.signal.aborted) return undefined
    const currentBlocks = continuousEditorRef.current?.getBlocks() ?? blocks
    const startingBlock = currentBlocks.find((block) => block.id === blockId)
    if (!startingBlock || !isExistingInkBlock(startingBlock)) return undefined
    const startingHash = startingBlock.sha256
    const startingInk = JSON.stringify(startingBlock.ink)
    try {
      const material = await api.version(expectedVersionId, session.controller.signal)
      assertUploadSessionActive(session)
      if (baseVersionId !== expectedVersionId) return undefined
      const parsed = parseMaterialVersion(material)
      const parsedBlock = parsed.blocks.find((block) => block.id === blockId)
      if (!parsedBlock || parsedBlock.kind !== 'ink') {
        throw new Error('当前固定版本中找不到这张手写卡片，未替换正文内容')
      }
      const recovered = await hydrateInkMaterialBlock(
        parsedBlock,
        (fileIndex) => api.fileBytes(expectedVersionId, fileIndex, session.controller.signal),
      )
      assertUploadSessionActive(session)
      if (baseVersionId !== expectedVersionId) return undefined
      const latestBlocks = continuousEditorRef.current?.getBlocks() ?? blocks
      const latestBlock = latestBlocks.find((block) => block.id === blockId)
      if (!latestBlock || !isExistingInkBlock(latestBlock) || latestBlock.sha256 !== startingHash ||
          JSON.stringify(latestBlock.ink) !== startingInk) return undefined
      if (!isExistingInkBlock(recovered) || !recovered.recoveryError) {
        recordNativeNoteRecoveryRetrySuccess(blockId, 'restore-read')
      }
      return recovered
    } catch (failure) {
      if (!isUploadSessionActive(session) || (failure instanceof Error && failure.name === 'AbortError')) {
        throw failure
      }
      recordNativeNoteRecoveryFailure(blockId, 'restore-read', failure instanceof Error
        ? failure
        : new Error('手写原稿恢复失败'))
      throw failure
    }
  }

  const isUploadSessionActive = (session: EditorUploadSession) =>
    !session.controller.signal.aborted

  useEffect(() => {
    editorMountedRef.current = true
    return () => { editorMountedRef.current = false }
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    uploadSessionRef.current = { noteId, baseVersionId, controller }
    return () => {
      if (uploadSessionRef.current?.controller === controller) uploadSessionRef.current = null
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

  async function loadRecordingMarkers(signal: AbortSignal) {
    const recordingIds = preservedRecordings.flatMap((recording) => {
      if (!recording || typeof recording !== 'object' || Array.isArray(recording)) return []
      const id = (recording as Record<string, unknown>).id
      return typeof id === 'string' && id ? [id] : []
    })
    const snapshots = await Promise.all(recordingIds.map(async (recordingId) => {
      const response = await api.recordingMarkers(noteId, recordingId, signal)
      return [recordingId, response.items.map((marker) => ({
        id: marker.id,
        offsetSamples: marker.offsetSamples,
        text: marker.text,
        createdAtMillis: marker.createdAtMillis,
        updatedAtMillis: marker.updatedAtMillis,
      }))] as const
    }))
    return Object.fromEntries(snapshots)
  }

  async function save(outcome: 'save' | 'end' = 'save', allowManualRetry = false): Promise<boolean> {
    if (busy || saveInProgressRef.current || continuousInkOpen || inkPending || !isCurrent) return false
    if (!allowManualRetry && autoSaveBlockedGenerationRef.current === editGenerationRef.current) return false
    if (pendingUploadRef.current?.manualRetryRequired && !allowManualRetry) return false
    followUpAutoSaveRef.current = false
    let saveBlocks: MaterialDraftBlock[]
    try {
      saveBlocks = continuousEditorRef.current?.getBlocks() ?? blocks
    } catch (failure) {
      setError(errorText(failure) + '。当前草稿仍保留在本页，未提交任何内容。')
      return false
    }
    if (!saveBlocks.length) return false
    setBlocks(saveBlocks)
    const submittedGeneration = editGenerationRef.current
    let session: EditorUploadSession
    try {
      session = requireUploadSession()
    } catch {
      return false
    }
    saveInProgressRef.current = true
    autoSyncRestoredDraftRef.current = false
    setBusy(true)
    autoSaveBlockedGenerationRef.current = null
    setError('')
    setMessage('正在同步到当前服务器…')
    const savedUpload = pendingUploadRef.current
    const pendingUpload = savedUpload?.manualRetryRequired
      ? {
          versionId: savedUpload.versionId,
          revision: savedUpload.revision,
          savedAtMillis: savedUpload.savedAtMillis,
        }
      : savedUpload ?? { versionId, revision: revision + 1, savedAtMillis: Date.now() }
    pendingUploadRef.current = pendingUpload
    setVersionId(pendingUpload.versionId)
    const submittedSnapshot: NoteDraftSnapshot = {
      title,
      blocks: saveBlocks,
      baseVersionId,
      noteCreatedAtMillis,
      folderId: folderId ?? null,
      storageConsent,
      pendingUpload,
    }
    draftSnapshotRef.current = submittedSnapshot
    const submittedDraftWrite = persistDraftRef.current(submittedSnapshot, true)
    draftWritesBlockedRef.current = true
    try {
      let batch = frozen
      if (!batch) {
        const recordingMarkers = await loadRecordingMarkers(session.controller.signal)
        assertUploadSessionActive(session)
        batch = await buildMaterialBundle({
          versionId: pendingUpload.versionId,
          noteId,
          baseVersionId,
          revision: pendingUpload.revision,
          title,
          noteCreatedAtMillis,
          noteUpdatedAtMillis: pendingUpload.savedAtMillis,
          createdAtMillis: pendingUpload.savedAtMillis,
          blocks: saveBlocks,
          recordings: preservedRecordings,
          preservedRecordings,
          preservedFiles,
          preserveSourceFiles: false,
          sourceInputJson,
          recordingMarkers,
        })
        if (!isUploadSessionActive(session)) return false
        setFrozen(batch)
        setDirty(true)
      }
      const upload = await uploadMaterialBundle(
        batch,
        api,
        {
          storageConsent,
          identityScope: { ownerId, serverBinding },
          signal: session.controller.signal,
          assertActive: () => assertUploadSessionActive(session),
          cloneSourceVersionId: baseVersionId ?? undefined,
          expectedCurrentVersionId: baseVersionId,
          folderId: folderId ?? null,
          onRetry: (attempt) => {
            if (editorMountedRef.current) {
              setMessage(`网络暂时不可用或服务器忙碌，正在等待后自动续传（第 ${attempt} / 8 次）`)
            }
          },
          onWaitingForNetwork: (waiting) => {
            if (editorMountedRef.current) {
              setMessage(waiting
                ? '网络已断开，等待恢复后从服务器已确认的位置继续同步。'
                : '网络已恢复，正在从服务器已确认的位置继续同步。')
            }
          },
        },
        (nextProgress) => {
          if (editorMountedRef.current) setProgress(nextProgress)
        },
      )
      assertUploadSessionActive(session)
      const changedDuringUpload = editGenerationRef.current !== submittedGeneration
      const gate = draftGateRef.current
      const draftSlotBelongsToThisEditor = gate.kind === 'none' || gate.kind === 'restored'
      let cleared: ReturnType<typeof clearNoteDraftForConfirmedUpload> | null = null
      if (!changedDuringUpload && draftSlotBelongsToThisEditor &&
          draftScope && isUsableNoteDraftScope(draftScope)) {
        if (submittedDraftWrite?.ok) {
          cleared = clearNoteDraftForConfirmedUpload(draftScope, submittedSnapshot,
            upload.versionId, submittedDraftWrite.draft.localWriteId)
        }
      } else {
        draftWritesBlockedRef.current = false
      }
      if (cleared?.ok && draftScope) {
        markNoteDraftDiscarded(draftScope)
        draftRevisionRef.current = 0
        draftWritesBlockedRef.current = true
        draftGateRef.current = { kind: 'none' }
        if (editorMountedRef.current) {
          setDraftWritesPaused(false)
          setDraftGate({ kind: 'none' })
          setDraftLocalSavedAt(null)
          setDraftOmittedCount(0)
          setDraftStorageError(null)
        }
        onLocalDraftChange?.()
      } else if (cleared?.ok === false && editorMountedRef.current) {
        setDraftStorageError(cleared.error)
        setDraftWritesPaused(true)
      }
      if (upload.isCurrent) {
        continuousEditorRef.current?.markInkPreviewsSynced(saveBlocks)
        continuousEditorRef.current?.resetLocalHistory()
      }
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
          blocks: saveBlocks,
          summary: derivedSummary,
          overview: derivedOverview,
          tags: derivedTags,
        })
      }
      if (changedDuringUpload) {
        followUpAutoSaveRef.current = true
        const nextBaseVersionId = upload.isCurrent ? upload.versionId : baseVersionId
        pendingUploadRef.current = null
        const currentSnapshot = {
          ...draftSnapshotRef.current,
          baseVersionId: nextBaseVersionId,
          pendingUpload: undefined,
        }
        if (editorMountedRef.current) {
          setBaseVersionId(nextBaseVersionId)
          setVersionId(createMaterialId())
          setFrozen(null)
          setProgress(null)
        }
        draftSnapshotRef.current = currentSnapshot
        draftWritesBlockedRef.current = false
        draftDirtyRef.current = true
        persistDraftRef.current(currentSnapshot, true)
        if (editorMountedRef.current) {
          setMessage(upload.hasConflict
            ? '本次内容已保存，但服务器存在冲突；上传期间的新修改仍保留在页面中，请先处理冲突再保存。'
            : '本次内容已保存，上传期间的新修改仍保留在页面中，请再次点击保存。')
          setDirty(true)
          setBusy(false)
        } else {
          onSaved(upload, outcome, true)
        }
        return false
      }
      pendingUploadRef.current = null
      autoSaveBlockedGenerationRef.current = submittedGeneration
      if (editorMountedRef.current) {
        setMessage(upload.hasConflict
          ? '内容已完整保存，但另一端也保存了修改；两份内容均已保留，请选择采用哪一份。'
          : '正文已同步。')
        setDirty(false)
        setTextDirty(false)
      }
      onSaved(upload, outcome, !editorMountedRef.current)
      draftDirtyRef.current = false
      return true
    } catch (failure) {
      if (!isUploadSessionActive(session)) return false
      draftWritesBlockedRef.current = false
      const reason = errorText(failure)
      const changedDuringUpload = editGenerationRef.current !== submittedGeneration
      autoSaveBlockedGenerationRef.current = submittedGeneration
      if (changedDuringUpload) pendingUploadRef.current = null
      else if (failure instanceof MaterialUploadRetryExhaustedError) {
        pendingUploadRef.current = { ...pendingUpload, manualRetryRequired: true }
      }
      const failureSnapshot = changedDuringUpload
        ? { ...draftSnapshotRef.current, pendingUpload: undefined, storageConsent }
        : { ...submittedSnapshot, pendingUpload: pendingUploadRef.current ?? pendingUpload }
      persistDraftRef.current(failureSnapshot, true)
      if (editorMountedRef.current) setError(`${reason}。本次提交状态已保留，可在本页重试。`)
      onSaveFailed?.(noteId, reason)
      if (changedDuringUpload) {
        pendingUploadRef.current = null
        if (editorMountedRef.current) {
          setFrozen(null)
          setProgress(null)
          setVersionId(createMaterialId())
          setMessage('保存失败，但上传期间的新修改仍保留在页面中；请重新保存当前内容。')
        }
      }
      return false
    } finally {
      saveInProgressRef.current = false
      if (editorMountedRef.current && isUploadSessionActive(session)) setBusy(false)
    }
  }

  saveRef.current = () => save()

  useEffect(() => {
    const restoredDraftSync = autoSyncRestoredDraftRef.current
    const offline = typeof navigator !== 'undefined' && navigator.onLine === false
    if (typeof window === 'undefined' || !dirty || !isCurrent || busy || saveInProgressRef.current || exporting ||
        continuousInkOpen || inkPending || !title.trim() || !canSubmit ||
        pendingUploadRef.current?.manualRetryRequired ||
        (restoredDraftSync && offline) ||
        draftGate.kind === 'stale' || draftGate.kind === 'corrupt' ||
        autoSaveBlockedGenerationRef.current === editGenerationRef.current) return
    const generation = editGenerationRef.current
    const delayMs = restoredDraftSync || followUpAutoSaveRef.current ? 0 : 900
    const timer = window.setTimeout(() => {
      // Re-check at execution time because an earlier auto-save may have finished since scheduling.
      if (generation === editGenerationRef.current &&
          autoSaveBlockedGenerationRef.current !== generation) {
        followUpAutoSaveRef.current = false
        void saveRef.current?.()
      }
    }, delayMs)
    return () => window.clearTimeout(timer)
  }, [
    blocks, busy, canSubmit, continuousInkOpen, dirty, draftGate.kind, exporting,
    inkPending, isCurrent, title,
  ])

  useEffect(() => {
    if (typeof window === 'undefined') return
    let wasOffline = typeof navigator !== 'undefined' && navigator.onLine === false
    const resumeUpload = () => {
      if (wasOffline) {
        wasOffline = false
        if (!pendingUploadRef.current?.manualRetryRequired) {
          window.setTimeout(() => void saveRef.current?.(), 0)
        }
      }
    }
    const markOffline = () => { wasOffline = true }
    window.addEventListener('offline', markOffline)
    window.addEventListener('online', resumeUpload)
    return () => {
      window.removeEventListener('offline', markOffline)
      window.removeEventListener('online', resumeUpload)
    }
  }, [])

  async function finishSession() {
    if (busy || continuousInkOpen || inkPending || !isCurrent) return
    let currentBlocks: MaterialDraftBlock[]
    try {
      currentBlocks = continuousEditorRef.current?.getBlocks() ?? blocks
    } catch (failure) {
      setError(errorText(failure) + '。当前正文仍保留在本页。')
      return
    }
    const hasContent = currentBlocks.some((block) => block.kind !== 'markdown' || block.text.trim().length > 0)
    if (!baseVersionId && !hasContent && !frozen) {
      onEnded?.('empty')
      return
    }
    if (!dirty && baseVersionId && !frozen) {
      onEnded?.('unchanged')
      return
    }
    if (!title.trim()) {
      setError('请先填写笔记标题，再结束；当前正文仍保留在本页。')
      return
    }
    await save('end', true)
  }

  async function exportPackage() {
    if (busy || exporting || continuousInkOpen || inkPending) return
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
        preserveSourceFiles: false,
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
      setMessage('已导出 Android schema-v1 笔记包，包含正文、原图和可编辑笔迹；按材料状态保留 PNG 预览，不含录音。')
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
        setError(`${errorText(failure)}。未创建下载；当前页面内容保持不变。`)
      }
    } finally {
      if (isUploadSessionActive(session)) setDownloading(false)
    }
  }

  async function downloadCompleteBundle() {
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
      const download = await api.downloadCompleteBundle(baseVersionId, session.controller.signal)
      assertUploadSessionActive(session)
      const url = URL.createObjectURL(download.blob)
      try {
        const link = document.createElement('a')
        link.href = url
        link.download = download.filename
        link.click()
      } finally {
        window.setTimeout(() => URL.revokeObjectURL(url), 1_000)
      }
      setMessage('已下载包含当前转写结果和原始材料的完整包。下载不修改笔记。')
    } catch (failure) {
      if (isUploadSessionActive(session)) setError(errorText(failure) + '。未创建下载；本机草稿保持不变。')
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
    <PageHeader className="mb-0" title={baseVersionId ? '继续写这篇笔记' : '新建笔记'} subtitle={baseVersionId ? '标题、正文、照片与手写内容按原顺序编辑。' : '开始编辑后会自动同步到当前服务器，断网内容保存在本机草稿。'} actions={
        <div className="flex items-center gap-2">
          {dirty && <StatusBadge tone="warn" dot={false}>有未保存更改</StatusBadge>}
          <Button size="sm" variant="primary" loading={busy} disabled={!canSubmit} onClick={() => void save('save', true)}>
            <Save className="size-4" aria-hidden />{busy ? '正在保存…' : '保存笔记'}
          </Button>
          {onEnded && <Button size="sm" variant="secondary" disabled={busy || !isCurrent} onClick={() => void finishSession()}>
            结束本次编辑
          </Button>}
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
        {baseVersionId && <InlineAlert tone="info">已有录音材料会继续保留。照片可在正文中裁剪、圈画、复制、剪切、粘贴或删除；保存编辑结果时会保留原图。可编辑的手写卡片可继续修改。</InlineAlert>}
        <ContinuousMaterialEditor
          ref={continuousEditorRef}
          initialBlocks={blocks}
          editable={editable}
          showVersionDetails={showVersionDetails}
          isSessionActive={() => Boolean(uploadSessionRef.current && !uploadSessionRef.current.controller.signal.aborted)}
          onDirty={() => {
            recordEdit()
            setDirty(true)
            setTextDirty(true)
          }}
          onContentStateChange={setHasEditorContent}
          onInkEditorChange={setContinuousInkOpen}
          onInkPendingChange={setInkPending}
          onRetryInk={baseVersionId ? retryInkMaterial : undefined}
          recordings={preservedRecordings}
          recordingFiles={preservedFiles}
          loadRecordingFile={loadRecordingFile}
          sharedHistoryCanUndo={editHistory.data?.canUndo ?? false}
          sharedHistoryCanRedo={editHistory.data?.canRedo ?? false}
          sharedHistoryEnabled={useSharedEditHistory}
          sharedHistoryBusy={editHistoryBusy}
          onSharedHistoryUndo={() => void applySharedEditHistory('undo')}
          onSharedHistoryRedo={() => void applySharedEditHistory('redo')}
          searchHitBlockId={targetField === 'body' && targetStatus === 'found' ? targetBlockId : null}
          searchMaterial={targetMaterialBlockId &&
            (targetField === 'image' || targetField === 'handwriting') && searchTarget?.sourceMaterialId
            ? {
              field: targetField,
              sourceId: searchTarget.sourceMaterialId,
              versionId: searchTarget.sourceVersionId ?? null,
              evidenceId: searchTarget.sourceEvidenceId ?? null,
              status: targetStatus === 'found' ? 'found' : 'unavailable',
              excerpt: targetExcerpt,
              indexLabel: noteSearchIndexLabel(targetField, targetIndex),
            }
            : null}
          onBlocksChange={(nextBlocks) => {
            setBlocks(nextBlocks)
            draftSnapshotRef.current = {
              title,
              blocks: nextBlocks,
              baseVersionId,
              noteCreatedAtMillis,
              folderId: folderId ?? null,
            }
          }}
          onError={setError}
        />
      </div>
      {editHistoryReadError && baseVersionId && isCurrent && !dirty && <InlineAlert
        className="mt-3" tone="crit" title="笔记修改历史读取或回执异常">
        <p>{editHistoryReadError}</p>
        <Button className="mt-2" size="sm" variant="secondary" loading={editHistory.isFetching}
          onClick={() => {
            setEditHistoryActionError('')
            void editHistory.refetch()
          }}>
          重新核对
        </Button>
      </InlineAlert>}

      <section className="space-y-3 rounded-card border border-border bg-surface p-4" aria-labelledby="note-save-heading">
        <div>
          <h2 id="note-save-heading" className="text-sm font-semibold text-text-1">保存与同步</h2>
          <p className="mt-1 text-xs leading-5 text-text-3">
            联网时修改会自动同步到当前服务器；断网时保存在本机草稿，恢复网络后自动续传。本机草稿不等于服务器已保存。
          </p>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <Button size="sm" variant="primary" loading={busy} disabled={!canSubmit} onClick={() => void save('save', true)}>
            <Save className="size-4" aria-hidden />{busy ? '正在保存…' : frozen ? '重试同一提交' : pendingUploadRef.current ? '继续同一提交' : '保存笔记'}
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
          {baseVersionId && isCurrent && <NoteExportDialog noteId={noteId} defaultSection="original" />}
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
          {showVersionDetails && baseVersionId && <Button size="sm" variant="secondary" disabled={downloading} loading={downloading} onClick={() => void downloadCompleteBundle()}>
            <Download className="size-4" aria-hidden />下载完整包（含转写）
          </Button>}
          <Button size="sm" variant="ghost" disabled={busy || exporting || continuousInkOpen || inkPending} loading={exporting} onClick={() => void exportPackage()}>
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
      <div className="mx-auto flex max-w-3xl justify-end">
        <Button size="sm" variant="primary" loading={busy} disabled={!canSubmit} onClick={() => void save('save', true)}>
          <Save className="size-4" aria-hidden />{busy ? '正在保存…' : '保存笔记'}
        </Button>
      </div>
    </div>
  </div>
}

function safePackageName(value: string) {
  const normalized = value.trim().replace(/[\\/:*?"<>|\u0000-\u001f]/g, '_').replace(/[. ]+$/g, '').slice(0, 80)
  return normalized || 'PIM-note'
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
