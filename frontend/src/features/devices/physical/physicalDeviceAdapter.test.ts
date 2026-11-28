import { describe, expect, it } from 'vitest'
import { physicalDeviceDetailsFixture, physicalDevicesFixture, testIds } from '../../../test/fixtures'
import type { PhysicalDeviceSummaryResponse } from '../../../contracts/physicalDevices'
import { toControlPanelDevice } from './physicalDeviceAdapter'

const kitchenZ2m = physicalDevicesFixture[0]
const kitchenGh = physicalDevicesFixture[1]
const hallDetail = physicalDeviceDetailsFixture[testIds.sourceHallZ2m]
const kitchenZ2mDetail = physicalDeviceDetailsFixture[testIds.sourceKitchenZ2m]

describe('toControlPanelDevice — identity', () => {
  it('sets `id` to the DEVICE SOURCE id, not the logical device id', () => {
    expect(toControlPanelDevice(kitchenZ2m).id).toBe(testIds.sourceKitchenZ2m)
    expect(toControlPanelDevice(kitchenZ2m).id).not.toBe(kitchenZ2m.logicalDeviceId)

    expect(toControlPanelDevice(kitchenGh).id).toBe(testIds.sourceKitchenGh)
    expect(toControlPanelDevice(kitchenZ2m).id).not.toBe(toControlPanelDevice(kitchenGh).id)
  })

  it('sets `sourceId` to this feed\'s external id', () => {
    expect(toControlPanelDevice(kitchenZ2m).sourceId).toBe(kitchenZ2m.externalId)
  })

  it('labels the controls with `displayName`, so a renamed source shows its override', () => {
    expect(toControlPanelDevice(kitchenZ2m).friendlyName).toBe('Kitchen Light Zigbee')
    expect(toControlPanelDevice(kitchenGh).friendlyName).toBe('Kitchen Light Cloud')
    expect(toControlPanelDevice(kitchenZ2m).friendlyName).not.toBe(kitchenZ2m.logicalDeviceDisplayName)
  })
})

describe('toControlPanelDevice — health becomes availability', () => {
  function withHealth(health: string): PhysicalDeviceSummaryResponse {
    return { ...kitchenZ2m, health }
  }

  it('maps Offline to `offline`, which is what makes the panel dim', () => {
    expect(toControlPanelDevice(withHealth('Offline')).availability).toBe('offline')
  })

  it('maps Online AND Degraded to `online`', () => {
    expect(toControlPanelDevice(withHealth('Online')).availability).toBe('online')
    expect(toControlPanelDevice(withHealth('Degraded')).availability).toBe('online')
    expect(toControlPanelDevice(withHealth('Degraded')).availability).not.toBe('offline')
  })

  it('treats an unfamiliar health value as online rather than unreachable', () => {
    expect(toControlPanelDevice(withHealth('SomethingNew')).availability).toBe('online')
  })
})

describe('toControlPanelDevice — totality', () => {
  it('gives a summary `unmappedProperties: []`, never undefined', () => {
    expect(toControlPanelDevice(kitchenZ2m).unmappedProperties).toEqual([])
  })

  it('carries a detail\'s own unmapped properties, state and commands', () => {
    const adapted = toControlPanelDevice(hallDetail)

    expect(adapted.unmappedProperties).toEqual(hallDetail.unmappedProperties)
    expect(adapted.unmappedProperties).toHaveLength(1)
    expect(adapted.state).toEqual(hallDetail.state)
    expect(adapted.recentCommands).toEqual(hallDetail.recentCommands)
    expect(adapted.capabilities).toEqual(hallDetail.capabilities)
  })

  it('supplies every property the panel tree reads off `device`', () => {
    const adapted = toControlPanelDevice(kitchenZ2mDetail)
    for (const key of [
      'id',
      'friendlyName',
      'deviceType',
      'availability',
      'effectiveAccess',
      'unmappedProperties',
      'locationSubject',
      'canonicalState',
      'availabilityDescriptor',
    ]) {
      expect(adapted).toHaveProperty(key)
    }

    expect(adapted.deviceType).toBe('Light')
    expect(adapted.effectiveAccess).toEqual(kitchenZ2mDetail.effectiveAccess)
    expect(adapted.canonicalState).toEqual(kitchenZ2mDetail.canonicalState)
    expect(adapted.availabilityDescriptor).toEqual(kitchenZ2mDetail.availabilityDescriptor)
  })

  it('leaves `locationSubject` null, so the physical panel never renders a presence map', () => {
    expect(toControlPanelDevice(kitchenZ2m).locationSubject).toBeNull()
    expect(toControlPanelDevice(kitchenZ2mDetail).locationSubject).toBeNull()
  })

  it('coalesces the nullish mirror fields to null rather than leaving them undefined', () => {
    const camera = physicalDevicesFixture[3]
    const adapted = toControlPanelDevice(camera)

    expect(adapted.roomId).toBeNull()
    expect(adapted.roomName).toBeNull()

    const stateless = toControlPanelDevice({ ...kitchenZ2mDetail, state: undefined, capturedAtUtc: undefined })
    expect(stateless.state).toBeNull()
    expect(stateless.capturedAtUtc).toBeNull()
  })

  it('derives `isControllable` — a detail from its capabilities, a summary as true', () => {
    expect(toControlPanelDevice(kitchenZ2mDetail).isControllable).toBe(true)
    expect(toControlPanelDevice(hallDetail).isControllable).toBe(false)
    expect(toControlPanelDevice(kitchenZ2m).isControllable).toBe(true)
  })
})
