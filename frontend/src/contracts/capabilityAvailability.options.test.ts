import { describe, expect, it } from 'vitest'

import { capabilityAvailabilitySchema } from './capabilityAvailability'

describe('capability option metadata', () => {
  it('parses per-option source ids and meaning on an option-list capability', () => {
    const parsed = capabilityAvailabilitySchema.parse({
      key: 'vacuum.fanSpeed',
      kind: 'OpenEnum',
      controllable: true,
      label: 'Fan speed',
      allowedTokens: ['Vacuum'],
      options: [{ token: 'Vacuum', sourceId: '1', semantics: ['vacuum'] }],
    })

    expect(parsed.kind === 'OpenEnum' && parsed.options).toEqual([
      { token: 'Vacuum', sourceId: '1', semantics: ['vacuum'] },
    ])
  })

  it('accepts options absent, null, and an option carrying only its token', () => {
    for (const options of [undefined, null, [{ token: 'Kuchnia' }]]) {
      expect(() =>
        capabilityAvailabilitySchema.parse({
          key: 'vacuum.selectedAreas',
          kind: 'TokenSet',
          controllable: true,
          label: 'Rooms',
          allowedTokens: ['Kuchnia'],
          options,
        }),
      ).not.toThrow()
    }
  })

  it('rejects an option with no token', () => {
    expect(() =>
      capabilityAvailabilitySchema.parse({
        key: 'vacuum.selectedAreas',
        kind: 'TokenSet',
        controllable: true,
        label: 'Rooms',
        allowedTokens: ['Kuchnia'],
        options: [{ sourceId: '1' }],
      }),
    ).toThrow()
  })
})
