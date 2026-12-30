import { execFile } from 'node:child_process'
import { existsSync, statSync } from 'node:fs'
import type { Stats } from 'node:fs'
import { mkdtemp, readFile, rm, stat } from 'node:fs/promises'
import { createServer } from 'node:http'
import type { AddressInfo } from 'node:net'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, extname, join, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'
import { chromium, type Route } from 'playwright'
import { expect, it } from 'vitest'
import { STORAGE_KEYS } from '@/lib/storage'

const browserPath = [chromium.executablePath(), '/usr/bin/google-chrome'].find(existsSync)
const adminId = '11111111-1111-4111-8111-111111111111'
const modelId = '22222222-2222-4222-8222-222222222222'
const initialRevision = '33333333-3333-4333-8333-333333333333'
const blankSavedRevision = '44444444-4444-4444-8444-444444444444'
const rotatedRevision = '55555555-5555-4555-8555-555555555555'
const oldSecret = 'j07-old-synthetic-credential-4e9a'
const oldCiphertext = 'CfDJ8-j07-synthetic-ciphertext-7a2c'
const newSecret = 'j07-new-synthetic-credential-b83f'
const newCiphertext = 'CfDJ8-j07-synthetic-rotated-ciphertext-9f3d'
const syntheticCookieName = 'j07-surface-cookie'
const syntheticCookieValue = 'j07-surface-cookie-value'
const initialEndpoint = 'https://j07-initial.invalid/v1/'
const rotatedEndpoint = 'https://j07-rotated.invalid/v1'
const endpointMessage = 'API 地址已变化，必须重新输入 API Key；不会沿用旧地址的凭据。'
const secretNames = ['oldPlain', 'oldCipher', 'newPlain', 'newCipher'] as const

type SecretName = typeof secretNames[number]
type SecretHits = Record<SecretName, boolean>
type HeaderSource = {
  headers(): Record<string, string> | Promise<Record<string, string>>
  allHeaders(): Promise<Record<string, string>>
}
type HeaderRead = { text: string; failed: boolean }
type FixtureSecretKind = 'old' | 'new'
type SecretSurface = {
  url: SecretHits
  query: SecretHits
  headers: SecretHits
  body: SecretHits
  full: SecretHits
}
type RequestAudit = {
  stage: string
  method: string
  path: string
  hasQuery: boolean
  resourceType: string
  hits: SecretSurface
  headersFailed: boolean
  sawSyntheticCookie: boolean
  topLevelApiKeyIsNewPlain: boolean
  newPlainOutsideTopLevelApiKey: boolean
  blockedReason: string | null
}
type StaticRequest = { method: string; path: string }
type BlockedRequest = { stage: string; method: string; path: string; reason: string }
type ListRead = { stage: string; revision: string; secretKind: FixtureSecretKind }
type PutResponse = { stage: string; revision: string; secretKind: FixtureSecretKind }
type SaveRequestAudit = {
  path: string
  apiKeyWasNull: boolean
  apiKeyWasRotated: boolean
  expectedRevision: string | null
  baseUrl: string | null
}
type FixtureModel = {
  id: string
  revision: string
  name: string
  baseUrl: string
  model: string
  enabled: boolean
  capabilities: string[]
  hasApiKey: boolean
  timeoutSeconds: number
  maxOutputTokens: number
  createdAt: string
  updatedAt: string
  apiKey: string
  apiKeySecret: string
}
type SavedBody = Record<string, unknown>

const secrets: Record<SecretName, string> = {
  oldPlain: oldSecret,
  oldCipher: oldCiphertext,
  newPlain: newSecret,
  newCipher: newCiphertext,
}

const hitsFor = (text: string): SecretHits => ({
  oldPlain: text.includes(secrets.oldPlain),
  oldCipher: text.includes(secrets.oldCipher),
  newPlain: text.includes(secrets.newPlain),
  newCipher: text.includes(secrets.newCipher),
})

const containsSecret = (text: string) => secretNames.some(name => text.includes(secrets[name]))
const secretNamesIn = (text: string) => secretNames.filter(name => text.includes(secrets[name]))

const redactPath = (path: string) => {
  let decoded = path
  try {
    decoded = decodeURIComponent(path)
  } catch {
    decoded = path
  }
  return containsSecret(path) || containsSecret(decoded) ? '[redacted-path]' : path
}

const hasTopLevelNewPlain = (body: string) => {
  try {
    const parsed = JSON.parse(body) as Record<string, unknown>
    return parsed.apiKey === newSecret
  } catch {
    return false
  }
}

const hasNewPlainOutsideTopLevelApiKey = (body: string) => {
  if (!body.includes(newSecret)) return false
  try {
    const parsed = JSON.parse(body) as Record<string, unknown>
    const { apiKey, ...rest } = parsed
    return apiKey !== newSecret || JSON.stringify(rest).includes(newSecret)
  } catch {
    return true
  }
}

const readCompleteRequestHeaders = async (request: HeaderSource): Promise<HeaderRead> => {
  try {
    const headers = await request.allHeaders()
    return {
      text: Object.entries(headers).map(([key, value]) => `${key}: ${value}`).join('\n'),
      failed: false,
    }
  } catch {
    return { text: '', failed: true }
  }
}

const contentType = (path: string) => {
  switch (extname(path).toLowerCase()) {
    case '.html': return 'text/html; charset=utf-8'
    case '.js': return 'text/javascript; charset=utf-8'
    case '.css': return 'text/css; charset=utf-8'
    case '.json': return 'application/json; charset=utf-8'
    case '.svg': return 'image/svg+xml'
    case '.png': return 'image/png'
    case '.ico': return 'image/x-icon'
    case '.woff': return 'font/woff'
    case '.woff2': return 'font/woff2'
    case '.ttf': return 'font/ttf'
    case '.map': return 'application/json; charset=utf-8'
    default: return 'application/octet-stream'
  }
}

it.skipIf(!browserPath)('J07 请求审计读取完整 HTTP 头，Cookie 安全表面不可漏检', async () => {
  const server = createServer((request, response) => {
    if (request.url === '/j07-header-control') {
      response.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' })
      response.end('<!doctype html><title>J07 header control</title>')
      return
    }
    response.writeHead(204, { 'cache-control': 'no-store' }).end()
  })
  let browser: Awaited<ReturnType<typeof chromium.launch>> | undefined
  try {
    await new Promise<void>((resolveListen, rejectListen) => {
      server.once('error', rejectListen)
      server.listen(0, '127.0.0.1', () => {
        server.off('error', rejectListen)
        resolveListen()
      })
    })
    const address = server.address()
    if (!address || typeof address === 'string') throw new Error('J07 header control server did not bind to a TCP port')
    const origin = `http://127.0.0.1:${(address as AddressInfo).port}`

    browser = await chromium.launch({ executablePath: browserPath })
    const context = await browser.newContext({ serviceWorkers: 'block' })
    try {
      await context.addCookies([{
        name: syntheticCookieName,
        value: syntheticCookieValue,
        url: origin + '/',
        httpOnly: true,
        secure: false,
        sameSite: 'Lax',
      }])
      let observe!: (value: {
        partial: Record<string, string>
        complete: Record<string, string>
        read: HeaderRead
      }) => void
      const observed = new Promise<{
        partial: Record<string, string>
        complete: Record<string, string>
        read: HeaderRead
      }>(resolveObserved => {
        observe = resolveObserved
      })
      // Observe an unrouted request: with routes installed Playwright may fold
      // security headers into the provisional set. request.headers() is the
      // API the audited implementation used, so the omission is demonstrated
      // on the same request shape without any route interception.
      context.on('request', request => {
        if (!request.url().endsWith('/j07-header-probe')) return
        const partial = request.headers()
        void request.allHeaders().then(complete => {
          void readCompleteRequestHeaders(request).then(read => {
            observe({ partial, complete, read })
          })
        })
      })
      const page = await context.newPage()
      await page.goto(origin + '/j07-header-control')
      await page.evaluate(() => fetch('/j07-header-probe', {
        headers: { authorization: 'Bearer j07-header-control-auth' },
      }))
      const { partial, complete, read } = await observed
      const headerText = (headers: Record<string, string>) =>
        Object.entries(headers).map(([key, value]) => `${key}: ${value}`).join('\n')

      expect(partial.cookie).toBeUndefined()
      expect(complete.cookie).toBe(`${syntheticCookieName}=${syntheticCookieValue}`)
      expect(read.failed).toBe(false)
      // The legacy audit over request.headers() misses the Cookie surface entirely.
      expect(headerText(partial).includes(syntheticCookieValue)).toBe(false)
      // The complete-header audit must catch what the legacy audit omits.
      expect(read.text.includes(syntheticCookieValue)).toBe(true)

      const failedClosed = await readCompleteRequestHeaders({
        headers: async () => ({ 'x-j07-control': 'partial-only' }),
        allHeaders: async () => {
          throw new Error('synthetic allHeaders failure')
        },
      })
      expect(failedClosed).toEqual({ text: '', failed: true })
    } finally {
      await context.close()
    }
  } finally {
    if (browser) await browser.close()
    await new Promise<void>((resolveClose, rejectClose) => {
      server.close(error => error ? rejectClose(error) : resolveClose())
    })
  }
}, 60_000)

// Serve the production bundle from a proxy-free loopback static server. Never use
// vite preview here: vite.config.ts proxies /api to PIM_API_TARGET.
it.skipIf(!browserPath)('J07 API Key 输入不回显，留空保留旧值，地址变化前强制重填且只保存一次', async () => {
  const outDir = await mkdtemp(join(tmpdir(), 'j07-browser-'))
  const root = fileURLToPath(new URL('../../../', import.meta.url))
  const vitePackage = createRequire(import.meta.url).resolve('vite/package.json')
  const staticRequests: StaticRequest[] = []
  const spaRoutes = new Set(['/', '/settings/ai', '/settings/ai/'])
  const knownStaticPaths = new Set(['/web-version.json', '/favicon.ico', '/robots.txt'])
  let server: ReturnType<typeof createServer> | undefined
  try {
    // Both the JSX transform and React's conditional exports must use production mode.
    // Running the build inside Vitest inherits its test-mode JSX runtime.
    await promisify(execFile)(process.execPath, [join(dirname(vitePackage), 'bin/vite.js'),
      'build', '--mode', 'production', '--outDir', outDir, '--logLevel', 'error'],
    { cwd: root, env: { ...process.env, NODE_ENV: 'production' } })

    server = createServer(async (request, response) => {
      const method = request.method ?? 'GET'
      const url = new URL(request.url ?? '/', 'http://127.0.0.1')
      staticRequests.push({ method, path: redactPath(url.pathname) })
      if (method !== 'GET' && method !== 'HEAD') {
        response.writeHead(405).end()
        return
      }
      let decoded: string
      try {
        decoded = decodeURIComponent(url.pathname)
      } catch {
        response.writeHead(400).end()
        return
      }
      if (decoded.split(/[\\/]/).includes('..')) {
        response.writeHead(403).end()
        return
      }
      let filePath = resolve(outDir, decoded.replace(/^\/+/, ''))
      if (filePath !== outDir && !filePath.startsWith(outDir + sep)) {
        response.writeHead(403).end()
        return
      }
      let fileStat: Stats | undefined
      try {
        fileStat = await stat(filePath)
      } catch {
        fileStat = undefined
      }
      if (!fileStat?.isFile() && spaRoutes.has(url.pathname)) {
        filePath = join(outDir, 'index.html')
        try {
          fileStat = await stat(filePath)
        } catch {
          fileStat = undefined
        }
      }
      if (!fileStat?.isFile()) {
        response.writeHead(404).end()
        return
      }
      try {
        const body = await readFile(filePath)
        response.writeHead(200, {
          'content-type': contentType(filePath),
          'content-length': body.byteLength,
          'cache-control': 'no-store',
        })
        if (method === 'HEAD') response.end()
        else response.end(body)
      } catch {
        response.writeHead(500).end()
      }
    })
    await new Promise<void>((resolveListen, rejectListen) => {
      server!.once('error', rejectListen)
      server!.listen(0, '127.0.0.1', () => {
        server!.off('error', rejectListen)
        resolveListen()
      })
    })
    const address = server.address()
    if (!address || typeof address === 'string') throw new Error('J07 static server did not bind to a TCP port')
    const origin = `http://127.0.0.1:${(address as AddressInfo).port}`

    const filePathFor = (pathname: string): string | null => {
      let decoded: string
      try {
        decoded = decodeURIComponent(pathname)
      } catch {
        return null
      }
      if (decoded.split(/[\\/]/).includes('..')) return null
      const filePath = resolve(outDir, decoded.replace(/^\/+/, ''))
      if (filePath !== outDir && !filePath.startsWith(outDir + sep)) return null
      try {
        return statSync(filePath).isFile() ? filePath : null
      } catch {
        return null
      }
    }
    const allowedStatic = (pathname: string) =>
      spaRoutes.has(pathname) || knownStaticPaths.has(pathname) || filePathFor(pathname) !== null

    const traversal = await fetch(origin + '/%2e%2e/%2e%2e/etc/passwd')
    expect([403, 404]).toContain(traversal.status)
    const postStatic = await fetch(origin + '/settings/ai', { method: 'POST' })
    expect(postStatic.status).toBe(405)

    const browser = await chromium.launch({ executablePath: browserPath })
    try {
      const context = await browser.newContext({ serviceWorkers: 'block' })
      try {
        await context.addCookies([{
          name: syntheticCookieName,
          value: syntheticCookieValue,
          url: origin + '/',
          httpOnly: true,
          secure: false,
          sameSite: 'Lax',
        }])
        let stage = 'boot'
        const requestAudits: RequestAudit[] = []
        const blockedRequests: BlockedRequest[] = []
        const listReads: ListRead[] = []
        const putResponses: PutResponse[] = []
        const saveRequests: SaveRequestAudit[] = []
        const consoleSecretNames: SecretName[] = []
        const pageErrorSecretNames: SecretName[] = []
        let pageErrorCount = 0
        let fixtureSecretKind: FixtureSecretKind = 'old'
        let model: FixtureModel = {
          id: modelId,
          revision: initialRevision,
          name: 'J07 合成模型',
          baseUrl: initialEndpoint,
          model: 'j07-synthetic-model',
          enabled: true,
          capabilities: ['Text'],
          hasApiKey: true,
          timeoutSeconds: 60,
          maxOutputTokens: 1024,
          createdAt: '2026-12-13T00:00:00Z',
          updatedAt: '2026-12-13T00:00:00Z',
          // Extra fields simulate a leaky server response. The UI must neither render nor persist them.
          apiKey: oldSecret,
          apiKeySecret: oldCiphertext,
        }
        const settings = {
          revision: initialRevision,
          enabled: true,
          textModelId: modelId,
          visionModelId: null,
          transcriptionModelId: null,
        }

        const fulfillApi = async (route: Route, method: string, pathname: string, bodyText: string): Promise<boolean> => {
          const ok = (data: unknown) => route.fulfill({ json: { code: 0, data, message: 'success' } })
          switch (pathname) {
            case '/api/setup/status':
              if (method !== 'GET') return false
              await ok({ needsSetup: false })
              return true
            case '/api/v1/auth/me':
              if (method !== 'GET') return false
              await ok({ id: adminId, role: 'admin', username: 'j07-admin', displayName: 'J07 Admin' })
              return true
            case '/api/version':
              if (method !== 'GET') return false
              await route.fulfill({ json: { version: 'j07-fixture' } })
              return true
            case '/api/v1/status/summary':
              if (method !== 'GET') return false
              await ok({ status: 0, label: '正常', checkedAt: '2026-12-13T00:00:00Z' })
              return true
            case '/api/v1/ai/models':
              if (method !== 'GET') return false
              listReads.push({ stage, revision: model.revision, secretKind: fixtureSecretKind })
              await ok([model])
              return true
            case `/api/v1/ai/models/${modelId}`:
              if (method === 'GET') {
                await ok(model)
                return true
              }
              if (method !== 'PUT') return false
              {
                let body: SavedBody
                try {
                  body = JSON.parse(bodyText) as SavedBody
                } catch {
                  return false
                }
                saveRequests.push({
                  path: pathname,
                  apiKeyWasNull: body.apiKey === null,
                  apiKeyWasRotated: body.apiKey === newSecret,
                  expectedRevision: typeof body.expectedRevision === 'string' ? body.expectedRevision : null,
                  baseUrl: typeof body.baseUrl === 'string' ? body.baseUrl : null,
                })
                const submittedBaseUrl = String(body.baseUrl ?? '')
                const normalizedBaseUrl = submittedBaseUrl.replace(/\/+$/, '') + '/'
                if (body.apiKey === null) {
                  fixtureSecretKind = 'old'
                  model = {
                    ...model,
                    baseUrl: normalizedBaseUrl,
                    revision: blankSavedRevision,
                    updatedAt: '2026-12-13T00:02:00Z',
                    apiKey: oldSecret,
                    apiKeySecret: oldCiphertext,
                  }
                } else if (body.apiKey === newSecret) {
                  fixtureSecretKind = 'new'
                  model = {
                    ...model,
                    baseUrl: normalizedBaseUrl,
                    revision: rotatedRevision,
                    updatedAt: '2026-12-13T00:05:00Z',
                    apiKey: newSecret,
                    apiKeySecret: newCiphertext,
                  }
                } else {
                  return false
                }
                putResponses.push({ stage, revision: model.revision, secretKind: fixtureSecretKind })
                await ok(model)
                return true
              }
            case '/api/v1/ai/model-settings':
              if (method !== 'GET') return false
              await ok(settings)
              return true
            case '/api/v1/ai/connections':
              if (method !== 'GET') return false
              await ok([])
              return true
            case '/api/v1/ai/models/connection-tests/latest':
              if (method !== 'GET') return false
              await ok([])
              return true
            case '/api/v1/calendar/calendars':
            case '/api/v1/calendar/task-books':
              if (method !== 'GET') return false
              await ok([])
              return true
            case '/api/v1/notifications/stream':
              if (method !== 'GET') return false
              // AppShell 在登录后自动建立应用级 SSE；返回带长重试间隔的流，
              // 避免测试期间重复重连，同时保留所有 API 请求审计与阻断断言。
              await route.fulfill({
                status: 200,
                contentType: 'text/event-stream',
                body: 'retry: 60000\n\n',
              })
              return true
            default:
              return false
          }
        }

        await context.route('**/*', async route => {
          const request = route.request()
          const url = new URL(request.url())
          const method = request.method()
          const urlText = request.url()
          const headerRead = await readCompleteRequestHeaders(request)
          const headersText = headerRead.text
          let bodyText = ''
          try {
            bodyText = request.postData() ?? ''
          } catch {
            bodyText = ''
          }
          if (!bodyText) {
            try {
              bodyText = request.postDataBuffer()?.toString('utf8') ?? ''
            } catch {
              bodyText = ''
            }
          }
          const fullText = [urlText, headersText, bodyText].join('\n')
          const audit: RequestAudit = {
            stage,
            method,
            path: redactPath(url.pathname),
            hasQuery: url.search.length > 0,
            resourceType: request.resourceType(),
            hits: {
              url: hitsFor(urlText),
              query: hitsFor(url.search),
              headers: hitsFor(headersText),
              body: hitsFor(bodyText),
              full: hitsFor(fullText),
            },
            headersFailed: headerRead.failed,
            sawSyntheticCookie: headersText.includes(`${syntheticCookieName}=${syntheticCookieValue}`),
            topLevelApiKeyIsNewPlain: hasTopLevelNewPlain(bodyText),
            newPlainOutsideTopLevelApiKey: hasNewPlainOutsideTopLevelApiKey(bodyText),
            blockedReason: null,
          }
          requestAudits.push(audit)
          const abort = (reason: string) => {
            audit.blockedReason = reason
            blockedRequests.push({ stage: audit.stage, method, path: audit.path, reason })
            return route.abort('blockedbyclient')
          }
          if (headerRead.failed) return abort('headers-unavailable')
          if (url.origin !== origin) return abort('external')
          if (url.pathname === '/api' || url.pathname.startsWith('/api/')) {
            if (await fulfillApi(route, method, url.pathname, bodyText)) return
            return abort('unmatched-api')
          }
          if (method !== 'GET' && method !== 'HEAD') return abort('non-static-method')
          if (!allowedStatic(url.pathname)) return abort('unknown-static')
          return route.continue()
        })

        const page = await context.newPage()
        page.on('console', message => consoleSecretNames.push(...secretNamesIn(message.text())))
        page.on('pageerror', error => {
          pageErrorCount += 1
          pageErrorSecretNames.push(...secretNamesIn(error.message))
        })

        const assertNoSecretAtRest = async (stageName: string) => {
          const snapshot = await page.evaluate(() => ({
            html: document.documentElement.outerHTML,
            renderedText: document.body.innerText,
            textContent: document.body.textContent ?? '',
            inputValues: Array.from(document.querySelectorAll('input, textarea'))
              .map(element => (element as HTMLInputElement | HTMLTextAreaElement).value).join('\n'),
            url: location.href,
            localStorage: JSON.stringify({ ...localStorage }),
            sessionStorage: JSON.stringify({ ...sessionStorage }),
          }))
          const aria = await page.locator('body').ariaSnapshot()
          const cookies = (await context.cookies()).map(cookie => ({
            name: cookie.name,
            value: cookie.value,
            domain: cookie.domain,
            path: cookie.path,
            expires: cookie.expires,
            httpOnly: cookie.httpOnly,
            secure: cookie.secure,
            sameSite: cookie.sameSite,
          }))
          const serialized = JSON.stringify({ ...snapshot, cookies, aria })
          for (const secret of Object.values(secrets)) {
            expect(serialized.includes(secret), `${stageName} leaked a synthetic credential`).toBe(false)
          }
          expect(cookies.some(cookie => cookie.name === syntheticCookieName && cookie.value === syntheticCookieValue),
            `${stageName} did not read the synthetic Cookie surface`).toBe(true)
          expect(cookies.some(cookie => cookie.name === syntheticCookieName && cookie.httpOnly),
            `${stageName} did not read Cookie security attributes`).toBe(true)
        }

        await page.addInitScript(({ keys, token }) => {
          localStorage.setItem(keys.accessToken, token)
        }, { keys: STORAGE_KEYS, token: 'j07-synthetic-session-token' })

        await page.goto(origin + '/settings/ai')
        await page.getByRole('heading', { name: 'AI 设置', exact: true }).waitFor()
        stage = 'list'
        const editButton = page.getByRole('button', { name: `编辑 ${model.name}` })
        await editButton.waitFor()
        await assertNoSecretAtRest('列表')

        stage = 'open-editor'
        await editButton.click()
        const dialog = page.getByRole('dialog')
        await dialog.getByRole('heading', { name: '编辑模型', exact: true }).waitFor()
        const keyInput = dialog.locator('#ai-model-key')
        expect(await keyInput.inputValue()).toBe('')
        expect(await keyInput.getAttribute('type')).toBe('password')
        await dialog.getByText('API Key（已保存）', { exact: true }).waitFor()
        await assertNoSecretAtRest('编辑框')

        stage = 'blank-save'
        const savesBeforeUnchanged = saveRequests.length
        await dialog.getByRole('button', { name: '保存模型' }).click()
        await expect.poll(() => saveRequests.length).toBe(savesBeforeUnchanged + 1)
        const unchanged = saveRequests[savesBeforeUnchanged]!
        expect(unchanged.path).toBe(`/api/v1/ai/models/${modelId}`)
        expect(unchanged.apiKeyWasNull).toBe(true)
        expect(unchanged.apiKeyWasRotated).toBe(false)
        expect(unchanged.expectedRevision).toBe(initialRevision)
        expect(unchanged.baseUrl).toBe(initialEndpoint)
        await page.getByRole('dialog').waitFor({ state: 'detached' })
        await expect.poll(() => listReads.find(read => read.stage === 'blank-save'), { timeout: 5_000 })
          .toMatchObject({ revision: blankSavedRevision, secretKind: 'old' })
        expect(putResponses).toHaveLength(1)
        expect(putResponses[0]).toMatchObject({ stage: 'blank-save', revision: blankSavedRevision, secretKind: 'old' })

        stage = 'changed-endpoint'
        await page.getByRole('button', { name: `编辑 ${model.name}` }).waitFor()
        await page.getByRole('button', { name: `编辑 ${model.name}` }).click()
        const movedDialog = page.getByRole('dialog')
        await movedDialog.waitFor()
        const movedKey = movedDialog.locator('#ai-model-key')
        expect(await movedKey.inputValue()).toBe('')
        await assertNoSecretAtRest('再次编辑')

        await movedDialog.locator('#ai-model-endpoint').fill(rotatedEndpoint)
        await movedDialog.getByText(endpointMessage).waitFor()
        const savesBeforeMoved = saveRequests.length
        await movedDialog.getByRole('button', { name: '保存模型' }).click()
        await page.getByText(endpointMessage).last().waitFor()
        await page.waitForTimeout(500)
        expect(saveRequests.length).toBe(savesBeforeMoved)
        expect(await movedDialog.isVisible()).toBe(true)

        stage = 'rotate-save'
        await movedKey.fill(newSecret)
        const savesBeforeRotate = saveRequests.length
        const listReadsBeforeRotate = listReads.length
        await movedDialog.getByRole('button', { name: '保存模型' }).click()
        await expect.poll(() => saveRequests.length).toBe(savesBeforeRotate + 1)
        const rotated = saveRequests[savesBeforeRotate]!
        expect(rotated.path).toBe(`/api/v1/ai/models/${modelId}`)
        expect(rotated.apiKeyWasNull).toBe(false)
        expect(rotated.apiKeyWasRotated).toBe(true)
        expect(rotated.expectedRevision).toBe(blankSavedRevision)
        expect(rotated.baseUrl?.replace(/\/+$/, '')).toBe(rotatedEndpoint)
        await expect.poll(() => listReads.slice(listReadsBeforeRotate)
          .find(read => read.revision === rotatedRevision && read.secretKind === 'new'), { timeout: 10_000 })
          .toMatchObject({ stage: 'rotate-save', secretKind: 'new' })
        expect(listReads.slice(0, listReadsBeforeRotate).filter(read => read.secretKind === 'new')).toEqual([])
        expect(putResponses).toHaveLength(2)
        expect(putResponses[1]).toMatchObject({ stage: 'rotate-save', revision: rotatedRevision, secretKind: 'new' })
        expect(putResponses[0]!.revision).not.toBe(putResponses[1]!.revision)
        expect(putResponses[0]!.secretKind).not.toBe(putResponses[1]!.secretKind)
        await page.waitForTimeout(750)
        expect(saveRequests.length).toBe(savesBeforeRotate + 1)
        expect(saveRequests).toHaveLength(2)
        stage = 'post-save'
        await page.getByRole('dialog').waitFor({ state: 'detached' })
        await assertNoSecretAtRest('保存后')

        stage = 'reopen'
        await page.getByRole('button', { name: `编辑 ${model.name}` }).click()
        const reopenedDialog = page.getByRole('dialog')
        await reopenedDialog.waitFor()
        expect(await reopenedDialog.locator('#ai-model-key').inputValue()).toBe('')
        await reopenedDialog.getByText('API Key（已保存）', { exact: true }).waitFor()
        await assertNoSecretAtRest('保存后重开')

        stage = 'probe-settle'
        await page.waitForLoadState('networkidle')
        await page.waitForTimeout(500)
        stage = 'unauthorized-probe'
        const staticCountBeforeProbe = staticRequests.length
        const probeResult = await page.evaluate(async () => {
          try {
            const response = await fetch('/api/j07-unauthorized-probe', {
              method: 'POST',
              headers: { 'content-type': 'application/json' },
              body: JSON.stringify({ probe: 'j07' }),
            })
            return { failed: false, status: response.status }
          } catch {
            return { failed: true, status: 0 }
          }
        })
        expect(probeResult.failed).toBe(true)
        await page.waitForTimeout(250)
        expect(staticRequests.length).toBe(staticCountBeforeProbe)
        const probeAudit = requestAudits.find(audit => audit.path === '/api/j07-unauthorized-probe')
        expect(probeAudit?.method).toBe('POST')
        expect(probeAudit?.blockedReason).toBe('unmatched-api')

        expect(requestAudits.filter(audit => audit.headersFailed)).toEqual([])
        expect(requestAudits.some(audit => audit.sawSyntheticCookie)).toBe(true)
        expect(blockedRequests).toEqual([
          { stage: 'unauthorized-probe', method: 'POST', path: '/api/j07-unauthorized-probe', reason: 'unmatched-api' },
        ])
        const newPlainRequests = requestAudits.filter(audit => audit.hits.full.newPlain)
        expect(newPlainRequests).toHaveLength(1)
        const rotationRequest = newPlainRequests[0]!
        expect(rotationRequest.stage).toBe('rotate-save')
        expect(rotationRequest.method).toBe('PUT')
        expect(rotationRequest.path).toBe(`/api/v1/ai/models/${modelId}`)
        expect(rotationRequest.topLevelApiKeyIsNewPlain).toBe(true)
        expect(rotationRequest.newPlainOutsideTopLevelApiKey).toBe(false)
        expect(rotationRequest.hits.url.newPlain).toBe(false)
        expect(rotationRequest.hits.query.newPlain).toBe(false)
        expect(rotationRequest.hits.headers.newPlain).toBe(false)
        expect(rotationRequest.hits.body.newPlain).toBe(true)
        for (const audit of requestAudits) {
          if (audit === rotationRequest) continue
          expect(audit.hits.full.newPlain).toBe(false)
        }
        expect(requestAudits.filter(audit => audit.hits.full.oldPlain)).toEqual([])
        expect(requestAudits.filter(audit => audit.hits.full.oldCipher)).toEqual([])
        expect(requestAudits.filter(audit => audit.hits.full.newCipher)).toEqual([])
        expect(requestAudits.filter(audit => audit.newPlainOutsideTopLevelApiKey)).toEqual([])
        expect(requestAudits.filter(audit => audit.method === 'POST' && audit.blockedReason === null)).toEqual([])
        expect(blockedRequests.filter(request => request.reason === 'external')).toEqual([])
        expect(pageErrorCount).toBe(0)
        expect(consoleSecretNames).toEqual([])
        expect(pageErrorSecretNames).toEqual([])
      } finally {
        await context.close()
      }
    } finally {
      await browser.close()
    }
  } finally {
    if (server) {
      await new Promise<void>((resolveClose, rejectClose) => {
        server!.close(error => error ? rejectClose(error) : resolveClose())
      })
    }
    await rm(outDir, { recursive: true, force: true })
  }
}, 240_000)
