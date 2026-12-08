import { Navigate } from 'react-router'
import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const settingsPages = () => import('@/features/settings/pages/settings-pages')
const ServerSettingsPage = lazyPage(() => import('@/features/server/pages/server-settings-page'), 'ServerSettingsPage')
const SettingsHubPage = lazyPage(() => import('@/features/settings/pages/settings-hub-page'), 'SettingsHubPage')
const StorageCachePage = lazyPage(() => import('@/features/settings/pages/storage-cache-page'), 'StorageCachePage')
const MicrosoftPage = lazyPage(() => import('@/features/settings/microsoft/microsoft-page'), 'MicrosoftPage')
const GoogleDrivePage = lazyPage(() => import('@/features/settings/google/google-page'), 'GoogleDrivePage')
const AdminUsersPage = lazyPage(settingsPages, 'AdminUsersPage')
const AiSettingsPage = lazyPage(settingsPages, 'AiSettingsPage')
const DataReliabilityPage = lazyPage(settingsPages, 'DataReliabilityPage')
const McpSettingsPage = lazyPage(settingsPages, 'McpSettingsPage')
const NoteProcessingSettingsPage = lazyPage(settingsPages, 'NoteProcessingSettingsPage')
const RecycleBinPage = lazyPage(settingsPages, 'RecycleBinPage')
const AccountSecurityPage = lazyPage(() => import('@/features/settings/pages/account-security-page'), 'AccountSecurityPage')

export const routeSettings = { path: 'settings', element: <SettingsHubPage /> } satisfies RouteObject
export const routeSettingsServer = { path: 'settings/server', element: <ServerSettingsPage /> } satisfies RouteObject
export const routeSettingsStorage = { path: 'settings/storage', element: <StorageCachePage /> } satisfies RouteObject
export const routeSettingsMicrosoft = { path: 'settings/microsoft', element: <MicrosoftPage /> } satisfies RouteObject
export const routeSettingsGoogle = { path: 'settings/google', element: <GoogleDrivePage /> } satisfies RouteObject
export const routeSettingsDataReliability = { path: 'settings/data-reliability', element: <DataReliabilityPage /> } satisfies RouteObject
export const routeSettingsAccount = { path: 'settings/account', element: <AccountSecurityPage /> } satisfies RouteObject
export const routeSettingsNoteProcessing = { path: 'settings/note-processing', element: <NoteProcessingSettingsPage /> } satisfies RouteObject
export const routeSettingsSync = { path: 'settings/sync', element: <Navigate to="/settings/microsoft?tab=outlook" replace /> } satisfies RouteObject
export const routeSettingsAi = { path: 'settings/ai', element: <AiSettingsPage /> } satisfies RouteObject
export const routeSettingsUsers = { path: 'settings/users', element: <AdminUsersPage /> } satisfies RouteObject
export const routeSettingsMcp = { path: 'settings/mcp', element: <McpSettingsPage /> } satisfies RouteObject
export const routeSettingsRecycleBin = { path: 'settings/recycle-bin', element: <RecycleBinPage /> } satisfies RouteObject
export const routeSync = { path: 'sync', element: <Navigate to="/settings/microsoft?tab=outlook" replace /> } satisfies RouteObject
