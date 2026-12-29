import { describe, expect, it } from 'vitest'
import type { RetainedVolumeSummary } from '../../../contracts/generated/workloads'
import { restoreParameters, undecidedVolumes } from './retainedRestore'

function volume(id: string, volumeId: string): RetainedVolumeSummary {
  return {
    id,
    volumeId,
    pluginTypeId: 'matter-bridge',
    workloadId: 'matter-bridge',
    resourceName: `claim-${id}`,
    criticality: 'Critical',
    criticalityDescription: null,
    size: '256Mi',
    provider: 'Docker',
    sourceWorkloadInstanceId: 'source',
    retainedAtUtc: '2026-12-01T00:00:00Z',
  }
}

describe('undecidedVolumes', () => {
  it('leaves nothing to decide once one of several kept copies of a volume is restored', () => {
    const volumes = [volume('older', 'fabric'), volume('newer', 'fabric')]

    expect(undecidedVolumes(volumes, { newer: { volumeId: 'fabric', resourceName: 'claim-newer' } })).toEqual([])
  })

  it('still asks about the other copy when one is started fresh', () => {
    const volumes = [volume('older', 'fabric'), volume('newer', 'fabric')]

    expect(undecidedVolumes(volumes, { newer: 'fresh' }).map((v) => v.id)).toEqual(['older'])
  })

  it('asks about a volume whose sibling with another id is restored', () => {
    const volumes = [volume('a', 'fabric'), volume('b', 'cache')]

    expect(undecidedVolumes(volumes, { a: { volumeId: 'fabric', resourceName: 'claim-a' } }).map((v) => v.id)).toEqual([
      'b',
    ])
  })
})

describe('restoreParameters', () => {
  it('binds only the restored volumes', () => {
    expect(restoreParameters({ a: { volumeId: 'fabric', resourceName: 'claim-a' }, b: 'fresh' })).toEqual({
      'existingClaim.fabric': 'claim-a',
    })
  })
})
