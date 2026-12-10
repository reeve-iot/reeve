export const BINDING_VERIFIER_STORAGE_KEY = 'reeve.2fa.binding'

const TTL_MS = 10 * 60 * 1000

function base64url(bytes: Uint8Array): string {
  let binary = ''
  for (const byte of bytes) {
    binary += String.fromCodePoint(byte)
  }
  return btoa(binary).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '')
}

export function createEphemeralBindingVerifier(): string {
  const bytes = new Uint8Array(32)
  window.crypto.getRandomValues(bytes)
  return base64url(bytes)
}

export function mintBindingVerifier(): string {
  const verifier = createEphemeralBindingVerifier()
  try {
    window.localStorage.setItem(BINDING_VERIFIER_STORAGE_KEY, JSON.stringify({ verifier, at: Date.now() }))
  } catch {
  }
  return verifier
}

export function readBindingVerifier(): string | undefined {
  try {
    const raw = window.localStorage.getItem(BINDING_VERIFIER_STORAGE_KEY)
    if (raw === null) return undefined
    const parsed = JSON.parse(raw) as { verifier?: unknown; at?: unknown }
    if (typeof parsed.verifier !== 'string' || typeof parsed.at !== 'number') return undefined
    if (Date.now() - parsed.at > TTL_MS) {
      window.localStorage.removeItem(BINDING_VERIFIER_STORAGE_KEY)
      return undefined
    }
    return parsed.verifier
  } catch {
    return undefined
  }
}

export function clearBindingVerifier(): void {
  try {
    window.localStorage.removeItem(BINDING_VERIFIER_STORAGE_KEY)
  } catch {
  }
}
