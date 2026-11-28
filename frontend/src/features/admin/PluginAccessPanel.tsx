import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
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

function requiredRevokeMessage(error: unknown): string | null {
  const e = error as { errorCode?: string; data?: { missingRequiredCodes?: unknown } } | null
  if (!e || e.errorCode !== 'required_permissions_missing') return null
  const codes = e.data?.missingRequiredCodes
  if (!Array.isArray(codes) || codes.length === 0) {
    return 'That change would remove a permission this plugin cannot run without, so it was not saved.'
  }
  const labels = codes.map((c) => permissionLabel(String(c))).join(', ')
  return `This plugin cannot run without ${labels}, so that change was not saved.`
}

export interface PluginAccessPanelProps {
  pluginTypeId: string
  canManage: boolean
  configFields?: readonly PluginConfigFieldResponse[]
}

export function PluginAccessPanel({ pluginTypeId, canManage: hasManagePermission, configFields }: PluginAccessPanelProps) {
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const canManage = hasManagePermission && pluginInstallOn
  const query = useQuery({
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
    const key = pluginTypeId + JSON.stringify([grantedCodesOf(data), data.deviceTypesGranted, data.hostsGranted ?? [], data.allHostsGranted])
    if (seededKey !== key) {
      setSeededKey(key)
      setDraftCodes(grantedCodesOf(data))
      setDraftTypes(data.deviceTypesGranted)
      setRestrictingTypes(data.deviceTypesRequested.length === 0 && data.deviceTypesGranted.length > 0)
      setDraftHosts(data.allHostsGranted ? ['*'] : (data.hostsGranted ?? []))
    }
  }

  const saveMutation = useMutation({
    mutationFn: (req: UpdatePluginPermissionsRequest) =>
      apiClient.pluginPermissions.update(pluginTypeId, req),
    onSuccess: () => {
      setShowNudge(true)
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPermissions(pluginTypeId) })
    },
  })

  if (query.isLoading || !data || draftCodes === null || draftTypes === null || draftHosts === null) {
    return <Box sx={{ p: 1, display: 'flex', justifyContent: 'center' }}><CircularProgress size={20} /></Box>
  }
  if (query.error) {
    return <Alert severity="error" role="alert">{(query.error as Error).message}</Alert>
  }

  const requestedRows = data.permissions.filter((p) => p.requested)
  const grantedCodes = grantedCodesOf(data)
  const requestedHosts = data.hostsRequested ?? []
  const hasAnyRequested = requestedRows.length > 0 || data.deviceTypesRequested.length > 0 || requestedHosts.length > 0
  const effectiveGrantedHosts = data.allHostsGranted ? ['*'] : (data.hostsGranted ?? [])
  const dirty =
    JSON.stringify([...draftCodes].sort()) !== JSON.stringify([...grantedCodes].sort()) ||
    JSON.stringify([...draftTypes].sort()) !== JSON.stringify([...data.deviceTypesGranted].sort()) ||
    JSON.stringify([...draftHosts].sort()) !== JSON.stringify([...effectiveGrantedHosts].sort())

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

      {data.missingRequiredCodes.length > 0 && (
        <Alert severity="warning" data-testid="access-required-missing" sx={{ mb: 1 }}>
          This plugin declares it cannot work without{' '}
          {data.missingRequiredCodes.map((c) => permissionLabel(c)).join(', ')}. It is running without{' '}
          {data.missingRequiredCodes.length > 1 ? 'them' : 'it'} — grant{' '}
          {data.missingRequiredCodes.length > 1 ? 'them' : 'it'} below, or uninstall the plugin.
        </Alert>
      )}

      {!hasAnyRequested ? (
        <Typography variant="body2" color="textSecondary" data-testid="access-baseline">
          Baseline access only (logging, its own devices, its own private storage). No special permissions requested.
        </Typography>
      ) : (
        <Stack spacing={0.5}>
          {requestedRows.map(({ code, granted, required }) => {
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
                        onChange={(_, c) => toggleCode(code, c)}
                        sx={{ pt: 0.25, pl: 0 }}
                        slotProps={{ input: { 'aria-label': `grant ${code}` } }}
                      />
                    }
                    label={
                      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
                        <span>{permissionLabel(code)}</span>
                        <Chip
                          label={granted ? 'Granted' : 'Denied'}
                          size="small"
                          color={granted ? 'success' : 'default'}
                          variant={granted ? 'filled' : 'outlined'}
                        />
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
                    <Chip
                      label={granted ? 'Granted' : 'Denied'}
                      size="small"
                      color={granted ? 'success' : 'default'}
                      variant={granted ? 'filled' : 'outlined'}
                    />
                    <Chip label={risk === 'high' ? 'high' : 'medium'} size="small" variant="outlined" />
                  </>
                )}
              </Box>
            )
          })}
        </Stack>
      )}

      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>Device types</Typography>
      {data.deviceTypesRequested.length > 0 ? (
        <Stack direction="row" spacing={0.5} sx={{ flexWrap: 'wrap' }}>
          {data.deviceTypesRequested.map((type) =>
            canManage ? (
              <FormControlLabel
                key={type}
                data-testid={`manage-devtype-${type}`}
                control={
                  <Checkbox
                    size="small"
                    checked={draftTypes.includes(type)}
                    onChange={(_, c) => toggleType(type, c)}
                    slotProps={{ input: { 'aria-label': `grant device type ${type}` } }}
                  />
                }
                label={type}
              />
            ) : (
              <Chip key={type} label={`${type}: ${data.deviceTypesGranted.includes(type) ? 'Granted' : 'Denied'}`} size="small" />
            ),
          )}
        </Stack>
      ) : canManage ? (
        restrictingTypes ? (
          <Box>
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 0.5 }}>
              <Typography variant="body2" color="textSecondary">Limit to specific device types:</Typography>
              <Button
                size="small"
                data-testid="access-devtype-restrict-clear"
                onClick={() => { setRestrictingTypes(false); setDraftTypes([]) }}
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
                      onChange={(_, c) => toggleType(type, c)}
                      slotProps={{ input: { 'aria-label': `restrict to device type ${type}` } }}
                    />
                  }
                  label={type}
                />
              ))}
            </Stack>
          </Box>
        ) : (
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
            <Typography variant="body2" color="textSecondary" data-testid="access-devtypes-all">All device types.</Typography>
            <Button size="small" data-testid="access-devtype-restrict-toggle" onClick={() => setRestrictingTypes(true)}>
              Restrict…
            </Button>
          </Box>
        )
      ) : (
        <Typography variant="body2" color="textSecondary" data-testid="access-devtypes-all">All device types.</Typography>
      )}

      {requestedHosts.length > 0 && (
        <>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>Network hosts</Typography>
          <Stack spacing={0.5}>
            {requestedHosts.map((host) =>
              canManage ? (
                <FormControlLabel
                  key={host}
                  data-testid={`manage-host-${host}`}
                  sx={{ alignItems: 'flex-start', m: 0 }}
                  control={
                    <Checkbox
                      size="small"
                      checked={draftHosts.includes(host)}
                      onChange={(_, c) => toggleHost(host, c)}
                      sx={{ pt: 0.25, pl: 0 }}
                      slotProps={{ input: { 'aria-label': `grant network host ${hostAccessibleName(host, configFields)}` } }}
                    />
                  }
                  label={
                    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
                      <span>{hostLabel(host, configFields)}</span>
                      {host === '*' && <Chip label="any host" size="small" color="error" variant="outlined" />}
                      <Chip
                        label={effectiveGrantedHosts.includes(host) ? 'Granted' : 'Denied'}
                        size="small"
                        color={effectiveGrantedHosts.includes(host) ? 'success' : 'default'}
                        variant={effectiveGrantedHosts.includes(host) ? 'filled' : 'outlined'}
                      />
                    </Box>
                  }
                />
              ) : (
                <Chip key={host} label={`${hostLabel(host, configFields)}: ${effectiveGrantedHosts.includes(host) ? 'Granted' : 'Denied'}`} size="small" />
              ),
            )}
          </Stack>
        </>
      )}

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

      {canManage && (hasAnyRequested || restrictingTypes || dirty) && (
        <Button
          size="small"
          variant="contained"
          data-testid="access-save"
          sx={{ mt: 1 }}
          disabled={!dirty || saveMutation.isPending}
          onClick={() => saveMutation.mutate({ grantedCodes: draftCodes, grantedDeviceTypes: draftTypes, grantedHosts: draftHosts })}
        >
          {saveMutation.isPending ? 'Saving...' : 'Save permissions'}
        </Button>
      )}
    </Box>
  )
}
