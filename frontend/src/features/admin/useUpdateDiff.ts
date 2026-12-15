import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { RequestedPermission } from '../../contracts/generated/plugins'
import type { WorkloadUpdateDiffResponse } from '../../contracts/generated/workloads'
import { workloadQueryKeys } from '../workloads/queryKeys'
import type { WorkloadWizardStepId } from '../workloads/wizard/wizardTypes'
import { additionalUpdateAsks, declinedOptionalPermissions, type GrantSelection, type InstalledRequests } from './pluginUpdateGrant'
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
  declinedOptional: string[]
  currentGrant: GrantSelection
  cleanUpdate: boolean
  consentPreview: WorkloadUpdateDiffResponse | null
  diffPending: boolean
  allDeviceTypesGranted: boolean
  grantUnreadable: boolean
  retryGrant: () => void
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

  const permissionsQuery = useQuery({
    queryKey: queryKeys.pluginPermissions(pluginTypeId ?? ''),
    queryFn: ({ signal }) => apiClient.pluginPermissions.get(pluginTypeId!, signal),
    enabled: grantEnabled,
    retry: false,
  })

  const currentGrantedCodes = (permissionsQuery.data?.permissions ?? [])
    .filter((p) => p.granted)
    .map((p) => p.code)
  const currentGrantedTypes = permissionsQuery.data?.deviceTypesGranted ?? []
  const currentGrantedHosts = permissionsQuery.data?.allHostsGranted
    ? ['*']
    : (permissionsQuery.data?.hostsGranted ?? [])

  const allDeviceTypesGranted = permissionsQuery.data?.allDeviceTypesGranted === true

  const installed: InstalledRequests = {
    codes: (permissionsQuery.data?.permissions ?? []).filter((p) => p.requested).map((p) => p.code),
    deviceTypes: permissionsQuery.data?.deviceTypesRequested ?? [],
    hosts: permissionsQuery.data?.hostsRequested ?? [],
  }
  const asks: UpdateAsksDelta = additionalUpdateAsks(
    requested,
    requestedTypes,
    requestedHosts,
    currentGrantedCodes,
    currentGrantedTypes,
    currentGrantedHosts,
    installed,
    allDeviceTypesGranted,
  )
  const declinedOptional = declinedOptionalPermissions(requested, currentGrantedCodes, installed.codes)
  const currentGrant: GrantSelection = {
    grantedCodes: currentGrantedCodes,
    grantedDeviceTypes: currentGrantedTypes,
    grantedHosts: currentGrantedHosts,
  }

  const updateDiffResolved = updatePreviewQuery.isSuccess && permissionsQuery.isSuccess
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
    (previewEnabled && updatePreviewQuery.isPending) || (grantEnabled && permissionsQuery.isPending)

  const grantUnreadable = grantEnabled && permissionsQuery.isError
  const retryGrant = () => {
    void permissionsQuery.refetch()
  }

  return {
    steps,
    asks,
    declinedOptional,
    currentGrant,
    cleanUpdate,
    consentPreview,
    diffPending,
    allDeviceTypesGranted,
    grantUnreadable,
    retryGrant,
  }
}
