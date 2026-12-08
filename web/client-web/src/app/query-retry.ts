import { ApiError } from '@/api/client'

function isAbort(error: unknown) {
  return error instanceof DOMException && error.name === 'AbortError'
}

/** 03 §1：重试最多 2 次、间隔 1 秒；4xx / 用户中止 / 登录过期不重试 */
export function queryRetry(failureCount: number, error: unknown) {
  if (error instanceof ApiError && error.status >= 400 && error.status < 500) return false
  if (isAbort(error)) return false
  return failureCount < 2
}
