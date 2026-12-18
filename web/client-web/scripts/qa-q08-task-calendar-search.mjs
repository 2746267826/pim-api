#!/usr/bin/env node
/**
 * Q08 任务/日程搜索 Web 端独立探针。
 *
 * 前置条件：
 * 1. 已在隔离 Test API 上运行 scripts/qa/q08-task-calendar-search-probe.py；
 * 2. Q08_EVIDENCE 指向该脚本生成的 q08-evidence.json；
 * 3. 登录账号与 evidence.account.username 一致，密码只从文件或环境变量读取。
 *
 * 探针只读取隔离数据；为验证领域失败，会临时破坏并恢复 evidence.ids
 * 对应的 native note request.json。它不修改产品代码，也不接触生产库。
 *
 * 运行示例：
 *   cd web/client-web
 *   Q08_USERNAME_FILE=/tmp/q08-verify/browser-username \
 *   Q08_PASSWORD_FILE=/tmp/q08-verify/browser-password \
 *   PIM_PLAYWRIGHT_CHROMIUM=/path/to/chrome-headless-shell \
 *   node scripts/qa-q08-task-calendar-search.mjs
 */

import { chromium } from 'playwright'
import fs from 'node:fs'
import path from 'node:path'

const BASE = (process.env.Q08_BASE ?? 'http://127.0.0.1:5999').replace(/\/+$/, '')
const ROOT = process.env.Q08_ROOT ?? '/tmp/q08-verify'
const EVIDENCE_PATH = process.env.Q08_EVIDENCE ?? path.join(ROOT, 'q08-evidence.json')
const OUT = process.env.Q08_WEB_OUT ?? path.join(ROOT, 'q08-web-evidence.json')
const SHOTS = process.env.Q08_WEB_SHOTS ?? path.join(ROOT, 'web-q08')
const NOTE_ROOT = process.env.Q08_NOTE_ROOT ?? path.join(ROOT, 'notes')
const USERNAME = readSecret('Q08_USERNAME', 'Q08_USERNAME_FILE', 'browser-username')
const PASSWORD = readSecret('Q08_PASSWORD', 'Q08_PASSWORD_FILE', 'browser-password')

function readSecret(valueEnv, fileEnv, defaultFile) {
  const value = process.env[valueEnv]
  if (value) return value.trim()
  const file = process.env[fileEnv] ?? path.join(ROOT, defaultFile)
  return fs.readFileSync(file, 'utf8').trim()
}

const evidence = JSON.parse(fs.readFileSync(EVIDENCE_PATH, 'utf8'))
const ids = evidence.ids
const expectedUsername = evidence.account?.username
if (expectedUsername && expectedUsername !== USERNAME) {
  throw new Error(`登录账号与 API 探针证据不一致：evidence=${expectedUsername} env=${USERNAME}`)
}
const noteRequest = path.join(NOTE_ROOT, ids.userId, ids.noteVersionId, 'request.json')

const steps = []
const searchRequests = []
const searchResponses = []
let browser
let page
let context

fs.mkdirSync(SHOTS, { recursive: true })

function record(name, ok, detail = '', knownGap = false) {
  const text = typeof detail === 'string' ? detail : JSON.stringify(detail)
  steps.push({ name, ok, detail: text, knownGap })
  console.log(`${ok ? 'PASS' : knownGap ? 'GAP ' : 'FAIL'} ${name}${text ? ` :: ${text.slice(0, 260)}` : ''}`)
}

async function bodyText() {
  return (await page.locator('body').innerText()).replace(/\s+/g, ' ').trim()
}

async function waitText(text, timeout = 20000) {
  await page.getByText(text, { exact: false }).first().waitFor({ state: 'visible', timeout })
}

async function shot(name) {
  await page.screenshot({ path: path.join(SHOTS, `${name}.png`), fullPage: true })
}

async function gotoSearch(query, scope = 'all') {
  const url = `${BASE}/search?q=${encodeURIComponent(query)}&scope=${scope}&match=all&sort=relevance&page=1`
  await page.goto(url, { waitUntil: 'domcontentloaded' })
  await waitText('全局搜索')
}

async function submitSearch(query) {
  await page.getByLabel('全局搜索关键词').fill(query)
  await page.getByRole('button', { name: '搜索', exact: true }).click()
  await page.waitForTimeout(2500)
}

async function readTaskPayload() {
  return page.evaluate(async (taskId) => {
    const token = localStorage.getItem('pim.accessToken')
    const headers = { Authorization: `Bearer ${token}` }
    const [task, checklist] = await Promise.all([
      fetch(`/api/v1/calendar/tasks/${taskId}`, { headers }).then((response) => response.json()),
      fetch(`/api/v1/calendar/tasks/${taskId}/checklist`, { headers }).then((response) => response.json()),
    ])
    return {
      taskKeys: Object.keys(task.data ?? {}).sort(),
      hasChecklistItems: Object.prototype.hasOwnProperty.call(task.data ?? {}, 'checklistItems'),
      taskBookId: task.data?.taskBookId,
      checklistTitles: (checklist.data ?? []).map((item) => item.title),
    }
  }, ids.taskId)
}

async function finish(extra = {}) {
  const unexpected = steps.filter((step) => !step.ok && !step.knownGap)
  const result = {
    base: BASE,
    evidencePath: EVIDENCE_PATH,
    username: USERNAME,
    startedAt: new Date().toISOString(),
    finishedAt: new Date().toISOString(),
    ids,
    steps,
    knownGaps: steps.filter((step) => !step.ok && step.knownGap).map((step) => step.name),
    unexpectedFailures: unexpected.length,
    searchRequests,
    searchResponses,
    screenshots: fs.existsSync(SHOTS) ? fs.readdirSync(SHOTS).sort() : [],
    ...extra,
  }
  fs.writeFileSync(OUT, JSON.stringify(result, null, 2))
  console.log(`Q08_WEB_DONE steps=${steps.length} gaps=${result.knownGaps.length} unexpected=${unexpected.length} out=${OUT}`)
  return unexpected.length
}

async function main() {
  browser = await chromium.launch({
    ...(process.env.PIM_PLAYWRIGHT_CHROMIUM
      ? { executablePath: process.env.PIM_PLAYWRIGHT_CHROMIUM }
      : {}),
    args: ['--no-sandbox', '--disable-dev-shm-usage'],
  })
  context = await browser.newContext({ viewport: { width: 1440, height: 1000 } })
  page = await context.newPage()
  page.on('request', (request) => {
    const url = new URL(request.url())
    if (url.pathname === '/api/v1/search') {
      searchRequests.push(Object.fromEntries(url.searchParams.entries()))
    }
  })
  page.on('response', (response) => {
    const url = new URL(response.url())
    if (url.pathname === '/api/v1/search') {
      searchResponses.push({
        params: Object.fromEntries(url.searchParams.entries()),
        status: response.status(),
        correlationId: response.headers()['x-correlation-id'] ?? '',
      })
    }
  })

  await page.goto(`${BASE}/login`, { waitUntil: 'domcontentloaded' })
  await page.fill('#login-username', USERNAME)
  await page.fill('#login-password', PASSWORD)
  await page.getByRole('button', { name: '登录', exact: true }).click()
  await page.waitForURL('**/today', { timeout: 20000 })
  record('Web 登录成功并进入今日页', true, page.url())
  await shot('01-login-today')

  await gotoSearch('Q08B', 'task')
  await waitText('Q08 课程作业')
  let text = await bodyText()
  record('任务清单词在 Web 结果中命中任务', text.includes('Q08 课程作业') && text.includes('核对清单专用词Q08B'), text)
  record('Web 显示清单字段与第 2 块定位', text.includes('命中：清单 · 第 2 块'), text)
  await shot('02-task-checklist-search')

  await page.locator('a[href*="/tasks?task="]').first().click()
  await page.waitForURL(`**/tasks?task=${ids.taskId}`, { timeout: 20000 })
  await waitText('任务详情')
  text = await bodyText()
  const taskPayload = await readTaskPayload()
  record('任务命中进入任务详情', page.url().includes(`task=${ids.taskId}`), page.url())
  record('任务详情 API 无 checklistItems 字段', !taskPayload.hasChecklistItems, taskPayload)
  record('独立清单接口仍返回第 2 项', taskPayload.checklistTitles.includes('核对清单专用词Q08B'), taskPayload)
  record('任务详情显示任务本', text.includes('Q08 研究任务本'), text)
  record('任务详情渲染“清单 —”', text.includes('清单 —'), text)
  record('任务详情显示同一清单词（实际失败）', text.includes('核对清单专用词Q08B') && !text.includes('清单 —'), text, true)
  await shot('03-task-detail')

  await gotoSearch('研究任务本', 'task')
  await waitText('Q08 课程作业')
  text = await bodyText()
  record('任务本词在 Web 结果中命中任务本字段', text.includes('Q08 课程作业') && text.includes('命中：任务本'), text)
  await shot('04-taskbook-search')

  await gotoSearch('东楼', 'event')
  await waitText('Q08 周会')
  text = await bodyText()
  record('日程地点词在 Web 结果中命中地点字段', text.includes('Q08 周会') && text.includes('命中：地点') && text.includes('东楼 101'), text)
  await page.locator('a[href*="/calendar?event="]').first().click()
  await page.waitForURL(`**/calendar?event=${ids.masterEventId}`, { timeout: 20000 })
  await waitText('日程详情')
  text = await bodyText()
  record('日程命中进入主日程详情', page.url().includes(`event=${ids.masterEventId}`), page.url())
  record('主日程详情显示地点与参会人', text.includes('地点') && text.includes('东楼 101') && text.includes('参会人') && text.includes('张老师'), text)
  record('主日程详情显示重复系列', text.includes('重复系列'), text)
  const masterUrl = new URL(page.url())
  const hasOccurrenceIdentity = masterUrl.searchParams.has('recurrenceId') || masterUrl.searchParams.has('occurrenceId')
  record('主日程命中定位到具体发生项（实际失败）', hasOccurrenceIdentity, `${masterUrl.pathname}${masterUrl.search}`, true)
  await shot('05-event-detail')

  await gotoSearch('张老师', 'event')
  await waitText('Q08 周会')
  text = await bodyText()
  record('参与人显示名在 Web 结果中命中参与人字段', text.includes('Q08 周会') && text.includes('命中：参与人'), text)
  await shot('06-attendee-search')

  await gotoSearch('西楼', 'event')
  await waitText('Q08 周会（单次调整）')
  text = await bodyText()
  record('例外地点词在 Web 结果中命中地点字段', text.includes('Q08 周会（单次调整）') && text.includes('命中：地点') && text.includes('西楼 308'), text)
  await page.locator('a[href*="/calendar?event="]').first().click()
  await page.waitForURL(`**/calendar?event=${ids.exceptionEventId}`, { timeout: 20000 })
  await waitText('日程详情')
  text = await bodyText()
  record('例外命中进入例外发生项详情', page.url().includes(`event=${ids.exceptionEventId}`), page.url())
  record('例外详情显示例外、地点与参会人', text.includes('例外') && text.includes('地点') && text.includes('西楼 308') && text.includes('参会人') && text.includes('李四'), text)
  await shot('07-exception-detail')

  searchRequests.length = 0
  searchResponses.length = 0
  const backup = fs.readFileSync(noteRequest)
  let restored = false
  try {
    fs.writeFileSync(noteRequest, '{broken-note-material', 'utf8')
    await gotoSearch('Q08', 'all')
    await waitText('该领域搜索暂时不可用，请稍后重试')
    await page.waitForTimeout(300)
    text = await bodyText()
    const correlation = (text.match(/关联编号\s*([0-9a-f]{8,})/i) || [])[1] || ''
    const failureResponse = searchResponses.find((item) => item.params.q === 'Q08' && item.params.scope === 'all')
    record('Web 显示领域失败原因与错误码', text.includes('该领域搜索暂时不可用，请稍后重试') && text.includes('错误码 50001'), text)
    record('Web 显示服务端关联编号', Boolean(correlation), correlation)
    record('Web 关联编号与 X-Correlation-Id 一致', Boolean(failureResponse) && failureResponse.correlationId === correlation, failureResponse)
    record('失败窗口保留任务与日程结果', text.includes('Q08 课程作业') && text.includes('Q08 周会'), text)
    record('失败分组提供领域重试入口', text.includes('重试该领域'), text)
    await shot('08-domain-failure')
    fs.writeFileSync(noteRequest, backup)
    restored = true
    await page.getByRole('button', { name: /重试该领域/ }).click()
    await waitText('Q08 笔记', 20000)
    await page.waitForTimeout(1200)
    text = await bodyText()
    record('恢复后领域重试补齐笔记结果', text.includes('Q08 笔记') && text.includes('Q08 课程作业') && text.includes('Q08 周会'), text)
    record('重试成功后失败提示消失', !text.includes('该领域搜索暂时不可用'), text)
    await shot('09-domain-retry-recovered')
  } finally {
    if (!restored) fs.writeFileSync(noteRequest, backup)
  }

  const typed = searchRequests.filter((params) => params.q)
  const hasLegacy = typed.some((params) => 'type' in params || 'limit' in params)
  const hasNew = typed.every((params) => ['all', 'task', 'event'].includes(params.scope))
  record('Web 搜索请求使用 scope/match/sort/page/pageSize', hasNew && !hasLegacy, typed)

  await gotoSearch('Q08', 'all')
  await waitText('Q08 课程作业')
  record('在线搜索先建立内存结果', true, (await bodyText()).slice(-400))
  await shot('10-online-before-offline')

  await context.setOffline(true)
  try {
    await submitSearch('Q08')
    text = await bodyText()
    record('断网同词仍显示内存结果', text.includes('Q08 课程作业') && text.includes('Q08 周会'), text)
    await shot('11-offline-same-query')
    await submitSearch('东楼')
    text = await bodyText()
    record('断网换词显示无设备缓存提示', /没有可用缓存|没有缓存|设备缓存/.test(text), text, true)
    record('断网换词显示网络/请求失败', /失败|不可用|网络|离线|断网/.test(text), text, true)
    await shot('12-offline-new-query')
  } catch (error) {
    record('断网换词页面可操作', false, error instanceof Error ? error.message : String(error), true)
  }
  let reloadError = ''
  try {
    await page.reload({ waitUntil: 'domcontentloaded', timeout: 10000 })
  } catch (error) {
    reloadError = error instanceof Error ? error.message.split('\n')[0] : String(error)
  }
  record('断网重载仍可加载 Web 外壳', !reloadError, reloadError, true)
  await context.setOffline(false)
  await page.goto(`${BASE}/search?q=Q08&scope=all&match=all&sort=relevance&page=1`, { waitUntil: 'domcontentloaded' })
  await waitText('Q08 课程作业')
  text = await bodyText()
  record('联网恢复后重新查服务器', text.includes('Q08 课程作业') && text.includes('Q08 周会') && text.includes('Q08 笔记'), text)
  await shot('13-online-recovered')

  return finish({ taskPayload })
}

main()
  .then((unexpected) => {
    process.exitCode = unexpected > 0 ? 1 : 0
  })
  .catch((error) => {
    console.error('Q08_WEB_ABORT', error && error.stack ? error.stack : String(error))
    process.exitCode = 2
  })
  .finally(async () => {
    if (browser) await browser.close()
  })
