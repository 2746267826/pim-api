import { useEffect, useRef, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus, RefreshCw } from 'lucide-react'
import { useLocation, useNavigate, useSearchParams } from 'react-router'
import { useAuth } from '@/features/auth/auth-context'
import { notifyError, notifySuccess } from '@/lib/notify'
import { formatTime } from '@/lib/datetime'
import { Button, Card, Chip, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, EmptyState, Input, Label, PageHeader, Segmented, Select, Skeleton, StatusBadge, Switch, Textarea } from '@/components/ui'
import { aiApi, type AiProviderConnection, type AsrPreset, type CallRequest, type CallResult, type Capability, type ConnectionTestSummary, type Model, type ModelSettings, type SaveSettings, type UsageGroup } from './api'
import { createAiRequestId } from './request-id'
import { capabilityNames, ModelEditor } from './model-editor'
import { ModelPricingButton } from './model-pricing'
import { VisionCall } from './vision-call'
import { AsrCall } from './asr-call'
import { NoteAsrTasks } from './note-asr-tasks'
import { isMimoPro } from './asr-model-guidance'
import { NoteAsrRoutingView } from './note-asr-routing-view'
import { AiUsageLimits, UsageReminderHistory } from './ai-usage-limits'
import { ConnectionTestDialog, connectionTestStatusNames } from './connection-test'

const states = { Preparing: '准备中', Queued: '排队中', Cancelling: '取消中', Succeeded: '成功', Failed: '失败', Blocked: '未执行', TimedOut: '超时', FailedValidation: '结构不符', Running: '进行中', Cancelled: '已取消', Incomplete: '未完整/未确认' }
const pageTabs = ['models', 'asr', 'history', 'usage'] as const
type PageTab = typeof pageTabs[number]
const defaultCapabilities = ['Text', 'Vision', 'Transcription'] as const
const usageCostBasisNames: Record<string, string> = {
  configured_estimate: '按配置费率估算',
  provider_actual: '服务商实际费用',
  provider_estimate: '服务商估算费用',
}
const purposeFields = [
  { key: 'noteOrganizationModelId' as const, label: '笔记整理默认模型', requiredCapabilities: ['Text', 'AudioUnderstanding'] as const },
  { key: 'noteTodoModelId' as const, label: '提取待办默认模型', requiredCapabilities: ['Text'] as const },
  { key: 'calendarPlanningModelId' as const, label: '日历排程默认模型', requiredCapabilities: ['Text'] as const },
]
function pageTab(value: string | null): PageTab {
  return pageTabs.includes(value as PageTab) ? value as PageTab : 'models'
}
type UsageRange = 'today' | 'last7days' | 'month' | 'all' | 'custom'
type UsageFilters = {
  from: string
  to: string
  range: UsageRange
  connectionId: string
  modelProfileId: string
  purpose: string
}
function parseUsageRange(value: string | null): UsageRange {
  return value === 'today' || value === 'last7days' || value === 'month' || value === 'all' || value === 'custom'
    ? value : 'today'
}
function localDateValue(date: Date) {
  const year = date.getFullYear()
  const month = String(date.getMonth() + 1).padStart(2, '0')
  const day = String(date.getDate()).padStart(2, '0')
  return year + '-' + month + '-' + day
}
function currentLocalDate() {
  return localDateValue(new Date())
}
function shiftLocalDate(value: string, days: number) {
  const [year, month, day] = value.split('-').map(Number)
  return localDateValue(new Date(year, month - 1, day + days))
}
function dateRange(range: UsageRange, current = currentLocalDate()) {
  if (range === 'today') return { from: current, to: current }
  if (range === 'last7days') return { from: shiftLocalDate(current, -6), to: current }
  if (range === 'month') {
    const [year, month] = current.split('-').map(Number)
    return { from: localDateValue(new Date(year, month - 1, 1)), to: current }
  }
  if (range === 'all') return { from: '', to: '' }
  return { from: current, to: current }
}
function State({ value }: { value: string }) {
  return <StatusBadge dot={false} tone={value === 'Succeeded' ? 'ok' : ['Preparing', 'Running', 'Queued', 'Cancelling'].includes(value) ? 'info' : ['Blocked', 'Cancelled', 'Incomplete', 'TimedOut'].includes(value) ? 'warn' : 'crit'}>{states[value as keyof typeof states] ?? value}</StatusBadge>
}
const errorText = (error: unknown) => error instanceof Error ? error.message : '请求失败，请稍后重试'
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
  const navigate = useNavigate()
  const location = useLocation()
  const prefix = ['ai', userId]
  const [searchParams, setSearchParams] = useSearchParams()
  const tab = pageTab(searchParams.get('tab'))
  const usageKeys = ['connectionId', 'period', 'cycleKey', 'reminderId']
  const scopedHistory = usageKeys.some((key) => searchParams.has(key))
  const setTab = (nextTab: PageTab) => {
    const next = new URLSearchParams(searchParams)
    for (const key of usageKeys) next.delete(key)
    if (nextTab !== 'history') next.delete('historySource')
    next.set('tab', nextTab)
    setSearchParams(next, { replace: true })
  }
  const defaultToday = currentLocalDate()
  const storedRange = searchParams.get('usageRange')
  const usageRange = parseUsageRange(storedRange)
  const fallbackDates = dateRange(usageRange, defaultToday)
  const savedUsageFilters = {
    from: storedRange === null ? fallbackDates.from : searchParams.get('usageFrom') ?? fallbackDates.from,
    to: storedRange === null ? fallbackDates.to : searchParams.get('usageTo') ?? fallbackDates.to,
    range: usageRange,
    connectionId: searchParams.get('usageConnectionId') ?? '',
    modelProfileId: searchParams.get('usageModelProfileId') ?? '',
    purpose: searchParams.get('usagePurpose') ?? '',
  }
  const updateUsageFilters = (filters: UsageFilters) => {
    const next = new URLSearchParams(searchParams)
    next.set('usageRange', filters.range)
    for (const [key, value] of [
      ['usageFrom', filters.from], ['usageTo', filters.to],
      ['usageConnectionId', filters.connectionId], ['usageModelProfileId', filters.modelProfileId],
      ['usagePurpose', filters.purpose],
    ] as const) {
      if (value) next.set(key, value)
      else next.delete(key)
    }
    setSearchParams(next, { replace: true })
  }
  const openUsageHistory = (filters: { from?: string; to?: string; connectionId?: string; modelProfileId?: string; purpose?: string; model?: string }) => {
    const next = new URLSearchParams(searchParams)
    next.set('tab', 'history')
    next.set('historySource', 'usage')
    for (const key of ['historyFrom', 'historyTo', 'historyConnectionId', 'historyModelProfileId', 'historyPurpose', 'historyModel']) next.delete(key)
    if (filters.from) next.set('historyFrom', usageBoundary(filters.from, false))
    if (filters.to) next.set('historyTo', usageBoundary(filters.to, true))
    if (filters.connectionId) next.set('historyConnectionId', filters.connectionId)
    if (filters.modelProfileId) next.set('historyModelProfileId', filters.modelProfileId)
    if (filters.purpose) next.set('historyPurpose', filters.purpose)
    if (filters.model) next.set('historyModel', filters.model)
    setSearchParams(next)
  }
  const hasUsageHistoryContext = searchParams.get('historySource') === 'usage' ||
    ['historyFrom', 'historyTo', 'historyConnectionId', 'historyModelProfileId', 'historyPurpose', 'historyModel']
      .some((key) => searchParams.has(key))
  const returnToUsage = () => {
    const next = new URLSearchParams(searchParams)
    next.set('tab', 'usage')
    next.delete('historySource')
    setSearchParams(next)
  }
  const [callMode, setCallMode] = useState<'text' | 'vision' | 'asr' | 'note-asr'>('text')
  const [noteAsrOpened, setNoteAsrOpened] = useState(false)
  const [asrOpened, setAsrOpened] = useState(false)
  const [creatingAsr, setCreatingAsr] = useState(false)
  const [editing, setEditing] = useState<Model | null | undefined>(undefined)
  const [testing, setTesting] = useState<Model | null>(null)
  const [deleting, setDeleting] = useState<Model | null>(null)
  const [busy, setBusy] = useState(false)
  const models = useQuery({ queryKey: [...prefix, 'models'], queryFn: ({ signal }) => aiApi.models(signal) })
  const settings = useQuery({ queryKey: [...prefix, 'settings'], queryFn: ({ signal }) => aiApi.settings(signal) })
  const connections = useQuery({ queryKey: [...prefix, 'connections'], queryFn: ({ signal }) => aiApi.connections(signal) })
  const connectionTests = useQuery({ queryKey: [...prefix, 'connection-tests'], queryFn: ({ signal }) => aiApi.connectionTests(signal), enabled: tab === 'models' })
  const presets = useQuery({ queryKey: ['ai-asr-presets'], queryFn: ({ signal }) => aiApi.asrPresets(signal), enabled: tab === 'asr' })
  const refresh = () => qc.invalidateQueries({ queryKey: prefix })
  const showDetail = (id: string) => navigate('/settings/ai/requests/' + encodeURIComponent(id), {
    state: { returnTo: location.pathname + location.search },
  })
  useEffect(() => () => {
    void qc.cancelQueries({ queryKey: ['ai', userId] }).then(() => qc.removeQueries({ queryKey: ['ai', userId] }))
  }, [qc, userId])
  async function patchSettings(patch: Partial<SaveSettings>) {
    if (!settings.data) return
    setBusy(true)
    try {
      const currentNoteOrganizationModel = models.data?.find((model) => model.id === settings.data!.noteOrganizationModelId)
      const currentNoteOrganizationIsValid = settings.data.noteOrganizationModelId == null ||
        currentNoteOrganizationModel?.capabilities.includes('Text') === true &&
        currentNoteOrganizationModel?.capabilities.includes('AudioUnderstanding') === true
      const noteOrganizationPatch = Object.prototype.hasOwnProperty.call(patch, 'noteOrganizationModelId')
        ? { noteOrganizationModelId: patch.noteOrganizationModelId }
        : currentNoteOrganizationIsValid
          ? { noteOrganizationModelId: settings.data.noteOrganizationModelId ?? null }
          : {}
      const saved = await aiApi.saveSettings({ enabled: settings.data.enabled, textModelId: settings.data.textModelId,
        visionModelId: settings.data.visionModelId, transcriptionModelId: settings.data.transcriptionModelId,
        noteTodoModelId: settings.data.noteTodoModelId ?? null,
        calendarPlanningModelId: settings.data.calendarPlanningModelId ?? null,
        callContentRetentionDays: settings.data.callContentRetentionDays ?? 30,
        ...noteOrganizationPatch,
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
            <div className="grid gap-3 md:grid-cols-3">{defaultCapabilities.map((cap) => {
              const field = cap === 'Text' ? 'textModelId' : cap === 'Vision' ? 'visionModelId' : 'transcriptionModelId'
              const chosen = settings.data![field]
              const options = models.data!.filter((m) => m.capabilities.includes(cap) && (m.enabled || m.id === chosen))
              return <div key={cap}><Label htmlFor={`ai-default-${cap}`}>默认{capabilityNames[cap]}模型</Label><Select id={`ai-default-${cap}`} ariaLabel={`默认${capabilityNames[cap]}模型`} value={chosen ?? ''} disabled={busy}
                options={[{ value: '', label: '未选择' }, ...options.map((m) => ({ value: m.id, label: m.name + (m.enabled ? '' : '（已停用）') }))]}
                onValueChange={(value) => void patchSettings({ [field]: value || null })} /></div>
            })}</div>
            <div className="space-y-2 rounded-ctl border border-border p-3">
              <div><p className="text-sm font-medium text-text-1">按用途默认模型</p>
                <p className="mt-1 text-xs leading-5 text-text-3">用途未选择时沿用上方文本/视觉默认；选择后不会再静默改用其他模型。笔记整理需要声明的能力覆盖本次材料（含图片时必须有视觉，含录音时必须有音频理解）。旧配置若不满足能力会标记为待更换，其他设置仍可保存。</p></div>
              <div className="grid gap-3 md:grid-cols-3">
                {purposeFields.map((field) => {
                  const chosen = settings.data![field.key]
                  const options = models.data!.filter((m) => {
                    const meetsRequirements = field.requiredCapabilities.every((capability: Capability) => m.capabilities.includes(capability))
                    return m.id === chosen || meetsRequirements && m.enabled
                  })
                  return <div key={field.key}><Label htmlFor={`ai-purpose-${field.key}`}>{field.label}</Label>
                    <Select id={`ai-purpose-${field.key}`} ariaLabel={field.label} value={chosen ?? ''} disabled={busy}
                      options={[{ value: '', label: '沿用类型默认' }, ...options.map((m) => {
                        const meetsRequirements = field.requiredCapabilities.every((capability: Capability) => m.capabilities.includes(capability))
                        const suffix = m.id === chosen && !meetsRequirements
                          ? '（当前配置不满足用途能力，请更换）'
                          : m.enabled ? '' : '（已停用）'
                        return { value: m.id, label: m.name + suffix }
                      })]}
                      onValueChange={(value) => void patchSettings({ [field.key]: value || null })} /></div>
                })}
              </div>
            </div>
            <div className="grid gap-2 sm:grid-cols-[minmax(12rem,1fr)_minmax(12rem,16rem)] sm:items-end">
              <div>
                <Label htmlFor="ai-call-content-retention">调用内容保留期限</Label>
                <p className="mt-1 text-xs leading-5 text-text-3">按调用结束时间清理请求、回复及调用材料。本人也可提前清理已结束调用的内容。</p>
              </div>
              <Select id="ai-call-content-retention" ariaLabel="调用内容保留期限"
                value={String(settings.data.callContentRetentionDays ?? 30)} disabled={busy}
                options={[{ value: '7', label: '7 天' }, { value: '30', label: '30 天' },
                  { value: '90', label: '90 天' }, { value: '0', label: '仅手动清理' }]}
                onValueChange={(value) => void patchSettings({ callContentRetentionDays: Number(value) })} />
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
          <div hidden={callMode !== 'text'}><TextCall userId={userId} models={models.data} settings={settings.data} changed={() => void refresh()} showDetail={showDetail} /></div>
          <div hidden={callMode !== 'vision'}><VisionCall userId={userId} models={models.data} settings={settings.data} changed={() => void refresh()} showDetail={showDetail} renderStatus={(status) => <State value={status} />} /></div>
          {asrOpened && <div hidden={callMode !== 'asr'}><AsrCall userId={userId} models={models.data} settings={settings.data} changed={() => void refresh()} showDetail={showDetail} renderStatus={(status) => <State value={status} />} /></div>}
          {noteAsrOpened && <div hidden={callMode !== 'note-asr'}><NoteAsrTasks userId={userId} models={models.data} settings={settings.data} showDetail={showDetail} /></div>}
        </>}
    </div>
    {tab === 'history' && (scopedHistory
      ? <UsageReminderHistory userId={userId} params={searchParams} clear={() => setTab('history')} />
      : <History prefix={prefix} showDetail={showDetail}
        initialFilters={{ from: searchParams.get('historyFrom') ?? '', to: searchParams.get('historyTo') ?? '',
          connectionId: searchParams.get('historyConnectionId') ?? '', modelProfileId: searchParams.get('historyModelProfileId') ?? '',
          purpose: searchParams.get('historyPurpose') ?? '', model: searchParams.get('historyModel') ?? '' }}
        returnToUsage={hasUsageHistoryContext ? returnToUsage : undefined} />)}
    {tab === 'usage' && <div className="space-y-4"><AiUsageLimits userId={userId} /><Statistics prefix={prefix} connections={connections.data ?? []} models={models.data ?? []}
      initialFilters={savedUsageFilters} onFiltersChange={updateUsageFilters} openHistory={openUsageHistory} /></div>}
    {editing !== undefined && <ModelEditor key={editing?.id ?? (creatingAsr ? 'new-asr' : 'new')} model={editing}
      connections={connections.data ?? []} connectionsLoading={connections.isLoading}
      initialAsr={creatingAsr && editing === null} close={() => setEditing(undefined)} save={async (body) => { const result = await aiApi.saveModel(editing?.id, body); await refresh(); notifySuccess('模型已保存'); return result }} />}
    {testing && <ConnectionTestDialog model={testing} close={() => { setTesting(null); void refresh() }} onShowLog={showDetail} />}
    <Dialog open={deleting != null} onOpenChange={(open) => { if (!open && !busy) setDeleting(null) }}><DialogContent showClose={!busy}>
      <DialogHeader title="删除模型配置" description="已有调用记录保留；默认模型需先切换或清空。" /><DialogBody><p className="text-sm text-text-2">确认删除“{deleting?.name}”？</p></DialogBody>
      <DialogFooter><Button variant="secondary" disabled={busy} onClick={() => setDeleting(null)}>取消</Button><Button variant="primary" loading={busy} onClick={() => {
        if (!deleting) return
        setBusy(true); void aiApi.removeModel(deleting).then(async () => { setDeleting(null); await refresh(); notifySuccess('模型配置已删除，调用记录保留') }).catch((e: unknown) => notifyError(errorText(e))).finally(() => setBusy(false))
      }}>删除配置</Button></DialogFooter>
    </DialogContent></Dialog>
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

function History({ prefix, showDetail, initialFilters, returnToUsage }: {
  prefix: string[]
  showDetail: (id: string) => void
  initialFilters?: { from: string; to: string; connectionId: string; modelProfileId: string; purpose: string; model: string }
  returnToUsage?: () => void
}) {
  const filters = initialFilters ?? { from: '', to: '', connectionId: '', modelProfileId: '', purpose: '', model: '' }
  const [page, setPage] = useState(1)
  const [status, setStatus] = useState('')
  const [model, setModel] = useState(filters.model)
  const [modelFilter, setModelFilter] = useState(filters.model)
  const rows = useQuery({ queryKey: [...prefix, 'history', page, status, modelFilter, filters.from, filters.to, filters.connectionId, filters.modelProfileId, filters.purpose], queryFn: ({ signal }) => aiApi.history(page, status, modelFilter, signal, filters),
    refetchInterval: (query) => query.state.data?.items.some((r) => r.status === 'Running') ? 3000 : false })
  return <Card className="space-y-4 p-5"><div className="flex flex-wrap items-start justify-between gap-3"><div><h2 className="text-sm font-semibold text-text-1">调用记录</h2><p className="mt-1 text-xs text-text-3">SDK 直连与旧链路记录统一查询；点击记录查看实际消息、回复和配置快照。</p></div>{returnToUsage && <Button variant="secondary" size="sm" onClick={returnToUsage}>返回统计</Button>}</div>
    <div className="flex flex-wrap items-end gap-3"><div className="w-44"><Label htmlFor="ai-log-status">状态</Label><Select id="ai-log-status" ariaLabel="记录状态" value={status} options={[{ value: '', label: '全部状态' }, ...Object.entries(states).map(([value, label]) => ({ value, label }))]} onValueChange={(v) => { setStatus(v); setPage(1) }} /></div>
      <form className="flex min-w-0 flex-1 items-end gap-2" onSubmit={(event) => { event.preventDefault(); setModelFilter(model.trim()); setPage(1) }}><div className="min-w-0 flex-1"><Label htmlFor="ai-log-model">模型标识</Label><Input id="ai-log-model" aria-label="按模型标识筛选" value={model} onChange={(event) => setModel(event.target.value)} placeholder="模型标识（精确匹配）" /></div><Button type="submit" variant="secondary">筛选</Button></form></div>
    {(filters.from || filters.to || filters.connectionId || filters.modelProfileId || filters.purpose || modelFilter) && <p className="break-words text-xs text-text-3">已保留统计筛选 · 时间 {filters.from || '最早'} 至 {filters.to || '最新'} · 连接 {filters.connectionId || '全部'} · 模型配置 {filters.modelProfileId || '全部'} · 用途 {filters.purpose || '全部'} · 模型 {modelFilter || '全部'}</p>}
    {rows.isError && !rows.data && <EmptyState title="记录读取失败" description={errorText(rows.error)} action={<Button onClick={() => void rows.refetch()}>重试</Button>} />}
    {rows.isError && rows.data && <p role="alert" className="text-sm text-text-2">刷新失败，保留了当前筛选条件下上次成功读取的记录。{errorText(rows.error)}</p>}
    {rows.isLoading ? <Skeleton className="h-40" /> : !rows.data?.items.length ? <EmptyState title="暂无调用记录" description="没有匹配当前筛选条件的调用记录。" />
      : <div className="space-y-2">{rows.data.items.map((row) => <button key={row.id} type="button" className="flex w-full flex-wrap items-center justify-between gap-3 rounded-ctl border border-border p-3 text-left hover:bg-surface" onClick={() => showDetail(row.id)}>
        <div className="min-w-0"><p className="truncate text-sm font-medium text-text-1">{row.modelProfileName ?? row.model}</p><p className="mt-1 text-xs text-text-3">{formatTime(row.startedAt)} · {row.purpose === 'ai.asr-call' || row.purpose === 'ai.asr-job' ? 'ASR 转写' : row.purpose === 'ai.vision-call' ? 'SDK 视觉' : row.purpose === 'ai.text-call' ? 'SDK 直连' : row.module + ' / ' + row.purpose}</p></div>
        <div className="flex flex-wrap items-center gap-3 text-xs text-text-3"><State value={row.status} /><span>{row.totalTokens == null ? 'Token 未上报' : `${row.totalTokens} token`}</span><span>{row.durationMs == null ? '—' : `${row.durationMs}ms`}</span></div>
      </button>)}</div>}
    {rows.data && <div className="flex items-center justify-between gap-3 text-xs text-text-3"><span>{rows.data.totalCount} 条记录</span><div className="flex items-center gap-2"><Button size="sm" variant="secondary" disabled={page <= 1} onClick={() => setPage((v) => v - 1)}>上一页</Button><span>{page} / {Math.max(1, rows.data.totalPages)}</span><Button size="sm" variant="secondary" disabled={page >= rows.data.totalPages} onClick={() => setPage((v) => v + 1)}>下一页</Button></div></div>}
  </Card>
}

function usageBoundary(date: string, endOfDay: boolean) {
  const [year, month, day] = date.split('-').map(Number)
  return new Date(year, month - 1, day + (endOfDay ? 1 : 0), 0, 0, 0, 0).toISOString()
}

function UsageGroupList({ title, groups, onOpen }: {
  title: string
  groups: UsageGroup[]
  onOpen: (group: UsageGroup) => void
}) {
  return <Card className="space-y-3 p-5"><h2 className="text-sm font-semibold text-text-1">{title}</h2>
    {groups.length === 0 ? <EmptyState title="暂无统计" /> : groups.map((group, index) => {
      const unknownPrompt = group.unknownPromptTokenUsageCount ?? group.unknownTokenUsageCount ?? 0
      const unknownCompletion = group.unknownCompletionTokenUsageCount ?? group.unknownTokenUsageCount ?? 0
      const unknownTotal = group.unknownTotalTokenUsageCount ?? group.unknownTokenUsageCount ?? 0
      return <div key={group.groupKey + '-' + index} className="flex flex-wrap items-center justify-between gap-3 border-b border-divider py-2 text-sm">
      <div className="min-w-0"><p className="break-all text-text-1">{group.groupKey}</p><p className="mt-1 text-xs text-text-3">已提交 {group.requestCount} · 成功 {group.successCount} · 确认失败 {group.failureCount} · 待处理 {group.pendingCount ?? group.runningCount ?? 0} · 结果未确认 {group.resultUnknownCount ?? 0} · 已取消 {group.cancelledCount ?? 0}</p><p className="mt-1 text-xs text-text-3">输入 {reportedTokenValue(group.promptTokens, group.requestCount, unknownPrompt)} · 输出 {reportedTokenValue(group.completionTokens, group.requestCount, unknownCompletion)} · 总量 {reportedTokenValue(group.totalTokens, group.requestCount, unknownTotal)}</p><p className="mt-1 text-xs text-text-3">各字段未上报 · 输入 {unknownPrompt} · 输出 {unknownCompletion} · 总量 {unknownTotal}</p></div>
      <Button size="sm" variant="secondary" onClick={() => onOpen(group)}>查看记录</Button>
    </div>
    })}
  </Card>
}

function reportedTokenValue(value: number, submitted: number, unknown: number) {
  return submitted - unknown > 0 ? value : '—'
}

export function Statistics({ prefix, connections, models, initialFilters, onFiltersChange, openHistory }: {
  prefix: string[]
  connections: AiProviderConnection[]
  models: Model[]
  initialFilters: UsageFilters
  onFiltersChange: (filters: UsageFilters) => void
  openHistory?: (filters: { from?: string; to?: string; connectionId?: string; modelProfileId?: string; purpose?: string; model?: string }) => void
}) {
  const [draft, setDraft] = useState(initialFilters)
  const [applied, setApplied] = useState(initialFilters)
  const invalidRange = draft.from !== '' && draft.to !== '' && draft.from > draft.to
  const dirty = Object.keys(draft).some((key) => draft[key as keyof UsageFilters] !== applied[key as keyof UsageFilters])
  const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone || '浏览器本地时区'
  const usage = useQuery({ queryKey: [...prefix, 'usage', applied.from, applied.to, applied.connectionId, applied.modelProfileId, applied.purpose], queryFn: ({ signal }) => aiApi.usage({
    from: applied.from ? usageBoundary(applied.from, false) : undefined,
    to: applied.to ? usageBoundary(applied.to, true) : undefined,
    connectionId: applied.connectionId || undefined,
    modelProfileId: applied.modelProfileId || undefined,
    purpose: applied.purpose.trim() || undefined,
  }, signal),
    refetchInterval: (query) => (query.state.data?.pendingCount ?? query.state.data?.runningCount ?? 0) > 0 ? 3000 : false })
  const u = usage.data
  const confirmed = u?.confirmedRequestCount ?? ((u?.successCount ?? 0) + (u?.failureCount ?? 0))
  const costTotals = u?.costTotals ?? []
  const selectedConnection = connections.find((connection) => connection.id === applied.connectionId)
  const availableModels = models.filter((model) => !draft.connectionId || model.providerConnectionId === draft.connectionId)
  const selectRange = (range: UsageRange) => {
    const dates = dateRange(range)
    setDraft((current) => ({ ...current, range, from: dates.from, to: dates.to }))
  }
  const updateDraft = (patch: Partial<UsageFilters>) => setDraft((current) => ({ ...current, ...patch }))
  const applyFilters = () => {
    if (invalidRange) return
    setApplied(draft)
    onFiltersChange(draft)
  }
  const clearFilters = () => {
    const cleared: UsageFilters = { from: '', to: '', range: 'all', connectionId: '', modelProfileId: '', purpose: '' }
    setDraft(cleared)
    setApplied(cleared)
    onFiltersChange(cleared)
  }
  const historyFilters = (overrides: Partial<UsageFilters> & { model?: string } = {}) => ({
    from: applied.from || undefined,
    to: applied.to || undefined,
    connectionId: applied.connectionId || undefined,
    modelProfileId: applied.modelProfileId || undefined,
    purpose: applied.purpose.trim() || undefined,
    ...overrides,
  })
  const canClear = applied.range !== 'all' || draft.range !== 'all' || draft.connectionId !== '' || draft.modelProfileId !== '' || draft.purpose !== ''
  return <div className="space-y-4">
    <Card className="space-y-3 p-5">
      <div><h2 className="text-sm font-semibold text-text-1">统计筛选</h2><p className="mt-1 text-xs text-text-3">按发起时间统计，日期范围包含结束日期。时区：{timeZone}。</p></div>
      <div className="flex flex-wrap items-end gap-3">
        <div className="w-44"><Label htmlFor="ai-usage-range">统计范围</Label><Select id="ai-usage-range" ariaLabel="统计范围" value={draft.range} options={[{ value: 'today', label: '今天' }, { value: 'last7days', label: '近 7 天' }, { value: 'month', label: '本月' }, { value: 'all', label: '全部时间' }, { value: 'custom', label: '自定义日期' }]} onValueChange={(value) => selectRange(value as UsageRange)} /></div>
        {draft.range === 'custom' && <><div className="w-40"><Label htmlFor="ai-usage-from">开始日期</Label><Input id="ai-usage-from" type="date" value={draft.from} onChange={(event) => updateDraft({ from: event.target.value })} /></div>
          <div className="w-40"><Label htmlFor="ai-usage-to">结束日期</Label><Input id="ai-usage-to" type="date" value={draft.to} onChange={(event) => updateDraft({ to: event.target.value })} /></div></>}
        <div className="w-56"><Label htmlFor="ai-usage-connection">服务连接</Label><Select id="ai-usage-connection" ariaLabel="服务连接" value={draft.connectionId} options={[{ value: '', label: '全部连接' }, ...connections.map((connection) => ({ value: connection.id, label: connection.name }))]} onValueChange={(value) => updateDraft({ connectionId: value, modelProfileId: '' })} /></div>
        <div className="w-56"><Label htmlFor="ai-usage-model-profile">模型配置</Label><Select id="ai-usage-model-profile" ariaLabel="模型配置" value={draft.modelProfileId} options={[{ value: '', label: '全部模型配置' }, ...availableModels.map((model) => ({ value: model.id, label: model.name }))]} onValueChange={(value) => updateDraft({ modelProfileId: value })} /></div>
        <div className="w-56"><Label htmlFor="ai-usage-purpose">用途</Label><Input id="ai-usage-purpose" value={draft.purpose} onChange={(event) => updateDraft({ purpose: event.target.value })} placeholder="用途精确匹配" /></div>
        <Button variant="secondary" disabled={invalidRange || !dirty} onClick={applyFilters}>应用筛选</Button>
        <Button variant="ghost" disabled={!canClear} onClick={clearFilters}>清除筛选</Button>
      </div>
      {invalidRange && <p role="alert" className="text-sm text-text-2">结束日期不能早于开始日期。</p>}
      <p className="text-xs text-text-3">当前范围：{applied.from || applied.to ? (applied.from || '最早') + ' 至 ' + (applied.to || '最新') : '全部历史'} · {selectedConnection?.name ?? '全部连接'} · {applied.modelProfileId ? models.find((model) => model.id === applied.modelProfileId)?.name ?? '指定模型配置' : '全部模型配置'} · {applied.purpose.trim() || '全部用途'}</p>
    </Card>
    {usage.isLoading && !u ? <Skeleton className="h-48" /> : usage.isError && !u ? <EmptyState title="统计读取失败" description={errorText(usage.error)} action={<Button onClick={() => void usage.refetch()}>重试</Button>} /> : u && <>
      {usage.isError && <p role="alert" className="text-sm text-text-2">刷新失败，保留了当前筛选条件下上次成功读取的统计。{errorText(usage.error)} <Button size="sm" variant="ghost" onClick={() => void usage.refetch()}>重试</Button></p>}
      <div className="grid grid-cols-2 gap-3 lg:grid-cols-3">
        {[['已提交请求', u.submittedCount], ['确认成功率', confirmed > 0 ? (u.successCount / confirmed * 100).toFixed(1) + '%' : '—'],
          ['输入 Token（已上报）', reportedTokenValue(u.promptTokens, u.submittedCount ?? u.requestCount, u.unknownPromptTokenUsageCount ?? u.unknownTokenUsageCount ?? 0)],
          ['输出 Token（已上报）', reportedTokenValue(u.completionTokens, u.submittedCount ?? u.requestCount, u.unknownCompletionTokenUsageCount ?? u.unknownTokenUsageCount ?? 0)],
          ['总 Token（已上报）', reportedTokenValue(u.totalTokens, u.submittedCount ?? u.requestCount, u.unknownTotalTokenUsageCount ?? u.unknownTokenUsageCount ?? 0)],
          ['普通调用平均服务商耗时', u.averageProviderDurationMs == null ? '—' : Math.round(u.averageProviderDurationMs) + 'ms'],
          ['Batch 平均等待时间', u.averageBatchWaitMs == null ? '—' : Math.round(u.averageBatchWaitMs) + 'ms']]
          .map(([label, value]) => <Card key={String(label)} className="p-4"><p className="text-xs text-text-3">{label}</p><p className="mt-2 text-xl font-semibold text-text-1">{value}</p></Card>)}
      </div>
      <Card className="space-y-2 p-4"><h2 className="text-sm font-semibold text-text-1">调用状态</h2><p className="text-sm text-text-3">已提交 {u.submittedCount ?? 0} · 待处理 {u.pendingCount ?? u.runningCount ?? 0} · 未发起 {u.notSubmittedCount ?? 0} · 提交未确认 {u.submissionUnknownCount ?? 0} · 结果未确认 {u.resultUnknownCount ?? 0} · 已取消 {u.cancelledCount ?? 0} · 确认成功 {u.successCount} · 确认失败 {u.confirmedFailureCount ?? u.failureCount}</p><p className="text-xs text-text-3">Token 仅累计服务商已上报字段，{u.unknownPromptTokenUsageCount ?? u.unknownTokenUsageCount ?? 0} 条输入未上报，{u.unknownCompletionTokenUsageCount ?? u.unknownTokenUsageCount ?? 0} 条输出未上报，{u.unknownTotalTokenUsageCount ?? u.unknownTokenUsageCount ?? 0} 条总量未上报。</p>{costTotals.length > 0 ? <div className="space-y-1 text-sm"><p className="text-xs text-text-3">费用按计价依据与币种分别累计。</p>{costTotals.map((cost) => <p key={cost.basis + '-' + cost.currency} className="flex flex-wrap justify-between gap-2"><span>{usageCostBasisNames[cost.basis] ?? cost.basis} · {cost.currency}</span><span>{cost.amount} · 完整 {cost.completeRequestCount} · 部分 {cost.partialRequestCount}</span></p>)}</div> : <p className="text-xs text-text-3">暂无可确认的费用。</p>}</Card>
      {openHistory && <div className="space-y-4"><div className="flex flex-wrap items-center justify-between gap-2"><h2 className="text-sm font-semibold text-text-1">查看构成记录</h2><Button size="sm" variant="secondary" onClick={() => openHistory(historyFilters())}>查看当前筛选下全部记录</Button></div>
        <UsageGroupList title="按模型配置" groups={u.byModelProfile ?? []} onOpen={(group) => openHistory(historyFilters({ connectionId: group.providerConnectionId ?? undefined, modelProfileId: group.modelProfileId ?? undefined }))} />
        <UsageGroupList title="按服务连接" groups={u.byConnection ?? []} onOpen={(group) => openHistory(historyFilters({ connectionId: group.providerConnectionId ?? undefined }))} />
        <UsageGroupList title="按用途" groups={u.byPurpose ?? []} onOpen={(group) => openHistory(historyFilters({ purpose: group.groupKey }))} />
        <UsageGroupList title="按模型标识" groups={u.byModel ?? []} onOpen={(group) => openHistory(historyFilters({ connectionId: group.providerConnectionId ?? undefined, modelProfileId: group.modelProfileId ?? undefined, model: group.groupKey }))} />
      </div>}
    </>}
  </div>
}
