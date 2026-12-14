import { describe, expect, it } from 'vitest'
import { additionalUpdateAsks, defaultGrantedCodes, mergeUpdateGrant } from './pluginUpdateGrant'
import type { RequestedPermission } from '../../contracts/generated/plugins'

const perm = (code: string): RequestedPermission => ({ code, required: false })

describe('additionalUpdateAsks', () => {
  it('offers only asks not already granted (new + previously revoked), never the carried-forward grant', () => {
    const latest = [perm('devices.read'), perm('devices.control'), perm('cache')]
    const { permissions } = additionalUpdateAsks(latest, [], [], ['devices.read'], [], [], [])
    expect(permissions.map((p) => p.code)).toEqual(['devices.control', 'cache'])
  })

  it('returns empty when everything requested is already granted', () => {
    const latest = [perm('devices.read')]
    const { permissions, deviceTypes } = additionalUpdateAsks(latest, ['Climate'], [], ['devices.read'], ['Climate'], [], [])
    expect(permissions).toEqual([])
    expect(deviceTypes).toEqual([])
  })

  it('offers only the not-yet-granted device types', () => {
    const { deviceTypes } = additionalUpdateAsks([], ['Climate', 'Lock'], [], [], ['Climate'], [], [])
    expect(deviceTypes).toEqual(['Lock'])
  })
})

describe('additionalUpdateAsks and optional permissions', () => {
  const optional = (code: string): RequestedPermission => ({ code, required: false })
  const required = (code: string): RequestedPermission => ({ code, required: true })

  it('does not treat an optional permission the old manifest declared and the operator left ungranted as new', () => {
    const { permissions } = additionalUpdateAsks([optional('http.outbound')], [], [], [], [], [], ['http.outbound'])
    expect(permissions).toEqual([])
  })

  it('marks an optional permission the old manifest did not declare as new', () => {
    const { permissions } = additionalUpdateAsks(
      [optional('http.outbound'), optional('cache')], [], [], [], [], [], ['http.outbound'],
    )
    expect(permissions.map((p) => p.code)).toEqual(['cache'])
  })

  it('still asks for a previously declared permission that became required and is not granted', () => {
    const { permissions } = additionalUpdateAsks([required('http.outbound')], [], [], [], [], [], ['http.outbound'])
    expect(permissions.map((p) => p.code)).toEqual(['http.outbound'])
  })
})

describe('defaultGrantedCodes', () => {
  it('pre-checks required permissions only', () => {
    expect(defaultGrantedCodes([
      { code: 'devices.read', required: true },
      { code: 'http.outbound', required: false },
    ])).toEqual(['devices.read'])
  })
})

describe('mergeUpdateGrant', () => {
  it('carries the current grant forward and adds only the chosen asks (deduped)', () => {
    const merged = mergeUpdateGrant(['devices.read'], ['Climate'], [], {
      grantedCodes: ['cache', 'devices.read'],
      grantedDeviceTypes: ['Lock'],
      grantedHosts: [],
    })
    expect(merged.grantedCodes.sort()).toEqual(['cache', 'devices.read'])
    expect(merged.grantedDeviceTypes.sort()).toEqual(['Climate', 'Lock'])
  })

  it('does NOT re-grant a revoked code the operator left unchecked', () => {
    const merged = mergeUpdateGrant(['devices.read'], [], [], { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] })
    expect(merged.grantedCodes).not.toContain('devices.control')
    expect(merged.grantedCodes).toEqual(['devices.read'])
  })
})

describe('additionalUpdateAsks — host axis', () => {
  it('offers only host tokens not already granted', () =>
    expect(additionalUpdateAsks([perm('http.outbound')], [], ['api.spotify.com', '*.spotify.com'],
      ['http.outbound'], [], ['api.spotify.com'], []).hosts).toEqual(['*.spotify.com']))
  it('returns no host asks when every requested host is granted', () =>
    expect(additionalUpdateAsks([], [], ['api.spotify.com'], [], [], ['api.spotify.com', '*.spotify.com'], []).hosts).toEqual([]))
})

describe('mergeUpdateGrant — host axis', () => {
  it('carries current hosts forward + adds chosen (deduped)', () =>
    expect(mergeUpdateGrant(['http.outbound'], [], ['api.spotify.com'],
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['*.spotify.com', 'api.spotify.com'] })
      .grantedHosts.sort()).toEqual(['*.spotify.com', 'api.spotify.com']))
  it('carries current granted hosts forward even when the chosen set is empty', () =>
    expect(mergeUpdateGrant([], [], ['api.spotify.com'],
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] }).grantedHosts).toEqual(['api.spotify.com']))
})

describe('mergeUpdateGrant — clamping to latest requested set (FE-MERGE-CARRYFWD-NOCLAMP)', () => {
  it('drops a carried-forward "*" when the latest manifest no longer requests "*"', () => {
    const merged = mergeUpdateGrant(
      [], [], ['*'],
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      [],
      [],
      ['api.spotify.com'],
    )
    expect(merged.grantedHosts).not.toContain('*')
    expect(merged.grantedHosts).toEqual([])
  })

  it('keeps "*" when the latest manifest still requests "*"', () => {
    const merged = mergeUpdateGrant(
      [], [], ['*'],
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      [], [], ['*'],
    )
    expect(merged.grantedHosts).toContain('*')
  })

  it('drops a specific host carried forward that is no longer in the latest manifest', () => {
    const merged = mergeUpdateGrant(
      [], [], ['api.spotify.com', 'old.example.com'],
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      [], [], ['api.spotify.com'],
    )
    expect(merged.grantedHosts).not.toContain('old.example.com')
    expect(merged.grantedHosts).toContain('api.spotify.com')
  })

  it('normal case (no narrowing): carried-forward + chosen within requested set → unchanged', () => {
    const merged = mergeUpdateGrant(
      ['devices.read'], ['Climate'], ['api.spotify.com'],
      { grantedCodes: ['cache'], grantedDeviceTypes: ['Lock'], grantedHosts: ['*.spotify.com'] },
      ['devices.read', 'cache'],
      ['Climate', 'Lock'],
      ['api.spotify.com', '*.spotify.com'],
    )
    expect(merged.grantedCodes.sort()).toEqual(['cache', 'devices.read'])
    expect(merged.grantedDeviceTypes.sort()).toEqual(['Climate', 'Lock'])
    expect(merged.grantedHosts.sort()).toEqual(['*.spotify.com', 'api.spotify.com'])
  })

  it('drops a carried-forward code when the latest manifest no longer requests it', () => {
    const merged = mergeUpdateGrant(
      ['devices.read', 'removed.code'], [], [],
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      ['devices.read'],
      [], [],
    )
    expect(merged.grantedCodes).toContain('devices.read')
    expect(merged.grantedCodes).not.toContain('removed.code')
  })
})

describe('additionalUpdateAsks — case-insensitive host comparison', () => {
  it('does not re-prompt for a host already granted with different casing', () => {
    const result = additionalUpdateAsks(
      [], [], ['api.spotify.com'],
      [], [], ['API.Spotify.com'],
    )
    expect(result.hosts).toEqual([])
  })

  it('correctly identifies a genuinely new host even with mixed-case already-granted set', () => {
    const result = additionalUpdateAsks(
      [], [], ['api.spotify.com', 'new.host.com'],
      [], [], ['API.Spotify.com'],
    )
    expect(result.hosts).toEqual(['new.host.com'])
  })
})

describe('mergeUpdateGrant — case-insensitive host dedup', () => {
  it('deduplicates hosts that differ only in casing', () => {
    const merged = mergeUpdateGrant(
      [], [], ['API.Spotify.com'],
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['api.spotify.com'] },
    )
    expect(merged.grantedHosts).toHaveLength(1)
    expect(merged.grantedHosts[0]).toBe('api.spotify.com')
  })

  it('case-insensitive clamp: a case-variant carried-forward host is kept when manifest requests the lower-case form', () => {
    const merged = mergeUpdateGrant(
      [], [], ['API.Spotify.com'],
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      [], [], ['api.spotify.com'],
    )
    expect(merged.grantedHosts).toHaveLength(1)
    expect(merged.grantedHosts[0]).toBe('api.spotify.com')
  })

  it('case-insensitive clamp: a case-variant carried-forward host is dropped when manifest does not request it', () => {
    const merged = mergeUpdateGrant(
      [], [], ['API.OLD.com'],
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      [], [], ['api.spotify.com'],
    )
    expect(merged.grantedHosts).toEqual([])
  })
})

describe('additionalUpdateAsks — allHostsGranted=true produces no new host asks', () => {
  it('returns no host asks for a "*"-requested plugin already granted allHostsGranted=true', () => {
    const allHostsGranted = true
    const hostsGrantedRaw: string[] = []
    const currentGrantedHosts = allHostsGranted ? ['*'] : hostsGrantedRaw

    const result = additionalUpdateAsks(
      [],
      [],
      ['*'],
      [],
      [],
      currentGrantedHosts,
    )
    expect(result.hosts).toEqual([])
  })

  it('returns a host ask when allHostsGranted=false and the host is not in hostsGranted (baseline negative)', () => {
    const allHostsGranted = false
    const hostsGrantedRaw: string[] = []
    const currentGrantedHosts = allHostsGranted ? ['*'] : hostsGrantedRaw

    const result = additionalUpdateAsks([], [], ['*'], [], [], currentGrantedHosts, [])
    expect(result.hosts).toEqual(['*'])
  })
})
