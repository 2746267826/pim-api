import { useEffect, useMemo, useRef, useState } from 'react'
import { Link } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Bell, BellRing, CheckCheck, RefreshCw, Send, Trash2, Wifi, WifiOff } from 'lucide-react'
import {
  Button,
  Card,
  CardSubtitle,
  CardTitle,
  EmptyState,
  InlineAlert,
  PageHeader,
  Skeleton,
  StatusBadge,
  Switch,
} from '@/components/ui'
import { fetchEventStream } from '@/api/client'
import { formatTime } from '@/lib/datetime'
import { notifyError, notifySuccess } from '@/lib/notify'
import { cn } from '@/lib/utils'
import {
  notificationApi,
  type NotificationDelivery,
  type NotificationItem,
  type NotificationList,
  type NotificationPreferences,
} from './api'
import { notificationDeviceId } from './device'
import { retryDeliveryMessage } from './delivery-status'
import {
  filterNotificationsByCategory,
  notificationCategoryKey,
  notificationCategoryLabel,
} from './categories'
import { SseParser } from './sse'

const DEFAULT_PREFERENCES: Omit<NotificationPreferences, 'updatedAt'> = {
  inAppEnabled: true,
  pushEnabled: true,
  taskCompleted: true,
  noteTranscriptionCompleted: true,
  noteDerivedCompleted: true,
  calendarReminder: true,
  categories: {
    'notes.summary_ready': true,
    'notes.transcription_attention': true,
    'notes.organizing_review': true,
    'uploads.attention_digest': true,
    'calendar.task_completed': true,
    'calendar.reminder_due': true,
    'ai.usage.limit_reminder': true,
  },
}

type PreferenceToggleKey = 'inAppEnabled' | 'pushEnabled'

export function notificationDetailHref(detailUrl: string, notificationId: string): string {
  try {
    const target = new URL(detailUrl, window.location.origin)
    if (target.origin !== window.location.origin) return '/settings/notifications'
    target.searchParams.set('notificationId', notificationId)
    return `${target.pathname}${target.search}${target.hash}`
  } catch {
    return '/settings/notifications'
  }
}

const PREFERENCE_ROWS: Array<{
  key: PreferenceToggleKey
  title: string
  description: string
}> = [
  { key: 'inAppEnabled', title: '本设备通知中心', description: '只显示在当前浏览器的通知中心' },
  { key: 'pushEnabled', title: '本设备系统通知', description: '允许当前浏览器接收系统通知' },
]

const CATEGORY_ROWS = [
  ['notes.summary_ready', '总结可读', '本设备接收可阅读的总结完成通知'],
  ['notes.transcription_attention', '转写需处理', '本设备接收转写失败或停止通知'],
  ['notes.organizing_review', '整理需复核', '本设备接收整理结果待比较通知'],
  ['uploads.attention_digest', '上传需关注', '本设备接收后台上传问题汇总通知'],
  ['calendar.task_completed', '任务完成', '本设备接收任务完成通知'],
  ['calendar.reminder_due', '日历提醒', '本设备接收日历提醒通知'],
  ['ai.usage.limit_reminder', 'AI 用量提醒', '本设备接收服务连接用量阈值提醒'],
] as const

function base64UrlBytes(value: string): Uint8Array<ArrayBuffer> {
  const normalized = value.replace(/-/g, '+').replace(/_/g, '/')
  const padded = normalized + '='.repeat((4 - (normalized.length % 4)) % 4)
  const binary = atob(padded)
  const bytes = new Uint8Array(binary.length)
  for (let index = 0; index < binary.length; index++)
    bytes[index] = binary.charCodeAt(index)
  return bytes
}

function pushSupported(): boolean {
  return (
    typeof window !== 'undefined' &&
    'serviceWorker' in navigator &&
    'PushManager' in window &&
    'Notification' in window
  )
}

function statusTone(status: string) {
  if (status === 'Delivered') return 'ok' as const
  if (status === 'Pending' || status === 'Retrying' || status === 'Processing') return 'info' as const
  if (status === 'DeadLetter') return 'crit' as const
  return 'warn' as const
}

function errorText(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback
}

export function NotificationsSettingsPage() {
  const qc = useQueryClient()
  const currentDeviceId = notificationDeviceId()
  const capabilities = useQuery({
    queryKey: ['notifications', 'capabilities'],
    queryFn: notificationApi.capabilities,
  })
  const preferences = useQuery({
    queryKey: ['notifications', 'preferences', currentDeviceId],
    queryFn: () => notificationApi.preferences(currentDeviceId),
  })
  const subscriptions = useQuery({
    queryKey: ['notifications', 'subscriptions'],
    queryFn: notificationApi.subscriptions,
  })
  const notifications = useQuery({
    queryKey: ['notifications', 'list'],
    queryFn: () => notificationApi.list(50),
  })
  const deliveries = useQuery({
    queryKey: ['notifications', 'deliveries'],
    queryFn: () => notificationApi.deliveries(50),
  })

  const [preferenceState, setPreferenceState] = useState(DEFAULT_PREFERENCES)
  const [categoryState, setCategoryState] = useState<Record<string, boolean>>(DEFAULT_PREFERENCES.categories ?? {})
  const [pushBusy, setPushBusy] = useState(false)
  const [sseActive, setSseActive] = useState(false)
  const [sseStatus, setSseStatus] = useState<'idle' | 'connecting' | 'live' | 'error'>('idle')
  const [sseUnauthorized, setSseUnauthorized] = useState(false)
  const [categoryFilter, setCategoryFilter] = useState<string | null>(null)
  const preferenceSaveChain = useRef<Promise<unknown>>(Promise.resolve())
  const preferenceVersions = useRef(new Map<string, number>())
  const hydratedDevice = useRef<string | null>(null)

  useEffect(() => {
    if (!preferences.data) return
    // Hydrate from the server only once per device. Later mutation responses may
    // not include edits that are still queued locally, so they must not overwrite
    // a newer switch the user already flipped.
    if (hydratedDevice.current === currentDeviceId) return
    hydratedDevice.current = currentDeviceId
    setPreferenceState({
      inAppEnabled: preferences.data.inAppEnabled,
      pushEnabled: preferences.data.pushEnabled,
      taskCompleted: preferences.data.taskCompleted,
      noteTranscriptionCompleted: preferences.data.noteTranscriptionCompleted,
      noteDerivedCompleted: preferences.data.noteDerivedCompleted,
      calendarReminder: preferences.data.calendarReminder,
    })
    setCategoryState({ ...DEFAULT_PREFERENCES.categories, ...(preferences.data.categories ?? {}) })
  }, [preferences.data, currentDeviceId])

  const savePreferences = useMutation({
    mutationFn: (next: Partial<typeof DEFAULT_PREFERENCES>) =>
      notificationApi.updatePreferences(next, currentDeviceId),
    onSuccess: (data) => {
      qc.setQueryData(['notifications', 'preferences', currentDeviceId], data)
      notifySuccess('通知偏好已保存')
    },
    onError: (error) => notifyError(errorText(error, '保存通知偏好失败')),
  })

  const testNotification = useMutation({
    mutationFn: notificationApi.test,
    onSuccess: async (data) => {
      if (data.enqueued) {
        notifySuccess(data.message)
        await Promise.all([
          qc.invalidateQueries({ queryKey: ['notifications', 'list'] }),
          qc.invalidateQueries({ queryKey: ['notifications', 'deliveries'] }),
        ])
      } else {
        notifyError(data.message)
      }
    },
    onError: (error) => notifyError(errorText(error, '发送测试通知失败')),
  })

  const revoke = useMutation({
    mutationFn: notificationApi.revoke,
    onSuccess: async () => {
      notifySuccess('推送订阅已撤销')
      await qc.invalidateQueries({ queryKey: ['notifications', 'subscriptions'] })
    },
    onError: (error) => notifyError(errorText(error, '撤销推送订阅失败')),
  })

  const retryDelivery = useMutation({
    mutationFn: notificationApi.retryDelivery,
    onSuccess: async (data) => {
      notifySuccess(retryDeliveryMessage(data.status))
      await qc.invalidateQueries({ queryKey: ['notifications', 'deliveries'] })
    },
    onError: (error) => notifyError(errorText(error, '重试投递失败')),
  })

  const markAllRead = useMutation({
    mutationFn: notificationApi.markAllRead,
    onSuccess: async (data) => {
      notifySuccess(`已标记 ${data.updated} 条通知为已读`)
      await qc.invalidateQueries({ queryKey: ['notifications', 'list'] })
    },
    onError: (error) => notifyError(errorText(error, '标记已读失败')),
  })

  const markRead = useMutation({
    mutationFn: notificationApi.markRead,
    onSuccess: async () => qc.invalidateQueries({ queryKey: ['notifications', 'list'] }),
    onError: (error) => notifyError(errorText(error, '标记已读失败')),
  })

  const markClicked = useMutation({
    mutationFn: notificationApi.clicked,
    onSuccess: async () => {
      await qc.invalidateQueries({ queryKey: ['notifications', 'list'] })
    },
  })

  useEffect(() => {
    if (!sseActive) return
    const controller = new AbortController()
    let stopped = false
    let lastCursor: number | null =
      qc.getQueryData<NotificationList>(['notifications', 'list'])?.items[0]?.cursor ?? null
    let refreshedOnConnect = false
    let terminalUnauthorized = false
    setSseStatus('connecting')
    setSseUnauthorized(false)

    async function run() {
      while (!stopped && !controller.signal.aborted) {
        const parser = new SseParser()
        try {
          const query = lastCursor === null ? '' : `?after=${lastCursor}`
          const response = await fetchEventStream(`/api/v1/notifications/stream${query}`, {
            signal: controller.signal,
            headers: { 'X-Pim-Device-Id': currentDeviceId },
          })
          if (!response.ok || !response.body) throw new Error('事件流连接失败')
          setSseStatus('live')
          if (!refreshedOnConnect) {
            refreshedOnConnect = true
            await qc.invalidateQueries({ queryKey: ['notifications', 'list'] })
          }
          const reader = response.body.getReader()
          const decoder = new TextDecoder()
          while (!stopped) {
            const { value, done } = await reader.read()
            if (done) break
            for (const frame of parser.push(decoder.decode(value, { stream: true }))) {
              if (frame.event === 'notification-sync') {
                await Promise.all([
                  qc.invalidateQueries({ queryKey: ['notifications', 'list'] }),
                  qc.invalidateQueries({ queryKey: ['notifications', 'deliveries'] }),
                ])
                continue
              }
              if (frame.event !== 'notification') continue
              try {
                const item = JSON.parse(frame.data) as NotificationItem
                lastCursor = item.cursor
                notifySuccess(`新通知：${item.title}`)
                await Promise.all([
                  qc.invalidateQueries({ queryKey: ['notifications', 'list'] }),
                  qc.invalidateQueries({ queryKey: ['notifications', 'deliveries'] }),
                ])
              } catch {
                // 单帧损坏不应终止实时通道。
              }
            }
          }
          if (!stopped && !controller.signal.aborted) {
            await new Promise((resolve) => setTimeout(resolve, parser.retryMs))
          }
        } catch (error) {
          if (stopped || controller.signal.aborted) break
          // 认证已经终结（统一刷新失败并清理了会话）：继续每 3 秒重连只会重复
          // 发送同一个过期凭据，直接停下，等用户重新登录或手动开启。
          if ((error as { status?: number } | null)?.status === 401) {
            terminalUnauthorized = true
            setSseStatus('error')
            setSseUnauthorized(true)
            break
          }
          setSseStatus('error')
          await new Promise((resolve) => setTimeout(resolve, parser.retryMs))
        }
      }
      if (!stopped && !terminalUnauthorized) setSseStatus('idle')
    }

    void run()
    return () => {
      stopped = true
      controller.abort()
      setSseStatus('idle')
    }
  }, [sseActive, qc, currentDeviceId])

  const activeSubscriptions = useMemo(
    () => (subscriptions.data ?? []).filter((item) => item.status === 'Active'),
    [subscriptions.data],
  )
  const currentDeviceSubscriptions = useMemo(
    () => activeSubscriptions.filter((item) => item.deviceId === currentDeviceId),
    [activeSubscriptions, currentDeviceId],
  )
  const unread = notifications.data?.unreadCount ?? 0
  const webPushReady = capabilities.data?.webPushConfigured === true
  const supported = pushSupported()

  async function enablePush() {
    if (!capabilities.data?.webPushPublicKey) {
      notifyError('服务端未配置 Web Push，无法启用浏览器推送')
      return
    }
    if (!supported) {
      notifyError('当前浏览器不支持 Web Push')
      return
    }
    setPushBusy(true)
    try {
      const permission = await Notification.requestPermission()
      if (permission !== 'granted') {
        await notificationApi.updatePreferences({ systemPermissionGranted: false }, currentDeviceId)
        notifyError('浏览器未授予通知权限')
        return
      }
      await notificationApi.updatePreferences({ systemPermissionGranted: true }, currentDeviceId)
      const registration = await navigator.serviceWorker.register('/push-sw.js')
      const existing = await registration.pushManager.getSubscription()
      const subscription =
        existing ??
        (await registration.pushManager.subscribe({
          userVisibleOnly: true,
          applicationServerKey: base64UrlBytes(capabilities.data.webPushPublicKey),
        }))
      const json = subscription.toJSON()
      if (!json.endpoint || !json.keys?.p256dh || !json.keys.auth) {
        throw new Error('浏览器未返回完整订阅密钥')
      }
      await notificationApi.subscribe({
        deviceId: currentDeviceId,
        channel: 'WebPush',
        endpoint: json.endpoint,
        keys: { p256dh: json.keys.p256dh, auth: json.keys.auth },
      })
      notifySuccess('浏览器推送已启用')
      await qc.invalidateQueries({ queryKey: ['notifications', 'subscriptions'] })
    } catch (error) {
      notifyError(errorText(error, '启用浏览器推送失败'))
    } finally {
      setPushBusy(false)
    }
  }

  async function disablePush() {
    setPushBusy(true)
    try {
      const registration = await navigator.serviceWorker.getRegistration()
      const subscription = await registration?.pushManager.getSubscription()
      await subscription?.unsubscribe()
      const currentDevice = currentDeviceId
      for (const item of activeSubscriptions.filter((value) => value.deviceId === currentDevice)) {
        await notificationApi.revoke(item.id)
      }
      notifySuccess('浏览器推送已关闭')
      await qc.invalidateQueries({ queryKey: ['notifications', 'subscriptions'] })
    } catch (error) {
      notifyError(errorText(error, '关闭浏览器推送失败'))
    } finally {
      setPushBusy(false)
    }
  }

  function updatePreference(key: PreferenceToggleKey, checked: boolean) {
    const previous = preferenceState[key]
    setPreferenceState((current) => ({ ...current, [key]: checked }))
    const version = (preferenceVersions.current.get(key) ?? 0) + 1
    preferenceVersions.current.set(key, version)
    // 只发送变化的键，并把写入串行化：快速连点不会让旧快照覆盖新值，
    // 服务端也只需按字段合并。
    preferenceSaveChain.current = preferenceSaveChain.current
      .catch(() => undefined)
      .then(() => savePreferences.mutateAsync({ [key]: checked }))
      .catch(() => {
        // 保存失败时只回滚这一项；若用户此刻已经再次切换到别的值，则保留用户选择。
        setPreferenceState((current) =>
          preferenceVersions.current.get(key) === version
            ? { ...current, [key]: previous }
            : current)
      })
  }

  function updateCategoryPreference(categoryKey: string, checked: boolean) {
    const previous = categoryState[categoryKey] ?? true
    setCategoryState((current) => ({ ...current, [categoryKey]: checked }))
    const versionKey = 'category:' + categoryKey
    const version = (preferenceVersions.current.get(versionKey) ?? 0) + 1
    preferenceVersions.current.set(versionKey, version)
    preferenceSaveChain.current = preferenceSaveChain.current
      .catch(() => undefined)
      .then(() => savePreferences.mutateAsync({ categories: { [categoryKey]: checked } }))
      .catch(() => {
        setCategoryState((current) =>
          preferenceVersions.current.get(versionKey) === version
            ? { ...current, [categoryKey]: previous }
            : current)
      })
  }

  const availableCategories = useMemo(() => {
    const keys = new Set<string>()
    for (const item of notifications.data?.items ?? []) {
      keys.add(notificationCategoryKey(item.type))
    }
    return [...keys]
  }, [notifications.data])

  const visibleNotifications = useMemo(
    () => filterNotificationsByCategory(notifications.data?.items ?? [], categoryFilter),
    [notifications.data, categoryFilter],
  )

  return (
    <div>
      <PageHeader
        title="通知"
        subtitle="站内通知、浏览器推送与可见的失败重试"
        actions={
          <div className="flex flex-wrap gap-2">
            <Button
              variant="secondary"
              size="sm"
              loading={testNotification.isPending}
              onClick={() => testNotification.mutate()}
            >
              <Send className="size-4" aria-hidden /> 发送测试通知
            </Button>
            <Button
              variant={sseActive ? 'danger' : 'primary'}
              size="sm"
              onClick={() => setSseActive((value) => !value)}
            >
              {sseActive ? <WifiOff className="size-4" aria-hidden /> : <Wifi className="size-4" aria-hidden />}
              {sseActive ? '停止实时接收' : '开始实时接收'}
            </Button>
          </div>
        }
      />

      <div className="max-w-[980px] space-y-4">
        {!webPushReady && (
          <InlineAlert tone="info" title="推送通道安全降级">
            服务端未配置 Web Push 提供方（VAPID）。站内通知与 SSE 实时事件流仍然可用；浏览器推送会显示为跳过，不会反复重试。
          </InlineAlert>
        )}
        {sseStatus === 'error' && (
          <InlineAlert tone="warn" title="实时通道暂时断开">
            {sseUnauthorized
              ? '登录已过期，已停止重连；请重新登录后再开启实时接收。'
              : '正在自动重连；站内通知仍可通过刷新查看。'}
          </InlineAlert>
        )}

        <Card className="p-4">
          <CardTitle className="flex items-center gap-2">
            <Bell className="size-4 text-primary" aria-hidden /> 通知偏好
          </CardTitle>
          <CardSubtitle className="mt-1">
            站内通知为账号级；浏览器推送与类别开关按当前设备保存，只影响本设备。
          </CardSubtitle>
          {preferences.isLoading ? (
            <div className="mt-3 space-y-2">
              {Array.from({ length: 3 }, (_, index) => <Skeleton key={index} className="h-10" />)}
            </div>
          ) : (
            <div className="mt-2 divide-y divide-divider">
              {PREFERENCE_ROWS.map((row) => (
                <div key={row.key} className="flex items-center gap-4 py-3">
                  <div className="min-w-0 flex-1">
                    <label htmlFor={`notification-pref-${row.key}`} className="text-[13px] text-text-1">
                      {row.title}
                    </label>
                    <div className="text-xs text-text-3">{row.description}</div>
                  </div>
                  <Switch
                    id={`notification-pref-${row.key}`}
                    checked={preferenceState[row.key]}
                    onCheckedChange={(checked) => updatePreference(row.key, checked)}
                  />
                </div>
              ))}
              {CATEGORY_ROWS.map(([key, title, description]) => (
                <div key={key} className="flex items-center gap-4 py-3">
                  <div className="min-w-0 flex-1">
                    <label htmlFor={`notification-category-${key}`} className="text-[13px] text-text-1">
                      {title}
                    </label>
                    <div className="text-xs text-text-3">{description}</div>
                  </div>
                  <Switch
                    id={`notification-category-${key}`}
                    checked={categoryState[key] ?? true}
                    onCheckedChange={(checked) => updateCategoryPreference(key, checked)}
                  />
                </div>
              ))}
            </div>
          )}
        </Card>

        <div className="grid gap-4 lg:grid-cols-2">
          <Card className="p-4">
            <CardTitle className="flex items-center gap-2">
              <BellRing className="size-4 text-primary" aria-hidden /> 浏览器推送
            </CardTitle>
            <CardSubtitle className="mt-1">
              需要 HTTPS（或 localhost）与浏览器通知权限。Android FCM / Windows WNS 不由本 Web 入口验证。
            </CardSubtitle>
            <div className="mt-3 space-y-2 text-xs text-text-3">
              <div>当前浏览器：{supported ? '支持 Web Push' : '不支持 Web Push'}</div>
              <div>服务端通道：{webPushReady ? '已配置' : '未配置（安全降级）'}</div>
              <div>实时通道：{sseActive ? (sseStatus === 'live' ? 'SSE 已连接' : 'SSE 连接中') : '未开启'}</div>
            </div>
            {currentDeviceSubscriptions.length > 0 ? (
              <Button
                className="mt-3"
                variant="secondary"
                size="sm"
                loading={pushBusy}
                onClick={() => void disablePush()}
              >
                关闭本设备浏览器推送
              </Button>
            ) : (
              <Button
                className="mt-3"
                variant="primary"
                size="sm"
                loading={pushBusy}
                disabled={!supported || !webPushReady}
                onClick={() => void enablePush()}
              >
                启用浏览器推送
              </Button>
            )}
          </Card>

          <Card className="p-4">
            <div className="flex items-center justify-between gap-2">
              <CardTitle>推送订阅</CardTitle>
              <StatusBadge tone={activeSubscriptions.length > 0 ? 'ok' : 'neutral'} dot={false}>
                {activeSubscriptions.length} 个活跃
              </StatusBadge>
            </div>
            <div className="mt-2 space-y-2">
              {(subscriptions.data ?? []).length === 0 && (
                <div className="text-xs text-text-3">还没有设备订阅。启用浏览器推送后会出现在这里。</div>
              )}
              {(subscriptions.data ?? []).map((item) => (
                <div key={item.id} className="flex items-center gap-2 rounded-ctl border border-border px-3 py-2 text-xs">
                  <div className="min-w-0 flex-1">
                    <div className="truncate text-text-1">{item.endpointHost}</div>
                    <div className="truncate text-text-4">{item.deviceId}</div>
                  </div>
                  <StatusBadge tone={item.status === 'Active' ? 'ok' : 'neutral'} dot={false}>
                    {item.status}
                  </StatusBadge>
                  {item.status === 'Active' && (
                    <Button
                      variant="ghost"
                      size="sm"
                      aria-label={`撤销订阅 ${item.endpointHost}`}
                      onClick={() => revoke.mutate(item.id)}
                    >
                      <Trash2 className="size-3.5" aria-hidden />
                    </Button>
                  )}
                </div>
              ))}
            </div>
          </Card>
        </div>

        <Card className="p-4">
          <div className="flex items-center justify-between gap-2">
            <CardTitle className="flex items-center gap-2">
              <Bell className="size-4 text-primary" aria-hidden /> 站内通知
              {unread > 0 && <StatusBadge tone="info" dot={false}>{unread} 条未读</StatusBadge>}
            </CardTitle>
            <Button
              variant="ghost"
              size="sm"
              loading={markAllRead.isPending}
              disabled={unread === 0}
              onClick={() => markAllRead.mutate()}
            >
              <CheckCheck className="size-4" aria-hidden /> 全部已读
            </Button>
          </div>
          <div className="mt-3 flex items-center gap-2 text-xs text-text-3">
            <label htmlFor="notification-category-filter">按类别筛选</label>
            <select
              id="notification-category-filter"
              aria-label="按类别筛选"
              className="rounded-ctl border border-border bg-surface px-2 py-1 text-xs"
              value={categoryFilter ?? ''}
              onChange={(event) =>
                setCategoryFilter(event.target.value === '' ? null : event.target.value)}
            >
              <option value="">全部类别</option>
              {availableCategories.map((key) => (
                <option key={key} value={key}>{notificationCategoryLabel(key)}</option>
              ))}
            </select>
          </div>
          {notifications.isLoading ? (
            <div className="mt-3 space-y-2">
              {Array.from({ length: 3 }, (_, index) => <Skeleton key={index} className="h-12" />)}
            </div>
          ) : visibleNotifications.length === 0 ? (
            <EmptyState title="暂无通知" description="完成任务、等待提醒或点击上方测试按钮即可看到站内通知。" />
          ) : (
            <div className="mt-2 divide-y divide-divider">
              {visibleNotifications.map((item) => (
                <div key={item.id} className={cn('flex items-start gap-3 py-3', !item.isRead && 'bg-primary/5')}>
                  <div className="min-w-0 flex-1">
                    <div className="flex items-center gap-2">
                      <span className="truncate text-[13px] font-medium text-text-1">{item.title}</span>
                      {!item.isRead && <span className="size-1.5 shrink-0 rounded-full bg-primary" aria-label="未读" />}
                    </div>
                    <div className="mt-0.5 whitespace-pre-line text-xs text-text-3">{item.body}</div>
                    <div className="mt-1 flex items-center gap-3 text-xs text-text-4">
                      <span>{notificationCategoryLabel(notificationCategoryKey(item.type))}</span>
                      <span>{formatTime(item.createdAt)}</span>
                      {item.detailUrl && (
                        <Link
                          className="text-primary hover:underline"
                          to={notificationDetailHref(item.detailUrl, item.id)}
                          onClick={() => markClicked.mutate(item.id)}
                        >
                          查看详情
                        </Link>
                      )}
                    </div>
                  </div>
                  {!item.isRead && (
                    <Button
                      variant="ghost"
                      size="sm"
                      onClick={() => markRead.mutate(item.id)}
                    >
                      标记已读
                    </Button>
                  )}
                </div>
              ))}
            </div>
          )}
        </Card>

        <Card className="p-4">
          <div className="flex items-center justify-between gap-2">
            <CardTitle className="flex items-center gap-2">
              <RefreshCw className="size-4 text-primary" aria-hidden /> 推送投递与失败
            </CardTitle>
            <span className="text-xs text-text-4">重试次数、死信与最近错误均为真实队列状态</span>
          </div>
          {deliveries.isLoading ? (
            <div className="mt-3 space-y-2">
              {Array.from({ length: 3 }, (_, index) => <Skeleton key={index} className="h-12" />)}
            </div>
          ) : (deliveries.data?.items.length ?? 0) === 0 ? (
            <EmptyState title="暂无推送投递" description="没有活跃订阅或通知偏好关闭推送时，只会保留站内通知。" />
          ) : (
            <div className="mt-2 divide-y divide-divider">
              {deliveries.data!.items.map((item) => (
                <DeliveryRow
                  key={item.id}
                  item={item}
                  onRetry={() => retryDelivery.mutate(item.id)}
                  retrying={retryDelivery.isPending}
                />
              ))}
            </div>
          )}
        </Card>
      </div>
    </div>
  )
}

function DeliveryRow({
  item,
  onRetry,
  retrying,
}: {
  item: NotificationDelivery
  onRetry: () => void
  retrying: boolean
}) {
  return (
    <div className="flex flex-wrap items-center gap-2 py-3 text-xs">
      <StatusBadge tone={statusTone(item.status)} dot={false}>{item.status}</StatusBadge>
      <span className="min-w-0 flex-1 truncate text-text-1">{item.title}</span>
      <span className="text-text-3">尝试 {item.attemptCount} 次</span>
      <span className="truncate text-text-4">{item.deviceId}</span>
      {item.lastErrorCode && (
        <span className="basis-full text-warn">
          {item.lastErrorCode}：{item.lastErrorMessage ?? '未提供安全错误说明'}
        </span>
      )}
      {(item.status === 'DeadLetter' || item.status === 'Skipped') && (
        <Button variant="secondary" size="sm" loading={retrying} onClick={onRetry}>
          重试
        </Button>
      )}
    </div>
  )
}
