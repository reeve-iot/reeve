import { useEffect } from 'react'
import { useQueryClient, type QueryKey } from '@tanstack/react-query'
import { deviceModelFindingsChangedSchema, type FindingObjectType } from '../../contracts/alertContracts'
import { subscribeToDeviceModelFindings } from '../../lib/deviceFindingsEvents'
import { useAuthStore } from '../auth/authStore'

export function useInvalidateOnModelFindings(keys: readonly QueryKey[], objectTypes: readonly FindingObjectType[], options: { enabled?: boolean } = {}) {
  const user = useAuthStore((state) => state.user)
  const queryClient = useQueryClient()
  const enabled = !!user && (options.enabled ?? true)
  const keysJson = JSON.stringify(keys)
  const typesJson = JSON.stringify(objectTypes)
  useEffect(() => {
    if (!enabled) return undefined
    const stableKeys = JSON.parse(keysJson) as QueryKey[]
    const types = JSON.parse(typesJson) as FindingObjectType[]
    const refresh = () => { for (const queryKey of stableKeys) void queryClient.invalidateQueries({ queryKey, exact: true }) }
    return subscribeToDeviceModelFindings((payload) => {
      const parsed = deviceModelFindingsChangedSchema.safeParse(payload)
      if (!parsed.success || parsed.data.objects.some((item) => types.includes(item.objectType))) refresh()
    }, refresh)
  }, [queryClient, keysJson, typesJson, enabled])
}
