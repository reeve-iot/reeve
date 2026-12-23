import type { RequestedPermission } from './generated/plugins'

const PLUGIN_SIGNING_KEY_STATES = ['NotConfigured', 'Proposed', 'Pinned', 'RotationProposed'] as const

export type PluginSigningKeyState = (typeof PLUGIN_SIGNING_KEY_STATES)[number]

export function pluginSigningKeyState(value: string | undefined): PluginSigningKeyState {
  return PLUGIN_SIGNING_KEY_STATES.find((state) => state === value) ?? 'NotConfigured'
}

export type PluginRepositoryProvider = 'GitHub' | 'GitLab' | 'Oci'

export interface PluginManifest {
  pluginTypeId: string
  version: string
  displayName: string
  dllAssetName?: string
  executable?: string
  sha256: string
  signature?: string
  capabilities?: string[]
  minSdkVersion?: string
  builds?: Array<{ minSdkVersion?: string; runtimeIdentifier?: string }>
  permissions?: Array<string | { code: string; required?: boolean }>
  deviceTypes?: string[]
  hosts?: string[]
  [key: string]: unknown
}

export function manifestPlatforms(manifest: PluginManifest | null): string[] {
  return (manifest?.builds ?? [])
    .map((build) => build.runtimeIdentifier)
    .filter((platform): platform is string => typeof platform === 'string')
}

function sdkVersionParts(version: string): number[] {
  return version.split(/[-+]/)[0].split('.').map((part) => Number.parseInt(part, 10) || 0)
}

function compareSdkVersions(left: string, right: string): number {
  const a = sdkVersionParts(left)
  const b = sdkVersionParts(right)
  for (let index = 0; index < Math.max(a.length, b.length); index += 1) {
    const difference = (a[index] ?? 0) - (b[index] ?? 0)
    if (difference !== 0) return difference
  }
  return 0
}

export function manifestSdkFloor(manifest: PluginManifest | null): string | null {
  if (!manifest) return null
  if (manifest.minSdkVersion) return manifest.minSdkVersion
  const floors = (manifest.builds ?? []).map((build) => build.minSdkVersion).filter((floor): floor is string => !!floor)
  const [first, ...rest] = floors
  if (first === undefined) return null
  return rest.reduce((lowest, floor) => (compareSdkVersions(floor, lowest) < 0 ? floor : lowest), first)
}

export function manifestRequestedPermissions(manifest: PluginManifest | null): RequestedPermission[] {
  const raw = manifest?.permissions
  if (!Array.isArray(raw)) return []
  return raw
    .map((p): RequestedPermission | null =>
      typeof p === 'string'
        ? { code: p, required: false }
        : p && typeof p.code === 'string'
          ? { code: p.code, required: p.required === true }
          : null,
    )
    .filter((p): p is RequestedPermission => p !== null)
}

export function manifestRequestedDeviceTypes(manifest: PluginManifest | null): string[] {
  return Array.isArray(manifest?.deviceTypes) ? manifest!.deviceTypes.filter((t) => typeof t === 'string') : []
}

export function manifestRequestedHosts(manifest: PluginManifest | null): string[] {
  return Array.isArray(manifest?.hosts) ? manifest!.hosts.filter((h) => typeof h === 'string') : []
}
