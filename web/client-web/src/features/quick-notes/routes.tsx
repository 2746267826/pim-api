import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const QuickNotesPage = lazyPage(() => import('@/features/quick-notes/pages/quick-notes-page'), 'QuickNotesPage')

export const quickNotesRoutes = [
  { path: 'quick-notes', element: <QuickNotesPage /> },
] satisfies RouteObject[]
