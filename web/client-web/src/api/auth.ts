import { apiGet, apiPost, type FetchOptions } from './client'
import type { AuthResponse, UserInfo } from './types'

/*
 * WO-AUTH-REGISTER-20261014 REQ-11 + Q01 / e377：公开注册已移除。
 * 账号由管理员在「用户管理」里创建（POST /api/v1/admin/users）；
 * 全新空库的首个管理员走 `setupApi.initialize`（一次性 bootstrap token）。
 */
export const authApi = {
  /** 登录（用户名或邮箱 + 密码；匿名端点） */
  login: (username: string, password: string) =>
    apiPost<AuthResponse>('/api/v1/auth/login', { username, password }, { auth: false }),

  /** 当前用户（页面刷新后恢复会话） */
  me: (options?: FetchOptions) => apiGet<UserInfo>('/api/v1/auth/me', options),
}
