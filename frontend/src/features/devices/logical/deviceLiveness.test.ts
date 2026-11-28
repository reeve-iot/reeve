import { describe, expect, it } from 'vitest'
import type { DeviceSource, LogicalDevice } from '../../../contracts/generated/devices'
import {
  deviceLiveness,
  lastHeardAt,
  recommendedTarget,
  sourceAttribution,
} from './deviceLiveness'

const NOW = new Date('2026-08-14T12:00:00Z').getTime()

function minutesAgo(minutes: number): string {
  return new Date(NOW - minutes * 60_000).toISOString()
}

function buildSource(overrides: Partial<DeviceSource> = {}): DeviceSource {
  return {
    id: '00000000-0000-4000-8000-000000000001',
    pluginInstanceId: '00000000-0000-4000-8000-0000000000a1',
    pluginTypeId: 'zigbee2mqtt',
    pluginDisplayName: 'Zigbee2MQTT',
    externalId: '0x00124b0022aa55bb',
    displayName: '0x00124b0022aa55bb',
    deviceType: 'Switch',
    firmwareVersion: null,
    health: 'Online',
    lastSeenAtUtc: minutesAgo(60),
    lastHeardAtUtc: minutesAgo(1),
    priority: 0,
    capabilities: [],
    ...overrides,
  }
}

function buildDevice(sources: DeviceSource[]): LogicalDevice {
  return {
    id: '00000000-0000-4000-8000-00000000000d',
    deviceType: 'Switch',
    friendlyName: 'Przycisk Balkon',
    roomId: null,
    failoverPolicy: 'PreferPrimary',
    activeSourceId: sources[0]?.id ?? null,
    sources,
    updatedAtUtc: minutesAgo(1),
  }
}

describe('deviceLiveness', () => {
  it('reports Online when any source is Online', () => {
    expect(
      deviceLiveness(
        buildDevice([
          buildSource({ health: 'Offline' }),
          buildSource({ id: '00000000-0000-4000-8000-000000000002', health: 'Online' }),
        ]),
      ),
    ).toBe('Online')
  })

  it('lets an Online source mask a Degraded one', () => {
    expect(
      deviceLiveness(
        buildDevice([
          buildSource({ health: 'Degraded' }),
          buildSource({ id: '00000000-0000-4000-8000-000000000002', health: 'Online' }),
        ]),
      ),
    ).toBe('Online')
  })

  it('reports Quiet for a Degraded source, because Degraded here means "not heard from"', () => {
    expect(
      deviceLiveness(
        buildDevice([
          buildSource({ health: 'Offline' }),
          buildSource({ id: '00000000-0000-4000-8000-000000000002', health: 'Degraded' }),
        ]),
      ),
    ).toBe('Quiet')
  })

  it('reports Offline only when every source is explicitly Offline', () => {
    expect(deviceLiveness(buildDevice([buildSource({ health: 'Offline' })]))).toBe('Offline')
  })

  it('reports Unknown for a device with no sources', () => {
    expect(deviceLiveness(buildDevice([]))).toBe('Unknown')
  })
})

describe('lastHeardAt', () => {
  it('prefers lastHeardAtUtc over the much older lastSeenAtUtc', () => {
    const device = buildDevice([
      buildSource({ lastSeenAtUtc: minutesAgo(30_000), lastHeardAtUtc: minutesAgo(2) }),
    ])

    expect(lastHeardAt(device)).toBe(minutesAgo(2))
  })

  it('falls back to lastSeenAtUtc when the backend sent no lastHeardAtUtc', () => {
    const device = buildDevice([
      buildSource({ lastSeenAtUtc: minutesAgo(7), lastHeardAtUtc: undefined }),
    ])

    expect(lastHeardAt(device)).toBe(minutesAgo(7))
  })

  it('returns the newest instant across sources', () => {
    const device = buildDevice([
      buildSource({ lastHeardAtUtc: minutesAgo(500) }),
      buildSource({ id: '00000000-0000-4000-8000-000000000002', lastHeardAtUtc: minutesAgo(3) }),
      buildSource({ id: '00000000-0000-4000-8000-000000000003', lastHeardAtUtc: minutesAgo(80) }),
    ])

    expect(lastHeardAt(device)).toBe(minutesAgo(3))
  })

  it('compares a source with a null lastHeardAtUtc by its lastSeenAtUtc', () => {
    const device = buildDevice([
      buildSource({ lastSeenAtUtc: minutesAgo(500), lastHeardAtUtc: null }),
      buildSource({ id: '00000000-0000-4000-8000-000000000002', lastHeardAtUtc: minutesAgo(9) }),
    ])

    expect(lastHeardAt(device)).toBe(minutesAgo(9))
  })

  it('returns null for a device with no sources', () => {
    expect(lastHeardAt(buildDevice([]))).toBeNull()
  })
})

describe('sourceAttribution', () => {
  it('describes the highest-priority source wherever it sits in the array', () => {
    const device = buildDevice([
      buildSource({ id: '00000000-0000-4000-8000-000000000002', priority: 5, externalId: 'first-but-low' }),
      buildSource({ id: '00000000-0000-4000-8000-000000000001', priority: 0, externalId: 'middle-and-top' }),
      buildSource({ id: '00000000-0000-4000-8000-000000000003', priority: 9, externalId: 'last-and-lowest' }),
    ])

    expect(sourceAttribution(device)).toEqual({
      pluginName: 'Zigbee2MQTT',
      externalId: 'middle-and-top',
      extraSourceCount: 2,
    })
  })

  it('falls back to pluginTypeId when the display name is absent', () => {
    expect(
      sourceAttribution(buildDevice([buildSource({ pluginDisplayName: null })]))?.pluginName,
    ).toBe('zigbee2mqtt')
  })

  it('falls back to "unknown" when neither name nor type id is present', () => {
    expect(
      sourceAttribution(
        buildDevice([buildSource({ pluginDisplayName: null, pluginTypeId: null })]),
      )?.pluginName,
    ).toBe('unknown')
  })

  it('returns null for a device with no sources', () => {
    expect(sourceAttribution(buildDevice([]))).toBeNull()
  })
})

describe('recommendedTarget', () => {
  const online = () => buildDevice([buildSource({ health: 'Online' })])
  const offline = () => buildDevice([buildSource({ health: 'Offline' })])
  const quiet = (heardMinutesAgo: number) =>
    buildDevice([buildSource({ health: 'Degraded', lastHeardAtUtc: minutesAgo(heardMinutesAgo) })])

  it('recommends the online side over the offline one, in both orders', () => {
    expect(recommendedTarget(online(), offline(), NOW)).toBe('left')
    expect(recommendedTarget(offline(), online(), NOW)).toBe('right')
  })

  it('recommends a quiet side over an explicitly offline one', () => {
    expect(recommendedTarget(quiet(5), offline(), NOW)).toBe('left')
  })

  it('recommends an offline device over one with no sources at all', () => {
    expect(recommendedTarget(offline(), buildDevice([]), NOW)).toBe('left')
  })

  it('breaks a quiet-versus-quiet tie by which side was heard from more recently', () => {
    expect(recommendedTarget(quiet(4), quiet(37_440), NOW)).toBe('left')
    expect(recommendedTarget(quiet(37_440), quiet(4), NOW)).toBe('right')
  })

  it('refuses to break a tie on a gap smaller than fifteen minutes', () => {
    expect(recommendedTarget(quiet(4), quiet(6), NOW)).toBeNull()
    expect(recommendedTarget(quiet(4), quiet(18), NOW)).toBeNull()
  })

  it('treats a gap of exactly fifteen minutes as noise and a sixteen-minute one as signal', () => {
    expect(recommendedTarget(quiet(4), quiet(19), NOW)).toBeNull()
    expect(recommendedTarget(quiet(4), quiet(20), NOW)).toBe('left')
  })

  it('recommends nothing when both sides are online and heard from together', () => {
    expect(recommendedTarget(online(), online(), NOW)).toBeNull()
  })

  it('breaks an online-versus-online tie when one has been silent far longer', () => {
    const fresh = buildDevice([buildSource({ health: 'Online', lastHeardAtUtc: minutesAgo(1) })])
    const stale = buildDevice([buildSource({ health: 'Online', lastHeardAtUtc: minutesAgo(600) })])

    expect(recommendedTarget(fresh, stale, NOW)).toBe('left')
  })

  it('recommends nothing when neither side has sources', () => {
    expect(recommendedTarget(buildDevice([]), buildDevice([]), NOW)).toBeNull()
  })
})
