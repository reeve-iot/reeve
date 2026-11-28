import { describe, expect, it } from 'vitest'

import { sortInstancesWorstFirst, stateSeverityIndex } from './workloadState'

describe('workloadState — canonical severity ranking', () => {
  it('ranks states in the exact worst-first order', () => {
    const canonical = [
      'Failed',
      'VersionSkew',
      'Unknown',
      'Degraded',
      'Deploying',
      'Terminating',
      'Switching',
      'AdoptionPending',
      'PendingConfiguration',
      'ExternallyManaged',
      'Healthy',
    ]
    const indices = canonical.map(stateSeverityIndex)
    expect(indices).toEqual([...indices].sort((a, b) => a - b))
    expect(new Set(indices).size).toBe(canonical.length)
  })

  it('ranks Terminating between Deploying and AdoptionPending (the backend places the transient teardown state low)', () => {
    expect(stateSeverityIndex('Deploying')).toBeLessThan(stateSeverityIndex('Terminating'))
    expect(stateSeverityIndex('Terminating')).toBeLessThan(stateSeverityIndex('AdoptionPending'))
    expect(stateSeverityIndex('Terminating')).toBeLessThan(stateSeverityIndex('Suspended'))
  })

  it('ranks Unknown as WORSE than Degraded', () => {
    expect(stateSeverityIndex('Unknown')).toBeLessThan(stateSeverityIndex('Degraded'))
  })

  it('ranks the states (AdoptionPending / Switching / ExternallyManaged) above Healthy', () => {
    for (const s of ['AdoptionPending', 'Switching', 'ExternallyManaged']) {
      expect(stateSeverityIndex(s)).toBeLessThan(stateSeverityIndex('Healthy'))
    }
  })

  it('treats Suspended as unranked — sorts last, never masking a Failed (orthogonal to health)', () => {
    expect(stateSeverityIndex('Suspended')).toBeGreaterThan(stateSeverityIndex('Healthy'))
  })

  it('ranks an unknown/future state at Unknown severity', () => {
    expect(stateSeverityIndex('SomeFutureState')).toBe(stateSeverityIndex('Unknown'))
    expect(stateSeverityIndex('SomeFutureState')).toBeLessThan(stateSeverityIndex('Healthy'))
    expect(stateSeverityIndex('SomeFutureState')).toBeLessThan(stateSeverityIndex('Suspended'))
  })

  it('sortInstancesWorstFirst orders by severity then workloadId, without mutating the input', () => {
    const make = (id: string, state: string) =>
      ({ id, workloadId: id, state } as unknown as Parameters<typeof sortInstancesWorstFirst>[0][number])
    const input = [make('b-healthy', 'Healthy'), make('a-degraded', 'Degraded'), make('c-failed', 'Failed')]
    const sorted = sortInstancesWorstFirst(input)
    expect(sorted.map((i) => i.workloadId)).toEqual(['c-failed', 'a-degraded', 'b-healthy'])
    expect(input.map((i) => i.workloadId)).toEqual(['b-healthy', 'a-degraded', 'c-failed'])
  })
})
