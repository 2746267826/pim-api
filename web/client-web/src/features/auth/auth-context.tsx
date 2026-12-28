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
import { flushPendingPushRevocations, revokeBrowserPushOnLogout } from '@/features/notifications/logout'

interface AuthContextValue {
  user: UserInfo | null
  /** Set after login or /auth/me confirms the current browser credentials. */
  browserSession: BrowserRequestSession | null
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
  /** 纯客户端清令牌，登出不调用服务端。 */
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
  }, [bootNonce, cancelBrowserConfirmation, commitBrowserIdentity, resetBrowserSession, suspendBrowserIdentity])

  const retryBoot = useCallback(() => setBootNonce((n) => n + 1), [])
  const retryBrowserIdentity = useCallback(() => {
    setBrowserIdentityError(false)
    setBootNonce((n) => n + 1)
  }, [])

  const login = useCallback(
    async (username: string, password: string) => {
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
    [cancelBrowserConfirmation, commitBrowserIdentity],
  )

  const logout = useCallback(() => {
    void revokeBrowserPushOnLogout(user?.id)
    clearTokens()
    resetBrowserSession()
  }, [resetBrowserSession, user?.id])

  const value = useMemo(
    () => ({
      user,
      browserSession,
      booting,
      bootError,
      retryBoot,
      login,
      logout,
    }),
    [
      user,
      browserSession,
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
