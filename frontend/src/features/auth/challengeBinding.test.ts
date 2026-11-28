import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  BINDING_VERIFIER_STORAGE_KEY,
  clearBindingVerifier,
  createEphemeralBindingVerifier,
  mintBindingVerifier,
  readBindingVerifier,
} from './challengeBinding'

function createMemoryStorage(): Storage {
  const map = new Map<string, string>()
  return {
    get length() {
      return map.size
    },
    clear: () => map.clear(),
    getItem: (key: string) => (map.has(key) ? (map.get(key) as string) : null),
    key: (index: number) => Array.from(map.keys())[index] ?? null,
    removeItem: (key: string) => {
      map.delete(key)
    },
    setItem: (key: string, value: string) => {
      map.set(key, value)
    },
  }
}

describe('challengeBinding', () => {
  let storage: Storage

  beforeEach(() => {
    storage = createMemoryStorage()
    vi.stubGlobal('localStorage', storage)
    clearBindingVerifier()
  })

  afterEach(() => {
    clearBindingVerifier()
    vi.unstubAllGlobals()
  })

  it('mints a fresh high-entropy verifier and hands the same value back', () => {
    const verifier = mintBindingVerifier()
    expect(verifier).toMatch(/^[A-Za-z0-9_-]{43}$/)
    expect(readBindingVerifier()).toBe(verifier)
    expect(mintBindingVerifier()).not.toBe(verifier)
  })

  it('stores under the one documented key', () => {
    expect(BINDING_VERIFIER_STORAGE_KEY).toBe('reeve.2fa.binding')
    mintBindingVerifier()
    expect(storage.getItem('reeve.2fa.binding')).not.toBeNull()
  })

  it('forgets a verifier older than its TTL', () => {
    mintBindingVerifier()
    const raw = JSON.parse(storage.getItem('reeve.2fa.binding')!) as { verifier: string; at: number }
    storage.setItem('reeve.2fa.binding', JSON.stringify({ ...raw, at: Date.now() - 11 * 60 * 1000 }))
    expect(readBindingVerifier()).toBeUndefined()
    expect(storage.getItem('reeve.2fa.binding')).toBeNull()
  })

  it('returns undefined rather than throwing on a corrupt or absent entry', () => {
    expect(readBindingVerifier()).toBeUndefined()
    storage.setItem('reeve.2fa.binding', 'not json')
    expect(readBindingVerifier()).toBeUndefined()
    storage.setItem('reeve.2fa.binding', JSON.stringify({ verifier: 42 }))
    expect(readBindingVerifier()).toBeUndefined()
    storage.setItem('reeve.2fa.binding', JSON.stringify({ verifier: 'abc' }))
    expect(readBindingVerifier()).toBeUndefined()
  })

  it('mints an ephemeral verifier WITHOUT touching the one slot', () => {
    const loginVerifier = mintBindingVerifier()

    const ephemeral = createEphemeralBindingVerifier()

    expect(ephemeral).toMatch(/^[A-Za-z0-9_-]{43}$/)
    expect(ephemeral).not.toBe(loginVerifier)
    expect(readBindingVerifier()).toBe(loginVerifier)
    expect(storage.getItem(BINDING_VERIFIER_STORAGE_KEY)).toContain(loginVerifier)
  })

  it('clears the stored verifier', () => {
    mintBindingVerifier()
    clearBindingVerifier()
    expect(readBindingVerifier()).toBeUndefined()
    expect(storage.getItem('reeve.2fa.binding')).toBeNull()
  })

  it('degrades without throwing when storage is blocked, and still returns the minted value', () => {
    vi.stubGlobal('localStorage', {
      ...createMemoryStorage(),
      getItem: () => {
        throw new DOMException('storage blocked', 'SecurityError')
      },
      setItem: () => {
        throw new DOMException('quota exceeded', 'QuotaExceededError')
      },
      removeItem: () => {
        throw new DOMException('storage blocked', 'SecurityError')
      },
    })

    let minted = ''
    expect(() => {
      minted = mintBindingVerifier()
    }).not.toThrow()
    expect(minted).toMatch(/^[A-Za-z0-9_-]{43}$/)
    expect(() => readBindingVerifier()).not.toThrow()
    expect(readBindingVerifier()).toBeUndefined()
    expect(() => clearBindingVerifier()).not.toThrow()
  })

  it('mints without crypto.subtle or randomUUID, which a plain-http LAN does not have', () => {
    vi.stubGlobal('crypto', { getRandomValues: (bytes: Uint8Array) => bytes.fill(7) })

    expect(createEphemeralBindingVerifier()).toHaveLength(43)
    expect(mintBindingVerifier()).toHaveLength(43)
    expect(readBindingVerifier()).toBe(mintBindingVerifier())
  })

  it('reads STORAGE and nothing else — not the URL, hash, referrer or a postMessage', () => {
    const attacker = 'attacker-supplied-verifier'
    window.history.replaceState({}, '', `/login?${BINDING_VERIFIER_STORAGE_KEY}=${attacker}#${attacker}`)
    Object.defineProperty(document, 'referrer', { value: `https://evil.test/?v=${attacker}`, configurable: true })
    window.dispatchEvent(new MessageEvent('message', { data: { verifier: attacker } }))

    expect(readBindingVerifier()).toBeUndefined()

    const minted = mintBindingVerifier()
    expect(readBindingVerifier()).toBe(minted)
    expect(minted).not.toBe(attacker)
  })
})
