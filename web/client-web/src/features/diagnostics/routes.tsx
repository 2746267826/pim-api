import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const ClientDiagnosticsPage = lazyPage(
  () => import('@/features/diagnostics/client-diagnostics-page'),
  'ClientDiagnosticsPage',
)

const DiagnosticsPage = lazyPage(
  () => import('@/features/diagnostics/pages/diagnostics-page'),
  'DiagnosticsPage',
)

export const diagnosticsRoutes = [
  { path: 'diagnostics', element: <DiagnosticsPage /> },
  { path: 'diagnostics/client', element: <ClientDiagnosticsPage /> },
] satisfies RouteObject[]
