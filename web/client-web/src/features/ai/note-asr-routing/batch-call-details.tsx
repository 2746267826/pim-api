import { useId, useMemo, useState } from 'react'
import { z } from 'zod'
import { Button, Label } from '@/components/ui'
import { BatchItemSource, batchSegmentIndex, type BatchSource } from './batch-item-source'

// ResultJson is the persisted System.Text.Json serialization of MimoBatchReconciliation.
const reconciliation = z.object({
  Items: z.array(z.object({
    CustomId: z.string().refine(id => id.trim().length > 0),
    Disposition: z.int(),
    StatusCode: z.int().nullish(),
    Content: z.string().nullish(),
    RawBody: z.string().nullish(),
    ErrorCode: z.string().nullish(),
    ErrorMessage: z.string().nullish(),
    Occurrences: z.int().nonnegative(),
  })),
  MalformedLines: z.int().nonnegative().optional(),
})

const dispositions = ['传输成功，转写待核对', '转写已核验', '转写校验失败', '请求失败', '回复为空',
  '缺少结果行', '标识重复', '批次外的标识', '请求状态异常']

function readReconciliation(json: string) {
  try {
    const result = reconciliation.safeParse(JSON.parse(json))
    if (!result.success) return null
    const ids = new Set(result.data.Items.map(item => item.CustomId))
    return ids.size === result.data.Items.length ? result.data : null
  } catch {
    return null
  }
}

export function BatchCallDetails({ resultJson, showVersionDetails, source }: {
  resultJson?: string | null
  showVersionDetails: boolean
  source?: BatchSource
}) {
  const [open, setOpen] = useState(false)
  const panelId = useId()
  return <div className="mt-3">
    <Button size="sm" variant="secondary" aria-expanded={open} aria-controls={panelId}
      onClick={() => setOpen(value => !value)}>逐项调用详情</Button>
    {open && <div id={panelId} className="mt-3 space-y-3">
      {resultJson == null ? <p className="text-sm text-text-3">尚无逐项对账记录。</p>
        : <BatchItems json={resultJson} showVersionDetails={showVersionDetails} source={source} />}
    </div>}
  </div>
}

function BatchItems({ json, showVersionDetails, source }: { json: string; showVersionDetails: boolean; source?: BatchSource }) {
  const result = useMemo(() => readReconciliation(json), [json])
  const [selected, setSelected] = useState('')
  const selectId = useId()
  if (!result) return <p role="alert">无法核对逐项记录，请刷新后重试。</p>
  const item = result.Items.find(value => value.CustomId === selected)
  const index = batchSegmentIndex(selected)
  return <>
    {Boolean(result.MalformedLines) && <p className="text-sm text-warn">有 {result.MalformedLines} 行结果无法解析。</p>}
    {result.Items.length === 0 ? <p>对账结果中没有可查看的项。</p> : <>
      <Label htmlFor={selectId}>批次项（custom_id）</Label>
      <select id={selectId} className="block w-full rounded-ctl border border-border bg-bg p-2 text-sm"
        value={item?.CustomId ?? ''} onChange={event => setSelected(event.target.value)}>
        <option value="">请选择一项</option>
        {result.Items.map(value => <option key={value.CustomId} value={value.CustomId}>{value.CustomId}</option>)}
      </select>
      {selected && !item && <p role="status">所选项已不在当前对账结果中，请重新选择。</p>}
    </>}
    {item && <section aria-label={`批次项 ${item.CustomId}`} className="space-y-2 text-sm">
      <p>{dispositions[item.Disposition] ?? '未知对账状态'}</p>
      {item.Occurrences > 1 && <p className="text-warn">收到 {item.Occurrences} 条同标识结果，仅保留首条快照。</p>}
      <p className="text-text-3">该项未提供实际请求正文和发送时的音频副本。</p>
      {item.Disposition === 7 || !dispositions[item.Disposition]
        ? <p>这条结果无法对应已提交的请求，回复归属未确认。</p> : <>
          {source && index != null
            ? <BatchItemSource key={selected} source={source} index={index} succeeded={item.Disposition === 1} />
            : <p className="text-text-3">未提供可核对的来源录音。</p>}
          <h4 className="font-medium">{item.Disposition === 6 ? '首条结果快照' : '模型回复'}</h4>
          {item.Content != null ? <pre className="whitespace-pre-wrap break-words">{item.Content}</pre>
            : <p className="text-text-3">没有已保存的文本回复。</p>}
          <details className="text-xs text-text-3">
            <summary className="cursor-pointer">原始数据</summary>
            {showVersionDetails && <p>HTTP 状态 {item.StatusCode ?? '未记录'}</p>}
            {showVersionDetails && item.ErrorCode && <p className="break-words">{item.ErrorCode} · {item.ErrorMessage}</p>}
            {item.RawBody != null ? <pre className="max-h-64 overflow-auto whitespace-pre-wrap break-words">{item.RawBody}</pre>
              : <p>没有已保存的原始回复。</p>}
          </details>
        </>}
    </section>}
  </>
}
