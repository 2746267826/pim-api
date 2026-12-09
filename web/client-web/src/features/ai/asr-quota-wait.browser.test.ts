import { existsSync } from 'node:fs'
import { chromium } from 'playwright'
import { createServer } from 'vite'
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
  const server = await createServer({
    cacheDir: 'node_modules/.vite-asr-quota-browser',
    server: { host: '127.0.0.1', port: 0, hmr: false },
    logLevel: 'error',
  })
  try {
    await server.listen()
    const origin = new URL(server.resolvedUrls!.local[0]!).origin
    const browser = await chromium.launch({ executablePath: browserPath })
    try {
      const page = await browser.newPage({ serviceWorkers: 'block' })
      await page.addInitScript(({ keys, ownerId, id }) => {
        localStorage.setItem(keys.accessToken, 'synthetic-j09-session')
        localStorage.setItem(keys.asrJobReceipt, JSON.stringify({ owner: ownerId, clientRequestId: id }))
      }, { keys: STORAGE_KEYS, ownerId: owner, id: jobId })
      const requests: string[] = []
      let completed = false
      await page.route('**/*', async route => {
        const url = new URL(route.request().url())
        if (url.origin !== origin) return route.abort()
        if (!url.pathname.startsWith('/api/')) return route.continue()
        const ok = (data: unknown) => route.fulfill({ json: { code: 0, data, message: 'success' } })
        switch (url.pathname) {
          case '/api/setup/status': return ok({ needsSetup: false })
          case '/api/v1/auth/me': return ok({ id: owner, role: 'admin', username: 'j09', displayName: 'J09' })
          case '/api/version': return route.fulfill({ json: { version: 'fixture' } })
          case '/api/v1/ai/models': return ok([{ id: modelId, name: 'J09 转写', enabled: true,
            capabilities: ['Transcription'], asrPresetId: 'mimo-asr', model: 'mimo-v2.5-asr',
            baseUrl: 'https://j09.invalid/v1/', hasApiKey: true }])
          case '/api/v1/ai/model-settings': return ok({ enabled: true, transcriptionModelId: modelId })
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
          default: return ok([])
        }
      })
      await page.goto(origin + '/settings/ai')
      await page.getByText('音频转写', { exact: true }).click()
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
}, 120000)
