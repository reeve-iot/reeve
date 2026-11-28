import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import type { PhysicalDeviceDetailResponse, PhysicalDeviceSummaryResponse } from '../../../contracts/physicalDevices'

export function toControlPanelDevice(source: PhysicalDeviceDetailResponse): TypedDeviceDetail
export function toControlPanelDevice(source: PhysicalDeviceSummaryResponse): TypedDeviceSummary
export function toControlPanelDevice(
  source: PhysicalDeviceSummaryResponse | PhysicalDeviceDetailResponse,
): TypedDeviceSummary | TypedDeviceDetail {
  const base: TypedDeviceSummary = {
    id: source.deviceSourceId,
    sourceId: source.externalId,
    friendlyName: source.displayName,
    deviceType: source.deviceType,
    availability: toAvailability(source.health),
    roomId: source.roomId ?? null,
    roomName: source.roomName ?? null,
    capturedAtUtc: source.capturedAtUtc ?? null,
    lastSeenAtUtc: source.lastSeenAtUtc,
    freshness: source.freshness,
    isControllable: 'capabilities' in source ? source.capabilities.some((c) => c.isControllable) : true,
    effectiveAccess: source.effectiveAccess,
    unmappedProperties: 'unmappedProperties' in source ? source.unmappedProperties : [],
    availabilityDescriptor: source.availabilityDescriptor,
    canonicalState: source.canonicalState,
    pluginTypeId: source.pluginTypeId,
    pluginDisplayName: source.pluginDisplayName,
    locationSubject: null,
  }

  if (!isDetail(source)) return base

  return {
    ...base,
    state: source.state ?? null,
    capabilities: source.capabilities,
    recentCommands: source.recentCommands,
  }
}

function toAvailability(health: string): string {
  return health.trim().toLowerCase() === 'offline' ? 'offline' : 'online'
}

function isDetail(source: PhysicalDeviceSummaryResponse | PhysicalDeviceDetailResponse): source is PhysicalDeviceDetailResponse {
  return 'recentCommands' in source
}
