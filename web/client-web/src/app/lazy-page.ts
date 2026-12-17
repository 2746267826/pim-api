import { lazy, type ComponentType } from 'react'

export const lazyPage = (load: () => Promise<Record<string, unknown>>, name: string) =>
  lazy(async () => {
    const m = (await load()) as Record<string, ComponentType>
    return { default: m[name] }
  })
