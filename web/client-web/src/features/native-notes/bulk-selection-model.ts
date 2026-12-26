import type { NativeNoteBulkScope } from './api'

export interface BulkSelectionItem {
  kind: 'folder' | 'note'
  id: string
}

export function bulkSelectionKey(item: BulkSelectionItem): string {
  return `${item.kind}:${item.id}`
}

export function mergeBulkSelection(
  current: readonly BulkSelectionItem[],
  scope: NativeNoteBulkScope,
): BulkSelectionItem[] {
  const result = new Map(current.map((item) => [bulkSelectionKey(item), item]))
  for (const id of scope.folderIds) {
    const item = { kind: 'folder' as const, id }
    result.set(bulkSelectionKey(item), item)
  }
  for (const id of scope.noteIds) {
    const item = { kind: 'note' as const, id }
    result.set(bulkSelectionKey(item), item)
  }
  return [...result.values()]
}

export function toggleBulkSelection(
  current: readonly BulkSelectionItem[],
  target: BulkSelectionItem,
): BulkSelectionItem[] {
  const key = bulkSelectionKey(target)
  return current.some((item) => bulkSelectionKey(item) === key)
    ? current.filter((item) => bulkSelectionKey(item) !== key)
    : [...current, target]
}

export function normalizeBulkSelection(value: unknown): BulkSelectionItem[] {
  if (!Array.isArray(value)) return []
  const result = new Map<string, BulkSelectionItem>()
  for (const candidate of value) {
    if (!candidate || typeof candidate !== 'object') continue
    const item = candidate as { kind?: unknown; id?: unknown }
    if ((item.kind !== 'folder' && item.kind !== 'note') ||
        typeof item.id !== 'string' || item.id.length === 0) continue
    const normalized = { kind: item.kind, id: item.id } as BulkSelectionItem
    result.set(bulkSelectionKey(normalized), normalized)
  }
  return [...result.values()]
}

export function bulkSelectionRoots(items: ReadonlyArray<{ kind: string; id: string }>): BulkSelectionItem[] {
  return normalizeBulkSelection(items.map((item) => ({ kind: item.kind, id: item.id })))
}
