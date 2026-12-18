import { useId, useMemo, useState } from 'react'
import * as Tabs from '@radix-ui/react-tabs'
import { skipToken, useInfiniteQuery, useQuery } from '@tanstack/react-query'
import { ApiError, type BrowserRequestSession } from '@/api/client'
import { Button, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, InlineAlert } from '@/components/ui'
import type { NativeNoteDetail, UnifiedRecycleBinItem } from '../api'
import {
  bindRecycledNoteReader,
  displayedResult,
  type RecycledArtifact,
  type RecycledNoteReader,
  type TranscriptTask,
} from '../recycled-note'
import { RecycledNoteMaterials, RecycledNoteOriginal } from './recycled-note-materials'

interface DialogProps {
  item: UnifiedRecycleBinItem
  session: BrowserRequestSession | null
  scope: string
  trigger: HTMLButtonElement
  listed: boolean
  onClose: () => void
}

interface NoteView {
  key: readonly unknown[]
  reader: RecycledNoteReader
}

const unavailable = '这条回收记录已变化，可能正在清理、已移出回收站或已删除。请关闭后刷新回收站。'
const readOptions = { gcTime: 0, staleTime: Infinity, retry: false, meta: { silent: true } }
const contentClass = 'mt-4 whitespace-pre-wrap [overflow-wrap:anywhere]'

export function RecycledNoteDialog({ item, session, scope, trigger, listed, onClose }: DialogProps) {
  const [attempt, setAttempt] = useState(0)
  const id = useId()
  const reader = useMemo(() => bindRecycledNoteReader(item, session), [item, session])
  // Reopening even the same row must check its lifecycle before showing content again.
  const view = { key: ['recycled-note', scope, item.id, item.revision, id, attempt], reader }
  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
      <DialogContent className="max-w-[740px]" showClose={false} onCloseAutoFocus={(event) => {
        if (trigger.isConnected) {
          event.preventDefault()
          trigger.focus({ preventScroll: true })
        }
      }}>
        <DialogHeader title={<span className="block truncate">{item.title || '未命名笔记'}</span>} description="回收站 · 只读" />
        <DialogBody className="min-w-0 text-sm leading-6 text-text-2">
          {listed ? <NoteContent key={attempt} view={view} /> : <InlineAlert tone="warn">{unavailable}</InlineAlert>}
        </DialogBody>
        <DialogFooter>
          {listed && <Button className="min-h-11" onClick={() => setAttempt((value) => value + 1)}>重新读取</Button>}
          <Button className="min-h-11" variant="primary" onClick={onClose}>关闭</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

function NoteContent({ view }: { view: NoteView }) {
  const detail = useQuery({
    ...readOptions,
    queryKey: [...view.key, 'detail'],
    queryFn: ({ signal }) => view.reader.detail(signal),
  })
  if (detail.isPending) return <p role="status">正在读取笔记…</p>
  if (detail.isError) {
    const error = detail.error
    if (error instanceof ApiError && [404, 409, 410].includes(error.status)) {
      return <InlineAlert tone="warn">{unavailable}</InlineAlert>
    }
    return <InlineAlert tone="crit">笔记读取失败，请稍后重新读取。</InlineAlert>
  }
  return <NoteTabs view={view} {...detail.data} />
}

function NoteTabs({ view, note, versionId }: { view: NoteView; note: NativeNoteDetail; versionId?: string }) {
  const [tab, setTab] = useState('原稿')
  const [fileIndex, setFileIndex] = useState<number | null>(null)
  const material = useQuery({
    ...readOptions,
    queryKey: [...view.key, 'material', versionId],
    queryFn: versionId ? ({ signal }) => view.reader.material(versionId, signal) : skipToken,
  })
  const saved = material.data
  const results = note.derivedArtifacts.flatMap((artifact) => {
    const version = displayedResult(artifact, note.currentVersionId)
    return version ? [{ artifact, version }] : []
  })
  const tabs = ['原稿', '原始材料', '总结', '概览']
  if (results.length) tabs.push('整理结果')
  tabs.push('转写')

  function materialNotice() {
    if (!versionId) return <InlineAlert tone="warn">暂无完整版本，服务器未返回可读取的原稿。</InlineAlert>
    if (material.isError) {
      return <InlineAlert tone="warn">原稿和材料暂时无法读取，仍可查看已有的处理结果。</InlineAlert>
    }
    if (!saved) return <p role="status">正在读取原稿…</p>
    if (saved.upload.phase === 'Uploading') {
      return <InlineAlert tone="info">上传尚未完成，可查看已保存的原稿和材料进度。</InlineAlert>
    }
    if (!note.currentVersionId) return <InlineAlert tone="info">这份原稿尚未设为当前版本。</InlineAlert>
    return null
  }

  return (
    <Tabs.Root value={tab} onValueChange={(next) => {
      setFileIndex(null)
      setTab(next)
    }}>
      <Tabs.List aria-label="笔记内容" className="mb-3 flex flex-wrap border-b border-divider">
        {tabs.map((name) => (
          <Tabs.Trigger key={name} value={name}
            className="min-h-11 min-w-11 border-b-2 border-transparent px-2.5 text-text-3 hover:text-text-1 focus-visible:outline-primary-ring data-[state=active]:border-primary data-[state=active]:text-primary">
            {name}
          </Tabs.Trigger>
        ))}
      </Tabs.List>
      {materialNotice()}
      <Tabs.Content value="原稿" className={contentClass}>
        {saved && <RecycledNoteOriginal material={saved} onPreview={(index) => {
          setFileIndex(index)
          setTab('原始材料')
        }} />}
      </Tabs.Content>
      <Tabs.Content value="原始材料" className="mt-3">
        {saved && <RecycledNoteMaterials reader={view.reader} material={saved} selected={fileIndex} onSelect={setFileIndex} />}
      </Tabs.Content>
      <Tabs.Content value="总结" className={contentClass}>
        {saved && (saved.parsed.summary.trim() ? saved.parsed.summary : '暂无总结。')}
      </Tabs.Content>
      <Tabs.Content value="概览" className={contentClass}>
        {saved && (saved.parsed.overview.trim() ? saved.parsed.overview : '暂无概览。')}
      </Tabs.Content>
      <Tabs.Content value="整理结果" className="space-y-4">
        {results.map(({ artifact, version }) => (
          <DerivedResult key={artifact.artifactId} artifact={artifact} version={version}
            view={view} currentVersionId={note.currentVersionId} />
        ))}
      </Tabs.Content>
      <Tabs.Content value="转写">
        {note.processing?.asr?.state === 'NotApplicable' ? '这篇笔记没有录音。'
          : note.currentVersionId ? <Transcript view={view} versionId={note.currentVersionId} />
            : '暂无已完成的转写。'}
      </Tabs.Content>
    </Tabs.Root>
  )
}

function DerivedResult({ view, artifact, version, currentVersionId }: {
  view: NoteView
  artifact: RecycledArtifact
  version: RecycledArtifact['versions'][number]
  currentVersionId?: string | null
}) {
  const result = useQuery({
    ...readOptions,
    queryKey: [...view.key, 'result', artifact.artifactId, version.versionId],
    queryFn: ({ signal }) => view.reader.result(artifact, version, signal),
  })
  const title = artifact.kind === 'CompleteRecord' ? '完整记录' : '独立分析'
  return (
    <section>
      <h3 className="font-medium text-text-1">
        {title}{!version.isHead && ' · 尚未采用'}{currentVersionId && version.sourceVersionId !== currentVersionId && ' · 来自较早的原稿'}
      </h3>
      {result.isError ? <InlineAlert tone="warn">{title}暂时无法读取。</InlineAlert>
        : result.isPending ? <p role="status">正在读取整理结果…</p>
          : <p className="whitespace-pre-wrap [overflow-wrap:anywhere]">{result.data || '内容为空。'}</p>}
    </section>
  )
}

function Transcript({ view, versionId }: { view: NoteView; versionId: string }) {
  const task = useQuery({
    ...readOptions,
    queryKey: [...view.key, 'transcript', versionId],
    queryFn: ({ signal }) => view.reader.transcriptTask(versionId, signal),
  })
  if (task.isPending) return <p role="status">正在读取转写…</p>
  if (task.isError) return <InlineAlert tone="warn">转写任务暂时无法读取。</InlineAlert>
  if (!task.data) return <p>暂无已完成的转写。</p>
  return <TranscriptSegments view={view} task={task.data} />
}

function TranscriptSegments({ view, task }: { view: NoteView; task: TranscriptTask }) {
  const pages = useInfiniteQuery({
    ...readOptions,
    queryKey: [...view.key, 'segments', task.taskId, task.attemptId],
    initialPageParam: 0,
    queryFn: ({ signal, pageParam }) => view.reader.transcriptPage(task, pageParam, signal),
    getNextPageParam: (page) => page.next,
  })
  const segments = pages.data?.pages.flatMap((page) => page.segments) ?? []
  return (
    <div className="space-y-3">
      {segments.map((segment) => (
        <p key={segment.index} className="whitespace-pre-wrap [overflow-wrap:anywhere]">{segment.transcript}</p>
      ))}
      {pages.isPending && <p role="status">正在读取转写片段…</p>}
      {pages.isError && <InlineAlert tone="warn">转写片段读取失败。</InlineAlert>}
      {pages.isSuccess && !segments.length && !pages.hasNextPage && <p>暂无已完成的转写。</p>}
      {pages.hasNextPage && (
        <Button className="min-h-11" loading={pages.isFetchingNextPage} onClick={() => void pages.fetchNextPage()}>
          {pages.isFetchNextPageError ? '重试读取后续转写' : '读取更多转写'}
        </Button>
      )}
    </div>
  )
}
