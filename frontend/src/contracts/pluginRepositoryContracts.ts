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
  loader?: 'native' | 'wasm'
  moduleAssetName?: string
  abiVersion?: string
  sha256: string
  signature?: string
  capabilities?: string[]
  minBackendVersion?: string
  permissions?: Array<string | { code: string; required?: boolean }>
  deviceTypes?: string[]
  hosts?: string[]
  [key: string]: unknown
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
