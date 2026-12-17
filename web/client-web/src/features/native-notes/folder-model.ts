import type { NativeNoteFolder } from './api'

export interface NoteFolderPathSegment {
  folderId: string
  name: string
}

export function folderPathSegments(
  folders: readonly NativeNoteFolder[],
  folderId: string | null,
): NoteFolderPathSegment[] {
  if (!folderId) return []
  const byId = new Map(folders.map((folder) => [folder.folderId, folder]))
  const path: NoteFolderPathSegment[] = []
  const visited = new Set<string>()
  let current: string | null = folderId
  while (current && !visited.has(current)) {
    visited.add(current)
    const folder = byId.get(current)
    if (!folder) break
    path.push({ folderId: folder.folderId, name: folder.name })
    current = folder.parentFolderId ?? null
  }
  return path.reverse()
}

export function folderPathLabel(
  folders: readonly NativeNoteFolder[],
  folderId: string | null,
): string {
  const path = folderPathSegments(folders, folderId)
  return path.length ? path.map((segment) => segment.name).join(' / ') : '根目录'
}

export function descendantFolderIds(
  folders: readonly NativeNoteFolder[],
  folderId: string,
): Set<string> {
  const children = new Map<string | null, NativeNoteFolder[]>()
  for (const folder of folders) {
    const key = folder.parentFolderId ?? null
    children.set(key, [...(children.get(key) ?? []), folder])
  }
  const result = new Set<string>([folderId])
  const pending = [folderId]
  while (pending.length) {
    const parent = pending.pop()!
    for (const child of children.get(parent) ?? []) {
      if (result.has(child.folderId)) continue
      result.add(child.folderId)
      pending.push(child.folderId)
    }
  }
  return result
}

export function allowedFolderParents(
  folders: readonly NativeNoteFolder[],
  movingFolderId: string,
): NativeNoteFolder[] {
  const excluded = descendantFolderIds(folders, movingFolderId)
  return folders
    .filter((folder) => !excluded.has(folder.folderId))
    .sort((left, right) =>
      folderPathLabel(folders, left.folderId).localeCompare(
        folderPathLabel(folders, right.folderId),
        'zh-Hans-CN',
      ))
}
