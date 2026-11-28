import { describe, expect, it } from 'vitest'
import { installPluginFromRepositoryRequestSchema } from './generated/plugins'
import { manifestRequestedHosts, type PluginManifest } from './pluginRepositoryContracts'

function manifest(extra: Partial<PluginManifest>): PluginManifest {
  return { pluginTypeId: 'acme-foo', version: '1.0.0', displayName: 'Acme Foo', sha256: 'a'.repeat(64), ...extra } as PluginManifest
}

describe('manifestRequestedHosts', () => {
  it('returns host tokens preserving order', () =>
    expect(manifestRequestedHosts(manifest({ hosts: ['api.spotify.com', '*.spotify.com', '**.googleapis.com:443'] })))
      .toEqual(['api.spotify.com', '*.spotify.com', '**.googleapis.com:443']))
  it('returns the lone "*" sentinel as-is', () =>
    expect(manifestRequestedHosts(manifest({ hosts: ['*'] }))).toEqual(['*']))
  it('returns [] when hosts is absent', () => expect(manifestRequestedHosts(manifest({}))).toEqual([]))
  it('returns [] for a null manifest', () => expect(manifestRequestedHosts(null)).toEqual([]))
  it('filters non-string entries', () =>
    expect(manifestRequestedHosts(manifest({ hosts: ['api.spotify.com', 42 as unknown as string, null as unknown as string] })))
      .toEqual(['api.spotify.com']))
  it('returns [] when hosts is not an array', () =>
    expect(manifestRequestedHosts(manifest({ hosts: 'api.spotify.com' as unknown as string[] }))).toEqual([]))
})
describe('installPluginFromRepositoryRequestSchema', () => {
  it('preserves the instance selected for an update', () => {
    const instanceId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
    expect(installPluginFromRepositoryRequestSchema.parse({
      version: '2.0.0', displayName: 'Selected instance', instanceId,
    }).instanceId).toBe(instanceId)
  })
})
