import { describe, expect, it } from 'vitest'
import {
  pluginInstanceActionDescriptorSchema,
  pluginInstanceResponseSchema,
  pluginNavEntryResponseSchema,
  pluginPoolResponseSchema,
  pluginTypeResponseSchema,
  pluginViewDescriptorSchema,
  pluginViewResponseSchema,
} from './generated/plugins'

describe('pluginTypeSchema requested-permission fields', () => {
  it('parses requested permissions and hosts', () => {
    const parsed = pluginTypeResponseSchema.parse({
      pluginTypeId: 'unifi', displayName: 'UniFi', description: '', category: 'Discovery',
      instanceCount: 0, isLoaded: true, loadError: null, configurationSchema: [],
      requestedPermissions: [{ code: 'http.outbound', required: true }],
      requestedHosts: ['*'],
    })
    expect(parsed.requestedPermissions).toEqual([{ code: 'http.outbound', required: true }])
    expect(parsed.requestedHosts).toEqual(['*'])
    expect(parsed.requestedDeviceTypes).toEqual([])
  })

  it('defaults the requested fields when a pre-feature server omits them', () => {
    const parsed = pluginTypeResponseSchema.parse({
      pluginTypeId: 'x', displayName: 'X', description: '', category: 'C',
      instanceCount: 1, isLoaded: true, loadError: null, configurationSchema: [],
    })
    expect(parsed.requestedPermissions).toEqual([])
    expect(parsed.requiresConsent).toBe(true)
  })

  it('still asks for consent when only requiresConsent is missing from an otherwise current payload', () => {
    const parsed = pluginTypeResponseSchema.parse({
      pluginTypeId: 'y', displayName: 'Y', description: '', category: 'C',
      instanceCount: 0, isLoaded: true, loadError: null, configurationSchema: [],
      requestedPermissions: [{ code: 'http.outbound', required: true }],
    })
    expect(parsed.requiresConsent).toBe(true)
  })
})

describe('pool fields of the plugin contracts', () => {
  it('parses a type that carries no poolId as running in no pool', () => {
    const parsed = pluginTypeResponseSchema.parse({
      pluginTypeId: 'x', displayName: 'X', description: '', category: 'C',
      instanceCount: 0, isLoaded: true, loadError: null, configurationSchema: [],
    })
    expect(parsed.poolId).toBeNull()
  })

  it('parses the pool a type is assigned to', () => {
    const parsed = pluginTypeResponseSchema.parse({
      pluginTypeId: 'x', displayName: 'X', description: '', category: 'C',
      instanceCount: 0, isLoaded: true, loadError: null, configurationSchema: [], poolId: 'garage',
    })
    expect(parsed.poolId).toBe('garage')
  })

  it('parses a pool that carries no types as holding none', () => {
    const parsed = pluginPoolResponseSchema.parse({
      id: 'default', name: 'Default', connectsFromOutside: false, connected: true,
      since: null, replicaId: null, build: null,
    })
    expect(parsed.types).toEqual([])
  })

  it('parses a pool that carries no required process count as requiring one', () => {
    const parsed = pluginPoolResponseSchema.parse({
      id: 'default', name: 'Default', connectsFromOutside: false, connected: true,
      since: null, replicaId: null, build: null,
    })
    expect(parsed.requiredProcesses).toBe(1)
  })

  it('parses a pool that carries no host as hosted by no replica', () => {
    const parsed = pluginPoolResponseSchema.parse({
      id: 'garage', name: 'Garage', connectsFromOutside: true, connected: false,
      since: null, replicaId: null, build: null,
    })
    expect(parsed.hostReplicaId).toBeNull()
  })

  it('parses the replica that hosts a pool', () => {
    const parsed = pluginPoolResponseSchema.parse({
      id: 'garage', name: 'Garage', connectsFromOutside: true, connected: true,
      since: null, replicaId: null, build: null, hostReplicaId: 'reeve-1',
    })
    expect(parsed.hostReplicaId).toBe('reeve-1')
  })

  it('parses a pool whose absence raises no alert', () => {
    const parsed = pluginPoolResponseSchema.parse({
      id: 'garage', name: 'Garage', connectsFromOutside: true, connected: false,
      since: null, replicaId: null, build: null, requiredProcesses: 0,
    })
    expect(parsed.requiredProcesses).toBe(0)
  })

  it('parses the types of a pool with their instances', () => {
    const parsed = pluginPoolResponseSchema.parse({
      id: 'garage', name: 'Garage', connectsFromOutside: true, connected: true,
      since: null, replicaId: null, build: null,
      types: [{
        pluginTypeId: 'x', displayName: null,
        instances: [{ instanceId: '5b2f6a3e-8c1d-4f6e-9a7b-0c1d2e3f4a5b', name: 'Hall', enabled: true, runningPoolId: null, moveRefusal: 'refused' }],
      }],
    })
    expect(parsed.types?.[0].instances[0].moveRefusal).toBe('refused')
  })
})

describe('pluginInstanceActionDescriptorSchema Flow kind', () => {
  it('parses a descriptor with kind "Flow" and an actionId', () => {
    const parsed = pluginInstanceActionDescriptorSchema.parse({
      kind: 'Flow',
      label: 'Pair device',
      actionId: 'commission',
    })
    expect(parsed.kind).toBe('Flow')
    expect(parsed.label).toBe('Pair device')
    expect(parsed.actionId).toBe('commission')
    expect(parsed.supportedDeviceTypes).toEqual([])
  })

  it('parses existing kinds without an actionId', () => {
    const parsed = pluginInstanceActionDescriptorSchema.parse({
      kind: 'TestNotification',
      label: 'Send test notification',
    })
    expect(parsed.kind).toBe('TestNotification')
    expect(parsed.actionId).toBeUndefined()
  })
})

describe('pluginViewDescriptorSchema', () => {
  it('parses a view descriptor with viewId and label', () => {
    const parsed = pluginViewDescriptorSchema.parse({ viewId: 'status', label: 'Status' })
    expect(parsed.viewId).toBe('status')
    expect(parsed.label).toBe('Status')
  })
})

describe('pluginInstanceSchema views field', () => {
  const base = {
    id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
    pluginTypeId: 'matter',
    pluginDisplayName: 'Matter',
    displayName: 'My Matter',
    isEnabled: true,
    healthStatus: 'Healthy',
    lastSuccessfulCheckAtUtc: null,
    healthMessage: null,
    createdAtUtc: '2026-01-01T00:00:00Z',
    config: {},
  }

  it('parses the views array of {viewId,label} descriptors', () => {
    const parsed = pluginInstanceResponseSchema.parse({
      ...base,
      views: [{ viewId: 'status', label: 'Status' }],
    })
    expect(parsed.views).toEqual([{ viewId: 'status', label: 'Status' }])
  })

  it('defaults views to an empty array when a pre-feature server omits it', () => {
    const parsed = pluginInstanceResponseSchema.parse(base)
    expect(parsed.views).toEqual([])
  })

  it('accepts a null views field (consumers coalesce with ?? [])', () => {
    const parsed = pluginInstanceResponseSchema.parse({ ...base, views: null })
    expect(parsed.views).toBeNull()
  })
})

describe('pluginNavEntrySchema', () => {
  const base = {
    instanceId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
    pluginTypeId: 'matter',
    label: 'Matter',
    viewId: 'status',
  }

  it('parses a full nav entry with an icon', () => {
    const parsed = pluginNavEntryResponseSchema.parse({ ...base, icon: 'Hub' })
    expect(parsed.instanceId).toBe('aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa')
    expect(parsed.pluginTypeId).toBe('matter')
    expect(parsed.label).toBe('Matter')
    expect(parsed.viewId).toBe('status')
    expect(parsed.icon).toBe('Hub')
  })

  it('parses an entry that omits icon (optional)', () => {
    const parsed = pluginNavEntryResponseSchema.parse(base)
    expect(parsed.viewId).toBe('status')
    expect(parsed.icon).toBeUndefined()
  })

  it('parses an entry with a null icon', () => {
    const parsed = pluginNavEntryResponseSchema.parse({ ...base, icon: null })
    expect(parsed.icon).toBeNull()
  })

  it('rejects an entry whose instanceId is not a GUID', () => {
    expect(() => pluginNavEntryResponseSchema.parse({ ...base, instanceId: 'not-a-guid' })).toThrow()
  })
})

describe('pluginViewResponseSchema', () => {
  it('parses a response with rendered content (componentKind + payload)', () => {
    const parsed = pluginViewResponseSchema.parse({
      instanceId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      viewId: 'status',
      label: 'Status',
      content: { componentKind: 'Markdown', payload: '# Online' },
    })
    expect(parsed.viewId).toBe('status')
    expect(parsed.label).toBe('Status')
    expect(parsed.content).toEqual({ componentKind: 'Markdown', payload: '# Online' })
  })

  it('parses a response with null content', () => {
    const parsed = pluginViewResponseSchema.parse({
      instanceId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      viewId: 'status',
      label: 'Status',
      content: null,
    })
    expect(parsed.content).toBeNull()
  })

  it('parses a response that omits label and content (forward compatible)', () => {
    const parsed = pluginViewResponseSchema.parse({
      instanceId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      viewId: 'status',
    })
    expect(parsed.viewId).toBe('status')
  })
})
