import { Suspense } from 'react'
import { createBrowserRouter, Navigate } from 'react-router'
import { Spinner } from '@/components/ui'
import { RequireAdmin, RequireAuth, RequireSetup } from './guards'
import { AppShell } from './shell/app-shell'
import { NotFoundPage, UnderConstruction } from '@/features/placeholders/under-construction'
import { AndroidTodayEmbedPage, AndroidTracksEmbedPage } from '@/embed/android/android-embed-pages'
import { FirstAdminGate } from '@/features/auth/first-admin-gate'

/*
 * 路由级代码分包：feature 页面全部 React.lazy（ECharts/FullCalendar/TipTap/Leaflet
 * 等大依赖跟随各自页面 chunk，不再进首屏）。壳（AppShell）、守卫、404/占位、
 * Android 内嵌页保持同步（壳常驻无意义分包；内嵌页是 WebView 启动路径，避免闪变）。
 */

import { lazyPage } from './lazy-page'
import {
  routeCalendar,
  routeCalendarStyles,
  routeTasks,
  routeReminders,
  routeReports,
  routeHabits,
  routeDataCenter,
  routeSettingsCalendarData,
  routeTimeline,
  routeWeek,
  routeMonth,
} from '@/features/calendar/routes'
import {
  routeConfirmations,
  routeAuditObjecttypeObjectid,
  routeStatus,
} from '@/features/operations/routes'
import {
  routePcTracker,
  routePcTrackerBrowser,
  routeSettingsPcData,
  routePcCategories,
  routePcClassification,
} from '@/features/pc/routes'
import {
  routeMobileRecords,
  routeLocationHistory,
  routeDevices,
  routeDevicesDeviceid,
} from '@/features/mobile/routes'
import {
  routeNativeNotes,
  routeNativeNotesProcessing,
} from '@/features/native-notes/routes'
import {
  routeQuickNotes,
} from '@/features/quick-notes/routes'
import {
  routeFiles,
} from '@/features/files/routes'
import {
  routeWorkbench,
} from '@/features/workbench/routes'
import {
  routeToday,
} from '@/features/today/routes'
import {
  routeSearch,
} from '@/features/search/routes'
import {
  routeAppKnowledgeBase,
  routeAppKnowledgeBaseCategories,
} from '@/features/knowledge/routes'
import {
  routeEndpointShell,
} from '@/features/endpoints/routes'
import {
  routeDiagnosticsClient,
} from '@/features/diagnostics/routes'
import {
  routeSettings,
  routeSettingsServer,
  routeSettingsStorage,
  routeSettingsMicrosoft,
  routeSettingsGoogle,
  routeSettingsDataReliability,
  routeSettingsAccount,
  routeSettingsNoteProcessing,
  routeSettingsSync,
  routeSettingsAi,
  routeSettingsUsers,
  routeSettingsMcp,
  routeSettingsRecycleBin,
  routeSync,
} from '@/features/settings/routes'

const LoginPage = lazyPage(() => import('@/features/auth/pages/login-page'), 'LoginPage')
const FirstAdminPage = lazyPage(() => import('@/features/auth/pages/first-admin-page'), 'FirstAdminPage')
const SetupPage = lazyPage(() => import('@/features/server/pages/setup-page'), 'SetupPage')

/** 路由表（对应规格 01 §4 全量路由；P0 先通骨架与设置域，其余为占位页） */
export const router = createBrowserRouter([
  {
    path: '/setup',
    element: (
      <Suspense fallback={<div className="grid min-h-dvh place-items-center"><Spinner className="size-6" /></div>}>
        <SetupPage />
      </Suspense>
    ),
  },
  {
    element: <RequireSetup />,
    children: [
      {
        element: <FirstAdminGate />,
        children: [
          { path: '/login', element: <LoginPage /> },
          { path: '/first-admin', element: <FirstAdminPage /> },

          {
            element: <RequireAuth />,
            children: [
              {
                path: '/',
                element: <AppShell />,
                children: [
                  { index: true, element: <Navigate to="/today" replace /> },

                  // ── 工作 ──
                  routeToday,
                  routeSearch,
                  routeCalendar,
                  routeCalendarStyles,
                  routeWorkbench,
                  routeTasks,
                  routeConfirmations,

          // ── 洞察 ──
          routePcTracker,
          routePcTrackerBrowser,
          routeMobileRecords,
          routeLocationHistory,

          // ── 收集 ──
          routeQuickNotes,
          routeNativeNotes,
          routeNativeNotesProcessing,
          routeFiles,

          // ── 治理 ──
          routeReminders,
          routeReports,
          routeHabits,

          {
            // 数据中心与审计台账只对管理员/运维开放；普通笔记冲突仍走笔记页，不依赖这些入口。
            element: <RequireAdmin />,
            children: [
              routeDataCenter,
              routeAuditObjecttypeObjectid,
            ],
          },

          // ── 系统 ──
          routeStatus,
          routeDiagnosticsClient,
          routeSettings,
          routeSettingsServer,
          routeSettingsStorage,
          routeSettingsMicrosoft,
          routeSettingsGoogle,
          routeSettingsDataReliability,
          routeSettingsAccount,
          routeSettingsNoteProcessing,
          routeSettingsSync,
          {
            // AI 网关与用户管理为 Admin 专属（ai/admin 组 Roles="admin"），提前拦截避免 403 噪音
            element: <RequireAdmin />,
            children: [
              routeSettingsAi,
              routeSettingsUsers,
            ],
          },
          routeSettingsMcp,
          routeSettingsCalendarData,
          routeSettingsRecycleBin,
          routeSettingsPcData,

          // ── 其它 ──
          routeAppKnowledgeBase,
          routeAppKnowledgeBaseCategories,
          routeEndpointShell,
          { path: 'exhibition', element: <UnderConstruction title="展览馆" subtitle="图表组件陈列馆（P2 阶段实现）" /> },
          routeDevices,
          routeDevicesDeviceid,

          // ── 旧别名重定向（规格 01 §4） ──
          routeSync,
          routeTimeline,
          routeWeek,
          routeMonth,
          routePcCategories,
          routePcClassification,

                  { path: '*', element: <NotFoundPage /> },
                ],
              },
            ],
          },
        ],
      },

      // Android 内嵌页（免认证、无外壳；桥见 src/embed/android/bridge.ts）。
      // Q01：嵌在 Android 客户端的页面不出现任何建号/初始化入口。
      { path: '/embed/android/today', element: <AndroidTodayEmbedPage /> },
      { path: '/embed/android/tracks', element: <AndroidTracksEmbedPage /> },
    ],
  },
])
