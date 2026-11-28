import {
  canonicalCapabilityCatalog,
  type CanonicalCapabilityDescriptor,
  type CapabilityRole,
} from '../../contracts/generated/canonicalDevices'

export type { CapabilityRole }

const catalog: Record<string, readonly CanonicalCapabilityDescriptor[]> = canonicalCapabilityCatalog

const declaredRoleByKey: ReadonlyMap<string, CapabilityRole> = (() => {
  const map = new Map<string, CapabilityRole>()
  for (const descriptors of Object.values(catalog)) {
    for (const descriptor of descriptors) {
      if (descriptor.role && !map.has(descriptor.key)) map.set(descriptor.key, descriptor.role)
    }
  }
  return map
})()

const catalogueKeys: ReadonlySet<string> = new Set(
  Object.values(catalog).flatMap((descriptors) => descriptors.map((descriptor) => descriptor.key)),
)

const labelByKey: ReadonlyMap<string, string> = new Map(
  Object.values(catalog).flatMap((descriptors) => descriptors.map((descriptor) => [descriptor.key, descriptor.label] as const)).reverse(),
)

export function catalogueCapabilityLabel(key: string): string | undefined {
  return labelByKey.get(key)
}

export function isCatalogueCapability(key: string): boolean {
  return catalogueKeys.has(key)
}

export function declaredCapabilityRole(key: string): CapabilityRole | undefined {
  return declaredRoleByKey.get(key)
}

export function capabilityRole(key: string, controllable = false): CapabilityRole {
  return declaredRoleByKey.get(key) ?? (controllable ? 'Control' : 'Reading')
}

export function isDiagnosticCapability(key: string): boolean {
  return declaredRoleByKey.get(key) === 'Diagnostic'
}

export function isSettingCapability(key: string): boolean {
  return declaredRoleByKey.get(key) === 'Setting'
}
