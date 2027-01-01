import { create } from 'zustand'
import { criticalRequestIdentity, type CriticalCommandItem } from './criticalCommand'
import { CriticalCommandDeclinedError } from './criticalCommandDeclined'

interface PendingConfirmation {
  identity: string
  items: readonly CriticalCommandItem[]
  settle: Array<(confirmed: boolean) => void>
}

interface CriticalConfirmationState {
  queue: readonly PendingConfirmation[]
  hosts: number
  declines: number
}

export const useCriticalConfirmationStore = create<CriticalConfirmationState>(() => ({ queue: [], hosts: 0, declines: 0 }))

export function requestCriticalConfirmation(items: readonly CriticalCommandItem[]): Promise<boolean> {
  if (items.length === 0) return Promise.resolve(true)
  const store = useCriticalConfirmationStore
  if (store.getState().hosts === 0) {
    console.error('[critical] no confirmation host is mounted; the critical command was not sent')
    store.setState((state) => ({ declines: state.declines + 1 }))
    return Promise.resolve(false)
  }
  const identity = criticalRequestIdentity(items)
  return new Promise<boolean>((resolve) => {
    const { queue } = store.getState()
    const waiting = queue.find((entry) => entry.identity === identity)
    if (waiting !== undefined) {
      waiting.settle.push(resolve)
      return
    }
    store.setState({ queue: [...queue, { identity, items, settle: [resolve] }] })
  })
}

export async function confirmCriticalCommand(items: readonly CriticalCommandItem[]): Promise<void> {
  if (!(await requestCriticalConfirmation(items))) throw new CriticalCommandDeclinedError()
}

export function answerCriticalConfirmation(confirmed: boolean): void {
  const [head, ...rest] = useCriticalConfirmationStore.getState().queue
  if (head === undefined) return
  useCriticalConfirmationStore.setState((state) => ({ queue: rest, declines: state.declines + (confirmed ? 0 : 1) }))
  head.settle.forEach((settle) => settle(confirmed))
}

export function declineCriticalConfirmations(): void {
  while (useCriticalConfirmationStore.getState().queue.length > 0) answerCriticalConfirmation(false)
}

export function registerCriticalConfirmationHost(): () => void {
  useCriticalConfirmationStore.setState((state) => ({ hosts: state.hosts + 1 }))
  return () => {
    const hosts = useCriticalConfirmationStore.getState().hosts - 1
    useCriticalConfirmationStore.setState({ hosts })
    if (hosts === 0) declineCriticalConfirmations()
  }
}
