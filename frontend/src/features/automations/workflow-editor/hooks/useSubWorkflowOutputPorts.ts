import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import type { PortInfo } from '../utils/portUtils'
import { readStoredPortType } from '../utils/portUtils'
import { useEditorPortTypes } from '../store/workflowEditorStore'
import type { WorkflowParameter } from '../types/workflow'

export function useSubWorkflowOutputPorts(workflowId: string | null | undefined): PortInfo[] {
  const enabled = typeof workflowId === 'string' && workflowId.length > 0

  const { data } = useQuery({
    queryKey: queryKeys.workflow(workflowId ?? ''),
    queryFn: () => apiClient.workflows.get(workflowId as string),
    enabled,
    staleTime: 5 * 60 * 1000,
  })

  const portTypes = useEditorPortTypes()

  return useMemo(() => {
    if (!data?.outputParametersJson) return []
    try {
      const params = JSON.parse(data.outputParametersJson) as WorkflowParameter[]
      if (!Array.isArray(params)) return []
      return params.map((p) => ({
        name: p.name,
        displayName: p.displayName ?? p.name,
        isRequired: p.isRequired ?? false,
        type: readStoredPortType(portTypes, p.type),
      }))
    } catch {
      return []
    }
  }, [data, portTypes])
}
