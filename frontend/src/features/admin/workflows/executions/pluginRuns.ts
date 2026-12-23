import type { WorkflowExecutionStateStatus } from '../../../../contracts/automationContracts'

export const TERMINAL_EXECUTION_STATUSES: readonly WorkflowExecutionStateStatus[] = ['Completed', 'Failed', 'Cancelled']

export const LIVE_EXECUTION_STATUSES: readonly WorkflowExecutionStateStatus[] = [
  'Pending',
  'Running',
  'Sleeping',
  'Waiting',
  'Suspended',
]

export function executionPath(executionId: string): string {
  return `/app/admin/workflows/executions/${executionId}`
}

export function pluginRunsPath(pluginTypeId: string): string {
  const query = new URLSearchParams()
  query.set('pluginTypeId', pluginTypeId)
  for (const status of LIVE_EXECUTION_STATUSES) query.append('status', status)
  return `/app/admin/workflows/executions?${query}`
}

export function versionText(version: number): number | string {
  return version === 0 ? 'Not reported' : version
}
