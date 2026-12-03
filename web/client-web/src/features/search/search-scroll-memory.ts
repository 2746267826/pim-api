import type { SearchMatch, SearchScope, SearchSort } from './types'

/**
 * 搜索页的浏览位置记忆。
 *
 * 按「账号 + 服务器 + 查询 + 范围 + 匹配 + 排序」隔离：切换查询或身份后不会
 * 把另一份结果的滚动位置套用到新窗口；同一窗口重新进入（例如从笔记返回）时
 * 恢复上次的滚动位置与已加载数量。只存浏览器会话级信息，不写入服务器。
 */
export interface SearchScrollStorage {
  getItem(key: string): string | null
  setItem(key: string, value: string): void
  removeItem(key: string): void
}

export interface SearchWindowIdentity {
  ownerId: string
  serverBinding: string
  query: string
  scope: SearchScope
  match: SearchMatch
  sort: SearchSort
  noteFields?: string
}

export interface SearchScrollSnapshot {
  /** 保存时列表已加载的结果条数，恢复时用于等到同样范围渲染完成。 */
  loaded: number
  /** 保存时结果列表容器的 scrollTop。 */
  top: number
  /** 用户最后点击的结果身份，返回后重新找到该命中。 */
  anchor: string | null
  savedAt: number
}

const PREFIX = 'pim.search.view.'
const MAX_AGE_MS = 30 * 60 * 1000

export function searchWindowKey(identity: SearchWindowIdentity): string {
  return [
    PREFIX,
    encodeURIComponent(identity.ownerId),
    encodeURIComponent(identity.serverBinding),
    encodeURIComponent(identity.query),
    identity.scope,
    identity.match,
    identity.sort,
    identity.noteFields === undefined ? 'all-fields' : `fields:${identity.noteFields}`,
  ].join('|')
}

export function readSearchScroll(
  storage: SearchScrollStorage,
  key: string,
  now = Date.now(),
): SearchScrollSnapshot | null {
  let raw: string | null = null
  try {
    raw = storage.getItem(key)
  } catch {
    return null
  }
  if (!raw) return null
  let parsed: unknown
  try {
    parsed = JSON.parse(raw)
  } catch {
    return null
  }
  if (!parsed || typeof parsed !== 'object') return null
  const value = parsed as Partial<SearchScrollSnapshot>
  const top = value.top
  const loaded = value.loaded
  const savedAt = value.savedAt
  if (typeof top !== 'number' || !Number.isFinite(top) || top < 0) return null
  if (typeof loaded !== 'number' || !Number.isInteger(loaded) || loaded < 0) return null
  const anchor = typeof value.anchor === 'string' && value.anchor.length > 0
    ? value.anchor
    : null
  const stamp = typeof savedAt === 'number' && Number.isFinite(savedAt) ? savedAt : now
  if (now - stamp > MAX_AGE_MS) {
    try {
      storage.removeItem(key)
    } catch {
      // 读取过期项时清理失败不影响本次不恢复。
    }
    return null
  }
  return { loaded, top: Math.round(top), anchor, savedAt: stamp }
}

export function writeSearchScroll(
  storage: SearchScrollStorage,
  key: string,
  snapshot: Omit<SearchScrollSnapshot, 'savedAt'> & { savedAt?: number },
): void {
  const value: SearchScrollSnapshot = {
    loaded: snapshot.loaded,
    top: Math.max(0, Math.round(snapshot.top)),
    anchor: snapshot.anchor,
    savedAt: snapshot.savedAt ?? Date.now(),
  }
  try {
    storage.setItem(key, JSON.stringify(value))
  } catch {
    // 存储不可用（隐私模式/配额）时只是不记忆位置，不影响搜索本身。
  }
}
