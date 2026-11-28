import { MutationCache, QueryClient } from '@tanstack/react-query'
import { readClusterNotice } from './apiErrors'
import type { AutomationNotification } from '../features/devices/useDeviceRealtimeSync'
import { clearCachedViewMode } from '../features/viewMode/viewMode'
import { resetViewModeStore } from '../features/viewMode/viewModeStore'
import { useDashboardStore } from '../features/dashboard/store/dashboardStore'
import { resetWorkflowEditorStore } from '../features/automations/workflow-editor/store/workflowEditorStore'
import { clearHiddenPresenceDevices } from '../features/geofences/useHiddenPresenceDevices'
import { isCriticalCommandDeclined } from '../features/devices/critical/criticalCommandDeclined'

export interface ResidentFacingErrorCopy {
  title?: string
  message: string
  byStatus?: Record<number, string>
  byErrorCode?: Record<string, string>
}

function readResidentFacingCopy(meta: unknown): ResidentFacingErrorCopy | undefined {
  if (typeof meta !== 'object' || meta === null) return undefined
  const candidate = (meta as { residentFacingError?: unknown }).residentFacingError
  if (typeof candidate !== 'object' || candidate === null) return undefined
  const message = (candidate as { message?: unknown }).message
  if (typeof message !== 'string' || message.length === 0) return undefined
  return candidate as ResidentFacingErrorCopy
}

function residentFacingMessage(copy: ResidentFacingErrorCopy, error: unknown): string {
  const errorCode = (error as { errorCode?: unknown } | null | undefined)?.errorCode
  if (typeof errorCode === 'string') {
    const byErrorCode = copy.byErrorCode?.[errorCode]
    if (typeof byErrorCode === 'string' && byErrorCode.length > 0) return byErrorCode
  }
  const status = (error as { status?: unknown } | null | undefined)?.status
  if (typeof status === 'number') {
    const byStatus = copy.byStatus?.[status]
    if (typeof byStatus === 'string' && byStatus.length > 0) return byStatus
  }
  return copy.message
}

function dispatchMutationError(error: unknown, meta: unknown): void {
  const raw = error instanceof Error ? error.message : String(error)
  const copy = readResidentFacingCopy(meta)

  if (copy !== undefined) {
    console.debug('[mutation] failed (resident-facing copy substituted):', raw)
  }

  const notification: AutomationNotification = {
    title: copy?.title ?? 'Command failed',
    message: copy === undefined ? raw : residentFacingMessage(copy, error),
    level: 'error',
    timestamp: new Date().toISOString(),
  }
  window.dispatchEvent(new CustomEvent<AutomationNotification>('reeve:notification', { detail: notification }))
}

function dispatchClusterNotification(title: string, message: string): void {
  const notification: AutomationNotification = {
    title,
    message,
    level: 'warning',
    timestamp: new Date().toISOString(),
  }
  window.dispatchEvent(new CustomEvent<AutomationNotification>('reeve:notification', { detail: notification }))
}

export function announceUnconfirmedWrite(title: string, notice: string): void {
  dispatchClusterNotification(title, notice)
  void queryClient.invalidateQueries()
}

export function announceSkippedWrite(skipped: string): void {
  dispatchClusterNotification('Cluster', `Saved. Skipped by the cluster: ${skipped}.`)
}

export function createGlobalMutationCache(): MutationCache {
  return new MutationCache({
    onError: (error, _variables, _context, mutation) => {
      if (readClusterNotice(error) !== undefined) {
        return
      }
      if (isCriticalCommandDeclined(error)) {
        return
      }
      if (mutation.options.onError) {
        return
      }
      dispatchMutationError(error, mutation.options.meta)
    },
  })
}

export const queryClient = new QueryClient({
  mutationCache: createGlobalMutationCache(),
  defaultOptions: {
    queries: {
      retry: 1,
      refetchOnWindowFocus: false,
      staleTime: 30_000,
      gcTime: 60_000,
    },
  },
})

export function tearDownSessionState(): void {
  beginNewSessionGeneration()
  queryClient.clear()
  clearCachedViewMode()
  resetViewModeStore()
  useDashboardStore.getState().exitEditMode()
  resetWorkflowEditorStore()
  clearHiddenPresenceDevices()
}

let sessionGeneration = 0

export function beginNewSessionGeneration(): void {
  sessionGeneration += 1
}

export function currentSessionGeneration(): number {
  return sessionGeneration
}

export function isSessionGenerationStale(generation: number | undefined): boolean {
  return generation !== undefined && generation !== sessionGeneration
}
