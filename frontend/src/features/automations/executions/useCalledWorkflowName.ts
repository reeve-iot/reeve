import { useCallback } from 'react'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'

export function useCalledWorkflowName(enabled: boolean) {
  const { data } = useQuery({
    queryKey: queryKeys.workflows,
    queryFn: ({ signal }) => apiClient.workflows.list(signal),
    enabled,
  })

  return useCallback(
    (workflowId: string): string | null => data?.find((workflow) => workflow.id === workflowId)?.name ?? null,
    [data],
  )
}

export function calledWorkflowLabel(name: string | null): string {
  return name ? `Called workflow: ${name}` : 'Called workflow'
}
