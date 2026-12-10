import { Navigate } from 'react-router'
import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const settingsPages = () => import('@/features/settings/pages/settings-pages')
const settingsHub = () => import('@/features/settings/pages/settings-hub-page')
const ServerSettingsPage = lazyPage(() => import('@/features/server/pages/server-settings-page'), 'ServerSettingsPage')
const SettingsHubPage = lazyPage(settingsHub, 'SettingsHubPage')
const CloudAccountsPage = lazyPage(settingsHub, 'CloudAccountsPage')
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

export const settingsRoutes = [
  { path: 'settings', element: <SettingsHubPage /> },
  { path: 'settings/cloud-accounts', element: <CloudAccountsPage /> },
  { path: 'settings/server', element: <ServerSettingsPage /> },
  { path: 'settings/storage', element: <StorageCachePage /> },
  { path: 'settings/microsoft', element: <MicrosoftPage /> },
  { path: 'settings/google', element: <GoogleDrivePage /> },
  { path: 'settings/data-reliability', element: <DataReliabilityPage /> },
  { path: 'settings/account', element: <AccountSecurityPage /> },
  { path: 'settings/note-processing', element: <NoteProcessingSettingsPage /> },
  { path: 'settings/sync', element: <Navigate to="/settings/microsoft?tab=outlook" replace /> },
  { path: 'settings/mcp', element: <McpSettingsPage /> },
  { path: 'settings/recycle-bin', element: <RecycleBinPage /> },
  { path: 'sync', element: <Navigate to="/settings/microsoft?tab=outlook" replace /> },
] satisfies RouteObject[]

export const settingsAdminRoutes = [
  { path: 'settings/ai', element: <AiSettingsPage /> },
  { path: 'settings/users', element: <AdminUsersPage /> },
] satisfies RouteObject[]
