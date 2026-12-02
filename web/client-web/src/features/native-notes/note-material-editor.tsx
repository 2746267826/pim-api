import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Camera, Download, ImagePlus, PenLine, Plus, RotateCcw, Save, Trash2 } from 'lucide-react'
import { Button, Card, InlineAlert, Input, Label, PageHeader, Skeleton, StatusBadge, Textarea } from '@/components/ui'
import { formatTime } from '@/lib/datetime'
import {
  buildMaterialBundle,
  createMaterialId,
  hydrateParsedPhotos,
  parseMaterialVersion,
  type MaterialBundle,
  type MaterialDraftBlock,
  type NoteMaterialVersion,
  type NoteMaterialUpload,
  type NoteMaterialReceipt,
  type ParsedNoteMaterial,
  type SupportedPhotoMime,
} from './material-model'
import type { NativeNotesClient } from './api'
import type { PromoteVersionOutcome } from './note-version-panel'
import { uploadMaterialBundle, type MaterialUploadProgress } from './upload-engine'
import { InkCanvasEditor } from './ink-canvas-editor'
import { exportAndroidNotePackage } from './material-package'
import {
  firstNoteSearchTermPosition,
  noteSearchFieldLabel,
  noteSearchTextMatches,
  type NoteSearchTarget,
  type NoteSearchTargetStatus,
} from '@/features/search/note-result-target'
import { useUnsavedDraft } from '@/lib/unsaved-drafts'
import { noteDraftRegistrations } from './note-draft-protection'
import {
  buildCandidateDraftExport,
  clearCandidateDraft,
  clearNoteDraft,
  clearNoteDraftForSnapshot,
  downloadRawDraft,
  draftRestoreWarning,
  frozenCandidateMaterialContext,
  isUsableNoteDraftScope,
  listCandidateDrafts,
  listNoteDrafts,
  loadCandidateDraft,
  loadNoteDraft,
  noteDraftDiscardEpoch,
  noteDraftFullyMatchesSnapshot,
  noteDraftHasFrozenCandidate,
  noteDraftMatchesCandidate,
  prepareFrozenCandidateSnapshot,
  preserveAndClearNoteDraft,
  restoreStoredBlocks,
  restoreStoredBlocksVerified,
  saveCandidateDraft,
  saveNoteDraft,
  serializeNoteDraftSnapshot,
  type NoteDraftLoadResult,
  type NoteCandidateDraftSummary,
  type NoteDraftScope,
  type NoteDraftSnapshot,
  type NoteDraftStorageError,
  type FrozenCandidateMaterialContext,
  type RestoredDraftBlocks,
  type StoredDraftMaterialVerification,
  type StoredNoteDraft,
} from './note-draft-storage'

const AUTO_SAVE_DELAY_MS = 1500

function receiptMaterialsComplete(receipt: NoteMaterialReceipt): boolean {
  return receipt.fileCount === receipt.files.length &&
    receipt.files.every((file) =>
      file.complete && file.completeParts === file.partCount)
}

function receiptConfirmsCandidateCleanup(
  receipt: NoteMaterialReceipt,
  identity: {
    noteId: string
    versionId: string
    baseVersionId: string | null
    inputSha256: string
  },
): boolean {
  return receipt.complete &&
    receipt.phase === 'Uploaded' &&
    receipt.versionId === identity.versionId &&
    receipt.noteId === identity.noteId &&
    (receipt.baseVersionId ?? null) === identity.baseVersionId &&
    receipt.inputSha256 === identity.inputSha256 &&
    receiptMaterialsComplete(receipt) &&
    receipt.cleanup.eligible &&
    receipt.cleanup.state === 'cleanable' &&
    (!receipt.isCurrent || receipt.currentVersionId === identity.versionId)
}

function receiptMatchesUpload(
  receipt: NoteMaterialReceipt,
  upload: NoteMaterialUpload,
  expectedInputSha256: string,
): boolean {
  if (!receiptMaterialsComplete(receipt) ||
      receipt.noteId !== upload.noteId ||
      receipt.versionId !== upload.versionId ||
      (receipt.baseVersionId ?? null) !== (upload.baseVersionId ?? null) ||
      receipt.inputSha256 !== expectedInputSha256 ||
      receipt.files.length !== upload.files.length) return false
  const uploadedFiles = new Map(upload.files.map((file) => [file.index, file]))
  return receipt.files.every((file) => {
    const uploaded = uploadedFiles.get(file.index)
    return Boolean(uploaded &&
      file.path === uploaded.path &&
      file.kind === uploaded.kind &&
      file.sha256 === uploaded.sha256 &&
      file.sizeBytes === uploaded.sizeBytes &&
      file.partCount === uploaded.partCount)
  })
}

function receiptListsCandidate(
  currentReceipt: NoteMaterialReceipt,
  candidateReceipt: NoteMaterialReceipt,
): boolean {
  return currentReceipt.conflicts.some((candidate) => {
    if (candidate.versionId !== candidateReceipt.versionId ||
        !candidate.readable ||
        candidate.inputSha256 !== candidateReceipt.inputSha256 ||
        candidate.manifestSha256 !== candidateReceipt.manifestSha256 ||
        candidate.fileCount !== candidateReceipt.files.length ||
        candidate.totalBytes !== candidateReceipt.totalBytes ||
        candidate.files.length !== candidateReceipt.files.length) return false
    const expectedFiles = new Map(candidateReceipt.files.map((file) => [file.index, file]))
    return candidate.files.every((file) => {
      const expected = expectedFiles.get(file.index)
      return Boolean(expected &&
        file.path === expected.path &&
        file.kind === expected.kind &&
        file.sha256 === expected.sha256 &&
        file.sizeBytes === expected.sizeBytes &&
        file.partCount === expected.partCount &&
        file.complete &&
        file.completeParts === file.partCount)
    })
  })
}

function frozenInputSha256(bundle: MaterialBundle): string {
  let manifest: unknown
  try {
    manifest = JSON.parse(bundle.manifestJson)
  } catch {
    throw new Error('本机固定材料清单损坏，未提交到服务器')
  }
  const inputSha256 = typeof manifest === 'object' && manifest !== null
    ? (manifest as { inputSha256?: unknown }).inputSha256
    : undefined
  if (typeof inputSha256 !== 'string' || !/^[0-9a-f]{64}$/.test(inputSha256)) {
    throw new Error('本机固定材料清单缺少 inputSha256，未提交到服务器')
  }
  return inputSha256
}

export interface NoteEditorSeed {
  noteId: string
  title: string
  body: string
  blocks?: MaterialDraftBlock[]
  legacyNotice?: string
}

export interface NoteEditorPaneProps {
  ownerId: string
  serverBinding: string
  api: NativeNotesClient
  autoSave?: boolean
  autoSaveDelayMs?: number
  showVersionDetails: boolean
  versionId?: string
  seed?: NoteEditorSeed
  searchTarget?: NoteSearchTarget | null
  onSearchTargetStatus?: (status: NoteSearchTargetStatus) => void
  onDirtyChange?: (dirty: boolean) => void
  onSaved: (upload: NoteMaterialUpload) => void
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
  baseVersionId: string | null
  isCurrent: boolean
  preservedRecordings?: unknown[]
  preservedFiles?: ParsedNoteMaterial['manifestFiles']
  sourceInputJson?: string
  legacyNotice?: string
  searchTarget?: NoteSearchTarget | null
  onSearchTargetStatus?: (status: NoteSearchTargetStatus) => void
  serverBinding: string
  api: NativeNotesClient
  autoSave?: boolean
  autoSaveDelayMs?: number
  showVersionDetails: boolean
  onDirtyChange?: (dirty: boolean) => void
  onSaved: (upload: NoteMaterialUpload) => void
  promoteInFlight: boolean
  promotingVersionId: string
  onPromoteVersion: (versionId: string) => Promise<PromoteVersionOutcome>
  onLocalDraftChange?: () => void
  serverTitle?: string
  serverBlocks?: MaterialDraftBlock[]
  draftScope?: NoteDraftScope
  initialDraftGate?: DraftGate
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
  | {
    kind: 'restored'
    draft: StoredNoteDraft
    warning: string
    missingBlockCount: number
    integrityError?: string
    materialsVerified?: boolean
  }
  | { kind: 'stale'; draft: StoredNoteDraft }
  | { kind: 'corrupt'; error: NoteDraftStorageError; raw: string }
  | {
    kind: 'candidate'
    draft: StoredNoteDraft
    missingBlockCount?: number
    integrityError?: string
  }

type DraftPersistOutcome = 'saved' | 'skipped' | 'failed'

type CandidateRecovery = NoteCandidateDraftSummary & {
  state: 'checking' | 'kept'
}

export function NoteEditorPane({
  ownerId,
  serverBinding,
  api,
  autoSave = true,
  autoSaveDelayMs = AUTO_SAVE_DELAY_MS,
  showVersionDetails,
  versionId,
  seed,
  searchTarget,
  onSearchTargetStatus,
  onDirtyChange,
  onSaved,
  promoteInFlight,
  promotingVersionId,
  onPromoteVersion,
  onRecoverDraft,
  onLocalDraftChange,
}: NoteEditorPaneProps) {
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

  useEffect(() => {
    if (!versionId || !material.data || !hydrated.data) return
    setAcceptedLoad((current) => {
      if (current?.versionId === versionId && dirtyRef.current) return current
      if (current?.versionId === versionId &&
          current.material === material.data && current.hydrated === hydrated.data) {
        return current
      }
      return { versionId, material: material.data, hydrated: hydrated.data }
    })
  }, [hydrated.data, material.data, versionId])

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
      revision={0}
      noteCreatedAtMillis={Date.now()}
      baseVersionId={null}
      isCurrent
      legacyNotice={seed.legacyNotice}
      searchTarget={searchTarget}
      onSearchTargetStatus={onSearchTargetStatus}
      serverBinding={serverBinding}
      api={api}
      autoSave={autoSave}
      autoSaveDelayMs={autoSaveDelayMs}
      showVersionDetails={showVersionDetails}
      onDirtyChange={updateDirty}
      onSaved={onSaved}
      promoteInFlight={promoteInFlight}
      promotingVersionId={promotingVersionId}
      onPromoteVersion={onPromoteVersion}
      onLocalDraftChange={onLocalDraftChange}
    />
  }

  const acceptedForVersion = acceptedLoad?.versionId === versionId ? acceptedLoad : null
  if (!acceptedForVersion) {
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

  const parsed = acceptedForVersion.hydrated.parsed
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
      blocks={acceptedForVersion.hydrated.blocks}
      revision={parsed.revision}
      noteCreatedAtMillis={parsed.createdAtMillis}
      baseVersionId={parsed.versionId}
      isCurrent={acceptedForVersion.material.upload.isCurrent}
      preservedRecordings={parsed.recordingEntries}
      preservedFiles={parsed.manifestFiles}
      sourceInputJson={parsed.sourceInputJson}
      searchTarget={searchTarget}
      onSearchTargetStatus={onSearchTargetStatus}
      serverBinding={serverBinding}
      api={api}
      autoSave={autoSave}
      autoSaveDelayMs={autoSaveDelayMs}
      showVersionDetails={showVersionDetails}
      onDirtyChange={updateDirty}
      onSaved={onSaved}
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
  const [initialLoad, setInitialLoad] = useState<NoteDraftLoadResult>(() =>
    isUsableNoteDraftScope(scope) ? loadNoteDraft(scope) : { status: 'none' })
  /*
   * 冲突在另一台设备/另一个会话解决后，本机原件要等本设备按正常读回路径
   * 看到「本机草稿已持久化的 candidateVersionId + 完整 Uploaded 回执」才能清。
   * 不能只看 currentVersionId：另一个同正文候选被采用时，本机候选仍是 Conflict。
   * 没有候选标识的旧草稿、回执不可读/不完整、仍冲突或用户后来改过草稿时一律保留。
   */
  const [conflictCleanupState, setConflictCleanupState] = useState<'idle' | 'checking' | 'kept' | 'cleared'>(
    initialLoad.status === 'ok' &&
      Boolean(initialLoad.draft.candidateVersionId) &&
      initialLoad.draft.baseVersionId !== props.baseVersionId &&
      props.baseVersionId !== null &&
      props.isCurrent
      ? 'checking'
      : 'idle',
  )
  useEffect(() => {
    if (conflictCleanupState !== 'checking' || initialLoad.status !== 'ok') return
    const draft = initialLoad.draft
    const candidateVersionId = draft.candidateVersionId
    const candidateInputSha256 = draft.candidateInputSha256
    if (!candidateVersionId || !candidateInputSha256) {
      setConflictCleanupState('kept')
      return
    }
    if (!noteDraftMatchesCandidate(draft)) {
      setConflictCleanupState('kept')
      return
    }
    let cancelled = false
    void (async () => {
      try {
        const receipt = await props.api.receipt(candidateVersionId)
        if (cancelled) return
        const resolvedUploaded = receiptConfirmsCandidateCleanup(receipt, {
          noteId: scope.noteId,
          versionId: candidateVersionId,
          baseVersionId: draft.baseVersionId,
          inputSha256: candidateInputSha256,
        })
        if (!resolvedUploaded) {
          setConflictCleanupState('kept')
          return
        }
        const cleared = clearNoteDraft(scope, draft.localRevision)
        if (!cleared.ok) {
          setConflictCleanupState('kept')
          return
        }
        setInitialLoad({ status: 'none' })
        setConflictCleanupState('cleared')
        props.onLocalDraftChange?.()
      } catch {
        if (!cancelled) setConflictCleanupState('kept')
      }
    })()
    return () => {
      cancelled = true
    }
  }, [
    conflictCleanupState,
    initialLoad,
    props.api,
    props.baseVersionId,
    props.isCurrent,
    props.onLocalDraftChange,
    scope,
  ])
  const restoredDraft = initialLoad.status === 'ok' ? initialLoad.draft : null
  const restoresAtCurrentBase = Boolean(
    restoredDraft && restoredDraft.baseVersionId === props.baseVersionId,
  )
  const verifiesFrozenMedia = Boolean(
    restoredDraft && restoresAtCurrentBase && noteDraftHasFrozenCandidate(restoredDraft),
  )
  const [restored, setRestored] = useState<RestoredDraftBlocks | null>(() =>
    restoredDraft && restoresAtCurrentBase && !noteDraftHasFrozenCandidate(restoredDraft)
      ? restoreStoredBlocks(restoredDraft, props.blocks)
      : null)
  const [materialVerification, setMaterialVerification] = useState<StoredDraftMaterialVerification>({
    ok: true,
    missingBlockCount: 0,
  })
  const [restoreCheckFailed, setRestoreCheckFailed] = useState('')
  const [verifyingFrozenMedia, setVerifyingFrozenMedia] = useState(verifiesFrozenMedia)
  useEffect(() => {
    if (!restoredDraft || !restoresAtCurrentBase) {
      setVerifyingFrozenMedia(false)
      return
    }
    if (!noteDraftHasFrozenCandidate(restoredDraft)) {
      setRestored(restoreStoredBlocks(restoredDraft, props.blocks))
      setMaterialVerification({ ok: true, missingBlockCount: 0 })
      setRestoreCheckFailed('')
      setVerifyingFrozenMedia(false)
      return
    }
    let cancelled = false
    setVerifyingFrozenMedia(true)
    void restoreStoredBlocksVerified(restoredDraft, props.blocks, { fixedMediaOnly: true })
      .then((result) => {
        if (cancelled) return
        setRestored({ blocks: result.blocks, missingBlockCount: result.missingBlockCount })
        setMaterialVerification(result.verification)
        setRestoreCheckFailed('')
        setVerifyingFrozenMedia(false)
      })
      .catch((failure) => {
        if (cancelled) return
        setRestoreCheckFailed(errorText(failure))
        setMaterialVerification({
          ok: false,
          missingBlockCount: 0,
          reason: `固定材料校验失败：${errorText(failure)}`,
        })
        setVerifyingFrozenMedia(false)
      })
    return () => {
      cancelled = true
    }
  }, [restoredDraft, restoresAtCurrentBase, props.blocks])
  const initialGate = useMemo<DraftGate>(() => {
    if (initialLoad.status === 'none') return { kind: 'none' }
    if (initialLoad.status === 'corrupt') {
      return { kind: 'corrupt', error: initialLoad.error, raw: initialLoad.raw }
    }
    if (initialLoad.draft.baseVersionId !== props.baseVersionId) {
      return { kind: 'stale', draft: initialLoad.draft }
    }
    const missingBlockCount = Math.max(
      restored?.missingBlockCount ?? 0,
      materialVerification.missingBlockCount,
    )
    const integrityError = materialVerification.ok
      ? restoreCheckFailed || undefined
      : materialVerification.reason ?? '冻结候选材料不完整，不能继续保存。'
    return {
      kind: 'restored',
      draft: initialLoad.draft,
      missingBlockCount,
      warning: draftRestoreWarning(initialLoad.draft, missingBlockCount),
      ...(integrityError ? { integrityError } : {}),
      materialsVerified: materialVerification.ok && !restoreCheckFailed,
    }
  }, [
    initialLoad,
    materialVerification,
    props.baseVersionId,
    restoreCheckFailed,
    restored,
  ])

  if (conflictCleanupState === 'checking' || verifyingFrozenMedia) {
    return <Card className="space-y-3 p-5">
      <Skeleton className="h-9 w-2/3" />
      <Skeleton className="h-56" />
      <p className="text-xs text-text-3">
        {conflictCleanupState === 'checking'
          ? '正在核对冲突处理后的完整回执与本机副本…'
          : '正在核对冻结候选的固定材料身份与原件摘要…'}
      </p>
    </Card>
  }

  return <LoadedEditor
    {...props}
    title={restored ? restoredDraft?.title ?? props.title : props.title}
    blocks={restored?.blocks ?? props.blocks}
    serverTitle={props.title}
    serverBlocks={props.blocks}
    draftScope={scope}
    initialDraftGate={initialGate}
  />
}

function LoadedEditor({
  noteId,
  title: initialTitle,
  blocks: initialBlocks,
  revision,
  noteCreatedAtMillis,
  baseVersionId,
  isCurrent,
  preservedRecordings = [],
  preservedFiles = [],
  sourceInputJson,
  legacyNotice,
  searchTarget,
  onSearchTargetStatus,
  serverBinding,
  api,
  autoSave = true,
  autoSaveDelayMs = AUTO_SAVE_DELAY_MS,
  showVersionDetails,
  onDirtyChange,
  onSaved,
  promoteInFlight,
  promotingVersionId,
  onPromoteVersion,
  onLocalDraftChange,
  serverTitle: serverDisplayTitle = initialTitle,
  serverBlocks: serverDisplayBlocks = initialBlocks,
  draftScope,
  initialDraftGate = { kind: 'none' },
}: LoadedEditorProps) {
  const initialRestoredDraft = initialDraftGate.kind === 'restored' ? initialDraftGate.draft : null
  const initialFrozenContext = initialRestoredDraft
    ? frozenCandidateMaterialContext(initialRestoredDraft)
    : null
  const [title, setTitle] = useState(initialTitle)
  const [blocks, setBlocks] = useState<MaterialDraftBlock[]>(initialBlocks)
  const [versionId, setVersionId] = useState(createMaterialId)
  const initialCandidateVersionId = initialRestoredDraft?.candidateVersionId ?? null
  const initialCandidateInputSha256 = initialRestoredDraft?.candidateInputSha256 ?? null
  const [candidateBinding, setCandidateBinding] = useState<{
    versionId: string | null
    inputSha256: string | null
  }>({ versionId: initialCandidateVersionId, inputSha256: initialCandidateInputSha256 })
  const candidateBindingRef = useRef<{ versionId: string | null; inputSha256: string | null }>({
    versionId: initialCandidateVersionId,
    inputSha256: initialCandidateInputSha256,
  })
  const [frozen, setFrozen] = useState<MaterialBundle | null>(null)
  const [progress, setProgress] = useState<MaterialUploadProgress | null>(null)
  const [busy, setBusy] = useState(false)
  const [exporting, setExporting] = useState(false)
  const [downloading, setDownloading] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [dirty, setDirty] = useState(Boolean(initialRestoredDraft))
  const [textDirty, setTextDirty] = useState(Boolean(initialRestoredDraft))
  const [inkPending, setInkPending] = useState(false)
  const [synced, setSynced] = useState(false)
  const [conflictPending, setConflictPending] = useState(false)
  const [receipt, setReceipt] = useState<NoteMaterialReceipt | null>(null)
  const [autoSaveArmed, setAutoSaveArmed] = useState(false)
  const [draftGate, setDraftGate] = useState<DraftGate>(initialDraftGate)
  const [draftStorageError, setDraftStorageError] = useState<NoteDraftStorageError | null>(null)
  const [draftLocalSavedAt, setDraftLocalSavedAt] = useState<string | null>(initialRestoredDraft?.updatedAt ?? null)
  const [draftOmittedCount, setDraftOmittedCount] = useState(initialRestoredDraft?.omittedAttachmentCount ?? 0)
  const [draftWritesPaused, setDraftWritesPaused] = useState(false)
  const activeDraft = draftGate.kind === 'restored' || draftGate.kind === 'candidate'
    ? draftGate.draft
    : null
  const activeFrozenContext: FrozenCandidateMaterialContext | null = activeDraft
    ? frozenCandidateMaterialContext(activeDraft)
    : null
  const activeBaseVersionId = activeFrozenContext?.baseVersionId ?? baseVersionId
  const activeRevision = activeFrozenContext?.revision ?? revision
  const activeSourceInputJson = activeFrozenContext?.sourceInputJson ?? sourceInputJson
  const activePreservedFiles = activeFrozenContext?.preservedFiles ?? preservedFiles
  const [candidateRecoveries, setCandidateRecoveries] = useState<CandidateRecovery[]>(() =>
    draftScope && isUsableNoteDraftScope(draftScope)
      ? listCandidateDrafts(draftScope).map((candidate) => ({ ...candidate, state: 'checking' }))
      : [])
  const [recoveredCandidateId, setRecoveredCandidateId] = useState<string | null>(null)
  const previousDraftGateRef = useRef<DraftGate | null>(null)
  const [inkEditor, setInkEditor] = useState<{ id: string; ink: Record<string, unknown>; sessionId: string } | null>(null)
  const inkEditorRef = useRef<{ id: string; ink: Record<string, unknown>; sessionId: string } | null>(null)
  const inkSessionIdRef = useRef<string | null>(null)
  const uploadSessionRef = useRef<EditorUploadSession | null>(null)
  const saveRef = useRef<() => Promise<void>>(async () => undefined)
  const draftRevisionRef = useRef(initialRestoredDraft?.localRevision ?? 0)
  const draftSnapshotRef = useRef<NoteDraftSnapshot>({
    title: initialTitle,
    blocks: initialBlocks,
    baseVersionId: initialFrozenContext?.baseVersionId ?? baseVersionId,
    candidateVersionId: initialCandidateVersionId,
    candidateInputSha256: initialCandidateInputSha256,
  })
  const draftDirtyRef = useRef(Boolean(initialRestoredDraft))
  const draftGateRef = useRef<DraftGate>(initialDraftGate)
  const draftWritesBlockedRef = useRef(false)
  const saveInFlightRef = useRef(false)
  const draftDiscardEpochAtMountRef = useRef(draftScope ? noteDraftDiscardEpoch(draftScope) : 0)
  const editable = !busy && !exporting && !frozen && isCurrent
  const editableRef = useRef(editable)
  useEffect(() => {
    editableRef.current = editable
  }, [editable])
  const titleRef = useRef<HTMLInputElement>(null)
  const blockRefs = useRef(new Map<string, HTMLTextAreaElement>())
  const targetNoticeRef = useRef<HTMLDivElement>(null)
  const [targetStatus, setTargetStatus] = useState<NoteSearchTargetStatus>('idle')

  useEffect(() => {
    if (!searchTarget) {
      setTargetStatus('idle')
      onSearchTargetStatus?.('idle')
      return
    }
    const field = searchTarget.field
    const focusElement = (element: HTMLElement | null | undefined) => {
      if (!element) return false
      element.scrollIntoView?.({ block: 'center', behavior: 'smooth' })
      element.focus({ preventScroll: true })
      return true
    }
    const locate = () => {
      if (field === 'title') {
        const element = titleRef.current
        const found = element && noteSearchTextMatches(
          element.value,
          searchTarget.query,
        )
          ? focusElement(element)
          : false
        setTargetStatus(found ? 'found' : 'missing')
        onSearchTargetStatus?.(found ? 'found' : 'missing')
        if (found && element) {
          const term = firstNoteSearchTermPosition(element.value, searchTarget.query)
          if (term) element.setSelectionRange(term.at, term.at + term.term.length)
        } else {
          targetNoticeRef.current?.scrollIntoView?.({ block: 'center', behavior: 'smooth' })
        }
        return
      }
      if (field === 'body') {
        const targetIndex = searchTarget.index
        if (targetIndex === null) {
          targetNoticeRef.current?.scrollIntoView?.({ block: 'center', behavior: 'smooth' })
          setTargetStatus('missing')
          onSearchTargetStatus?.('missing')
          return
        }
        const rawBlock = initialBlocks[targetIndex - 1]
        const block = rawBlock?.kind === 'markdown' ? rawBlock : null
        const element = block ? blockRefs.current.get(block.id) : null
        const found = element && noteSearchTextMatches(
          element.value,
          searchTarget.query,
        )
          ? focusElement(element)
          : false
        setTargetStatus(found ? 'found' : 'missing')
        onSearchTargetStatus?.(found ? 'found' : 'missing')
        if (found && element) {
          const term = firstNoteSearchTermPosition(element.value, searchTarget.query)
          if (term) element.setSelectionRange(term.at, term.at + term.term.length)
          targetNoticeRef.current?.scrollIntoView?.({ block: 'nearest', behavior: 'smooth' })
        } else {
          targetNoticeRef.current?.scrollIntoView?.({ block: 'center', behavior: 'smooth' })
        }
        return
      }
      targetNoticeRef.current?.scrollIntoView?.({ block: 'center', behavior: 'smooth' })
      setTargetStatus('elsewhere')
      onSearchTargetStatus?.('elsewhere')
    }
    const frame = window.requestAnimationFrame
      ? window.requestAnimationFrame(locate)
      : window.setTimeout(locate, 0)
    return () => {
      if (window.cancelAnimationFrame) window.cancelAnimationFrame(frame)
      else window.clearTimeout(frame)
    }
  }, [initialBlocks, initialTitle, onSearchTargetStatus, searchTarget])
  useLayoutEffect(() => {
    draftSnapshotRef.current = {
      title,
      blocks,
      baseVersionId: activeBaseVersionId,
      candidateVersionId: candidateBinding.versionId,
      candidateInputSha256: candidateBinding.inputSha256,
    }
  }, [activeBaseVersionId, blocks, candidateBinding, title])
  const rememberCandidate = useCallback((versionId: string | null, inputSha256: string | null) => {
    candidateBindingRef.current = { versionId, inputSha256 }
    setCandidateBinding((current) =>
      current.versionId === versionId && current.inputSha256 === inputSha256
        ? current
        : { versionId, inputSha256 })
  }, [])
  useLayoutEffect(() => {
    draftDirtyRef.current = dirty || inkPending
  }, [dirty, inkPending])
  useLayoutEffect(() => {
    draftGateRef.current = draftGate
  }, [draftGate])
  useEffect(() => {
    if (!draftScope) return
    const pending = candidateRecoveries.filter((candidate) => candidate.state === 'checking')
    if (pending.length === 0) return
    let cancelled = false
    void (async () => {
      for (const candidate of pending) {
        if (cancelled) return
        const markKept = () => {
          setCandidateRecoveries((current) => current.map((item) =>
            item.versionId === candidate.versionId ? { ...item, state: 'kept' } : item))
        }
        if (candidate.draft.candidateVersionId !== candidate.versionId ||
            !candidate.draft.candidateInputSha256 ||
            !noteDraftMatchesCandidate(candidate.draft)) {
          markKept()
          continue
        }
        try {
          const receipt = await api.receipt(candidate.versionId)
          if (cancelled) return
          if (receiptConfirmsCandidateCleanup(receipt, {
            noteId: draftScope.noteId,
            versionId: candidate.versionId,
            baseVersionId: candidate.draft.baseVersionId,
            inputSha256: candidate.draft.candidateInputSha256,
          })) {
            const cleared = clearCandidateDraft(
              draftScope,
              candidate.versionId,
              candidate.draft.localRevision,
            )
            if (cleared.ok) {
              setCandidateRecoveries((current) =>
                current.filter((item) => item.versionId !== candidate.versionId))
              if (recoveredCandidateId === candidate.versionId) setRecoveredCandidateId(null)
              onLocalDraftChange?.()
              continue
            }
          }
          markKept()
        } catch {
          // A receipt failure is not cleanup authority. Keep the slot and expose recovery.
          if (!cancelled) markKept()
        }
      }
    })()
    return () => {
      cancelled = true
    }
  }, [api, candidateRecoveries, draftScope, onLocalDraftChange, recoveredCandidateId])
  const draftWritesEnabled = Boolean(
    draftScope && isUsableNoteDraftScope(draftScope) &&
    (draftGate.kind === 'none' || draftGate.kind === 'restored') &&
    !draftWritesPaused,
  )
  const persistDraft = useCallback((
    snapshot?: NoteDraftSnapshot,
    force = false,
    notify = true,
    requireComplete = false,
  ): DraftPersistOutcome => {
    if (!draftScope || !isUsableNoteDraftScope(draftScope)) return 'skipped'
    if (noteDraftDiscardEpoch(draftScope) !== draftDiscardEpochAtMountRef.current) return 'skipped'
    if (draftWritesBlockedRef.current) return 'skipped'
    if (saveInFlightRef.current && !force) return 'skipped'
    const gate = draftGateRef.current
    if (gate.kind === 'stale' || gate.kind === 'corrupt' || gate.kind === 'candidate') return 'skipped'
    if (!draftDirtyRef.current && !force) return 'skipped'
    const current: NoteDraftSnapshot = {
      ...(snapshot ?? draftSnapshotRef.current),
      candidateVersionId: candidateBindingRef.current.versionId,
      candidateInputSha256: candidateBindingRef.current.inputSha256,
    }
    const result = saveNoteDraft(
      draftScope,
      current,
      draftRevisionRef.current,
      new Date(),
      { requireComplete },
    )
    if (result.ok) {
      draftRevisionRef.current = result.draft.localRevision
      if (notify) {
        setDraftStorageError(null)
        setDraftLocalSavedAt(result.draft.updatedAt)
        setDraftOmittedCount(result.draft.omittedAttachmentCount ?? 0)
        onLocalDraftChange?.()
      }
      return 'saved'
    }
    if (notify) setDraftStorageError(result.error)
    if (result.error.code === 'cross-tab-conflict') {
      draftWritesBlockedRef.current = true
      if (notify) setDraftWritesPaused(true)
    }
    return 'failed'
  }, [draftScope, onLocalDraftChange])
  const persistDraftRef = useRef(persistDraft)
  useLayoutEffect(() => {
    persistDraftRef.current = persistDraft
  }, [persistDraft])
  const persistFrozenCandidate = useCallback((
    snapshot: NoteDraftSnapshot,
    candidateVersionId: string,
    candidateInputSha256: string,
  ): DraftPersistOutcome => {
    if (!draftScope || !isUsableNoteDraftScope(draftScope)) return 'skipped'
    if (noteDraftDiscardEpoch(draftScope) !== draftDiscardEpochAtMountRef.current) return 'skipped'
    if (draftWritesBlockedRef.current) return 'skipped'
    const gate = draftGateRef.current
    if (gate.kind === 'stale' || gate.kind === 'corrupt' || gate.kind === 'candidate') {
      const result = saveCandidateDraft(draftScope, {
        ...snapshot,
        candidateVersionId,
        candidateInputSha256,
      })
      if (result.ok) {
        const loaded = loadCandidateDraft(draftScope, candidateVersionId)
        if (loaded.status === 'ok' &&
            loaded.draft.candidateVersionId === candidateVersionId &&
            loaded.draft.candidateInputSha256 === candidateInputSha256 &&
            noteDraftFullyMatchesSnapshot(loaded.draft, snapshot)) {
          return 'saved'
        }
        setDraftStorageError({
          code: 'write-failed',
          message: '冻结候选写入后无法从本机持久存储完整读回，尚未开始上传；请检查浏览器存储后重试。',
        })
        return 'failed'
      }
      setDraftStorageError(result.error)
      return 'failed'
    }
    if (gate.kind !== 'none' && gate.kind !== 'restored') return 'skipped'
    const outcome = persistDraftRef.current(snapshot, true, true, true)
    if (outcome !== 'saved') return outcome
    const loaded = loadNoteDraft(draftScope)
    if (loaded.status !== 'ok' ||
        loaded.draft.candidateVersionId !== candidateVersionId ||
        loaded.draft.candidateInputSha256 !== candidateInputSha256 ||
        !noteDraftFullyMatchesSnapshot(loaded.draft, snapshot)) {
      setDraftStorageError({
        code: 'write-failed',
        message: '冻结候选写入后无法从本机持久存储完整读回，尚未开始上传；请检查浏览器存储后重试。',
      })
      return 'failed'
    }
    return 'saved'
  }, [draftScope])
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
  const draftGateIncomplete = (draftGate.kind === 'restored' || draftGate.kind === 'candidate') &&
    Boolean(draftGate.integrityError)
  const canSubmit = !busy && !exporting && isCurrent && !conflictPending &&
    blocks.length > 0 && !inkEditor && !inkPending && !draftGateIncomplete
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

  async function downloadGateDraft(gate: Extract<DraftGate, { kind: 'restored' | 'stale' | 'corrupt' }>) {
    if (gate.kind === 'corrupt') {
      downloadRawDraft(gate.raw, noteId)
      return
    }
    if (noteDraftHasFrozenCandidate(gate.draft)) {
      const exported = await buildCandidateDraftExport(gate.draft)
      downloadRawDraft(exported.json, noteId)
      if (!exported.verification.ok) {
        setError(`候选草稿已导出，但固定材料不完整：${exported.verification.reason ?? '摘要或身份缺失'}`)
      }
      return
    }
    downloadRawDraft(JSON.stringify(gate.draft), noteId)
  }

  async function restoreCandidate(candidate: CandidateRecovery) {
    if (dirty && !window.confirm('恢复独立候选会替换当前编辑器内容；原主草稿和候选槽仍会保留，是否继续？')) return
    if (draftGate.kind !== 'candidate') previousDraftGateRef.current = draftGate
    const restoredCandidate = await restoreStoredBlocksVerified(
      candidate.draft,
      serverDisplayBlocks,
      { fixedMediaOnly: true },
    )
    const slotMismatch = candidate.draft.candidateVersionId !== candidate.versionId
    const integrityError = [
      slotMismatch ? '独立候选槽键与冻结候选版本 ID 不一致' : '',
      restoredCandidate.verification.ok
        ? ''
        : restoredCandidate.verification.reason ?? '固定材料摘要或身份不完整',
    ].filter(Boolean).join('；') || undefined
    setTitle(candidate.draft.title)
    setBlocks(restoredCandidate.blocks)
    setDirty(true)
    setTextDirty(true)
    setAutoSaveArmed(false)
    setSynced(false)
    setConflictPending(false)
    const nextGate: DraftGate = {
      kind: 'candidate',
      draft: candidate.draft,
      missingBlockCount: restoredCandidate.missingBlockCount,
      ...(integrityError ? { integrityError } : {}),
    }
    setDraftGate(nextGate)
    draftGateRef.current = nextGate
    setRecoveredCandidateId(candidate.versionId)
    setDraftStorageError(null)
    setError(integrityError
      ? `候选草稿的固定材料不完整：${integrityError}。本机候选已保留，可下载后处理；在修复前不会保存或组包。`
      : '')
    setMessage(integrityError
      ? ''
      : '已恢复独立候选草稿及固定原件；原主草稿和候选槽仍保留，不会互相覆盖。')
  }

  async function downloadCandidateDraft(candidate: { versionId: string; draft: StoredNoteDraft }) {
    const exported = await buildCandidateDraftExport(candidate.draft)
    downloadRawDraft(exported.json, `${noteId}-candidate-${candidate.versionId}`)
    if (!exported.verification.ok) {
      setError(`候选草稿已导出，但固定材料不完整：${exported.verification.reason ?? '摘要或身份缺失'}`)
    }
  }

  function leaveCandidateGate() {
    const previous = previousDraftGateRef.current ?? { kind: 'none' as const }
    previousDraftGateRef.current = null
    setDraftGate(previous)
    draftGateRef.current = previous
    setRecoveredCandidateId(null)
    setAutoSaveArmed(false)
    if (previous.kind === 'restored') {
      const restoredPrevious = restoreStoredBlocks(previous.draft, serverDisplayBlocks)
      setTitle(previous.draft.title)
      setBlocks(restoredPrevious.blocks)
      setDirty(true)
      setTextDirty(true)
      setSynced(false)
    } else {
      setTitle(serverDisplayTitle)
      setBlocks(serverDisplayBlocks)
      setDirty(false)
      setTextDirty(false)
      setSynced(false)
    }
  }

  function discardCandidateDraft(candidate: { versionId: string; draft: StoredNoteDraft }) {
    if (!draftScope ||
        !window.confirm('确认放弃这份独立候选草稿？原主草稿仍会保留，但候选槽中的内容不能从本机恢复。')) return
    const result = clearCandidateDraft(draftScope, candidate.versionId, candidate.draft.localRevision)
    if (!result.ok) {
      setDraftStorageError(result.error)
      return
    }
    setCandidateRecoveries((current) =>
      current.filter((item) => item.versionId !== candidate.versionId))
    if (draftGate.kind === 'candidate' && recoveredCandidateId === candidate.versionId) {
      leaveCandidateGate()
    }
    setDraftStorageError(null)
    setMessage('已放弃该独立候选草稿；原主草稿仍保留。')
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
    if (!session || session.noteId !== noteId || session.baseVersionId !== activeBaseVersionId ||
        session.controller.signal.aborted) {
      const failure = new Error('当前笔记编辑会话已结束，已停止旧材料上传')
      failure.name = 'AbortError'
      throw failure
    }
    return session
  }, [activeBaseVersionId, noteId])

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
      session.noteId === noteId && session.baseVersionId === activeBaseVersionId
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
    uploadSessionRef.current = { noteId, baseVersionId: activeBaseVersionId, controller }
    return () => {
      inkSessionIdRef.current = null
      if (uploadSessionRef.current?.controller === controller) uploadSessionRef.current = null
      controller.abort()
    }
  }, [activeBaseVersionId, noteId])

  useEffect(() => {
    onDirtyChange?.(dirty || inkPending)
  }, [dirty, inkPending, onDirtyChange])

  const lockedReason = !isCurrent
    ? '这是一份历史版本，仅供查看。请从当前版本继续编辑。'
    : frozen
      ? '保存尚未确认完成。重试会继续核对同一次保存，不会另建一份。'
      : ''

  async function save() {
    if (busy || inkEditor || inkPending || !isCurrent || !blocks.length || conflictPending ||
        draftGateIncomplete) return
    let session: EditorUploadSession
    try {
      session = requireUploadSession()
    } catch {
      return
    }
    setBusy(true)
    setError('')
    setMessage('')
    persistDraftRef.current({ title, blocks, baseVersionId: activeBaseVersionId }, true)
    saveInFlightRef.current = true
    try {
      let batch = frozen
      if (!batch) {
        batch = await buildMaterialBundle({
          versionId,
          noteId,
          baseVersionId: activeBaseVersionId,
          revision: activeRevision + 1,
          title,
          noteCreatedAtMillis,
          createdAtMillis: Date.now(),
          blocks,
          recordings: preservedRecordings,
          preservedRecordings,
          preservedFiles: activePreservedFiles,
          preserveSourceFiles: Boolean(activeBaseVersionId),
          sourceInputJson: activeSourceInputJson,
        })
        if (!isUploadSessionActive(session)) return
        setFrozen(batch)
        setDirty(true)
      }
      // Pin the candidate to the local frozen manifest before any network request. If the
      // upload or receipt times out, reopening can still re-verify this exact immutable input.
      const candidateInputSha256 = frozenInputSha256(batch)
      rememberCandidate(batch.versionId, candidateInputSha256)
      const frozenSnapshot = await prepareFrozenCandidateSnapshot(
        { title, blocks, baseVersionId: activeBaseVersionId },
        batch,
        batch.versionId,
        candidateInputSha256,
      )
      // Persist the frozen candidate identity and its draft before the first begin/clone request.
      // A pagehide during the in-flight save cannot write while saveInFlightRef is set, so this
      // forced write is the durable binding that a reopened page will verify. Normal/restored
      // drafts use the primary slot; stale/corrupt drafts use an isolated candidate slot so the
      // older draft is never overwritten. Any skipped or failed write means the candidate
      // identity is not durable, so no begin/clone may start.
      if (persistFrozenCandidate(
        frozenSnapshot,
        batch.versionId,
        candidateInputSha256,
      ) !== 'saved') {
        throw new Error('冻结候选未落盘，尚未开始上传；本页内容仍在，请处理本机草稿存储后重试')
      }
      const upload = await uploadMaterialBundle(
        batch,
        api,
        {
          storageConsent: true,
          signal: session.controller.signal,
          assertActive: () => assertUploadSessionActive(session),
          cloneSourceVersionId: activeBaseVersionId ?? undefined,
          expectedCurrentVersionId: activeBaseVersionId,
        },
        setProgress,
      )
      assertUploadSessionActive(session)
      if (upload.versionId !== batch.versionId ||
          upload.noteId !== batch.noteId ||
          (upload.baseVersionId ?? null) !== (batch.baseVersionId ?? null)) {
        throw new Error('服务器回执与本次冻结材料身份不一致，未清理本机原件')
      }
      let observedReceipt: NoteMaterialReceipt | null = null
      let receiptError = ''
      if (api.receipt) {
        try {
          observedReceipt = await api.receipt(upload.versionId, session.controller.signal)
        } catch (failure) {
          if (!isUploadSessionActive(session)) return
          receiptError = errorText(failure)
        }
      }
      assertUploadSessionActive(session)
      setReceipt(observedReceipt)
      const partsComplete = upload.files.every((file) =>
        file.partCount === file.uploadedParts.length)
      const complete = observedReceipt?.complete ??
        ((upload.phase === 'Uploaded' || upload.phase === 'Conflict') && partsComplete)
      // Q07: only a complete receipt observed for this exact uploaded candidate can authorize
      // deleting the local persistent copy. A receipt GET failure or incomplete material keeps it.
      const cleanable = Boolean(observedReceipt &&
        receiptMatchesUpload(observedReceipt, upload, candidateInputSha256) &&
        observedReceipt.phase === 'Uploaded' &&
        observedReceipt.cleanup.eligible &&
        observedReceipt.cleanup.state === 'cleanable' &&
        !observedReceipt.hasConflict &&
        (!observedReceipt.isCurrent || observedReceipt.currentVersionId === upload.versionId))
      const conflict = upload.hasConflict || upload.phase === 'Conflict' ||
        observedReceipt?.phase === 'Conflict' ||
        observedReceipt?.cleanup.state === 'conflict-unresolved'
      let conflictEvidenceComplete = false
      let conflictEvidenceError = ''
      if (conflict) {
        const candidateReceipt = observedReceipt
        const candidateReceiptComplete = Boolean(candidateReceipt &&
          candidateReceipt.complete &&
          candidateReceipt.phase === 'Conflict' &&
          receiptMatchesUpload(candidateReceipt, upload, candidateInputSha256))
        const pinnedCurrentVersionId = candidateReceipt?.currentVersionId ?? null
        if (!candidateReceiptComplete) {
          conflictEvidenceError = receiptError
            ? `候选完整回执读取失败：${receiptError}`
            : '候选完整回执未读回或与本机冻结材料不一致'
        } else if (!pinnedCurrentVersionId ||
            pinnedCurrentVersionId === upload.versionId ||
            pinnedCurrentVersionId !== upload.currentVersionId) {
          conflictEvidenceError = '候选回执中的实际当前版本身份不一致'
        } else if (!api.receipt) {
          conflictEvidenceError = '当前客户端不能核对实际当前版本回执'
        } else {
          try {
            const currentReceipt = await api.receipt(
              pinnedCurrentVersionId,
              session.controller.signal,
            )
            if (isUploadSessionActive(session) && candidateReceipt) {
              const currentReceiptComplete = currentReceipt.complete &&
                currentReceipt.noteId === upload.noteId &&
                currentReceipt.versionId === pinnedCurrentVersionId &&
                currentReceipt.phase === 'Uploaded' &&
                currentReceipt.isCurrent &&
                currentReceipt.currentVersionId === pinnedCurrentVersionId &&
                !currentReceipt.hasConflict &&
                receiptMaterialsComplete(currentReceipt) &&
                currentReceipt.inputSha256.length > 0 &&
                receiptListsCandidate(currentReceipt, candidateReceipt)
              conflictEvidenceComplete = candidateReceiptComplete && currentReceiptComplete
              if (!currentReceiptComplete) {
                conflictEvidenceError = '实际当前版本的完整回执未通过材料或身份核对'
              }
            }
          } catch (failure) {
            if (!isUploadSessionActive(session)) return
            conflictEvidenceError = `实际当前版本回执读取失败：${errorText(failure)}`
          }
        }
      }
      if (complete && cleanable && !conflict) {
        const gate = draftGateRef.current
        const draftSlotBelongsToThisEditor = gate.kind === 'none' || gate.kind === 'restored'
        if (draftSlotBelongsToThisEditor && draftScope && isUsableNoteDraftScope(draftScope)) {
          // Persist the candidate identity before the CAS clear so the draft proves which
          // immutable server version it belongs to even if the clear itself fails.
          persistDraftRef.current({ title, blocks, baseVersionId: activeBaseVersionId }, true)
          const cleared = clearNoteDraftForSnapshot(draftScope, {
            title,
            blocks,
            baseVersionId: activeBaseVersionId,
            candidateVersionId: upload.versionId,
            candidateInputSha256,
          })
          if (cleared.ok) {
            draftRevisionRef.current = 0
            draftGateRef.current = { kind: 'none' }
            setDraftWritesPaused(false)
            setDraftGate({ kind: 'none' })
            setDraftLocalSavedAt(null)
            setDraftOmittedCount(0)
            setDraftStorageError(null)
            onLocalDraftChange?.()
          } else {
            draftWritesBlockedRef.current = true
            setDraftStorageError(cleared.error)
            setDraftWritesPaused(true)
          }
        }
        if (draftScope && isUsableNoteDraftScope(draftScope)) {
          // The primary slot may be a stale draft we deliberately kept; only release the
          // candidate journal that belongs to this exact uploaded version.
          clearCandidateDraft(draftScope, upload.versionId)
        }
        draftDirtyRef.current = false
        setFrozen(null)
        setProgress(null)
        setVersionId(createMaterialId())
        rememberCandidate(null, null)
        setDraftStorageError(null)
        setConflictPending(false)
        setSynced(true)
        setMessage('正文已同步。')
        setDirty(false)
        setTextDirty(false)
        onSaved(upload)
      } else if (conflict) {
        draftDirtyRef.current = true
        persistDraftRef.current({ title, blocks, baseVersionId: activeBaseVersionId }, true)
        setConflictPending(true)
        setSynced(false)
        setMessage(conflictEvidenceComplete
          ? '内容已完整保存，但另一端也保存了修改；云端当前版与冲突候选均已核对完整，两份内容和本机原件均已保留，请选择采用哪一份。'
          : '冲突候选已保存，本机原件已保留；云端当前版与候选的完整证据尚未全部读回，请重试核对后再选择。')
        setError(conflictEvidenceComplete ? '' : conflictEvidenceError)
        setDirty(true)
        setTextDirty(true)
        onSaved({ ...upload, hasConflict: true })
      } else {
        draftDirtyRef.current = true
        persistDraftRef.current({ title, blocks, baseVersionId: activeBaseVersionId }, true)
        setConflictPending(false)
        setSynced(false)
        setError(receiptError
          ? `服务器尚未确认完整回执：${receiptError}。本机草稿已保留，可重试。`
          : '服务器尚未确认完整回执，本机草稿已保留，可重试。')
        setDirty(true)
        setTextDirty(true)
        // No onSaved here: the parent must keep this editor mounted with the frozen submission
        // until a complete Uploaded receipt for this exact candidate has been verified.
      }
    } catch (failure) {
      if (!isUploadSessionActive(session)) return
      draftDirtyRef.current = true
      persistDraftRef.current({ title, blocks, baseVersionId: activeBaseVersionId }, true)
      setAutoSaveArmed(false)
      setError(`${errorText(failure)}。本次提交状态已保留，可在本页重试。`)
    } finally {
      saveInFlightRef.current = false
      if (isUploadSessionActive(session)) setBusy(false)
    }
  }

  const autoSaveEligible = autoSave && autoSaveArmed && dirty && !busy && !exporting && !frozen &&
    isCurrent && !inkEditor && !inkPending && !conflictPending && blocks.length > 0 &&
    !draftGateIncomplete
  useLayoutEffect(() => {
    saveRef.current = () => save()
  })
  useEffect(() => {
    if (!autoSaveEligible) return
    const timer = window.setTimeout(() => {
      void saveRef.current()
    }, autoSaveDelayMs)
    return () => window.clearTimeout(timer)
  }, [autoSaveDelayMs, autoSaveEligible, blocks, title])

  async function exportPackage() {
    if (busy || exporting || inkEditor || inkPending || draftGateIncomplete) return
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
        baseVersionId: activeBaseVersionId,
        revision: activeRevision + (dirty || !activeBaseVersionId ? 1 : 0),
        title,
        noteCreatedAtMillis,
        createdAtMillis: Date.now(),
        blocks,
        recordings: preservedRecordings,
        preservedRecordings,
        preservedFiles: activePreservedFiles,
        preserveSourceFiles: Boolean(activeBaseVersionId),
        sourceInputJson: activeSourceInputJson,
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
        setAutoSaveArmed(false)
        setConflictPending(false)
        setSynced(true)
        setReceipt(null)
        setDirty(false)
        setTextDirty(false)
        draftDirtyRef.current = false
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
      setBlocks((current) => [...current, ...accepted])
      setSynced(false)
      setAutoSaveArmed(true)
      setDirty(true)
    }
  }

  function editMarkdown(id: string, text: string) {
    if (!editable) return
    setBlocks((current) => current.map((block) => block.id === id && block.kind === 'markdown'
      ? { ...block, text }
      : block))
    setSynced(false)
    setAutoSaveArmed(true)
    setTextDirty(true)
    setDirty(true)
  }

  function createBlankVersion() {
    if (busy) return
    setFrozen(null)
    setProgress(null)
    setVersionId(createMaterialId())
    setAutoSaveArmed(false)
    setError('')
    setSynced(false)
    setConflictPending(false)
    setReceipt(null)
    setMessage('已放弃本页的提交尝试；部分未完成上传会由服务端按策略过期清理。再次保存会重新提交。')
  }

  return <Card className="overflow-hidden">
    <div className="border-b border-divider bg-[linear-gradient(120deg,var(--color-surface),var(--color-bg))] px-5 py-4">
      <PageHeader className="mb-0" title={baseVersionId ? '继续写这篇笔记' : '新建笔记'} subtitle={baseVersionId ? '标题、正文、照片与手写内容按原顺序编辑。' : '登录后直接在线保存；停顿后自动同步，断网时保留本机草稿。'} actions={
        <div className="flex items-center gap-2">
          {dirty && <StatusBadge tone="warn" dot={false}>{conflictPending ? '冲突待处理' : '有未保存更改'}</StatusBadge>}
          <Button size="sm" variant="primary" loading={busy} disabled={!canSubmit} onClick={() => void save()}>
            <Save className="size-4" aria-hidden />{busy ? '正在保存…' : '保存笔记'}
          </Button>
        </div>
      } />
    </div>

    <div className="space-y-4 p-5">
      {legacyNotice && <InlineAlert tone="warn" title="旧闪念兼容副本">{legacyNotice}</InlineAlert>}
      {draftGate.kind === 'restored' && <InlineAlert tone="warn" title="已恢复本机未提交草稿">
        <p>
          这是 {formatTime(draftGate.draft.updatedAt)} 保存在当前浏览器的草稿，尚未保存到服务器；页面显示的内容不是服务器已保存版本。
        </p>
        {draftGate.warning && <p className="mt-1">{draftGate.warning}</p>}
        {draftGate.integrityError && <p className="mt-1 text-crit">
          冻结候选的固定原件未通过完整校验，已阻止保存；本机候选仍保留，可先下载核对。
        </p>}
        <div className="mt-2 flex flex-wrap items-center gap-2">
          <Button size="sm" variant="secondary" onClick={() => void downloadGateDraft(draftGate)}>下载原始草稿</Button>
          <Button size="sm" variant="ghost" onClick={() => discardGateDraft(draftGate)}>放弃本机草稿</Button>
        </div>
      </InlineAlert>}
      {draftGate.kind === 'stale' && <InlineAlert tone="warn" title="本机草稿基于旧版本，未自动载入">
        <p>
          服务器上的当前内容已经变化。为避免把旧版本附件混入新版本，编辑器没有自动载入本机草稿；草稿仍完整保留在本机。
          在下载或放弃它之前，本页对服务器内容的新修改不会覆盖这份草稿槽。
        </p>
        <div className="mt-2 flex flex-wrap items-center gap-2">
          <Button size="sm" variant="secondary" onClick={() => void downloadGateDraft(draftGate)}>下载原始草稿</Button>
          <Button size="sm" variant="ghost" onClick={() => discardGateDraft(draftGate)}>放弃本机草稿</Button>
        </div>
      </InlineAlert>}
      {draftGate.kind === 'corrupt' && <InlineAlert tone="crit" title="本机草稿损坏，未自动覆盖">
        <p>{draftGate.error.message} 损坏原文仍保留在本机，可先下载或另存恢复副本。</p>
        <div className="mt-2 flex flex-wrap items-center gap-2">
          <Button size="sm" variant="secondary" onClick={() => void downloadGateDraft(draftGate)}>下载损坏草稿</Button>
          <Button size="sm" variant="ghost" onClick={() => clearCorruptDraft(draftGate)}>备份并释放草稿键</Button>
        </div>
      </InlineAlert>}
      {draftGate.kind === 'candidate' && <InlineAlert tone="warn" title="已恢复独立候选草稿">
        <p>
          当前编辑器内容来自上次保存的独立候选槽；原主草稿槽和候选槽仍完整保留。
          只有该候选得到匹配的完整 Uploaded 回执后才会自动清理，继续编辑不会覆盖原主草稿。
        </p>
        <div className="mt-2 flex flex-wrap items-center gap-2">
          <Button size="sm" variant="secondary" disabled={!draftGate.draft.candidateVersionId}
            onClick={() => void downloadCandidateDraft({
              versionId: draftGate.draft.candidateVersionId ?? '',
              draft: draftGate.draft,
            })}>下载候选草稿</Button>
          <Button size="sm" variant="ghost" disabled={!draftGate.draft.candidateVersionId}
            onClick={() => discardCandidateDraft({
              versionId: draftGate.draft.candidateVersionId ?? '',
              draft: draftGate.draft,
            })}>放弃候选草稿</Button>
        </div>
      </InlineAlert>}
      {(draftGate.kind === 'restored' || draftGate.kind === 'candidate') && draftGate.integrityError &&
        <InlineAlert tone="crit" title="冻结候选固定材料不完整，已阻止保存">
          <p>{draftGate.integrityError}</p>
          <p className="mt-1">
            本机候选和原件仍保留；请下载候选草稿保存原件，修复存储或重新打开原版本后再继续。当前不会发起上传或组包。
          </p>
        </InlineAlert>}
      {candidateRecoveries.length > 0 && <InlineAlert tone="warn" title="发现独立的待确认候选草稿">
        <p>
          这些内容来自上次上传在服务器形成完整版本前保存的独立候选槽。主草稿槽仍保留，
          候选草稿与主草稿不会互相覆盖；回执不可读、仍冲突或材料不完整时不会被清理。
        </p>
        <ul className="mt-2 space-y-2">
          {candidateRecoveries.map((candidate) => <li
            key={candidate.versionId}
            className="rounded-ctl border border-warn-border bg-warn-soft/40 px-3 py-2"
          >
            <p className="text-xs font-medium text-text-1">
              {candidate.draft.title.trim() || '未命名候选草稿'}
            </p>
            <p className="mt-0.5 break-all text-[11px] leading-5 text-text-3">
              候选 ID {candidate.draft.candidateVersionId ?? candidate.versionId}
              {' · '}基线 {candidate.draft.baseVersionId ?? '新建笔记'}
              {' · '}{formatTime(candidate.draft.updatedAt)}
            </p>
            {candidate.state === 'checking'
              ? <p className="mt-1 text-xs text-text-3">正在核对候选完整回执；核对完成前不会清理。</p>
              : <div className="mt-2 flex flex-wrap items-center gap-2">
                <Button size="sm" variant="secondary"
                  disabled={recoveredCandidateId === candidate.versionId}
                  onClick={() => void restoreCandidate(candidate)}>
                  {recoveredCandidateId === candidate.versionId ? '已恢复到编辑器' : '恢复候选继续编辑'}
                </Button>
                <Button size="sm" variant="ghost" onClick={() => void downloadCandidateDraft(candidate)}>
                  下载候选草稿
                </Button>
                <Button size="sm" variant="ghost" onClick={() => discardCandidateDraft(candidate)}>
                  放弃候选草稿
                </Button>
              </div>}
          </li>)}
        </ul>
      </InlineAlert>}
      {lockedReason && <InlineAlert tone={!isCurrent ? 'warn' : 'info'}>{lockedReason}</InlineAlert>}
      {searchTarget && (
        <div
          ref={targetNoticeRef}
          role="status"
          aria-label="全文搜索定位"
          tabIndex={-1}
          className="rounded-ctl border border-info-border bg-info-soft px-3 py-2 text-xs leading-5 text-text-2 outline-none focus-visible:ring-2 focus-visible:ring-primary"
        >
          全文搜索命中：{noteSearchFieldLabel(searchTarget.field)}
          {searchTarget.index ? ` · 第 ${searchTarget.index} 块` : ''}。
          {targetStatus === 'missing'
            ? ' 当前内容未找到该搜索词，或命中位置已过期；未执行定位，请按关键词核对。'
            : targetStatus === 'elsewhere'
              ? ' 该内容不在当前正文编辑区展示，已保留命中来源，请到对应处理页面查看。'
              : targetStatus === 'found'
                ? ' 已定位到命中位置。'
                : ' 正在核对命中位置…'}
        </div>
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
        <Input ref={titleRef} id="native-note-title" aria-label="笔记标题" className="mt-1" maxLength={500} value={title}
          disabled={!editable} onChange={(event) => {
            setTitle(event.target.value)
            setSynced(false)
            setAutoSaveArmed(true)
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
              setSynced(false)
              setAutoSaveArmed(true)
              setDirty(true)
            }
          }}
          onCancel={() => closeInkEditor(inkEditor.sessionId)}
          onSave={(ink, bytes) => {
            if (!isInkSessionActive(inkEditor.sessionId)) return
            const inkBlockId = inkEditor.id
            const next = { id: inkBlockId, kind: 'ink' as const, ink, bytes }
            setBlocks((current) => current.some((block) => block.kind === 'ink' && block.id === inkBlockId)
              ? current.map((block) => block.kind === 'ink' && block.id === inkBlockId ? next : block)
              : [...current, next])
            closeInkEditor(inkEditor.sessionId)
            setSynced(false)
            setAutoSaveArmed(true)
            setDirty(true)
          }}
        />}
        {blocks.map((block, index) => block.kind === 'markdown'
          ? <div key={block.id} className="rounded-ctl border border-border bg-bg p-3">
            <div className="mb-2 flex items-center justify-between gap-2">
              <Label htmlFor={`native-note-block-${block.id}`}>正文块 {index + 1}</Label>
              <span className="text-[11px] text-text-4">Markdown · {block.text.length.toLocaleString()} 字符</span>
            </div>
            <Textarea ref={(element) => {
              if (element) blockRefs.current.set(block.id, element)
              else blockRefs.current.delete(block.id)
            }} id={`native-note-block-${block.id}`} aria-label={`正文块 ${index + 1}`} className="min-h-64 font-sans text-sm leading-6"
              value={block.text} disabled={!editable} onChange={(event) => editMarkdown(block.id, event.target.value)} />
          </div>
          : <MaterialImageBlock key={block.id} block={block} index={index} showTechnicalDetails={showVersionDetails} editable={editable && !('sha256' in block)}
            onEdit={block.kind === 'ink' && !('sha256' in block) ? () => openInkEditor(block.id, block.ink) : undefined}
            onRemove={block.kind === 'photo' && !('sha256' in block)
              ? () => {
                setBlocks((current) => current.filter((item) => item.id !== block.id))
                setSynced(false)
                setAutoSaveArmed(true)
                setDirty(true)
              }
              : undefined} />)}
      </div>

      <div className="flex flex-wrap items-center gap-2 rounded-ctl bg-surface p-3">
        <Button size="sm" disabled={!editable} onClick={() => {
          setBlocks((current) => [
            ...current,
            { id: createMaterialId(), kind: 'markdown', text: '' },
          ])
          setSynced(false)
          setAutoSaveArmed(true)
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
            登录后编辑内容会直接保存到 {serverBinding}；停顿后自动同步，断网或保存失败时本机草稿保留。
          </p>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <Button size="sm" variant="primary" loading={busy} disabled={!canSubmit} onClick={() => void save()}>
            <Save className="size-4" aria-hidden />{busy ? '正在保存…' : frozen ? '重试同一提交' : '保存笔记'}
          </Button>
          {synced && !dirty && <StatusBadge tone="ok" dot={false}>正文已同步</StatusBadge>}
          {dirty && <StatusBadge tone="warn" dot={false}>{conflictPending ? '冲突待处理' : '有未保存更改'}</StatusBadge>}
          {!dirty && !synced && baseVersionId && (
            <StatusBadge tone="neutral" dot={false}>{showVersionDetails ? '已从服务器载入' : '无未保存更改'}</StatusBadge>
          )}
          {!dirty && !synced && !baseVersionId && <StatusBadge tone="neutral" dot={false}>尚未保存</StatusBadge>}
        </div>
        {receipt && showVersionDetails && <p className="text-[11px] leading-5 text-text-3">
          完整回执：{receipt.complete ? '材料完整' : '材料未完整'} · 清理资格：{receipt.cleanup.eligible ? '可清理本机副本' : receipt.cleanup.state}
        </p>}
        {progress && <div className="rounded-ctl border border-info-border bg-info-soft p-3 text-xs text-text-2">
          <p className="font-medium text-text-1">正在同步笔记</p>
          <p className="mt-1 break-all">
            {progress.completedParts} / {progress.totalParts}
            {showVersionDetails ? ` · ${progress.currentPath}` : ''}
          </p>
        </div>}
        {dirty && draftWritesEnabled && <p className="text-xs leading-5 text-text-3">
          {conflictPending ? '本机原件：已保留，等待冲突处理。' : <>本机草稿：{draftStorageError
            ? '写入失败，当前页面内容仍在'
            : draftLocalSavedAt
              ? `已于 ${formatTime(draftLocalSavedAt)} 写入浏览器，尚未保存到服务器`
              : '等待写入浏览器'}</>}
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
        {message && <InlineAlert tone={conflictPending ? 'warn' : 'ok'}>{message}</InlineAlert>}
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
          <Button size="sm" variant="ghost" disabled={busy || exporting || Boolean(inkEditor) || inkPending || draftGateIncomplete} loading={exporting} onClick={() => void exportPackage()}>
            <Download className="size-4" aria-hidden />导出 Android 笔记包
          </Button>
          {frozen && <Button size="sm" variant="ghost" disabled={busy} onClick={createBlankVersion}><RotateCcw className="size-4" aria-hidden />重新开始保存</Button>}
        </div>
        {showVersionDetails && baseVersionId && <p className="mt-2">原始材料包下载上限为 128 MiB。</p>}
        <p className="mt-2">正文、照片、手写和已有录音材料保持在同一顺序。</p>
      </details>
    </div>
  </Card>
}

function MaterialImageBlock({
  block,
  index,
  showTechnicalDetails,
  editable,
  onEdit,
  onRemove,
}: {
  block: Extract<MaterialDraftBlock, { kind: 'photo' | 'ink' }>
  index: number
  showTechnicalDetails: boolean
  editable: boolean
  onEdit?: () => void
  onRemove?: () => void
}) {
  return <div className="overflow-hidden rounded-ctl border border-border bg-bg">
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
      {onEdit && <Button size="sm" variant="ghost" disabled={!editable} onClick={onEdit} aria-label={`编辑手写卡片 ${index + 1}`}>
        <PenLine className="size-3.5" aria-hidden />编辑
      </Button>}
      {onRemove && <Button size="sm" variant="danger-soft" disabled={!editable} onClick={onRemove} aria-label={`移除照片 ${index + 1}`}>
        <Trash2 className="size-3.5" aria-hidden />
      </Button>}
    </div>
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
  return error instanceof Error ? error.message : '请求失败，请刷新核对'
}

interface EditorUploadSession {
  noteId: string
  baseVersionId: string | null
  controller: AbortController
}
