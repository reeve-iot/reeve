import type { RequestedPermission } from '../../contracts/generated/plugins'

export interface GrantSelection {
  grantedCodes: string[]
  grantedDeviceTypes: string[]
  grantedHosts: string[]
}

export function defaultGrantedCodes(requested: RequestedPermission[]): string[] {
  return requested.filter((r) => r.required).map((r) => r.code)
}

export function additionalUpdateAsks(
  latestRequestedPermissions: RequestedPermission[],
  latestRequestedDeviceTypes: string[],
  latestRequestedHosts: string[],
  currentGrantedCodes: string[],
  currentGrantedDeviceTypes: string[],
  currentGrantedHosts: string[],
  previouslyDeclaredCodes: string[],
): { permissions: RequestedPermission[]; deviceTypes: string[]; hosts: string[] } {
  const grantedCodes = new Set(currentGrantedCodes)
  const declaredCodes = new Set(previouslyDeclaredCodes)
  const grantedTypes = new Set(currentGrantedDeviceTypes)
  const grantedHostsLower = new Set(currentGrantedHosts.map((h) => h.toLowerCase()))
  return {
    permissions: latestRequestedPermissions.filter(
      (p) => !grantedCodes.has(p.code) && (p.required || !declaredCodes.has(p.code)),
    ),
    deviceTypes: latestRequestedDeviceTypes.filter((t) => !grantedTypes.has(t)),
    hosts: latestRequestedHosts.filter((h) => !grantedHostsLower.has(h.toLowerCase())),
  }
}

export function mergeUpdateGrant(
  currentGrantedCodes: string[],
  currentGrantedDeviceTypes: string[],
  currentGrantedHosts: string[],
  chosen: GrantSelection,
  latestRequestedCodes?: string[],
  latestRequestedDeviceTypes?: string[],
  latestRequestedHosts?: string[],
): GrantSelection {
  const mergedCodes = Array.from(new Set([...currentGrantedCodes, ...chosen.grantedCodes]))
  const mergedTypes = Array.from(new Set([...currentGrantedDeviceTypes, ...chosen.grantedDeviceTypes]))

  const mergedHostsLower = Array.from(
    new Set([...currentGrantedHosts, ...chosen.grantedHosts].map((h) => h.toLowerCase())),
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
