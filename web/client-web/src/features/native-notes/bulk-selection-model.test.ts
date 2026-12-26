import { describe, expect, it } from 'vitest'
import { bulkSelectionRoots, mergeBulkSelection, toggleBulkSelection, type BulkSelectionItem } from './bulk-selection-model'

describe('native note bulk selection', () => {
  it('keeps stable folder and note identities while merging whole-scope results', () => {
    const current: BulkSelectionItem[] = [
      { kind: 'note', id: 'note-a' },
      { kind: 'folder', id: 'folder-a' },
    ]

    expect(mergeBulkSelection(current, {
      folderIds: ['folder-a', 'folder-b'],
      noteIds: ['note-a', 'note-b'],
    })).toEqual([
      { kind: 'note', id: 'note-a' },
      { kind: 'folder', id: 'folder-a' },
      { kind: 'folder', id: 'folder-b' },
      { kind: 'note', id: 'note-b' },
    ])
  })

  it('toggles only the exact selected root and preserves other scopes', () => {
    const current: BulkSelectionItem[] = [
      { kind: 'note', id: 'note-a' },
      { kind: 'folder', id: 'folder-a' },
    ]

    expect(toggleBulkSelection(current, { kind: 'note', id: 'note-a' }))
      .toEqual([{ kind: 'folder', id: 'folder-a' }])
    expect(toggleBulkSelection(current, { kind: 'folder', id: 'folder-b' }))
      .toEqual([...current, { kind: 'folder', id: 'folder-b' }])
  })

  it('uses server preview roots so descendants are not left as duplicate selections', () => {
    expect(bulkSelectionRoots([
      { kind: 'folder', id: 'folder-a' },
      { kind: 'note', id: 'note-a' },
      { kind: 'unsupported', id: 'ignored' },
    ])).toEqual([{ kind: 'folder', id: 'folder-a' }, { kind: 'note', id: 'note-a' }])
  })
})
