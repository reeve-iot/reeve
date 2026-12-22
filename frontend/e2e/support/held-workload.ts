import type { APIRequestContext } from '@playwright/test'
import { FatalWaitError } from './api'

export interface WorkloadRow {
  id: string
  pluginTypeId: string
  workloadId: string
  state: string
  stateReason: string
  stateMessage?: string | null
}

export async function readWorkloadRows(api: APIRequestContext): Promise<WorkloadRow[]> {
  const response = await api.get('/api/workloads')
  if (!response.ok()) {
    throw new Error(`GET /api/workloads answered ${response.status()}: ${await response.text()}`)
  }
  return ((await response.json()) as { instances: WorkloadRow[] }).instances
}

export function refuseHeld(workload: WorkloadRow) {
  if (workload.state === 'PendingConfiguration' && workload.stateMessage) {
    throw new FatalWaitError(
      `the workload ${workload.workloadId} of ${workload.pluginTypeId} is held: ${workload.state} (${workload.stateReason}): ${workload.stateMessage}`,
    )
  }
}
