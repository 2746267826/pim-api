import { useEffect } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import type { BrowserRequestSession } from '@/api/client'
import { fetchEventStream } from '@/api/client'
import { notifyError, notifySuccess } from '@/lib/notify'
import { NOTIFICATION_CATEGORY_KEYS } from './categories'
import { notificationApi } from './api'
import { notificationDeviceId } from './device'
import { SseParser } from './sse'

interface NotificationRealtimeOptions {
  userId: string | null
  browserSession: BrowserRequestSession | null
  apiBase: string
}

interface HandoffAcceptedNotificationMessage {
  type: 'pim-notification-handoff-accepted'
  eventId: string
  deviceId: string
}

function isHandoffAcceptedNotificationMessage(
  value: unknown,
): value is HandoffAcceptedNotificationMessage {
  if (typeof value !== 'object' || value === null) return false
  const message = value as Record<string, unknown>
  return message.type === 'pim-notification-handoff-accepted' &&
    typeof message.eventId === 'string' &&
    typeof message.deviceId === 'string'
}

export function useNotificationRealtime({
  userId,
  browserSession,
  apiBase,
}: NotificationRealtimeOptions): void {
  const queryClient = useQueryClient()

  useEffect(() => {
    if (!userId || !browserSession) return
    const activeBrowserSession = browserSession

    const deviceId = notificationDeviceId()
    const controller = new AbortController()
    let stopped = false
    let terminalUnauthorized = false
    let hasReportedConnectionError = false
    let lastCursor: number | null = null
    const pendingDisplayReports = new Map<string, Promise<boolean>>()

    const refreshNotificationQueries = async () => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['notifications', 'list'] }),
        queryClient.invalidateQueries({ queryKey: ['notifications', 'deliveries'] }),
      ])
    }

    const postLocalPostAcceptedWithRetry = async (eventId: string) => {
      for (let attempt = 0; attempt < 3; attempt += 1) {
        try {
          await notificationApi.localPostAccepted(eventId, deviceId)
          return
        } catch (error) {
          const status = (error as { status?: number } | null)?.status ?? 0
          const transient = status === 0 || status === 408 || status === 429 || status >= 500
          if (!transient || attempt === 2) throw error
          await new Promise((resolve) => setTimeout(resolve, 200 * (attempt + 1)))
        }
      }
    }

    const reportDisplayedNotification = (eventId: string): Promise<boolean> => {
      const pending = pendingDisplayReports.get(eventId)
      if (pending) return pending

      const request = (async () => {
        try {
          const current = await notificationApi.get(eventId, deviceId)
          await postLocalPostAcceptedWithRetry(eventId)
          if (!current.isRead && !current.isDismissed && !current.isInvalidated &&
              !current.resolvedAt && !current.isDeviceSuppressed &&
              current.categoryKey !== NOTIFICATION_CATEGORY_KEYS.notesSummaryReady) {
            await notificationApi.markRead(eventId)
          }
          await refreshNotificationQueries()
          return true
        } catch (error) {
          return (error as { status?: number } | null)?.status === 404
        } finally {
          pendingDisplayReports.delete(eventId)
        }
      })()
      pendingDisplayReports.set(eventId, request)
      return request
    }

    const closeOpenNotifications = async (eventId?: string) => {
      try {
        if (!('serviceWorker' in navigator)) return
        const registration = await navigator.serviceWorker.getRegistration()
        if (!registration) return
        const openNotifications = await registration.getNotifications()
        for (const notification of openNotifications) {
          if (eventId && notification.data?.eventId !== eventId) continue
          notification.close()
        }
      } catch {
        // A Service Worker lookup failure must not interrupt or restart the SSE stream.
      }
    }

    const withdrawReadNotifications = async () => {
      try {
        if (!('serviceWorker' in navigator)) return
        const registration = await navigator.serviceWorker.getRegistration()
        if (!registration) return
        const openNotifications = await registration.getNotifications()
        await Promise.all(openNotifications.map(async (notification) => {
          const eventId = notification.data?.eventId
          if (typeof eventId !== 'string') return
          if (await reportDisplayedNotification(eventId)) notification.close()
        }))
      } catch {
        // A Service Worker lookup failure must not interrupt or restart the SSE stream.
      }
    }

    const handleServiceWorkerMessage = (event: MessageEvent<unknown>) => {
      if (!isHandoffAcceptedNotificationMessage(event.data) || event.data.deviceId !== deviceId) return
      void reportDisplayedNotification(event.data.eventId).then((reported) => {
        if (reported) return closeOpenNotifications(event.data.eventId)
      })
    }

    navigator.serviceWorker?.addEventListener('message', handleServiceWorkerMessage)

    async function runStream() {
      while (!stopped && !controller.signal.aborted && !terminalUnauthorized) {
        const parser = new SseParser()
        try {
          const query = lastCursor === null ? '' : `?after=${lastCursor}`
          const response = await fetchEventStream(`/api/v1/notifications/stream${query}`, {
            signal: controller.signal,
            headers: { 'X-Pim-Device-Id': deviceId },
            browserSession: activeBrowserSession,
          })
          if (!response.body) throw new Error('通知事件流没有响应内容')
          if (hasReportedConnectionError) {
            hasReportedConnectionError = false
            notifySuccess('通知实时连接已恢复')
          }
          await Promise.all([refreshNotificationQueries(), withdrawReadNotifications()])
          const reader = response.body.getReader()
          const decoder = new TextDecoder()
          while (!stopped) {
            const { value, done } = await reader.read()
            if (done) break
            for (const frame of parser.push(decoder.decode(value, { stream: true }))) {
              if (frame.event === 'notification-sync') {
                await Promise.all([refreshNotificationQueries(), withdrawReadNotifications()])
                continue
              }
              if (frame.event !== 'notification') continue
              try {
                const item = JSON.parse(frame.data) as { cursor?: number; title?: string }
                if (typeof item.cursor === 'number') lastCursor = item.cursor
                if (typeof item.title === 'string') notifySuccess(`新通知：${item.title}`)
              } catch {
                // A malformed event frame does not end the stream.
              }
              await refreshNotificationQueries()
            }
          }
        } catch (error) {
          if (stopped || controller.signal.aborted) break
          if ((error as { status?: number } | null)?.status === 401) {
            terminalUnauthorized = true
            notifyError('登录已过期，请重新登录后恢复通知实时同步')
            break
          }
          if (!hasReportedConnectionError) {
            hasReportedConnectionError = true
            notifyError('通知实时连接暂时中断，正在自动重连')
          }
        }

        if (!stopped && !controller.signal.aborted && !terminalUnauthorized) {
          await new Promise((resolve) => setTimeout(resolve, parser.retryMs))
        }
      }
    }

    void runStream()
    return () => {
      stopped = true
      controller.abort()
      navigator.serviceWorker?.removeEventListener('message', handleServiceWorkerMessage)
    }
  }, [apiBase, browserSession, queryClient, userId])
}
