import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const RecycleBinPage = lazyPage(() => import('@/features/recycle-bin/pages/recycle-bin-page'), 'RecycleBinPage')

export const recycleBinRoutes = [
  { path: 'recycle-bin', element: <RecycleBinPage /> },
] satisfies RouteObject[]
