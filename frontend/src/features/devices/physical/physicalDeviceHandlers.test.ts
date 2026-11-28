import { describe, expect, it } from 'vitest'
import { apiClient } from '../../../lib/api'
import { CanonicalDeviceType, canonicalToggle } from '../../../contracts/capabilityAvailability'
import { testIds } from '../../../test/fixtures'

describe('physical device MSW handlers round-trip the contracts', () => {
  it('list() parses, and the two kitchen rows are one logical device seen twice', async () => {
    const sources = await apiClient.physicalDevices.list()

    const kitchen = sources.filter((source) => source.logicalDeviceId === testIds.logicalKitchenLight)
    expect(kitchen).toHaveLength(2)

    const [active, standby] = [
      kitchen.find((source) => source.isActiveSource)!,
      kitchen.find((source) => !source.isActiveSource)!,
    ]

    expect(standby.logicalDeviceDisplayName).toBe(active.logicalDeviceDisplayName)
    expect(standby.roomId).toBe(active.roomId)
    expect(standby.roomName).toBe(active.roomName)

    expect(standby.deviceSourceId).not.toBe(active.deviceSourceId)
    expect(standby.externalId).not.toBe(active.externalId)
    expect(standby.displayName).not.toBe(active.displayName)
    expect(standby.priority).not.toBe(active.priority)
    expect([active.health, standby.health]).toEqual(['Online', 'Degraded'])
    expect(standby.canonicalState).not.toEqual(active.canonicalState)
  })

  it('get() parses every source in the fixture', async () => {
    for (const sourceId of [
      testIds.sourceKitchenZ2m,
      testIds.sourceKitchenGh,
      testIds.sourceHallZ2m,
      testIds.sourceGarageCamera,
    ]) {
      const detail = await apiClient.physicalDevices.get(sourceId)
      expect(detail.deviceSourceId).toBe(sourceId)
    }
  })

  it('get() rejects for an unknown source', async () => {
    await expect(apiClient.physicalDevices.get('00000000-0000-4000-8000-0000000000ff')).rejects.toThrow()
  })

  it('rename() writes the new label back into state, so a later list() reflects it', async () => {
    const renamed = await apiClient.physicalDevices.rename(testIds.sourceKitchenZ2m, '  Ceiling feed  ')
    expect(renamed.friendlyName).toBe('Ceiling feed')
    expect(renamed.displayName).toBe('Ceiling feed')

    const sources = await apiClient.physicalDevices.list()
    const row = sources.find((source) => source.deviceSourceId === testIds.sourceKitchenZ2m)
    expect(row?.displayName).toBe('Ceiling feed')
  })

  it('rename(null) clears the override and falls back down the display-name chain', async () => {
    const cleared = await apiClient.physicalDevices.rename(testIds.sourceKitchenGh, '   ')
    expect(cleared.friendlyName).toBeNull()
    expect(cleared.displayName).toBe(cleared.reportedName)

    const camera = await apiClient.physicalDevices.rename(testIds.sourceGarageCamera, null)
    expect(camera.reportedName).toBeNull()
    expect(camera.displayName).toBe(camera.externalId)
  })

  it('remove() reports the cascade only when the source was the logical device last one', async () => {
    const first = await apiClient.physicalDevices.remove(testIds.sourceKitchenZ2m)
    expect(first.removedSourceId).toBe(testIds.sourceKitchenZ2m)
    expect(first.removedLogicalDeviceId).toBeNull()

    const second = await apiClient.physicalDevices.remove(testIds.sourceKitchenGh)
    expect(second.removedLogicalDeviceId).toBe(testIds.logicalKitchenLight)

    const remaining = await apiClient.physicalDevices.list()
    expect(remaining.some((source) => source.logicalDeviceId === testIds.logicalKitchenLight)).toBe(false)
  })

  it('remove() cascades immediately for a single-source device', async () => {
    const removed = await apiClient.physicalDevices.remove(testIds.sourceHallZ2m)
    expect(removed.removedLogicalDeviceId).toBe(testIds.logicalHallSensor)
  })

  it('a source-targeted command returns a parseable DeviceCommandResponse', async () => {
    const response = await apiClient.physicalDevices.sendCanonicalCommand(testIds.sourceKitchenGh, {
      deviceType: CanonicalDeviceType.Light,
      values: [canonicalToggle('light.isOn', true)],
    })

    expect(response.status).toBe('Accepted')
    expect(response.deviceId).toBe(testIds.logicalKitchenLight)
  })

  it('a source-targeted raw write returns a parseable DeviceCommandResponse', async () => {
    const response = await apiClient.physicalDevices.setRawProperties(testIds.sourceKitchenZ2m, {
      properties: { state: 'ON' },
    })

    expect(response.status).toBe('Accepted')
  })

  it('the camera stream-info route has a handler, keyed by the LOGICAL device id', async () => {
    const info = await apiClient.devices.getCameraStreamInfo(testIds.logicalGarageCamera)

    expect(info.snapshot).toContain(testIds.logicalGarageCamera)
    expect(info.snapshot?.startsWith('/api/')).toBe(true)
    expect(info.maxViewers).toBeGreaterThan(0)
  })
})
