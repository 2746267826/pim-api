import { useEffect, useState } from 'react'
import { Button, InlineAlert } from '@/components/ui'
import { formatBytes } from '@/features/files/upload-chunk-plan'
import type { RecycledMaterial, RecycledNoteReader } from '../recycled-note'

export function RecycledNoteOriginal({ material, onPreview }: {
  material: RecycledMaterial
  onPreview: (index: number) => void
}) {
  const { parsed, upload } = material
  const blocks = parsed.blocks.filter((block) => block.kind !== 'photo' || block.placement === 'inline')
  return (
    <div className="space-y-3">
      {parsed.tags.length > 0 && <p className="text-xs text-text-3">标签 · {parsed.tags.join('、')}</p>}
      {blocks.map((block, index) => {
        if (block.kind === 'markdown') return <p key={block.id}>{block.text}</p>
        if (block.kind === 'audio') {
          return <p key={block.id}>录音材料 · 第 {index + 1} 块</p>
        }
        const name = block.kind === 'photo' ? '照片' : '手写卡片'
        return (
          <Button className="min-h-11" key={block.id} disabled={upload.phase === 'Uploading'}
            onClick={() => onPreview(block.fileIndex)}>
            {name} · 第 {index + 1} 块
          </Button>
        )
      })}
      {!blocks.some((block) => block.kind !== 'markdown' || block.text.trim()) && <p>原稿暂无正文。</p>}
    </div>
  )
}

const mediaLabels: Record<string, string> = { Photo: '照片', InkPreview: '手写卡片', AudioChunk: '录音片段' }

export function RecycledNoteMaterials({ reader, material, selected, onSelect }: {
  reader: RecycledNoteReader
  material: RecycledMaterial
  selected: number | null
  onSelect: (index: number | null) => void
}) {
  const { upload } = material
  const files = upload.files.filter((file) => mediaLabels[file.kind])
  const uploading = upload.phase === 'Uploading'
  const uploadedParts = upload.files.reduce((sum, file) => sum + file.uploadedParts.length, 0)
  const totalParts = upload.files.reduce((sum, file) => sum + file.partCount, 0)
  return (
    <div className="space-y-2">
      {uploading && <p>已上传 {uploadedParts} / {totalParts} 个分块</p>}
      {!files.length && <p>暂无照片、手写或录音材料。</p>}
      {files.map((file, index) => {
        const label = mediaLabels[file.kind] + ' ' + (index + 1)
        const expanded = selected === file.index && !uploading
        return (
          <div key={file.index}>
            <Button className="min-h-11 w-full justify-between" disabled={uploading} aria-expanded={expanded} autoFocus={expanded}
              onClick={() => onSelect(expanded ? null : file.index)}>
              <span>{label}</span>
              <span className="text-xs text-text-3">{formatBytes(file.sizeBytes)}</span>
            </Button>
            {expanded && <MediaPreview reader={reader} material={material} index={file.index} label={label} />}
          </div>
        )
      })}
    </div>
  )
}

function MediaPreview({ reader, material, index, label }: {
  reader: RecycledNoteReader
  material: RecycledMaterial
  index: number
  label: string
}) {
  const [src, setSrc] = useState('')
  const [failed, setFailed] = useState(false)
  useEffect(() => {
    const controller = new AbortController()
    let url: string | undefined
    void reader.media(material, index, controller.signal).then((blob) => {
      if (controller.signal.aborted) return
      url = URL.createObjectURL(blob)
      setSrc(url)
    }).catch(() => {
      if (!controller.signal.aborted) setFailed(true)
    })
    return () => {
      controller.abort()
      if (url) URL.revokeObjectURL(url)
    }
  }, [reader, material, index])

  if (failed) return <InlineAlert tone="warn">这份材料暂时无法预览，请收起后重试。</InlineAlert>
  if (!src) return <p role="status">正在读取材料…</p>
  return material.upload.files[index].kind === 'AudioChunk'
    ? <audio className="mt-2 w-full" src={src} controls aria-label={label} onError={() => setFailed(true)} />
    : <img className="mx-auto mt-2 max-w-full" src={src} alt={label} onError={() => setFailed(true)} />
}
