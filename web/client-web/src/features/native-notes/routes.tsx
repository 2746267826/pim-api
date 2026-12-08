import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const NativeNotesPage = lazyPage(() => import('@/features/native-notes/native-notes-page'), 'NativeNotesPage')
const NoteDerivedPage = lazyPage(() => import('@/features/ai/note-derived/note-derived-page'), 'NoteDerivedPage')

export const routeNativeNotes = { path: 'native-notes', element: <NativeNotesPage /> } satisfies RouteObject
export const routeNativeNotesProcessing = { path: 'native-notes/processing', element: <NoteDerivedPage /> } satisfies RouteObject
