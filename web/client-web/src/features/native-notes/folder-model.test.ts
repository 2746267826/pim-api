import { describe, expect, it } from 'vitest'
import type { NativeNoteFolder } from './api'
import {
  allowedFolderParents,
  descendantFolderIds,
  folderPathLabel,
  folderPathSegments,
} from './folder-model'

const folders: NativeNoteFolder[] = [
  folder('11111111-1111-4111-8111-111111111111', null, '项目'),
  folder('22222222-2222-4222-8222-222222222222', '11111111-1111-4111-8111-111111111111', '子目录'),
  folder('33333333-3333-4333-8333-333333333333',
    '22222222-2222-4222-8222-222222222222', '孙目录'),
  folder('44444444-4444-4444-8444-444444444444', null, '其他'),
]

describe('note folder model', () => {
  it('builds the actual path from the current directory to the root', () => {
    expect(folderPathSegments(folders, '33333333-3333-4333-8333-333333333333'))
      .toEqual([
        { folderId: folders[0]!.folderId, name: '项目' },
        { folderId: folders[1]!.folderId, name: '子目录' },
        { folderId: folders[2]!.folderId, name: '孙目录' },
      ])
    expect(folderPathLabel(folders, null)).toBe('根目录')
  })

  it('protects the subtree boundary during a move', () => {
    const blocked = descendantFolderIds(folders, folders[0]!.folderId)
    expect(blocked).toEqual(new Set([folders[0]!.folderId, folders[1]!.folderId, folders[2]!.folderId]))
    expect(new Set(allowedFolderParents(folders, folders[1]!.folderId).map((item) => item.name)))
      .toEqual(new Set(['项目', '其他']))
  })

  it('keeps an unknown folder id inert instead of inventing a path', () => {
    expect(folderPathSegments(folders, '99999999-9999-4999-8999-999999999999')).toEqual([])
  })
})

function folder(folderId: string, parentFolderId: string | null, name: string): NativeNoteFolder {
  return {
    folderId,
    parentFolderId,
    name,
    createdAt: '2026-11-01T00:00:00Z',
    updatedAt: '2026-11-01T00:00:00Z',
  }
}
