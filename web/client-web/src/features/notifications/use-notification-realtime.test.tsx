// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, renderHook, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { BrowserRequestSession } from '@/api/client'

const fixture = vi.hoisted(() => ({
  fetchEventStream: vi.fn(),
  getNotification: vi.fn(),
  markRead: vi.fn(),
}))

vi.mock('@/api/client', () => ({ fetchEventStream: fixture.fetchEventStream }))
vi.mock('./api', () => ({
  notificationApi: {
    get: fixture.getNotification,
    markRead: fixture.markRead,
  },
}))
vi.mock('./device', () => ({
  notificationDeviceId: () => 'browser-a',
}))
vi.mock('@/lib/notify', () => ({
  notifyError: vi.fn(),
  notifySuccess: vi.fn(),
}))

import { useNotificationRealtime } from './use-notification-realtime'

const browserSession: BrowserRequestSession = {
  server: 'http://localhost',
  isCurrent: () => true,
  invalidate: () => undefined,
}

function createWrapper() {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={client}>{children}</QueryClientProvider>
  }
}

describe('useNotificationRealtime', () => {
  let serviceWorkerDescriptor: PropertyDescriptor | undefined

  beforeEach(() => {
    vi.clearAllMocks()
    serviceWorkerDescriptor = Object.getOwnPropertyDescriptor(navigator, 'serviceWorker')
  })

  afterEach(() => {
    cleanup()
    if (serviceWorkerDescriptor) {
      Object.defineProperty(navigator, 'serviceWorker', serviceWorkerDescriptor)
    } else {
      Reflect.deleteProperty(navigator, 'serviceWorker')
    }
  })

  it('connects for an authenticated app session and stops after a terminal 401', async () => {
    fixture.fetchEventStream.mockRejectedValue(
      Object.assign(new Error('登录已过期'), { status: 401 }),
    )

    const { unmount } = renderHook(
      () => useNotificationRealtime({
        userId: 'user-a',
        browserSession,
        apiBase: 'http://localhost',
      }),
      { wrapper: createWrapper() },
    )

    await waitFor(() => expect(fixture.fetchEventStream).toHaveBeenCalledTimes(1))
    expect(fixture.fetchEventStream).toHaveBeenCalledWith(
      '/api/v1/notifications/stream',
      expect.objectContaining({ browserSession }),
    )
    unmount()
  })

  it('marks a shown notification read and withdraws it after account-level read', async () => {
    const serviceWorker = new EventTarget() as ServiceWorkerContainer
    const close = vi.fn()
    const registration = {
      getNotifications: vi.fn().mockResolvedValue([
        { data: { eventId: 'event-a' }, close } as unknown as Notification,
      ]),
    } as unknown as ServiceWorkerRegistration
    Object.defineProperty(serviceWorker, 'getRegistration', {
      value: vi.fn().mockResolvedValue(registration),
    })
    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: serviceWorker,
    })
    fixture.fetchEventStream.mockResolvedValue(new Response(new ReadableStream({
      start(controller) { controller.close() },
    })))
    fixture.getNotification.mockResolvedValue({
      isRead: true,
      isDismissed: false,
      isInvalidated: false,
      resolvedAt: null,
      isDeviceSuppressed: false,
    })
    fixture.markRead.mockResolvedValue({ id: 'event-a', readAt: '2026-12-29T00:00:00Z' })

    const { unmount } = renderHook(
      () => useNotificationRealtime({
        userId: 'user-a',
        browserSession,
        apiBase: 'http://localhost',
      }),
      { wrapper: createWrapper() },
    )

    await waitFor(() => expect(close).toHaveBeenCalledTimes(1))
    expect(fixture.getNotification).toHaveBeenCalledWith('event-a', 'browser-a')

    serviceWorker.dispatchEvent(new MessageEvent('message', {
      data: {
        type: 'pim-notification-displayed',
        eventId: 'event-a',
        deviceId: 'browser-a',
      },
    }))
    await waitFor(() => expect(fixture.markRead).toHaveBeenCalledWith('event-a'))

    serviceWorker.dispatchEvent(new MessageEvent('message', {
      data: {
        type: 'pim-notification-displayed',
        eventId: 'event-other-device',
        deviceId: 'windows-device',
      },
    }))
    expect(fixture.markRead).toHaveBeenCalledTimes(1)
    unmount()
  })

  it('reports an unread notification still open in the browser after the app reconnects', async () => {
    const serviceWorker = new EventTarget() as ServiceWorkerContainer
    const close = vi.fn()
    const registration = {
      getNotifications: vi.fn().mockResolvedValue([
        { data: { eventId: 'event-background' }, close } as unknown as Notification,
      ]),
    } as unknown as ServiceWorkerRegistration
    Object.defineProperty(serviceWorker, 'getRegistration', {
      value: vi.fn().mockResolvedValue(registration),
    })
    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: serviceWorker,
    })
    fixture.fetchEventStream.mockResolvedValue(new Response(new ReadableStream({
      start(controller) { controller.close() },
    })))
    fixture.getNotification.mockResolvedValue({
      isRead: false,
      isDismissed: false,
      isInvalidated: false,
      resolvedAt: null,
      isDeviceSuppressed: false,
    })
    fixture.markRead.mockResolvedValue({
      id: 'event-background',
      readAt: '2026-12-29T00:00:00Z',
    })

    const { unmount } = renderHook(
      () => useNotificationRealtime({
        userId: 'user-a',
        browserSession,
        apiBase: 'http://localhost',
      }),
      { wrapper: createWrapper() },
    )

    await waitFor(() => expect(fixture.markRead).toHaveBeenCalledWith('event-background'))
    await waitFor(() => expect(close).toHaveBeenCalledTimes(1))
    unmount()
  })
})
