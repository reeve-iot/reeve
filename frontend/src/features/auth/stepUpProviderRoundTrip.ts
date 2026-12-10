import type { StepUpPurpose } from './StepUpDialog'

export interface StepUpProviderHandoff {
  state: string
  bindingVerifier: string
  returnTo: string
  purpose: StepUpPurpose
  resumeContext?: Record<string, string>
}

export interface StepUpProviderProof {
  purpose: StepUpPurpose
  token: string
  expiresAt: string
  returnTo: string
  resumeContext?: Record<string, string>
}

const HANDOFF_KEY = 'reeve.stepup.provider'
const PROOF_KEY = 'reeve.stepup.proof'

const SIGNED_STATE_TTL_MS = 10 * 60 * 1000
const HANDOFF_TTL_MS = SIGNED_STATE_TTL_MS + 5 * 60 * 1000
export const PROVIDER_PROOF_TTL_MS = 5 * 60 * 1000

export function stepUpRouteIdentity(returnTo: string): string {
  const queryAt = returnTo.indexOf('?')
  const pathname = queryAt < 0 ? returnTo : returnTo.slice(0, queryAt)
  const search = queryAt < 0 ? '' : returnTo.slice(queryAt + 1)
  return `${pathname}${search === '' ? '' : '?' + search}`
}

function write(key: string, value: object): void {
  try {
    window.sessionStorage.setItem(key, JSON.stringify({ ...value, at: Date.now() }))
  } catch {
  }
}

function drop(key: string): void {
  try {
    window.sessionStorage.removeItem(key)
  } catch {
  }
}

export function readStateFromAuthorizationUrl(authorizationUrl: string): string | null {
  try {
    const parsed = new URL(authorizationUrl, window.location.origin)
    const state = parsed.searchParams.get('state')
    return state !== null && state !== '' ? state : null
  } catch {
    return null
  }
}

export function rememberProviderHandoff(handoff: StepUpProviderHandoff): void {
  write(HANDOFF_KEY, handoff)
}

export function takeProviderHandoff(state: string | null): (StepUpProviderHandoff & { expired?: boolean }) | null {
  let stored: StepUpProviderHandoff & { at?: unknown }
  try {
    const raw = window.sessionStorage.getItem(HANDOFF_KEY)
    if (raw === null) return null
    stored = JSON.parse(raw) as StepUpProviderHandoff & { at?: unknown }
  } catch {
    return null
  }
  if (state === null || stored.state !== state) {
    return null
  }
  drop(HANDOFF_KEY)
  if (typeof stored.at !== 'number') return { ...stored, expired: true }
  return { ...stored, expired: Date.now() - stored.at >= HANDOFF_TTL_MS }
}

export function rememberProviderProof(proof: StepUpProviderProof): void {
  write(PROOF_KEY, proof)
}

export type ProviderProofResult =
  | { kind: 'proof'; proof: StepUpProviderProof; ageMs: number }
  | { kind: 'missing' | 'expired' | 'mismatch' }

export function takeProviderProof(
  purpose: StepUpPurpose | readonly StepUpPurpose[],
  returnTo: string,
): ProviderProofResult {
  const raw = (() => {
    try { return window.sessionStorage.getItem(PROOF_KEY) } catch { return null }
  })()
  if (raw === null) return { kind: 'missing' }
  let stored: (StepUpProviderProof & { at?: unknown }) | null = null
  try { stored = JSON.parse(raw) as StepUpProviderProof & { at?: unknown } } catch { }
  drop(PROOF_KEY)
  if (stored === null || typeof stored.at !== 'number') return { kind: 'mismatch' }
  const ageMs = Date.now() - stored.at
  if (ageMs >= PROVIDER_PROOF_TTL_MS) return { kind: 'expired' }
  const purposes = Array.isArray(purpose) ? purpose : [purpose]
  if (!purposes.includes(stored.purpose) || stepUpRouteIdentity(stored.returnTo) !== stepUpRouteIdentity(returnTo)) return { kind: 'mismatch' }
  return { kind: 'proof', proof: stored, ageMs }
}

export function clearProviderRoundTrip(): void {
  drop(HANDOFF_KEY)
  drop(PROOF_KEY)
}
