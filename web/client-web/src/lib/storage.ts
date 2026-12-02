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

function persistentLs(): LsLike | null {
  try {
    return (globalThis as { localStorage?: LsLike }).localStorage ?? null
  } catch {
    return null
  }
}

/**
 * Note drafts that must survive a reload use these helpers. Unlike `getString` /
 * `setString`, they never fall back to the process-memory backend.
 */
export function getPersistentString(key: string): string | null {
  const backend = persistentLs()
  if (!backend) return null
  try {
    return backend.getItem(key)
  } catch {
    return null
  }
}

export function setPersistentString(key: string, value: string): boolean {
  const backend = persistentLs()
  if (!backend) return false
  try {
    backend.setItem(key, value)
    return backend.getItem(key) === value
  } catch {
    return false
  }
}

export function removePersistentString(key: string): boolean {
  const backend = persistentLs()
  if (!backend) return false
  try {
    backend.removeItem(key)
    return backend.getItem(key) === null
  } catch {
    return false
  }
}

/** Enumerate persistent keys without a probe write; quota exhaustion must not hide old data. */
export function persistentStorageKeys(prefix = ''): string[] {
  const backend = persistentLs()
  if (!backend) return []
  try {
    const keys: string[] = []
    const length = backend.length ?? 0
    if (typeof backend.key !== 'function') return keys
    for (let index = 0; index < length; index += 1) {
      const key = backend.key(index)
      if (key != null && key.startsWith(prefix) && !keys.includes(key)) keys.push(key)
    }
    return keys
  } catch {
    return []
  }
}

/**
 * True only when the browser can actually persist a value and read the same value back.
 * Callers that must survive a reload (native note drafts) use this instead of the in-memory
 * fallback, so a private-mode or blocked-storage session never reports a durable write.
 */
export function hasPersistentStorage(): boolean {
  try {
    const s = (globalThis as { localStorage?: LsLike }).localStorage
    if (!s) return false
    const key = '__pim_persist_probe__'
    const value = `${Date.now()}-${Math.random()}`
    s.setItem(key, value)
    const persisted = s.getItem(key) === value
    s.removeItem(key)
    return persisted
  } catch {
    return false
  }
}

/** 全站 localStorage 键名登记表（新增键必须在此登记） */
export const STORAGE_KEYS = {
  accessToken: 'pim.accessToken',
  refreshToken: 'pim.refreshToken',
  apiBase: 'pim.apiBase',
  apiBaseHistory: 'pim.apiBaseHistory',
  calendarLayerVisibility: 'pim.calendarLayers',
  asrJobReceipt: 'pim.asrJobReceipt',
  fileBrowserMemory: 'pim.fileBrowser',
  /** 文件页当前选中的网盘账号 id（多账号并存时记住选择） */
  fileAccountId: 'pim.fileAccountId',
  transferHistory: 'pim.transferHistory',
  transferHistoryClearEpoch: 'pim.transferHistoryClearEpoch',
  labelingCustomCategories: 'pim.labelingCategories',
  quickNoteDialogPosition: 'pim.quickNoteDialog',
  exhibition: 'pim.exhibition',
  sidebarCollapsed: 'pim.sidebarCollapsed',
  calendarSkin: 'pim.calendarSkin',
  /** 手写画笔上次选择的颜色与粗细（本机偏好） */
  inkBrushPreference: 'pim.inkBrushPreference',
  /** 原生笔记未提交草稿；动态键按 owner / server / note 隔离。 */
  nativeNoteDraftPrefix: 'pim.nativeNoteDraft.v1',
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
