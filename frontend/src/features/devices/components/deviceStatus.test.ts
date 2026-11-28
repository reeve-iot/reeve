import { describe, expect, it } from 'vitest'
import { deviceStatus } from './deviceStatus'

describe('deviceStatus', () => {
  it.each([
    ['Online', 'fresh', 'success', 'Online'],
    ['Online', null, 'success', 'Online'],
    ['Degraded', 'fresh', 'warning', 'Degraded'],
    ['Degraded', 'stale', 'warning', 'Not reporting'],
    ['Online', 'stale', 'warning', 'Not reporting'],
    ['Offline', 'stale', 'danger', 'Offline'],
    ['Offline', 'fresh', 'danger', 'Offline'],
    ['Online', 'unknown', 'success', 'Online'],
    ['Offline', 'offline', 'danger', 'Offline'],
    [null, null, 'neutral', 'Unknown'],
  ])('reads %s health with %s data as %s "%s"', (health, freshness, tone, label) => {
    expect(deviceStatus(health, freshness)).toMatchObject({ tone, label })
  })
})
