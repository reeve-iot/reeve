import { useCallback, useEffect, useMemo } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import type { UserPreferencesResponse } from '../../contracts/generated/dashboards'
import { apiClient } from '../../lib/api'
import { FAVOURITES_MUTATION_KEY, FAVOURITES_MUTATION_SCOPE } from '../../lib/favouritesMutation'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'
import type { NavigationGroup, NavigationItem } from '../layout/pluginNav'
import { canUseAdvanced } from './canUseAdvanced'
import { resolveViewMode, type ViewMode } from './viewMode'
import { useViewModeStore, viewModeGuards } from './viewModeStore'

export interface UseViewModeOptions {
  navGroups: readonly NavigationGroup[]
  dashboardItem: NavigationItem
}

export interface UseViewModeResult {
  mode: ViewMode
  canUseAdvanced: boolean
  setMode: (mode: ViewMode) => Promise<void>
}

const EMPTY_PERMISSIONS: readonly string[] = []

const preferencesQueryOptions = {
  queryKey: queryKeys.userPreferences.me,
  queryFn: ({ signal }: { signal: AbortSignal }) => apiClient.users.getMyPreferences(signal),
} as const

export function useViewMode({ navGroups, dashboardItem }: UseViewModeOptions): UseViewModeResult {
  const queryClient = useQueryClient()
  const user = useAuthStore((state) => state.user)
  const storedMode = useViewModeStore((state) => state.mode)
  const applyModeLocally = useViewModeStore((state) => state.setMode)

  const preferencesQuery = useQuery(preferencesQueryOptions)
  const preferences = preferencesQuery.data

  const writeMutation = useMutation({
    mutationKey: FAVOURITES_MUTATION_KEY,
    scope: FAVOURITES_MUTATION_SCOPE,
    mutationFn: ({ mode, baseline }: { mode: ViewMode; baseline: UserPreferencesResponse }) => {
      const current =
        queryClient.getQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me) ?? baseline
      return apiClient.users.updateMyPreferences({
        favoriteDeviceIds: current.favoriteDeviceIds,
        customProperties: { ...current.customProperties, viewMode: mode },
      })
    },
    onError: () => {
      viewModeGuards.hasDeferredWrite = true
    },
    onSuccess: (_data, { mode }) => {
      queryClient.setQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me, (previous) =>
        previous
          ? {
              ...previous,
              customProperties: { ...previous.customProperties, viewMode: mode },
            }
          : previous,
      )
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.userPreferences.me })
    },
  })

  const writePreferences = writeMutation.mutateAsync

  const writeMergedPreferences = useCallback(
    async (mode: ViewMode, baseline: UserPreferencesResponse) => {
      try {
        await writePreferences({ mode, baseline })
      } catch {
        viewModeGuards.hasDeferredWrite = true
      }
    },
    [writePreferences],
  )

  const setMode = useCallback(
    async (mode: ViewMode) => {
      viewModeGuards.userInteracted = true
      applyModeLocally(mode)

      let baseline: UserPreferencesResponse | undefined
      try {
        baseline = await queryClient.query({ ...preferencesQueryOptions, staleTime: 'static' })
      } catch {
        baseline = undefined
      }

      if (!baseline) {
        viewModeGuards.hasDeferredWrite = true
        return
      }

      viewModeGuards.hasDeferredWrite = false
      await writeMergedPreferences(mode, baseline)
    },
    [applyModeLocally, queryClient, writeMergedPreferences],
  )

  useEffect(() => {
    if (!preferences) return
    if (viewModeGuards.hasReconciled) return
    viewModeGuards.hasReconciled = true
    if (viewModeGuards.userInteracted) return
    applyModeLocally(resolveViewMode(preferences.customProperties))
  }, [preferences, applyModeLocally])

  useEffect(() => {
    if (!preferences) return
    if (!viewModeGuards.hasDeferredWrite) return
    viewModeGuards.hasDeferredWrite = false
    void writeMergedPreferences(useViewModeStore.getState().mode, preferences)
  }, [preferences, writeMergedPreferences])

  const permissions = user?.permissions ?? EMPTY_PERMISSIONS
  const features = user?.features ?? undefined
  const advancedAvailable = useMemo(
    () => canUseAdvanced(permissions, navGroups, dashboardItem, features),
    [permissions, navGroups, dashboardItem, features],
  )

  return useMemo(
    () => ({
      mode: advancedAvailable ? storedMode : 'basic',
      canUseAdvanced: advancedAvailable,
      setMode,
    }),
    [advancedAvailable, storedMode, setMode],
  )
}
