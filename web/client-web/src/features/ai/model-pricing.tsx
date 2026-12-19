import { useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import {
  Button, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTrigger,
  EmptyState, Input, Label, Select, Skeleton,
} from '@/components/ui'
import { notifySuccess } from '@/lib/notify'
import { aiApi, type AiModelPricing, type AiPriceRate, type Model, type SaveAiModelPricing } from './api'

type Billing = 'none' | AiPriceRate['billing']

function draft(rate?: AiPriceRate) {
  return {
    billing: (rate?.billing ?? 'none') as Billing,
    currency: rate?.currency ?? '',
    input: rate?.inputPerMillion?.toString() ?? '',
    output: rate?.outputPerMillion?.toString() ?? '',
    separateCache: rate?.separateCachedInput ?? false,
    cached: rate?.cachedInputPerMillion?.toString() ?? '',
    separateAudio: rate?.separateAudioInput ?? false,
    audio: rate?.audioInputPerMillion?.toString() ?? '',
    minute: rate?.perMinute?.toString() ?? '',
    rounding: rate?.rounding ?? 'seconds',
  }
}

type Draft = ReturnType<typeof draft>

function rateForSave(value: Draft, name: string): AiPriceRate | undefined {
  if (value.billing === 'none') return undefined
  const currency = value.currency.trim().toUpperCase()
  if (!/^[A-Z]{3}$/.test(currency)) throw new Error(`请填写${name}费率的三位币种代码`)
  function price(text: string, label: string) {
    const amount = text.trim()
    if (!amount) return null
    if (!/^(?:\d+(?:\.\d{0,6})?|\.\d{1,6})$/.test(amount) || Number(amount) > 1_000_000_000) {
      throw new Error(`${name}${label}须在 0 到 10 亿之间，最多保留六位小数`)
    }
    return Number(amount)
  }
  if (value.billing === 'duration') {
    return { currency, billing: 'duration', perMinute: price(value.minute, '每分钟单价'), rounding: value.rounding }
  }
  return {
    currency, billing: 'tokens',
    inputPerMillion: price(value.input, '输入单价'),
    outputPerMillion: price(value.output, '输出单价'),
    separateCachedInput: value.separateCache,
    cachedInputPerMillion: value.separateCache ? price(value.cached, '缓存单价') : null,
    separateAudioInput: value.separateAudio,
    audioInputPerMillion: value.separateAudio ? price(value.audio, '音频单价') : null,
  }
}

function RateFields({ name, value, update, asr }: {
  name: string
  value: Draft
  update: (next: Draft) => void
  asr: boolean
}) {
  const options = [{ value: 'none', label: '未配置' }, { value: 'tokens', label: '按 Token 计价' }]
  if (asr || value.billing === 'duration') options.push({ value: 'duration', label: '按计费时长' })
  function unitPrice(field: 'input' | 'output' | 'cached' | 'audio' | 'minute', label: string) {
    return <label className="space-y-1 text-xs text-text-2">{label}
      <Input aria-label={name + label} inputMode="decimal" placeholder="待确认" value={value[field]}
        onChange={(event) => update({ ...value, [field]: event.target.value })} />
    </label>
  }
  return <fieldset className="space-y-3 rounded-ctl border border-border p-3">
    <legend className="px-1 text-sm font-semibold text-text-1">{name}费率</legend>
    <div className="grid gap-3 sm:grid-cols-2">
      <div><Label htmlFor={name + '-billing'}>计价方式</Label>
        <Select id={name + '-billing'} ariaLabel={name + '计价方式'} options={options} value={value.billing}
          onValueChange={(billing) => update({ ...value, billing: billing as Billing })} /></div>
      {value.billing !== 'none' && <label className="space-y-1 text-xs text-text-2">币种
        <Input aria-label={name + '币种'} maxLength={3} placeholder="如 CNY" value={value.currency}
          onChange={(event) => update({ ...value, currency: event.target.value.toUpperCase() })} />
      </label>}
    </div>
    {value.billing === 'tokens' && <>
      <div className="grid gap-3 sm:grid-cols-2">
        {unitPrice('input', '每百万输入 Token')}
        {unitPrice('output', '每百万输出 Token')}
      </div>
      <label className="flex items-center gap-2 text-sm"><input type="checkbox" checked={value.separateCache}
        onChange={(event) => update({ ...value, separateCache: event.target.checked })} />缓存输入单独计价</label>
      {value.separateCache && unitPrice('cached', '每百万缓存输入 Token')}
      {(asr || value.separateAudio) && <label className="flex items-center gap-2 text-sm">
        <input type="checkbox" checked={value.separateAudio}
          onChange={(event) => update({ ...value, separateAudio: event.target.checked })} />音频输入单独计价</label>}
      {value.separateAudio && unitPrice('audio', '每百万音频输入 Token')}
      <p className="text-xs text-text-3">其余输入统一按输入价计算。缓存音频按缓存价计一次，分类用量缺失时仅汇总已知部分。</p>
    </>}
    {value.billing === 'duration' && <div className="grid gap-3 sm:grid-cols-2">
      {unitPrice('minute', '每分钟单价')}
      <div><Label htmlFor={name + '-rounding'}>时长规则</Label>
        <Select id={name + '-rounding'} ariaLabel={name + '时长规则'} value={value.rounding}
          options={[{ value: 'seconds', label: '按计费秒数折算' }, { value: 'minute', label: '每请求向上取整至整分钟' }]}
          onValueChange={(unit) => update({ ...value, rounding: unit === 'minute' ? 'minute' : 'seconds' })} /></div>
    </div>}
  </fieldset>
}

function PricingForm({ model, initial, save, close, saving }: {
  model: Model
  initial: AiModelPricing
  save: (values: SaveAiModelPricing) => Promise<void>
  close: () => void
  saving: boolean
}) {
  // Keep both expected revisions attached to this draft across background refreshes.
  const [revisions] = useState({ expectedModelRevision: model.revision, expectedRevision: initial.revision })
  const [standard, setStandard] = useState(() => draft(initial.standard))
  const [batch, setBatch] = useState(() => draft(initial.batch))
  const [error, setError] = useState('')
  const asr = model.capabilities.includes('Transcription')
  async function submit() {
    setError('')
    try {
      await save({ ...revisions, standard: rateForSave(standard, '普通'), batch: rateForSave(batch, 'Batch') })
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : '费率保存失败，请重试')
    }
  }
  return <form className="flex min-h-0 flex-col" onSubmit={(event) => { event.preventDefault(); void submit() }}>
    <DialogBody>
      <fieldset disabled={saving} className="space-y-4">
        <RateFields name="普通" value={standard} update={setStandard} asr={asr} />
        <RateFields name="Batch" value={batch} update={setBatch} asr={asr} />
        <p className="text-xs leading-5 text-text-3">单价留空表示待确认，填 0 表示免费。已发送的请求和已提交的 Batch 沿用原费率。</p>
        {error && <p role="alert" className="text-sm text-warn">{error}</p>}
      </fieldset>
    </DialogBody>
    <DialogFooter>
      <Button type="button" variant="secondary" disabled={saving} onClick={close}>取消</Button>
      <Button type="submit" variant="primary" loading={saving}>保存费率</Button>
    </DialogFooter>
  </form>
}

export function ModelPricingButton({ userId, model }: { userId: string; model: Model }) {
  const [open, setOpen] = useState(false)
  const [saving, setSaving] = useState(false)
  const client = useQueryClient()
  const queryKey = ['ai', userId, 'pricing', model.id, model.revision]
  const pricing = useQuery({ queryKey, enabled: open, refetchOnWindowFocus: false,
    queryFn: ({ signal }) => aiApi.modelPricing(model.id, signal) })
  return <Dialog open={open} onOpenChange={(next) => { if (!saving) setOpen(next) }}>
    <DialogTrigger asChild><Button size="sm" variant="ghost" aria-label={`设置费率 ${model.name}`}>费率</Button></DialogTrigger>
    <DialogContent showClose={!saving}>
      <DialogHeader title="模型费率" description={model.name} />
      {pricing.isLoading ? <Skeleton className="m-5 h-36" /> : pricing.isError || !pricing.data
        ? <DialogBody><EmptyState title="费率读取失败" action={<Button onClick={() => void pricing.refetch()}>重试</Button>} /></DialogBody>
        : <PricingForm model={model} initial={pricing.data} close={() => setOpen(false)} saving={saving}
            save={async (body) => {
              setSaving(true)
              try {
                const saved = await aiApi.saveModelPricing(model.id, body)
                client.setQueryData(queryKey, saved)
                notifySuccess('模型费率已保存')
                setOpen(false)
              } finally {
                setSaving(false)
              }
            }} />}
    </DialogContent>
  </Dialog>
}
