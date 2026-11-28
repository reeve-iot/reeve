import { useMutation } from '@tanstack/react-query'
import { useMemo, useState } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import CircularProgress from '@mui/material/CircularProgress'
import FormControlLabel from '@mui/material/FormControlLabel'
import MenuItem from '@mui/material/MenuItem'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'
import type { WorkloadNodeDevice } from '../../../contracts/generated/workloads'
import type { DeviceSlot } from './workloadParameters'

import type { WorkloadProviderName } from '../wizard/wizardTypes'

export interface DevicePathFieldParam {
  name: string
  displayName: string
  required: boolean
}

export interface DevicePathFieldProps {
  param: DevicePathFieldParam
  value: string
  onChange: (value: string) => void
  provider: WorkloadProviderName | null
  nodeDevices: WorkloadNodeDevice[]
  slot: DeviceSlot | null
  helperText?: string
}

export function DevicePathField({
  param,
  value,
  onChange,
  provider,
  nodeDevices,
  slot,
  helperText,
}: DevicePathFieldProps) {
  const testId = `param-field-${param.name}`
  const label = param.displayName + (param.required ? ' *' : '')

  const isKubernetes = provider === 'kubernetes'
  const isDocker = provider === 'docker'

  const privilegedInstallOn = useIsCapabilityOn('privilegedInstall')
  const [opened, setOpened] = useState(false)
  const [acknowledged, setAcknowledged] = useState(false)
  const discovery = useMutation({
    mutationFn: (ack: boolean) => apiClient.workloads.deviceDiscovery(ack),
  })

  const pickerOptions = useMemo<{ value: string; text: string }[]>(() => {
    if (isKubernetes) {
      return nodeDevices
        .filter((d) => typeof d.devicePath === 'string' && d.devicePath.length > 0)
        .filter((d) => slot?.deviceKind == null || d.deviceKind === slot.deviceKind)
        .map((d) => ({
          value: d.devicePath,
          text: d.label ? `${d.devicePath} — ${d.label}` : `${d.devicePath} (${d.nodeName})`,
        }))
    }
    if (isDocker && discovery.data?.ran) {
      return discovery.data.devices
        .filter((d) => typeof d.path === 'string' && d.path.length > 0)
        .map((d) => ({ value: d.path, text: d.path }))
    }
    return []
  }, [isKubernetes, isDocker, nodeDevices, discovery.data, slot])

  const disclosure = discovery.data?.disclosure
  const disclosureSeverity = disclosure?.severity === 'danger' ? 'error' : 'info'

  return (
    <Stack spacing={1} data-testid={`device-path-${param.name}`}>
      {pickerOptions.length > 0 ? (
        <TextField
          data-testid={`device-path-discovered-${param.name}`}
          select
          label="Discovered device paths"
          size="small"
          value={pickerOptions.some((o) => o.value === value) ? value : ''}
          onChange={(event) => onChange(event.target.value)}
          slotProps={{ inputLabel: { shrink: true } }}
          fullWidth
        >
          {pickerOptions.map((option) => (
            <MenuItem key={option.value} value={option.value}>
              {option.text}
            </MenuItem>
          ))}
        </TextField>
      ) : null}

      {isKubernetes && pickerOptions.length === 0 && nodeDevices.length > 0 && slot?.deviceKind != null ? (
        <Alert severity="info" data-testid={`device-path-none-of-kind-${param.name}`}>
          {`No ${slot.deviceKind} device has been discovered on any node. Enter the path manually if you know it.`}
        </Alert>
      ) : null}

      {isKubernetes && nodeDevices.length === 0 ? (
        <Alert severity="info" data-testid={`device-path-nothing-discovered-${param.name}`}>
          Nothing has been discovered yet, so there is no list to pick from. Run a scan on the discovery
          workload to populate it, or enter the path manually if you know it.
        </Alert>
      ) : null}

      {isDocker ? (
        !opened ? (
          <Box>
            <Button
              data-testid={`device-discovery-start-${param.name}`}
              variant="outlined"
              size="small"
              onClick={() => {
                setOpened(true)
                discovery.mutate(false)
              }}
            >
              Discover devices
            </Button>
          </Box>
        ) : (
          <Stack spacing={1} data-testid={`device-discovery-panel-${param.name}`}>
            {discovery.isPending && !disclosure ? (
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                <CircularProgress size={16} />
                <Typography variant="caption" color="textSecondary">
                  Loading the device-discovery disclosure…
                </Typography>
              </Stack>
            ) : null}
            {disclosure ? (
              <Alert severity={disclosureSeverity} data-testid={`device-discovery-disclosure-${param.name}`}>
                {disclosure.label}
              </Alert>
            ) : null}
            {discovery.isError ? (
              <Alert severity="error" data-testid={`device-discovery-error-${param.name}`}>
                Device discovery failed. Enter the device path manually below.
              </Alert>
            ) : null}
            <FormControlLabel
              data-testid={`device-discovery-ack-${param.name}`}
              control={
                <Checkbox
                  checked={acknowledged}
                  onChange={(event) => setAcknowledged(event.target.checked)}
                />
              }
              label="I acknowledge this one-shot helper reads the host /dev/serial/by-id directory."
            />
            {!privilegedInstallOn && <CapabilitySwitchedOffNotice />}
            <Box>
              <Button
                data-testid={`device-discovery-run-${param.name}`}
                variant="contained"
                size="small"
                disabled={!acknowledged || !privilegedInstallOn || discovery.isPending}
                title={privilegedInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
                onClick={() => discovery.mutate(true)}
              >
                Run discovery
              </Button>
            </Box>
          </Stack>
        )
      ) : null}

      <TextField
        data-testid={testId}
        label={label}
        size="small"
        type="text"
        value={value}
        onChange={(event) => onChange(event.target.value)}
        required={param.required}
        helperText={helperText}
        fullWidth
      />
    </Stack>
  )
}
