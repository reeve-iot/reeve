import { createElement, type ReactElement } from 'react'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { SvgIconProps } from '@mui/material/SvgIcon'
import type { SvgIconComponent } from '@mui/icons-material'
import MeetingRoomOutlined from '@mui/icons-material/MeetingRoomOutlined'
import SensorDoorOutlined from '@mui/icons-material/SensorDoorOutlined'
import BatteryStdOutlined from '@mui/icons-material/BatteryStdOutlined'
import type { TypedSensorDevice } from '../../../contracts/typedDeviceContracts'
import {
  buildCapabilityModel,
  numberValue,
  toggleValue,
  isEnergyCounter,
  type CapabilityModelEntry,
} from './capabilityRendering'
import {
  GROUP_ORDER,
  GROUP_LABELS,
  capabilityLabel,
  getSensorCardTreatment,
  getBatteryColor,
  formatLinkQualityPercent,
  SUPPRESSED_WHEN_BATTERY_LEVEL,
  readingRank,
  isDiagnosticMeasurement,
  withoutUntrustedClears,
  type SensorGroup,
  type TileColors,
} from './sensorCapabilityTreatments'
import { useDrawerPresentation } from './drawerPresentation'
import { useEnergyUsedToday } from './useEnergyUsedToday'
import { useDeviceCommandTarget } from '../commandTarget'
import { isDeviceUnavailable } from '../basic/basicAvailability'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { cssPercentLength, formatNumber } from '../../../lib/formatNumber'

interface TemperatureSensorDisplayProps {
  device: TypedSensorDevice
  compact?: boolean
  showExtraInfo?: boolean
}

function contactOpenIcon(open: boolean | null): SvgIconComponent {
  return open == null || open ? MeetingRoomOutlined : SensorDoorOutlined
}

function renderIcon(
  entry: CapabilityModelEntry,
  treatment: { icon?: SvgIconComponent },
  props: SvgIconProps,
): ReactElement | null {
  const Icon = entry.key === 'sensor.contactOpen' ? contactOpenIcon(toggleValue(entry)) : treatment.icon
  return Icon ? createElement(Icon, props) : null
}

const NEUTRAL_TILE: TileColors = { fg: 'text.primary', bg: 'surface.inset', border: 'divider' }
const DISABLED_TILE: TileColors = { fg: 'text.disabled', bg: 'surface.inset', border: 'divider' }

const PROGRESS_BAR_KEYS = new Set(['sensor.batteryLevel', 'sensor.linkQuality'])

function groupEntries(model: Map<string, CapabilityModelEntry>): Map<SensorGroup, CapabilityModelEntry[]> {
  const groups = new Map<SensorGroup, CapabilityModelEntry[]>()
  for (const group of GROUP_ORDER) {
    groups.set(group, [])
  }
  for (const entry of model.values()) {
    const treatment = getSensorCardTreatment(entry)
    const bucket = groups.get(treatment.group) ?? groups.get('device')!
    bucket.push(entry)
  }
  for (const bucket of groups.values()) {
    bucket.sort((a, b) => readingRank(a.key) - readingRank(b.key))
  }
  return groups
}

function byImportance(model: Map<string, CapabilityModelEntry>): CapabilityModelEntry[] {
  return [...model.values()].sort((a, b) => readingRank(a.key) - readingRank(b.key))
}

function CompactDisplay({ model }: { model: Map<string, CapabilityModelEntry> }) {
  const items: React.ReactNode[] = []

  for (const entry of byImportance(model)) {
    const treatment = getSensorCardTreatment(entry)
    if (treatment.group === 'device') continue

    const value = treatment.format(entry)
    if (value == null) continue

    const tone = treatment.tone?.(entry) ?? NEUTRAL_TILE

    items.push(
      <Box
        key={entry.key}
        sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}
        data-testid={`sensor-${entry.key.replace('sensor.', '')}`}
      >
        {renderIcon(entry, treatment, { sx: { fontSize: '1rem', color: tone.fg }, 'aria-hidden': true })}
        <Typography variant="caption" sx={{ fontWeight: 700, color: tone.fg }}>
          {value}
        </Typography>
      </Box>
    )
  }

  const batteryEntry = model.get('sensor.batteryLevel')
  const battery = numberValue(batteryEntry)
  if (batteryEntry !== undefined && battery != null) {
    items.push(
      <Box
        key="battery"
        sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}
        data-testid="sensor-batteryLevel"
      >
        {createElement(BatteryStdOutlined, { sx: { fontSize: '1rem', color: getBatteryColor(battery) }, 'aria-hidden': true })}
        <Typography variant="caption" sx={{ fontWeight: 700, color: getBatteryColor(battery) }}>
          {formatNumber(battery, 'percent')}
        </Typography>
      </Box>
    )
  }

  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      {items}
    </Box>
  )
}

function MeasurementTile({ entry, dense = false, label = capabilityLabel(entry) }: { entry: CapabilityModelEntry; dense?: boolean; label?: string }) {
  const treatment = getSensorCardTreatment(entry)
  const value = treatment.format(entry)
  const tone = treatment.tone?.(entry) ?? (value == null ? DISABLED_TILE : NEUTRAL_TILE)

  return (
    <Box
      data-testid={`sensor-${entry.key.replace('sensor.', '')}`}
      sx={{
        p: dense ? 1.5 : 2.5,
        borderRadius: 2,
        bgcolor: tone.bg,
        border: '1px solid',
        borderColor: tone.border,
        textAlign: 'center',
      }}
    >
      {renderIcon(entry, treatment, { sx: { fontSize: dense ? '1.4rem' : '1.8rem', mb: 0.5, color: tone.fg }, 'aria-hidden': true })}
      <Typography
        variant={dense ? 'h5' : 'h4'}
        sx={{ fontWeight: 700, whiteSpace: 'nowrap', color: value == null ? 'text.disabled' : tone.fg }}
      >
        {value ?? '—'}
      </Typography>
      <Typography variant="caption" color="textSecondary">
        {label}
      </Typography>
    </Box>
  )
}

const DRAWER_READING_COUNT = 3

const TODAY_LABEL = 'Today'

function DrawerDisplay({ model, deviceId }: { model: Map<string, CapabilityModelEntry>; deviceId: string }) {
  const groups = groupEntries(model)
  const grouped = GROUP_ORDER.filter((group) => group !== 'device').flatMap((group) => groups.get(group) ?? [])
  const counters = grouped.filter(isEnergyCounter)
  const counter = counters[0]
  const usedToday = useEnergyUsedToday(deviceId, counters)
  const today: CapabilityModelEntry | null = counter !== undefined && usedToday !== null
    ? { ...counter, unit: 'watt_hour', value: { kind: CapabilityKind.Number, number: usedToday } }
    : null
  const readings = grouped.flatMap((entry) => (!isEnergyCounter(entry) ? [entry] : entry === counter && today !== null ? [today] : []))
  const labelOf = (entry: CapabilityModelEntry) => (entry === today ? TODAY_LABEL : capabilityLabel(entry))
  const tiles = readings.filter((entry) => getSensorCardTreatment(entry).format(entry) != null).slice(0, DRAWER_READING_COUNT)
  const levelEntry = model.get('sensor.batteryLevel')
  const hasBatteryLevel = levelEntry !== undefined && getSensorCardTreatment(levelEntry).format(levelEntry) != null
  const battery = (groups.get('device') ?? []).filter(
    (entry) => entry.key === 'sensor.batteryLevel' || (entry.key === 'sensor.batteryLow' && !hasBatteryLevel),
  )
  const meta = [
    ...readings.filter((entry) => !tiles.includes(entry)),
    ...battery,
    ...(groups.get('device') ?? []).filter(isDiagnosticMeasurement),
  ]
    .map((entry) => ({ entry, value: getSensorCardTreatment(entry).format(entry) }))
    .filter((item) => item.value != null)
    .map(({ entry, value }) => (entry.key === 'sensor.batteryLow' ? `Battery ${value === 'Low' ? 'low' : value}` : `${labelOf(entry)} ${value}`))

  return (
    <Stack spacing={1.5}>
      {tiles.length > 0 && (
        <Box sx={{ display: 'grid', gridTemplateColumns: `repeat(${tiles.length}, minmax(0, 1fr))`, gap: 1 }}>
          {tiles.map((entry) => (
            <MeasurementTile key={entry.key} entry={entry} dense label={labelOf(entry)} />
          ))}
        </Box>
      )}
      {meta.length > 0 && (
        <Typography variant="caption" color="textSecondary" data-testid="sensor-meta">
          {meta.join(' · ')}
        </Typography>
      )}
    </Stack>
  )
}

function FullDisplay({
  model,
  showExtraInfo,
}: {
  model: Map<string, CapabilityModelEntry>
  showExtraInfo: boolean
}) {
  const groups = groupEntries(model)

  const batteryEntry = model.get('sensor.batteryLevel')
  const linkQualityEntry = model.get('sensor.linkQuality')
  const battery = numberValue(batteryEntry)
  const linkQuality = numberValue(linkQualityEntry)

  const visibleGroupCount = GROUP_ORDER.filter((g) => (groups.get(g) ?? []).length > 0).length
  const showGroupLabels = visibleGroupCount > 1

  return (
    <Stack spacing={2}>
      {GROUP_ORDER.map((group) => {
        const entries = groups.get(group) ?? []
        if (entries.length === 0) return null

        const tileEntries = group === 'device'
          ? entries.filter(
              (e) =>
                !PROGRESS_BAR_KEYS.has(e.key) &&
                !(batteryEntry !== undefined && SUPPRESSED_WHEN_BATTERY_LEVEL.has(e.key)),
            )
          : entries

        if (tileEntries.length === 0 && group !== 'device') return null
        if (tileEntries.length === 0) {
          if (!showExtraInfo || (batteryEntry === undefined && linkQualityEntry === undefined)) return null
        }

        return (
          <Box key={group} sx={{ display: 'flex', flexDirection: 'column', gap: 1 }}>
            {showGroupLabels && (
              <Typography
                variant="caption"
                color="textSecondary"
                sx={{ fontWeight: 700, textTransform: 'uppercase', letterSpacing: 0.5, px: 0.5 }}
              >
                {GROUP_LABELS[group]}
              </Typography>
            )}
            {tileEntries.length > 0 && (
              <Box
                sx={{
                  display: 'grid',
                  gridTemplateColumns: 'repeat(auto-fit, minmax(130px, 200px))',
                  justifyContent: 'start',
                  gap: 1.5,
                }}
              >
                {tileEntries.map((entry) => (
                  <MeasurementTile key={entry.key} entry={entry} />
                ))}
              </Box>
            )}

            {group === 'device' && (
              <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1 }}>
                {showExtraInfo && batteryEntry !== undefined && battery != null && (
                  <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5, px: 0.5 }}>
                    <Typography variant="caption" color="textSecondary" sx={{ width: 60 }}>Battery</Typography>
                    <Box sx={{ flex: 1, height: 8, borderRadius: 4, bgcolor: 'divider', overflow: 'hidden' }}>
                      <Box
                        sx={{
                          height: '100%',
                          width: cssPercentLength(battery),
                          borderRadius: 4,
                          bgcolor: getBatteryColor(battery),
                          transition: 'width 0.3s',
                        }}
                      />
                    </Box>
                    <Typography variant="caption" sx={{ fontWeight: 700, color: getBatteryColor(battery) }}>
                      {formatNumber(battery, 'percent')}
                    </Typography>
                  </Box>
                )}

                {showExtraInfo && linkQualityEntry !== undefined && linkQuality != null && (
                  <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5, px: 0.5 }}>
                    <Typography variant="caption" color="textSecondary" sx={{ width: 60 }}>Signal</Typography>
                    <Box sx={{ flex: 1, height: 8, borderRadius: 4, bgcolor: 'divider', overflow: 'hidden' }}>
                      <Box
                        sx={{
                          height: '100%',
                          width: cssPercentLength((linkQuality / 255) * 100),
                          borderRadius: 4,
                          bgcolor: linkQuality > 100 ? 'success.main' : linkQuality > 50 ? 'warning.main' : 'error.main',
                          transition: 'width 0.3s',
                        }}
                      />
                    </Box>
                    <Typography variant="caption" sx={{ fontWeight: 700 }} color="textSecondary">
                      {formatLinkQualityPercent(linkQuality)}
                    </Typography>
                  </Box>
                )}
              </Box>
            )}
          </Box>
        )
      })}
    </Stack>
  )
}

export function TemperatureSensorDisplay({
  device,
  compact = false,
  showExtraInfo = true,
}: TemperatureSensorDisplayProps) {
  const declared = buildCapabilityModel(device)
  const inDrawer = useDrawerPresentation() !== null
  const logicalDeviceId = useDeviceCommandTarget().logicalDeviceId

  if (declared == null || declared.size === 0) {
    if (compact) {
      return <Box />
    }
    return (
      <Typography variant="body2" color="textSecondary">
        No sensor readings available yet.
      </Typography>
    )
  }

  const model = withoutUntrustedClears(declared, isDeviceUnavailable(device))

  if (compact) {
    return <CompactDisplay model={model} />
  }

  if (inDrawer) return <DrawerDisplay model={model} deviceId={logicalDeviceId ?? device.id} />

  return <FullDisplay model={model} showExtraInfo={showExtraInfo} />
}
