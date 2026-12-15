import { createElement } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import PlayArrowIcon from '@mui/icons-material/PlayArrow'
import PauseIcon from '@mui/icons-material/Pause'
import StopIcon from '@mui/icons-material/Stop'
import { useMutation } from '@tanstack/react-query'
import type { TypedApplianceDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  canonicalEnum,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import { buildCapabilityModel, formatCanonicalToken, getCapability, numberValue, textValue, type CapabilityModelEntry } from './capabilityRendering'
import { CapabilityGroup } from './CapabilityGroup'
import { CapabilityControl } from './GenericCapabilityControls'
import { useCommandErrorMeta } from './commandErrorCopy'
import {
  APPLIANCE_COMMANDS,
  ApplianceCapabilityKeys,
  applianceClassIcon,
  applianceCommandAccepted,
  formatRemainingTime,
  type ApplianceCommand,
} from './applianceState'

interface ApplianceDeviceControlProps {
  device: TypedApplianceDevice
  canControl?: boolean
  compact?: boolean
}

const COMMAND_LABELS: Readonly<Record<ApplianceCommand, string>> = {
  start: 'Start',
  pause: 'Pause',
  resume: 'Resume',
  stop: 'Stop',
}

const COMMAND_ICONS = {
  start: PlayArrowIcon,
  pause: PauseIcon,
  resume: PlayArrowIcon,
  stop: StopIcon,
} as const

function enumText(entry: CapabilityModelEntry | undefined): string | null {
  return entry?.value?.kind === CapabilityKind.Enum ? entry.value.text : null
}

function stateWord(operationalState: string | null, isOn: boolean | null): string {
  if (operationalState !== null) return formatCanonicalToken(operationalState)
  if (isOn !== null) return isOn ? 'On' : 'Off'
  return 'Online'
}

export function ApplianceDeviceControl({ device, canControl = false, compact = false }: ApplianceDeviceControlProps) {
  const { id: deviceId } = device
  const model = buildCapabilityModel(device)

  const deviceClassEntry = getCapability(model, ApplianceCapabilityKeys.deviceClass)
  const operationalStateEntry = getCapability(model, ApplianceCapabilityKeys.operationalState)
  const commandEntry = getCapability(model, ApplianceCapabilityKeys.command)
  const modeEntry = getCapability(model, ApplianceCapabilityKeys.mode)
  const phaseEntry = getCapability(model, ApplianceCapabilityKeys.phase)
  const remainingTimeEntry = getCapability(model, ApplianceCapabilityKeys.remainingTime)
  const errorEntry = getCapability(model, ApplianceCapabilityKeys.error)
  const isOnEntry = getCapability(model, ApplianceCapabilityKeys.isOn)

  const deviceClass = enumText(deviceClassEntry)
  const operationalState = enumText(operationalStateEntry)
  const phase = textValue(phaseEntry)
  const remainingTime = numberValue(remainingTimeEntry)
  const error = textValue(errorEntry)
  const isOn = isOnEntry?.value?.kind === CapabilityKind.Toggle ? isOnEntry.value.toggle : null

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const commandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Appliance, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })
  const send = (values: DeviceCommandValue[], options?: { onError?: () => void }) =>
    commandMutation.mutate(values, options)

  const allowedVerbs: readonly string[] = commandEntry?.allowedTokens ?? APPLIANCE_COMMANDS
  const declaredCommands = commandEntry === undefined ? [] : APPLIANCE_COMMANDS.filter((verb) => allowedVerbs.includes(verb))
  const canCommand = canControl && commandEntry !== undefined && (commandEntry.controllable ?? true) && !commandMutation.isPending

  const icon = applianceClassIcon(deviceClass)
  const word = stateWord(operationalState, isOn)
  const progress = [phase, remainingTime !== null && remainingTime > 0 ? `${formatRemainingTime(remainingTime)} left` : null]
    .filter((part): part is string => part !== null && part !== '')
    .join(' · ')
  const dimmed = operationalState === null ? isOn === false : operationalState === 'stopped'

  if (compact) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <Box sx={{ color: dimmed ? 'text.disabled' : 'text.primary', display: 'flex' }}>
          {createElement(icon, { fontSize: 'small' })}
        </Box>
        <Typography variant="body2" color={operationalState === 'error' ? 'errorText' : 'textSecondary'}>
          {progress === '' ? word : `${word} · ${progress}`}
        </Typography>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'center', gap: 2, flexWrap: 'wrap' }}>
        <Stack direction="row" spacing={2} sx={{ alignItems: 'center' }}>
          <Box
            sx={{
              width: 48,
              height: 48,
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'center',
              borderRadius: '50%',
              bgcolor: 'action.disabledBackground',
              color: dimmed ? 'text.disabled' : 'text.primary',
            }}
          >
            {createElement(icon, { sx: { fontSize: '1.5rem' } })}
          </Box>
          <Box>
            <Typography variant="subtitle1" sx={{ fontWeight: 600 }} data-testid="appliance-state">
              {word}
            </Typography>
            {(deviceClass !== null || progress !== '') && (
              <Typography variant="body2" color="textSecondary">
                {[deviceClass !== null ? formatCanonicalToken(deviceClass) : null, progress === '' ? null : progress]
                  .filter((part): part is string => part !== null)
                  .join(' · ')}
              </Typography>
            )}
          </Box>
        </Stack>
        {declaredCommands.length > 0 && (
          <Stack direction="row" spacing={1}>
            {declaredCommands.map((verb) => (
              <Button
                key={verb}
                variant={verb === 'stop' ? 'outlined' : 'contained'}
                startIcon={createElement(COMMAND_ICONS[verb])}
                onClick={() => send([canonicalEnum(ApplianceCapabilityKeys.command, verb)])}
                disabled={!canCommand || !applianceCommandAccepted(verb, operationalState)}
              >
                {COMMAND_LABELS[verb]}
              </Button>
            ))}
          </Stack>
        )}
      </Stack>

      {error !== null && error !== '' && (
        <Alert severity={operationalState === 'error' ? 'error' : 'warning'}>{error}</Alert>
      )}

      <CapabilityGroup title="Programme" entries={[modeEntry, isOnEntry]}>
        <CapabilityControl entry={isOnEntry} canControl={canControl} onSend={send} fallbackLabel="Power" />
        <CapabilityControl entry={modeEntry} canControl={canControl} onSend={send} fallbackLabel="Mode" />
      </CapabilityGroup>
    </Stack>
  )
}
