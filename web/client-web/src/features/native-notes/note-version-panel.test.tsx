// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, within } from '@testing-library/react'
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
      conflicts: upload.conflicts ?? [],
    },
  }
}

function withUnknownProperties(
  bundle: Awaited<ReturnType<typeof buildMaterialBundle>>,
  rootValue: string,
  noteValue: string,
) {
  const input = JSON.parse(bundle.inputJson) as {
    sharedRootExtension?: string
    note: Record<string, unknown>
  }
  input.sharedRootExtension = rootValue
  input.note.sharedNoteExtension = noteValue
  return { ...bundle, inputJson: JSON.stringify(input) }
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

  it('shows both values for a stable text block that needs conflict confirmation', async () => {
    const blockId = '44444444-4444-4444-8444-444444444444'
    const current = asMaterialVersion(await buildMaterialBundle({
      versionId: currentVersionId,
      noteId,
      baseVersionId: null,
      revision: 2,
      title: '冲突笔记',
      noteCreatedAtMillis: 100,
      createdAtMillis: 300,
      blocks: [{ id: blockId, kind: 'markdown', text: '服务器保存的时间是周三' }],
    }), { isCurrent: true })
    const candidate = asMaterialVersion(await buildMaterialBundle({
      versionId: candidateVersionId,
      noteId,
      baseVersionId: currentVersionId,
      revision: 2,
      title: '冲突笔记',
      noteCreatedAtMillis: 100,
      createdAtMillis: 320,
      blocks: [{ id: blockId, kind: 'markdown', text: '离线修改为周四' }],
    }), {
      hasConflict: true,
      phase: 'Conflict',
      conflicts: [{ memberId: blockId, kind: 'markdown', reason: '服务器与离线内容都修改了同一稳定内容块' }],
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
        conflictMaterials={{ [candidateVersionId]: { material: candidate, loading: false } }}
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

    const conflictDetails = screen.getByRole('region', { name: '需要确认的内容差异' })
    expect(within(conflictDetails).getByText('服务器保存的时间是周三')).toBeTruthy()
    expect(within(conflictDetails).getByText('离线修改为周四')).toBeTruthy()
    expect(within(conflictDetails).getByText('服务器与离线内容都修改了同一稳定内容块')).toBeTruthy()
  })

  it('sends the selected media version for each resolved member', async () => {
    const photoBlockId = '99999999-9999-4999-8999-999999999999'
    const current = asMaterialVersion(await buildMaterialBundle({
      versionId: currentVersionId,
      noteId,
      baseVersionId: null,
      revision: 2,
      title: '照片冲突',
      noteCreatedAtMillis: 100,
      createdAtMillis: 300,
      blocks: [
        { id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '服务器正文' },
        {
          id: photoBlockId,
          kind: 'photo',
          assetId: '77777777-7777-4777-8777-777777777777',
          mimeType: 'image/png',
          bytes: new Uint8Array([1, 2, 3]),
          placement: 'materialOnly',
        },
      ],
    }), { isCurrent: true })
    const candidate = asMaterialVersion(await buildMaterialBundle({
      versionId: candidateVersionId,
      noteId,
      baseVersionId: currentVersionId,
      revision: 3,
      title: '照片冲突',
      noteCreatedAtMillis: 100,
      createdAtMillis: 320,
      blocks: [
        { id: '44444444-4444-4444-8444-444444444444', kind: 'markdown', text: '服务器正文' },
        {
          id: photoBlockId,
          kind: 'photo',
          assetId: '88888888-8888-4888-8888-888888888888',
          mimeType: 'image/png',
          bytes: new Uint8Array([4, 5, 6]),
          placement: 'materialOnly',
        },
      ],
    }), {
      hasConflict: true,
      phase: 'Conflict',
      conflicts: [{ memberId: photoBlockId, kind: 'Photo', reason: '服务器与此设备修改了同一张照片' }],
    })
    const onResolveConflict = vi.fn(async () => ({ status: 'confirmed' as const, message: '选择已保存' }))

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
        conflictMaterials={{ [candidateVersionId]: { material: candidate, loading: false } }}
        promoteInFlight={false}
        promotingVersionId=""
        resolvingVersionId=""
        onOpenVersion={() => undefined}
        onOpenCurrent={() => undefined}
        onRefresh={() => undefined}
        onCancelConflict={() => undefined}
        onPromote={async () => ({ status: 'adopted', message: '' })}
        onResolveConflict={onResolveConflict}
      />,
    )

    const useDevice = screen.getByRole('button', { name: '使用此设备版' })
    await userEvent.click(useDevice)
    expect(useDevice.getAttribute('aria-pressed')).toBe('true')
    await userEvent.click(screen.getByRole('button', { name: '确认并应用选择' }))

    expect(onResolveConflict).toHaveBeenCalledWith(candidateVersionId, [
      { memberId: photoBlockId, useCandidate: true },
    ])
  })

  it('shows the recording identity and chunk metadata on both sides of a recording conflict', async () => {
    const recordingId = '66666666-6666-4666-8666-666666666666'
    const makeVersion = async (
      versionId: string,
      phase: string,
      baseVersionId: string | null,
      chunkSamples: readonly [number, number],
    ) =>
      asMaterialVersion(await buildMaterialBundle({
        versionId,
        noteId,
        baseVersionId,
        revision: baseVersionId ? 2 : 1,
        title: '录音冲突笔记',
        noteCreatedAtMillis: 100,
        createdAtMillis: 300,
        blocks: [{ id: '77777777-7777-4777-8777-777777777777', kind: 'markdown', text: '课堂记录' }],
        recordings: [{
          id: recordingId,
          phase,
          currentSegment: 1,
          chunks: [
            { segment: 1, index: 1, samples: chunkSamples[0] },
            { segment: 1, index: 2, samples: chunkSamples[1] },
          ],
        }],
      }), baseVersionId
        ? {
          phase: 'Conflict',
          hasConflict: true,
          conflicts: [{
            memberId: `recording:${recordingId}`,
            kind: 'Recording',
            reason: '服务器与离线录音在同一录音成员上存在无法自动合并的修改',
          }],
        }
        : { isCurrent: true })
    const current = await makeVersion(currentVersionId, 'Recording', null, [1600, 3200])
    const candidate = await makeVersion(candidateVersionId, 'Completed', currentVersionId, [2400, 4800])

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
        conflictMaterials={{ [candidateVersionId]: { material: candidate, loading: false } }}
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

    const conflictDetails = screen.getByRole('region', { name: '需要确认的内容差异' })
    expect(within(conflictDetails).getByText(`录音 ${recordingId}`)).toBeTruthy()
    expect(within(conflictDetails).getByText(/录音状态：Recording/)).toBeTruthy()
    expect(within(conflictDetails).getByText(/录音状态：Completed/)).toBeTruthy()
    expect(within(conflictDetails).getByText(/第 1 段 · 录音块 1 · 1600 样本/)).toBeTruthy()
    expect(within(conflictDetails).getByText(/第 1 段 · 录音块 2 · 3200 样本/)).toBeTruthy()
    expect(within(conflictDetails).getByText(/第 1 段 · 录音块 1 · 2400 样本/)).toBeTruthy()
    expect(within(conflictDetails).getByText(/第 1 段 · 录音块 2 · 4800 样本/)).toBeTruthy()
    expect(within(conflictDetails).getByText(
      '服务器与离线录音在同一录音成员上存在无法自动合并的修改',
    )).toBeTruthy()
  })

  it('shows both values for root and note extension property conflicts', async () => {
    const currentBundle = withUnknownProperties(await buildMaterialBundle({
      versionId: currentVersionId,
      noteId,
      baseVersionId: null,
      revision: 2,
      title: '扩展属性冲突',
      noteCreatedAtMillis: 100,
      createdAtMillis: 300,
      blocks: [{ id: '88888888-8888-4888-8888-888888888888', kind: 'markdown', text: '服务器正文' }],
    }), '服务器根扩展', '服务器笔记扩展')
    const candidateBundle = withUnknownProperties(await buildMaterialBundle({
      versionId: candidateVersionId,
      noteId,
      baseVersionId: currentVersionId,
      revision: 2,
      title: '扩展属性冲突',
      noteCreatedAtMillis: 100,
      createdAtMillis: 320,
      blocks: [{ id: '88888888-8888-4888-8888-888888888888', kind: 'markdown', text: '服务器正文' }],
    }), '离线根扩展', '离线笔记扩展')
    const current = asMaterialVersion(currentBundle, { isCurrent: true })
    const candidate = asMaterialVersion(candidateBundle, {
      hasConflict: true,
      phase: 'Conflict',
      conflicts: [
        { memberId: '$root:sharedRootExtension', kind: 'RootProperty', reason: '根属性发生冲突' },
        { memberId: 'sharedNoteExtension', kind: 'NoteProperty', reason: '笔记属性发生冲突' },
      ],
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
        conflictMaterials={{ [candidateVersionId]: { material: candidate, loading: false } }}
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

    const conflictDetails = screen.getByRole('region', { name: '需要确认的内容差异' })
    expect(within(conflictDetails).getByText('根属性：sharedRootExtension')).toBeTruthy()
    expect(within(conflictDetails).getByText('笔记扩展属性：sharedNoteExtension')).toBeTruthy()
    expect(within(conflictDetails).getByText('服务器根扩展')).toBeTruthy()
    expect(within(conflictDetails).getByText('离线根扩展')).toBeTruthy()
    expect(within(conflictDetails).getByText('服务器笔记扩展')).toBeTruthy()
    expect(within(conflictDetails).getByText('离线笔记扩展')).toBeTruthy()
    expect(within(conflictDetails).getByRole('button', { name: '采用这份内容' })).toBeDisabled()
    expect(within(conflictDetails).getByText('这份候选仍有未解决的成员冲突，请先确认云端内容。')).toBeTruthy()
  })
})
