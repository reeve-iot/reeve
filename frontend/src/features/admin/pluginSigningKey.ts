const ML_DSA_65_PUBLIC_KEY_BYTES = 1952
const ML_DSA_65_PUBLIC_KEY_BASE64_LENGTH = 2604

export function validateSigningKey(value: string): string | null {
  const trimmed = value.trim()
  if (trimmed.length === 0) return 'Enter a key, or use Clear to remove verification.'
  if (trimmed.length !== ML_DSA_65_PUBLIC_KEY_BASE64_LENGTH) {
    return `An ML-DSA-65 public key is ${ML_DSA_65_PUBLIC_KEY_BASE64_LENGTH} base64 characters (${ML_DSA_65_PUBLIC_KEY_BYTES} bytes). This is ${trimmed.length}.`
  }

  let decoded: string
  try {
    decoded = atob(trimmed)
  } catch {
    return 'Not valid base64.'
  }
  if (decoded.length !== ML_DSA_65_PUBLIC_KEY_BYTES) {
    return `Decodes to ${decoded.length} bytes; an ML-DSA-65 public key is ${ML_DSA_65_PUBLIC_KEY_BYTES}.`
  }
  if (btoa(decoded) !== trimmed) {
    return 'Not canonical base64: the last character carries bits that are not part of the key.'
  }
  return null
}

export const SIGNING_KEY_STATE_LABELS = {
  NotConfigured: 'No signing key',
  Proposed: 'Key proposed',
  Pinned: 'Signing key set',
  RotationProposed: 'Key rotation proposed',
} as const
