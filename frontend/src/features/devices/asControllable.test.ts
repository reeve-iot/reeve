import { describe, expect, it } from 'vitest'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { buildRoomQuickActions } from '../dashboard/widgets/room/roomQuickActions'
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

  it('leaves an offline switch and valve out of the quick actions of a room', () => {
    const offline = (deviceType: string, capability: Record<string, unknown>) =>
      ({
        id: deviceType,
        deviceType,
        availability: 'Offline',
        canonicalState: null,
        effectiveAccess: { canControl: true },
        basicTilePreferences: { quickAction: 'auto', stateLine: 'auto', visibility: 'auto', presentsAs: 'light' },
        availabilityDescriptor: { deviceType, capabilities: [capability] },
      }) as unknown as TypedDeviceSummary

    const actions = buildRoomQuickActions([
      offline('Switch', {
        key: 'switch.channels',
        kind: 'Channel',
        label: 'Channels',
        controllable: true,
        channels: [{ number: 0, id: 'left', label: 'Left', controllable: true, members: [{ name: 'isOn', controllable: true }] }],
      }),
      offline('Valve', { key: 'valve.isOpen', kind: 'Toggle', label: 'Open', controllable: true }),
    ])

    expect(actions).toEqual([])
  })
})
