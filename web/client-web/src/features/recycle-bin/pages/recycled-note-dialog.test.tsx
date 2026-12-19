// @vitest-environment jsdom
import { Blob as NodeBlob } from 'node:buffer'
import { createHash, webcrypto } from 'node:crypto'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { bindBrowserRequestSession, type BrowserRequestSession } from '@/api/client'
import { setApiBase } from '@/lib/apiBase'
import type { UnifiedRecycleBinItem } from '../api'
import { RecycleBinPage } from './recycle-bin-page'

const auth = {
  user: { id: 'owner', role: 'user' },
  hostChannel: 'browser',
  browserSession: null as BrowserRequestSession | null,
}
vi.mock('@/features/auth/auth-context', () => ({ useAuth: () => auth }))

const note: UnifiedRecycleBinItem = {
  domain: 'notes', type: 'note', id: '11111111-1111-4111-8111-111111111111', title: '项目会议',
  recycledAt: '2026-12-10T10:00:00Z', source: 'native', affectedCount: 1, revision: 'revision-a',
}
const second = { ...note, id: '22222222-2222-4222-8222-222222222222', title: '培训课', revision: 'revision-b' }
const versionId = '33333333-3333-4333-8333-333333333333'
const listPath = '/api/v1/recycle-bin?domain=all&page=1&pageSize=50'
const root = '/api/v1/native-notes'
const detailPath = (id: string) => root + '/mcp/notes/' + id + '?includeResults=true&versionLimit=1'
const versionPath = root + '/versions/' + versionId
const resultPath = root + '/derived-artifacts/record/versions/manual'
const taskPath = root + '/asr-tasks'
const segmentPath = (offset: number) => taskPath + '/current/segments?offset=' + offset + '&limit=20'
const resultMarkdown = '手动校对的完整记录'
const manual = {
  versionId: 'manual', author: 'User', sourceVersionId: versionId, isHead: true,
  contentSha256: createHash('sha256').update(resultMarkdown).digest('hex'), hasConflict: false,
}
const record = {
  artifactId: 'record', kind: 'CompleteRecord', headVersionId: 'manual',
  versions: [{ ...manual, author: 'Model', versionId: 'newer', isHead: false }, manual],
}
const result = { ...manual, artifactId: 'record', kind: 'CompleteRecord', contentMarkdown: resultMarkdown }
const task = { noteId: note.id, versionId, taskId: 'current', isCanonicalInitial: true, phase: 'Stopped' }
const files = [
  { kind: 'Document', path: 'note.json', body: 'document' },
  { kind: 'Photo', path: 'assets/photo.png', body: 'photo-bytes', blockId: 'pic' },
  { kind: 'InkPreview', path: 'assets/ink.png', body: 'ink-bytes', blockId: 'ink' },
  { kind: 'AudioChunk', path: 'recordings/voice/s0001-c000001.opus', body: 'OggS-voice' },
  { kind: 'Photo', path: 'assets/extra.jpg', body: 'extra-bytes', blockId: 'extra' },
].map(({ body, ...file }, index) => ({
  ...file, index, sha256: createHash('sha256').update(body).digest('hex'), sizeBytes: body.length,
  partCount: 1, uploadedParts: [0],
}))
const upload = { noteId: note.id, versionId, phase: 'Uploaded', isCurrent: true, files }
const detail = {
  noteId: note.id, status: 'Recycled', revision: note.revision, currentVersionId: versionId,
  current: upload, versions: [upload], derivedArtifacts: [record],
}

function material(source = upload, text = '三月交付原稿') {
  const { noteId, versionId: id } = source
  return {
    upload: source,
    inputJson: JSON.stringify({
      id, recordings: source.files.some((file) => file.kind === 'AudioChunk') ? [{ id: 'voice' }] : [],
      note: {
        id: noteId, revision: 3, summary: '确认交付时间', overview: '预算和人员安排', tags: ['工作', '会议'],
        blocks: [
          { id: 'body', kind: 'markdown', text },
          { id: 'pic', kind: 'photo', assetId: 'photo', mimeType: 'image/png', sha256: files[1].sha256 },
          { id: 'ink', kind: 'ink', ink: { width: 120, height: 100, strokes: [] } },
          { id: 'extra', kind: 'photo', assetId: 'extra', mimeType: 'image/jpeg', sha256: files[4].sha256, placement: 'materialOnly' },
        ],
      },
    }),
    manifestJson: JSON.stringify({ noteId, versionId: id, revision: 3, files: source.files }),
  }
}

let client: QueryClient
const responses = new Map<string, () => Response | Promise<Response>>()
const createUrl = vi.fn((blob: Blob) => 'blob:preview-' + blob.type)
const revokeUrl = vi.fn()

function envelope(data: unknown, status = 200) {
  return Response.json({ code: status === 200 ? 0 : status * 100 + 1, message: '内部错误详情', data }, { status })
}

function reply(path: string, data: unknown, status = 200) {
  responses.set(path, () => envelope(data, status))
}

function list(...items: UnifiedRecycleBinItem[]) {
  reply(listPath, { page: 1, pageSize: 50, totalCount: items.length, items })
}

function delay(path: string) {
  let release!: (response: Response) => void
  const pending = new Promise<Response>((resolve) => { release = resolve })
  responses.set(path, () => pending)
  return async (data: unknown) => {
    await act(async () => {
      release(envelope(data))
      await pending
    })
  }
}

function paths() {
  return vi.mocked(fetch).mock.calls.map(([url]) => String(url))
}

function page() {
  return <QueryClientProvider client={client}><MemoryRouter><RecycleBinPage /></MemoryRouter></QueryClientProvider>
}

async function open(item = note) {
  fireEvent.click(await screen.findByRole('button', { name: '查看 ' + item.title }))
  return within(await screen.findByRole('dialog', { name: item.title }))
}

async function tab(name: string) {
  await userEvent.click(screen.getByRole('tab', { name }))
}

beforeEach(() => {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  setApiBase('')
  auth.user.id = 'owner'
  auth.browserSession = bindBrowserRequestSession()
  vi.stubGlobal('crypto', webcrypto)
  vi.stubGlobal('Blob', NodeBlob)
  vi.stubGlobal('URL', Object.assign(class extends URL {}, { createObjectURL: createUrl, revokeObjectURL: revokeUrl }))
  // Keep the actual query client, API wrappers, transport fences and material parser in the test path.
  vi.stubGlobal('fetch', vi.fn(async (url: RequestInfo | URL) => {
    const respond = responses.get(String(url))
    if (!respond) throw new Error('Unexpected request: ' + url)
    return respond()
  }))
  list(note)
  reply(detailPath(note.id), detail)
  reply(versionPath, material())
  reply(resultPath, result)
})

afterEach(() => {
  cleanup()
  client.clear()
  const unexpected = vi.mocked(fetch).mock.calls.filter(([url, init]) =>
    !responses.has(String(url)) || (init?.method ?? 'GET') !== 'GET' || init?.body != null)
  auth.browserSession?.invalidate()
  responses.clear()
  vi.unstubAllGlobals()
  vi.clearAllMocks()
  expect(unexpected).toEqual([])
})

describe('回收站笔记只读查看', () => {
  it('只为笔记提供查看入口，按已知版本展示原稿、总结、概览和手改结果，关闭后保留选择', async () => {
    list(note, { ...note, id: 'folder', type: 'folder', title: '笔记文件夹' },
      { ...note, id: 'file', domain: 'files', type: 'file', title: '普通文件' })
    render(page())
    fireEvent.click(await screen.findByRole('checkbox', { name: '选择 项目会议' }))
    expect(screen.getAllByRole('button', { name: /^查看 / })).toHaveLength(1)
    expect(paths()).toEqual([listPath])
    const dialog = await open()
    expect(await dialog.findByText('三月交付原稿')).toBeTruthy()
    expect(dialog.getByText('标签 · 工作、会议')).toBeTruthy()
    expect(dialog.queryByRole('textbox')).toBeNull()
    expect(dialog.queryByRole('button', { name: /编辑|保存|继续|停止|恢复|永久删除|重新处理/ })).toBeNull()
    expect(dialog.queryByRole('button', { name: /第 4 块/ })).toBeNull()
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath])
    expect(vi.mocked(fetch).mock.calls[1][1]?.cache).toBe('no-store')

    await tab('总结')
    expect(dialog.getByRole('tabpanel').textContent).toBe('确认交付时间')
    await userEvent.keyboard('{ArrowRight}')
    expect(await dialog.findByText('预算和人员安排')).toBeTruthy()
    await userEvent.keyboard('{Home}')
    expect(await dialog.findByText('三月交付原稿')).toBeTruthy()
    await tab('整理结果')
    expect(await dialog.findByText('手动校对的完整记录')).toBeTruthy()
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath, resultPath])
    fireEvent.click(dialog.getByRole('button', { name: '关闭' }))
    expect(screen.getByText('已选择 1 项，可跨领域恢复或永久删除')).toBeTruthy()
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: '查看 项目会议' })))
  })

  it('按需读取照片、手写预览和录音的实存字节，隔离单份坏材料并释放预览地址', async () => {
    const file = (index: number) => versionPath + '/files/' + index
    responses.set(file(1), () => new Response('photo-bytes'))
    responses.set(file(2), () => new Response('ink-bytes'))
    responses.set(file(3), () => new Response('OggS-voice'))
    responses.set(file(4), () => new Response('wrong-bytes'))
    render(page())
    const dialog = await open()
    fireEvent.click(await dialog.findByRole('button', { name: '照片 · 第 2 块' }))
    expect((await dialog.findByRole('img', { name: '照片 1' })).getAttribute('src')).toBe('blob:preview-image/png')
    expect(await createUrl.mock.calls[0][0].text()).toBe('photo-bytes')
    fireEvent.click(dialog.getByRole('button', { name: /照片 4/ }))
    expect(await dialog.findByText(/这份材料暂时无法预览/)).toBeTruthy()
    expect(createUrl).toHaveBeenCalledTimes(1)
    expect(revokeUrl).toHaveBeenCalledWith('blob:preview-image/png')
    fireEvent.click(dialog.getByRole('button', { name: /手写卡片 2/ }))
    expect(await dialog.findByRole('img', { name: '手写卡片 2' })).toBeTruthy()
    expect(await createUrl.mock.calls[1][0].text()).toBe('ink-bytes')
    fireEvent.click(dialog.getByRole('button', { name: /录音片段 3/ }))
    expect((await dialog.findByLabelText('录音片段 3')).getAttribute('src')).toBe('blob:preview-audio/ogg')
    expect(await createUrl.mock.calls[2][0].text()).toBe('OggS-voice')
    fireEvent.click(dialog.getByRole('button', { name: '关闭' }))
    expect(revokeUrl).toHaveBeenCalledWith('blob:preview-audio/ogg')
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath, file(1), file(4), file(2), file(3)])
  })

  it('无完整版本时可读已确认的原稿和分块进度，避免下载未提交的文件或发起任务', async () => {
    const pending = {
      ...upload, phase: 'Uploading', isCurrent: false,
      files: files.map((file, index) => ({ ...file, uploadedParts: index < 2 ? [0] : [] })),
    }
    reply(detailPath(note.id), { ...detail, currentVersionId: null, current: null, versions: [pending], derivedArtifacts: [] })
    reply(versionPath, material(pending, '首次上传中保存的原稿'))
    render(page())
    const dialog = await open()
    expect(await dialog.findByText('首次上传中保存的原稿')).toBeTruthy()
    expect(dialog.getByText(/上传尚未完成/)).toBeTruthy()
    await tab('原始材料')
    expect(dialog.getByText('已上传 2 / 5 个分块')).toBeTruthy()
    expect(dialog.getByRole('button', { name: /照片 1/ }).hasAttribute('disabled')).toBe(true)
    await userEvent.keyboard('{End}')
    expect(await dialog.findByText('暂无已完成的转写。')).toBeTruthy()
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath])
  })

  it('缺少材料版本时仍可读取服务器保留的有效结果', async () => {
    reply(detailPath(note.id), { ...detail, currentVersionId: null, current: null, versions: [] })
    render(page())
    const dialog = await open()
    expect(await dialog.findByText(/暂无完整版本/)).toBeTruthy()
    await tab('整理结果')
    expect(await dialog.findByText('手动校对的完整记录')).toBeTruthy()
    expect(paths()).toEqual([listPath, detailPath(note.id), resultPath])
  })

  it('已确认为无录音的笔记只读原稿，跳过账号转写任务列表', async () => {
    const silent = { ...upload, files: files.filter((file) => file.kind !== 'AudioChunk').map((file, index) => ({ ...file, index })) }
    reply(detailPath(note.id), {
      ...detail, current: silent, versions: [silent], processing: { noteId: note.id, versionId, asr: { state: 'NotApplicable' } },
    })
    reply(versionPath, material(silent))
    render(page())
    const dialog = await open()
    await dialog.findByText('三月交付原稿')
    await tab('转写')
    expect(dialog.getByText('这篇笔记没有录音。')).toBeTruthy()
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath])
  })

  it('原稿缺失时仍读取同笔记同版本的有效转写，下一页失败时保留已读片段并可重试', async () => {
    reply(versionPath, null, 404)
    reply(taskPath, [
      { ...task, noteId: second.id, taskId: 'foreign' }, { ...task, versionId: 'old', taskId: 'old' },
      { ...task, isCanonicalInitial: false, taskId: 'child' }, { ...task, attemptId: 'attempt' },
    ])
    reply(segmentPath(0), { total: 4, offset: 0, items: [
      { index: 0, status: 'Succeeded', transcript: '已核对的开场', evidenceId: 'e0' },
      { index: 1, status: 'Failed', transcript: '失败响应正文' },
      { index: 2, status: 'Succeeded', transcript: '缺少证据的旧日志' },
    ] })
    reply(segmentPath(3), null, 503)
    render(page())
    const dialog = await open()
    expect(await dialog.findByText(/原稿和材料暂时无法读取/)).toBeTruthy()
    await tab('转写')
    expect(await dialog.findByText('已核对的开场')).toBeTruthy()
    expect(dialog.queryByText(/失败响应正文|缺少证据的旧日志/)).toBeNull()
    fireEvent.click(dialog.getByRole('button', { name: '读取更多转写' }))
    expect(await dialog.findByText('转写片段读取失败。')).toBeTruthy()
    expect(dialog.getByText('已核对的开场')).toBeTruthy()
    reply(segmentPath(3), { total: 4, offset: 3, items: [
      { index: 3, status: 'Succeeded', transcript: '在途回执内容', evidenceId: 'e3' },
    ] })
    fireEvent.click(dialog.getByRole('button', { name: '重试读取后续转写' }))
    expect(await dialog.findByText('在途回执内容')).toBeTruthy()
    expect(dialog.getAllByText('已核对的开场')).toHaveLength(1)
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath, taskPath,
      segmentPath(0), segmentPath(3), segmentPath(3)])
  })

  it('兼容无尝试标识的旧转写，重新读取后显示迟到成功片段', async () => {
    reply(taskPath, [task])
    reply(segmentPath(0), { total: 1, offset: 0, items: [{ index: 0, status: 'Running', transcript: '中间输出' }] })
    render(page())
    const dialog = await open()
    await dialog.findByText('三月交付原稿')
    await tab('转写')
    expect(await dialog.findByText('暂无已完成的转写。')).toBeTruthy()
    expect(dialog.queryByText('中间输出')).toBeNull()
    reply(segmentPath(0), { total: 1, offset: 0, items: [{ index: 0, status: 'Succeeded', transcript: '完整的旧任务结果' }] })
    fireEvent.click(dialog.getByRole('button', { name: '重新读取' }))
    await dialog.findByText('三月交付原稿')
    await tab('转写')
    expect(await dialog.findByText('完整的旧任务结果')).toBeTruthy()
    expect(paths().filter((path) => path === detailPath(note.id))).toHaveLength(2)
  })

  it('一个结果身份变化时独立显示另一个来源匹配的已生成结果', async () => {
    const candidateMarkdown = '待核对的独立分析'
    const candidate = {
      ...manual, author: 'Model', versionId: 'draft', isHead: false,
      contentSha256: createHash('sha256').update(candidateMarkdown).digest('hex'),
    }
    const analysis = {
      artifactId: 'analysis', kind: 'IndependentAnalysis', headVersionId: null,
      versions: [
        { ...candidate, versionId: 'discarded', hasConflict: true },
        { ...candidate, versionId: 'old', sourceVersionId: 'older-material' }, candidate,
      ],
    }
    const analysisPath = root + '/derived-artifacts/analysis/versions/draft'
    reply(detailPath(note.id), { ...detail, derivedArtifacts: [record, analysis] })
    reply(resultPath, { ...result, versionId: 'unrelated', contentMarkdown: '其他版本的正文' })
    reply(analysisPath, { ...candidate, artifactId: 'analysis', kind: analysis.kind, contentMarkdown: candidateMarkdown })
    render(page())
    const dialog = await open()
    await dialog.findByText('三月交付原稿')
    await tab('整理结果')
    expect(await dialog.findByText('待核对的独立分析')).toBeTruthy()
    expect(dialog.getByText('独立分析 · 尚未采用')).toBeTruthy()
    expect(await dialog.findByText('完整记录暂时无法读取。')).toBeTruthy()
    expect(dialog.queryByText('其他版本的正文')).toBeNull()
    expect(paths().slice(3).sort()).toEqual([resultPath, analysisPath].sort())
  })

  it('整理正文与服务器摘要不一致时不显示该正文', async () => {
    reply(resultPath, { ...result, contentMarkdown: '被替换的整理正文' })
    render(page())
    const dialog = await open()
    await dialog.findByText('三月交付原稿')
    await tab('整理结果')
    expect(await dialog.findByText('完整记录暂时无法读取。')).toBeTruthy()
    expect(dialog.queryByText('被替换的整理正文')).toBeNull()
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath, resultPath])
  })

  it.each([404, 409, 410])('清理中或已丢失的回收项返回 %i 时停止后续请求', async (status) => {
    reply(detailPath(note.id), null, status)
    render(page())
    const dialog = await open()
    expect(await dialog.findByText(/可能正在清理/)).toBeTruthy()
    expect(dialog.queryByText('内部错误详情')).toBeNull()
    expect(paths()).toEqual([listPath, detailPath(note.id)])
  })

  it.each([
    { status: 'Active' }, { status: 'Purging' }, { revision: 'new-deletion' }, { noteId: second.id },
    { current: { ...upload, noteId: second.id } }, { current: { ...upload, versionId: 'different' } },
  ])('拒绝使用已失效或不匹配的回收快照 %o', async (change) => {
    reply(detailPath(note.id), { ...detail, ...change })
    render(page())
    const dialog = await open()
    expect(await dialog.findByText(/回收记录已变化/)).toBeTruthy()
    expect(dialog.queryByRole('tablist')).toBeNull()
    expect(paths()).toEqual([listPath, detailPath(note.id)])
  })

  it('详情读取失败后可重新读取，列表刷新移除该项时清空已读内容', async () => {
    reply(detailPath(note.id), null, 503)
    render(page())
    const dialog = await open()
    expect(await dialog.findByText(/笔记读取失败/)).toBeTruthy()
    expect(dialog.queryByText('内部错误详情')).toBeNull()
    reply(detailPath(note.id), detail)
    fireEvent.click(dialog.getByRole('button', { name: '重新读取' }))
    expect(await dialog.findByText('三月交付原稿')).toBeTruthy()
    list()
    await act(async () => { await client.invalidateQueries({ queryKey: ['unified-recycle-bin'] }) })
    expect(await dialog.findByText(/可能正在清理/)).toBeTruthy()
    expect(dialog.queryByText('三月交付原稿')).toBeNull()
    expect(dialog.queryByRole('button', { name: '重新读取' })).toBeNull()
    expect(paths()).toEqual([listPath, detailPath(note.id), detailPath(note.id), versionPath, listPath])
  })

  it('重开同一条目先核对回收状态，已移出回收站时不复用上次的正文', async () => {
    render(page())
    const first = await open()
    await first.findByText('三月交付原稿')
    await userEvent.keyboard('{Escape}')
    const release = delay(detailPath(note.id))
    const reopened = await open()
    expect(reopened.getByText('正在读取笔记…')).toBeTruthy()
    expect(reopened.queryByText('三月交付原稿')).toBeNull()
    await release({ ...detail, status: 'Active' })
    expect(await reopened.findByText(/回收记录已变化/)).toBeTruthy()
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath, detailPath(note.id)])
  })

  it('已知版本返回其他笔记的材料时不显示原稿、预览或摘要', async () => {
    reply(versionPath, material({ ...upload, noteId: second.id }, '错误归属的原稿'))
    render(page())
    const dialog = await open()
    await dialog.findByText(/原稿和材料暂时无法读取/)
    expect(dialog.queryByText('错误归属的原稿')).toBeNull()
    await tab('原始材料')
    expect(dialog.queryByRole('button', { name: /照片|录音/ })).toBeNull()
    await tab('总结')
    expect(dialog.queryByText('确认交付时间')).toBeNull()
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath])
  })

  it('切换条目时取消前一项的读取，迟到的详情不能为新条目请求原稿', async () => {
    list(note, second)
    const release = delay(detailPath(note.id))
    const current = { ...upload, noteId: second.id, versionId: 'second-version' }
    reply(detailPath(second.id), {
      ...detail, noteId: second.id, revision: second.revision, currentVersionId: current.versionId,
      current, versions: [current], derivedArtifacts: [],
    })
    reply(root + '/versions/second-version', material(current, '第二篇的正文'))
    render(page())
    const first = await open()
    await first.findByText('正在读取笔记…')
    const signal = vi.mocked(fetch).mock.calls[1][1]?.signal
    fireEvent.click(first.getByRole('button', { name: '关闭' }))
    const next = await open(second)
    expect(await next.findByText('第二篇的正文')).toBeTruthy()
    expect(signal?.aborted).toBe(true)
    await release(detail)
    expect(next.getByText('第二篇的正文')).toBeTruthy()
    expect(paths()).toEqual([listPath, detailPath(note.id), detailPath(second.id), root + '/versions/second-version'])
  })

  it('不同账号使用相同笔记和版本标识时隔离列表、选择、已打开的笔记和迟到的原稿', async () => {
    const release = delay(versionPath)
    const view = render(page())
    fireEvent.click(await screen.findByRole('checkbox', { name: '选择 项目会议' }))
    const first = await open()
    await first.findByText('正在读取原稿…')
    const signal = vi.mocked(fetch).mock.calls[2][1]?.signal
    auth.browserSession?.invalidate()
    auth.browserSession = null
    view.rerender(page())
    expect(screen.queryByRole('dialog')).toBeNull()
    expect(screen.queryByText(note.title)).toBeNull()
    expect(signal?.aborted).toBe(true)

    const other = { ...note, title: '另一账号的项目' }
    list(other)
    reply(versionPath, material(upload, '新账号原稿'))
    auth.user.id = 'other'
    auth.browserSession = bindBrowserRequestSession()
    view.rerender(page())
    await screen.findByText(other.title)
    expect(screen.queryByText(note.title)).toBeNull()
    expect(screen.queryByText(/已选择 1 项/)).toBeNull()
    const current = await open(other)
    expect(await current.findByText('新账号原稿')).toBeTruthy()
    await release(material(upload, '旧账号的迟到正文'))
    expect(current.queryByText('旧账号的迟到正文')).toBeNull()
    expect(current.getByText('新账号原稿')).toBeTruthy()
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath, listPath, detailPath(note.id), versionPath])
  })

  it('原会话已失效时阻止向新会话继续请求材料和整理结果', async () => {
    render(page())
    const dialog = await open()
    await dialog.findByText('三月交付原稿')
    auth.browserSession?.invalidate()
    await tab('整理结果')
    expect(await dialog.findByText('完整记录暂时无法读取。')).toBeTruthy()
    await tab('原始材料')
    fireEvent.click(dialog.getByRole('button', { name: /照片 1/ }))
    expect(await dialog.findByText(/这份材料暂时无法预览/)).toBeTruthy()
    expect(paths()).toEqual([listPath, detailPath(note.id), versionPath])
    expect(createUrl).not.toHaveBeenCalled()
  })
})
