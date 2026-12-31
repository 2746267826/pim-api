import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent, type PointerEvent as ReactPointerEvent } from 'react'
import { useInfiniteQuery, useQueries, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useBlocker, useNavigate, useSearchParams } from 'react-router'
import * as DropdownMenu from '@radix-ui/react-dropdown-menu'
import { Bookmark, ChevronRight, FilePlus2, FolderPlus, Home, Mic, MoreHorizontal, RefreshCw, Search, Sparkles, Tag, Upload } from 'lucide-react'
import { Button, Card, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, EmptyState, InlineAlert, Input, PageHeader, Segmented, Skeleton } from '@/components/ui'
import { ApiError, type BrowserRequestSession } from '@/api/client'
import { getApiBase } from '@/lib/apiBase'
import { clearCachedNoteContent, removeCachedNoteContent } from '@/features/search/local-note-search'
import { formatTime } from '@/lib/datetime'
import { useAuth } from '@/features/auth/auth-context'
import { quickNotesApi } from '@/features/quick-notes/api'
import type { QuickNoteListItem } from '@/features/quick-notes/types'
import {
  noteSearchFieldLabel,
  noteSearchIndexLabel,
  parseNoteSearchTarget,
  returnToSearchHref,
  type NoteSearchTargetStatus,
} from '@/features/search/note-result-target'
import { groupNoteLibrary, type NoteLibraryEntry, type NoteLibraryOrder } from './library-model'
import {
  bindNativeNotesApi,
  type NativeNoteFolder,
  type NativeNoteBulkItem,
  type NativeNoteBulkScopeRequest,
  type NativeNoteBulkReceipt,
  type NativeNoteTag,
  type NativeNoteTagRenamePreview,
  type NativeNoteMemberResolutionRequest,
} from './api'
import { allowedFolderParents, descendantFolderIds, folderPathLabel, folderPathSegments } from './folder-model'
import { bulkSelectionKey, bulkSelectionRoots, mergeBulkSelection, normalizeBulkSelection, toggleBulkSelection } from './bulk-selection-model'
import type { BulkSelectionItem } from './bulk-selection-model'
import { BulkOperationDialog, type StoredBulkOperation } from './bulk-operation-dialog'
import { createMaterialId, type NoteMaterialUpload } from './material-model'
import { assertAndroidNotePackageSize, importAndroidNotePackage } from './material-package'
import { NoteEditorPane, type EndWithoutSaveReason, type NoteEditorSeed } from './note-material-editor'
import { NoteVersionPanel, type ConflictMaterialState, type PromoteVersionOutcome } from './note-version-panel'
import {
  LEGACY_QUICK_NOTE_NOTICE,
  legacyQuickNotePlainText,
  legacyQuickNoteTitle,
} from './legacy-quick-note'
import {
  clearNoteDraft,
  listNoteDrafts,
  loadNoteDraft,
  markNoteDraftDiscarded,
  restoreStoredBlocks,
  type NoteDraftScope,
  type StoredNoteDraft,
} from './note-draft-storage'
import { FolderRow, ObjectMenu, NoteLibraryCard, type ObjectMenuSelection, type ObjectMenuState } from './note-library-rows'
import { RecordingMarkersPanel } from './recording-markers-panel'
import { UploadRecordsDialog, type UploadRecordsTarget } from './upload-records-panel'

function currentBinding() {
  return getApiBase() || window.location.origin
}

async function retryUncertainMaterialOperation<T>(operation: () => Promise<T>): Promise<T> {
  try {
    return await operation()
  } catch (failure) {
    const responseMayHaveBeenLost = failure instanceof TypeError ||
      failure instanceof ApiError && (failure.status === 0 || failure.status >= 500)
    if (!responseMayHaveBeenLost) throw failure
    return operation()
  }
}

/**
 * 外壳的 main 是应用内唯一滚动区；window.scrollY 在这里始终是 0。
 * 版本刷新会先更新当前版、再补上历史行，正文随上方版本栏长高而后移。
 * 刷新期间锁定正文容器的视口位置，避免读者正在看的内容被推出原位。
 */
function holdEditorViewportAnchor(
  panel: HTMLElement | null,
  editor: HTMLElement | null,
): () => Promise<void> {
  if (!panel || !editor || typeof window === 'undefined') return async () => undefined
  let scroller: HTMLElement | null = editor.parentElement
  while (scroller) {
    const style = window.getComputedStyle(scroller)
    if (/(auto|scroll)/.test(style.overflowY) && scroller.scrollHeight > scroller.clientHeight + 1) break
    scroller = scroller.parentElement
  }
  if (!scroller) return async () => undefined
  const scrollContainer = scroller

  let anchorTop = editor.getBoundingClientRect().top
  let anchorScrollTop = scrollContainer.scrollTop
  const adjust = () => {
    if (!editor.isConnected || !panel.isConnected) return
    const delta = editor.getBoundingClientRect().top - anchorTop
    if (Math.abs(delta) < 1) return
    const maxScrollTop = Math.max(0, scrollContainer.scrollHeight - scrollContainer.clientHeight)
    scrollContainer.scrollTop = Math.max(0, Math.min(maxScrollTop, anchorScrollTop + delta))
    anchorTop = editor.getBoundingClientRect().top
    anchorScrollTop = scrollContainer.scrollTop
  }
  const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(adjust)
  observer?.observe(panel)
  return async () => {
    if (typeof window.requestAnimationFrame === 'function') {
      await new Promise<void>((resolve) => {
        let settled = false
        const finish = () => {
          if (settled) return
          settled = true
          resolve()
        }
        const timer = window.setTimeout(finish, 100)
        window.requestAnimationFrame(() => window.requestAnimationFrame(() => {
          window.clearTimeout(timer)
          finish()
        }))
      })
    } else {
      await new Promise<void>((resolve) => { window.setTimeout(resolve, 0) })
    }
    adjust()
    observer?.disconnect()
  }
}

const EMPTY_NOTE_VERSIONS: NoteMaterialUpload[] = []
const EMPTY_REFRESH_ISSUE: string[] = []

type DirectoryDialogState =
  | { kind: 'create'; instanceId: number }
  | { kind: 'rename'; folder: NativeNoteFolder; instanceId: number }
  | { kind: 'move-folder'; folder: NativeNoteFolder; instanceId: number }
  | { kind: 'move-note'; note: NoteLibraryEntry; instanceId: number }

type DirectoryDialogInit =
  | { kind: 'create' }
  | { kind: 'rename'; folder: NativeNoteFolder }
  | { kind: 'move-folder'; folder: NativeNoteFolder }
  | { kind: 'move-note'; note: NoteLibraryEntry }

type OrganizationDialogState =
  | { kind: 'tags' }
  | { kind: 'note-tags'; note: NoteLibraryEntry }
  | { kind: 'folder-delete'; folder: NativeNoteFolder }
  | { kind: 'tag-rename'; tag: NativeNoteTag }
  | { kind: 'tag-delete'; tag: NativeNoteTag }

function isUsableDirectoryFocusTarget(element: HTMLElement | null): element is HTMLElement {
  if (!element || !element.isConnected) return false
  if (element.hasAttribute('disabled') || element.getAttribute('aria-disabled') === 'true') return false
  if (element.closest('[hidden], [aria-hidden="true"]')) return false
  const style = window.getComputedStyle(element)
  return style.display !== 'none' && style.visibility !== 'hidden'
}

type NoteListPageKey = { offset: number; cursor: string | null }

export function NativeNotesPage() {
  const { user, browserSession } = useAuth()
  const [serverBinding, setServerBinding] = useState(currentBinding)
  useEffect(() => {
    const update = () => setServerBinding(currentBinding())
    window.addEventListener('pim:api-base-changed', update)
    return () => window.removeEventListener('pim:api-base-changed', update)
  }, [])
  return <Workspace
    key={`${user?.id ?? ''}/${user?.role ?? ''}/${serverBinding}`}
    ownerId={user?.id ?? ''}
    role={user?.role}
    serverBinding={serverBinding}
    browserSession={browserSession}
    requireConfirmedSession={true}
  />
}

function Workspace({
  ownerId,
  role,
  serverBinding,
  browserSession,
  requireConfirmedSession,
}: {
  ownerId: string
  role?: string
  serverBinding: string
  browserSession: BrowserRequestSession | null
  requireConfirmedSession: boolean
}) {
  const canViewVersions = role === 'admin'
  const navigate = useNavigate()
  const qc = useQueryClient()
  const [params, setParams] = useSearchParams()
  const [search, setSearch] = useState('')
  const [directoryOrder, setDirectoryOrder] = useState<NoteLibraryOrder>('modified')
  const [tagOrder, setTagOrder] = useState<NoteLibraryOrder>('modified')
  const [favoritesOrder, setFavoritesOrder] = useState<NoteLibraryOrder>('modified')
  const [expandedStatus, setExpandedStatus] = useState<string[]>([])
  const [newFolderName, setNewFolderName] = useState('')
  const [newFolderId, setNewFolderId] = useState('')
  const [folderBusy, setFolderBusy] = useState('')
  const [folderNameDraft, setFolderNameDraft] = useState('')
  const [folderMoveTarget, setFolderMoveTarget] = useState('')
  const [noteMoveTarget, setNoteMoveTarget] = useState('')
  const [directoryDialog, setDirectoryDialog] = useState<DirectoryDialogState | null>(null)
  const [dialogError, setDialogError] = useState('')
  const [objectMenu, setObjectMenu] = useState<ObjectMenuState | null>(null)
  const [organizationDialog, setOrganizationDialog] = useState<OrganizationDialogState | null>(null)
  const [tagNamesDraft, setTagNamesDraft] = useState('')
  const [tagNameDraft, setTagNameDraft] = useState('')
  const [mergeTagConfirmed, setMergeTagConfirmed] = useState(false)
  const [mergeTagPreview, setMergeTagPreview] = useState<NativeNoteTagRenamePreview | null>(null)
  const [uploadRecordsTarget, setUploadRecordsTarget] = useState<UploadRecordsTarget | null>(null)
  const [layoutPreference, setLayoutPreference] = useState(() =>
    readWorkspaceLayoutPreference(ownerId, serverBinding))
  const workspaceLayoutRef = useRef<HTMLDivElement>(null)
  const layoutDragRef = useRef<{ pointerId: number; startX: number; startRatio: number; startWidth: number } | null>(null)
  const [layoutWidth, setLayoutWidth] = useState(() =>
    typeof window === 'undefined' ? 0 : window.innerWidth)
  const objectMenuRef = useRef<HTMLDivElement>(null)
  const directoryDialogSequenceRef = useRef(0)
  const activeDirectoryDialogRef = useRef(0)
  const directoryDialogTriggerRef = useRef<{ instanceId: number; trigger: HTMLElement | null } | null>(null)
  const pendingDirectoryDialogFocusRef = useRef<{ trigger: HTMLElement | null } | null>(null)
  const directoryToolbarFallbackRef = useRef<HTMLButtonElement | null>(null)
  const pendingListScrollRestoreRef = useRef<number | null>(null)
  const [seed, setSeed] = useState<NoteEditorSeed | null>(null)
  const [legacyBusy, setLegacyBusy] = useState('')
  const [packageBusy, setPackageBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')
  const [editorDirty, setEditorDirty] = useState(false)
  const editorDirtyRef = useRef(false)
  const [editorVersionState, setEditorVersionState] = useState<{ noteId: string; versionId: string } | null>(null)
  const [localDraftLibraryVersion, setLocalDraftLibraryVersion] = useState(0)
  const [offline, setOffline] = useState(() =>
    typeof navigator !== 'undefined' && navigator.onLine === false)
  const bulkStorageKey = bulkWorkspaceStorageKey(ownerId, serverBinding)
  const [bulkSelection, setBulkSelection] = useState<BulkSelectionItem[]>(() =>
    readBulkWorkspaceState(bulkStorageKey).selection)
  const [bulkMode, setBulkMode] = useState(() => readBulkWorkspaceState(bulkStorageKey).mode)
  const [bulkOperation, setBulkOperation] = useState<StoredBulkOperation | null>(() =>
    readBulkWorkspaceState(bulkStorageKey).operation)
  const [bulkDialogOpen, setBulkDialogOpen] = useState(false)
  const [bulkAction, setBulkAction] = useState<'move' | 'recycle' | null>(null)
  const [bulkSelectionBusy, setBulkSelectionBusy] = useState(false)
  const [saveFailures, setSaveFailures] = useState<Record<string, string>>({})
  const [refreshIssueState, setRefreshIssueState] = useState<{ noteId: string; failed: string[] }>({ noteId: '', failed: [] })
  const [reloadingList, setReloadingList] = useState(false)
  const [returnNoteId] = useState(() => {
    const key = returnVersionStorageKey(ownerId, serverBinding)
    try {
      const noteId = sessionStorage.getItem(key)
      sessionStorage.removeItem(key)
      return noteId ?? ''
    } catch {
      return ''
    }
  })
  const sessionRef = useRef<WorkspaceSession | null>(null)
  const packageInputRef = useRef<HTMLInputElement>(null)
  const sessionGenerationRef = useRef(0)
  const promoteInFlightRef = useRef(false)
  const pendingMaterialOperationRef = useRef<{ fingerprint: string; operationId: string } | null>(null)
  const [promoteInFlight, setPromoteInFlight] = useState(false)
  const versionPanelRef = useRef<HTMLDivElement>(null)
  const editorAnchorRef = useRef<HTMLDivElement>(null)
  const [promotingVersionId, setPromotingVersionId] = useState('')
  const [resolvingVersionId, setResolvingVersionId] = useState('')
  const allowInternalNavigationRef = useRef(false)
  const compatibleNoteId = canViewVersions ? params.get('noteId') ?? '' : ''
  const selectedNoteId = params.get('note') ?? compatibleNoteId
  const selectedVersionId = canViewVersions ? params.get('version') ?? '' : ''
  const currentFolderId = params.get('folder') ?? ''
  const currentTagId = params.get('tag') ?? ''
  const showingFavorites = params.get('favorites') === '1'
  const singleColumn = layoutWidth > 0 && layoutWidth < 720
  const sidebarWidth = workspaceSidebarWidth(layoutWidth, layoutPreference.ratio)
  const sidebarMaxWidth = workspaceSidebarMaxWidth(layoutWidth)
  const listPaneVisible = singleColumn
    ? !selectedNoteId && seed === null
    : !layoutPreference.collapsed
  const order = showingFavorites ? favoritesOrder : currentTagId ? tagOrder : directoryOrder
  const includeDescendants = !params.has('subtree') || params.get('subtree') !== '0'
  const noteSearchTarget = useMemo(() => parseNoteSearchTarget(params), [params])
  const [searchTargetStatus, setSearchTargetStatus] = useState<NoteSearchTargetStatus>('idle')
  const fullTextHref = useMemo(() => {
    const next = new URLSearchParams({ scope: 'note' })
    const query = search.trim()
    if (query) next.set('q', query)
    return `/search?${next.toString()}`
  }, [search])
  const returnSearchHref = useMemo(() => returnToSearchHref(params), [params])
  const changeInternalNavigation = useCallback((change: () => void) => {
    allowInternalNavigationRef.current = true
    change()
    queueMicrotask(() => {
      allowInternalNavigationRef.current = false
    })
  }, [])

  function directoryParams(folderId = currentFolderId, descendants = includeDescendants) {
    const next = new URLSearchParams()
    if (showingFavorites) next.set('favorites', '1')
    if (folderId) {
      next.set('folder', folderId)
      if (!descendants) next.set('subtree', '0')
    }
    if (currentTagId) next.set('tag', currentTagId)
    return next
  }

  function materialOperationId(
    action: 'promote' | 'resolve',
    versionId: string,
    expectedCurrentVersionId: string | null,
    memberResolutions: NativeNoteMemberResolutionRequest[] = [],
  ) {
    const choices = [...memberResolutions].sort((left, right) =>
      left.memberId.localeCompare(right.memberId))
    const fingerprint = JSON.stringify([action, versionId, expectedCurrentVersionId, choices])
    if (pendingMaterialOperationRef.current?.fingerprint === fingerprint) {
      return pendingMaterialOperationRef.current.operationId
    }
    const operationId = createMaterialId()
    pendingMaterialOperationRef.current = { fingerprint, operationId }
    return operationId
  }

  function clearMaterialOperation(operationId: string) {
    if (pendingMaterialOperationRef.current?.operationId === operationId) {
      pendingMaterialOperationRef.current = null
    }
  }

  useEffect(() => {
    if (canViewVersions || (!params.has('version') && !params.has('versionId'))) return
    changeInternalNavigation(() => {
      const next = new URLSearchParams(params)
      next.delete('version')
      next.delete('versionId')
      setParams(next, { replace: true })
    })
  }, [canViewVersions, changeInternalNavigation, params, setParams])

  useEffect(() => {
    if (!canViewVersions || !params.has('noteId')) return
    const next = new URLSearchParams(params)
    if (!next.get('note') && compatibleNoteId) next.set('note', compatibleNoteId)
    next.delete('noteId')
    changeInternalNavigation(() => setParams(next, { replace: true }))
  }, [canViewVersions, changeInternalNavigation, compatibleNoteId, params, setParams])

  useEffect(() => {
    if (!returnNoteId || params.has('note') || (canViewVersions && params.has('noteId'))) return
    const next = directoryParams()
    next.set('note', returnNoteId)
    changeInternalNavigation(() => setParams(next, { replace: true }))
  }, [canViewVersions, changeInternalNavigation, params, returnNoteId, setParams])

  const sessionIsActive = useCallback(() => {
    const session = sessionRef.current
    return Boolean(session && session.ownerId === ownerId && session.serverBinding === serverBinding &&
      !session.controller.signal.aborted)
  }, [ownerId, serverBinding])

  const assertSessionActive = useCallback(() => {
    if (!sessionIsActive()) throw sessionChangedError()
  }, [sessionIsActive])

  useEffect(() => {
    const controller = new AbortController()
    sessionGenerationRef.current += 1
    sessionRef.current = {
      generation: sessionGenerationRef.current,
      ownerId,
      serverBinding,
      controller,
    }
    return () => {
      if (sessionRef.current?.controller === controller) sessionRef.current = null
      controller.abort()
    }
  }, [ownerId, serverBinding])

  const getSessionSignal = useCallback(
    () => sessionRef.current?.controller.signal,
    [],
  )

  const getBrowserSession = useCallback(() => browserSession, [browserSession])

  const requestApi = useMemo(() => bindNativeNotesApi({
    getSignal: getSessionSignal,
    assertActive: assertSessionActive,
    getBrowserSession,
    requireBrowserSession: requireConfirmedSession,
  }), [assertSessionActive, getBrowserSession, getSessionSignal, requireConfirmedSession])

  useEffect(() => {
    const element = workspaceLayoutRef.current
    if (!element) return
    const updateWidth = () => {
      const width = element.getBoundingClientRect().width
      if (width > 0) setLayoutWidth(width)
    }
    updateWidth()
    if (typeof ResizeObserver === 'undefined') {
      window.addEventListener('resize', updateWidth)
      return () => window.removeEventListener('resize', updateWidth)
    }
    const observer = new ResizeObserver(updateWidth)
    observer.observe(element)
    return () => observer.disconnect()
  }, [])

  useEffect(() => {
    try {
      localStorage.setItem(workspaceLayoutStorageKey(ownerId, serverBinding), JSON.stringify(layoutPreference))
    } catch {
      // Layout preference is local convenience state. Storage denial leaves the current layout usable.
    }
  }, [layoutPreference, ownerId, serverBinding])

  const blocker = useBlocker(({ currentLocation, nextLocation }) =>
    editorDirty &&
    !allowInternalNavigationRef.current &&
    (currentLocation.pathname !== nextLocation.pathname ||
      currentLocation.search !== nextLocation.search ||
      currentLocation.hash !== nextLocation.hash))

  useEffect(() => {
    if (blocker.state !== 'blocked') return
    if (window.confirm(DIRTY_DRAFT_NOTICE)) blocker.proceed()
    else blocker.reset()
  }, [blocker])

  useEffect(() => {
    if (!editorDirty) return
    const beforeUnload = (event: BeforeUnloadEvent) => {
      event.preventDefault()
      event.returnValue = ''
    }
    window.addEventListener('beforeunload', beforeUnload)
    return () => window.removeEventListener('beforeunload', beforeUnload)
  }, [editorDirty])

  useEffect(() => {
    const updateConnection = () => setOffline(
      typeof navigator !== 'undefined' && navigator.onLine === false)
    window.addEventListener('online', updateConnection)
    window.addEventListener('offline', updateConnection)
    return () => {
      window.removeEventListener('online', updateConnection)
      window.removeEventListener('offline', updateConnection)
    }
  }, [])

  useEffect(() => {
    try {
      sessionStorage.setItem(bulkStorageKey, JSON.stringify({
        selection: bulkSelection,
        mode: bulkMode,
        operation: bulkOperation,
      }))
    } catch {
      // The live selection remains usable when this browser denies session storage.
    }
  }, [bulkMode, bulkOperation, bulkSelection, bulkStorageKey])

  const sources = useInfiniteQuery({
    // 目录接口同样按所选顺序在整组可见笔记上排好后分页；切换排序必须重新取页，
    // 不能只重排已加载集合。
    queryKey: ['native-notes', ownerId, serverBinding, 'directory', currentFolderId, includeDescendants, currentTagId, showingFavorites, order],
    // 首屏无游标；后页沿服务端 nextCursor 续读（旧服务端无游标时才退回 offset）。
    queryFn: ({ pageParam, signal }) => showingFavorites
      ? requestApi.favorites(
        pageParam.offset, 50,
        order === 'created' ? 'recent_created' : 'recent_edited',
        pageParam.cursor, signal,
      )
      : currentTagId
      ? requestApi.taggedNotes(
        currentTagId,
        pageParam.offset,
        50,
        order === 'created' ? 'recent_created' : 'recent_edited',
        pageParam.cursor,
        signal,
      )
      : requestApi.directory(
        currentFolderId || null,
        currentFolderId ? includeDescendants : false,
        pageParam.offset,
        50,
        order === 'created' ? 'recent_created' : 'recent_edited',
        pageParam.cursor,
        signal,
      ),
    initialPageParam: { offset: 0, cursor: null } as NoteListPageKey,
    getNextPageParam: (last) => {
      // 新契约一定带 nextCursor 字段（末页为 null）；此时 null 就是本轮结束，
      // 不能再按 offset 推断，否则游标续页回显的 offset=0 会被误算成下一页 offset=1。
      // 只有旧服务端完全没有该字段时才退回 offset 续读。
      if (Object.prototype.hasOwnProperty.call(last, 'nextCursor')) {
        return last.nextCursor ? { offset: 0, cursor: last.nextCursor } : undefined
      }
      return last.offset + last.items.length < last.total
        ? { offset: last.offset + last.items.length, cursor: null }
        : undefined
    },
    // apiFetch 已为一次请求等待满 60 秒；首读超时后再自动重放两轮只会延长占位，
    // 也不会让用户更早看到具体原因。其它失败沿用调用方配置的全局重试策略，
    // 测试注入的 retry:false 也保持原语义。
    retry: (failureCount, error) => {
      if (error instanceof ApiError && error.message.startsWith('请求超时：')) return false
      const configured = qc.getDefaultOptions().queries?.retry
      if (typeof configured === 'function') return configured(failureCount, error)
      if (typeof configured === 'number') return failureCount < configured
      return configured ?? failureCount < 3
    },
    refetchOnWindowFocus: true,
  })
  useEffect(() => {
    if (pendingListScrollRestoreRef.current === null || sources.data === undefined) return
    const list = document.querySelector<HTMLElement>('[data-note-list-scroller]')
    if (!list) return
    const scrollTop = pendingListScrollRestoreRef.current
    pendingListScrollRestoreRef.current = null
    requestAnimationFrame(() => { list.scrollTop = scrollTop })
  }, [params, sources.data])
  const folderIndex = useQuery({
    queryKey: ['native-notes', ownerId, serverBinding, 'folders'],
    queryFn: ({ signal }) => requestApi.folders(signal),
  })
  const tagIndex = useQuery({
    queryKey: ['native-notes', ownerId, serverBinding, 'tags'],
    queryFn: ({ signal }) => requestApi.tags(signal),
  })
  const deletingFolderId = organizationDialog?.kind === 'folder-delete'
    ? organizationDialog.folder.folderId
    : ''
  const folderDeletePreview = useQuery({
    queryKey: ['native-notes', ownerId, serverBinding, 'folder-delete-preview', deletingFolderId],
    queryFn: ({ signal }) => requestApi.folderDeletePreview(deletingFolderId, signal),
    enabled: Boolean(deletingFolderId),
  })
  const selectedCurrent = useQuery({
    queryKey: ['native-notes', ownerId, serverBinding, 'current', selectedNoteId],
    queryFn: ({ signal }) => requestApi.current(selectedNoteId, signal),
    enabled: Boolean(selectedNoteId),
    refetchInterval: 5_000,
    refetchIntervalInBackground: false,
    refetchOnWindowFocus: true,
  })
  const selectedVersions = useQuery({
    queryKey: ['native-notes', ownerId, serverBinding, 'versions', selectedNoteId],
    queryFn: ({ signal }) => requestApi.versions(selectedNoteId, signal),
    enabled: Boolean(selectedNoteId),
    refetchInterval: 5_000,
    refetchIntervalInBackground: false,
    refetchOnWindowFocus: true,
  })
  const quickNotes = useQuery({
    queryKey: ['native-notes', ownerId, serverBinding, 'legacy-quick-notes'],
    queryFn: () => quickNotesApi.list({ status: 'all', page: 1, pageSize: 20 }),
  })
  // 游标轮次不是快照：已读行的排序键后移时服务端会再次返回同一 noteId。
  // 按 noteId 保留首次出现的服务端顺序，避免重复卡片和重复 React key。
  const allSources = useMemo(() => {
    const seen = new Set<string>()
    return (sources.data?.pages ?? []).flatMap((page) => page.items.filter((item) => {
      if (seen.has(item.noteId)) return false
      seen.add(item.noteId)
      return true
    }))
  }, [sources.data])
  const listSnapshotError = sources.error instanceof ApiError &&
    (sources.error.status === 409 || sources.error.code === 40901)
    ? sources.error
    : null
  const allFolders = useMemo(() => folderIndex.data ?? [], [folderIndex.data])
  const allTags = useMemo(() => tagIndex.data ?? [], [tagIndex.data])
  const bulkSelectedKeys = useMemo(() => new Set(bulkSelection.map(bulkSelectionKey)), [bulkSelection])
  const selectedBulkFolders = useMemo(() => new Set(bulkSelection
    .filter((item) => item.kind === 'folder').map((item) => item.id)), [bulkSelection])
  const currentTag = allTags.find((tag) => tag.tagId === currentTagId) ?? null
  const directoryFolder = sources.data?.pages[0]?.folder ?? null
  const directoryFolders = useMemo(
    () => currentTagId || showingFavorites ? [] : sources.data?.pages[0]?.folders ?? [],
    [currentTagId, showingFavorites, sources.data],
  )
  const directoryPath = useMemo(
    () => currentTagId || showingFavorites ? [] : sources.data?.pages[0]?.path ?? [],
    [currentTagId, showingFavorites, sources.data],
  )
  const currentFolder = directoryFolder ??
    allFolders.find((folder) => folder.folderId === currentFolderId) ?? null
  // 服务端已在整组笔记上按所选顺序排好再分页；这里只按页序拼装，不能再对已加载子集重排。
  const library = useMemo(() => groupNoteLibrary(allSources), [allSources])
  const filtered = useMemo(() => {
    const query = search.trim().toLocaleLowerCase()
    return query ? library.filter((item) => item.title.toLocaleLowerCase().includes(query)) : library
  }, [library, search])
  const selectedSource = selectedCurrent.data?.upload
  const currentRecordings = useMemo(
    () => recordingEntries(selectedCurrent.data?.inputJson),
    [selectedCurrent.data?.inputJson],
  )
  const selectedLibraryNote = selectedNoteId
    ? library.find((item) => item.noteId === selectedNoteId) ?? null
    : null
  const liveCurrentVersionId = selectedSource?.versionId ?? ''
  const editorVersionId = selectedVersionId ||
    (editorDirty && editorVersionState?.noteId === selectedNoteId
      ? editorVersionState.versionId
      : liveCurrentVersionId)
  const currentReadFailedBeforeLoad = selectedCurrent.isError && selectedCurrent.data === undefined
  const serverVersionMoved = !seed && !selectedVersionId && editorDirty &&
    Boolean(editorVersionId) && Boolean(liveCurrentVersionId) &&
    editorVersionId !== liveCurrentVersionId
  const selectedNoteVersions = selectedVersions.data ?? EMPTY_NOTE_VERSIONS
  const conflictVersions = useMemo(
    () => selectedNoteVersions.filter((version) =>
      !version.isCurrent && (version.hasConflict || version.phase === 'Conflict')),
    [selectedNoteVersions],
  )
  const conflictMaterialQueries = useQueries({
    queries: conflictVersions.map((version) => ({
      queryKey: ['native-notes', ownerId, serverBinding, 'conflict-material', version.versionId],
      queryFn: ({ signal }: { signal: AbortSignal }) => requestApi.version(version.versionId, signal),
      enabled: Boolean(selectedNoteId),
      staleTime: 5_000,
    })),
  })
  const conflictMaterials = useMemo(() => {
    const result: Record<string, ConflictMaterialState> = {}
    conflictVersions.forEach((version, index) => {
      const query = conflictMaterialQueries[index]
      result[version.versionId] = {
        material: query?.data,
        loading: query?.isPending ?? true,
        error: query?.error ?? undefined,
      }
    })
    return result
  }, [conflictMaterialQueries, conflictVersions])
  const pendingSearchTarget = noteSearchTarget?.sourcePending === true
  // The list stacks above the editor below the xl breakpoint, and the version
  // panel grows when its queries settle. Revealing a search hit before those
  // settle would leave it clipped once the surrounding content moves.
  const editorSurroundingLayoutReady = !sources.isPending &&
    !selectedCurrent.isPending &&
    !selectedVersions.isPending &&
    conflictMaterialQueries.every((query) => !query.isPending)
  useEffect(() => {
    if (!pendingSearchTarget || !selectedNoteId) return
    let cancelled = false
    let attempts = 0
    let timer: number | null = null
    const bringConflictIntoView = () => {
      if (cancelled) return
      const panel = document.getElementById('note-conflict-panel')
      if (panel) {
        panel.scrollIntoView?.({ block: 'center', behavior: 'smooth' })
        panel.focus?.({ preventScroll: true })
        return
      }
      attempts += 1
      if (attempts < 40) timer = window.setTimeout(bringConflictIntoView, 50)
    }
    bringConflictIntoView()
    return () => {
      cancelled = true
      if (timer !== null) window.clearTimeout(timer)
    }
  }, [pendingSearchTarget, selectedCurrent.data, selectedNoteId, selectedVersionId, selectedVersions.data])
  const legacyCount = quickNotes.data?.totalCount ?? 0
  const refreshIssue = refreshIssueState.noteId === selectedNoteId ? refreshIssueState.failed : EMPTY_REFRESH_ISSUE
  const activeEditorNoteId = seed?.noteId ?? selectedNoteId
  const scopedDrafts = useMemo(() => {
    void localDraftLibraryVersion
    return listNoteDrafts(ownerId, serverBinding)
      .filter(({ draft }) => draft.binding.noteId !== activeEditorNoteId)
  }, [activeEditorNoteId, localDraftLibraryVersion, ownerId, serverBinding])
  const draftNoteIds = useMemo(() => new Set(scopedDrafts.map(({ draft }) => draft.binding.noteId)), [scopedDrafts])
  const localDrafts = scopedDrafts

  function recordSaveFailure(noteId: string, reason: string) {
    if (sessionIsActive()) setSaveFailures((current) => ({ ...current, [noteId]: reason }))
  }

  function clearSaveFailure(noteId: string) {
    setSaveFailures((current) => {
      if (!Object.hasOwn(current, noteId)) return current
      const next = { ...current }
      delete next[noteId]
      return next
    })
  }
  const moveFolderTarget = directoryDialog?.kind === 'move-folder' ? directoryDialog.folder : null
  const moveFolderOptions = moveFolderTarget
    ? allowedFolderParents(allFolders, moveFolderTarget.folderId)
    : []
  useEffect(() => {
    if (!objectMenu) return
    const closeForPointer = (event: PointerEvent) => {
      if (!objectMenuRef.current?.contains(event.target as Node)) setObjectMenu(null)
    }
    const closeForScroll = () => setObjectMenu(null)
    window.addEventListener('pointerdown', closeForPointer, true)
    window.addEventListener('scroll', closeForScroll, true)
    return () => {
      window.removeEventListener('pointerdown', closeForPointer, true)
      window.removeEventListener('scroll', closeForScroll, true)
    }
  }, [objectMenu])

  function updateEditorDirty(dirty: boolean) {
    const wasDirty = editorDirtyRef.current
    editorDirtyRef.current = dirty
    if (!dirty) {
      setEditorVersionState(null)
    } else if (!wasDirty && !seed && selectedNoteId) {
      const visibleVersionId = selectedVersionId || liveCurrentVersionId
      if (visibleVersionId) {
        setEditorVersionState({ noteId: selectedNoteId, versionId: visibleVersionId })
      }
    }
    setEditorDirty(dirty)
  }

  function blockNavigationWhilePromoting() {
    if (!promoteInFlightRef.current) return false
    setMessage(canViewVersions
      ? '正在提交版本选择，请等待服务器确认；完成前不能切换笔记。'
      : '正在提交内容选择，请等待服务器确认；完成前不能切换笔记。')
    return true
  }

  function confirmDiscardEditor(reason: string) {
    if (!editorDirtyRef.current) return true
    return window.confirm(`${DIRTY_DRAFT_NOTICE}\n\n${reason}`)
  }

  function beginDirectoryDialog(init: DirectoryDialogInit, trigger: HTMLElement | null) {
    const instanceId = directoryDialogSequenceRef.current + 1
    directoryDialogSequenceRef.current = instanceId
    activeDirectoryDialogRef.current = instanceId
    const active = document.activeElement
    const resolvedTrigger = isUsableDirectoryFocusTarget(trigger)
      ? trigger
      : active instanceof HTMLElement && active !== document.body && isUsableDirectoryFocusTarget(active)
        ? active
        : null
    directoryDialogTriggerRef.current = { instanceId, trigger: resolvedTrigger }
    setDirectoryDialog({ ...init, instanceId } as DirectoryDialogState)
  }

  function openCreateFolderDialog(trigger: HTMLElement | null) {
    beginDirectoryDialog({ kind: 'create' }, trigger)
    setObjectMenu(null)
    setNewFolderName('')
    setNewFolderId('')
    setDialogError('')
    setFolderBusy('')
    setError('')
  }

  function openRenameFolderDialog(folder: NativeNoteFolder, trigger: HTMLElement | null) {
    beginDirectoryDialog({ kind: 'rename', folder }, trigger)
    setObjectMenu(null)
    setFolderNameDraft(folder.name)
    setDialogError('')
    setFolderBusy('')
    setError('')
  }

  function openMoveFolderDialog(folder: NativeNoteFolder, trigger: HTMLElement | null) {
    beginDirectoryDialog({ kind: 'move-folder', folder }, trigger)
    setObjectMenu(null)
    setFolderMoveTarget('')
    setDialogError('')
    setFolderBusy('')
    setError('')
  }

  function openMoveNoteDialog(note: NoteLibraryEntry, trigger: HTMLElement | null) {
    beginDirectoryDialog({ kind: 'move-note', note }, trigger)
    setObjectMenu(null)
    setNoteMoveTarget(note.folderId ?? '__root__')
    setDialogError('')
    setFolderBusy('')
    setError('')
  }

  function openNoteTagsDialog(note: NoteLibraryEntry) {
    setObjectMenu(null)
    setTagNamesDraft(note.tags.map((tag) => tag.name).join(', '))
    setDialogError('')
    setOrganizationDialog({ kind: 'note-tags', note })
  }

  function browseTag(tagId: string) {
    if (blockNavigationWhilePromoting() || !confirmDiscardEditor('继续查看该标签下的笔记。')) return
    updateEditorDirty(false)
    setSeed(null)
    setOrganizationDialog(null)
    setMessage('')
    setError('')
    const next = directoryParams()
    next.delete('favorites')
    next.delete('note')
    next.delete('version')
    next.set('tag', tagId)
    changeInternalNavigation(() => setParams(next))
  }

  function returnToDirectory() {
    const next = directoryParams()
    next.delete('favorites')
    next.delete('tag')
    next.delete('note')
    next.delete('version')
    changeInternalNavigation(() => setParams(next))
  }

  function favoriteSource() {
    try {
      const stored = sessionStorage.getItem(favoriteSourceStorageKey(ownerId, serverBinding))
      if (!stored) return null
      const value = JSON.parse(stored) as { params?: unknown; scrollTop?: unknown; favoritesScrollTop?: unknown }
      return typeof value.params === 'string' && typeof value.scrollTop === 'number'
        ? {
          params: value.params,
          scrollTop: value.scrollTop,
          favoritesScrollTop: typeof value.favoritesScrollTop === 'number' ? value.favoritesScrollTop : 0,
        }
        : null
    } catch {
      return null
    }
  }

  function favoriteReturnLabel() {
    const source = favoriteSource()
    return source && new URLSearchParams(source.params).has('tag') ? '返回标签' : '返回目录'
  }

  function openFavorites() {
    if (showingFavorites) {
      returnFromFavorites()
      return
    }
    const scrollTop = document.querySelector<HTMLElement>('[data-note-list-scroller]')?.scrollTop ?? 0
    const source = favoriteSource()
    const favoritesScrollTop = source?.favoritesScrollTop ?? 0
    try {
      sessionStorage.setItem(favoriteSourceStorageKey(ownerId, serverBinding), JSON.stringify({
        params: params.toString(), scrollTop, favoritesScrollTop,
      }))
    } catch {
      setMessage('无法在本机暂存收藏返回位置。')
    }
    const next = new URLSearchParams({ favorites: '1' })
    if (selectedNoteId) next.set('note', selectedNoteId)
    pendingListScrollRestoreRef.current = favoritesScrollTop
    changeInternalNavigation(() => setParams(next))
  }

  function returnFromFavorites() {
    const source = favoriteSource()
    const next = source ? new URLSearchParams(source.params) : new URLSearchParams()
    const list = document.querySelector<HTMLElement>('[data-note-list-scroller]')
    if (source && list) {
      try {
        sessionStorage.setItem(favoriteSourceStorageKey(ownerId, serverBinding), JSON.stringify({
          ...source, favoritesScrollTop: list.scrollTop,
        }))
      } catch {
        setMessage('无法在本机暂存收藏查看位置。')
      }
    }
    if (source) pendingListScrollRestoreRef.current = source.scrollTop
    changeInternalNavigation(() => setParams(next))
  }

  async function toggleNoteMarker(note: NoteLibraryEntry, selection: 'toggle-pin' | 'toggle-favorite') {
    if (offline) {
      setError('已断网，置顶与收藏需要联网操作。')
      return
    }
    try {
      await requestApi.setMarkers(note.noteId, selection === 'toggle-pin'
        ? { isPinned: !note.isPinned }
        : { isFavorite: !note.isFavorite }, getSessionSignal())
      await qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] })
      assertSessionActive()
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive()) setError(`标记未更新：${errorText(failure)}`)
    }
  }

  function startBulkMode() {
    if (offline) {
      setError('已断网，联网后才能更改批量选择。')
      return
    }
    setBulkMode(true)
    setError('')
  }

  function toggleBulkNote(note: NoteLibraryEntry) {
    if (offline || bulkSelectionBusy || note.folderPath.some((segment) => selectedBulkFolders.has(segment.folderId))) return
    setBulkMode(true)
    setBulkSelection((current) => toggleBulkSelection(current, { kind: 'note', id: note.noteId }))
  }

  async function toggleBulkFolder(folder: NativeNoteFolder) {
    if (offline || bulkSelectionBusy) return
    const folderId = folder.folderId
    const descendantIds = descendantFolderIds(allFolders, folderId)
    const isSelected = bulkSelection.some((item) => item.kind === 'folder' && item.id === folderId)
    setBulkSelectionBusy(true)
    setError('')
    try {
      const scope = await requestApi.bulkScope({
        scope: 'directory',
        folderId,
        includeDescendants: true,
      }, getSessionSignal())
      assertSessionActive()
      const nextSelection = isSelected
        ? bulkSelection.filter((item) => item.kind === 'folder'
          ? !descendantIds.has(item.id)
          : !scope.noteIds.includes(item.id))
        : toggleBulkSelection(bulkSelection.filter((item) => item.kind === 'folder'
          ? !descendantIds.has(item.id)
          : !scope.noteIds.includes(item.id)), { kind: 'folder', id: folderId })
      const roots = await normalizeServerBulkSelection(nextSelection)
      assertSessionActive()
      setBulkMode(true)
      setBulkSelection(roots)
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive()) setError('文件夹范围未核实：' + errorText(failure))
    } finally {
      setBulkSelectionBusy(false)
    }
  }

  async function selectCurrentBulkScope(searchScope = false) {
    if (offline || bulkSelectionBusy) return
    const query = search.trim()
    if (searchScope && !query) return
    const request: NativeNoteBulkScopeRequest = searchScope
      ? { scope: 'search', q: query, match: 'all', noteFields: DEFAULT_NATIVE_NOTE_SEARCH_FIELDS }
      : showingFavorites
        ? { scope: 'favorites' }
        : currentTagId
          ? { scope: 'tag', tagId: currentTagId }
          : { scope: 'directory', folderId: currentFolderId || null, includeDescendants }
    setBulkSelectionBusy(true)
    setError('')
    try {
      const scope = await requestApi.bulkScope(request, getSessionSignal())
      assertSessionActive()
      const roots = await normalizeServerBulkSelection(
        mergeBulkSelection(bulkSelection, scope),
      )
      assertSessionActive()
      setBulkMode(true)
      setBulkSelection(roots)
      setMessage(searchScope
        ? '已把服务器全文搜索的 ' + scope.noteIds.length + ' 篇结果加入选择。'
        : '已把当前完整范围的 ' + scope.folderIds.length + ' 个文件夹和 ' + scope.noteIds.length + ' 篇笔记加入选择。')
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive()) setError('完整范围读取失败：' + errorText(failure))
    } finally {
      setBulkSelectionBusy(false)
    }
  }

  async function normalizeServerBulkSelection(items: NativeNoteBulkItem[]): Promise<BulkSelectionItem[]> {
    if (items.length === 0) return []
    const preview = await requestApi.bulkPreview({ action: 'selection', items }, getSessionSignal())
    return bulkSelectionRoots(preview.items)
  }

  function openBulkOperation(nextAction: 'move' | 'recycle') {
    if (offline) {
      setError('已断网，联网后才能移动或回收所选项目。')
      return
    }
    if (bulkSelection.length === 0) {
      setError('请先选择笔记或文件夹。')
      return
    }
    const previous = bulkOperation?.attempts.at(-1)
    const hasUnfinishedOperation = Boolean(bulkOperation && previous && (
      !previous.receipt || previous.receipt.status === 'processing' || previous.receipt.status === 'stale' ||
      (previous.receipt.status === 'completed' && previous.receipt.items.some((item) => item.status === 'failed'))
    ))
    if (hasUnfinishedOperation && bulkOperation) {
      setBulkAction(bulkOperation.action)
      setBulkDialogOpen(true)
      return
    }
    setBulkOperation(null)
    setBulkAction(nextAction)
    setBulkDialogOpen(true)
    setError('')
  }

  function openStoredBulkOperation() {
    if (!bulkOperation) return
    setBulkAction(bulkOperation.action)
    setBulkDialogOpen(true)
  }

  function applyBulkReceipt(receipt: NativeNoteBulkReceipt) {
    if (receipt.status !== 'completed') return
    const succeeded = receipt.items.filter((item) => item.status === 'succeeded')
    const completedKeys = new Set(receipt.items
      .filter((item) => item.status === 'succeeded' || item.status === 'unchanged')
      .map((item) => item.kind + ':' + item.id))
    if (completedKeys.size === 0) return
    if ((bulkOperation?.action ?? bulkAction) === 'recycle') {
      const noteIds = succeeded.filter((item) => item.kind === 'note').map((item) => item.id)
      const folderIds = succeeded.filter((item) => item.kind === 'folder').map((item) => item.id)
      if (folderIds.length > 0) {
        clearCachedNoteContent({ ownerId, serverBinding })
      }
      removeCachedNoteContent({ ownerId, serverBinding }, noteIds)
      clearRecycledNoteDrafts(noteIds, folderIds)
    }
    setBulkSelection((current) => current.filter((item) => !completedKeys.has(bulkSelectionKey(item))))
    void qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] })
  }

  function clearRecycledNoteDrafts(noteIds: string[], folderIds: string[]) {
    const removedNotes = new Set(noteIds)
    const removedFolders = new Set(folderIds.flatMap((folderId) => [
      folderId,
      ...descendantFolderIds(allFolders, folderId),
    ]))
    for (const { draft } of listNoteDrafts(ownerId, serverBinding)) {
      if (removedNotes.has(draft.binding.noteId) ||
          (draft.folderId !== null && removedFolders.has(draft.folderId))) {
        clearNoteDraft(draft.binding, draft.localRevision)
      }
    }
  }

  function cancelBulkSelection() {
    setBulkMode(false)
    setBulkSelection([])
    setError('')
  }

  function openFolderDeleteDialog(folder: NativeNoteFolder) {
    setObjectMenu(null)
    setDialogError('')
    setOrganizationDialog({ kind: 'folder-delete', folder })
  }

  function closeDirectoryDialog(instanceId?: number) {
    if (instanceId !== undefined && activeDirectoryDialogRef.current !== instanceId) return
    const target = directoryDialogTriggerRef.current
    if (target && target.instanceId === activeDirectoryDialogRef.current) {
      pendingDirectoryDialogFocusRef.current = { trigger: target.trigger }
    }
    activeDirectoryDialogRef.current = 0
    directoryDialogTriggerRef.current = null
    setDirectoryDialog(null)
    setDialogError('')
    setFolderBusy('')
  }

  function discardDirectoryDialog() {
    activeDirectoryDialogRef.current = 0
    directoryDialogTriggerRef.current = null
    pendingDirectoryDialogFocusRef.current = null
    setDirectoryDialog(null)
    setDialogError('')
    setFolderBusy('')
  }

  function restoreDirectoryDialogFocus() {
    const target = pendingDirectoryDialogFocusRef.current
    pendingDirectoryDialogFocusRef.current = null
    if (!target || activeDirectoryDialogRef.current !== 0) return
    let attempts = 0
    const focusTarget = () => {
      if (activeDirectoryDialogRef.current !== 0) return
      const preferred = isUsableDirectoryFocusTarget(target.trigger) ? target.trigger : null
      const fallback = isUsableDirectoryFocusTarget(directoryToolbarFallbackRef.current)
        ? directoryToolbarFallbackRef.current
        : null
      const focus = preferred ?? fallback
      if (focus) {
        focus.focus()
        return
      }
      attempts += 1
      if (attempts <= 30) window.requestAnimationFrame(focusTarget)
    }
    window.requestAnimationFrame(focusTarget)
  }

  function closeObjectMenu(refocus: boolean) {
    const trigger = objectMenu?.trigger ?? null
    setObjectMenu(null)
    if (refocus) window.requestAnimationFrame(() => trigger?.focus())
  }

  function selectObjectMenu(selection: ObjectMenuSelection) {
    const menu = objectMenu
    if (!menu) return
    setObjectMenu(null)
    if (menu.kind === 'folder') {
      if (selection === 'open') navigateDirectory(menu.folder.folderId, true)
      else if (selection === 'select-for-bulk') void toggleBulkFolder(menu.folder)
      else if (selection === 'rename') openRenameFolderDialog(menu.folder, menu.trigger)
      else if (selection === 'move') openMoveFolderDialog(menu.folder, menu.trigger)
      else openFolderDeleteDialog(menu.folder)
      return
    }
    if (selection === 'open') openVersion(menu.note)
    else if (selection === 'select-for-bulk') toggleBulkNote(menu.note)
    else if (selection === 'toggle-pin' || selection === 'toggle-favorite') {
      void toggleNoteMarker(menu.note, selection)
    }
    else if (selection === 'move') openMoveNoteDialog(menu.note, menu.trigger)
    else openNoteTagsDialog(menu.note)
  }

  function beginNew(initial?: NoteEditorSeed): boolean {
    if (blockNavigationWhilePromoting()) return false
    if (!confirmDiscardEditor(initial?.blocks ? '继续将用笔记包内容替换当前编辑器。' : '继续将切换到一份新的空白材料。')) return false
    updateEditorDirty(false)
    setObjectMenu(null)
    const folderId = currentTagId ? null : currentFolderId || null
    const nextSeed = initial
      ? { ...initial, folderId: initial.folderId === undefined ? folderId : initial.folderId }
      : { noteId: createMaterialId(), title: '', body: '', folderId }
    setSeed(nextSeed)
    setMessage('')
    setError('')
    const next = directoryParams(nextSeed.folderId ?? '')
    next.delete('tag')
    next.delete('favorites')
    changeInternalNavigation(() => setParams(next, { replace: true }))
    return true
  }

  async function importPackage(file: File | undefined) {
    if (!file || packageBusy || blockNavigationWhilePromoting()) return
    setError('')
    setMessage('')
    try {
      assertAndroidNotePackageSize(file.size)
    } catch (failure) {
      setError(errorText(failure))
      return
    }
    setPackageBusy(true)
    try {
      const bytes = new Uint8Array(await file.arrayBuffer())
      assertSessionActive()
      const imported = await importAndroidNotePackage(bytes)
      assertSessionActive()
      if (beginNew({ noteId: createMaterialId(), title: imported.title, body: '', blocks: imported.blocks })) {
        setMessage(`已校验并打开 Android schema-v1 笔记包（${imported.blocks.length} 个有序正文块）。内容尚未上传；未提交修改会保存在本机草稿，联网后可保存到当前服务器。`)
      }
    } catch (failure) {
      if (failure instanceof Error && failure.name === 'AbortError') return
      setError(`笔记包导入失败：${errorText(failure)}`)
    } finally {
      setPackageBusy(false)
    }
  }

  async function beginLegacyCopy(item: QuickNoteListItem) {
    if (legacyBusy || blockNavigationWhilePromoting() ||
        !confirmDiscardEditor('继续将读取旧闪念并替换当前编辑内容。')) return
    setLegacyBusy(item.id)
    setError('')
    try {
      const detail = await quickNotesApi.get(item.id)
      assertSessionActive()
      const text = legacyQuickNotePlainText(detail.contentMarkdown)
      beginNew({
        noteId: createMaterialId(),
        title: legacyQuickNoteTitle(detail.contentMarkdown),
        body: text,
        legacyNotice: `${LEGACY_QUICK_NOTE_NOTICE} 原闪念 ${item.id} 未删除，也没有被标记为“已迁移”。`,
      })
    } catch (failure) {
      if (isAbortError(failure) || !sessionIsActive()) return
      setError(`旧闪念读取失败：${errorText(failure)}`)
    } finally {
      setLegacyBusy('')
    }
  }

  function openVersion(item: NoteLibraryEntry) {
    openNote(item.noteId)
  }

  function openProcessing(action: 'transcribe' | 'organize') {
    if (!selectedSource || editorDirty || blockNavigationWhilePromoting()) return
    try {
      sessionStorage.setItem(returnVersionStorageKey(ownerId, serverBinding), selectedSource.noteId)
    } catch {
      setMessage('无法在本机暂存返回位置；处理完成后可从笔记列表重新打开该笔记。')
    }
    const query = new URLSearchParams({ noteId: selectedSource.noteId })
    if (canViewVersions) query.set('versionId', selectedSource.versionId)
    query.set('action', action)
    if (action === 'organize') query.set('view', 'summary')
    navigate(`/native-notes/processing?${query.toString()}`)
  }

  function openOverview() {
    if (!selectedSource || editorDirty || blockNavigationWhilePromoting()) return
    navigate(`/native-notes/${encodeURIComponent(selectedSource.noteId)}/overview?view=summary`)
  }

  function openNote(noteId: string) {
    if (noteId === selectedNoteId && !seed) return
    if (blockNavigationWhilePromoting()) return
    if (!confirmDiscardEditor('继续将打开另一篇笔记。')) return
    updateEditorDirty(false)
    setSeed(null)
    setMessage('')
    setError('')
    const next = directoryParams()
    next.set('note', noteId)
    changeInternalNavigation(() => setParams(next))
  }

  function navigateDirectory(folderId: string, descendants = true) {
    if (blockNavigationWhilePromoting()) return
    if (!confirmDiscardEditor('继续将切换目录并关闭当前编辑。')) return
    updateEditorDirty(false)
    setSeed(null)
    setObjectMenu(null)
    discardDirectoryDialog()
    setMessage('')
    setError('')
    const next = directoryParams(folderId, descendants)
    next.delete('tag')
    next.delete('favorites')
    changeInternalNavigation(() => setParams(next))
  }

  function toggleDescendants() {
    const next = directoryParams(currentFolderId, !includeDescendants)
    if (selectedNoteId) next.set('note', selectedNoteId)
    changeInternalNavigation(() => setParams(next))
  }

  async function createFolder() {
    if (!directoryDialog || directoryDialog.kind !== 'create' || folderBusy) return
    const instanceId = directoryDialog.instanceId
    const name = newFolderName.trim()
    if (!name) {
      setDialogError('请填写文件夹名称。')
      return
    }
    const folderId = newFolderId || createMaterialId()
    setNewFolderId(folderId)
    setFolderBusy('create')
    setDialogError('')
    try {
      const folder = await requestApi.createFolder({
        name,
        parentFolderId: currentFolderId || null,
        folderId,
      }, getSessionSignal())
      assertSessionActive()
      if (activeDirectoryDialogRef.current === instanceId) {
        setNewFolderName('')
        setNewFolderId('')
      }
      await qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] })
      assertSessionActive()
      closeDirectoryDialog(instanceId)
      setMessage(`已新建文件夹“${folder.name}”。`)
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive() &&
          activeDirectoryDialogRef.current === instanceId) {
        setDialogError(errorText(failure))
      }
    } finally {
      if (activeDirectoryDialogRef.current === instanceId) setFolderBusy('')
    }
  }

  async function renameFolderInDialog() {
    if (!directoryDialog || directoryDialog.kind !== 'rename' || folderBusy) return
    const instanceId = directoryDialog.instanceId
    const target = directoryDialog.folder
    const name = folderNameDraft.trim()
    if (!name) {
      setDialogError('请填写文件夹名称。')
      return
    }
    setFolderBusy('rename')
    setDialogError('')
    try {
      const folder = await requestApi.renameFolder(target.folderId, { name }, getSessionSignal())
      assertSessionActive()
      if (activeDirectoryDialogRef.current === instanceId) setFolderNameDraft(folder.name)
      await qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] })
      assertSessionActive()
      closeDirectoryDialog(instanceId)
      setMessage(`已将文件夹改名为“${folder.name}”。`)
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive() &&
          activeDirectoryDialogRef.current === instanceId) {
        setDialogError(errorText(failure))
      }
    } finally {
      if (activeDirectoryDialogRef.current === instanceId) setFolderBusy('')
    }
  }

  async function moveFolderInDialog() {
    if (!directoryDialog || directoryDialog.kind !== 'move-folder' || folderBusy) return
    const instanceId = directoryDialog.instanceId
    const target = directoryDialog.folder
    if (!folderMoveTarget) return
    setFolderBusy('move-folder')
    setDialogError('')
    try {
      const folder = await requestApi.moveFolder(
        target.folderId,
        folderMoveTarget === '__root__' ? null : folderMoveTarget,
        getSessionSignal(),
      )
      assertSessionActive()
      if (activeDirectoryDialogRef.current === instanceId) setFolderMoveTarget('')
      await qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] })
      assertSessionActive()
      closeDirectoryDialog(instanceId)
      setMessage(`已移动文件夹“${folder.name}”，其子目录和笔记保持原身份。`)
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive() &&
          activeDirectoryDialogRef.current === instanceId) {
        setDialogError(errorText(failure))
      }
    } finally {
      if (activeDirectoryDialogRef.current === instanceId) setFolderBusy('')
    }
  }

  async function moveNoteInDialog() {
    if (!directoryDialog || directoryDialog.kind !== 'move-note' || !noteMoveTarget || folderBusy) return
    const instanceId = directoryDialog.instanceId
    const target = directoryDialog.note
    const targetFolderId = noteMoveTarget === '__root__' ? null : noteMoveTarget
    if (targetFolderId === target.folderId) {
      setDialogError('笔记已经在这个位置。')
      return
    }
    setFolderBusy(`move-note:${target.noteId}`)
    setDialogError('')
    try {
      const assignment = await requestApi.moveNote(
        target.noteId,
        targetFolderId,
        getSessionSignal(),
      )
      assertSessionActive()
      await qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] })
      assertSessionActive()
      closeDirectoryDialog(instanceId)
      setMessage(targetFolderId
        ? `已移动笔记，实际路径为“${assignment.folderPath.map((segment) => segment.name).join(' / ')}”。`
        : '已移动笔记到根目录。')
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive() &&
          activeDirectoryDialogRef.current === instanceId) {
        setDialogError(errorText(failure))
      }
    } finally {
      if (activeDirectoryDialogRef.current === instanceId) setFolderBusy('')
    }
  }

  async function saveNoteTags() {
    if (organizationDialog?.kind !== 'note-tags' || folderBusy) return
    const note = organizationDialog.note
    const names = tagNamesDraft.replaceAll('，', ',').split(String.fromCharCode(10))
      .flatMap((line) => line.split(',')).map((name) => name.trim()).filter(Boolean)
    setFolderBusy('note-tags')
    setDialogError('')
    try {
      await requestApi.setNoteTags(note.noteId, names, getSessionSignal())
      assertSessionActive()
      await qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] })
      setOrganizationDialog(null)
      setMessage('已更新“' + note.title + '”的标签；笔记正文和材料未更改。')
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive()) setDialogError(errorText(failure))
    } finally {
      setFolderBusy('')
    }
  }

  async function deleteFolderFromDialog() {
    if (organizationDialog?.kind !== 'folder-delete' || folderBusy || !folderDeletePreview.data) return
    const folder = organizationDialog.folder
    const preview = folderDeletePreview.data
    setFolderBusy('delete-folder')
    setDialogError('')
    try {
      const result = await requestApi.deleteFolder(
        folder.folderId, preview.previewToken, getSessionSignal())
      assertSessionActive()
      clearCachedNoteContent({ ownerId, serverBinding })
      clearRecycledNoteDrafts([], [folder.folderId])
      await qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] })
      setOrganizationDialog(null)
      setMessage('已将“' + result.name + '”的整个目录树（含 ' + result.folderCount +
        ' 个目录、' + result.noteCount + ' 篇笔记）送入回收站。')
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive()) setDialogError(errorText(failure))
    } finally {
      setFolderBusy('')
    }
  }

  function openRenameTag(tag: NativeNoteTag) {
    setTagNameDraft(tag.name)
    setMergeTagConfirmed(false)
    setMergeTagPreview(null)
    setDialogError('')
    setOrganizationDialog({ kind: 'tag-rename', tag })
  }

  async function renameTagFromDialog() {
    if (organizationDialog?.kind !== 'tag-rename' || folderBusy) return
    setFolderBusy('rename-tag')
    setDialogError('')
    try {
      const preview = await requestApi.tagRenamePreview(
        organizationDialog.tag.tagId,
        tagNameDraft.trim(),
        getSessionSignal(),
      )
      assertSessionActive()
      if (preview.requiresMergeConfirmation && !mergeTagConfirmed) {
        setMergeTagPreview(preview)
        setMergeTagConfirmed(true)
        return
      }
      if (preview.requiresMergeConfirmation && mergeTagPreview?.previewToken !== preview.previewToken) {
        setMergeTagPreview(preview)
        setDialogError('标签身份或关联在预览后发生变化。请核对最新影响后再次确认合并。')
        return
      }
      if (!preview.requiresMergeConfirmation && mergeTagConfirmed) {
        setMergeTagPreview(null)
        setMergeTagConfirmed(false)
        setDialogError('同名目标标签已变化。请重新核对改名操作。')
        return
      }
      const renamed = await requestApi.renameTag(
        organizationDialog.tag.tagId,
        tagNameDraft.trim(),
        preview.requiresMergeConfirmation,
        preview.targetTagId ?? undefined,
        preview.previewToken || undefined,
        getSessionSignal(),
      )
      assertSessionActive()
      await qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] })
      setOrganizationDialog(null)
      setMergeTagConfirmed(false)
      setMergeTagPreview(null)
      setMessage('标签已统一更新为“' + renamed.name + '”。')
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive()) {
        setDialogError(errorText(failure))
      }
    } finally {
      setFolderBusy('')
    }
  }

  async function deleteTagFromDialog() {
    if (organizationDialog?.kind !== 'tag-delete' || folderBusy) return
    setFolderBusy('delete-tag')
    setDialogError('')
    try {
      const result = await requestApi.deleteTag(organizationDialog.tag.tagId, getSessionSignal())
      assertSessionActive()
      await qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] })
      setOrganizationDialog(null)
      setMessage('已移除 ' + result.associatedNoteCount + ' 篇笔记与“' + result.name +
        '”的关联，并送入回收站。')
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive()) setDialogError(errorText(failure))
    } finally {
      setFolderBusy('')
    }
  }

  function openVersionId(versionId: string) {
    if (blockNavigationWhilePromoting()) return
    if (!confirmDiscardEditor('继续查看另一版笔记。')) return
    updateEditorDirty(false)
    setSeed(null)
    const next = directoryParams()
    next.set('note', selectedNoteId)
    next.set('version', versionId)
    changeInternalNavigation(() => setParams(next))
  }

  function endedWithoutSave(reason: EndWithoutSaveReason) {
    updateEditorDirty(false)
    setSeed(null)
    setError('')
    setMessage(reason === 'empty'
      ? '本次编辑已结束。当前没有可保存的正文，未在服务器创建笔记。'
      : '本次编辑已结束。没有检测到需要提交的改动，服务器上的当前内容保持不变。')
    const next = directoryParams()
    changeInternalNavigation(() => setParams(next, { replace: true }))
  }

  async function saved(
    upload: NoteMaterialUpload,
    outcome: 'save' | 'end' = 'save',
    background = false,
  ) {
    if (!sessionIsActive()) return
    clearSaveFailure(upload.noteId)
    if (background) {
      setLocalDraftLibraryVersion((current) => current + 1)
      void Promise.all([
        qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] }),
        qc.invalidateQueries({ queryKey: ['native-note-material'] }),
      ]).catch(() => undefined)
      return
    }
    updateEditorDirty(false)
    setLocalDraftLibraryVersion((current) => current + 1)
    setSeed(null)
    setMessage(outcome === 'end'
      ? upload.hasConflict
        ? '本次编辑已结束并保存，但另一端也保存了修改。两份内容均已保留，可重新打开处理。'
        : '本次编辑已结束，正文和材料已保存到服务器。'
      : canViewVersions
        ? '固定材料版本已保存。页面正在回读实际服务端版本与当前选用状态。'
        : '笔记已保存到服务器，正在回读最新内容。')
    try {
      await Promise.all([
        qc.invalidateQueries({ queryKey: ['native-notes', ownerId, serverBinding] }),
        qc.invalidateQueries({ queryKey: ['native-note-material'] }),
      ])
      assertSessionActive()
      const next = directoryParams()
      if (outcome !== 'end') next.set('note', upload.noteId)
      changeInternalNavigation(() => setParams(next))
    } catch (failure) {
      if (!isAbortError(failure) && sessionIsActive()) {
        setError(canViewVersions
          ? `版本已保存，但页面未能回到该笔记：${errorText(failure)}`
          : `笔记已保存，但页面未能回到这篇笔记：${errorText(failure)}`)
      }
    }
  }

  async function refreshVersionState(): Promise<string[]> {
    const materialQueries = conflictMaterialQueries
    const releaseAnchor = holdEditorViewportAnchor(
      versionPanelRef.current,
      editorAnchorRef.current,
    )
    try {
      const results = await Promise.allSettled([
        selectedCurrent.refetch(),
        selectedVersions.refetch(),
        ...materialQueries.map((query) => query.refetch()),
      ])
      const failed: string[] = []
      if (refreshFailed(results[0])) failed.push(canViewVersions ? '当前版本' : '当前内容')
      if (refreshFailed(results[1])) failed.push(canViewVersions ? '版本历史' : '冲突状态')
      if (results.slice(2).some((result) => refreshFailed(result))) {
        failed.push(canViewVersions ? '冲突候选材料' : '另一份内容')
      }
      setRefreshIssueState({ noteId: selectedNoteId, failed })
      void sources.refetch().catch(() => undefined)
      void qc.invalidateQueries({ queryKey: ['native-note-material', ownerId, serverBinding] })
      void qc.invalidateQueries({ queryKey: ['native-note-material-hydrated', ownerId, serverBinding] })
      return failed
    } finally {
      await releaseAnchor()
    }
  }

  async function reloadNotesFromFirstPage() {
    if (reloadingList) return
    setReloadingList(true)
    try {
      // A rejected continuation cursor cannot be resumed. Drop the whole cursor round;
      // the active infinite query re-reads the first page with cursor=null.
      await qc.resetQueries({
        queryKey: ['native-notes', ownerId, serverBinding, 'directory',
          currentFolderId, includeDescendants, currentTagId, showingFavorites, order],
      })
    } finally {
      setReloadingList(false)
    }
  }

  async function promoteVersion(versionId: string): Promise<PromoteVersionOutcome> {
    const selectionNoun = canViewVersions ? '版本选择' : '内容选择'
    if (!sessionIsActive()) {
      return { status: 'failed', message: `账号或服务器已切换，本次${selectionNoun}未提交；请在新会话中重新读取。` }
    }
    const expectedCurrentVersionId =
      selectedCurrent.data?.upload.currentVersionId ?? selectedCurrent.data?.upload.versionId ?? null
    if (promoteInFlightRef.current) {
      return { status: 'failed', message: `上一次${selectionNoun}仍在等待服务器确认，请勿重复提交。` }
    }
    const operationId = materialOperationId('promote', versionId, expectedCurrentVersionId)
    const signal = getSessionSignal()
    promoteInFlightRef.current = true
    setPromoteInFlight(true)
    setPromotingVersionId(versionId)
    setMessage('')
    setError('')
    try {
      const upload = await retryUncertainMaterialOperation(() =>
        requestApi.promote(versionId, expectedCurrentVersionId, operationId, signal))
      assertSessionActive()
      setRefreshIssueState({ noteId: selectedNoteId, failed: [] })
      const failed = await refreshVersionState()
      clearMaterialOperation(operationId)
      assertSessionActive()
      setError('')
      setMessage(canViewVersions
        ? '已采用所选内容，服务器已将它设为当前版本；另一份内容仍保留在版本历史中。'
        : '已采用这份内容；另一份内容已保留在服务器。')
      const next = directoryParams()
      next.set('note', upload.noteId)
      changeInternalNavigation(() => setParams(next))
      return {
        status: 'adopted',
        message: failed.length > 0
          ? canViewVersions
            ? `已采用所选内容；未能重新读取${failed.join('、')}。另一份版本仍保留在版本历史中，请刷新核对当前状态。`
            : `已采用这份内容；暂时无法刷新${failed.join('、')}，请重新打开这篇笔记核对。`
          : canViewVersions
            ? '已采用所选内容。另一份版本仍保留在版本历史中，可随时回看。'
            : '已采用这份内容，另一份内容仍保留在服务器。',
      }
    } catch (failure) {
      if (isAbortError(failure) || !sessionIsActive()) {
        clearMaterialOperation(operationId)
        return {
          status: 'failed',
          message: `账号或服务器已切换，本次${selectionNoun}已停止；未确认是否生效，请在新会话中重新读取。`,
        }
      }
      if (failure instanceof ApiError && failure.status === 409) {
        clearMaterialOperation(operationId)
        const failed = await refreshVersionState()
        assertSessionActive()
        if (failed.length > 0) {
          return {
            status: 'stale',
            message: canViewVersions
              ? `服务器拒绝了本次版本选择；未能重新读取${failed.join('、')}。为避免在旧数据上继续选择，已隐藏冲突候选，请刷新核对后重试。`
              : `服务器拒绝了本次选择；暂时无法刷新${failed.join('、')}。为避免在旧内容上继续选择，已隐藏冲突选择，请重新读取并核对。`,
          }
        }
        return {
          status: 'stale',
          message: canViewVersions
            ? '服务器拒绝了本次版本选择；已重新读取当前内容和冲突候选，请按最新状态重新选择。'
            : '服务器拒绝了本次选择；已重新读取当前内容和另一份内容，请核对后重新选择。',
        }
      }
      const failed = await refreshVersionState()
      assertSessionActive()
      return {
        status: 'failed',
        message: failed.length > 0
          ? canViewVersions
            ? `${errorText(failure)}。未确认本次选择是否成功，请刷新核对后再选择；未能重新读取${failed.join('、')}，已隐藏冲突候选。`
            : `${errorText(failure)}。未确认本次选择是否成功，请刷新核对后再选择；暂时无法刷新${failed.join('、')}，已隐藏冲突选择。`
          : canViewVersions
            ? `${errorText(failure)}。未确认本次选择是否成功，请刷新核对后再选择；已重新读取当前版本和冲突候选。`
            : `${errorText(failure)}。未确认本次选择是否成功，请刷新核对后再选择；已重新读取当前内容和另一份内容。`,
      }
    } finally {
      promoteInFlightRef.current = false
      setPromoteInFlight(false)
      setPromotingVersionId('')
    }
  }

  async function resolveConflictVersion(
    candidateVersionId: string,
    memberResolutions: NativeNoteMemberResolutionRequest[] = [],
  ): Promise<PromoteVersionOutcome> {
    if (!sessionIsActive()) {
      return { status: 'failed', message: '账号或服务器已切换，本次确认云端未提交；请在新会话中重新读取。' }
    }
    const expectedCurrentVersionId =
      selectedCurrent.data?.upload.currentVersionId ?? selectedCurrent.data?.upload.versionId ?? null
    if (!expectedCurrentVersionId) {
      return {
        status: 'failed',
        message: '当前云端版本标识尚未读取，不能确认云端；请重新读取两份内容后再试。',
      }
    }
    if (promoteInFlightRef.current) {
      return { status: 'failed', message: '上一次内容处理仍在等待服务器确认，请勿重复提交。' }
    }
    const operationId = materialOperationId('resolve', candidateVersionId,
      expectedCurrentVersionId, memberResolutions)
    const signal = getSessionSignal()
    promoteInFlightRef.current = true
    setPromoteInFlight(true)
    setResolvingVersionId(candidateVersionId)
    setMessage('')
    setError('')
    try {
      const upload = await retryUncertainMaterialOperation(() => requestApi.resolveConflict(
        candidateVersionId,
        expectedCurrentVersionId,
        operationId,
        memberResolutions,
        signal,
      ))
      assertSessionActive()
      setRefreshIssueState({ noteId: selectedNoteId, failed: [] })
      const failed = await refreshVersionState()
      clearMaterialOperation(operationId)
      assertSessionActive()
      void qc.invalidateQueries({ queryKey: ['search', 'global'] })
      const selectedDeviceMedia = memberResolutions.some((resolution) => resolution.useCandidate)
      const success = selectedDeviceMedia
        ? canViewVersions
          ? '已应用冲突选择；此设备选择的照片或手写成员已并入当前版本，其他兼容修改也已保留。服务器版与候选原始版本仍在版本历史中。'
          : '已应用冲突选择；此设备选择的照片或手写成员已并入当前内容，其他兼容修改也已保留。双方原始版本仍保存在服务器。'
        : canViewVersions
          ? '已确认云端；候选独有的兼容修改已合入新的当前版本，冲突内容保留服务器版本。该候选已退出日常检索，原始版本仍保留在版本历史中。'
          : '已确认云端；候选独有的兼容修改已合入新的当前版本，冲突内容保留服务器版本。另一份待确认内容已退出日常检索，原始版本仍保留在服务器。'
      setMessage(success)
      return {
        status: 'confirmed',
        message: failed.length > 0
          ? `${success} 未能重新读取${failed.join('、')}，请刷新核对当前状态。`
          : upload.noteId === selectedNoteId
            ? success
            : `${success} 服务器返回的笔记标识与当前页面不同，请重新打开核对。`,
      }
    } catch (failure) {
      if (isAbortError(failure) || !sessionIsActive()) {
        clearMaterialOperation(operationId)
        return {
          status: 'failed',
          message: '账号或服务器已切换，本次确认云端已停止；未确认是否生效，请在新会话中重新读取。',
        }
      }
      const detail = selectionFailureText(failure)
      if (failure instanceof ApiError && failure.status === 409) {
        clearMaterialOperation(operationId)
        const failed = await refreshVersionState()
        assertSessionActive()
        if (failed.length > 0) {
          return {
            status: 'stale',
            message: `服务器拒绝确认云端（${detail}）；两份内容和当前阅读位置已保留，但未能重新读取${failed.join('、')}。请用“重新读取并核对”后重试。`,
          }
        }
        return {
          status: 'stale',
          message: `服务器拒绝确认云端（${detail}）；当前版本或候选已变化，两份内容都保留。已重新读取，请核对后再次确认。`,
        }
      }
      const failed = await refreshVersionState()
      assertSessionActive()
      return {
        status: 'failed',
        message: failed.length > 0
          ? `${detail}。未确认确认云端是否成功，请刷新核对后再选择；未能重新读取${failed.join('、')}，已保留两份内容。`
          : `${detail}。未确认确认云端是否成功，请刷新核对后再选择；已重新读取当前内容和冲突候选。`,
      }
    } finally {
      promoteInFlightRef.current = false
      setPromoteInFlight(false)
      setResolvingVersionId('')
    }
  }

  function openCurrentVersion() {
    if (!selectedVersionId) return
    if (blockNavigationWhilePromoting()) return
    if (!confirmDiscardEditor('继续回到服务器当前版本。')) return
    updateEditorDirty(false)
    setSeed(null)
    const next = directoryParams()
    next.set('note', selectedNoteId)
    changeInternalNavigation(() => setParams(next))
  }

  function cancelConflictSelection() {
    if (promoteInFlightRef.current) {
      setMessage('正在提交“采用这份内容”，请等待服务器确认；完成前不能取消。')
      return
    }
    setError('')
    setMessage(canViewVersions
      ? '已收起冲突选择，未提交版本变更；冲突候选仍保留在版本历史中，可稍后处理。'
      : '已收起冲突选择，未提交任何更改；另一份内容仍保留在服务器。')
    if (canViewVersions && selectedVersionId) {
      const next = directoryParams()
      next.set('note', selectedNoteId)
      changeInternalNavigation(() => setParams(next))
    }
  }

  function reloadServerVersion() {
    if (!serverVersionMoved) return
    if (!confirmDiscardEditor('载入服务器当前版本会删除本页尚未保存到服务器的本机草稿。')) return
    const scope: NoteDraftScope = { ownerId, serverBinding, noteId: selectedNoteId }
    const existing = loadNoteDraft(scope)
    if (existing.status === 'corrupt') {
      setError(`本机草稿损坏，未自动删除。请先在编辑器中下载或备份恢复副本：${existing.error.message}`)
      return
    }
    if (existing.status === 'ok') {
      const cleared = clearNoteDraft(scope, existing.draft.localRevision)
      if (!cleared.ok) {
        setError(`无法清理本机草稿：${cleared.error.message}`)
        return
      }
    }
    markNoteDraftDiscarded(scope)
    clearSaveFailure(selectedNoteId)
    updateEditorDirty(false)
    setSeed(null)
    setError('')
    setMessage('已删除这份本机草稿并切回服务器当前版本。')
    setLocalDraftLibraryVersion((current) => current + 1)
  }

  function openLocalDraft(draft: StoredNoteDraft) {
    if (blockNavigationWhilePromoting()) return
    if (!confirmDiscardEditor('继续将打开当前浏览器中的未提交草稿。')) return
    updateEditorDirty(false)
    setError('')
    setMessage('')
    const draftFolderId = draft.folderId ?? null
    if (draft.baseVersionId) {
      setSeed(null)
      setMessage('正在打开本机草稿对应的服务器版本；未提交内容仍只在本机，直到保存成功。')
      const next = directoryParams(draftFolderId ?? '')
      next.delete('tag')
      next.set('note', draft.binding.noteId)
      changeInternalNavigation(() => setParams(next))
      return
    }
    const restored = restoreStoredBlocks(draft, [])
    setSeed({
      noteId: draft.binding.noteId,
      title: draft.title,
      body: '',
      blocks: restored.blocks,
      folderId: draftFolderId,
      legacyNotice: '已从当前浏览器恢复未提交草稿。内容尚未保存到服务器。',
    })
    if (restored.missingBlockCount > 0) {
      setMessage(`本机草稿有 ${restored.missingBlockCount} 个原版本附件无法还原；请核对后再保存。`)
    }
    setLocalDraftLibraryVersion((current) => current + 1)
    const next = directoryParams(draftFolderId ?? '')
    next.delete('tag')
    changeInternalNavigation(() => setParams(next, { replace: true }))
  }

  function setSidebarWidth(width: number) {
    if (layoutWidth <= 0) return
    const bounded = Math.min(workspaceSidebarMaxWidth(layoutWidth), Math.max(240, width))
    setLayoutPreference((current) => ({ ...current, ratio: bounded / layoutWidth }))
  }

  function beginSidebarResize(event: ReactPointerEvent<HTMLDivElement>) {
    const handle = event.currentTarget.getBoundingClientRect()
    const center = handle.left + handle.width / 2
    if (event.pointerType === 'mouse' && Math.abs(event.clientX - center) > 6) return
    layoutDragRef.current = {
      pointerId: event.pointerId,
      startX: event.clientX,
      startRatio: layoutPreference.ratio,
      startWidth: sidebarWidth,
    }
    if (typeof event.currentTarget.setPointerCapture === 'function') {
      event.currentTarget.setPointerCapture(event.pointerId)
    }
    event.preventDefault()
  }

  function moveSidebarResize(event: ReactPointerEvent<HTMLDivElement>) {
    const drag = layoutDragRef.current
    if (!drag || drag.pointerId !== event.pointerId) return
    setSidebarWidth(drag.startWidth + event.clientX - drag.startX)
  }

  function finishSidebarResize(event: ReactPointerEvent<HTMLDivElement>, restore = false) {
    const drag = layoutDragRef.current
    if (!drag || drag.pointerId !== event.pointerId) return
    layoutDragRef.current = null
    if (restore) setLayoutPreference((current) => ({ ...current, ratio: drag.startRatio }))
  }

  function handleSidebarResizeKeyDown(event: ReactKeyboardEvent<HTMLDivElement>) {
    if (event.key === 'Escape' && layoutDragRef.current) {
      const drag = layoutDragRef.current
      layoutDragRef.current = null
      setLayoutPreference((current) => ({ ...current, ratio: drag.startRatio }))
      event.preventDefault()
      return
    }
    const step = event.shiftKey ? 40 : 16
    if (event.key === 'ArrowLeft') {
      event.preventDefault()
      setSidebarWidth(sidebarWidth - step)
    } else if (event.key === 'ArrowRight') {
      event.preventDefault()
      setSidebarWidth(sidebarWidth + step)
    } else if (event.key === 'Home') {
      event.preventDefault()
      setLayoutPreference((current) => ({ ...current, ratio: 0.28 }))
    } else if (event.key === 'End') {
      event.preventDefault()
      setSidebarWidth(sidebarMaxWidth)
    }
  }

  function returnToLibraryPane() {
    if (!confirmDiscardEditor('返回笔记列表；未保存内容会保留为本机草稿。')) return
    updateEditorDirty(false)
    setSeed(null)
    const next = directoryParams()
    next.delete('note')
    next.delete('version')
    changeInternalNavigation(() => setParams(next))
  }

  return <div className="space-y-4">
    <PageHeader
      title="笔记库"
      subtitle="写下、找回并继续处理你的笔记"
      actions={<>
        <Button size="sm" variant="ghost" onClick={() => setOrganizationDialog({ kind: 'tags' })}>
          <Tag className="size-4" aria-hidden />按标签浏览
        </Button>
        <Button size="sm" variant={showingFavorites ? 'secondary' : 'ghost'} aria-pressed={showingFavorites}
          onClick={openFavorites}>
          <Bookmark className="size-4" aria-hidden />{showingFavorites ? favoriteReturnLabel() : '收藏'}
        </Button>
        <Button size="sm" variant="primary" onClick={() => beginNew()}><FilePlus2 className="size-4" aria-hidden />新建笔记</Button>
        <input ref={packageInputRef} className="hidden" type="file" accept=".zip,application/zip" aria-label="选择 Android 笔记包"
          onChange={(event) => { void importPackage(event.currentTarget.files?.[0]); event.currentTarget.value = '' }} />
      </>}
    />

    {message && <InlineAlert tone="ok">{message}</InlineAlert>}
    {error && <InlineAlert tone="crit" title="操作未完成">{error}</InlineAlert>}
    <p className="text-xs leading-5 text-text-3">
      {canViewVersions
        ? '已保存版本与冲突候选都会保留。含录音的当前版本可在保留原件的前提下续写；历史版本仅供阅读。'
        : '笔记会保存到服务器。发生真实冲突时，可先比较服务器当前内容与另一份已保存内容，再决定采用哪一份。'}
    </p>

    {noteSearchTarget && selectedNoteId && (
      <div className="flex flex-wrap items-center gap-2 rounded-card border border-info-border bg-info-soft px-3 py-2 text-xs text-text-2" role="status">
        <Search className="size-4 shrink-0 text-primary" aria-hidden />
        <span className="min-w-0 flex-1">
          来自全文搜索，命中“{noteSearchFieldLabel(noteSearchTarget.field)}”
          {noteSearchTarget.index !== null
            ? ` · ${noteSearchIndexLabel(noteSearchTarget.field, noteSearchTarget.index)}`
            : ''}。
          {searchTargetStatus === 'missing'
              ? ' 当前内容未找到该关键词，命中位置可能已过期；请按关键词核对。'
              : searchTargetStatus === 'elsewhere'
                ? ' 当前编辑页不展示该内容，已保留命中的准确入口提示。'
              : searchTargetStatus === 'unavailable'
                ? ' 当前版本的目标来源暂时无法读取或无法唯一核对，未执行定位；这不是“没有匹配”。'
              : searchTargetStatus === 'found'
                ? ' 已在当前页面试定位并把焦点带到命中位置。'
                : ' 正在核对命中位置…'}
          {(noteSearchTarget.sourcePending || noteSearchTarget.sourceConflict) && (
            <span className="mt-1 block text-warn">
              {noteSearchTarget.sourcePending
                ? '该命中来自待确认版本，尚未成为当前正文；请先在冲突处理中核对或采用，确认后返回搜索会重新查询并按最终内容重判。'
                : '这篇笔记还有待确认冲突；返回搜索前请先在冲突处理中核对最终正文。'}
              <button
                type="button"
                data-search-open-conflict
                className="ml-1 font-medium text-primary underline-offset-2 hover:underline"
                onClick={() => {
                  const panel = document.getElementById('note-conflict-panel')
                  panel?.scrollIntoView?.({ block: 'center', behavior: 'smooth' })
                  panel?.focus?.({ preventScroll: true })
                }}
              >
                查看冲突处理
              </button>
            </span>
          )}
        </span>
        <Link className="font-medium text-primary hover:underline" to={returnSearchHref}>
          返回搜索结果
        </Link>
      </div>
    )}

    <div
      ref={workspaceLayoutRef}
      data-native-notes-workspace
      className="relative grid min-w-0 grid-cols-1 gap-0"
      style={{
        gridTemplateColumns: singleColumn || layoutPreference.collapsed
          ? 'minmax(0, 1fr)'
          : `${sidebarWidth}px minmax(360px, 1fr)`,
      }}
    >
      <div className="min-w-0" style={{ display: listPaneVisible ? undefined : 'none' }}>
        <Card className="overflow-hidden">
          <div className="border-b border-divider p-4">
            <nav className="flex flex-wrap items-center gap-1 text-xs text-text-3" aria-label="目录位置">
              <button type="button" className="inline-flex items-center gap-1 rounded-ctl px-1.5 py-1 hover:bg-surface-2 hover:text-text-1"
                onClick={() => navigateDirectory('')}>
                <Home className="size-3.5" aria-hidden />笔记库
              </button>
              {directoryPath.map((segment) => <span key={segment.folderId} className="inline-flex items-center gap-1">
                <ChevronRight className="size-3.5 text-text-4" aria-hidden />
                <button type="button" className="rounded-ctl px-1.5 py-1 hover:bg-surface-2 hover:text-text-1"
                  onClick={() => navigateDirectory(segment.folderId, includeDescendants)}>
                  {segment.name}
                </button>
              </span>)}
            </nav>
            <div className="mt-2 flex items-start justify-between gap-2">
              <div className="min-w-0">
                <h2 className="truncate text-sm font-semibold text-text-1">
                {showingFavorites ? '收藏' : currentTagId ? '标签：' + (currentTag?.name ?? '当前标签') :
                    currentFolderId ? currentFolder?.name ?? '当前文件夹' : '根目录'}
                </h2>
                <p className="mt-1 text-xs text-text-3">
                  {showingFavorites ? '跨文件夹显示收藏笔记，并保留每篇实际路径' : currentTagId ? '跨文件夹显示正常笔记，并保留每篇实际路径' : currentFolderId
                    ? includeDescendants ? '包含各级子文件夹笔记' : '仅显示本层笔记'
                    : '仅显示顶层文件夹与直属笔记'}
                  {sources.data?.pages[0] ? ` · 共 ${sources.data.pages[0].total} 篇` : ''}
                </p>
                <p className="mt-0.5 text-[11px] text-text-4">
                  {order === 'created' ? '按笔记创建时间排列' : '按最后修改时间排列'}
                </p>
                <p className="mt-0.5 text-[11px] text-text-4">长按或右键目录或笔记可管理</p>
              </div>
              <div className="flex shrink-0 items-center gap-1">
                {!singleColumn && <Button size="sm" variant="ghost" aria-label="收起笔记列表"
                  onClick={() => setLayoutPreference((current) => ({ ...current, collapsed: true }))}>
                  收起列表
                </Button>}
                {!currentTagId && <Button ref={directoryToolbarFallbackRef} size="sm" variant="ghost" aria-label="新建文件夹"
                  onClick={(event) => openCreateFolderDialog(event.currentTarget)}>
                  <FolderPlus className="size-4" aria-hidden />新建文件夹
                </Button>}
                <Button size="sm" variant="ghost" aria-label="刷新笔记库" loading={sources.isFetching}
                  onClick={() => void sources.refetch()}><RefreshCw className="size-4" aria-hidden /></Button>
                <DropdownMenu.Root>
                  <DropdownMenu.Trigger asChild>
                    <Button size="sm" variant="ghost" aria-label="更多">
                      <MoreHorizontal className="size-4" aria-hidden />更多
                    </Button>
                  </DropdownMenu.Trigger>
                  <DropdownMenu.Portal>
                    <DropdownMenu.Content sideOffset={4} align="end"
                      className="z-50 min-w-40 rounded-ctl border border-border bg-bg p-1 shadow-overlay">
                      <DropdownMenu.Item
                        onSelect={() => setUploadRecordsTarget({ noteId: null, noteTitle: '' })}
                        className="flex cursor-default items-center gap-2 rounded-ctl px-2 py-1.5 text-[13px] text-text-1 outline-none data-[highlighted]:bg-surface"
                      >
                        <Upload className="size-3.5" aria-hidden />上传记录
                      </DropdownMenu.Item>
                      <DropdownMenu.Item
                        disabled={offline}
                        onSelect={startBulkMode}
                        className="flex cursor-default items-center gap-2 rounded-ctl px-2 py-1.5 text-[13px] text-text-1 outline-none data-[highlighted]:bg-surface data-[disabled]:opacity-50"
                      >
                        批量选择
                      </DropdownMenu.Item>
                      {bulkOperation && <DropdownMenu.Item
                        onSelect={openStoredBulkOperation}
                        className="flex cursor-default items-center gap-2 rounded-ctl px-2 py-1.5 text-[13px] text-text-1 outline-none data-[highlighted]:bg-surface"
                      >
                        查看批量结果
                      </DropdownMenu.Item>}
                    </DropdownMenu.Content>
                  </DropdownMenu.Portal>
                </DropdownMenu.Root>
              </div>
            </div>
            <div className="mt-2 flex flex-wrap items-center gap-2">
              <Segmented
                value={order}
                onValueChange={(value) => {
                  const nextOrder = value as NoteLibraryOrder
                  if (showingFavorites) setFavoritesOrder(nextOrder)
                  else if (currentTagId) setTagOrder(nextOrder)
                  else setDirectoryOrder(nextOrder)
                }}
                label="笔记排序"
                size="sm"
                options={[
                  { value: 'modified', label: '最近编辑' },
                  { value: 'created', label: '最近创建' },
                ]}
              />
              <span className="text-[11px] text-text-4">
                {order === 'created' ? '最近创建在前' : '最近编辑在前'}
              </span>
              {!singleColumn && <Button size="sm" variant="ghost"
                onClick={() => setLayoutPreference((current) => ({ ...current, ratio: 0.28 }))}>
                默认栏宽
              </Button>}
            </div>
            {bulkMode && <div className="mt-2 flex flex-wrap items-center gap-2 rounded-ctl border border-border bg-surface p-2" aria-label="批量选择操作">
              <span className="mr-auto text-xs font-medium text-text-2">已选 {bulkSelection.length} 项</span>
              <Button size="sm" variant="secondary" disabled={offline || bulkSelectionBusy}
                loading={bulkSelectionBusy} onClick={() => void selectCurrentBulkScope()}>
                全选当前完整范围
              </Button>
              {search.trim() && <Button size="sm" variant="secondary" disabled={offline || bulkSelectionBusy}
                loading={bulkSelectionBusy} onClick={() => void selectCurrentBulkScope(true)}>
                全选服务器搜索结果
              </Button>}
              <Button size="sm" variant="secondary" disabled={offline || bulkSelectionBusy || bulkSelection.length === 0}
                onClick={() => openBulkOperation('move')}>移动</Button>
              <Button size="sm" variant="secondary" disabled={offline || bulkSelectionBusy || bulkSelection.length === 0}
                onClick={() => openBulkOperation('recycle')}>回收</Button>
              <Button size="sm" variant="ghost" disabled={offline || bulkSelectionBusy || bulkSelection.length === 0}
                onClick={() => setBulkSelection([])}>清空</Button>
              <Button size="sm" variant="ghost" onClick={cancelBulkSelection}>取消多选</Button>
            </div>}
            {bulkOperation && <div className="mt-2 flex flex-wrap items-center gap-2 text-xs text-text-3" role="status">
              <span>上次批量操作及尝试回执已保留。</span>
              <Button size="sm" variant="ghost" onClick={openStoredBulkOperation}>查看结果或继续核实</Button>
            </div>}
            {currentTagId && !showingFavorites && <div className="mt-2">
              <Button size="sm" variant="ghost" onClick={returnToDirectory}>返回原目录</Button>
            </div>}
            {showingFavorites && <div className="mt-2">
              <Button size="sm" variant="ghost" onClick={returnFromFavorites}>
                {favoriteReturnLabel()}
              </Button>
            </div>}
            {currentFolderId && !currentTagId && !showingFavorites && <div className="mt-2 flex flex-wrap items-center gap-2">
              <Button size="sm" variant="ghost" onClick={() => navigateDirectory('')}>返回根目录</Button>
              <label className="flex items-center gap-1.5 text-xs text-text-2">
                <input type="checkbox" checked={includeDescendants} onChange={toggleDescendants}
                  aria-label="包含子文件夹笔记" />
                包含子文件夹笔记
              </label>
            </div>}
            <form className="mt-3 space-y-2" onSubmit={(event) => {
              event.preventDefault()
              navigate(fullTextHref)
            }}>
              <Input aria-label="筛选已加载笔记标题" placeholder="筛选已加载标题…" value={search} onChange={(event) => setSearch(event.target.value)} />
              <div className="flex flex-wrap items-center gap-2">
                <p className="min-w-0 flex-1 text-[11px] leading-4 text-text-4">标题筛选只查已加载列表；全文搜索会检索服务器上的标题、正文、转写、总结、概览和标签。</p>
                <Button size="sm" variant="secondary" type="submit"><Search className="size-4" aria-hidden />全文搜索</Button>
              </div>
            </form>
          </div>
          <div data-note-list-scroller className="max-h-[min(72vh,52rem)] overflow-y-auto p-2">
            {sources.data === undefined && sources.isError
              ? <div className="p-3">
                <InlineAlert tone="crit" title="笔记库读取失败">
                  <p>{errorMessage(sources.error)}</p>
                  <FailureDetails error={sources.error} />
                  <Button className="mt-2" size="sm" onClick={() => void sources.refetch()}>重试读取</Button>
                </InlineAlert>
              </div>
              : sources.data === undefined
                ? <div role="status" className="space-y-2 p-2" aria-label="正在读取笔记库">
                  {Array.from({ length: 3 }, (_, index) => <Skeleton key={index} className="h-20" />)}
                  <p className="pt-1 text-center text-xs text-text-3">正在读取笔记库…</p>
                </div>
                : <div className="space-y-2">
                  {directoryFolders.map((folder) => <FolderRow
                    key={folder.folderId}
                    folder={folder}
                    bulkMode={bulkMode}
                    bulkSelected={bulkSelectedKeys.has('folder:' + folder.folderId) ||
                      folderPathSegments(allFolders, folder.parentFolderId ?? null)
                        .some((segment) => selectedBulkFolders.has(segment.folderId))}
                    bulkDisabled={offline || bulkSelectionBusy ||
                      folderPathSegments(allFolders, folder.parentFolderId ?? null)
                        .some((segment) => selectedBulkFolders.has(segment.folderId))}
                    onToggleBulk={() => void toggleBulkFolder(folder)}
                    onEnter={() => navigateDirectory(folder.folderId, true)}
                    onManage={(x, y, trigger) => setObjectMenu({ kind: 'folder', folder, x, y, trigger })}
                  />)}
                  {!filtered.length && !directoryFolders.length
                    ? <EmptyState
                      title={search ? '没有匹配标题' : currentTagId ? '这个标签下没有笔记' : currentFolderId ? '这个文件夹还没有笔记' : '还没有原生笔记'}
                      description={search
                        ? '清空搜索可查看全部笔记。当前列表已经成功读取。'
                        : currentTagId
                          ? '仅显示当前账号中正常笔记的跨目录结果。'
                        : currentFolderId
                          ? '可以在此新建笔记，保存后会实际归入当前文件夹。'
                          : '从“新建笔记”开始；无目录上下文的新笔记会落到根目录。'}
                      action={<Button size="sm" onClick={() => beginNew()}>新建笔记</Button>}
                    />
                    : filtered.map((item) => {
                      const pending = draftNoteIds.has(item.noteId) ||
                        (editorDirty && item.noteId === activeEditorNoteId)
                      return <NoteLibraryCard
                        key={item.noteId}
                        item={item}
                        bulkMode={bulkMode}
                        bulkSelected={bulkSelectedKeys.has('note:' + item.noteId) ||
                          item.folderPath.some((segment) => selectedBulkFolders.has(segment.folderId))}
                        bulkDisabled={offline || bulkSelectionBusy ||
                          item.folderPath.some((segment) => selectedBulkFolders.has(segment.folderId))}
                        onToggleBulk={() => toggleBulkNote(item)}
                        canViewVersions={canViewVersions}
                        selected={selectedSource?.noteId === item.noteId}
                        expanded={expandedStatus.includes(item.noteId)}
                        offline={offline}
                        pending={pending}
                        saveFailure={pending ? saveFailures[item.noteId] : undefined}
                        onOpen={() => openVersion(item)}
                        onOpenUploads={() => setUploadRecordsTarget({ noteId: item.noteId, noteTitle: item.title })}
                        onManage={(x, y, trigger) => setObjectMenu({ kind: 'note', note: item, x, y, trigger })}
                        onEditTags={() => openNoteTagsDialog(item)}
                        onBrowseTag={browseTag}
                        onToggleStatus={() => setExpandedStatus((current) =>
                          current.includes(item.noteId)
                            ? current.filter((id) => id !== item.noteId)
                            : [...current, item.noteId])}
                      />
                    })}
                  {!filtered.length && directoryFolders.length > 0 && search &&
                    <p className="px-2 py-1 text-xs text-text-3">当前文件夹没有匹配标题的笔记；清空搜索可返回完整目录。</p>}
                </div>}
          </div>
          {sources.data !== undefined && listSnapshotError && (
            <div className="border-t border-divider p-3">
              <InlineAlert tone="crit" title="列表已变化，旧游标不能继续">
                已保留已读笔记与浏览位置。服务器返回
                {listSnapshotError.status ? ` HTTP ${listSnapshotError.status}` : ''}
                {listSnapshotError.code >= 0 ? ` / ${listSnapshotError.code}` : ''}
                ：{listSnapshotError.message}
                {listSnapshotError.correlationId
                  ? <span className="ml-1">关联编号 <span className="mono break-all">{listSnapshotError.correlationId}</span></span>
                  : ''}
                <p className="mt-1 text-xs">重新加载会从第一页取得新的续读游标；当前已读行不会用来拼旧游标。</p>
                <Button
                  className="mt-2"
                  size="sm"
                  variant="secondary"
                  loading={reloadingList}
                  disabled={reloadingList}
                  onClick={() => void reloadNotesFromFirstPage()}
                >
                  重新加载列表
                </Button>
              </InlineAlert>
            </div>
          )}
          {sources.data !== undefined && sources.error != null && !listSnapshotError && (
            <div className="border-t border-divider p-3">
              <InlineAlert tone="crit" title="笔记库更新失败">
                已保留当前列表与浏览位置。<span className="ml-1">{errorMessage(sources.error)}</span>
                <FailureDetails error={sources.error} />
                <Button
                  className="mt-2"
                  size="sm"
                  loading={sources.isFetchingNextPage || (sources.isFetching && !sources.isFetchNextPageError)}
                  onClick={() => void (sources.isFetchNextPageError ? sources.fetchNextPage() : sources.refetch())}
                >
                  重试更新
                </Button>
              </InlineAlert>
            </div>
          )}
          {sources.data !== undefined && sources.error == null && sources.hasNextPage && (
            <div className="border-t border-divider p-3"><Button size="sm" className="w-full" loading={sources.isFetchingNextPage} onClick={() => void sources.fetchNextPage()}>加载更多笔记</Button></div>
          )}
        </Card>

        {localDrafts.length > 0 && <Card className="mt-3 p-4">
          <div>
            <h2 className="text-sm font-semibold text-text-1">本机未提交草稿</h2>
            <p className="mt-1 text-xs leading-5 text-text-3">按当前账号和服务器隔离保存在此浏览器，尚未保存到服务器。</p>
          </div>
          <div className="mt-3 space-y-2">
            {localDrafts.map(({ draft }) => <div key={draft.binding.noteId}
              data-draft-note-id={draft.binding.noteId}
              data-draft-title={draft.title}
              className="flex items-center gap-2 rounded-ctl border border-border bg-bg p-3">
              <div className="min-w-0 flex-1">
                <p className="truncate text-sm font-medium text-text-1">{draft.title.trim() || '未命名笔记'}</p>
                <p className="mt-0.5 text-[11px] text-text-4">本机草稿 · {formatTime(draft.updatedAt)}</p>
              </div>
              <Button size="sm" variant="secondary" onClick={() => openLocalDraft(draft)}>继续编辑</Button>
            </div>)}
          </div>
        </Card>}

        <details className="rounded-card border border-border bg-bg px-4 py-3 shadow-card">
          <summary className="cursor-pointer text-sm font-medium text-text-2">更多：旧记录与导入{legacyCount > 0 ? ` · ${legacyCount} 条旧记录` : ''}</summary>
          <div className="mt-4 space-y-4">
            <section className="space-y-3" aria-labelledby="legacy-notes-title">
              <div>
                <h2 id="legacy-notes-title" className="text-sm font-semibold text-text-1">旧快速记录</h2>
                <p className="mt-1 text-xs leading-5 text-text-3">仍由快速记录服务单独管理；这里只能主动复制成新笔记，不会自动迁移或删除原记录。</p>
              </div>
            <InlineAlert tone="warn" title="旧 HTML 不是原生 Markdown">{LEGACY_QUICK_NOTE_NOTICE}</InlineAlert>
            {quickNotes.isPending ? <Skeleton className="h-20" />
              : quickNotes.isError ? <InlineAlert tone="crit">{errorText(quickNotes.error)}</InlineAlert>
                : !quickNotes.data?.items.length ? <p className="text-xs text-text-3">没有旧闪念记录。</p>
                  : <div className="space-y-2">{quickNotes.data.items.slice(0, 5).map((item) => <div key={item.id} className="rounded-ctl border border-border p-3">
                    <p className="line-clamp-3 whitespace-pre-wrap text-xs leading-5 text-text-2">{item.contentPreview || '（无文本内容）'}</p>
                    <div className="mt-2 flex flex-wrap items-center gap-2">
                      <span className="text-[11px] text-text-4">{formatTime(item.createdAt)}</span>
                      <Button className="ml-auto" size="sm" variant="ghost" onClick={() => navigate('/quick-notes')}>打开旧记录</Button>
                      <Button size="sm" loading={legacyBusy === item.id} onClick={() => void beginLegacyCopy(item)}>纯文本副本</Button>
                    </div>
                  </div>)}</div>}
            <Button size="sm" variant="secondary" onClick={() => navigate('/quick-notes')}>打开旧快速记录</Button>
            </section>
            <section className="space-y-3 border-t border-divider pt-4" aria-labelledby="note-import-title">
              <h2 id="note-import-title" className="text-sm font-semibold text-text-1">从 Android 导入</h2>
              <p className="text-xs leading-5 text-text-3">云端笔记会直接显示在笔记列表中，无需导入。此处用于 Android 文件交换或备份恢复；导入内容进入编辑器后会作为本机草稿保留，联网保存时同步到当前服务器。</p>
              <Button size="sm" variant="secondary" loading={packageBusy} disabled={packageBusy} onClick={() => packageInputRef.current?.click()}>
                <Upload className="size-4" aria-hidden />选择笔记包
              </Button>
            </section>
          </div>
        </details>
      </div>

      {!singleColumn && !layoutPreference.collapsed && layoutWidth > 0 && <div
        role="separator"
        aria-label="调整笔记列表宽度"
        aria-orientation="vertical"
        aria-valuemin={Math.ceil(240 / layoutWidth * 100)}
        aria-valuemax={Math.floor(sidebarMaxWidth / layoutWidth * 100)}
        aria-valuenow={Math.round(sidebarWidth / layoutWidth * 100)}
        aria-valuetext={`${Math.round(sidebarWidth)} 像素`}
        tabIndex={0}
        className="absolute inset-y-0 z-20 w-11 -translate-x-1/2 cursor-col-resize touch-none rounded-sm bg-transparent outline-none focus-visible:ring-2 focus-visible:ring-primary/70"
        style={{ left: sidebarWidth }}
        onPointerDown={beginSidebarResize}
        onPointerMove={moveSidebarResize}
        onPointerUp={(event) => finishSidebarResize(event)}
        onPointerCancel={(event) => finishSidebarResize(event, true)}
        onKeyDown={handleSidebarResizeKeyDown}
      />}
      <div
        className="min-w-0"
        style={{
          display: singleColumn && listPaneVisible ? 'none' : undefined,
          gridColumn: !singleColumn && layoutPreference.collapsed ? '1 / -1' : undefined,
        }}
      >
        {!singleColumn && layoutPreference.collapsed && <Button size="sm" variant="ghost" className="mb-3"
          onClick={() => setLayoutPreference((current) => ({ ...current, collapsed: false }))}>
          显示笔记列表
        </Button>}
        {singleColumn && !listPaneVisible && <Button size="sm" variant="ghost" className="mb-3"
          onClick={returnToLibraryPane}>
          返回笔记列表
        </Button>}
        {selectedSource && !selectedVersionId && <section className="mb-3 flex flex-wrap items-center gap-2 rounded-card border border-border bg-bg p-3" aria-label="笔记处理操作">
          <span className="mr-auto text-xs font-medium text-text-2">按需处理</span>
          {recordingCount(selectedCurrent.data?.inputJson) > 0
            ? <Button size="sm" variant="secondary" disabled={editorDirty} onClick={() => openProcessing('transcribe')}>
              <Mic className="size-4" aria-hidden />转写录音
            </Button>
            : <Button size="sm" variant="secondary" disabled={editorDirty} onClick={() => openProcessing('organize')}>
              <Sparkles className="size-4" aria-hidden />整理笔记
            </Button>}
          <Button size="sm" variant="secondary" disabled={editorDirty} onClick={openOverview}>
            <Sparkles className="size-4" aria-hidden />查看总结与概览
          </Button>
          {editorDirty && <p className="w-full text-xs text-text-3">请先保存当前编辑，再开始处理；未保存内容不会发送。</p>}
        </section>}
        {selectedNoteId && <div ref={versionPanelRef} className="min-w-0">
          <NoteVersionPanel
            key={selectedNoteId}
            mode={canViewVersions ? 'admin' : 'conflict'}
            noteId={selectedNoteId}
            versions={selectedNoteVersions}
            versionsLoading={selectedVersions.isPending}
            versionsError={selectedVersions.error}
            refreshIssue={refreshIssue}
            current={selectedCurrent.data}
            currentLoading={selectedCurrent.isPending}
            currentError={selectedCurrent.error}
            selectedVersionId={selectedVersionId}
            conflictMaterials={conflictMaterials}
            promoteInFlight={promoteInFlight}
            promotingVersionId={promotingVersionId}
            resolvingVersionId={resolvingVersionId}
            onOpenVersion={openVersionId}
            onOpenCurrent={openCurrentVersion}
            onRefresh={() => {
              if (blockNavigationWhilePromoting()) return
              void refreshVersionState()
            }}
            onCancelConflict={cancelConflictSelection}
            onPromote={promoteVersion}
            onResolveConflict={resolveConflictVersion}
            searchTargetPending={pendingSearchTarget}
          />
        </div>}
        {serverVersionMoved && <InlineAlert className="mb-3" tone="warn" title="服务器当前版本已更新">
          <p>当前页面仍保留你的未提交草稿和材料节点，没有自动替换。保存会基于本次载入的版本提交；也可以明确丢弃本机草稿后载入服务器最新版本。</p>
          <Button className="mt-2" size="sm" variant="secondary" onClick={reloadServerVersion}>
            载入服务器最新版本
          </Button>
        </InlineAlert>}
        <div ref={editorAnchorRef} className="min-w-0">
          {selectedNoteId && !seed && !selectedVersionId && selectedCurrent.isPending && !selectedCurrent.data
            ? <Card className="p-6"><Skeleton className="h-8 w-2/3" /><Skeleton className="mt-4 h-56" /><p className="mt-3 text-xs text-text-3">{canViewVersions ? '正在读取当前版本…' : '正在读取笔记…'}</p></Card>
            : selectedNoteId && !seed && !selectedVersionId && currentReadFailedBeforeLoad
              ? <Card className="space-y-3 p-5">
                <InlineAlert tone="crit" title={canViewVersions ? '当前版本读取失败' : '笔记读取失败'}>{errorText(selectedCurrent.error)}</InlineAlert>
                <Button size="sm" variant="secondary" loading={selectedCurrent.isFetching} onClick={() => void selectedCurrent.refetch()}>就地重试</Button>
              </Card>
              : <NoteEditorPane
                key={seed
                  ? `seed/${seed.noteId}`
                  : `note/${selectedNoteId}/${selectedVersionId || 'current'}`}
                ownerId={ownerId}
                serverBinding={serverBinding}
                api={requestApi}
                showVersionDetails={canViewVersions}
                versionId={seed ? undefined : editorVersionId || undefined}
                seed={seed ?? undefined}
                noteUpdatedAt={selectedLibraryNote?.lastModifiedAt ?? null}
                searchTarget={noteSearchTarget}
                surroundingLayoutReady={editorSurroundingLayoutReady}
                onSearchTargetStatus={setSearchTargetStatus}
                onDirtyChange={updateEditorDirty}
                onSaved={(upload, outcome, background) => void saved(upload, outcome, background)}
                onEnded={endedWithoutSave}
                onSaveFailed={recordSaveFailure}
                promoteInFlight={promoteInFlight}
                promotingVersionId={promotingVersionId}
                onPromoteVersion={promoteVersion}
                onEditHistoryChanged={async () => {
                  await refreshVersionState()
                }}
                onRecoverDraft={openLocalDraft}
                onLocalDraftChange={() => setLocalDraftLibraryVersion((current) => current + 1)}
              />}
          {!seed && !selectedVersionId && selectedSource?.isCurrent && liveCurrentVersionId &&
            currentRecordings.length > 0 && <RecordingMarkersPanel
              noteId={selectedNoteId}
              versionId={liveCurrentVersionId}
              recordings={currentRecordings}
              api={requestApi}
              serverBinding={serverBinding}
              editable={!selectedSource.hasConflict}
              online={!offline}
            />}
        </div>
      </div>
    </div>
    {objectMenu && <ObjectMenu
      menu={objectMenu}
      menuRef={objectMenuRef}
      onClose={closeObjectMenu}
      onSelect={selectObjectMenu}
      selectedForBulk={objectMenu.kind === 'folder'
        ? bulkSelectedKeys.has('folder:' + objectMenu.folder.folderId)
        : bulkSelectedKeys.has('note:' + objectMenu.note.noteId) ||
          objectMenu.note.folderPath.some((segment) => selectedBulkFolders.has(segment.folderId))}
      offline={offline || bulkSelectionBusy}
    />}
    <BulkOperationDialog
      open={bulkDialogOpen}
      action={bulkAction}
      selectedItems={bulkSelection.map((item) => ({ kind: item.kind, id: item.id }))}
      folders={allFolders}
      api={requestApi}
      online={!offline}
      storedOperation={bulkOperation}
      onStoredOperationChange={setBulkOperation}
      onClose={() => setBulkDialogOpen(false)}
      onReceipt={applyBulkReceipt}
    />
    {uploadRecordsTarget && <UploadRecordsDialog
      key={`${ownerId}/${serverBinding}/${uploadRecordsTarget.noteId ?? 'account'}`}
      target={uploadRecordsTarget}
      ownerId={ownerId}
      serverBinding={serverBinding}
      api={requestApi}
      onClose={() => setUploadRecordsTarget(null)}
    />}
    <Dialog open={directoryDialog !== null} onOpenChange={(open) => { if (!open) closeDirectoryDialog() }}>
      <DialogContent className="max-w-[460px]" onCloseAutoFocus={(event) => {
        if (!pendingDirectoryDialogFocusRef.current) return
        event.preventDefault()
        restoreDirectoryDialogFocus()
      }}>
        {directoryDialog?.kind === 'create' && <form className="flex min-h-0 flex-col" onSubmit={(event) => {
          event.preventDefault()
          void createFolder()
        }}>
          <DialogHeader
            title="新建文件夹"
            description={currentFolder ? `在“${currentFolder.name}”中新建` : '在根目录中新建顶层文件夹'}
          />
          <DialogBody className="space-y-3">
            <label className="block text-xs text-text-2">
              <span className="mb-1 block">文件夹名称</span>
              <Input aria-label="新建文件夹名称" autoFocus value={newFolderName}
                onChange={(event) => {
                  setNewFolderName(event.target.value)
                  setDialogError('')
                }} />
            </label>
            {dialogError && <InlineAlert tone="crit">{dialogError}</InlineAlert>}
          </DialogBody>
          <DialogFooter>
            <Button size="sm" variant="ghost" type="button" onClick={() => closeDirectoryDialog()}>取消</Button>
            <Button size="sm" type="submit" loading={folderBusy === 'create'}>创建文件夹</Button>
          </DialogFooter>
        </form>}
        {directoryDialog?.kind === 'rename' && <form className="flex min-h-0 flex-col" onSubmit={(event) => {
          event.preventDefault()
          void renameFolderInDialog()
        }}>
          <DialogHeader
            title="文件夹改名"
            description={`当前名称“${directoryDialog.folder.name}”`}
          />
          <DialogBody className="space-y-3">
            <label className="block text-xs text-text-2">
              <span className="mb-1 block">文件夹名称</span>
              <Input aria-label="文件夹名称" autoFocus value={folderNameDraft}
                onChange={(event) => {
                  setFolderNameDraft(event.target.value)
                  setDialogError('')
                }} />
            </label>
            {dialogError && <InlineAlert tone="crit">{dialogError}</InlineAlert>}
          </DialogBody>
          <DialogFooter>
            <Button size="sm" variant="ghost" type="button" onClick={() => closeDirectoryDialog()}>取消</Button>
            <Button size="sm" type="submit" loading={folderBusy === 'rename'}>保存名称</Button>
          </DialogFooter>
        </form>}
        {directoryDialog?.kind === 'move-folder' && <form className="flex min-h-0 flex-col" onSubmit={(event) => {
          event.preventDefault()
          void moveFolderInDialog()
        }}>
          <DialogHeader
            title="移动文件夹"
            description={`移动“${directoryDialog.folder.name}”及其全部子目录和笔记`}
          />
          <DialogBody className="space-y-3">
            <label className="block text-xs text-text-2">
              <span className="mb-1 block">移动到</span>
              <select className="h-9 w-full rounded-ctl border border-border bg-bg px-2 text-sm text-text-1"
                aria-label="移动文件夹到" value={folderMoveTarget}
                onChange={(event) => {
                  setFolderMoveTarget(event.target.value)
                  setDialogError('')
                }}>
                <option value="">选择目标文件夹</option>
                <option value="__root__">根目录</option>
                {moveFolderOptions.map((folder) => <option key={folder.folderId} value={folder.folderId}>
                  {folderPathLabel(allFolders, folder.folderId)}
                </option>)}
              </select>
            </label>
            <p className="text-[11px] leading-4 text-text-4">自身和后代不会出现在目标中。移动后每篇笔记的 noteId、版本和实际归属保持不变。</p>
            {dialogError && <InlineAlert tone="crit">{dialogError}</InlineAlert>}
          </DialogBody>
          <DialogFooter>
            <Button size="sm" variant="ghost" type="button" onClick={() => closeDirectoryDialog()}>取消</Button>
            <Button size="sm" type="submit" loading={folderBusy === 'move-folder'}
              disabled={!folderMoveTarget}>移动文件夹</Button>
          </DialogFooter>
        </form>}
        {directoryDialog?.kind === 'move-note' && <form className="flex min-h-0 flex-col" onSubmit={(event) => {
          event.preventDefault()
          void moveNoteInDialog()
        }}>
          <DialogHeader
            title="移动笔记"
            description={`为“${directoryDialog.note.title}”选择实际归档位置`}
          />
          <DialogBody className="space-y-3">
            <label className="block text-xs text-text-2">
              <span className="mb-1 block">移动到</span>
              <select className="h-9 w-full rounded-ctl border border-border bg-bg px-2 text-sm text-text-1"
                aria-label="移动笔记到" value={noteMoveTarget}
                onChange={(event) => {
                  setNoteMoveTarget(event.target.value)
                  setDialogError('')
                }}>
                <option value="__root__">根目录</option>
                {allFolders.map((folder) => <option key={folder.folderId} value={folder.folderId}>
                  {folderPathLabel(allFolders, folder.folderId)}
                </option>)}
              </select>
            </label>
            <p className="text-[11px] leading-4 text-text-4">移动只改变实际归档位置，noteId、版本和固定材料包保持不变。</p>
            {dialogError && <InlineAlert tone="crit">{dialogError}</InlineAlert>}
          </DialogBody>
          <DialogFooter>
            <Button size="sm" variant="ghost" type="button" onClick={() => closeDirectoryDialog()}>取消</Button>
            <Button size="sm" type="submit" loading={folderBusy === `move-note:${directoryDialog.note.noteId}`}>移动笔记</Button>
          </DialogFooter>
        </form>}
      </DialogContent>
    </Dialog>
    <Dialog open={organizationDialog !== null} onOpenChange={(open) => {
      if (!open) {
        setOrganizationDialog(null)
        setDialogError('')
        setMergeTagConfirmed(false)
        setMergeTagPreview(null)
      }
    }}>
      <DialogContent className="max-w-[520px]">
        {organizationDialog?.kind === 'tags' && <>
          <DialogHeader title="按标签浏览" description="选择标签可跨文件夹查看正常笔记，回收站内容单独保留。" />
          <DialogBody className="space-y-2">
            {tagIndex.isPending && <p className="text-sm text-text-3">正在读取账号标签…</p>}
            {tagIndex.isError && <InlineAlert tone="crit" title="标签读取失败">
              {errorText(tagIndex.error)}
            </InlineAlert>}
            {!tagIndex.isPending && !tagIndex.isError && !allTags.length &&
              <EmptyState title="还没有标签" description="可以从单篇笔记添加标签。" />}
            <div className="max-h-[55vh] space-y-1 overflow-y-auto">
              {allTags.map((tag) => <div key={tag.tagId}
                className="flex items-center gap-2 rounded-ctl border border-divider px-3 py-2">
                <button type="button" className="min-w-0 flex-1 text-left"
                  onClick={() => browseTag(tag.tagId)}>
                  <span className="block truncate text-sm font-medium text-text-1">{tag.name}</span>
                  <span className="text-[11px] text-text-4">
                    {tag.noteCount} 篇关联笔记，其中 {tag.recycledNoteCount} 篇在回收站
                  </span>
                </button>
                <Button size="sm" variant="ghost" onClick={() => openRenameTag(tag)}>改名</Button>
                <Button size="sm" variant="ghost" onClick={() => {
                  setDialogError('')
                  setOrganizationDialog({ kind: 'tag-delete', tag })
                }}>删除</Button>
              </div>)}
            </div>
          </DialogBody>
          <DialogFooter>
            <Button size="sm" variant="ghost" onClick={() => setOrganizationDialog(null)}>关闭</Button>
          </DialogFooter>
        </>}
        {organizationDialog?.kind === 'note-tags' && <form className="flex min-h-0 flex-col" onSubmit={(event) => {
          event.preventDefault()
          void saveNoteTags()
        }}>
          <DialogHeader title="编辑笔记标签" description={'为“' + organizationDialog.note.title + '”设置多个主题标签'} />
          <DialogBody className="space-y-3">
            <label className="block text-xs text-text-2">
              <span className="mb-1 block">标签名称，以逗号分隔；取消名称即可移除本篇关联</span>
              <Input autoFocus aria-label="笔记标签名称" value={tagNamesDraft}
                onChange={(event) => setTagNamesDraft(event.target.value)} />
            </label>
            {!!allTags.length && <div className="space-y-1">
              <p className="text-[11px] text-text-4">已有标签</p>
              <div className="flex flex-wrap gap-1.5">
                {allTags.map((tag) => <button key={tag.tagId} type="button"
                  className={'rounded-full border px-2 py-1 text-xs ' +
                    (tagNamesDraft.replaceAll('，', ',').split(',').some((name) => name.trim() === tag.name)
                      ? 'border-primary bg-primary/5 text-primary' : 'border-divider text-text-3')}
                  onClick={() => setTagNamesDraft((current) => {
                    const names = current.replaceAll('，', ',').split(',').map((name) => name.trim()).filter(Boolean)
                    const existing = names.findIndex((name) => name.toLocaleLowerCase() === tag.name.toLocaleLowerCase())
                    if (existing >= 0) names.splice(existing, 1)
                    else names.push(tag.name)
                    return names.join(', ')
                  })}>{tag.name}</button>)}
              </div>
            </div>}
            {dialogError && <InlineAlert tone="crit">{dialogError}</InlineAlert>}
          </DialogBody>
          <DialogFooter>
            <Button size="sm" variant="ghost" type="button" onClick={() => setOrganizationDialog(null)}>取消</Button>
            <Button size="sm" type="submit" loading={folderBusy === 'note-tags'}>保存标签</Button>
          </DialogFooter>
        </form>}
        {organizationDialog?.kind === 'folder-delete' && <>
          <DialogHeader title="删除文件夹及内容" description="子文件夹与其中笔记会一起送入回收站，笔记身份和材料会保留。" />
          <DialogBody className="space-y-3">
            {folderDeletePreview.isPending && <p className="text-sm text-text-3">正在核对目录影响范围…</p>}
            {folderDeletePreview.isError && <InlineAlert tone="crit" title="影响范围读取失败">
              {errorText(folderDeletePreview.error)}
            </InlineAlert>}
            {folderDeletePreview.data && <div className="rounded-ctl border border-divider bg-surface p-3 text-sm text-text-2">
              <p>将删除“{folderDeletePreview.data.name}”及其全部子目录。</p>
              <p className="mt-1">目录总数 {folderDeletePreview.data.folderCount}，笔记总数 {folderDeletePreview.data.noteCount}。</p>
            </div>}
            {dialogError && <InlineAlert tone="crit">{dialogError}</InlineAlert>}
          </DialogBody>
          <DialogFooter>
            <Button size="sm" variant="ghost" onClick={() => setOrganizationDialog(null)}>取消</Button>
            <Button size="sm" variant="danger" loading={folderBusy === 'delete-folder'}
              disabled={!folderDeletePreview.data || folderDeletePreview.isError}
              onClick={() => void deleteFolderFromDialog()}>送入回收站</Button>
          </DialogFooter>
        </>}
        {organizationDialog?.kind === 'tag-rename' && <form className="flex min-h-0 flex-col" onSubmit={(event) => {
          event.preventDefault()
          void renameTagFromDialog()
        }}>
          <DialogHeader title="统一改名标签" description={'更新账号中所有“' + organizationDialog.tag.name + '”关联笔记的显示名称'} />
          <DialogBody className="space-y-3">
            <Input autoFocus aria-label="新标签名称" value={tagNameDraft}
              onChange={(event) => {
                setTagNameDraft(event.target.value)
                setMergeTagConfirmed(false)
                setMergeTagPreview(null)
                setDialogError('')
              }} />
            {mergeTagConfirmed && mergeTagPreview && <div className="rounded-ctl border border-warn-border bg-warn-soft p-3 text-sm text-text-2">
              <p>确认将“{mergeTagPreview.sourceName}”合并到“{mergeTagPreview.targetName}”。</p>
              <p className="mt-1">源标签影响 {mergeTagPreview.sourceNoteCount} 篇笔记，其中回收站 {mergeTagPreview.sourceRecycledNoteCount} 篇。</p>
              <p className="mt-1">目标标签已有 {mergeTagPreview.targetNoteCount} 篇笔记，其中回收站 {mergeTagPreview.targetRecycledNoteCount} 篇；同一篇只保留一个关联。</p>
            </div>}
            {dialogError && <InlineAlert tone="warn">{dialogError}</InlineAlert>}
          </DialogBody>
          <DialogFooter>
            <Button size="sm" variant="ghost" type="button" onClick={() => setOrganizationDialog(null)}>取消</Button>
            <Button size="sm" type="submit" loading={folderBusy === 'rename-tag'}>
              {mergeTagConfirmed ? '确认合并并改名' : '保存名称'}
            </Button>
          </DialogFooter>
        </form>}
        {organizationDialog?.kind === 'tag-delete' && <>
          <DialogHeader title="删除标签" description="删除会移除所有笔记与该标签的关联，并把关联清单送入回收站。" />
          <DialogBody className="space-y-3">
            <p className="text-sm text-text-2">将删除“{organizationDialog.tag.name}”，影响 {organizationDialog.tag.noteCount} 篇关联笔记，其中回收站 {organizationDialog.tag.recycledNoteCount} 篇。正文、材料和其他标签会保留。</p>
            {dialogError && <InlineAlert tone="crit">{dialogError}</InlineAlert>}
          </DialogBody>
          <DialogFooter>
            <Button size="sm" variant="ghost" onClick={() => setOrganizationDialog(null)}>取消</Button>
            <Button size="sm" variant="danger" loading={folderBusy === 'delete-tag'}
              onClick={() => void deleteTagFromDialog()}>送入回收站</Button>
          </DialogFooter>
        </>}
      </DialogContent>
    </Dialog>
  </div>
}

function errorMessage(error: unknown) {
  return error instanceof Error ? error.message : '请求失败，请刷新核对'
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
  return errorMessage(error)
}

function FailureDetails({ error }: { error: unknown }) {
  if (!(error instanceof ApiError)) return null
  const envelope = [
    error.status > 0 ? `HTTP ${error.status}` : null,
    error.code >= 0 ? `错误码 ${error.code}` : null,
    error.correlationId ? `关联编号 ${error.correlationId}` : null,
  ].filter(Boolean).join(' · ')
  if (!envelope) return null
  return <details className="mt-2 text-xs text-text-3">
    <summary className="cursor-pointer font-medium text-text-2">查看错误详情</summary>
    <p className="mt-1 break-words">{envelope}
      {error.correlationId && <a
        className="ml-1 text-primary underline underline-offset-2"
        href={`/diagnostics/client?id=${encodeURIComponent(error.correlationId)}`}
      >查看诊断</a>}
    </p>
  </details>
}

function selectionFailureText(error: unknown) {
  if (!(error instanceof ApiError)) return errorText(error)
  const envelope = [
    error.status ? `HTTP ${error.status}` : '',
    error.code >= 0 ? `错误码 ${error.code}` : '',
    error.correlationId ? `关联编号 ${error.correlationId}` : '',
  ].filter(Boolean).join(' · ')
  return envelope ? `${error.message}（${envelope}）` : error.message
}

function refreshFailed(result: PromiseSettledResult<{ isError: boolean }>) {
  return result.status === 'rejected' || result.value.isError
}

function isAbortError(error: unknown) {
  return error instanceof Error && error.name === 'AbortError'
}

function sessionChangedError() {
  const error = new Error('笔记工作区会话已切换，已停止旧请求')
  error.name = 'AbortError'
  return error
}

function returnVersionStorageKey(ownerId: string, serverBinding: string) {
  return `pim:native-notes:return-version:${ownerId}:${serverBinding}`
}

function favoriteSourceStorageKey(ownerId: string, serverBinding: string) {
  return `pim:native-notes:favorites-return:${ownerId}:${serverBinding}`
}

function bulkWorkspaceStorageKey(ownerId: string, serverBinding: string) {
  return 'pim:native-notes:bulk-workspace:' + ownerId + ':' + serverBinding
}

const DEFAULT_NATIVE_NOTE_SEARCH_FIELDS = 'title,body,transcript,summary,overview,tags'

function readBulkWorkspaceState(key: string): {
  selection: BulkSelectionItem[]
  mode: boolean
  operation: StoredBulkOperation | null
} {
  try {
    const stored = sessionStorage.getItem(key)
    if (!stored) return { selection: [], mode: false, operation: null }
    const value = JSON.parse(stored) as { selection?: unknown; mode?: unknown; operation?: unknown }
    return {
      selection: normalizeBulkSelection(value.selection),
      mode: value.mode === true,
      operation: normalizeStoredBulkOperation(value.operation),
    }
  } catch {
    return { selection: [], mode: false, operation: null }
  }
}

function normalizeStoredBulkOperation(value: unknown): StoredBulkOperation | null {
  if (!value || typeof value !== 'object') return null
  const candidate = value as Partial<StoredBulkOperation>
  if ((candidate.action !== 'move' && candidate.action !== 'recycle') ||
      typeof candidate.operationId !== 'string' || !Array.isArray(candidate.attempts)) return null
  const attempts = (candidate.attempts as unknown[]).flatMap((attempt) => {
    if (!attempt || typeof attempt !== 'object') return []
    const item = attempt as StoredBulkOperation['attempts'][number]
    const request = item.request
    return request && typeof request.operationId === 'string' && typeof request.attemptId === 'string' &&
      typeof request.previewToken === 'string' && Array.isArray(request.items) ? [item] : []
  })
  return {
    action: candidate.action,
    targetFolderId: typeof candidate.targetFolderId === 'string' ? candidate.targetFolderId : null,
    operationId: candidate.operationId,
    attempts,
  }
}

interface WorkspaceLayoutPreference {
  ratio: number
  collapsed: boolean
}

function workspaceLayoutStorageKey(ownerId: string, serverBinding: string) {
  return `pim:native-notes:workspace-layout:${ownerId}:${serverBinding}`
}

function readWorkspaceLayoutPreference(ownerId: string, serverBinding: string): WorkspaceLayoutPreference {
  try {
    const stored = localStorage.getItem(workspaceLayoutStorageKey(ownerId, serverBinding))
    if (!stored) return { ratio: 0.28, collapsed: false }
    const value = JSON.parse(stored) as { ratio?: unknown; collapsed?: unknown }
    return {
      ratio: typeof value.ratio === 'number' && Number.isFinite(value.ratio)
        ? Math.min(0.9, Math.max(0.1, value.ratio))
        : 0.28,
      collapsed: value.collapsed === true,
    }
  } catch {
    return { ratio: 0.28, collapsed: false }
  }
}

function workspaceSidebarMaxWidth(workspaceWidth: number) {
  return Math.max(0, Math.min(420, workspaceWidth * 0.45, workspaceWidth - 360))
}

function workspaceSidebarWidth(workspaceWidth: number, ratio: number) {
  if (workspaceWidth <= 0) return 0
  const maximum = workspaceSidebarMaxWidth(workspaceWidth)
  const minimum = Math.min(240, maximum)
  return Math.min(maximum, Math.max(minimum, workspaceWidth * ratio))
}

function recordingCount(inputJson?: string) {
  return recordingEntries(inputJson).length
}

function recordingEntries(inputJson?: string): unknown[] {
  if (!inputJson) return []
  try {
    const parsed = JSON.parse(inputJson) as { recordings?: unknown[] }
    return Array.isArray(parsed.recordings) ? parsed.recordings : []
  } catch {
    return []
  }
}

interface WorkspaceSession {
  generation: number
  ownerId: string
  serverBinding: string
  controller: AbortController
}

const DIRTY_DRAFT_NOTICE = '当前编辑内容尚未保存到服务器，但会作为本机草稿保留。确定继续吗？'
