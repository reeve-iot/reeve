import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { usableTimeZone } from './startGreeting'

export function useHomeTimeZone({ enabled = true }: { enabled?: boolean } = {}): { timeZone: string | undefined; isPending: boolean } {
  const homeQuery = useQuery({
    queryKey: queryKeys.home,
    queryFn: ({ signal }) => apiClient.home.get(signal),
    retry: false,
    enabled,
  })
  return { timeZone: usableTimeZone(homeQuery.data?.timeZoneId), isPending: homeQuery.isPending }
}
