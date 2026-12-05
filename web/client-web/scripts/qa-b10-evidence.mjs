/*
 * B10 真实 API 浏览器验收的纯判定逻辑。
 *
 * 与 qa-b10-real-api-browser.mjs 分离，原因有两点：
 *   1. 地址隔离与证据判定属于安全边界，必须能被单元测试直接覆盖，而不需要浏览器；
 *   2. 脚本本身要连 Chromium，测试只应该 import 这些纯函数。
 */

export const QA_B10_WEB_PORT = '3321'
export const QA_B10_LOOPBACK_HOSTS = ['127.0.0.1', 'localhost', '::1']
export const QA_B10_EXPECTED_CONSOLE_ERROR =
  'Failed to load resource: the server responded with a status of 503 (Service Unavailable)'
export const QA_B10_ENVIRONMENT_HEADER = 'x-pim-b10-environment'
export const QA_B10_DATABASE_HEADER = 'x-pim-b10-database'
export const QA_B10_BEGIN_PATH = '/api/v1/native-notes/versions'
export const QA_B10_CLONE_PATH = /^\/api\/v1\/native-notes\/versions\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\/clone$/i
export const QA_B10_COMPLETE_PATH = /^\/api\/v1\/native-notes\/versions\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\/complete$/i
const CREDENTIAL_PASSWORD_FIELD = 'pass' + 'word'

/**
 * API 目标不能落在这些端口上：
 *   3321 是脚本要求的 Vite 验收端口；
 *   5858 是本机默认 API 端口，可能连接非隔离数据；
 *   443 是本机 HTTPS 反向代理的常见生产入口；
 *   5432/5433 是 PostgreSQL 默认端口，避免把一次 API 探测误指向数据库。
 */
export const QA_B10_FORBIDDEN_API_PORTS = new Map([
  ['3321', 'Vite 验收端口'],
  ['5858', '本机默认 API 端口（可能连接非隔离数据）'],
  ['443', '本机 HTTPS 反向代理入口（可能连接生产 API）'],
  ['5432', 'PostgreSQL 默认端口'],
  ['5433', 'PostgreSQL 备用端口'],
])

function parseLoopbackRoot(raw, name) {
  let url
  try {
    url = new URL(raw)
  } catch {
    throw new Error(`${name} 不是合法 URL：${raw}`)
  }
  const host = url.hostname.replace(/^\[|\]$/g, '')
  if (url.protocol !== 'http:') throw new Error(`${name} 必须是 http：${raw}`)
  if (!QA_B10_LOOPBACK_HOSTS.includes(host)) throw new Error(`${name} 必须是 loopback：${raw}`)
  if (!url.port) throw new Error(`${name} 必须显式指定端口：${raw}`)
  if (url.href !== `${url.origin}/`) {
    throw new Error(`${name} 必须是根地址，不能带路径、查询、片段或凭据：${raw}`)
  }
  return { host, port: url.port, origin: url.origin }
}

/**
 * 只接受两个互相独立的 loopback 根地址：
 *   PIM_WEB_BASE   = http://127.0.0.1:3321
 *   PIM_API_TARGET = http://127.0.0.1:<显式端口>
 * 任何 HTTPS、非 loopback、默认端口、路径、查询、凭据、与 Vite 同源或命中保留端口的
 * 组合都会在加载 Playwright 之前被拒绝。
 */
export function parseIsolatedTargets(env = {}) {
  const rawBase = String(env.PIM_WEB_BASE ?? '').trim()
  const rawApi = String(env.PIM_API_TARGET ?? '').trim()
  const expectedDatabaseName = String(env.PIM_B10_DATABASE_NAME ?? '').trim()
  if (!rawBase || !rawApi) {
    throw new Error('需要 PIM_WEB_BASE、PIM_API_TARGET；脚本只允许连接隔离测试环境')
  }
  if (!/^pim_b10_[a-z0-9_]+$/.test(expectedDatabaseName)) {
    throw new Error('PIM_B10_DATABASE_NAME 必须是专用隔离库名，并以 pim_b10_ 开头')
  }
  const webBase = parseLoopbackRoot(rawBase, 'PIM_WEB_BASE')
  const apiTarget = parseLoopbackRoot(rawApi, 'PIM_API_TARGET')
  if (webBase.port !== QA_B10_WEB_PORT) {
    throw new Error(`PIM_WEB_BASE 必须使用隔离端口 ${QA_B10_WEB_PORT}：${rawBase}`)
  }
  const forbidden = QA_B10_FORBIDDEN_API_PORTS.get(apiTarget.port)
  if (forbidden) {
    throw new Error(`PIM_API_TARGET 不能使用端口 ${apiTarget.port}（${forbidden}）：${rawApi}`)
  }
  if (apiTarget.origin === webBase.origin) {
    throw new Error(`PIM_API_TARGET 不能与 Vite 同源：${rawApi}`)
  }
  return {
    webBase: webBase.origin,
    apiTarget: apiTarget.origin,
    webHost: webBase.host,
    webPort: webBase.port,
    apiHost: apiTarget.host,
    apiPort: apiTarget.port,
    expectedDatabaseName,
  }
}

/** 比较直连 API 与经 Vite 代理返回的 /api/version；checkedAt 随快照刷新，不参与比较。 */
export function versionFingerprint(version) {
  const pick = (key) => version?.[key] ?? null
  return JSON.stringify({
    version: pick('version'),
    latestVersion: pick('latestVersion'),
    capabilities: pick('capabilities'),
    error: pick('error'),
    windowsVersion: pick('windowsVersion'),
    androidVersion: pick('androidVersion'),
    shellWindowsVersion: pick('shellWindowsVersion'),
    shellAndroidVersion: pick('shellAndroidVersion'),
    webVersion: pick('webVersion'),
    webSha: pick('webSha'),
    webBuiltAt: pick('webBuiltAt'),
  })
}

/**
 * 只接受运行中 API 返回的、由同一 checkout 构建时写入的 `+<sha>` 版本尾缀。
 * 没有尾缀或尾缀不是 Git SHA 时不能证明运行态源码身份，必须保持 NOT-VERIFIED；
 * 有尾缀但与当前 HEAD 不匹配时是明确失败。
 */
export function versionSourceBinding(version, head) {
  const rawVersion = typeof version?.version === 'string' ? version.version : ''
  const fullHead = String(head ?? '').toLowerCase()
  const expectedSha7 = /^[0-9a-f]{40}$/.test(fullHead) ? fullHead.slice(0, 7) : null
  const suffix = rawVersion.match(/\+([^+]+)$/)?.[1]?.toLowerCase() ?? null
  if (!suffix) {
    return { status: 'NOT-VERIFIED', versionSha7: null, expectedSha7, reason: 'API 版本没有 +<sha> 构建尾缀' }
  }
  if (!/^[0-9a-f]{7,40}$/.test(suffix)) {
    return { status: 'INVALID', versionSha7: suffix, expectedSha7, reason: 'API 版本尾缀不是 Git SHA' }
  }
  if (!expectedSha7 || !fullHead.startsWith(suffix)) {
    return { status: 'MISMATCH', versionSha7: suffix, expectedSha7, reason: 'API 版本尾缀与当前 HEAD 不匹配' }
  }
  return { status: 'SHA7-MATCHED', versionSha7: suffix, expectedSha7, reason: null }
}

/**
 * Node fetch 必须使用 redirect:'manual'，再用这里拒绝 3xx、跨源最终 URL 和 redirect 标记。
 * 只检查 response.ok 会让一次 302 到非隔离 API 的跳转被误当成通过。
 */
export function assertVersionProbeResponse(response, origin, label) {
  const expectedOrigin = new URL(origin).origin
  const actualUrl = typeof response?.url === 'string' ? response.url : ''
  let actualOrigin
  try {
    actualOrigin = new URL(actualUrl).origin
  } catch {
    throw new Error(`${label} 没有返回可核验的最终 URL：${actualUrl || '(empty)'}`)
  }
  if (response?.redirected) {
    throw new Error(`${label} 跟随了 HTTP 重定向，拒绝继续探测：${actualUrl}`)
  }
  if (response?.status >= 300 && response?.status < 400) {
    throw new Error(`${label} 返回了 HTTP 重定向 ${response.status}，拒绝继续探测：${actualUrl}`)
  }
  if (actualOrigin !== expectedOrigin) {
    throw new Error(`${label} 最终 URL 逃出了 ${expectedOrigin}：${actualUrl}`)
  }
  if (!(response?.status >= 200 && response?.status < 300)) {
    throw new Error(`${label} 返回 HTTP ${response?.status ?? 'unknown'}：${actualUrl}`)
  }
}

/**
 * Vite 对直接 GET 的 `?raw` 仍返回模块：`export default "<JSON 字符串>"`。
 * 这里只接受这一种形态并解码出原始文件内容；HTML、SPA 回退或其它包装都拒绝，
 * 避免把“Vite 返回了某个 200 响应”误当成“运行中的 Vite 提供了当前 checkout 源文件”。
 */
export function decodeViteRawModule(source) {
  const text = String(source ?? '').trim()
  const match = /^export default ("(?:\\[\s\S]|[^"\\])*")\s*;?\s*(?:\/\/# sourceMappingURL=[\s\S]*)?$/.exec(text)
  if (!match) {
    throw new Error('运行中 Vite 的 ?raw 响应不是预期的 export default 字符串模块')
  }
  let decoded
  try {
    decoded = JSON.parse(match[1])
  } catch {
    throw new Error('运行中 Vite 的 ?raw 响应不是合法的 JSON 字符串')
  }
  if (typeof decoded !== 'string') {
    throw new Error('运行中 Vite 的 ?raw 响应不是字符串')
  }
  return decoded
}

/**
 * 浏览器只允许访问 Vite 自己的 http loopback origin。API 端口、HTTPS、其它主机、
 * 其它端口和带凭据 URL 一律拒绝；跨源重定向的后续请求会在这里被 route 拦截。
 */
export function isAllowedBrowserRequest(rawUrl, webOrigin) {
  let url
  let allowed
  try {
    url = new URL(rawUrl)
    allowed = new URL(webOrigin)
  } catch {
    return false
  }
  const allowedHost = allowed.hostname.replace(/^\[|\]$/g, '')
  if (allowed.protocol !== 'http:' ||
      !QA_B10_LOOPBACK_HOSTS.includes(allowedHost) ||
      allowed.port !== QA_B10_WEB_PORT) {
    return false
  }
  return url.protocol === 'http:' &&
    url.origin === allowed.origin &&
    !url.username &&
    !url[CREDENTIAL_PASSWORD_FIELD]
}

export function assertBrowserUrl(rawUrl, webOrigin) {
  if (!isAllowedBrowserRequest(rawUrl, webOrigin)) {
    throw new Error(`浏览器 URL 逃出了 Vite 隔离 origin ${new URL(webOrigin).origin}：${rawUrl}`)
  }
}

/**
 * 证明浏览器实际访问的是 PIM_API_TARGET：Vite 的 /api 代理必须返回与该地址直连一致的
 * 版本快照。代理没配置（返回 SPA 的 HTML）或指向别的 API 时都会在这里失败。
 */
export function assertProxyMatchesApi(directResult, proxyResult, apiTarget, expectedDatabaseName) {
  const directVersion = directResult?.body
  const proxyVersion = proxyResult?.body
  if (typeof directVersion?.version !== 'string' || directVersion.version.length === 0) {
    throw new Error(`PIM_API_TARGET ${apiTarget} 没有返回有效的 /api/version`)
  }
  if (!Array.isArray(directVersion.capabilities)) {
    throw new Error(`PIM_API_TARGET ${apiTarget} 的 /api/version 缺少 capabilities`)
  }
  assertIsolatedRuntime(directResult?.runtime, expectedDatabaseName, 'PIM_API_TARGET')
  assertIsolatedRuntime(proxyResult?.runtime, expectedDatabaseName, 'Vite /api 代理')
  if (versionFingerprint(directVersion) !== versionFingerprint(proxyVersion)) {
    throw new Error(
      `Vite 代理没有指向 PIM_API_TARGET ${apiTarget}：代理=${JSON.stringify(proxyVersion)}，直连=${JSON.stringify(directVersion)}`,
    )
  }
  if (JSON.stringify(directResult.runtime) !== JSON.stringify(proxyResult.runtime)) {
    throw new Error(`Vite 代理的测试环境/数据库标识与 PIM_API_TARGET ${apiTarget} 不一致`)
  }
  return {
    apiVersion: directVersion,
    proxyVersion,
    apiRuntime: directResult.runtime,
    proxyRuntime: proxyResult.runtime,
  }
}

export function assertIsolatedRuntime(runtime, expectedDatabaseName, label) {
  if (runtime?.environment !== 'Test') {
    throw new Error(`${label} 没有证明 ASPNETCORE_ENVIRONMENT=Test`)
  }
  if (runtime?.databaseName !== expectedDatabaseName || !/^pim_b10_[a-z0-9_]+$/.test(runtime.databaseName ?? '')) {
    throw new Error(`${label} 数据库不是指定的隔离库 ${expectedDatabaseName}`)
  }
}

/**
 * 汇总浏览器诊断并给出最终判定。
 *
 * PASS 需要同时满足：全部步骤通过；恰好注入一次失败；该失败被资源记录和控制台错误
 * 各观测到一次；没有 pageerror、非预期 console error、非预期 5xx、未匹配的注入失败；
 * 没有跨源请求；证据脚本和运行中 Vite 源哈希有效；运行中 API 版本尾缀绑定到当前
 * checkout HEAD；工作树干净且 head 是完整 SHA。
 */
export function evaluateDiagnostics({
  steps = [],
  injectedFailures = [],
  consoleErrors = [],
  pageErrors = [],
  failedRequests = [],
  resourceFailures = [],
  blockedRequests = [],
  expectedConsoleErrorText = QA_B10_EXPECTED_CONSOLE_ERROR,
  worktreeStatus = '',
  head = '',
  headAtFinish = head,
  repositoryRoot = '',
  scriptSha256 = '',
  evidenceScriptSha256 = '',
  webSourceSha256 = '',
  apiSourceBinding = 'NOT-VERIFIED',
  apiSourceSha7 = null,
} = {}) {
  const remainingInjectedFailures = [...injectedFailures]
  const unexpectedResourceFailures = []
  let matchedInjectedFailures = 0
  for (const failure of resourceFailures) {
    const index = remainingInjectedFailures.findIndex((injected) =>
      injected.status === failure.status &&
      injected.method === failure.method &&
      injected.path === failure.path)
    if (index < 0) {
      unexpectedResourceFailures.push(failure)
      continue
    }
    remainingInjectedFailures.splice(index, 1)
    matchedInjectedFailures += 1
  }

  let unobservedExpectedConsoleErrors = injectedFailures.length
  const unexpectedConsoleErrors = []
  for (const message of consoleErrors) {
    if (unobservedExpectedConsoleErrors > 0 && message === expectedConsoleErrorText) {
      unobservedExpectedConsoleErrors -= 1
      continue
    }
    unexpectedConsoleErrors.push(message)
  }

  const failedSteps = steps.filter((item) => item.status !== 'PASS').map((item) => item.name)
  const cleanWorktree = worktreeStatus === ''
  const headBound = typeof head === 'string' && /^[0-9a-f]{40}$/.test(head)
  const headUnchanged = headAtFinish === head
  const repositoryRootBound = typeof repositoryRoot === 'string' && repositoryRoot.length > 0
  const scriptHashesBound = /^[0-9a-f]{64}$/.test(scriptSha256) &&
    /^[0-9a-f]{64}$/.test(evidenceScriptSha256) &&
    /^[0-9a-f]{64}$/.test(webSourceSha256) &&
    webSourceSha256 === evidenceScriptSha256
  const sourceBound = apiSourceBinding === 'SHA7-MATCHED' &&
    typeof apiSourceSha7 === 'string' &&
    /^[0-9a-f]{7,40}$/.test(apiSourceSha7) &&
    typeof head === 'string' &&
    head.startsWith(apiSourceSha7)
  const diagnostics = {
    unexpectedConsoleErrors,
    pageErrors: [...pageErrors],
    failedRequests: [...failedRequests],
    blockedRequests: [...blockedRequests],
    unexpectedResourceFailures,
    unmatchedInjectedFailures: remainingInjectedFailures,
    matchedInjectedFailures,
    unobservedExpectedConsoleErrors,
    failedSteps,
    cleanWorktree,
    headBound,
    headUnchanged,
    repositoryRootBound,
    scriptHashesBound,
    sourceBound,
    worktreeStatus,
    head,
    headAtFinish,
    repositoryRoot,
    scriptSha256,
    evidenceScriptSha256,
    webSourceSha256,
    apiSourceBinding,
    apiSourceSha7,
  }
  const passed = failedSteps.length === 0 &&
    injectedFailures.length === 1 &&
    matchedInjectedFailures === 1 &&
    unexpectedConsoleErrors.length === 0 &&
    pageErrors.length === 0 &&
    failedRequests.length === 0 &&
    blockedRequests.length === 0 &&
    unexpectedResourceFailures.length === 0 &&
    remainingInjectedFailures.length === 0 &&
    unobservedExpectedConsoleErrors === 0 &&
    cleanWorktree &&
    headBound &&
    headUnchanged &&
    repositoryRootBound &&
    scriptHashesBound &&
    sourceBound
  return { ...diagnostics, passed }
}

/**
 * 校验“重试同一提交”：
 *   - 初次保存与一次重试会各发一个 begin/clone；两者必须是同一 POST 路径和请求体；
 *   - 两次 complete 必须方法、路径、请求体逐字节一致；
 *   - complete 的 versionId 必须等于 begin/clone 请求体里的 versionId；
 *   - 唯一注入的 503 必须命中第一次 complete。
 */
export function validateRetryEvidence({ intentRequests = [], completeRequests = [], injectedFailures = [] } = {}) {
  if (intentRequests.length !== 2) {
    throw new Error(`预期初次保存与重试各有一个 begin/clone 请求，实际收到 ${intentRequests.length} 个`)
  }
  const firstIntent = intentRequests[0]
  for (const request of intentRequests) {
    if (request.method !== 'POST') throw new Error(`begin 请求方法不是 POST：${request.method}`)
    if (request.path !== QA_B10_BEGIN_PATH && !QA_B10_CLONE_PATH.test(request.path)) {
      throw new Error(`begin/clone 请求路径异常：${request.path}`)
    }
    if (typeof request.body?.text !== 'string' || request.body.text.length === 0) {
      throw new Error('begin/clone 请求体为空，无法证明重试复用了同一提交')
    }
    if (request.path !== firstIntent.path || request.body.text !== firstIntent.body.text) {
      throw new Error('失败重试改变了同一提交的 begin/clone 请求')
    }
  }
  let intentPayload
  try {
    intentPayload = JSON.parse(firstIntent.body.text)
  } catch {
    throw new Error('begin/clone 请求体不是 JSON')
  }
  const versionId = intentPayload?.versionId ?? intentPayload?.material?.versionId
  if (typeof versionId !== 'string' || versionId.length === 0) {
    throw new Error('begin/clone 请求体缺少 versionId')
  }

  if (completeRequests.length !== 2) {
    throw new Error(`预期同一提交发送两次 complete，实际收到 ${completeRequests.length} 次`)
  }
  const [first, second] = completeRequests
  for (const request of completeRequests) {
    if (request.method !== 'POST') throw new Error(`complete 请求方法不是 POST：${request.method}`)
    if (!QA_B10_COMPLETE_PATH.test(request.path)) throw new Error(`complete 请求路径异常：${request.path}`)
    if (typeof request.body?.text !== 'string' || request.body.text.length === 0) {
      throw new Error('complete 请求体为空，无法证明重试复用了同一提交')
    }
    try {
      const payload = JSON.parse(request.body.text)
      if (!payload || typeof payload !== 'object' || Array.isArray(payload)) {
        throw new Error('not an object')
      }
    } catch {
      throw new Error('complete 请求体不是 JSON 对象')
    }
  }
  if (first.path !== second.path) throw new Error('失败重试创建了不同的材料版本')
  if (first.body.text !== second.body.text) throw new Error('失败重试改变了同一提交的请求体')
  if (first.body.sha256 !== second.body.sha256 || first.body.bytes !== second.body.bytes) {
    throw new Error('失败重试改变了同一提交的请求体摘要')
  }
  const pathVersionId = first.path.split('/')[5]
  if (pathVersionId.toLowerCase() !== versionId.toLowerCase()) {
    throw new Error(`complete 的版本 ${pathVersionId} 与提交的 ${versionId} 不一致`)
  }
  if (injectedFailures.length !== 1) {
    throw new Error(`预期注入 1 次 503，实际 ${injectedFailures.length} 次`)
  }
  const injected = injectedFailures[0]
  if (injected.status !== 503 || injected.method !== 'POST' || injected.path !== first.path || injected.requestIndex !== 0) {
    throw new Error(`注入的失败与首个 complete 请求不一致：${JSON.stringify(injected)}`)
  }
  return {
    intentRequests: intentRequests.map(({ method, path, body }) => ({
      method,
      path,
      body: { bytes: body.bytes, sha256: body.sha256 },
    })),
    completeRequests: completeRequests.map(({ method, path, body }) => ({
      method,
      path,
      body: { bytes: body.bytes, sha256: body.sha256 },
    })),
    versionId,
    sameSubmission: true,
  }
}
