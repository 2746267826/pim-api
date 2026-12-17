import { describe, expect, it } from 'vitest'
import {
  readSearchScroll,
  searchWindowKey,
  writeSearchScroll,
  type SearchScrollStorage,
  type SearchWindowIdentity,
} from './search-scroll-memory'

function memoryStorage(initial: Record<string, string> = {}): SearchScrollStorage & { raw: Map<string, string> } {
  const raw = new Map(Object.entries(initial))
  return {
    raw,
    getItem: (key) => raw.get(key) ?? null,
    setItem: (key, value) => {
      raw.set(key, value)
    },
    removeItem: (key) => {
      raw.delete(key)
    },
  }
}

const identity: SearchWindowIdentity = {
  ownerId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  serverBinding: 'https://pim.example.test',
  query: '梯度',
  scope: 'note',
  match: 'all',
  sort: 'relevance',
}

describe('search scroll memory', () => {
  it('isolates windows by account, server and every search condition', () => {
    const base = searchWindowKey(identity)
    expect(searchWindowKey({ ...identity, ownerId: 'other' })).not.toBe(base)
    expect(searchWindowKey({ ...identity, serverBinding: 'https://other.test' })).not.toBe(base)
    expect(searchWindowKey({ ...identity, query: '学习率' })).not.toBe(base)
    expect(searchWindowKey({ ...identity, scope: 'all' })).not.toBe(base)
    expect(searchWindowKey({ ...identity, match: 'any' })).not.toBe(base)
    expect(searchWindowKey({ ...identity, sort: 'recent_created' })).not.toBe(base)
  })

  it('round-trips the loaded count, browse position and clicked result', () => {
    const storage = memoryStorage()
    const key = searchWindowKey(identity)
    writeSearchScroll(storage, key, { loaded: 40, top: 641.6, anchor: 'note|abc|' })
    expect(readSearchScroll(storage, key, 1_000)).toMatchObject({
      loaded: 40,
      top: 642,
      anchor: 'note|abc|',
    })
  })

  it('drops stale or malformed positions instead of jumping to them', () => {
    const key = searchWindowKey(identity)
    const stale = memoryStorage({
      [key]: JSON.stringify({ loaded: 20, top: 300, anchor: null, savedAt: 0 }),
    })
    expect(readSearchScroll(stale, key, 60 * 60 * 1000)).toBeNull()
    expect(stale.raw.has(key)).toBe(false)

    const malformed = memoryStorage({ [key]: '{"top":"nope"}' })
    expect(readSearchScroll(malformed, key)).toBeNull()
    const broken = memoryStorage({ [key]: 'not-json' })
    expect(readSearchScroll(broken, key)).toBeNull()
  })

  it('clamps negative scroll offsets to the top', () => {
    const storage = memoryStorage()
    const key = searchWindowKey(identity)
    writeSearchScroll(storage, key, { loaded: 0, top: -60, anchor: null })
    expect(readSearchScroll(storage, key)?.top).toBe(0)
  })
})
