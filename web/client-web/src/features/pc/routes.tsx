import { Navigate } from 'react-router'
import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const settingsPages = () => import('@/features/settings/pages/settings-pages')
const PcTrackerPage = lazyPage(() => import('@/features/pc/pages/pc-tracker-page'), 'PcTrackerPage')
const BrowserPage = lazyPage(() => import('@/features/pc/pages/browser-page'), 'BrowserPage')
const PcDetailQueryPage = lazyPage(settingsPages, 'PcDetailQueryPage')

export const pcRoutes = [
  { path: 'pc-tracker', element: <PcTrackerPage /> },
  { path: 'pc-tracker/browser', element: <BrowserPage /> },
  { path: 'settings/pc-data', element: <PcDetailQueryPage /> },
  { path: 'pc-categories', element: <Navigate to="/app-knowledge-base/categories" replace /> },
  { path: 'pc-classification', element: <Navigate to="/app-knowledge-base" replace /> },
] satisfies RouteObject[]
