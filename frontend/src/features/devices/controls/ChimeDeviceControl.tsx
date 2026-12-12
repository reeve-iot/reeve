import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import PlayArrowOutlinedIcon from '@mui/icons-material/PlayArrowOutlined'
import { useMutation } from '@tanstack/react-query'
import type { TypedChimeDevice } from '../../../contracts/typedDeviceContracts'
import {
  CanonicalDeviceType,
  canonicalEnum,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { formatOpenEnumLabel } from '../../../lib/enumLabel'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import { getCategoryIcon } from '../deviceCategory'
import { buildCapabilityModel, getCapability, textValue, toggleValue } from './capabilityRendering'
import { CapabilityGroup } from './CapabilityGroup'
import { CapabilityControl } from './GenericCapabilityControls'
import { useCommandErrorMeta } from './commandErrorCopy'

interface ChimeDeviceControlProps {
  device: TypedChimeDevice
  canControl?: boolean
  compact?: boolean
}

const ChimeCapabilityKeys = {
  command: 'chime.command',
  sound: 'chime.sound',
  enabled: 'chime.enabled',
} as const

const PLAY_TOKEN = 'play'

export function ChimeDeviceControl({ device, canControl = false, compact = false }: ChimeDeviceControlProps) {
  const { id: deviceId } = device
  const model = buildCapabilityModel(device)

  const commandEntry = getCapability(model, ChimeCapabilityKeys.command)
  const soundEntry = getCapability(model, ChimeCapabilityKeys.sound)
  const enabledEntry = getCapability(model, ChimeCapabilityKeys.enabled)

  const sound = textValue(soundEntry)
  const isEnabled = toggleValue(enabledEntry)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const commandMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.Chime, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })
  const send = (values: DeviceCommandValue[], options?: { onError?: () => void }) =>
    commandMutation.mutate(values, options)

  const canPlay =
    canControl &&
    commandEntry !== undefined &&
    (commandEntry.controllable ?? true) &&
    (commandEntry.allowedTokens ?? [PLAY_TOKEN]).includes(PLAY_TOKEN) &&
    !commandMutation.isPending

  const handlePlay = () => {
    if (!canPlay) return
    send([canonicalEnum(ChimeCapabilityKeys.command, PLAY_TOKEN)])
  }

  if (compact) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <Box sx={{ color: isEnabled === false ? 'text.disabled' : 'text.primary', display: 'flex' }}>
          {getCategoryIcon('Chime', { fontSize: 'small' })}
        </Box>
        <Typography variant="body2" color={isEnabled === false ? 'textDisabled' : 'textSecondary'}>
          {isEnabled === false ? 'Disabled' : 'Ready'}
        </Typography>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'center' }}>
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
              color: isEnabled === false ? 'text.disabled' : 'text.primary',
            }}
          >
            {getCategoryIcon('Chime', { sx: { fontSize: '1.5rem' } })}
          </Box>
          <Box>
            <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
              {isEnabled === false ? 'Disabled' : 'Ready'}
            </Typography>
            {sound !== null && (
              <Typography variant="body2" color="textSecondary">
                {formatOpenEnumLabel(sound)}
              </Typography>
            )}
          </Box>
        </Stack>
        {commandEntry !== undefined && (
          <Button
            variant="contained"
            startIcon={<PlayArrowOutlinedIcon />}
            onClick={handlePlay}
            disabled={!canPlay}
            aria-label="Play"
          >
            Play
          </Button>
        )}
      </Stack>

      <CapabilityGroup title="Chime" entries={[soundEntry, enabledEntry]}>
        <CapabilityControl entry={enabledEntry} canControl={canControl} onSend={send} fallbackLabel="Enabled" />
        <CapabilityControl entry={soundEntry} canControl={canControl} onSend={send} fallbackLabel="Sound" />
      </CapabilityGroup>
    </Stack>
  )
}
