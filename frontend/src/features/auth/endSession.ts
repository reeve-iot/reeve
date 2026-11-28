import { beginNewSessionGeneration, queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { clearCachedViewMode } from '../viewMode/viewMode'
import { resetViewModeStore } from '../viewMode/viewModeStore'
import { resetCriticalLanding } from '../home/criticalLanding'
import { useAuthStore } from './authStore'
import { clearBindingVerifier } from './challengeBinding'
import { clearProviderRoundTrip } from './stepUpProviderRoundTrip'

export function endSession(): void {
  const { status, user, clearSession } = useAuthStore.getState()
  if (status === 'anonymous') return

  const hadPrincipal = user !== null || status === 'pending-password-change'

  clearSession()

  if (!hadPrincipal) return

  clearCachedViewMode()
  resetViewModeStore()

  clearBindingVerifier()
  resetCriticalLanding()

  clearProviderRoundTrip()

  beginNewSessionGeneration()

  queryClient.removeQueries({ queryKey: queryKeys.userPreferences.me })
}
