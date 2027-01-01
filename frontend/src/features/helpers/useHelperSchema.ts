import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'

export function useHelperSchema(enabled: boolean) {
  const { data } = useQuery({
    queryKey: queryKeys.expressionContextSchema('helper'),
    queryFn: ({ signal }) => apiClient.expressions.getContextSchema('helper', signal),
    enabled,
    staleTime: 0,
  })
  return data?.namespaces
}
