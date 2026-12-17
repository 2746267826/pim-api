import { useEffect, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { ApiError, fetchBoundedDownload } from '@/api/client'
import { Button } from '@/components/ui'
import { sha256Hex } from '@/features/native-notes/material-model'
import { aiApi } from '../api'
import { canonicalServerBinding } from '../note-derived/draft-storage'

export interface BatchSource {
  taskId: string
  attemptId: string
  batchId: string
  viewer: string
}

/** The service generates the exact custom_id seg-{index} from the frozen task plan. */
export function batchSegmentIndex(customId: string) {
  const index = Number(customId.slice(4))
  return Number.isSafeInteger(index) && index >= 0 && index <= 2_147_483_647 && customId === `seg-${index}`
    ? index : null
}

export function BatchItemSource({ source, index, succeeded }: {
  source: BatchSource; index: number; succeeded: boolean
}) {
  const binding = canonicalServerBinding()
  const { taskId, attemptId, batchId, viewer } = source
  const plan = useQuery({
    queryKey: ['ai', viewer, binding, 'batch-source', taskId, attemptId, batchId, index, succeeded],
    queryFn: async ({ signal }) => {
      const [task, page] = await Promise.all([
        aiApi.noteAsrTask(taskId, signal), aiApi.noteAsrSegments(taskId, index, signal),
      ])
      const part = page.items.find(p => p.index === index)
      if (task.taskId !== taskId || task.attemptId !== attemptId || task.executionMode !== 'batch' ||
          !task.versionId || page.offset !== index || !part || !part.sourcePath ||
          !Number.isSafeInteger(part.sourceFileIndex) || part.sourceFileIndex < 0 ||
          !Number.isSafeInteger(part.sourceOffsetSamples) || part.sourceOffsetSamples < 0 ||
          !Number.isSafeInteger(part.samples) || part.samples <= 0 ||
          !/^[a-f\d]{64}$/i.test(part.sourceSha256)) return null
      if (succeeded && (!part.evidenceId || part.receiptKind !== 'batch' || part.providerHandle !== batchId)) return null
      return { versionId: task.versionId, part }
    },
  })
  if (plan.isPending) return <p role="status">正在核对本项的来源录音…</p>
  if (plan.isError) return <p role="alert">来源录音记录读取失败。<Button size="sm" variant="ghost" onClick={() => void plan.refetch()}>重新核对来源</Button></p>
  if (!plan.data) return <p>无法将来源录音与本次批次和尝试核对。</p>
  const { part, versionId } = plan.data
  const filename = part.sourcePath.split('/').at(-1) ?? ''
  return <div className="space-y-1 text-xs text-text-3">
    <h4 className="text-sm font-medium text-text-1">{succeeded ? '批次回执对应的来源录音' : '固定分片计划的来源录音'}</h4>
    <p className="break-all">{filename} · 第 {part.recordingSegment} 段 · 第 {part.chunkIndex} 块</p>
    {filename.endsWith('.opus') && <p>来源格式为 Ogg Opus，固定分片计划按采样范围生成 WAV。</p>}
    <p>来源采样起点 {part.sourceOffsetSamples} · 采样数 {part.samples}</p>
    <p className="break-all font-mono">来源 SHA256 {part.sourceSha256}</p>
    <SourceAudio key={JSON.stringify([viewer, binding, versionId, part.sourceFileIndex, part.sourceSha256])}
      binding={binding} versionId={versionId} index={part.sourceFileIndex} filename={filename} sha256={part.sourceSha256} />
  </div>
}

function SourceAudio({ binding, versionId, index, filename, sha256 }: {
  binding: string; versionId: string; index: number; filename: string; sha256: string
}) {
  const [attempt, setAttempt] = useState(0)
  const [url, setUrl] = useState('')
  const [error, setError] = useState('')
  const contentType = filename.endsWith('.wav') ? 'audio/wav' : filename.endsWith('.opus') ? 'audio/ogg' : null
  useEffect(() => {
    if (!attempt || !contentType) return
    const controller = new AbortController()
    let objectUrl = ''
    async function read(expectedContentType: string) {
      if (!globalThis.crypto?.subtle) throw new Error('当前浏览器无法校验来源指纹。')
      const { blob } = await fetchBoundedDownload(
        `/api/v1/native-notes/versions/${encodeURIComponent(versionId)}/files/${index}`, controller.signal, {
          refreshOn401: true, expectedFilename: filename, expectedContentType,
          assertActive: () => { if (binding !== canonicalServerBinding()) throw new Error('服务器已切换，请重新打开详情。') },
        })
      if (await sha256Hex(new Uint8Array(await blob.arrayBuffer())) !== sha256.toLowerCase()) {
        throw new Error('来源录音指纹不一致。')
      }
      if (controller.signal.aborted) return
      objectUrl = URL.createObjectURL(blob)
      setUrl(objectUrl)
    }
    void read(contentType).catch((failure: unknown) => {
      if (controller.signal.aborted) return
      if (failure instanceof ApiError && failure.status === 404) setError('来源录音已移除或当前不可读。')
      else if (failure instanceof ApiError && [401, 403].includes(failure.status)) setError('当前账号无法读取来源录音。')
      else if (failure instanceof TypeError) setError('无法连接服务器读取来源录音，请检查网络。')
      else setError(failure instanceof Error ? failure.message : '来源录音读取失败。')
    })
    return () => {
      controller.abort()
      if (objectUrl) URL.revokeObjectURL(objectUrl)
    }
  }, [attempt, binding, contentType, filename, index, sha256, versionId])
  if (!contentType) return <p>来源音频格式无法试听。</p>
  if (url && !error) return <audio aria-label="来源录音（整块）" controls preload="metadata" className="w-full"
    src={url} onError={() => setError('来源录音解码失败。')} />
  return <>
    {error && <p role="alert">{error}</p>}
    <Button size="sm" variant="secondary" disabled={Boolean(attempt && !error)}
      onClick={() => { setError(''); setUrl(''); setAttempt(value => value + 1) }}>
      {error ? '重试来源录音' : attempt ? '正在校验来源录音…' : '试听来源录音（整块）'}
    </Button>
  </>
}
