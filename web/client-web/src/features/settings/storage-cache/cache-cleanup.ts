import type { QueryClient } from '@tanstack/react-query'
import {
  listStoredAiDrafts,
  canonicalServerBinding,
  type StoredAiDraftSummary,
} from '@/features/ai/note-derived/draft-storage'
import { uploadEngine } from '@/features/files/upload-engine'
import {
  recordLocalCleanupError,
  type LocalCleanupErrorContext,
  type LocalCleanupErrorType,
} from '@/features/diagnostics/local-errors'
import {
  captureClientDiagnosticScope,
  recordClientDiagnosticFailure,
} from '@/lib/client-diagnostics'
import {
  clearObjectUrlCache,
  objectUrlCacheCounts,
} from '@/lib/object-url-cache'
import {
  listUnsavedDrafts,
  type UnsavedDraftDescriptor,
} from '@/lib/unsaved-drafts'

export interface TemporaryCacheSnapshot {
  readonly serverBinding: string
  readonly queryEntries: number
  readonly inUseQueryEntries: number
  readonly thumbnailEntries: number
  readonly playerEntries: number
  readonly transferHistoryEntries: number
  readonly unsavedDrafts: readonly UnsavedDraftDescriptor[]
  readonly aiDrafts: readonly StoredAiDraftSummary[]
}

export interface TemporaryCacheClearResult {
  readonly serverBinding: string
  readonly queryEntries: number
  readonly thumbnailEntries: number
  readonly playerEntries: number
  readonly transferHistoryEntries: number
  readonly preservedUnsavedDrafts: number
  readonly preservedAiDrafts: number
  readonly clearedAt: string
}

const cacheClearFailureTypes = {
  QuotaExceededError: {
    errorType: 'QuotaExceededError',
    code: 'quota-exceeded',
    message: '浏览器存储空间不足，清理操作失败（QuotaExceededError）',
  },
  SecurityError: {
    errorType: 'SecurityError',
    code: 'permission-denied',
    message: '浏览器拒绝访问本机缓存（SecurityError）',
  },
  InvalidStateError: {
    errorType: 'InvalidStateError',
    code: 'invalid-state',
    message: '本机缓存当前不可用（InvalidStateError）',
  },
  AbortError: {
    errorType: 'AbortError',
    code: 'aborted',
    message: '浏览器中止了缓存清理（AbortError）',
  },
} as const

type CacheClearFailureType = {
  readonly errorType: LocalCleanupErrorType
  readonly code: string
  readonly message: LocalCleanupErrorContext
}

function cacheClearFailureType(failure: unknown): CacheClearFailureType {
  const name = failure && typeof failure === 'object' && 'name' in failure &&
    typeof failure.name === 'string'
    ? failure.name
    : ''
  if (Object.prototype.hasOwnProperty.call(cacheClearFailureTypes, name)) {
    return cacheClearFailureTypes[name as keyof typeof cacheClearFailureTypes]
  }
  return {
    errorType: 'UnknownError',
    code: 'unknown',
    message: '清理临时缓存失败（未知本机错误）',
  }
}

type CacheClearDiagnosticInput = Parameters<typeof recordClientDiagnosticFailure>[0] & {
  errorType: LocalCleanupErrorType
  context: LocalCleanupErrorContext
  scope: string
}
export type CacheClearDiagnosticWriter = (input: CacheClearDiagnosticInput) => void

function writeCacheClearDiagnostic(input: CacheClearDiagnosticInput): void {
  try {
    recordClientDiagnosticFailure({
      method: input.method,
      path: input.path,
      kind: input.kind,
    }, input.scope)
  } catch {
    // Keep local error details available even if the request-style record fails.
  }
  recordLocalCleanupError(input.errorType, input.context, input.scope)
}

export interface CacheClearDiagnosticOptions {
  readonly scope?: string
  readonly writeDiagnostic?: CacheClearDiagnosticWriter
}

/** Persist an allowlisted local failure category without error text, content, credentials or URLs. */
export function recordTemporaryCacheClearFailure(
  failure: unknown,
  options: CacheClearDiagnosticOptions = {},
): void {
  const failureType = cacheClearFailureType(failure)
  try {
    const scope = options.scope ?? captureClientDiagnosticScope()
    const writeDiagnostic = options.writeDiagnostic ?? writeCacheClearDiagnostic
    writeDiagnostic({
      method: 'LOCAL',
      path: `/client/storage-cache/clear/${failureType.code}`,
      kind: 'storage',
      errorType: failureType.errorType,
      context: failureType.message,
      scope,
    })
  } catch {
    // A diagnostics failure must not hide the cleanup error from the user.
  }
}

export function temporaryCacheClearFailureMessage(failure: unknown): string {
  return cacheClearFailureType(failure).message
}

function isQueryInUse(query: { getObserversCount: () => number }): boolean {
  return query.getObserversCount() > 0
}

function queryEntryCounts(queryClient: QueryClient): { removable: number; inUse: number } {
  let removable = 0
  let inUse = 0
  for (const query of queryClient.getQueryCache().getAll()) {
    if (isQueryInUse(query)) inUse += 1
    else removable += 1
  }
  return { removable, inUse }
}

export function snapshotTemporaryCache(queryClient: QueryClient, ownerId = ''): TemporaryCacheSnapshot {
  const media = objectUrlCacheCounts()
  const queries = queryEntryCounts(queryClient)
  return {
    serverBinding: canonicalServerBinding(),
    queryEntries: queries.removable,
    inUseQueryEntries: queries.inUse,
    thumbnailEntries: media.thumbnail,
    playerEntries: media.player,
    transferHistoryEntries: uploadEngine.historyCount(),
    unsavedDrafts: listUnsavedDrafts(),
    aiDrafts: listStoredAiDrafts(ownerId),
  }
}

/**
 * 普通 Web 临时缓存清理：
 * - 查询缓存（保留 mutation cache 与正在进行的保存/上传）
 * - 缩略图与播放器对象 URL（仍挂载消费者使用的保留，释放归零后撤销）
 * - 普通文件传输历史
 *
 * 不触碰：未保存编辑器状态、手写/图片草稿、AI 草稿、笔记索引/材料、令牌、服务器配置。
 * 清理是幂等的；第二次调用不会重复撤销 URL 或删除传输历史。
 *
 * 只删除当前没有被任何组件观察的查询。仍在页面中的查询（例如笔记编辑器正在读取的
 * 材料版本）一旦被删除会让编辑器回到 pending 并卸载，内存中的未保存正文随之丢失。
 * 这里按 observer 数量而不是 isActive 判断：enabled=false 的查询仍可能被挂载页面用来
 * 渲染已有数据。
 */
export async function clearTemporaryWebCache(queryClient: QueryClient, ownerId = ''): Promise<TemporaryCacheClearResult> {
  const before = snapshotTemporaryCache(queryClient, ownerId)
  const candidates = queryClient.getQueryCache().getAll().filter((query) => !isQueryInUse(query))
  const candidateSet = new Set(candidates)
  await queryClient.cancelQueries({
    predicate: (query) => candidateSet.has(query) && !isQueryInUse(query),
  })
  queryClient.removeQueries({
    predicate: (query) => candidateSet.has(query) && !isQueryInUse(query),
  })
  const remaining = new Set(queryClient.getQueryCache().getAll())
  const queryEntries = candidates.filter((query) => !remaining.has(query)).length
  const thumbnailEntries = clearObjectUrlCache('thumbnail')
  const playerEntries = clearObjectUrlCache('player')
  const transferHistoryEntries = uploadEngine.clearHistory()
  const preserved = snapshotTemporaryCache(queryClient, ownerId)
  return {
    serverBinding: before.serverBinding,
    queryEntries,
    thumbnailEntries,
    playerEntries,
    transferHistoryEntries,
    preservedUnsavedDrafts: preserved.unsavedDrafts.length,
    preservedAiDrafts: preserved.aiDrafts.length,
    clearedAt: new Date().toISOString(),
  }
}
