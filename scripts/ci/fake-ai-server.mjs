/**
 * 标准化的模拟 AI 上游（用于验收时替代真实 LLM 服务）
 *
 * 为什么要有这个文件
 * ------------------
 * 后端（Pim.Api）在 AI 相关功能里要调上游 LLM。验收时如果打真实上游：
 *   · 花钱、慢、结果不稳定
 *   · 无法构造失败场景（比如上游 500）
 *   · CI 里没有凭据
 * 所以验收统一打这个本地 fake 服务。
 *
 * 以前每个验收任务都在 /tmp 里各写一份，散落且互不兼容。
 * 这里收敛成仓库里的一份，CI 与本机都能复用。
 *
 * 支持的端点
 * ----------
 *   GET  /health                    返回当前状态（含调用计数）
 *   POST /control/audio-fail        {enabled: true|false} 控制音频请求是否返回 500
 *   POST /control/delay             {audioDelayMs, textDelayMs} 控制响应延迟
 *   POST /v1/chat/completions       模拟 Chat Completions
 *        - 请求体含 input_audio → 当作 ASR 请求，返回转写文本
 *        - 请求体含 image_url → 当作视觉请求，按提示中的图片名逐图回文
 *        - 其余 → 当作普通文本补全
 *   GET  /__calls                   返回调用日志（JSON 数组），便于断言
 *   POST /__reset                   清空调用日志与计数
 *
 * 环境变量
 * --------
 *   FAKE_AI_PORT   监听端口，默认 55999
 *   FAKE_AI_LOG    调用日志落盘路径（可选；不设则只放内存）
 *
 * 用法
 * ----
 *   node scripts/ci/fake-ai-server.mjs &
 *   export AI__BaseUrl=http://127.0.0.1:55999/v1
 */

import http from 'node:http'
import fs from 'node:fs'

const port = Number(process.env.FAKE_AI_PORT || 55999)
const logPath = process.env.FAKE_AI_LOG || ''

const state = {
  audioFail: false,
  audioDelayMs: 50,
  textDelayMs: 50,
  audioCalls: 0,
  visionCalls: 0,
  textCalls: 0,
  otherCalls: 0,
}

/** 内存中的调用记录，供 /__calls 读取 */
const calls = []

function record(entry) {
  const row = { at: new Date().toISOString(), ...entry }
  calls.push(row)
  if (calls.length > 500) calls.shift() // 防无限增长
  if (logPath) {
    try {
      fs.appendFileSync(logPath, JSON.stringify(row) + '\n')
    } catch {
      /* 日志落盘失败不影响服务 */
    }
  }
}

function readBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = []
    req.on('data', (c) => chunks.push(c))
    req.on('end', () => resolve(Buffer.concat(chunks)))
    req.on('error', reject)
  })
}

function sendJson(res, status, body) {
  const text = JSON.stringify(body)
  res.writeHead(status, {
    'content-type': 'application/json; charset=utf-8',
    'content-length': Buffer.byteLength(text),
  })
  res.end(text)
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms))

/** 判断一次 chat 请求是不是 ASR（含 audio part） */
function isAudioRequest(body) {
  const messages = Array.isArray(body.messages) ? body.messages : []
  return messages.some(
    (m) =>
      Array.isArray(m?.content) &&
      m.content.some((p) => p?.type === 'input_audio'),
  )
}

/** 判断一次 chat 请求是不是视觉请求（含 image_url part） */
function isVisionRequest(body) {
  const messages = Array.isArray(body.messages) ? body.messages : []
  return messages.some(
    (m) =>
      Array.isArray(m?.content) &&
      m.content.some((p) => p?.type === 'image_url'),
  )
}

function messageText(body) {
  const messages = Array.isArray(body.messages) ? body.messages : []
  return messages
    .flatMap((message) => {
      if (typeof message?.content === 'string') return [message.content]
      if (!Array.isArray(message?.content)) return []
      return message.content
        .filter((part) => part?.type === 'text' && typeof part.text === 'string')
        .map((part) => part.text)
    })
    .join('\n')
}

function visionImageNames(body) {
  const names = []
  for (const line of messageText(body).split(/\r?\n/)) {
    const match = line.match(
      /^\s*-\s+(\d{4}-[0-9a-f]{12}-(?:photo|ink)\.[a-z0-9]+)\s*\|/i,
    )
    if (match && !names.includes(match[1])) names.push(match[1])
  }
  return names
}

function visionEvidence(body) {
  const names = visionImageNames(body)
  if (names.length === 0) return '视觉证据：已逐图读取本批图片。'
  return names
    .map((name) => {
      const handwriting = /-ink\./i.test(name)
      return `${name}\n${handwriting ? '手写文字：姓名林岚。' : '图片文字：编号 R27。'}`
    })
    .join('\n\n')
}

const server = http.createServer(async (req, res) => {
  try {
    // ── 健康检查 ──
    if (req.method === 'GET' && req.url === '/health') {
      return sendJson(res, 200, { status: 'ok', ...state, calls: calls.length })
    }

    // ── 控制面 ──
    if (req.method === 'POST' && req.url === '/control/audio-fail') {
      const body = JSON.parse((await readBody(req)).toString() || '{}')
      state.audioFail = body.enabled === true
      record({ kind: 'control', action: 'audio-fail', audioFail: state.audioFail })
      return sendJson(res, 200, state)
    }

    if (req.method === 'POST' && req.url === '/control/delay') {
      const body = JSON.parse((await readBody(req)).toString() || '{}')
      if (Number.isFinite(body.audioDelayMs) && body.audioDelayMs >= 0) {
        state.audioDelayMs = body.audioDelayMs
      }
      if (Number.isFinite(body.textDelayMs) && body.textDelayMs >= 0) {
        state.textDelayMs = body.textDelayMs
      }
      record({ kind: 'control', action: 'delay', ...state })
      return sendJson(res, 200, state)
    }

    // ── 断言用：读调用记录 / 重置 ──
    if (req.method === 'GET' && req.url === '/__calls') {
      return sendJson(res, 200, calls)
    }

    if (req.method === 'POST' && req.url === '/__reset') {
      calls.length = 0
      state.audioCalls = 0
      state.visionCalls = 0
      state.textCalls = 0
      state.otherCalls = 0
      return sendJson(res, 200, { ok: true })
    }

    // ── 模拟 Chat Completions ──
    if (req.method !== 'POST' || !req.url.endsWith('/chat/completions')) {
      state.otherCalls++
      record({ kind: 'other', method: req.method, url: req.url })
      res.writeHead(404)
      return res.end()
    }

    const raw = await readBody(req)
    let body = {}
    try {
      body = JSON.parse(raw.toString())
    } catch {
      /* 请求体不是 JSON 也继续，按文本处理 */
    }

    const audio = isAudioRequest(body)
    const vision = !audio && isVisionRequest(body)
    record({
      kind: audio ? 'audio' : 'text',
      model: body.model,
      bytes: raw.length,
      vision: vision || undefined,
      imageInputs: vision ? visionImageNames(body).length : undefined,
      audioFail: audio ? state.audioFail : undefined,
    })

    if (audio) {
      state.audioCalls++
      await sleep(state.audioDelayMs)
      if (state.audioFail) {
        return sendJson(res, 500, {
          error: {
            message: 'synthetic upstream ASR failure',
            type: 'server_error',
          },
        })
      }
      // 固定的假转写文本：带时间轴，便于前端渲染验证
      const transcript =
        '0.0-1.5 | 老师：今天我们用真实浏览器核对笔记处理流程。\n' +
        '1.5-3.0 | 学生：我们看到了任务阶段、尝试次数和恢复入口。'
      return sendJson(res, 200, {
        id: 'chatcmpl-fake-audio-' + state.audioCalls,
        object: 'chat.completion',
        created: Math.floor(Date.now() / 1000),
        model: body.model || 'fake-asr',
        choices: [
          {
            index: 0,
            message: { role: 'assistant', content: transcript },
            finish_reason: 'stop',
          },
        ],
        usage: {
          prompt_tokens: 123,
          completion_tokens: 42,
          total_tokens: 165,
          prompt_tokens_details: { audio_tokens: 96 },
          seconds: 3.0,
        },
      })
    }

    if (vision) {
      state.visionCalls++
      state.textCalls++
      await sleep(state.textDelayMs)
      return sendJson(res, 200, {
        id: 'chatcmpl-fake-vision-' + state.visionCalls,
        object: 'chat.completion',
        created: Math.floor(Date.now() / 1000),
        model: body.model || 'fake-vision',
        choices: [
          {
            index: 0,
            message: { role: 'assistant', content: visionEvidence(body) },
            finish_reason: 'stop',
          },
        ],
        usage: { prompt_tokens: 90, completion_tokens: 30, total_tokens: 120 },
      })
    }

    state.textCalls++
    await sleep(state.textDelayMs)
    return sendJson(res, 200, {
      id: 'chatcmpl-fake-text-' + state.textCalls,
      object: 'chat.completion',
      created: Math.floor(Date.now() / 1000),
      model: body.model || 'fake-text',
      choices: [
        {
          index: 0,
          message: {
            role: 'assistant',
            content: JSON.stringify({
              note: '这是来自 fake-ai-server 的固定文本响应',
            }),
          },
          finish_reason: 'stop',
        },
      ],
      usage: { prompt_tokens: 80, completion_tokens: 20, total_tokens: 100 },
    })
  } catch (err) {
    record({ kind: 'error', message: String(err) })
    try {
      sendJson(res, 500, { error: { message: 'fake-ai-server internal error' } })
    } catch {
      /* 响应已开始时忽略 */
    }
  }
})

server.listen(port, '127.0.0.1', () => {
  // 只有这行输出，方便 CI 里 grep 判断就绪
  console.log(`fake-ai-server listening on http://127.0.0.1:${port}`)
})

// 优雅退出：CI 的 always() 步骤会发 SIGTERM
for (const sig of ['SIGTERM', 'SIGINT']) {
  process.on(sig, () => {
    server.close(() => process.exit(0))
    setTimeout(() => process.exit(0), 3000)
  })
}
