import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const ClientDiagnosticsPage = lazyPage(
  () => import('@/features/diagnostics/client-diagnostics-page'),
  'ClientDiagnosticsPage',
)

export const diagnosticsRoutes = [
  { path: 'diagnostics/client', element: <ClientDiagnosticsPage /> },
] satisfies RouteObject[]
