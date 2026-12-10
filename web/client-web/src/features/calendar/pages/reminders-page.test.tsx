// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReminderResponse } from '../types'
import { RemindersPage } from './reminders-page'

const restore = vi.hoisted(() => vi.fn())
const queryState = vi.hoisted(() => ({
  data: [] as ReminderResponse[],
  isLoading: false,
}))

vi.mock('../queries', () => ({
  useReminders: () => queryState,
  useDeliveryLog: () => ({ data: [] }),
  useReminderActions: () => ({
    snooze: { isPending: false, mutateAsync: vi.fn() },
    dismiss: { isPending: false, mutateAsync: vi.fn() },
    restore: { isPending: false, mutateAsync: restore },
    action: { isPending: false, mutateAsync: vi.fn() },
  }),
}))

function reminder(overrides: Partial<ReminderResponse>): ReminderResponse {
  return {
    id: '11111111-1111-4111-8111-111111111111',
    relatedObjectType: 'task',
    relatedObjectId: '22222222-2222-4222-8222-222222222222',
    title: '到期恢复',
    body: '',
    triggerReason: '',
    riskLevel: 'L1LowRiskAction',
    channels: ['AndroidNotification'],
    doNotDisturbStart: null,
    doNotDisturbEnd: null,
    scheduledAt: '2026-12-10T03:36:55.000Z',
    status: 'Open',
    isMissed: true,
    ...overrides,
  }
}

let client: QueryClient

function renderPage() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } })
  return render(
    <QueryClientProvider client={client}>
      <RemindersPage />
    </QueryClientProvider>,
  )
}

beforeEach(() => {
  queryState.data = []
  queryState.isLoading = false
  restore.mockReset()
  restore.mockResolvedValue(undefined)
})

afterEach(() => {
  cleanup()
  client?.clear()
})

describe('RemindersPage L06 restore', () => {
  it('renders the server isMissed flag and restores a dismissed row in place', async () => {
    const missed = reminder({ id: 'baeb9b6b-4de3-4512-b4e3-2534335fff8b', title: '三小时前' })
    const dismissed = reminder({
      id: 'dd6a6736-d900-4d41-b629-5b90e0a433fe',
      title: '历史忽略',
      status: 'Dismissed',
      isMissed: false,
      scheduledAt: '2026-12-10T06:38:00.000Z',
    })
    queryState.data = [missed, dismissed]
    renderPage()

    expect(screen.getByText('三小时前')).toBeTruthy()
    expect(screen.getAllByText('已错过').length).toBeGreaterThan(0)
    expect(screen.queryByText('历史忽略')).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '已忽略' }))
    expect(screen.getByText('历史忽略')).toBeTruthy()
    expect(screen.queryByText('三小时前')).toBeNull()
    await userEvent.click(screen.getByRole('button', { name: '恢复' }))
    expect(restore).toHaveBeenCalledWith(dismissed.id)
  })
})
