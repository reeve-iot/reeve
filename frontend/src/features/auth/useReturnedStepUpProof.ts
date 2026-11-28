import { useEffect, useRef, useState } from 'react'
import { useLocation } from 'react-router-dom'
import type { StepUpPurpose } from './StepUpDialog'
import { PROVIDER_PROOF_TTL_MS, takeProviderProof } from './stepUpProviderRoundTrip'

export function useReturnedStepUpProof(purposes: StepUpPurpose | readonly StepUpPurpose[], proofUsed = false) {
  const location = useLocation()
  const [result, setResult] = useState<ReturnType<typeof takeProviderProof> | { kind: 'pending' }>({ kind: 'pending' })
  const consumed = useRef(false)
  useEffect(() => {
    let cancelled = false
    queueMicrotask(() => {
      if (cancelled || consumed.current) return
      consumed.current = true
      setResult(takeProviderProof(purposes, `${location.pathname}${location.search}`))
    })
    return () => { cancelled = true }
  }, [location.pathname, location.search, purposes])
  useEffect(() => {
    if (result.kind !== 'proof' || proofUsed) return
    const remaining = Math.max(0, PROVIDER_PROOF_TTL_MS - result.ageMs)
    const timeout = window.setTimeout(() => setResult({ kind: 'expired' }), remaining)
    return () => window.clearTimeout(timeout)
  }, [proofUsed, result])
  return result
}
