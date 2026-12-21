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
import { buildCapabilityModel, buildChannelMemberViews, formatCanonicalToken, formatCapabilityValue, getCapability, numberValue, textValue, type CapabilityModelEntry, type ChannelMemberView } from './capabilityRendering'
import { CapabilityGroup } from './CapabilityGroup'
import { CapabilityControl } from './GenericCapabilityControls'
import { ChannelMemberControl } from './ChannelMemberControl'
import { useCommandErrorMeta } from './commandErrorCopy'
import {
  APPLIANCE_COMMANDS,
  ApplianceCapabilityKeys,
  applianceChannelGroupTitle,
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

interface ApplianceStatus {
  deviceClass: string | null
  operationalState: string | null
  error: string | null
  word: string
  progress: string
  subtitle: string
  dimmed: boolean
}

function joinParts(parts: readonly (string | null)[]): string {
  return parts.filter((part): part is string => part !== null && part !== '').join(' · ')
}

function readApplianceStatus(model: ReturnType<typeof buildCapabilityModel>): ApplianceStatus {
  const deviceClass = enumText(getCapability(model, ApplianceCapabilityKeys.deviceClass))
  const operationalState = enumText(getCapability(model, ApplianceCapabilityKeys.operationalState))
  const remainingTime = numberValue(getCapability(model, ApplianceCapabilityKeys.remainingTime))
  const isOnValue = getCapability(model, ApplianceCapabilityKeys.isOn)?.value
  const isOn = isOnValue?.kind === CapabilityKind.Toggle ? isOnValue.toggle : null
  const timeLeft = remainingTime !== null && remainingTime > 0 ? `${formatRemainingTime(remainingTime)} left` : null
  const progress = joinParts([textValue(getCapability(model, ApplianceCapabilityKeys.phase)), timeLeft])
  return {
    deviceClass,
    operationalState,
    error: textValue(getCapability(model, ApplianceCapabilityKeys.error)),
    word: stateWord(operationalState, isOn),
    progress,
    subtitle: joinParts([deviceClass === null ? null : formatCanonicalToken(deviceClass), progress]),
    dimmed: operationalState === null ? isOn === false : operationalState === 'stopped',
  }
}

function CompactApplianceStatus({ status }: { status: ApplianceStatus }) {
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      <Box sx={{ color: status.dimmed ? 'text.disabled' : 'text.primary', display: 'flex' }}>
        {createElement(applianceClassIcon(status.deviceClass), { fontSize: 'small' })}
      </Box>
      <Typography variant="body2" color={status.operationalState === 'error' ? 'errorText' : 'textSecondary'}>
        {joinParts([status.word, status.progress])}
      </Typography>
    </Box>
  )
}

function ApplianceHeading({ status }: { status: ApplianceStatus }) {
  return (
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
          color: status.dimmed ? 'text.disabled' : 'text.primary',
        }}
      >
        {createElement(applianceClassIcon(status.deviceClass), { sx: { fontSize: '1.5rem' } })}
      </Box>
      <Box>
        <Typography variant="subtitle1" sx={{ fontWeight: 600 }} data-testid="appliance-state">
          {status.word}
        </Typography>
        {status.subtitle !== '' && (
          <Typography variant="body2" color="textSecondary">
            {status.subtitle}
          </Typography>
        )}
      </Box>
    </Stack>
  )
}

interface ApplianceCommandButtonsProps {
  verbs: readonly ApplianceCommand[]
  enabled: boolean
  operationalState: string | null
  onCommand: (verb: ApplianceCommand) => void
}

function ApplianceCommandButtons({ verbs, enabled, operationalState, onCommand }: ApplianceCommandButtonsProps) {
  if (verbs.length === 0) return null
  return (
    <Stack direction="row" spacing={1}>
      {verbs.map((verb) => (
        <Button
          key={verb}
          variant={verb === 'stop' ? 'outlined' : 'contained'}
          startIcon={createElement(COMMAND_ICONS[verb])}
          onClick={() => onCommand(verb)}
          disabled={!enabled || !applianceCommandAccepted(verb, operationalState)}
        >
          {COMMAND_LABELS[verb]}
        </Button>
      ))}
    </Stack>
  )
}

function ApplianceChannelCard({
  view,
  canControl,
  onSend,
}: {
  view: ChannelMemberView
  canControl: boolean
  onSend: (values: DeviceCommandValue[]) => void
}) {
  const current = view.members.get('currentTemperature')
  const body = [...view.members].filter(([member]) => member !== 'currentTemperature')
  return (
    <Box
      data-testid={`appliance-channel-${view.number}`}
      sx={{ p: 2, borderRadius: 2, bgcolor: 'surface.inset', border: '1px solid', borderColor: 'divider' }}
    >
      <Stack spacing={1.5}>
        <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'baseline', gap: 1 }}>
          <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
            {view.label}
          </Typography>
          {current !== undefined && current.value !== null && (
            <Typography variant="body2" color="textSecondary" data-testid={`appliance-channel-${view.number}-current`}>
              {`Now ${formatCapabilityValue(current)}`}
            </Typography>
          )}
        </Stack>
        {body.map(([member, entry]) => (
          <ChannelMemberControl key={entry.key} member={member} entry={entry} channelLabel={view.label} canControl={canControl} onSend={onSend} />
        ))}
      </Stack>
    </Box>
  )
}

function declaredVerbs(commandEntry: CapabilityModelEntry | undefined): readonly ApplianceCommand[] {
  if (commandEntry === undefined) return []
  const allowed: readonly string[] = commandEntry.allowedTokens ?? APPLIANCE_COMMANDS
  return APPLIANCE_COMMANDS.filter((verb) => allowed.includes(verb))
}

export function ApplianceDeviceControl({ device, canControl = false, compact = false }: ApplianceDeviceControlProps) {
  const { id: deviceId } = device
  const model = buildCapabilityModel(device)
  const status = readApplianceStatus(model)
  const commandEntry = getCapability(model, ApplianceCapabilityKeys.command)
  const modeEntry = getCapability(model, ApplianceCapabilityKeys.mode)
  const isOnEntry = getCapability(model, ApplianceCapabilityKeys.isOn)
  const channelViews = buildChannelMemberViews(getCapability(model, ApplianceCapabilityKeys.channels), device.canonicalState)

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

  if (compact) return <CompactApplianceStatus status={status} />

  const canCommand = canControl && (commandEntry?.controllable ?? true) && !commandMutation.isPending

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'center', gap: 2, flexWrap: 'wrap' }}>
        <ApplianceHeading status={status} />
        <ApplianceCommandButtons
          verbs={declaredVerbs(commandEntry)}
          enabled={canCommand}
          operationalState={status.operationalState}
          onCommand={(verb) => send([canonicalEnum(ApplianceCapabilityKeys.command, verb)])}
        />
      </Stack>

      {status.error !== null && status.error !== '' && (
        <Alert severity={status.operationalState === 'error' ? 'error' : 'warning'}>{status.error}</Alert>
      )}

      {channelViews.length > 0 && (
        <Box component="section" aria-label={applianceChannelGroupTitle(status.deviceClass)}>
          <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1, fontWeight: 700 }}>
            {applianceChannelGroupTitle(status.deviceClass)}
          </Typography>
          <Stack spacing={1.5} sx={{ mt: 1 }}>
            {channelViews.map((view) => (
              <ApplianceChannelCard key={view.number} view={view} canControl={canControl} onSend={send} />
            ))}
          </Stack>
        </Box>
      )}

      <CapabilityGroup title="Programme" entries={[modeEntry, isOnEntry]}>
        <CapabilityControl entry={isOnEntry} canControl={canControl} onSend={send} fallbackLabel="Power" />
        <CapabilityControl entry={modeEntry} canControl={canControl} onSend={send} fallbackLabel="Mode" />
      </CapabilityGroup>
    </Stack>
  )
}
