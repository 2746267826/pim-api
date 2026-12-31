/*
 * API 地址配置（v0.3 计划的结构性新增）。
 * - 存储 localStorage pim.apiBase（协议://主机:端口，不含 /api/v1；空 = 同源）
 * - 所有请求/瓦片/下载 URL 必须经 apiUrl() 拼接，禁止散落拼接
 * - 空地址使用当前页面的同源 origin，远程地址须通过 HTTPS 校验
 */
import { markAuthSessionChanged } from './auth-session-revision'
import { STORAGE_KEYS, getJSON, getString, setJSON, setString } from './storage'

const HISTORY_LIMIT = 5

export type ApiBaseReasonCode =
  | 'invalid-url'
  | 'unsupported-scheme'
  | 'address-components'
  | 'remote-http-blocked'

export interface ApiBaseValidation {
  ok: boolean
  value: string
  reasonCode: ApiBaseReasonCode | null
  message: string
  isLoopback: boolean
}

export type ApiBaseIssueCode = 'legacy-remote-http'

export interface ApiBaseIssue {
  code: ApiBaseIssueCode
  storedBase: string
  message: string
}

export class ApiBaseBlockedError extends Error {
  readonly issue: ApiBaseIssue

  constructor(issue: ApiBaseIssue) {
    super(issue.message)
    this.name = 'ApiBaseBlockedError'
    this.issue = issue
  }
}

const LOOPBACK_HOSTS = new Set(['127.0.0.1', 'localhost', '::1', '10.0.2.2'])

/** 本机回环（含 Android 模拟器 10.0.2.2）保留 HTTP 作为开发例外。 */
export function isLoopbackHost(hostname: string): boolean {
  const normalized = hostname.toLowerCase().replace(/^\[|\]$/g, '')
  return LOOPBACK_HOSTS.has(normalized)
}

/**
 * 归一化用户输入的 API 地址：base 恒为「源地址」（协议://主机:端口，不含 /api/v1）。
 * 用户常把完整 API URL（如 https://host:5858/api/v1）整个粘贴进来——
 * 不去掉后缀会拼出 /api/v1/api/v1/... 全部 404，故存储与测试拼接前统一剥离。
 */
export function normalizeApiBaseInput(raw: string): string {
  return raw
    .trim()
    .replace(/\/+$/, '')
    .replace(/\/api\/v1$/i, '')
    .replace(/\/api$/i, '')
}

/**
 * Q04：远程服务器只允许 HTTPS；回环 HTTP 仅用于本机开发。
 * 保存与测试连接都必须先过这一层，不能只靠浏览器/WebView 的事后拦截。
 */
export function validateApiBaseInput(raw: string): ApiBaseValidation {
  const value = normalizeApiBaseInput(raw)
  if (!value) {
    return { ok: true, value: '', reasonCode: null, message: '', isLoopback: false }
  }

  let parsed: URL
  try {
    parsed = new URL(value)
  } catch {
    return {
      ok: false,
      value,
      reasonCode: 'invalid-url',
      message: '地址需包含协议，例如 https://pim.example.com',
      isLoopback: false,
    }
  }

  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    return {
      ok: false,
      value,
      reasonCode: 'unsupported-scheme',
      message: '服务器地址必须使用 HTTPS（本机回环开发除外）。',
      isLoopback: false,
    }
  }

  if (parsed.username || parsed.password) {
    return {
      ok: false,
      value,
      reasonCode: 'address-components',
      message: '服务器地址不能包含账号或密码。',
      isLoopback: false,
    }
  }

  if (parsed.search || parsed.hash) {
    return {
      ok: false,
      value,
      reasonCode: 'address-components',
      message: '服务器地址不能包含查询参数或片段。',
      isLoopback: false,
    }
  }

  const loopback = isLoopbackHost(parsed.hostname)
  if (parsed.protocol === 'http:' && !loopback) {
    return {
      ok: false,
      value,
      reasonCode: 'remote-http-blocked',
      message: '远程服务器必须使用 HTTPS。此地址未保存，也未发送连接请求。',
      isLoopback: false,
    }
  }

  return { ok: true, value, reasonCode: null, message: '', isLoopback: loopback }
}

export function getApiBase(): string {
  const validation = validateApiBaseInput(getString(STORAGE_KEYS.apiBase) ?? '')
  return validation.ok ? validation.value : ''
}

/** Resolve an empty configured base to the browser origin for cache identity. */
export function resolveApiBaseBinding(
  configuredBinding: string,
  sameOrigin = typeof window === 'undefined' ? '' : window.location.origin,
): string {
  return configuredBinding || sameOrigin
}

/**
 * 表单编辑用：保留已保存的原始（归一化）值，即使它已不再可用。
 * 这样旧远程 HTTP 地址会显示在输入框里并给出可见错误，而不是被静默清空。
 */
export function getEditableApiBase(): string {
  return normalizeApiBaseInput(getString(STORAGE_KEYS.apiBase) ?? '')
}

/**
 * I1：已保存的远程 HTTP 地址必须阻断，不能静默回落到同源。
 * 同源探测/HTTPS/本机开发例外仍按 validateApiBaseInput 的既有语义处理。
 */
export function getApiBaseIssue(): ApiBaseIssue | null {
  const stored = getEditableApiBase()
  if (!stored) return null
  const validation = validateApiBaseInput(stored)
  if (validation.ok || validation.reasonCode !== 'remote-http-blocked') {
    return null
  }

  return {
    code: 'legacy-remote-http',
    storedBase: stored,
    message: `已保存的远程服务器地址 ${stored} 使用 HTTP。为防止登录凭据和笔记正文明文传输，已阻止所有数据请求。请改为 HTTPS 地址，或留空使用当前同源部署。`,
  }
}

export function getApiBaseHistory(): string[] {
  // 读取时也归一化并重新过传输门禁：旧版本可能存过远程 HTTP 地址
  const raw = getJSON<string[]>(STORAGE_KEYS.apiBaseHistory, [])
  const cleaned: string[] = []
  for (const item of raw) {
    const validation = validateApiBaseInput(item ?? '')
    if (!validation.ok || !validation.value) continue
    if (!cleaned.includes(validation.value)) cleaned.push(validation.value)
  }
  return cleaned
}

export function setApiBase(raw: string): void {
  const validation = validateApiBaseInput(raw)
  if (!validation.ok) {
    throw new Error(validation.message)
  }
  const value = validation.value
  const changed = value !== getApiBase()
  setString(STORAGE_KEYS.apiBase, value)
  if (changed) markAuthSessionChanged()
  if (value) {
    const rest = getApiBaseHistory().filter((x) => x !== value)
    setJSON(STORAGE_KEYS.apiBaseHistory, [value, ...rest].slice(0, HISTORY_LIMIT))
  }
  // 广播给侧边栏服务器指示等订阅者
  if (typeof window !== 'undefined') {
    window.dispatchEvent(new CustomEvent('pim:api-base-changed'))
  }
}

/** 拼接 API 相对路径（path 以 / 开头，如 /api/v1/...） */
export function apiUrl(path: string): string {
  const issue = getApiBaseIssue()
  if (issue) throw new ApiBaseBlockedError(issue)
  const base = getApiBase()
  if (!base) return path
  return path.startsWith('/') ? base + path : `${base}/${path}`
}

/** 用候选地址（而非当前生效地址）拼 URL，供"测试连接"使用；同样归一化误带的后缀 */
export function candidateUrl(base: string, path: string): string {
  const b = normalizeApiBaseInput(base)
  if (!b) return path
  return path.startsWith('/') ? b + path : `${b}/${path}`
}
