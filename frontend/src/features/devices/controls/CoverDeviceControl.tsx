import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Slider from '@mui/material/Slider'
import IconButton from '@mui/material/IconButton'
import LinearProgress from '@mui/material/LinearProgress'
import Tooltip from '@mui/material/Tooltip'
import { useMutation } from '@tanstack/react-query'
import { type SyntheticEvent } from 'react'
import type { TypedCoverDevice } from '../../../contracts/typedDeviceContracts'
import { useServerSyncedState } from './useServerSyncedState'
import { formatNumber } from '../../../lib/formatNumber'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  numberValue,
  toggleValue,
  formatCanonicalUnit,
  formatCanonicalToken,
} from './capabilityRendering'
import {
  CapabilityKind,
  CanonicalDeviceType,
  canonicalEnum,
  canonicalNumber,
} from '../../../contracts/capabilityAvailability'

import KeyboardArrowUpIcon from '@mui/icons-material/KeyboardArrowUp'
import KeyboardArrowDownIcon from '@mui/icons-material/KeyboardArrowDown'
import StopIcon from '@mui/icons-material/Stop'
import SwapVertIcon from '@mui/icons-material/SwapVert'
import { describeCoverPosition, describeCoverStatus, isBinaryCover } from './coverPresentation'
import { useCommandErrorMeta } from './commandErrorCopy'

interface CoverDeviceControlProps {
  device: TypedCoverDevice
  canControl?: boolean
  compact?: boolean
}

const CoverCapabilityKeys = {
  position: 'cover.position',
  state: 'cover.state',
  moving: 'cover.moving',
  tiltPercent: 'cover.tiltPercent',
  tiltAngle: 'cover.tiltAngle',
  deviceClass: 'cover.deviceClass',
} as const

export function CoverDeviceControl({
  device,
  canControl = false,
  compact = false,
}: CoverDeviceControlProps) {
  const { id: deviceId } = device

  const model = buildCapabilityModel(device)

  const positionEntry = getCapability(model, CoverCapabilityKeys.position)
  const stateEntry = getCapability(model, CoverCapabilityKeys.state)
  const movingEntry = getCapability(model, CoverCapabilityKeys.moving)
  const tiltPercentEntry = getCapability(model, CoverCapabilityKeys.tiltPercent)
  const deviceClassEntry = getCapability(model, CoverCapabilityKeys.deviceClass)

  const [position, setPosition] = useServerSyncedState(numberValue(positionEntry), 0)
  const positionUnit = formatCanonicalUnit(positionEntry?.unit) || '%'
  const showPosition = positionEntry !== undefined

  const state = stateEntry?.value?.kind === CapabilityKind.Enum ? stateEntry.value.text : null

  const moving = toggleValue(movingEntry)

  const [tiltPercent, setTiltPercent] = useServerSyncedState(numberValue(tiltPercentEntry), 0)
  const tiltPercentUnit = formatCanonicalUnit(tiltPercentEntry?.unit) || '%'
  const showTiltPercent = tiltPercentEntry !== undefined
  const canTiltPercent = canControl && (tiltPercentEntry?.controllable ?? false)

  const tiltAngleEntry = getCapability(model, CoverCapabilityKeys.tiltAngle)
  const [tiltAngle, setTiltAngle] = useServerSyncedState(numberValue(tiltAngleEntry), 0)
  const tiltAngleUnit = formatCanonicalUnit(tiltAngleEntry?.unit) || '°'
  const showTiltAngle = tiltAngleEntry !== undefined
  const canTiltAngle = canControl && (tiltAngleEntry?.controllable ?? false)

  const deviceClass = deviceClassEntry?.value?.kind === CapabilityKind.Enum
    ? deviceClassEntry.value.text
    : null

  const deviceClassLabel = deviceClass === 'garage' ? 'Garage door' : formatCanonicalToken(deviceClass)

  const isBinaryCoverValue = isBinaryCover(deviceClass, showPosition)

  const canActuate = canControl && (stateEntry?.controllable ?? true)
  const canPosition = canControl && (positionEntry?.controllable ?? true)

  const { motion, openness } = describeCoverStatus({
    position: numberValue(positionEntry),
    positionUnit,
    deviceClass,
    state,
    moving,
  })
  const isMoving = motion !== null

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: ReturnType<typeof canonicalEnum>[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Cover, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  const isCommandPending = canonicalCommandMutation.isPending

  const handleStateCommand = (token: 'open' | 'close' | 'stop') => {
    if (!canActuate) return
    canonicalCommandMutation.mutate([canonicalEnum(CoverCapabilityKeys.state, token)])
  }

  const handlePositionCommit = (_: Event | SyntheticEvent, value: number | number[]) => {
    if (!canPosition) return
    canonicalCommandMutation.mutate([canonicalNumber(CoverCapabilityKeys.position, value as number)])
  }

  const handleTiltPercentCommit = (_: Event | SyntheticEvent, value: number | number[]) => {
    if (!canTiltPercent) return
    canonicalCommandMutation.mutate([canonicalNumber(CoverCapabilityKeys.tiltPercent, value as number)])
  }

  const handleTiltAngleCommit = (_: Event | SyntheticEvent, value: number | number[]) => {
    if (!canTiltAngle) return
    canonicalCommandMutation.mutate([canonicalNumber(CoverCapabilityKeys.tiltAngle, value as number)])
  }

  if (compact) {
    const hasPositionValue = numberValue(positionEntry) !== null
    return (
      <Box sx={{ width: '100%', minWidth: 120 }}>
        <Box sx={{ display: 'flex', justifyContent: 'space-between', gap: 1.5, mb: 0.5 }}>
          <Typography variant="caption" color="textSecondary">
            {motion !== null ? `${motion}...` : (openness ?? 'Idle')}
          </Typography>
          {hasPositionValue && (
            <Typography variant="caption" sx={{ fontWeight: 600 }}>
              {formatNumber(position, positionUnit)}
            </Typography>
          )}
        </Box>
        {hasPositionValue && (
          <LinearProgress
            variant="determinate"
            value={position}
            sx={{ height: 6, borderRadius: 3 }}
          />
        )}
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ alignItems: 'center', width: '100%', py: 1 }}>
      {deviceClass !== null && (
        <Box sx={{ width: '100%', display: 'flex', justifyContent: 'flex-start' }}>
          <Chip
            label={deviceClassLabel}
            size="small"
            variant="outlined"
            color="default"
            aria-label={`Device class: ${deviceClassLabel}`}
          />
        </Box>
      )}

      <Stack direction="row" spacing={4} sx={{ alignItems: 'center', width: '100%', justifyContent: 'center' }}>
        <Box
          sx={{
            width: 60,
            height: 120,
            border: '3px solid',
            borderColor: 'divider',
            borderRadius: 1,
            position: 'relative',
            bgcolor: 'background.paper',
            overflow: 'hidden',
            boxShadow: 1
          }}
        >
          <Box
            sx={{
              position: 'absolute',
              top: 0,
              left: 0,
              right: 0,
              height: `${100 - position}%`,
              bgcolor: 'text.secondary',
              opacity: 0.8,
              transition: 'height 0.5s ease-in-out',
              display: 'flex',
              alignItems: 'flex-end',
              justifyContent: 'center',
              pb: 0.5
            }}
          >
            <Box sx={{ width: '80%', height: 2, bgcolor: 'rgba(255,255,255,0.3)', mb: 1 }} />
          </Box>
          {isMoving && (
             <Box
               sx={{
                 position: 'absolute',
                 top: '50%',
                 left: '50%',
                 transform: 'translate(-50%, -50%)',
                 animation: 'pulse 1.5s infinite',
                 display: 'flex',
                 alignItems: 'center',
                 justifyContent: 'center',
                 color: 'primary.main',
               }}
             >
               {motion === 'Opening' && <KeyboardArrowUpIcon sx={{ fontSize: '2rem' }} />}
               {motion === 'Closing' && <KeyboardArrowDownIcon sx={{ fontSize: '2rem' }} />}
               {motion === 'Moving' && <SwapVertIcon sx={{ fontSize: '2rem' }} />}
             </Box>
          )}
        </Box>

        <Stack spacing={1}>
          <Tooltip title="Open">
            <span>
              <IconButton
                onClick={() => handleStateCommand('open')}
                disabled={!canActuate || isCommandPending}
                color="primary"
                size="large"
                aria-label="Open"
              >
                <KeyboardArrowUpIcon fontSize="large" />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title="Stop">
            <span>
              <IconButton
                onClick={() => handleStateCommand('stop')}
                disabled={!canActuate || isCommandPending}
                color="primary"
                size="large"
                aria-label="Stop"
              >
                <StopIcon fontSize="large" />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title="Close">
            <span>
              <IconButton
                onClick={() => handleStateCommand('close')}
                disabled={!canActuate || isCommandPending}
                color="primary"
                size="large"
                aria-label="Close"
              >
                <KeyboardArrowDownIcon fontSize="large" />
              </IconButton>
            </span>
          </Tooltip>
        </Stack>
      </Stack>

      {showPosition && (
        <Box sx={{ width: '100%', px: 4 }}>
          <Stack direction="row" sx={{ justifyContent: 'space-between', mb: 1 }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }}>{positionEntry?.label ?? 'Position'}</Typography>
            <Typography variant="body2" color="textSecondary">
              {describeCoverPosition({ position, positionUnit, deviceClass })}
            </Typography>
          </Stack>
          <Slider
            value={position}
            onChange={(_, v) => setPosition(v as number)}
            onChangeCommitted={handlePositionCommit}
            disabled={!canPosition || isCommandPending}
            min={positionEntry?.min ?? 0}
            max={positionEntry?.max ?? 100}
            valueLabelDisplay="auto"
            valueLabelFormat={(v) => isBinaryCoverValue ? (v > 0 ? 'Open' : 'Closed') : `${formatNumber(v, positionUnit)}`}
          />
        </Box>
      )}

      {showTiltPercent && (
        <Box sx={{ width: '100%', px: 4 }}>
          <Stack direction="row" sx={{ justifyContent: 'space-between', mb: 1 }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }}>{tiltPercentEntry?.label ?? 'Tilt'}</Typography>
            <Typography variant="body2" color="textSecondary">{formatNumber(tiltPercent, tiltPercentUnit)}</Typography>
          </Stack>
          <Slider
            value={tiltPercent}
            onChange={(_, v) => setTiltPercent(v as number)}
            onChangeCommitted={handleTiltPercentCommit}
            disabled={!canTiltPercent || isCommandPending}
            min={tiltPercentEntry?.min ?? 0}
            max={tiltPercentEntry?.max ?? 100}
            valueLabelDisplay="auto"
            valueLabelFormat={(v) => `${formatNumber(v, tiltPercentUnit)}`}
            aria-label="Tilt percent"
          />
        </Box>
      )}

      {showTiltAngle && (
        <Box sx={{ width: '100%', px: 4 }}>
          <Stack direction="row" sx={{ justifyContent: 'space-between', mb: 1 }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }}>{tiltAngleEntry?.label ?? 'Tilt angle'}</Typography>
            <Typography variant="body2" color="textSecondary">{formatNumber(tiltAngle, tiltAngleUnit)}</Typography>
          </Stack>
          <Slider
            value={tiltAngle}
            onChange={(_, v) => setTiltAngle(v as number)}
            onChangeCommitted={handleTiltAngleCommit}
            disabled={!canTiltAngle || isCommandPending}
            min={tiltAngleEntry?.min ?? 0}
            max={tiltAngleEntry?.max ?? 360}
            valueLabelDisplay="auto"
            valueLabelFormat={(v) => `${formatNumber(v, tiltAngleUnit)}`}
            aria-label="Tilt angle"
          />
        </Box>
      )}

      <style dangerouslySetInnerHTML={{ __html: `
        @keyframes pulse {
          0% { opacity: 0.4; transform: translate(-50%, -50%) scale(0.9); }
          50% { opacity: 1; transform: translate(-50%, -50%) scale(1.1); }
          100% { opacity: 0.4; transform: translate(-50%, -50%) scale(0.9); }
        }
      `}} />
    </Stack>
  )
}
