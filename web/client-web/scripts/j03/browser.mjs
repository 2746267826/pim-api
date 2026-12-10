import assert from 'node:assert/strict'
import { existsSync, readFileSync } from 'node:fs'
import { chromium } from 'playwright'

const sample = JSON.parse(readFileSync(0, 'utf8'))
const head = process.env.GITHUB_SHA
assert.equal(sample.base, 'http://127.0.0.1:15993')
const browser = await chromium.launch({ executablePath: [chromium.executablePath(), '/usr/bin/google-chrome'].find(existsSync) })
let step = 'version'
async function login(username, narrow = false) {
  const context = await browser.newContext({ baseURL: sample.base, serviceWorkers: 'block',
    viewport: narrow ? { width: 390, height: 844 } : { width: 1200, height: 900 } })
  const page = await context.newPage()
  const response = await page.request.get('/web-version.json')
  assert.equal((await response.json()).gitSha, head.slice(0, 7))
  await page.goto('/login')
  await page.getByLabel('用户名或邮箱').fill(username)
  await page.getByLabel('密码', { exact: true }).fill(sample.password)
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForURL(url => url.pathname !== '/login')
  return page
}

function readResponse(page, path) {
  return page.waitForResponse(r => r.request().method() === 'GET' && new URL(r.url()).pathname.replace(/\/$/, '') === path)
}

async function openCall(page, name, id) {
  await page.goto('/settings/ai?tab=history')
  const response = readResponse(page, '/api/v1/ai/requests/' + id)
  await page.getByRole('button', { name: new RegExp(name) }).click()
  const r = await response
  assert.equal(r.status(), 200)
  const row = (await r.json()).data
  assert.equal(row.id, id)
  const dialog = page.getByRole('dialog')
  await dialog.getByText('调用标识：' + id).waitFor()
  return { dialog, row }
}

async function mediaDigest(locator, kind) {
  await locator.waitFor()
  return locator.evaluate(async (element, type) => {
    if (type === 'image') await element.decode()
    if (type === 'audio' && element.readyState < 1) {
      await new Promise((resolve, reject) => {
        const timer = setTimeout(() => reject(new Error('metadata timeout')), 10000)
        element.addEventListener('loadedmetadata', () => { clearTimeout(timer); resolve() }, { once: true })
        element.addEventListener('error', () => { clearTimeout(timer); reject(new Error('audio error')) }, { once: true })
      })
    }
    const bytes = await (await fetch(element.currentSrc || element.src)).arrayBuffer()
    const hash = new Uint8Array(await crypto.subtle.digest('SHA-256', bytes))
    return Array.from(hash, value => value.toString(16).padStart(2, '0')).join('')
  }, kind)
}

try {
  step = 'member-login'
  const member = await login('j03-member', true)
  step = 'member-note-entry'
  const batches = readResponse(member, '/api/v1/native-notes/asr-routing/batches')
  await member.goto('/native-notes/processing?noteId=' + sample.noteId)
  await member.locator('summary').filter({ hasText: '更多：转写任务与恢复' }).click()
  const list = (await (await batches).json()).data
  const batch = list.find(b => b.id === sample.batchId)
  assert.ok(batch?.outputImported)
  const button = member.getByRole('button', { name: '逐项调用详情' })
  await button.click()
  const select = member.getByLabel('批次项（custom_id）')
  const projected = JSON.parse(batch.resultJson).Items
  assert.deepEqual(await select.locator('option').evaluateAll(options => options.slice(1).map(o => o.value)),
    projected.map(item => item.CustomId))
  const seen = []
  const sourceAudio = []
  for (const index of [1, 0, 2, 3]) {
    const item = sample.items[index]
    step = 'member-' + item.id
    await select.selectOption(item.id)
    const section = member.getByRole('region', { name: '批次项 ' + item.id, exact: true })
    await section.getByText('该项未提供实际请求正文和发送时的音频副本。').waitFor()
    await section.getByText(item.outcome === 1 ? '批次回执对应的来源录音' : '固定分片计划的来源录音').waitFor()
    await section.getByText('来源 SHA256 ' + item.sha256).waitFor()
    await section.getByText(`来源采样起点 ${item.sourceOffsetSamples} · 采样数 ${item.samples}`).waitFor()
    const play = section.getByRole('button', { name: '试听来源录音（整块）' })
    if (index === 2) {
      await member.context().setOffline(true)
      await play.click()
      await section.getByRole('alert').filter({ hasText: '无法连接服务器' }).waitFor()
      assert.equal(await section.locator('audio').count(), 0)
      await member.context().setOffline(false)
      await section.getByRole('button', { name: '重试来源录音' }).click()
    } else await play.click()
    const sourceSha = await mediaDigest(section.locator('audio[controls]'), 'audio')
    assert.equal(sourceSha, item.sha256)
    if (index === 1) {
      assert.notEqual(sourceSha, item.wireSha256)
      await section.getByText(/来源格式为 Ogg Opus/).waitFor()
    }
    sourceAudio.push({ id: item.id, sha256: sourceSha, wireSha256: item.wireSha256 })
    const raw = section.locator('details')
    if (!await raw.evaluate(e => e.open)) await raw.locator('summary').click()
    const shown = await section.innerText()
    if (item.raw != null) {
      const blocks = section.locator('pre')
      assert.deepEqual(await blocks.allTextContents(), [item.text, item.raw])
      assert.equal(JSON.parse(item.raw).choices[0].message.content, item.text)
    } else {
      assert.equal(await section.locator('pre').count(), 0)
      assert.ok(shown.includes(index === 2 ? '请求状态异常' : '缺少结果行'))
      assert.ok(shown.includes('没有已保存的原始回复'))
    }
    assert.ok(!shown.includes('HTTP 状态'))
    for (const other of sample.items) if (other.id !== item.id && other.text) assert.ok(!shown.includes(other.text))
    seen.push(item.id)
  }
  await member.reload()
  await member.locator('summary').filter({ hasText: '更多：转写任务与恢复' }).click()
  await button.click()
  await select.selectOption(sample.items[1].id)
  await member.getByText(sample.items[1].text, { exact: true }).last().waitFor()
  step = 'member-history-role'
  await member.goto('/settings/ai?tab=history')
  await member.getByText('需要管理员权限', { exact: true }).first().waitFor()
  await member.context().close()

  step = 'admin-owner-vision'
  const owner = await login('j03-admin')
  const vision = await openCall(owner, sample.visionName, sample.visionId)
  const input = vision.dialog.getByRole('region', { name: '提示词与材料' })
  await input.getByText('J03 合成系统提示', { exact: true }).waitFor()
  await input.getByText(/J03 合成双图提示 password=普通业务文本/).waitFor()
  await vision.dialog.locator('summary').filter({ hasText: /^原始数据$/ }).click()
  const messages = JSON.parse(await vision.dialog.getByLabel('请求消息与上下文').inputValue())
  assert.equal(messages[0].content, 'J03 合成系统提示')
  assert.ok(messages[1].content[0].text.includes('password=普通业务文本'))
  assert.equal(await vision.dialog.getByLabel('实际回复').inputValue(), vision.row.responseText)
  assert.ok(vision.row.contentRedacted)
  await vision.dialog.getByText('本条记录已遮盖敏感内容。').waitFor()
  await vision.dialog.getByText('请求正文捕获：已捕获 · 回复完整性：完整').waitFor()
  const digests = []
  for (const material of sample.images) {
    const image = vision.dialog.getByRole('img', { name: `本次输入图${material.index + 1}：${material.name}` })
    const checksum = await mediaDigest(image, 'image')
    assert.equal(checksum, material.sha256)
    assert.equal(messages[1].content[material.index + 1].image_url.url, 'pim-ai-image:' + material.id)
    digests.push(checksum)
  }
  step = 'admin-owner-audio'
  const audio = await openCall(owner, sample.audioName, sample.audioId)
  const audioDigest = await mediaDigest(audio.dialog.locator('audio[controls]'), 'audio')
  assert.equal(audioDigest, sample.audio.sha256)
  assert.equal(await audio.dialog.getByLabel('实际回复').inputValue(), '0-1 | A: 合成试听结果')
  await owner.context().close()

  step = 'cross-account-admin'
  const admin = await login('j03-diagnostics')
  const materialReads = []
  admin.on('request', r => {
    const path = new URL(r.url()).pathname
    if (path.includes('/requests/') && /\/(images|audio)(\/|$)/.test(path)) materialReads.push(path)
  })
  const foreign = await openCall(admin, sample.visionName, sample.visionId)
  // Current server detail is overly broad. Record that observation independently of the rendered result.
  const serverHasReply = foreign.row.responseText === 'J03 合成双图回复'
  const serverHasPrompt = JSON.parse(foreign.row.requestMessagesJson || '[]')?.[0]?.content === 'J03 合成系统提示'
  await foreign.dialog.getByText('仅显示排障信息').waitFor()
  assert.ok(!(await foreign.dialog.textContent()).includes('J03 合成双图回复'))
  assert.ok(!(await foreign.dialog.textContent()).includes('J03 合成系统提示'))
  assert.equal(await foreign.dialog.locator('pre, textarea, img, audio').count(), 0)
  assert.deepEqual(materialReads, [])
  console.log('J03 Chromium readback', JSON.stringify({ head, selected: seen, sourceAudio, offlineReadRecovered: true, ownerImageSha256: digests,
    ownerAudioSha256: audioDigest, ordinaryBatch: true, ordinaryHistoryDenied: true, reread: true,
    crossAdminServerHasPrompt: serverHasPrompt, crossAdminServerHasReply: serverHasReply,
    crossAdminRenderedBody: false, crossAdminMaterialReads: 0 }))
} catch (error) {
  // Playwright errors can echo form inputs. Keep failures attributable without printing login inputs.
  const line = error.stack?.split('\n').find(value => /browser\.mjs:\d+:\d+/.test(value))?.match(/browser\.mjs:\d+:\d+/)?.[0]
  throw new Error('J03 browser failed at ' + step + ' (' + (line ?? error.name) + ')')
} finally {
  await browser.close()
}
