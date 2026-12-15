import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { RequestedPermission } from '../../contracts/generated/plugins'
import type { WorkloadUpdateDiffResponse } from '../../contracts/generated/workloads'
import { workloadQueryKeys } from '../workloads/queryKeys'
import type { WorkloadWizardStepId } from '../workloads/wizard/wizardTypes'
import { additionalUpdateAsks, type GrantSelection } from './pluginUpdateGrant'
import {
  hasAnyAsks,
  isCleanUpdateDiff,
  unavailablePreview,
  updateWizardSteps,
  type UpdateAsksDelta,
} from './pluginUpdateDiff'

export interface UseUpdateDiffInput {
  open: boolean
  isUpdate: boolean
  updateForInstanceId?: string
  pluginTypeId?: string
  version: string | null
  currentVersion?: string | null
  requested: RequestedPermission[]
  requestedTypes: string[]
  requestedHosts: string[]
}

export interface UseUpdateDiffResult {
  steps: WorkloadWizardStepId[]
  asks: UpdateAsksDelta
  cleanUpdate: boolean
  consentPreview: WorkloadUpdateDiffResponse | null
  diffPending: boolean
  currentGrant: GrantSelection
}

export interface CurrentPluginGrant {
  grant: GrantSelection
  declaredCodes: string[]
  isSuccess: boolean
  isPending: boolean
}

export function useCurrentPluginGrant(pluginTypeId: string | undefined, enabled: boolean): CurrentPluginGrant {
  const permissionsQuery = useQuery({
    queryKey: queryKeys.pluginPermissions(pluginTypeId ?? ''),
    queryFn: ({ signal }) => apiClient.pluginPermissions.get(pluginTypeId!, signal),
    enabled: enabled && !!pluginTypeId,
    retry: false,
  })
  const data = permissionsQuery.data
  return {
    grant: {
      grantedCodes: (data?.permissions ?? []).filter((p) => p.granted).map((p) => p.code),
      grantedDeviceTypes: data?.deviceTypesGranted ?? [],
      grantedHosts: data?.allHostsGranted ? ['*'] : (data?.hostsGranted ?? []),
    },
    declaredCodes: (data?.permissions ?? []).map((p) => p.code),
    isSuccess: permissionsQuery.isSuccess,
    isPending: enabled && !!pluginTypeId && permissionsQuery.isPending,
  }
}

export function useUpdateDiff({
  open,
  isUpdate,
  updateForInstanceId,
  pluginTypeId,
  version,
  currentVersion,
  requested,
  requestedTypes,
  requestedHosts,
}: UseUpdateDiffInput): UseUpdateDiffResult {
  const previewEnabled = open && isUpdate && !!version
  const grantEnabled = open && isUpdate && !!pluginTypeId

  const updatePreviewQuery = useQuery({
    queryKey: workloadQueryKeys.updatePreview(updateForInstanceId ?? '', version ?? ''),
    queryFn: ({ signal }) =>
      apiClient.workloads.updates.preview(
        { moduleInstanceId: updateForInstanceId!, toVersion: version! },
        signal,
      ),
    enabled: previewEnabled,
    retry: false,
  })

  const current = useCurrentPluginGrant(pluginTypeId, grantEnabled)
  const currentGrant = current.grant

  const asks: UpdateAsksDelta = additionalUpdateAsks(
    requested,
    requestedTypes,
    requestedHosts,
    currentGrant.grantedCodes,
    currentGrant.grantedDeviceTypes,
    currentGrant.grantedHosts,
    current.declaredCodes,
  )

  const updateDiffResolved = updatePreviewQuery.isSuccess && current.isSuccess
  const resolvedPreview = isUpdate && updateDiffResolved ? (updatePreviewQuery.data ?? null) : null
  const cleanUpdate = isUpdate && isCleanUpdateDiff(resolvedPreview, asks)

  const previewError = updatePreviewQuery.error
  const consentPreview = useMemo<WorkloadUpdateDiffResponse | null>(
    () =>
      updatePreviewQuery.isError
        ? unavailablePreview({
            error:
              previewError instanceof Error
                ? previewError.message
                : 'The update preview could not be loaded.',
            pluginInstanceId: updateForInstanceId,
            fromVersion: currentVersion,
            toVersion: version,
          })
        : (updatePreviewQuery.data ?? null),
    [
      updatePreviewQuery.isError,
      updatePreviewQuery.data,
      previewError,
      updateForInstanceId,
      currentVersion,
      version,
    ],
  )

  const steps = updateWizardSteps({ isUpdate, preview: resolvedPreview, hasAsks: hasAnyAsks(asks) })

  const diffPending =
    (previewEnabled && updatePreviewQuery.isPending) || current.isPending

  return { steps, asks, cleanUpdate, consentPreview, diffPending, currentGrant }
}
