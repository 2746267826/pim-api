import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const MobileRecordsPage = lazyPage(() => import('@/features/mobile/pages/mobile-records-page'), 'MobileRecordsPage')
const LocationHistoryPage = lazyPage(() => import('@/features/mobile/pages/location-history-page'), 'LocationHistoryPage')
const DevicesPage = lazyPage(() => import('@/features/mobile/pages/devices-page'), 'DevicesPage')
const DeviceDetailPage = lazyPage(() => import('@/features/mobile/pages/device-detail-page'), 'DeviceDetailPage')

export const mobileRoutes = [
  { path: 'mobile-records', element: <MobileRecordsPage /> },
  { path: 'location-history', element: <LocationHistoryPage /> },
  { path: 'devices', element: <DevicesPage /> },
  { path: 'devices/:deviceId', element: <DeviceDetailPage /> },
] satisfies RouteObject[]
