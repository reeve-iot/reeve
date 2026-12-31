import type { QueryClient } from '@tanstack/react-query'

import type { UserPreferencesResponse } from '../contracts/generated/dashboards'
import { queryKeys } from './queryKeys'

export function updateCachedPreferences(
  queryClient: QueryClient,
  update: (previous: UserPreferencesResponse) => UserPreferencesResponse,
) {
  queryClient.setQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me, (previous) =>
    previous ? update(previous) : previous,
  )
}

export function adoptCustomProperty(queryClient: QueryClient, key: string, answer: UserPreferencesResponse) {
  updateCachedPreferences(queryClient, (previous) => ({
    ...previous,
    customProperties: { ...previous.customProperties, [key]: answer.customProperties[key] },
  }))
}
