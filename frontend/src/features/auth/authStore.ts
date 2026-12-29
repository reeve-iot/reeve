import { create } from 'zustand'
import type { CapabilitySwitch } from '../../contracts/capabilitySwitches'
import type { CurrentUser } from '../../contracts/generated/identity'
import { tearDownSessionState } from '../../lib/queryClient'

type AuthStatus = 'unknown' | 'anonymous' | 'pending-password-change' | 'authenticated'

interface AuthState {
  status: AuthStatus
  user: CurrentUser | null
  lowBackupCodes: boolean

  setAuthenticated: (user: CurrentUser) => void
  setPendingPasswordChange: () => void
  updateCurrentUser: (user: CurrentUser) => void
  flagLowBackupCodes: () => void
  acknowledgeLowBackupCodes: () => void
  clearSession: () => void
}

const initialState = {
  status: 'unknown' as AuthStatus,
  user: null,
  lowBackupCodes: false,
}

export const useAuthStore = create<AuthState>((set, get) => ({
  ...initialState,

  setAuthenticated: (user) => {
    const previous = get().user
    if (previous && previous.id !== user.id) {
      tearDownSessionState()
    }
    set({
      status: 'authenticated',
      user,
    })
  },

  setPendingPasswordChange: () => {
    set({
      status: 'pending-password-change',
      user: null,
      lowBackupCodes: false,
    })
  },

  flagLowBackupCodes: () => {
    set({ lowBackupCodes: true })
  },

  acknowledgeLowBackupCodes: () => {
    set({ lowBackupCodes: false })
  },

  updateCurrentUser: (user) => {
    if (get().status !== 'authenticated') return
    set({ user })
  },

  clearSession: () => {
    if (get().user) {
      tearDownSessionState()
    }
    set({
      status: 'anonymous',
      user: null,
      lowBackupCodes: false,
    })
  },
}))

export function resetAuthStore() {
  useAuthStore.setState({ ...initialState, status: 'unknown' })
}

export function hasPermission(permissionCode: string, permissions: string[]) {
  return permissions.includes(permissionCode)
}

const NO_PERMISSIONS: string[] = []

export function usePermissions(): string[] {
  return useAuthStore((state) => state.user?.permissions ?? NO_PERMISSIONS)
}

export const INTEGRATION_VIEW_PERMISSIONS = ['integrations.view', 'integrations.manage']

export function useCanViewIntegrations() {
  return useHasAnyPermission(...INTEGRATION_VIEW_PERMISSIONS)
}

export function useCanManageIntegrations() {
  return useHasAnyPermission('integrations.manage')
}

export function useCanSeeHouseholdLocations() {
  return useHasAnyPermission('locations.view', 'home.manage')
}

export function useHasAnyPermission(...codes: string[]) {
  return useAuthStore((state) => codes.some((code) => state.user?.permissions.includes(code) ?? false))
}

export function useIsCapabilityOn(capability: CapabilitySwitch) {
  return useAuthStore((state) => state.user?.features?.[capability] !== false)
}

export function useIsFeatureManaged(feature: string) {
  return useAuthStore((state) => state.user?.features?.managedFeatures?.includes(feature) ?? false)
}
