import { describe, expect, it } from 'vitest'
import { capabilityAvailabilityDescriptorSchema, CapabilityKind, CanonicalDeviceType } from './capabilityAvailability'
import {
  failoverPolicySchema,
  sourceHealthSchema,
  mergeMatchKindSchema,
  deviceCapabilitySchema,
  deviceSourceSchema,
  logicalDeviceSchema,
  mergeSuggestionSchema,
  detachedLogicalDeviceSchema,
  logicalDevicePagedResultSchema,
  deviceModelFindingSchema,
} from './generated/devices'

describe('logicalDevices contracts', () => {
  describe('deviceModelFindingSchema', () => {
    it('parses the complete device model finding DTO', () => {
      const finding = {
        id: '11111111-1111-4111-8111-111111111111',
        deviceId: '22222222-2222-4222-8222-222222222222',
        objectType: 'Automation',
        objectId: '33333333-3333-4333-8333-333333333333',
        reference: 'triggers.0.deviceId',
        code: 'device.channel.missing',
        message: 'The referenced channel no longer exists.',
        severity: 'Error',
        modelEventId: null,
        createdAtUtc: '2026-10-06T10:00:00Z',
        clearedAtUtc: null,
      }

      expect(deviceModelFindingSchema.parse(finding)).toEqual(finding)
    })
  })

  describe('failoverPolicySchema', () => {
    it.each(['PreferPrimary', 'Sticky'])('accepts %s', (value) => {
      expect(failoverPolicySchema.parse(value)).toBe(value)
    })

    it('rejects invalid values', () => {
      expect(() => failoverPolicySchema.parse('Invalid')).toThrow()
    })
  })

  describe('sourceHealthSchema', () => {
    it.each(['Online', 'Degraded', 'Offline'])('accepts %s', (value) => {
      expect(sourceHealthSchema.parse(value)).toBe(value)
    })
  })

  describe('mergeMatchKindSchema', () => {
    it.each(['Ieee', 'Mac', 'Ip'])('accepts %s', (value) => {
      expect(mergeMatchKindSchema.parse(value)).toBe(value)
    })
  })

  describe('deviceCapabilitySchema', () => {
    it('parses a valid capability', () => {
      const result = deviceCapabilitySchema.parse({
        capabilityKey: 'state',
        displayName: 'Power',
        isControllable: true,
      })
      expect(result.capabilityKey).toBe('state')
      expect(result.isControllable).toBe(true)
    })
  })

  describe('deviceSourceSchema', () => {
    it('parses a valid source', () => {
      const result = deviceSourceSchema.parse({
        id: 'b1b1b1b1-b1b1-4b1b-8b1b-b1b1b1b1b1b1',
        pluginInstanceId: 'd1d1d1d1-d1d1-4d1d-8d1d-d1d1d1d1d1d1',
        externalId: '0x00124b0022aa55bb',
        displayName: '0x00124b0022aa55bb',
        deviceType: 'Light',
        firmwareVersion: '1.0.2',
        health: 'Online',
        lastSeenAtUtc: '2026-03-31T18:00:00Z',
        priority: 0,
        capabilities: [
          { capabilityKey: 'state', displayName: 'Power', isControllable: true },
        ],
      })
      expect(result.id).toBe('b1b1b1b1-b1b1-4b1b-8b1b-b1b1b1b1b1b1')
      expect(result.health).toBe('Online')
      expect(result.capabilities).toHaveLength(1)
    })

    it('carries the source names, null where nothing was reported or overridden', () => {
      const base = {
        id: 'b1b1b1b1-b1b1-4b1b-8b1b-b1b1b1b1b1b1',
        pluginInstanceId: 'd1d1d1d1-d1d1-4d1d-8d1d-d1d1d1d1d1d1',
        externalId: '0x00124b0022aa55bb',
        deviceType: 'Light',
        firmwareVersion: null,
        health: 'Online',
        lastSeenAtUtc: '2026-03-31T18:00:00Z',
        priority: 0,
        capabilities: [],
      }

      const named = deviceSourceSchema.parse({ ...base, reportedName: 'Hall bulb', friendlyName: 'Reading lamp', displayName: 'Reading lamp' })
      const unnamed = deviceSourceSchema.parse({ ...base, reportedName: null, friendlyName: null, displayName: base.externalId })

      expect(named.friendlyName).toBe('Reading lamp')
      expect(named.reportedName).toBe('Hall bulb')
      expect(unnamed.friendlyName).toBeNull()
      expect(unnamed.displayName).toBe(base.externalId)
    })

    it('accepts null firmwareVersion', () => {
      const result = deviceSourceSchema.parse({
        id: 'b1b1b1b1-b1b1-4b1b-8b1b-b1b1b1b1b1b1',
        pluginInstanceId: 'd1d1d1d1-d1d1-4d1d-8d1d-d1d1d1d1d1d1',
        externalId: '0x00124b0022aa55bb',
        displayName: '0x00124b0022aa55bb',
        deviceType: 'Light',
        firmwareVersion: null,
        health: 'Offline',
        lastSeenAtUtc: '2026-03-31T18:00:00Z',
        priority: 0,
        capabilities: [],
      })
      expect(result.firmwareVersion).toBeNull()
    })

    it('parses lastHeardAtUtc on a device source', () => {
      const parsed = deviceSourceSchema.parse({
        id: '11111111-1111-4111-8111-111111111111',
        pluginInstanceId: '22222222-2222-4222-8222-222222222222',
        pluginTypeId: 'zigbee2mqtt',
        pluginDisplayName: 'Zigbee2MQTT',
        externalId: '0x0017880104f21',
        displayName: '0x0017880104f21',
        deviceType: 'Switch',
        firmwareVersion: null,
        health: 'Online',
        lastSeenAtUtc: '2026-07-24T10:00:00Z',
        lastHeardAtUtc: '2026-08-14T11:59:30Z',
        priority: 0,
        capabilities: [],
      })

      expect(parsed.lastHeardAtUtc).toBe('2026-08-14T11:59:30Z')
    })

    it('tolerates a source from a backend that does not send lastHeardAtUtc yet', () => {
      const parsed = deviceSourceSchema.parse({
        id: '11111111-1111-4111-8111-111111111111',
        pluginInstanceId: '22222222-2222-4222-8222-222222222222',
        externalId: 'node-12',
        displayName: 'node-12',
        deviceType: 'Switch',
        firmwareVersion: null,
        health: 'Online',
        lastSeenAtUtc: '2026-08-14T10:00:00Z',
        priority: 0,
        capabilities: [],
      })

      expect(parsed.lastHeardAtUtc).toBeUndefined()
    })

    it('rejects a malformed lastHeardAtUtc rather than passing it through', () => {
      expect(() =>
        deviceSourceSchema.parse({
          id: '11111111-1111-4111-8111-111111111111',
          pluginInstanceId: '22222222-2222-4222-8222-222222222222',
          externalId: 'node-12',
          displayName: 'node-12',
          deviceType: 'Switch',
          firmwareVersion: null,
          health: 'Online',
          lastSeenAtUtc: '2026-08-14T10:00:00Z',
          lastHeardAtUtc: '',
          priority: 0,
          capabilities: [],
        }),
      ).toThrow()
    })
  })

  describe('logicalDeviceSchema', () => {
    it('parses retirement and replacement details', () => {
      const result = logicalDeviceSchema.parse({
        id: 'a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a1a1',
        deviceType: 'Light',
        friendlyName: 'Kitchen Light',
        roomId: null,
        failoverPolicy: 'Sticky',
        activeSourceId: null,
        sources: [],
        updatedAtUtc: '2026-03-31T18:00:00Z',
        retiredAtUtc: '2026-03-31T18:00:00Z',
        replacedByDeviceId: 'b1b1b1b1-b1b1-4b1b-8b1b-b1b1b1b1b1b1',
        replacedByFriendlyName: 'Kitchen Switch',
      })
      expect(result.replacedByFriendlyName).toBe('Kitchen Switch')
    })

    it('parses a valid logical device', () => {
      const result = logicalDeviceSchema.parse({
        id: 'a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a1a1',
        deviceType: 'Light',
        friendlyName: 'Kitchen Light',
        roomId: '11111111-1111-4111-8111-111111111111',
        failoverPolicy: 'PreferPrimary',
        activeSourceId: 'b1b1b1b1-b1b1-4b1b-8b1b-b1b1b1b1b1b1',
        sources: [],
        updatedAtUtc: '2026-03-31T18:00:00Z',
      })
      expect(result.friendlyName).toBe('Kitchen Light')
      expect(result.failoverPolicy).toBe('PreferPrimary')
    })

    it('accepts null roomId and activeSourceId', () => {
      const result = logicalDeviceSchema.parse({
        id: 'a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a1a1',
        deviceType: 'Light',
        friendlyName: 'Test',
        roomId: null,
        failoverPolicy: 'Sticky',
        activeSourceId: null,
        sources: [],
        updatedAtUtc: '2026-03-31T18:00:00Z',
      })
      expect(result.roomId).toBeNull()
      expect(result.activeSourceId).toBeNull()
    })
  })

  describe('mergeSuggestionSchema', () => {
    it('parses a valid merge suggestion', () => {
      const result = mergeSuggestionSchema.parse({
        id: 'c1c1c1c1-c1c1-4c1c-8c1c-c1c1c1c1c1c1',
        leftLogicalDeviceId: 'a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a1a1',
        rightLogicalDeviceId: 'a2a2a2a2-a2a2-4a2a-8a2a-a2a2a2a2a2a2',
        matchKind: 'Mac',
        matchValue: 'AA:BB:CC:DD:EE:FF',
        dismissed: false,
      })
      expect(result.matchKind).toBe('Mac')
      expect(result.dismissed).toBe(false)
    })
  })

  describe('detachedLogicalDeviceSchema', () => {
    it('parses a valid detached result', () => {
      const result = detachedLogicalDeviceSchema.parse({
        newLogicalDeviceId: 'e1e1e1e1-e1e1-4e1e-8e1e-e1e1e1e1e1e1',
        originalLogicalDeviceId: 'a1a1a1a1-a1a1-4a1a-8a1a-a1a1a1a1a1a1',
      })
      expect(result.newLogicalDeviceId).toBe('e1e1e1e1-e1e1-4e1e-8e1e-e1e1e1e1e1e1')
    })
  })

  describe('logicalDevicePagedResultSchema', () => {
    it('parses a valid paged result', () => {
      const result = logicalDevicePagedResultSchema.parse({
        items: [],
        totalCount: 0,
        pageIndex: 0,
        pageSize: 20,
        totalPages: 0,
      })
      expect(result.items).toHaveLength(0)
      expect(result.totalCount).toBe(0)
    })
  })

  describe('capabilityAvailabilityDescriptorSchema', () => {
    const outletDescriptor = {
      deviceType: CanonicalDeviceType.Outlet,
      capabilities: [
        { key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels' },
        { key: 'outlet.power.power', kind: CapabilityKind.Number, controllable: false, label: 'Power', unit: 'watt' },
        { key: 'outlet.power.energy', kind: CapabilityKind.Number, controllable: false, label: 'Energy', unit: 'watt_hour', min: 0 },
      ],
    }

    it('parses a representative descriptor and narrows the discriminated union by kind', () => {
      const result = capabilityAvailabilityDescriptorSchema.parse(outletDescriptor)
      expect(result.deviceType).toBe(CanonicalDeviceType.Outlet)
      expect(result.capabilities).toHaveLength(3)

      const power = result.capabilities[1]
      expect(power.kind).toBe(CapabilityKind.Number)
      if (power.kind === CapabilityKind.Number) {
        expect(power.unit).toBe('watt')
      }
    })

    it('parses an Enum capability with the instance-narrowed allowed-token subset', () => {
      const result = capabilityAvailabilityDescriptorSchema.parse({
        deviceType: CanonicalDeviceType.Lock,
        capabilities: [
          { key: 'lock.lockState', kind: CapabilityKind.Enum, controllable: true, label: 'Lock state', allowedTokens: ['locked', 'unlocked'] },
        ],
      })
      const lockState = result.capabilities[0]
      expect(lockState.kind).toBe(CapabilityKind.Enum)
      if (lockState.kind === CapabilityKind.Enum) {
        expect(lockState.allowedTokens).toEqual(['locked', 'unlocked'])
      }
    })

    it('rejects a capability with an unknown kind (out-of-range discriminator)', () => {
      expect(() =>
        capabilityAvailabilityDescriptorSchema.parse({
          deviceType: CanonicalDeviceType.Switch,
          capabilities: [
            { key: 'switch.channels', kind: 'NotAKind', controllable: true, label: 'Channels' },
          ],
        }),
      ).toThrow()
    })

    it('rejects a capability missing a required base field (no label)', () => {
      expect(() =>
        capabilityAvailabilityDescriptorSchema.parse({
          deviceType: CanonicalDeviceType.Switch,
          capabilities: [
            { key: 'switch.backlight', kind: CapabilityKind.Toggle, controllable: true },
          ],
        }),
      ).toThrow()
    })

    it('rejects an Enum capability whose allowedTokens are not strings', () => {
      expect(() =>
        capabilityAvailabilityDescriptorSchema.parse({
          deviceType: CanonicalDeviceType.Lock,
          capabilities: [
            { key: 'lock.lockState', kind: CapabilityKind.Enum, controllable: true, label: 'Lock state', allowedTokens: [1, 2] },
          ],
        }),
      ).toThrow()
    })
  })
})
