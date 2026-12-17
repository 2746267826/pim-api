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
import { calendarRoutes, calendarAdminRoutes } from '@/features/calendar/routes'
import { operationsRoutes, operationsAdminRoutes } from '@/features/operations/routes'
import { pcRoutes } from '@/features/pc/routes'
import { mobileRoutes } from '@/features/mobile/routes'
import { nativeNotesRoutes } from '@/features/native-notes/routes'
import { quickNotesRoutes } from '@/features/quick-notes/routes'
import { filesRoutes } from '@/features/files/routes'
import { workbenchRoutes } from '@/features/workbench/routes'
import { todayRoutes } from '@/features/today/routes'
import { searchRoutes } from '@/features/search/routes'
import { knowledgeRoutes } from '@/features/knowledge/routes'
import { endpointsRoutes } from '@/features/endpoints/routes'
import { diagnosticsRoutes } from '@/features/diagnostics/routes'
import { settingsRoutes, settingsAdminRoutes } from '@/features/settings/routes'
import { recycleBinRoutes } from '@/features/recycle-bin/routes'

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
                  ...todayRoutes,
                  ...searchRoutes,
                  ...calendarRoutes,
                  ...workbenchRoutes,
                  ...operationsRoutes,

                  // ── 洞察 ──
                  ...pcRoutes,
                  ...mobileRoutes,

                  // ── 收集 ──
                  ...quickNotesRoutes,
                  ...nativeNotesRoutes,
                  ...filesRoutes,
                  ...recycleBinRoutes,

                  // ── 治理 ──

                  {
                    // 数据中心与审计台账只对管理员/运维开放；普通笔记冲突仍走笔记页，不依赖这些入口。
                    element: <RequireAdmin />,
                    children: [
                      ...calendarAdminRoutes,
                      ...operationsAdminRoutes,
                    ],
                  },

                  // ── 系统 ──
                  ...diagnosticsRoutes,
                  ...settingsRoutes,
                  {
                    // AI 网关与用户管理为 Admin 专属（ai/admin 组 Roles="admin"），提前拦截避免 403 噪音
                    element: <RequireAdmin />,
                    children: [
                      ...settingsAdminRoutes,
                    ],
                  },

                  // ── 其它 ──
                  ...knowledgeRoutes,
                  ...endpointsRoutes,
                  { path: 'exhibition', element: <UnderConstruction title="展览馆" subtitle="图表组件陈列馆（P2 阶段实现）" /> },

                  // ── 旧别名重定向（规格 01 §4） ──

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
