import { vi } from 'vitest'
import type { RuntimeScope } from '../features/widget-sdk/runtime/install'

type Resize = (entries: { contentRect: { height: number } }[]) => void

export function runtimeScope() {
  const listeners = new Map<string, Set<(event: unknown) => void>>()
  const parent = { postMessage: vi.fn() }
  const resizes: Resize[] = []
  const observe = vi.fn()
  const body = document.createElement('body')
  const scope = {
    parent,
    document: { body },
    addEventListener: (type: string, listener: (event: unknown) => void) => {
      listeners.set(type, (listeners.get(type) ?? new Set()).add(listener))
    },
    removeEventListener: (type: string, listener: (event: unknown) => void) => {
      listeners.get(type)?.delete(listener)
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
    emit: (type: string, event: unknown) => {
      for (const listener of [...(listeners.get(type) ?? [])]) listener(event)
    },
    resize: (height: number) => {
      for (const callback of resizes) callback([{ contentRect: { height } }])
    },
  }
}
