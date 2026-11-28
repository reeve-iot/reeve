import { createContext, useContext } from 'react'
import type { QueryKey } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { CanonicalDeviceCommandRequest } from '../../contracts/capabilityAvailability'
import { criticalItemsOfCommand, criticalItemsOfValues, type CriticalScope } from './critical/criticalCommand'
import { confirmCriticalCommand } from './critical/criticalConfirmation'
import { countingFailures } from './commandFailures'

export interface DeviceCommandTarget {
  layer: 'logical' | 'physical'
  sendCanonicalCommand: (deviceId: string, payload: CanonicalDeviceCommandRequest) => Promise<unknown>
  sendCanonicalCommandByValue: (deviceId: string, payload: { values: Record<string, unknown> }) => Promise<unknown>
  setRawProperties: (deviceId: string, payload: { properties: Record<string, unknown> }) => Promise<unknown>
  invalidateKeyFor: (deviceId: string) => QueryKey
  renameChannel: (deviceId: string, channelKey: string, name: string | null) => Promise<unknown>
  logicalDeviceId: string | null
}

const logicalTarget: DeviceCommandTarget = {
  layer: 'logical',
  sendCanonicalCommand: countingFailures((id, payload) => apiClient.devices.sendCanonicalCommand(id, payload)),
  sendCanonicalCommandByValue: countingFailures((id, payload) => apiClient.devices.sendCanonicalCommandByValue(id, payload)),
  setRawProperties: countingFailures((id, payload) => apiClient.devices.setRawProperties(id, payload)),
  invalidateKeyFor: (id) => queryKeys.typedDevice(id),
  renameChannel: async (id, channelKey, name) => {
    const logical = await apiClient.logicalDevices.get(id)
    return apiClient.devices.updateMetadata(id, { friendlyName: logical.friendlyName, capabilityFriendlyNames: { [channelKey]: name } })
  },
  logicalDeviceId: null,
}

const physicalTarget: DeviceCommandTarget = {
  layer: 'physical',
  sendCanonicalCommand: countingFailures((id, payload) => apiClient.physicalDevices.sendCanonicalCommand(id, payload)),
  sendCanonicalCommandByValue: countingFailures((id, payload) => apiClient.physicalDevices.sendCanonicalCommandByValue(id, payload)),
  setRawProperties: countingFailures((id, payload) => apiClient.physicalDevices.setRawProperties(id, payload)),
  invalidateKeyFor: (id) => queryKeys.physicalDevice(id),
  renameChannel: (id, channelKey, name) => apiClient.physicalDevices.renameChannels(id, { [channelKey]: name }),
  logicalDeviceId: null,
}

export function resolveDeviceCommandTarget(
  layer: 'logical' | 'physical',
  logicalDeviceId: string | null,
  critical: CriticalScope | null = null,
): DeviceCommandTarget {
  const base = { ...(layer === 'physical' ? physicalTarget : logicalTarget), logicalDeviceId }
  if (critical === null) return base
  return {
    ...base,
    sendCanonicalCommand: async (id, payload) => {
      await confirmCriticalCommand(criticalItemsOfCommand(id, critical, payload.values))
      return base.sendCanonicalCommand(id, payload)
    },
    sendCanonicalCommandByValue: async (id, payload) => {
      await confirmCriticalCommand(criticalItemsOfValues(id, critical, payload.values))
      return base.sendCanonicalCommandByValue(id, payload)
    },
  }
}

export const DeviceCommandTargetContext = createContext<DeviceCommandTarget>(logicalTarget)

export function useDeviceCommandTarget(): DeviceCommandTarget {
  return useContext(DeviceCommandTargetContext)
}
