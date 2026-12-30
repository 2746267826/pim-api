import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const NativeNotesPage = lazyPage(() => import('@/features/native-notes/native-notes-page'), 'NativeNotesPage')
const NoteDerivedPage = lazyPage(() => import('@/features/ai/note-derived/note-derived-page'), 'NoteDerivedPage')

export const nativeNotesRoutes = [
  { path: 'native-notes', element: <NativeNotesPage /> },
  { path: 'native-notes/processing', element: <NoteDerivedPage /> },
  { path: 'native-notes/:noteId/overview', element: <NoteDerivedPage /> },
] satisfies RouteObject[]
