import { createHash } from 'node:crypto'
import { describe, expect, it } from 'vitest'
import {
  assertBrowserUrl,
  assertProxyMatchesApi,
  assertVersionProbeResponse,
  decodeViteRawModule,
  evaluateDiagnostics,
  isAllowedBrowserRequest,
  parseIsolatedTargets,
  validateRetryEvidence,
  versionFingerprint,
  versionSourceBinding,
} from './qa-b10-evidence.mjs'

const head = 'a'.repeat(40)
const version = {
  version: `26.11.1478-pr.628+${head.slice(0, 7)}`,
  latestVersion: `26.11.1478-pr.628+${head.slice(0, 7)}`,
  capabilities: ['mobileItemResultsV1', 'androidEmbedV1'],
  checkedAt: '2026-11-29T09:04:08Z',
  error: null,
  windowsVersion: '26.11.1257',
  androidVersion: '26.11.1360',
  shellWindowsVersion: '26.11.1257',
  shellAndroidVersion: '26.11.1360',
  webVersion: 'unknown',
  webSha: 'unknown',
  webBuiltAt: 'unknown',
}

function withHash(text: string) {
  return {
    text,
    bytes: Buffer.byteLength(text),
    sha256: createHash('sha256').update(text).digest('hex'),
  }
}

const versionId = '7d7007bb-3ee1-48f0-956a-ef837a3644f4'
const beginPath = '/api/v1/native-notes/versions'
const clonePath = `/api/v1/native-notes/versions/${'8'.repeat(8)}-0000-4000-8000-000000000000/clone`
const completePath = `/api/v1/native-notes/versions/${versionId}/complete`
const runtime = { environment: 'Test', databaseName: 'pim_b10_acceptance' }
const versionResult = { body: version, runtime }

describe('B10 隔离地址', () => {
  const validTargets = {
    PIM_WEB_BASE: 'http://127.0.0.1:3321',
    PIM_API_TARGET: 'http://127.0.0.1:58463',
    PIM_B10_DATABASE_NAME: 'pim_b10_acceptance',
  }

  it('接受独立的 http loopback 根地址', () => {
    expect(parseIsolatedTargets({ ...validTargets, PIM_WEB_BASE: 'http://127.0.0.1:3321/' })).toMatchObject({
      webBase: 'http://127.0.0.1:3321',
      apiTarget: 'http://127.0.0.1:58463',
      webPort: '3321',
      apiPort: '58463',
      expectedDatabaseName: 'pim_b10_acceptance',
    })
    expect(parseIsolatedTargets({ ...validTargets, PIM_WEB_BASE: 'http://localhost:3321', PIM_API_TARGET: 'http://[::1]:58463' }).apiHost).toBe('::1')
  })

  it.each([
    ['缺少变量', {}, /需要 PIM_WEB_BASE/],
    ['缺少专用隔离库名', { ...validTargets, PIM_B10_DATABASE_NAME: '' }, /PIM_B10_DATABASE_NAME/],
    ['生产库名', { ...validTargets, PIM_B10_DATABASE_NAME: 'pim_prod' }, /pim_b10_/],
    ['HTTPS Vite', { ...validTargets, PIM_WEB_BASE: 'https://127.0.0.1:3321' }, /http/],
    ['非 loopback Vite', { ...validTargets, PIM_WEB_BASE: 'http://10.0.0.2:3321' }, /loopback/],
    ['Vite 非 3321', { ...validTargets, PIM_WEB_BASE: 'http://127.0.0.1:3000' }, /3321/],
    ['Vite 带路径', { ...validTargets, PIM_WEB_BASE: 'http://127.0.0.1:3321/path' }, /根地址/],
    ['API 默认端口', { ...validTargets, PIM_API_TARGET: 'http://127.0.0.1' }, /显式指定端口/],
    ['API 使用 Vite 端口', { ...validTargets, PIM_API_TARGET: 'http://localhost:3321' }, /3321/],
    ['API 使用 5858', { ...validTargets, PIM_API_TARGET: 'http://127.0.0.1:5858' }, /5858/],
    ['API 使用本机反向代理端口', { ...validTargets, PIM_API_TARGET: 'http://127.0.0.1:443' }, /443/],
    ['API 使用 PostgreSQL 端口', { ...validTargets, PIM_API_TARGET: 'http://127.0.0.1:5432' }, /5432/],
    ['API 带查询', { ...validTargets, PIM_API_TARGET: 'http://127.0.0.1:58463/?a=1' }, /根地址/],
    ['API 带凭据', { ...validTargets, PIM_API_TARGET: 'http://u:p@127.0.0.1:58463/' }, /根地址/],
    ['API 非 loopback', { ...validTargets, PIM_API_TARGET: 'http://192.168.1.9:58463' }, /loopback/],
  ])('拒绝%s', (_name, env, expected) => {
    expect(() => parseIsolatedTargets(env)).toThrow(expected)
  })

  it('只允许浏览器访问 Vite 自己的 http loopback origin', () => {
    const webBase = 'http://127.0.0.1:3321'
    expect(isAllowedBrowserRequest(`${webBase}/login`, webBase)).toBe(true)
    expect(isAllowedBrowserRequest(`${webBase}/api/version`, webBase)).toBe(true)
    expect(isAllowedBrowserRequest('https://127.0.0.1:3321/login', webBase)).toBe(false)
    expect(isAllowedBrowserRequest('http://127.0.0.1:58463/api/version', webBase)).toBe(false)
    expect(isAllowedBrowserRequest('http://localhost:3321/login', webBase)).toBe(false)
    expect(isAllowedBrowserRequest('http://u:p@127.0.0.1:3321/login', webBase)).toBe(false)
    expect(() => assertBrowserUrl('http://10.0.0.2:3321/login', webBase)).toThrow(/逃出/)
  })

  it('拒绝跟随 HTTP 重定向和跨源最终 URL', () => {
    const apiOrigin = 'http://127.0.0.1:58463'
    expect(() => assertVersionProbeResponse({
      status: 200,
      url: `${apiOrigin}/api/version`,
      redirected: false,
    }, apiOrigin, 'PIM_API_TARGET')).not.toThrow()
    expect(() => assertVersionProbeResponse({
      status: 302,
      url: `${apiOrigin}/api/version`,
      redirected: false,
    }, apiOrigin, 'PIM_API_TARGET')).toThrow(/重定向/)
    expect(() => assertVersionProbeResponse({
      status: 200,
      url: 'http://10.0.0.2:58463/api/version',
      redirected: true,
    }, apiOrigin, 'PIM_API_TARGET')).toThrow(/跟随了/)
    expect(() => assertVersionProbeResponse({
      status: 200,
      url: 'http://10.0.0.2:58463/api/version',
      redirected: false,
    }, apiOrigin, 'PIM_API_TARGET')).toThrow(/逃出了/)
    expect(() => assertVersionProbeResponse({
      status: 500,
      url: `${apiOrigin}/api/version`,
      redirected: false,
    }, apiOrigin, 'PIM_API_TARGET')).toThrow(/HTTP 500/)
  })
})

describe('B10 运行态源码绑定', () => {
  it('解码 Vite ?raw 模块且拒绝非模块响应', () => {
    const source = 'line1\nline2 "quoted" \\ slash\n'
    expect(decodeViteRawModule(`export default ${JSON.stringify(source)}`)).toBe(source)
    expect(decodeViteRawModule(
      `export default ${JSON.stringify(source)};\n//# sourceMappingURL=data:application/json;base64,e30=`,
    )).toBe(source)
    expect(() => decodeViteRawModule('<html>SPA fallback</html>')).toThrow(/export default/)
    expect(() => decodeViteRawModule('export default 42')).toThrow(/export default/)
  })

  it('只接受与当前 HEAD 匹配的版本尾缀', () => {
    expect(versionSourceBinding({ version: version.version }, head)).toMatchObject({
      status: 'SHA7-MATCHED',
      versionSha7: head.slice(0, 7),
      expectedSha7: head.slice(0, 7),
    })
    expect(versionSourceBinding({ version: '0.0.0-local' }, head)).toMatchObject({
      status: 'NOT-VERIFIED',
      versionSha7: null,
    })
    expect(versionSourceBinding({ version: '26.11.1478-dev+bbbbbbb' }, head)).toMatchObject({
      status: 'MISMATCH',
      versionSha7: 'bbbbbbb',
    })
    expect(versionSourceBinding({ version: '26.11.1478-dev+not-a-sha' }, head).status).toBe('INVALID')
  })
})

describe('B10 代理绑定', () => {
  it('忽略 checkedAt 差异，要求其余版本字段一致', () => {
    const proxied = { ...version, checkedAt: '2026-11-29T10:00:00Z' }
    expect(versionFingerprint(version)).toBe(versionFingerprint(proxied))
    expect(assertProxyMatchesApi(versionResult, { body: proxied, runtime }, 'http://127.0.0.1:58463', 'pim_b10_acceptance'))
      .toMatchObject({ apiVersion: version, proxyVersion: proxied, apiRuntime: runtime, proxyRuntime: runtime })
  })

  it('代理返回另一个 API 或 HTML 时失败', () => {
    expect(() => assertProxyMatchesApi(versionResult, { body: { ...version, version: '26.11.1400' }, runtime }, 'http://127.0.0.1:58463', 'pim_b10_acceptance'))
      .toThrow(/没有指向/)
    expect(() => assertProxyMatchesApi(versionResult, { body: '<!doctype html>', runtime }, 'http://127.0.0.1:58463', 'pim_b10_acceptance'))
      .toThrow(/没有指向/)
    expect(() => assertProxyMatchesApi({ body: {}, runtime }, versionResult, 'http://127.0.0.1:58463', 'pim_b10_acceptance'))
      .toThrow(/没有返回有效的/)
  })

  it('拒绝生产环境、错误数据库和未绑定的代理数据库', () => {
    expect(() => assertProxyMatchesApi(
      { body: version, runtime: { environment: 'Production', databaseName: 'pim_b10_acceptance' } },
      versionResult,
      'http://127.0.0.1:58463',
      'pim_b10_acceptance',
    )).toThrow(/Test/)
    expect(() => assertProxyMatchesApi(
      { body: version, runtime: { environment: 'Test', databaseName: 'pim_prod' } },
      versionResult,
      'http://127.0.0.1:58463',
      'pim_b10_acceptance',
    )).toThrow(/隔离库/)
    expect(() => assertProxyMatchesApi(
      versionResult,
      { body: version, runtime: { environment: 'Test', databaseName: 'pim_b10_other' } },
      'http://127.0.0.1:58463',
      'pim_b10_acceptance',
    )).toThrow(/指定的隔离库/)
  })
})

describe('B10 诊断判定', () => {
  const injected = [{ status: 503, method: 'POST', path: completePath }]
  const resourceFailure = { status: 503, method: 'POST', path: completePath }
  const base = {
    steps: [{ name: 'step', status: 'PASS' }],
    injectedFailures: injected,
    consoleErrors: ['Failed to load resource: the server responded with a status of 503 (Service Unavailable)'],
    pageErrors: [],
    failedRequests: [],
    resourceFailures: [resourceFailure],
    blockedRequests: [],
    worktreeStatus: '',
    head,
    repositoryRoot: '/repo',
    scriptSha256: '1'.repeat(64),
    evidenceScriptSha256: '2'.repeat(64),
    webSourceSha256: '2'.repeat(64),
    apiSourceBinding: 'SHA7-MATCHED',
    apiSourceSha7: head.slice(0, 7),
  }

  it('唯一注入失败被完整观测且工作树干净时通过', () => {
    expect(evaluateDiagnostics(base)).toMatchObject({
      passed: true,
      matchedInjectedFailures: 1,
      unobservedExpectedConsoleErrors: 0,
      cleanWorktree: true,
      headBound: true,
      headUnchanged: true,
      repositoryRootBound: true,
      scriptHashesBound: true,
      sourceBound: true,
    })
  })

  it.each([
    ['非预期 console error', { consoleErrors: [...base.consoleErrors, 'boom'] }],
    ['pageerror', { pageErrors: ['TypeError: boom'] }],
    ['API 请求失败', { failedRequests: [{ method: 'POST', path: '/api/v1/x', errorText: 'net::ERR_FAILED' }] }],
    ['非预期 5xx', { resourceFailures: [...base.resourceFailures, { status: 502, method: 'GET', path: '/api/v1/x' }] }],
    ['注入失败未被资源记录观测', { resourceFailures: [] }],
    ['注入失败未被 console 观测', { consoleErrors: [] }],
    ['两次注入', { injectedFailures: [...injected, ...injected] }],
    ['失败步骤', { steps: [{ name: 'step', status: 'FAIL' }] }],
    ['脏工作树', { worktreeStatus: ' M script.mjs' }],
    ['head 不是完整 SHA', { head: 'daa7806' }],
    ['运行期间 head 改变', { headAtFinish: 'b'.repeat(40) }],
    ['被拦截的跨源请求', { blockedRequests: [{ method: 'GET', path: '/api/version', origin: 'http://127.0.0.1:58463' }] }],
    ['证据脚本哈希无效', { evidenceScriptSha256: 'not-a-hash' }],
    ['运行中 Vite 源哈希无效', { webSourceSha256: '' }],
    ['运行中 Vite 源哈希与本地不一致', { webSourceSha256: '3'.repeat(64) }],
    ['API 源码绑定未验证', { apiSourceBinding: 'NOT-VERIFIED' }],
    ['API 版本 SHA 与 HEAD 不一致', { apiSourceSha7: 'b'.repeat(7) }],
    ['缺少 repositoryRoot', { repositoryRoot: '' }],
  ])('在%s时失败', (_name, override) => {
    expect(evaluateDiagnostics({ ...base, ...override }).passed).toBe(false)
  })
})

describe('B10 重试同一提交', () => {
  const beginBody = JSON.stringify({ versionId, noteId: 'note', manifestJson: '{}' })
  const completeBody = '{}'
  const begin = { method: 'POST', path: beginPath, body: withHash(beginBody) }
  const complete = { method: 'POST', path: completePath, body: withHash(completeBody) }
  const injected = [{ status: 503, method: 'POST', path: completePath, requestIndex: 0 }]

  it('接受初次 begin 与重试复用同一 versionId 和 complete 请求体', () => {
    expect(validateRetryEvidence({
      intentRequests: [begin, begin],
      completeRequests: [complete, complete],
      injectedFailures: injected,
    })).toMatchObject({ versionId, sameSubmission: true, intentRequests: [{ path: beginPath }, { path: beginPath }] })
  })

  it('支持初次保存和重试复用已有笔记的同一克隆版本', () => {
    const cloneBody = JSON.stringify({ expectedCurrentVersionId: 'source', material: { versionId } })
    const clone = { method: 'POST', path: clonePath, body: withHash(cloneBody) }
    expect(validateRetryEvidence({
      intentRequests: [clone, clone],
      completeRequests: [complete, complete],
      injectedFailures: injected,
    })).toMatchObject({ versionId, sameSubmission: true, intentRequests: [{ path: clonePath }, { path: clonePath }] })
  })

  it.each([
    ['没有 begin', { intentRequests: [] }],
    ['只发初次 begin', { intentRequests: [begin] }],
    ['重试时多次创建材料版本', { intentRequests: [begin, begin, begin] }],
    ['重试时创建不同材料版本', {
      intentRequests: [begin, { ...begin, body: withHash(beginBody.replace(versionId, 'b'.repeat(8) + '-0000-4000-8000-000000000000')) }],
    }],
    ['begin 请求体为空', { intentRequests: [{ ...begin, body: withHash('') }, { ...begin, body: withHash('') }] }],
    ['begin 路径异常', {
      intentRequests: [
        { ...begin, path: '/api/v1/native-notes/versions/not-a-uuid/clone' },
        { ...begin, path: '/api/v1/native-notes/versions/not-a-uuid/clone' },
      ],
    }],
    ['begin 请求体不是 JSON', {
      intentRequests: [{ ...begin, body: withHash('not-json') }, { ...begin, body: withHash('not-json') }],
    }],
    ['begin 缺少 versionId', {
      intentRequests: [
        { ...begin, body: withHash('{"noteId":"note"}') },
        { ...begin, body: withHash('{"noteId":"note"}') },
      ],
    }],
    ['complete 只发一次', { completeRequests: [complete] }],
    ['complete 发三次', { completeRequests: [complete, complete, complete] }],
    ['complete 方法变化', { completeRequests: [complete, { ...complete, method: 'PUT' }] }],
    ['complete 版本变化', {
      completeRequests: [complete, { ...complete, path: `/api/v1/native-notes/versions/${'b'.repeat(8)}-0000-4000-8000-000000000000/complete` }],
    }],
    ['complete 请求体变化', { completeRequests: [complete, { ...complete, body: withHash('{"x":1}') }] }],
    ['complete 请求体不是 JSON 对象', { completeRequests: [complete, { ...complete, body: withHash('[]') }] }],
    ['complete versionId 与 begin 不同', {
      intentRequests: [
        { ...begin, body: withHash(beginBody.replace(versionId, 'b'.repeat(8) + '-0000-4000-8000-000000000000')) },
        { ...begin, body: withHash(beginBody.replace(versionId, 'b'.repeat(8) + '-0000-4000-8000-000000000000')) },
      ],
    }],
    ['注入失败未命中首个 complete', {
      injectedFailures: [{ status: 503, method: 'POST', path: completePath, requestIndex: 1 }],
    }],
  ])('拒绝%s', (_name, override) => {
    expect(() => validateRetryEvidence({
      intentRequests: [begin, begin],
      completeRequests: [complete, complete],
      injectedFailures: injected,
      ...override,
    })).toThrow()
  })
})
