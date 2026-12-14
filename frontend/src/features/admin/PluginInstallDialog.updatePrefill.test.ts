import { describe, expect, it } from 'vitest'
import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'
import {
  RESERVED_UPDATE_PREFILL_PARAMETER_NAMES,
  computeUpdatePrefillParameters,
  computeUpdatePrefillProvider,
  manifestDeclaredParameterNames,
  toWorkloadProviderName,
} from './pluginUpdatePrefill'

function manifest(workloads: Array<{ id: string; parameters?: Array<{ name: string; type?: string }> }>): PluginManifest {
  return {
    pluginTypeId: 'matter',
    version: '2.11.0',
    displayName: 'Matter',
    deployment: { schemaVersion: 1, workloads },
  } as unknown as PluginManifest
}

describe('manifestDeclaredParameterNames', () => {
  it('collects declared parameter names across every workload', () => {
    const m = manifest([
      { id: 'matter-adapter', parameters: [{ name: 'radioTcpEndpoint' }, { name: 'backboneSubnet' }] },
      { id: 'sidecar', parameters: [{ name: 'logLevel' }] },
    ])
    expect(manifestDeclaredParameterNames(m)).toEqual(['radioTcpEndpoint', 'backboneSubnet', 'logLevel'])
  })

  it('returns [] for a non-deployment / malformed manifest', () => {
    expect(manifestDeclaredParameterNames(null)).toEqual([])
    expect(manifestDeclaredParameterNames({ pluginTypeId: 'x' } as unknown as PluginManifest)).toEqual([])
  })
})

describe('computeUpdatePrefillParameters', () => {
  it("prefills the current values for the Matter adapter's declared Thread parameters", () => {
    const m = manifest([
      {
        id: 'matter-adapter',
        parameters: [{ name: 'radioTcpEndpoint' }, { name: 'backboneSubnet' }, { name: 'attestationMode' }],
      },
    ])
    const instances = [
      {
        resolvedParameters: {
          radioTcpEndpoint: '192.0.2.51:6638',
          backboneSubnet: '192.0.2.0/24',
          attestationMode: 'test',
        },
      },
    ]

    expect(computeUpdatePrefillParameters(m, instances)).toEqual({
      radioTcpEndpoint: '192.0.2.51:6638',
      backboneSubnet: '192.0.2.0/24',
      attestationMode: 'test',
    })
  })

  it('drops reserved install-time keys (existingClaim.*, volumeSize.*) that are not declared parameters', () => {
    const m = manifest([{ id: 'w', parameters: [{ name: 'host' }] }])
    const instances = [
      {
        resolvedParameters: {
          host: 'db.internal',
          'existingClaim.state': 'reeve-wl-w-state-abc12345',
          'volumeSize.state': '2Gi',
        },
      },
    ]

    const prefill = computeUpdatePrefillParameters(m, instances)
    expect(prefill).toEqual({ host: 'db.internal' })
    expect(prefill).not.toHaveProperty('existingClaim.state')
    expect(prefill).not.toHaveProperty('volumeSize.state')
  })

  it('unions declared values across multiple workloads', () => {
    const m = manifest([
      { id: 'a', parameters: [{ name: 'devicePath' }] },
      { id: 'b', parameters: [{ name: 'theme' }] },
    ])
    const instances = [
      { resolvedParameters: { devicePath: '/dev/ttyUSB0' } },
      { resolvedParameters: { theme: 'dark' } },
    ]

    expect(computeUpdatePrefillParameters(m, instances)).toEqual({ devicePath: '/dev/ttyUSB0', theme: 'dark' })
  })

  it('omits a parameter when workloads disagree and keeps an agreeing neighbour', () => {
    const m = manifest([{ id: 'w', parameters: [{ name: 'host' }, { name: 'port' }] }])
    expect(computeUpdatePrefillParameters(m, [
      { resolvedParameters: { host: 'one', port: '8123' } },
      { resolvedParameters: { host: 'two', port: '8123' } },
    ])).toEqual({ port: '8123' })
  })

  it('keeps agreeing values, including masked secrets', () => {
    const m = manifest([{ id: 'w', parameters: [{ name: 'host' }, { name: 'token' }] }])
    expect(computeUpdatePrefillParameters(m, [
      { resolvedParameters: { host: 'db', token: '***' } },
      { resolvedParameters: { host: 'db', token: '***' } },
    ])).toEqual({ host: 'db', token: '***' })
  })

  it('treats null and a value as a disagreement', () => {
    const m = manifest([{ id: 'w', parameters: [{ name: 'host' }] }])
    expect(computeUpdatePrefillParameters(m, [
      { resolvedParameters: { host: null } },
      { resolvedParameters: { host: 'db' } },
    ])).toEqual({})
  })

  it('omits both network keys when workloads disagree on either member', () => {
    const m = manifest([{ id: 'w', parameters: [] }])
    expect(computeUpdatePrefillParameters(m, [
      { resolvedParameters: { 'network.mode': 'operatorNetwork', 'network.attachments': 'lan-a' } },
      { resolvedParameters: { 'network.mode': 'hostNetwork', 'network.attachments': 'lan-a' } },
    ])).toEqual({})
  })

  it('omits both network keys when only attachments disagree', () => {
    const m = manifest([{ id: 'w', parameters: [] }])
    expect(computeUpdatePrefillParameters(m, [
      { resolvedParameters: { 'network.mode': 'operatorNetwork', 'network.attachments': 'lan-a' } },
      { resolvedParameters: { 'network.mode': 'operatorNetwork', 'network.attachments': 'lan-b' } },
    ])).toEqual({})
  })

  it('omits a disagreeing user namespace value', () => {
    const m = manifest([{ id: 'w', parameters: [] }])
    expect(computeUpdatePrefillParameters(m, [
      { provider: 'Kubernetes', resolvedParameters: { 'security.userNamespace': 'true' } },
      { provider: 'Kubernetes', resolvedParameters: { 'security.userNamespace': 'false' } },
    ])).toEqual({})
  })

  it('passes a masked "***" password through (the backend un-masks it against the stored secret)', () => {
    const m = manifest([{ id: 'w', parameters: [{ name: 'apiToken', type: 'password' }, { name: 'host' }] }])
    const instances = [{ resolvedParameters: { apiToken: '***', host: 'db.internal' } }]

    expect(computeUpdatePrefillParameters(m, instances)).toEqual({ apiToken: '***', host: 'db.internal' })
  })

  it('retains the reserved network keys the manifest can never declare (network.mode + network.attachments)', () => {
    const m = manifest([{ id: 'matter-adapter', parameters: [{ name: 'logLevel' }] }])
    const instances = [
      {
        resolvedParameters: {
          logLevel: 'debug',
          'network.mode': 'operatorNetwork',
          'network.attachments': 'iot-macvlan',
        },
      },
    ]

    const prefill = computeUpdatePrefillParameters(m, instances)

    expect(prefill).toEqual({
      logLevel: 'debug',
      'network.mode': 'operatorNetwork',
      'network.attachments': 'iot-macvlan',
    })
  })

  it('retains the two reserved network keys as a PAIR, not just the mode', () => {
    const m = manifest([{ id: 'matter-adapter', parameters: [] }])
    const prefill = computeUpdatePrefillParameters(m, [
      { resolvedParameters: { 'network.mode': 'operatorNetwork', 'network.attachments': 'iot-macvlan,iot-macvlan-b' } },
    ])

    expect(Object.keys(prefill).sort()).toEqual(['network.attachments', 'network.mode'])
    expect(prefill['network.attachments']).toBe('iot-macvlan,iot-macvlan-b')
  })

  it('allowlists ONLY network keys and the security choices — existingClaim.* and volumeSize.* are still dropped', () => {
    expect([...RESERVED_UPDATE_PREFILL_PARAMETER_NAMES].sort()).toEqual([
      'network.attachments',
      'network.mode',
      'security.appArmorProfile',
      'security.fsGroup',
      'security.readOnlyRootFilesystem',
      'security.runAsGroup',
      'security.runAsUser',
      'security.userNamespace',
    ])

    const m = manifest([{ id: 'w', parameters: [] }])
    const prefill = computeUpdatePrefillParameters(m, [
      {
        resolvedParameters: {
          'network.mode': 'cluster',
          'existingClaim.state': 'reeve-wl-w-state-abc12345',
          'volumeSize.state': '2Gi',
        },
      },
    ])

    expect(prefill).toEqual({ 'network.mode': 'cluster' })
    expect(prefill).not.toHaveProperty('existingClaim.state')
    expect(prefill).not.toHaveProperty('volumeSize.state')
  })

  it('prefills a stored user namespace', () => {
    const m = manifest([{ id: 'w', parameters: [] }])
    const prefill = computeUpdatePrefillParameters(m, [
      { provider: 'Kubernetes', resolvedParameters: { 'security.userNamespace': 'true' } },
    ])

    expect(prefill).toEqual({ 'security.userNamespace': 'true' })
  })

  it('prefills the user, groups and read-only root the operator chose', () => {
    const m = manifest([{ id: 'w', parameters: [] }])
    const chosen = {
      'security.runAsUser': '2000',
      'security.runAsGroup': '2000',
      'security.fsGroup': '2001',
      'security.readOnlyRootFilesystem': 'true',
    }
    expect(computeUpdatePrefillParameters(m, [
      { provider: 'Docker', resolvedParameters: chosen },
      { provider: 'Docker', resolvedParameters: chosen },
    ])).toEqual(chosen)
  })

  it('omits a user the workloads disagree on', () => {
    const m = manifest([{ id: 'w', parameters: [] }])
    expect(computeUpdatePrefillParameters(m, [
      { provider: 'Kubernetes', resolvedParameters: { 'security.runAsUser': '2000' } },
      { provider: 'Kubernetes', resolvedParameters: { 'security.runAsUser': '0' } },
    ])).toEqual({})
  })

  it('prefills a pinned AppArmor profile on Docker and Kubernetes', () => {
    const m = manifest([{ id: 'w', parameters: [] }])
    for (const provider of ['Docker', 'Kubernetes']) {
      expect(computeUpdatePrefillParameters(m, [
        { provider, resolvedParameters: { 'security.appArmorProfile': 'reeve-bluetooth-host' } },
      ])).toEqual({ 'security.appArmorProfile': 'reeve-bluetooth-host' })
    }
  })

  it('does not prefill an AppArmor profile on the manual provider', () => {
    const m = manifest([{ id: 'w', parameters: [] }])
    expect(computeUpdatePrefillParameters(m, [
      { provider: 'Manual', resolvedParameters: { 'security.appArmorProfile': 'reeve-bluetooth-host' } },
    ])).toEqual({})
  })

  it('omits a disagreeing AppArmor profile', () => {
    const m = manifest([{ id: 'w', parameters: [] }])
    expect(computeUpdatePrefillParameters(m, [
      { provider: 'Docker', resolvedParameters: { 'security.appArmorProfile': 'profile-a' } },
      { provider: 'Docker', resolvedParameters: { 'security.appArmorProfile': 'profile-b' } },
    ])).toEqual({})
  })

  it('does not prefill a declared user namespace when the active provider cannot apply it', () => {
    const m = manifest([{ id: 'w', parameters: [{ name: 'security.userNamespace', type: 'boolean' }] }])
    const prefill = computeUpdatePrefillParameters(m, [
      { provider: 'Docker', resolvedParameters: { 'security.userNamespace': 'true' } },
    ])

    expect(prefill).not.toHaveProperty('security.userNamespace')
  })

  it('is empty when no declared parameter has a stored value, and tolerates null resolvedParameters', () => {
    const m = manifest([{ id: 'w', parameters: [{ name: 'host' }] }])
    expect(computeUpdatePrefillParameters(m, [{ resolvedParameters: null }])).toEqual({})
    expect(computeUpdatePrefillParameters(m, [{}])).toEqual({})
    expect(computeUpdatePrefillParameters(m, [{ resolvedParameters: { somethingElse: 'x' } }])).toEqual({})
  })
})

describe('toWorkloadProviderName', () => {
  it('accepts the workload API spelling as well as the lowercase wire/spec one', () => {
    expect(toWorkloadProviderName('Kubernetes')).toBe('kubernetes')
    expect(toWorkloadProviderName('kubernetes')).toBe('kubernetes')
    expect(toWorkloadProviderName('Docker')).toBe('docker')
    expect(toWorkloadProviderName('manual')).toBe('manual')
  })

  it('names a provider an installed package registered, since the set is open', () => {
    expect(toWorkloadProviderName('nomad')).toBe('nomad')
    expect(toWorkloadProviderName('Nomad')).toBe('nomad')
  })

  it('is TOTAL — anything that is not a provider id maps to null rather than a wrong provider', () => {
    expect(toWorkloadProviderName('no mad')).toBeNull()
    expect(toWorkloadProviderName('-nomad')).toBeNull()
    expect(toWorkloadProviderName('x'.repeat(33))).toBeNull()
    expect(toWorkloadProviderName('')).toBeNull()
    expect(toWorkloadProviderName(null)).toBeNull()
    expect(toWorkloadProviderName(undefined)).toBeNull()
    expect(toWorkloadProviderName(7)).toBeNull()
  })
})

describe('computeUpdatePrefillProvider', () => {
  it('seeds the provider every live workload of the instance already runs on', () => {
    expect(computeUpdatePrefillProvider([{ provider: 'Kubernetes' }, { provider: 'Kubernetes' }]))
      .toBe('kubernetes')
  })

  it('ignores workloads that have not deployed yet (provider is null until first deploy)', () => {
    expect(computeUpdatePrefillProvider([{ provider: null }, { provider: 'Kubernetes' }, {}]))
      .toBe('kubernetes')
  })

  it('refuses to guess for an empty, split, or unnameable fleet', () => {
    expect(computeUpdatePrefillProvider([])).toBeNull()
    expect(computeUpdatePrefillProvider([{ provider: null }])).toBeNull()
    expect(computeUpdatePrefillProvider([{ provider: 'Kubernetes' }, { provider: 'manual' }])).toBeNull()
    expect(computeUpdatePrefillProvider([{ provider: 'nomad' }, { provider: 'Kubernetes' }])).toBeNull()
  })
})
