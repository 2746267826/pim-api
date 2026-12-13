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
 *   reads production data.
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
 * Optional inputs
 *   PIM_QA_USERNAME / PIM_QA_PASSWORD  reuse an isolated account instead of
 *                                      registering a fresh one
 *   PIM_QA_WEB_BASE                    use an already-running Web server
 *                                      (must proxy /api to PIM_QA_API_BASE)
 *   PIM_QA_DIST                        built dist directory (default ./dist)
 *   PIM_QA_TAG                         fixture name prefix
 *   PIM_QA_CHROMIUM_EXECUTABLE         explicit Chromium binary
 *   PIM_QA_BROWSER=0                   skip browser cases
 *   PIM_QA_MCP=0                       skip external MCP cases
 *   PIM_QA_ALLOW_PARTIAL=1             exit 0 when a section is BLOCKED/NOT-VERIFIED
 *
 * Modes
 *   --check       validate inputs/dependencies and print the planned cases;
 *                 does not contact the API or launch a browser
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
import { spawnSync } from 'node:child_process'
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
const ENV_USERNAME = process.env.PIM_QA_USERNAME ?? ''
const ENV_PASSWORD = process.env.PIM_QA_PASSWORD ?? ''
const redactionSecrets = new Set()
if (ENV_PASSWORD) redactionSecrets.add(ENV_PASSWORD)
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
import json
import sys


def unwrap(text):
    try:
        value = json.loads(text)
    except Exception:
        return {"_raw": text[:4000]}
    if isinstance(value, dict) and value.get("code") == 0 and "data" in value:
        return value["data"]
    return value


async def main():
    cfg = json.load(sys.stdin)
    try:
        from mcp import ClientSession
    except Exception as exc:
        print(json.dumps({"status": "NOT-VERIFIED", "reason": "official mcp SDK unavailable: " + str(exc)[:300]}))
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
                        "text": text[:12000],
                        "data": unwrap(text),
                    })

    try:
        await asyncio.wait_for(run(), timeout=cfg.get("timeoutSeconds", 90))
    except Exception as exc:
        print(json.dumps({
            "status": "ERROR",
            "error": type(exc).__name__ + ": " + str(exc)[:500],
            "results": results,
        }, ensure_ascii=False))
        return 1

    print(json.dumps({"status": "EXECUTED", "results": results}, ensure_ascii=False))
    return 0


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
    const variants = new Set([secret, encodeURIComponent(secret), JSON.stringify(secret).slice(1, -1)])
    for (const variant of variants) {
      if (variant) text = text.split(variant).join('[REDACTED]')
    }
  }
  return text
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

function mainTaskStatusSequence(entries, taskBookId) {
  const sequence = []
  for (const entry of entries) {
    if (entry.method !== 'GET' || entry.path !== '/api/v1/calendar/tasks') continue
    const params = new URLSearchParams(entry.query ?? '')
    if (taskBookId && params.get('taskBookId') !== taskBookId) continue
    const statuses = params.getAll('status')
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
  if (parsed.searchParams.get('pageSize') !== '100') return false
  return parsed.searchParams.has('taskBookId')
}

function caseRecord(name, status, detail, evidence = {}) {
  cases.push({
    name,
    status,
    detail: redact(detail),
    evidence: sanitizeArtifactValue(evidence),
  })
  log(`${status}  ${name}  ${detail}`)
}

function requireCase(name, condition, detail, evidence = {}) {
  if (condition) {
    caseRecord(name, 'PASS', detail, evidence)
    return
  }
  caseRecord(name, 'FAIL', detail, evidence)
  throw new CaseFailure(name)
}

async function apiCall(path, { method = 'GET', token, body } = {}) {
  const headers = { Accept: 'application/json' }
  if (body !== undefined) headers['Content-Type'] = 'application/json'
  if (token) headers.Authorization = `Bearer ${token}`
  const response = await fetch(`${API_BASE}${path}`, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  const text = await response.text()
  let json = null
  try {
    json = text ? JSON.parse(text) : null
  } catch {
    json = null
  }
  return { status: response.status, json, text }
}

async function apiOk(path, options, label) {
  const result = await apiCall(path, options)
  if (result.status < 200 || result.status >= 300) {
    throw new ConfigError(`${label} failed: HTTP ${result.status} ${redact(result.text).slice(0, 300)}`)
  }
  return result
}

async function registerOrLogin() {
  if (ENV_USERNAME || ENV_PASSWORD) {
    if (!ENV_USERNAME || !ENV_PASSWORD) {
      throw new ConfigError('PIM_QA_USERNAME and PIM_QA_PASSWORD must be set together')
    }
    const login = await apiCall('/api/v1/auth/login', {
      method: 'POST',
      body: { username: ENV_USERNAME, password: ENV_PASSWORD },
    })
    if (login.status !== 200) {
      throw new ConfigError(`isolated account login failed: HTTP ${login.status} ${redact(login.text).slice(0, 300)}`)
    }
    const data = unwrap(login.json)
    if (!data?.accessToken) throw new ConfigError('login response did not contain accessToken')
    registerSecret(data.accessToken)
    return { username: ENV_USERNAME, password: ENV_PASSWORD, token: data.accessToken }
  }

  const username = `r04qa_${TAG}`.replace(/[^a-zA-Z0-9_]/g, '_').slice(0, 48)
  const password = `Qa-${randomBytes(18).toString('base64url')}`
  registerSecret(password)
  const register = await apiCall('/api/v1/auth/register', {
    method: 'POST',
    body: {
      username,
      email: `${username}@example.invalid`,
      password,
      displayName: username,
    },
  })
  if (register.status !== 201) {
    throw new ConfigError(
      `isolated registration failed: HTTP ${register.status} ${redact(register.text).slice(0, 300)}. ` +
        'Use an isolated empty database or set PIM_QA_USERNAME/PIM_QA_PASSWORD.',
    )
  }
  const data = unwrap(register.json)
  if (!data?.accessToken) throw new ConfigError('registration response did not contain accessToken')
  registerSecret(data.accessToken)
  return { username, password, token: data.accessToken }
}

async function createBook(token, name) {
  const response = await apiOk(
    '/api/v1/calendar/task-books',
    { method: 'POST', token, body: { name } },
    `create task book ${name}`,
  )
  const data = unwrap(response.json)
  if (!data?.id) throw new ConfigError(`task book response did not contain id: ${redact(response.text).slice(0, 200)}`)
  return data.id
}

async function createTask(token, body) {
  const response = await apiOk('/api/v1/calendar/tasks', { method: 'POST', token, body }, `create task ${body.title}`)
  const data = unwrap(response.json)
  if (!data?.id) throw new ConfigError(`task response did not contain id: ${redact(response.text).slice(0, 200)}`)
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
      res.writeHead(upstream.statusCode ?? 502, upstream.headers)
      upstream.pipe(res)
    },
  )
  request.on('error', (error) => {
    if (!res.headersSent) res.writeHead(502, { 'content-type': 'text/plain; charset=utf-8' })
    res.end(`upstream error: ${redact(error.message)}`)
  })
  req.pipe(request)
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

async function startStaticServer({ dist = DIST, apiBase = API_BASE } = {}) {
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
    serveStatic(req, res, parsed.pathname, dist)
  })
  await new Promise((resolvePromise, rejectPromise) => {
    server.once('error', rejectPromise)
    server.listen(0, '127.0.0.1', resolvePromise)
  })
  const address = server.address()
  return {
    url: `http://127.0.0.1:${address.port}`,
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

async function runBrowser(fixture, account) {
  if (!RUN_BROWSER) {
    runtime.browser = 'NOT-VERIFIED'
    caseRecord('browser/execution', 'NOT-VERIFIED', 'PIM_QA_BROWSER=0')
    return
  }
  if (!WEB_BASE_INPUT && !existsSync(join(DIST, 'index.html'))) {
    runtime.browser = 'BLOCKED'
    caseRecord('browser/execution', 'BLOCKED', `built Web entry not found: ${join(DIST, 'index.html')}; run "npm run build"`)
    return
  }

  let playwright
  try {
    playwright = await import('playwright')
  } catch (error) {
    runtime.browser = 'BLOCKED'
    caseRecord('browser/execution', 'BLOCKED', `playwright unavailable: ${error.message}`)
    return
  }

  let server
  let browser
  try {
    server = WEB_BASE_INPUT ? null : await startStaticServer()
    const baseUrl = WEB_BASE_INPUT || server.url
    runtime.webBase = baseUrl
    browser = await playwright.chromium.launch({
      headless: true,
      executablePath: process.env.PIM_QA_CHROMIUM_EXECUTABLE || undefined,
    })
    const context = await browser.newContext({
      viewport: { width: 1440, height: 900 },
      locale: 'zh-CN',
      timezoneId: 'Asia/Shanghai',
    })
    const page = await context.newPage()
    page.setDefaultTimeout(20000)
    page.on('response', (response) => {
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
    page.on('pageerror', (error) => pageErrors.push(error.message))

    await page.goto(`${baseUrl}/login`, { waitUntil: 'domcontentloaded' })
    await page.getByLabel('用户名或邮箱').fill(account.username)
    await page.getByLabel('密码').fill(account.password)
    await Promise.all([
      page.waitForURL((url) => url.pathname === '/today' || url.pathname === '/tasks', { timeout: 30000 }),
      page.getByRole('button', { name: '登录', exact: true }).click(),
    ])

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
      const sequenceResponses = sequenceLog.filter((entry) => {
        if (entry.method !== 'GET' || entry.path !== '/api/v1/calendar/tasks') return false
        return new URLSearchParams(entry.query ?? '').get('taskBookId') === fixture.books.a1.id
      })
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
        caseRecord('browser/page-errors', 'FAIL', pageErrors.join(' | ').slice(0, 500))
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
        caseRecord(currentCase, 'FAIL', error instanceof Error ? error.message : String(error), { screenshot })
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
    caseRecord('browser/execution', launched ? 'FAIL' : 'BLOCKED', error instanceof Error ? error.message : String(error))
  } finally {
    if (browser) await browser.close().catch(() => undefined)
    if (server) await server.close()
  }
}

function queryStatusesFromParams(params) {
  return params.getAll('status')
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
    const ok = raw.isError === true && /(?:2057|"code"\s*:\s*400|\b400\b)/.test(String(raw.text))
    return { ok, detail: `isError=${raw.isError} text=${String(raw.text).slice(0, 300)}` }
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
    stderr: redact(child.stderr ?? '').slice(0, 8000),
    stdout: redact(child.stdout ?? '').slice(0, 200000),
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
        redact(child.stderr ?? '').slice(0, 300),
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
    caseRecord(check.name, evaluated.ok ? 'PASS' : 'FAIL', evaluated.detail, {
      arguments: check.arguments,
      result: raw?.data ?? null,
    })
    mcpCases.push({
      name: check.name,
      status: evaluated.ok ? 'PASS' : 'FAIL',
      detail: evaluated.detail,
      arguments: check.arguments,
      result: raw?.data ?? null,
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
        upstreamHits.length === 1 &&
        upstreamHits[0].url === '/api/v1/calendar/tasks?probe=1',
      `status=${proxied.status} upstream=${upstreamHits.map((hit) => hit.url).join(',')} body=${proxiedText.slice(0, 80)}`,
    )
  } finally {
    if (server) await server.close()
    await new Promise((resolvePromise) => upstream.close(resolvePromise))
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
      !isMainTaskRequest('http://127.0.0.1/api/v1/calendar/tasks?pageSize=100'),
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
  try {
    assertPaths()
  } catch (error) {
    report.configError = error instanceof Error ? error.message : String(error)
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
  report.mcpClientSyntax = pySyntax.status === 0 ? 'valid' : `invalid: ${(pySyntax.stderr ?? '').slice(0, 300)}`
  report.plannedCases = [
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

async function run() {
  assertPaths()
  log(`R04 QA tag: ${TAG}`)
  log(`API: ${API_BASE}`)
  log(`Artifacts: ${OUT}`)

  const account = await registerOrLogin()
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

  await runBrowser(fixture, account)
  try {
    await runExternalMcp(fixture, account.token)
  } catch (error) {
    runtime.externalMcp = 'FAILED'
    caseRecord('mcp/external-execution', 'FAIL', error instanceof Error ? error.message : String(error))
  }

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
}

if (HELP) {
  log(`Usage: node scripts/qa-r04-browser-mcp.mjs [--check|--self-test]

Required: PIM_QA_API_BASE pointing at an isolated loopback API.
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
    warn(redact(error instanceof Error ? error.stack ?? error.message : String(error)))
    process.exitCode = 2
  }
}
