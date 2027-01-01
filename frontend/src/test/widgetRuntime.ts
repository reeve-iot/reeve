import { vi } from 'vitest'
import type { RuntimeScope } from '../features/widget-sdk/runtime/install'

type Resize = (entries: { contentRect: { height: number } }[]) => void

export function runtimeScope() {
  const listeners = new Map<string, Set<(event: unknown) => void>>()
  const parent = { postMessage: vi.fn() }
  const resizes: Resize[] = []
  const observe = vi.fn()
  const body = document.createElement('body')
  const documentElement = document.createElement('html')
  const scope = {
    parent,
    location: { origin: 'https://reeve.test' },
    document: { body, documentElement },
    addEventListener: (type: string, listener: (event: unknown) => void) => {
      listeners.set(type, (listeners.get(type) ?? new Set()).add(listener))
    },
    ResizeObserver: class {
      constructor(callback: Resize) {
        resizes.push(callback)
      }
      observe = observe
    },
  }
  return {
    scope: scope as unknown as RuntimeScope,
    parent,
    observe,
    body,
    documentElement,
    emit: (type: string, event: unknown) => {
      listeners.get(type)?.forEach((listener) => listener(event))
    },
    resize: (height: number) => {
      for (const callback of resizes) callback([{ contentRect: { height } }])
    },
  }
}
