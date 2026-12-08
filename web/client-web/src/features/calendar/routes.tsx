import { Navigate } from 'react-router'
import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const settingsPages = () => import('@/features/settings/pages/settings-pages')
const CalendarPage = lazyPage(() => import('@/features/calendar/pages/calendar-page'), 'CalendarPage')
const TasksPage = lazyPage(() => import('@/features/calendar/pages/tasks-page'), 'TasksPage')
const CalendarStylesPage = lazyPage(() => import('@/features/calendar/styles/calendar-styles-page'), 'CalendarStylesPage')
const RemindersPage = lazyPage(() => import('@/features/calendar/pages/reminders-page'), 'RemindersPage')
const ReportsPage = lazyPage(() => import('@/features/calendar/pages/reports-page'), 'ReportsPage')
const HabitsPage = lazyPage(() => import('@/features/calendar/pages/habits-page'), 'HabitsPage')
const DataCenterPage = lazyPage(() => import('@/features/calendar/pages/data-center-page'), 'DataCenterPage')
const CalendarDataManagerPage = lazyPage(settingsPages, 'CalendarDataManagerPage')

export const routeCalendar = { path: 'calendar', element: <CalendarPage /> } satisfies RouteObject
export const routeCalendarStyles = { path: 'calendar-styles', element: <CalendarStylesPage /> } satisfies RouteObject
export const routeTasks = { path: 'tasks', element: <TasksPage /> } satisfies RouteObject
export const routeReminders = { path: 'reminders', element: <RemindersPage /> } satisfies RouteObject
export const routeReports = { path: 'reports', element: <ReportsPage /> } satisfies RouteObject
export const routeHabits = { path: 'habits', element: <HabitsPage /> } satisfies RouteObject
export const routeDataCenter = { path: 'data-center', element: <DataCenterPage /> } satisfies RouteObject
export const routeSettingsCalendarData = { path: 'settings/calendar-data', element: <CalendarDataManagerPage /> } satisfies RouteObject
export const routeTimeline = { path: 'timeline', element: <Navigate to="/calendar?view=timeline" replace /> } satisfies RouteObject
export const routeWeek = { path: 'week', element: <Navigate to="/calendar?view=timeline" replace /> } satisfies RouteObject
export const routeMonth = { path: 'month', element: <Navigate to="/calendar?view=month" replace /> } satisfies RouteObject
