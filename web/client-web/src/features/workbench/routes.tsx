import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const WorkbenchPage = lazyPage(() => import('@/features/workbench/pages/workbench-page'), 'WorkbenchPage')

export const routeWorkbench = { path: 'workbench', element: <WorkbenchPage /> } satisfies RouteObject
