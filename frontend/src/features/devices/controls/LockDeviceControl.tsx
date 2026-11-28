import { cloneElement } from 'react'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import { useMutation } from '@tanstack/react-query'
import type { TypedLockDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  formatCanonicalToken,
  getCapability,
  numberValue,
  toggleValue,
  textValue,
} from './capabilityRendering'
import {
  CapabilityKind,
  CanonicalDeviceType,
  canonicalEnum,
} from '../../../contracts/capabilityAvailability'

import LockIcon from '@mui/icons-material/Lock'
import LockOpenIcon from '@mui/icons-material/LockOpen'
import ReportIcon from '@mui/icons-material/Report'
import HelpIcon from '@mui/icons-material/Help'
import BatteryStdIcon from '@mui/icons-material/BatteryStd'
import DoorFrontIcon from '@mui/icons-material/DoorFront'
import PersonIcon from '@mui/icons-material/Person'
import { useCommandErrorMeta } from './commandErrorCopy'
import { formatNumber } from '../../../lib/formatNumber'

interface LockDeviceControlProps {
  device: TypedLockDevice
  canControl?: boolean
  compact?: boolean
}

const LockCapabilityKeys = {
  lockState: 'lock.lockState',
  batteryLevel: 'lock.batteryLevel',
  batteryLow: 'lock.batteryLow',
  doorState: 'lock.doorState',
  changedBy: 'lock.changedBy',
} as const

export function LockDeviceControl({
  device,
  canControl = false,
  compact = false,
}: LockDeviceControlProps) {
  const { id: deviceId } = device

  const model = buildCapabilityModel(device)

  const lockStateEntry = getCapability(model, LockCapabilityKeys.lockState)
  const batteryLevelEntry = getCapability(model, LockCapabilityKeys.batteryLevel)
  const batteryLowEntry = getCapability(model, LockCapabilityKeys.batteryLow)
  const doorStateEntry = getCapability(model, LockCapabilityKeys.doorState)
  const changedByEntry = getCapability(model, LockCapabilityKeys.changedBy)

  const lockState = lockStateEntry?.value?.kind === CapabilityKind.Enum ? (lockStateEntry.value.text ?? null) : null

  const batteryLevel = numberValue(batteryLevelEntry)
  const batteryLow = toggleValue(batteryLowEntry) ?? false
  const showBattery = batteryLevelEntry !== undefined

  const doorState = doorStateEntry?.value?.kind === CapabilityKind.Enum ? (doorStateEntry.value.text ?? null) : null
  const showDoorState = doorStateEntry !== undefined

  const changedByValue = textValue(changedByEntry)
  const showChangedBy = changedByEntry !== undefined && changedByValue !== null

  const lockStateAllowedTokens = lockStateEntry?.allowedTokens ?? []
  const showUnlatch = lockStateAllowedTokens.includes('unlatched')

  const canActuate = canControl && (lockStateEntry?.controllable ?? true)

  const isTransitional = lockState === 'locking' || lockState === 'unlocking'

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (token: 'locked' | 'unlocked' | 'unlatched') =>
      commands.sendCanonicalCommand(deviceId, {
        deviceType: CanonicalDeviceType.Lock,
        values: [canonicalEnum(LockCapabilityKeys.lockState, token)],
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  const handleLock = () => {
    if (!canActuate) return
    canonicalCommandMutation.mutate('locked')
  }

  const handleUnlock = () => {
    if (!canActuate) return
    canonicalCommandMutation.mutate('unlocked')
  }

  const handleUnlatch = () => {
    if (!canActuate) return
    canonicalCommandMutation.mutate('unlatched')
  }

  const getStatusInfo = () => {
    switch (lockState) {
      case 'locked':
        return {
          icon: <LockIcon sx={{ fontSize: 80 }} />,
          color: 'success.main',
          label: 'Locked',
        }
      case 'unlocked':
        return {
          icon: <LockOpenIcon sx={{ fontSize: 80 }} />,
          color: 'warning.main',
          label: 'Unlocked',
        }
      case 'jammed':
        return {
          icon: <ReportIcon sx={{ fontSize: 80 }} />,
          color: 'error.main',
          label: 'Jammed',
        }
      case 'locking':
        return {
          icon: <LockIcon sx={{ fontSize: 80, opacity: 0.5 }} />,
          color: 'text.secondary',
          label: 'Locking…',
        }
      case 'unlocking':
        return {
          icon: <LockOpenIcon sx={{ fontSize: 80, opacity: 0.5 }} />,
          color: 'text.secondary',
          label: 'Unlocking…',
        }
      case 'unlatched':
        return {
          icon: <LockOpenIcon sx={{ fontSize: 80 }} />,
          color: 'info.main',
          label: 'Unlatched',
        }
      default:
        return {
          icon: <HelpIcon sx={{ fontSize: 80 }} />,
          color: 'text.disabled',
          label: formatCanonicalToken(lockState ?? '') || 'Unknown',
        }
    }
  }

  const getDoorStateLabel = (ds: string): string => {
    switch (ds) {
      case 'open': return 'Door open'
      case 'closed': return 'Door closed'
      case 'opening': return 'Door opening'
      case 'closing': return 'Door closing'
      case 'ajar': return 'Door ajar'
      default: return `Door: ${ds}`
    }
  }

  const getDoorStateColor = (ds: string): 'warning' | 'success' | 'default' | 'info' => {
    switch (ds) {
      case 'open': return 'warning'
      case 'ajar': return 'warning'
      case 'closed': return 'success'
      default: return 'default'
    }
  }

  const status = getStatusInfo()
  const isJammedOrUnknown = lockState === 'jammed' || lockState === 'unknown'
  const isBusy = canonicalCommandMutation.isPending

  if (compact) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        {cloneElement(status.icon, { sx: { fontSize: 20, color: status.color } })}
        <Typography variant="body2" sx={{ color: status.color, fontWeight: 500 }}>
          {status.label}
        </Typography>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ alignItems: 'center', width: '100%', py: 2 }}>
      <Box sx={{ position: 'relative' }}>
        <Box sx={{ color: status.color }}>
          {status.icon}
        </Box>
        {(isBusy || isTransitional) && (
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
        <Typography variant="h6" sx={{ fontWeight: 600 }}>
          {status.label}
        </Typography>
        <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap', justifyContent: 'center' }}>
          {showBattery && batteryLevel != null && (
            <Chip
              icon={<BatteryStdIcon />}
              label={formatNumber(batteryLevel, 'percent')}
              size="small"
              color={batteryLow ? 'error' : 'default'}
              variant="outlined"
              aria-label={`Battery: ${formatNumber(batteryLevel, 'percent')}${batteryLow ? ' (low)' : ''}`}
            />
          )}
          {showDoorState && doorState !== null && (
            <Chip
              icon={<DoorFrontIcon />}
              label={getDoorStateLabel(doorState)}
              size="small"
              color={getDoorStateColor(doorState)}
              variant="outlined"
              data-testid="door-state-chip"
            />
          )}
        </Stack>
        {showChangedBy && (
          <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
            <PersonIcon fontSize="small" sx={{ color: 'text.secondary' }} />
            <Typography variant="caption" color="textSecondary" data-testid="changed-by">
              Last changed by: {changedByValue}
            </Typography>
          </Stack>
        )}
      </Stack>

      <Stack direction="row" spacing={2} sx={{ width: '100%', maxWidth: 360 }}>
        <Button
          fullWidth
          variant="contained"
          color="primary"
          onClick={handleLock}
          disabled={!canActuate || isBusy || isTransitional || lockState === 'locked' || isJammedOrUnknown}
          startIcon={<LockIcon />}
        >
          Lock
        </Button>
        <Button
          fullWidth
          variant="outlined"
          color="primary"
          onClick={handleUnlock}
          disabled={!canActuate || isBusy || isTransitional || lockState === 'unlocked' || isJammedOrUnknown}
          startIcon={<LockOpenIcon />}
        >
          Unlock
        </Button>
        {showUnlatch && (
          <Button
            fullWidth
            variant="outlined"
            color="secondary"
            onClick={handleUnlatch}
            disabled={!canActuate || isBusy || isTransitional || isJammedOrUnknown}
            startIcon={<LockOpenIcon />}
            data-testid="unlatch-button"
          >
            Unlatch
          </Button>
        )}
      </Stack>

      {isJammedOrUnknown && (
        <Typography variant="caption" color="errorText">
          The lock is in an error state and cannot be controlled remotely.
        </Typography>
      )}
      {isTransitional && !isBusy && (
        <Typography variant="caption" color="textSecondary">
          Lock mechanism is in motion, please wait…
        </Typography>
      )}
    </Stack>
  )
}
