import { useState } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Collapse from '@mui/material/Collapse'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { PluginConfigFieldResponse, RequestedPermission } from '../../contracts/generated/plugins'
import type { WorkloadUpdateDiffResponse } from '../../contracts/generated/workloads'
import { everyReviewedWorkload } from '../workloads/update/reviewedInstances'
import { hasAnyAsks } from './pluginUpdateDiff'
import type { GrantSelection } from './pluginUpdateGrant'
import { permissionLabel } from './pluginPermissionLabels'
import { PluginPermissionConsent } from './PluginPermissionConsent'

export interface UpdateAskPermission extends RequestedPermission {
  description?: string
}

export interface PluginUpdateAsksDelta {
  permissions: UpdateAskPermission[]
  deviceTypes: string[]
  hosts: string[]
}

export interface PluginUpdateConsentDiffProps {
  preview: WorkloadUpdateDiffResponse | null
  asks: PluginUpdateAsksDelta
  declinedOptional?: string[]
  checkedAsks: GrantSelection
  onAsksChange: (next: GrantSelection) => void
  fullPrivileges?: string[]
  disabled?: boolean
  configFields?: readonly PluginConfigFieldResponse[]
}

export function PluginUpdateConsentDiff({
  preview,
  asks,
  declinedOptional = [],
  checkedAsks,
  onAsksChange,
  fullPrivileges,
  disabled,
  configFields,
}: PluginUpdateConsentDiffProps) {
  const [showFullList, setShowFullList] = useState(false)

  const diffUnavailable = preview !== null && preview.ok === false

  const workloads = preview ? everyReviewedWorkload(preview) : []
  const escalationRows = distinctRows(
    workloads.flatMap((w) => w.escalations.map((token) => ({ workloadId: w.workloadId, token }))),
  )

  const addedWorkloadIds = preview?.addedWorkloadIds ?? []
  const newRequiredParameters = [...new Set(workloads.flatMap((w) => w.newRequiredParameters))]
  const protocolFloorRaised = preview?.anyProtocolFloorRaised ?? false
  const apiSchemaChanged = preview?.anyApiSchemaChanged ?? false
  const apiSchemaRows = [
    ...new Set(
      workloads.filter((w) => w.apiSchemaChanged).map((w) => `${w.workloadId}: ${w.fromApiSchema} → ${w.toApiSchema}`),
    ),
  ]
  const hasAdditions =
    addedWorkloadIds.length > 0 ||
    newRequiredParameters.length > 0 ||
    protocolFloorRaised ||
    apiSchemaChanged

  const narrowingRows = distinctRows(
    workloads.flatMap((w) => w.narrowings.map((token) => ({ workloadId: w.workloadId, token }))),
  )
  const informationalLines = [
    ...new Set([...workloads.flatMap((w) => w.informationalChanges), ...(preview?.informationalNotes ?? [])]),
  ]
  const hasMinorChanges = narrowingRows.length > 0 || informationalLines.length > 0

  const asksVisible = hasAnyAsks(asks)
  const permissionsWithDescription = asks.permissions.filter((p) => p.description)

  const fullPrivilegeCodes = fullPrivileges ?? []
  const fullListAvailable = fullPrivilegeCodes.length > 0

  return (
    <Stack spacing={2} data-testid="update-consent-diff">
      {diffUnavailable && (
        <Alert severity="warning" data-testid="update-consent-diff-unavailable">
          <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>
            Couldn't determine what changed between versions
          </Typography>
          <Typography variant="body2">
            The full permission set is shown below for review.
          </Typography>
        </Alert>
      )}

      {escalationRows.length > 0 && (
        <Alert severity="error" data-testid="update-consent-escalations">
          <Typography variant="subtitle2" sx={{ fontWeight: 600, mb: 0.5 }}>
            This version asks for broader privileges
          </Typography>
          <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap' }}>
            {escalationRows.map(({ workloadId, token }, i) => (
              <Chip
                key={`${workloadId}-${token}-${i}`}
                size="small"
                color="error"
                label={`${workloadId}: ${token}`}
              />
            ))}
          </Stack>
        </Alert>
      )}

      {asksVisible && (
        <Box data-testid="update-consent-asks">
          <Typography variant="subtitle2" sx={{ fontWeight: 600, mb: 1 }}>
            New permissions and access
          </Typography>
          {permissionsWithDescription.length > 0 && (
            <Stack spacing={0.5} sx={{ mb: 1 }}>
              {permissionsWithDescription.map((p) => (
                <Typography key={p.code} variant="caption" color="textSecondary">
                  {permissionLabel(p.code)}: {p.description}
                </Typography>
              ))}
            </Stack>
          )}
          <PluginPermissionConsent
            requestedPermissions={asks.permissions}
            requestedDeviceTypes={asks.deviceTypes}
            requestedHosts={asks.hosts}
            checkedCodes={checkedAsks.grantedCodes}
            checkedDeviceTypes={checkedAsks.grantedDeviceTypes}
            checkedHosts={checkedAsks.grantedHosts}
            onChangeCodes={(next) => onAsksChange({ ...checkedAsks, grantedCodes: next })}
            onChangeDeviceTypes={(next) => onAsksChange({ ...checkedAsks, grantedDeviceTypes: next })}
            onChangeHosts={(next) => onAsksChange({ ...checkedAsks, grantedHosts: next })}
            disabled={disabled}
            configFields={configFields}
          />
        </Box>
      )}

      {declinedOptional.length > 0 && (
        <Typography variant="caption" color="textSecondary" data-testid="update-consent-declined">
          Not granted, optional, stays off: {declinedOptional.map(permissionLabel).join(', ')}. You can grant it later
          from the plugin's access settings.
        </Typography>
      )}

      {hasAdditions && (
        <Alert severity="warning" data-testid="update-consent-additions">
          <Stack spacing={0.5}>
            {addedWorkloadIds.length > 0 && (
              <Typography variant="body2">New workloads: {addedWorkloadIds.join(', ')}</Typography>
            )}
            {newRequiredParameters.length > 0 && (
              <Typography variant="body2">
                New required parameters: {newRequiredParameters.join(', ')}
              </Typography>
            )}
            {protocolFloorRaised && (
              <Typography variant="body2">The minimum protocol version was raised.</Typography>
            )}
            {apiSchemaChanged && (
              <Typography variant="body2" data-testid="update-consent-api-schema">
                The module↔sidecar contract changed
                {apiSchemaRows.length > 0 ? ` (${apiSchemaRows.join(', ')})` : ''}. Both halves are replaced
                together; the update is held until you accept.
              </Typography>
            )}
          </Stack>
        </Alert>
      )}

      {hasMinorChanges && (
        <Box data-testid="update-consent-minor">
          <Stack spacing={0.5}>
            {narrowingRows.length > 0 && (
              <Typography variant="caption" color="textSecondary">
                Narrowed privileges:{' '}
                {narrowingRows.map(({ workloadId, token }) => `${workloadId}: ${token}`).join(', ')}
              </Typography>
            )}
            {informationalLines.map((line, i) => (
              <Typography key={i} variant="caption" color="textSecondary">
                {line}
              </Typography>
            ))}
          </Stack>
        </Box>
      )}

      {fullListAvailable && (
        <Box>
          <Button
            size="small"
            disabled={disabled}
            onClick={() => setShowFullList((v) => !v)}
          >
            {showFullList ? 'Hide all permissions' : 'Show all permissions'}
          </Button>
          <Collapse in={showFullList} unmountOnExit>
            <Box data-testid="update-consent-full-list-content" sx={{ mt: 1 }}>
              <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap' }}>
                {fullPrivilegeCodes.map((code) => (
                  <Chip key={code} size="small" variant="outlined" label={permissionLabel(code)} />
                ))}
              </Stack>
            </Box>
          </Collapse>
        </Box>
      )}
    </Stack>
  )
}

function distinctRows(rows: { workloadId: string; token: string }[]): { workloadId: string; token: string }[] {
  const seen = new Set<string>()
  return rows.filter((row) => {
    const key = `${row.workloadId}\u0000${row.token}`
    if (seen.has(key)) return false
    seen.add(key)
    return true
  })
}
