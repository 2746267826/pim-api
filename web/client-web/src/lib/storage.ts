/*
 * localStorage 安全封装：键名统一 pim.* 前缀（见 CONVENTIONS.md §6）。
 * 无 localStorage 的环境（node 测试 / 隐私模式）自动回退内存 Map。
 */

interface LsLike {
  getItem(key: string): string | null
  setItem(key: string, value: string): void
  removeItem(key: string): void
  readonly length?: number
  key?(index: number): string | null
}

const memory = new Map<string, string>()

const memoryBackend: LsLike = {
  getItem: (key) => memory.get(key) ?? null,
  setItem: (key, value) => void memory.set(key, value),
  removeItem: (key) => void memory.delete(key),
  get length() {
    return memory.size
  },
  key: (index) => [...memory.keys()][index] ?? null,
}

function ls(): LsLike {
  try {
    const s = (globalThis as { localStorage?: LsLike }).localStorage
    if (!s) throw new Error('no localStorage')
    const probe = '__pim_probe__'
    s.setItem(probe, '1')
    s.removeItem(probe)
    return s
  } catch {
    return memoryBackend
  }
}

/** 全站 localStorage 键名登记表（新增键必须在此登记） */
export const STORAGE_KEYS = {
  accessToken: 'pim.accessToken',
  refreshToken: 'pim.refreshToken',
  apiBase: 'pim.apiBase',
  apiBaseHistory: 'pim.apiBaseHistory',
  calendarLayerVisibility: 'pim.calendarLayers',
  calendarTaskSort: 'pim.calendar.taskSort',
  asrJobReceipt: 'pim.asrJobReceipt',
  fileBrowserMemory: 'pim.fileBrowser',
  /** 文件页当前选中的网盘账号 id（多账号并存时记住选择） */
  fileAccountId: 'pim.fileAccountId',
  /** 文件来源容量快照；动态键按服务端、账号和来源隔离。 */
  fileStorageSnapshotPrefix: 'pim.fileStorageSnapshot.v1.',
  transferHistory: 'pim.transferHistory',
  transferHistoryClearEpoch: 'pim.transferHistoryClearEpoch',
  /** 本机 AI 派生草稿和跨版本概览历史回执，动态键按账号、服务器和笔记隔离。 */
  noteDerivedDraftPrefix: 'pim.noteDerivedDraft.v1',
  noteDerivedHistoryIntentPrefix: 'pim.noteDerivedHistoryIntent.v1',
  labelingCustomCategories: 'pim.labelingCategories',
  quickNoteDialogPosition: 'pim.quickNoteDialog',
  exhibition: 'pim.exhibition',
  sidebarCollapsed: 'pim.sidebarCollapsed',
  calendarSkin: 'pim.calendarSkin',
  /** 手写画笔上次选择的颜色与粗细（本机偏好） */
  inkBrushPreference: 'pim.inkBrushPreference',
  /** 手写卡片是否允许手指落墨（本机偏好） */
  inkFingerWritingPreference: 'pim.inkFingerWritingPreference',
  /** 原生笔记未提交草稿；动态键按 owner / server / note 隔离。 */
  nativeNoteDraftPrefix: 'pim.nativeNoteDraft.v1',
  /** 原生笔记已实际读取内容的离线检索缓存；动态键按 owner / server 隔离。 */
  nativeNoteSearchCachePrefix: 'pim.nativeNoteSearchCache.v1',
  /** 已加载任务与日程的本机全局搜索缓存，动态键按 owner / server 隔离。 */
  globalSearchCalendarCachePrefix: 'pim.globalSearchCalendarCache.v1',
  /** 客户端失败诊断；只记录方法、路径、状态和关联编号，不记录正文或令牌。 */
  diagnosticQueuePrefix: 'pim.diagnostics.queue.v1.',
  diagnosticDevicePrefix: 'pim.diagnostics.device.v1.',
  /** 本机渲染错误详情，按 API 服务与账号隔离。 */
  localRenderDiagnosticsPrefix: 'pim.diagnostics.render.v1.',
  /** Web 临时缓存清理错误详情，按 API 服务与账号隔离。 */
  localCleanupDiagnosticsPrefix: 'pim.diagnostics.cleanup.v1.',
  clientDiagnosticLog: 'pim.clientDiagnostics.v1',
} as const

export function getString(key: string): string | null {
  return ls().getItem(key)
}

export function setString(key: string, value: string): void {
  ls().setItem(key, value)
}

export function remove(key: string): void {
  ls().removeItem(key)
}

export function getJSON<T>(key: string, fallback: T): T {
  const raw = ls().getItem(key)
  if (raw == null) return fallback
  try {
    return JSON.parse(raw) as T
  } catch {
    return fallback
  }
}

export function setJSON(key: string, value: unknown): void {
  ls().setItem(key, JSON.stringify(value))
}

/** 枚举以指定前缀开头的键；用于发现本机草稿，不读取或修改未列入前缀的数据。 */
export function storageKeys(prefix = ''): string[] {
  const backend = ls()
  const keys: string[] = []
  const length = backend.length ?? 0
  if (typeof backend.key !== 'function') return keys
  for (let index = 0; index < length; index += 1) {
    const key = backend.key(index)
    if (key != null && key.startsWith(prefix) && !keys.includes(key)) keys.push(key)
  }
  return keys
}
