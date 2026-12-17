import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const FilesPage = lazyPage(() => import('@/features/files/pages/files-page'), 'FilesPage')

export const filesRoutes = [
  { path: 'files', element: <FilesPage /> },
] satisfies RouteObject[]
