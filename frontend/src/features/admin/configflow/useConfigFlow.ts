import { useMutation, useQueryClient } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { ConfigFlowSubmitRequest } from '../../../contracts/generated/configFlow'

export function useConfigFlow() {
  const queryClient = useQueryClient()

  const startMutation = useMutation({
    mutationFn: (pluginTypeId: string) =>
      apiClient.configFlow.start({ pluginTypeId }),
  })

  const submitMutation = useMutation({
    mutationFn: ({ flowId, payload }: { flowId: string; payload: ConfigFlowSubmitRequest }) =>
      apiClient.configFlow.submit(flowId, payload),
    onSuccess: (response) => {
      if (response.done) {
        void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
        void queryClient.invalidateQueries({ queryKey: queryKeys.pluginTypes })
      }
    },
  })

  const abortMutation = useMutation({
    mutationFn: (flowId: string) => apiClient.configFlow.abort(flowId),
  })

  return { startMutation, submitMutation, abortMutation }
}
