import { describe, expect, it } from 'vitest'
import { asControllable } from './asControllable'

const descriptor = { deviceType: 'Switch', capabilities: [] }

function device(availability: string, canonicalState: Record<string, unknown> | null) {
  return { availability, canonicalState, availabilityDescriptor: descriptor }
}

describe('asControllable', () => {
  it('offers nothing to control on an offline device without values', () => {
    expect(asControllable(device('Offline', null)).availabilityDescriptor).toBeNull()
  })

  it('keeps the definition of a device that is online or still shows its last values', () => {
    expect(asControllable(device('Online', null)).availabilityDescriptor).toBe(descriptor)
    expect(asControllable(device('Offline', {})).availabilityDescriptor).toBe(descriptor)
  })
})
