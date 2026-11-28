import { useEffect, useState } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import FormControlLabel from '@mui/material/FormControlLabel'
import FormGroup from '@mui/material/FormGroup'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { PluginConfigFieldResponse, RequestedPermission } from '../../contracts/generated/plugins'
import { hostAccessibleName, hostLabel } from './pluginConfigHosts'
import { permissionLabel, permissionRisk } from './pluginPermissionLabels'

export interface PluginPermissionConsentProps {
  requestedPermissions: RequestedPermission[]
  requestedDeviceTypes: string[]
  requestedHosts: string[]
  checkedCodes: string[]
  checkedDeviceTypes: string[]
  checkedHosts: string[]
  onChangeCodes: (next: string[]) => void
  onChangeDeviceTypes: (next: string[]) => void
  onChangeHosts: (next: string[]) => void
  disabled?: boolean
  lockRequired?: boolean
  allowDeviceTypeRestriction?: boolean
  restrictableDeviceTypes?: string[]
  configFields?: readonly PluginConfigFieldResponse[]
}

function uniqueRequested(requested: RequestedPermission[]): RequestedPermission[] {
  const seen = new Map<string, RequestedPermission>()
  for (const r of requested) {
    const existing = seen.get(r.code)
    seen.set(r.code, { code: r.code, required: (existing?.required ?? false) || r.required })
  }
  return Array.from(seen.values())
}

function uniqueStrings(values: string[]): string[] {
  return Array.from(new Set(values))
}

export function PluginPermissionConsent({
  requestedPermissions,
  requestedDeviceTypes,
  requestedHosts,
  checkedCodes,
  checkedDeviceTypes,
  checkedHosts,
  onChangeCodes,
  onChangeDeviceTypes,
  onChangeHosts,
  disabled,
  lockRequired = true,
  allowDeviceTypeRestriction,
  restrictableDeviceTypes,
  configFields,
}: PluginPermissionConsentProps) {
  const codes = uniqueRequested(requestedPermissions)
  const deviceTypes = uniqueStrings(requestedDeviceTypes)
  const hosts = uniqueStrings(requestedHosts)

  const [restricting, setRestricting] = useState(checkedDeviceTypes.length > 0)

  useEffect(() => {
    if (!lockRequired) return
    const missing = codes.filter((c) => c.required && !checkedCodes.includes(c.code)).map((c) => c.code)
    if (missing.length > 0) onChangeCodes(uniqueStrings([...checkedCodes, ...missing]))
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [lockRequired, JSON.stringify(codes), JSON.stringify(checkedCodes)])

  function toggleCode(code: string, checked: boolean) {
    onChangeCodes(checked ? uniqueStrings([...checkedCodes, code]) : checkedCodes.filter((c) => c !== code))
  }
  function toggleType(type: string, checked: boolean) {
    onChangeDeviceTypes(checked ? uniqueStrings([...checkedDeviceTypes, type]) : checkedDeviceTypes.filter((t) => t !== type))
  }
  function toggleHost(host: string, checked: boolean) {
    onChangeHosts(checked ? uniqueStrings([...checkedHosts, host]) : checkedHosts.filter((h) => h !== host))
  }

  if (codes.length === 0 && deviceTypes.length === 0 && hosts.length === 0 && !allowDeviceTypeRestriction) {
    return (
      <Box data-testid="perm-none">
        <Typography variant="body2" color="textSecondary">
          No special permissions requested. This plugin runs with baseline access only
          (logging, its own devices, and its own private storage).
        </Typography>
      </Box>
    )
  }

  return (
    <Stack spacing={2}>
      {codes.length > 0 && (
        <Box>
          <Typography variant="subtitle2" sx={{ fontWeight: 600, mb: 0.5 }}>Permissions</Typography>
          <FormGroup>
            {codes.map(({ code, required }) => {
              const checked = checkedCodes.includes(code)
              const risk = permissionRisk(code)
              return (
                <Box key={code} data-testid={`perm-row-${code}`}>
                  <FormControlLabel
                    sx={{ alignItems: 'flex-start', m: 0 }}
                    control={
                      <Checkbox
                        size="small"
                        sx={{ pt: 0.25, pl: 0 }}
                        checked={lockRequired && required ? true : checked}
                        disabled={disabled || (lockRequired && required)}
                        onChange={(_, c) => toggleCode(code, c)}
                        slotProps={{ input: { 'aria-label': `permission ${code}` } }}
                      />
                    }
                    label={
                      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                        <span>{permissionLabel(code)}</span>
                        <Chip
                          label={risk === 'high' ? 'high risk' : 'medium risk'}
                          size="small"
                          color={risk === 'high' ? 'error' : 'warning'}
                          variant="outlined"
                        />
                        {required && <Chip label="required" size="small" variant="outlined" />}
                      </Box>
                    }
                  />
                  {required && !checked && !lockRequired && (
                    <Alert
                      severity="warning"
                      data-testid={`perm-required-warning-${code}`}
                      sx={{ ml: 4, mt: 0.5, py: 0 }}
                    >
                      This plugin will not function without “{permissionLabel(code)}”.
                    </Alert>
                  )}
                </Box>
              )
            })}
          </FormGroup>
        </Box>
      )}

      <Box>
        <Typography variant="subtitle2" sx={{ fontWeight: 600, mb: 0.5 }}>Device types</Typography>
        {deviceTypes.length > 0 ? (
          <FormGroup>
            {deviceTypes.map((type) => (
              <FormControlLabel
                key={type}
                data-testid={`devtype-row-${type}`}
                control={
                  <Checkbox
                    size="small"
                    checked={checkedDeviceTypes.includes(type)}
                    disabled={disabled}
                    onChange={(_, c) => toggleType(type, c)}
                    slotProps={{ input: { 'aria-label': `device type ${type}` } }}
                  />
                }
                label={type}
              />
            ))}
          </FormGroup>
        ) : allowDeviceTypeRestriction && (restrictableDeviceTypes?.length ?? 0) > 0 ? (
          <Box>
            {!restricting ? (
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
                <Typography variant="body2" color="textSecondary" data-testid="devtype-all">
                  All device types.
                </Typography>
                <Button size="small" data-testid="devtype-restrict-toggle" onClick={() => setRestricting(true)}>
                  Restrict…
                </Button>
              </Box>
            ) : (
              <Box>
                <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 0.5 }}>
                  <Typography variant="body2" color="textSecondary">Limit to specific device types:</Typography>
                  <Button
                    size="small"
                    data-testid="devtype-restrict-clear"
                    onClick={() => { setRestricting(false); onChangeDeviceTypes([]) }}
                  >
                    All types
                  </Button>
                </Box>
                <FormGroup>
                  {restrictableDeviceTypes!.map((type) => (
                    <FormControlLabel
                      key={type}
                      data-testid={`devtype-restrict-row-${type}`}
                      control={
                        <Checkbox
                          size="small"
                          checked={checkedDeviceTypes.includes(type)}
                          disabled={disabled}
                          onChange={(_, c) => toggleType(type, c)}
                          slotProps={{ input: { 'aria-label': `restrict to device type ${type}` } }}
                        />
                      }
                      label={type}
                    />
                  ))}
                </FormGroup>
              </Box>
            )}
          </Box>
        ) : (
          <Typography variant="body2" color="textSecondary" data-testid="devtype-all">
            All device types.
          </Typography>
        )}
      </Box>

      {hosts.length > 0 && (
        <Box>
          <Typography variant="subtitle2" sx={{ fontWeight: 600, mb: 0.5 }}>Network access</Typography>
          <FormGroup>
            {hosts.map((host) => (
              <Box key={host} data-testid={`host-row-${host}`}>
                <FormControlLabel
                  sx={{ alignItems: 'flex-start', m: 0 }}
                  control={
                    <Checkbox
                      size="small"
                      sx={{ pt: 0.25, pl: 0 }}
                      checked={checkedHosts.includes(host)}
                      disabled={disabled}
                      onChange={(_, c) => toggleHost(host, c)}
                      slotProps={{ input: { 'aria-label': `network host ${hostAccessibleName(host, configFields)}` } }}
                    />
                  }
                  label={
                    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                      <span>{hostLabel(host, configFields)}</span>
                      {host === '*' && <Chip label="any host" size="small" color="error" variant="outlined" />}
                    </Box>
                  }
                />
              </Box>
            ))}
          </FormGroup>
        </Box>
      )}

    </Stack>
  )
}
