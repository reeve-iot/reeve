import { describe, expect, it } from 'vitest'
import type { WorkloadInstanceListResponse, WorkloadInstanceSummary } from '../../contracts/generated/workloads'
import { unsettledWorkloadOf } from './pluginWorkloadHealth'

const PLUGIN = '11111111-1111-4111-8111-111111111111'
const OTHER = '22222222-2222-4222-8222-222222222222'

function summary(workloadId: string, state: string, stateMessage: string | null = null, pluginInstanceId = PLUGIN): WorkloadInstanceSummary {
  return {
    id: crypto.randomUUID(), pluginInstanceId, pluginTypeId: 'acme.sim', workloadId, state, stateReason: 'Provisioning',
    stateMessage, observeOnly: false, restartCount: 0,
  }
}

function list(instances: WorkloadInstanceSummary[], aggregateState: string | null, anySuspended = false): WorkloadInstanceListResponse {
  return { instances, pluginHealth: [{ pluginInstanceId: PLUGIN, aggregateState, anySuspended }] }
}

describe('unsettledWorkloadOf', () => {
  it('names the worst workload and its reason while the aggregate is not settled', () => {
    const health = unsettledWorkloadOf(PLUGIN, list([
      summary('api', 'Healthy'),
      summary('sim', 'Degraded', 'Deploy stalled for over 10 min: 0/1 ready.'),
      summary('sim', 'Healthy', null, OTHER),
    ], 'Degraded'))

    expect(health).toEqual({ state: 'Degraded', message: 'Deploy stalled for over 10 min: 0/1 ready.' })
  })

  it.each(['Healthy', 'ExternallyManaged', null])('leaves the card alone when the aggregate is %s', (aggregate) => {
    expect(unsettledWorkloadOf(PLUGIN, list([summary('sim', aggregate ?? 'Suspended')], aggregate, aggregate === null))).toBeNull()
  })

  it('ignores a suspended workload beside healthy ones, as the aggregate does', () => {
    expect(unsettledWorkloadOf(PLUGIN, list([summary('api', 'Healthy'), summary('sim', 'Suspended')], 'Healthy', true))).toBeNull()
  })

  it('leaves the card alone for a plugin with no workloads or before the list loads', () => {
    expect(unsettledWorkloadOf(OTHER, list([summary('sim', 'Failed')], 'Failed'))).toBeNull()
    expect(unsettledWorkloadOf(PLUGIN, undefined)).toBeNull()
  })
})
