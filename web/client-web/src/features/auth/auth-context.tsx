import { createContext, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import { createPortal, flushSync } from 'react-dom'
import { useQueryClient } from '@tanstack/react-query'
import { authApi } from '@/api/auth'
import { ApiError, bindBrowserRequestSession, clearTokens, getAccessToken, setTokens, type BrowserRequestSession } from '@/api/client'
import type { UserInfo } from '@/api/types'
import { Button } from '@/components/ui/button'
import { Spinner } from '@/components/ui/spinner'
import { getApiBase } from '@/lib/apiBase'
import { authSessionRevision, subscribeToSharedSession } from '@/lib/auth-session-revision'
import { detectHostChannel, type HostChannel } from '@/lib/host-channel'
import { getHostSession, type HostHandshake, type HostStatus } from '@/lib/host-session'
import { notifyError } from '@/lib/notify'
import { flushPendingPushRevocations, revokeBrowserPushOnLogout } from '@/features/notifications/logout'

interface AuthContextValue {
  user: UserInfo | null
  /** Set after login or /auth/me confirms the current browser credentials. */
  browserSession: BrowserRequestSession | null
  /**
   * 会话通道（host 嵌入页 / 普通浏览器）。
   * 见 `@/lib/host-channel` 与 `remediation/host-session/reviewed-spec.md`。
   */
  hostChannel: HostChannel
  /**
   * host 通道的握手状态（规格 §1）：
   * `pending`（已发 page.ready，等 host.state）/ `ready` / `unavailable`（500ms 超时，可重试）。
   * browser 通道恒为 `pending`，不参与判定。
   */
  hostStatus: HostStatus
  /** 上一次合法 `host.state` 的 `authenticated`（只决定要不要调 `/auth/me`） */
  hostAuthenticated: boolean
  /** host 通道退出超时（2 秒没有匹配的 `host.session.ended`）：可重试，会话保持 */
  hostLogoutError: boolean
  /** 启动期会话恢复中（GET /auth/me 进行时） */
  booting: boolean
  /**
   * 启动期会话恢复失败（非 401 的 5xx/网络错误）。
   * 与「未登录」区分：未登录跳登录页；bootError 展示可重试的错误页，
   * 否则一次瞬时 500 就会把已登录用户误踢到登录页。
   */
  bootError: boolean
  retryBoot: () => void
  login: (username: string, password: string) => Promise<void>
  /** 纯客户端清令牌（规格：登出无服务端调用）；host 通道改为 `page.logout` */
  logout: () => void
}

const AuthContext = createContext<AuthContextValue | null>(null)

interface BrowserIdentity extends Pick<UserInfo, 'id' | 'role'> {
  session: BrowserRequestSession
}

interface BrowserConfirmation {
  session: BrowserRequestSession
  controller: AbortController
}

export function AuthProvider({ children }: { children: ReactNode }) {
  /*
   * 启动时读一次宿主通道标记（规格 §1）。
   * 标记合法 → host 通道：握手、/auth/me 守卫、单飞刷新、退出全部走宿主；
   * 没有标记（含 Capacitor/Tauri/第二个 Windows 壳）→ browser，今天的全部行为不变。
   */
  const [hostChannel] = useState<HostChannel>(() => detectHostChannel())
  const [user, setUser] = useState<UserInfo | null>(null)
  const [booting, setBooting] = useState(true)
  const [bootNonce, setBootNonce] = useState(0)
  const queryClient = useQueryClient()
  const browserIdentity = useRef<BrowserIdentity | null>(null)
  const [browserSession, setBrowserSession] = useState<BrowserRequestSession | null>(null)
  const [browserIdentityGeneration, setBrowserIdentityGeneration] = useState(0)
  const [confirmingBrowserIdentity, setConfirmingBrowserIdentity] = useState(false)
  const [browserIdentityError, setBrowserIdentityError] = useState(false)
  const pendingBrowserRead = useRef<BrowserConfirmation | null>(null)
  const retryIdentityButtonRef = useRef<HTMLButtonElement>(null)
  const userRef = useRef<UserInfo | null>(null)

  const [bootError, setBootError] = useState(false)
  const [hostStatus, setHostStatus] = useState<HostStatus>('pending')
  const [hostAuthenticated, setHostAuthenticated] = useState(false)
  const [hostLogoutError, setHostLogoutError] = useState(false)
  const confirmDialogRef = useRef<HTMLDialogElement>(null)

  useLayoutEffect(() => {
    userRef.current = user
  }, [user])

  useLayoutEffect(() => {
    const dialog = confirmDialogRef.current
    if (!confirmingBrowserIdentity || !dialog) return
    // The modal covers and inerts the rest of the document, including app portals.
    dialog.showModal()
    dialog.focus()
    const blockBackgroundKeys = (event: KeyboardEvent) => {
      if (event.target instanceof Node && dialog.contains(event.target)) return
      event.preventDefault()
      event.stopPropagation()
    }
    const focusableControls = () => Array.from(dialog.querySelectorAll<HTMLElement>(
      'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])',
    )).filter(control => control.getClientRects().length > 0 && getComputedStyle(control).visibility !== 'hidden')
    const keepDialogKeysInside = (event: KeyboardEvent) => {
      if (event.key === 'Tab') {
        const controls = focusableControls()
        const current = controls.indexOf(document.activeElement as HTMLElement)
        const next = current < 0
          ? (event.shiftKey ? controls.length - 1 : 0)
          : (current + (event.shiftKey ? -1 : 1) + controls.length) % controls.length
        event.preventDefault()
        if (controls.length) controls[next].focus()
        else dialog.focus()
      }
      // Native button activation keeps working; app-level shortcuts stay inert.
      event.stopPropagation()
    }
    const keepFocusInside = (event: FocusEvent) => {
      if (event.target instanceof Node && dialog.contains(event.target)) return
      const control = focusableControls()[0]
      if (control) control.focus()
      else dialog.focus()
    }
    window.addEventListener('keydown', blockBackgroundKeys, true)
    dialog.addEventListener('keydown', keepDialogKeysInside)
    document.addEventListener('focusin', keepFocusInside, true)
    return () => {
      window.removeEventListener('keydown', blockBackgroundKeys, true)
      dialog.removeEventListener('keydown', keepDialogKeysInside)
      document.removeEventListener('focusin', keepFocusInside, true)
      dialog.close()
    }
  }, [confirmingBrowserIdentity])

  useLayoutEffect(() => {
    if (confirmingBrowserIdentity && browserIdentityError) retryIdentityButtonRef.current?.focus()
  }, [browserIdentityError, confirmingBrowserIdentity])

  const discardBrowserQueries = useCallback(() => {
    // After /auth/me confirms a different identity, drop cached results and
    // abort in-flight observers so a late previous-identity response cannot land.
    void queryClient.cancelQueries(undefined, { revert: true })
    queryClient.clear()
  }, [queryClient])

  const commitBrowserIdentity = useCallback((nextUser: UserInfo | null, session: BrowserRequestSession | null) => {
    const previous = browserIdentity.current
    const next = nextUser && session ? { id: nextUser.id, role: nextUser.role, session } : null
    if (previous && (previous.session.server !== next?.session.server || previous.id !== next?.id || previous.role !== next?.role)) {
      discardBrowserQueries()
      // A peer can receive logout storage events after the new tokens are
      // already present, with the old route still mounted until confirmation.
      if (next) setBrowserIdentityGeneration(generation => generation + 1)
    }
    browserIdentity.current = next
    setBrowserSession(next?.session ?? null)
    setUser(nextUser)
    if (nextUser) void flushPendingPushRevocations(nextUser.id)
  }, [discardBrowserQueries])

  const cancelBrowserConfirmation = useCallback(() => {
    pendingBrowserRead.current?.controller.abort()
    pendingBrowserRead.current?.session.invalidate()
    pendingBrowserRead.current = null
  }, [])

  const resetBrowserSession = useCallback(() => {
    cancelBrowserConfirmation()
    browserIdentity.current?.session.invalidate()
    commitBrowserIdentity(null, null)
    setConfirmingBrowserIdentity(false)
    setBrowserIdentityError(false)
    setBootError(false)
    setBooting(false)
  }, [cancelBrowserConfirmation, commitBrowserIdentity])

  const suspendBrowserIdentity = useCallback(() => {
    cancelBrowserConfirmation()
    browserIdentity.current?.session.invalidate()
    // Hide protected routes immediately. Keep the old identity snapshot so
    // its cache is destroyed only after the replacement identity is confirmed.
    setUser(null)
    setBrowserSession(null)
    setConfirmingBrowserIdentity(false)
    setBrowserIdentityError(false)
    setBootError(false)
    setBooting(false)
  }, [cancelBrowserConfirmation])

  /* ── browser 通道：恢复本标签的会话，或重新确认另一标签更换的身份 ── */
  useEffect(() => {
    if (hostChannel !== 'browser') return
    let sharedConfirmationTimer: number | undefined
    const cancelSharedConfirmation = () => {
      if (sharedConfirmationTimer === undefined) return
      window.clearTimeout(sharedConfirmationTimer)
      sharedConfirmationTimer = undefined
    }

    async function confirm() {
      // Access and refresh credentials are written separately by the other tab.
      if (pendingBrowserRead.current?.session.isCurrent()) return
      if (!getAccessToken()) return suspendBrowserIdentity()
      cancelBrowserConfirmation()
      const read = { session: bindBrowserRequestSession(), controller: new AbortController() }
      pendingBrowserRead.current = read
      setBrowserSession(null)
      setBrowserIdentityError(false)
      setBootError(false)
      // Same-identity renewal keeps the live page mounted and covers it.
      // After logout or a server reset the user is already null, so boot
      // (or stay on /login) until /auth/me confirms the replacement.
      const retained = userRef.current !== null
      setConfirmingBrowserIdentity(retained)
      setBooting(!retained)
      let me: UserInfo | null = null
      let failed = false
      try {
        me = await authApi.me({ browserSession: read.session, signal: read.controller.signal, cache: 'no-store' })
      } catch (err) {
        failed = !(err instanceof ApiError && err.status === 401)
      }
      if (pendingBrowserRead.current !== read) return
      pendingBrowserRead.current = null
      if (read.session.server !== getApiBase()) return suspendBrowserIdentity()
      if (!read.session.isCurrent()) { void confirm(); return }
      if (failed) {
        read.session.invalidate()
        if (retained) {
          // Keep the confirmed page mounted behind the modal. A transient
          // identity read must not unmount forms that hold unsaved state.
          setBrowserIdentityError(true)
          setBootError(false)
          setConfirmingBrowserIdentity(true)
        } else {
          setUser(null)
          setBootError(true)
          setConfirmingBrowserIdentity(false)
        }
      } else {
        setBrowserIdentityError(false)
        commitBrowserIdentity(me, read.session)
        setConfirmingBrowserIdentity(false)
      }
      setBooting(false)
    }

    const scheduleSharedConfirmation = () => {
      if (sharedConfirmationTimer !== undefined) return
      // setTokens writes access and refresh separately. Coalesce those storage
      // events so /auth/me binds one complete credential pair, not two mixed ones.
      sharedConfirmationTimer = window.setTimeout(() => {
        sharedConfirmationTimer = undefined
        if (!getAccessToken()) suspendBrowserIdentity()
        else if (!browserIdentity.current?.session.isCurrent()) void confirm()
        else setConfirmingBrowserIdentity(false)
      }, 25)
    }

    const unsubscribe = subscribeToSharedSession(change => {
      // A server change clears the old identity. Credentials for the new server
      // arrive through its login, which triggers a separate confirmation.
      flushSync(() => {
        if (change === 'reset' || !getAccessToken()) {
          cancelSharedConfirmation()
          suspendBrowserIdentity()
        } else {
          // The peer may have already written the replacement pair when this
          // queued notification arrives. Cover the confirmed page in this
          // synchronous window; the coalesced /auth/me below decides identity.
          if (userRef.current !== null) setConfirmingBrowserIdentity(true)
          setBrowserIdentityError(false)
          scheduleSharedConfirmation()
        }
      })
    })
    window.addEventListener('pim:unauthorized', resetBrowserSession)
    window.addEventListener('pim:api-base-changed', suspendBrowserIdentity)
    void confirm()
    return () => {
      cancelSharedConfirmation()
      cancelBrowserConfirmation()
      unsubscribe()
      window.removeEventListener('pim:unauthorized', resetBrowserSession)
      window.removeEventListener('pim:api-base-changed', suspendBrowserIdentity)
    }
  }, [bootNonce, hostChannel, cancelBrowserConfirmation, commitBrowserIdentity, resetBrowserSession, suspendBrowserIdentity])

  /* ── host 通道：握手 → /auth/me 守卫（规格 §1/§6.1） ──────── */
  useEffect(() => {
    if (hostChannel !== 'host') return
    const session = getHostSession()
    if (!session) {
      // 有标记但没有页面可见的桥面：等同 500ms 没对上，保持 host 的可重试错误页
      setHostStatus('unavailable')
      setBooting(false)
      return
    }
    let cancelled = false
    /** 本次调用序：只有最后一次 me 的结果可以落地（重试/新代次会作废旧结果） */
    let meRun = 0
    let currentHandshake: HostHandshake | null = null

    /**
     * 作废正在等待的 me（规格 §2「会话结束只由 host.session.ended 表示」）。
     *
     * 本代次已经结束（收到匹配的 `host.session.ended`）或**根本不再调用** me
     * （新代次 `authenticated:false`）时，在飞的旧 me 迟到返回的 200 不属于当前代次：
     * 它不得重新写入用户、也不得让 `RequireAuth` 再次放行受保护路由。
     * 只递增调用序；清用户/清 booting 由调用方按 §6.2 的时机做。
     */
    const invalidatePendingMe = (): void => {
      meRun += 1
    }

    const runMe = async (): Promise<void> => {
      const id = ++meRun
      setBootError(false)
      setBooting(true)
      try {
        const me = await authApi.me()
        if (!cancelled && id === meRun) setUser(me)
      } catch (err) {
        if (cancelled || id !== meRun) return
        const status = err instanceof ApiError ? err.status : -1
        // 401：client 侧已按规格 §6.2 走过一次宿主刷新并只重放一次；这里只保持未登录。
        // 其余错误（5xx/网络）走 bootError 可重试页，不退出宿主会话、不写 storage。
        if (status === 401) setUser(null)
        else setBootError(true)
      } finally {
        if (!cancelled && id === meRun) setBooting(false)
      }
    }

    const sync = (): void => {
      if (cancelled) return
      setHostStatus(session.status)
      const handshake = session.handshake
      setHostAuthenticated(handshake?.authenticated ?? false)
      if (handshake && handshake !== currentHandshake) {
        currentHandshake = handshake
        if (handshake.authenticated) {
          void runMe()
        } else {
          // authenticated:false → 不调用 /auth/me，用户保持 null
          // 本代次不会再调 me：作废可能仍在飞的旧 me（它的 200 不属于这一代）
          invalidatePendingMe()
          setUser(null)
          setBootError(false)
          setBooting(false)
        }
        return
      }
      if (!handshake) {
        // pending（等 host.state）：保持启动中；unavailable 交给可重试入口
        setBooting(session.status === 'pending')
      }
    }

    const offState = session.subscribe(sync)
    const offEnded = session.onEnded(() => {
      if (cancelled) return
      // 能走到这里说明 handshakeId 与当前代次匹配（判定在 HostSession 内）
      // 会话已结束：先作废在飞的 me —— 迟到的 200 不得把用户写回、不得让守卫放行
      invalidatePendingMe()
      setUser(null)
      setHostAuthenticated(false)
      setBootError(false)
      setBooting(false)
      setHostStatus(session.status)
    })
    // 监听器装好后发 page.ready；500ms 没有合法 host.state → host/unavailable
    session.start()
    sync()
    return () => {
      cancelled = true
      offState()
      offEnded()
    }
  }, [hostChannel, bootNonce])

  const retryBoot = useCallback(() => setBootNonce((n) => n + 1), [])
  const retryBrowserIdentity = useCallback(() => {
    setBrowserIdentityError(false)
    setBootNonce((n) => n + 1)
  }, [])

  const login = useCallback(
    async (username: string, password: string) => {
      // host 通道不提供网页账密表单：不调 setTokens，也不发登录请求（规格 §6.1）
      if (hostChannel === 'host') {
        throw new ApiError('宿主通道不提供网页登录：请在桌面客户端登录后点重试', -1, 0)
      }
      const revision = authSessionRevision()
      const server = getApiBase()
      const res = await authApi.login(username, password)
      if (authSessionRevision() !== revision || getApiBase() !== server) {
        throw new ApiError('登录会话已切换，请重新登录', 401, 401)
      }
      cancelBrowserConfirmation()
      setTokens(res.accessToken, res.refreshToken)
      commitBrowserIdentity(res.user, bindBrowserRequestSession())
      setConfirmingBrowserIdentity(false)
      setBrowserIdentityError(false)
      setBootError(false)
      setBooting(false)
    },
    [hostChannel, cancelBrowserConfirmation, commitBrowserIdentity],
  )

  const logout = useCallback(() => {
    if (hostChannel === 'host') {
      /*
       * host 通道（规格 §6.2）：只发 `page.logout`，等匹配当前 handshakeId 的
       * `host.session.ended`（最长 2 秒）。用户只在收到该消息后才清（由 onEnded 做）。
       * 超时：用户与会话都保持，不 clearTokens，显示可重试错误。
       */
      setHostLogoutError(false)
      const session = getHostSession()
      if (!session) {
        setHostLogoutError(true)
        return
      }
      void session.logout().then((ok) => {
        if (ok) {
          setHostLogoutError(false)
          return
        }
        setHostLogoutError(true)
        notifyError('退出登录未完成：桌面宿主没有确认，请重试')
      })
      return
    }
    void revokeBrowserPushOnLogout(user?.id)
    clearTokens()
    resetBrowserSession()
  }, [hostChannel, resetBrowserSession, user?.id])

  const value = useMemo(
    () => ({
      user,
      browserSession,
      hostChannel,
      hostStatus,
      hostAuthenticated,
      hostLogoutError,
      booting,
      bootError,
      retryBoot,
      login,
      logout,
    }),
    [
      user,
      browserSession,
      hostChannel,
      hostStatus,
      hostAuthenticated,
      hostLogoutError,
      booting,
      bootError,
      retryBoot,
      login,
      logout,
    ],
  )

  return (
    <AuthContext.Provider value={value}>
      <div
        key={browserIdentityGeneration}
        className={confirmingBrowserIdentity ? 'hidden' : undefined}
        aria-hidden={confirmingBrowserIdentity || undefined}
        inert={confirmingBrowserIdentity || undefined}
      >
        {children}
      </div>
      {confirmingBrowserIdentity && createPortal(
        <dialog
          ref={confirmDialogRef}
          className="pointer-events-auto fixed inset-0 m-0 size-full max-h-none max-w-none border-0 bg-surface p-0"
          aria-label="正在确认登录身份"
          onCancel={event => event.preventDefault()}
        >
          <div className="grid h-full place-items-center p-6 text-center" aria-busy={!browserIdentityError}>
            {browserIdentityError
              ? (
                  <div role="alert" className="max-w-md space-y-3">
                    <p className="font-medium text-text-1">身份确认暂时失败</p>
                    <p className="text-sm leading-6 text-text-2">暂时无法重新确认当前登录身份。页面内容尚未改动，请检查网络后重试。</p>
                    <Button ref={retryIdentityButtonRef} onClick={retryBrowserIdentity}>重试</Button>
                  </div>
                )
              : <Spinner className="size-6" />}
          </div>
        </dialog>,
        document.body,
      )}
    </AuthContext.Provider>
  )
}

export function useAuth(): AuthContextValue {
  const ctx = useContext(AuthContext)
  if (!ctx) throw new Error('useAuth 必须在 AuthProvider 内使用')
  return ctx
}
