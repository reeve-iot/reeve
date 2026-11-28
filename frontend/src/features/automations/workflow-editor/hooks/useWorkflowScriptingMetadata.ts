import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import type { WorkflowScriptingMetadataResponse } from '../../../../contracts/generated/automations'

export interface UseWorkflowScriptingMetadataOptions {
  enabled?: boolean
}

export interface UseWorkflowScriptingMetadataResult {
  data: WorkflowScriptingMetadataResponse | undefined
  isLoading: boolean
  isError: boolean
  error: unknown
}

export function useWorkflowScriptingMetadata({
  enabled = false,
}: UseWorkflowScriptingMetadataOptions = {}): UseWorkflowScriptingMetadataResult {
  const { data, isLoading, isError, error } = useQuery({
    queryKey: queryKeys.workflowScriptingMetadata,
    queryFn: ({ signal }) => apiClient.workflowBlocks.scriptingMetadata(signal),
    enabled,
    staleTime: 5 * 60 * 1000,
  })

  return { data, isLoading, isError, error }
}
