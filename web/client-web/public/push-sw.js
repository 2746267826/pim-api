/* PIM Web Push service worker: plain-text browser notification + click-through. */
self.addEventListener('push', (event) => {
  let payload = {}
  try {
    payload = event.data ? event.data.json() : {}
  } catch {
    payload = {}
  }
  const title = typeof payload.title === 'string' && payload.title ? payload.title : 'PIM 通知'
  const body = typeof payload.body === 'string' ? payload.body : ''
  const url =
    payload.data && typeof payload.data.url === 'string'
      ? payload.data.url
      : '/settings/notifications'
  const data = payload.data && typeof payload.data === 'object' ? payload.data : {}
  event.waitUntil(
    self.registration.showNotification(title, {
      body,
      tag: typeof payload.tag === 'string' ? payload.tag : undefined,
      silent: payload.silentUpdate === true,
      renotify: false,
      data: { ...data, url },
    }).then(async () => {
      if (typeof data.eventId !== 'string') return
      const clients = await self.clients.matchAll({ type: 'window', includeUncontrolled: true })
      for (const client of clients) {
        client.postMessage({
          type: 'pim-notification-handoff-accepted',
          eventId: data.eventId,
          deviceId: data.deviceId,
        })
      }
    }),
  )
})

self.addEventListener('notificationclick', (event) => {
  event.notification.close()
  const eventId =
    event.notification.data && typeof event.notification.data.eventId === 'string'
      ? event.notification.data.eventId
      : null
  const deviceId =
    event.notification.data && typeof event.notification.data.deviceId === 'string'
      ? event.notification.data.deviceId
      : null
  const url =
    event.notification.data && typeof event.notification.data.url === 'string'
      ? event.notification.data.url
      : '/settings/notifications'
  let targetUrl = '/settings/notifications'
  try {
    const target = new URL(url, self.location.origin)
    if (target.origin === self.location.origin) {
      if (eventId) target.searchParams.set('notificationId', eventId)
      targetUrl = `${target.pathname}${target.search}${target.hash}`
    }
  } catch {
    targetUrl = '/settings/notifications'
  }
  const clicked = eventId
    ? fetch(`/api/v1/notifications/${encodeURIComponent(eventId)}/clicked`, {
        method: 'POST',
        credentials: 'include',
        headers: {
          'Content-Type': 'application/json',
          ...(deviceId ? { 'X-Pim-Device-Id': deviceId } : {}),
        },
        body: '{}',
      }).catch(() => undefined)
    : Promise.resolve()
  event.waitUntil(
    clicked.then(() => self.clients
      .matchAll({ type: 'window', includeUncontrolled: true })
      .then((clients) => {
        for (const client of clients) {
          if ('focus' in client) {
            client.navigate(targetUrl)
            return client.focus()
          }
        }
        return self.clients.openWindow(targetUrl)
      })),
  )
})
