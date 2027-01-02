import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import FormControlLabel from '@mui/material/FormControlLabel'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { hostAccessibleName, hostLabel } from './pluginConfigHosts'
import { permissionLabel, permissionRisk } from './pluginPermissionLabels'
import type {
  PluginConfigFieldResponse,
  PluginPermissionsResponse,
  UpdatePluginPermissionsRequest,
} from '../../contracts/generated/plugins'
import { USER_FACING_DEVICE_TYPES } from '../../contracts/deviceTypes'
import { CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../auth/authStore'
import { useSeedQuery } from '../../lib/useSeedQuery'
import { RetryButton } from '../../components/RetryButton'

function requiredRevokeMessage(error: unknown): string | null {
  const e = error as { errorCode?: string; data?: { missingRequiredCodes?: unknown } } | null
  if (e?.errorCode !== 'required_permissions_missing') return null
  const codes = e.data?.missingRequiredCodes
  if (!Array.isArray(codes) || codes.length === 0) {
    return 'That change would remove a permission this plugin cannot run without, so it was not saved.'
  }
  const labels = codes.map((c) => permissionLabel(String(c))).join(', ')
  return `This plugin cannot run without ${labels}, so that change was not saved.`
}

function differsAsSet(a: readonly string[], b: readonly string[]): boolean {
  return JSON.stringify([...a].sort()) !== JSON.stringify([...b].sort())
}

function grantedChip(granted: boolean) {
  return (
    <Chip
      label={granted ? 'Granted' : 'Denied'}
      size="small"
      color={granted ? 'success' : 'default'}
      variant={granted ? 'filled' : 'outlined'}
    />
  )
}

type PermissionRow = PluginPermissionsResponse['permissions'][number]

function renderPermissionRow(
  { code, granted, required }: PermissionRow,
  canManage: boolean,
  draftCodes: string[],
  onToggle: (code: string, checked: boolean) => void,
) {
  const risk = permissionRisk(code)
  const lockedRequired = required && granted
  return (
    <Box
      key={code}
      data-testid={`access-row-${code}`}
      sx={{ display: 'flex', alignItems: 'flex-start', gap: 1, flexWrap: 'wrap' }}
    >
      {canManage ? (
        <FormControlLabel
          data-testid={`manage-toggle-${code}`}
          sx={{ alignItems: 'flex-start', m: 0 }}
          control={
            <Checkbox
              size="small"
              checked={draftCodes.includes(code)}
              disabled={lockedRequired}
              onChange={(_, c) => onToggle(code, c)}
              sx={{ pt: 0.25, pl: 0 }}
              slotProps={{ input: { 'aria-label': `grant ${code}` } }}
            />
          }
          label={
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
              <span>{permissionLabel(code)}</span>
              {grantedChip(granted)}
              {required && (
                <Chip
                  label="required"
                  size="small"
                  variant="outlined"
                  title="The plugin cannot run without this — it cannot be revoked."
                />
              )}
              <Chip label={risk === 'high' ? 'high' : 'medium'} size="small" variant="outlined" />
            </Box>
          }
        />
      ) : (
        <>
          <Typography variant="body2">{permissionLabel(code)}</Typography>
          {grantedChip(granted)}
          <Chip label={risk === 'high' ? 'high' : 'medium'} size="small" variant="outlined" />
        </>
      )}
    </Box>
  )
}

function renderPermissionRows(props: {
  rows: PermissionRow[]
  hasAnyRequested: boolean
  canManage: boolean
  draftCodes: string[]
  onToggle: (code: string, checked: boolean) => void
}) {
  const { rows, hasAnyRequested, canManage, draftCodes, onToggle } = props
  if (!hasAnyRequested) {
    return (
      <Typography variant="body2" color="textSecondary" data-testid="access-baseline">
        Baseline access only (logging, its own devices, its own private storage). No special permissions requested.
      </Typography>
    )
  }
  return (
    <Stack spacing={0.5}>
      {rows.map((row) => renderPermissionRow(row, canManage, draftCodes, onToggle))}
    </Stack>
  )
}

function renderDeviceTypes(props: {
  requested: string[]
  granted: string[]
  canManage: boolean
  draftTypes: string[]
  restrictingTypes: boolean
  onToggle: (type: string, checked: boolean) => void
  onRestrictingChange: (restricting: boolean) => void
  onClearRestriction: () => void
}) {
  const { requested, granted, canManage, draftTypes, restrictingTypes, onToggle, onRestrictingChange, onClearRestriction } = props
  if (requested.length > 0) {
    return (
    <Stack direction="row" spacing={0.5} sx={{ flexWrap: 'wrap' }}>
      {requested.map((type) =>
        canManage ? (
          <FormControlLabel
            key={type}
            data-testid={`manage-devtype-${type}`}
            control={
              <Checkbox
                size="small"
                checked={draftTypes.includes(type)}
                onChange={(_, c) => onToggle(type, c)}
                slotProps={{ input: { 'aria-label': `grant device type ${type}` } }}
              />
            }
            label={type}
          />
        ) : (
          <Chip key={type} label={`${type}: ${granted.includes(type) ? 'Granted' : 'Denied'}`} size="small" />
        ),
      )}
    </Stack>
    )
  }
  if (!canManage) {
    return (
      <Typography variant="body2" color="textSecondary" data-testid="access-devtypes-all">All device types.</Typography>
    )
  }
  if (restrictingTypes) {
    return (
    <Box>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 0.5 }}>
        <Typography variant="body2" color="textSecondary">Limit to specific device types:</Typography>
        <Button
          size="small"
          data-testid="access-devtype-restrict-clear"
          onClick={onClearRestriction}
        >
          All types
        </Button>
      </Box>
      <Stack direction="row" spacing={0.5} sx={{ flexWrap: 'wrap' }}>
        {USER_FACING_DEVICE_TYPES.map((type) => (
          <FormControlLabel
            key={type}
            data-testid={`access-devtype-restrict-row-${type}`}
            control={
              <Checkbox
                size="small"
                checked={draftTypes.includes(type)}
                onChange={(_, c) => onToggle(type, c)}
                slotProps={{ input: { 'aria-label': `restrict to device type ${type}` } }}
              />
            }
            label={type}
          />
        ))}
      </Stack>
    </Box>
    )
  }
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
      <Typography variant="body2" color="textSecondary" data-testid="access-devtypes-all">All device types.</Typography>
      <Button size="small" data-testid="access-devtype-restrict-toggle" onClick={() => onRestrictingChange(true)}>
        Restrict…
      </Button>
    </Box>
  )
}

function renderHosts(props: {
  hosts: string[]
  effectiveGrantedHosts: string[]
  canManage: boolean
  draftHosts: string[]
  configFields: readonly PluginConfigFieldResponse[] | undefined
  onToggle: (host: string, checked: boolean) => void
}) {
  const { hosts, effectiveGrantedHosts, canManage, draftHosts, configFields, onToggle } = props
  return (
    <>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>Network hosts</Typography>
      <Stack spacing={0.5}>
        {hosts.map((host) =>
          canManage ? (
            <FormControlLabel
              key={host}
              data-testid={`manage-host-${host}`}
              sx={{ alignItems: 'flex-start', m: 0 }}
              control={
                <Checkbox
                  size="small"
                  checked={draftHosts.includes(host)}
                  onChange={(_, c) => onToggle(host, c)}
                  sx={{ pt: 0.25, pl: 0 }}
                  slotProps={{ input: { 'aria-label': `grant network host ${hostAccessibleName(host, configFields)}` } }}
                />
              }
              label={
                <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
                  <span>{hostLabel(host, configFields)}</span>
                  {host === '*' && <Chip label="any host" size="small" color="error" variant="outlined" />}
                  {grantedChip(effectiveGrantedHosts.includes(host))}
                </Box>
              }
            />
          ) : (
            <Chip key={host} label={`${hostLabel(host, configFields)}: ${effectiveGrantedHosts.includes(host) ? 'Granted' : 'Denied'}`} size="small" />
          ),
        )}
      </Stack>
    </>
  )
}

function renderMissingRequiredAlert(codes: string[]) {
  if (codes.length === 0) return null
  return (
      <Alert severity="warning" data-testid="access-required-missing" sx={{ mb: 1 }}>
        This plugin declares it cannot work without{' '}
        {codes.map((c) => permissionLabel(c)).join(', ')}. It is running without{' '}
        {codes.length > 1 ? 'them' : 'it'} — grant{' '}
        {codes.length > 1 ? 'them' : 'it'} below, or uninstall the plugin.
      </Alert>
  )
}

function renderSaveButton({ visible, disabled, pending, onSave }: {
  visible: boolean
  disabled: boolean
  pending: boolean
  onSave: () => void
}) {
  if (!visible) return null
  return (
    <Button
      size="small"
      variant="contained"
      data-testid="access-save"
      sx={{ mt: 1 }}
      disabled={disabled}
      onClick={onSave}
    >
      {pending ? 'Saving...' : 'Save permissions'}
    </Button>
  )
}

export interface PluginAccessPanelProps {
  pluginTypeId: string
  canManage: boolean
  configFields?: readonly PluginConfigFieldResponse[]
}

export function PluginAccessPanel({ pluginTypeId, canManage: hasManagePermission, configFields }: PluginAccessPanelProps) {
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const canManage = hasManagePermission && pluginInstallOn
  const query = useSeedQuery({
    queryKey: queryKeys.pluginPermissions(pluginTypeId),
    queryFn: ({ signal }) => apiClient.pluginPermissions.get(pluginTypeId, signal),
  })

  const [draftCodes, setDraftCodes] = useState<string[] | null>(null)
  const [draftTypes, setDraftTypes] = useState<string[] | null>(null)
  const [draftHosts, setDraftHosts] = useState<string[] | null>(null)
  const [restrictingTypes, setRestrictingTypes] = useState(false)
  const [showNudge, setShowNudge] = useState(false)
  const [seededKey, setSeededKey] = useState<string | null>(null)
  const data = query.data
  const grantedCodesOf = (d: PluginPermissionsResponse) => d.permissions.filter((p) => p.granted).map((p) => p.code)
  if (data) {
    if (seededKey !== pluginTypeId) {
      setSeededKey(pluginTypeId)
      setDraftCodes(grantedCodesOf(data))
      setDraftTypes(data.deviceTypesGranted)
      setRestrictingTypes(data.deviceTypesRequested.length === 0 && data.deviceTypesGranted.length > 0)
      setDraftHosts(data.allHostsGranted ? ['*'] : (data.hostsGranted ?? []))
    }
  }

  const saveMutation = useMutation({
    mutationFn: (req: UpdatePluginPermissionsRequest) =>
      apiClient.pluginPermissions.update(pluginTypeId, req),
    onSuccess: (saved) => {
      setShowNudge(true)
      queryClient.setQueryData(queryKeys.pluginPermissions(pluginTypeId), saved)
      setSeededKey(null)
    },
  })

  if (query.isError) {
    return (
      <Alert severity="error" role="alert" action={<RetryButton onRetry={query.refetch} />}>
        {query.error?.message}
      </Alert>
    )
  }
  if (!data || draftCodes === null || draftTypes === null || draftHosts === null) {
    return <Box sx={{ p: 1, display: 'flex', justifyContent: 'center' }}><CircularProgress size={20} /></Box>
  }

  const requestedRows = data.permissions.filter((p) => p.requested)
  const grantedCodes = grantedCodesOf(data)
  const requestedHosts = data.hostsRequested ?? []
  const hasAnyRequested = requestedRows.length > 0 || data.deviceTypesRequested.length > 0 || requestedHosts.length > 0
  const effectiveGrantedHosts = data.allHostsGranted ? ['*'] : (data.hostsGranted ?? [])
  const dirty =
    differsAsSet(draftCodes, grantedCodes) ||
    differsAsSet(draftTypes, data.deviceTypesGranted) ||
    differsAsSet(draftHosts, effectiveGrantedHosts)

  function toggleCode(code: string, checked: boolean) {
    setDraftCodes((prev) => (checked ? Array.from(new Set([...(prev ?? []), code])) : (prev ?? []).filter((c) => c !== code)))
  }
  function toggleType(type: string, checked: boolean) {
    setDraftTypes((prev) => (checked ? Array.from(new Set([...(prev ?? []), type])) : (prev ?? []).filter((t) => t !== type)))
  }
  function toggleHost(host: string, checked: boolean) {
    setDraftHosts((prev) => (checked ? Array.from(new Set([...(prev ?? []), host])) : (prev ?? []).filter((h) => h !== host)))
  }

  return (
    <Box data-testid="plugin-access-panel">
      <Typography variant="subtitle2" sx={{ fontWeight: 600, mb: 0.5 }}>What this plugin can access</Typography>
      {hasManagePermission && !pluginInstallOn ? <CapabilitySwitchedOffNotice sx={{ mb: 1 }} /> : null}

      {renderMissingRequiredAlert(data.missingRequiredCodes)}

      {renderPermissionRows({
        rows: requestedRows,
        hasAnyRequested,
        canManage,
        draftCodes,
        onToggle: toggleCode,
      })}

      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>Device types</Typography>
      {renderDeviceTypes({
        requested: data.deviceTypesRequested,
        granted: data.deviceTypesGranted,
        canManage,
        draftTypes,
        restrictingTypes,
        onToggle: toggleType,
        onRestrictingChange: setRestrictingTypes,
        onClearRestriction: () => {
          setRestrictingTypes(false)
          setDraftTypes([])
        },
      })}

      {requestedHosts.length > 0 && renderHosts({
        hosts: requestedHosts,
        effectiveGrantedHosts,
        canManage,
        draftHosts,
        configFields,
        onToggle: toggleHost,
      })}

      {showNudge && (
        <Alert severity="info" data-testid="access-reload-nudge" sx={{ mt: 1 }}>
          Permission changes apply on the next reload of this plugin.
        </Alert>
      )}
      {saveMutation.error && (
        <Alert severity="error" sx={{ mt: 1 }} data-testid="access-save-error">
          {requiredRevokeMessage(saveMutation.error) ?? (saveMutation.error as Error).message}
        </Alert>
      )}

      {renderSaveButton({
        visible: canManage && (hasAnyRequested || restrictingTypes || dirty),
        disabled: !dirty || saveMutation.isPending,
        pending: saveMutation.isPending,
        onSave: () => saveMutation.mutate({ grantedCodes: draftCodes, grantedDeviceTypes: draftTypes, grantedHosts: draftHosts }),
      })}
    </Box>
  )
}
