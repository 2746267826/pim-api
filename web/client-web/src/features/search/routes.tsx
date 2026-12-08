import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const GlobalSearchPage = lazyPage(() => import('@/features/search/pages/global-search-page'), 'GlobalSearchPage')

export const searchRoutes = [
  { path: 'search', element: <GlobalSearchPage /> },
] satisfies RouteObject[]
