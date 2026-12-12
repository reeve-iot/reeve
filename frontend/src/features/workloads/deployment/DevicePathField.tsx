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
import type { WorkloadDeviceDiscoveryResponse, WorkloadDisclosure, WorkloadNodeDevice } from '../../../contracts/generated/workloads'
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

interface PickerOption {
  value: string
  text: string
}

function kubernetesPickerOptions(nodeDevices: WorkloadNodeDevice[], slot: DeviceSlot | null): PickerOption[] {
  return nodeDevices
    .filter((d) => typeof d.devicePath === 'string' && d.devicePath.length > 0)
    .filter((d) => slot?.deviceKind == null || d.deviceKind === slot.deviceKind)
    .map((d) => ({
      value: d.devicePath,
      text: d.label ? `${d.devicePath} — ${d.label}` : `${d.devicePath} (${d.nodeName})`,
    }))
}

function dockerPickerOptions(devices: WorkloadDeviceDiscoveryResponse['devices']): PickerOption[] {
  return devices
    .filter((d) => typeof d.path === 'string' && d.path.length > 0)
    .map((d) => ({ value: d.path, text: d.path }))
}

function renderDiscoveryStart(name: string, start: () => void) {
  return (
    <Box>
      <Button
        data-testid={`device-discovery-start-${name}`}
        variant="outlined"
        size="small"
        onClick={start}
      >
        Discover devices
      </Button>
    </Box>
  )
}

interface DiscoveryPanelState {
  name: string
  disclosure: WorkloadDisclosure | undefined
  disclosureSeverity: 'error' | 'info'
  isPending: boolean
  isError: boolean
  acknowledged: boolean
  setAcknowledged: (value: boolean) => void
  privilegedInstallOn: boolean
  run: () => void
}

function renderDiscoveryPanel(state: DiscoveryPanelState) {
  const { name, disclosure } = state
  return (
    <Stack spacing={1} data-testid={`device-discovery-panel-${name}`}>
      {state.isPending && !disclosure ? (
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
          <CircularProgress size={16} />
          <Typography variant="caption" color="textSecondary">
            Loading the device-discovery disclosure…
          </Typography>
        </Stack>
      ) : null}
      {disclosure ? (
        <Alert severity={state.disclosureSeverity} data-testid={`device-discovery-disclosure-${name}`}>
          {disclosure.label}
        </Alert>
      ) : null}
      {state.isError ? (
        <Alert severity="error" data-testid={`device-discovery-error-${name}`}>
          Device discovery failed. Enter the device path manually below.
        </Alert>
      ) : null}
      <FormControlLabel
        data-testid={`device-discovery-ack-${name}`}
        control={
          <Checkbox
            checked={state.acknowledged}
            onChange={(event) => state.setAcknowledged(event.target.checked)}
          />
        }
        label="I acknowledge this one-shot helper reads the host /dev/serial/by-id directory."
      />
      {!state.privilegedInstallOn && <CapabilitySwitchedOffNotice />}
      <Box>
        <Button
          data-testid={`device-discovery-run-${name}`}
          variant="contained"
          size="small"
          disabled={!state.acknowledged || !state.privilegedInstallOn || state.isPending}
          title={state.privilegedInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
          onClick={state.run}
        >
          Run discovery
        </Button>
      </Box>
    </Stack>
  )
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
    if (isKubernetes) return kubernetesPickerOptions(nodeDevices, slot)
    if (isDocker && discovery.data?.ran) return dockerPickerOptions(discovery.data.devices)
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

      {isDocker
        ? opened
          ? renderDiscoveryPanel({
              name: param.name,
              disclosure,
              disclosureSeverity,
              isPending: discovery.isPending,
              isError: discovery.isError,
              acknowledged,
              setAcknowledged,
              privilegedInstallOn,
              run: () => discovery.mutate(true),
            })
          : renderDiscoveryStart(param.name, () => {
              setOpened(true)
              discovery.mutate(false)
            })
        : null}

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
