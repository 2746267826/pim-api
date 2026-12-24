import type { QueryClient } from '@tanstack/react-query'
import { clearTokens } from '@/api/client'
import { uploadEngine } from '@/features/files/upload-engine'
import { clearObjectUrlCache, objectUrlCacheCounts } from '@/lib/object-url-cache'
import { remove, storageKeys, STORAGE_KEYS } from '@/lib/storage'

const WEB_STORAGE_PREFIXES = ['pim.', 'pim:'] as const

export interface SiteDataResetResult {
  readonly localStorageEntries: number
  readonly sessionStorageEntries: number
  readonly queryEntries: number
  readonly mutationEntries: number
  readonly objectUrlEntries: number
  readonly resetAt: string
}

function isWebStorageKey(key: string): boolean {
  return WEB_STORAGE_PREFIXES.some((prefix) => key.startsWith(prefix))
}

function sessionStorageKeys(): string[] {
  if (typeof window === 'undefined') return []
  try {
    const storage = window.sessionStorage
    const keys: string[] = []
    for (let index = 0; index < storage.length; index += 1) {
      const key = storage.key(index)
      if (key && isWebStorageKey(key)) keys.push(key)
    }
    return keys
  } catch {
    return []
  }
}

function removeSessionStorageKeys(keys: readonly string[]): void {
  if (typeof window === 'undefined') return
  try {
    for (const key of keys) window.sessionStorage.removeItem(key)
  } catch {
    return
  }
}

function notifyApiBaseCleared(): void {
  if (typeof window !== 'undefined') {
    window.dispatchEvent(new CustomEvent('pim:api-base-changed'))
  }
}

/**
 * Reset only data owned by the Web client for the current site.
 * The prefix filter keeps unrelated browser storage entries intact.
 */
export async function resetWebSiteData(queryClient: QueryClient): Promise<SiteDataResetResult> {
  const initialLocalKeys = storageKeys().filter(isWebStorageKey)
  const sessionKeys = sessionStorageKeys()
  const queryEntries = queryClient.getQueryCache().getAll().length
  const mutationEntries = queryClient.getMutationCache().getAll().length
  const objectUrlCounts = objectUrlCacheCounts()

  // Fence credentials before cancelling observers so no late request can use the old pair.
  clearTokens()

  let cancellationFailure: unknown
  try {
    await queryClient.cancelQueries(undefined, { revert: true })
  } catch (failure) {
    cancellationFailure = failure
  }

  queryClient.clear()
  clearObjectUrlCache()
  uploadEngine.reset()
  const localKeys = [...new Set([...initialLocalKeys, ...storageKeys().filter(isWebStorageKey)])]
  const currentSessionKeys = [...new Set([...sessionKeys, ...sessionStorageKeys()])]
  for (const key of localKeys) {
    // Keep the epoch written by uploadEngine.reset() so an older upload in
    // another tab cannot persist its completed history after this reset.
    if (key !== STORAGE_KEYS.transferHistoryClearEpoch) remove(key)
  }
  removeSessionStorageKeys(currentSessionKeys)
  notifyApiBaseCleared()

  if (cancellationFailure) throw cancellationFailure
  return {
    localStorageEntries: localKeys.length,
    sessionStorageEntries: currentSessionKeys.length,
    queryEntries,
    mutationEntries,
    objectUrlEntries: objectUrlCounts.thumbnail + objectUrlCounts.player,
    resetAt: new Date().toISOString(),
  }
}
