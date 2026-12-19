import { useEffect, useRef, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus, RefreshCw } from 'lucide-react'
import { useSearchParams } from 'react-router'
import { useAuth } from '@/features/auth/auth-context'
import { notifyError, notifySuccess } from '@/lib/notify'
import { formatTime } from '@/lib/datetime'
import { Button, Card, Chip, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, EmptyState, Input, Label, PageHeader, Segmented, Select, Skeleton, StatusBadge, Switch, Textarea } from '@/components/ui'
import { aiApi, type AsrPreset, type CallRequest, type CallResult, type ConnectionTestSummary, type Model, type ModelSettings, type SaveSettings } from './api'
import { createAiRequestId } from './request-id'
import { capabilities, capabilityNames, ModelEditor } from './model-editor'
import { ModelPricingButton } from './model-pricing'
import { VisionCall } from './vision-call'
import { AsrCall } from './asr-call'
import { NoteAsrTasks } from './note-asr-tasks'
import { isMimoPro } from './asr-model-guidance'
import { CallRecordContent } from './call-record-content'
import { NoteAsrRoutingView } from './note-asr-routing-view'
import { AiUsageLimits, UsageReminderHistory } from './ai-usage-limits'
import { ConnectionTestDialog, connectionTestStatusNames } from './connection-test'

const states = { Queued: '排队中', Cancelling: '取消中', Succeeded: '成功', Failed: '失败', Blocked: '未执行', TimedOut: '超时', FailedValidation: '结构不符', Running: '进行中', Cancelled: '已取消', Incomplete: '未完整/未确认' }
const pageTabs = ['models', 'asr', 'history', 'usage'] as const
type PageTab = typeof pageTabs[number]
const purposeFields = [
  { key: 'noteOrganizationModelId' as const, label: '笔记整理默认模型' },
  { key: 'noteTodoModelId' as const, label: '提取待办默认模型' },
  { key: 'calendarPlanningModelId' as const, label: '日历排程默认模型' },
]
function pageTab(value: string | null): PageTab {
  return pageTabs.includes(value as PageTab) ? value as PageTab : 'models'
}
function State({ value }: { value: string }) {
  return <StatusBadge dot={false} tone={value === 'Succeeded' ? 'ok' : ['Running', 'Queued', 'Cancelling'].includes(value) ? 'info' : ['Blocked', 'Cancelled', 'Incomplete', 'TimedOut'].includes(value) ? 'warn' : 'crit'}>{states[value as keyof typeof states] ?? value}</StatusBadge>
}
const errorText = (error: unknown) => error instanceof Error ? error.message : '请求失败，请稍后重试'
const publicDiagnosticReasons = new Set([
  'AI 服务拒绝了本次调用。',
  'AI 服务未找到本次调用所需的资源。',
  'AI 服务响应超时，请稍后重试。',
  'AI 服务当前限流，请稍后重试。',
  'AI 服务暂时不可用，请稍后重试。',
  'AI 服务未能处理本次调用。',
  'AI 调用未成功，请稍后重试。',
  'AI 调用超时，结果可能未确认。',
  'AI 服务未能返回完整结果。',
  'AI 模型配置当前不可用。',
  'AI 服务繁忙，请稍后重试。',
  'AI 服务暂时熔断，请稍后重试。',
  '已达到 AI 用量限制。',
  '调用已取消。',
  'AI 调用结果未确认。',
  'AI 调用被阻止。',
  'AI 返回内容未通过校验。',
])
const publicDiagnosticReason = (value: string | null | undefined) =>
  value && publicDiagnosticReasons.has(value) ? value : null
// Cross-account error codes: only the server-confirmed public set may show.
// Keep this in step with AiUsageService.PublicDiagnosticErrorCode: the
// named public codes plus the upstream_http_<3-digit status> family. Any
// other code (older server, unknown upstream or historical internal code)
// is dropped entirely so it is never rendered for another account.
const publicDiagnosticCodes = new Set([
  'provider_timeout', 'provider_timeout_unknown', 'provider_timeout_outcome_unknown',
  'worker_timeout', 'worker_timeout_before_send', 'url_preflight_timeout', 'timeout',
  'provider_error', 'provider_incomplete', 'incomplete_output', 'output_limit_reached',
  'response_too_large', 'asr_request_mismatch', 'audio_manifest_mismatch', 'image_manifest_mismatch',
  'configuration_unavailable', 'busy', 'circuit_open',
  'usage_limit_blocked', 'usage_limit_reached', 'usage_limit_unknown', 'usage_limit_busy',
  'user_cancelled', 'user_cancelled_before_send', 'user_cancel_requested',
  'user_cancel_outcome_unknown', 'user_cancel_late', 'caller_disconnect',
  'outcome_unknown', 'preparation_interrupted', 'worker_lost_outcome_unknown',
])
const publicDiagnosticCode = (value: string | null | undefined) => {
  if (!value) return null
  const code = value.trim().toLowerCase()
  if (/^upstream_http_\d{3}$/.test(code)) return code
  return publicDiagnosticCodes.has(code) ? code : null
}

function ConnectionTestBadge({ model, tests }: { model: Model; tests: ConnectionTestSummary[] }) {
  const latest = tests.filter((test) => test.modelId === model.id)
    .sort((left, right) => right.testedAt.localeCompare(left.testedAt))[0]
  if (!latest) return <StatusBadge tone="neutral" dot={false}>未测试连接</StatusBadge>
  const stale = latest.modelRevision !== model.revision
  const tone = latest.status === 'Succeeded' ? (stale ? 'warn' : 'ok')
    : latest.status === 'Running' ? 'info'
      : latest.status === 'Blocked' || latest.status === 'CapabilityMismatch' || latest.status === 'Unknown'
        ? 'warn' : 'crit'
  return <StatusBadge tone={tone} dot={false}>
    {connectionTestStatusNames[latest.status]}{stale ? '（旧修订，需重测）' : ''}
  </StatusBadge>
}
export function AiSettingsPage() {
  const { user } = useAuth()
  if (!user || user.role !== 'admin') return <><PageHeader title="AI 设置" /><EmptyState title="需要管理员权限" description="模型配置与调用记录由管理员管理。" /></>
  return <Workspace key={user.id} userId={user.id} />
}

function Workspace({ userId }: { userId: string }) {
  const qc = useQueryClient()
  const prefix = ['ai', userId]
  const [searchParams, setSearchParams] = useSearchParams()
  const tab = pageTab(searchParams.get('tab'))
  const usageKeys = ['connectionId', 'period', 'cycleKey', 'reminderId']
  const scopedHistory = usageKeys.some((key) => searchParams.has(key))
  const setTab = (nextTab: PageTab) => {
    const next = new URLSearchParams(searchParams)
    for (const key of usageKeys) next.delete(key)
    next.set('tab', nextTab)
    setSearchParams(next, { replace: true })
  }
  const [callMode, setCallMode] = useState<'text' | 'vision' | 'asr' | 'note-asr'>('text')
  const [noteAsrOpened, setNoteAsrOpened] = useState(false)
  const [asrOpened, setAsrOpened] = useState(false)
  const [creatingAsr, setCreatingAsr] = useState(false)
  const [editing, setEditing] = useState<Model | null | undefined>(undefined)
  const [testing, setTesting] = useState<Model | null>(null)
  const [deleting, setDeleting] = useState<Model | null>(null)
  const [busy, setBusy] = useState(false)
  const [detailId, setDetailId] = useState<string | null>(null)
  const models = useQuery({ queryKey: [...prefix, 'models'], queryFn: ({ signal }) => aiApi.models(signal) })
  const settings = useQuery({ queryKey: [...prefix, 'settings'], queryFn: ({ signal }) => aiApi.settings(signal) })
  const connections = useQuery({ queryKey: [...prefix, 'connections'], queryFn: ({ signal }) => aiApi.connections(signal) })
  const connectionTests = useQuery({ queryKey: [...prefix, 'connection-tests'], queryFn: ({ signal }) => aiApi.connectionTests(signal), enabled: tab === 'models' })
  const presets = useQuery({ queryKey: ['ai-asr-presets'], queryFn: ({ signal }) => aiApi.asrPresets(signal), enabled: tab === 'asr' })
  const refresh = () => qc.invalidateQueries({ queryKey: prefix })
  useEffect(() => () => {
    void qc.cancelQueries({ queryKey: ['ai', userId] }).then(() => qc.removeQueries({ queryKey: ['ai', userId] }))
  }, [qc, userId])
  async function patchSettings(patch: Partial<SaveSettings>) {
    if (!settings.data) return
    setBusy(true)
    try {
      const saved = await aiApi.saveSettings({ enabled: settings.data.enabled, textModelId: settings.data.textModelId,
        visionModelId: settings.data.visionModelId, transcriptionModelId: settings.data.transcriptionModelId,
        noteOrganizationModelId: settings.data.noteOrganizationModelId ?? null,
        noteTodoModelId: settings.data.noteTodoModelId ?? null,
        calendarPlanningModelId: settings.data.calendarPlanningModelId ?? null,
        expectedRevision: settings.data.revision, ...patch })
      qc.setQueryData([...prefix, 'settings'], saved); notifySuccess('模型设置已保存')
    } catch (error) { notifyError(errorText(error)); void refresh() }
    finally { setBusy(false) }
  }
  return <div className="space-y-5">
    <PageHeader title="AI 设置" subtitle="模型与 ASR 配置 · 实际调用记录 · 统计" actions={<Button variant="secondary" size="sm" onClick={() => void refresh()}><RefreshCw className="size-4" aria-hidden />刷新</Button>} />
    <Segmented value={tab} onValueChange={setTab} options={[{ value: 'models', label: '模型设置' }, { value: 'asr', label: 'ASR 配置' }, { value: 'history', label: '调用记录' }, { value: 'usage', label: '统计' }]} />
    {tab === 'asr' && ((models.isError || settings.isError) ? <Card className="p-5"><EmptyState title="ASR 配置加载失败" description={errorText(models.error ?? settings.error)} action={<Button onClick={() => void refresh()}>重试</Button>} /></Card>
      : !models.data || !settings.data ? <Skeleton className="h-48" /> : <AsrSettings userId={userId} models={models.data} settings={settings.data} presets={presets.data ?? []}
        presetsLoading={presets.isLoading} presetsError={presets.isError} retryPresets={() => void presets.refetch()} busy={busy}
        patchSettings={patchSettings} edit={setEditing} create={() => { setCreatingAsr(true); setEditing(null) }} />)}
    <div hidden={tab !== 'models'} className="space-y-4">
      {(models.isError || settings.isError) && <p role="alert" className="text-sm text-text-2">设置刷新失败，请刷新核对；已开始的调用使用原配置。</p>}
      {(models.isError || settings.isError) && (!models.data || !settings.data) ? <Card className="p-5"><EmptyState title="模型设置加载失败" description={errorText(models.error ?? settings.error)} action={<Button onClick={() => void refresh()}>重试</Button>} /></Card>
        : !models.data || !settings.data ? <Skeleton className="h-48" /> : <>
          <Card className="space-y-4 p-5">
            <div className="flex items-center justify-between gap-4"><div><h2 className="text-sm font-semibold text-text-1">SDK 直连</h2><p className="mt-1 text-xs text-text-3">此开关控制所有 AI/ASR 调用；不存在旧网关回退路径。</p></div>
              <div className="flex items-center gap-2"><Label htmlFor="ai-sdk-enabled">启用 SDK 直连</Label><Switch id="ai-sdk-enabled" checked={settings.data.enabled} disabled={busy} onCheckedChange={(enabled) => void patchSettings({ enabled })} /></div></div>
            <div className="grid gap-3 md:grid-cols-3">{capabilities.map((cap) => {
              const field = cap === 'Text' ? 'textModelId' : cap === 'Vision' ? 'visionModelId' : 'transcriptionModelId'
              const chosen = settings.data![field]
              const options = models.data!.filter((m) => m.capabilities.includes(cap) && (m.enabled || m.id === chosen))
              return <div key={cap}><Label htmlFor={`ai-default-${cap}`}>默认{capabilityNames[cap]}模型</Label><Select id={`ai-default-${cap}`} ariaLabel={`默认${capabilityNames[cap]}模型`} value={chosen ?? ''} disabled={busy}
                options={[{ value: '', label: '未选择' }, ...options.map((m) => ({ value: m.id, label: m.name + (m.enabled ? '' : '（已停用）') }))]}
                onValueChange={(value) => void patchSettings({ [field]: value || null })} /></div>
            })}</div>
            <div className="space-y-2 rounded-ctl border border-border p-3">
              <div><p className="text-sm font-medium text-text-1">按用途默认模型</p>
                <p className="mt-1 text-xs leading-5 text-text-3">用途未选择时沿用上方文本/视觉默认；选择后不会再静默改用其他模型。笔记整理需要声明的能力覆盖本次材料（含图片时必须有视觉）。</p></div>
              <div className="grid gap-3 md:grid-cols-3">
                {purposeFields.map((field) => {
                  const chosen = settings.data![field.key]
                  const options = models.data!.filter((m) => m.capabilities.includes('Text') && (m.enabled || m.id === chosen))
                  return <div key={field.key}><Label htmlFor={`ai-purpose-${field.key}`}>{field.label}</Label>
                    <Select id={`ai-purpose-${field.key}`} ariaLabel={field.label} value={chosen ?? ''} disabled={busy}
                      options={[{ value: '', label: '沿用类型默认' }, ...options.map((m) => ({ value: m.id, label: m.name + (m.enabled ? '' : '（已停用）') }))]}
                      onValueChange={(value) => void patchSettings({ [field.key]: value || null })} /></div>
                })}
              </div>
            </div>
            <p className="text-xs text-text-3">已开始的调用使用固定配置。文本与图片直接调用，ASR通过接入预设使用独立模型与凭据。</p>
          </Card>
          <Card className="p-5"><div className="mb-4 flex flex-wrap items-center justify-between gap-3"><h2 className="text-sm font-semibold text-text-1">模型配置（{models.data.length}）</h2><div className="flex flex-wrap gap-2">
            <Button size="sm" variant="secondary" onClick={() => { setCreatingAsr(true); setEditing(null) }}>添加ASR配置</Button>
            <Button size="sm" variant="primary" onClick={() => { setCreatingAsr(false); setEditing(null) }}><Plus className="size-4" aria-hidden />添加模型</Button></div></div>
            {models.data.length === 0 ? <EmptyState title="添加第一个模型" description="保存服务地址、模型标识和凭据，即可启用文字调用。" />
              : <div className="grid gap-3 lg:grid-cols-2">{models.data.map((model) => <div key={model.id} className="min-w-0 space-y-2 rounded-ctl border border-border p-4">
                <div className="flex flex-wrap items-center gap-2"><span className="font-medium text-text-1">{model.name}</span><StatusBadge tone={model.enabled ? 'ok' : 'neutral'} dot={false}>{model.enabled ? '已启用' : '已停用'}</StatusBadge><ConnectionTestBadge model={model} tests={connectionTests.data ?? []} /></div>
                <p className="break-all font-mono text-xs text-text-2">{model.model}</p><p className="break-all text-xs text-text-3">{model.baseUrl}</p>
                <div className="flex flex-wrap gap-1">{model.capabilities.map((cap) => <Chip key={cap}>{capabilityNames[cap]}</Chip>)}</div>
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <span className="text-xs text-text-3">凭据{model.hasApiKey ? '已保存' : '未设置'} · {model.timeoutSeconds}秒 · {model.asrPresetId ? `ASR预设 ${model.asrPresetId}` : `${model.maxOutputTokens}输出上限`}</span>
                  <div className="flex flex-wrap gap-1">
                    <ModelPricingButton model={model} userId={userId} />
                    <Button size="sm" variant="ghost" onClick={() => setTesting(model)} aria-label={`测试连接 ${model.name}`}>测试连接</Button>
                    <Button size="sm" variant="ghost" onClick={() => setEditing(model)} aria-label={`编辑 ${model.name}`}>编辑</Button>
                    <Button size="sm" variant="ghost" onClick={() => setDeleting(model)} aria-label={`删除 ${model.name}`}>删除</Button>
                  </div>
                </div>
              </div>)}</div>}
          </Card>
          <Segmented className="flex-wrap rounded-2xl" value={callMode} onValueChange={(value) => { setCallMode(value); if (value === 'asr') setAsrOpened(true); if (value === 'note-asr') setNoteAsrOpened(true) }} options={[{ value: 'text', label: '文字调用' }, { value: 'vision', label: '图片与正文' }, { value: 'asr', label: '音频转写' }, { value: 'note-asr', label: '笔记录音任务' }]} />
          <div hidden={callMode !== 'text'}><TextCall userId={userId} models={models.data} settings={settings.data} changed={() => void refresh()} showDetail={setDetailId} /></div>
          <div hidden={callMode !== 'vision'}><VisionCall userId={userId} models={models.data} settings={settings.data} changed={() => void refresh()} showDetail={setDetailId} renderStatus={(status) => <State value={status} />} /></div>
          {asrOpened && <div hidden={callMode !== 'asr'}><AsrCall userId={userId} models={models.data} settings={settings.data} changed={() => void refresh()} showDetail={setDetailId} renderStatus={(status) => <State value={status} />} /></div>}
          {noteAsrOpened && <div hidden={callMode !== 'note-asr'}><NoteAsrTasks userId={userId} models={models.data} settings={settings.data} showDetail={setDetailId} /></div>}
        </>}
    </div>
    {tab === 'history' && (scopedHistory
      ? <UsageReminderHistory userId={userId} params={searchParams} clear={() => setTab('history')} />
      : <History prefix={prefix} showDetail={setDetailId} />)}
    {tab === 'usage' && <div className="space-y-4"><AiUsageLimits userId={userId} /><Statistics prefix={prefix} /></div>}
    {editing !== undefined && <ModelEditor key={editing?.id ?? (creatingAsr ? 'new-asr' : 'new')} model={editing}
      connections={connections.data ?? []} connectionsLoading={connections.isLoading}
      initialAsr={creatingAsr && editing === null} close={() => setEditing(undefined)} save={async (body) => { const result = await aiApi.saveModel(editing?.id, body); await refresh(); notifySuccess('模型已保存'); return result }} />}
    {testing && <ConnectionTestDialog model={testing} close={() => { setTesting(null); void refresh() }} onShowLog={setDetailId} />}
    <Dialog open={deleting != null} onOpenChange={(open) => { if (!open && !busy) setDeleting(null) }}><DialogContent showClose={!busy}>
      <DialogHeader title="删除模型配置" description="已有调用记录保留；默认模型需先切换或清空。" /><DialogBody><p className="text-sm text-text-2">确认删除“{deleting?.name}”？</p></DialogBody>
      <DialogFooter><Button variant="secondary" disabled={busy} onClick={() => setDeleting(null)}>取消</Button><Button variant="primary" loading={busy} onClick={() => {
        if (!deleting) return
        setBusy(true); void aiApi.removeModel(deleting).then(async () => { setDeleting(null); await refresh(); notifySuccess('模型配置已删除，调用记录保留') }).catch((e: unknown) => notifyError(errorText(e))).finally(() => setBusy(false))
      }}>删除配置</Button></DialogFooter>
    </DialogContent></Dialog>
    {detailId && <Detail id={detailId} prefix={prefix} close={() => setDetailId(null)} />}
  </div>
}

function AsrSettings({ userId, models, settings, presets, presetsLoading, presetsError, retryPresets, busy, patchSettings, edit, create }: {
  userId: string
  models: Model[]
  settings: ModelSettings
  presets: AsrPreset[]
  presetsLoading: boolean
  presetsError: boolean
  retryPresets: () => void
  busy: boolean
  patchSettings: (patch: Partial<SaveSettings>) => Promise<void>
  edit: (model: Model) => void
  create: () => void
}) {
  const asrModels = models.filter((model) => model.capabilities.includes('Transcription'))
  const defaultModel = models.find((model) => model.id === settings.transcriptionModelId)
  const defaultPreset = presets.find((preset) => preset.id === defaultModel?.asrPresetId)
  const configured = Boolean(settings.enabled && defaultModel?.enabled && defaultModel.hasApiKey && defaultPreset)
  const undetermined = presetsLoading || presetsError
  const status = undetermined ? '待判定' : configured ? '已配置' : asrModels.length ? '待完成' : '未配置'
  const tone = undetermined ? 'info' : configured ? 'ok' : asrModels.length ? 'warn' : 'neutral'
  return <div className="space-y-4">
    <Card className="space-y-4 p-5">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div><h2 className="text-sm font-semibold text-text-1">ASR 转写配置</h2>
          <p className="mt-1 max-w-[640px] text-xs leading-5 text-text-3">ASR 使用受信任接入预设。模型、地址与凭据作为管理员全局配置保存，普通用户只选择已启用的共享目标。</p></div>
        <Button variant="primary" size="sm" onClick={create}><Plus className="size-4" aria-hidden />添加 ASR 配置</Button>
      </div>
      <div className="flex flex-wrap items-center gap-2">
        <StatusBadge tone={tone} dot={false}>{status}</StatusBadge>
        <Chip>管理员全局配置</Chip>
        <span className="text-xs text-text-3">{settings.enabled ? 'SDK 直连已启用' : 'SDK 直连已停用'} · {asrModels.length} 个 ASR 配置</span>
      </div>
      {presetsError && <p role="alert" className="text-sm text-text-2">ASR 接入预设加载失败，暂时无法判断默认配置是否完整。<Button size="sm" variant="ghost" onClick={retryPresets}>重试</Button></p>}
      <div className="flex flex-wrap items-center justify-between gap-3 rounded-ctl border border-border p-3">
        <div><Label htmlFor="ai-asr-enabled">启用 AI / ASR 全局直连</Label>
          <p className="mt-1 text-xs leading-5 text-text-3">同时影响文字、视觉和语音转写；保存配置或手动选择模型不会自动发起模型调用。</p></div>
        <Switch id="ai-asr-enabled" checked={settings.enabled} disabled={busy} onCheckedChange={(enabled) => void patchSettings({ enabled })} />
      </div>
      <div className="max-w-md"><Label htmlFor="ai-default-asr-settings">默认语音转写模型</Label>
        <Select id="ai-default-asr-settings" ariaLabel="默认语音转写模型" value={settings.transcriptionModelId ?? ''} disabled={busy}
          options={[{ value: '', label: '未选择' }, ...asrModels.map((model) => ({ value: model.id, label: model.name + (model.enabled ? '' : '（已停用）') }))]}
          onValueChange={(value) => void patchSettings({ transcriptionModelId: value || null })} /></div>
      <p className="text-xs leading-5 text-text-3">默认模型需启用、保存凭据并绑定可用预设，才会被普通用户的笔记处理消费。密钥只保存在服务端，保存后不再回显；本页不会把密钥写入 URL、本地存储或日志。</p>
    </Card>
    <Card className="space-y-3 p-5">
      <div className="flex flex-wrap items-center justify-between gap-2"><h2 className="text-sm font-semibold text-text-1">已添加的 ASR 配置（{asrModels.length}）</h2>
        <Button size="sm" variant="ghost" onClick={retryPresets}>刷新预设</Button></div>
      {presetsLoading ? <Skeleton className="h-24" /> : !asrModels.length
        ? <EmptyState title="还没有 ASR 配置" description="添加语音转写模型，选择接入预设并保存独立凭据后，普通用户才能在笔记处理中选择共享目标。" />
        : <div className="grid gap-3 lg:grid-cols-2">{asrModels.map((model) => {
          const preset = presets.find((item) => item.id === model.asrPresetId)
          return <div key={model.id} className="min-w-0 space-y-2 rounded-ctl border border-border p-4">
            <div className="flex flex-wrap items-center gap-2"><span className="font-medium text-text-1">{model.name}</span>
              <StatusBadge tone={model.enabled ? 'ok' : 'neutral'} dot={false}>{model.enabled ? '已启用' : '已停用'}</StatusBadge>
              <StatusBadge tone={model.hasApiKey ? 'ok' : 'warn'} dot={false}>{model.hasApiKey ? '凭据已保存' : '凭据未设置'}</StatusBadge>
              {isMimoPro(model.model) && <StatusBadge tone="warn" dot={false}>Pro 不推荐长音频</StatusBadge>}</div>
            <p className="break-all text-xs text-text-2">{model.model} · {preset ? `${preset.name} v${preset.version}` : `预设 ${model.asrPresetId ?? '未绑定'}`}</p>
            <p className="break-all text-xs text-text-3">{model.baseUrl}</p>
            <div className="flex justify-end">
              <ModelPricingButton model={model} userId={userId} />
              <Button size="sm" variant="ghost" onClick={() => edit(model)} aria-label={`编辑 ASR ${model.name}`}>编辑</Button>
            </div>
          </div>
        })}</div>}
    </Card>
    <NoteAsrRoutingView userId={userId} />
  </div>
}

function TextCall({ userId, models, settings, changed, showDetail }: { userId: string; models: Model[]; settings: ModelSettings; changed: () => void; showDetail: (id: string) => void }) {
  const [selected, setSelected] = useState('')
  const [system, setSystem] = useState('')
  const [prompt, setPrompt] = useState('')
  const [pending, setPending] = useState(false)
  const [submitted, setSubmitted] = useState<CallRequest | null>(null)
  const [result, setResult] = useState<CallResult | null>(null)
  const [message, setMessage] = useState<string | null>(null)
  const abort = useRef<AbortController | null>(null)
  useEffect(() => () => abort.current?.abort(), [])
  const selectedModel = models.find((m) => m.id === (selected || settings.textModelId))
  const ready = settings.enabled && selectedModel?.enabled && selectedModel.capabilities.includes('Text')
  return <Card className="space-y-4 p-5">
    <div><h2 className="text-sm font-semibold text-text-1">文字调用</h2><p className="mt-1 text-xs text-text-3">按实际输入调用所选模型，保存系统提示、正文、回复及统计。每次新调用可能产生服务商费用。</p></div>
    <div><Label htmlFor="ai-call-model">本次模型</Label><Select id="ai-call-model" ariaLabel="本次模型" value={selected} options={[{ value: '', label: '使用默认文本模型' }, ...models.filter((m) => m.capabilities.includes('Text') && m.enabled).map((m) => ({ value: m.id, label: m.name }))]} onValueChange={setSelected} disabled={pending} /></div>
    {!ready && <p role="status" className="text-sm text-text-3">请先启用 SDK 直连，并选择已启用的文本模型。</p>}
    <div><Label htmlFor="ai-call-system">系统提示（可选）</Label><Textarea id="ai-call-system" value={system} maxLength={32000} rows={3} onChange={(e) => setSystem(e.target.value)} /></div>
    <div><Label htmlFor="ai-call-prompt">正文与上下文</Label><Textarea id="ai-call-prompt" value={prompt} maxLength={200000} rows={6} onChange={(e) => setPrompt(e.target.value)} placeholder="填写本次实际发送给模型的内容" /><p className="mt-1 text-xs text-text-3">总输入 {system.length + prompt.length} / 200000 字符；按原输入保留。当前为单次非流式调用。</p></div>
    <div className="flex flex-wrap gap-2">
      <Button variant="primary" loading={pending} disabled={!ready || !prompt.trim() || system.length + prompt.length > 200000 || submitted !== null} onClick={() => {
        const body: CallRequest = { clientRequestId: createAiRequestId(), expectedUserId: userId, prompt, systemPrompt: system || null, modelId: selected || null }
        const controller = new AbortController(); abort.current = controller; setSubmitted(body); setResult(null); setMessage(null); setPending(true)
        void aiApi.call(body, controller.signal).then(setResult).catch((error: unknown) => setMessage(controller.signal.aborted ? '已请求取消，请在调用记录中核对状态；上游是否结束以其记录为准。' : errorText(error) + '；请先核对本次记录，页面不会自动重发。'))
          .finally(() => { setPending(false); changed() })
      }}>发送并记录</Button>
      {pending && <Button variant="secondary" onClick={() => abort.current?.abort()}>取消等待</Button>}
      {submitted && !pending && <><Button variant="secondary" onClick={() => {
        void aiApi.lookup(submitted.clientRequestId).then((value) => { setResult(value); setMessage(null); changed() }).catch((e: unknown) => setMessage(errorText(e)))
      }}>核对本次状态</Button><Button variant="ghost" onClick={() => { setSubmitted(null); setResult(null); setMessage(null) }}>新建一次调用</Button></>}
    </div>
    {message && <p role="alert" className="rounded-ctl bg-surface p-3 text-sm text-text-2">{message}</p>}
    {result && <div className="space-y-3 rounded-ctl border border-border p-4"><div className="flex flex-wrap items-center justify-between gap-2"><State value={result.status} /><Button variant="ghost" size="sm" onClick={() => showDetail(result.logId)}>查看本次完整记录</Button></div>
      {result.errorMessage && <p role="alert" className="text-sm text-text-2">{result.errorMessage}</p>}
      {result.responseText != null && <pre aria-label="实际模型回复" className="max-h-80 overflow-auto whitespace-pre-wrap break-words text-sm text-text-1">{result.responseText}</pre>}
      {result.replayed && <p className="text-xs text-text-3">返回已有记录，本次没有重新执行模型调用。</p>}
    </div>}
  </Card>
}

function History({ prefix, showDetail }: { prefix: string[]; showDetail: (id: string) => void }) {
  const [page, setPage] = useState(1); const [status, setStatus] = useState(''); const [model, setModel] = useState(''); const [filter, setFilter] = useState('')
  const rows = useQuery({ queryKey: [...prefix, 'history', page, status, filter], queryFn: ({ signal }) => aiApi.history(page, status, filter, signal),
    refetchInterval: (query) => query.state.data?.items.some((r) => r.status === 'Running') ? 3000 : false })
  return <Card className="space-y-4 p-5"><div><h2 className="text-sm font-semibold text-text-1">调用记录</h2><p className="mt-1 text-xs text-text-3">SDK 直连与旧链路记录统一查询；点击记录查看实际消息、回复和配置快照。</p></div>
    <div className="flex flex-wrap items-end gap-3"><div className="w-44"><Label htmlFor="ai-log-status">状态</Label><Select id="ai-log-status" ariaLabel="记录状态" value={status} options={[{ value: '', label: '全部状态' }, ...Object.entries(states).map(([value, label]) => ({ value, label }))]} onValueChange={(v) => { setStatus(v); setPage(1) }} /></div>
      <form className="flex min-w-0 flex-1 gap-2" onSubmit={(e) => { e.preventDefault(); setFilter(model); setPage(1) }}><Input aria-label="按模型标识筛选" value={model} onChange={(e) => setModel(e.target.value)} placeholder="模型标识（精确匹配）" /><Button type="submit" variant="secondary">筛选</Button></form></div>
    {rows.isLoading ? <Skeleton className="h-40" /> : rows.isError ? <EmptyState title="记录读取失败" description={errorText(rows.error)} action={<Button onClick={() => void rows.refetch()}>重试</Button>} /> : !rows.data?.items.length ? <EmptyState title="暂无调用记录" description="完成一次文字调用后，会在这里显示实际请求与回复。" />
      : <div className="space-y-2">{rows.data.items.map((row) => <button key={row.id} type="button" className="flex w-full flex-wrap items-center justify-between gap-3 rounded-ctl border border-border p-3 text-left hover:bg-surface" onClick={() => showDetail(row.id)}>
        <div className="min-w-0"><p className="truncate text-sm font-medium text-text-1">{row.modelProfileName ?? row.model}</p><p className="mt-1 text-xs text-text-3">{formatTime(row.startedAt)} · {row.purpose === 'ai.asr-call' || row.purpose === 'ai.asr-job' ? 'ASR 转写' : row.purpose === 'ai.vision-call' ? 'SDK 视觉' : row.purpose === 'ai.text-call' ? 'SDK 直连' : row.module + ' / ' + row.purpose}</p></div>
        <div className="flex flex-wrap items-center gap-3 text-xs text-text-3"><State value={row.status} /><span>{row.totalTokens == null ? 'Token 未上报' : `${row.totalTokens} token`}</span><span>{row.durationMs == null ? '—' : `${row.durationMs}ms`}</span></div>
      </button>)}</div>}
    <div className="flex items-center justify-between gap-3 text-xs text-text-3"><span>{rows.data?.totalCount ?? 0} 条记录</span><div className="flex items-center gap-2"><Button size="sm" variant="secondary" disabled={page <= 1} onClick={() => setPage((v) => v - 1)}>上一页</Button><span>{page} / {Math.max(1, rows.data?.totalPages ?? 1)}</span><Button size="sm" variant="secondary" disabled={page >= (rows.data?.totalPages ?? 1)} onClick={() => setPage((v) => v + 1)}>下一页</Button></div></div>
  </Card>
}

function usageBoundary(date: string, endOfDay: boolean) {
  const [year, month, day] = date.split('-').map(Number)
  const iso = new Date(year, month - 1, day, endOfDay ? 23 : 0, endOfDay ? 59 : 0, endOfDay ? 59 : 0, endOfDay ? 999 : 0).toISOString()
  return endOfDay ? iso.replace('.999Z', '.999999Z') : iso
}

export function Statistics({ prefix }: { prefix: string[] }) {
  const [draftFrom, setDraftFrom] = useState('')
  const [draftTo, setDraftTo] = useState('')
  const [range, setRange] = useState({ from: '', to: '' })
  const invalidRange = draftFrom !== '' && draftTo !== '' && draftFrom > draftTo
  const usage = useQuery({ queryKey: [...prefix, 'usage', range.from, range.to], queryFn: ({ signal }) => aiApi.usage({
    from: range.from ? usageBoundary(range.from, false) : undefined,
    to: range.to ? usageBoundary(range.to, true) : undefined,
  }, signal),
    refetchInterval: (query) => (query.state.data?.runningCount ?? 0) > 0 ? 3000 : false })
  const u = usage.data
  const finished = u ? u.requestCount - (u.runningCount ?? 0) : 0
  return <div className="space-y-4">
    <Card className="space-y-3 p-5">
      <div><h2 className="text-sm font-semibold text-text-1">时间范围</h2><p className="mt-1 text-xs text-text-3">按当前浏览器本地日期对应的调用开始时间筛选统计，留空查看全部历史。</p></div>
      <div className="flex flex-wrap items-end gap-3">
        <div className="w-44"><Label htmlFor="ai-usage-from">开始日期</Label><Input id="ai-usage-from" type="date" value={draftFrom} onChange={(event) => setDraftFrom(event.target.value)} /></div>
        <div className="w-44"><Label htmlFor="ai-usage-to">结束日期</Label><Input id="ai-usage-to" type="date" value={draftTo} onChange={(event) => setDraftTo(event.target.value)} /></div>
        <Button variant="secondary" disabled={invalidRange || (draftFrom === range.from && draftTo === range.to)} onClick={() => setRange({ from: draftFrom, to: draftTo })}>应用筛选</Button>
        <Button variant="ghost" disabled={draftFrom === '' && draftTo === '' && range.from === '' && range.to === ''} onClick={() => { setDraftFrom(''); setDraftTo(''); setRange({ from: '', to: '' }) }}>清除日期</Button>
      </div>
      {invalidRange && <p role="alert" className="text-sm text-text-2">结束日期不能早于开始日期。</p>}
      <p className="text-xs text-text-3">当前范围：{range.from || range.to ? (range.from || '最早') + ' 至 ' + (range.to || '最新') : '全部历史'}</p>
    </Card>
    {usage.isLoading ? <Skeleton className="h-48" /> : usage.isError || !u ? <EmptyState title="统计读取失败" description={errorText(usage.error)} action={<Button onClick={() => void usage.refetch()}>重试</Button>} /> : <>
      <div className="grid grid-cols-2 gap-3 lg:grid-cols-3">
        {[['记录数', u.requestCount], ['记录成功率（已结束）', finished > 0 ? (u.successCount / finished * 100).toFixed(1) + '%' : '—'], ['输入 Token（已上报）', u.promptTokens], ['输出 Token（已上报）', u.completionTokens], ['总 Token（已上报）', u.totalTokens], ['平均耗时', u.averageDurationMs == null ? '—' : Math.round(u.averageDurationMs) + 'ms']].map(([label, value]) => <Card key={String(label)} className="p-4"><p className="text-xs text-text-3">{label}</p><p className="mt-2 text-xl font-semibold text-text-1">{value}</p></Card>)}
      </div><p className="text-xs text-text-3">进行中 {u.runningCount ?? 0} 条，已结束未成功 {u.failureCount} 条。Token 汇总仅含服务商上报数据，{u.unknownTokenUsageCount ?? 0} 条未完整上报；费用{(u.knownCostRequestCount ?? 0) === 0 ? '未提供，不能按零费用解释' : '按每条记录的币种查看，不跨币种合计'}。</p>
      <Card className="space-y-3 p-5"><h2 className="text-sm font-semibold text-text-1">按模型标识</h2>{u.byModel.length === 0 ? <EmptyState title="暂无统计" /> : u.byModel.map((group) => <div key={group.groupKey} className="flex flex-wrap justify-between gap-2 border-b border-divider py-2 text-sm"><span className="break-all text-text-1">{group.groupKey}</span><span className="text-text-3">{group.requestCount} 条 · 成功 {group.successCount} · 进行中 {group.runningCount ?? 0} · {group.totalTokens} 已上报 token</span></div>)}</Card>
    </>}
  </div>
}

function Detail({ id, prefix, close }: { id: string; prefix: string[]; close: () => void }) {
  const viewer = prefix[1]!
  const data = useQuery({
    queryKey: [...prefix, 'detail', id],
    queryFn: async ({ signal }) => {
      const row = await aiApi.detail(id, signal)
      if (row.id !== id) throw new Error('返回的调用标识与所选记录不符。')
      const owned = row.userId === viewer
      // Cross-account data is already server-projected. Keep the local allowlist and
      // reject unknown free text so an older or misconfigured server cannot leak it.
      return { id: row.id, model: owned ? row.modelProfileName ?? row.model : row.model,
        status: row.status, startedAt: row.startedAt, durationMs: row.durationMs, usage: row.usage,
        purpose: row.purpose, userId: row.userId, initiatedAt: row.initiatedAt, finishedAt: row.finishedAt,
        errorCode: owned ? row.errorCode : publicDiagnosticCode(row.errorCode),
        errorMessage: owned ? row.errorMessage : publicDiagnosticReason(row.errorMessage),
        content: owned ? row : null, owned }
    },
    refetchInterval: q => q.state.data?.status === 'Running' ? 3000 : false,
  })
  const row = data.data
  return <Dialog open onOpenChange={open => { if (!open) close() }}>
    <DialogContent className="max-w-[760px]">
      <DialogHeader title="调用详情" description={row ? `${row.model} · ${formatTime(row.startedAt)}` : '读取调用记录'} />
      <DialogBody className="space-y-4">
        {data.isLoading ? <Skeleton className="h-40" /> : data.isError || !row ? <EmptyState title="详情读取失败"
          description={errorText(data.error)} action={<Button onClick={() => void data.refetch()}>重试</Button>} /> : <>
          <div className="flex flex-wrap items-center gap-3"><State value={row.status} />
            <span className="break-all text-xs text-text-3">调用标识：{row.id}</span></div>
          <p className="text-xs text-text-3">输入 Token {row.usage?.promptTokens ?? '未上报'} · 输出 Token {row.usage?.completionTokens ?? '未上报'} · 总 Token {row.usage?.totalTokens ?? '未上报'} · 耗时 {row.durationMs == null ? '未记录' : `${row.durationMs}ms`} · 费用 {row.usage?.estimatedCost == null ? '未知' : `${row.usage.estimatedCost} ${row.usage.currency ?? '（币种未提供）'}（估算）`}</p>
          <p className="break-all text-xs text-text-3">用途 {row.purpose} · 模型 {row.model} · 归属 {row.userId ?? '—'}</p>
          <p className="break-all text-xs text-text-3">发起 {row.initiatedAt ? formatTime(row.initiatedAt) : '—'} · 完成 {row.finishedAt ? formatTime(row.finishedAt) : '—'} · 耗时 {row.durationMs == null ? '—' : `${row.durationMs}ms`}</p>
          {row.errorCode && <p className="break-all text-xs text-text-3">错误代码：{row.errorCode}</p>}
          {row.content ? <CallRecordContent row={row.content} viewer={viewer} /> : <section aria-label="仅显示排障信息" className="space-y-3 rounded-ctl border border-border p-4">
            <p className="text-sm font-medium text-text-1">仅显示排障信息</p>
            <p className="text-xs leading-5 text-text-3">当前账号不是该调用的归属账号，仅展示公开排障字段；本人内容与材料不会读取。</p>
            {row.errorMessage && <p role="alert" className="rounded-ctl bg-surface p-3 text-sm text-text-2">{row.errorMessage}</p>}
            <dl className="grid gap-2 text-xs text-text-3 sm:grid-cols-2">
              <div><dt>提示词与材料</dt><dd>—</dd></div>
              <div><dt>模型回复</dt><dd>—</dd></div>
              <div><dt>请求与回复快照</dt><dd>—</dd></div>
              <div><dt>解析结果、Schema 与元数据</dt><dd>—</dd></div>
              <div><dt>来源对象</dt><dd>—</dd></div>
              <div><dt>材料请求</dt><dd>未发起</dd></div>
            </dl>
          </section>}
        </>}
      </DialogBody>
      <DialogFooter><Button variant="secondary" onClick={close}>关闭</Button></DialogFooter>
    </DialogContent>
  </Dialog>
}
