import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const EndpointShellPage = lazyPage(() => import('@/features/endpoints/pages/endpoint-shell-page'), 'EndpointShellPage')

export const routeEndpointShell = { path: 'endpoint-shell', element: <EndpointShellPage /> } satisfies RouteObject
