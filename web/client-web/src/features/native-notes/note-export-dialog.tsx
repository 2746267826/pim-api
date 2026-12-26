import { useEffect, useMemo, useState } from 'react'
import { Download, Share2 } from 'lucide-react'
import { ApiError, apiGet, fetchBoundedDownload } from '@/api/client'
import type { components } from '@/api/generated/native-notes'
import { Button, Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, Label, Select } from '@/components/ui'
import { diagnosticQueue } from '@/features/diagnostics/queue'
import { strFromU8, unzipSync } from 'fflate'

type ExportSection = 'original' | 'summary' | 'overview' | 'transcript'
type ExportFormat = 'pdf' | 'png' | 'markdown'

type ExportSectionOption = Omit<components['schemas']['NoteExportSectionOptionDto'], 'section'> & {
  section: ExportSection
}

type ExportOptions = Omit<components['schemas']['NoteExportOptionsDto'], 'sections'> & {
  sections: ExportSectionOption[]
}

interface PreparedExport {
  blob: Blob
  filename: string
  sections: ExportSection[]
  format: ExportFormat
}

type PreviewContent =
  | { kind: 'pdf' | 'image'; url: string }
  | { kind: 'markdown'; text: string; resources: Array<{ name: string; url: string }> }
  | { kind: 'images'; items: Array<{ name: string; url: string }> }
  | { kind: 'loading' }
  | { kind: 'error'; message: string }

const sectionLabels: Record<ExportSection, string> = {
  original: '原始笔记',
  summary: '总结',
  overview: '概览',
  transcript: '转写',
}

const formatOptions = [
  { value: 'pdf', label: 'PDF' },
  { value: 'png', label: 'PNG 图片' },
  { value: 'markdown', label: 'Markdown' },
] as const

function logExportFailure(event: string, format: ExportFormat | undefined, sectionCount: number) {
  diagnosticQueue.enqueue({
    kind: 'error',
    severity: 'warning',
    message: 'Native note export ' + event + ' failed',
    attributes: {
      source: 'note-export',
      event,
      format: format ?? 'unknown',
      sectionCount: String(sectionCount),
    },
  })
}

function comparePngFiles(left: string, right: string, sections: ExportSection[]) {
  const sectionOrder = (name: string) => sections.findIndex(section =>
    name.includes('-' + section + '-'))
  const pageOrder = (name: string) => Number(name.match(/-(\d+)\.png$/i)?.[1] ?? 0)
  return sectionOrder(left) - sectionOrder(right) || pageOrder(left) - pageOrder(right)
}

function previewImageType(path: string) {
  const extension = path.split('.').pop()?.toLowerCase()
  if (extension === 'png') return 'image/png'
  if (extension === 'jpg' || extension === 'jpeg') return 'image/jpeg'
  if (extension === 'webp') return 'image/webp'
  if (extension === 'gif') return 'image/gif'
  return null
}

export function NoteExportDialog({ noteId, defaultSection }: {
  noteId: string
  defaultSection: ExportSection
}) {
  const [open, setOpen] = useState(false)
  const [options, setOptions] = useState<ExportOptions | null>(null)
  const [selected, setSelected] = useState<ExportSection[]>([defaultSection])
  const [format, setFormat] = useState<ExportFormat>('pdf')
  const [preview, setPreview] = useState<PreparedExport | null>(null)
  const [previewContent, setPreviewContent] = useState<PreviewContent | null>(null)
  const [editing, setEditing] = useState(false)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [failureStatus, setFailureStatus] = useState<number | null>(null)

  const orderedSelected = useMemo(() =>
    (['original', 'summary', 'overview', 'transcript'] as const).filter(section => selected.includes(section)),
  [selected])

  useEffect(() => {
    if (!preview) {
      setPreviewContent(null)
      return
    }
    let active = true
    const urls: string[] = []
    setPreviewContent({ kind: 'loading' })
    void (async () => {
      try {
        if (preview.blob.type === 'application/pdf') {
          const url = URL.createObjectURL(preview.blob)
          urls.push(url)
          if (active) setPreviewContent({ kind: 'pdf', url })
          return
        }
        if (preview.blob.type === 'image/png') {
          const url = URL.createObjectURL(preview.blob)
          urls.push(url)
          if (active) setPreviewContent({ kind: 'image', url })
          return
        }
        if (preview.blob.type.startsWith('text/markdown')) {
          if (active) setPreviewContent({ kind: 'markdown', text: await preview.blob.text(), resources: [] })
          return
        }
        if (preview.blob.type !== 'application/zip') {
          if (active) setPreviewContent({ kind: 'error', message: '文件类型不支持在线预览' })
          return
        }
        const entries = unzipSync(new Uint8Array(await preview.blob.arrayBuffer()))
        const markdownPath = Object.keys(entries).find(path => path.toLowerCase().endsWith('.md'))
        if (markdownPath) {
          const resources = Object.entries(entries)
            .map(([name, bytes]) => ({ name, bytes, type: previewImageType(name) }))
            .filter((item): item is { name: string; bytes: Uint8Array; type: string } => item.type !== null)
            .sort((left, right) => left.name.localeCompare(right.name))
            .map(({ name, bytes, type }) => {
              const safeBytes = bytes.slice().buffer as ArrayBuffer
              const url = URL.createObjectURL(new Blob([safeBytes], { type }))
              urls.push(url)
              return { name, url }
            })
          if (active) setPreviewContent({
            kind: 'markdown',
            text: strFromU8(entries[markdownPath]!),
            resources,
          })
          return
        }
        const imageItems = Object.entries(entries)
          .filter(([path]) => path.toLowerCase().endsWith('.png'))
          .sort(([left], [right]) => comparePngFiles(left, right, preview.sections))
          .map(([name, bytes]) => {
            const safeBytes = bytes.slice().buffer as ArrayBuffer
            const url = URL.createObjectURL(new Blob([safeBytes], { type: 'image/png' }))
            urls.push(url)
            return { name, url }
          })
        if (active) setPreviewContent({ kind: 'images', items: imageItems })
      } catch {
        logExportFailure('preview', preview.format, preview.sections.length)
        if (active) setPreviewContent({ kind: 'error', message: '文件预览准备失败，可继续下载或分享' })
      }
    })()
    return () => {
      active = false
      for (const url of urls) URL.revokeObjectURL(url)
    }
  }, [preview])

  async function loadOptions() {
    setMessage('')
    setFailureStatus(null)
    const hadOptions = options !== null
    const wasEditing = editing
    try {
      const path = '/api/v1/native-notes/' + encodeURIComponent(noteId) + '/exports/options'
      const next = await apiGet<ExportOptions>(path)
      setOptions(next)
      if (preview && !wasEditing) {
        setSelected(preview.sections)
        setFormat(preview.format)
        setEditing(false)
      } else if (!hadOptions) {
        const available = next.sections.filter(item => item.available).map(item => item.section)
        setSelected(available.includes(defaultSection) ? [defaultSection] : available.slice(0, 1))
        setEditing(true)
      }
    } catch (error) {
      logExportFailure('options', undefined, 0)
      setFailureStatus(error instanceof ApiError ? error.status : null)
      setMessage(exportFailureMessage(error, '当前导出内容读取失败'))
    }
  }

  async function generatePreview() {
    if (!selected.length || busy) return
    if (!options?.snapshotId) {
      setMessage('导出快照已失效，请重新读取当前内容')
      return
    }
    if (selected.some(section => options.sections.some(item =>
      item.section === section && !item.available))) {
      setMessage('所选板块当前不可导出，请取消不可用板块后继续')
      return
    }
    setBusy(true)
    setMessage('')
    setFailureStatus(null)
    try {
      const path = '/api/v1/native-notes/' + encodeURIComponent(noteId) + '/exports'
      const request: components['schemas']['NoteExportRequest'] = {
        snapshotId: options.snapshotId,
        sections: orderedSelected,
        format,
      }
      const result = await fetchBoundedDownload(path, undefined, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(request),
        allowedContentTypes: ['application/pdf', 'image/png', 'application/zip', 'text/markdown'],
        maxBytes: 128 * 1024 * 1024,
        refreshOn401: true,
      })
      setPreview({ blob: result.blob, filename: result.filename, sections: orderedSelected, format })
      setEditing(false)
      setMessage('预览已生成；下载和分享会使用这份文件')
    } catch (error) {
      logExportFailure('generation', format, orderedSelected.length)
      setFailureStatus(error instanceof ApiError ? error.status : null)
      setMessage(exportFailureMessage(error, '文件生成失败，请保留当前预览后重试'))
    } finally {
      setBusy(false)
    }
  }

  function downloadPreview() {
    if (!preview) return
    try {
      const url = URL.createObjectURL(preview.blob)
      const anchor = document.createElement('a')
      anchor.href = url
      anchor.download = preview.filename
      anchor.rel = 'noopener'
      anchor.click()
      window.setTimeout(() => URL.revokeObjectURL(url), 30_000)
      setMessage('已发起下载，请在浏览器下载记录中确认文件是否保存')
    } catch {
      logExportFailure('download-initiation', preview.format, preview.sections.length)
      setMessage('浏览器未能发起文件下载；当前预览仍可使用')
    }
  }

  async function sharePreview() {
    if (!preview || busy) return
    setBusy(true)
    setMessage('')
    try {
      if (typeof navigator.share !== 'function') {
        logExportFailure('share-unsupported', preview.format, preview.sections.length)
        setMessage('当前浏览器不支持系统文件分享')
        return
      }
      const files = preview.format === 'png' && preview.blob.type === 'application/zip'
        ? Object.entries(unzipSync(new Uint8Array(await preview.blob.arrayBuffer())))
          .filter(([name]) => name.toLowerCase().endsWith('.png'))
          .sort(([left], [right]) => comparePngFiles(left, right, preview.sections))
          .map(([name, bytes]) => new File([bytes.slice().buffer as ArrayBuffer], name, { type: 'image/png' }))
        : [new File([preview.blob], preview.filename, { type: preview.blob.type })]
      if (files.length === 0) throw new Error('图片包中没有可分享的 PNG 文件')
      if (typeof navigator.canShare === 'function') {
        let supported: boolean
        try {
          supported = navigator.canShare({ files })
        } catch {
          logExportFailure('share-capability-check', preview.format, preview.sections.length)
          setMessage('无法确认当前设备是否支持文件分享，预览仍保留')
          return
        }
        if (!supported) {
          logExportFailure('share-format-unsupported', preview.format, preview.sections.length)
          setMessage('当前设备不支持分享此文件格式')
          return
        }
      }
      await navigator.share({ title: options?.title ?? '笔记导出', files })
      setMessage('已调用系统分享；接收方是否收到由分享应用确认')
    } catch (error) {
      if (error instanceof DOMException && error.name === 'AbortError') setMessage('已取消系统分享，预览仍保留')
      else if (error instanceof DOMException && error.name === 'NotAllowedError') {
        logExportFailure('share-permission', preview.format, preview.sections.length)
        setMessage('系统拒绝了文件分享权限，预览仍保留')
      } else {
        logExportFailure('share', preview.format, preview.sections.length)
        setMessage(error instanceof Error ? '系统分享失败：' + error.message : '系统分享失败，预览仍保留')
      }
    } finally {
      setBusy(false)
    }
  }

  function toggleSection(section: ExportSection) {
    setSelected(current => current.includes(section)
      ? current.filter(item => item !== section)
      : [...current, section])
  }

  return <>
    <Button size="sm" variant="secondary" onClick={() => { setOpen(true); void loadOptions() }}>
      <Download className="size-4" aria-hidden />导出 / 分享
    </Button>
    <Dialog open={open} onOpenChange={setOpen}>
      <DialogContent className="max-w-[760px]">
        <DialogHeader title="导出 / 分享" description="选择要导出的笔记板块和格式。预览、下载与分享使用同一份服务器文件。" />
        <DialogBody className="space-y-4">
          {!options && !message && <p role="status" className="text-sm text-text-3">正在读取当前可导出内容…</p>}
          {options && editing && <div className="space-y-4">
            <fieldset className="space-y-2">
              <legend className="text-sm font-medium text-text-1">导出板块</legend>
              {options.sections.map(item => (
                <label key={item.section} className={'flex items-start gap-3 rounded-ctl border border-border p-3 ' + (item.available ? 'cursor-pointer' : 'opacity-55')}>
                  <input type="checkbox" className="mt-1 size-4 accent-primary" checked={selected.includes(item.section)}
                    aria-label={sectionLabels[item.section]}
                    disabled={busy || (!item.available && !selected.includes(item.section))}
                    onChange={() => toggleSection(item.section)} />
                  <span className="min-w-0 flex-1">
                    <span className="block text-sm font-medium text-text-1">{sectionLabels[item.section]}</span>
                    {!item.available && <span className="mt-1 block text-xs text-text-3">{item.unavailableReason ?? '当前不可导出'}</span>}
                    {item.available && item.partial && <span className="mt-1 block text-xs text-warn">转写尚未完整，已完成 {item.completedItems}/{item.totalItems} 段</span>}
                  </span>
                </label>
              ))}
            </fieldset>
            <div className="max-w-56 space-y-1">
              <Label htmlFor="note-export-format">文件格式</Label>
              <Select id="note-export-format" ariaLabel="文件格式" value={format} options={[...formatOptions]} onValueChange={setFormat} />
            </div>
            <p className="text-xs leading-5 text-text-3">PDF 自动分页；长内容图片按板块分张。多张 PNG 和含图 Markdown 使用 ZIP 文件包。</p>
            {selected.length === 0 && <p role="status" className="text-sm text-warn">至少选择一个可导出板块。</p>}
            {selected.some(section => options.sections.some(item => item.section === section && !item.available)) &&
              <p role="status" className="text-sm text-warn">已保留不可用板块的勾选，请取消该板块后生成。</p>}
          </div>}
          {preview && !editing && <div className="space-y-3">
            <div className="flex flex-wrap items-center justify-between gap-2 rounded-ctl bg-surface px-3 py-2 text-xs text-text-2">
              <span>{preview.filename}</span>
              <span>{preview.sections.map(section => sectionLabels[section]).join('、')} · {preview.format.toUpperCase()}</span>
            </div>
            <PreviewPanel content={previewContent} />
          </div>}
          {preview && editing && <details open className="rounded-ctl border border-border p-3">
            <summary className="cursor-pointer text-sm font-medium text-text-2">上次预览仍保留</summary>
            <div className="mt-3 space-y-3">
              <div className="flex flex-wrap items-center justify-between gap-2 rounded-ctl bg-surface px-3 py-2 text-xs text-text-2">
                <span>{preview.filename}</span>
                <span>{preview.sections.map(section => sectionLabels[section]).join('、')} · {preview.format.toUpperCase()}</span>
              </div>
              <PreviewPanel content={previewContent} />
            </div>
          </details>}
          {message && <p role="status" className="rounded-ctl bg-surface p-3 text-sm text-text-2">{message}</p>}
        </DialogBody>
        <DialogFooter>
          {editing && !options && message && <Button variant="ghost" onClick={() => void loadOptions()}>重试读取</Button>}
          {editing && failureStatus === 409 && <Button variant="ghost" onClick={() => void loadOptions()}>重新读取当前内容</Button>}
          {!editing && preview && <Button variant="ghost" disabled={busy} onClick={() => setEditing(true)}>修改选择</Button>}
          {editing && preview && <Button variant="ghost" disabled={busy} onClick={() => { setEditing(false); setMessage('原预览仍保留') }}>取消修改</Button>}
          {editing && <Button variant="primary" loading={busy}
            disabled={!selected.length || busy || selected.some(section =>
              options?.sections.some(item => item.section === section && !item.available))}
            onClick={() => void generatePreview()}>
            {busy ? '正在生成…' : '生成预览'}
          </Button>}
          {!editing && preview && <>
            <Button variant="secondary" disabled={busy} onClick={downloadPreview}><Download className="size-4" aria-hidden />下载文件</Button>
            <Button variant="primary" loading={busy} disabled={busy} onClick={() => void sharePreview()}><Share2 className="size-4" aria-hidden />系统分享</Button>
          </>}
          {!editing && options && !preview && <Button variant="primary" disabled={!selected.length} onClick={() => setEditing(true)}>继续选择</Button>}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </>
}

function PreviewPanel({ content }: { content: PreviewContent | null }) {
  if (!content || content.kind === 'loading')
    return <div role="status" className="grid min-h-44 place-items-center rounded-ctl border border-border text-sm text-text-3">正在准备预览…</div>
  if (content.kind === 'error')
    return <div role="alert" className="rounded-ctl border border-warn-border bg-warn-soft p-3 text-sm text-text-2">{content.message}</div>
  if (content.kind === 'pdf')
    return <iframe title="PDF 导出预览" src={content.url} className="h-[min(68vh,720px)] w-full rounded-ctl border border-border bg-white" />
  if (content.kind === 'image')
    return <img src={content.url} alt="导出图片预览" className="mx-auto max-h-[68vh] max-w-full rounded-ctl border border-border object-contain" />
  if (content.kind === 'images')
    return <div className="max-h-[68vh] space-y-3 overflow-auto rounded-ctl border border-border p-3">
      {content.items.map(item => <figure key={item.name} className="space-y-1"><img src={item.url} alt={item.name} className="mx-auto max-w-full object-contain" /><figcaption className="text-center text-xs text-text-3">{item.name}</figcaption></figure>)}
    </div>
  return <div className="space-y-3">
    <pre className="max-h-[68vh] overflow-auto whitespace-pre-wrap rounded-ctl border border-border bg-bg p-4 text-sm leading-6 text-text-1">{content.text}</pre>
    {content.resources.length > 0 && <details className="rounded-ctl border border-border p-3">
      <summary className="cursor-pointer text-sm font-medium text-text-2">图片资源（{content.resources.length}）</summary>
      <div className="mt-3 space-y-3">
        {content.resources.map(item => <figure key={item.name} className="space-y-1">
          <img src={item.url} alt={item.name} className="mx-auto max-h-80 max-w-full object-contain" />
          <figcaption className="text-center text-xs text-text-3">{item.name}</figcaption>
        </figure>)}
      </div>
    </details>}
  </div>
}

function exportFailureMessage(error: unknown, fallback: string) {
  if (error instanceof ApiError && error.status === 401)
    return '登录状态已失效，请重新登录后再试'
  if (error instanceof ApiError && error.status === 500)
    return error.message || '文件生成失败，请保留当前预览后重试'
  return error instanceof Error ? error.message : fallback
}
