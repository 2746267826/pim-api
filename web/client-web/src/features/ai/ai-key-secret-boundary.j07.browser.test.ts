import { execFile } from 'node:child_process'
import { existsSync } from 'node:fs'
import { mkdtemp, rm } from 'node:fs/promises'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'
import { chromium } from 'playwright'
import { preview } from 'vite'
import { expect, it } from 'vitest'
import { STORAGE_KEYS } from '@/lib/storage'

const browserPath = [chromium.executablePath(), '/usr/bin/google-chrome'].find(existsSync)
const adminId = '11111111-1111-4111-8111-111111111111'
const modelId = '22222222-2222-4222-8222-222222222222'
const initialRevision = '33333333-3333-4333-8333-333333333333'
const rotatedRevision = '44444444-4444-4444-8444-444444444444'
const oldSecret = 'j07-old-synthetic-credential-4e9a'
const oldCiphertext = 'CfDJ8-j07-synthetic-ciphertext-7a2c'
const newSecret = 'j07-new-synthetic-credential-b83f'
const initialEndpoint = 'https://j07-initial.invalid/v1/'
const rotatedEndpoint = 'https://j07-rotated.invalid/v1'
const endpointMessage = 'API 地址已变化，必须重新输入 API Key；不会沿用旧地址的凭据。'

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

// Exercise the production bundle in Chromium. Only HTTP responses are synthetic:
// the credential never reaches a provider, a real API, or persistent browser storage.
it.skipIf(!browserPath)('J07 API Key 输入不回显，留空保留旧值，地址变化前强制重填且只保存一次', async () => {
  const outDir = await mkdtemp(join(tmpdir(), 'j07-browser-'))
  const root = fileURLToPath(new URL('../../../', import.meta.url))
  const vitePackage = createRequire(import.meta.url).resolve('vite/package.json')
  try {
    // Both the JSX transform and React's conditional exports must use production mode.
    // Running the build inside Vitest inherits its test-mode JSX runtime.
    await promisify(execFile)(process.execPath, [join(dirname(vitePackage), 'bin/vite.js'),
      'build', '--mode', 'production', '--outDir', outDir, '--logLevel', 'error'],
    { cwd: root, env: { ...process.env, NODE_ENV: 'production' } })
    const server = await preview({ root, build: { outDir }, logLevel: 'error',
      preview: { host: '127.0.0.1', port: 0 } })
    try {
      const origin = new URL(server.resolvedUrls!.local[0]!).origin
      const browser = await chromium.launch({ executablePath: browserPath })
      try {
        const page = await browser.newPage({ serviceWorkers: 'block' })
        const consoleMessages: string[] = []
        const pageErrors: string[] = []
        const externalRequests: string[] = []
        const apiPaths: string[] = []
        const saveRequests: Array<{ path: string; body: SavedBody }> = []
        page.on('console', message => consoleMessages.push(`${message.type()}: ${message.text()}`))
        page.on('pageerror', error => pageErrors.push(error.message))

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

        const assertNoSecretAtRest = async (stage: string) => {
          const snapshot = await page.evaluate(() => ({
            html: document.documentElement.outerHTML,
            inputValues: Array.from(document.querySelectorAll('input, textarea'))
              .map(element => (element as HTMLInputElement | HTMLTextAreaElement).value).join('\n'),
            url: location.href,
            localStorage: JSON.stringify({ ...localStorage }),
            sessionStorage: JSON.stringify({ ...sessionStorage }),
          }))
          const serialized = JSON.stringify(snapshot)
          for (const secret of [oldSecret, oldCiphertext, newSecret]) {
            expect(serialized.includes(secret), `${stage} leaked a synthetic credential`).toBe(false)
          }
        }

        await page.addInitScript(({ keys, token }) => {
          localStorage.setItem(keys.accessToken, token)
        }, { keys: STORAGE_KEYS, token: 'j07-synthetic-session-token' })

        await page.route('**/*', async route => {
          const url = new URL(route.request().url())
          if (url.origin !== origin) {
            externalRequests.push(url.href)
            return route.abort()
          }
          if (!url.pathname.startsWith('/api/')) return route.continue()
          const method = route.request().method()
          apiPaths.push(`${method} ${url.pathname}`)
          const ok = (data: unknown) => route.fulfill({ json: { code: 0, data, message: 'success' } })
          switch (url.pathname) {
            case '/api/setup/status': return ok({ needsSetup: false })
            case '/api/v1/auth/me': return ok({ id: adminId, role: 'admin', username: 'j07-admin', displayName: 'J07 Admin' })
            case '/api/version': return route.fulfill({ json: { version: 'j07-fixture' } })
            case '/api/v1/status/summary': return ok({ status: 0, label: '正常', checkedAt: '2026-12-13T00:00:00Z' })
            case '/api/v1/ai/models':
              return method === 'GET' ? ok([model]) : route.fulfill({ status: 404 })
            case `/api/v1/ai/models/${modelId}`:
              if (method !== 'PUT') return route.fulfill({ status: 404 })
              {
                const body = route.request().postDataJSON() as SavedBody
                saveRequests.push({ path: url.pathname, body })
                const submittedBaseUrl = String(body.baseUrl ?? '')
                model = {
                  ...model,
                  baseUrl: submittedBaseUrl.replace(/\/+$/, '') + '/',
                  revision: rotatedRevision,
                  updatedAt: '2026-12-13T00:05:00Z',
                }
                return ok(model)
              }
            case '/api/v1/ai/model-settings': return ok(settings)
            case '/api/v1/ai/connections': return ok([])
            case '/api/v1/ai/models/connection-tests/latest': return ok([])
            case '/api/v1/calendar/calendars':
            case '/api/v1/calendar/task-books': return ok([])
            default: return route.fulfill({ status: 404 })
          }
        })

        await page.goto(origin + '/settings/ai')
        await page.getByRole('heading', { name: 'AI 设置', exact: true }).waitFor()
        const editButton = page.getByRole('button', { name: `编辑 ${model.name}` })
        await editButton.waitFor()
        await assertNoSecretAtRest('列表')

        await editButton.click()
        const dialog = page.getByRole('dialog')
        await dialog.getByRole('heading', { name: '编辑模型', exact: true }).waitFor()
        const keyInput = dialog.locator('#ai-model-key')
        expect(await keyInput.inputValue()).toBe('')
        expect(await keyInput.getAttribute('type')).toBe('password')
        await dialog.getByText('API Key（已保存）', { exact: true }).waitFor()
        await assertNoSecretAtRest('编辑框')

        const savesBeforeUnchanged = saveRequests.length
        await dialog.getByRole('button', { name: '保存模型' }).click()
        await expect.poll(() => saveRequests.length).toBe(savesBeforeUnchanged + 1)
        const unchanged = saveRequests[savesBeforeUnchanged]!
        expect(unchanged.path).toBe(`/api/v1/ai/models/${modelId}`)
        expect(unchanged.body.apiKey).toBeNull()
        expect(unchanged.body.expectedRevision).toBe(initialRevision)
        expect(unchanged.body.baseUrl).toBe(initialEndpoint)
        await page.getByRole('dialog').waitFor({ state: 'detached' })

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

        await movedKey.fill(newSecret)
        const savesBeforeRotate = saveRequests.length
        await movedDialog.getByRole('button', { name: '保存模型' }).click()
        await expect.poll(() => saveRequests.length).toBe(savesBeforeRotate + 1)
        const rotated = saveRequests[savesBeforeRotate]!
        expect(rotated.path).toBe(`/api/v1/ai/models/${modelId}`)
        expect(rotated.body.apiKey).toBe(newSecret)
        expect(rotated.body.expectedRevision).toBe(rotatedRevision)
        expect(String(rotated.body.baseUrl).replace(/\/+$/, '')).toBe(rotatedEndpoint)
        await page.waitForTimeout(750)
        expect(saveRequests.length).toBe(savesBeforeRotate + 1)
        expect(saveRequests).toHaveLength(2)
        await page.getByRole('dialog').waitFor({ state: 'detached' })
        await assertNoSecretAtRest('保存后')

        await page.getByRole('button', { name: `编辑 ${model.name}` }).click()
        const reopenedDialog = page.getByRole('dialog')
        await reopenedDialog.waitFor()
        expect(await reopenedDialog.locator('#ai-model-key').inputValue()).toBe('')
        await reopenedDialog.getByText('API Key（已保存）', { exact: true }).waitFor()
        await assertNoSecretAtRest('保存后重开')

        expect(externalRequests).toEqual([])
        expect(apiPaths.filter(path => /(text-calls|vision-calls|asr-calls|connection-test)(\/|$)/.test(path))).toEqual([])
        expect(apiPaths.filter(path => path.startsWith('POST '))).toEqual([])
        expect(pageErrors).toEqual([])
        const consoleText = consoleMessages.join('\n')
        for (const secret of [oldSecret, oldCiphertext, newSecret]) {
          expect(consoleText).not.toContain(secret)
        }
      } finally {
        await browser.close()
      }
    } finally {
      await server.close()
    }
  } finally {
    await rm(outDir, { recursive: true, force: true })
  }
}, 240_000)
