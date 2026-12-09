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
const owner = '11111111-1111-4111-8111-111111111111'
const jobId = '22222222-2222-4222-8222-222222222222'
const logId = '33333333-3333-4333-8333-333333333333'
const modelId = '44444444-4444-4444-8444-444444444444'
const guidance = '因单项额度已达上限，本任务未发送；调整上限或进入新周期后自动继续'

// Exercise the actual route and its saved receipt in Chrome. Only HTTP responses are fixtures;
// quota accounting and the recurring worker are exercised by J09UsageReminderBehaviorTests.
it.skipIf(!browserPath)('AI 设置 → 音频转写展示额度等待提示，并自动读回原任务结果', async () => {
  const outDir = await mkdtemp(join(tmpdir(), 'j09-browser-'))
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
        page.on('pageerror', error => console.error('J09 page error:', error.message))
        await page.addInitScript(({ keys, ownerId, id }) => {
          localStorage.setItem(keys.accessToken, 'synthetic-j09-session')
          localStorage.setItem(keys.asrJobReceipt, JSON.stringify({ owner: ownerId, clientRequestId: id }))
        }, { keys: STORAGE_KEYS, ownerId: owner, id: jobId })
        const requests: string[] = []
        const apiPaths = new Set<string>()
        let completed = false
        await page.route('**/*', async route => {
          const url = new URL(route.request().url())
          if (url.origin !== origin) return route.abort()
          if (!url.pathname.startsWith('/api/')) return route.continue()
          apiPaths.add(url.pathname)
          const ok = (data: unknown) => route.fulfill({ json: { code: 0, data, message: 'success' } })
          switch (url.pathname) {
            case '/api/setup/status': return ok({ needsSetup: false })
            case '/api/v1/auth/me': return ok({ id: owner, role: 'admin', username: 'j09', displayName: 'J09' })
            case '/api/version': return route.fulfill({ json: { version: 'fixture' } })
            case '/api/v1/status/summary': return ok({ status: 0, label: '正常', checkedAt: new Date().toISOString() })
            case '/api/v1/ai/models': return ok([{ id: modelId, name: 'J09 转写', enabled: true,
              capabilities: ['Transcription'], asrPresetId: 'mimo-asr', model: 'mimo-v2.5-asr',
              revision: modelId, baseUrl: 'https://j09.invalid/v1/', hasApiKey: true, timeoutSeconds: 30,
              maxOutputTokens: 1024, createdAt: '2026-11-01T00:00:00Z', updatedAt: '2026-11-01T00:00:00Z' }])
            case '/api/v1/ai/model-settings': return ok({ revision: modelId, enabled: true,
              textModelId: null, visionModelId: null, transcriptionModelId: modelId })
            case '/api/v1/ai/asr-presets': return ok([{ id: 'mimo-asr', version: '1', name: 'J09',
              operationPath: 'chat/completions', formats: ['wav'], languages: ['zh'], maxAudioBytes: 4194304 }])
            case '/api/v1/ai/asr-jobs':
            case '/api/v1/ai/asr-jobs/' + jobId:
              requests.push(route.request().method() + ' ' + url.pathname)
              return ok({ clientRequestId: jobId, logId, status: completed ? 'Succeeded' : 'Blocked',
                errorCode: completed ? null : 'usage_limit_reached', errorMessage: completed ? null : guidance,
                finishedAt: completed ? '2026-12-01T00:00:00Z' : null, replayed: true,
                responseText: completed ? 'J09 合成转写' : null, diagnostics: { abortSource: completed ? 'none' : 'usage_limit',
                  providerAttempted: completed, outcomeKnown: true, nextAction: null } })
            case '/api/v1/ai/requests/' + logId: return ok({ responseRawJson: '{}' })
            case '/api/v1/ai/connections':
            case '/api/v1/ai/models/connection-tests/latest':
            case '/api/v1/calendar/calendars':
            case '/api/v1/calendar/task-books': return ok([])
            default: return route.fulfill({ status: 404 })
          }
        })
        await page.goto(origin + '/settings/ai')
        try {
          await page.getByRole('heading', { name: 'AI 设置', exact: true }).waitFor()
          await page.getByText('音频转写', { exact: true }).click()
        } catch (error) {
          console.error('J09 navigation', { route: new URL(page.url()).pathname, apiPaths: [...apiPaths],
            messages: await page.locator('h1, h2, [role="alert"]').allTextContents() })
          throw error
        }
        const notice = page.getByText(guidance, { exact: true })
        await notice.waitFor()
        expect(await notice.isVisible()).toBe(true)
        expect(await page.getByRole('button', { name: '取消任务' }).isVisible()).toBe(true)
        const observedText = await notice.innerText()
        completed = true
        await page.getByLabel('实际ASR转写').waitFor()
        expect(await page.getByLabel('实际ASR转写').innerText()).toBe('J09 合成转写')
        expect(requests.length).toBeGreaterThanOrEqual(2)
        expect(new Set(requests)).toEqual(new Set(['GET /api/v1/ai/asr-jobs/' + jobId]))
        console.info('J09 browser readback', { route: new URL(page.url()).pathname, observedText, requests })
      } finally {
        await browser.close()
      }
    } finally {
      await server.close()
    }
  } finally {
    await rm(outDir, { recursive: true, force: true })
  }
}, 180000)
