import { describe, expect, it } from 'vitest'

import {
  canonicalCapabilityCatalog,
  type CanonicalCapabilityDescriptor,
} from '../../contracts/generated/canonicalDevices'
import {
  capabilityRole,
  declaredCapabilityRole,
  isDiagnosticCapability,
  isSettingCapability,
} from './capabilityRole'

const everyDescriptor: readonly CanonicalCapabilityDescriptor[] = Object.values(
  canonicalCapabilityCatalog as Record<string, readonly CanonicalCapabilityDescriptor[]>,
).flat()

describe('capabilityRole', () => {
  it('answers with the role the catalogue declares, whether or not the instance is controllable', () => {
    const declared = everyDescriptor.filter((d) => d.role !== undefined)
    expect(declared.length).toBeGreaterThan(0)

    for (const descriptor of declared) {
      expect(capabilityRole(descriptor.key, true), descriptor.key).toBe(descriptor.role)
      expect(capabilityRole(descriptor.key, false), descriptor.key).toBe(descriptor.role)
    }
  })

  it('tiers a key without a declared role by whether it can be commanded', () => {
    const undeclared = everyDescriptor.find((d) => d.role === undefined && d.kind === 'Number')!

    expect(declaredCapabilityRole(undeclared.key)).toBeUndefined()
    expect(capabilityRole(undeclared.key, true)).toBe('Control')
    expect(capabilityRole(undeclared.key, false)).toBe('Reading')
    expect(capabilityRole(undeclared.key)).toBe('Reading')
  })

  it('tiers a key the catalogue does not know the same way', () => {
    expect(capabilityRole('vendor.unlisted', true)).toBe('Control')
    expect(capabilityRole('vendor.unlisted', false)).toBe('Reading')
    expect(isDiagnosticCapability('vendor.unlisted')).toBe(false)
    expect(isSettingCapability('vendor.unlisted')).toBe(false)
  })

  it('agrees with the predicates', () => {
    for (const descriptor of everyDescriptor) {
      expect(isDiagnosticCapability(descriptor.key), descriptor.key).toBe(descriptor.role === 'Diagnostic')
      expect(isSettingCapability(descriptor.key), descriptor.key).toBe(descriptor.role === 'Setting')
    }
  })
})
