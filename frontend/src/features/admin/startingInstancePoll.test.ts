import { describe, expect, it } from 'vitest'
import { buildPluginInstance } from '../../test/fixtures'
import { isStartingInstance } from './startingInstancePoll'

describe('isStartingInstance', () => {
  it('keeps watching while the serving replica has not started the instance, whatever the fleet verdict says', () => {
    expect(isStartingInstance(buildPluginInstance({ isEnabled: true, healthStatus: 'Unhealthy', replicaHealthStatus: 'Unknown' }))).toBe(true)
  })

  it('keeps watching while no replica has published a report of the instance yet', () => {
    expect(isStartingInstance(buildPluginInstance({ isEnabled: true, healthStatus: 'Unknown', replicaHealthStatus: 'Healthy' }))).toBe(true)
  })

  it('stops once the instance runs, and never watches a disabled one', () => {
    expect(isStartingInstance(buildPluginInstance({ isEnabled: true, healthStatus: 'Healthy', replicaHealthStatus: 'Healthy' }))).toBe(false)
    expect(isStartingInstance(buildPluginInstance({ isEnabled: false, healthStatus: 'Unknown', replicaHealthStatus: 'Unknown' }))).toBe(false)
  })

  it('ignores the serving replica when the fleet health comes from the replica that hosts the instance', () => {
    expect(isStartingInstance(buildPluginInstance({
      isEnabled: true, healthStatus: 'Healthy', replicaId: 'reeve-1', healthReplicaId: 'reeve-2', replicaHealthStatus: 'Unknown',
    }))).toBe(false)
  })

  it('still watches while the fleet health itself is unknown, wherever it comes from', () => {
    expect(isStartingInstance(buildPluginInstance({
      isEnabled: true, healthStatus: 'Unknown', replicaId: 'reeve-1', healthReplicaId: 'reeve-2', replicaHealthStatus: 'Unknown',
    }))).toBe(true)
  })

  it('keeps watching an instance the serving replica is itself starting', () => {
    expect(isStartingInstance(buildPluginInstance({
      isEnabled: true, healthStatus: 'Healthy', replicaId: 'reeve-1', healthReplicaId: 'reeve-1', replicaHealthStatus: 'Unknown',
    }))).toBe(true)
  })
})
