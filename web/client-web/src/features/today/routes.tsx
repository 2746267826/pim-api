import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const TodayPage = lazyPage(() => import('@/features/today/pages/today-page'), 'TodayPage')

export const routeToday = { path: 'today', element: <TodayPage /> } satisfies RouteObject
