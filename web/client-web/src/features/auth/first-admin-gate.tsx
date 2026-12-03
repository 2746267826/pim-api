import { createContext, useCallback, useContext, useEffect, useMemo, useState } from 'react'
import { Navigate, useLocation } from 'react-router'
import { ApiError, formatRetryAfter, getAccessToken } from '@/api/client'
import { setupApi } from '@/api/setup'
import { LazyOutlet } from '@/app/lazy-outlet'
import { Button, EmptyState, Spinner } from '@/components/ui'
import { useAuth } from './auth-context'

type SetupPhase = 'checking' | 'needs-setup' | 'ready' | 'error'

interface FirstAdminGateValue {
  /** 初始化成功后立即解除强制跳转；服务端 201 已证明 needsSetup 变为 false。 */
  markConfigured: () => void
  /** 状态查询失败后的原位重试。 */
  retry: () => void
}

const FirstAdminGateContext = createContext<FirstAdminGateValue | null>(null)

/**
 * Q01 / e377：Web 打开先请求公开的 setup 状态。
 *
 * - needsSetup=true：除初始化页外的所有 Web 路由都强制跳转 `/first-admin`；
 * - needsSetup=false：已有库直接进入登录/主界面，初始化页不再可达；
 * - 5xx/网络失败：展示可重试错误页，**不得**当成 needsSetup=true；
 * - host 通道（Windows/Android 嵌入页）不提供建号入口，状态判断交给宿主客户端。
 */
export function FirstAdminGate() {
  const { hostChannel } = useAuth()
  const location = useLocation()
  const [phase, setPhase] = useState<SetupPhase>('checking')
  const [attempt, setAttempt] = useState(0)

  const retry = useCallback(() => setAttempt((value) => value + 1), [])
  const markConfigured = useCallback(() => setPhase('ready'), [])

  useEffect(() => {
    if (hostChannel === 'host') {
      setPhase('ready')
      return
    }

    const controller = new AbortController()
    setPhase('checking')
    void setupApi.status(controller.signal).then(
      (status) => {
        if (!controller.signal.aborted) {
          setPhase(status.needsSetup ? 'needs-setup' : 'ready')
        }
      },
      (error: unknown) => {
        if (controller.signal.aborted) return
        if (error instanceof DOMException && error.name === 'AbortError') return
        setPhase('error')
      },
    )
    return () => controller.abort()
  }, [attempt, hostChannel])

  const value = useMemo(() => ({ markConfigured, retry }), [markConfigured, retry])

  if (hostChannel === 'host') {
    if (location.pathname === '/first-admin') return <Navigate to="/login" replace />
    return <LazyOutlet />
  }

  if (phase === 'checking') {
    return (
      <div className="grid min-h-dvh place-items-center bg-surface">
        <div className="flex flex-col items-center gap-3 text-sm text-text-3">
          <Spinner className="size-6" />
          正在检查初始化状态…
        </div>
      </div>
    )
  }

  if (phase === 'error') {
    // 已有本地会话时，状态端点失败不能把用户锁死在首屏：
    // L09 的离线缓存/续传要能在网络故障下继续工作，后续由 /auth/me 自己区分。
    if (getAccessToken()) {
      // 初始化页依赖 gate context；断网时直接访问它只会崩，回登录页更安全。
      if (location.pathname === '/first-admin') return <Navigate to="/login" replace />
      return <LazyOutlet />
    }
    return (
      <div className="grid min-h-dvh place-items-center bg-surface px-4">
        <EmptyState
          title="无法确认初始化状态"
          description="没有从服务器取得 needsSetup，不能判断该登录还是初始化。请检查网络或服务器地址后重试。"
          action={
            <Button variant="primary" onClick={retry}>
              重试
            </Button>
          }
        />
      </div>
    )
  }

  if (phase === 'needs-setup') {
    if (location.pathname !== '/first-admin') {
      return <Navigate to="/first-admin" replace />
    }
    return (
      <FirstAdminGateContext.Provider value={value}>
        <LazyOutlet />
      </FirstAdminGateContext.Provider>
    )
  }

  if (location.pathname === '/first-admin') {
    return <Navigate to="/login" replace />
  }
  return <LazyOutlet />
}

export function useFirstAdminGate(): FirstAdminGateValue {
  const value = useContext(FirstAdminGateContext)
  if (!value) {
    throw new Error('useFirstAdminGate 必须在 FirstAdminGate 的初始化页内使用')
  }
  return value
}

/** 仅用于把非 ApiError 的失败折叠成可读文案，避免页面把异常对象渲染到 UI。 */
export function setupErrorMessage(error: unknown): string {
  if (error instanceof ApiError) {
    if (error.status === 429) {
      return error.retryAfterMs != null
        ? `尝试次数过多，请 ${formatRetryAfter(error.retryAfterMs)}后再试`
        : '尝试次数过多，请稍后再试'
    }
    return error.message || '初始化失败，请稍后重试'
  }
  return '无法连接服务器：请检查网络或服务器地址'
}
