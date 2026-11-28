import { useState, type Dispatch, type SetStateAction } from 'react'
import { useCriticalConfirmationStore } from '../critical/criticalConfirmation'
import { useCommandFailureStore } from '../commandFailures'

export function useServerSyncedState<T>(
  serverValue: T | null | undefined,
  fallback: T,
  isInteracting = false,
): [T, Dispatch<SetStateAction<T>>] {
  const [local, setLocal] = useState<T>(serverValue ?? fallback)
  const [prev, setPrev] = useState<T | null | undefined>(serverValue)
  const declines = useCriticalConfirmationStore((state) => state.declines)
  const [seenDeclines, setSeenDeclines] = useState(declines)
  const failures = useCommandFailureStore((state) => state.failures)
  const [seenFailures, setSeenFailures] = useState(failures)

  if (serverValue !== prev || declines !== seenDeclines || failures !== seenFailures) {
    setPrev(serverValue)
    setSeenDeclines(declines)
    setSeenFailures(failures)
    if (!isInteracting && serverValue !== null && serverValue !== undefined) {
      setLocal(serverValue)
    }
  }

  return [local, setLocal]
}
