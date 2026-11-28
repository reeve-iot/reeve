import React from 'react'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Slider from '@mui/material/Slider'
import { useMutation } from '@tanstack/react-query'
import type { TypedValveDevice } from '../../../contracts/typedDeviceContracts'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  numberValue,
  toggleValue,
  formatCanonicalToken,
} from './capabilityRendering'
import {
  CapabilityKind,
  CanonicalDeviceType,
  canonicalToggle,
  canonicalNumber,
} from '../../../contracts/capabilityAvailability'
import { getCategoryIcon } from '../deviceCategory'
import { useCommandErrorMeta } from './commandErrorCopy'
import { formatNumber } from '../../../lib/formatNumber'

interface ValveDeviceControlProps {
  device: TypedValveDevice
  canControl?: boolean
  compact?: boolean
}

const ValveCapabilityKeys = {
  isOpen: 'valve.isOpen',
  state: 'valve.state',
  position: 'valve.position',
  batteryLow: 'valve.batteryLow',
} as const

export function ValveDeviceControl({
  device,
  canControl = false,
  compact = false,
}: ValveDeviceControlProps) {
  const { id: deviceId } = device

  const model = buildCapabilityModel(device)

  const isOpenEntry = getCapability(model, ValveCapabilityKeys.isOpen)
  const stateEntry = getCapability(model, ValveCapabilityKeys.state)
  const positionEntry = getCapability(model, ValveCapabilityKeys.position)
  const batteryLowEntry = getCapability(model, ValveCapabilityKeys.batteryLow)

  const isOpen = toggleValue(isOpenEntry) ?? false
  const state = stateEntry?.value?.kind === CapabilityKind.Enum ? (stateEntry.value.text ?? null) : null
  const position = numberValue(positionEntry) ?? null
  const batteryLow = toggleValue(batteryLowEntry) ?? false

  const showPosition = positionEntry !== undefined
  const showBatteryLow = batteryLowEntry !== undefined && batteryLow

  const canActuate = canControl && (isOpenEntry?.controllable ?? true)
  const canPosition = canControl && (positionEntry?.controllable ?? true) && showPosition

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: Parameters<typeof apiClient.devices.sendCanonicalCommand>[1]['values']) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Valve, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  const handleOpen = () => {
    if (!canActuate) return
    canonicalCommandMutation.mutate([canonicalToggle(ValveCapabilityKeys.isOpen, true)])
  }

  const handleClose = () => {
    if (!canActuate) return
    canonicalCommandMutation.mutate([canonicalToggle(ValveCapabilityKeys.isOpen, false)])
  }

  const handlePositionChange = (_: Event | React.SyntheticEvent, value: number | number[]) => {
    if (!canPosition || typeof value !== 'number') return
    canonicalCommandMutation.mutate([canonicalNumber(ValveCapabilityKeys.position, value)])
  }

  const isBusy = canonicalCommandMutation.isPending

  const isMoving = state === 'opening' || state === 'closing'
  const statusLabel = isMoving
    ? formatCanonicalToken(state)
    : isOpen ? 'Open' : 'Closed'
  const statusColor = isOpen ? 'success.main' : 'text.secondary'

  if (compact) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        {getCategoryIcon('Valve', { sx: { fontSize: 20, color: statusColor } })}
        <Typography variant="body2" sx={{ color: statusColor, fontWeight: 500 }}>
          {statusLabel}
        </Typography>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ alignItems: 'center', width: '100%', py: 2 }}>
      <Box sx={{ position: 'relative' }}>
        <Box sx={{ color: statusColor }}>
          {getCategoryIcon('Valve', { sx: { fontSize: 80 } })}
        </Box>
        {isBusy && (
          <CircularProgress
            size={90}
            sx={{
              position: 'absolute',
              top: -5,
              left: -5,
              zIndex: 1,
            }}
          />
        )}
      </Box>

      <Stack spacing={0.5} sx={{ alignItems: 'center' }}>
        <Typography variant="h6" sx={{ fontWeight: 600, color: statusColor }}>
          {statusLabel}
        </Typography>
        {showBatteryLow && (
          <Chip label="Battery low" size="small" color="error" variant="outlined" />
        )}
      </Stack>

      <Stack direction="row" spacing={2} sx={{ width: '100%', maxWidth: 300 }}>
        <Button
          fullWidth
          variant="contained"
          color="success"
          onClick={handleOpen}
          disabled={!canActuate || isBusy || isOpen}
        >
          Open
        </Button>
        <Button
          fullWidth
          variant="outlined"
          color="primary"
          onClick={handleClose}
          disabled={!canActuate || isBusy || !isOpen}
        >
          Close
        </Button>
      </Stack>

      {showPosition && position !== null && (
        <Box sx={{ width: '100%', maxWidth: 300 }}>
          <Typography variant="caption" color="textSecondary">
            Position: {formatNumber(position, 'percent')}
          </Typography>
          <Slider
            value={position}
            min={0}
            max={100}
            step={1}
            disabled={!canPosition || isBusy}
            onChangeCommitted={handlePositionChange}
            valueLabelDisplay="auto"
            valueLabelFormat={(v) => formatNumber(v, 'percent')}
            size="small"
          />
        </Box>
      )}
    </Stack>
  )
}
