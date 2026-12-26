import { useEffect, useRef, type KeyboardEvent as ReactKeyboardEvent, type MouseEvent as ReactMouseEvent, type PointerEvent as ReactPointerEvent } from 'react'
import { ArrowRight, BookOpenText, ChevronRight, ChevronDown, ChevronUp, Folder } from 'lucide-react'
import { StatusBadge } from '@/components/ui'
import type { Tone } from '@/components/ui'
import { formatTime } from '@/lib/datetime'
import { type NoteLibraryAudio, type NoteLibraryEntry, type NoteLibraryProcessing } from './library-model'
import { type NativeNoteFolder } from './api'
import { versionShortId } from './version-model'

const OBJECT_LONG_PRESS_MS = 550

export type ObjectMenuState =
  | { kind: 'folder'; folder: NativeNoteFolder; x: number; y: number; trigger: HTMLElement }
  | { kind: 'note'; note: NoteLibraryEntry; x: number; y: number; trigger: HTMLElement }

export type ObjectMenuSelection =
  | 'open'
  | 'rename'
  | 'move'
  | 'delete-folder'
  | 'edit-tags'
  | 'select-for-bulk'
  | 'toggle-pin'
  | 'toggle-favorite'

export function FolderRow({
  folder,
  onEnter,
  onManage,
  bulkMode = false,
  bulkSelected = false,
  bulkDisabled = false,
  onToggleBulk,
}: {
  folder: NativeNoteFolder
  onEnter: () => void
  onManage: (x: number, y: number, trigger: HTMLElement) => void
  bulkMode?: boolean
  bulkSelected?: boolean
  bulkDisabled?: boolean
  onToggleBulk?: () => void
}) {
  const gesture = useObjectMenuGesture<HTMLButtonElement>(onManage)
  return <div className="flex items-center gap-2">
    {bulkMode && <input
      type="checkbox"
      className="size-5 shrink-0 accent-primary"
      aria-label={`选择文件夹 ${folder.name}`}
      checked={bulkSelected}
      disabled={bulkDisabled}
      onChange={onToggleBulk}
      onClick={(event) => event.stopPropagation()}
    />}
    <button
      ref={gesture.ref}
      {...gesture.handlers}
      type="button"
      data-folder-id={folder.folderId}
      title="长按或右键管理文件夹"
      className="flex min-w-0 flex-1 items-center gap-2 rounded-ctl border border-border bg-bg p-3 text-left outline-none transition-colors hover:border-border-strong hover:bg-surface-2 focus-visible:ring-2 focus-visible:ring-primary/40"
      onClick={onEnter}
    >
      <span className="grid size-8 shrink-0 place-items-center rounded-ctl bg-surface-2 text-primary">
        <Folder className="size-4" aria-hidden />
      </span>
      <span className="min-w-0 flex-1 truncate text-sm font-medium text-text-1">{folder.name}</span>
      <ChevronRight className="size-4 shrink-0 text-text-4" aria-hidden />
    </button>
  </div>
}

export function ObjectMenu({
  menu,
  menuRef,
  onClose,
  onSelect,
  selectedForBulk = false,
  offline = false,
}: {
  menu: ObjectMenuState
  menuRef: { current: HTMLDivElement | null }
  onClose: (refocus: boolean) => void
  onSelect: (selection: ObjectMenuSelection) => void
  selectedForBulk?: boolean
  offline?: boolean
}) {
  const actions: ReadonlyArray<{ selection: ObjectMenuSelection; label: string; disabled?: boolean }> =
    menu.kind === 'folder'
      ? [
        { selection: 'open', label: '打开文件夹' },
        { selection: 'select-for-bulk', label: selectedForBulk ? '从批量选择移除' : '加入批量选择', disabled: offline },
        { selection: 'rename', label: '文件夹改名' },
        { selection: 'move', label: '移动文件夹' },
        { selection: 'delete-folder', label: '删除文件夹及内容' },
      ]
      : [
        { selection: 'open', label: '打开笔记' },
        { selection: 'select-for-bulk', label: selectedForBulk ? '从批量选择移除' : '加入批量选择', disabled: offline },
        { selection: 'toggle-pin', label: menu.note.isPinned ? '取消置顶' : '置顶笔记' },
        { selection: 'toggle-favorite', label: menu.note.isFavorite ? '取消收藏' : '收藏笔记' },
        { selection: 'move', label: '移动笔记' },
        { selection: 'edit-tags', label: '编辑标签' },
      ]

  useEffect(() => {
    menuRef.current?.querySelector<HTMLButtonElement>('[role="menuitem"]')?.focus()
  }, [menu, menuRef])

  function handleKeyDown(event: ReactKeyboardEvent<HTMLDivElement>) {
    const items = Array.from(menuRef.current?.querySelectorAll<HTMLButtonElement>('[role="menuitem"]') ?? [])
    const currentIndex = items.indexOf(document.activeElement as HTMLButtonElement)
    if (event.key === 'ArrowDown') {
      event.preventDefault()
      items[(currentIndex + 1) % items.length]?.focus()
    } else if (event.key === 'ArrowUp') {
      event.preventDefault()
      items[(currentIndex - 1 + items.length) % items.length]?.focus()
    } else if (event.key === 'Home') {
      event.preventDefault()
      items[0]?.focus()
    } else if (event.key === 'End') {
      event.preventDefault()
      items[items.length - 1]?.focus()
    } else if (event.key === 'Escape') {
      event.preventDefault()
      onClose(true)
    } else if (event.key === 'Tab') {
      onClose(false)
    }
  }

  const menuHeight = actions.length * 38 + 12
  const left = Math.max(8, Math.min(menu.x, window.innerWidth - 216))
  const top = Math.max(8, Math.min(menu.y, window.innerHeight - menuHeight - 8))
  return <div
    ref={menuRef}
    role="menu"
    aria-label={menu.kind === 'folder' ? '文件夹管理菜单' : '笔记管理菜单'}
    className="fixed z-50 min-w-52 rounded-card border border-border bg-bg p-1.5 shadow-modal"
    style={{ left, top }}
    onKeyDown={handleKeyDown}
    onContextMenu={(event) => event.preventDefault()}
  >
    {actions.map((action) => <button
      key={action.selection}
      type="button"
      role="menuitem"
      disabled={action.disabled}
      className="flex w-full items-center rounded-ctl px-3 py-2 text-left text-sm text-text-1 outline-none transition-colors hover:bg-surface-2 focus-visible:bg-surface-2"
      onClick={() => onSelect(action.selection)}
    >
      {action.label}
    </button>)}
  </div>
}

function useObjectMenuGesture<T extends HTMLElement>(
  onManage: (x: number, y: number, trigger: HTMLElement) => void,
  resolveTrigger?: (container: T) => HTMLElement | null,
) {
  const ref = useRef<T | null>(null)
  const timerRef = useRef<number | null>(null)
  const originRef = useRef<{ x: number; y: number } | null>(null)
  const longPressRef = useRef(false)

  function clearLongPressTimer() {
    if (timerRef.current !== null) {
      window.clearTimeout(timerRef.current)
      timerRef.current = null
    }
    originRef.current = null
  }

  useEffect(() => () => {
    if (timerRef.current !== null) window.clearTimeout(timerRef.current)
  }, [])

  function openMenu(x: number, y: number) {
    const container = ref.current
    if (!container) return
    const trigger = resolveTrigger?.(container) ?? container
    if (trigger) onManage(x, y, trigger)
  }

  const handlers = {
    onContextMenu(event: ReactMouseEvent<T>) {
      event.preventDefault()
      clearLongPressTimer()
      longPressRef.current = false
      openMenu(event.clientX, event.clientY)
    },
    onPointerDown(event: ReactPointerEvent<T>) {
      if (event.button !== 0) return
      clearLongPressTimer()
      longPressRef.current = false
      if (event.pointerType === 'mouse') return
      originRef.current = { x: event.clientX, y: event.clientY }
      const point = originRef.current
      timerRef.current = window.setTimeout(() => {
        timerRef.current = null
        originRef.current = null
        longPressRef.current = true
        openMenu(point.x, point.y)
      }, OBJECT_LONG_PRESS_MS)
    },
    onPointerMove(event: ReactPointerEvent<T>) {
      const origin = originRef.current
      if (!origin) return
      if (Math.hypot(event.clientX - origin.x, event.clientY - origin.y) > 10) clearLongPressTimer()
    },
    onPointerUp() {
      clearLongPressTimer()
    },
    onPointerCancel() {
      clearLongPressTimer()
    },
    onPointerLeave() {
      clearLongPressTimer()
    },
    onClickCapture(event: ReactMouseEvent<T>) {
      if (!longPressRef.current) return
      longPressRef.current = false
      event.preventDefault()
      event.stopPropagation()
    },
    onKeyDown(event: ReactKeyboardEvent<T>) {
      if (event.key !== 'ContextMenu' && !(event.key === 'F10' && event.shiftKey)) return
      event.preventDefault()
      clearLongPressTimer()
      const trigger = ref.current
      if (!trigger) return
      const rect = trigger.getBoundingClientRect()
      openMenu(rect.left + 12, rect.top + Math.min(rect.height, 44))
    },
  }

  return { ref, handlers }
}

export function NoteLibraryCard({
  item,
  bulkMode = false,
  bulkSelected = false,
  bulkDisabled = false,
  onToggleBulk,
  canViewVersions,
  selected,
  expanded,
  offline,
  pending,
  saveFailure,
  onOpen,
  onOpenUploads,
  onManage,
  onToggleStatus,
  onEditTags,
  onBrowseTag,
}: {
  item: NoteLibraryEntry
  bulkMode?: boolean
  bulkSelected?: boolean
  bulkDisabled?: boolean
  onToggleBulk?: () => void
  canViewVersions: boolean
  selected: boolean
  expanded: boolean
  offline: boolean
  pending: boolean
  saveFailure?: string
  onOpen: () => void
  onOpenUploads: () => void
  onManage: (x: number, y: number, trigger: HTMLElement) => void
  onToggleStatus: () => void
  onEditTags: () => void
  onBrowseTag: (tagId: string) => void
}) {
  const sync = librarySyncStatus(item, offline, pending, saveFailure)
  const processing = libraryProcessingStatus(item.processing)
  const tags = processingTags(item.processing)
  const openButtonRef = useRef<HTMLButtonElement | null>(null)
  const gesture = useObjectMenuGesture<HTMLElement>(onManage, (container) => {
    const active = document.activeElement
    return active instanceof HTMLElement && active !== container && container.contains(active)
      ? active
      : openButtonRef.current
  })
  const actualPath = item.folderPath.length
    ? item.folderPath.map((segment) => segment.name).join(' / ')
    : '根目录'
  return <article
    ref={gesture.ref}
    {...gesture.handlers}
    data-note-id={item.noteId}
    data-note-folder-id={item.folderId ?? ''}
    title="长按或右键移动笔记"
    className={`rounded-ctl border p-3 transition-colors ${selected ? 'border-primary bg-primary/5' : 'border-border bg-bg'}`}
  >
    <div className="flex items-start gap-2">
      {bulkMode && <input
        type="checkbox"
        className="mt-1 size-5 shrink-0 accent-primary"
        aria-label={`选择笔记 ${item.title}`}
        checked={bulkSelected}
        disabled={bulkDisabled}
        onChange={onToggleBulk}
        onClick={(event) => event.stopPropagation()}
      />}
      <button
        ref={openButtonRef}
        type="button"
        onClick={onOpen}
        className="flex min-w-0 flex-1 items-start gap-2 rounded-ctl text-left outline-none focus-visible:ring-2 focus-visible:ring-primary/40"
      >
        <span className="grid size-8 shrink-0 place-items-center rounded-ctl bg-surface-2 text-primary">
          <BookOpenText className="size-4" aria-hidden />
        </span>
        <span className="min-w-0 flex-1">
          <span className="block truncate text-sm font-medium text-text-1">{item.title}</span>
          {(item.isPinned || item.isFavorite) && <span className="mt-1 flex flex-wrap gap-1">
            {item.isPinned && <StatusBadge tone="info" dot={false} size="xs">置顶</StatusBadge>}
            {item.isFavorite && <StatusBadge tone="warn" dot={false} size="xs">收藏</StatusBadge>}
          </span>}
          <span className="mt-1 flex flex-wrap gap-x-2 gap-y-0.5 text-[11px] text-text-4">
            <span>创建 {formatNoteTime(item.createdAt)}</span>
            <span>{item.lastModifiedAt ? `最后编辑 ${formatNoteTime(item.lastModifiedAt)}` : '编辑时间未知'}</span>
            <span>{recordingLabel(item.audio)}</span>
            {canViewVersions && <span className="mono">版本 {versionShortId(item.currentVersionId)}</span>}
          </span>
          <span className="mt-1 block truncate text-[11px] text-text-3">
            实际位置：{actualPath}
          </span>
        </span>
        <ArrowRight className="mt-1 size-4 shrink-0 text-text-4" aria-hidden />
      </button>
      <div className="flex shrink-0 flex-col items-end gap-1">
        <StatusBadge tone={sync.tone} dot={false} size="xs">{sync.label}</StatusBadge>
        <button
          type="button"
          className="flex items-center gap-1 rounded-ctl text-text-4 outline-none transition-colors hover:bg-surface-2 hover:text-text-2 focus-visible:ring-2 focus-visible:ring-primary/40"
          aria-expanded={expanded}
          aria-label={`${expanded ? '收起' : '展开'} ${item.title} 的处理详情`}
          onClick={onToggleStatus}
        >
          <StatusBadge tone={processing.tone} dot={false} size="xs">{processing.label}</StatusBadge>
          {expanded ? <ChevronUp className="size-3.5" aria-hidden /> : <ChevronDown className="size-3.5" aria-hidden />}
        </button>
      </div>
    </div>
    <div className="mt-3 flex flex-wrap gap-1.5">
      {tags.map((tag) => <StatusBadge key={tag.key} tone={tag.tone} dot={false} size="xs">{tag.label}</StatusBadge>)}
    </div>
    <div className="mt-2 flex flex-wrap items-center gap-1.5">
      {item.tags.map((tag) => <button
        key={tag.tagId}
        type="button"
        className="rounded-full border border-primary/20 bg-primary/5 px-2 py-0.5 text-[11px] text-primary hover:bg-primary/10"
        onClick={(event) => { event.stopPropagation(); onBrowseTag(tag.tagId) }}
      >{tag.name}</button>)}
      <button
        type="button"
        className="rounded-full border border-divider px-2 py-0.5 text-[11px] text-text-3 hover:bg-surface-2"
        onClick={(event) => { event.stopPropagation(); onEditTags() }}
      >{item.tags.length ? '编辑标签' : '添加标签'}</button>
    </div>
    <p className="mt-2 border-t border-divider pt-2 text-[11px] text-text-4">长按或右键移动笔记</p>
    {expanded && <div className="mt-3 rounded-ctl border border-divider bg-surface px-3 py-2 text-[11px] leading-5 text-text-3">
      {saveFailure && <div className="mb-1 border-b border-divider pb-1">
        <p className="break-words">{saveFailure}</p>
        {selected
          ? <a href="#note-save-heading" className="font-medium text-primary hover:underline">查看保存与同步</a>
          : <button type="button" className="font-medium text-primary hover:underline" onClick={onOpen}>打开笔记重试</button>}
      </div>}
      <div className="grid gap-0.5">
        <div className="flex gap-2"><span className="text-text-4">创建</span><span>{formatNoteTime(item.createdAt)}</span></div>
        <div className="flex gap-2"><span className="text-text-4">最后编辑</span><span>{item.lastModifiedAt ? formatNoteTime(item.lastModifiedAt) : '编辑时间未知'}</span></div>
      </div>
      {item.processing.availability === 'known'
        ? <dl className="mt-1 grid gap-0.5 border-t border-divider pt-1">
          <div className="flex gap-2"><dt className="text-text-4">上传开始</dt><dd>{formatNoteTime(item.processing.uploadCreatedAt)}</dd></div>
          <div className="flex gap-2"><dt className="text-text-4">转写任务更新</dt><dd>{taskTimeLabel(item.processing.transcriptionUpdatedAt)}</dd></div>
          <div className="flex gap-2"><dt className="text-text-4">整理任务更新</dt><dd>{taskTimeLabel(item.processing.organizationUpdatedAt)}</dd></div>
        </dl>
        : <p className="mt-1">当前服务未返回逐篇处理详情，无法判断该篇的转写和整理结果。</p>}
      <button type="button" className="mt-2 text-xs font-medium text-primary hover:underline" onClick={onOpenUploads}>
        查看本篇上传记录
      </button>
    </div>}
  </article>
}

function librarySyncStatus(
  { hasConflict, processing }: NoteLibraryEntry,
  offline: boolean,
  pending: boolean,
  saveFailure?: string,
): { label: string; tone: Tone } {
  if (saveFailure) return { label: '同步需重试', tone: 'crit' }
  if (hasConflict) return { label: '有待处理冲突', tone: 'warn' }
  if (offline) return { label: pending ? '断网 · 待同步' : '已断网', tone: 'warn' }
  if (pending) return { label: '待同步', tone: 'warn' }
  if (processing.availability === 'known') {
    if (processing.uploadPhase === 'Uploaded') return { label: '正文已同步', tone: 'ok' }
    if (processing.uploadPhase === 'Uploading') return { label: '上传中', tone: 'info' }
    if (processing.uploadPhase === 'Conflict') return { label: '有待处理冲突', tone: 'warn' }
  }
  return { label: '同步状态未知', tone: 'neutral' }
}

function libraryProcessingStatus(processing: NoteLibraryProcessing): { label: string; tone: Tone } {
  if (processing.availability === 'unknown') return { label: '状态未知', tone: 'neutral' }
  if (hasProcessingAttention(processing)) {
    return { label: '处理异常', tone: 'crit' }
  }
  switch (processing.state) {
    case 'Completed': return { label: '处理完成', tone: 'ok' }
    case 'Processing': return { label: '处理中', tone: 'info' }
    case 'PartiallyCompleted': return { label: '部分完成', tone: 'info' }
    case 'PendingProcessing': return { label: '待处理', tone: 'neutral' }
    default: return { label: '状态未知', tone: 'neutral' }
  }
}

function hasProcessingAttention(processing: NoteLibraryProcessing): boolean {
  return processing.availability === 'known' &&
    (processing.state === 'NeedsAttention' ||
      processing.transcriptionState === 'NeedsAttention' || processing.transcriptionState === 'Stopped' ||
      processing.organizationState === 'NeedsAttention' || processing.organizationState === 'Stopped')
}

function processingTags(processing: NoteLibraryProcessing): Array<{ key: string; label: string; tone: Tone }> {
  if (processing.availability === 'unknown') {
    return [{ key: 'unknown', label: '处理状态未知', tone: 'neutral' }]
  }
  return [
    {
      key: 'upload',
      label: processing.uploadPhase === 'Uploaded' ? '上传完成'
        : processing.uploadPhase === 'Uploading' ? '上传中'
          : processing.uploadPhase === 'Conflict' ? '上传冲突' : '上传状态未知',
      tone: processing.uploadPhase === 'Uploaded' ? 'ok'
        : processing.uploadPhase === 'Conflict' ? 'warn' : 'neutral',
    },
    {
      key: 'transcription',
      label: chainStateLabel('转写', processing.transcriptionState),
      tone: chainStateTone(processing.transcriptionState),
    },
    {
      key: 'organization',
      label: chainStateLabel('整理', processing.organizationState),
      tone: chainStateTone(processing.organizationState),
    },
  ]
}

function chainStateLabel(prefix: '转写' | '整理', state: string): string {
  const label = state === 'NotApplicable' ? '无需处理'
    : state === 'WaitingForMaterial' ? '等待材料'
      : state === 'WaitingForAsr' ? '等待转写'
        : state === 'PendingStart' ? '待开始'
          : state === 'Queued' ? '排队中'
            : state === 'Running' ? '进行中'
              : state === 'Succeeded' ? '已完成'
                : state === 'NeedsAttention' ? '异常'
                  : state === 'Stopped' ? '已停止' : '状态未知'
  return `${prefix}：${label}`
}

function chainStateTone(state: string): Tone {
  if (state === 'Succeeded') return 'ok'
  if (state === 'NeedsAttention' || state === 'Stopped') return 'crit'
  if (state === 'Running' || state === 'Queued') return 'info'
  return 'neutral'
}

function recordingLabel(audio: NoteLibraryAudio): string {
  if (audio.availability === 'none') return '无录音'
  if (audio.availability === 'unknown') return '录音时长未知'
  return `${audio.recordingCount} 段录音 · ${formatRecordingDuration(audio.totalDurationMilliseconds)}`
}

function formatRecordingDuration(milliseconds: number): string {
  const totalSeconds = Math.round(milliseconds / 1000)
  if (totalSeconds < 1) return '不足 1 秒'
  if (totalSeconds < 60) return `${totalSeconds} 秒`
  const minutes = Math.floor(totalSeconds / 60)
  const seconds = totalSeconds % 60
  if (minutes < 60) return seconds ? `${minutes} 分 ${seconds} 秒` : `${minutes} 分钟`
  const hours = Math.floor(minutes / 60)
  const rest = minutes % 60
  return rest ? `${hours} 小时 ${rest} 分` : `${hours} 小时`
}

function formatNoteTime(value: string | null): string {
  if (!value) return '未知'
  const parsed = Date.parse(value)
  return Number.isNaN(parsed) ? '未知' : formatTime(new Date(parsed).toISOString())
}

function taskTimeLabel(value: string | null): string {
  return value ? formatNoteTime(value) : '尚无任务更新'
}
