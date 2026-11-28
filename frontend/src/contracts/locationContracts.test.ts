import { describe, expect, it } from 'vitest'
import { userLocationResponseSchema } from './generated/home'
import { deviceKindSchema } from './locationContracts'

describe('location contracts', () => {
  it('accepts string device kind values', () => {
    expect(deviceKindSchema.parse('Phone')).toBe('Phone')
    expect(deviceKindSchema.parse('GpsTracker')).toBe('GpsTracker')
  })

  it('accepts numeric device kind values from backend and normalizes them', () => {
    expect(deviceKindSchema.parse(0)).toBe('Phone')
    expect(deviceKindSchema.parse(4)).toBe('External')
  })

  it('parses user location responses when backend serializes enum as number', () => {
    const parsed = userLocationResponseSchema.parse({
      userId: '00000000-0000-0000-0000-000000000001',
      latitude: 52.2297,
      longitude: 21.0122,
      altitude: null,
      accuracy: 5,
      speed: null,
      heading: null,
      recordedAtUtc: '2026-05-14T14:00:00Z',
      deviceKind: 0,
      reporterLabel: 'e2e-phone',
    })

    expect(parsed.deviceKind).toBe('Phone')
  })
})
