// @vitest-environment jsdom
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ApiError } from '@/api/client'
import { NoteTaskSuggestionsPanel } from './note-task-suggestions-panel'
import {
  confirmIntentScope,
  recommendationImportIntentScope,
  saveConfirmIntent,
  saveExtractionId,
} from './intent-storage'
import type {
  NoteTaskSuggestion,
  NoteTaskSuggestionDerivedImport,
} from './api'
import type { NoteDerivedVersion } from '../api'

const derived = vi.hoisted(() => ({
  version: vi.fn(),
}))
const api = vi.hoisted(() => ({
  list: vi.fn(),
  get: vi.fn(),
  startExtraction: vi.fn(),
  importDerivedRecommendations: vi.fn(),
  derivedRecommendationImport: vi.fn(),
  update: vi.fn(),
  confirm: vi.fn(),
  dismiss: vi.fn(),
  restore: vi.fn(),
  linkExisting: vi.fn(),
  recreate: vi.fn(),
}))
const calendarApi = vi.hoisted(() => ({
  list: vi.fn(),
}))
const taskBookApi = vi.hoisted(() => ({
  list: vi.fn(),
}))
vi.mock('../api', () => ({ noteDerivedApi: derived }))
vi.mock('./api', () => ({ noteTaskSuggestionsApi: api }))
vi.mock('@/features/calendar/api', () => ({ calendarsApi: calendarApi, taskBooksApi: taskBookApi }))

beforeAll(() => {
  if (!HTMLElement.prototype.hasPointerCapture) HTMLElement.prototype.hasPointerCapture = () => false
  if (!HTMLElement.prototype.releasePointerCapture) HTMLElement.prototype.releasePointerCapture = () => {}
  if (!HTMLElement.prototype.scrollIntoView) HTMLElement.prototype.scrollIntoView = () => {}
})

const userId = '11111111-1111-4111-8111-111111111111'
const serverBinding = 'https://synthetic.invalid'
const noteId = '22222222-2222-4222-8222-222222222222'
const artifactId = '33333333-3333-4333-8333-333333333333'
const versionId = '44444444-4444-4444-8444-444444444444'
const extractionId = '55555555-5555-4555-8555-555555555555'
const suggestionId = '66666666-6666-4666-8666-666666666666'
const suggestionRevision = '77777777-7777-4777-8777-777777777777'
const contentSha256 = 'a'.repeat(64)
const version: NoteDerivedVersion = {
  aiCallLogId: null,
  artifactId,
  author: 'Model',
  contentMarkdown: '明天给客户发送报价单。',
  contentSha256,
  createdAt: '2026-11-01T10:00:00Z',
  generationTaskId: null,
  hasConflict: false,
  inputSha256: 'b'.repeat(64),
  isHead: true,
  kind: 'CompleteRecord',
  manifestSha256: 'c'.repeat(64),
  modelEndpoint: null,
  modelProfileId: null,
  modelRevision: null,
  observedHeadVersionId: null,
  parentVersionId: null,
  planVersion: 'v1',
  promptVersion: 'p1',
  recommendations: [{
    kind: 'Task',
    title: '发送客户报价单',
    description: '核对报价单后发送。',
    priority: 5,
    due: null,
    start: null,
    end: null,
    timeZoneId: null,
    sourceReference: '明天给客户发送报价单。',
  }],
  sourceCompleteRecordVersionId: null,
  sourceVersionId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  versionId,
}
const suggestion: NoteTaskSuggestion = {
  artifactId,
  calendarId: null,
  confirmedAt: null,
  createdAt: '2026-11-01T10:01:00Z',
  description: '报价单需要在下午前核对。',
  dismissedAt: null,
  due: null,
  end: null,
  eventId: null,
  extractionId,
  id: suggestionId,
  kind: 'Task',
  noteId,
  ordinal: 0,
  priority: 5,
  revision: suggestionRevision,
  sourceContentSha256: contentSha256,
  sourceGenerationTaskId: null,
  sourceInputSha256: version.inputSha256,
  sourceManifestSha256: version.manifestSha256,
  sourceReference: '明天给客户发送报价单。',
  actionReference: '发送报价单',
  stableItemKey: 'stable-source-key',
  start: null,
  status: 'Draft',
  taskBookId: null,
  taskId: null,
  timeZoneId: null,
  title: '发送客户报价单',
  updatedAt: '2026-11-01T10:01:00Z',
  versionId,
}
const extraction: NoteTaskSuggestionDerivedImport = {
  artifactId,
  attemptCount: 1,
  createdAt: '2026-11-01T10:02:00Z',
  errorCode: null,
  errorMessage: null,
  finishedAt: null,
  id: extractionId,
  noteId,
  promptVersion: 'derived-recommendations-v1',
  requestId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
  revision: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
  versionId,
  sourceContentSha256: contentSha256,
  sourceGenerationTaskId: null,
  sourceInputSha256: version.inputSha256,
  sourceManifestSha256: version.manifestSha256,
  startedAt: '2026-11-01T10:02:00Z',
  sourceKind: 'DerivedRecommendations',
  status: 'Queued',
  suggestionCount: 0,
  updatedAt: '2026-11-01T10:02:00Z',
}

let client: QueryClient

function page(showTechnicalDetails = true) {
  client = new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: 0 },
      mutations: { retry: false },
    },
  })
  return render(
    <MemoryRouter>
      <QueryClientProvider client={client}>
        <NoteTaskSuggestionsPanel
          userId={userId}
          serverBinding={serverBinding}
          noteId={noteId}
          artifactId={artifactId}
          versionId={versionId}
          showTechnicalDetails={showTechnicalDetails}
        />
      </QueryClientProvider>
    </MemoryRouter>,
  )
}

beforeEach(() => {
  localStorage.clear()
  vi.resetAllMocks()
  derived.version.mockResolvedValue(version)
  api.list.mockResolvedValue({ total: 0, items: [] })
  api.startExtraction.mockResolvedValue(extraction)
  api.importDerivedRecommendations.mockResolvedValue(extraction)
  api.derivedRecommendationImport.mockResolvedValue(extraction)
  api.restore.mockResolvedValue(suggestion)
  api.linkExisting.mockResolvedValue(suggestion)
  api.recreate.mockResolvedValue(suggestion)
  calendarApi.list.mockResolvedValue([{
    id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
    name: '默认日历',
    color: '#3B82F6',
    kind: 'calendar',
    isDefault: true,
    eventCount: 0,
    source: 'pim',
    outlookCalendarBindingId: null,
    canEdit: true,
    defaultMuted: false,
  }])
  taskBookApi.list.mockResolvedValue([])
})

afterEach(() => {
  cleanup()
  client?.clear()
})

describe('NoteTaskSuggestionsPanel', () => {
  it('shows the fixed version recommendations and their exact source quote', async () => {
    page()

    expect(await screen.findByText('本版本已保存 1 条结构化推荐。')).toBeTruthy()
    expect(screen.getByText('导入此版本的结构化建议')).toBeTruthy()
    expect(screen.getByText('来源短句：明天给客户发送报价单。')).toBeTruthy()
    expect(api.startExtraction).not.toHaveBeenCalled()
  })

  it('shows a structured recommendation without a source and requires an explicit resolution', async () => {
    derived.version.mockResolvedValue({
      ...version,
      recommendations: [{ ...version.recommendations![0], sourceReference: null }],
    })
    api.list.mockResolvedValue({ total: 1, items: [{
      ...suggestion,
      stableItemKey: null,
      sourceReference: null,
      actionReference: null,
    }] })
    page()

    expect(await screen.findByText('未提供来源短句，需人工核对。')).toBeTruthy()
    expect(screen.getByText('未提供来源短句，无法自动跨版本关联')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '确认加入任务' })).toBeNull()
    expect(screen.getByRole('button', { name: '关联已有' })).toBeTruthy()
    expect(screen.getByRole('button', { name: '明确另建' })).toBeTruthy()
  })

  it('hides frozen digests, task ids and revisions from ordinary users', async () => {
    const taskId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
    api.list.mockResolvedValue({ total: 1, items: [{ ...suggestion, taskId }] })
    page(false)

    expect(await screen.findByText('任务与日程建议')).toBeTruthy()
    expect(screen.getByText(/当前固定派生版本已保存的结构化推荐/)).toBeTruthy()
    expect(screen.queryByText(/固定内容 SHA-256/)).toBeNull()
    expect(screen.queryByText(/固定提示/)).toBeNull()
    expect(screen.queryByText(/本版本建议/)).toBeNull()
    expect(screen.queryByText(/任务 ID/)).toBeNull()
    expect(screen.queryByText(/来源摘要/)).toBeNull()
    expect(screen.queryByText(new RegExp(taskId))).toBeNull()
    expect(screen.queryByText(new RegExp(suggestionRevision.slice(0, 8)))).toBeNull()
    expect(screen.queryByText(new RegExp(contentSha256.slice(0, 12)))).toBeNull()
  })

  it('hides raw import status and diagnostics from ordinary users', async () => {
    saveExtractionId(userId, serverBinding, versionId, extractionId)
    api.derivedRecommendationImport.mockResolvedValue({
      ...extraction,
      status: 'VendorPhase' as unknown as NoteTaskSuggestionDerivedImport['status'],
      errorCode: 'provider-error-code',
      errorMessage: 'provider extraction diagnostic',
    })
    page(false)

    expect(await screen.findByText('导入记录')).toBeTruthy()
    expect(screen.getByText('导入状态待核对')).toBeTruthy()
    expect(screen.getByText(/导入未完整完成/)).toBeTruthy()
    expect(screen.queryAllByText(/VendorPhase|provider extraction diagnostic|provider-error-code/)).toHaveLength(0)
  })

  it('keeps raw import status and diagnostics for admins', async () => {
    saveExtractionId(userId, serverBinding, versionId, extractionId)
    api.derivedRecommendationImport.mockResolvedValue({
      ...extraction,
      status: 'VendorPhase' as unknown as NoteTaskSuggestionDerivedImport['status'],
      errorCode: 'provider-error-code',
      errorMessage: 'provider extraction diagnostic',
    })
    page(true)

    expect(await screen.findByText('VendorPhase')).toBeTruthy()
    expect(screen.getByText(/provider extraction diagnostic/)).toBeTruthy()
  })

  it('hides raw import read errors from ordinary users', async () => {
    saveExtractionId(userId, serverBinding, versionId, extractionId)
    api.derivedRecommendationImport.mockRejectedValue(new Error('provider extraction read diagnostic'))
    page(false)

    expect(await screen.findByText('导入状态读取失败')).toBeTruthy()
    expect(screen.getByText(/导入状态暂时无法读取/)).toBeTruthy()
    expect(screen.queryAllByText(/provider extraction read diagnostic/)).toHaveLength(0)
  })

  it('imports only the structured recommendations with the fixed version digest', async () => {
    page()
    await userEvent.click(await screen.findByRole('button', { name: '导入此版本的结构化建议' }))

    await waitFor(() => expect(api.importDerivedRecommendations).toHaveBeenCalledOnce())
    expect(api.importDerivedRecommendations).toHaveBeenCalledWith(expect.objectContaining({
      expectedUserId: userId,
      noteId,
      artifactId,
      versionId,
      expectedContentSha256: contentSha256,
    }))
    expect(api.startExtraction).not.toHaveBeenCalled()
    expect(api.importDerivedRecommendations.mock.calls[0]?.[0].requestId).toMatch(/^[0-9a-f-]{36}$/)
    await waitFor(() => expect(api.derivedRecommendationImport).toHaveBeenCalledWith(
      extractionId, expect.anything()))
  })

  it('reuses the persisted structured-import UUID after a lost response', async () => {
    api.importDerivedRecommendations.mockRejectedValueOnce(new Error('response lost'))
    page()
    expect(await screen.findByText('本版本已保存 1 条结构化推荐。')).toBeTruthy()
    await userEvent.click(await screen.findByRole('button', { name: '导入此版本的结构化建议' }))

    expect(await screen.findByText(/已冻结请求标识/)).toBeTruthy()
    const firstRequestId = api.importDerivedRecommendations.mock.calls[0]?.[0].requestId
    expect(localStorage.getItem(recommendationImportIntentScope(
      userId, serverBinding, versionId))).toContain(firstRequestId)

    await userEvent.click(screen.getByRole('button', { name: '按原导入标识重试' }))
    await waitFor(() => expect(api.importDerivedRecommendations).toHaveBeenCalledTimes(2))
    expect(api.importDerivedRecommendations.mock.calls[1]?.[0].requestId).toBe(firstRequestId)
  })

  it('reuses the frozen confirm UUID after a lost response', async () => {
    api.list.mockResolvedValue({ total: 1, items: [suggestion] })
    api.confirm
      .mockRejectedValueOnce(new Error('response lost'))
      .mockResolvedValueOnce({
        ...suggestion,
        revision: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
        status: 'Confirmed',
        taskId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
      })
    page()

    await userEvent.click(await screen.findByRole('button', { name: '确认加入任务' }))
    await userEvent.click(screen.getByRole('button', { name: '再次点击确认加入任务' }))
    expect(await screen.findByText(/操作请求标识已冻结/)).toBeTruthy()
    const firstRequestId = api.confirm.mock.calls[0]?.[1].requestId
    expect(localStorage.getItem(confirmIntentScope(userId, serverBinding, suggestionId))).toContain(firstRequestId)

    await userEvent.click(screen.getByRole('button', { name: '重试未确认的操作' }))
    await userEvent.click(screen.getByRole('button', { name: '按原请求再次确认' }))
    await waitFor(() => expect(api.confirm).toHaveBeenCalledTimes(2))
    expect(api.confirm.mock.calls[1]).toEqual([
      suggestionId,
      { requestId: firstRequestId, expectedRevision: suggestionRevision },
    ])
  })

  it('fails closed when a frozen confirm UUID belongs to an older revision', async () => {
    const oldRevision = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
    const oldRequestId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    api.list.mockResolvedValue({ total: 1, items: [suggestion] })
    expect(saveConfirmIntent(
      userId, serverBinding, suggestionId, oldRevision, oldRequestId)).toBeNull()

    page()
    expect(await screen.findByText(/属于该建议的旧修订/)).toBeTruthy()
    expect((screen.getByRole('button', {
      name: '确认加入任务',
    }) as HTMLButtonElement).disabled).toBe(true)
    expect(api.confirm).not.toHaveBeenCalled()
    expect(localStorage.getItem(confirmIntentScope(userId, serverBinding, suggestionId))).toContain(oldRequestId)
  })

  it('restores the server suggestion fields when an edit is cancelled', async () => {
    api.list.mockResolvedValue({ total: 1, items: [suggestion] })
    page()

    await userEvent.click(await screen.findByRole('button', { name: '编辑' }))
    expect(screen.getByRole('dialog', { name: '编辑任务建议' })).toBeTruthy()
    const title = screen.getByLabelText('任务标题') as HTMLInputElement
    fireEvent.change(title, { target: { value: '尚未保存的本地标题' } })
    expect(title.value).toBe('尚未保存的本地标题')

    await userEvent.click(screen.getByRole('button', { name: '取消' }))
    await userEvent.click(screen.getByRole('button', { name: '编辑' }))

    expect((screen.getByLabelText('任务标题') as HTMLInputElement).value)
      .toBe(suggestion.title)
  })

  it('recovers a malformed local confirm intent only after checking the server', async () => {
    api.list.mockResolvedValue({ total: 1, items: [suggestion] })
    api.get.mockResolvedValue(suggestion)
    localStorage.setItem(confirmIntentScope(userId, serverBinding, suggestionId), '{broken-json')
    page()

    expect(await screen.findByText(/确认请求无法读取/)).toBeTruthy()
    expect((screen.getByRole('button', { name: '编辑' }) as HTMLButtonElement).disabled)
      .toBe(true)
    await userEvent.click(screen.getByRole('button', { name: '核对服务器状态' }))

    await waitFor(() => expect(api.get).toHaveBeenCalledWith(suggestionId))
    expect(localStorage.getItem(confirmIntentScope(userId, serverBinding, suggestionId))).toBeNull()
    expect((screen.getByRole('button', { name: '编辑' }) as HTMLButtonElement).disabled)
      .toBe(false)
    expect(await screen.findByText(/服务器仍为待确认/)).toBeTruthy()
  })

  it('clears a stale-revision confirm intent after checking the server revision', async () => {
    const oldRevision = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
    const oldRequestId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
    api.list.mockResolvedValue({ total: 1, items: [suggestion] })
    api.get.mockResolvedValue(suggestion)
    expect(saveConfirmIntent(
      userId, serverBinding, suggestionId, oldRevision, oldRequestId)).toBeNull()
    page()

    expect(await screen.findByText(/属于该建议的旧修订/)).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '核对服务器状态' }))

    await waitFor(() => expect(api.get).toHaveBeenCalledOnce())
    expect(localStorage.getItem(confirmIntentScope(userId, serverBinding, suggestionId))).toBeNull()
    expect(await screen.findByText(/服务器仍为待确认/)).toBeTruthy()
    expect((screen.getByRole('button', { name: '编辑' }) as HTMLButtonElement).disabled)
      .toBe(false)
  })

  it('offers server reconciliation after a duplicate confirm 409', async () => {
    api.list.mockResolvedValue({ total: 1, items: [suggestion] })
    api.get.mockResolvedValue(suggestion)
    api.confirm.mockRejectedValue(
      new ApiError('同一笔记中已确认相同的事项；本次未重复创建。', 40901, 409))
    page()

    await userEvent.click(await screen.findByRole('button', { name: '确认加入任务' }))
    await userEvent.click(screen.getByRole('button', { name: '再次点击确认加入任务' }))

    expect(await screen.findByText(/服务器拒绝了本次操作/)).toBeTruthy()
    expect((screen.getByRole('button', { name: '编辑' }) as HTMLButtonElement).disabled)
      .toBe(true)
    expect(localStorage.getItem(confirmIntentScope(userId, serverBinding, suggestionId)))
      .not.toBeNull()

    await userEvent.click(screen.getByRole('button', { name: '核对服务器状态' }))

    await waitFor(() => expect(api.get).toHaveBeenCalledOnce())
    expect(localStorage.getItem(confirmIntentScope(userId, serverBinding, suggestionId))).toBeNull()
    expect((screen.getByRole('button', { name: '编辑' }) as HTMLButtonElement).disabled)
      .toBe(false)
    expect(await screen.findByText(/服务器仍为待确认/)).toBeTruthy()
  })

  it('keeps edit and dismiss failures visible without turning the suggestion into success', async () => {
    api.list.mockResolvedValue({ total: 1, items: [suggestion] })
    api.update.mockRejectedValue(new Error('任务建议已被修改，请刷新后重试'))
    api.dismiss.mockRejectedValue(new Error('任务建议已被修改，请刷新后重试'))
    page()

    await userEvent.click(await screen.findByRole('button', { name: '编辑' }))
    await userEvent.click(screen.getByRole('button', { name: '保存修订' }))
    await waitFor(() => expect(api.update).toHaveBeenCalledOnce())
    expect(api.update).toHaveBeenCalledWith(suggestionId, expect.objectContaining({
      expectedRevision: suggestionRevision,
    }))
    expect(await screen.findByText(/任务建议已被修改/)).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '取消' }))

    await userEvent.click(screen.getByRole('button', { name: '忽略' }))
    await userEvent.click(screen.getByRole('button', { name: '再次点击确认忽略' }))
    await waitFor(() => expect(api.dismiss).toHaveBeenCalledOnce())
    expect(api.dismiss).toHaveBeenCalledWith(suggestionId, {
      expectedRevision: suggestionRevision,
    })
    expect(await screen.findAllByText(/任务建议已被修改/)).not.toHaveLength(0)
    expect(screen.getAllByText('待确认')).not.toHaveLength(0)
  })

  it('hides raw suggestion action errors from ordinary users', async () => {
    api.list.mockResolvedValue({ total: 1, items: [suggestion] })
    api.update.mockRejectedValue(new Error('provider update diagnostic'))
    api.dismiss.mockRejectedValue(new Error('provider dismiss diagnostic'))
    api.confirm.mockRejectedValue(new Error('provider confirm diagnostic'))
    page(false)

    await userEvent.click(await screen.findByRole('button', { name: '编辑' }))
    await userEvent.click(screen.getByRole('button', { name: '保存修改' }))
    expect(await screen.findAllByText(/保存未确认/)).not.toHaveLength(0)
    expect(screen.queryAllByText(/provider update diagnostic/)).toHaveLength(0)
    await userEvent.click(screen.getByRole('button', { name: '取消' }))

    await userEvent.click(screen.getByRole('button', { name: '忽略' }))
    await userEvent.click(screen.getByRole('button', { name: '再次点击确认忽略' }))
    expect(await screen.findAllByText(/忽略未确认/)).not.toHaveLength(0)
    expect(screen.queryAllByText(/provider dismiss diagnostic/)).toHaveLength(0)

    await userEvent.click(screen.getByRole('button', { name: '确认加入任务' }))
    await userEvent.click(screen.getByRole('button', { name: '再次点击确认加入任务' }))
    expect(await screen.findAllByText(/确认状态未确认/)).not.toHaveLength(0)
    expect(screen.queryAllByText(/provider confirm diagnostic/)).toHaveLength(0)
    expect(screen.getAllByText('待确认')).not.toHaveLength(0)
  })

  it('keeps confirmed and dismissed suggestions as history without task actions', async () => {
    api.list.mockResolvedValue({
      total: 2,
      items: [
        {
          ...suggestion,
          id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
          ordinal: 1,
          status: 'Confirmed',
          taskId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
        },
        {
          ...suggestion,
          id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
          ordinal: 2,
          status: 'Dismissed',
          title: '已放弃的建议',
        },
      ],
    })
    page()

    expect(await screen.findByText('已加入任务')).toBeTruthy()
    expect(screen.getByText('已忽略')).toBeTruthy()
    expect(screen.queryByRole('button', { name: '确认加入任务' })).toBeNull()
    expect(screen.queryByRole('button', { name: '编辑' })).toBeNull()
  })

  it('explains when an extracted item has no source quote for cross-version identity', async () => {
    api.list.mockResolvedValue({ total: 1, items: [{
      ...suggestion,
      stableItemKey: null,
      sourceReference: null,
    }] })
    page()

    expect(await screen.findByText('未提供来源短句，无法自动跨版本关联')).toBeTruthy()
  })

  it('shows event suggestions in their IANA zone and offers editing and creation', async () => {
    api.list.mockResolvedValue({
      total: 1,
      items: [{
        ...suggestion,
        id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
        kind: 'Event',
        start: '2026-11-21T11:00:00Z',
        end: '2026-11-21T12:00:00Z',
        timeZoneId: 'Asia/Shanghai',
        title: '机器学习答疑',
      }],
    })
    page()

    expect(await screen.findByText(/日程时间：/)).toBeTruthy()
    expect(screen.getByText('日程时间：2026-11-21 19:00–20:00 · Asia/Shanghai')).toBeTruthy()
    expect(screen.getByRole('button', { name: '编辑' })).toBeTruthy()
    expect(screen.getByRole('button', { name: '确认加入日程' })).toBeTruthy()
    expect(screen.queryByRole('button', { name: '确认加入任务' })).toBeNull()
    expect(screen.queryByText(/暂不支持/)).toBeNull()
    expect(api.confirm).not.toHaveBeenCalled()
  })

  it('saves event wall-clock edits as UTC with the declared IANA zone and target calendar', async () => {
    const event = {
      ...suggestion,
      id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
      kind: 'Event' as const,
      start: '2026-11-21T11:00:00Z',
      end: '2026-11-21T12:00:00Z',
      timeZoneId: 'Asia/Shanghai',
      title: '机器学习答疑',
    }
    api.list.mockResolvedValue({ total: 1, items: [event] })
    api.update.mockResolvedValue({ ...event, revision: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee' })
    page()

    await userEvent.click(await screen.findByRole('button', { name: '编辑' }))
    expect((screen.getByLabelText('开始时间') as HTMLInputElement).value)
      .toBe('2026-11-21T19:00')
    expect((screen.getByLabelText('结束时间') as HTMLInputElement).value)
      .toBe('2026-11-21T20:00')
    expect((screen.getByLabelText('IANA 时区') as HTMLInputElement).value)
      .toBe('Asia/Shanghai')

    fireEvent.change(screen.getByLabelText('开始时间'), { target: { value: '2026-11-21T20:00' } })
    fireEvent.change(screen.getByLabelText('结束时间'), { target: { value: '2026-11-21T21:00' } })
    await userEvent.click(screen.getByRole('button', { name: '保存修订' }))

    await waitFor(() => expect(api.update).toHaveBeenCalledOnce())
    expect(api.update).toHaveBeenCalledWith(event.id, expect.objectContaining({
      due: null,
      taskBookId: null,
      start: '2026-11-21T12:00:00.000Z',
      end: '2026-11-21T13:00:00.000Z',
      timeZoneId: 'Asia/Shanghai',
    }))
    expect(await screen.findByText(/建议已保存/)).toBeTruthy()
  })

  it('confirms a stored absolute event without a zone but rejects invalid edits and DST gaps', async () => {
    const event = {
      ...suggestion,
      id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
      kind: 'Event' as const,
      start: '2026-03-08T07:30:00Z',
      end: '2026-03-08T08:30:00Z',
      timeZoneId: null,
      title: '夏令时边界日程',
    }
    api.list.mockResolvedValue({ total: 1, items: [event] })
    page()

    expect(await screen.findByText(/时区未知/)).toBeTruthy()
    expect(screen.getByText(/将按服务端已保存的绝对时间创建/)).toBeTruthy()
    expect((screen.getByRole('button', { name: '确认加入日程' }) as HTMLButtonElement)
      .disabled).toBe(false)

    await userEvent.click(screen.getByRole('button', { name: '编辑' }))
    await userEvent.type(screen.getByLabelText('IANA 时区'), 'America/New_York')
    fireEvent.change(screen.getByLabelText('开始时间'), { target: { value: '2026-03-08T02:30' } })
    fireEvent.change(screen.getByLabelText('结束时间'), { target: { value: '2026-03-08T03:30' } })
    await userEvent.click(screen.getByRole('button', { name: '保存修订' }))

    expect(await screen.findByText(/该时间在所选时区不存在/)).toBeTruthy()
    expect(api.update).not.toHaveBeenCalled()

    fireEvent.change(screen.getByLabelText('IANA 时区'), { target: { value: 'Mars/Olympus' } })
    await userEvent.click(screen.getByRole('button', { name: '保存修订' }))
    expect(await screen.findByText('日程时区必须是有效的 IANA 时区。')).toBeTruthy()
    expect(api.update).not.toHaveBeenCalled()
  })

  it('blocks an event without a zone when no complete stored range exists', async () => {
    api.list.mockResolvedValue({
      total: 1,
      items: [{
        ...suggestion,
        id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
        kind: 'Event',
        start: null,
        end: null,
        timeZoneId: null,
        title: '缺少时间的日程',
      }],
    })
    page()

    expect(await screen.findByText(/日程缺少 IANA 时区且时间不完整/)).toBeTruthy()
    expect((screen.getByRole('button', { name: '确认加入日程' }) as HTMLButtonElement)
      .disabled).toBe(true)
  })

  it('confirms an event with the frozen request id instead of creating a task', async () => {
    const event = {
      ...suggestion,
      id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
      kind: 'Event' as const,
      start: '2026-11-21T11:00:00Z',
      end: '2026-11-21T12:00:00Z',
      timeZoneId: 'Asia/Shanghai',
      title: '机器学习答疑',
    }
    api.list.mockResolvedValue({ total: 1, items: [event] })
    api.confirm.mockResolvedValue({
      ...event,
      calendarId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      eventId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
      status: 'Confirmed',
    })
    page()

    await userEvent.click(await screen.findByRole('button', { name: '确认加入日程' }))
    await userEvent.click(screen.getByRole('button', { name: '再次点击确认加入日程' }))

    await waitFor(() => expect(api.confirm).toHaveBeenCalledOnce())
    expect(api.confirm).toHaveBeenCalledWith(event.id, expect.objectContaining({
      expectedRevision: event.revision,
      requestId: expect.stringMatching(/^[0-9a-f-]{36}$/),
    }))
    expect(await screen.findByText(/已在目标日历加入日程/)).toBeTruthy()
    expect(screen.queryByRole('button', { name: '确认加入任务' })).toBeNull()
  })

  it('disables structured import when the fixed version has no saved recommendations', async () => {
    derived.version.mockResolvedValue({ ...version, recommendations: null })
    page()

    expect(await screen.findByText(/当前版本没有保存结构化推荐/)).toBeTruthy()
    const importButton = await screen.findByRole('button', { name: '导入此版本的结构化建议' })
    expect((importButton as HTMLButtonElement).disabled).toBe(true)
    expect(api.startExtraction).not.toHaveBeenCalled()
  })

  it('shows a floating comparison before linking an existing duplicate', async () => {
    const existingTaskId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
    const candidate = {
      suggestionId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
      targetId: existingTaskId,
      kind: 'Task' as const,
      resolution: 'Created',
      confirmedAt: '2026-11-01T10:03:00Z',
      linkedObject: {
        state: 'Active' as const,
        title: '已有客户报价任务',
        description: '已在另一个总结版本加入。',
        priority: 5,
        due: null,
        start: null,
        end: null,
        taskBookId: null,
        calendarId: null,
        completedAt: null,
        timeZoneId: null,
        isAllDay: null,
        location: null,
      },
    }
    api.list.mockResolvedValue({ total: 1, items: [{
      ...suggestion,
      stableItemKey: 'stable-source-key',
      sourceReference: '明天给客户发送报价单。',
      possibleDuplicates: [candidate],
    }] })
    api.linkExisting.mockResolvedValue({
      ...suggestion,
      status: 'Confirmed',
      resolution: 'Linked',
      taskId: existingTaskId,
      linkedObject: candidate.linkedObject,
      linkHistory: [{
        targetId: existingTaskId,
        kind: 'Task',
        resolution: 'Linked',
        isCurrent: true,
        linkedAt: '2026-11-22T10:00:00Z',
        replacedAt: null,
      }],
    })
    page()

    expect(await screen.findAllByText('来源短句：明天给客户发送报价单。')).toHaveLength(2)
    expect(screen.getByText('行动引用：发送报价单')).toBeTruthy()
    expect(screen.getByText('来源与行动引用唯一核验，可跨版本关联')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '核对可能重复' }))
    const dialog = await screen.findByRole('dialog', { name: '核对可能重复事项' })
    expect(within(dialog).getByText('发送客户报价单')).toBeTruthy()
    expect(within(dialog).getByText(/已有客户报价任务/)).toBeTruthy()
    await userEvent.click(within(dialog).getByRole('button', { name: '关联已有' }))

    await waitFor(() => expect(api.linkExisting).toHaveBeenCalledOnce())
    expect(api.linkExisting).toHaveBeenCalledWith(suggestionId, {
      requestId: expect.stringMatching(/^[0-9a-f-]{36}$/),
      expectedRevision: suggestionRevision,
      targetId: existingTaskId,
    })
    expect(api.confirm).not.toHaveBeenCalled()
    expect(await screen.findByText(/已关联现有任务/)).toBeTruthy()
  })

  it('keeps a possible duplicate undecided when its comparison dialog is cancelled or escaped', async () => {
    api.list.mockResolvedValue({ total: 1, items: [{
      ...suggestion,
      possibleDuplicates: [{
        suggestionId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
        targetId: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
        kind: 'Task',
        resolution: 'Created',
        confirmedAt: '2026-11-01T10:03:00Z',
        linkedObject: {
          state: 'Active', title: '已有任务', description: null, priority: 5, due: null,
          start: null, end: null, taskBookId: null, calendarId: null, completedAt: null,
          timeZoneId: null, isAllDay: null, location: null,
        },
      }],
    }] })
    page()

    await userEvent.click(await screen.findByRole('button', { name: '核对可能重复' }))
    let dialog = await screen.findByRole('dialog', { name: '核对可能重复事项' })
    await userEvent.click(within(dialog).getByRole('button', { name: '取消' }))
    await waitFor(() => expect(screen.queryByRole('dialog', { name: '核对可能重复事项' })).toBeNull())
    expect(api.linkExisting).not.toHaveBeenCalled()

    await userEvent.click(screen.getByRole('button', { name: '核对可能重复' }))
    dialog = await screen.findByRole('dialog', { name: '核对可能重复事项' })
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(screen.queryByRole('dialog', { name: '核对可能重复事项' })).toBeNull())
    expect(api.linkExisting).not.toHaveBeenCalled()
    expect(api.confirm).not.toHaveBeenCalled()
    expect(screen.getByRole('button', { name: '核对可能重复' })).toBeTruthy()
  })

  it('retries the same frozen link action and target after a lost response', async () => {
    const existingTaskId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
    const linked = {
      ...suggestion,
      status: 'Confirmed' as const,
      resolution: 'Linked',
      taskId: existingTaskId,
    }
    api.list.mockResolvedValue({ total: 1, items: [{
      ...suggestion,
      possibleDuplicates: [{
        suggestionId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
        targetId: existingTaskId,
        kind: 'Task',
        resolution: 'Created',
        confirmedAt: '2026-11-01T10:03:00Z',
        linkedObject: {
          state: 'Active', title: '已有任务', description: null, priority: 5, due: null,
          start: null, end: null, taskBookId: null, calendarId: null, completedAt: null,
          timeZoneId: null, isAllDay: null, location: null,
        },
      }],
    }] })
    api.linkExisting.mockRejectedValueOnce(new Error('response lost')).mockResolvedValueOnce(linked)
    page()

    await userEvent.click(await screen.findByRole('button', { name: '核对可能重复' }))
    const dialog = await screen.findByRole('dialog', { name: '核对可能重复事项' })
    await userEvent.click(within(dialog).getByRole('button', { name: '关联已有' }))
    expect(await screen.findByText(/请求标识已冻结/)).toBeTruthy()
    const requestId = api.linkExisting.mock.calls[0]?.[1].requestId

    const openDialog = screen.getByRole('dialog', { name: '核对可能重复事项' })
    await userEvent.click(within(openDialog).getByRole('button', { name: '重试原操作' }))
    await userEvent.click(within(openDialog).getByRole('button', { name: '按原请求再次确认' }))

    await waitFor(() => expect(api.linkExisting).toHaveBeenCalledTimes(2))
    expect(api.linkExisting.mock.calls[1]).toEqual([suggestionId, {
      requestId,
      expectedRevision: suggestionRevision,
      targetId: existingTaskId,
    }])
  })

  it('restores a dismissed suggestion from the ignored history', async () => {
    const dismissed = {
      ...suggestion,
      status: 'Dismissed' as const,
      dismissedAt: '2026-11-22T10:00:00Z',
    }
    api.list.mockResolvedValue({ total: 1, items: [dismissed] })
    api.restore.mockResolvedValue({ ...dismissed, status: 'Draft' })
    page()

    await userEvent.click(await screen.findByText('已忽略 1 项'))
    await userEvent.click(screen.getByRole('button', { name: '恢复' }))
    await userEvent.click(screen.getByRole('button', { name: '再次点击恢复建议' }))

    await waitFor(() => expect(api.restore).toHaveBeenCalledWith(suggestionId, {
      expectedRevision: suggestionRevision,
    }))
    expect(await screen.findByText(/已恢复该建议/)).toBeTruthy()
  })

  it('requires the explicit separate-create action and preserves its request on confirm', async () => {
    api.list.mockResolvedValue({ total: 1, items: [{
      ...suggestion,
      possibleDuplicates: [{
        suggestionId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
        targetId: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
        kind: 'Task',
        resolution: 'Created',
        confirmedAt: '2026-11-01T10:03:00Z',
        linkedObject: {
          state: 'Active', title: '已有任务', description: null, priority: 5,
          due: null, start: null, end: null, taskBookId: null, calendarId: null,
          completedAt: null, timeZoneId: null, isAllDay: null, location: null,
        },
      }],
    }] })
    api.confirm.mockResolvedValue({ ...suggestion, status: 'Confirmed' })
    page()

    await userEvent.click(await screen.findByRole('button', { name: '核对可能重复' }))
    const dialog = await screen.findByRole('dialog', { name: '核对可能重复事项' })
    await userEvent.click(within(dialog).getByRole('button', { name: '明确另建一条' }))

    await waitFor(() => expect(api.confirm).toHaveBeenCalledOnce())
    expect(api.confirm).toHaveBeenCalledWith(suggestionId, {
      requestId: expect.stringMatching(/^[0-9a-f-]{36}$/),
      expectedRevision: suggestionRevision,
      createSeparate: true,
    })
    expect(await screen.findByText(/已按你的选择另建任务/)).toBeTruthy()
  })

  it('offers replacement only for a deleted linked object and keeps the old target id in the intent', async () => {
    const deletedTargetId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
    api.list.mockResolvedValue({ total: 1, items: [{
      ...suggestion,
      status: 'Confirmed',
      resolution: 'Linked',
      taskId: deletedTargetId,
      linkedObject: {
        state: 'Deleted', title: '已删除的任务', description: null, priority: 5,
        due: null, start: null, end: null, taskBookId: null, calendarId: null,
        completedAt: null, timeZoneId: null, isAllDay: null, location: null,
      },
      linkHistory: [{
        targetId: deletedTargetId, kind: 'Task', resolution: 'Linked',
        isCurrent: true, linkedAt: '2026-11-01T10:00:00Z', replacedAt: null,
      }],
    }] })
    api.recreate.mockResolvedValue({
      ...suggestion,
      status: 'Confirmed',
      resolution: 'Created',
      taskId: 'ffffffff-ffff-4fff-8fff-ffffffffffff',
    })
    page()

    expect(await screen.findByText('当前对象：已删除的任务')).toBeTruthy()
    expect(screen.getByText('关联历史（1）')).toBeTruthy()
    await userEvent.click(screen.getByRole('button', { name: '重新添加' }))
    const dialog = await screen.findByRole('dialog', { name: '重新添加任务' })
    expect(within(dialog).getByText(/已删除的任务/)).toBeTruthy()
    await userEvent.click(within(dialog).getByRole('button', { name: '取消' }))
    await waitFor(() => expect(screen.queryByRole('dialog', { name: '重新添加任务' })).toBeNull())
    expect(api.recreate).not.toHaveBeenCalled()

    await userEvent.click(screen.getByRole('button', { name: '重新添加' }))
    const reopenedDialog = await screen.findByRole('dialog', { name: '重新添加任务' })
    await userEvent.click(within(reopenedDialog).getByRole('button', { name: '确认重新添加' }))

    await waitFor(() => expect(api.recreate).toHaveBeenCalledOnce())
    expect(api.recreate).toHaveBeenCalledWith(suggestionId, {
      requestId: expect.stringMatching(/^[0-9a-f-]{36}$/),
      expectedRevision: suggestionRevision,
      expectedPreviousTargetId: deletedTargetId,
    })
    expect(await screen.findByText(/已重新添加任务/)).toBeTruthy()
  })

  it('lets a current draft explicitly recreate a deleted duplicate and sends its expected target id', async () => {
    const deletedTargetId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
    api.list.mockResolvedValue({ total: 1, items: [{
      ...suggestion,
      due: '2026-11-05T01:00:00Z',
      possibleDuplicates: [{
        suggestionId: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
        targetId: deletedTargetId,
        kind: 'Task',
        resolution: 'Created',
        confirmedAt: '2026-11-01T10:03:00Z',
        linkedObject: {
          state: 'Deleted', title: '已删除的旧任务', description: null, priority: 5,
          due: null, start: null, end: null, taskBookId: null, calendarId: null,
          completedAt: null, timeZoneId: null, isAllDay: null, location: null,
        },
      }],
    }] })
    api.recreate.mockResolvedValue({
      ...suggestion,
      status: 'Confirmed',
      taskId: 'ffffffff-ffff-4fff-8fff-ffffffffffff',
      linkedObject: {
        state: 'Active', title: suggestion.title, description: suggestion.description,
        priority: suggestion.priority, due: suggestion.due, start: null, end: null,
        taskBookId: null, calendarId: null, completedAt: null,
      },
    })
    page()

    await userEvent.click(await screen.findByRole('button', { name: '核对可能重复' }))
    const dialog = await screen.findByRole('dialog', { name: '核对可能重复事项' })
    expect(within(dialog).getByText(/已删除。你可以保留历史/)).toBeTruthy()
    await userEvent.click(within(dialog).getByRole('button', { name: '确认重新添加' }))

    await waitFor(() => expect(api.recreate).toHaveBeenCalledOnce())
    expect(api.recreate).toHaveBeenCalledWith(suggestionId, {
      requestId: expect.stringMatching(/^[0-9a-f-]{36}$/),
      expectedRevision: suggestionRevision,
      expectedPreviousTargetId: deletedTargetId,
    })
    expect(api.confirm).not.toHaveBeenCalled()
  })
})
