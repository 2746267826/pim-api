import { useEffect, useRef, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiGet, apiPut } from '@/api/client'
import { Button, Dialog, DialogBody, DialogClose, DialogContent, DialogFooter, DialogHeader, InlineAlert, Input, Label } from '@/components/ui'
import { notifySuccess } from '@/lib/notify'

const GIB = 1024n * 1024n * 1024n
const SCALE = 1_000_000_000_000n

interface StorageUsage {
  usedBytes: number
  quotaBytes: number | null
  remainingBytes: number | null
  reservedBytes: number
  allocatableBytes: number | null
  objectCount: number
  objectQuota: number
  revision: number
  refreshedAt: string
  breakdown: {
    fileBytes: number
    noteBytes: number
    recycledBytes: number
    shareBytes: number
    sharedBytes: number
    transferBytes: number
    legacyNoteBytes: number
    otherBytes: number
  }
  verificationIssue: string | null
}

interface AccountStorageAdmin {
  userId: string
  accountName: string
  usage: StorageUsage
}

interface StorageQuotaChange {
  operationId: string
  expectedRevision: number
  expectedQuotaBytes: number | null
  expectedUsedBytes: number
  expectedReservedBytes: number
  expectedObjectCount: number
  expectedObjectQuota: number
  quotaBytes: number | null
  unlimited: boolean
  confirmPause: boolean
}

interface StorageQuotaOperation {
  usage: StorageUsage
  operationApplied: boolean
}

export interface StorageQuotaTarget {
  id: string
  username: string
  displayName: string | null
}

interface StorageQuotaDialogProps {
  target: StorageQuotaTarget
  administratorId: string
  server: string
  onOpenChange: (open: boolean) => void
  onSaved: () => void
}

export function StorageQuotaDialog({ target, administratorId, server, onOpenChange, onSaved }: StorageQuotaDialogProps) {
  const queryClient = useQueryClient()
  const queryKey = ['admin', 'storage-quota', server, administratorId, target.id] as const
  const storageScope = [server, administratorId, target.id].map((part) => encodeURIComponent(part)).join('.')
  const receiptKey = 'pim.admin.storageQuotaReceipt.v1.' + storageScope
  const draftKey = 'pim.admin.storageQuotaDraft.v1.' + storageScope
  const query = useQuery({
    queryKey,
    queryFn: () => apiGet<AccountStorageAdmin>('/api/v1/admin/users/' + encodeURIComponent(target.id) + '/storage'),
    refetchOnMount: 'always',
    retry: false,
  })
  const [quotaGiB, setQuotaGiB] = useState('')
  const [unlimited, setUnlimited] = useState(false)
  const [initialized, setInitialized] = useState(false)
  const [confirmPause, setConfirmPause] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [savedDraft] = useState(() => readDraft(draftKey))
  const [pendingOperationId, setPendingOperationId] = useState(() => readReceipt(receiptKey))
  const [saving, setSaving] = useState(false)
  const inFlight = useRef(false)

  useEffect(() => {
    if (!query.data || initialized) return
    setUnlimited(savedDraft?.unlimited ?? query.data.usage.quotaBytes == null)
    setQuotaGiB(savedDraft?.quotaGiB ?? (query.data.usage.quotaBytes == null ? '' : bytesToGiB(query.data.usage.quotaBytes)))
    setInitialized(true)
  }, [initialized, query.data, savedDraft])

  useEffect(() => {
    if (!initialized) return
    try { sessionStorage.setItem(draftKey, JSON.stringify({ quotaGiB, unlimited })) } catch { /* browser storage is optional */ }
  }, [draftKey, initialized, quotaGiB, unlimited])

  const usage = query.data?.usage
  const parsedQuota = unlimited ? { bytes: null, error: null } : parseGiB(quotaGiB)
  const targetBytes = parsedQuota.bytes
  const pauseRequired = targetBytes != null && usage != null && targetBytes < usage.usedBytes + usage.reservedBytes
  const unchanged = usage != null && initialized && (
    unlimited ? usage.quotaBytes == null : parsedQuota.error == null && parsedQuota.bytes === usage.quotaBytes
  )
  const targetLabel = target.displayName?.trim() || target.username

  function rememberReceipt(operationId: string | null) {
    setPendingOperationId(operationId)
    try {
      if (operationId == null) sessionStorage.removeItem(receiptKey)
      else sessionStorage.setItem(receiptKey, operationId)
    } catch { /* browser storage is optional */ }
  }

  async function reconcile(operationId: string, submissionError?: unknown) {
    try {
      const result = await apiGet<StorageQuotaOperation>(
        '/api/v1/admin/users/' + encodeURIComponent(target.id) + '/storage/operations/' + encodeURIComponent(operationId),
      )
      queryClient.setQueryData<AccountStorageAdmin>(queryKey, (previous) => ({
        userId: target.id,
        accountName: previous?.accountName ?? targetLabel,
        usage: result.usage,
      }))
      if (result.operationApplied) {
        rememberReceipt(null)
        try { sessionStorage.removeItem(draftKey) } catch { /* browser storage is optional */ }
        setError(null)
        notifySuccess('存储额度已保存，已读取当前生效值')
        onSaved()
        onOpenChange(false)
        return true
      }
      rememberReceipt(null)
      setConfirmPause(false)
      const reason = submissionError instanceof ApiError ? submissionError.message : null
      setError((reason ? reason + '。' : '') + '本次额度变更未生效。用量和预留已更新，请核对后重新确认。')
      return false
    } catch {
      rememberReceipt(operationId)
      setError('保存回执仍待核对。请检查网络与管理员权限后重试核对，不要重复提交。')
      return false
    }
  }

  async function submit() {
    if (inFlight.current || !usage || usage.verificationIssue || parsedQuota.error || unchanged) return
    if (pauseRequired && !confirmPause) return

    const operationId = crypto.randomUUID()
    const change: StorageQuotaChange = {
      operationId,
      expectedRevision: usage.revision,
      expectedQuotaBytes: usage.quotaBytes,
      expectedUsedBytes: usage.usedBytes,
      expectedReservedBytes: usage.reservedBytes,
      expectedObjectCount: usage.objectCount,
      expectedObjectQuota: usage.objectQuota,
      quotaBytes: targetBytes,
      unlimited,
      confirmPause: pauseRequired && confirmPause,
    }

    inFlight.current = true
    setSaving(true)
    setError(null)
    rememberReceipt(operationId)
    try {
      const result = await apiPut<StorageQuotaOperation>(
        '/api/v1/admin/users/' + encodeURIComponent(target.id) + '/storage', change,
      )
      queryClient.setQueryData<AccountStorageAdmin>(queryKey, {
        userId: target.id,
        accountName: query.data?.accountName ?? targetLabel,
        usage: result.usage,
      })
      if (result.operationApplied) {
        rememberReceipt(null)
        try { sessionStorage.removeItem(draftKey) } catch { /* browser storage is optional */ }
        notifySuccess('存储额度已保存')
        onSaved()
        onOpenChange(false)
      } else {
        await reconcile(operationId)
      }
    } catch (submitError) {
      const message = submitError instanceof ApiError
        ? submitError.message || '存储额度保存失败，正在核对操作回执'
        : '保存结果暂时未知，正在核对操作回执'
      setError(message)
      await reconcile(operationId, submitError)
    } finally {
      inFlight.current = false
      setSaving(false)
    }
  }

  function close(nextOpen: boolean) {
    if (!saving && nextOpen === false) onOpenChange(false)
  }

  return (
    <Dialog open onOpenChange={close}>
      <DialogContent className="max-w-[560px]">
        <DialogHeader title="存储额度" description={'为「' + targetLabel + '」设置 PIM 服务器账号额度。云盘容量仍由各来源分别返回。'} />
        <DialogBody className="space-y-4">
          {error && <InlineAlert tone="crit">{error}</InlineAlert>}
          {query.isPending ? (
            <p role="status" className="text-sm text-text-3">正在读取用量和有效预留…</p>
          ) : query.isError || !usage ? (
            <div className="space-y-2">
              <p role="alert" className="text-sm text-crit">{query.error instanceof ApiError ? query.error.message : '无法读取存储用量，请检查管理员权限和服务器状态。'}</p>
              <Button variant="secondary" size="sm" loading={query.isFetching} onClick={() => void query.refetch()}>重试</Button>
            </div>
          ) : (
            <>
              {usage.verificationIssue && (
                <InlineAlert tone="warn">
                  {usage.verificationIssue}。旧材料未核完，当前值不能用于额度确认。
                  <Button variant="ghost" size="sm" loading={query.isFetching} onClick={() => void query.refetch()}>继续核对</Button>
                </InlineAlert>
              )}
              <section aria-label="当前用量与额度预览" className="grid grid-cols-2 gap-3 rounded-ctl border border-border bg-surface p-3 text-sm">
                <QuotaMetric label="已核实用量" value={formatBytes(usage.usedBytes)} />
                <QuotaMetric label="当前账号额度" value={usage.quotaBytes == null ? '不限制' : formatBytes(usage.quotaBytes)} />
                <QuotaMetric label="有效预留" value={formatBytes(usage.reservedBytes)} />
                <QuotaMetric label="当前可分配" value={usage.verificationIssue ? '待核对' : usage.quotaBytes == null ? '不限制' : usage.allocatableBytes == null ? '待核对' : formatBytes(usage.allocatableBytes)} />
                <QuotaMetric label="对象数量" value={usage.objectCount.toLocaleString('zh-CN') + ' / ' + usage.objectQuota.toLocaleString('zh-CN')} />
                <QuotaMetric label="核对时间" value={usage.refreshedAt ? new Date(usage.refreshedAt).toLocaleString('zh-CN') : '未知'} />
              </section>
              <div className="space-y-3">
                <label className="flex items-center gap-2 text-sm text-text-1">
                  <input type="checkbox" checked={unlimited} disabled={pendingOperationId != null} onChange={(event) => { setUnlimited(event.target.checked); setConfirmPause(false) }} />
                  不限制账号总字节额度
                </label>
                <div>
                  <Label htmlFor="storage-quota-gib">账号额度（GiB）</Label>
                  <Input id="storage-quota-gib" inputMode="decimal" value={quotaGiB} disabled={unlimited || pendingOperationId != null}
                    aria-describedby="storage-quota-help" onChange={(event) => { setQuotaGiB(event.target.value); setConfirmPause(false) }} />
                  <p id="storage-quota-help" className="mt-1 text-xs text-text-4">按 1 GiB = 1,073,741,824 字节换算。对象数量、单次文件和材料边界仍然生效。</p>
                  {parsedQuota.error && !unlimited && <p role="alert" className="mt-1 text-xs text-crit">{parsedQuota.error}</p>}
                </div>
                <p className="rounded-ctl bg-surface-2 px-3 py-2 text-xs text-text-2">
                  保存目标：{unlimited ? '不限制账号总字节额度' : targetBytes == null ? '请输入有效 GiB 数值' : formatBytes(targetBytes)}
                  {' · '}当前已用 {formatBytes(usage.usedBytes)}，有效预留 {formatBytes(usage.reservedBytes)}
                </p>
                {pauseRequired && (
                  <label className="flex items-start gap-2 rounded-ctl border border-warn-border bg-warn-soft p-3 text-xs text-warn">
                    <input type="checkbox" checked={confirmPause} onChange={(event) => setConfirmPause(event.target.checked)} />
                    <span>目标额度低于已用内容与有效预留合计。确认后暂停新增空间分配，现有文件、笔记、回收内容及有效任务预留继续保留和可读。</span>
                  </label>
                )}
              </div>
            </>
          )}
          {pendingOperationId && !saving && (
            <Button variant="secondary" size="sm" onClick={() => void reconcile(pendingOperationId)}>核对保存结果</Button>
          )}
        </DialogBody>
        <DialogFooter>
          <DialogClose asChild><Button variant="secondary" disabled={saving}>关闭</Button></DialogClose>
          <Button variant="primary" loading={saving} disabled={query.isPending || query.isError || !usage || Boolean(usage.verificationIssue) || parsedQuota.error != null || unchanged || (pauseRequired && !confirmPause) || pendingOperationId != null} onClick={submit}>保存额度</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

function QuotaMetric({ label, value }: { label: string; value: string }) {
  return <div><div className="text-xs text-text-4">{label}</div><div className="mt-0.5 font-medium text-text-1">{value}</div></div>
}

function readReceipt(key: string): string | null {
  try { return sessionStorage.getItem(key) } catch { return null }
}

function readDraft(key: string): { quotaGiB: string; unlimited: boolean } | null {
  try {
    const value = sessionStorage.getItem(key)
    if (!value) return null
    const draft = JSON.parse(value) as { quotaGiB?: unknown; unlimited?: unknown }
    if (typeof draft.quotaGiB !== 'string' || typeof draft.unlimited !== 'boolean') return null
    return { quotaGiB: draft.quotaGiB, unlimited: draft.unlimited }
  } catch { return null }
}

function parseGiB(input: string): { bytes: number | null; error: string | null } {
  const value = input.trim()
  const match = /^(?:0|[1-9]\d*)(?:\.(\d{1,12}))?$/.exec(value)
  if (!match) return { bytes: null, error: '请输入大于 0 的 GiB 数值，最多 12 位小数。' }
  const [wholeText, fractionText = ''] = value.split('.')
  const fraction = BigInt(fractionText.padEnd(12, '0') || '0')
  const scaled = BigInt(wholeText) * SCALE + fraction
  const bytes = (scaled * GIB + SCALE / 2n) / SCALE
  if (bytes <= 0n) return { bytes: null, error: '额度必须大于 0 字节。' }
  if (bytes > BigInt(Number.MAX_SAFE_INTEGER)) return { bytes: null, error: '额度数值超出当前界面可精确保存的范围。' }
  return { bytes: Number(bytes), error: null }
}

function bytesToGiB(bytes: number): string {
  const scaled = (BigInt(bytes) * SCALE + GIB / 2n) / GIB
  const whole = scaled / SCALE
  const remainder = scaled % SCALE
  if (remainder === 0n) return whole.toString()
  return whole.toString() + '.' + remainder.toString().padStart(9, '0').replace(/0+$/, '')
}

function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0) return '未知'
  if (bytes < 1024) return String(bytes) + ' B'
  const units = ['KiB', 'MiB', 'GiB', 'TiB', 'PiB']
  let scaled = bytes
  let unit = -1
  do { scaled /= 1024; unit += 1 } while (scaled >= 1024 && unit < units.length - 1)
  return scaled.toFixed(2) + ' ' + units[unit]
}
