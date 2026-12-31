import { useCallback, useEffect, useMemo } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'

import { apiClient } from '../../lib/api'
import { FAVOURITES_MUTATION_KEY, FAVOURITES_MUTATION_SCOPE } from '../../lib/favouritesMutation'
import { adoptCustomProperty } from '../../lib/preferencesCache'
import { currentSessionGeneration, isSessionGenerationStale } from '../../lib/queryClient'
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

export function useViewMode({ navGroups, dashboardItem }: UseViewModeOptions): UseViewModeResult {
  const queryClient = useQueryClient()
  const user = useAuthStore((state) => state.user)
  const storedMode = useViewModeStore((state) => state.mode)
  const applyModeLocally = useViewModeStore((state) => state.setMode)

  const { data: preferences } = useQuery({
    queryKey: queryKeys.userPreferences.me,
    queryFn: ({ signal }) => apiClient.users.getMyPreferences(signal),
  })

  const writeMutation = useMutation({
    mutationKey: FAVOURITES_MUTATION_KEY,
    scope: FAVOURITES_MUTATION_SCOPE,
    mutationFn: (mode: ViewMode) =>
      apiClient.users.updateMyPreferences({ customProperties: { viewMode: mode } }),
    onMutate: () => ({ sessionGeneration: currentSessionGeneration() }),
    onError: () => {
      viewModeGuards.hasDeferredWrite = true
    },
    onSuccess: (answer, _mode, context) => {
      if (isSessionGenerationStale(context.sessionGeneration)) return
      adoptCustomProperty(queryClient, 'viewMode', answer)
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.userPreferences.me })
    },
  })

  const writeMode = writeMutation.mutateAsync

  const persistMode = useCallback(
    async (mode: ViewMode) => {
      try {
        await writeMode(mode)
      } catch {
        viewModeGuards.hasDeferredWrite = true
      }
    },
    [writeMode],
  )

  const setMode = useCallback(
    async (mode: ViewMode) => {
      viewModeGuards.userInteracted = true
      applyModeLocally(mode)
      viewModeGuards.hasDeferredWrite = false
      await persistMode(mode)
    },
    [applyModeLocally, persistMode],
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
    void persistMode(useViewModeStore.getState().mode)
  }, [preferences, persistMode])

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
