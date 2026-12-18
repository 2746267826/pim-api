// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { buildMaterialBundle, type NoteMaterialUpload, type NoteMaterialVersion } from './material-model'
import { NoteVersionPanel } from './note-version-panel'

const noteId = '11111111-1111-4111-8111-111111111111'
const currentVersionId = '22222222-2222-4222-8222-222222222222'
const candidateVersionId = '33333333-3333-4333-8333-333333333333'

function asMaterialVersion(
  bundle: Awaited<ReturnType<typeof buildMaterialBundle>>,
  upload: Partial<NoteMaterialUpload>,
): NoteMaterialVersion {
  return {
    inputJson: bundle.inputJson,
    manifestJson: bundle.manifestJson,
    upload: {
      versionId: bundle.versionId,
      noteId: bundle.noteId,
      baseVersionId: bundle.baseVersionId,
      currentVersionId: currentVersionId,
      phase: 'Uploaded',
      createdAt: '2026-11-01T10:00:00Z',
      expiresAt: '2026-11-01T11:00:00Z',
      isCurrent: false,
      hasConflict: false,
      limits: {
        partSizeBytes: 1024,
        maxMetadataCharacters: 8_388_608,
        maxVersionBytes: 64 * 1024 * 1024 * 1024,
        maxUserReservedBytes: 64 * 1024 * 1024 * 1024,
        maxFiles: 100_000,
        maxPendingVersions: 10,
        maxVersionsPerUser: 1000,
        uploadExpiryHours: 1,
      },
      files: bundle.files.map((file, index) => ({
        index,
        path: file.path,
        kind: file.kind,
        sha256: file.sha256,
        sizeBytes: file.sizeBytes,
        partCount: 1,
        uploadedParts: [0],
      })),
      ...upload,
    },
  }
}

describe('NoteVersionPanel candidate copy', () => {
  afterEach(() => {
    cleanup()
    delete (window.navigator as unknown as { clipboard?: Clipboard }).clipboard
    vi.unstubAllGlobals()
  })

  it('copies the full candidate text instead of the truncated comparison excerpt', async () => {
    const fullText = `候选开头${'候'.repeat(240)}唯一结尾标记`
    const current = asMaterialVersion(await buildMaterialBundle({
      versionId: currentVersionId,
      noteId,
      baseVersionId: null,
      revision: 0,
      title: '当前内容',
      noteCreatedAtMillis: 100,
      createdAtMillis: 200,
      blocks: [{ id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '当前正文' }],
    }), { isCurrent: true })
    const candidate = asMaterialVersion(await buildMaterialBundle({
      versionId: candidateVersionId,
      noteId,
      baseVersionId: currentVersionId,
      revision: 1,
      title: '候选内容',
      noteCreatedAtMillis: 100,
      createdAtMillis: 300,
      blocks: [{ id: '55555555-5555-4555-8555-555555555555', kind: 'markdown', text: fullText }],
    }), { hasConflict: true, phase: 'Conflict' })

    const writeText = vi.fn(async () => undefined)
    Object.defineProperty(window.navigator, 'clipboard', {
      configurable: true,
      value: { writeText },
    })

    render(
      <NoteVersionPanel
        mode="conflict"
        noteId={noteId}
        versions={[current.upload, candidate.upload]}
        versionsLoading={false}
        versionsError={null}
        refreshIssue={[]}
        current={current}
        currentLoading={false}
        currentError={null}
        selectedVersionId=""
        conflictMaterials={{
          [candidateVersionId]: { material: candidate, loading: false },
        }}
        promoteInFlight={false}
        promotingVersionId=""
        resolvingVersionId=""
        onOpenVersion={() => undefined}
        onOpenCurrent={() => undefined}
        onRefresh={() => undefined}
        onCancelConflict={() => undefined}
        onPromote={async () => ({ status: 'adopted', message: '' })}
        onResolveConflict={async () => ({ status: 'confirmed', message: '' })}
      />,
    )

    await userEvent.click(await screen.findByRole('button', { name: '复制全文' }))
    expect(writeText).toHaveBeenCalledWith(fullText)
    expect(fullText.length).toBeGreaterThan(180)
    expect(await screen.findByRole('button', { name: '已复制' })).toBeTruthy()
  })
})
