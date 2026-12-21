import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import { useMutation } from '@tanstack/react-query'
import type { TypedEvChargerDevice } from '../../../contracts/typedDeviceContracts'
import {
  CanonicalDeviceType,
  canonicalNumber,
  canonicalToggle,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import { getCategoryIcon } from '../deviceCategory'
import { formatRemainingTime } from './applianceState'
import {
  buildCapabilityModel,
  formatCanonicalNumber,
  getCapability,
  isControllable,
  numberValue,
  textValue,
  toggleValue,
  type CapabilityModelEntry,
} from './capabilityRendering'
import { useCommandErrorMeta } from './commandErrorCopy'
import { NumberSliderControl } from './ConfigCapabilityControls'
import { CapabilityControl } from './GenericCapabilityControls'
import { EvChargerCapabilityKeys, evChargerStateOf, evChargerStateWord, isEvChargerActive } from './evChargerState'

interface EvChargerDeviceControlProps {
  device: TypedEvChargerDevice
  canControl?: boolean
  compact?: boolean
}

interface MetricTile {
  testId: string
  value: string
  label: string
}

function metricTile(
  testId: string,
  entry: CapabilityModelEntry | undefined,
  format: (value: number, entry: CapabilityModelEntry) => string,
): MetricTile | null {
  const value = numberValue(entry)
  if (entry === undefined || value === null) return null
  return { testId, value: format(value, entry), label: entry.label }
}

function readEvChargerView(device: TypedEvChargerDevice, canControl: boolean) {
  const model = buildCapabilityModel(device)
  const entry = (key: string) => getCapability(model, key)
  const stateEntry = entry(EvChargerCapabilityKeys.state)
  const enabledEntry = entry(EvChargerCapabilityKeys.chargingEnabled)
  const powerEntry = entry(EvChargerCapabilityKeys.power)
  const currentEntry = entry(EvChargerCapabilityKeys.maximumChargeCurrent)
  const capacity = numberValue(entry(EvChargerCapabilityKeys.circuitCapacity))
  const state = evChargerStateOf(stateEntry)
  const faultText = textValue(entry(EvChargerCapabilityKeys.fault))
  const power = numberValue(powerEntry)
  const formatPlain = (value: number, source: CapabilityModelEntry) => formatCanonicalNumber(value, source.unit)

  const sliderEntry =
    currentEntry === undefined
      ? undefined
      : { ...currentEntry, max: currentEntry.max ?? capacity ?? currentEntry.max }

  return {
    state,
    stateWord: evChargerStateWord(state) ?? (stateEntry === undefined ? null : 'Online'),
    modeEntry: entry(EvChargerCapabilityKeys.mode),
    enabledEntry,
    chargingEnabled: toggleValue(enabledEntry),
    canToggleEnabled: isControllable(canControl, enabledEntry),
    currentEntry: sliderEntry,
    faultText: faultText !== null && faultText !== '' ? faultText : null,
    power: power !== null && powerEntry !== undefined ? formatCanonicalNumber(power, powerEntry.unit) : null,
    tiles: [
      metricTile('metric-session-energy', entry(EvChargerCapabilityKeys.sessionEnergy), formatPlain),
      metricTile('metric-session-duration', entry(EvChargerCapabilityKeys.sessionDuration), (value) => formatRemainingTime(value)),
      metricTile('metric-state-of-charge', entry(EvChargerCapabilityKeys.stateOfCharge), formatPlain),
      metricTile('metric-energy', entry(EvChargerCapabilityKeys.energy), formatPlain),
    ].filter((tile): tile is MetricTile => tile !== null),
  }
}

type EvChargerView = ReturnType<typeof readEvChargerView>

function headline(view: EvChargerView): string {
  return [view.stateWord, view.power].filter((part): part is string => part !== null && part !== '').join(' · ') || 'Online'
}

function CompactEvCharger({ view }: { view: EvChargerView }) {
  const active = isEvChargerActive(view.state)
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      <Box sx={{ color: active ? 'success.main' : 'text.disabled', display: 'flex' }}>
        {getCategoryIcon('EvCharger', { fontSize: 'small' })}
      </Box>
      <Typography variant="body2" color="textSecondary" data-testid="ev-charger-state">
        {headline(view)}
      </Typography>
    </Box>
  )
}

function EvChargerHeader({
  view,
  pending,
  onToggle,
}: {
  view: EvChargerView
  pending: boolean
  onToggle: (enabled: boolean) => void
}) {
  const active = isEvChargerActive(view.state)
  const { enabledEntry } = view
  return (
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
            bgcolor: active ? 'success.light' : 'action.disabledBackground',
            color: active ? 'success.main' : 'text.disabled',
          }}
        >
          {getCategoryIcon('EvCharger', { sx: { fontSize: '1.5rem' } })}
        </Box>
        <Box>
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }} data-testid="ev-charger-state">
            {headline(view)}
          </Typography>
          {view.modeEntry !== undefined && textValue(view.modeEntry) !== null && (
            <Typography variant="body2" color="textSecondary">
              {textValue(view.modeEntry)}
            </Typography>
          )}
        </Box>
      </Stack>
      {enabledEntry !== undefined && (
        <Switch
          checked={view.chargingEnabled ?? false}
          onChange={(event) => onToggle(event.target.checked)}
          disabled={!view.canToggleEnabled || pending}
          color="success"
          slotProps={{ input: { 'aria-label': enabledEntry.label || 'Charging enabled', role: 'switch' } }}
          data-testid="ev-charger-enabled-switch"
        />
      )}
    </Stack>
  )
}

function MetricTiles({ tiles }: { tiles: MetricTile[] }) {
  if (tiles.length === 0) return null
  return (
    <Box sx={{ display: 'grid', gridTemplateColumns: `repeat(${Math.min(tiles.length, 3)}, minmax(0, 1fr))`, gap: 1 }}>
      {tiles.map((tile) => (
        <Box
          key={tile.testId}
          data-testid={tile.testId}
          sx={{ py: 1, px: 0.5, borderRadius: 2, bgcolor: 'surface.inset', border: '1px solid', borderColor: 'divider', textAlign: 'center' }}
        >
          <Typography variant="subtitle1" sx={{ fontWeight: 700, whiteSpace: 'nowrap', fontSize: { xs: '0.8rem', sm: '1rem' } }}>
            {tile.value}
          </Typography>
          <Typography variant="caption" color="textSecondary">
            {tile.label}
          </Typography>
        </Box>
      ))}
    </Box>
  )
}

export function EvChargerDeviceControl({ device, canControl = false, compact = false }: EvChargerDeviceControlProps) {
  const { id: deviceId } = device
  const view = readEvChargerView(device, canControl)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const mutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(deviceId, { deviceType: CanonicalDeviceType.EvCharger, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
  })
  const send = (values: DeviceCommandValue[]) => mutation.mutate(values)

  if (compact) return <CompactEvCharger view={view} />

  return (
    <Stack spacing={3} sx={{ width: '100%', py: 1 }}>
      <EvChargerHeader
        view={view}
        pending={mutation.isPending}
        onToggle={(enabled) => send([canonicalToggle(EvChargerCapabilityKeys.chargingEnabled, enabled)])}
      />

      {view.faultText !== null && (
        <Alert severity="error" data-testid="ev-charger-fault">
          {view.faultText}
        </Alert>
      )}

      <NumberSliderControl
        entry={view.currentEntry}
        canControl={canControl}
        onCommit={(value) => send([canonicalNumber(EvChargerCapabilityKeys.maximumChargeCurrent, value)])}
        fallbackLabel="Maximum charge current"
        testId="ev-charger-current-slider"
      />

      <MetricTiles tiles={view.tiles} />

      <CapabilityControl entry={view.modeEntry} canControl={canControl} onSend={send} fallbackLabel="Mode" />
    </Stack>
  )
}
