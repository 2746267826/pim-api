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

export const calendarRoutes = [
  { path: 'calendar', element: <CalendarPage /> },
  { path: 'calendar-styles', element: <CalendarStylesPage /> },
  { path: 'tasks', element: <TasksPage /> },
  { path: 'reminders', element: <RemindersPage /> },
  { path: 'reports', element: <ReportsPage /> },
  { path: 'habits', element: <HabitsPage /> },
  { path: 'settings/calendar-data', element: <CalendarDataManagerPage /> },
  { path: 'timeline', element: <Navigate to="/calendar?view=timeline" replace /> },
  { path: 'week', element: <Navigate to="/calendar?view=timeline" replace /> },
  { path: 'month', element: <Navigate to="/calendar?view=month" replace /> },
] satisfies RouteObject[]

export const calendarAdminRoutes = [
  { path: 'data-center', element: <DataCenterPage /> },
] satisfies RouteObject[]
