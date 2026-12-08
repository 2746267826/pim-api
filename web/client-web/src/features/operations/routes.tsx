import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const ConfirmationsPage = lazyPage(() => import('@/features/operations/pages/confirmations-page'), 'ConfirmationsPage')
const AuditTimelinePage = lazyPage(() => import('@/features/operations/pages/audit-timeline-page'), 'AuditTimelinePage')
const StatusPage = lazyPage(() => import('@/features/operations/pages/status-page'), 'StatusPage')

export const operationsRoutes = [
  { path: 'confirmations', element: <ConfirmationsPage /> },
  { path: 'status', element: <StatusPage /> },
] satisfies RouteObject[]

export const operationsAdminRoutes = [
  { path: 'audit/:objectType/:objectId', element: <AuditTimelinePage /> },
] satisfies RouteObject[]
