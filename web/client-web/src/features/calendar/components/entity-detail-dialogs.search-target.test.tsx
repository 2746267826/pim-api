// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { EventDetailDialog } from './entity-detail-dialogs'
import type { EventResponse } from '../types'

const event: EventResponse = {
  id: 'occurrence-1',
  calendarId: 'calendar-1',
  uid: 'uid-1',
  title: '项目周会',
  description: null,
  location: '会议室 A',
  dtStart: '2026-12-02T13:00:00+00:00',
  dtEnd: '2026-12-02T14:00:00+00:00',
  status: 'CONFIRMED',
  source: 'manual',
  originalEventId: 'occurrence-1',
  isAllDay: false,
  timeZoneId: 'Asia/Shanghai',
  sourceTimeZoneId: null,
  sourceUid: null,
  recurrenceId: '2026-12-02T10:00:00.0000000+00:00',
  descriptionFormat: null,
  showAs: null,
  importance: null,
  sensitivity: null,
  categories: [],
  isReminderOn: false,
  reminderMinutesBeforeStart: null,
  organizer: null,
  attendees: [{ name: '林女士', email: 'lin@example.test' }],
  isOnlineMeeting: true,
  onlineMeetingProvider: 'Teams',
  onlineMeetingUrl: 'https://meet.example.test/room',
  externalLink: null,
  isSeriesMaster: false,
  isException: true,
  seriesMasterId: 'series-1',
  isCancelled: false,
  outlookCalendarBindingId: null,
  outlookEventId: null,
  outlookEtag: null,
  outlookEventType: null,
  isMuted: null,
  timeZoneResolution: 'resolved',
  localStart: '2026-12-02T21:00:00',
  localEnd: '2026-12-02T22:00:00',
  displayTimeZoneId: 'Asia/Shanghai',
  displayLocalStart: '2026-12-02T21:00:00',
  displayLocalEnd: '2026-12-02T22:00:00',
}

const originalScrollIntoView = Element.prototype.scrollIntoView

beforeEach(() => {
  Element.prototype.scrollIntoView = vi.fn()
})

afterEach(() => {
  cleanup()
  Element.prototype.scrollIntoView = originalScrollIntoView
  vi.restoreAllMocks()
})

describe('日历搜索详情定位', () => {
  it('参与人命中聚焦到参会人字段', async () => {
    render(
      <EventDetailDialog
        event={event}
        searchField="participants"
        onClose={() => {}}
        onEdit={() => {}}
      />,
    )

    const target = screen.getByText('参会人').closest('[data-search-field="participants"]')
    await waitFor(() => expect(target).toBe(document.activeElement))
    expect(target?.className).toContain('ring-primary/40')
  })

  it('重复字段命中聚焦到 API 返回的具体发生时刻', async () => {
    render(
      <EventDetailDialog
        event={event}
        searchField="recurrence"
        onClose={() => {}}
        onEdit={() => {}}
      />,
    )

    const target = document.querySelector<HTMLElement>(
      '[data-search-detail="event"] [data-search-field="occurrence"]',
    )
    await waitFor(() => expect(target).toBe(document.activeElement))
    expect(target?.textContent).toContain(event.displayLocalStart)
    expect(target?.className).toContain('ring-primary/40')
  })

  it.each(['location', 'meetingLink'])('字段 %s 命中后聚焦到对应详情字段', async (field) => {
    render(
      <EventDetailDialog
        event={event}
        searchField={field}
        onClose={() => {}}
        onEdit={() => {}}
      />,
    )

    const target = document.querySelector<HTMLElement>(
      `[data-search-detail="event"] [data-search-field="${field}"]`,
    )
    await waitFor(() => expect(target).toBe(document.activeElement))
    expect(target?.className).toContain('ring-primary/40')
  })
})
