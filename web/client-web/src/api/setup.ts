import { apiGet, apiPost } from './client'

/** Q01 / e377：公开初始化状态只有这一个布尔值，不接受任何缓存。 */
export interface SetupStatus {
  needsSetup: boolean
}

export interface SetupInitializeInput {
  token: string
  username: string
  password: string
}

export const setupApi = {
  /** 匿名状态查询；浏览器 HTTP 缓存与服务端缓存都必须禁用。 */
  status: (signal?: AbortSignal) =>
    apiGet<SetupStatus>('/api/setup/status', {
      auth: false,
      cache: 'no-store',
      signal,
    }),

  /** 首次管理员初始化。成功响应只带一句结果文案，不返回用户或令牌信息。 */
  initialize: (input: SetupInitializeInput) =>
    apiPost<string>('/api/setup/initialize', input, { auth: false }),
}
