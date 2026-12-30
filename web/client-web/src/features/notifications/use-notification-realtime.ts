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
    const pendingReconciliation = new Set<string>()
    const acceptedReceipts = new Set<string>()
    const retryAttempts = new Map<string, number>()
    const retryTimers = new Map<string, ReturnType<typeof setTimeout>>()

    const refreshNotificationQueries = async () => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['notifications', 'list'] }),
        queryClient.invalidateQueries({ queryKey: ['notifications', 'deliveries'] }),
      ])
    }

    const isTransientFailure = (error: unknown) => {
      const status = (error as { status?: number } | null)?.status ?? 0
      return status === 0 || status === 408 || status === 429 || status >= 500
    }

    const forgetPendingReconciliation = (eventId: string) => {
      pendingReconciliation.delete(eventId)
      acceptedReceipts.delete(eventId)
      retryAttempts.delete(eventId)
      const timer = retryTimers.get(eventId)
      if (timer !== undefined) clearTimeout(timer)
      retryTimers.delete(eventId)
    }

    const scheduleReconciliationRetry = (eventId: string) => {
      if (stopped || retryTimers.has(eventId)) return
      const attempt = retryAttempts.get(eventId) ?? 0
      retryAttempts.set(eventId, attempt + 1)
      const delay = Math.min(30_000, 500 * 2 ** Math.min(attempt, 6))
      const timer = setTimeout(() => {
        retryTimers.delete(eventId)
        void reportDisplayedNotification(eventId).then((reported) => {
          if (reported) return closeOpenNotifications(eventId)
        })
      }, delay)
      retryTimers.set(eventId, timer)
    }

    const reportDisplayedNotification = (eventId: string): Promise<boolean> => {
      const pending = pendingDisplayReports.get(eventId)
      if (pending) return pending
      pendingReconciliation.add(eventId)

      const request = (async () => {
        try {
          const current = await notificationApi.get(eventId, deviceId)
          if (!acceptedReceipts.has(eventId)) {
            await notificationApi.localPostAccepted(eventId, deviceId)
            acceptedReceipts.add(eventId)
          }
          if (!current.isRead && !current.isDismissed && !current.isInvalidated &&
              !current.resolvedAt && !current.isDeviceSuppressed &&
              current.categoryKey !== NOTIFICATION_CATEGORY_KEYS.notesSummaryReady) {
            await notificationApi.markRead(eventId)
          }
          await refreshNotificationQueries()
          forgetPendingReconciliation(eventId)
          return true
        } catch (error) {
          if ((error as { status?: number } | null)?.status === 404) {
            forgetPendingReconciliation(eventId)
            return true
          }
          if (isTransientFailure(error)) scheduleReconciliationRetry(eventId)
          return false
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

    const reconcileOpenNotifications = async () => {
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

    const retryPendingReconciliation = () => {
      for (const eventId of pendingReconciliation) {
        const timer = retryTimers.get(eventId)
        if (timer !== undefined) {
          clearTimeout(timer)
          retryTimers.delete(eventId)
        }
        void reportDisplayedNotification(eventId).then((reported) => {
          if (reported) return closeOpenNotifications(eventId)
        })
      }
    }

    const handlePageResume = () => {
      retryPendingReconciliation()
      void reconcileOpenNotifications()
    }

    const handleVisibilityChange = () => {
      if (document.visibilityState === 'visible') handlePageResume()
    }

    const handleServiceWorkerMessage = (event: MessageEvent<unknown>) => {
      const message = event.data
      if (!isHandoffAcceptedNotificationMessage(message) || message.deviceId !== deviceId) return
      void reportDisplayedNotification(message.eventId).then((reported) => {
        if (reported) return closeOpenNotifications(message.eventId)
      })
    }

    navigator.serviceWorker?.addEventListener('message', handleServiceWorkerMessage)
    window.addEventListener('pageshow', handlePageResume)
    document.addEventListener('visibilitychange', handleVisibilityChange)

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
          await Promise.all([
            refreshNotificationQueries(),
            reconcileOpenNotifications(),
            Promise.resolve(retryPendingReconciliation()),
          ])
          const reader = response.body.getReader()
          const decoder = new TextDecoder()
          while (!stopped) {
            const { value, done } = await reader.read()
            if (done) break
            for (const frame of parser.push(decoder.decode(value, { stream: true }))) {
              if (frame.event === 'notification-sync') {
                await Promise.all([
                  refreshNotificationQueries(),
                  reconcileOpenNotifications(),
                  Promise.resolve(retryPendingReconciliation()),
                ])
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
      for (const timer of retryTimers.values()) clearTimeout(timer)
      retryTimers.clear()
      navigator.serviceWorker?.removeEventListener('message', handleServiceWorkerMessage)
      window.removeEventListener('pageshow', handlePageResume)
      document.removeEventListener('visibilitychange', handleVisibilityChange)
    }
  }, [apiBase, browserSession, queryClient, userId])
}
