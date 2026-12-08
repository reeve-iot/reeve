import { describe, expect, it } from 'vitest'
import { validateSigningKey } from './pluginSigningKey'

const CANONICAL = btoa('A'.repeat(1952))
const SPELLED_DIFFERENTLY = CANONICAL.slice(0, -2) + 'F='

describe('validateSigningKey', () => {
  it('accepts a canonical 1952-byte key', () => {
    expect(validateSigningKey(CANONICAL)).toBeNull()
  })

  it('refuses a spelling of the same bytes that is not canonical', () => {
    expect(atob(SPELLED_DIFFERENTLY)).toBe(atob(CANONICAL))
    expect(validateSigningKey(SPELLED_DIFFERENTLY)).toMatch(/canonical/)
  })

  it('refuses a key of the wrong length', () => {
    expect(validateSigningKey('AAAA')).toMatch(/2604 base64 characters/)
  })
})
