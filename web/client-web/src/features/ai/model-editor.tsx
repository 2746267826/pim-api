import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Button, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, Input, Label, Select } from '@/components/ui'
import { notifyError } from '@/lib/notify'
import { aiApi, type AiProviderConnection, type AsrPreset, type Capability, type Model, type SaveModel } from './api'
import { asrAudioLimitLabel, asrModelOptionLabel, isMimoPro } from './asr-model-guidance'

export const capabilityNames: Record<Capability, string> = {
  Text: '文本',
  Vision: '视觉',
  Transcription: '语音转写',
  AudioUnderstanding: '音频理解',
}
export const capabilities: Capability[] = ['Text', 'Vision', 'AudioUnderstanding', 'Transcription']

export function ModelEditor({ model, save, close, initialAsr = false, connections, connectionsLoading = false }: {
  model: Model | null
  save: (body: SaveModel) => Promise<unknown>
  close: () => void
  initialAsr?: boolean
  connections?: AiProviderConnection[]
  connectionsLoading?: boolean
}) {
  const [name, setName] = useState(model?.name ?? '')
  const [baseUrl, setBaseUrl] = useState(model?.baseUrl ?? '')
  const [modelId, setModelId] = useState(model?.model ?? '')
  const [key, setKey] = useState('')
  const [enabled, setEnabled] = useState(model?.enabled ?? true)
  const [caps, setCaps] = useState<Capability[]>(model?.capabilities ?? (initialAsr ? ['Transcription'] : ['Text']))
  const [presetId, setPresetId] = useState(model?.asrPresetId ?? '')
  const [batchBaseUrl, setBatchBaseUrl] = useState(model?.asrBatchBaseUrl ?? '')
  const [prompt, setPrompt] = useState(model?.asrPrompt ?? '')
  const [providerConnectionId, setProviderConnectionId] = useState(model?.providerConnectionId ?? '')
  const [timeout, setTimeoutValue] = useState(model?.timeoutSeconds ?? 60)
  const [tokens, setTokens] = useState(model?.maxOutputTokens ?? 1024)
  const [saving, setSaving] = useState(false)
  const asr = caps.includes('Transcription')
  const multimodal = asr && presetId === 'mimo-multimodal'
  const estimatedAsrMinutes = tokens > 0 ? Math.floor(tokens / (2318 / 507.924) / 60) : 0
  const editedPrompt = prompt.trim() || null
  const endpointChanged = Boolean(model && baseUrl.trim().replace(/\/+$/, '') !== model.baseUrl.trim().replace(/\/+$/, ''))
  const batchEndpointChanged = Boolean(model && batchBaseUrl.trim().replace(/\/+$/, '') !== (model.asrBatchBaseUrl ?? '').trim().replace(/\/+$/, ''))
  const presetChanged = Boolean(model && presetId !== (model.asrPresetId ?? ''))
  const keyRequired = !model || endpointChanged || batchEndpointChanged || presetChanged || !model.hasApiKey
  const presets = useQuery({ queryKey: ['ai-asr-presets'], queryFn: ({ signal }) => aiApi.asrPresets(signal), enabled: asr })
  const preset = presets.data?.find((p) => p.id === presetId)
  function choosePreset(value: string) {
    setPresetId(value); const next: AsrPreset | undefined = presets.data?.find((p) => p.id === value)
    if (!next) return
    setCaps(['Transcription']); setBaseUrl(next.defaultBaseUrl); setModelId(next.defaultModel); setKey('')
    if (!name) setName(next.name)
  }

  return <Dialog open onOpenChange={(open) => { if (!open && !saving) close() }}>
    <DialogContent showClose={!saving}>
      <DialogHeader title={model ? (asr ? '编辑 ASR 配置' : '编辑模型') : (asr ? '添加 ASR 配置' : '添加模型')}
        description={asr ? '语音转写接入预设 · 凭据仅保存于服务端' : 'OpenAI 兼容接口 · 凭据仅保存于服务端'} />
      <form className="flex min-h-0 flex-col" onSubmit={(event) => {
        event.preventDefault()
        if (!caps.length) { notifyError('请选择至少一种模型能力'); return }
        if (asr && !preset) { notifyError('请选择可用的ASR接入预设'); return }
        if (batchBaseUrl.trim() && !multimodal) { notifyError('Batch 地址仅用于 MiMo 多模态 ASR 配置'); return }
        if (editedPrompt && editedPrompt.length > 4000) { notifyError('转写提示词不能超过4000个字符'); return }
        if (editedPrompt && !multimodal) { notifyError('仅 MiMo 多模态预设支持自定义转写提示词'); return }
        if (keyRequired && !key.trim()) { notifyError('接收凭据的地址或ASR预设已变化，必须重新输入 API Key；不会沿用旧地址的凭据'); return }
        setSaving(true)
        void save({ name, baseUrl, model: modelId, enabled, capabilities: caps, timeoutSeconds: timeout, maxOutputTokens: tokens,
          apiKey: key || null, expectedRevision: model?.revision ?? null,
          providerConnectionId: providerConnectionId || null,
          ...(asr ? { asrPresetId: presetId } : {}),
          ...(multimodal ? { asrBatchBaseUrl: batchBaseUrl.trim() || null, asrPrompt: editedPrompt } : {}) })
          .then(() => { setKey(''); close() })
          .catch((error: unknown) => notifyError(error instanceof Error ? error.message : '保存失败'))
          .finally(() => setSaving(false))
      }}>
        <DialogBody className="space-y-4">
          <div><Label htmlFor="ai-model-name">配置名称</Label><Input id="ai-model-name" required maxLength={120} value={name} onChange={(e) => setName(e.target.value)} placeholder="例如：常用文字模型" /></div>
          {asr && <div className="space-y-2"><Label htmlFor="ai-asr-preset">ASR接入预设</Label><Select id="ai-asr-preset" ariaLabel="ASR接入预设" value={presetId} disabled={saving || presets.isLoading}
            options={[{ value: '', label: '请选择预设' }, ...(presets.data ?? []).map((p) => ({ value: p.id, label: `${p.name} · v${p.version}` }))]} onValueChange={choosePreset} />
            {presets.isError && <p role="alert" className="text-xs text-text-3">ASR预设加载失败。<Button type="button" size="sm" variant="ghost" onClick={() => void presets.refetch()}>重试</Button></p>}
            <p className="text-xs text-text-3">预设集中定义接入方式、支持模型、格式和语言。切换预设会清空本次凭据输入；ASR使用独立配置。</p>
            {preset && <div className="rounded-ctl bg-surface px-3 py-2 text-xs leading-5 text-text-2">
              <p>支持格式：{preset.formats.join(' / ')} · {asrAudioLimitLabel(preset.maxAudioBytes)}</p>
              <p>上限按服务端解码后的音频大小校验；页面不会把未支持的URL导入方式显示为可用。</p>
            </div>}</div>}
          <div><Label htmlFor="ai-model-endpoint">API 根地址</Label><Input id="ai-model-endpoint" required type="url" maxLength={2048} value={baseUrl} onChange={(e) => setBaseUrl(e.target.value)} placeholder="https://example.com/v1" />
            <p className="mt-1 text-xs text-text-3">远端地址使用 HTTPS；本机回环服务可使用 HTTP。填写实际前缀（如 /v1），不包含密钥或查询参数。</p></div>
          <div><Label htmlFor="ai-model-identifier">模型标识</Label>{asr && preset && preset.models.length > 1 ? <Select id="ai-model-identifier" ariaLabel="模型标识" value={modelId} options={preset.models.map((value) => ({ value, label: asrModelOptionLabel(value) }))} onValueChange={setModelId} />
            : <Input id="ai-model-identifier" required maxLength={128} value={modelId} readOnly={asr} onChange={(e) => setModelId(e.target.value)} placeholder="服务商提供的模型 ID" />}
            {asr && isMimoPro(modelId) && <p role="alert" className="mt-1 text-xs leading-5 text-warn">MiMo Pro 不推荐用于长音频；课堂录音等长材料请优先使用推荐的长音频模型 Flash。</p>}</div>
          {connections && <div><Label htmlFor="ai-model-connection">AI服务连接</Label>
            <Select id="ai-model-connection" ariaLabel="AI服务连接" value={providerConnectionId}
              disabled={saving || connectionsLoading}
              options={[{ value: '', label: model ? '保留当前连接' : '自动创建独立连接' },
                ...connections.map((connection) => ({ value: connection.id, label: `${connection.name} · ${connection.modelCount} 个模型` }))]}
              onValueChange={setProviderConnectionId} />
            <p className="mt-1 text-xs text-text-3">{connectionsLoading ? '正在读取连接配置…' : connections.length ? '同一连接下的文字、视觉、ASR、Batch 和连接测试共享用量提醒。' : '暂无共享连接，留空会为新模型自动创建独立连接；也可先在统计页新建连接。'}</p>
          </div>}
          <div><Label htmlFor="ai-model-key">API Key{model?.hasApiKey ? '（已保存）' : ''}</Label><Input id="ai-model-key" required={keyRequired} type="password" autoComplete="new-password" maxLength={4096} value={key} onChange={(e) => setKey(e.target.value)} />
            <p className="mt-1 text-xs text-text-3">{endpointChanged ? 'API 地址已变化，必须重新输入 API Key；不会沿用旧地址的凭据。' : batchEndpointChanged ? 'Batch 地址已变化，必须重新输入 API Key；不会沿用旧地址的凭据。' : presetChanged ? 'ASR 接入预设已变化，必须重新输入 API Key。' : '保存后不再回显；接收凭据的地址和预设不变时可留空保留。无鉴权的本机回环服务可填写非空占位值。'}</p></div>
          {multimodal && <div className="space-y-2 rounded-ctl border border-border p-3">
            <div><Label htmlFor="ai-asr-prompt">转写提示词</Label>
              <textarea id="ai-asr-prompt" aria-label="转写提示词" maxLength={4000} rows={4}
                className="mt-1 w-full rounded-ctl border border-border bg-bg px-3 py-2 text-sm text-text-1 outline-none focus:border-primary"
                value={prompt} onChange={(event) => setPrompt(event.target.value)}
                placeholder="留空使用默认提示词：请逐字转写这段音频，不要分析、解释或总结。输出格式：起始秒-结束秒 | 说话人: 文本。" />
              <p className="mt-1 text-xs leading-5 text-text-3">留空使用默认模板；语言代码由服务端固定追加（auto / zh / en），无需在提示词中重复。当前修订：{model?.asrPromptRevision ?? '默认模板'}。自定义提示词由同步与 Batch 转写共用。</p>
            </div>
            <div><Label htmlFor="ai-asr-batch-base">MiMo Batch API 根地址（可选）</Label>
              <Input id="ai-asr-batch-base" type="url" maxLength={2048} value={batchBaseUrl}
                onChange={(event) => setBatchBaseUrl(event.target.value)} placeholder="https://batch-api-<region>.xiaomimimo.com/v1" />
              <p className="mt-1 text-xs leading-5 text-text-3">仅用于 MiMo Batch 长任务，地址须为受信任的 batch-api-地区.xiaomimimo.com HTTPS 服务。修改或移除此地址时需重新填写 API Key；留空表示未配置 Batch。</p>
            </div>
          </div>}
          {asr && preset && !multimodal && <p className="text-xs leading-5 text-text-3">该预设保持固定转写协议；自定义提示词与 Batch 地址仅对 MiMo 多模态预设开放。</p>}
          <fieldset><legend className="mb-2 text-sm font-medium text-text-1">声明能力</legend><div className="flex flex-wrap gap-4">
            {capabilities.map((cap) => <label key={cap} className="flex items-center gap-2 text-sm text-text-2"><input type="checkbox" checked={caps.includes(cap)} disabled={Boolean(model?.asrPresetId)} onChange={(e) => {
              if (cap === 'Transcription') { setCaps(e.target.checked ? ['Transcription'] : ['Text']); setPresetId('') }
              else { setPresetId(''); setCaps((old) => e.target.checked ? [...old.filter((c) => c !== 'Transcription'), cap] : old.filter((c) => c !== cap)) }
            }} />{capabilityNames[cap]}</label>)}
          </div><p className="mt-2 text-xs text-text-3">文本、视觉和音频理解由兼容模型声明；语音转写通过专用预设接入并隔离凭据。</p></fieldset>
          <div className="grid grid-cols-2 gap-3"><div><Label htmlFor="ai-model-timeout">超时（秒）</Label><Input id="ai-model-timeout" type="number" required min={1} max={600} value={timeout} onChange={(e) => setTimeoutValue(Number(e.target.value))} />
            {asr && <p className="mt-1 text-xs text-text-3">这是服务商请求预算；实时单条转写由后台任务执行，不再受浏览器网关 60 秒等待限制。</p>}</div>
            <div><Label htmlFor="ai-model-output">输出 token 上限</Label><Input id="ai-model-output" type="number" required min={1} max={131072} value={tokens} onChange={(e) => setTokens(Number(e.target.value))} />
              {asr && <p className="mt-1 text-xs leading-5 text-text-3">实时与 Batch 共用此值。按已记录的长音频样本（约 0.22 token/秒音频）估算，可覆盖约 {estimatedAsrMinutes} 分钟；超过时任务会在发送前提示调整，而不是静默截断。</p>}</div></div>
          <label className="flex items-center gap-2 text-sm text-text-2"><input type="checkbox" checked={enabled} onChange={(e) => setEnabled(e.target.checked)} />启用此模型配置</label>
        </DialogBody>
        <DialogFooter><Button type="button" variant="secondary" disabled={saving} onClick={close}>取消</Button><Button type="submit" variant="primary" loading={saving}>保存模型</Button></DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
}
