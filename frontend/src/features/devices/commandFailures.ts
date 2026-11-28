import { create } from 'zustand'

export const useCommandFailureStore = create<{ failures: number }>(() => ({ failures: 0 }))

export function noteCommandFailure(): void {
  useCommandFailureStore.setState((state) => ({ failures: state.failures + 1 }))
}

export function countingFailures<A extends unknown[]>(send: (...args: A) => Promise<unknown>): (...args: A) => Promise<unknown> {
  return (...args) =>
    send(...args).catch((error: unknown) => {
      noteCommandFailure()
      throw error
    })
}
