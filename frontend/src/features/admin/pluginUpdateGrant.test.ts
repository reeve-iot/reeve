import { describe, expect, it } from 'vitest'
import { additionalUpdateAsks, declinedOptionalPermissions, mergeUpdateGrant } from './pluginUpdateGrant'
import type { RequestedPermission } from '../../contracts/generated/plugins'

const perm = (code: string): RequestedPermission => ({ code, required: false })
const nothingInstalled = { codes: [], deviceTypes: [], hosts: [] }

describe('additionalUpdateAsks', () => {
  it('offers only asks not already granted (new + previously revoked), never the carried-forward grant', () => {
    const latest = [perm('devices.read'), perm('devices.control'), perm('cache')]
    const { permissions } = additionalUpdateAsks(
      { permissions: latest, deviceTypes: [], hosts: [] },
      { grantedCodes: ['devices.read'], grantedDeviceTypes: [], grantedHosts: [] },
      nothingInstalled,
    )
    expect(permissions.map((p) => p.code)).toEqual(['devices.control', 'cache'])
  })

  it('returns empty when everything requested is already granted', () => {
    const latest = [perm('devices.read')]
    const { permissions, deviceTypes } = additionalUpdateAsks(
      { permissions: latest, deviceTypes: ['Climate'], hosts: [] },
      { grantedCodes: ['devices.read'], grantedDeviceTypes: ['Climate'], grantedHosts: [] },
      nothingInstalled,
    )
    expect(permissions).toEqual([])
    expect(deviceTypes).toEqual([])
  })

  it('offers only the not-yet-granted device types', () => {
    const { deviceTypes } = additionalUpdateAsks(
      { permissions: [], deviceTypes: ['Climate', 'Lock'], hosts: [] },
      { grantedCodes: [], grantedDeviceTypes: ['Climate'], grantedHosts: [] },
      nothingInstalled,
    )
    expect(deviceTypes).toEqual(['Lock'])
  })
})

describe('additionalUpdateAsks — what the installed version already requested', () => {
  const installed = { codes: ['http.outbound'], deviceTypes: ['Climate'], hosts: ['api.example.com'] }

  it('does not offer an optional permission the operator declined while the installed version requested it', () => {
    const { permissions } = additionalUpdateAsks(
      { permissions: [perm('http.outbound'), perm('cache')], deviceTypes: [], hosts: [] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      installed,
    )
    expect(permissions.map((p) => p.code)).toEqual(['cache'])
  })

  it('offers a required permission that is not granted even though the installed version requested it', () => {
    const { permissions } = additionalUpdateAsks(
      { permissions: [{ code: 'http.outbound', required: true }], deviceTypes: [], hosts: [] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      installed,
    )
    expect(permissions.map((p) => p.code)).toEqual(['http.outbound'])
  })

  it('does not offer a device type or host the installed version already requested', () => {
    const asks = additionalUpdateAsks(
      { permissions: [], deviceTypes: ['Climate', 'Lock'], hosts: ['API.example.com', 'new.example.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      installed,
    )
    expect(asks.deviceTypes).toEqual(['Lock'])
    expect(asks.hosts).toEqual(['new.example.com'])
  })

  it('offers nothing when the new version requests exactly what the installed one did', () => {
    const asks = additionalUpdateAsks(
      { permissions: [perm('http.outbound')], deviceTypes: ['Climate'], hosts: ['api.example.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      installed,
    )
    expect(asks).toEqual({ permissions: [], deviceTypes: [], hosts: [] })
  })
})

describe('declinedOptionalPermissions', () => {
  it('lists optional permissions the installed version requested and the operator has not granted', () => {
    const latest = [perm('http.outbound'), perm('cache'), perm('storage'), { code: 'devices.read', required: true }]
    expect(declinedOptionalPermissions(latest, ['storage'], ['http.outbound', 'storage', 'devices.read']))
      .toEqual(['http.outbound'])
  })
})

describe('mergeUpdateGrant', () => {
  it('carries the current grant forward and adds only the chosen asks (deduped)', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: ['devices.read'], grantedDeviceTypes: ['Climate'], grantedHosts: [] },
      { grantedCodes: ['cache', 'devices.read'], grantedDeviceTypes: ['Lock'], grantedHosts: [], },
    )
    expect(merged.grantedCodes.sort()).toEqual(['cache', 'devices.read'])
    expect(merged.grantedDeviceTypes.sort()).toEqual(['Climate', 'Lock'])
  })

  it('does NOT re-grant a revoked code the operator left unchecked', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: ['devices.read'], grantedDeviceTypes: [], grantedHosts: [] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
    )
    expect(merged.grantedCodes).not.toContain('devices.control')
    expect(merged.grantedCodes).toEqual(['devices.read'])
  })
})

describe('additionalUpdateAsks — host axis', () => {
  it('offers only host tokens not already granted', () =>
    expect(additionalUpdateAsks(
      { permissions: [perm('http.outbound')], deviceTypes: [], hosts: ['api.spotify.com', '*.spotify.com'] },
      { grantedCodes: ['http.outbound'], grantedDeviceTypes: [], grantedHosts: ['api.spotify.com'] },
      nothingInstalled,
    ).hosts).toEqual(['*.spotify.com']))
  it('returns no host asks when every requested host is granted', () =>
    expect(additionalUpdateAsks(
      { permissions: [], deviceTypes: [], hosts: ['api.spotify.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['api.spotify.com', '*.spotify.com'] },
      nothingInstalled,
    ).hosts).toEqual([]))
})

describe('mergeUpdateGrant — host axis', () => {
  it('carries current hosts forward + adds chosen (deduped)', () =>
    expect(mergeUpdateGrant(
      { grantedCodes: ['http.outbound'], grantedDeviceTypes: [], grantedHosts: ['api.spotify.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['*.spotify.com', 'api.spotify.com'] },
    )
      .grantedHosts.sort()).toEqual(['*.spotify.com', 'api.spotify.com']))
  it('carries current granted hosts forward even when the chosen set is empty', () =>
    expect(mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['api.spotify.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
    ).grantedHosts).toEqual(['api.spotify.com']))
})

describe('mergeUpdateGrant — clamping to latest requested set (FE-MERGE-CARRYFWD-NOCLAMP)', () => {
  it('replaces a carried-forward "*" by the named hosts the latest manifest requests', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['*'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      { codes: [], deviceTypes: [], hosts: ['api.spotify.com'] },
    )
    expect(merged.grantedHosts).not.toContain('*')
    expect(merged.grantedHosts).toEqual(['api.spotify.com'])
  })

  it('keeps "*" when the latest manifest still requests "*"', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['*'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      { codes: [], deviceTypes: [], hosts: ['*'] },
    )
    expect(merged.grantedHosts).toContain('*')
  })

  it('drops a specific host carried forward that is no longer in the latest manifest', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['api.spotify.com', 'old.example.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      { codes: [], deviceTypes: [], hosts: ['api.spotify.com'] },
    )
    expect(merged.grantedHosts).not.toContain('old.example.com')
    expect(merged.grantedHosts).toContain('api.spotify.com')
  })

  it('normal case (no narrowing): carried-forward + chosen within requested set → unchanged', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: ['devices.read'], grantedDeviceTypes: ['Climate'], grantedHosts: ['api.spotify.com'] },
      { grantedCodes: ['cache'], grantedDeviceTypes: ['Lock'], grantedHosts: ['*.spotify.com'] },
      { codes: ['devices.read', 'cache'], deviceTypes: ['Climate', 'Lock'], hosts: ['api.spotify.com', '*.spotify.com'] },
    )
    expect(merged.grantedCodes.sort()).toEqual(['cache', 'devices.read'])
    expect(merged.grantedDeviceTypes.sort()).toEqual(['Climate', 'Lock'])
    expect(merged.grantedHosts.sort()).toEqual(['*.spotify.com', 'api.spotify.com'])
  })

  it('drops a carried-forward code when the latest manifest no longer requests it', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: ['devices.read', 'removed.code'], grantedDeviceTypes: [], grantedHosts: [] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      { codes: ['devices.read'], deviceTypes: [], hosts: [] },
    )
    expect(merged.grantedCodes).toContain('devices.read')
    expect(merged.grantedCodes).not.toContain('removed.code')
  })
})

describe('additionalUpdateAsks — case-insensitive host comparison', () => {
  it('does not re-prompt for a host already granted with different casing', () => {
    const result = additionalUpdateAsks(
      { permissions: [], deviceTypes: [], hosts: ['api.spotify.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['API.Spotify.com'] },
      nothingInstalled,
    )
    expect(result.hosts).toEqual([])
  })

  it('correctly identifies a genuinely new host even with mixed-case already-granted set', () => {
    const result = additionalUpdateAsks(
      { permissions: [], deviceTypes: [], hosts: ['api.spotify.com', 'new.host.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['API.Spotify.com'] },
      nothingInstalled,
    )
    expect(result.hosts).toEqual(['new.host.com'])
  })
})

describe('mergeUpdateGrant — case-insensitive host dedup', () => {
  it('deduplicates hosts that differ only in casing', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['API.Spotify.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['api.spotify.com'] },
    )
    expect(merged.grantedHosts).toHaveLength(1)
    expect(merged.grantedHosts[0]).toBe('api.spotify.com')
  })

  it('case-insensitive clamp: a case-variant carried-forward host is kept when manifest requests the lower-case form', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['API.Spotify.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      { codes: [], deviceTypes: [], hosts: ['api.spotify.com'] },
    )
    expect(merged.grantedHosts).toHaveLength(1)
    expect(merged.grantedHosts[0]).toBe('api.spotify.com')
  })

  it('case-insensitive clamp: a case-variant carried-forward host is dropped when manifest does not request it', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['API.OLD.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      { codes: [], deviceTypes: [], hosts: ['api.spotify.com'] },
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
      { permissions: [], deviceTypes: [], hosts: ['*'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: currentGrantedHosts },
      nothingInstalled,
    )
    expect(result.hosts).toEqual([])
  })

  it('returns a host ask when allHostsGranted=false and the host is not in hostsGranted (baseline negative)', () => {
    const allHostsGranted = false
    const hostsGrantedRaw: string[] = []
    const currentGrantedHosts = allHostsGranted ? ['*'] : hostsGrantedRaw

    const result = additionalUpdateAsks(
      { permissions: [], deviceTypes: [], hosts: ['*'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: currentGrantedHosts },
      nothingInstalled,
    )
    expect(result.hosts).toEqual(['*'])
  })
})

describe('a held all-hosts grant covers every named host', () => {
  const nothing = { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] }

  it('raises no host ask for a named host while "*" is granted', () => {
    const result = additionalUpdateAsks(
      { permissions: [], deviceTypes: [], hosts: ['api.x.com'] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['*'] },
      { codes: [], deviceTypes: [], hosts: ['*'] },
    )
    expect(result.hosts).toEqual([])
  })

  it('keeps every requested named host when the grant is "*" and the new version requests named hosts', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['*'] },
      nothing,
      { codes: [], deviceTypes: [], hosts: ['api.x.com', 'cdn.x.com'] },
    )
    expect(merged.grantedHosts).toEqual(['api.x.com', 'cdn.x.com'])
  })

  it('keeps "*" when the new version still requests it', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['*'] },
      nothing,
      { codes: [], deviceTypes: [], hosts: ['*'] },
    )
    expect(merged.grantedHosts).toEqual(['*'])
  })

  it('grants no host from a "*" grant when the new version requests none', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['*'] },
      nothing,
      { codes: [], deviceTypes: [], hosts: [] },
    )
    expect(merged.grantedHosts).toEqual([])
  })
})

describe('a held all-device-types grant covers every named type', () => {
  const nothing = { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] }

  it('raises no device type ask while all types are granted', () => {
    const result = additionalUpdateAsks(
      { permissions: [], deviceTypes: ['thermostat'], hosts: [] },
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      nothingInstalled,
      true,
    )
    expect(result.deviceTypes).toEqual([])
  })

  it('still asks for a device type when only some types are granted', () => {
    const result = additionalUpdateAsks(
      { permissions: [], deviceTypes: ['thermostat'], hosts: [] },
      { grantedCodes: [], grantedDeviceTypes: ['light'], grantedHosts: [] },
      nothingInstalled,
      false,
    )
    expect(result.deviceTypes).toEqual(['thermostat'])
  })

  it('keeps every requested type after the clamp when all types were granted', () => {
    const merged = mergeUpdateGrant(
      { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
      nothing,
      { codes: [], deviceTypes: ['thermostat', 'light'], hosts: [] },
      true,
    )
    expect(merged.grantedDeviceTypes).toEqual(['thermostat', 'light'])
  })
})
