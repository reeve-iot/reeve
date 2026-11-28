import { useAuthStore } from '../auth/authStore'

export function useCanRenameAreas(): boolean {
  return useAuthStore((state) => state.user?.permissions.includes('devices.manage') ?? false)
}
