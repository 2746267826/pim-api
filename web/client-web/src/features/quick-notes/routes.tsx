import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const QuickNotesPage = lazyPage(() => import('@/features/quick-notes/pages/quick-notes-page'), 'QuickNotesPage')

export const routeQuickNotes = { path: 'quick-notes', element: <QuickNotesPage /> } satisfies RouteObject
