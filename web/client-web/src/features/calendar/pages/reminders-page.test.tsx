// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { ReminderDelivery, ReminderResponse } from '../types'
import { RemindersPage } from './reminders-page'

const restore = vi.hoisted(() => vi.fn())
const queryState = vi.hoisted(() => ({
  data: [] as ReminderResponse[],
  deliveries: [] as ReminderDelivery[],
  isLoading: false,
}))

vi.mock('../queries', () => ({
  useReminders: () => queryState,
  useDeliveryLog: () => ({ data: queryState.deliveries }),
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
  queryState.deliveries = []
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

  it('filters 已错过 by the server isMissed field, not the local clock', async () => {
    const missed = reminder({
      id: 'baeb9b6b-4de3-4512-b4e3-2534335fff8b',
      title: '真正错过',
      isMissed: true,
      scheduledAt: '2020-01-01T03:36:55.000Z',
    })
    const delivered = reminder({
      id: 'b8949103-1100-47a8-9b1f-dfef73af7ada',
      title: '已记投递',
      isMissed: false,
      scheduledAt: '2020-01-02T06:38:00.000Z',
    })
    const ordinary = reminder({
      id: '225fdbd9-745a-4023-a027-dcb6a15f51db',
      title: '普通过期',
      isMissed: false,
      scheduledAt: '2020-01-03T03:36:55.000Z',
    })
    queryState.data = [missed, delivered, ordinary]
    queryState.deliveries = [{
      id: '476ce0b8-1a35-445b-b967-6a65365b0019',
      reminderId: delivered.id,
      channel: 'AndroidNotification',
      status: 'Created',
      payloadJson: '{}',
      createdAt: '2020-01-02T06:38:06.000Z',
      respondedAt: null,
    }]
    renderPage()

    const badge = (title: string) => within(screen.getByText(title).parentElement!).queryByText('已错过')
    expect(badge(missed.title)).toBeTruthy()
    expect(badge(delivered.title)).toBeNull()
    expect(badge(ordinary.title)).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '已错过' }))
    expect(badge(missed.title)).toBeTruthy()
    expect.soft(screen.queryByText(delivered.title)).toBeNull()
    expect.soft(screen.queryByText(ordinary.title)).toBeNull()

    await userEvent.click(screen.getByRole('radio', { name: '发送历史' }))
    expect(screen.getByText('Created')).toBeTruthy()
  })
})
