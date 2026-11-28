import { describe, expect, it } from 'vitest'
import { validateSigningKey } from './pluginSigningKey'

const CANONICAL = 'kR5nJ0nXqCPmL8vQ3sT7yW1zA4bE6gH9jK2mN5pR8uY='
const SPELLED_DIFFERENTLY = 'kR5nJ0nXqCPmL8vQ3sT7yW1zA4bE6gH9jK2mN5pR8uZ='

describe('validateSigningKey', () => {
  it('accepts a canonical 32-byte key', () => {
    expect(validateSigningKey(CANONICAL)).toBeNull()
  })

  it('refuses a spelling of the same bytes that is not canonical', () => {
    expect(atob(SPELLED_DIFFERENTLY)).toBe(atob(CANONICAL))
    expect(validateSigningKey(SPELLED_DIFFERENTLY)).toMatch(/canonical/)
  })

  it('refuses a key of the wrong length', () => {
    expect(validateSigningKey('AAAA')).toMatch(/44 base64 characters/)
  })
})
