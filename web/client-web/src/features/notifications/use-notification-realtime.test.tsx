// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, renderHook, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import type { BrowserRequestSession } from '@/api/client'

const fixture = vi.hoisted(() => ({
  fetchEventStream: vi.fn(),
  getNotification: vi.fn(),
  localPostAccepted: vi.fn(),
  markRead: vi.fn(),
}))

vi.mock('@/api/client', () => ({ fetchEventStream: fixture.fetchEventStream }))
vi.mock('./api', () => ({
  notificationApi: {
    get: fixture.getNotification,
    localPostAccepted: fixture.localPostAccepted,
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

  it('reports a shown notification and withdraws it after the account-level state is reconciled', async () => {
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
    let streamController: ReadableStreamDefaultController<Uint8Array> | undefined
    fixture.fetchEventStream.mockResolvedValue(new Response(new ReadableStream<Uint8Array>({
      start(controller) { streamController = controller },
    })))
    fixture.getNotification.mockResolvedValue({
      isRead: true,
      isDismissed: false,
      isInvalidated: false,
      resolvedAt: null,
      isDeviceSuppressed: false,
    })
    fixture.localPostAccepted.mockResolvedValue({
      id: 'event-a',
      deviceId: 'browser-a',
      localPostAcceptedAt: '2026-12-29T00:00:00Z',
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
    expect(fixture.localPostAccepted).toHaveBeenCalledWith('event-a', 'browser-a')

    serviceWorker.dispatchEvent(new MessageEvent('message', {
      data: {
        type: 'pim-notification-handoff-accepted',
        eventId: 'event-a',
        deviceId: 'browser-a',
      },
    }))
    await waitFor(() => expect(fixture.localPostAccepted).toHaveBeenCalledTimes(2))
    expect(fixture.markRead).not.toHaveBeenCalled()

    serviceWorker.dispatchEvent(new MessageEvent('message', {
      data: {
        type: 'pim-notification-handoff-accepted',
        eventId: 'event-other-device',
        deviceId: 'windows-device',
      },
    }))
    expect(fixture.localPostAccepted).toHaveBeenCalledTimes(2)
    streamController?.close()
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
    let streamController: ReadableStreamDefaultController<Uint8Array> | undefined
    fixture.fetchEventStream.mockResolvedValue(new Response(new ReadableStream<Uint8Array>({
      start(controller) { streamController = controller },
    })))
    fixture.getNotification.mockResolvedValue({
      isRead: false,
      isDismissed: false,
      isInvalidated: false,
      resolvedAt: null,
      isDeviceSuppressed: false,
    })
    fixture.localPostAccepted.mockResolvedValue({
      id: 'event-background',
      deviceId: 'browser-a',
      localPostAcceptedAt: '2026-12-29T00:00:00Z',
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
    expect(fixture.localPostAccepted).toHaveBeenCalledWith('event-background', 'browser-a')
    await waitFor(() => expect(close).toHaveBeenCalledTimes(1))
    streamController?.close()
    unmount()
  })

  it('retries a transient local-post failure while the shown notification remains open', async () => {
    const serviceWorker = new EventTarget() as ServiceWorkerContainer
    const close = vi.fn()
    const registration = {
      getNotifications: vi.fn().mockResolvedValue([
        { data: { eventId: 'event-summary' }, close } as unknown as Notification,
      ]),
    } as unknown as ServiceWorkerRegistration
    Object.defineProperty(serviceWorker, 'getRegistration', {
      value: vi.fn().mockResolvedValue(registration),
    })
    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: serviceWorker,
    })
    let streamController: ReadableStreamDefaultController<Uint8Array> | undefined
    fixture.fetchEventStream.mockResolvedValue(new Response(new ReadableStream<Uint8Array>({
      start(controller) { streamController = controller },
    })))
    fixture.getNotification.mockResolvedValue({
      categoryKey: 'notes.summary_ready',
      isRead: false,
      isDismissed: false,
      isInvalidated: false,
      resolvedAt: null,
      isDeviceSuppressed: false,
    })
    fixture.localPostAccepted
      .mockRejectedValueOnce(Object.assign(new Error('暂时不可用'), { status: 503 }))
      .mockResolvedValue({
        id: 'event-summary',
        deviceId: 'browser-a',
        localPostAcceptedAt: '2026-12-29T00:00:00Z',
      })

    const { unmount } = renderHook(
      () => useNotificationRealtime({
        userId: 'user-a',
        browserSession,
        apiBase: 'http://localhost',
      }),
      { wrapper: createWrapper() },
    )

    await waitFor(() => expect(fixture.localPostAccepted).toHaveBeenCalledTimes(1))
    expect(close).not.toHaveBeenCalled()
    await waitFor(() => expect(fixture.localPostAccepted).toHaveBeenCalledTimes(2))
    await waitFor(() => expect(close).toHaveBeenCalledTimes(1))
    expect(fixture.markRead).not.toHaveBeenCalled()
    streamController?.close()
    unmount()
  })

  it('retries account mark-read after receipt acceptance while the SSE connection stays open', async () => {
    const serviceWorker = new EventTarget() as ServiceWorkerContainer
    const close = vi.fn()
    const registration = {
      getNotifications: vi.fn().mockResolvedValue([
        { data: { eventId: 'event-ordinary' }, close } as unknown as Notification,
      ]),
    } as unknown as ServiceWorkerRegistration
    Object.defineProperty(serviceWorker, 'getRegistration', {
      value: vi.fn().mockResolvedValue(registration),
    })
    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: serviceWorker,
    })

    let streamController: ReadableStreamDefaultController<Uint8Array> | undefined
    fixture.fetchEventStream.mockResolvedValue(new Response(new ReadableStream<Uint8Array>({
      start(controller) { streamController = controller },
    })))
    fixture.getNotification.mockResolvedValue({
      categoryKey: 'calendar.reminder_due',
      isRead: false,
      isDismissed: false,
      isInvalidated: false,
      resolvedAt: null,
      isDeviceSuppressed: false,
    })
    fixture.localPostAccepted.mockResolvedValue({
      id: 'event-ordinary',
      deviceId: 'browser-a',
      localPostAcceptedAt: '2026-12-29T00:00:00Z',
    })
    fixture.markRead
      .mockRejectedValueOnce(Object.assign(new Error('暂时不可用'), { status: 503 }))
      .mockResolvedValue({ id: 'event-ordinary', readAt: '2026-12-29T00:00:00Z' })

    const { unmount } = renderHook(
      () => useNotificationRealtime({
        userId: 'user-a',
        browserSession,
        apiBase: 'http://localhost',
      }),
      { wrapper: createWrapper() },
    )

    await waitFor(() => expect(fixture.localPostAccepted).toHaveBeenCalledTimes(1))
    await waitFor(() => expect(fixture.markRead).toHaveBeenCalledTimes(2), { timeout: 3000 })
    expect(fixture.localPostAccepted).toHaveBeenCalledTimes(1)
    await waitFor(() => expect(close).toHaveBeenCalledTimes(1))
    streamController?.close()
    unmount()
  })
})
