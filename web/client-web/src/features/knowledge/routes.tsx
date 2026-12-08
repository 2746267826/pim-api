import type { RouteObject } from 'react-router'
import { lazyPage } from '@/app/lazy-page'

const AppKnowledgeBasePage = lazyPage(() => import('@/features/knowledge/pages/app-knowledge-page'), 'AppKnowledgeBasePage')
const CategoryTreePage = lazyPage(() => import('@/features/knowledge/pages/app-knowledge-page'), 'CategoryTreePage')

export const routeAppKnowledgeBase = { path: 'app-knowledge-base', element: <AppKnowledgeBasePage /> } satisfies RouteObject
export const routeAppKnowledgeBaseCategories = { path: 'app-knowledge-base/categories', element: <CategoryTreePage /> } satisfies RouteObject
