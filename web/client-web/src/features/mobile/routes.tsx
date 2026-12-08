import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const MobileRecordsPage = lazyPage(() => import('@/features/mobile/pages/mobile-records-page'), 'MobileRecordsPage')
const LocationHistoryPage = lazyPage(() => import('@/features/mobile/pages/location-history-page'), 'LocationHistoryPage')
const DevicesPage = lazyPage(() => import('@/features/mobile/pages/devices-page'), 'DevicesPage')
const DeviceDetailPage = lazyPage(() => import('@/features/mobile/pages/device-detail-page'), 'DeviceDetailPage')

export const routeMobileRecords = { path: 'mobile-records', element: <MobileRecordsPage /> } satisfies RouteObject
export const routeLocationHistory = { path: 'location-history', element: <LocationHistoryPage /> } satisfies RouteObject
export const routeDevices = { path: 'devices', element: <DevicesPage /> } satisfies RouteObject
export const routeDevicesDeviceid = { path: 'devices/:deviceId', element: <DeviceDetailPage /> } satisfies RouteObject
