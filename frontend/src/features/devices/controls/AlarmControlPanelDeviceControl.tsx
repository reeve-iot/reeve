import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { useMutation } from '@tanstack/react-query'
import type { TypedAlarmControlPanelDevice } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import {
  buildCapabilityModel,
  getCapability,
  toggleValue,
  formatCanonicalToken,
} from './capabilityRendering'
import {
  CapabilityKind,
  CanonicalDeviceType,
  canonicalEnum,
} from '../../../contracts/capabilityAvailability'

import LockIcon from '@mui/icons-material/Lock'
import LockOpenIcon from '@mui/icons-material/LockOpen'
import HomeIcon from '@mui/icons-material/Home'
import FlightTakeoffIcon from '@mui/icons-material/FlightTakeoff'
import NightShelterIcon from '@mui/icons-material/NightShelter'
import BeachAccessIcon from '@mui/icons-material/BeachAccess'
import TuneIcon from '@mui/icons-material/Tune'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import { useCommandErrorMeta } from './commandErrorCopy'

interface AlarmControlPanelDeviceControlProps {
  device: TypedAlarmControlPanelDevice
  canControl?: boolean
  compact?: boolean
}

const AlarmCapabilityKeys = {
  state: 'alarmcontrolpanel.state',
  batteryLow: 'alarmcontrolpanel.batteryLow',
} as const

const ARM_TARGETS = [
  'armed_home',
  'armed_away',
  'armed_night',
  'armed_vacation',
  'armed_custom_bypass',
] as const

const DISARMED = 'disarmed'

type ArmTarget = (typeof ARM_TARGETS)[number]

const ARM_META: Record<ArmTarget, { label: string; Icon: typeof HomeIcon }> = {
  armed_home: { label: 'Home', Icon: HomeIcon },
  armed_away: { label: 'Away', Icon: FlightTakeoffIcon },
  armed_night: { label: 'Night', Icon: NightShelterIcon },
  armed_vacation: { label: 'Vacation', Icon: BeachAccessIcon },
  armed_custom_bypass: { label: 'Custom', Icon: TuneIcon },
}

const ARMED_TOKENS = new Set<string>(ARM_TARGETS)

type AlarmStatusColor = 'error' | 'warning' | 'success' | 'info' | 'default'

function alarmStatusColor(flags: { isTriggered: boolean; isTransitional: boolean; isArmed: boolean; isDisarmed: boolean }): AlarmStatusColor {
  if (flags.isTriggered) return 'error'
  if (flags.isTransitional || flags.isArmed) return 'warning'
  return flags.isDisarmed ? 'success' : 'default'
}

function readAlarmView(device: TypedAlarmControlPanelDevice, canControl: boolean) {
  const model = buildCapabilityModel(device)
  const stateEntry = getCapability(model, AlarmCapabilityKeys.state)
  const batteryLowEntry = getCapability(model, AlarmCapabilityKeys.batteryLow)

  const state = stateEntry?.value?.kind === CapabilityKind.Enum ? stateEntry.value.text : null

  const allowedTokens = stateEntry?.allowedTokens ?? null
  const availableArmTargets: ArmTarget[] = ARM_TARGETS.filter(
    (t) => allowedTokens == null || allowedTokens.includes(t),
  )

  const flags = {
    isArmed: state != null && ARMED_TOKENS.has(state),
    isTriggered: state === 'triggered',
    isTransitional: state === 'pending' || state === 'arming' || state === 'disarming',
    isDisarmed: state === DISARMED,
  }

  return {
    ...flags,
    state,
    availableArmTargets,
    batteryLow: toggleValue(batteryLowEntry),
    canActuate: canControl && (stateEntry?.controllable ?? false),
    statusColor: alarmStatusColor(flags),
    statusLabel: state == null ? 'Unknown' : formatCanonicalToken(state),
  }
}

function useAlarmControl(device: TypedAlarmControlPanelDevice, canControl: boolean) {
  const { id: deviceId } = device

  const view = readAlarmView(device, canControl)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const canonicalCommandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (token: string) =>
      commands.sendCanonicalCommand(deviceId, {
        deviceType: CanonicalDeviceType.AlarmControlPanel,
        values: [canonicalEnum(AlarmCapabilityKeys.state, token)],
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })

  const buttonsDisabled = !view.canActuate || canonicalCommandMutation.isPending || view.isTransitional

  const handleArm = (token: string) => {
    if (!view.canActuate) return
    canonicalCommandMutation.mutate(token)
  }

  return { ...view, buttonsDisabled, handleArm }
}

type AlarmContext = ReturnType<typeof useAlarmControl>

function renderStateIcon(c: AlarmContext) {
  const { isTriggered, isArmed } = c
  if (isTriggered) return <WarningAmberIcon color="error" fontSize="small" aria-label="Triggered" />
  if (isArmed) return <LockIcon color="success" fontSize="small" aria-label="Armed" />
  return <LockOpenIcon color="action" fontSize="small" aria-label="Disarmed" />
}

function renderCompact(c: AlarmContext) {
  return (
    <Box sx={{ width: '100%', display: 'flex', alignItems: 'center', gap: 1 }}>
      {renderStateIcon(c)}
      <Typography variant="caption" sx={{ fontWeight: 600 }}>
        {c.statusLabel}
      </Typography>
    </Box>
  )
}

function renderStatusChip(c: AlarmContext) {
  const { isTriggered, isArmed, statusLabel, statusColor } = c
  return (
    <Chip
      icon={isTriggered ? <WarningAmberIcon /> : isArmed ? <LockIcon /> : <LockOpenIcon />}
      label={statusLabel}
      color={statusColor}
      variant={statusColor === 'default' ? 'outlined' : 'filled'}
      aria-label={`Alarm state: ${statusLabel}`}
      size="medium"
    />
  )
}

function renderArmButtons(c: AlarmContext) {
  const { availableArmTargets, state, buttonsDisabled, handleArm } = c
  return (
    <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap', justifyContent: 'center', gap: 1 }}>
      {availableArmTargets.map((target) => {
        const meta = ARM_META[target]
        const Icon = meta.Icon
        const isActive = state === target
        return (
          <Button
            key={target}
            onClick={() => handleArm(target)}
            disabled={buttonsDisabled || isActive}
            variant={isActive ? 'contained' : 'outlined'}
            color="primary"
            size="small"
            startIcon={<Icon />}
            aria-label={`Arm ${meta.label}`}
          >
            {meta.label}
          </Button>
        )
      })}
    </Stack>
  )
}

function renderDisarmButton(c: AlarmContext) {
  const { buttonsDisabled, isDisarmed, handleArm } = c
  return (
    <Button
      onClick={() => handleArm(DISARMED)}
      disabled={buttonsDisabled || isDisarmed}
      variant={isDisarmed ? 'text' : 'outlined'}
      color={isDisarmed ? 'success' : 'error'}
      startIcon={<LockOpenIcon />}
      aria-label="Disarm"
      sx={{ minWidth: 160 }}
    >
      Disarm
    </Button>
  )
}

export function AlarmControlPanelDeviceControl({
  device,
  canControl = false,
  compact = false,
}: AlarmControlPanelDeviceControlProps) {
  const context = useAlarmControl(device, canControl)

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={2} sx={{ alignItems: 'center', width: '100%', py: 1 }}>
      {renderStatusChip(context)}

      {context.batteryLow === true && (
        <Chip label="Battery low" size="small" color="warning" variant="outlined" />
      )}

      {renderArmButtons(context)}

      {renderDisarmButton(context)}
    </Stack>
  )
}
