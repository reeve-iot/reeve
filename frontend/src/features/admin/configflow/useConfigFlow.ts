import { useMutation } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import type { ConfigFlowSubmitRequest } from '../../../contracts/generated/configFlow'

export function useConfigFlow() {
  const startMutation = useMutation({
    mutationFn: (pluginTypeId: string) =>
      apiClient.configFlow.start({ pluginTypeId }),
  })

  const submitMutation = useMutation({
    mutationFn: ({ flowId, payload }: { flowId: string; payload: ConfigFlowSubmitRequest }) =>
      apiClient.configFlow.submit(flowId, payload),
  })

  const abortMutation = useMutation({
    mutationFn: (flowId: string) => apiClient.configFlow.abort(flowId),
  })

  return { startMutation, submitMutation, abortMutation }
}
