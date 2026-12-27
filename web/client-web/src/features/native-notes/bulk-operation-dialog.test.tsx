// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import React from 'react'
import { ApiError } from '@/api/client'
import { BulkOperationDialog, type StoredBulkOperation } from './bulk-operation-dialog'
import type { NativeNotesClient } from './api'

afterEach(cleanup)

const operationId = '11111111-1111-4111-8111-111111111111'
const attemptId = '22222222-2222-4222-8222-222222222222'
const selectedFolderId = '33333333-3333-4333-8333-333333333333'
const targetFolderId = '44444444-4444-4444-8444-444444444444'

function storedOperation(): StoredBulkOperation {
  return {
    action: 'move',
    targetFolderId,
    operationId,
    attempts: [{
      request: {
        operationId, attemptId, previewToken: 'old-preview', action: 'move',
        items: [
          { kind: 'folder', id: selectedFolderId },
          { kind: 'note', id: '55555555-5555-4555-8555-555555555555' },
        ],
        targetFolderId,
      },
      receipt: {
        operationId, attemptId, status: 'completed', recordedAt: '2026-11-01T10:00:00Z',
        items: [
          { kind: 'folder', id: selectedFolderId, status: 'succeeded' },
          { kind: 'note', id: '55555555-5555-4555-8555-555555555555', status: 'failed', message: '目标变化' },
        ],
      },
    }],
  }
}

describe('bulk operation dialog', () => {
  it('pauses previews while offline and keeps the selection available for reconnect', async () => {
    const bulkPreview = vi.fn()
    const api = { bulkPreview } as unknown as NativeNotesClient
    render(<BulkOperationDialog
      open
      action="recycle"
      selectedItems={[{ kind: 'note', id: '55555555-5555-4555-8555-555555555555' }]}
      folders={[]}
      api={api}
      online={false}
      storedOperation={null}
      onStoredOperationChange={vi.fn()}
      onClose={vi.fn()}
      onReceipt={vi.fn()}
    />)

    expect(await screen.findByText(/已断网，范围核对、目标操作和回执查询已暂停/)).toBeTruthy()
    expect((screen.getByRole('button', { name: '重新核对' }) as HTMLButtonElement).disabled).toBe(true)
    expect((screen.getByRole('button', { name: '确认回收' }) as HTMLButtonElement).disabled).toBe(true)
    expect(bulkPreview).not.toHaveBeenCalled()
  })

  it('retries only failed roots and preserves the reviewed move target', async () => {
    const user = userEvent.setup()
    const bulkPreview = vi.fn().mockResolvedValue({
      previewToken: 'retry-preview',
      items: [{
        kind: 'note', id: '55555555-5555-4555-8555-555555555555', name: '课堂笔记', path: [],
        folderCount: 0, noteCount: 1, members: [], status: 'ready',
      }],
      folderCount: 0, noteCount: 1, targetPath: [{ folderId: targetFolderId, name: '归档' }], canSubmit: true,
    })
    const bulkExecute = vi.fn().mockResolvedValue({
      operationId, attemptId: '66666666-6666-4666-8666-666666666666', status: 'completed',
      recordedAt: '2026-11-01T10:01:00Z',
      items: [{ kind: 'note', id: '55555555-5555-4555-8555-555555555555', status: 'succeeded' }],
    })
    const api = { bulkPreview, bulkExecute } as unknown as NativeNotesClient
    const operation = storedOperation()
    const onStoredOperationChange = vi.fn()
    const onReceipt = vi.fn()
    render(<BulkOperationDialog
      open
      action="move"
      selectedItems={operation.attempts[0]!.request.items}
      folders={[{ folderId: targetFolderId, parentFolderId: null, name: '归档', createdAt: '2026-11-01T10:00:00Z', updatedAt: '2026-11-01T10:00:00Z' }]}
      api={api}
      online
      storedOperation={operation}
      onStoredOperationChange={onStoredOperationChange}
      onClose={vi.fn()}
      onReceipt={onReceipt}
    />)

    const dialog = await screen.findByRole('dialog', { name: '批量操作结果' })
    await user.click(within(dialog).getByRole('button', { name: '重新核对失败项' }))
    await user.click(within(dialog).getByRole('button', { name: '核对当前目标' }))
    await within(dialog).findByText(/目标：归档/)
    expect(bulkPreview).toHaveBeenCalledWith({
      action: 'move',
      items: [{ kind: 'note', id: '55555555-5555-4555-8555-555555555555', newName: undefined }],
      targetFolderId,
    })
    await user.click(within(dialog).getByRole('button', { name: '确认重试失败项' }))
    await waitFor(() => expect(bulkExecute).toHaveBeenCalledTimes(1))
    expect(bulkExecute).toHaveBeenCalledWith(expect.objectContaining({
      operationId, action: 'move', targetFolderId,
      items: [{ kind: 'note', id: '55555555-5555-4555-8555-555555555555', newName: undefined }],
    }))
    expect(onReceipt).toHaveBeenCalledTimes(1)
  })

  it('queries the same receipt after reconnect and keeps HTTP 404 pending until explicitly closed', async () => {
    const user = userEvent.setup()
    const missing: StoredBulkOperation = {
      action: 'recycle', targetFolderId: null, operationId, attempts: [{
        request: {
          operationId, attemptId, previewToken: 'preview', action: 'recycle',
          items: [{ kind: 'note', id: '55555555-5555-4555-8555-555555555555' }],
          targetFolderId: null,
        },
        lookupState: 'pending',
      }],
    }
    const bulkReceipt = vi.fn().mockRejectedValue(new ApiError('回执暂未找到', -1, 404))
    const closeBulkAttempt = vi.fn().mockResolvedValue({
      operationId, attemptId, status: 'closed', items: [], recordedAt: '2026-11-01T10:02:00Z',
    })
    const bulkExecute = vi.fn()
    const api = { bulkReceipt, closeBulkAttempt, bulkExecute } as unknown as NativeNotesClient
    function Harness({ online }: { online: boolean }) {
      const [operation, setOperation] = React.useState<StoredBulkOperation>(missing)
      return <BulkOperationDialog
        open
        action="recycle"
        selectedItems={missing.attempts[0]!.request.items}
        folders={[]}
        api={api}
        online={online}
        storedOperation={operation}
        onStoredOperationChange={(value) => { if (value) setOperation(value) }}
        onClose={vi.fn()}
        onReceipt={() => undefined}
      />
    }
    const view = render(<Harness online={false} />)
    expect(bulkReceipt).not.toHaveBeenCalled()
    view.rerender(<Harness online />)
    const dialog = await screen.findByRole('dialog', { name: '批量操作结果' })
    expect(await within(dialog).findAllByText(/HTTP 404 的执行语义仍待核实/)).not.toHaveLength(0)
    expect(bulkReceipt).toHaveBeenCalledTimes(1)
    expect(bulkReceipt).toHaveBeenCalledWith(operationId, attemptId)
    expect(bulkExecute).not.toHaveBeenCalled()

    await user.click(within(dialog).getByRole('button', { name: '请求服务器关闭未记录的尝试' }))
    await waitFor(() => expect(closeBulkAttempt).toHaveBeenCalledWith(operationId, attemptId))
    await within(dialog).findByText('操作状态：尝试已关闭，服务器确认该尝试未执行')
    expect(bulkExecute).not.toHaveBeenCalled()
  })
})
