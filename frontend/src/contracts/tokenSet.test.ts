import { describe, it, expect } from 'vitest'
import {
  CapabilityKind,
  canonicalCapabilityStateValueSchema,
  deviceCommandValueSchema,
} from './capabilityAvailability'

describe('TokenSet on the wire', () => {
  it('parses a state value carrying several tokens', () => {
    const parsed = canonicalCapabilityStateValueSchema.parse({
      kind: CapabilityKind.TokenSet,
      tokens: ['Kuchnia', 'Przedpokój'],
    })

    expect(parsed).toEqual({ kind: 'TokenSet', tokens: ['Kuchnia', 'Przedpokój'] })
  })

  it('keeps an empty set as an empty array, because that is the whole home', () => {
    const parsed = canonicalCapabilityStateValueSchema.parse({
      kind: CapabilityKind.TokenSet,
      tokens: [],
    })

    expect(parsed).toEqual({ kind: 'TokenSet', tokens: [] })
  })

  it('builds an outbound command carrying the chosen tokens', () => {
    const parsed = deviceCommandValueSchema.parse({
      key: 'vacuum.selectedAreas',
      kind: CapabilityKind.TokenSet,
      tokensValue: ['Kuchnia'],
    })

    expect(parsed.tokensValue).toEqual(['Kuchnia'])
  })
})
