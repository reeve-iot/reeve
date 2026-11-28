import { useEffect, useState } from 'react'

export const PENDING_TOKEN_SET_TTL_MS = 12_000

export function useOptimisticTokenSet(reported: readonly string[] | null) {
  const [pending, setPending] = useState<string[] | null>(null)

  const reportedKey = reported === null ? null : JSON.stringify(reported)
  const [syncedKey, setSyncedKey] = useState<string | null>(reportedKey)
  if (reportedKey !== syncedKey) {
    setSyncedKey(reportedKey)
    setPending(null)
  }

  useEffect(() => {
    if (pending === null) return undefined
    const timer = setTimeout(() => setPending(null), PENDING_TOKEN_SET_TTL_MS)
    return () => clearTimeout(timer)
  }, [pending])

  return { pending, setPending }
}
