#!/usr/bin/env node
/*
 * WO-N02 processing-status verification against the official built Web entry.
 *
 * Inputs come from the disposable API seed written by scripts/ci/api-acceptance.py:
 *   PIM_QA_WEB_BASE       built Web entry, for example http://127.0.0.1:4173
 *   PIM_QA_API_BASE       isolated API base; when set it must normalize to the exact
 *                         manifest.apiBase origin/path, otherwise the script fails closed
 *   PIM_QA_SEED_MANIFEST  seed manifest containing noteId/currentVersionId
 *   PIM_QA_SEED_CREDENTIALS  disposable account credentials (never printed)
 *   PIM_QA_ACCOUNT        manifest account to drive, defaults to yi (ordinary user); jia is admin
 *   PIM_QA_NOTE_KEY       manifest note key, defaults to the first note of that account
 *   PIM_QA_MODEL_BASE_URL optional OpenAI-compatible loopback base URL for the disposable model;
 *                         when omitted the script starts scripts/ci/fake-ai-server.mjs locally.
 *                         An external override is accepted only when the same normalized
 *                         origin/path appears in manifest.modelBaseUrls,
 *                         manifest.isolation.modelBaseUrls,
 *                         manifest.seedIsolation.modelBaseUrls or
 *                         manifest.isolationModelBaseUrls, and /health is ready first.
 *   PIM_QA_MODEL_NAME     optional stable model profile name, defaults to N02 browser QA loopback
 *
 * The script reads the actual role from the login response and asserts the matching
 * ordinary/admin copy and return path. It injects one status-read failure burst and one
 * manual-start 503, performs both retries on the processing page, then verifies the return.
 * It reuses or prepares one disposable default note-organization model so the second real
 * start POST can succeed. All other requests go to the real isolated API. It does not create
 * notes or background jobs manually, and never points at production.
 *
 * Isolation gate (all checks run before credentials are read or any login/write request):
 * - manifest.seedOnly must be true and manifest.apiBase must exist.
 * - API, Web and model bases must be http(s) loopback origins with no userinfo/query/fragment.
 * - Web must serve /api/version through the same formal build entry; its response identity
 *   is compared item-by-item with the direct manifest API, /web-version.json must match the
 *   API-embedded Web build, and browser requests must stay on the Web origin.
 * - One restrictive route is installed before the first /login navigation and stays active
 *   through the build-identity probes, seed-proxy handoff, and final model health probe. Its
 *   preflight phase admits only same-origin, credential-free GET/HEAD resources and probes;
 *   login, write, cross-origin and unreadable-header requests are aborted before transport.
 *   Preflight re-fetches use an independent credential-free transport, never the browser's
 *   shared Cookie jar, and strip request cookies/authorization and response Set-Cookie.
 *   Upstream 3xx and any Location response is converted to a failure with no Location. A late
 *   request during the handoff is still screened. After every prerequisite passes, an explicit
 *   login phase admits only /api/v1/auth/login, /api/v1/auth/refresh and read-only probes; every
 *   other write stays blocked until /api/v1/auth/me proves the preselected owner and the session
 *   Bearer is bound. Only then is the work-phase proxy enabled.
 * - In the work phase every browser /api request is forwarded to manifest.apiBase through the
 *   seed binding, and the binding plus first-failure state are re-checked after all asynchronous
 *   work and immediately before the upstream fetch. A missing or mismatched binding fails before
 *   credentials, login, model writes or processing/start. All upstream 3xx and any Location
 *   response are rejected. processing/start must use the canonical route; case, MCP, encoded,
 *   trailing-slash and other unapproved forms fail closed. The actual body may contain one
 *   unambiguous noteId/versionId identity, is validated against the selected seed sample and
 *   re-serialized before forwarding. Duplicate, case-variant, reserved/prototype and unapproved
 *   fields are rejected before any canonical object is rebuilt. resumePending or recycleStopped
 *   recovery has no verified task target and fails closed.
 * - After browser login the browser session is proved through /api/v1/auth/me and must match the
 *   preselected manifest owner; later sensitive browser writes must use that verified session.
 * - The model defaults to a disposable loopback fake-ai-server owned by this process. PID,
 *   port, /health and the baseUrl saved into model-settings are recorded and cross-checked.
 * - When the selected note needs a new ASR task, the effective account/global cloud route is
 *   resolved and the exact model base URL must be loopback, manifest-authorized and healthy
 *   before processing/start. A manifest without an ASR allowlist is only safe for samples that
 *   do not create a new ASR requirement.
 * - Only after API/Web/model gates pass are credentials read, login sent, model settings
 *   written, or processing/start posted.
 *
 * Offline synthetic regression (no browser, no credentials, no network):
 *   node web/scripts/qa/qa-n02-processing-status.mjs --self-test
 * The self-test exercises the preflight failure gates and proves they stop before credentials
 * or writes. It is explicitly NOT a real browser run and does not stand in for browser QA.
 * Static prerequisite check (no browser, credentials or network):
 *   node web/scripts/qa/qa-n02-processing-status.mjs --check
 */
import assert from 'node:assert/strict'
import { createHash, randomUUID } from 'node:crypto'
import { createRequire } from 'node:module'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:net'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { spawn, spawnSync } from 'node:child_process'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../..')
const repoRoot = resolve(root, '..')
const env = process.env

const VERSION_IDENTITY_FIELDS = [
  // checkedAt/error are volatile GitHub release snapshot fields; the stable identity is compared.
  'version',
  'capabilities',
  'latestVersion',
  'windowsVersion',
  'androidVersion',
  'webVersion',
  'webSha',
  'webBuiltAt',
]

const MODEL_ALLOWLIST_KEYS = 'modelBaseUrls / isolation.modelBaseUrls / '
  + 'seedIsolation.modelBaseUrls / isolationModelBaseUrls'
const ASR_CLOUD_ROUTES = new Set(['cloud-asr', 'cloud-multimodal'])
const EMPTY_GUID = '00000000-0000-0000-0000-000000000000'
const PROCESSING_START_CANONICAL_PATH = '/api/v1/native-notes/processing/start'
const PROCESSING_START_SUFFIX = /\/processing\/start\/?$/
const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

const overallLabels = {
  WaitingForMaterial: '等待材料',
  PendingProcessing: '待发起处理',
  Processing: '处理中',
  PartiallyCompleted: '部分完成',
  Completed: '处理完成',
  NeedsAttention: '需要处理或阻断',
}

const managedChildren = []
const sleep = (milliseconds) => new Promise((resolvePromise) => setTimeout(resolvePromise, milliseconds))

function required(name) {
  const value = env[name]?.trim()
  if (!value) throw new Error(`缺少环境变量 ${name}`)
  return value
}

function readJson(path, name) {
  try {
    return JSON.parse(readFileSync(path, 'utf8'))
  } catch (error) {
    throw new Error(`${name} 不可读：${error instanceof Error ? error.message : error}`)
  }
}

function pickNote(manifest, account, noteKey) {
  const notes = manifest.notes ?? {}
  if (noteKey) {
    const note = notes[noteKey]
    assert.ok(note, `种子清单缺少笔记 ${noteKey}`)
    return { key: noteKey, note }
  }
  const entry = Object.entries(notes).find(([, note]) =>
    note && typeof note === 'object' && note.account === account &&
    typeof note.noteId === 'string' && typeof note.readBack?.currentVersionId === 'string')
  assert.ok(entry, `种子清单没有账号 ${account} 的可用笔记`)
  return { key: entry[0], note: entry[1] }
}

function loopbackHostname(hostname) {
  const host = hostname.toLowerCase()
  if (host === 'localhost' || host === '[::1]' || host === '::1') return true
  if (!/^127(?:\.\d{1,3}){3}$/.test(host)) return false
  return host.split('.').every((part) => Number(part) <= 255)
}

function portOf(url) {
  if (url.port) return Number(url.port)
  return url.protocol === 'https:' ? 443 : 80
}

function normalizeLoopbackHttpBase(raw, label, { allowPath = true } = {}) {
  assert.ok(typeof raw === 'string' && raw.trim().length > 0, `${label} 必须是非空绝对地址`)
  let url
  try {
    url = new URL(raw.trim())
  } catch {
    throw new Error(`${label} 不是合法绝对地址`)
  }
  assert.ok(
    url.protocol === 'http:' || url.protocol === 'https:',
    `${label} 只接受 http(s) loopback origin`,
  )
  assert.equal(url.username, '', `${label} 不得包含 userinfo 用户名`)
  assert.equal(url.password, '', `${label} 不得包含 userinfo 密码`)
  assert.equal(url.search, '', `${label} 不得包含 query`)
  assert.equal(url.hash, '', `${label} 不得包含 fragment`)
  assert.ok(loopbackHostname(url.hostname), `${label} 必须是 loopback origin，拒绝外部主机 ${url.hostname}`)
  const path = url.pathname.replace(/\/+$/, '')
  assert.ok(allowPath || path === '', `${label} 必须是 origin 根，不得包含路径 ${path || '/'}`)
  return {
    raw: raw.trim(),
    url,
    origin: url.origin,
    path,
    base: url.origin + path,
    hostname: url.hostname,
    port: portOf(url),
  }
}

function canonicalModelBaseUrl(entry) {
  return `${entry.origin}${entry.path}/`
}

function modelAllowlistEntries(manifest) {
  const containers = [
    manifest?.modelBaseUrls,
    manifest?.modelBaseUrl,
    manifest?.isolationModelBaseUrls,
    manifest?.isolation?.modelBaseUrls,
    manifest?.isolation?.modelBaseUrl,
    manifest?.seedIsolation?.modelBaseUrls,
    manifest?.seedIsolation?.modelBaseUrl,
  ]
  const entries = []
  for (const value of containers) {
    if (value === undefined || value === null) continue
    if (Array.isArray(value)) entries.push(...value)
    else if (typeof value === 'string') entries.push(value)
    else throw new Error('manifest 模型隔离白名单必须是字符串或字符串数组')
  }
  return entries.map((value, index) =>
    normalizeLoopbackHttpBase(value, `manifest 模型隔离白名单[${index}]`, { allowPath: true }))
}

function sha256Hex(value) {
  return createHash('sha256').update(value).digest('hex')
}

function stableJson(value) {
  if (Array.isArray(value)) return `[${value.map(stableJson).join(',')}]`
  if (value && typeof value === 'object') {
    return `{${Object.keys(value).sort().map((key) =>
      `${JSON.stringify(key)}:${stableJson(value[key])}`).join(',')}}`
  }
  return JSON.stringify(value)
}

function seedManifestIdentity(manifest, apiBase) {
  const declared = manifest?.seedInstanceId ?? manifest?.instanceId ?? manifest?.seed?.instanceId
  if (typeof declared === 'string' && declared.trim()) return declared.trim()
  const notes = manifest?.notes ?? manifest?.seed?.notes
  assert.ok(
    notes && typeof notes === 'object',
    '种子清单缺少 notes，无法派生 seed 实例身份',
  )
  return `derived:${sha256Hex(stableJson({
    schemaVersion: manifest.schemaVersion ?? null,
    apiBase,
    notes,
    accounts: manifest.accounts ?? manifest.seed?.accounts ?? null,
  }))}`
}

function seedManifestFingerprint(manifest, apiBase) {
  return sha256Hex(stableJson({
    seedOnly: manifest?.seedOnly,
    apiBase,
    notes: manifest?.notes ?? null,
    accounts: manifest?.accounts ?? manifest?.seed?.accounts ?? null,
    seed: manifest?.seed ?? null,
  }))
}

function createSeedBinding({ manifest, api, web }) {
  const identity = seedManifestIdentity(manifest, api.base)
  const fingerprint = seedManifestFingerprint(manifest, api.base)
  let installed = false
  const assertStable = (label) => {
    assert.equal(api.base, binding.apiBase, `种子实例 API 基址已变化，拒绝${label}`)
    assert.equal(web.origin, binding.webOrigin, `种子实例 Web origin 已变化，拒绝${label}`)
    assert.equal(
      seedManifestIdentity(manifest, api.base),
      binding.identity,
      `种子实例身份已变化，拒绝${label}`,
    )
    assert.equal(
      seedManifestFingerprint(manifest, api.base),
      binding.fingerprint,
      `种子实例清单指纹已变化，拒绝${label}`,
    )
  }
  const binding = {
    kind: 'seed-bound-transport',
    identity,
    fingerprint,
    apiBase: api.base,
    apiOrigin: api.origin,
    apiPath: api.path,
    webOrigin: web.origin,
    get installed() {
      return installed
    },
    install(label = '安装种子实例代理绑定') {
      assert.equal(installed, false, '种子实例代理绑定不得重复安装')
      assertStable(label)
      installed = true
    },
    assertBound(label) {
      assert.ok(installed, `种子实例绑定缺失或尚未安装，拒绝${label}`)
      assertStable(label)
    },
  }
  return binding
}

function buildSeedApiTarget(api, sourceUrl) {
  const target = new URL(`${api.base}${sourceUrl.pathname}${sourceUrl.search}`)
  assert.equal(target.origin, api.origin, `种子 API 目标 origin 不匹配：${target.origin}`)
  const targetPath = target.pathname.toLowerCase()
  const expectedPrefix = `${api.path}/api`.toLowerCase()
  assert.ok(
    targetPath === expectedPrefix || targetPath.startsWith(`${expectedPrefix}/`),
    `种子 API 目标路径越界：${target.pathname}`,
  )
  return target
}

function isApiPath(pathname) {
  const lower = pathname.toLowerCase()
  return lower === '/api' || lower.startsWith('/api/')
}

function decodeBrowserPathname(pathname) {
  let current = pathname
  for (let round = 0; round < 4; round += 1) {
    let decoded
    try {
      decoded = decodeURIComponent(current)
    } catch {
      return null
    }
    if (decoded === current) return current
    current = decoded
  }
  try {
    return decodeURIComponent(current) === current ? current : null
  } catch {
    return null
  }
}

function normalizeServerPath(pathname) {
  const segments = []
  for (const segment of pathname.replace(/\\/g, '/').split('/')) {
    if (!segment || segment === '.') continue
    if (segment === '..') {
      segments.pop()
      continue
    }
    segments.push(segment)
  }
  return `/${segments.join('/')}`
}

function classifyBrowserRequestPath(pathname) {
  const decoded = decodeBrowserPathname(pathname)
  if (decoded === null) return { kind: 'unapproved', reason: 'path-decode-failed' }
  const normalized = normalizeServerPath(decoded)
  const rawApi = isApiPath(pathname.replace(/\\/g, '/'))
  const normalizedApi = isApiPath(normalized)
  if (!rawApi && !normalizedApi) return { kind: 'asset', normalized }
  if (decoded !== pathname || normalized !== decoded || !normalizedApi) {
    return { kind: 'unapproved', reason: 'ambiguous-api-path' }
  }
  return { kind: 'api', normalized }
}

function createGuardedApi({ apiBase, transport, fetchImpl = fetch }) {
  assert.ok(
    transport && typeof transport.assertBound === 'function',
    '种子实例绑定缺失，拒绝创建直接 API 客户端',
  )
  const assertGuarded = (label) => {
    if (typeof transport.assertHealthy === 'function') transport.assertHealthy(label)
    else transport.assertBound(label)
  }
  return async (path, { method = 'GET', token, body } = {}) => {
    assertGuarded(`直接 API ${method} ${path}`)
    assert.ok(typeof path === 'string' && path.startsWith('/'), '直接 API 路径必须以 / 开头')
    const target = new URL(`${apiBase}${path}`)
    const basePath = new URL(apiBase).pathname.replace(/\/+$/, '')
    const expectedPrefix = `${basePath}/api`
    assert.ok(
      target.pathname === expectedPrefix || target.pathname.startsWith(`${expectedPrefix}/`),
      `直接 API 必须留在 ${expectedPrefix} 路径下：${target.pathname}`,
    )
    const headers = { accept: 'application/json' }
    if (token) headers.authorization = `Bearer ${token}`
    if (body !== undefined) headers['content-type'] = 'application/json'
    const response = await fetchWithTimeout(fetchImpl, target.href, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      redirect: 'manual',
    }, 60_000)
    const text = await response.text()
    let payload = text
    try {
      payload = text ? JSON.parse(text) : null
    } catch {
      // Keep non-JSON transport errors out of the report.
    }
    return { status: response.status, payload }
  }
}

function headerValue(headers, name) {
  if (!headers) return null
  if (typeof headers.get === 'function') return headers.get(name)
  const key = Object.keys(headers).find((candidate) => candidate.toLowerCase() === name)
  return key === undefined ? null : headers[key]
}

function hasHeader(headers, name) {
  if (!headers) return false
  if (typeof headers.has === 'function') return headers.has(name)
  return Object.keys(headers).some((candidate) => candidate.toLowerCase() === name)
}

function assertUpstreamResponseAllowed(status, headers, label) {
  assert.ok(
    !(status >= 300 && status < 400),
    `${label}拒绝上游 3xx 重定向：HTTP ${status}`,
  )
  assert.ok(
    !hasHeader(headers, 'location'),
    `${label}拒绝任一上游 Location 响应头：HTTP ${status}`,
  )
}

const BROWSER_FORWARD_EXCLUDED_HEADERS = new Set([
  'host',
  'content-length',
  'connection',
  'accept-encoding',
  'origin',
  'referer',
  'cookie',
  'sec-fetch-mode',
  'sec-fetch-site',
  'sec-fetch-dest',
])

function browserForwardHeaders(headers) {
  const forwarded = {}
  for (const [name, value] of Object.entries(headers ?? {})) {
    if (BROWSER_FORWARD_EXCLUDED_HEADERS.has(name.toLowerCase())) continue
    forwarded[name] = value
  }
  return forwarded
}

async function forwardBrowserApiRequest({
  request,
  target,
  fetchImpl = fetch,
  sourceHeaders,
  body,
  beforeFetch,
  preflight = false,
  timeoutMilliseconds = 60_000,
}) {
  const requestHeaders = sourceHeaders ?? await request.allHeaders()
  const headers = preflight
    ? preflightForwardHeaders(requestHeaders)
    : browserForwardHeaders(requestHeaders)
  const postData = body === undefined ? request.postDataBuffer() : body
  if (beforeFetch) {
    const pending = beforeFetch()
    assert.ok(
      !pending || typeof pending.then !== 'function',
      '浏览器代理上游发送前检查必须是同步回调',
    )
  }
  const deadline = createUpstreamDeadline(timeoutMilliseconds, '浏览器代理上游')
  try {
    const response = await deadline.race(fetchImpl(target.href, {
      method: request.method(),
      headers,
      body: postData && postData.length ? postData : undefined,
      redirect: 'manual',
      signal: deadline.signal,
    }))
    assertUpstreamResponseAllowed(response.status, response.headers, '浏览器代理')
    const responseBody = Buffer.from(await deadline.race(response.arrayBuffer()))
    const responseHeaders = {}
    for (const [name, value] of response.headers.entries()) {
      const lower = name.toLowerCase()
      if ([
        'content-length',
        'content-encoding',
        'transfer-encoding',
        'connection',
        'set-cookie',
        'location',
      ].includes(lower)) continue
      responseHeaders[name] = value
    }
    return {
      status: response.status,
      headers: responseHeaders,
      body: responseBody,
      dispose: () => deadline.dispose(),
    }
  } catch (error) {
    deadline.dispose()
    throw error
  }
}

function createSeedBoundTransport({ binding, web, api, fetchImpl = fetch }) {
  const state = {
    installed: false,
    browserRequests: 0,
    forwarded: 0,
    blocked: 0,
    sensitiveRequests: 0,
    failure: null,
    requests: [],
    preflightGuard: null,
    context: null,
    expectedSessionToken: null,
    sessionOwnerId: null,
  }
  const transportSettledRoutes = new WeakSet()
  const guardOf = () => state.preflightGuard
  const isRouteSettled = (route) =>
    transportSettledRoutes.has(route) || guardOf()?.hasSettled?.(route) === true
  const abortRouteOnce = async (route) => {
    if (isRouteSettled(route)) return false
    transportSettledRoutes.add(route)
    const guard = guardOf()
    if (guard && typeof guard.abortRoute === 'function') {
      return guard.abortRoute(route)
    }
    await route.abort('blockedbyclient').catch(() => undefined)
    return true
  }
  const fulfillRouteOnce = async (route, response) => {
    if (isRouteSettled(route)) return false
    transportSettledRoutes.add(route)
    const guard = guardOf()
    if (guard && typeof guard.fulfillRoute === 'function') {
      return guard.fulfillRoute(route, response)
    }
    await route.fulfill(response)
    return true
  }
  const continueRouteOnce = async (route) => {
    if (isRouteSettled(route)) return false
    transportSettledRoutes.add(route)
    const guard = guardOf()
    if (guard && typeof guard.continueRoute === 'function') {
      return guard.continueRoute(route)
    }
    await route.continue().catch(() => undefined)
    return true
  }
  const guardPhaseAtEntry = () => {
    const guard = guardOf()
    if (!guard) return 'work'
    if (typeof guard.phase === 'function') return guard.phase()
    if (guard.state && typeof guard.state.phase === 'string') return guard.state.phase
    return guard.isWorkPhase() ? 'work' : 'preflight'
  }
  const handler = async (route) => {
    const request = route.request()
    const url = new URL(request.url())
    const pathKind = classifyBrowserRequestPath(url.pathname)
    if (pathKind.kind === 'unapproved') {
      state.blocked += 1
      const error = new Error(`浏览器请求路径形式未获批准，拒绝转发：${url.pathname}`)
      state.failure = state.failure ?? error
      await abortRouteOnce(route)
      return
    }
    const isApi = pathKind.kind === 'api'
    const entryPhase = guardPhaseAtEntry()
    const strictPreflightAtEntry = entryPhase === 'preflight'
    const screenActiveAtEntry = Boolean(state.preflightGuard) && entryPhase !== 'work'
    if (!isApi) {
      if (!screenActiveAtEntry) return continueRouteOnce(route)
      try {
        const decision = await state.preflightGuard.screen(route, request)
        if (decision.kind === 'asset') {
          await state.preflightGuard.forwardAsset(route, decision)
        } else if (decision.kind === 'work') {
          await continueRouteOnce(route)
        }
      } catch (error) {
        state.blocked += 1
        state.failure = state.failure ?? error
        await abortRouteOnce(route)
      }
      return
    }
    try {
      let requestHeaders = null
      if (screenActiveAtEntry) {
        const decision = await state.preflightGuard.screen(route, request)
        if (decision.kind === 'api' || decision.kind === 'auth') {
          requestHeaders = decision.headers ?? null
        } else if (decision.kind === 'asset') {
          await state.preflightGuard.forwardAsset(route, decision)
          return
        }
      }
      transport.assertHealthy(`浏览器 ${request.method()} ${url.pathname}`)
      assert.equal(
        url.origin,
        web.origin,
        `浏览器 API 请求必须走 Web 同源入口，实际 ${url.origin}`,
      )
      state.browserRequests += 1
      const target = buildSeedApiTarget(api, url)
      state.requests.push({ method: request.method(), source: request.url(), target: target.href })
      const sensitive = request.method() !== 'GET' && request.method() !== 'HEAD'
      if (sensitive) state.sensitiveRequests += 1
      const authTransition = ['/api/v1/auth/login', '/api/v1/auth/refresh']
        .includes(url.pathname.toLowerCase())
      if (sensitive && !authTransition) {
        const expectedSessionToken = transport.expectedSessionToken ?? state.expectedSessionToken
        assert.ok(
          expectedSessionToken,
          '浏览器会话尚未完成 /api/v1/auth/me owner 回执与 Bearer 绑定，拒绝敏感请求',
        )
        requestHeaders = requestHeaders ?? await request.allHeaders()
        const authorization = headerValue(requestHeaders, 'authorization')
        assert.ok(authorization, '浏览器敏感请求缺少已核验会话令牌，拒绝转发')
        const match = /^Bearer[ \t]+(\S+)$/i.exec(String(authorization).trim())
        assert.ok(match, '浏览器会话必须使用单一 Bearer 令牌')
        assert.equal(
          match[1],
          expectedSessionToken,
          '浏览器敏感请求会话令牌与已核验会话不一致',
        )
      }
      const startKind = classifyProcessingStartPath(url.pathname)
      if (startKind === 'unapproved') {
        throw new Error(`processing/start 路由形式未获批准，拒绝转发：${url.pathname}`)
      }
      let expectedStart = null
      if (startKind === 'canonical') {
        expectedStart = typeof transport.expectedStart === 'function'
          ? transport.expectedStart()
          : null
        assert.ok(expectedStart, 'processing/start 缺少受验证的种子身份目标')
      }
      if (transport.beforeSensitiveRequest) {
        await transport.beforeSensitiveRequest({ method: request.method(), url, target, request })
      }
      requestHeaders = requestHeaders ?? await request.allHeaders()
      let body = request.postDataBuffer()
      if (startKind === 'canonical') {
        body = assertProcessingStartRequest({ postDataBuffer: () => body }, expectedStart)
      }
      const forwarded = await forwardBrowserApiRequest({
        request,
        target,
        fetchImpl,
        sourceHeaders: requestHeaders,
        body,
        preflight: strictPreflightAtEntry,
        timeoutMilliseconds: strictPreflightAtEntry ? 15_000 : 60_000,
        beforeFetch: () =>
          transport.assertHealthy(`浏览器 ${request.method()} ${url.pathname} 上游发送前`),
      })
      const { dispose, ...response } = forwarded
      try {
        const fulfilled = await fulfillRouteOnce(route, response)
        if (fulfilled) state.forwarded += 1
      } finally {
        dispose?.()
      }
    } catch (error) {
      state.blocked += 1
      state.failure = state.failure ?? error
      await abortRouteOnce(route)
    }
  }
  const transport = {
    binding,
    state,
    expectedSessionToken: null,
    sessionOwnerId: null,
    expectedStart: null,
    beforeSensitiveRequest: null,
    setPreflightGuard(guard) {
      assert.ok(
        guard &&
          typeof guard.screen === 'function' &&
          typeof guard.forwardAsset === 'function' &&
          typeof guard.isWorkPhase === 'function',
        '限制路由守卫不可用，拒绝安装种子实例代理',
      )
      state.preflightGuard = guard
    },
    bindSession({ token, ownerId }) {
      assert.ok(typeof token === 'string' && token.trim(), '浏览器会话令牌缺失')
      assert.ok(typeof ownerId === 'string' && ownerId.trim(), '浏览器会话 owner 缺失')
      state.expectedSessionToken = token
      state.sessionOwnerId = ownerId
      transport.expectedSessionToken = token
      transport.sessionOwnerId = ownerId
    },
    async install(context) {
      assert.ok(context && typeof context.route === 'function',
        '种子实例代理绑定缺少浏览器上下文')
      assert.equal(state.installed, false, '种子实例代理绑定不得重复安装')
      binding.install('安装种子实例代理绑定')
      state.installed = true
      state.context = context
      try {
        await context.route('**/*', handler)
      } catch (error) {
        state.installed = false
        throw error
      }
    },
    assertBound(label) {
      binding.assertBound(label)
    },
    assertHealthy(label) {
      assert.equal(state.installed, true, `种子实例代理绑定尚未安装，拒绝${label}`)
      binding.assertBound(label)
      if (state.failure) throw state.failure
      if (state.preflightGuard?.state?.failure) throw state.preflightGuard.state.failure
    },
    setSensitiveGuard(guard) {
      assert.equal(typeof guard, 'function', '敏感请求守卫必须是函数')
      transport.beforeSensitiveRequest = guard
    },
    beginLoginPhase(label) {
      assert.equal(state.installed, true, `种子实例代理绑定尚未安装，拒绝${label}`)
      assert.ok(state.preflightGuard, `限制路由缺失，拒绝${label}`)
      state.preflightGuard.beginLoginPhase(label)
    },
    async beginWorkPhase(label) {
      assert.equal(state.installed, true, `种子实例代理绑定尚未安装，拒绝${label}`)
      assert.ok(state.preflightGuard, `限制路由缺失，拒绝${label}`)
      state.preflightGuard.assertClean(`${label}前限制路由`)
      state.preflightGuard.beginWorkPhase(label)
      if (state.context && typeof state.context.unroute === 'function') {
        await state.context.unroute('**/*', state.preflightGuard.handler)
      }
    },
  }
  return transport
}

function resolveApiBase(manifest, envLike) {
  assert.ok(manifest?.seedOnly === true, '种子清单必须来自一次性 seed_only 隔离环境')
  const manifestApi = normalizeLoopbackHttpBase(manifest?.apiBase, 'manifest.apiBase', { allowPath: true })
  const overrideRaw = envLike.PIM_QA_API_BASE?.trim()
  if (!overrideRaw) {
    return {
      ...manifestApi,
      source: 'manifest.apiBase',
      manifestBase: manifestApi.base,
    }
  }
  const override = normalizeLoopbackHttpBase(overrideRaw, 'PIM_QA_API_BASE', { allowPath: true })
  assert.equal(
    override.origin,
    manifestApi.origin,
    `PIM_QA_API_BASE 与 manifest.apiBase 的 origin 不一致：${override.origin} != ${manifestApi.origin}`,
  )
  assert.equal(
    override.path,
    manifestApi.path,
    `PIM_QA_API_BASE 与 manifest.apiBase 的 path 不一致：${override.path || '/'} != ${manifestApi.path || '/'}`,
  )
  return {
    ...override,
    source: 'PIM_QA_API_BASE',
    manifestBase: manifestApi.base,
  }
}

function validateWebBase(envLike) {
  const raw = envLike.PIM_QA_WEB_BASE?.trim()
  assert.ok(raw, '缺少环境变量 PIM_QA_WEB_BASE')
  return normalizeLoopbackHttpBase(raw, 'PIM_QA_WEB_BASE', { allowPath: false })
}

async function fetchWithTimeout(fetchImpl, url, options = {}, timeoutMilliseconds = 5_000) {
  const controller = new AbortController()
  const timer = setTimeout(() => controller.abort(), timeoutMilliseconds)
  try {
    return await fetchImpl(url, { ...options, signal: controller.signal })
  } finally {
    clearTimeout(timer)
  }
}

function createUpstreamDeadline(timeoutMilliseconds, label) {
  const controller = new AbortController()
  let timer = null
  let timedOut = false
  const deadline = new Promise((_, rejectDeadline) => {
    timer = setTimeout(() => {
      timedOut = true
      controller.abort()
      rejectDeadline(new Error(
        `${label}超过 ${timeoutMilliseconds}ms 未完成（含响应正文）`,
      ))
    }, timeoutMilliseconds)
    timer.unref?.()
  })
  deadline.catch(() => undefined)
  return {
    signal: controller.signal,
    race: (promise) => Promise.race([promise, deadline]),
    timedOut: () => timedOut,
    dispose: () => {
      if (!timer) return
      clearTimeout(timer)
      timer = null
    },
  }
}

function normalizedIdentity(identity) {
  const normalized = {}
  for (const field of VERSION_IDENTITY_FIELDS) normalized[field] = identity?.[field] ?? null
  if (Array.isArray(normalized.capabilities)) normalized.capabilities = [...normalized.capabilities].sort()
  return normalized
}

function versionIdentity(payload) {
  assert.ok(
    payload && typeof payload === 'object' && !Array.isArray(payload),
    '版本响应必须是 JSON 对象',
  )
  for (const field of ['shellWindowsVersion', 'shellAndroidVersion']) {
    assert.equal(
      Object.hasOwn(payload, field),
      false,
      `版本响应不得包含已退役字段 ${field}`,
    )
  }
  return normalizedIdentity(payload)
}

function assertSameVersionIdentity(direct, proxied, label) {
  const expected = normalizedIdentity(direct)
  const actual = normalizedIdentity(proxied)
  for (const field of VERSION_IDENTITY_FIELDS) {
    assert.deepEqual(
      actual[field],
      expected[field],
      `${label} 身份字段 ${field} 不一致：${JSON.stringify(actual[field])} != ${JSON.stringify(expected[field])}`,
    )
  }
  assert.ok(
    typeof expected.version === 'string' && expected.version.length > 0 &&
      expected.version !== '0.0.0(unknown)',
    'direct manifest API /api/version 缺少有效 version',
  )
  assert.ok(Array.isArray(expected.capabilities), 'direct manifest API /api/version 缺少 capabilities')
  for (const field of ['webVersion', 'webSha', 'webBuiltAt']) {
    assert.ok(
      typeof expected[field] === 'string' && expected[field].length > 0 && expected[field] !== 'unknown',
      `direct manifest API /api/version 缺少有效 ${field}`,
    )
  }
}

function assertWebVersionFileMatches(apiIdentity, file) {
  assert.ok(file && typeof file === 'object', 'Web /web-version.json 缺少结果')
  assert.equal(
    file.version,
    apiIdentity.webVersion,
    'Web /web-version.json version 与 API 内嵌 Web 版本不一致',
  )
  assert.equal(
    file.gitSha,
    apiIdentity.webSha,
    'Web /web-version.json gitSha 与 API 内嵌 Web SHA 不一致',
  )
  assert.equal(
    file.builtAt,
    apiIdentity.webBuiltAt,
    'Web /web-version.json builtAt 与 API 内嵌 Web 构建时间不一致',
  )
}

async function readVersionIdentity(fetchImpl, url, label) {
  let response
  try {
    response = await fetchWithTimeout(fetchImpl, url, {
      method: 'GET',
      redirect: 'manual',
      headers: { accept: 'application/json' },
    })
  } catch (error) {
    throw new Error(`${label} /api/version 不可达：${error instanceof Error ? error.message : error}`)
  }
  const text = await response.text()
  assert.equal(response.status, 200, `${label} /api/version 返回 HTTP ${response.status}`)
  assert.equal(response.url || url, url, `${label} /api/version 被重定向到 ${response.url}`)
  let payload
  try {
    payload = JSON.parse(text)
  } catch {
    throw new Error(`${label} /api/version 不是 JSON`)
  }
  return {
    url,
    status: response.status,
    payload,
    identity: versionIdentity(payload),
  }
}

async function probeHealth(fetchImpl, url, label, { attempts = 20, delayMilliseconds = 100 } = {}) {
  let lastError
  for (let attempt = 0; attempt < attempts; attempt += 1) {
    try {
      const response = await fetchWithTimeout(fetchImpl, url, {
        method: 'GET',
        redirect: 'manual',
        headers: { accept: 'application/json' },
      }, 3_000)
      const text = await response.text()
      if (response.status !== 200) {
        throw new Error(`${label} /health 返回 HTTP ${response.status}`)
      }
      let body
      try {
        body = JSON.parse(text)
      } catch {
        throw new Error(`${label} /health 不是 JSON`)
      }
      assert.equal(body?.status, 'ok', `${label} /health 状态不是 ok`)
      return { url, status: response.status, body }
    } catch (error) {
      lastError = error
      if (attempt + 1 < attempts) await sleep(delayMilliseconds)
    }
  }
  throw new Error(`${label} /health 未就绪：${lastError?.message ?? 'unknown'}`)
}

function assertModelHeld(model) {
  if (model.child) {
    assert.ok(Number.isInteger(model.pid) && model.pid > 0, '脚本启动的环回模型缺少 PID')
    assert.equal(model.child.exitCode, null, '脚本持有的环回模型进程已退出')
    assert.equal(model.child.killed, false, '脚本持有的环回模型进程已被终止')
    if (model.readiness) {
      assert.equal(model.readiness.pid, model.pid, '模型就绪信号 PID 与子进程不一致')
      assert.equal(model.readiness.port, model.port, '模型就绪信号端口与子进程不一致')
      assert.ok(
        model.readiness.line.includes(`127.0.0.1:${model.port}`),
        '模型就绪信号未绑定当前环回端口',
      )
    }
    return
  }
  assert.equal(model.pid, null, '外部模型不得伪造本地 PID')
}

function assertModelIdentity(model, health) {
  assert.ok(model && typeof model === 'object', '模型前置结果缺失')
  assert.ok(model.source, '模型前置结果缺少 source')
  assert.ok(model.baseUrl, '模型前置结果缺少 baseUrl')
  assert.ok(model.healthUrl, '模型前置结果缺少 healthUrl')
  const base = new URL(model.baseUrl)
  const healthUrl = new URL(model.healthUrl)
  assert.equal(base.origin, healthUrl.origin, '模型 baseUrl 与 /health origin 不一致')
  assert.equal(portOf(base), model.port, '模型端口与 baseUrl 不一致')
  assert.equal(portOf(healthUrl), model.port, '模型端口与 /health 不一致')
  assert.equal(healthUrl.pathname, '/health', '模型健康探针路径必须是 /health')
  assert.equal(healthUrl.search, '', '模型 /health 不得带 query')
  assert.equal(healthUrl.hash, '', '模型 /health 不得带 fragment')
  assert.equal(health.url, model.healthUrl, '模型 /health 探针地址不一致')
  assert.equal(health.status, 200, '模型 /health 未返回 200')
  assert.equal(health.body?.status, 'ok', '模型 /health 状态不是 ok')
  assertModelHeld(model)
}

function freeLoopbackPort() {
  return new Promise((resolvePort, reject) => {
    const server = createServer()
    server.once('error', reject)
    server.listen(0, '127.0.0.1', () => {
      const address = server.address()
      const port = address && typeof address === 'object' ? address.port : null
      server.close((error) => {
        if (error) reject(error)
        else if (port) resolvePort(port)
        else reject(new Error('无法分配环回模型端口'))
      })
    })
  })
}

async function startLoopbackModel() {
  const port = await freeLoopbackPort()
  const child = spawn(process.execPath, [resolve(repoRoot, 'scripts/ci/fake-ai-server.mjs')], {
    cwd: repoRoot,
    env: { ...env, FAKE_AI_PORT: String(port) },
    stdio: ['ignore', 'pipe', 'pipe'],
  })
  managedChildren.push(child)
  let stdout = ''
  let stderr = ''
  const startedAt = Date.now()
  child.stderr.on('data', (chunk) => {
    if (stderr.length < 4_000) stderr += chunk.toString()
  })
  child.once('error', (error) => {
    stderr += error.message
  })
  assert.ok(Number.isInteger(child.pid) && child.pid > 0, '无法启动环回模型进程')
  const readiness = await new Promise((resolveReady, rejectReady) => {
    const expected = `fake-ai-server listening on http://127.0.0.1:${port}`
    const timer = setTimeout(() => {
      rejectReady(new Error(`环回模型子进程未在超时前输出就绪信号：${expected}`))
    }, 15_000)
    const finish = (error, line) => {
      clearTimeout(timer)
      if (error) rejectReady(error)
      else resolveReady({ line, elapsedMs: Date.now() - startedAt, pid: child.pid, port })
    }
    child.stdout.on('data', (chunk) => {
      stdout += chunk.toString()
      const line = stdout.split(/\r?\n/).find((entry) => entry.includes(expected))
      if (line) finish(null, line.trim())
    })
    child.once('exit', (code, signal) => {
      finish(new Error(
        `环回模型子进程在就绪前退出：code=${code} signal=${signal} stderr=${stderr.trim()}`,
      ))
    })
    child.once('error', (error) => finish(error))
  }).catch((error) => {
    if (child.exitCode === null) child.kill('SIGTERM')
    throw error
  })
  return {
    source: 'repo fake-ai-server',
    pid: child.pid,
    port,
    baseUrl: `http://127.0.0.1:${port}/v1/`,
    healthUrl: `http://127.0.0.1:${port}/health`,
    child,
    readiness,
    stdout: () => stdout.trim(),
    stderr: () => stderr.trim(),
  }
}

async function resolveModelUpstream({
  manifest,
  env: envLike,
  fetchImpl = fetch,
  startModel = startLoopbackModel,
  probeHealthImpl = probeHealth,
}) {
  const configuredRaw = envLike.PIM_QA_MODEL_BASE_URL?.trim()
  if (!configuredRaw) {
    const model = await startModel()
    assert.equal(model?.source, 'repo fake-ai-server', '内部模型启动来源不一致')
    const health = await probeHealthImpl(fetchImpl, model.healthUrl, '脚本启动的环回模型', {
      attempts: 50,
    })
    assertModelIdentity(model, health)
    return { ...model, health }
  }

  const external = normalizeLoopbackHttpBase(
    configuredRaw,
    'PIM_QA_MODEL_BASE_URL',
    { allowPath: true },
  )
  const allowlist = modelAllowlistEntries(manifest)
  assert.ok(
    allowlist.length > 0,
    `使用 PIM_QA_MODEL_BASE_URL 时，manifest 模型隔离白名单必须通过 ${MODEL_ALLOWLIST_KEYS} 精确列出该地址`,
  )
  assert.ok(
    allowlist.some((entry) => entry.origin === external.origin && entry.path === external.path),
    `PIM_QA_MODEL_BASE_URL ${external.base} 未在 manifest 模型隔离白名单中精确出现`,
  )
  const model = {
    source: 'PIM_QA_MODEL_BASE_URL',
    pid: null,
    port: external.port,
    baseUrl: canonicalModelBaseUrl(external),
    healthUrl: `${external.origin}/health`,
  }
  const health = await probeHealthImpl(fetchImpl, model.healthUrl, '外部模型', { attempts: 20 })
  assertModelIdentity(model, health)
  return { ...model, health }
}

function loadPlaywright() {
  const requireFromWeb = createRequire(resolve(root, 'client-web/package.json'))
  return requireFromWeb('playwright')
}

function isForbiddenPreLoginRequest(method, url) {
  const path = url.pathname.toLowerCase()
  const verb = method.toUpperCase()
  if (verb === 'POST' && (path === '/api/v1/auth/login' || path === '/api/v1/auth/refresh')) {
    return true
  }
  if (verb === 'POST' && path === '/api/v1/ai/models') return true
  if (verb === 'PUT' && /^\/api\/v1\/ai\/models\/[^/]+$/.test(path)) return true
  if (verb === 'PUT' && path === '/api/v1/ai/model-settings') return true
  if (verb === 'POST' && classifyProcessingStartPath(url.pathname)) return true
  return false
}

function classifyProcessingStartPath(pathname) {
  const decoded = decodeBrowserPathname(pathname)
  if (decoded === null) {
    const raw = pathname.replace(/\\/g, '/').toLowerCase()
    return PROCESSING_START_SUFFIX.test(raw) ? 'unapproved' : null
  }
  const routed = decoded.replace(/\\/g, '/').toLowerCase()
  if (!PROCESSING_START_SUFFIX.test(routed)) return null
  return pathname === PROCESSING_START_CANONICAL_PATH ? 'canonical' : 'unapproved'
}

function isProcessingStartRequest(method, url) {
  return method.toUpperCase() === 'POST' &&
    classifyProcessingStartPath(url.pathname) === 'canonical'
}

const PREFLIGHT_AUTH_TRANSITION_PATHS = new Set([
  '/api/v1/auth/login',
  '/api/v1/auth/refresh',
])

function isPreflightAuthTransition(method, pathname) {
  return method === 'POST' &&
    PREFLIGHT_AUTH_TRANSITION_PATHS.has(pathname.toLowerCase())
}

function preflightForwardHeaders(headers) {
  const allowed = new Set([
    'accept',
    'accept-language',
    'cache-control',
    'if-modified-since',
    'if-none-match',
    'range',
    'user-agent',
  ])
  const forwarded = {}
  for (const [name, value] of Object.entries(headers ?? {})) {
    if (!allowed.has(name.toLowerCase())) continue
    forwarded[name] = value
  }
  return forwarded
}

function headerEntriesToObject(headers) {
  const entries = headers && typeof headers.entries === 'function'
    ? [...headers.entries()]
    : Object.entries(headers ?? {})
  const result = {}
  for (const [name, value] of entries) result[name] = value
  return result
}

function createPreflightRouteGuard({
  web,
  fetchImpl = fetch,
  timeoutMilliseconds = 15_000,
}) {
  const pendingRoutes = new Set()
  const state = {
    phase: 'preflight',
    allowed: [],
    blocked: [],
    failure: null,
    get pending() {
      return pendingRoutes.size
    },
  }
  const settledRoutes = new WeakSet()
  const settleRoute = async (route, settle) => {
    if (settledRoutes.has(route)) return false
    settledRoutes.add(route)
    try {
      await settle()
    } finally {
      pendingRoutes.delete(route)
    }
    return true
  }
  const abortRoute = async (route) => settleRoute(route, async () => {
    await route.abort('blockedbyclient').catch(() => undefined)
  })
  const fulfillRoute = async (route, response) => settleRoute(route, async () => {
    try {
      await route.fulfill(response)
    } catch {
      await route.abort('blockedbyclient').catch(() => undefined)
    }
  })
  const continueRoute = async (route) => settleRoute(route, async () => {
    await route.continue().catch(() => undefined)
  })
  const reject = async (route, request, url, reason) => {
    state.blocked.push({
      reason,
      method: request.method(),
      url: request.url(),
      path: url.pathname,
    })
    const error = new Error(
      `预检路由拦截 ${reason}：${request.method()} ${url.pathname}`,
    )
    state.failure = state.failure ?? error
    await abortRoute(route)
    throw error
  }
  const screen = async (route, requestArg) => {
    const request = requestArg ?? route.request()
    const entryPhase = state.phase
    if (entryPhase === 'work') return { kind: 'work' }
    pendingRoutes.add(route)
    let url
    try {
      url = new URL(request.url())
    } catch {
      return reject(route, request, { pathname: '(invalid-url)', search: '' }, 'invalid-url')
    }
    if (url.origin !== web.origin) return reject(route, request, url, 'cross-origin')
    const pathKind = classifyBrowserRequestPath(url.pathname)
    if (pathKind.kind === 'unapproved') {
      return reject(route, request, url, pathKind.reason)
    }
    const method = request.method().toUpperCase()
    const phase = entryPhase === 'preflight' || state.phase === 'preflight'
      ? 'preflight'
      : entryPhase === 'login' || state.phase === 'login'
        ? 'login'
        : 'work'
    if (phase !== 'login' && method !== 'GET' && method !== 'HEAD') {
      return reject(route, request, url, 'write')
    }
    let headers
    try {
      headers = await request.allHeaders()
    } catch {
      return reject(route, request, url, 'headers-unreadable')
    }
    if (phase === 'login') {
      if (isPreflightAuthTransition(method, url.pathname)) {
        state.allowed.push({ kind: 'auth', method, path: url.pathname })
        return { kind: 'auth', headers }
      }
      if (method !== 'GET' && method !== 'HEAD') {
        return reject(route, request, url, 'write-before-session-binding')
      }
      state.allowed.push({ kind: pathKind.kind, method, path: url.pathname })
      return { kind: pathKind.kind, headers }
    }
    if (hasHeader(headers, 'cookie') || hasHeader(headers, 'authorization')) {
      return reject(route, request, url, 'credential')
    }
    state.allowed.push({ kind: pathKind.kind, method, path: url.pathname })
    return { kind: pathKind.kind, headers: preflightForwardHeaders(headers) }
  }
  const recordForwardFailure = (request, url, reason, error) => {
    state.blocked.push({
      reason,
      method: request.method(),
      url: request.url(),
      path: url.pathname,
    })
    state.failure = state.failure ?? error
  }
  const rejectForwardResponse = async (route, status) => {
    await fulfillRoute(route, {
      status: 502,
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({
        error: 'preflight upstream response rejected',
        upstreamStatus: status,
      }),
    })
  }
  const forwardAsset = async (route, decision) => {
    const request = route.request()
    const url = new URL(request.url())
    const method = request.method().toUpperCase()
    let headers
    try {
      headers = decision?.headers ?? await request.allHeaders()
    } catch (error) {
      recordForwardFailure(request, url, 'headers-unreadable', error)
      await abortRoute(route)
      return
    }
    const deadline = createUpstreamDeadline(timeoutMilliseconds, '预检上游')
    try {
      let response
      try {
        response = await deadline.race(fetchImpl(url.href, {
          method,
          headers: preflightForwardHeaders(headers),
          redirect: 'manual',
          signal: deadline.signal,
        }))
      } catch (error) {
        recordForwardFailure(
          request,
          url,
          deadline.timedOut() ? 'upstream-timeout' : 'upstream-fetch-failed',
          error,
        )
        await abortRoute(route)
        return
      }
      let status
      try {
        status = response.status
        assertUpstreamResponseAllowed(status, response.headers, '预检路由')
      } catch (error) {
        recordForwardFailure(request, url, 'upstream-response-rejected', error)
        await rejectForwardResponse(route, status ?? null)
        return
      }
      let body
      try {
        body = Buffer.from(await deadline.race(response.arrayBuffer()))
      } catch (error) {
        recordForwardFailure(
          request,
          url,
          deadline.timedOut() ? 'upstream-body-timeout' : 'upstream-body-unreadable',
          error,
        )
        await abortRoute(route)
        return
      }
      let responseHeaders
      try {
        responseHeaders = {}
        for (const [name, value] of Object.entries(headerEntriesToObject(response.headers))) {
          if ([
            'location',
            'content-encoding',
            'content-length',
            'transfer-encoding',
            'connection',
            'set-cookie',
          ].includes(name.toLowerCase())) continue
          responseHeaders[name] = value
        }
      } catch (error) {
        recordForwardFailure(request, url, 'upstream-headers-unreadable', error)
        await abortRoute(route)
        return
      }
      await fulfillRoute(route, { status, headers: responseHeaders, body })
    } finally {
      deadline.dispose()
    }
  }
  const handler = async (route) => {
    try {
      const decision = await screen(route)
      if (decision.kind === 'work') return continueRoute(route)
      return await forwardAsset(route, decision)
    } catch (error) {
      state.failure = state.failure ?? error
      await abortRoute(route)
      return undefined
    }
  }
  const assertClean = (label) => {
    if (state.failure) throw state.failure
    assert.deepEqual(
      state.blocked,
      [],
      `${label}拦截了不允许的浏览器请求：${state.blocked.map((entry) =>
        `${entry.reason}:${entry.method} ${entry.path}`).join(', ')}`,
    )
    assert.equal(
      pendingRoutes.size,
      0,
      `${label}仍有 ${pendingRoutes.size} 条未结算预检请求，拒绝继续`,
    )
  }
  const assertNoRecordedFailure = (label) => {
    if (state.failure) throw state.failure
    assert.deepEqual(
      state.blocked,
      [],
      `${label}拦截了不允许的浏览器请求：${state.blocked.map((entry) =>
        `${entry.reason}:${entry.method} ${entry.path}`).join(', ')}`,
    )
  }
  const beginLoginPhase = (label) => {
    assertNoRecordedFailure(`${label}前`)
    assert.equal(state.phase, 'preflight', '限制路由只能从预检阶段进入登录阶段')
    state.phase = 'login'
  }
  const beginWorkPhase = (label) => {
    assertClean(`${label}前`)
    assert.equal(state.phase, 'login', '限制路由必须先完成登录阶段')
    state.phase = 'work'
  }
  return {
    state,
    handler,
    screen,
    forwardAsset,
    assertClean,
    beginLoginPhase,
    beginWorkPhase,
    isWorkPhase: () => state.phase === 'work',
    phase: () => state.phase,
    pendingCount: () => pendingRoutes.size,
    hasSettled: (route) => settledRoutes.has(route),
    settleRoute,
    abortRoute,
    fulfillRoute,
    continueRoute,
  }
}

async function probeWebVersionInBrowser({
  webBase,
  fetchImpl = fetch,
  preflightTimeoutMilliseconds = 15_000,
}) {
  const { chromium } = loadPlaywright()
  let browser
  let context
  let preflight
  let routeInstalled = false
  try {
    browser = await chromium.launch({
      executablePath: [chromium.executablePath(), '/usr/bin/google-chrome'].find(existsSync),
    })
    context = await browser.newContext({
      baseURL: webBase.base,
      serviceWorkers: 'block',
      viewport: { width: 1_280, height: 960 },
    })
    preflight = createPreflightRouteGuard({
      web: webBase,
      fetchImpl,
      timeoutMilliseconds: preflightTimeoutMilliseconds,
    })
    await context.route('**/*', preflight.handler)
    routeInstalled = true
    const page = await context.newPage()
    const consoleErrors = []
    const apiRequests = []
    const forbiddenRequests = []
    page.on('pageerror', (error) => consoleErrors.push(error.name))
    page.on('console', (message) => {
      if (message.type() === 'error') consoleErrors.push('console')
    })
    const onRequest = (request) => {
      const requestUrl = new URL(request.url())
      const requestKind = classifyBrowserRequestPath(requestUrl.pathname)
      if (requestKind.kind === 'asset') return
      apiRequests.push({
        method: request.method(),
        url: request.url(),
        origin: requestUrl.origin,
        path: requestUrl.pathname,
      })
      if (requestKind.kind === 'unapproved') {
        forbiddenRequests.push({
          reason: 'ambiguous-api-path',
          method: request.method(),
          url: request.url(),
        })
      }
      if (requestUrl.origin !== webBase.origin) {
        forbiddenRequests.push({
          reason: 'cross-origin-api-request',
          method: request.method(),
          url: request.url(),
        })
      }
      if (isForbiddenPreLoginRequest(request.method(), requestUrl)) {
        forbiddenRequests.push({
          reason: 'credential-or-write-before-login',
          method: request.method(),
          url: request.url(),
        })
      }
    }
    page.on('request', onRequest)
    await page.goto('/login')
    preflight.assertClean('首次导航上游响应')
    assert.equal(
      new URL(page.url()).origin,
      webBase.origin,
      'Web 登录入口重定向到异源，无法证明请求走同一正式构建入口',
    )
    const apiBaseOverride = await page.evaluate(() => localStorage.getItem('pim.apiBase'))
    assert.equal(
      apiBaseOverride,
      null,
      '登录前浏览器已存在 pim.apiBase 覆盖，无法证明请求走 Web 同源代理',
    )
    const result = await page.evaluate(async () => {
      const response = await fetch('/api/version', { cache: 'no-store', credentials: 'omit' })
      let body = null
      try {
        body = await response.json()
      } catch {
        body = null
      }
      return { status: response.status, url: response.url, body }
    })
    const webVersionResult = await page.evaluate(async () => {
      const response = await fetch('/web-version.json', { cache: 'no-store', credentials: 'omit' })
      let body = null
      try {
        body = await response.json()
      } catch {
        body = null
      }
      return { status: response.status, url: response.url, body }
    })
    page.off('request', onRequest)
    preflight.assertClean('登录前浏览器预检')
    assert.equal(result.status, 200, `Web 同源 /api/version 返回 HTTP ${result.status}`)
    assert.ok(result.body && typeof result.body === 'object', 'Web 同源 /api/version 不是 JSON 对象')
    const requestUrl = new URL(result.url)
    assert.equal(requestUrl.origin, webBase.origin, '浏览器 /api/version 请求未走 Web 同源代理')
    assert.equal(requestUrl.pathname, '/api/version', '浏览器 /api/version 请求路径不一致')
    assert.equal(requestUrl.search, '', '浏览器 /api/version 请求不得带 query')
    assert.equal(requestUrl.hash, '', '浏览器 /api/version 请求不得带 fragment')
    assert.equal(webVersionResult.status, 200, `Web 同源 /web-version.json 返回 HTTP ${webVersionResult.status}`)
    assert.ok(
      webVersionResult.body && typeof webVersionResult.body === 'object',
      'Web 同源 /web-version.json 不是 JSON 对象',
    )
    const webVersionUrl = new URL(webVersionResult.url)
    assert.equal(webVersionUrl.origin, webBase.origin, '浏览器 /web-version.json 未走 Web 同源入口')
    assert.equal(webVersionUrl.pathname, '/web-version.json', '浏览器 /web-version.json 路径不一致')
    assert.equal(webVersionUrl.search, '', '浏览器 /web-version.json 不得带 query')
    assert.equal(webVersionUrl.hash, '', '浏览器 /web-version.json 不得带 fragment')
    assert.deepEqual(forbiddenRequests, [], '登录前出现凭据或写请求')
    return {
      browser,
      context,
      page,
      identity: versionIdentity(result.body),
      webVersionFile: webVersionResult.body,
      requestUrl: result.url,
      preflight,
      sameOrigin: true,
      apiRequests,
      forbiddenRequests,
      consoleErrors,
    }
  } catch (error) {
    if (routeInstalled) await context?.unroute('**/*', preflight?.handler).catch(() => undefined)
    await browser?.close()
    throw error
  }
}

async function runIsolationPreflight({
  manifest,
  env: envLike,
  fetchImpl = fetch,
  browserFetchImpl = fetch,
  browserProbe = probeWebVersionInBrowser,
  startModel = startLoopbackModel,
  probeHealthImpl = probeHealth,
  bindingFactory = createSeedBinding,
  transportFactory = createSeedBoundTransport,
}) {
  const api = resolveApiBase(manifest, envLike)
  const web = validateWebBase(envLike)
  const binding = bindingFactory({ manifest, api, web })
  assert.ok(binding, '种子实例绑定缺失，拒绝继续隔离前置')
  const transport = transportFactory({ binding, web, api, fetchImpl })
  assert.ok(transport, '种子实例代理绑定缺失，拒绝继续隔离前置')
  const model = await resolveModelUpstream({
    manifest,
    env: envLike,
    fetchImpl,
    startModel,
    probeHealthImpl,
  })
  const direct = await readVersionIdentity(fetchImpl, `${api.base}/api/version`, 'direct manifest API')
  let webProbe
  try {
    webProbe = await browserProbe({
      webBase: web,
      directIdentity: direct.identity,
      fetchImpl: browserFetchImpl,
    })
    assert.ok(webProbe && typeof webProbe === 'object', 'Web 同源探针缺少结果')
    assert.ok(
      webProbe.identity && typeof webProbe.identity === 'object',
      'Web 同源探针缺少版本身份',
    )
    assert.ok(
      webProbe.preflight &&
        typeof webProbe.preflight.assertClean === 'function' &&
        typeof webProbe.preflight.screen === 'function',
      'Web 同源探针缺少全程限制路由',
    )
    assert.equal(webProbe.sameOrigin, true, '浏览器 /api/version 请求未证明同源')
    const requestUrl = new URL(webProbe.requestUrl)
    assert.equal(
      requestUrl.origin,
      web.origin,
      `Web /api/version 请求 origin 不一致：${requestUrl.origin} != ${web.origin}`,
    )
    assert.equal(
      requestUrl.pathname,
      '/api/version',
      `Web /api/version 请求路径不一致：${requestUrl.pathname}`,
    )
    assert.equal(requestUrl.search, '', 'Web /api/version 请求不得带 query')
    assert.equal(requestUrl.hash, '', 'Web /api/version 请求不得带 fragment')
    assert.deepEqual(webProbe.forbiddenRequests ?? [], [], '登录前出现凭据或写请求')
    assertSameVersionIdentity(direct.identity, webProbe.identity, 'Web 同源代理')
    assertWebVersionFileMatches(direct.identity, webProbe.webVersionFile)
    webProbe.preflight.assertClean('构建身份核验')
    transport.setPreflightGuard(webProbe.preflight)
    await transport.install(webProbe.context)
    transport.assertHealthy('初始构建身份校验后的敏感请求')
    const boundVersion = await webProbe.page.evaluate(async () => {
      const response = await fetch('/api/version', { cache: 'no-store', credentials: 'omit' })
      let body = null
      try {
        body = await response.json()
      } catch {
        body = null
      }
      return { status: response.status, url: response.url, body }
    })
    assert.equal(boundVersion.status, 200, '种子绑定代理 /api/version 返回 HTTP 失败')
    assert.ok(
      boundVersion.body && typeof boundVersion.body === 'object',
      '种子绑定代理 /api/version 不是 JSON 对象',
    )
    assert.equal(
      new URL(boundVersion.url).origin,
      web.origin,
      '种子绑定代理 /api/version 未保持 Web 同源入口',
    )
    assertSameVersionIdentity(direct.identity, versionIdentity(boundVersion.body), '种子绑定代理')
    transport.assertHealthy('绑定后版本复核')
    const finalHealth = await probeHealthImpl(fetchImpl, model.healthUrl, '模型上游', { attempts: 1 })
    assertModelIdentity(model, finalHealth)
    transport.assertHealthy('前置完成后的敏感请求')
    webProbe.preflight.assertClean('隔离前置')
    transport.assertHealthy('隔离前置完成')
    return { api, web, model, direct, webProbe, boundVersion, finalHealth, binding, transport }
  } catch (error) {
    if (webProbe?.context?.unroute) {
      await webProbe.context.unroute('**/*', webProbe?.preflight?.handler)
        .catch(() => undefined)
    }
    await webProbe?.browser?.close?.()
    throw error
  }
}

async function loadVerifiedInputs({ manifest, env: envLike, readCredentials, ...deps }) {
  assert.equal(typeof readCredentials, 'function', 'loadVerifiedInputs 缺少凭据读取回调')
  let preflight
  try {
    preflight = await runIsolationPreflight({ manifest, env: envLike, ...deps })
    assert.ok(preflight?.transport, '种子实例代理绑定缺失，拒绝读取凭据')
    preflight.transport.assertHealthy('读取种子凭据')
    preflight.webProbe?.preflight?.assertClean?.('读取种子凭据前预检结算')
    const credentials = await readCredentials()
    return { preflight, credentials }
  } catch (error) {
    await preflight?.webProbe?.browser?.close?.()
    throw error
  }
}

async function login(api, credentials) {
  const passwordField = 'pass' + 'word'
  const result = await api('/api/v1/auth/login', {
    method: 'POST',
    body: { username: credentials.username, [passwordField]: credentials[passwordField] },
  })
  assert.equal(result.status, 200, '隔离账号登录失败')
  const data = dataOf(result.payload)
  assert.ok(data?.accessToken && data?.user?.id, '登录回执缺少会话或 owner')
  return { token: data.accessToken, ownerId: data.user.id, role: data.user.role }
}

async function prepareProcessingModel(
  api,
  adminToken,
  upstream,
  { probeHealthImpl = probeHealth, fetchImpl = fetch } = {},
) {
  const preWriteHealth = await probeHealthImpl(fetchImpl, upstream.healthUrl, '模型上游', {
    attempts: 1,
  })
  assertModelIdentity(upstream, preWriteHealth)
  const modelName = env.PIM_QA_MODEL_NAME?.trim() || 'N02 browser QA loopback'
  const listed = await api('/api/v1/ai/models', { token: adminToken })
  assert.equal(listed.status, 200, '读取隔离模型列表失败')
  const models = dataOf(listed.payload)
  assert.ok(Array.isArray(models), '隔离模型列表格式无效')
  const existing = models.find((model) => model?.name === modelName)
  const profileBody = {
    name: modelName,
    baseUrl: upstream.baseUrl,
    model: 'n02-browser-qa',
    enabled: true,
    capabilities: ['Text', 'Vision'],
    timeoutSeconds: 30,
    maxOutputTokens: 1024,
    apiKey: randomUUID(),
    ...(existing?.revision ? { expectedRevision: existing.revision } : {}),
  }
  const saved = await api(
    existing?.id ? `/api/v1/ai/models/${existing.id}` : '/api/v1/ai/models',
    { method: existing?.id ? 'PUT' : 'POST', token: adminToken, body: profileBody },
  )
  assert.equal(saved.status, 200, '准备隔离模型失败')
  const profile = dataOf(saved.payload)
  assert.ok(profile?.id && profile?.enabled, '隔离模型回执缺少可用配置')
  assert.equal(profile.baseUrl, upstream.baseUrl, '模型保存的 baseUrl 与前置模型地址不一致')
  assert.ok(Array.isArray(profile.capabilities) && profile.capabilities.includes('Text'),
    '隔离模型缺少文本能力')

  const listedAfter = await api('/api/v1/ai/models', { token: adminToken })
  assert.equal(listedAfter.status, 200, '回读隔离模型列表失败')
  const savedRow = dataOf(listedAfter.payload).find((model) =>
    String(model?.id).toLowerCase() === String(profile.id).toLowerCase())
  assert.ok(savedRow, '回读模型列表缺少已保存配置')
  assert.equal(savedRow.baseUrl, upstream.baseUrl, '回读模型 baseUrl 与前置模型地址不一致')

  const settingsRead = await api('/api/v1/ai/model-settings', { token: adminToken })
  assert.equal(settingsRead.status, 200, '读取隔离 AI 设置失败')
  const settings = dataOf(settingsRead.payload)
  assert.ok(settings && typeof settings.revision === 'string', '隔离 AI 设置缺少 revision')
  const settingsSaved = await api('/api/v1/ai/model-settings', {
    method: 'PUT',
    token: adminToken,
    body: {
      expectedRevision: settings.revision,
      enabled: true,
      textModelId: settings.textModelId ?? profile.id,
      visionModelId: settings.visionModelId ?? profile.id,
      transcriptionModelId: settings.transcriptionModelId ?? null,
      noteOrganizationModelId: profile.id,
    },
  })
  assert.equal(settingsSaved.status, 200, '绑定隔离笔记整理默认模型失败')
  const effective = dataOf(settingsSaved.payload)
  assert.equal(effective?.enabled, true, '隔离 AI 服务未启用')
  assert.equal(
    String(effective?.noteOrganizationModelId).toLowerCase(),
    String(profile.id).toLowerCase(),
    '隔离笔记整理默认模型未绑定',
  )
  const settingsAfter = await api('/api/v1/ai/model-settings', { token: adminToken })
  assert.equal(settingsAfter.status, 200, '独立回读隔离 AI 设置失败')
  const settingsReadBack = dataOf(settingsAfter.payload)
  assert.equal(settingsReadBack?.enabled, true, '独立回读隔离 AI 服务未启用')
  assert.equal(
    String(settingsReadBack?.noteOrganizationModelId).toLowerCase(),
    String(profile.id).toLowerCase(),
    '独立回读笔记整理默认模型未绑定',
  )
  assert.equal(
    String(settingsReadBack?.revision),
    String(effective?.revision),
    '独立回读 AI 设置 revision 与 PUT 响应不一致',
  )
  return {
    profile,
    effectiveSettings: effective,
    settingsReadBack,
    source: upstream.source,
    pid: upstream.pid,
    port: upstream.port,
    healthUrl: upstream.healthUrl,
    baseUrl: upstream.baseUrl,
    savedBaseUrl: savedRow.baseUrl,
    preWriteHealth,
    initialHealth: upstream.health,
    readiness: upstream.readiness ?? null,
  }
}

function asrNeedsStart(status) {
  assert.ok(status?.asr && typeof status.asr === 'object', '处理状态缺少 ASR 状态')
  return status.asr.state !== 'NotApplicable' && !status.asr.taskCreated
}

function resolveAsrTargetRefs(routeConfig) {
  assert.ok(routeConfig && typeof routeConfig === 'object', 'ASR 路由配置缺失')
  const declared = routeConfig.defaultRoute
  assert.ok(
    declared === 'local' || ASR_CLOUD_ROUTES.has(declared),
    `ASR 默认执行位置无效：${declared ?? 'missing'}`,
  )
  const noConfig = String(routeConfig.revision ?? '').toLowerCase() === EMPTY_GUID
  if (declared === 'local' && !noConfig) {
    return {
      route: 'local',
      modelId: routeConfig.localModelId ?? null,
      source: 'local',
    }
  }
  const route = declared === 'local'
    ? routeConfig.effectiveCloudRoute ?? routeConfig.globalCloudRoute ?? null
    : declared
  const modelId = routeConfig.cloudModelId
    ?? routeConfig.effectiveCloudModelId
    ?? routeConfig.globalCloudModelId
    ?? null
  return {
    route,
    modelId,
    source: routeConfig.cloudModelId ? 'account' : 'global',
  }
}

function validateAsrTarget({ status, routeConfig, models, manifest }) {
  if (!asrNeedsStart(status)) return { required: false }
  const refs = resolveAsrTargetRefs(routeConfig)
  if (refs.route === 'local') {
    assert.ok(refs.modelId, 'ASR 本机路由缺少本机模型标识')
    return {
      required: true,
      route: 'local',
      cloud: false,
      modelId: refs.modelId,
      source: 'local',
    }
  }
  assert.ok(
    ASR_CLOUD_ROUTES.has(refs.route),
    `ASR 路由配置缺少有效云端目标：${refs.route ?? 'missing'}`,
  )
  const modelId = refs.modelId
  assert.ok(modelId, '所选笔记需要 ASR，但账号和全局默认都没有有效的云端转写目标')
  const model = Array.isArray(models)
    ? models.find((item) => String(item?.id).toLowerCase() === String(modelId).toLowerCase())
    : null
  assert.ok(model, `ASR 有效云端目标 ${modelId} 不在隔离模型列表中`)
  assert.equal(model.enabled, true, `ASR 有效云端目标 ${model.name} 未启用`)
  assert.ok(
    Array.isArray(model.capabilities) && model.capabilities.includes('Transcription'),
    `ASR 有效云端目标 ${model.name} 缺少 Transcription 能力`,
  )
  const isMultimodal = model.asrPresetId === 'mimo-multimodal'
  if (refs.route === 'cloud-multimodal') {
    assert.ok(
      isMultimodal,
      `ASR 多模态路由必须使用 MiMo 多模态模型：${model.name}`,
    )
  } else {
    assert.ok(
      !isMultimodal,
      `ASR 云端转写路由不能使用 MiMo 多模态模型：${model.name}`,
    )
  }
  const normalized = normalizeLoopbackHttpBase(
    model.baseUrl,
    `ASR 有效云端目标 ${model.name} baseUrl`,
    { allowPath: true },
  )
  const allowlist = modelAllowlistEntries(manifest)
  assert.ok(
    allowlist.length > 0,
    '所选笔记需要 ASR，但 manifest 未声明授权隔离白名单；请改用无需新建 ASR 的样本',
  )
  assert.ok(
    allowlist.some((entry) =>
      entry.origin === normalized.origin && entry.path === normalized.path),
    `ASR 有效云端目标 ${normalized.base} 未在 manifest 模型隔离白名单中精确出现`,
  )
  return {
    required: true,
    route: refs.route,
    cloud: true,
    modelId: model.id,
    modelName: model.name,
    asrPresetId: model.asrPresetId ?? null,
    baseUrl: normalized.base,
    source: refs.source,
    allowlisted: true,
  }
}

function assertAsrTargetPresent(routeConfig) {
  const refs = resolveAsrTargetRefs(routeConfig)
  if (refs.route === 'local') return
  assert.ok(
    ASR_CLOUD_ROUTES.has(refs.route),
    `ASR 路由配置缺少有效云端目标：${refs.route ?? 'missing'}`,
  )
  assert.ok(refs.modelId, '所选笔记需要 ASR，但账号和全局默认都没有有效的云端转写目标')
}

async function assertAuthorizedAsrTarget({
  status,
  routeConfig,
  models,
  manifest,
  fetchImpl = fetch,
  probeHealthImpl = probeHealth,
}) {
  const target = validateAsrTarget({ status, routeConfig, models, manifest })
  if (!target.cloud) return target
  const healthUrl = `${new URL(target.baseUrl).origin}/health`
  const health = await probeHealthImpl(
    fetchImpl,
    healthUrl,
    `ASR 目标 ${target.modelName}`,
    { attempts: 3 },
  )
  return { ...target, healthUrl, healthStatus: health.status, health: health.body }
}

function assertUuid(value, label) {
  assert.equal(typeof value, 'string', `${label} 必须是字符串 UUID`)
  assert.match(value, UUID_PATTERN, `${label} 不是合法 UUID`)
}

function createProcessingStartTarget({ manifest, account, noteKey, note, ownerId, status }) {
  assert.ok(note && typeof note === 'object', '种子笔记缺失，无法建立 processing/start 身份')
  assert.equal(note.account, account, '种子笔记账号与所选账号不一致')
  assert.ok(typeof ownerId === 'string' && ownerId.trim(), '登录回执缺少 owner 身份')
  const manifestAccountId = manifest?.accounts?.[account]?.id ?? null
  if (manifestAccountId) {
    assert.equal(
      manifestAccountId.toLowerCase(),
      ownerId.toLowerCase(),
      '登录 owner 与种子账号不一致',
    )
  }
  assertUuid(note.noteId, '种子笔记 noteId')
  assertUuid(note.readBack?.currentVersionId, '种子笔记 currentVersionId')
  const recovery = status?.resumePending === true
    ? 'resumePending'
    : status?.recycleStopped === true
      ? 'recycleStopped'
      : null
  return Object.freeze({
    account,
    noteKey,
    ownerId,
    noteId: note.noteId,
    versionId: note.readBack.currentVersionId,
    noteAccount: note.account,
    manifestAccountId,
    manifestNoteId: note.noteId,
    manifestVersionId: note.readBack.currentVersionId,
    recovery,
  })
}

function parseStrictJsonObject(source, label) {
  let index = 0
  const fail = (message) => {
    throw new Error(`${label}不是合法 JSON：${message}`)
  }
  const skipWhitespace = () => {
    while (index < source.length && ' \t\n\r'.includes(source[index])) index += 1
  }
  const readString = () => {
    if (source[index] !== '"') fail('字符串缺少引号')
    index += 1
    let value = ''
    while (index < source.length) {
      const character = source[index]
      if (character === '"') {
        index += 1
        return value
      }
      if (character === '\\') {
        index += 1
        const escape = source[index]
        if (escape === '"' || escape === '\\' || escape === '/') {
          value += escape
          index += 1
          continue
        }
        if (escape === 'b') { value += '\b'; index += 1; continue }
        if (escape === 'f') { value += '\f'; index += 1; continue }
        if (escape === 'n') { value += '\n'; index += 1; continue }
        if (escape === 'r') { value += '\r'; index += 1; continue }
        if (escape === 't') { value += '\t'; index += 1; continue }
        if (escape === 'u') {
          const hex = source.slice(index + 1, index + 5)
          if (!/^[0-9a-fA-F]{4}$/.test(hex)) fail('Unicode 转义无效')
          value += String.fromCharCode(parseInt(hex, 16))
          index += 5
          continue
        }
        fail('未知转义')
      }
      if (character.charCodeAt(0) < 0x20) fail('字符串包含控制字符')
      value += character
      index += 1
    }
    return fail('字符串未结束')
  }
  const readNumber = () => {
    const match = /^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?/.exec(source.slice(index))
    if (!match) fail('数字格式无效')
    index += match[0].length
    return Number(match[0])
  }
  const readLiteral = (literal, value) => {
    if (!source.startsWith(literal, index)) fail('未知字面量')
    index += literal.length
    return value
  }
  const readValue = () => {
    skipWhitespace()
    const character = source[index]
    if (character === '"') return readString()
    if (character === '{') {
      index += 1
      const object = new Map()
      skipWhitespace()
      if (source[index] === '}') {
        index += 1
        return object
      }
      while (true) {
        skipWhitespace()
        const key = readString()
        if (object.has(key)) fail(`重复字段 ${key}`)
        skipWhitespace()
        if (source[index] !== ':') fail('对象字段缺少冒号')
        index += 1
        object.set(key, readValue())
        skipWhitespace()
        if (source[index] === ',') {
          index += 1
          continue
        }
        if (source[index] === '}') {
          index += 1
          return object
        }
        fail('对象未结束')
      }
    }
    if (character === '[') {
      index += 1
      const array = []
      skipWhitespace()
      if (source[index] === ']') {
        index += 1
        return array
      }
      while (true) {
        array.push(readValue())
        skipWhitespace()
        if (source[index] === ',') {
          index += 1
          continue
        }
        if (source[index] === ']') {
          index += 1
          return array
        }
        fail('数组未结束')
      }
    }
    if (character === 't') return readLiteral('true', true)
    if (character === 'f') return readLiteral('false', false)
    if (character === 'n') return readLiteral('null', null)
    if (character === '-' || (character >= '0' && character <= '9')) return readNumber()
    return fail('未知值')
  }
  const value = readValue()
  skipWhitespace()
  if (index !== source.length) fail('存在多余内容')
  return value
}

function assertProcessingStartRequest(request, target) {
  assert.ok(target && typeof target === 'object', 'processing/start 缺少种子身份目标')
  assert.equal(
    target.recovery,
    null,
    `processing/start 恢复路径 ${target.recovery} 的现有任务目标未验证，拒绝转发`,
  )
  assert.equal(target.noteAccount, target.account, 'processing/start 目标账号与种子笔记不一致')
  assert.equal(
    target.manifestNoteId.toLowerCase(),
    target.noteId.toLowerCase(),
    'processing/start 目标 noteId 与种子笔记不一致',
  )
  assert.equal(
    target.manifestVersionId.toLowerCase(),
    target.versionId.toLowerCase(),
    'processing/start 目标 versionId 与种子版本不一致',
  )
  if (target.manifestAccountId) {
    assert.equal(
      target.manifestAccountId.toLowerCase(),
      target.ownerId.toLowerCase(),
      'processing/start 目标 owner 与种子账号不一致',
    )
  }
  assert.ok(request && typeof request.postDataBuffer === 'function',
    'processing/start 无法读取实际请求体')
  const buffer = request.postDataBuffer()
  assert.ok(buffer && buffer.length > 0, 'processing/start 缺少 JSON 请求体')
  const body = parseStrictJsonObject(buffer.toString('utf8'), 'processing/start 请求体')
  assert.ok(body instanceof Map,
    'processing/start 请求体必须是 JSON 对象')
  const approvedKeys = new Map([
    ['noteid', 'noteId'],
    ['versionid', 'versionId'],
    ['resumepending', 'resumePending'],
  ])
  const forbiddenKeys = new Set(['__proto__', 'constructor', 'prototype'])
  for (const key of body.keys()) {
    assert.ok(
      !forbiddenKeys.has(key.toLowerCase()),
      `processing/start 请求体包含风险字段：${key}`,
    )
    const canonical = approvedKeys.get(key.toLowerCase())
    assert.ok(
      canonical,
      `processing/start 请求体包含未获批准字段：${key}`,
    )
    assert.equal(
      key,
      canonical,
      `processing/start 请求体字段 ${key} 大小写未获批准，必须是 ${canonical}`,
    )
  }
  const resumePending = body.get('resumePending')
  if (resumePending !== undefined) {
    assert.equal(
      typeof resumePending,
      'boolean',
      'processing/start 请求体 resumePending 必须是布尔值',
    )
  }
  if (resumePending === true) {
    throw new Error('processing/start 请求体声明 resumePending，恢复目标未验证，拒绝转发')
  }
  const noteId = body.get('noteId')
  const versionId = body.get('versionId')
  assertUuid(noteId, 'processing/start body.noteId')
  assertUuid(versionId, 'processing/start body.versionId')
  assert.equal(
    noteId.toLowerCase(),
    target.noteId.toLowerCase(),
    'processing/start 实际 noteId 与所选种子笔记不一致',
  )
  assert.equal(
    versionId.toLowerCase(),
    target.versionId.toLowerCase(),
    'processing/start 实际 versionId 与所选种子版本不一致',
  )
  return Buffer.from(JSON.stringify({
    noteId: target.noteId,
    versionId: target.versionId,
  }))
}

function assertBrowserSessionOwner(session, { ownerId, account, manifestAccountId }) {
  assert.ok(session && typeof session === 'object', '浏览器会话缺少用户身份')
  assertUuid(session.id, '浏览器会话用户 id')
  assert.ok(typeof ownerId === 'string' && ownerId.trim(), '预选种子 owner 缺失')
  assert.equal(
    session.id.toLowerCase(),
    ownerId.toLowerCase(),
    `浏览器会话 owner 与预选种子账号 ${account} 不一致`,
  )
  if (manifestAccountId) {
    assert.equal(
      manifestAccountId.toLowerCase(),
      session.id.toLowerCase(),
      `浏览器会话 owner 与 manifest 账号 ${account} 不一致`,
    )
  }
  return session
}

async function readBrowserSessionIdentity(page, webBase) {
  const result = await page.evaluate(async () => {
    const token = localStorage.getItem('pim.accessToken')
    const headers = token ? { authorization: `Bearer ${token}` } : {}
    const response = await fetch('/api/v1/auth/me', { cache: 'no-store', headers })
    let body = null
    try {
      body = await response.json()
    } catch {
      body = null
    }
    return { status: response.status, url: response.url, token, body }
  })
  assert.equal(result.status, 200, `浏览器会话回执 /api/v1/auth/me 返回 HTTP ${result.status}`)
  const url = new URL(result.url)
  assert.equal(url.origin, webBase.origin, '浏览器会话回执未走 Web 同源入口')
  assert.equal(url.pathname, '/api/v1/auth/me', '浏览器会话回执路径不一致')
  assert.ok(typeof result.token === 'string' && result.token, '浏览器登录后缺少 pim.accessToken')
  const user = dataOf(result.body)
  assert.ok(user && typeof user === 'object', '浏览器会话回执缺少用户身份')
  return { token: result.token, user, url: result.url, status: result.status }
}

async function preflightProcessing(
  api,
  token,
  adminToken,
  noteId,
  versionId,
  { manifest, fetchImpl = fetch, probeHealthImpl = probeHealth } = {},
) {
  const result = await api(
    `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`,
    { token },
  )
  assert.equal(result.status, 200, '处理状态前置读取失败')
  const status = dataOf(result.payload)
  assert.ok(status && typeof status === 'object', '处理状态前置读取缺少响应体')
  assert.equal(String(status.noteId).toLowerCase(), noteId.toLowerCase(),
    '处理状态前置 noteId 不一致')
  assert.equal(String(status.versionId).toLowerCase(), versionId.toLowerCase(),
    '处理状态前置 versionId 不一致')
  assert.notEqual(status.resumePending, true,
    '种子样本处于 resumePending 恢复路径；现有任务目标未验证，拒绝发起处理')
  assert.notEqual(status.recycleStopped, true,
    '种子样本处于 recycleStopped 恢复路径；现有任务目标未验证，拒绝发起处理')
  assert.equal(status.manualStartAvailable, true,
    `当前处理状态不可手动发起：state=${status.state} pendingReason=${status.pendingReason ?? ''}`)

  let asrTarget = { required: false }
  if (asrNeedsStart(status)) {
    const configResult = await api('/api/v1/native-notes/asr-routing/config', { token })
    assert.equal(configResult.status, 200, '读取隔离 ASR 路由配置失败')
    const routeConfig = dataOf(configResult.payload)
    let models = []
    if (resolveAsrTargetRefs(routeConfig).route !== 'local') {
      assertAsrTargetPresent(routeConfig)
      const modelsResult = await api('/api/v1/ai/models', { token: adminToken })
      assert.equal(modelsResult.status, 200, '读取隔离模型列表失败')
      models = dataOf(modelsResult.payload)
      assert.ok(Array.isArray(models), '隔离模型列表格式无效')
    }
    asrTarget = await assertAuthorizedAsrTarget({
      status,
      routeConfig,
      models,
      manifest,
      fetchImpl,
      probeHealthImpl,
    })
  }
  return { status, asrTarget }
}

const dataOf = (payload) => payload && typeof payload === 'object' && 'data' in payload
  ? payload.data
  : payload

const requestJson = (request) => {
  try {
    return request.postDataJSON()
  } catch {
    return null
  }
}

async function waitUntil(check, message, timeoutMilliseconds = 30_000) {
  const deadline = Date.now() + timeoutMilliseconds
  let lastError
  while (Date.now() < deadline) {
    try {
      if (await check()) return
    } catch (error) {
      lastError = error
    }
    await sleep(100)
  }
  throw new Error(lastError ? `${message}: ${lastError.message}` : message)
}

function returnPathMatches(rawUrl, { canViewVersions, noteId, versionId }) {
  const url = rawUrl instanceof URL ? rawUrl : new URL(rawUrl)
  if (url.pathname !== '/native-notes') return false
  if (url.searchParams.get('note') !== noteId) return false
  if (url.searchParams.get('noteId') !== null) return false
  if (canViewVersions) {
    if (url.searchParams.get('version') !== versionId) return false
  } else if (url.searchParams.get('version') !== null) {
    return false
  }
  return true
}

function fakeModelUpstream(overrides = {}) {
  return {
    source: 'repo fake-ai-server',
    pid: 4_242,
    port: 55_999,
    baseUrl: 'http://127.0.0.1:55999/v1/',
    healthUrl: 'http://127.0.0.1:55999/health',
    child: { exitCode: null, killed: false },
    ...overrides,
  }
}

function fakeHealth(url) {
  return { url, status: 200, body: { status: 'ok' } }
}

function fakeVersionIdentity(overrides = {}) {
  return {
    version: '26.12.13.1',
    capabilities: ['androidEmbedV1', 'mobileItemResultsV1'],
    latestVersion: '26.12.13.1',
    windowsVersion: null,
    androidVersion: null,
    webVersion: '26.12.13',
    webSha: 'abcdef1234567890',
    webBuiltAt: '2026-12-13T00:00:00Z',
    ...overrides,
  }
}

function fakeJsonResponse(url, body, { status = 200 } = {}) {
  return {
    status,
    ok: status >= 200 && status < 300,
    url,
    headers: new Map([['content-type', 'application/json']]),
    async text() {
      return JSON.stringify(body)
    },
    async json() {
      return body
    },
    async arrayBuffer() {
      return Buffer.from(JSON.stringify(body))
    },
  }
}

function fakeBinaryResponse(url, body, { status = 200, headers = {} } = {}) {
  return {
    status,
    ok: status >= 200 && status < 300,
    url,
    headers: new Map(Object.entries({ 'content-type': 'application/json', ...headers })),
    async text() {
      return JSON.stringify(body)
    },
    async json() {
      return body
    },
    async arrayBuffer() {
      return Buffer.from(JSON.stringify(body))
    },
  }
}

function createFetchSpy(routes = [], { recordHeaders = false } = {}) {
  const calls = []
  const impl = async (url, options = {}) => {
    const method = options.method ?? 'GET'
    const call = { url: String(url), method }
    if (recordHeaders && options.headers) {
      call.headers = Object.fromEntries(
        typeof options.headers.entries === 'function'
          ? options.headers.entries()
          : Object.entries(options.headers),
      )
    }
    if (recordHeaders && options.redirect) call.redirect = options.redirect
    if (options.body !== undefined) {
      call.body = Buffer.isBuffer(options.body)
        ? options.body.toString('utf8')
        : String(options.body)
    }
    calls.push(call)
    for (const route of routes) {
      if (route.match(String(url), method)) return route.respond(String(url), method)
    }
    throw new Error(`unexpected fetch ${method} ${url}`)
  }
  impl.calls = calls
  return impl
}

function fakeBrowserRequest(url, {
  method = 'GET',
  headers = {},
  postData = null,
  allHeadersImpl = null,
} = {}) {
  return {
    url: () => url,
    method: () => method,
    allHeaders: allHeadersImpl ?? (async () => headers),
    postDataBuffer: () => postData,
  }
}

function createDeferred() {
  let resolvePromise
  let rejectPromise
  const promise = new Promise((resolveValue, rejectValue) => {
    resolvePromise = resolveValue
    rejectPromise = rejectValue
  })
  return { promise, resolve: resolvePromise, reject: rejectPromise }
}

function createFakeBrowserContext() {
  const handlers = []
  return {
    handlers,
    async route(pattern, handler) {
      handlers.push({ pattern, handler })
    },
    async invoke(request) {
      assert.equal(handlers.length, 1, '浏览器上下文必须只注册一个全局绑定路由')
      const result = {
        continued: 0,
        fulfilled: null,
        aborted: null,
        continueCalls: 0,
        fulfillCalls: 0,
        abortCalls: 0,
      }
      const route = {
        request: () => request,
        continue: async () => {
          result.continued += 1
          result.continueCalls += 1
        },
        fulfill: async (response) => {
          result.fulfilled = response
          result.fulfillCalls += 1
        },
        abort: async (code) => {
          result.aborted = code
          result.abortCalls += 1
        },
      }
      await handlers[0].handler(route)
      return result
    },
  }
}

function createApiStub(routes = []) {
  const calls = []
  const impl = async (path, options = {}) => {
    const method = options.method ?? 'GET'
    calls.push(`${method} ${path}`)
    for (const route of routes) {
      if (route.match(path, method)) return route.respond(path, method)
    }
    throw new Error(`unexpected api ${method} ${path}`)
  }
  impl.calls = calls
  return impl
}

function createCredentialSpy() {
  const state = { calls: 0 }
  return {
    state,
    read: () => {
      state.calls += 1
      return { yi: {}, jia: {} }
    },
  }
}

function fakeBrowserProbe(overrides = {}) {
  const preflight = {
    state: { phase: 'preflight', allowed: [], blocked: [], failure: null },
    assertClean: () => undefined,
    screen: async () => ({ kind: 'api' }),
    forwardAsset: async () => undefined,
    isWorkPhase: () => preflight.state.phase === 'work',
    beginWorkPhase: () => {
      preflight.state.phase = 'work'
    },
  }
  const context = {
    route: async () => undefined,
    unroute: async () => undefined,
  }
  return {
    browser: { close: async () => undefined },
    context,
    page: {
      evaluate: async () => ({
        status: 200,
        url: 'http://127.0.0.1:4173/api/version',
        body: fakeVersionIdentity(),
      }),
    },
    preflight,
    identity: fakeVersionIdentity(),
    webVersionFile: {
      version: '26.12.13',
      gitSha: 'abcdef1234567890',
      builtAt: '2026-12-13T00:00:00Z',
    },
    requestUrl: 'http://127.0.0.1:4173/api/version',
    sameOrigin: true,
    forbiddenRequests: [],
    consoleErrors: [],
    ...overrides,
  }
}

function createFakePreflightPlaywright({
  webBase,
  violations = [],
  loginRedirect = null,
  initialCookies = [],
  setCookies = {},
} = {}) {
  const handlers = []
  const events = new Map()
  const upstream = []
  const browserVisibleLocations = []
  const routeResults = []
  const browserCookies = new Map(
    initialCookies.map(({ name, value }) => [name, value]),
  )
  let closed = 0
  const emit = (event, payload) => {
    for (const listener of events.get(event) ?? []) listener(payload)
  }
  const cookieHeader = () => [...browserCookies.entries()]
    .map(([name, value]) => `${name}=${value}`)
    .join('; ')
  const applySetCookie = (headers) => {
    const values = []
    for (const [name, value] of Object.entries(headers ?? {})) {
      if (name.toLowerCase() !== 'set-cookie') continue
      if (Array.isArray(value)) values.push(...value)
      else values.push(value)
    }
    for (const raw of values) {
      const first = String(raw).split(';')[0]
      const separator = first.indexOf('=')
      if (separator <= 0) continue
      const name = first.slice(0, separator).trim()
      const value = first.slice(separator + 1).trim()
      browserCookies.set(name, value)
    }
  }
  const responseFor = (url) => {
    const target = new URL(url)
    const setCookie = setCookies[target.pathname]
    if (loginRedirect && target.pathname === '/login') {
      return {
        status: 302,
        headers: {
          location: loginRedirect,
          'content-type': 'text/plain',
          ...(setCookie ? { 'set-cookie': setCookie } : {}),
        },
        body: '',
      }
    }
    if (target.pathname === '/api/version') {
      return {
        status: 200,
        headers: {
          'content-type': 'application/json',
          ...(setCookie ? { 'set-cookie': setCookie } : {}),
        },
        body: JSON.stringify(fakeVersionIdentity()),
      }
    }
    if (target.pathname === '/web-version.json') {
      return {
        status: 200,
        headers: {
          'content-type': 'application/json',
          ...(setCookie ? { 'set-cookie': setCookie } : {}),
        },
        body: JSON.stringify({
          version: '26.12.13',
          gitSha: 'abcdef1234567890',
          builtAt: '2026-12-13T00:00:00Z',
        }),
      }
    }
    return {
      status: 200,
      headers: {
        'content-type': 'application/json',
        ...(setCookie ? { 'set-cookie': setCookie } : {}),
      },
      body: JSON.stringify({ ok: true, path: target.pathname }),
    }
  }
  const recordVisibleLocation = (url, headers) => {
    const locationEntry = Object.entries(headers ?? {})
      .find(([name]) => name.toLowerCase() === 'location')
    if (locationEntry) {
      browserVisibleLocations.push({ url, location: locationEntry[1] })
    }
  }
  const dispatch = async ({ url, method = 'GET', headers = {}, postData = null }) => {
    const request = fakeBrowserRequest(url, { method, headers, postData })
    request.resourceType = () => 'fetch'
    emit('request', request)
    const result = { continued: 0, fetched: 0, fulfilled: null, aborted: null }
    const route = {
      request: () => request,
      continue: async () => {
        result.continued += 1
        const outboundHeaders = { ...headers }
        const cookie = cookieHeader()
        if (cookie) outboundHeaders.cookie = cookie
        upstream.push({ method, url, via: 'continue', headers: outboundHeaders })
        const response = responseFor(url)
        applySetCookie(response.headers)
        if (response.status >= 300 && response.status < 400) {
          recordVisibleLocation(url, response.headers)
        }
      },
      fetch: async (options = {}) => {
        result.fetched += 1
        const outboundHeaders = { ...headers }
        const cookie = cookieHeader()
        if (cookie) outboundHeaders.cookie = cookie
        upstream.push({
          method,
          url,
          via: 'fetch',
          maxRedirects: options.maxRedirects ?? null,
          headers: outboundHeaders,
        })
        const response = responseFor(url)
        applySetCookie(response.headers)
        return {
          status: () => response.status,
          headers: () => ({ ...response.headers }),
          body: async () => Buffer.from(response.body),
          text: async () => response.body,
          json: async () => JSON.parse(response.body || 'null'),
        }
      },
      fulfill: async (response) => {
        result.fulfilled = response
        applySetCookie(response?.headers ?? {})
        recordVisibleLocation(url, response?.headers)
      },
      abort: async (code) => {
        result.aborted = code
      },
    }
    const entry = handlers[handlers.length - 1]
    if (entry) await entry.handler(route)
    else {
      upstream.push({ method, url, unrouted: true })
      const response = responseFor(url)
      if (response.status >= 300 && response.status < 400) {
        recordVisibleLocation(url, response.headers)
      }
    }
    routeResults.push({ url, method, result })
    return result
  }
  const page = {
    on(event, listener) {
      const listeners = events.get(event) ?? []
      listeners.push(listener)
      events.set(event, listeners)
    },
    off(event, listener) {
      const listeners = (events.get(event) ?? []).filter((entry) => entry !== listener)
      events.set(event, listeners)
    },
    async goto(path) {
      const url = new URL(path, webBase.base).href
      await dispatch({ url, method: 'GET', headers: {} })
      for (const violation of violations) await dispatch(violation)
    },
    url() {
      return `${webBase.base}/login`
    },
    async evaluate(callback) {
      const source = String(callback)
      if (source.includes('localStorage')) return null
      if (source.includes('/api/version')) {
        const url = `${webBase.base}/api/version`
        const dispatched = await dispatch({ url, method: 'GET', headers: {} })
        if (dispatched.aborted) {
          throw new Error(`fake 浏览器 /api/version 请求被中止：${JSON.stringify(dispatched)}`)
        }
        return { status: 200, url, body: fakeVersionIdentity() }
      }
      if (source.includes('/web-version.json')) {
        const url = `${webBase.base}/web-version.json`
        const dispatched = await dispatch({ url, method: 'GET', headers: {} })
        if (dispatched.aborted) throw new Error('fake 浏览器 /web-version.json 请求被中止')
        return {
          status: 200,
          url,
          body: {
            version: '26.12.13',
            gitSha: 'abcdef1234567890',
            builtAt: '2026-12-13T00:00:00Z',
          },
        }
      }
      throw new Error('fake browser evaluate 未识别')
    },
  }
  const context = {
    async route(pattern, handler) {
      handlers.push({ pattern, handler })
    },
    async unroute(pattern, handler) {
      const index = handlers.findIndex((entry) =>
        entry.pattern === pattern && entry.handler === handler)
      if (index >= 0) handlers.splice(index, 1)
    },
    async newPage() {
      return page
    },
  }
  const browser = {
    async newContext() {
      return context
    },
    async close() {
      closed += 1
    },
  }
  return {
    playwright: {
      chromium: {
        executablePath: () => '/nonexistent/n02-fake-chromium',
        launch: async () => browser,
      },
    },
    handlers,
    upstream,
    browserVisibleLocations,
    routeResults,
    browserCookies,
    cookieHeader,
    dispatch,
    violationForwards: () => upstream.filter((entry) => {
      const origin = new URL(entry.url).origin
      return (entry.method !== 'GET' && entry.method !== 'HEAD') || origin !== webBase.origin
    }).length,
    page,
    get closed() {
      return closed
    },
  }
}

async function withFakePlaywright(playwright, body) {
  const Module = (await import('node:module')).default
  const originalLoad = Module._load
  Module._load = function load(request, parent, isMain) {
    if (request === 'playwright') return playwright
    return originalLoad.call(this, request, parent, isMain)
  }
  try {
    return await body()
  } finally {
    Module._load = originalLoad
  }
}

async function runSyntheticPreflightSelfTest() {
  const results = []
  const test = async (name, body) => {
    try {
      await body()
      results.push({ name, status: 'PASS' })
      process.stdout.write(`PASS synthetic:${name}\n`)
    } catch (error) {
      results.push({ name, status: 'FAIL', error: error instanceof Error ? error.message : String(error) })
      process.stdout.write(`FAIL synthetic:${name}: ${error instanceof Error ? error.message : error}\n`)
    }
  }
  const baseManifest = {
    seedOnly: true,
    apiBase: 'http://127.0.0.1:6101',
    notes: {
      n1: {
        account: 'yi',
        noteId: '11111111-1111-4111-8111-111111111111',
        readBack: { currentVersionId: '22222222-2222-4222-8222-222222222222' },
      },
    },
    accounts: { yi: { id: '33333333-3333-4333-8333-333333333333' } },
  }
  const baseEnv = { PIM_QA_WEB_BASE: 'http://127.0.0.1:4173' }
  const directVersionRoute = {
    match: (url, method) => method === 'GET' && url === 'http://127.0.0.1:6101/api/version',
    respond: (url) => fakeJsonResponse(url, fakeVersionIdentity()),
  }
  const browserVersionRoute = {
    match: (url, method) => method === 'GET' && url === 'http://127.0.0.1:6101/api/version',
    respond: (url) => fakeBinaryResponse(url, fakeVersionIdentity()),
  }
  const healthyModel = async () => fakeModelUpstream()
  const healthyProbe = async (_fetchImpl, url) => fakeHealth(url)

  await test('retired-version-fields-rejected', () => {
    const identity = fakeVersionIdentity()
    assert.deepEqual(versionIdentity(identity), identity)
    for (const field of ['shellWindowsVersion', 'shellAndroidVersion']) {
      assert.throws(
        () => versionIdentity({ ...identity, [field]: null }),
        /版本响应不得包含已退役字段/,
      )
    }
  })

  await test('seed-only-required', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy()
    await assert.rejects(
      loadVerifiedInputs({
        manifest: { apiBase: baseManifest.apiBase },
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
      }),
      /seed_only/,
    )
    assert.equal(credentials.state.calls, 0)
    assert.equal(fetchSpy.calls.length, 0)
  })

  await test('manifest-api-base-required', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy()
    await assert.rejects(
      loadVerifiedInputs({
        manifest: { seedOnly: true },
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
      }),
      /manifest\.apiBase/,
    )
    assert.equal(credentials.state.calls, 0)
    assert.equal(fetchSpy.calls.length, 0)
  })

  await test('api-override-different-port', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy()
    await assert.rejects(
      loadVerifiedInputs({
        manifest: baseManifest,
        env: { ...baseEnv, PIM_QA_API_BASE: 'http://127.0.0.1:6102' },
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserProbe: async () => {
          throw new Error('browser must not run')
        },
        startModel: async () => {
          throw new Error('model must not start')
        },
        probeHealthImpl: async () => {
          throw new Error('health must not run')
        },
      }),
      /PIM_QA_API_BASE.*origin/,
    )
    assert.equal(credentials.state.calls, 0, '凭据在 API 地址不一致时被读取')
    assert.equal(fetchSpy.calls.length, 0, 'API 地址不一致时仍发生网络请求')
  })

  await test('api-override-different-path', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy()
    await assert.rejects(
      loadVerifiedInputs({
        manifest: baseManifest,
        env: { ...baseEnv, PIM_QA_API_BASE: 'http://127.0.0.1:6101/other' },
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
      }),
      /PIM_QA_API_BASE.*path/,
    )
    assert.equal(credentials.state.calls, 0)
    assert.equal(fetchSpy.calls.length, 0)
  })

  await test('web-proxy-different-origin', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([directVersionRoute])
    await assert.rejects(
      loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserProbe: async () => fakeBrowserProbe({
          requestUrl: 'http://127.0.0.1:4999/api/version',
        }),
        startModel: healthyModel,
        probeHealthImpl: healthyProbe,
      }),
      /请求 origin 不一致/,
    )
    assert.equal(credentials.state.calls, 0, 'Web 代理指向异端口时凭据被读取')
    assert.ok(fetchSpy.calls.every((call) =>
      call.method === 'GET' && new URL(call.url).pathname === '/api/version'))
  })

  await test('web-proxy-identity-mismatch', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([directVersionRoute])
    await assert.rejects(
      loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserProbe: async () => fakeBrowserProbe({
          identity: fakeVersionIdentity({ webSha: 'different-environment' }),
        }),
        startModel: healthyModel,
        probeHealthImpl: healthyProbe,
      }),
      /身份字段 webSha/,
    )
    assert.equal(credentials.state.calls, 0, 'Web 代理身份不一致时凭据被读取')
    assert.ok(fetchSpy.calls.every((call) =>
      call.method === 'GET' && new URL(call.url).pathname === '/api/version'))
  })

  await test('web-version-file-mismatch', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([directVersionRoute])
    await assert.rejects(
      loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserProbe: async () => fakeBrowserProbe({
          webVersionFile: {
            version: 'different-static-build',
            gitSha: 'abcdef1234567890',
            builtAt: '2026-12-13T00:00:00Z',
          },
        }),
        startModel: healthyModel,
        probeHealthImpl: healthyProbe,
      }),
      /web-version\.json version/,
    )
    assert.equal(credentials.state.calls, 0, '静态 Web 构建不一致时凭据被读取')
    assert.ok(fetchSpy.calls.every((call) =>
      call.method === 'GET' && new URL(call.url).pathname === '/api/version'))
  })

  await test('external-model-without-isolation-marker', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy()
    let modelStarts = 0
    await assert.rejects(
      loadVerifiedInputs({
        manifest: baseManifest,
        env: { ...baseEnv, PIM_QA_MODEL_BASE_URL: 'http://127.0.0.1:55999/v1/' },
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserProbe: async () => {
          throw new Error('browser must not run')
        },
        startModel: async () => {
          modelStarts += 1
          return fakeModelUpstream()
        },
        probeHealthImpl: async () => {
          throw new Error('health must not run')
        },
      }),
      /模型隔离白名单/,
    )
    assert.equal(credentials.state.calls, 0, '外部模型缺少隔离 marker 时凭据被读取')
    assert.equal(fetchSpy.calls.length, 0, '外部模型缺少隔离 marker 时仍发生网络请求')
    assert.equal(modelStarts, 0, '外部模型缺少隔离 marker 时仍启动内部模型')
  })

  await test('external-model-marker-mismatch', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy()
    await assert.rejects(
      loadVerifiedInputs({
        manifest: {
          ...baseManifest,
          isolation: { modelBaseUrls: ['http://127.0.0.1:55998/v1/'] },
        },
        env: { ...baseEnv, PIM_QA_MODEL_BASE_URL: 'http://127.0.0.1:55999/v1/' },
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserProbe: async () => {
          throw new Error('browser must not run')
        },
        startModel: async () => {
          throw new Error('external model must not start internal')
        },
        probeHealthImpl: async () => {
          throw new Error('health must not run')
        },
      }),
      /未在 manifest 模型隔离白名单中精确出现/,
    )
    assert.equal(credentials.state.calls, 0)
    assert.equal(fetchSpy.calls.length, 0)
  })

  await test('external-model-marker-exact-and-healthy', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([directVersionRoute])
    const healthCalls = []
    const loaded = await loadVerifiedInputs({
      manifest: {
        ...baseManifest,
        isolation: { modelBaseUrls: ['http://127.0.0.1:55999/v1/'] },
      },
      env: { ...baseEnv, PIM_QA_MODEL_BASE_URL: 'http://127.0.0.1:55999/v1/' },
      readCredentials: credentials.read,
      fetchImpl: fetchSpy,
      browserProbe: async () => fakeBrowserProbe(),
      startModel: async () => {
        throw new Error('external model must not start internal')
      },
      probeHealthImpl: async (_fetchImpl, url) => {
        healthCalls.push(url)
        return fakeHealth(url)
      },
    })
    assert.equal(loaded.preflight.model.source, 'PIM_QA_MODEL_BASE_URL')
    assert.equal(loaded.preflight.model.baseUrl, 'http://127.0.0.1:55999/v1/')
    assert.equal(loaded.preflight.model.pid, null)
    assert.equal(loaded.preflight.model.port, 55_999)
    assert.equal(loaded.preflight.model.healthUrl, 'http://127.0.0.1:55999/health')
    assert.equal(credentials.state.calls, 1, '通过前置后应读取一次凭据')
    assert.ok(healthCalls.length >= 1)
  })

  const invalidTargets = [
    ['api-external-host', 'api', 'http://10.0.0.5:5858', /manifest\.apiBase 必须是 loopback origin/],
    ['api-userinfo', 'api', 'http://user:demo-only@127.0.0.1:5858', /不得包含 userinfo 用户名/],
    ['api-query', 'api', 'http://127.0.0.1:5858?x=1', /不得包含 query/],
    ['web-external-host', 'web', 'http://example.com:4173', /PIM_QA_WEB_BASE 必须是 loopback origin/],
    ['web-path', 'web', 'http://127.0.0.1:4173/sub', /PIM_QA_WEB_BASE 必须是 origin 根/],
    ['web-fragment', 'web', 'http://127.0.0.1:4173/#x', /不得包含 fragment/],
    ['model-external-host', 'model', 'http://10.0.0.5:55999/v1/', /必须是 loopback origin/],
    ['model-userinfo', 'model', 'http://user:demo-only@127.0.0.1:55999/v1/', /不得包含 userinfo 用户名/],
    ['model-query', 'model', 'http://127.0.0.1:55999/v1/?x=1', /不得包含 query/],
    ['model-fragment', 'model', 'http://127.0.0.1:55999/v1/#x', /不得包含 fragment/],
  ]
  for (const [name, target, value, expectedError] of invalidTargets) {
    await test(name, async () => {
      const credentials = createCredentialSpy()
      const fetchSpy = createFetchSpy()
      const manifest = target === 'model'
        ? { ...baseManifest, isolation: { modelBaseUrls: [value] } }
        : target === 'api'
          ? { ...baseManifest, apiBase: value }
          : baseManifest
      const envLike = target === 'model'
        ? { ...baseEnv, PIM_QA_MODEL_BASE_URL: value }
        : target === 'web'
          ? { ...baseEnv, PIM_QA_WEB_BASE: value }
          : baseEnv
      await assert.rejects(
        loadVerifiedInputs({
          manifest,
          env: envLike,
          readCredentials: credentials.read,
          fetchImpl: fetchSpy,
          browserProbe: async () => {
            throw new Error('browser must not run')
          },
          startModel: async () => {
            throw new Error('model must not start')
          },
          probeHealthImpl: async () => {
            throw new Error('health must not run')
          },
        }),
        expectedError,
      )
      assert.equal(credentials.state.calls, 0, '非法地址在凭据读取前未失败')
      assert.equal(fetchSpy.calls.length, 0, '非法地址仍发生网络请求')
    })
  }

  const noteId = baseManifest.notes.n1.noteId
  const versionId = baseManifest.notes.n1.readBack.currentVersionId
  const asrModelId = '44444444-4444-4444-8444-444444444444'
  const asrGlobalModelId = '55555555-5555-4555-8555-555555555555'
  const asrModel = {
    id: asrModelId,
    name: 'account-asr',
    baseUrl: 'http://127.0.0.1:55999/v1/',
    enabled: true,
    capabilities: ['Transcription'],
    asrPresetId: 'mimo-asr',
  }
  const asrGlobalModel = {
    ...asrModel,
    id: asrGlobalModelId,
    name: 'global-multimodal-asr',
    asrPresetId: 'mimo-multimodal',
  }
  const asrManifest = {
    ...baseManifest,
    isolation: { modelBaseUrls: ['http://127.0.0.1:55999/v1/'] },
  }
  const asrStatus = {
    noteId,
    versionId,
    manualStartAvailable: true,
    state: 'PendingProcessing',
    asr: { state: 'PendingProcessing', taskCreated: false },
  }

  await test('important1-seed-binding-absent-blocks-credentials', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([directVersionRoute])
    let modelStarts = 0
    await assert.rejects(
      loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        startModel: async () => {
          modelStarts += 1
          return fakeModelUpstream()
        },
        browserProbe: async () => fakeBrowserProbe(),
        probeHealthImpl: healthyProbe,
        transportFactory: () => null,
      }),
      /种子实例代理绑定缺失/,
    )
    assert.equal(credentials.state.calls, 0, '绑定缺失时仍读取凭据')
    assert.equal(modelStarts, 0, '绑定缺失时仍启动模型')
    assert.equal(fetchSpy.calls.length, 0, '绑定缺失时仍发生网络请求')
  })

  await test('important1-seed-binding-mismatch-blocks-first-api-request', async () => {
    const fetchSpy = createFetchSpy()
    const guarded = createGuardedApi({
      apiBase: baseManifest.apiBase,
      transport: {
        assertBound(label) {
          throw new Error(`种子实例身份已变化，拒绝${label}`)
        },
      },
      fetchImpl: fetchSpy,
    })
    await assert.rejects(
      guarded('/api/v1/auth/login', { method: 'POST', body: { username: 'yi' } }),
      /种子实例身份已变化，拒绝直接 API POST \/api\/v1\/auth\/login/,
    )
    assert.equal(fetchSpy.calls.length, 0, '绑定不匹配时仍发出首个敏感请求')
  })

  await test('important1-guarded-api-honors-transport-failure', async () => {
    const fetchSpy = createFetchSpy()
    const guarded = createGuardedApi({
      apiBase: baseManifest.apiBase,
      transport: {
        assertBound() {
          throw new Error('不应只检查绑定安装标记')
        },
        assertHealthy(label) {
          throw new Error(`种子实例代理已失效，拒绝${label}`)
        },
      },
      fetchImpl: fetchSpy,
    })
    await assert.rejects(
      guarded('/api/v1/auth/login', { method: 'POST', body: { username: 'yi' } }),
      /种子实例代理已失效，拒绝直接 API POST \/api\/v1\/auth\/login/,
    )
    assert.equal(fetchSpy.calls.length, 0, '代理失效时仍发出直接 API 请求')
  })

  await test('important1-browser-transport-forwards-api-to-seed', async () => {
    const api = resolveApiBase(baseManifest, baseEnv)
    const web = validateWebBase(baseEnv)
    const binding = createSeedBinding({ manifest: baseManifest, api, web })
    const fetchSpy = createFetchSpy([
      {
        match: (url, method) =>
          method === 'POST' && url === 'http://127.0.0.1:6101/api/v1/auth/login',
        respond: (url) => fakeBinaryResponse(url, { data: { accessToken: 'token' } }),
      },
    ])
    const transport = createSeedBoundTransport({ binding, web, api, fetchImpl: fetchSpy })
    const context = createFakeBrowserContext()
    await transport.install(context)
    const result = await context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/v1/auth/login',
      {
        method: 'POST',
        headers: {
          'content-type': 'application/json',
          origin: 'http://127.0.0.1:4173',
          cookie: 'leak=must-not-forward',
        },
        postData: Buffer.from('{"username":"yi"}'),
      },
    ))
    assert.equal(result.aborted, null, '绑定有效时浏览器 API 请求被中止')
    assert.equal(result.fulfilled?.status, 200, '浏览器 API 请求未取得转发响应')
    assert.deepEqual(fetchSpy.calls, [
      {
        url: 'http://127.0.0.1:6101/api/v1/auth/login',
        method: 'POST',
        body: '{"username":"yi"}',
      },
    ])
    assert.equal(transport.state.forwarded, 1)
    assert.equal(transport.state.sensitiveRequests, 1)
  })

  await test('important1-browser-transport-aborts-after-seed-identity-change', async () => {
    const manifest = structuredClone(baseManifest)
    const api = resolveApiBase(manifest, baseEnv)
    const web = validateWebBase(baseEnv)
    const binding = createSeedBinding({ manifest, api, web })
    const fetchSpy = createFetchSpy()
    const transport = createSeedBoundTransport({ binding, web, api, fetchImpl: fetchSpy })
    const context = createFakeBrowserContext()
    await transport.install(context)
    manifest.notes.n1.noteId = '99999999-9999-4999-8999-999999999999'
    const result = await context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/v1/auth/login',
      {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        postData: Buffer.from('{"username":"yi"}'),
      },
    ))
    assert.equal(result.aborted, 'blockedbyclient', '种子身份变化后浏览器请求未被中止')
    assert.equal(fetchSpy.calls.length, 0, '种子身份变化后仍转发敏感请求')
    assert.match(
      String(transport.state.failure?.message ?? transport.state.failure),
      /种子实例身份已变化/,
    )
    assert.throws(() => transport.assertHealthy('测试'), /种子实例身份已变化/)
  })

  await test('important1-browser-transport-leaves-non-api-assets-alone', async () => {
    const api = resolveApiBase(baseManifest, baseEnv)
    const web = validateWebBase(baseEnv)
    const binding = createSeedBinding({ manifest: baseManifest, api, web })
    const fetchSpy = createFetchSpy()
    const transport = createSeedBoundTransport({ binding, web, api, fetchImpl: fetchSpy })
    const context = createFakeBrowserContext()
    await transport.install(context)
    const result = await context.invoke(fakeBrowserRequest('http://127.0.0.1:4173/assets/app.js'))
    assert.equal(result.continued, 1)
    assert.equal(result.fulfilled, null)
    assert.equal(fetchSpy.calls.length, 0)
  })

  await test('important2-asr-target-account-configured', () => {
    const target = validateAsrTarget({
      status: asrStatus,
      routeConfig: {
        defaultRoute: 'cloud-asr',
        cloudModelId: asrModelId,
        effectiveCloudModelId: asrModelId,
      },
      models: [asrModel, asrGlobalModel],
      manifest: asrManifest,
    })
    assert.equal(target.required, true)
    assert.equal(target.cloud, true)
    assert.equal(target.source, 'account')
    assert.equal(target.modelId, asrModelId)
    assert.equal(target.baseUrl, 'http://127.0.0.1:55999/v1')
  })

  await test('important2-asr-target-global-default', () => {
    const target = validateAsrTarget({
      status: asrStatus,
      routeConfig: {
        revision: EMPTY_GUID,
        defaultRoute: 'local',
        cloudModelId: null,
        effectiveCloudModelId: asrGlobalModelId,
        effectiveCloudRoute: 'cloud-multimodal',
        globalCloudModelId: asrGlobalModelId,
        globalCloudRoute: 'cloud-multimodal',
      },
      models: [asrModel, asrGlobalModel],
      manifest: asrManifest,
    })
    assert.equal(target.required, true)
    assert.equal(target.cloud, true)
    assert.equal(target.source, 'global')
    assert.equal(target.modelId, asrGlobalModelId)
  })

  await test('important2-asr-target-configured-local', () => {
    const target = validateAsrTarget({
      status: asrStatus,
      routeConfig: {
        revision: 'abababab-abab-4bab-8bab-abababababab',
        defaultRoute: 'local',
        localModelId: 'local-whisper',
        cloudModelId: null,
        effectiveCloudModelId: asrGlobalModelId,
      },
      models: [asrGlobalModel],
      manifest: asrManifest,
    })
    assert.equal(target.required, true)
    assert.equal(target.route, 'local')
    assert.equal(target.cloud, false)
    assert.equal(target.modelId, 'local-whisper')
  })

  await test('important2-asr-target-missing', () => {
    assert.throws(
      () => validateAsrTarget({
        status: asrStatus,
        routeConfig: {
          defaultRoute: 'cloud-asr',
          cloudModelId: null,
          effectiveCloudModelId: null,
          globalCloudModelId: null,
        },
        models: [],
        manifest: asrManifest,
      }),
      /都没有有效的云端转写目标/,
    )
  })

  await test('important2-asr-target-mismatched', () => {
    assert.throws(
      () => validateAsrTarget({
        status: asrStatus,
        routeConfig: {
          defaultRoute: 'cloud-asr',
          cloudModelId: asrModelId,
          effectiveCloudModelId: asrModelId,
        },
        models: [{ ...asrModel, baseUrl: 'http://127.0.0.1:55998/v1/' }],
        manifest: asrManifest,
      }),
      /未在 manifest 模型隔离白名单中精确出现/,
    )
  })

  await test('important2-asr-target-route-preset-mismatch', () => {
    assert.throws(
      () => validateAsrTarget({
        status: asrStatus,
        routeConfig: {
          defaultRoute: 'cloud-asr',
          cloudModelId: asrModelId,
          effectiveCloudModelId: asrModelId,
        },
        models: [{ ...asrModel, asrPresetId: 'mimo-multimodal' }],
        manifest: asrManifest,
      }),
      /云端转写路由不能使用 MiMo 多模态模型/,
    )
    assert.throws(
      () => validateAsrTarget({
        status: asrStatus,
        routeConfig: {
          defaultRoute: 'cloud-multimodal',
          cloudModelId: asrModelId,
          effectiveCloudModelId: asrModelId,
        },
        models: [asrModel],
        manifest: asrManifest,
      }),
      /多模态路由必须使用 MiMo 多模态模型/,
    )
  })

  await test('important2-asr-target-prefers-account-override', () => {
    assert.throws(
      () => validateAsrTarget({
        status: asrStatus,
        routeConfig: {
          defaultRoute: 'cloud-asr',
          cloudModelId: asrModelId,
          effectiveCloudModelId: asrGlobalModelId,
        },
        models: [
          { ...asrModel, baseUrl: 'http://10.0.0.5/v1/' },
          asrGlobalModel,
        ],
        manifest: asrManifest,
      }),
      /ASR 有效云端目标 account-asr baseUrl 必须是 loopback origin/,
    )
  })

  await test('important2-asr-target-not-needed', () => {
    const target = validateAsrTarget({
      status: { ...asrStatus, asr: { state: 'NotApplicable', taskCreated: false } },
      routeConfig: null,
      models: [],
      manifest: asrManifest,
    })
    assert.equal(target.required, false)
  })

  await test('important2-asr-preflight-call-sequence', async () => {
    const processingPath = `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}`
      + `&versionId=${encodeURIComponent(versionId)}`
    const apiStub = createApiStub([
      {
        match: (path, method) => method === 'GET' && path === processingPath,
        respond: () => ({ status: 200, payload: { data: asrStatus } }),
      },
      {
        match: (path, method) => method === 'GET' &&
          path === '/api/v1/native-notes/asr-routing/config',
        respond: () => ({
          status: 200,
          payload: {
            data: {
              defaultRoute: 'cloud-asr',
              cloudModelId: asrModelId,
              effectiveCloudModelId: asrModelId,
            },
          },
        }),
      },
      {
        match: (path, method) => method === 'GET' && path === '/api/v1/ai/models',
        respond: () => ({ status: 200, payload: { data: [asrModel] } }),
      },
    ])
    const result = await preflightProcessing(
      apiStub,
      'primary-token',
      'admin-token',
      noteId,
      versionId,
      {
        manifest: asrManifest,
        probeHealthImpl: async (_fetch, url) => fakeHealth(url),
      },
    )
    assert.equal(result.asrTarget.required, true)
    assert.deepEqual(apiStub.calls, [
      `GET ${processingPath}`,
      'GET /api/v1/native-notes/asr-routing/config',
      'GET /api/v1/ai/models',
    ])
  })

  await test('important2-asr-missing-target-stops-before-models', async () => {
    const processingPath = `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}`
      + `&versionId=${encodeURIComponent(versionId)}`
    const apiStub = createApiStub([
      {
        match: (path, method) => method === 'GET' && path === processingPath,
        respond: () => ({ status: 200, payload: { data: asrStatus } }),
      },
      {
        match: (path, method) => method === 'GET' &&
          path === '/api/v1/native-notes/asr-routing/config',
        respond: () => ({
          status: 200,
          payload: { data: { defaultRoute: 'cloud-asr', effectiveCloudModelId: null } },
        }),
      },
    ])
    await assert.rejects(
      preflightProcessing(apiStub, 'primary-token', 'admin-token', noteId, versionId, {
        manifest: asrManifest,
      }),
      /都没有有效的云端转写目标/,
    )
    assert.deepEqual(apiStub.calls, [
      `GET ${processingPath}`,
      'GET /api/v1/native-notes/asr-routing/config',
    ])
  })

  await test('important3-ordinary-return-without-version', () => {
    assert.equal(returnPathMatches(
      `http://127.0.0.1:4173/native-notes?note=${noteId}`,
      { canViewVersions: false, noteId, versionId },
    ), true)
  })

  await test('important3-ordinary-return-rejects-version', () => {
    assert.equal(returnPathMatches(
      `http://127.0.0.1:4173/native-notes?note=${noteId}&version=${versionId}`,
      { canViewVersions: false, noteId, versionId },
    ), false)
  })

  await test('important3-admin-return-normalizes-fixed-version', () => {
    assert.equal(returnPathMatches(
      `http://127.0.0.1:4173/native-notes?note=${noteId}&version=${versionId}`,
      { canViewVersions: true, noteId, versionId },
    ), true)
    assert.equal(returnPathMatches(
      `http://127.0.0.1:4173/native-notes?noteId=${noteId}&version=${versionId}`,
      { canViewVersions: true, noteId, versionId },
    ), false)
    assert.equal(returnPathMatches(
      `http://127.0.0.1:4173/native-notes?note=${noteId}`,
      { canViewVersions: true, noteId, versionId },
    ), false)
  })

  await test('minor1-invalid-address-error-source', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy()
    let modelStarts = 0
    await assert.rejects(
      loadVerifiedInputs({
        manifest: { ...baseManifest, apiBase: 'http://example.com:5858' },
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        startModel: async () => {
          modelStarts += 1
          throw new Error('model must not start')
        },
      }),
      /manifest\.apiBase 必须是 loopback origin/,
    )
    assert.equal(credentials.state.calls, 0)
    assert.equal(modelStarts, 0)
    assert.equal(fetchSpy.calls.length, 0)
  })

  await test('minor1-web-runtime-error-source', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([directVersionRoute])
    let modelStarts = 0
    let healthCalls = 0
    await assert.rejects(
      loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserProbe: async () => fakeBrowserProbe({
          requestUrl: 'http://127.0.0.1:4999/api/version',
        }),
        startModel: async () => {
          modelStarts += 1
          return fakeModelUpstream()
        },
        probeHealthImpl: async (_fetch, url) => {
          healthCalls += 1
          return fakeHealth(url)
        },
      }),
      /Web \/api\/version 请求 origin 不一致/,
    )
    assert.deepEqual(fetchSpy.calls, [
      { url: 'http://127.0.0.1:6101/api/version', method: 'GET' },
    ])
    assert.equal(modelStarts, 1)
    assert.equal(healthCalls, 1, '运行时身份拒绝前发生了额外健康探针')
    assert.equal(credentials.state.calls, 0)
  })

  await test('minor2-settings-independent-readback', async () => {
    const profileId = '66666666-6666-4666-8666-666666666666'
    const profile = {
      id: profileId,
      revision: '77777777-7777-4777-8777-777777777777',
      name: 'N02 browser QA loopback',
      baseUrl: 'http://127.0.0.1:55999/v1/',
      enabled: true,
      capabilities: ['Text', 'Vision'],
    }
    const calls = []
    let modelLists = 0
    let settingsReads = 0
    const api = async (path, options = {}) => {
      const method = options.method ?? 'GET'
      calls.push(`${method} ${path}`)
      if (path === '/api/v1/ai/models' && method === 'GET') {
        modelLists += 1
        return { status: 200, payload: { data: modelLists === 1 ? [] : [profile] } }
      }
      if (path === '/api/v1/ai/models' && method === 'POST') {
        return { status: 200, payload: { data: profile } }
      }
      if (path === '/api/v1/ai/model-settings' && method === 'GET') {
        settingsReads += 1
        return {
          status: 200,
          payload: {
            data: {
              revision: settingsReads === 1
                ? '88888888-8888-4888-8888-888888888888'
                : '99999999-9999-4999-8999-999999999999',
              enabled: true,
              noteOrganizationModelId: profileId,
            },
          },
        }
      }
      if (path === '/api/v1/ai/model-settings' && method === 'PUT') {
        return {
          status: 200,
          payload: {
            data: {
              revision: '99999999-9999-4999-8999-999999999999',
              enabled: true,
              noteOrganizationModelId: profileId,
            },
          },
        }
      }
      throw new Error(`unexpected api ${method} ${path}`)
    }
    const result = await prepareProcessingModel(api, 'admin-token', fakeModelUpstream(), {
      probeHealthImpl: async (_fetch, url) => fakeHealth(url),
    })
    assert.equal(
      calls.filter((call) => call === 'GET /api/v1/ai/model-settings').length,
      2,
      'PUT 后缺少独立的设置 GET',
    )
    assert.deepEqual(calls.slice(-2), [
      'PUT /api/v1/ai/model-settings',
      'GET /api/v1/ai/model-settings',
    ])
    assert.equal(result.settingsReadBack.noteOrganizationModelId, profileId)
  })

  await test('minor2-spawned-model-readiness-signal', async () => {
    const model = await startLoopbackModel()
    try {
      assert.ok(
        model.readiness.line.includes(`fake-ai-server listening on http://127.0.0.1:${model.port}`),
        '模型就绪信号未绑定实际环回端口',
      )
      assert.equal(model.readiness.pid, model.pid, '模型就绪信号 PID 与子进程不一致')
      assert.equal(model.readiness.port, model.port, '模型就绪信号端口与子进程不一致')
      assertModelIdentity(model, fakeHealth(model.healthUrl))
    } finally {
      if (model.child.exitCode === null && !model.child.killed) {
        model.child.kill('SIGTERM')
        await new Promise((resolveExit) => model.child.once('exit', resolveExit))
      }
    }
  })

  await test('minor2-model-readiness-mismatch', () => {
    assert.throws(
      () => assertModelHeld(fakeModelUpstream({
        readiness: {
          pid: 4_243,
          port: 55_999,
          line: 'fake-ai-server listening on http://127.0.0.1:55999',
        },
      })),
      /模型就绪信号 PID 与子进程不一致/,
    )
    assert.throws(
      () => assertModelHeld(fakeModelUpstream({
        readiness: {
          pid: 4_242,
          port: 55_999,
          line: 'fake-ai-server listening on http://127.0.0.1:55998',
        },
      })),
      /模型就绪信号未绑定当前环回端口/,
    )
  })

  await test('minor3-final-probe-failure-closes-browser', async () => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([directVersionRoute])
    let closed = 0
    let healthCalls = 0
    await assert.rejects(
      loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserProbe: async () => fakeBrowserProbe({
          browser: {
            close: async () => {
              closed += 1
            },
          },
        }),
        startModel: async () => fakeModelUpstream(),
        probeHealthImpl: async (_fetch, url) => {
          healthCalls += 1
          if (healthCalls === 2) throw new Error('final probe failed')
          return fakeHealth(url)
        },
      }),
      /final probe failed/,
    )
    assert.equal(closed, 1, '最后一次模型探针失败后浏览器未关闭')
    assert.equal(credentials.state.calls, 0)
  })

  const webBase = validateWebBase(baseEnv)
  const loginViolation = {
    url: 'http://127.0.0.1:4173/api/v1/auth/login',
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    postData: Buffer.from(JSON.stringify({ username: 'seed-user', credential: 'redacted' })),
  }
  const writeViolation = {
    url: 'http://127.0.0.1:4173/api/v1/ai/model-settings',
    method: 'PUT',
    headers: { 'content-type': 'application/json' },
    postData: Buffer.from('{"enabled":true}'),
  }
  const crossOriginViolation = {
    url: 'http://127.0.0.1:6101/api/version',
    method: 'GET',
    headers: {},
  }
  const createPreflightProbeFetch = ({
    loginStatus = 200,
    loginLocation = null,
    loginSetCookie = null,
  } = {}) => createFetchSpy([
    {
      match: (url) => url === `${webBase.base}/login`,
      respond: (url) => fakeBinaryResponse(url, '<html>login</html>', {
        status: loginStatus,
        headers: {
          'content-type': 'text/html',
          ...(loginLocation ? { location: loginLocation } : {}),
          ...(loginSetCookie ? { 'set-cookie': loginSetCookie } : {}),
        },
      }),
    },
    {
      match: (url) => url === `${webBase.base}/api/version`,
      respond: (url) => fakeBinaryResponse(url, fakeVersionIdentity()),
    },
    {
      match: (url) => url === `${webBase.base}/web-version.json`,
      respond: (url) => fakeBinaryResponse(url, {
        version: '26.12.13',
        gitSha: 'abcdef1234567890',
        builtAt: '2026-12-13T00:00:00Z',
      }),
    },
  ])
  const runPreflightViolation = async (violations) => {
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([directVersionRoute])
    const browserFetch = createPreflightProbeFetch()
    const fake = createFakePreflightPlaywright({ webBase, violations })
    let rejection = null
    try {
      await withFakePlaywright(fake.playwright, () => loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserFetchImpl: browserFetch,
        startModel: healthyModel,
        probeHealthImpl: healthyProbe,
      }))
    } catch (error) {
      rejection = error
    }
    const forwarded = fake.upstream.filter((entry) =>
      entry.method !== 'GET' || new URL(entry.url).origin !== webBase.origin)
    assert.equal(
      forwarded.length,
      0,
      `预检阶段的登录/写入/异源请求被转发 ${forwarded.length} 次：`
        + forwarded.map((entry) => `${entry.method} ${entry.url}`).join(', '),
    )
    assert.equal(credentials.state.calls, 0, '预检阶段违规请求触发种子凭据读取')
    assert.ok(rejection, '预检阶段出现违规请求后仍继续执行')
    assert.match(String(rejection?.message), /预检路由拦截|预检拦截|登录前出现凭据或写请求/)
  }

  await test('important1-preflight-login-blocked-before-forwarding', async () => {
    await runPreflightViolation([loginViolation])
  })

  await test('important1-preflight-write-blocked-before-forwarding', async () => {
    await runPreflightViolation([writeViolation])
  })

  await test('important1-preflight-cross-origin-blocked-before-forwarding', async () => {
    await runPreflightViolation([crossOriginViolation])
  })

  await test('important1-preflight-allowed-read-probes-complete', async () => {
    const fake = createFakePreflightPlaywright({ webBase, violations: [] })
    const browserFetch = createPreflightProbeFetch()
    const probe = await withFakePlaywright(fake.playwright,
      () => probeWebVersionInBrowser({ webBase, fetchImpl: browserFetch }))
    assert.equal(probe.sameOrigin, true)
    assert.deepEqual(probe.identity, fakeVersionIdentity())
    assert.equal(probe.apiRequests.length, 1, '允许的同源只读探针未完成')
    assert.equal(probe.apiRequests[0].method, 'GET')
    assert.equal(probe.apiRequests[0].path, '/api/version')
    const webVersionFetched = fake.upstream.some((entry) =>
      entry.url === 'http://127.0.0.1:4173/web-version.json') ||
      browserFetch.calls.some((call) =>
        call.url === 'http://127.0.0.1:4173/web-version.json')
    assert.ok(
      webVersionFetched,
      '允许的同源 /web-version.json 探针未完成',
    )
  })

  await test('important2-upstream-redirect-not-forwarded', async () => {
    const api = resolveApiBase(baseManifest, baseEnv)
    const binding = createSeedBinding({ manifest: baseManifest, api, web: webBase })
    const fetchSpy = createFetchSpy([{
      match: (url, method) =>
        method === 'GET' && url === 'http://127.0.0.1:6101/api/v1/native-notes',
      respond: (url) => fakeBinaryResponse(url, { error: 'redirect' }, {
        status: 302,
        headers: { location: 'http://127.0.0.1:6101/login' },
      }),
    }])
    const transport = createSeedBoundTransport({ binding, web: webBase, api, fetchImpl: fetchSpy })
    const context = createFakeBrowserContext()
    await transport.install(context)
    const result = await context.invoke(
      fakeBrowserRequest('http://127.0.0.1:4173/api/v1/native-notes'))
    assert.equal(result.fulfilled, null, '上游重定向响应被交给浏览器')
    assert.equal(result.aborted, 'blockedbyclient', '上游重定向未被代理中止')
    const location = result.fulfilled?.headers?.location ?? result.fulfilled?.headers?.Location
    assert.equal(location, undefined, `浏览器仍可见 Location：${location}`)
    assert.equal(fetchSpy.calls.length, 1, '重定向应在代理内拒绝，上游只应收到一次请求')
    assert.equal(transport.state.forwarded, 0)
  })

  await test('important2-browser-request-after-binding-failure-blocked', async () => {
    const manifest = structuredClone(baseManifest)
    const api = resolveApiBase(manifest, baseEnv)
    const binding = createSeedBinding({ manifest, api, web: webBase })
    const fetchSpy = createFetchSpy([{
      match: (url, method) =>
        method === 'POST' && url === 'http://127.0.0.1:6101/api/v1/auth/login',
      respond: (url) => fakeBinaryResponse(url, { data: { accessToken: 'token' } }),
    }])
    const transport = createSeedBoundTransport({ binding, web: webBase, api, fetchImpl: fetchSpy })
    const context = createFakeBrowserContext()
    await transport.install(context)
    const originalNoteId = manifest.notes.n1.noteId
    manifest.notes.n1.noteId = '99999999-9999-4999-8999-999999999999'
    const first = await context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/v1/auth/login',
      {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        postData: Buffer.from('{"username":"yi"}'),
      },
    ))
    assert.equal(first.aborted, 'blockedbyclient', '绑定变化后的首个请求未被中止')
    manifest.notes.n1.noteId = originalNoteId
    const second = await context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/v1/auth/login',
      {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        postData: Buffer.from('{"username":"yi"}'),
      },
    ))
    assert.equal(second.aborted, 'blockedbyclient', '既有绑定失败未阻止后续敏感请求')
    assert.equal(fetchSpy.calls.length, 0, '绑定失败后仍向上游转发请求')
    assert.match(String(transport.state.failure?.message ?? transport.state.failure), /种子/)
  })

  await test('important2-browser-forward-uses-normalized-manifest-base', async () => {
    const manifest = { ...baseManifest, apiBase: 'http://127.0.0.1:6101/pim' }
    const api = resolveApiBase(manifest, baseEnv)
    const binding = createSeedBinding({ manifest, api, web: webBase })
    const fetchSpy = createFetchSpy([{
      match: (url, method) =>
        method === 'GET' && url === 'http://127.0.0.1:6101/pim/api/v1/version?x=1',
      respond: (url) => fakeBinaryResponse(url, { version: '26.12.13.1' }),
    }])
    const transport = createSeedBoundTransport({ binding, web: webBase, api, fetchImpl: fetchSpy })
    const context = createFakeBrowserContext()
    await transport.install(context)
    const result = await context.invoke(
      fakeBrowserRequest('http://127.0.0.1:4173/api/v1/version?x=1'))
    assert.equal(result.aborted, null)
    assert.equal(result.fulfilled?.status, 200)
    assert.deepEqual(fetchSpy.calls, [{
      url: 'http://127.0.0.1:6101/pim/api/v1/version?x=1',
      method: 'GET',
    }])
  })

  const startUrl = 'http://127.0.0.1:4173/api/v1/native-notes/processing/start'
  const startTarget = (overrides = {}) => ({
    account: 'yi',
    noteKey: 'n1',
    ownerId: '33333333-3333-4333-8333-333333333333',
    noteId,
    versionId,
    noteAccount: 'yi',
    manifestAccountId: '33333333-3333-4333-8333-333333333333',
    manifestNoteId: noteId,
    manifestVersionId: versionId,
    recovery: null,
    ...overrides,
  })
  const startFetchRoute = {
    match: (url, method) =>
      method === 'POST' && url === 'http://127.0.0.1:6101/api/v1/native-notes/processing/start',
    respond: (url) => fakeBinaryResponse(url, { data: { noteId, versionId } }),
  }
  const anyStartFetchRoute = {
    match: (url, method) =>
      method === 'POST' &&
      new URL(url).pathname.toLowerCase().endsWith('/processing/start'),
    respond: (url) => fakeBinaryResponse(url, { data: { noteId, versionId } }),
  }
  const sessionToken = 'session-token'
  const sessionOwnerId = '33333333-3333-4333-8333-333333333333'
  const createStartHarness = async (
    target,
    extraRoutes = [],
    { bindSession = true, token = sessionToken } = {},
  ) => {
    const api = resolveApiBase(baseManifest, baseEnv)
    const binding = createSeedBinding({ manifest: baseManifest, api, web: webBase })
    const fetchSpy = createFetchSpy([startFetchRoute, anyStartFetchRoute, ...extraRoutes])
    const transport = createSeedBoundTransport({ binding, web: webBase, api, fetchImpl: fetchSpy })
    const context = createFakeBrowserContext()
    await transport.install(context)
    if (bindSession) transport.bindSession({ token, ownerId: sessionOwnerId })
    transport.expectedStart = () => target
    return { fetchSpy, transport, context }
  }
  const startRequest = (body, { token = sessionToken } = {}) => fakeBrowserRequest(startUrl, {
    method: 'POST',
    headers: {
      'content-type': 'application/json',
      ...(token ? { authorization: `Bearer ${token}` } : {}),
    },
    postData: Buffer.from(JSON.stringify(body)),
  })
  const startRequestRaw = (raw, { token = sessionToken } = {}) => fakeBrowserRequest(startUrl, {
    method: 'POST',
    headers: {
      'content-type': 'application/json',
      ...(token ? { authorization: `Bearer ${token}` } : {}),
    },
    postData: Buffer.from(raw),
  })

  await test('important3-processing-start-body-note-mismatch-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    const result = await harness.context.invoke(startRequest({
      noteId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      versionId,
    }))
    assert.equal(result.aborted, 'blockedbyclient', '异笔记主体未被阻止')
    assert.equal(harness.fetchSpy.calls.length, 0, '异笔记主体仍被转发到上游')
  })

  await test('important3-processing-start-body-version-mismatch-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    const result = await harness.context.invoke(startRequest({
      noteId,
      versionId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
    }))
    assert.equal(result.aborted, 'blockedbyclient', '异版本主体未被阻止')
    assert.equal(harness.fetchSpy.calls.length, 0, '异版本主体仍被转发到上游')
  })

  await test('important3-processing-start-body-malformed-blocked', async () => {
    for (const body of [
      {},
      { noteId: 'not-a-uuid', versionId },
      { noteId, versionId: '' },
    ]) {
      const harness = await createStartHarness(startTarget())
      const result = await harness.context.invoke(startRequest(body))
      assert.equal(result.aborted, 'blockedbyclient',
        `缺失或畸形主体未被阻止：${JSON.stringify(body)}`)
      assert.equal(harness.fetchSpy.calls.length, 0,
        `缺失或畸形主体仍被转发到上游：${JSON.stringify(body)}`)
    }
  })

  await test('important3-processing-start-recovery-unverified-blocked', async () => {
    const harness = await createStartHarness(startTarget({ recovery: 'resumePending' }))
    const result = await harness.context.invoke(startRequest({ noteId, versionId }))
    assert.equal(result.aborted, 'blockedbyclient', '未验证的恢复路径未被阻止')
    assert.equal(harness.fetchSpy.calls.length, 0, '未验证的恢复路径仍被转发到上游')
  })

  await test('important3-processing-start-authorized-sample-forwards', async () => {
    const harness = await createStartHarness(startTarget())
    const result = await harness.context.invoke(startRequest({ noteId, versionId }))
    assert.equal(result.aborted, null)
    assert.equal(result.fulfilled?.status, 200)
    assert.deepEqual(harness.fetchSpy.calls, [{
      url: 'http://127.0.0.1:6101/api/v1/native-notes/processing/start',
      method: 'POST',
      body: JSON.stringify({ noteId, versionId }),
    }])
  })

  await test('important3-resume-pending-preflight-fails-closed', async () => {
    const processingPath = `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}`
      + `&versionId=${encodeURIComponent(versionId)}`
    const apiStub = createApiStub([{
      match: (path, method) => method === 'GET' && path === processingPath,
      respond: () => ({
        status: 200,
        payload: {
          data: {
            noteId,
            versionId,
            manualStartAvailable: true,
            state: 'PendingProcessing',
            resumePending: true,
            asr: { state: 'NotApplicable', taskCreated: false },
          },
        },
      }),
    }])
    await assert.rejects(
      preflightProcessing(apiStub, 'primary-token', 'admin-token', noteId, versionId, {
        manifest: asrManifest,
      }),
      /resumePending|恢复/,
    )
    assert.deepEqual(apiStub.calls, [`GET ${processingPath}`])
  })

  const runHandoffLateViolation = async (lateRequest) => {
    const fake = createFakePreflightPlaywright({ webBase })
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([
      browserVersionRoute,
      {
        match: (url, method) =>
          method === 'POST' && url.endsWith('/api/v1/auth/login'),
        respond: (url) => fakeBinaryResponse(url, { data: { accessToken: 'token' } }),
      },
      {
        match: (url, method) =>
          method === 'PUT' && url.endsWith('/api/v1/ai/model-settings'),
        respond: (url) => fakeBinaryResponse(url, { data: { enabled: true } }),
      },
      {
        match: (url, method) =>
          method === 'GET' && url.endsWith('/api/v1/version'),
        respond: (url) => fakeBinaryResponse(url, { version: '26.12.13.1' }),
      },
    ])
    const guardedProbe = async (args) => {
      const probe = await probeWebVersionInBrowser(args)
      await fake.dispatch(lateRequest)
      return probe
    }
    let rejection = null
    try {
      await withFakePlaywright(fake.playwright, () => loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserFetchImpl: createPreflightProbeFetch(),
        startModel: healthyModel,
        probeHealthImpl: healthyProbe,
        browserProbe: guardedProbe,
      }))
    } catch (error) {
      rejection = error
    }
    assert.ok(rejection, '代理交接期间的迟到请求未被限制路由拦截')
    assert.equal(
      fake.violationForwards(),
      0,
      `代理交接期间的迟到请求被转发 ${fake.violationForwards()} 次`,
    )
    assert.equal(credentials.state.calls, 0, '代理交接期间的迟到请求触发种子凭据读取')
  }

  await test('important1-first-navigation-upstream-redirect-blocked', async () => {
    const fake = createFakePreflightPlaywright({
      webBase,
      loginRedirect: 'http://127.0.0.1:6101/login',
    })
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([directVersionRoute])
    let rejection = null
    try {
      await withFakePlaywright(fake.playwright, () => loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserFetchImpl: createPreflightProbeFetch({
          loginStatus: 302,
          loginLocation: 'http://127.0.0.1:6101/login',
        }),
        startModel: healthyModel,
        probeHealthImpl: healthyProbe,
      }))
    } catch (error) {
      rejection = error
    }
    assert.ok(rejection, '首次导航上游重定向未被预检路由拦截')
    assert.deepEqual(
      fake.browserVisibleLocations,
      [],
      `浏览器收到上游 Location：${JSON.stringify(fake.browserVisibleLocations)}`,
    )
    assert.equal(fake.violationForwards(), 0, '首次导航重定向导致违规请求转发')
    assert.equal(credentials.state.calls, 0, '首次导航重定向触发种子凭据读取')
  })

  await test('important1-handoff-late-login-blocked', async () => {
    await runHandoffLateViolation({
      url: 'http://127.0.0.1:4173/api/v1/auth/login',
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      postData: Buffer.from(JSON.stringify({ username: 'seed-user', credential: 'redacted' })),
    })
  })

  await test('important1-handoff-late-write-blocked', async () => {
    await runHandoffLateViolation({
      url: 'http://127.0.0.1:4173/api/v1/ai/model-settings',
      method: 'PUT',
      headers: { 'content-type': 'application/json' },
      postData: Buffer.from('{"enabled":true}'),
    })
  })

  await test('important1-handoff-late-cross-origin-api-blocked', async () => {
    await runHandoffLateViolation({
      url: 'http://127.0.0.1:6101/api/version',
      method: 'GET',
      headers: {},
    })
  })

  await test('important1-unreadable-headers-fail-closed', async () => {
    const guard = createPreflightRouteGuard({ web: webBase })
    const request = fakeBrowserRequest('http://127.0.0.1:4173/api/version', {
      allHeadersImpl: async () => {
        throw new Error('synthetic header read failure')
      },
    })
    const result = { continued: 0, aborted: null, fulfilled: null }
    const route = {
      request: () => request,
      continue: async () => {
        result.continued += 1
      },
      abort: async (code) => {
        result.aborted = code
      },
      fulfill: async (response) => {
        result.fulfilled = response
      },
      fetch: async () => {
        throw new Error('unreadable headers must not be forwarded')
      },
    }
    await guard.handler(route)
    assert.equal(result.aborted, 'blockedbyclient', '请求头不可读时未 fail closed')
    assert.equal(result.continued, 0, '请求头不可读时仍继续转发')
    assert.equal(result.fulfilled, null, '请求头不可读时仍返回响应')
  })

  await test('important1-preflight-refetch-cookie-isolated', async () => {
    const fake = createFakePreflightPlaywright({
      webBase,
      initialCookies: [{ name: 'browser_seed', value: 'browser-only' }],
      setCookies: { '/login': 'leaked_browser_fetch=1; Path=/' },
    })
    const preflightFetch = createFetchSpy([
      {
        match: (url) => url === `${webBase.base}/login`,
        respond: (url) => fakeBinaryResponse(url, '<html>login</html>', {
          headers: {
            'content-type': 'text/html',
            'set-cookie': 'leaked_transport=1; Path=/',
          },
        }),
      },
      {
        match: (url) => url === `${webBase.base}/api/version`,
        respond: (url) => fakeBinaryResponse(url, fakeVersionIdentity()),
      },
      {
        match: (url) => url === `${webBase.base}/web-version.json`,
        respond: (url) => fakeBinaryResponse(url, {
          version: '26.12.13',
          gitSha: 'abcdef1234567890',
          builtAt: '2026-12-13T00:00:00Z',
        }),
      },
    ], { recordHeaders: true })
    const credentials = createCredentialSpy()
    const loaded = await withFakePlaywright(fake.playwright, () => loadVerifiedInputs({
      manifest: baseManifest,
      env: baseEnv,
      readCredentials: credentials.read,
      fetchImpl: createFetchSpy([directVersionRoute]),
      browserFetchImpl: preflightFetch,
      startModel: healthyModel,
      probeHealthImpl: healthyProbe,
    }))
    assert.ok(
      preflightFetch.calls.length >= 3,
      `预检没有使用独立传输：${JSON.stringify(preflightFetch.calls)}`,
    )
    for (const call of preflightFetch.calls) {
      assert.ok(!hasHeader(call.headers, 'cookie'), `预检复取携带 Cookie：${call.url}`)
      assert.ok(
        !hasHeader(call.headers, 'authorization'),
        `预检复取携带 Authorization：${call.url}`,
      )
    }
    assert.equal(
      fake.cookieHeader(),
      'browser_seed=browser-only',
      '预检响应 Set-Cookie 进入浏览器 Cookie 容器',
    )
    assert.deepEqual(fake.browserVisibleLocations, [], '预检复取向浏览器暴露了 Location')
    assert.equal(credentials.state.calls, 1, '独立预检完成后应读取一次 seed 凭据')
    assert.ok(loaded.preflight.transport, '独立预检完成后缺少已安装的种子代理绑定')
  })

  await test('important1-preflight-transport-error-terminates-route', async () => {
    const fake = createFakePreflightPlaywright({ webBase })
    const preflightFetch = createFetchSpy([{
      match: (url) => url === `${webBase.base}/login`,
      respond: () => {
        throw new Error('synthetic preflight transport failure')
      },
    }])
    const credentials = createCredentialSpy()
    let rejection = null
    try {
      await withFakePlaywright(fake.playwright, () => loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: createFetchSpy([directVersionRoute]),
        browserFetchImpl: preflightFetch,
        startModel: healthyModel,
        probeHealthImpl: healthyProbe,
      }))
    } catch (error) {
      rejection = error
    }
    assert.ok(rejection, '预检上游传输异常未终止前置')
    assert.match(String(rejection), /synthetic preflight transport failure|预检/)
    const loginResult = fake.routeResults.find((entry) => entry.url.endsWith('/login'))
    assert.ok(loginResult, '缺少首次导航 route 记录')
    assert.ok(
      loginResult.result.aborted === 'blockedbyclient' || loginResult.result.fulfilled,
      '预检异常后原 route 未明确 abort/fulfill',
    )
    assert.equal(credentials.state.calls, 0, '预检传输异常后仍读取 seed 凭据')
    assert.equal(preflightFetch.calls.length, 1, '预检传输异常后仍继续后续预检')
  })

  await test('important1-seed-proxy-preflight-header-allowlist', async () => {
    const api = resolveApiBase(baseManifest, baseEnv)
    const binding = createSeedBinding({ manifest: baseManifest, api, web: webBase })
    const guard = createPreflightRouteGuard({
      web: webBase,
      fetchImpl: createFetchSpy(),
    })
    const seedFetch = createFetchSpy([{
      match: (url, method) =>
        method === 'GET' && url === 'http://127.0.0.1:6101/api/version',
      respond: (url) => fakeBinaryResponse(url, fakeVersionIdentity()),
    }], { recordHeaders: true })
    const transport = createSeedBoundTransport({
      binding,
      web: webBase,
      api,
      fetchImpl: seedFetch,
    })
    transport.setPreflightGuard(guard)
    const context = createFakeBrowserContext()
    await transport.install(context)
    const allowed = {
      accept: 'application/json',
      'accept-language': 'zh-CN',
      'cache-control': 'no-store',
      'user-agent': 'n02-preflight-test',
    }
    const result = await context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/version',
      {
        headers: {
          ...allowed,
          'proxy-authorization': 'Basic c2VlZA==',
          'x-n02-unknown': 'must-not-forward',
        },
      },
    ))
    assert.equal(result.fulfilled?.status, 200, '种子代理预检只读探针未完成')
    assert.equal(seedFetch.calls.length, 1, '种子代理预检请求未到达上游')
    const forwarded = seedFetch.calls[0].headers
    for (const name of Object.keys(forwarded)) {
      assert.ok(
        Object.keys(allowed).some((candidate) =>
          candidate.toLowerCase() === name.toLowerCase()),
        `种子代理预检转发了非允许请求头：${name}`,
      )
    }
    assert.equal(
      forwarded['proxy-authorization'],
      undefined,
      '种子代理预检转发了代理凭据',
    )
    assert.equal(
      forwarded['x-n02-unknown'],
      undefined,
      '种子代理预检转发了未知请求头',
    )
    const credentialHeaders = await context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/version',
      {
        headers: {
          ...allowed,
          cookie: 'browser_seed=browser-only',
          authorization: 'Bearer browser-session',
          'proxy-authorization': 'Basic c2VlZA==',
        },
      },
    ))
    assert.equal(
      credentialHeaders.aborted,
      'blockedbyclient',
      '种子代理预检未拒绝 Cookie/Authorization',
    )
    assert.equal(seedFetch.calls.length, 1, '凭据请求被拒绝后仍发送到上游')
  })

  await test('important1-preflight-phase-pinned-during-header-read', async () => {
    const fetchSpy = createFetchSpy([{
      match: (url, method) =>
        method === 'GET' && url === 'http://127.0.0.1:4173/api/version',
      respond: (url) => fakeBinaryResponse(url, fakeVersionIdentity()),
    }], { recordHeaders: true })
    const guard = createPreflightRouteGuard({ web: webBase, fetchImpl: fetchSpy })
    const headersStarted = createDeferred()
    const headers = createDeferred()
    const request = fakeBrowserRequest('http://127.0.0.1:4173/api/version', {
      allHeadersImpl: () => {
        headersStarted.resolve()
        return headers.promise
      },
    })
    const result = {
      aborted: null,
      fulfilled: null,
      continued: 0,
      aborts: 0,
      fulfills: 0,
    }
    const route = {
      request: () => request,
      continue: async () => {
        result.continued += 1
      },
      abort: async (code) => {
        result.aborted = code
        result.aborts += 1
      },
      fulfill: async (response) => {
        result.fulfilled = response
        result.fulfills += 1
      },
    }
    const pending = guard.handler(route)
    await headersStarted.promise
    guard.beginLoginPhase('synthetic phase advance')
    headers.resolve({
      accept: 'application/json',
      authorization: 'Bearer browser-session',
    })
    await pending
    assert.equal(
      result.fulfilled,
      null,
      '预检期请求在阶段推进后被当作登录请求放行',
    )
    assert.equal(result.aborted, 'blockedbyclient', '预检期请求未 fail closed')
    assert.equal(fetchSpy.calls.length, 0, '预检期请求在阶段推进后仍发送到上游')
    assert.equal(
      result.aborts + result.fulfills + result.continued,
      1,
      '原 route 未恰好结束一次',
    )
  })

  await test('important1-preflight-body-timeout-terminates-route', async () => {
    const hangingFetch = createFetchSpy([{
      match: (url) => url === `${webBase.base}/login`,
      respond: () => ({
        status: 200,
        headers: new Map([['content-type', 'text/html']]),
        arrayBuffer: () => new Promise(() => {}),
      }),
    }], { recordHeaders: true })
    const guard = createPreflightRouteGuard({
      web: webBase,
      fetchImpl: hangingFetch,
      timeoutMilliseconds: 40,
    })
    const result = {
      aborted: null,
      fulfilled: null,
      continued: 0,
      aborts: 0,
      fulfills: 0,
    }
    const route = {
      request: () => fakeBrowserRequest(`${webBase.base}/login`, {
        headers: { accept: 'text/html' },
      }),
      continue: async () => {
        result.continued += 1
      },
      abort: async (code) => {
        result.aborted = code
        result.aborts += 1
      },
      fulfill: async (response) => {
        result.fulfilled = response
        result.fulfills += 1
      },
    }
    const credentials = createCredentialSpy()
    const startedAt = Date.now()
    let rejection = null
    const outcome = await Promise.race([
      loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: createFetchSpy([directVersionRoute]),
        browserProbe: async () => {
          await guard.handler(route)
          throw guard.state.failure ?? new Error('预检正文读取未失败')
        },
        startModel: healthyModel,
        probeHealthImpl: healthyProbe,
      }).then(
        () => 'resolved',
        (error) => {
          rejection = error
          return 'rejected'
        },
      ),
      sleep(1_000).then(() => 'test-timeout'),
    ])
    assert.equal(outcome, 'rejected', '预检正文读取无超时，route 未在期限内结束')
    assert.ok(rejection, '预检正文超时未终止前置')
    assert.ok(
      Date.now() - startedAt < 1_000,
      '预检正文超时未在期限内触发',
    )
    assert.equal(result.aborted, 'blockedbyclient', '预检正文超时后原 route 未 abort')
    assert.equal(result.fulfilled, null, '预检正文超时后原 route 仍返回响应')
    assert.equal(
      result.aborts + result.fulfills + result.continued,
      1,
      '原 route 未恰好结束一次',
    )
    assert.equal(credentials.state.calls, 0, '预检正文超时后仍读取 seed 凭据')
    assert.equal(hangingFetch.calls.length, 1, '预检正文超时后仍继续后续预检')
    assert.equal(guard.state.phase, 'preflight', '预检正文超时后进入登录或工作阶段')
  })

  await test('important1-seed-proxy-reject-settles-route-once', async () => {
    const api = resolveApiBase(baseManifest, baseEnv)
    const binding = createSeedBinding({ manifest: baseManifest, api, web: webBase })
    const seedFetch = createFetchSpy([{
      match: (url, method) =>
        method === 'GET' && url === 'http://127.0.0.1:6101/api/version',
      respond: (url) => fakeBinaryResponse(url, fakeVersionIdentity()),
    }], { recordHeaders: true })
    const guard = createPreflightRouteGuard({
      web: webBase,
      fetchImpl: createFetchSpy(),
    })
    const transport = createSeedBoundTransport({
      binding,
      web: webBase,
      api,
      fetchImpl: seedFetch,
    })
    transport.setPreflightGuard(guard)
    const context = createFakeBrowserContext()
    await transport.install(context)
    const headersStarted = createDeferred()
    const headers = createDeferred()
    const pending = context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/version',
      {
        allHeadersImpl: () => {
          headersStarted.resolve()
          return headers.promise
        },
      },
    ))
    await headersStarted.promise
    guard.beginLoginPhase('synthetic phase advance')
    headers.resolve({
      accept: 'application/json',
      authorization: 'Bearer browser-session',
    })
    const result = await pending
    assert.equal(result.aborted, 'blockedbyclient', '预检凭据请求未被拒绝')
    assert.equal(seedFetch.calls.length, 0, '预检凭据请求仍发送到上游')
    assert.equal(result.abortCalls, 1, '守卫拒绝后原 route 被重复 abort')
    assert.equal(
      result.abortCalls + result.fulfillCalls + result.continueCalls,
      1,
      '种子代理请求未恰好收尾一次',
    )
  })

  await test('important1-asset-header-enumeration-error-settles-route', async () => {
    const api = resolveApiBase(baseManifest, baseEnv)
    const binding = createSeedBinding({ manifest: baseManifest, api, web: webBase })
    const assetFetch = createFetchSpy([{
      match: (url) => url === `${webBase.base}/assets/app.js`,
      respond: () => ({
        status: 200,
        headers: {
          has: () => false,
          entries: () => {
            throw new Error('synthetic response header enumeration failure')
          },
        },
        arrayBuffer: async () => Buffer.from('asset-body'),
      }),
    }])
    const guard = createPreflightRouteGuard({ web: webBase, fetchImpl: assetFetch })
    const transport = createSeedBoundTransport({
      binding,
      web: webBase,
      api,
      fetchImpl: createFetchSpy(),
    })
    transport.setPreflightGuard(guard)
    const context = createFakeBrowserContext()
    await transport.install(context)
    const result = await context.invoke(fakeBrowserRequest(
      `${webBase.base}/assets/app.js`,
      { headers: { accept: '*/*' } },
    ))
    assert.equal(assetFetch.calls.length, 1, '资产请求未到达独立复取上游')
    assert.equal(
      result.aborted,
      'blockedbyclient',
      '响应头枚举异常未收尾原 route',
    )
    assert.equal(result.fulfilled, null, '响应头枚举异常仍返回响应')
    assert.equal(
      result.abortCalls + result.fulfillCalls + result.continueCalls,
      1,
      '资产请求未恰好收尾一次',
    )
    assert.ok(
      transport.state.failure || guard.state.failure,
      '响应头枚举异常未登记失败',
    )
  })

  await test('important1-pending-preflight-blocks-credential-read', async () => {
    const assetFetch = createFetchSpy([{
      match: (url) => url === `${webBase.base}/api/version`,
      respond: (url) => fakeBinaryResponse(url, fakeVersionIdentity()),
    }], { recordHeaders: true })
    const guard = createPreflightRouteGuard({ web: webBase, fetchImpl: assetFetch })
    const headersStarted = createDeferred()
    const headers = createDeferred()
    let settlements = 0
    const request = fakeBrowserRequest(`${webBase.base}/api/version`, {
      allHeadersImpl: () => {
        headersStarted.resolve()
        return headers.promise
      },
    })
    const route = {
      request: () => request,
      continue: async () => {
        settlements += 1
      },
      abort: async () => {
        settlements += 1
      },
      fulfill: async () => {
        settlements += 1
      },
    }
    const pending = guard.handler(route)
    await headersStarted.promise
    const credentials = createCredentialSpy()
    let rejection = null
    try {
      await loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: createFetchSpy([directVersionRoute]),
        browserProbe: async () => fakeBrowserProbe({ preflight: guard }),
        startModel: healthyModel,
        probeHealthImpl: healthyProbe,
      })
    } catch (error) {
      rejection = error
    } finally {
      headers.resolve({ accept: 'application/json' })
      await pending.catch(() => undefined)
    }
    assert.ok(rejection, '仍有未结算预检请求时仍继续前置')
    assert.match(String(rejection), /未结算|pending|预检/)
    assert.equal(credentials.state.calls, 0, '预检未结算时读取 seed 凭据')
    assert.equal(settlements, 1, '并发预检请求未恰好收尾一次')
  })

  await test('important1c-delayed-route-settlement-blocks-credential-read', async () => {
    const assetFetch = createFetchSpy([{
      match: (url) => url === `${webBase.base}/api/version`,
      respond: (url) => fakeBinaryResponse(url, fakeVersionIdentity()),
    }], { recordHeaders: true })
    const guard = createPreflightRouteGuard({ web: webBase, fetchImpl: assetFetch })
    const fulfillStarted = createDeferred()
    const fulfillGate = createDeferred()
    const result = { aborts: 0, fulfills: 0, continued: 0 }
    const route = {
      request: () => fakeBrowserRequest(`${webBase.base}/api/version`, {
        headers: { accept: 'application/json' },
      }),
      continue: async () => {
        result.continued += 1
      },
      abort: async () => {
        result.aborts += 1
      },
      fulfill: async () => {
        result.fulfills += 1
        fulfillStarted.resolve()
        await fulfillGate.promise
      },
    }
    const pending = guard.handler(route)
    await fulfillStarted.promise
    const pendingDuringSettlement = guard.state.pending
    const credentials = createCredentialSpy()
    let rejection = null
    try {
      await loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: createFetchSpy([directVersionRoute]),
        browserProbe: async () => fakeBrowserProbe({ preflight: guard }),
        startModel: healthyModel,
        probeHealthImpl: healthyProbe,
      })
    } catch (error) {
      rejection = error
    } finally {
      fulfillGate.resolve()
      await pending.catch(() => undefined)
    }
    assert.equal(
      pendingDuringSettlement,
      1,
      '路由收尾未完成时预检请求已从待结算集合移除',
    )
    assert.ok(rejection, '路由收尾延迟期间仍继续前置并读取凭据')
    assert.match(String(rejection), /未结算|pending|预检/)
    assert.equal(credentials.state.calls, 0, '路由收尾延迟期间读取 seed 凭据')
    assert.equal(assetFetch.calls.length, 1, '预检探针上游调用次数不符合预期')
    assert.equal(guard.state.pending, 0, '路由收尾完成后待结算状态未解除')
    assert.equal(
      result.aborts + result.fulfills + result.continued,
      1,
      '延迟收尾的原 route 未恰好结束一次',
    )
  })

  await test('important3-login-phase-preserves-auth-headers', async () => {
    const api = resolveApiBase(baseManifest, baseEnv)
    const binding = createSeedBinding({ manifest: baseManifest, api, web: webBase })
    const seedFetch = createFetchSpy([
      {
        match: (url, method) =>
          method === 'POST' && url === 'http://127.0.0.1:6101/api/v1/auth/login',
        respond: (url) => fakeBinaryResponse(url, {
          data: { accessToken: 'login-token' },
        }),
      },
      {
        match: (url, method) =>
          method === 'GET' && url === 'http://127.0.0.1:6101/api/v1/auth/me',
        respond: (url) => fakeBinaryResponse(url, {
          data: { id: sessionOwnerId, username: 'yi' },
        }),
      },
    ], { recordHeaders: true })
    const guard = createPreflightRouteGuard({
      web: webBase,
      fetchImpl: createFetchSpy(),
    })
    const transport = createSeedBoundTransport({
      binding,
      web: webBase,
      api,
      fetchImpl: seedFetch,
    })
    transport.setPreflightGuard(guard)
    const context = createFakeBrowserContext()
    await transport.install(context)
    guard.beginLoginPhase('synthetic login phase')
    const login = await context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/v1/auth/login',
      {
        method: 'POST',
        headers: {
          accept: 'application/json',
          'content-type': 'application/json',
        },
        postData: Buffer.from(JSON.stringify({ username: 'yi', password: 'x' })),
      },
    ))
    assert.equal(login.fulfilled?.status, 200, '登录阶段登录请求未完成')
    const loginCall = seedFetch.calls.find((call) => call.method === 'POST')
    assert.equal(
      loginCall?.headers?.['content-type'],
      'application/json',
      '登录阶段丢失 Content-Type',
    )
    const me = await context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/v1/auth/me',
      {
        headers: {
          accept: 'application/json',
          authorization: 'Bearer login-token',
        },
      },
    ))
    assert.equal(me.fulfilled?.status, 200, '登录阶段会话回执未完成')
    const meCall = seedFetch.calls.find((call) => call.method === 'GET')
    assert.equal(
      meCall?.headers?.authorization,
      'Bearer login-token',
      '登录阶段丢失 Authorization',
    )
    assert.equal(seedFetch.calls.length, 2, '登录与会话回执请求数不一致')
  })

  await test('important2-concurrent-request-stops-after-first-failure', async () => {
    const harness = await createStartHarness(startTarget(), [{
      match: (url, method) =>
        method === 'GET' && url === 'http://127.0.0.1:6101/api/v1/native-notes',
      respond: (url) => fakeBinaryResponse(url, { data: [] }),
    }])
    const headersStarted = createDeferred()
    const headers = createDeferred()
    const pending = harness.context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/v1/native-notes',
      {
        allHeadersImpl: () => {
          headersStarted.resolve()
          return headers.promise
        },
      },
    ))
    await headersStarted.promise
    const failing = await harness.context.invoke(startRequest({
      noteId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      versionId,
    }))
    assert.equal(failing.aborted, 'blockedbyclient', '首次失败请求未被中止')
    headers.resolve({ accept: 'application/json' })
    const raced = await pending
    assert.equal(raced.aborted, 'blockedbyclient', '并发请求在首次失败后仍继续发送')
    assert.equal(harness.fetchSpy.calls.length, 0, '并发请求在首次失败后仍发送到上游')
  })

  await test('important2-final-check-no-async-gap', async () => {
    const order = []
    let failure = null
    const request = fakeBrowserRequest(
      'http://127.0.0.1:4173/api/v1/native-notes',
      { method: 'GET', headers: { accept: 'application/json' } },
    )
    const target = new URL('http://127.0.0.1:6101/api/v1/native-notes')
    await forwardBrowserApiRequest({
      request,
      target,
      fetchImpl: async (url) => {
        order.push(failure ? 'fetch-after-failure' : 'fetch-before-failure')
        return fakeBinaryResponse(url, { data: [] })
      },
      beforeFetch: () => {
        order.push('final-check')
        queueMicrotask(() => {
          failure = new Error('first failure')
          order.push('failure-recorded')
        })
      },
    })
    assert.deepEqual(
      order.slice(0, 2),
      ['final-check', 'fetch-before-failure'],
      `最终检查与上游发送之间存在异步边界：${order.join(' -> ')}`,
    )
    await Promise.resolve()
    assert.ok(failure, '并发失败微任务未执行')
    let laterFetches = 0
    await assert.rejects(
      forwardBrowserApiRequest({
        request,
        target,
        fetchImpl: async (url) => {
          laterFetches += 1
          return fakeBinaryResponse(url, { data: [] })
        },
        beforeFetch: () => {
          if (failure) throw failure
        },
      }),
      /first failure/,
    )
    assert.equal(laterFetches, 0, '失败到达后尚未开始的请求仍发送到上游')
  })

  const createGetHarness = async (responseOptions) => {
    const api = resolveApiBase(baseManifest, baseEnv)
    const binding = createSeedBinding({ manifest: baseManifest, api, web: webBase })
    const fetchSpy = createFetchSpy([{
      match: (url, method) =>
        method === 'GET' && url === 'http://127.0.0.1:6101/api/v1/native-notes',
      respond: (url) => fakeBinaryResponse(url, { data: [] }, responseOptions),
    }])
    const transport = createSeedBoundTransport({ binding, web: webBase, api, fetchImpl: fetchSpy })
    const context = createFakeBrowserContext()
    await transport.install(context)
    return { fetchSpy, context }
  }

  await test('important2-any-3xx-without-location-blocked', async () => {
    for (const status of [300, 304, 305, 306, 399]) {
      const harness = await createGetHarness({ status })
      const result = await harness.context.invoke(
        fakeBrowserRequest('http://127.0.0.1:4173/api/v1/native-notes'),
      )
      assert.equal(result.aborted, 'blockedbyclient', `HTTP ${status} 未被代理拒绝`)
      assert.equal(harness.fetchSpy.calls.length, 1, `HTTP ${status} 上游请求数不一致`)
    }
  })

  await test('important2-location-on-non-redirect-status-blocked', async () => {
    const harness = await createGetHarness({
      status: 201,
      headers: { location: 'http://127.0.0.1:6101/next' },
    })
    const result = await harness.context.invoke(
      fakeBrowserRequest('http://127.0.0.1:4173/api/v1/native-notes'),
    )
    assert.equal(result.aborted, 'blockedbyclient', '带非空 Location 的 201 未被代理拒绝')
    assert.equal(result.fulfilled, null, '带非空 Location 的 201 仍被交给浏览器')
  })

  await test('important2-empty-location-header-blocked', async () => {
    const harness = await createGetHarness({ status: 200, headers: { location: '' } })
    const result = await harness.context.invoke(
      fakeBrowserRequest('http://127.0.0.1:4173/api/v1/native-notes'),
    )
    assert.equal(result.aborted, 'blockedbyclient', '存在空 Location 响应头时未被拒绝')
    assert.equal(result.fulfilled, null, '存在空 Location 响应头时仍被交给浏览器')
  })

  await test('important3-processing-start-route-case-variant-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    const result = await harness.context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/API/V1/NATIVE-NOTES/PROCESSING/START',
      {
        method: 'POST',
        headers: {
          'content-type': 'application/json',
          authorization: `Bearer ${sessionToken}`,
        },
        postData: Buffer.from(JSON.stringify({ noteId, versionId })),
      },
    ))
    assert.equal(result.aborted, 'blockedbyclient', '大小写变体发起路由未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '大小写变体发起路由仍被转发')
  })

  await test('important3-processing-start-route-mcp-shape-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    const result = await harness.context.invoke(fakeBrowserRequest(
      `http://127.0.0.1:4173/api/v1/native-notes/mcp/notes/${noteId}/processing/start`,
      {
        method: 'POST',
        headers: {
          'content-type': 'application/json',
          authorization: `Bearer ${sessionToken}`,
        },
        postData: Buffer.from(JSON.stringify({ requestId: noteId, versionId })),
      },
    ))
    assert.equal(result.aborted, 'blockedbyclient', '未获批准的 MCP 发起路由未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '未获批准的 MCP 发起路由仍被转发')
  })

  await test('important3-processing-start-route-trailing-slash-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    const result = await harness.context.invoke(fakeBrowserRequest(
      `${startUrl}/`,
      {
        method: 'POST',
        headers: {
          'content-type': 'application/json',
          authorization: `Bearer ${sessionToken}`,
        },
        postData: Buffer.from(JSON.stringify({ noteId, versionId })),
      },
    ))
    assert.equal(result.aborted, 'blockedbyclient', '尾斜杠发起路由未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '尾斜杠发起路由仍被转发')
  })

  await test('important3-processing-start-json-case-variant-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    const result = await harness.context.invoke(startRequestRaw(JSON.stringify({
      noteId,
      NoteId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      versionId,
    })))
    assert.equal(result.aborted, 'blockedbyclient', '同一主体的大小写变体未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '同一主体的大小写变体仍被转发')
  })

  await test('important3-processing-start-json-duplicate-identity-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    const result = await harness.context.invoke(startRequestRaw(
      `{"noteId":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",`
        + `"noteId":"${noteId}","versionId":"${versionId}"}`,
    ))
    assert.equal(result.aborted, 'blockedbyclient', '重复主体字段未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '重复主体字段仍被转发')
  })

  await test('important3-processing-start-json-unapproved-identity-key-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    const result = await harness.context.invoke(startRequestRaw(JSON.stringify({
      noteId,
      versionId,
      NOTEID: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
    })))
    assert.equal(result.aborted, 'blockedbyclient', '未获批准的身份字段变体未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '未获批准的身份字段变体仍被转发')
  })

  await test('important3-processing-start-json-canonicalized-before-forward', async () => {
    const harness = await createStartHarness(startTarget())
    const raw = `{\n  "versionId": "${versionId}",\n  "noteId": "${noteId}"\n}`
    const result = await harness.context.invoke(startRequestRaw(raw))
    assert.equal(result.aborted, null, '标准主体被误拒绝')
    assert.deepEqual(harness.fetchSpy.calls, [{
      url: 'http://127.0.0.1:6101/api/v1/native-notes/processing/start',
      method: 'POST',
      body: JSON.stringify({ noteId, versionId }),
    }], '转发主体不是规范化后的唯一身份')
  })

  await test('important3-processing-start-session-token-mismatch-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    harness.transport.expectedSessionToken = 'session-token'
    const result = await harness.context.invoke(fakeBrowserRequest(startUrl, {
      method: 'POST',
      headers: {
        'content-type': 'application/json',
        authorization: 'Bearer other-token',
      },
      postData: Buffer.from(JSON.stringify({ noteId, versionId })),
    }))
    assert.equal(result.aborted, 'blockedbyclient', '浏览器会话令牌不一致的发起未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '浏览器会话令牌不一致的发起仍被转发')
  })

  await test('important3-processing-start-session-token-match-forwards', async () => {
    const harness = await createStartHarness(startTarget())
    harness.transport.expectedSessionToken = 'session-token'
    const result = await harness.context.invoke(fakeBrowserRequest(startUrl, {
      method: 'POST',
      headers: {
        'content-type': 'application/json',
        authorization: 'Bearer session-token',
      },
      postData: Buffer.from(JSON.stringify({ noteId, versionId })),
    }))
    assert.equal(result.aborted, null, '匹配的浏览器会话令牌被误拒绝')
    assert.equal(result.fulfilled?.status, 200)
    assert.equal(harness.fetchSpy.calls.length, 1)
  })

  await test('important3-browser-session-owner-difference-blocked', () => {
    const expected = {
      ownerId: '33333333-3333-4333-8333-333333333333',
      account: 'yi',
      manifestAccountId: '33333333-3333-4333-8333-333333333333',
    }
    assert.throws(
      () => assertBrowserSessionOwner({
        id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
        role: 'user',
      }, expected),
      /浏览器会话/,
      '浏览器会话 owner 与预选种子账号不一致时未拒绝',
    )
    assert.doesNotThrow(() => assertBrowserSessionOwner({
      id: '33333333-3333-4333-8333-333333333333',
      role: 'user',
    }, expected), '匹配的浏览器会话 owner 被误拒绝')
  })

  await test('important3-unbound-session-sensitive-write-blocked', async () => {
    const harness = await createStartHarness(startTarget(), [], { bindSession: false })
    const result = await harness.context.invoke(fakeBrowserRequest(
      'http://127.0.0.1:4173/api/v1/ai/model-settings',
      {
        method: 'PUT',
        headers: {
          'content-type': 'application/json',
          authorization: `Bearer ${sessionToken}`,
        },
        postData: Buffer.from('{"enabled":true}'),
      },
    ))
    assert.equal(result.aborted, 'blockedbyclient', '未绑定会话的敏感写入未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '未绑定会话的敏感写入仍发送到上游')
  })

  await test('important3-unbound-session-processing-start-blocked', async () => {
    const harness = await createStartHarness(startTarget(), [], { bindSession: false })
    const result = await harness.context.invoke(startRequest({ noteId, versionId }))
    assert.equal(result.aborted, 'blockedbyclient', '未绑定会话的 processing/start 未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '未绑定会话的 processing/start 仍发送到上游')
  })

  await test('important3-encoded-api-prefix-blocked-before-asset-continue', async () => {
    const harness = await createStartHarness(startTarget())
    const url = 'http://127.0.0.1:4173/%61pi/v1/native-notes/processing/start'
    const result = await harness.context.invoke(fakeBrowserRequest(url, {
      method: 'POST',
      headers: {
        'content-type': 'application/json',
        authorization: `Bearer ${sessionToken}`,
      },
      postData: Buffer.from(JSON.stringify({ noteId, versionId })),
    }))
    assert.equal(result.continued, 0, '编码 API 前缀被当作资产 continue')
    assert.equal(result.aborted, 'blockedbyclient', '编码 API 前缀未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '编码 API 前缀仍发送到上游')
  })

  await test('important3-encoded-backslash-api-path-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    const url = 'http://127.0.0.1:4173/api%5Cv1%5Cnative-notes%5Cprocessing%5Cstart'
    const result = await harness.context.invoke(fakeBrowserRequest(url, {
      method: 'POST',
      headers: {
        'content-type': 'application/json',
        authorization: `Bearer ${sessionToken}`,
      },
      postData: Buffer.from(JSON.stringify({ noteId, versionId })),
    }))
    assert.equal(result.continued, 0, '编码反斜杠 API 路径被当作资产 continue')
    assert.equal(result.aborted, 'blockedbyclient', '编码反斜杠 API 路径未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '编码反斜杠 API 路径仍发送到上游')
  })

  await test('important3-processing-start-json-proto-key-blocked', async () => {
    const harness = await createStartHarness(startTarget())
    const raw = `{"noteId":"${noteId}","versionId":"${versionId}",`
      + '"__proto__":{"polluted":true}}'
    const result = await harness.context.invoke(startRequestRaw(raw))
    assert.equal(result.aborted, 'blockedbyclient', '原型键 __proto__ 未被拒绝')
    assert.equal(harness.fetchSpy.calls.length, 0, '原型键 __proto__ 仍发送到上游')
  })

  await test('important1-final-health-probe-late-write-blocked', async () => {
    const fake = createFakePreflightPlaywright({ webBase })
    const credentials = createCredentialSpy()
    const fetchSpy = createFetchSpy([
      browserVersionRoute,
      {
        match: (url, method) =>
          method === 'PUT' && url.endsWith('/api/v1/ai/model-settings'),
        respond: (url) => fakeBinaryResponse(url, { data: { enabled: true } }),
      },
    ])
    let healthCalls = 0
    const probe = async (_fetchImpl, url) => {
      healthCalls += 1
      if (healthCalls === 2) {
        await fake.dispatch({
          url: 'http://127.0.0.1:4173/api/v1/ai/model-settings',
          method: 'PUT',
          headers: { 'content-type': 'application/json' },
          postData: Buffer.from('{"enabled":true}'),
        })
      }
      return fakeHealth(url)
    }
    let rejection = null
    try {
      await withFakePlaywright(fake.playwright, () => loadVerifiedInputs({
        manifest: baseManifest,
        env: baseEnv,
        readCredentials: credentials.read,
        fetchImpl: fetchSpy,
        browserFetchImpl: createPreflightProbeFetch(),
        startModel: healthyModel,
        probeHealthImpl: probe,
      }))
    } catch (error) {
      rejection = error
    }
    assert.ok(rejection, '最终健康探针期间的迟发写请求未被限制路由拦截')
    assert.equal(
      fake.violationForwards(),
      0,
      `最终健康探针期间的迟发写请求被转发 ${fake.violationForwards()} 次`,
    )
    assert.equal(credentials.state.calls, 0, '最终健康探针期间的迟到写请求触发种子凭据读取')
  })

  await test('important3-recycle-stopped-preflight-fails-closed', async () => {
    const processingPath = `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}`
      + `&versionId=${encodeURIComponent(versionId)}`
    const apiStub = createApiStub([{
      match: (path, method) => method === 'GET' && path === processingPath,
      respond: () => ({
        status: 200,
        payload: {
          data: {
            noteId,
            versionId,
            manualStartAvailable: true,
            state: 'NeedsAttention',
            recycleStopped: true,
            asr: { state: 'NotApplicable', taskCreated: false },
          },
        },
      }),
    }])
    await assert.rejects(
      preflightProcessing(apiStub, 'primary-token', 'admin-token', noteId, versionId, {
        manifest: asrManifest,
      }),
      /recycleStopped|恢复|回收/,
    )
    assert.deepEqual(apiStub.calls, [`GET ${processingPath}`])
  })

  const failed = results.filter((result) => result.status === 'FAIL').length
  process.stdout.write(
    `\nSYNTHETIC PREFLIGHT SUMMARY: ${results.length - failed} PASS / ${failed} FAIL `
      + '(offline; not a browser run)\n',
  )
  process.stdout.write(`${JSON.stringify({ mode: 'synthetic-preflight', browserRun: false, results }, null, 2)}\n`)
  return failed === 0
}

function runCheckOnly() {
  const playwright = loadPlaywright()
  const executable = [playwright.chromium.executablePath(), '/usr/bin/google-chrome']
    .find((candidate) => candidate && existsSync(candidate))
  assert.ok(executable, '找不到 Playwright Chromium 或 /usr/bin/google-chrome')
  const fakeAiServer = resolve(repoRoot, 'scripts/ci/fake-ai-server.mjs')
  assert.ok(existsSync(fakeAiServer), `缺少 ${fakeAiServer}`)
  const plannedCases = [
    'isolation-preflight',
    'web-version-identity',
    'browser-session-binding',
    'model-preparation',
    'processing-preflight',
    'asr-target-recheck',
    'status-detail-binding',
    'status-read-retry',
    'start-retry',
    'return-path',
    'owner-isolation',
  ]
  process.stdout.write(`${JSON.stringify({
    mode: 'check',
    browserRun: false,
    network: false,
    executable,
    fakeAiServer,
    credentialsRead: false,
    plannedCases,
  }, null, 2)}\n`)
}

async function main() {
  const out = resolve(process.argv[2] ?? '/tmp/pim-n02-processing-status')
  mkdirSync(out, { recursive: true })
  const report = {
    boundary: '真实隔离 API + 正式 Web 构建入口；首次导航到最终健康探针共用限制路由校验 API/Web/模型 '
      + 'seed 身份与 loopback 隔离；构建身份通过后浏览器 /api 流量由 seed 绑定代理转发到 '
      + 'manifest.apiBase，并在上游发送前复核绑定与首次失败；'
      + 'processing/start 仅接受标准路由与唯一规范化身份，浏览器会话须经 /api/v1/auth/me 绑定预选 owner；'
      + '需要新建 ASR 时解析实际账号/全局云端目标并校验环回、白名单与健康；'
      + '按登录回执角色断言普通/管理员文案；准备可复用的环回默认整理模型；'
      + '在处理页完成状态读取与手动发起各一次故障和重试，第二次 200 响应必须驱动发起按钮消失与状态卡更新后再返回；'
      + '管理员返回页读回实际笔记、正文和固定版本。浏览器层故障不替代服务端鉴权、处理编排或真实 provider 验收。',
    head: spawnSync('git', ['rev-parse', 'HEAD'], { cwd: repoRoot, encoding: 'utf8' }).stdout.trim(),
    worktreeDirty: spawnSync('git', ['status', '--porcelain'], { cwd: repoRoot, encoding: 'utf8' }).stdout.trim(),
    cases: [],
    startedAt: new Date().toISOString(),
  }
  let browser
  let step = 'manifest'
  try {
    const manifest = readJson(required('PIM_QA_SEED_MANIFEST'), '种子清单')
    step = 'isolation-preflight'
    const loaded = await loadVerifiedInputs({
      manifest,
      env,
      readCredentials: () => readJson(required('PIM_QA_SEED_CREDENTIALS'), '种子凭据'),
    })
    const { preflight, credentials } = loaded
    browser = preflight.webProbe.browser
    const context = preflight.webProbe.context
    const page = preflight.webProbe.page
    const apiBase = preflight.api.base
    const webBase = preflight.web.base
    const consoleErrors = preflight.webProbe.consoleErrors ?? []
    const record = (name, detail, status = 'PASS') => {
      report.cases.push({ name, status, detail })
      process.stdout.write(`${status} ${name}\n`)
    }
    const api = createGuardedApi({
      apiBase,
      transport: preflight.transport,
      fetchImpl: fetch,
    })

    const account = env.PIM_QA_ACCOUNT?.trim() || 'yi'
    const otherAccount = account === 'jia' ? 'yi' : 'jia'
    const { key: noteKey, note } = pickNote(manifest, account, env.PIM_QA_NOTE_KEY?.trim())
    const noteId = note.noteId
    const versionId = note.readBack.currentVersionId
    const noteTitle = note.title
    const primaryCredentials = credentials[account]
    const otherCredentials = credentials[otherAccount]
    const passwordField = 'pass' + 'word'
    assert.ok(primaryCredentials?.username && primaryCredentials?.[passwordField], `种子凭据缺少 ${account}`)
    assert.ok(otherCredentials?.username && otherCredentials?.[passwordField], `种子凭据缺少 ${otherAccount}`)

    report.apiBase = apiBase
    report.webBase = webBase
    report.account = account
    report.otherAccount = otherAccount
    report.noteKey = noteKey
    report.noteId = noteId
    report.versionId = versionId
    report.seedBinding = {
      kind: preflight.binding.kind,
      identity: preflight.binding.identity,
      fingerprint: preflight.binding.fingerprint,
      apiBase: preflight.binding.apiBase,
      webOrigin: preflight.binding.webOrigin,
      installed: preflight.transport.state.installed,
    }
    report.isolation = {
      api: {
        source: preflight.api.source,
        manifestBase: preflight.api.manifestBase,
        selectedBase: preflight.api.base,
        origin: preflight.api.origin,
        path: preflight.api.path,
      },
      web: {
        base: webBase,
        origin: preflight.web.origin,
        path: preflight.web.path,
        versionRequestUrl: preflight.webProbe.requestUrl,
        versionIdentity: preflight.webProbe.identity,
        boundVersion: {
          status: preflight.boundVersion.status,
          url: preflight.boundVersion.url,
          identity: versionIdentity(preflight.boundVersion.body),
        },
        sameOrigin: true,
        forbiddenRequests: preflight.webProbe.forbiddenRequests ?? [],
      },
      model: {
        source: preflight.model.source,
        pid: preflight.model.pid,
        port: preflight.model.port,
        baseUrl: preflight.model.baseUrl,
        healthUrl: preflight.model.healthUrl,
        healthStatus: preflight.model.health.status,
        finalHealthStatus: preflight.finalHealth.status,
        readiness: preflight.model.readiness ?? null,
      },
    }
    record('isolation-preflight', report.isolation)
    record('web-version-identity', {
      directApi: preflight.direct.identity,
      webProxy: preflight.webProbe.identity,
      seedBound: versionIdentity(preflight.boundVersion.body),
      requestUrl: preflight.webProbe.requestUrl,
      seedBoundRequestUrl: preflight.boundVersion.url,
      sameOrigin: true,
    })

    step = 'login-api'
    const primary = await login(api, primaryCredentials)
    const other = await login(api, otherCredentials)
    const canViewVersions = primary.role === 'admin'
    assert.ok(primary.role === 'admin' || primary.role === 'user', `未知登录角色：${primary.role}`)
    const declaredRole = manifest.accounts?.[account]?.role
    if (declaredRole) {
      assert.equal(primary.role, declaredRole, `登录角色与种子账号不一致：${primary.role} != ${declaredRole}`)
    }
    const declaredOwnerId = manifest.accounts?.[account]?.id
    if (declaredOwnerId) assert.equal(primary.ownerId, declaredOwnerId, '登录 owner 与种子账号不一致')
    assert.ok(primary.ownerId !== other.ownerId, '隔离账号 owner 不应相同')
    report.role = primary.role
    report.canViewVersions = canViewVersions
    report.otherRole = other.role
    report.ownerId = primary.ownerId
    report.otherOwnerId = other.ownerId

    const admin = primary.role === 'admin' ? primary : other.role === 'admin' ? other : null
    assert.ok(admin, '隔离种子必须包含一个管理员账号来准备默认模型')
    step = 'model-preparation'
    const model = await prepareProcessingModel(api, admin.token, preflight.model)
    report.isolation.model.savedBaseUrl = model.savedBaseUrl
    report.isolation.model.savedModelId = model.profile.id
    report.modelPreparation = {
      source: model.source,
      modelId: model.profile.id,
      noteOrganizationModelId: model.effectiveSettings.noteOrganizationModelId,
      settingsReadBack: {
        noteOrganizationModelId: model.settingsReadBack?.noteOrganizationModelId,
        enabled: model.settingsReadBack?.enabled,
        revision: model.settingsReadBack?.revision,
      },
      enabled: model.effectiveSettings.enabled,
      capabilities: model.profile.capabilities,
      pid: model.pid,
      port: model.port,
      healthUrl: model.healthUrl,
      healthStatus: model.preWriteHealth.status,
      health: model.preWriteHealth.body,
      baseUrl: model.baseUrl,
      savedBaseUrl: model.savedBaseUrl,
      readiness: model.readiness,
    }
    record('model-preparation', report.modelPreparation)

    step = 'processing-preflight'
    const processingPreflight = await preflightProcessing(
      api,
      primary.token,
      admin.token,
      noteId,
      versionId,
      { manifest },
    )
    const preflightStatus = processingPreflight.status
    const startTarget = createProcessingStartTarget({
      manifest,
      account,
      noteKey,
      note,
      ownerId: primary.ownerId,
      status: preflightStatus,
    })
    preflight.transport.expectedStart = () => startTarget
    report.processingPreflight = {
      manualStartAvailable: preflightStatus.manualStartAvailable,
      state: preflightStatus.state,
      asrState: preflightStatus.asr?.state,
      asrTaskCreated: preflightStatus.asr?.taskCreated,
      derivedState: preflightStatus.derived?.state,
      derivedTaskCreated: preflightStatus.derived?.taskCreated,
      asrTarget: processingPreflight.asrTarget,
      startTarget: {
        account: startTarget.account,
        noteKey: startTarget.noteKey,
        noteId: startTarget.noteId,
        versionId: startTarget.versionId,
        ownerMatchesManifest: startTarget.manifestAccountId
          ? startTarget.manifestAccountId.toLowerCase() === startTarget.ownerId.toLowerCase()
          : null,
        recovery: startTarget.recovery,
      },
    }
    record('processing-preflight', report.processingPreflight)

    const asrRechecks = []
    const recheckAsrTarget = async (label) => {
      const current = await preflightProcessing(
        api,
        primary.token,
        admin.token,
        noteId,
        versionId,
        { manifest },
      )
      const before = processingPreflight.asrTarget
      const after = current.asrTarget
      assert.equal(after.required, before.required, 'ASR 目标要求在发起前发生变化')
      if (before.required) {
        assert.equal(after.route, before.route, 'ASR 路由在发起前发生变化')
        assert.equal(after.cloud, before.cloud, 'ASR 云端/本机属性在发起前发生变化')
        assert.equal(
          String(after.modelId ?? ''),
          String(before.modelId ?? ''),
          'ASR 有效模型在发起前发生变化',
        )
        assert.equal(
          after.baseUrl ?? null,
          before.baseUrl ?? null,
          'ASR 有效目标地址在发起前发生变化',
        )
      }
      asrRechecks.push({ label, asrTarget: after })
      report.asrTargetRechecks = asrRechecks
      record(`asr-target-recheck:${label}`, after)
      return current
    }
    preflight.transport.setSensitiveGuard(async ({ method, url }) => {
      if (isProcessingStartRequest(method, url)) {
        await recheckAsrTarget('transport-before-start')
      }
    })

    preflight.transport.beginLoginPhase('浏览器登录')
    step = 'browser-login'
    await page.getByLabel('用户名或邮箱').fill(primaryCredentials.username)
    await page.getByLabel('密码', { exact: true }).fill(primaryCredentials[passwordField])
    await page.getByRole('button', { name: '登录', exact: true }).click()
    await page.waitForURL((url) => url.pathname !== '/login')

    step = 'browser-session-binding'
    await page.waitForFunction(
      () => Boolean(localStorage.getItem('pim.accessToken')),
      undefined,
      { timeout: 30_000 },
    )
    const browserSession = await readBrowserSessionIdentity(page, webBase)
    assertBrowserSessionOwner(browserSession.user, {
      ownerId: primary.ownerId,
      account,
      manifestAccountId: declaredOwnerId,
    })
    assert.equal(browserSession.user.role, primary.role, '浏览器会话角色与直连登录角色不一致')
    preflight.transport.bindSession({
      token: browserSession.token,
      ownerId: browserSession.user.id,
    })
    await preflight.transport.beginWorkPhase('浏览器会话绑定')
    report.browserSession = {
      status: browserSession.status,
      endpoint: '/api/v1/auth/me',
      userId: browserSession.user.id,
      username: browserSession.user.username,
      role: browserSession.user.role,
      ownerMatchesManifest: true,
      tokenSha256: createHash('sha256').update(browserSession.token).digest('hex'),
    }
    record('browser-session-binding', report.browserSession)

    step = 'status-detail-binding'
    const processingUrl = `/native-notes/processing?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`
    const statusResponse = page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET' &&
        url.pathname === '/api/v1/native-notes/processing' &&
        url.searchParams.get('noteId') === noteId &&
        url.searchParams.get('versionId') === versionId
    }, { timeout: 30_000 })
    await page.goto(processingUrl)
    const statusHttp = await statusResponse
    assert.equal(statusHttp.status(), 200, '处理状态读取失败')
    const status = dataOf(await statusHttp.json())
    assert.equal(status.noteId.toLowerCase(), noteId.toLowerCase(), '状态 noteId 与请求不一致')
    assert.equal(status.versionId.toLowerCase(), versionId.toLowerCase(), '状态 versionId 与请求不一致')
    await page.getByRole('heading', { name: '继续处理这篇笔记', exact: true }).waitFor()
    await page.getByRole('heading', { name: '服务器笔记处理', exact: true }).waitFor()
    const detailCopy = canViewVersions ? '固定版本的全材料处理状态' : '当前内容的处理状态'
    const otherDetailCopy = canViewVersions ? '当前内容的处理状态' : '固定版本的全材料处理状态'
    await page.getByText(detailCopy, { exact: false }).waitFor()
    assert.equal(await page.getByText(detailCopy, { exact: false }).count(), 1,
      `角色文案缺失：${detailCopy}`)
    assert.equal(await page.getByText(otherDetailCopy, { exact: false }).count(), 0,
      `角色文案串味：${otherDetailCopy}`)
    const selectorCopy = canViewVersions ? '选择笔记材料' : '选择笔记内容'
    const otherSelectorCopy = canViewVersions ? '选择笔记内容' : '选择笔记材料'
    await page.getByText(selectorCopy, { exact: true }).first().waitFor()
    assert.equal(await page.getByText(otherSelectorCopy, { exact: true }).count(), 0,
      `版本选择口径串味：${otherSelectorCopy}`)
    const roleNotice = canViewVersions
      ? '管理员可在设置 → AI 与 ASR 维护共享目标'
      : '普通账号只能使用管理员启用的共享目标'
    const otherRoleNotice = canViewVersions
      ? '普通账号只能使用管理员启用的共享目标'
      : '管理员可在设置 → AI 与 ASR 维护共享目标'
    await page.getByText('隐私与处理说明', { exact: true }).click()
    await page.getByText(roleNotice, { exact: false }).waitFor()
    assert.equal(await page.getByText(otherRoleNotice, { exact: false }).count(), 0,
      `角色说明串味：${otherRoleNotice}`)
    await page.getByText('ASR 转写', { exact: true }).waitFor()
    await page.getByText('多模态整理', { exact: true }).waitFor()
    const overall = overallLabels[status.state] ?? (canViewVersions ? status.state : '处理状态待核对')
    await page.getByText(overall, { exact: true }).first().waitFor()
    record('status-detail-binding', {
      role: primary.role,
      canViewVersions,
      detailCopy,
      selectorCopy,
      request: { noteId, versionId },
      response: { noteId: status.noteId, versionId: status.versionId, state: status.state,
        asr: status.asr?.state, derived: status.derived?.state,
        artifacts: status.artifacts?.length ?? 0, issues: status.issues?.length ?? 0 },
    })

    step = 'status-read-retry'
    let failStatusReads = true
    let failedReads = 0
    const statusReadRoute = /\/api\/v1\/native-notes\/processing\?/
    await page.route(statusReadRoute, async (route) => {
      if (route.request().method() !== 'GET' || !failStatusReads) return route.fallback()
      const requestUrl = new URL(route.request().url())
      if (requestUrl.searchParams.get('noteId') !== noteId ||
          requestUrl.searchParams.get('versionId') !== versionId) {
        return route.fallback()
      }
      failedReads += 1
      return route.fulfill({
        status: 503,
        contentType: 'application/json',
        body: JSON.stringify({ code: 50301, message: 'synthetic transient read failure', data: null }),
      })
    })
    await page.getByRole('button', { name: '刷新状态', exact: true }).click()
    await page.getByText('处理状态读取失败', { exact: true }).waitFor({ timeout: 20_000 })
    assert.ok(failedReads >= 3, `状态读取故障注入次数不足：${failedReads}`)
    failStatusReads = false
    const recoveredResponsePromise = page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'GET' &&
        url.pathname === '/api/v1/native-notes/processing' &&
        url.searchParams.get('noteId') === noteId &&
        url.searchParams.get('versionId') === versionId &&
        response.status() === 200
    }, { timeout: 30_000 })
    await page.getByRole('button', { name: '重试读取处理状态', exact: true }).click()
    const recoveredResponse = await recoveredResponsePromise
    const recovered = dataOf(await recoveredResponse.json())
    assert.equal(recovered.noteId.toLowerCase(), noteId.toLowerCase(), '重试读取 noteId 与请求不一致')
    assert.equal(recovered.versionId.toLowerCase(), versionId.toLowerCase(), '重试读取 versionId 与请求不一致')
    await page.getByText('处理状态读取失败', { exact: true }).waitFor({ state: 'hidden', timeout: 20_000 })
    await page.getByRole('heading', { name: '服务器笔记处理', exact: true }).waitFor({ timeout: 20_000 })
    await page.getByText(detailCopy, { exact: false }).waitFor()
    await page.unroute(statusReadRoute)
    record('status-read-retry', {
      role: primary.role,
      injectedHttpFailures: failedReads,
      visibleFailure: true,
      recovered: true,
      recoveredResponse: {
        noteId: recovered.noteId,
        versionId: recovered.versionId,
        state: recovered.state,
      },
    })

    step = 'start-retry'
    const start = page.getByRole('button', { name: '使用账号默认模型发起', exact: true })
    assert.equal(await start.count(), 1,
      `当前状态不可手动发起：state=${status.state} manualStartAvailable=${status.manualStartAvailable}`)
    preflight.transport.assertHealthy('发起处理前')
    await recheckAsrTarget('before-first-start')
    let failStart = true
    await page.route('**/api/v1/native-notes/processing/start', async (route) => {
      if (failStart) {
        failStart = false
        return route.fulfill({
          status: 503,
          contentType: 'application/json',
          body: JSON.stringify({ code: 50301, message: 'synthetic transient start failure', data: null }),
        })
      }
      return route.fallback()
    })
    const firstRequestPromise = page.waitForRequest((request) =>
      request.method() === 'POST' &&
      new URL(request.url()).pathname === '/api/v1/native-notes/processing/start',
    { timeout: 30_000 })
    const firstResponsePromise = page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'POST' &&
        url.pathname === '/api/v1/native-notes/processing/start' &&
        response.status() === 503
    }, { timeout: 30_000 })
    await start.click()
    const firstRequest = await firstRequestPromise
    const firstResponse = await firstResponsePromise
    assert.equal(firstResponse.status(), 503, '首次 POST 未取得注入的 503')
    const firstBody = requestJson(firstRequest)
    assert.ok(firstBody && typeof firstBody === 'object', '首次 POST 缺少 JSON 主体')
    assert.equal(firstBody.noteId, noteId, '首次 POST noteId 与所选笔记不一致')
    assert.equal(firstBody.versionId, versionId, '首次 POST versionId 与所选版本不一致')
    await page.getByRole('button', { name: '重试发起', exact: true }).waitFor()
    const secondResponsePromise = page.waitForResponse((response) => {
      const url = new URL(response.url())
      return response.request().method() === 'POST' &&
        url.pathname === '/api/v1/native-notes/processing/start' &&
        response.status() === 200
    }, { timeout: 30_000 })
    preflight.transport.assertHealthy('重试发起前')
    await page.getByRole('button', { name: '重试发起', exact: true }).click()
    const secondResponse = await secondResponsePromise
    const secondRequest = secondResponse.request()
    const secondBody = requestJson(secondRequest)
    assert.ok(secondBody && typeof secondBody === 'object', '第二次 POST 缺少 JSON 主体')
    assert.equal(secondBody.noteId, noteId, '第二次 POST noteId 与所选笔记不一致')
    assert.equal(secondBody.versionId, versionId, '第二次 POST versionId 与所选版本不一致')
    const secondStatus = dataOf(await secondResponse.json())
    assert.ok(secondStatus && typeof secondStatus === 'object', '第二次 POST 响应缺少处理状态')
    assert.equal(String(secondStatus.noteId).toLowerCase(), noteId.toLowerCase(),
      '第二次 POST 响应 noteId 与所选笔记不一致')
    assert.equal(String(secondStatus.versionId).toLowerCase(), versionId.toLowerCase(),
      '第二次 POST 响应 versionId 与所选版本不一致')
    assert.equal(secondStatus.manualStartAvailable, false,
      '第二次成功响应仍可手动发起，不能证明处理已入队')
    assert.equal(secondStatus.derived?.taskCreated, true,
      '第二次成功响应未写入已创建的多模态整理任务')
    await page.getByText('发起未完成', { exact: true }).waitFor({ state: 'hidden', timeout: 20_000 })
    await page.getByRole('heading', { name: '服务器笔记处理', exact: true }).waitFor({ timeout: 20_000 })
    await page.getByRole('button', { name: /使用账号默认模型发起|重试发起/ })
      .waitFor({ state: 'detached', timeout: 20_000 })
    const overallAfterStart = overallLabels[secondStatus.state] ??
      (canViewVersions ? secondStatus.state : '处理状态待核对')
    await page.getByText(overallAfterStart, { exact: true }).first().waitFor({ timeout: 20_000 })
    await page.unroute('**/api/v1/native-notes/processing/start')
    record('start-retry', {
      role: primary.role,
      injectedFailures: 1,
      firstResponseStatus: firstResponse.status(),
      requests: [
        { body: firstBody, noteId: firstBody.noteId, versionId: firstBody.versionId },
        { body: secondBody, noteId: secondBody.noteId, versionId: secondBody.versionId },
      ],
      secondResponse: {
        status: secondResponse.status(),
        noteId: secondStatus.noteId,
        versionId: secondStatus.versionId,
        state: secondStatus.state,
        manualStartAvailable: secondStatus.manualStartAvailable,
        derivedState: secondStatus.derived?.state,
        derivedTaskCreated: secondStatus.derived?.taskCreated,
      },
      returnedCacheEcho: {
        manualStartButtonDetached: true,
        overallState: overallAfterStart,
      },
      recovered: true,
      originalBinding: { noteId, versionId },
    })

    await page.screenshot({ path: resolve(out, 'n02-processing-status.png'), fullPage: true })

    step = 'return-path'
    const expectedReturn = canViewVersions
      ? `/native-notes?noteId=${encodeURIComponent(noteId)}&version=${encodeURIComponent(versionId)}`
      : `/native-notes?note=${encodeURIComponent(noteId)}`
    const back = page.getByRole('link', { name: '返回所选笔记' })
    const href = await back.getAttribute('href')
    assert.equal(href, expectedReturn, `返回路径不符：${href}`)
    const versionReadPromise = canViewVersions
      ? page.waitForResponse((response) => {
        const url = new URL(response.url())
        return response.request().method() === 'GET' &&
          url.pathname === `/api/v1/native-notes/versions/${versionId}` &&
          response.status() === 200
      }, { timeout: 30_000 })
      : null
    await back.click()
    const returnExpectation = { canViewVersions, noteId, versionId }
    await page.waitForURL((url) => returnPathMatches(url, returnExpectation), { timeout: 30_000 })
    assert.ok(returnPathMatches(new URL(page.url()), returnExpectation),
      `返回页 URL 仍不符合角色要求：${page.url()}`)
    const landed = new URL(page.url())
    let selectedCard = null
    let selectedTitle = ''
    let bodyCharacters = 0
    let versionRead = null
    if (canViewVersions) {
      const versionResponse = await versionReadPromise
      versionRead = dataOf(await versionResponse.json())
      assert.equal(versionResponse.status(), 200, '返回页固定版本读取失败')
      assert.equal(String(versionRead?.upload?.noteId).toLowerCase(), noteId.toLowerCase(),
        '返回页版本 noteId 与所选笔记不一致')
      assert.equal(String(versionRead?.upload?.versionId).toLowerCase(), versionId.toLowerCase(),
        '返回页版本 versionId 与所选版本不一致')
      selectedCard = page.locator('article').filter({ hasText: noteTitle }).first()
      await selectedCard.waitFor({ timeout: 20_000 })
      await waitUntil(async () => ((await selectedCard.getAttribute('class')) ?? '').includes('border-primary'),
        '返回页未选中原笔记卡片')
      const title = page.getByLabel('笔记标题', { exact: true })
      await title.waitFor({ timeout: 20_000 })
      await waitUntil(async () => (await title.inputValue()) === noteTitle,
        `返回页笔记标题不符，期望 ${noteTitle}`)
      const body = page.getByLabel('正文块 1', { exact: true })
      await body.waitFor({ timeout: 20_000 })
      await waitUntil(async () => (await body.inputValue()).trim().length > 0,
        '返回页正文为空')
      await page.getByText('当前载入版本 ID', { exact: true }).waitFor()
      await page.getByText(versionId, { exact: true }).first().waitFor()
      selectedTitle = await title.inputValue()
      bodyCharacters = (await body.inputValue()).length
      assert.equal(landed.searchParams.get('note'), noteId, '返回页未规范化为原笔记 note')
      assert.equal(landed.searchParams.get('version'), versionId, '返回页未绑定原版本')
      assert.equal(landed.searchParams.get('noteId'), null, '返回页遗留 noteId 兼容参数')
    } else {
      assert.equal(landed.searchParams.get('note'), noteId, '返回页未绑定原笔记')
      assert.equal(landed.searchParams.get('version'), null, '普通账号返回页不应带版本参数')
      const title = page.getByText(noteTitle, { exact: false }).first()
      await title.waitFor({ timeout: 20_000 })
      assert.ok(
        ((await title.textContent()) ?? '').includes(noteTitle),
        `普通账号返回页缺少笔记标题：${noteTitle}`,
      )
    }
    record('return-path', {
      role: primary.role,
      canViewVersions,
      href,
      expectedHref: expectedReturn,
      landed: `${landed.pathname}${landed.search}`,
      landedNoteId: landed.searchParams.get('note') ?? landed.searchParams.get('noteId'),
      landedVersionId: canViewVersions ? landed.searchParams.get('version') : null,
      canonicalNoteParam: landed.searchParams.get('note') === noteId,
      legacyNoteIdRemoved: landed.searchParams.get('noteId') === null,
      selectedCard: canViewVersions ? true : null,
      selectedTitle: canViewVersions ? selectedTitle : null,
      bodyCharacters: canViewVersions ? bodyCharacters : null,
      versionRead: canViewVersions ? {
        status: 200,
        noteId: versionRead?.upload?.noteId,
        versionId: versionRead?.upload?.versionId,
      } : null,
      titleVisible: true,
    })

    step = 'owner-isolation'
    const foreign = await api(
      `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`,
      { token: other.token },
    )
    assert.equal(foreign.status, 404, `跨 owner 读取状态应 404，实际 ${foreign.status}`)
    record('owner-isolation', {
      ownerId: primary.ownerId,
      otherOwnerId: other.ownerId,
      otherRole: other.role,
      foreignStatus: foreign.status,
      foreignCode: foreign.payload?.code ?? null,
    })

    await page.screenshot({ path: resolve(out, 'n02-return-path.png'), fullPage: true })
    report.screenshots = ['n02-processing-status.png', 'n02-return-path.png']
    report.consoleErrors = consoleErrors
    report.seedBinding.browserRequests = preflight.transport.state.browserRequests
    report.seedBinding.forwarded = preflight.transport.state.forwarded
    report.seedBinding.blocked = preflight.transport.state.blocked
    report.seedBinding.sensitiveRequests = preflight.transport.state.sensitiveRequests
    report.seedBinding.preflight = {
      phase: preflight.webProbe.preflight?.state?.phase ?? null,
      allowed: preflight.webProbe.preflight?.state?.allowed ?? [],
      blocked: preflight.webProbe.preflight?.state?.blocked ?? [],
    }
    report.seedBinding.failure = preflight.transport.state.failure
      ? String(preflight.transport.state.failure.message ?? preflight.transport.state.failure)
      : null
    report.finishedAt = new Date().toISOString()
    assert.deepEqual(consoleErrors, [], `页面出现控制台错误：${consoleErrors.join(',')}`)
    writeFileSync(resolve(out, 'report.json'), JSON.stringify(report, null, 2))
    await context.close()
    process.stdout.write(`${JSON.stringify({ cases: report.cases, report: resolve(out, 'report.json') }, null, 2)}\n`)
  } catch (error) {
    report.finishedAt = new Date().toISOString()
    report.failure = {
      step,
      name: error instanceof Error ? error.name : 'Error',
      message: error instanceof Error ? error.message : String(error),
    }
    writeFileSync(resolve(out, 'report.json'), JSON.stringify(report, null, 2))
    throw new Error(`N02 处理状态验收失败于 ${step}（${error instanceof Error ? error.message : error}）`)
  } finally {
    await browser?.close()
    for (const child of managedChildren) {
      if (child.exitCode === null) child.kill('SIGTERM')
    }
  }
}

if (process.argv.includes('--check')) {
  runCheckOnly()
} else if (process.argv.includes('--self-test')) {
  const ok = await runSyntheticPreflightSelfTest()
  process.exitCode = ok ? 0 : 1
} else {
  await main()
}
