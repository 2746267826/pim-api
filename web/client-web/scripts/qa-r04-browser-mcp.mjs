#!/usr/bin/env node
/*
 * R04 browser + external MCP acceptance driver.
 *
 * What it verifies
 * - Real Web UI (built dist, no mocked API): login, task-book scoped task list,
 *   two selected statuses (repeated `status` query), clearing back to all
 *   statuses, switching task books, total count text and rendered rows. The
 *   status -> cleared HTTP response order is recorded separately from DOM.
 * - External MCP client: official `mcp` Python SDK, `tools/list` schema and
 *   `tools/call get_tasks` argument forwarding (statuses/taskBookId/search/
 *   priority and the status+statuses conflict).
 *
 * Isolation and safety
 * - `PIM_QA_API_BASE` must be loopback. This script refuses production or any
 *   non-loopback host. It creates synthetic tasks in fresh task books and never
 *   reads production data. It never calls the public registration endpoint; an
 *   explicit isolated account is required and missing credentials fail closed.
 * - Tokens and passwords are passed in memory/stdin only; artifacts contain no
 *   credentials.
 *
 * Prerequisites (run inside web/client-web)
 *   npm ci
 *   npm run build
 *   npx playwright install --with-deps chromium
 *   python3 -m pip install "mcp>=1,<3"   # official external MCP client SDK
 *
 * Run
 *   PIM_QA_API_BASE=http://127.0.0.1:5999 \
 *   PIM_QA_OUT=/tmp/pim-r04-qa \
 *   node scripts/qa-r04-browser-mcp.mjs
 *
 * Required inputs
 *   PIM_QA_API_BASE                    isolated loopback API origin
 *   PIM_QA_USERNAME / PIM_QA_PASSWORD  authorized isolated account; public
 *                                      registration is never used
 *
 * Optional inputs
 *   PIM_QA_WEB_BASE                    serve the already-built Web assets from
 *                                      this loopback server through a script-
 *                                      owned gateway; browser /api is always
 *                                      bound directly to PIM_QA_API_BASE
 *   PIM_QA_DIST                        built dist directory (default ./dist)
 *   PIM_QA_TAG                         fixture name prefix
 *   PIM_QA_CHROMIUM_EXECUTABLE         explicit Chromium binary
 *   PIM_QA_BROWSER=0                   skip browser cases
 *   PIM_QA_MCP=0                       skip external MCP cases
 *   PIM_QA_ALLOW_PARTIAL=1             exit 0 when a section is BLOCKED/NOT-VERIFIED
 *
 * Modes
 *   --check       validate inputs/dependencies and print the planned cases;
 *                 reports missing account prerequisites; does not contact the
 *                 API or launch a browser
 *   --self-test   run pure query/redaction assertions plus loopback-only
 *                 synthetic summary/static-server serialization regressions
 *   --help        print usage
 *
 * Artifacts (PIM_QA_OUT)
 *   cases.json, summary.json, requests.jsonl, *.png, mcp/raw.json, mcp/cases.json
 *
 * Exit codes
 *   0 all executed cases passed
 *   1 a case failed
 *   2 configuration/setup error
 *   3 browser section blocked
 *   4 external MCP section not verified
 */
import { spawn, spawnSync } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import {
  createReadStream,
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  statSync,
  writeFileSync,
} from 'node:fs'
import { createServer as createHttpServer, request as httpRequest } from 'node:http'
import { request as httpsRequest } from 'node:https'
import { tmpdir } from 'node:os'
import { dirname, extname, join, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

const HERE = dirname(fileURLToPath(import.meta.url))
const WEB_ROOT = resolve(HERE, '..')
const API_BASE = normalizeBase(process.env.PIM_QA_API_BASE ?? 'http://127.0.0.1:5999')
const WEB_BASE_INPUT = normalizeBase(process.env.PIM_QA_WEB_BASE ?? '')
const DIST = resolve(process.env.PIM_QA_DIST ?? join(WEB_ROOT, 'dist'))
const OUT = resolve(process.env.PIM_QA_OUT ?? join(tmpdir(), 'pim-r04-browser-mcp'))
const TAG = process.env.PIM_QA_TAG ?? `r04-${randomBytes(4).toString('hex')}`
const STATIC_SERVER_ORIGIN = 'http://127.0.0.1'
const BROWSER_CONTEXT_OPTIONS = Object.freeze({
  viewport: { width: 1440, height: 900 },
  locale: 'zh-CN',
  timezoneId: 'Asia/Shanghai',
  serviceWorkers: 'block',
})
const SUMMARY_PUBLIC_FIELDS = [
  'startedAt',
  'tag',
  'apiBase',
  'webBase',
  'dist',
  'out',
  'browser',
  'externalMcp',
  'initialTotal',
  'finishedAt',
  'counts',
  'result',
]
const redactionSecrets = new Set()
const RUN_BROWSER = process.env.PIM_QA_BROWSER !== '0'
const RUN_MCP = process.env.PIM_QA_MCP !== '0'
const ALLOW_PARTIAL = process.env.PIM_QA_ALLOW_PARTIAL === '1'
const CHECK_ONLY = process.argv.includes('--check')
const SELF_TEST = process.argv.includes('--self-test')
const HELP = process.argv.includes('--help') || process.argv.includes('-h')
const EXPECTED_MCP_PROPERTIES = [
  'calendarId',
  'dueFrom',
  'dueTo',
  'page',
  'pageSize',
  'plannedFrom',
  'plannedTo',
  'priority',
  'search',
  'status',
  'statuses',
  'taskBookId',
].sort()

const MCP_PY = String.raw`
import asyncio
import base64
import json
import os
import sys
import urllib.parse


def _variants(secret):
    values = {
        secret,
        urllib.parse.quote(secret, safe=""),
        json.dumps(secret)[1:-1],
        base64.b64encode(secret.encode("utf-8")).decode("ascii"),
        base64.urlsafe_b64encode(secret.encode("utf-8")).decode("ascii").rstrip("="),
    }
    return sorted((item for item in values if item), key=len, reverse=True)


def redact_text(value, secrets):
    text = "" if value is None else str(value)
    normalized = sorted({str(item) for item in secrets if item}, key=len, reverse=True)
    for secret in normalized:
        for variant in _variants(secret):
            text = text.replace(variant, "[REDACTED]")
    return text


def preview(value, limit, secrets):
    text = redact_text(value, secrets)
    if len(text) <= limit:
        return text
    return text[:limit] + "...[truncated {} chars]".format(len(text) - limit)


def sanitize(value, secrets):
    if isinstance(value, str):
        return redact_text(value, secrets)
    if isinstance(value, list):
        return [sanitize(item, secrets) for item in value]
    if isinstance(value, dict):
        return {key: sanitize(item, secrets) for key, item in value.items()}
    return value


def unwrap(text, secrets):
    try:
        value = json.loads(text)
    except Exception:
        return {"_textPreview": preview(text, 4000, secrets)}
    if isinstance(value, dict) and value.get("code") == 0 and "data" in value:
        return value["data"]
    return value


def redaction_selftest():
    payload = json.load(sys.stdin)
    secrets = [str(item) for item in (payload.get("secrets") or []) if item]
    limit = int(payload.get("limit") or 500)
    print(json.dumps({
        "preview": preview(payload.get("text") or "", limit, secrets),
        "error": preview(payload.get("error") or "", limit, secrets),
        "nested": sanitize({"text": payload.get("text") or ""}, secrets),
    }, ensure_ascii=False))
    return 0


async def main():
    cfg = json.load(sys.stdin)
    secrets = [str(item) for item in (cfg.get("redactionSecrets") or []) if item]
    try:
        from mcp import ClientSession
    except Exception as exc:
        print(json.dumps({"status": "NOT-VERIFIED", "reason": "official mcp SDK unavailable: " + preview(str(exc), 300, secrets)}))
        return 0

    try:
        from mcp.client.streamable_http import streamablehttp_client
        client_kwargs = {"headers": {"Authorization": "Bearer " + cfg["token"]}}
    except ImportError:
        from mcp.client.streamable_http import create_mcp_http_client, streamable_http_client
        streamablehttp_client = streamable_http_client
        client_kwargs = {
            "http_client": create_mcp_http_client(
                headers={"Authorization": "Bearer " + cfg["token"]}
            )
        }

    url = cfg["baseUrl"].rstrip("/") + "/mcp"
    results = []

    async def run():
        async with streamablehttp_client(url, **client_kwargs) as streams:
            read, write = streams[0], streams[1]
            async with ClientSession(read, write) as session:
                await session.initialize()
                listed = await session.list_tools()
                tool = next((item for item in listed.tools if item.name == "get_tasks"), None)
                schema = getattr(tool, "inputSchema", None) or getattr(tool, "input_schema", None) or {}
                properties = sorted((schema.get("properties") or {}).keys())
                results.append({
                    "name": "schema",
                    "properties": properties,
                    "toolFound": tool is not None,
                })
                for check in cfg["checks"]:
                    result = await session.call_tool("get_tasks", check["arguments"])
                    text = ""
                    if getattr(result, "content", None):
                        text = result.content[0].text
                    results.append({
                        "name": check["name"],
                        "isError": bool(getattr(result, "isError", False)),
                        "text": preview(text, 12000, secrets),
                        "data": unwrap(text, secrets),
                    })

    try:
        await asyncio.wait_for(run(), timeout=cfg.get("timeoutSeconds", 90))
    except Exception as exc:
        print(json.dumps({
            "status": "ERROR",
            "error": preview(type(exc).__name__ + ": " + str(exc), 500, secrets),
            "results": sanitize(results, secrets),
        }, ensure_ascii=False))
        return 1

    print(json.dumps(sanitize({"status": "EXECUTED", "results": results}, secrets), ensure_ascii=False))
    return 0


if __name__ == "__main__":
    if str(os.environ.get("PIM_QA_MCP_REDACTION_SELFTEST") or "") == "1":
        sys.exit(redaction_selftest())
    sys.exit(asyncio.run(main()))
`

const cases = []
const requestLog = []
const runtime = {
  startedAt: new Date().toISOString(),
  tag: TAG,
  apiBase: API_BASE,
  webBase: WEB_BASE_INPUT || null,
  dist: DIST,
  out: OUT,
  browser: 'NOT-RUN',
  externalMcp: 'NOT-RUN',
}

class ConfigError extends Error {}
class CaseFailure extends Error {}

function normalizeBase(raw) {
  return raw.trim().replace(/\/+$/, '')
}

function parseUrl(raw, base) {
  try {
    return base === undefined ? new URL(raw) : new URL(raw, base)
  } catch {
    return null
  }
}

function sameOrigin(expectedBase, actualUrl) {
  const expected = parseUrl(expectedBase)
  const actual = parseUrl(actualUrl)
  return Boolean(expected && actual && expected.origin === actual.origin)
}

function assertSameOrigin(expectedBase, actualUrl, label) {
  const expected = parseUrl(expectedBase)
  if (!sameOrigin(expectedBase, actualUrl)) {
    throw new ConfigError(
      `${label} must stay on approved origin ${redact(expected?.origin ?? expectedBase)}, got ${safePreview(actualUrl, 300)}`,
    )
  }
}

function assertFinalApiTarget(base, path, finalUrl, label) {
  const expected = new URL(path, `${base}/`)
  const actual = parseUrl(finalUrl)
  if (
    !actual ||
    actual.origin !== expected.origin ||
    actual.pathname !== expected.pathname ||
    actual.search !== expected.search
  ) {
    throw new ConfigError(
      `${label} final target mismatch: expected ${redact(expected.origin)}${redact(expected.pathname)}${redact(expected.search)}, ` +
        `got ${safePreview(finalUrl, 300)}`,
    )
  }
  if (!isLoopback(actual.origin)) {
    throw new ConfigError(`${label} final target is not loopback: ${safePreview(actual.origin, 300)}`)
  }
}

function browserApiRequestApproved(approvedOrigin, rawUrl) {
  const approved = parseUrl(approvedOrigin)
  const actual = parseUrl(rawUrl)
  return Boolean(approved && actual && actual.origin === approved.origin)
}

function isBrowserApiUrl(rawUrl) {
  const parsed = parseUrl(rawUrl)
  return Boolean(parsed && (parsed.pathname === '/api' || parsed.pathname.startsWith('/api/')))
}

function createBrowserTargetGuard(approvedOrigin) {
  const approved = parseUrl(approvedOrigin)
  if (!approved) throw new ConfigError(`approved browser origin is invalid: ${safePreview(approvedOrigin, 200)}`)
  const violations = []
  const addViolation = (kind, { url, method = null, status = null, requestUrl = null } = {}) => {
    if (violations.length >= 50) return
    const actual = parseUrl(url)
    const initial = parseUrl(requestUrl ?? url)
    violations.push({
      kind,
      method,
      status,
      origin: actual?.origin ?? null,
      path: actual?.pathname ?? null,
      expectedOrigin: initial?.origin ?? null,
      expectedPath: initial?.pathname ?? null,
    })
  }
  return {
    approvedOrigin: approved.origin,
    recordRequest(rawUrl, method = 'GET') {
      if (!isBrowserApiUrl(rawUrl)) return true
      if (browserApiRequestApproved(approved.origin, rawUrl)) return true
      addViolation('request-origin', { url: rawUrl, method })
      return false
    },
    recordResponse({ url, status = null, requestUrl = url, method = 'GET', redirected = false }) {
      if (!isBrowserApiUrl(requestUrl) && !isBrowserApiUrl(url)) return
      const initial = parseUrl(requestUrl)
      const actual = parseUrl(url)
      if (typeof status === 'number' && status >= 300 && status < 400) {
        addViolation('redirect-response', { url, method, status, requestUrl })
      }
      if (redirected) addViolation('redirect-chain', { url, method, status, requestUrl })
      if (!actual || actual.origin !== approved.origin) {
        addViolation('final-origin', { url, method, status, requestUrl })
      }
      if (
        initial &&
        actual &&
        isBrowserApiUrl(requestUrl) &&
        (actual.origin !== initial.origin ||
          actual.pathname !== initial.pathname ||
          actual.search !== initial.search)
      ) {
        addViolation('final-target', { url, method, status, requestUrl })
      }
    },
    finalize() {
      return {
        status: violations.length === 0 ? 'PASS' : 'FAIL',
        detail:
          `full-session browser /api target guard on ${approved.origin}; ` +
          `violations=${violations.length}`,
        evidence: {
          approvedOrigin: approved.origin,
          violationCount: violations.length,
          violations,
          scope: 'request before send + redirects + final response target for the complete browser case',
          serviceWorkers: BROWSER_CONTEXT_OPTIONS.serviceWorkers,
        },
      }
    },
  }
}

function createBrowserGuardSession({
  approvedOrigin,
  entry,
  runtimeState = runtime,
  record = caseRecord,
}) {
  const guard = createBrowserTargetGuard(approvedOrigin)
  let recorded = false
  return {
    guard,
    finalize() {
      if (recorded) return null
      recorded = true
      const result = guard.finalize()
      record('browser/api-origin-guard', result.status, result.detail, {
        ...result.evidence,
        apiBinding: entry.binding.instanceBinding,
        buildIdentity: entry.binding.identity,
        staticBuildIdentity: entry.binding.staticIdentity,
      })
      if (result.status === 'FAIL') runtimeState.browser = 'FAILED'
      return result
    },
  }
}

function initialBrowserRequestUrl(request) {
  let current = request
  for (let depth = 0; depth < 20; depth += 1) {
    const previous = current.redirectedFrom?.()
    if (!previous) break
    current = previous
  }
  return current.url()
}

function isLoopback(raw) {
  const parsed = parseUrl(raw)
  const hostname = parsed?.hostname.toLowerCase().replace(/^\[|\]$/g, '') ?? ''
  return Boolean(
    parsed &&
      ['http:', 'https:'].includes(parsed.protocol) &&
      ['127.0.0.1', 'localhost', '::1'].includes(hostname),
  )
}

function assertLoopbackBase(raw, name) {
  const parsed = parseUrl(raw)
  if (!parsed || !isLoopback(raw)) {
    throw new ConfigError(`${name} must be an http(s) loopback origin, got ${JSON.stringify(raw)}`)
  }
  if (parsed.username || parsed.password || parsed.search || parsed.hash) {
    throw new ConfigError(`${name} must not contain credentials, query or fragment`)
  }
  if (parsed.pathname !== '/' && parsed.pathname !== '') {
    throw new ConfigError(`${name} must be an origin without a path, got ${parsed.pathname}`)
  }
}

function assertPaths() {
  assertLoopbackBase(API_BASE, 'PIM_QA_API_BASE')
  if (WEB_BASE_INPUT) assertLoopbackBase(WEB_BASE_INPUT, 'PIM_QA_WEB_BASE')
  mkdirSync(OUT, { recursive: true })
}

function registerSecret(value) {
  if (value) redactionSecrets.add(String(value))
}

function redact(value) {
  let text = String(value ?? '')
  for (const secret of redactionSecrets) {
    if (!secret) continue
    const variants = new Set([
      secret,
      encodeURIComponent(secret),
      JSON.stringify(secret).slice(1, -1),
      Buffer.from(secret, 'utf8').toString('base64'),
      Buffer.from(secret, 'utf8').toString('base64url'),
    ])
    for (const variant of [...variants].filter(Boolean).sort((left, right) => right.length - left.length)) {
      if (variant) text = text.split(variant).join('[REDACTED]')
    }
  }
  return text
}

function safePreview(value, limit = 500) {
  const text = redact(value)
  const max = Number.isFinite(limit) ? Math.max(0, Math.floor(limit)) : text.length
  if (text.length <= max) return text
  return `${text.slice(0, max)}...[truncated ${text.length - max} chars]`
}

function log(message) {
  process.stdout.write(`${redact(message)}\n`)
}

function warn(message) {
  process.stderr.write(`${redact(message)}\n`)
}

function sanitizeArtifactValue(value) {
  if (typeof value === 'string') return redact(value)
  if (Array.isArray(value)) return value.map((item) => sanitizeArtifactValue(item))
  if (value && typeof value === 'object') {
    return Object.fromEntries(
      Object.entries(value).map(([key, item]) => [key, sanitizeArtifactValue(item)]),
    )
  }
  return value
}

function writeJson(path, value) {
  writeFileSync(path, `${JSON.stringify(sanitizeArtifactValue(value), null, 2)}\n`, 'utf8')
}

function buildSummary(state, { finishedAt, counts, result }) {
  const source = {
    startedAt: state.startedAt,
    tag: state.tag,
    apiBase: state.apiBase,
    webBase: state.webBase,
    dist: state.dist,
    out: state.out,
    browser: state.browser,
    externalMcp: state.externalMcp,
    initialTotal: state.initialTotal,
    finishedAt,
    counts,
    result,
  }
  const summary = {}
  for (const field of SUMMARY_PUBLIC_FIELDS) {
    if (source[field] !== undefined) summary[field] = sanitizeArtifactValue(source[field])
  }
  return summary
}

function unwrap(payload) {
  if (payload && typeof payload === 'object' && payload.code === 0 && 'data' in payload) {
    return payload.data
  }
  return payload
}

function queryStatuses(raw) {
  const parsed = parseUrl(raw)
  if (!parsed) return []
  return parsed.searchParams.getAll('status')
}

function isMainTaskParams(params) {
  return params.get('pageSize') === '100' && params.has('taskBookId')
}

function isMainTaskEntry(entry, taskBookId) {
  if (entry.method !== 'GET' || entry.path !== '/api/v1/calendar/tasks') return false
  const params = new URLSearchParams(entry.query ?? '')
  if (!isMainTaskParams(params)) return false
  return !taskBookId || params.get('taskBookId') === taskBookId
}

function mainTaskStatusSequence(entries, taskBookId) {
  const sequence = []
  for (const entry of entries) {
    if (!isMainTaskEntry(entry, taskBookId)) continue
    const statuses = new URLSearchParams(entry.query ?? '').getAll('status')
    if (sequence.length === 0 || !sameOrdered(sequence[sequence.length - 1], statuses)) {
      sequence.push(statuses)
    }
  }
  return sequence
}

function sameSet(left, right) {
  const a = [...new Set(left)].sort()
  const b = [...new Set(right)].sort()
  return JSON.stringify(a) === JSON.stringify(b)
}

function sameOrdered(left, right) {
  return JSON.stringify(left) === JSON.stringify(right)
}

function isMainTaskRequest(raw) {
  const parsed = parseUrl(raw)
  if (!parsed || parsed.pathname !== '/api/v1/calendar/tasks') return false
  return isMainTaskParams(parsed.searchParams)
}

function caseRecord(name, status, detail, evidence = {}) {
  const safeDetail = safePreview(detail, 6000)
  cases.push({
    name,
    status,
    detail: safeDetail,
    evidence: sanitizeArtifactValue(evidence),
  })
  log(`${status}  ${name}  ${safeDetail}`)
}

function requireCase(name, condition, detail, evidence = {}) {
  if (condition) {
    caseRecord(name, 'PASS', detail, evidence)
    return
  }
  caseRecord(name, 'FAIL', detail, evidence)
  throw new CaseFailure(name)
}

async function apiCall(path, { method = 'GET', token, body, base = API_BASE } = {}) {
  assertLoopbackBase(base, 'API base')
  if (!path.startsWith('/')) {
    throw new ConfigError(`API path must be origin-form, got ${safePreview(path, 100)}`)
  }
  const headers = { Accept: 'application/json' }
  if (body !== undefined) headers['Content-Type'] = 'application/json'
  if (token) headers.Authorization = `Bearer ${token}`
  const response = await fetch(`${base}${path}`, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
    redirect: 'manual',
  })
  if (response.status >= 300 && response.status < 400) {
    throw new ConfigError(
      `${method} ${path} rejected HTTP ${response.status} redirect to ` +
        safePreview(response.headers.get('location') ?? '(missing location)', 300),
    )
  }
  assertFinalApiTarget(base, path, response.url, `${method} ${path}`)
  const text = await response.text()
  let json = null
  try {
    json = text ? JSON.parse(text) : null
  } catch {
    json = null
  }
  return { status: response.status, json, text, finalUrl: response.url }
}

function jsonIdentity(payload) {
  if (!payload || typeof payload !== 'object') return null
  return {
    version: typeof payload.version === 'string' ? payload.version : null,
    webVersion: typeof payload.webVersion === 'string' ? payload.webVersion : null,
    webSha: typeof payload.webSha === 'string' ? payload.webSha : null,
    webBuiltAt: typeof payload.webBuiltAt === 'string' ? payload.webBuiltAt : null,
  }
}

function validVersionIdentity(identity) {
  return Boolean(
    identity &&
      typeof identity.version === 'string' &&
      identity.version.length > 0 &&
      identity.version !== '0.0.0(unknown)' &&
      ['webVersion', 'webSha', 'webBuiltAt'].every(
        (field) =>
          typeof identity[field] === 'string' &&
          identity[field].length > 0 &&
          identity[field] !== 'unknown',
      ),
  )
}

function assertSameVersionIdentity(expected, actual, label) {
  for (const field of ['version', 'webVersion', 'webSha', 'webBuiltAt']) {
    if (actual?.[field] !== expected?.[field]) {
      throw new ConfigError(
        `${label} build identity mismatch for ${field}: ` +
          `direct=${JSON.stringify(expected?.[field] ?? null)} actual=${JSON.stringify(actual?.[field] ?? null)}`,
      )
    }
  }
}

function assertWebVersionFileMatches(identity, file, label) {
  if (!file || typeof file !== 'object' || Array.isArray(file)) {
    throw new ConfigError(`${label} /web-version.json is not a JSON object`)
  }
  const actual = {
    version: file.version,
    gitSha: file.gitSha,
    builtAt: file.builtAt,
  }
  const expected = {
    version: identity.webVersion,
    gitSha: identity.webSha,
    builtAt: identity.webBuiltAt,
  }
  for (const field of ['version', 'gitSha', 'builtAt']) {
    if (actual[field] !== expected[field]) {
      throw new ConfigError(
        `${label} /web-version.json ${field} mismatch: ` +
          `API=${JSON.stringify(expected[field] ?? null)} Web=${JSON.stringify(actual[field] ?? null)}`,
      )
    }
  }
}

async function readWebVersionFile(base, label) {
  assertLoopbackBase(base, `${label} base`)
  const path = '/web-version.json'
  const response = await fetch(new URL(path, `${base}/`), {
    headers: { Accept: 'application/json' },
    redirect: 'manual',
    cache: 'no-store',
  })
  if (response.status >= 300 && response.status < 400) {
    throw new ConfigError(
      `${label} /web-version.json rejected HTTP ${response.status} redirect to ` +
        safePreview(response.headers.get('location') ?? '(missing location)', 300),
    )
  }
  assertFinalApiTarget(base, path, response.url, `${label} /web-version.json`)
  const text = await response.text()
  if (response.status !== 200) {
    throw new ConfigError(`${label} /web-version.json failed: HTTP ${response.status} ${safePreview(text, 300)}`)
  }
  let json
  try {
    json = text ? JSON.parse(text) : null
  } catch {
    throw new ConfigError(`${label} /web-version.json is not JSON: ${safePreview(text, 300)}`)
  }
  if (!json || typeof json !== 'object' || Array.isArray(json)) {
    throw new ConfigError(`${label} /web-version.json is not a JSON object`)
  }
  return { status: response.status, json, text, finalUrl: response.url }
}

async function verifyBrowserEntryBinding({ gatewayBase, apiBase = API_BASE, staticBase = gatewayBase } = {}) {
  assertLoopbackBase(gatewayBase, 'script Web gateway')
  assertLoopbackBase(apiBase, 'API base')
  assertLoopbackBase(staticBase, 'Web static source')
  const direct = await apiCall('/api/version', { base: apiBase })
  if (direct.status !== 200 || !direct.json) {
    throw new ConfigError(`direct /api/version failed: HTTP ${direct.status} ${safePreview(direct.text, 300)}`)
  }
  const directIdentity = jsonIdentity(direct.json)
  if (!validVersionIdentity(directIdentity)) {
    throw new ConfigError(
      'direct /api/version must expose top-level version, webVersion, webSha and webBuiltAt; ' +
        `got ${JSON.stringify(directIdentity)}`,
    )
  }
  const gateway = await apiCall('/api/version', { base: gatewayBase })
  if (gateway.status !== 200 || !gateway.json) {
    throw new ConfigError(
      `script Web gateway /api/version failed: HTTP ${gateway.status} ${safePreview(gateway.text, 300)}`,
    )
  }
  const gatewayIdentity = jsonIdentity(gateway.json)
  if (!validVersionIdentity(gatewayIdentity)) {
    throw new ConfigError(
      'script Web gateway /api/version must expose top-level version, webVersion, webSha and webBuiltAt',
    )
  }
  assertSameVersionIdentity(directIdentity, gatewayIdentity, 'script Web gateway')

  const staticSource = await readWebVersionFile(staticBase, 'Web static source')
  assertWebVersionFileMatches(directIdentity, staticSource.json, 'Web static source')
  if (staticBase !== gatewayBase) {
    const gatewayStatic = await readWebVersionFile(gatewayBase, 'script Web gateway')
    assertWebVersionFileMatches(directIdentity, gatewayStatic.json, 'script Web gateway')
  }
  return {
    status: gateway.status,
    identity: directIdentity,
    gatewayIdentity,
    staticIdentity: {
      version: staticSource.json.version,
      gitSha: staticSource.json.gitSha,
      builtAt: staticSource.json.builtAt,
    },
    gatewayBase,
    apiBase,
    staticBase,
    instanceBinding: 'script-loopback-gateway->fixed-PIM_QA_API_BASE',
  }
}

async function apiOk(path, options, label) {
  const result = await apiCall(path, options)
  if (result.status < 200 || result.status >= 300) {
    throw new ConfigError(`${label} failed: HTTP ${result.status} ${safePreview(result.text, 300)}`)
  }
  return result
}

let credentialEnvReads = 0

function requireAccountEnvPresence(env = process.env) {
  const missing = []
  if (!Object.hasOwn(env, 'PIM_QA_USERNAME')) missing.push('PIM_QA_USERNAME')
  if (!Object.hasOwn(env, 'PIM_QA_PASSWORD')) missing.push('PIM_QA_PASSWORD')
  if (missing.length > 0) {
    throw new ConfigError(
      `isolated account credentials missing: ${missing.join(', ')}; ` +
        'set both PIM_QA_USERNAME and PIM_QA_PASSWORD to an authorized isolated account ' +
        '(public registration is not used)',
    )
  }
}

function readAccountEnv(env, name) {
  credentialEnvReads += 1
  return String(env[name] ?? '')
}

function resolveAccountConfig(env = process.env) {
  const username = readAccountEnv(env, 'PIM_QA_USERNAME').trim()
  const password = readAccountEnv(env, 'PIM_QA_PASSWORD')
  const missing = []
  if (!username) missing.push('PIM_QA_USERNAME')
  if (!password) missing.push('PIM_QA_PASSWORD')
  if (missing.length > 0) {
    return {
      ok: false,
      missing,
      reason:
        `isolated account credentials missing: ${missing.join(', ')}; ` +
        'set both PIM_QA_USERNAME and PIM_QA_PASSWORD to an authorized isolated account ' +
        '(public registration is not used)',
    }
  }
  return { ok: true, username, password }
}

function requireAccountConfig() {
  const account = resolveAccountConfig()
  if (!account.ok) throw new ConfigError(account.reason)
  registerSecret(account.password)
  return account
}

async function login(account) {
  registerSecret(account.password)
  const response = await apiCall('/api/v1/auth/login', {
    method: 'POST',
    body: { username: account.username, password: account.password },
  })
  if (response.status !== 200) {
    throw new ConfigError(`isolated account login failed: HTTP ${response.status} ${safePreview(response.text, 300)}`)
  }
  const data = unwrap(response.json)
  if (!data?.accessToken || typeof data.accessToken !== 'string') {
    throw new ConfigError('login response did not contain accessToken')
  }
  registerSecret(data.accessToken)
  return { username: account.username, password: account.password, token: data.accessToken }
}

async function createBook(token, name) {
  const response = await apiOk(
    '/api/v1/calendar/task-books',
    { method: 'POST', token, body: { name } },
    `create task book ${name}`,
  )
  const data = unwrap(response.json)
  if (!data?.id) throw new ConfigError(`task book response did not contain id: ${safePreview(response.text, 200)}`)
  return data.id
}

async function createTask(token, body) {
  const response = await apiOk('/api/v1/calendar/tasks', { method: 'POST', token, body }, `create task ${body.title}`)
  const data = unwrap(response.json)
  if (!data?.id) throw new ConfigError(`task response did not contain id: ${safePreview(response.text, 200)}`)
  return data
}

async function listTasks(token, { taskBookId, statuses = [], search, priority } = {}) {
  const params = new URLSearchParams()
  if (taskBookId) params.set('taskBookId', taskBookId)
  for (const status of statuses) params.append('status', status)
  if (search) params.set('search', search)
  if (priority !== undefined) params.set('priority', String(priority))
  params.set('page', '1')
  params.set('pageSize', '100')
  const response = await apiOk(`/api/v1/calendar/tasks?${params}`, { token }, 'list tasks')
  return unwrap(response.json)
}

async function prepareFixture(token) {
  const a1Name = `R04 QA A1 ${TAG}`
  const a2Name = `R04 QA A2 ${TAG}`
  const a1 = { id: await createBook(token, a1Name), name: a1Name, titles: {} }
  const a2 = { id: await createBook(token, a2Name), name: a2Name, titles: {} }

  const definitions = [
    { book: a1, key: 'needs', status: 'NEEDS-ACTION', priority: 9, count: 2, label: '待办' },
    { book: a1, key: 'inProcess', status: 'IN-PROCESS', priority: 5, count: 2, label: '进行中' },
    { book: a1, key: 'completed', status: 'COMPLETED', priority: 1, count: 1, label: '已完成' },
    { book: a1, key: 'cancelled', status: 'CANCELLED', priority: 1, count: 1, label: '已取消' },
    { book: a2, key: 'needs', status: 'NEEDS-ACTION', priority: 9, count: 1, label: '待办' },
    { book: a2, key: 'inProcess', status: 'IN-PROCESS', priority: 5, count: 1, label: '进行中' },
    { book: a2, key: 'completed', status: 'COMPLETED', priority: 1, count: 1, label: '已完成' },
  ]

  for (const definition of definitions) {
    const titles = []
    for (let index = 0; index < definition.count; index += 1) {
      const title = `${TAG} ${definition.book === a1 ? 'A1' : 'A2'} ${definition.label} ${index + 1}`
      await createTask(token, {
        title,
        status: definition.status,
        priority: definition.priority,
        taskBookId: definition.book.id,
      })
      titles.push(title)
    }
    definition.book.titles[definition.key] = titles
  }

  const a1All = await listTasks(token, { taskBookId: a1.id })
  const a1Dual = await listTasks(token, {
    taskBookId: a1.id,
    statuses: ['NEEDS-ACTION', 'IN-PROCESS'],
  })
  const a2All = await listTasks(token, { taskBookId: a2.id })

  const expected = {
    a1AllTitles: [...a1.titles.needs, ...a1.titles.inProcess, ...a1.titles.completed, ...a1.titles.cancelled],
    a1DualTitles: [...a1.titles.needs, ...a1.titles.inProcess],
    a2AllTitles: [...a2.titles.needs, ...a2.titles.inProcess, ...a2.titles.completed],
    a1AllTotal: a1All.totalCount,
    a1DualTotal: a1Dual.totalCount,
    a2AllTotal: a2All.totalCount,
  }

  if (
    expected.a1AllTotal !== 6 ||
    expected.a1DualTotal !== 4 ||
    expected.a2AllTotal !== 3 ||
    a1All.items.length !== 6 ||
    a1Dual.items.length !== 4 ||
    a2All.items.length !== 3
  ) {
    throw new ConfigError(
      `fixture totals are not deterministic: A1 all=${a1All.totalCount}/${a1All.items.length}, ` +
        `A1 dual=${a1Dual.totalCount}/${a1Dual.items.length}, A2 all=${a2All.totalCount}/${a2All.items.length}`,
    )
  }

  return {
    books: { a1, a2 },
    expected,
    searchTitle: a1.titles.needs[0],
  }
}

function contentType(path) {
  const types = {
    '.css': 'text/css; charset=utf-8',
    '.html': 'text/html; charset=utf-8',
    '.ico': 'image/x-icon',
    '.js': 'text/javascript; charset=utf-8',
    '.json': 'application/json; charset=utf-8',
    '.map': 'application/json; charset=utf-8',
    '.png': 'image/png',
    '.svg': 'image/svg+xml',
    '.webmanifest': 'application/manifest+json',
    '.woff': 'font/woff',
    '.woff2': 'font/woff2',
  }
  return types[extname(path).toLowerCase()] ?? 'application/octet-stream'
}

function proxyApi(req, res, apiBase, requestUrl) {
  const target = new URL(requestUrl, apiBase)
  const request = (target.protocol === 'https:' ? httpsRequest : httpRequest)(
    target,
    {
      method: req.method,
      headers: { ...req.headers, host: target.host },
    },
    (upstream) => {
      const status = upstream.statusCode ?? 502
      if (status >= 300 && status < 400) {
        upstream.resume()
        res.writeHead(502, {
          'content-type': 'text/plain; charset=utf-8',
          'cache-control': 'no-store',
        })
        res.end(`upstream redirect rejected: HTTP ${status}`)
        return
      }
      res.writeHead(status, upstream.headers)
      upstream.pipe(res)
    },
  )
  request.on('error', (error) => {
    if (!res.headersSent) res.writeHead(502, { 'content-type': 'text/plain; charset=utf-8' })
    res.end(`upstream error: ${safePreview(error.message, 300)}`)
  })
  req.pipe(request)
}

function proxyStatic(req, res, requestUrl, webBase) {
  if (req.method !== 'GET' && req.method !== 'HEAD') {
    res.writeHead(405, { allow: 'GET, HEAD' })
    res.end('method not allowed')
    return
  }
  const base = new URL(`${webBase}/`)
  const target = new URL(requestUrl, base)
  if (target.origin !== base.origin) {
    res.writeHead(403)
    res.end('forbidden')
    return
  }
  const request = (target.protocol === 'https:' ? httpsRequest : httpRequest)(
    target,
    {
      method: req.method,
      headers: {
        accept: req.headers.accept ?? '*/*',
        'accept-encoding': req.headers['accept-encoding'] ?? 'identity',
        'user-agent': req.headers['user-agent'] ?? 'pim-r04-qa-gateway',
        host: target.host,
      },
    },
    (upstream) => {
      const status = upstream.statusCode ?? 502
      if (status >= 300 && status < 400) {
        upstream.resume()
        res.writeHead(502, {
          'content-type': 'text/plain; charset=utf-8',
          'cache-control': 'no-store',
        })
        res.end(`static upstream redirect rejected: HTTP ${status}`)
        return
      }
      res.writeHead(status, upstream.headers)
      if (req.method === 'HEAD') {
        upstream.resume()
        res.end()
        return
      }
      upstream.pipe(res)
    },
  )
  request.on('error', (error) => {
    if (!res.headersSent) res.writeHead(502, { 'content-type': 'text/plain; charset=utf-8' })
    res.end(`static upstream error: ${safePreview(error.message, 300)}`)
  })
  request.end()
}

function serveStatic(req, res, pathname, distRoot) {
  const decoded = decodeURIComponent(pathname)
  const relative = decoded === '/' ? 'index.html' : decoded.replace(/^\/+/, '')
  const candidate = resolve(join(distRoot, relative))
  if (!candidate.startsWith(`${distRoot}${sep}`) && candidate !== distRoot) {
    res.writeHead(403)
    res.end('forbidden')
    return
  }
  let file = candidate
  if (!existsSync(file) || !statSync(file).isFile()) file = join(distRoot, 'index.html')
  if (!existsSync(file)) {
    res.writeHead(404)
    res.end('not found')
    return
  }
  res.writeHead(200, { 'content-type': contentType(file), 'cache-control': 'no-store' })
  if (req.method === 'HEAD') {
    res.end()
    return
  }
  createReadStream(file).pipe(res)
}

async function startStaticServer({ dist = DIST, apiBase = API_BASE, webBase = '' } = {}) {
  if (webBase) assertLoopbackBase(webBase, 'Web static source')
  const server = createHttpServer((req, res) => {
    const parsed = parseUrl(req.url ?? '/', STATIC_SERVER_ORIGIN)
    if (!parsed) {
      res.writeHead(400)
      res.end('bad request')
      return
    }
    if (parsed.pathname === '/api' || parsed.pathname.startsWith('/api/')) {
      proxyApi(req, res, apiBase, `${parsed.pathname}${parsed.search}`)
      return
    }
    if (webBase) {
      proxyStatic(req, res, `${parsed.pathname}${parsed.search}`, webBase)
      return
    }
    serveStatic(req, res, parsed.pathname, dist)
  })
  await new Promise((resolvePromise, rejectPromise) => {
    server.once('error', rejectPromise)
    server.listen(0, '127.0.0.1', resolvePromise)
  })
  const address = server.address()
  return {
    url: `http://127.0.0.1:${address.port}`,
    mode: webBase ? 'reused-gateway' : 'local-dist-gateway',
    close: () => new Promise((resolvePromise) => server.close(resolvePromise)),
  }
}

function waitForMainTaskResponse(page, predicate, timeout = 30000) {
  return page.waitForResponse(
    (response) => {
      if (!isMainTaskRequest(response.url())) return false
      return predicate(new URL(response.url()).searchParams)
    },
    { timeout },
  )
}

async function responseData(response) {
  const body = await response.json()
  return unwrap(body)
}

async function chipState(page, label) {
  return page.getByRole('group', { name: '任务状态筛选' }).getByRole('button', { name: label, exact: true }).getAttribute('aria-pressed')
}

async function assertVisibleTitles(page, titles, absentTitles = []) {
  for (const title of titles) {
    const locator = page.getByText(title, { exact: true })
    await locator.first().waitFor({ state: 'visible', timeout: 10000 })
    const count = await locator.count()
    if (count !== 1) throw new CaseFailure(`title appeared ${count} times: ${title}`)
  }
  for (const title of absentTitles) {
    const locator = page.getByText(title, { exact: true })
    let count = await locator.count()
    for (let attempt = 0; attempt < 20 && count > 0; attempt += 1) {
      await page.waitForTimeout(100)
      count = await locator.count()
    }
    if (count !== 0) throw new CaseFailure(`filtered title is still rendered: ${title}`)
  }
}

async function prepareBrowserEntry({
  runBrowser = RUN_BROWSER,
  webBase = WEB_BASE_INPUT,
  dist = DIST,
  apiBase = API_BASE,
} = {}) {
  if (!runBrowser) {
    return { mode: 'NOT-VERIFIED', reason: 'PIM_QA_BROWSER=0' }
  }
  if (!webBase && !existsSync(join(dist, 'index.html'))) {
    return {
      mode: 'BLOCKED',
      reason: `built Web entry not found: ${join(dist, 'index.html')}; run "npm run build"`,
    }
  }
  let server
  try {
    server = await startStaticServer({ dist, apiBase, webBase })
    const binding = await verifyBrowserEntryBinding({
      gatewayBase: server.url,
      apiBase,
      staticBase: webBase || server.url,
    })
    return {
      mode: server.mode,
      baseUrl: server.url,
      server,
      binding,
      staticSource: webBase || dist,
    }
  } catch (error) {
    if (server) await server.close().catch(() => undefined)
    throw error
  }
}

async function runBrowser(fixture, account, entry) {
  if (!RUN_BROWSER) {
    runtime.browser = 'NOT-VERIFIED'
    caseRecord('browser/execution', 'NOT-VERIFIED', 'PIM_QA_BROWSER=0')
    return
  }
  if (!entry || entry.mode === 'BLOCKED' || entry.mode === 'NOT-VERIFIED') {
    runtime.browser = 'BLOCKED'
    caseRecord('browser/execution', 'BLOCKED', entry?.reason ?? 'browser entry was not prepared')
    return
  }
  if (!entry.baseUrl || !entry.binding) {
    throw new ConfigError('browser entry is missing its bound gateway identity')
  }

  let playwright
  try {
    playwright = await import('playwright')
  } catch (error) {
    runtime.browser = 'BLOCKED'
    caseRecord('browser/execution', 'BLOCKED', `playwright unavailable: ${error.message}`)
    return
  }

  let browser
  let guardSession
  try {
    const baseUrl = entry.baseUrl
    runtime.webBase = baseUrl
    browser = await playwright.chromium.launch({
      headless: true,
      executablePath: process.env.PIM_QA_CHROMIUM_EXECUTABLE || undefined,
    })
    const context = await browser.newContext({ ...BROWSER_CONTEXT_OPTIONS })
    guardSession = createBrowserGuardSession({
      approvedOrigin: new URL(baseUrl).origin,
      entry,
    })
    const guard = guardSession.guard
    await context.route('**/*', async (route) => {
      const request = route.request()
      if (!isBrowserApiUrl(request.url())) {
        await route.continue()
        return
      }
      if (!guard.recordRequest(request.url(), request.method())) {
        await route.abort('blockedbyclient').catch(() => undefined)
        return
      }
      await route.continue()
    })
    const page = await context.newPage()
    page.setDefaultTimeout(20000)
    page.on('response', (response) => {
      const request = response.request()
      const initialUrl = initialBrowserRequestUrl(request)
      guard.recordResponse({
        url: response.url(),
        status: response.status(),
        requestUrl: initialUrl,
        method: request.method(),
        redirected: initialUrl !== request.url() || Boolean(request.redirectedFrom?.()),
      })
      const parsed = parseUrl(response.url())
      if (parsed && parsed.pathname.startsWith('/api/')) {
        requestLog.push({
          method: response.request().method(),
          path: parsed.pathname,
          query: parsed.search,
          status: response.status(),
        })
      }
    })
    const pageErrors = []
    page.on('pageerror', (error) => pageErrors.push(redact(error.message)))

    await page.goto(`${baseUrl}/login`, { waitUntil: 'domcontentloaded' })
    assertSameOrigin(baseUrl, page.url(), 'browser login navigation')
    if (new URL(page.url()).pathname !== '/login') {
      throw new ConfigError(`browser login navigation ended at unexpected path ${new URL(page.url()).pathname}`)
    }
    await page.getByLabel('用户名或邮箱').fill(account.username)
    await page.getByLabel('密码').fill(account.password)
    await Promise.all([
      page.waitForURL((url) => url.pathname === '/today' || url.pathname === '/tasks', { timeout: 30000 }),
      page.getByRole('button', { name: '登录', exact: true }).click(),
    ])
    assertSameOrigin(baseUrl, page.url(), 'browser login result')

    const initialResponse = waitForMainTaskResponse(page, (params) => params.get('taskBookId') === fixture.books.a1.id)
    await page.goto(`${baseUrl}/tasks?taskBookId=${encodeURIComponent(fixture.books.a1.id)}`, {
      waitUntil: 'domcontentloaded',
    })
    const initial = await responseData(await initialResponse)
    await page.getByText(`共 ${fixture.expected.a1AllTotal} 条`, { exact: true }).waitFor({
      state: 'visible',
      timeout: 15000,
    })

    const sequenceStart = requestLog.length
    let currentCase = 'browser/dual-status'
    try {
      const needsResponse = waitForMainTaskResponse(
        page,
        (params) => sameOrdered(queryStatusesFromParams(params), ['NEEDS-ACTION']) && params.get('taskBookId') === fixture.books.a1.id,
      )
      await page
        .getByRole('group', { name: '任务状态筛选' })
        .getByRole('button', { name: '待办', exact: true })
        .click()
      const needs = await responseData(await needsResponse)

      const dualResponse = waitForMainTaskResponse(
        page,
        (params) =>
          sameSet(queryStatusesFromParams(params), ['NEEDS-ACTION', 'IN-PROCESS']) &&
          params.get('taskBookId') === fixture.books.a1.id,
      )
      await page
        .getByRole('group', { name: '任务状态筛选' })
        .getByRole('button', { name: '进行中', exact: true })
        .click()
      const dual = await responseData(await dualResponse)
      await page.getByText(`共 ${fixture.expected.a1DualTotal} 条`, { exact: true }).waitFor({
        state: 'visible',
        timeout: 15000,
      })
      await assertVisibleTitles(page, fixture.expected.a1DualTitles, [
        ...fixture.books.a1.titles.completed,
        ...fixture.books.a1.titles.cancelled,
      ])
      const chipStates = {
        all: await chipState(page, '全部状态'),
        needs: await chipState(page, '待办'),
        inProcess: await chipState(page, '进行中'),
        completed: await chipState(page, '已完成'),
        cancelled: await chipState(page, '已取消'),
      }
      const selectedText = await page.getByText('已选 2 个状态', { exact: true }).isVisible()
      const screenshot = join(OUT, '01-dual-status.png')
      await page.screenshot({ path: screenshot, fullPage: true })
      requireCase(
        currentCase,
        needs.totalCount === 2 &&
          dual.totalCount === fixture.expected.a1DualTotal &&
          dual.items.length === fixture.expected.a1DualTitles.length &&
          sameSet(dual.items.map((item) => item.status), ['NEEDS-ACTION', 'IN-PROCESS']) &&
          dual.items.every((item) => item.taskBookId === fixture.books.a1.id) &&
          chipStates.all === 'false' &&
          chipStates.needs === 'true' &&
          chipStates.inProcess === 'true' &&
          chipStates.completed === 'false' &&
          chipStates.cancelled === 'false' &&
          selectedText,
        `statuses=${dual.items.map((item) => item.status).join(',')} total=${dual.totalCount} ` +
          `chips=${JSON.stringify(chipStates)} selectedText=${selectedText}`,
        { request: 'status=NEEDS-ACTION&status=IN-PROCESS&taskBookId=A1&pageSize=100', total: dual.totalCount, screenshot },
      )

      currentCase = 'browser/clear-status'
      const clearResponse = waitForMainTaskResponse(
        page,
        (params) => queryStatusesFromParams(params).length === 0 && params.get('taskBookId') === fixture.books.a1.id,
      )
      await page
        .getByRole('group', { name: '任务状态筛选' })
        .getByRole('button', { name: '全部状态', exact: true })
        .click()
      const cleared = await responseData(await clearResponse)
      await page.getByText(`共 ${fixture.expected.a1AllTotal} 条`, { exact: true }).waitFor({
        state: 'visible',
        timeout: 15000,
      })
      await assertVisibleTitles(page, fixture.expected.a1AllTitles)
      const clearChipStates = {
        all: await chipState(page, '全部状态'),
        needs: await chipState(page, '待办'),
        inProcess: await chipState(page, '进行中'),
        completed: await chipState(page, '已完成'),
        cancelled: await chipState(page, '已取消'),
      }
      const selectedTextAfterClear = await page.getByText(/^已选 \d+ 个状态$/).count()
      const clearScreenshot = join(OUT, '02-clear-status.png')
      await page.screenshot({ path: clearScreenshot, fullPage: true })
      requireCase(
        currentCase,
        cleared.totalCount === fixture.expected.a1AllTotal &&
          cleared.items.length === fixture.expected.a1AllTitles.length &&
          sameSet(cleared.items.map((item) => item.status), ['NEEDS-ACTION', 'IN-PROCESS', 'COMPLETED', 'CANCELLED']) &&
          clearChipStates.all === 'true' &&
          clearChipStates.needs === 'false' &&
          clearChipStates.inProcess === 'false' &&
          clearChipStates.completed === 'false' &&
          clearChipStates.cancelled === 'false' &&
          selectedTextAfterClear === 0,
        `total=${cleared.totalCount} statuses=${[...new Set(cleared.items.map((item) => item.status))].join(',')} ` +
          `chips=${JSON.stringify(clearChipStates)} selectedText=${selectedTextAfterClear}`,
        { request: 'taskBookId=A1&pageSize=100 (no status)', total: cleared.totalCount, screenshot: clearScreenshot },
      )

      const sequenceLog = requestLog.slice(sequenceStart)
      const expectedHttpSequence = [
        ['NEEDS-ACTION'],
        ['NEEDS-ACTION', 'IN-PROCESS'],
        [],
      ]
      const httpSequence = mainTaskStatusSequence(sequenceLog, fixture.books.a1.id)
      const sequenceResponses = sequenceLog.filter((entry) => isMainTaskEntry(entry, fixture.books.a1.id))
      const sequenceOk =
        sameOrdered(httpSequence, expectedHttpSequence) &&
        sequenceResponses.every((entry) => entry.status === 200)
      caseRecord(
        'browser/request-sequence',
        sequenceOk ? 'PASS' : 'FAIL',
        `HTTP response order only: ${JSON.stringify(httpSequence)}; ` +
          'DOM execution is verified separately by browser/dual-status and browser/clear-status',
        {
          expectedHttpSequence,
          observedHttpSequence: httpSequence,
          httpStatuses: sequenceResponses.map((entry) => entry.status),
          scope: 'page.on(response) HTTP order; not a browser/DOM execution substitute',
        },
      )

      currentCase = 'browser/taskbook-switch'
      const switchResponse = waitForMainTaskResponse(
        page,
        (params) =>
          params.get('taskBookId') === fixture.books.a2.id && queryStatusesFromParams(params).length === 0,
      )
      await page
        .locator('aside')
        .getByRole('button')
        .filter({ hasText: fixture.books.a2.name })
        .click()
      const switched = await responseData(await switchResponse)
      await page.waitForURL((url) => url.searchParams.get('taskBookId') === fixture.books.a2.id)
      await page.getByText(`共 ${fixture.expected.a2AllTotal} 条`, { exact: true }).waitFor({
        state: 'visible',
        timeout: 15000,
      })
      await assertVisibleTitles(page, fixture.expected.a2AllTitles, fixture.expected.a1AllTitles)
      const switchScreenshot = join(OUT, '03-taskbook-switch.png')
      await page.screenshot({ path: switchScreenshot, fullPage: true })
      requireCase(
        currentCase,
        switched.totalCount === fixture.expected.a2AllTotal &&
          switched.items.length === fixture.expected.a2AllTitles.length &&
          switched.items.every((item) => item.taskBookId === fixture.books.a2.id) &&
          new URL(page.url()).searchParams.get('taskBookId') === fixture.books.a2.id,
        `total=${switched.totalCount} urlTaskBook=${new URL(page.url()).searchParams.get('taskBookId')} ` +
          `books=${[...new Set(switched.items.map((item) => item.taskBookId))].join(',')}`,
        { request: 'taskBookId=A2&pageSize=100', total: switched.totalCount, screenshot: switchScreenshot },
      )

      if (pageErrors.length > 0) {
        caseRecord('browser/page-errors', 'FAIL', safePreview(pageErrors.join(' | '), 500))
      }
      runtime.browser = 'EXECUTED'
      runtime.initialTotal = initial.totalCount
    } catch (error) {
      const screenshot = join(OUT, `failure-${currentCase.replaceAll('/', '-')}.png`)
      try {
        await page.screenshot({ path: screenshot, fullPage: true })
      } catch {
        /* page may already be closed */
      }
      if (!(error instanceof CaseFailure)) {
        caseRecord(currentCase, 'FAIL', safePreview(error instanceof Error ? error.message : String(error), 1000), {
          screenshot,
        })
      }
      runtime.browser = 'FAILED'
      for (const name of [
        'browser/dual-status',
        'browser/clear-status',
        'browser/request-sequence',
        'browser/taskbook-switch',
      ]) {
        if (!cases.some((item) => item.name === name)) {
          caseRecord(name, 'BLOCKED', `not reached after ${currentCase} failed`)
        }
      }
    }
  } catch (error) {
    const launched = Boolean(browser)
    runtime.browser = launched ? 'FAILED' : 'BLOCKED'
    caseRecord(
      'browser/execution',
      launched ? 'FAIL' : 'BLOCKED',
      safePreview(error instanceof Error ? error.message : String(error), 1000),
    )
  } finally {
    if (guardSession) guardSession.finalize()
    if (browser) await browser.close().catch(() => undefined)
  }
}

function queryStatusesFromParams(params) {
  return params.getAll('status')
}

function parseJsonObject(text) {
  try {
    const value = JSON.parse(String(text ?? ''))
    return value && typeof value === 'object' && !Array.isArray(value) ? value : null
  } catch {
    return null
  }
}

function mcpErrorBody(raw) {
  if (raw?.data && typeof raw.data === 'object' && !Array.isArray(raw.data)) return raw.data
  return parseJsonObject(raw?.text)
}

function mcpErrorAttribution(raw) {
  const isError = raw?.isError === true
  const body = mcpErrorBody(raw)
  if (!isError || !body) return { ok: false, isError, httpStatus: null, businessCode: null }
  const explicitHttpStatus = [body.httpStatus, body.status].find((value) => Number.isInteger(value))
  const httpStatus = explicitHttpStatus ?? (body.code === 400 ? 400 : null)
  const detailsCode =
    body.details &&
    typeof body.details === 'object' &&
    !Array.isArray(body.details) &&
    Number.isInteger(body.details.code)
      ? body.details.code
      : null
  const businessCode = Number.isInteger(body.businessCode)
    ? body.businessCode
    : detailsCode ??
      (httpStatus === 400 && Number.isInteger(body.code) && body.code !== 400 ? body.code : null)
  return { ok: httpStatus === 400 && businessCode === 2057, isError, httpStatus, businessCode }
}

function evaluateMcpCase(check, raw) {
  if (!raw) return { ok: false, detail: 'no result for check' }
  if (check.expect.kind === 'schema') {
    const ok = raw.toolFound && sameOrdered(raw.properties, EXPECTED_MCP_PROPERTIES)
    return { ok, detail: `properties=${JSON.stringify(raw.properties)}` }
  }
  if (check.expect.kind === 'tasks') {
    const data = raw.data && typeof raw.data === 'object' ? raw.data : {}
    const items = Array.isArray(data.items) ? data.items : []
    const statuses = items.map((item) => item.status)
    const titles = items.map((item) => item.title)
    const ok =
      raw.isError === false &&
      data.totalCount === check.expect.totalCount &&
      items.length === check.expect.totalCount &&
      sameSet(statuses, check.expect.statuses) &&
      items.every((item) => item.taskBookId === check.expect.taskBookId) &&
      sameSet(titles, check.expect.titles) &&
      (check.expect.search === undefined || titles.every((title) => title.includes(check.expect.search))) &&
      (check.expect.priority === undefined || items.every((item) => item.priority === check.expect.priority))
    return {
      ok,
      detail:
        `isError=${raw.isError} total=${data.totalCount} items=${items.length} ` +
        `statuses=${[...new Set(statuses)].join(',')} titles=${titles.join('|')}`,
    }
  }
  if (check.expect.kind === 'error') {
    const attribution = mcpErrorAttribution(raw)
    return {
      ok: attribution.ok,
      detail:
        `isError=${attribution.isError} httpStatus=${attribution.httpStatus ?? 'missing'} ` +
        `businessCode=${attribution.businessCode ?? 'missing'}`,
      attribution: {
        isError: attribution.isError,
        httpStatus: attribution.httpStatus,
        businessCode: attribution.businessCode,
      },
    }
  }
  return { ok: false, detail: `unknown expectation ${check.expect.kind}` }
}

async function runExternalMcp(fixture, token) {
  if (!RUN_MCP) {
    runtime.externalMcp = 'NOT-VERIFIED'
    caseRecord('mcp/external-execution', 'NOT-VERIFIED', 'PIM_QA_MCP=0')
    return
  }
  const sdk = spawnSync('python3', ['-c', 'import mcp'], { encoding: 'utf8', timeout: 30000 })
  if (sdk.status !== 0) {
    runtime.externalMcp = 'NOT-VERIFIED'
    caseRecord(
      'mcp/external-execution',
      'NOT-VERIFIED',
      'official mcp SDK is not installed; run: python3 -m pip install "mcp>=1,<3"',
    )
    return
  }

  const mcpClient = await apiOk(
    '/api/v1/mcp/clients',
    { method: 'POST', token, body: { name: `r04-browser-mcp-${TAG}` } },
    'create MCP client',
  )
  const mcpData = unwrap(mcpClient.json)
  if (!mcpData?.token) throw new ConfigError('MCP client response did not contain token')
  registerSecret(mcpData.token)

  const checks = [
    {
      name: 'mcp/external-tools-schema',
      arguments: {},
      expect: { kind: 'schema' },
    },
    {
      name: 'mcp/external-dual-status-taskbook',
      arguments: {
        statuses: ['NEEDS-ACTION', 'IN-PROCESS'],
        taskBookId: fixture.books.a1.id,
        pageSize: 100,
      },
      expect: {
        kind: 'tasks',
        totalCount: 4,
        statuses: ['NEEDS-ACTION', 'IN-PROCESS'],
        taskBookId: fixture.books.a1.id,
        titles: fixture.expected.a1DualTitles,
      },
    },
    {
      name: 'mcp/external-search-passthrough',
      arguments: {
        statuses: ['NEEDS-ACTION'],
        taskBookId: fixture.books.a1.id,
        search: fixture.searchTitle,
        pageSize: 100,
      },
      expect: {
        kind: 'tasks',
        totalCount: 1,
        statuses: ['NEEDS-ACTION'],
        taskBookId: fixture.books.a1.id,
        titles: [fixture.searchTitle],
        search: fixture.searchTitle,
      },
    },
    {
      name: 'mcp/external-priority-passthrough',
      arguments: {
        statuses: ['IN-PROCESS'],
        taskBookId: fixture.books.a1.id,
        priority: 5,
        pageSize: 100,
      },
      expect: {
        kind: 'tasks',
        totalCount: 2,
        statuses: ['IN-PROCESS'],
        taskBookId: fixture.books.a1.id,
        titles: fixture.books.a1.titles.inProcess,
        priority: 5,
      },
    },
    {
      name: 'mcp/external-status-conflict',
      arguments: { status: 'NEEDS-ACTION', statuses: ['IN-PROCESS'] },
      expect: { kind: 'error' },
    },
  ]

  const config = {
    baseUrl: API_BASE,
    token: mcpData.token,
    expectedProperties: EXPECTED_MCP_PROPERTIES,
    redactionSecrets: [...redactionSecrets],
    checks: checks.map(({ name, arguments: args }) => ({ name, arguments: args })),
    timeoutSeconds: 90,
  }
  mkdirSync(join(OUT, 'mcp'), { recursive: true })
  const child = spawnSync('python3', ['-c', MCP_PY], {
    input: JSON.stringify(config),
    encoding: 'utf8',
    timeout: 120000,
    maxBuffer: 20 * 1024 * 1024,
  })
  writeJson(join(OUT, 'mcp', 'raw.json'), {
    exitCode: child.status,
    signal: child.signal,
    stderr: safePreview(child.stderr ?? '', 8000),
    stdout: safePreview(child.stdout ?? '', 200000),
  })
  let parsed
  try {
    parsed = JSON.parse(child.stdout)
  } catch (error) {
    runtime.externalMcp = 'FAILED'
    caseRecord(
      'mcp/external-execution',
      'FAIL',
      `client exited ${child.status ?? child.signal} with non-JSON output: ${error.message}; ` +
        safePreview(child.stderr ?? '', 300),
    )
    return
  }
  if (parsed.status === 'NOT-VERIFIED') {
    runtime.externalMcp = 'NOT-VERIFIED'
    caseRecord('mcp/external-execution', 'NOT-VERIFIED', parsed.reason ?? 'SDK unavailable')
    return
  }
  if (parsed.status !== 'EXECUTED') {
    runtime.externalMcp = 'FAILED'
    caseRecord('mcp/external-execution', 'FAIL', parsed.error ?? `unexpected status ${parsed.status}`)
    return
  }

  const byName = new Map((parsed.results ?? []).map((item) => [item.name, item]))
  const mcpCases = []
  for (const check of checks) {
    const rawName = check.expect.kind === 'schema' ? 'schema' : check.name
    const raw = byName.get(rawName)
    const evaluated = evaluateMcpCase(check, raw)
    const evidence =
      check.expect.kind === 'error'
        ? { arguments: check.arguments, attribution: evaluated.attribution ?? null }
        : { arguments: check.arguments, result: raw?.data ?? null }
    caseRecord(check.name, evaluated.ok ? 'PASS' : 'FAIL', evaluated.detail, evidence)
    mcpCases.push({
      name: check.name,
      status: evaluated.ok ? 'PASS' : 'FAIL',
      detail: evaluated.detail,
      ...evidence,
    })
  }
  writeJson(join(OUT, 'mcp', 'cases.json'), mcpCases)
  runtime.externalMcp = cases.some((item) => item.name.startsWith('mcp/') && item.status === 'FAIL')
    ? 'FAILED'
    : 'EXECUTED'
}

function captureProcessOutput(callback) {
  const stdout = []
  const stderr = []
  const writeStdout = process.stdout.write
  const writeStderr = process.stderr.write
  process.stdout.write = (chunk) => {
    stdout.push(String(chunk))
    return true
  }
  process.stderr.write = (chunk) => {
    stderr.push(String(chunk))
    return true
  }
  try {
    callback()
  } finally {
    process.stdout.write = writeStdout
    process.stderr.write = writeStderr
  }
  return { stdout: stdout.join(''), stderr: stderr.join('') }
}

function syntheticSecret(label) {
  return `SYN-${label}-${randomBytes(24).toString('base64url')}`
}

function checkSummarySerialization(check) {
  const dir = mkdtempSync(join(tmpdir(), 'pim-r04-summary-self-test-'))
  const syntheticPassword = syntheticSecret('PASSWORD')
  const syntheticApiToken = syntheticSecret('API-TOKEN')
  const syntheticMcpToken = syntheticSecret('MCP-TOKEN')
  const previousCaseCount = cases.length
  const syntheticSecrets = [syntheticPassword, syntheticApiToken, syntheticMcpToken]
  for (const secret of syntheticSecrets) registerSecret(secret)
  try {
    const syntheticState = {
      startedAt: runtime.startedAt,
      tag: runtime.tag,
      apiBase: runtime.apiBase,
      webBase: runtime.webBase,
      dist: runtime.dist,
      out: runtime.out,
      browser: runtime.browser,
      externalMcp: runtime.externalMcp,
      account: {
        username: 'synthetic-r04',
        password: syntheticPassword,
        token: syntheticApiToken,
      },
      mcpToken: syntheticMcpToken,
    }
    const summary = buildSummary(syntheticState, {
      finishedAt: '2026-12-13T00:00:00.000Z',
      counts: { pass: 1, fail: 0, blocked: 0, notVerified: 0 },
      result: 'PASS',
    })
    writeJson(join(dir, 'summary.json'), summary)
    writeJson(join(dir, 'fixture.json'), {
      tag: 'synthetic-r04',
      username: 'synthetic-r04',
      password: syntheticPassword,
      accessToken: syntheticApiToken,
      mcpToken: syntheticMcpToken,
    })
    writeJson(join(dir, 'cases.json'), [
      {
        name: 'self-test/synthetic',
        status: 'FAIL',
        detail: `password=${syntheticPassword}`,
        evidence: { apiToken: syntheticApiToken, mcpToken: syntheticMcpToken },
      },
    ])
    const requests = [
      {
        method: 'GET',
        path: '/api/v1/calendar/tasks',
        query: `?token=${encodeURIComponent(syntheticApiToken)}&password=${encodeURIComponent(syntheticPassword)}`,
        status: 200,
      },
    ]
    writeFileSync(
      join(dir, 'requests.jsonl'),
      `${requests.map((item) => JSON.stringify(sanitizeArtifactValue(item))).join('\n')}\n`,
      'utf8',
    )
    const output = captureProcessOutput(() => {
      log(
        `synthetic password=${syntheticPassword} api=${syntheticApiToken} mcp=${syntheticMcpToken}`,
      )
      warn(
        `synthetic password=${syntheticPassword} api=${syntheticApiToken} mcp=${syntheticMcpToken}`,
      )
      caseRecord(
        'self-test/secret-output',
        'FAIL',
        `password=${syntheticPassword} api=${syntheticApiToken} mcp=${syntheticMcpToken}`,
        {
          password: syntheticPassword,
          apiToken: syntheticApiToken,
          mcpToken: syntheticMcpToken,
        },
      )
    })
    const artifactText = ['summary.json', 'fixture.json', 'cases.json', 'requests.jsonl']
      .map((name) => readFileSync(join(dir, name), 'utf8'))
      .join('\n')
    const combined = `${artifactText}\n${output.stdout}\n${output.stderr}`
    const secrets = [syntheticPassword, syntheticApiToken, syntheticMcpToken]
    const fragments = secrets.flatMap((secret) => [
      secret.slice(0, 10),
      secret.slice(10, 20),
      secret.slice(-10),
    ])
    const leaked = secrets.filter((secret) => combined.includes(secret))
    const leakedFragments = fragments.filter((fragment) => fragment && combined.includes(fragment))
    check(
      'summary-public-allowlist',
      sameOrdered(
        Object.keys(summary),
        SUMMARY_PUBLIC_FIELDS.filter((field) => summary[field] !== undefined),
      ) &&
        !Object.hasOwn(summary, 'account') &&
        !Object.hasOwn(summary, 'mcpToken'),
      `fields=${Object.keys(summary).join(',')}`,
    )
    check(
      'summary-secret-redaction',
      leaked.length === 0 && leakedFragments.length === 0,
      `summary+fixture+cases+requests+stdout+stderr full=${leaked.length} fragments=${leakedFragments.length}`,
    )
  } finally {
    for (const secret of syntheticSecrets) redactionSecrets.delete(secret)
    cases.length = previousCaseCount
    rmSync(dir, { recursive: true, force: true })
  }
}

async function checkStaticServerOriginForm(check) {
  const dir = mkdtempSync(join(tmpdir(), 'pim-r04-static-self-test-'))
  writeFileSync(join(dir, 'index.html'), '<!doctype html><title>R04 index</title>\n', 'utf8')
  writeFileSync(join(dir, 'login.html'), '<!doctype html><title>R04 login</title>\n', 'utf8')
  mkdirSync(join(dir, 'assets'), { recursive: true })
  writeFileSync(join(dir, 'assets', 'app.js'), 'globalThis.r04SelfTest = true\n', 'utf8')
  const upstreamHits = []
  const upstream = createHttpServer((req, res) => {
    upstreamHits.push({ method: req.method, url: req.url })
    if (req.url === '/api/redirect-probe') {
      res.writeHead(302, { location: '/api/v1/redirected' })
      res.end()
      return
    }
    res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ code: 0, data: { ok: true, path: req.url } }))
  })
  await new Promise((resolvePromise, rejectPromise) => {
    upstream.once('error', rejectPromise)
    upstream.listen(0, '127.0.0.1', resolvePromise)
  })
  const upstreamAddress = upstream.address()
  let server
  try {
    server = await startStaticServer({
      dist: dir,
      apiBase: `http://127.0.0.1:${upstreamAddress.port}`,
    })
    const login = await fetch(`${server.url}/login`)
    const loginText = await login.text()
    const asset = await fetch(`${server.url}/assets/app.js`)
    const assetText = await asset.text()
    const proxied = await fetch(`${server.url}/api/v1/calendar/tasks?probe=1`)
    const proxiedText = await proxied.text()
    const rejectedRedirect = await fetch(`${server.url}/api/redirect-probe`, { redirect: 'manual' })
    const rejectedRedirectText = await rejectedRedirect.text()
    let proxiedJson = null
    try {
      proxiedJson = JSON.parse(proxiedText)
    } catch {
      proxiedJson = null
    }
    check(
      'static-origin-login',
      login.status === 200 && loginText.includes('R04 index'),
      `status=${login.status} path=/login`,
    )
    check(
      'static-origin-asset',
      asset.status === 200 &&
        assetText.includes('r04SelfTest') &&
        (asset.headers.get('content-type') ?? '').startsWith('text/javascript'),
      `status=${asset.status} type=${asset.headers.get('content-type')}`,
    )
    check(
      'static-origin-api-proxy',
      proxied.status === 200 &&
        proxiedJson?.data?.ok === true &&
        upstreamHits.filter((hit) => hit.url === '/api/v1/calendar/tasks?probe=1').length === 1,
      `status=${proxied.status} upstream=${upstreamHits.map((hit) => hit.url).join(',')} body=${safePreview(proxiedText, 80)}`,
    )
    check(
      'static-proxy-rejects-upstream-3xx',
      rejectedRedirect.status === 502 &&
        !rejectedRedirect.headers.get('location') &&
        rejectedRedirectText.includes('redirect rejected') &&
        upstreamHits.filter((hit) => hit.url === '/api/redirect-probe').length === 1,
      `status=${rejectedRedirect.status} location=${rejectedRedirect.headers.get('location') ?? 'none'} ` +
        `body=${safePreview(rejectedRedirectText, 80)}`,
    )
  } finally {
    if (server) await server.close()
    await new Promise((resolvePromise) => upstream.close(resolvePromise))
    rmSync(dir, { recursive: true, force: true })
  }
}

async function listenLoopback(server) {
  await new Promise((resolvePromise, rejectPromise) => {
    server.once('error', rejectPromise)
    server.listen(0, '127.0.0.1', resolvePromise)
  })
  return `http://127.0.0.1:${server.address().port}`
}

function secretVariants(secret) {
  return [
    secret,
    encodeURIComponent(secret),
    JSON.stringify(secret).slice(1, -1),
    Buffer.from(secret, 'utf8').toString('base64'),
    Buffer.from(secret, 'utf8').toString('base64url'),
  ].filter(Boolean)
}

function secretFragments(secret) {
  return [
    secret.slice(0, 10),
    secret.slice(10, 20),
    secret.slice(20, 30),
    secret.slice(-10),
  ].filter(Boolean)
}

function runChildProcess(args, env, timeout = 30000) {
  return new Promise((resolvePromise) => {
    const child = spawn(process.execPath, args, {
      env,
      stdio: ['ignore', 'pipe', 'pipe'],
    })
    const stdout = []
    const stderr = []
    let settled = false
    const timer = setTimeout(() => {
      if (!settled) child.kill('SIGKILL')
    }, timeout)
    child.stdout.on('data', (chunk) => stdout.push(String(chunk)))
    child.stderr.on('data', (chunk) => stderr.push(String(chunk)))
    child.once('error', (error) => {
      if (settled) return
      settled = true
      clearTimeout(timer)
      resolvePromise({ status: null, signal: null, stdout: stdout.join(''), stderr: stderr.join(''), error })
    })
    child.once('close', (code, signal) => {
      if (settled) return
      settled = true
      clearTimeout(timer)
      resolvePromise({ status: code, signal, stdout: stdout.join(''), stderr: stderr.join('') })
    })
  })
}

function writeCredentialReadCounter(dir) {
  const countFile = join(dir, 'credential-reads')
  const preload = join(dir, 'count-credential-reads.cjs')
  writeFileSync(
    preload,
    `const fs = require('node:fs')\n` +
      `const file = process.env.PIM_QA_CREDENTIAL_COUNT_FILE\n` +
      `const original = process.env\n` +
      `let reads = 0\n` +
      `fs.writeFileSync(file, '0')\n` +
      `const watched = new Set(['PIM_QA_USERNAME', 'PIM_QA_PASSWORD'])\n` +
      `const proxy = new Proxy(original, {\n` +
      `  get(target, property, receiver) {\n` +
      `    if (watched.has(property)) { reads += 1; fs.writeFileSync(file, String(reads)) }\n` +
      `    return Reflect.get(target, property, receiver)\n` +
      `  },\n` +
      `  set(target, property, value, receiver) { return Reflect.set(target, property, value, receiver) },\n` +
      `})\n` +
      `Object.defineProperty(process, 'env', { value: proxy, configurable: true, writable: true, enumerable: true })\n`,
    'utf8',
  )
  return { countFile, preload }
}

function checkBoundaryRedaction(check) {
  const dir = mkdtempSync(join(tmpdir(), 'pim-r04-boundary-self-test-'))
  const secret = `SYN-BOUNDARY-"/&?=+${randomBytes(12).toString('hex')}`
  const previousCaseCount = cases.length
  registerSecret(secret)
  try {
    const limit = 300
    const payload = `${'A'.repeat(limit - 20)}${secret}${'B'.repeat(120)}`
    const rawText = `${'C'.repeat(250)}${secret}${'D'.repeat(120)}`
    const evaluated = evaluateMcpCase(
      { name: 'synthetic/boundary', expect: { kind: 'error' } },
      { isError: true, text: JSON.stringify({ code: 400, error: rawText, details: { code: 2057 } }) },
    )
    const output = captureProcessOutput(() => {
      caseRecord('synthetic/boundary-redaction', 'FAIL', evaluated.detail, {
        preview: safePreview(payload, limit),
      })
      log(`synthetic boundary ${safePreview(payload, limit)}`)
      warn(`synthetic boundary error ${safePreview(payload, limit)}`)
    })
    mkdirSync(join(dir, 'mcp'), { recursive: true })
    writeJson(
      join(dir, 'summary.json'),
      buildSummary(
        {
          ...runtime,
          browser: safePreview(payload, limit),
          externalMcp: safePreview(payload, limit),
        },
        {
          finishedAt: '2026-12-13T00:00:00.000Z',
          counts: { pass: 0, fail: 1, blocked: 0, notVerified: 0 },
          result: 'FAIL',
        },
      ),
    )
    writeJson(join(dir, 'fixture.json'), { preview: safePreview(payload, limit) })
    writeJson(join(dir, 'mcp', 'raw.json'), {
      stdout: safePreview(payload, limit),
      stderr: safePreview(payload, limit),
    })
    writeJson(join(dir, 'cases.json'), cases)
    writeFileSync(
      join(dir, 'requests.jsonl'),
      `${JSON.stringify(sanitizeArtifactValue({ query: `token=${payload}` }))}\n`,
      'utf8',
    )
    const artifactText = ['summary.json', 'fixture.json', 'cases.json', 'requests.jsonl', 'mcp/raw.json']
      .map((name) => readFileSync(join(dir, name), 'utf8'))
      .join('\n')
    const combined = `${artifactText}\n${output.stdout}\n${output.stderr}`
    const leaked = [...secretVariants(secret), ...secretFragments(secret)].filter((value) =>
      combined.includes(value),
    )
    check(
      'diagnostic-redaction-before-truncation',
      leaked.length === 0 && combined.includes('[REDACTED]'),
      `summary+fixture+cases+requests+mcp-raw+stdout+stderr leaked=${leaked.length}`,
    )
  } finally {
    redactionSecrets.delete(secret)
    cases.length = previousCaseCount
    rmSync(dir, { recursive: true, force: true })
  }
}

function checkPythonRedaction(check) {
  const secret = `SYN-PY-"/&?=+${randomBytes(12).toString('hex')}`
  const limit = 300
  const payload = {
    secrets: [secret],
    limit,
    text: `${'A'.repeat(limit - 20)}${secret}${'B'.repeat(120)}`,
    error: `${'C'.repeat(limit - 20)}${secret}${'D'.repeat(120)}`,
  }
  const child = spawnSync('python3', ['-c', MCP_PY], {
    input: JSON.stringify(payload),
    encoding: 'utf8',
    timeout: 30000,
    env: { ...process.env, PIM_QA_MCP_REDACTION_SELFTEST: '1' },
  })
  const combined = `${child.stdout ?? ''}\n${child.stderr ?? ''}`
  const leaked = [...secretVariants(secret), ...secretFragments(secret)].filter((value) =>
    combined.includes(value),
  )
  check(
    'python-preview-redaction-boundary',
    child.status === 0 && leaked.length === 0 && combined.includes('[REDACTED]'),
    `status=${child.status} leaked=${leaked.length}`,
  )
}

async function checkNoDefaultRegistration(check) {
  const hits = []
  const server = createHttpServer((req, res) => {
    hits.push(`${req.method} ${req.url}`)
    res.writeHead(403, { 'content-type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ code: 403, message: 'synthetic no-registration server' }))
  })
  const base = await listenLoopback(server)
  const dir = mkdtempSync(join(tmpdir(), 'pim-r04-account-self-test-'))
  const env = {
    ...process.env,
    PIM_QA_API_BASE: base,
    PIM_QA_OUT: join(dir, 'out'),
    PIM_QA_BROWSER: '0',
    PIM_QA_MCP: '0',
    PIM_QA_TAG: 'r04-selftest-no-account',
  }
  delete env.PIM_QA_USERNAME
  delete env.PIM_QA_PASSWORD
  delete env.PIM_QA_WEB_BASE
  try {
    const runChild = await runChildProcess([process.argv[1]], env)
    const runHits = [...hits]
    hits.length = 0
    const checkChild = await runChildProcess([process.argv[1], '--check'], env)
    const checkHits = [...hits]
    const runText = `${runChild.stdout ?? ''}\n${runChild.stderr ?? ''}`
    const checkText = `${checkChild.stdout ?? ''}\n${checkChild.stderr ?? ''}`
    check(
      'default-account-no-registration',
      runChild.status === 2 && runHits.length === 0 && /PIM_QA_USERNAME|isolated account/i.test(runText),
      `exit=${runChild.status} requests=${JSON.stringify(runHits)}`,
    )
    check(
      'check-account-prerequisite',
      checkChild.status === 2 && checkHits.length === 0 && /PIM_QA_USERNAME|PIM_QA_PASSWORD|BLOCKED/i.test(checkText),
      `exit=${checkChild.status} requests=${JSON.stringify(checkHits)}`,
    )
  } finally {
    await new Promise((resolvePromise) => server.close(resolvePromise))
    rmSync(dir, { recursive: true, force: true })
  }
}

async function checkRedirectAndFinalTarget(check) {
  const targetHits = []
  const target = createHttpServer((req, res) => {
    targetHits.push(req.url)
    res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ code: 0, data: { ok: true } }))
  })
  const targetBase = await listenLoopback(target)
  const sourceHits = []
  const source = createHttpServer((req, res) => {
    sourceHits.push(`${req.method} ${req.url}`)
    res.writeHead(302, { location: `${targetBase}/api/v1/auth/login` })
    res.end()
  })
  const sourceBase = await listenLoopback(source)
  try {
    let redirectError = null
    try {
      await apiCall('/api/v1/auth/login', {
        method: 'POST',
        body: { username: 'synthetic', password: 'synthetic' },
        base: sourceBase,
      })
    } catch (error) {
      redirectError = error
    }
    check(
      'redirect-manual-3xx',
      targetHits.length === 0 &&
        sourceHits.length === 1 &&
        redirectError instanceof ConfigError &&
        /redirect/i.test(redirectError.message),
      `targetHits=${targetHits.length} sourceHits=${sourceHits.length} error=${redirectError?.message ?? 'none'}`,
    )
  } finally {
    await new Promise((resolvePromise) => target.close(resolvePromise))
    await new Promise((resolvePromise) => source.close(resolvePromise))
  }

  const okHits = []
  const okServer = createHttpServer((req, res) => {
    okHits.push(req.url)
    res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ version: '1.0.0-synthetic' }))
  })
  const okBase = await listenLoopback(okServer)
  try {
    const result = await apiCall('/api/version?probe=1', { base: okBase })
    check(
      'api-final-target-binding',
      result.status === 200 &&
        result.finalUrl === `${okBase}/api/version?probe=1` &&
        okHits.length === 1,
      `status=${result.status} final=${result.finalUrl ?? 'missing'} hits=${okHits.length}`,
    )
  } finally {
    await new Promise((resolvePromise) => okServer.close(resolvePromise))
  }
}

async function checkBrowserTargets(check) {
  let originError = null
  try {
    assertSameOrigin('http://127.0.0.1:3301', 'http://127.0.0.1:3302/login', 'synthetic browser')
  } catch (error) {
    originError = error
  }
  check(
    'browser-final-origin',
    sameOrigin('http://127.0.0.1:3301', 'http://127.0.0.1:3301/today') &&
      !sameOrigin('http://127.0.0.1:3301', 'http://127.0.0.1:3302/today') &&
      !sameOrigin('http://127.0.0.1:3301', 'https://evil.example/today') &&
      originError instanceof ConfigError,
    'navigation must stay on the approved Web origin',
  )
  check(
    'browser-api-proxy-binding',
    browserApiRequestApproved(
      'http://127.0.0.1:3301',
      'http://127.0.0.1:3301/api/v1/calendar/tasks',
    ) &&
      !browserApiRequestApproved(
        'http://127.0.0.1:3301',
        'http://127.0.0.1:3302/api/v1/calendar/tasks',
      ) &&
      !browserApiRequestApproved(
        'http://127.0.0.1:3301',
        'https://evil.example/api/v1/calendar/tasks',
      ),
    'browser /api requests must stay on the approved proxy origin',
  )

  const versionPayload = {
    version: '1.0.0-synthetic',
    webVersion: 'web-synthetic',
    webSha: 'abc1234',
    webBuiltAt: '2026-12-13T00:00:00Z',
  }
  const nestedPayload = {
    version: '1.0.0-synthetic',
    web: { version: 'web-synthetic', gitSha: 'abc1234' },
  }
  check(
    'web-top-level-build-identity',
    validVersionIdentity(jsonIdentity(versionPayload)) &&
      !validVersionIdentity(jsonIdentity(nestedPayload)) &&
      jsonIdentity(nestedPayload)?.webVersion === null,
    `topLevel=${JSON.stringify(jsonIdentity(versionPayload))} nested=${JSON.stringify(jsonIdentity(nestedPayload))}`,
  )
  check(
    'browser-service-workers-disabled',
    BROWSER_CONTEXT_OPTIONS.serviceWorkers === 'block',
    `serviceWorkers=${BROWSER_CONTEXT_OPTIONS.serviceWorkers}`,
  )

  const syntheticGuardCases = []
  const syntheticRuntime = { browser: 'PASS' }
  const lateSession = createBrowserGuardSession({
    approvedOrigin: 'http://127.0.0.1:3301',
    entry: {
      binding: {
        instanceBinding: 'synthetic-session->fixed-upstream',
        identity: versionPayload,
        staticIdentity: {
          version: versionPayload.webVersion,
          gitSha: versionPayload.webSha,
          builtAt: versionPayload.webBuiltAt,
        },
      },
    },
    runtimeState: syntheticRuntime,
    record: (name, status, detail, evidence) => {
      syntheticGuardCases.push({ name, status, detail, evidence })
    },
  })
  lateSession.guard.recordRequest(
    'http://127.0.0.1:3301/api/v1/calendar/tasks?taskBookId=A&pageSize=100',
  )
  lateSession.guard.recordResponse({
    url: 'http://127.0.0.1:3301/api/v1/calendar/tasks?taskBookId=A&pageSize=100',
    status: 200,
    requestUrl: 'http://127.0.0.1:3301/api/v1/calendar/tasks?taskBookId=A&pageSize=100',
  })
  const dualStatusPassed = true
  const taskBookSwitchPassed = true
  lateSession.guard.recordResponse({
    url: 'http://127.0.0.1:3302/api/v1/settings/probe',
    status: 200,
    requestUrl: 'http://127.0.0.1:3302/api/v1/settings/probe',
  })
  const lateResult = lateSession.finalize()
  const duplicateFinalize = lateSession.finalize()
  const lateGuardCases = syntheticGuardCases.filter((item) => item.name === 'browser/api-origin-guard')
  check(
    'browser-guard-late-violation-business-pass',
    dualStatusPassed &&
      taskBookSwitchPassed &&
      lateResult?.status === 'FAIL' &&
      lateResult.evidence.violationCount > 0 &&
      duplicateFinalize === null &&
      lateGuardCases.length === 1 &&
      lateGuardCases[0].status === 'FAIL' &&
      syntheticRuntime.browser === 'FAILED',
    `dual=${dualStatusPassed} switch=${taskBookSwitchPassed} guard=${lateResult?.status} duplicate=${duplicateFinalize} ` +
      `cases=${lateGuardCases.length} runtime=${syntheticRuntime.browser} ` +
      `violations=${lateResult?.evidence.violationCount ?? 0}`,
  )

  const redirectGuard = createBrowserTargetGuard('http://127.0.0.1:3301')
  const redirectRequest = 'http://127.0.0.1:3301/api/v1/calendar/tasks'
  redirectGuard.recordRequest(redirectRequest)
  redirectGuard.recordResponse({ url: redirectRequest, status: 302, requestUrl: redirectRequest })
  const redirectResult = redirectGuard.finalize()
  check(
    'browser-guard-rejects-redirect',
    redirectResult.status === 'FAIL' && redirectResult.evidence.violationCount > 0,
    `guard=${redirectResult.status} violations=${redirectResult.evidence.violationCount}`,
  )

  const reusedGuard = createBrowserTargetGuard('http://127.0.0.1:3301')
  reusedGuard.recordRequest('http://127.0.0.1:3302/api/v1/calendar/tasks')
  const reusedResult = reusedGuard.finalize()
  check(
    'browser-reused-entry-api-target',
    reusedResult.status === 'FAIL' && reusedResult.evidence.violationCount > 0,
    `guard=${reusedResult.status} violations=${reusedResult.evidence.violationCount}`,
  )

  const directHits = []
  const direct = createHttpServer((req, res) => {
    directHits.push(req.url)
    res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify(req.url === '/api/version' ? versionPayload : { code: 0, data: { ok: true } }))
  })
  const directBase = await listenLoopback(direct)
  const webVersionFile = {
    version: versionPayload.webVersion,
    gitSha: versionPayload.webSha,
    builtAt: versionPayload.webBuiltAt,
  }
  const reuseHits = []
  const reuseApiHits = []
  const reuse = createHttpServer((req, res) => {
    reuseHits.push(req.url)
    if (req.url?.startsWith('/api/')) reuseApiHits.push(req.url)
    if (req.url === '/web-version.json') {
      res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify(webVersionFile))
      return
    }
    if (req.url === '/api/version') {
      res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify(versionPayload))
      return
    }
    if (req.url === '/login') {
      res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' })
      res.end('<!doctype html><title>synthetic login</title>')
      return
    }
    res.writeHead(404)
    res.end('not found')
  })
  const reuseBase = await listenLoopback(reuse)
  const mismatch = createHttpServer((req, res) => {
    if (req.url === '/web-version.json') {
      res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({ ...webVersionFile, gitSha: 'def5678' }))
      return
    }
    res.writeHead(404)
    res.end('not found')
  })
  const mismatchBase = await listenLoopback(mismatch)
  let gateway
  let mismatchGateway
  try {
    gateway = await startStaticServer({ apiBase: directBase, webBase: reuseBase })
    const bound = await verifyBrowserEntryBinding({
      gatewayBase: gateway.url,
      apiBase: directBase,
      staticBase: reuseBase,
    })
    const probe = await fetch(`${gateway.url}/api/v1/synthetic-probe`)
    const probeText = await probe.text()
    check(
      'web-proxy-target-identity',
      bound?.status === 200 &&
        validVersionIdentity(bound.identity) &&
        reuseHits.includes('/web-version.json'),
      `status=${bound?.status} reuseHits=${reuseHits.join(',')} identity=${JSON.stringify(bound?.identity)}`,
    )
    check(
      'web-same-build-fixed-instance-binding',
      probe.status === 200 &&
        probeText.includes('"ok":true') &&
        directHits.includes('/api/v1/synthetic-probe') &&
        reuseApiHits.length === 0,
      `gatewayProbe=${probe.status} directHits=${directHits.join(',')} reuseApiHits=${reuseApiHits.length}`,
    )

    mismatchGateway = await startStaticServer({ apiBase: directBase, webBase: mismatchBase })
    let mismatchError = null
    credentialEnvReads = 0
    try {
      await verifyBrowserEntryBinding({
        gatewayBase: mismatchGateway.url,
        apiBase: directBase,
        staticBase: mismatchBase,
      })
    } catch (error) {
      mismatchError = error
    }
    check(
      'web-same-api-version-web-build-diff-before-login',
      mismatchError instanceof ConfigError &&
        /gitSha|webSha|build identity/i.test(mismatchError.message) &&
        credentialEnvReads === 0,
      `error=${mismatchError?.message ?? 'none'} credentialReads=${credentialEnvReads}`,
    )
  } finally {
    if (mismatchGateway) await mismatchGateway.close()
    if (gateway) await gateway.close()
    await new Promise((resolvePromise) => direct.close(resolvePromise))
    await new Promise((resolvePromise) => reuse.close(resolvePromise))
    await new Promise((resolvePromise) => mismatch.close(resolvePromise))
  }
}

async function checkUnboundWebEntryBeforeCredentials(check) {
  const dir = mkdtempSync(join(tmpdir(), 'pim-r04-unbound-web-self-test-'))
  const directHits = []
  const direct = createHttpServer((req, res) => {
    directHits.push(req.url)
    if (req.url === '/api/version') {
      res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
      res.end(
        JSON.stringify({
          version: '1.0.0-synthetic',
          webVersion: 'web-synthetic',
          webSha: 'abc1234',
          webBuiltAt: '2026-12-13T00:00:00Z',
        }),
      )
      return
    }
    res.writeHead(404, { 'content-type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ code: 404 }))
  })
  const directBase = await listenLoopback(direct)
  const staticHits = []
  const staticSource = createHttpServer((req, res) => {
    staticHits.push(req.url)
    if (req.url === '/login') {
      res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' })
      res.end('<!doctype html><title>synthetic login</title>')
      return
    }
    if (req.url === '/web-version.json') {
      res.writeHead(404, { 'content-type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({ code: 404 }))
      return
    }
    if (req.url?.startsWith('/api/')) {
      res.writeHead(500)
      res.end('reused upstream API must not be called')
      return
    }
    res.writeHead(404)
    res.end('not found')
  })
  const staticBase = await listenLoopback(staticSource)
  const { countFile, preload } = writeCredentialReadCounter(dir)
  const secret = syntheticSecret('UNBOUND-ACCOUNT')
  const env = {
    ...process.env,
    PIM_QA_API_BASE: directBase,
    PIM_QA_WEB_BASE: staticBase,
    PIM_QA_USERNAME: 'synthetic-r04',
    PIM_QA_PASSWORD: secret,
    PIM_QA_BROWSER: '1',
    PIM_QA_MCP: '0',
    PIM_QA_OUT: join(dir, 'out'),
    PIM_QA_TAG: 'r04-selftest-unbound-web',
    PIM_QA_CREDENTIAL_COUNT_FILE: countFile,
    NODE_OPTIONS: [process.env.NODE_OPTIONS, `--require=${preload}`].filter(Boolean).join(' '),
  }
  try {
    const child = await runChildProcess([process.argv[1]], env)
    const text = `${child.stdout ?? ''}\n${child.stderr ?? ''}`
    const credentialReads = existsSync(countFile) ? Number(readFileSync(countFile, 'utf8')) : -1
    check(
      'web-same-build-unbound-before-credentials',
      child.status === 2 &&
        credentialReads === 0 &&
        directHits.includes('/api/version') &&
        !directHits.some((url) => url.includes('/auth/')),
        `exit=${child.status} credentialReads=${credentialReads} directHits=${directHits.join(',')} ` +
          `staticHits=${staticHits.join(',')} output=${safePreview(text, 240)}`,
    )
  } finally {
    await new Promise((resolvePromise) => direct.close(resolvePromise))
    await new Promise((resolvePromise) => staticSource.close(resolvePromise))
    rmSync(dir, { recursive: true, force: true })
  }
}

async function checkBrowserRequestedEntryBlockedBeforeCredentials(check) {
  const dir = mkdtempSync(join(tmpdir(), 'pim-r04-entry-blocked-self-test-'))
  const dist = join(dir, 'dist')
  mkdirSync(dist, { recursive: true })
  let loginHits = 0
  let fixtureWrites = 0
  const hits = []
  const server = createHttpServer((req, res) => {
    const path = (req.url ?? '').split('?')[0]
    hits.push(`${req.method} ${path}`)
    if (path === '/api/v1/auth/login') {
      loginHits += 1
      res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({ code: 0, data: { accessToken: 'synthetic-entry-blocked-token' } }))
      return
    }
    if (req.method === 'POST' && path === '/api/v1/calendar/task-books') {
      fixtureWrites += 1
      res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({ code: 0, data: { id: `book-${fixtureWrites}` } }))
      return
    }
    if (req.method === 'POST' && path === '/api/v1/calendar/tasks') {
      fixtureWrites += 1
      res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({ code: 0, data: { id: `task-${fixtureWrites}` } }))
      return
    }
    if (req.method === 'GET' && path === '/api/v1/calendar/tasks') {
      res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({ code: 0, data: { items: [], totalCount: 0 } }))
      return
    }
    res.writeHead(404, { 'content-type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ code: 404 }))
  })
  const base = await listenLoopback(server)
  const { countFile, preload } = writeCredentialReadCounter(dir)
  const secret = syntheticSecret('ENTRY-BLOCKED-ACCOUNT')
  const env = {
    ...process.env,
    PIM_QA_API_BASE: base,
    PIM_QA_DIST: dist,
    PIM_QA_USERNAME: 'synthetic-r04',
    PIM_QA_PASSWORD: secret,
    PIM_QA_BROWSER: '1',
    PIM_QA_MCP: '0',
    PIM_QA_OUT: join(dir, 'out'),
    PIM_QA_TAG: 'r04-selftest-entry-blocked',
    PIM_QA_CREDENTIAL_COUNT_FILE: countFile,
    NODE_OPTIONS: [process.env.NODE_OPTIONS, `--require=${preload}`].filter(Boolean).join(' '),
  }
  delete env.PIM_QA_WEB_BASE
  try {
    const child = await runChildProcess([process.argv[1]], env)
    const text = `${child.stdout ?? ''}\n${child.stderr ?? ''}`
    const credentialReads = existsSync(countFile) ? Number(readFileSync(countFile, 'utf8')) : -1
    let summaryResult = null
    try {
      summaryResult = JSON.parse(readFileSync(join(dir, 'out', 'summary.json'), 'utf8')).result
    } catch {
      /* summary may be absent when the run fails before finalization */
    }
    check(
      'browser-requested-entry-blocked-before-credentials',
      child.status === 3 &&
        credentialReads === 0 &&
        loginHits === 0 &&
        fixtureWrites === 0 &&
        summaryResult === 'BLOCKED' &&
        /BLOCKED/.test(text),
      `exit=${child.status} credentialReads=${credentialReads} loginHits=${loginHits} ` +
        `fixtureWrites=${fixtureWrites} summary=${summaryResult} hits=${hits.join(',')} ` +
        `output=${safePreview(text, 240)}`,
    )
  } finally {
    await new Promise((resolvePromise) => server.close(resolvePromise))
    rmSync(dir, { recursive: true, force: true })
  }
}

async function runSelfTests() {
  const failures = []
  const check = (name, condition, detail) => {
    log(`${condition ? 'PASS' : 'FAIL'}  self-test/${name}  ${detail}`)
    if (!condition) failures.push(name)
  }
  check(
    'repeated-status',
    sameOrdered(queryStatuses('http://127.0.0.1/x/api/v1/calendar/tasks?status=A&status=B'), ['A', 'B']),
    'repeated status parameters preserve order',
  )
  check(
    'main-request',
    isMainTaskRequest('http://127.0.0.1/api/v1/calendar/tasks?taskBookId=b&pageSize=100') &&
      !isMainTaskRequest('http://127.0.0.1/api/v1/calendar/tasks?pageSize=100') &&
      !isMainTaskRequest('http://127.0.0.1/api/v1/calendar/tasks?taskBookId=b&pageSize=20'),
    'only task-book scoped paged requests are selected',
  )
  check(
    'redaction',
    (() => {
      registerSecret('secret-token')
      const value = redact('prefix secret-token suffix')
      redactionSecrets.delete('secret-token')
      return !value.includes('secret-token') && value.includes('[REDACTED]')
    })(),
    'configured password is replaced with [REDACTED]',
  )
  check('expected-schema', sameOrdered([...EXPECTED_MCP_PROPERTIES].sort(), EXPECTED_MCP_PROPERTIES), 'MCP get_tasks property list is sorted')
  check(
    'mcp-conflict-exact-2057',
    (() => {
      const conflictCheck = { name: 'synthetic/conflict', expect: { kind: 'error' } }
      const exact = evaluateMcpCase(conflictCheck, {
        isError: true,
        text: JSON.stringify({
          code: 400,
          error: 'HTTP 400: status and statuses conflict',
          details: { code: 2057, message: 'status and statuses cannot both be provided' },
        }),
      })
      const broad = evaluateMcpCase(conflictCheck, {
        isError: true,
        text: JSON.stringify({ code: 400, error: 'some unrelated 400' }),
      })
      const wrongBusiness = evaluateMcpCase(conflictCheck, {
        isError: true,
        text: JSON.stringify({ code: 400, error: 'HTTP 400', details: { code: 2009 } }),
      })
      const notError = evaluateMcpCase(conflictCheck, {
        isError: false,
        text: JSON.stringify({ code: 400, details: { code: 2057 } }),
      })
      return exact.ok && !broad.ok && !wrongBusiness.ok && !notError.ok
    })(),
    'only structured HTTP 400 with business code 2057 is accepted',
  )
  check(
    'request-sequence-http-order',
    (() => {
      const entries = [
        {
          method: 'GET',
          path: '/api/v1/calendar/tasks',
          query: '?taskBookId=A&pageSize=100&status=NEEDS-ACTION',
          status: 200,
        },
        {
          method: 'GET',
          path: '/api/v1/calendar/tasks',
          query: '?taskBookId=A&pageSize=20&status=COMPLETED',
          status: 500,
        },
        {
          method: 'GET',
          path: '/api/v1/calendar/tasks',
          query: '?taskBookId=A&pageSize=100&status=NEEDS-ACTION&status=IN-PROCESS',
          status: 200,
        },
        {
          method: 'GET',
          path: '/api/v1/calendar/tasks',
          query: '?taskBookId=A&pageSize=100',
          status: 200,
        },
      ]
      return sameOrdered(mainTaskStatusSequence(entries, 'A'), [
        ['NEEDS-ACTION'],
        ['NEEDS-ACTION', 'IN-PROCESS'],
        [],
      ])
    })(),
    'status -> dual -> cleared HTTP response order is recorded without claiming DOM execution',
  )
  checkSummarySerialization(check)
  await checkStaticServerOriginForm(check)
  checkBoundaryRedaction(check)
  checkPythonRedaction(check)
  await checkNoDefaultRegistration(check)
  await checkRedirectAndFinalTarget(check)
  await checkBrowserTargets(check)
  await checkUnboundWebEntryBeforeCredentials(check)
  await checkBrowserRequestedEntryBlockedBeforeCredentials(check)
  if (failures.length > 0) process.exit(1)
}

async function runCheck() {
  const report = {
    mode: 'check',
    apiBase: API_BASE,
    webBase: WEB_BASE_INPUT || null,
    dist: DIST,
    out: OUT,
    browser: 'CHECK-ONLY',
    externalMcp: 'CHECK-ONLY',
  }
  const account = resolveAccountConfig()
  report.account = account.ok
    ? 'CONFIGURED: isolated account credentials present'
    : `BLOCKED: ${account.reason}`
  if (!account.ok) report.configError = account.reason
  try {
    assertPaths()
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error)
    report.configError = report.configError ? `${report.configError}; ${message}` : message
  }
  if (!WEB_BASE_INPUT && !existsSync(join(DIST, 'index.html'))) {
    report.browser = 'BLOCKED: dist/index.html missing (run npm run build)'
  } else {
    report.browser = 'NOT-EXECUTED: prerequisites present; run without --check'
  }
  try {
    await import('playwright')
    report.playwright = 'available'
  } catch (error) {
    report.playwright = `unavailable: ${error.message}`
    report.browser = 'BLOCKED: playwright unavailable'
  }
  const sdk = spawnSync('python3', ['-c', 'import mcp'], { encoding: 'utf8', timeout: 30000 })
  report.python = spawnSync('python3', ['--version'], { encoding: 'utf8', timeout: 30000 }).stdout?.trim() || 'missing'
  report.externalMcp =
    sdk.status === 0
      ? 'NOT-VERIFIED: execution not attempted (official mcp SDK installed)'
      : 'NOT-VERIFIED: official mcp SDK missing'
  const pySyntax = spawnSync('python3', ['-c', 'import ast,sys; ast.parse(sys.stdin.read())'], {
    input: MCP_PY,
    encoding: 'utf8',
    timeout: 30000,
  })
  report.mcpClientSyntax = pySyntax.status === 0 ? 'valid' : `invalid: ${safePreview(pySyntax.stderr ?? '', 300)}`
  report.plannedCases = [
    'browser/api-origin-guard',
    'browser/dual-status',
    'browser/clear-status',
    'browser/request-sequence',
    'browser/taskbook-switch',
    'mcp/external-tools-schema',
    'mcp/external-dual-status-taskbook',
    'mcp/external-search-passthrough',
    'mcp/external-priority-passthrough',
    'mcp/external-status-conflict',
  ]
  try {
    mkdirSync(OUT, { recursive: true })
    writeJson(join(OUT, 'check.json'), report)
  } catch (error) {
    report.artifactError = error instanceof Error ? error.message : String(error)
  }
  log(JSON.stringify(report, null, 2))
  if (report.configError) process.exit(2)
}

function finalizeRun() {
  const failures = cases.filter((item) => item.status === 'FAIL')
  const blocked = cases.filter((item) => item.status === 'BLOCKED')
  const notVerified = cases.filter((item) => item.status === 'NOT-VERIFIED')
  const passed = cases.filter((item) => item.status === 'PASS')
  const summary = buildSummary(runtime, {
    finishedAt: new Date().toISOString(),
    counts: {
      pass: passed.length,
      fail: failures.length,
      blocked: blocked.length,
      notVerified: notVerified.length,
    },
    result:
      failures.length > 0
        ? 'FAIL'
        : blocked.length > 0
          ? 'BLOCKED'
          : notVerified.length > 0
            ? 'NOT-VERIFIED'
            : 'PASS',
  })
  writeJson(join(OUT, 'cases.json'), cases)
  writeJson(join(OUT, 'summary.json'), summary)
  writeFileSync(
    join(OUT, 'requests.jsonl'),
    `${requestLog.map((item) => JSON.stringify(sanitizeArtifactValue(item))).join('\n')}\n`,
    'utf8',
  )
  log('')
  log(`RESULT ${summary.result} pass=${passed.length} fail=${failures.length} blocked=${blocked.length} notVerified=${notVerified.length}`)
  if (failures.length > 0) process.exitCode = 1
  else if (blocked.length > 0) process.exitCode = ALLOW_PARTIAL ? 0 : 3
  else if (notVerified.length > 0) process.exitCode = ALLOW_PARTIAL ? 0 : 4
  return summary
}

async function run() {
  assertPaths()
  log(`R04 QA tag: ${TAG}`)
  log(`API: ${API_BASE}`)
  log(`Artifacts: ${OUT}`)

  let browserEntry
  try {
    browserEntry = await prepareBrowserEntry()
    if (RUN_BROWSER && browserEntry.mode === 'BLOCKED') {
      runtime.browser = 'BLOCKED'
      caseRecord('browser/execution', 'BLOCKED', browserEntry.reason)
      finalizeRun()
      return
    }

    requireAccountEnvPresence()
    const accountConfig = requireAccountConfig()
    const account = await login(accountConfig)
    const fixture = await prepareFixture(account.token)
    writeJson(join(OUT, 'fixture.json'), {
      tag: TAG,
      username: account.username,
      taskBooks: {
        a1: { id: fixture.books.a1.id, name: fixture.books.a1.name },
        a2: { id: fixture.books.a2.id, name: fixture.books.a2.name },
      },
      expected: fixture.expected,
    })

    await runBrowser(fixture, account, browserEntry)
    try {
      await runExternalMcp(fixture, account.token)
    } catch (error) {
      runtime.externalMcp = 'FAILED'
      caseRecord(
        'mcp/external-execution',
        'FAIL',
        safePreview(error instanceof Error ? error.message : String(error), 1000),
      )
    }

    finalizeRun()
  } finally {
    if (browserEntry?.server) await browserEntry.server.close().catch(() => undefined)
  }
}

if (HELP) {
  log(`Usage: node scripts/qa-r04-browser-mcp.mjs [--check|--self-test]

Required: PIM_QA_API_BASE pointing at an isolated loopback API and
PIM_QA_USERNAME/PIM_QA_PASSWORD for an authorized isolated account
(public registration is not used).
Build the Web first (npm run build) or set PIM_QA_WEB_BASE.
Install Chromium (npx playwright install --with-deps chromium) and the official
Python MCP SDK (python3 -m pip install "mcp>=1,<3") for full execution.
Artifacts go to PIM_QA_OUT (default: a temporary directory).`)
} else if (SELF_TEST) {
  await runSelfTests()
} else if (CHECK_ONLY) {
  await runCheck()
} else {
  try {
    await run()
  } catch (error) {
    warn(safePreview(error instanceof Error ? error.stack ?? error.message : String(error), 4000))
    process.exitCode = 2
  }
}
