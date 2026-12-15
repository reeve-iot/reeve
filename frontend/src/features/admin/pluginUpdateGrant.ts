import type { RequestedPermission } from '../../contracts/generated/plugins'

const ANY_HOST = '*'

export interface GrantSelection {
  grantedCodes: string[]
  grantedDeviceTypes: string[]
  grantedHosts: string[]
}

export interface InstalledRequests {
  codes: string[]
  deviceTypes: string[]
  hosts: string[]
}

export function additionalUpdateAsks(
  latestRequestedPermissions: RequestedPermission[],
  latestRequestedDeviceTypes: string[],
  latestRequestedHosts: string[],
  currentGrantedCodes: string[],
  currentGrantedDeviceTypes: string[],
  currentGrantedHosts: string[],
  installed: InstalledRequests,
  allDeviceTypesGranted = false,
): { permissions: RequestedPermission[]; deviceTypes: string[]; hosts: string[] } {
  const grantedCodes = new Set(currentGrantedCodes)
  const grantedTypes = new Set(currentGrantedDeviceTypes)
  const grantedHostsLower = new Set(currentGrantedHosts.map((h) => h.toLowerCase()))
  const installedCodes = new Set(installed.codes)
  const installedTypes = new Set(installed.deviceTypes)
  const installedHostsLower = new Set(installed.hosts.map((h) => h.toLowerCase()))
  const allHostsGranted = currentGrantedHosts.includes(ANY_HOST)
  return {
    permissions: latestRequestedPermissions.filter(
      (p) => !grantedCodes.has(p.code) && (p.required || !installedCodes.has(p.code)),
    ),
    deviceTypes: allDeviceTypesGranted
      ? []
      : latestRequestedDeviceTypes.filter((t) => !grantedTypes.has(t) && !installedTypes.has(t)),
    hosts: allHostsGranted
      ? []
      : latestRequestedHosts.filter(
          (h) => !grantedHostsLower.has(h.toLowerCase()) && !installedHostsLower.has(h.toLowerCase()),
        ),
  }
}

export function declinedOptionalPermissions(
  latestRequestedPermissions: RequestedPermission[],
  currentGrantedCodes: string[],
  installedRequestedCodes: string[],
): string[] {
  const granted = new Set(currentGrantedCodes)
  const installed = new Set(installedRequestedCodes)
  return latestRequestedPermissions
    .filter((p) => !p.required && installed.has(p.code) && !granted.has(p.code))
    .map((p) => p.code)
}

export function mergeUpdateGrant(
  currentGrantedCodes: string[],
  currentGrantedDeviceTypes: string[],
  currentGrantedHosts: string[],
  chosen: GrantSelection,
  latestRequestedCodes?: string[],
  latestRequestedDeviceTypes?: string[],
  latestRequestedHosts?: string[],
  allDeviceTypesGranted = false,
): GrantSelection {
  const mergedCodes = Array.from(new Set([...currentGrantedCodes, ...chosen.grantedCodes]))
  const mergedTypes = Array.from(new Set([
    ...currentGrantedDeviceTypes,
    ...chosen.grantedDeviceTypes,
    ...(allDeviceTypesGranted ? (latestRequestedDeviceTypes ?? []) : []),
  ]))

  const coveredHosts = currentGrantedHosts.includes(ANY_HOST) ? (latestRequestedHosts ?? []) : []
  const mergedHostsLower = Array.from(
    new Set([...currentGrantedHosts, ...chosen.grantedHosts, ...coveredHosts].map((h) => h.toLowerCase())),
  )

  const clampedCodes = latestRequestedCodes !== undefined
    ? mergedCodes.filter((c) => latestRequestedCodes.includes(c))
    : mergedCodes

  const clampedTypes = latestRequestedDeviceTypes !== undefined
    ? mergedTypes.filter((t) => latestRequestedDeviceTypes.includes(t))
    : mergedTypes

  let clampedHosts: string[]
  if (latestRequestedHosts !== undefined) {
    const requestedHostsLower = new Set(latestRequestedHosts.map((h) => h.toLowerCase()))
    clampedHosts = mergedHostsLower.filter((h) => requestedHostsLower.has(h))
  } else {
    clampedHosts = mergedHostsLower
  }

  return {
    grantedCodes: clampedCodes,
    grantedDeviceTypes: clampedTypes,
    grantedHosts: clampedHosts,
  }
}
