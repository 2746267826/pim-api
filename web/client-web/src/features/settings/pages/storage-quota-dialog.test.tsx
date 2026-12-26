// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'

const api = vi.hoisted(() => ({ get: vi.fn(), put: vi.fn(), success: vi.fn() }))
vi.mock('@/api/client', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/api/client')>()
  return { ...actual, apiGet: api.get, apiPut: api.put }
})
vi.mock('@/lib/notify', () => ({ notifySuccess: api.success, notifyError: vi.fn() }))

import { StorageQuotaDialog } from './storage-quota-dialog'

const GIB = 1024 ** 3
const target = { id: 'user-a', username: 'learner', displayName: '学习账号' }
const usage = {
  usedBytes: 11 * GIB,
  quotaBytes: 20 * GIB,
  remainingBytes: 9 * GIB,
  reservedBytes: GIB / 2,
  allocatableBytes: 8.5 * GIB,
  objectCount: 12,
  objectQuota: 100_000,
  revision: 2,
  refreshedAt: '2026-12-26T08:00:00Z',
  breakdown: {
    fileBytes: 10 * GIB, noteBytes: GIB, recycledBytes: 0, shareBytes: 0,
    sharedBytes: 0, transferBytes: 0, legacyNoteBytes: 0, otherBytes: 0,
  },
  verificationIssue: null,
}

function account(overrides: Partial<typeof usage> = {}) {
  return { userId: target.id, accountName: target.displayName, usage: { ...usage, ...overrides } }
}

function operation(usageValue: typeof usage, operationApplied: boolean) {
  return { usage: usageValue, operationApplied }
}

function renderDialog(onSaved = vi.fn(), onClose = vi.fn()) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
  render(
    <QueryClientProvider client={client}>
      <StorageQuotaDialog target={target} administratorId="admin-a" server="https://pim.example/"
        onSaved={onSaved} onOpenChange={onClose} />
    </QueryClientProvider>,
  )
  return { client, onSaved, onClose }
}

describe('管理员逐账号存储额度', () => {
  beforeEach(() => {
    sessionStorage.clear()
    api.get.mockReset().mockResolvedValue(account())
    api.put.mockReset().mockResolvedValue(operation({ ...usage, quotaBytes: 10 * GIB }, true))
    api.success.mockReset()
  })

  afterEach(() => cleanup())

  it('下调到已用加预留以下时先显示影响并要求确认，再保存完整核对快照', async () => {
    const { onSaved, onClose } = renderDialog()
    const input = await screen.findByLabelText('账号额度（GiB）')
    expect(screen.getByText('已核实用量')).toBeTruthy()
    expect(screen.getByText('有效预留')).toBeTruthy()
    expect((input as HTMLInputElement).value).toBe('20')

    fireEvent.change(input, { target: { value: '10' } })
    const confirmation = screen.getByLabelText(/目标额度低于已用内容与有效预留合计/)
    const save = screen.getByRole('button', { name: '保存额度' }) as HTMLButtonElement
    expect(save.disabled).toBe(true)
    await userEvent.click(confirmation)
    expect(save.disabled).toBe(false)
    await userEvent.click(save)

    expect(api.put).toHaveBeenCalledOnce()
    expect(api.put.mock.calls[0][0]).toBe('/api/v1/admin/users/user-a/storage')
    expect(api.put.mock.calls[0][1]).toMatchObject({
      expectedRevision: 2,
      expectedQuotaBytes: 20 * GIB,
      expectedUsedBytes: 11 * GIB,
      expectedReservedBytes: GIB / 2,
      expectedObjectCount: 12,
      expectedObjectQuota: 100_000,
      quotaBytes: 10 * GIB,
      unlimited: false,
      confirmPause: true,
    })
    expect(api.put.mock.calls[0][1].operationId).toEqual(expect.any(String))
    expect(onSaved).toHaveBeenCalledOnce()
    expect(onClose).toHaveBeenCalledWith(false)
  })

  it('回执不确定时先查询原操作，不重复发送额度保存', async () => {
    const applied = { ...usage, quotaBytes: 18 * GIB }
    api.put.mockRejectedValueOnce(new TypeError('network interrupted'))
    api.get.mockImplementation(async (path: string) => path.includes('/operations/')
      ? operation(applied, true)
      : account())
    const { onSaved, onClose } = renderDialog()
    const input = await screen.findByLabelText('账号额度（GiB）')
    fireEvent.change(input, { target: { value: '18' } })
    await userEvent.click(screen.getByRole('button', { name: '保存额度' }))

    expect(api.put).toHaveBeenCalledOnce()
    expect(api.get).toHaveBeenCalledTimes(2)
    expect(api.get.mock.calls[1][0]).toMatch(/\/storage\/operations\//)
    expect(api.get.mock.calls[1][0]).toContain(api.put.mock.calls[0][1].operationId)
    expect(onSaved).toHaveBeenCalledOnce()
    expect(onClose).toHaveBeenCalledWith(false)
  })

  it('并发用量变化后保留输入并显示最新用量，等待管理员重新确认', async () => {
    const latest = { ...usage, usedBytes: 12 * GIB, reservedBytes: GIB, allocatableBytes: 7 * GIB, revision: 3 }
    api.put.mockRejectedValueOnce(new Error('usage changed'))
    api.get.mockImplementation(async (path: string) => path.includes('/operations/')
      ? operation(latest, false)
      : account())
    renderDialog()
    const input = await screen.findByLabelText('账号额度（GiB）')
    fireEvent.change(input, { target: { value: '10' } })
    await userEvent.click(screen.getByLabelText(/目标额度低于已用内容与有效预留合计/))
    await userEvent.click(screen.getByRole('button', { name: '保存额度' }))

    expect((input as HTMLInputElement).value).toBe('10')
    expect(screen.getByText('12.00 GiB')).toBeTruthy()
    expect(screen.getByText('本次额度变更未生效。用量和预留已更新，请核对后重新确认。')).toBeTruthy()
    expect((screen.getByLabelText(/目标额度低于已用内容与有效预留合计/) as HTMLInputElement).checked).toBe(false)
    expect((screen.getByRole('button', { name: '保存额度' }) as HTMLButtonElement).disabled).toBe(true)
    expect(api.put).toHaveBeenCalledOnce()
  })

  it('以足够精度回显非整 GiB 额度并保持未修改状态', async () => {
    api.get.mockResolvedValue(account({ quotaBytes: 2 * GIB + 123_456_789 }))
    renderDialog()
    const input = await screen.findByLabelText('账号额度（GiB）')
    expect((input as HTMLInputElement).value).toBe('2.114978094585')
    expect((screen.getByRole('button', { name: '保存额度' }) as HTMLButtonElement).disabled).toBe(true)
    expect(api.put).not.toHaveBeenCalled()
  })
})
