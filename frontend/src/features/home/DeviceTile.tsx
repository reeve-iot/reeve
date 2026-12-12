import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardActionArea from '@mui/material/CardActionArea'
import Slider from '@mui/material/Slider'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import { useMutation, useQueryClient, type QueryClient } from '@tanstack/react-query'
import type { Theme } from '@mui/material/styles'
import type React from 'react'
import { memo, useMemo, useRef, useState } from 'react'

import { FavouriteStar } from '../../components/FavouriteStar'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  canonicalNumber,
  canonicalToggle,
  type CanonicalDeviceType,
  type CanonicalStateMap,
  type DeviceCommandValue,
} from '../../contracts/capabilityAvailability'
import { canonicalDeviceTypeSchema } from '../../contracts/generated/devices'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { formatOpenEnumLabel } from '../../lib/enumLabel'
import { UNAVAILABLE_LABEL, useBasicUnavailable } from '../devices/basic/basicAvailability'
import { COMMAND_FAILURE_COPY } from '../devices/basic/commandFailureCopy'
import { OFF_LABEL, ON_LABEL } from '../devices/basic/deviceStateWords'
import { DeviceCategory, getCategoryIcon, normalizeDeviceCategory, presentedCategory } from '../devices/deviceCategory'
import { devicePushEpoch } from '../devices/devicePushEpoch'
import {
  formatCanonicalToken,
  formatCanonicalUnit,
  type CapabilityModelEntry,
} from '../devices/controls/capabilityRendering'
import { describeCoverStatus } from '../devices/controls/coverPresentation'
import { resolveTileTone } from './tileTone'
import { toneInkOnTile, toneKnob, toneTint } from '../ui/tone'
import { SENSOR_TREATMENTS, capabilityLabel, getTreatment } from '../devices/controls/sensorCapabilityTreatments'
import {
  asQuickAction,
  capabilityName,
  climateActivityOf,
  describeClimate,
  describeClimateMode,
  groupedPowerGangs,
  isChannelGang,
  resolveTileHeadline,
  tileCapabilityEntries,
  type ClimateActivity,
  type TileHeadline,
} from './tileHeadline'
import { CameraTileBackdrop } from './CameraTileBackdrop'
import { useLastPress } from './lastPress'
import { criticalItemsOfCommand } from '../devices/critical/criticalCommand'
import { requestCriticalConfirmation } from '../devices/critical/criticalConfirmation'

const ONLINE_LABEL = 'Online'

export interface DeviceTileProps {
  device: TypedDeviceSummary
  onOpen: (device: TypedDeviceSummary) => void
}

interface TileCommand {
  commandId: number
  values: DeviceCommandValue[]
}

let commandSequence = 0

function nextCommandId(): number {
  commandSequence += 1
  return commandSequence
}

export const DeviceTile = memo(function DeviceTile({ device, onOpen }: DeviceTileProps) {
  const queryClient = useQueryClient()

  const category = normalizeDeviceCategory(device.deviceType)
  const presented = presentedCategory(device)
  const { availabilityDescriptor, canonicalState, basicTilePreferences } = device
  const { entries, headline, primary } = useMemo(() => {
    const modelEntries = tileCapabilityEntries({ availabilityDescriptor, canonicalState })
    const chosen = resolveTileHeadline(category, modelEntries, basicTilePreferences)
    const actionEntry = modelEntries.find((entry) => entry.key === chosen.quickActionKey)
    return {
      entries: modelEntries,
      headline: chosen,
      primary: actionEntry === undefined ? null : asQuickAction(actionEntry),
    }
  }, [category, availabilityDescriptor, canonicalState, basicTilePreferences])

  const unavailable = useBasicUnavailable(device)
  const canControl = device.effectiveAccess.canControl
  const commandDeviceType = resolveCommandDeviceType(device.deviceType)

  const [pending, setPending] = useState<number | boolean | null>(null)

  const latestCommandRef = useRef(0)

  const commandMutationKey = useMemo(() => ['device-command', device.id], [device.id])

  const hasLaterCommandInFlight = (commandId: number): boolean =>
    queryClient.isMutating({
      mutationKey: commandMutationKey,
      predicate: (mutation) =>
        ((mutation.state.variables as TileCommand | undefined)?.commandId ?? 0) > commandId,
    }) > 0

  const commandMutation = useMutation({
    mutationKey: commandMutationKey,
    meta: { residentFacingError: COMMAND_FAILURE_COPY },
    mutationFn: ({ values }: TileCommand) => {
      if (commandDeviceType === null) {
        return Promise.reject(new Error(`Unsupported canonical device type: ${device.deviceType}`))
      }
      return apiClient.devices.sendCanonicalCommand(device.id, {
        deviceType: commandDeviceType,
        values,
      })
    },
    onMutate: async ({ values }: TileCommand) => {
      await queryClient.cancelQueries({ queryKey: queryKeys.typedDevices })
      const previousEntry = queryClient
        .getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
        ?.find((entry) => entry.id === device.id)
      queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
        current?.map((entry) =>
          entry.id === device.id ? applyOptimisticValues(entry, values) : entry,
        ),
      )
      return { previousEntry }
    },
    onSettled: (_data, error, { commandId }: TileCommand, context) => {
      const superseded = commandId !== latestCommandRef.current || hasLaterCommandInFlight(commandId)

      const previousEntry = context?.previousEntry
      if (error !== null && !superseded && previousEntry !== undefined) {
        queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
          current?.map((entry) => (entry.id === device.id ? previousEntry : entry)),
        )
      }
      if (commandId === latestCommandRef.current) setPending(null)
      void queryClient.invalidateQueries({
        queryKey: queryKeys.typedDevices,
        refetchType: 'none',
      })
      if (!superseded) void refreshCommandedDevice(queryClient, device.id)
    },
  })

  const grouped = useMemo(
    () =>
      primary === null && (basicTilePreferences == null || basicTilePreferences.quickAction === 'auto')
        ? groupedPowerGangs(entries)
        : [],
    [primary, entries, basicTilePreferences],
  )
  const groupedUnreported = grouped.length > 0 && grouped.every((gang) => currentToggle(gang) === null)
  const groupedOn = grouped.some((gang) => currentToggle(gang) === true)

  const primaryUnreported =
    primary !== null && primary.control === 'toggle' && currentToggle(primary.entry) === null

  const actionDisabled =
    unavailable || primaryUnreported || groupedUnreported || !canControl || commandDeviceType === null

  const issueCommand = (next: number | boolean, values: DeviceCommandValue[]) => {
    const fire = () => {
      const commandId = nextCommandId()
      latestCommandRef.current = commandId
      setPending(next)
      commandMutation.mutate({ commandId, values })
    }
    const critical = criticalItemsOfCommand(
      device.id,
      { deviceName: device.friendlyName, capabilities: device.availabilityDescriptor?.capabilities ?? [] },
      values,
    )
    if (critical.length === 0) {
      fire()
      return
    }
    const latestWhenAsked = latestCommandRef.current
    void requestCriticalConfirmation(critical).then((confirmed) => {
      if (confirmed) fire()
      else if (latestCommandRef.current === latestWhenAsked) setPending(null)
    })
  }

  const handleToggle = (next: boolean) => {
    if (primary === null || actionDisabled) return
    issueCommand(next, [canonicalToggle(primary.entry.key, next)])
  }

  const handleGroupToggle = (next: boolean) => {
    if (grouped.length === 0 || actionDisabled) return
    issueCommand(
      next,
      grouped.map((gang) => canonicalToggle(gang.key, next)),
    )
  }

  const handleLevel = (next: number) => {
    if (primary === null || actionDisabled) return
    issueCommand(next, [canonicalNumber(primary.entry.key, next)])
  }

  const showsOn = !unavailable && isOnTile(presented, entries)
  const climate = category === DeviceCategory.Climate ? climateActivityOf(entries) : null
  const lastPress = useLastPress(device, category === DeviceCategory.SceneController)
  const tone = unavailable ? null : resolveTileTone(presented, { on: showsOn, climate })
  const isCamera = category === DeviceCategory.Camera
  const pictureReason = unavailable
    ? device.availability.toLowerCase() === 'offline' ? 'Offline' : UNAVAILABLE_LABEL
    : null

  const hasControl = primary !== null || grouped.length > 0
  const switchSx =
    tone === null
      ? undefined
      : {
          '& .MuiSwitch-switchBase.Mui-checked': { color: toneKnob(tone) },
          '& .MuiSwitch-switchBase.Mui-checked + .MuiSwitch-track': { bgcolor: `${tone}.main`, opacity: 1 },
        }
  const nameNode = (
    <Typography
      variant="subtitle1"
      color={isCamera ? 'inherit' : 'textPrimary'}
      sx={{
        fontWeight: 700,
        lineHeight: 1.3,
        display: '-webkit-box',
        WebkitBoxOrient: 'vertical',
        WebkitLineClamp: 2,
        overflow: 'hidden',
        overflowWrap: 'anywhere',
      }}
    >
      {device.friendlyName}
    </Typography>
  )
  const stateNode = (
    <Typography
      variant="body2"
      color={isCamera ? 'inherit' : 'textSecondary'}
      data-testid="basic-device-state"
      noWrap
      sx={(theme) => ({ ...(tone === null || isCamera ? {} : { color: toneInkOnTile(theme, tone) }), pr: isCamera ? 0 : 3.5 })}
    >
      {unavailable ? UNAVAILABLE_LABEL : describeState(entries, primary?.entry ?? null, headline, category, climate, lastPress)}
    </Typography>
  )

  return (
    <Card
      elevation={1}
      data-testid="basic-device-tile"
      data-unavailable={unavailable ? 'true' : 'false'}
      data-on={showsOn ? 'true' : 'false'}
      data-reveals-star=""
      sx={{
        height: '100%',
        display: 'flex',
        flexDirection: 'column',
        position: 'relative',
        ...(tone === null
          ? {}
          : {
              backgroundImage: (theme: Theme) => {
                const tint = toneTint(theme, tone, 'tile')
                return `linear-gradient(${tint}, ${tint})`
              },
            }),
        opacity: unavailable ? 0.55 : 1,
        ...(isCamera
          ? {
              // eslint-disable-next-line no-restricted-syntax -- ink over a picture or its dark scrim, white in both schemes
              color: 'common.white',
              textShadow: '0 1px 3px black',
              minHeight: 200,
              gridRow: { sm: 'span 2' },
              gridColumn: { sm: 'span 2' },
            }
          : {}),
      }}
    >
      {isCamera && <CameraTileBackdrop hiddenReason={pictureReason} />}
      <Box
        sx={{
          position: 'absolute',
          zIndex: 1,
          ...(isCamera ? { top: 4, right: 4 } : { bottom: 6, right: 6 }),
        }}
      >
        <FavouriteStar deviceId={device.id} deviceName={device.friendlyName} onImage={isCamera} revealOnHover />
      </Box>

      <CardActionArea
        onClick={() => onOpen(device)}
        aria-label={device.friendlyName}
        sx={{
          flex: 1,
          p: 2,
          pr: isCamera ? 5 : 2,
          display: 'flex',
          flexDirection: isCamera ? 'row' : 'column',
          alignItems: isCamera ? 'flex-end' : 'stretch',
          justifyContent: 'flex-start',
          gap: isCamera ? 0 : 1.25,
          textAlign: 'left',
        }}
      >
        {isCamera ? (
          <Box sx={{ display: 'flex', alignItems: 'flex-start', gap: 1.25, minWidth: 0 }}>
            {/* eslint-disable-next-line no-restricted-syntax -- ink over a picture or its dark scrim, white in both schemes */}
            <Box data-testid="basic-device-icon" sx={{ color: 'common.white', display: 'flex', flexShrink: 0 }}>
              {getCategoryIcon(presented ?? device.deviceType)}
            </Box>
            <Box sx={{ minWidth: 0 }}>
              {nameNode}
              {stateNode}
            </Box>
          </Box>
        ) : (
          <>
            <Box
              data-testid="basic-device-icon"
              sx={(theme) => ({
                width: theme.reeve.size.iconChip,
                height: theme.reeve.size.iconChip,
                borderRadius: '50%',
                flexShrink: 0,
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'center',
                bgcolor: tone === null ? 'action.hover' : `${tone}.main`,
                color: tone === null ? 'text.secondary' : `${tone}.contrastText`,
              })}
            >
              {getCategoryIcon(presented ?? device.deviceType)}
            </Box>
            <Box sx={{ minWidth: 0 }}>
              {nameNode}
              {stateNode}
            </Box>
          </>
        )}
      </CardActionArea>

      {hasControl && !isCamera && (
        <Box
          data-testid="basic-device-control-slot"
          sx={(theme) => ({
            position: 'absolute',
            top: 16,
            right: 16,
            height: theme.reeve.size.iconChip,
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'flex-end',
            minWidth: 0,
            ...(primary !== null && primary.control === 'level'
              ? { width: `calc(100% - ${String(theme.reeve.size.iconChip + 32 + 12)}px)` }
              : { maxWidth: `calc(100% - ${String(theme.reeve.size.iconChip + 32 + 12)}px)` }),
          })}
        >
          {primary !== null && primary.control === 'toggle' && isOneOfManyGangs(primary.entry, entries) && (
            <Typography variant="caption" color="textSecondary" noWrap data-testid="basic-device-gang-label" sx={{ minWidth: 0, mr: 0.5 }}>
              {primary.entry.label}
            </Typography>
          )}
          {primary !== null &&
            (primary.control === 'toggle' ? (
              <Switch
                color="success"
                sx={switchSx}
                disabled={actionDisabled}
                checked={typeof pending === 'boolean' ? pending : (currentToggle(primary.entry) ?? false)}
                onChange={(event) => handleToggle(event.target.checked)}
                slotProps={{
                  input: {
                    role: 'switch',
                    'aria-label': toggleActionLabel(primary.entry, device.friendlyName, isOneOfManyGangs(primary.entry, entries)),
                  } as React.ComponentPropsWithRef<'input'>,
                }}
              />
            ) : (
              <Slider
                value={typeof pending === 'number' ? pending : currentLevel(primary.entry, primary.min)}
                min={primary.min}
                max={primary.max}
                step={primary.step ?? undefined}
                disabled={actionDisabled}
                onChange={(_event, value) => setPending(value)}
                onChangeCommitted={(_event, value) => handleLevel(value)}
                aria-label={`${primary.entry.label}: ${device.friendlyName}`}
                size="small"
                sx={{ mx: 1 }}
              />
            ))}
          {primary === null && grouped.length > 0 && (
            <Switch
              color="success"
              sx={switchSx}
              disabled={actionDisabled}
              checked={typeof pending === 'boolean' ? pending : groupedOn}
              onChange={(event) => handleGroupToggle(event.target.checked)}
              slotProps={{
                input: {
                  role: 'switch',
                  'aria-label': groupedToggleLabel(groupedUnreported ? null : groupedOn, device.friendlyName),
                } as React.ComponentPropsWithRef<'input'>,
              }}
            />
          )}
        </Box>
      )}
    </Card>
  )
})

function applyOptimisticValues(
  device: TypedDeviceSummary,
  values: DeviceCommandValue[],
): TypedDeviceSummary {
  const canonicalState: CanonicalStateMap = { ...device.canonicalState }
  let changed = false

  for (const value of values) {
    if (value.kind === CapabilityKind.Toggle && value.boolValue !== undefined) {
      canonicalState[value.key] = { kind: CapabilityKind.Toggle, toggle: value.boolValue }
      changed = true
    } else if (value.kind === CapabilityKind.Number && value.numberValue !== undefined) {
      canonicalState[value.key] = { kind: CapabilityKind.Number, number: value.numberValue }
      changed = true
    }
  }

  return changed ? { ...device, canonicalState } : device
}

async function refreshCommandedDevice(queryClient: QueryClient, deviceId: string): Promise<void> {
  const pushEpoch = devicePushEpoch(deviceId)
  let fresh: TypedDeviceDetail
  try {
    fresh = await queryClient.query({
      queryKey: queryKeys.typedDevice(deviceId),
      queryFn: ({ signal }) => apiClient.devices.getTypedDevice(deviceId, signal),
    })
  } catch {
    return
  }
  if (devicePushEpoch(deviceId) !== pushEpoch) return
  const folded = queryClient.getQueryData<TypedDeviceDetail>(queryKeys.typedDevice(deviceId)) ?? fresh

  queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
    current?.map((entry) => (entry.id === deviceId ? applyServerState(entry, folded) : entry)),
  )
}

function applyServerState(entry: TypedDeviceSummary, fresh: TypedDeviceDetail): TypedDeviceSummary {
  if (
    fresh.capturedAtUtc &&
    entry.capturedAtUtc &&
    new Date(fresh.capturedAtUtc) < new Date(entry.capturedAtUtc)
  ) {
    return entry
  }
  return {
    ...entry,
    availability: fresh.availability,
    capturedAtUtc: fresh.capturedAtUtc,
    lastSeenAtUtc: fresh.lastSeenAtUtc,
    freshness: fresh.freshness,
    isControllable: fresh.isControllable,
    effectiveAccess: fresh.effectiveAccess,
    availabilityDescriptor: fresh.availabilityDescriptor,
    canonicalState: fresh.canonicalState,
  }
}

function isOnTile(category: ReturnType<typeof normalizeDeviceCategory>, entries: CapabilityModelEntry[]): boolean {
  const anyGangOn = entries.some((entry) => isChannelGang(entry.key) && currentToggle(entry) === true)
  if (category === DeviceCategory.Light) {
    return anyGangOn || entries.some((entry) => entry.key === 'light.isOn' && currentToggle(entry) === true)
  }
  return (category === DeviceCategory.Outlet || category === DeviceCategory.Switch) && anyGangOn
}

function currentToggle(entry: CapabilityModelEntry): boolean | null {
  if (entry.value?.kind !== CapabilityKind.Toggle) return null
  return entry.value.toggle ?? null
}

function toggleActionLabel(entry: CapabilityModelEntry, friendlyName: string, namesGang: boolean): string {
  const state = currentToggle(entry)
  if (state === null) return `${entry.label}: ${friendlyName}`
  const subject = namesGang ? `${entry.label}, ${friendlyName}` : friendlyName
  return `${state ? 'Turn off' : 'Turn on'}: ${subject}`
}

function groupedToggleLabel(on: boolean | null, friendlyName: string): string {
  if (on === null) return `All channels: ${friendlyName}`
  return `${on ? 'Turn off' : 'Turn on'} all channels: ${friendlyName}`
}

function isOneOfManyGangs(entry: CapabilityModelEntry, entries: CapabilityModelEntry[]): boolean {
  return isChannelGang(entry.key) && entries.filter((candidate) => isChannelGang(candidate.key)).length > 1
}

function currentLevel(entry: CapabilityModelEntry, min: number): number {
  if (entry.value?.kind === CapabilityKind.Number && entry.value.number != null) {
    return entry.value.number
  }
  return min
}

function foldGangs(entries: CapabilityModelEntry[]): string | null {
  const reported = entries.filter(
    (entry) =>
      isChannelGang(entry.key) &&
      entry.kind === CapabilityKind.Toggle &&
      entry.value?.kind === CapabilityKind.Toggle &&
      entry.value.toggle != null,
  )
  if (reported.length === 0) return null

  const onCount = reported.filter((entry) => currentToggle(entry) === true).length
  if (reported.length === 1) return onCount === 1 ? ON_LABEL : OFF_LABEL
  return `${onCount} of ${reported.length} on`
}

const STATE_TOGGLE_NAMES = new Set([
  'isOn',
  'isOpen',
  'contactOpen',
  'smokeDetected',
  'coDetected',
  'gasDetected',
  'leakDetected',
  'rainDetected',
  'freezeDetected',
  'motionDetected',
  'motion',
  'occupancyDetected',
  'presenceDetected',
  'vibrationDetected',
  'tamperDetected',
  'faultDetected',
  'privacyShutter',
  'livestreamPrivacy',
])

function isStateToggleName(name: string): boolean {
  return STATE_TOGGLE_NAMES.has(name) || name.endsWith('Detected')
}

const STATE_TOGGLE_WORDS: Record<string, { on: string; off: string }> = {
  isOn: { on: ON_LABEL, off: OFF_LABEL },
  isOpen: { on: 'Open', off: 'Closed' },
  smokeDetected: { on: 'Smoke', off: 'Clear' },
  coDetected: { on: 'CO', off: 'Clear' },
  faultDetected: { on: 'Fault', off: 'OK' },
  privacyShutter: { on: 'Privacy on', off: '' },
  motion: { on: 'Motion', off: '' },
  livestreamPrivacy: { on: 'Privacy on', off: '' },
}

const GENERIC_DETECTION_WORDS = { on: 'Detected', off: 'Clear' }

function stateToggleText(entry: CapabilityModelEntry): string | null {
  if (SENSOR_TREATMENTS[entry.key] !== undefined) return getTreatment(entry).format(entry)

  const twin = SENSOR_TREATMENTS[`sensor.${capabilityName(entry.key)}`]
  if (twin !== undefined) return twin.format(entry)

  const toggle = entry.value?.kind === CapabilityKind.Toggle ? entry.value.toggle : null
  if (toggle === null || toggle === undefined) return null

  const name = capabilityName(entry.key)
  const words = STATE_TOGGLE_WORDS[name] ?? (name.endsWith('Detected') ? GENERIC_DETECTION_WORDS : null)
  if (words == null) return null
  return toggle ? words.on : words.off
}

function describeStateWord(
  entries: CapabilityModelEntry[],
  primary: CapabilityModelEntry | null,
): { key: string; text: string } | null {
  for (const entry of entries) {
    if (entry.kind !== CapabilityKind.Toggle) continue
    if (isChannelGang(entry.key)) continue
    if (!isStateToggleName(capabilityName(entry.key))) continue
    const text = stateToggleText(entry)
    if (text !== null && text !== '') return { key: entry.key, text }
  }

  const oneOfMany = primary !== null && isOneOfManyGangs(primary, entries)
  if (primary !== null && primary.kind === CapabilityKind.Toggle && !oneOfMany) {
    const toggle = primary.value?.kind === CapabilityKind.Toggle ? primary.value.toggle : null
    if (toggle !== null && toggle !== undefined) {
      return { key: primary.key, text: toggle ? ON_LABEL : OFF_LABEL }
    }
  }

  if (primary === null || oneOfMany) {
    const fold = foldGangs(entries)
    if (fold !== null) return { key: '', text: fold }
  }
  return null
}

function describeStateToken(
  entries: CapabilityModelEntry[],
  tokenKeys: readonly string[],
): { key: string; text: string } | null {
  for (const key of tokenKeys) {
    const entry = entries.find((candidate) => candidate.key === key)
    if (entry?.value?.kind !== CapabilityKind.Enum) continue
    const text = formatCanonicalToken(entry.value.text)
    if (text !== '') return { key, text }
  }
  return null
}

function describeChosenState(
  entries: CapabilityModelEntry[],
  lead: readonly { key: string; text: string }[],
  chosenKeys: readonly string[],
  primaryReadingKey: string | null,
): string {
  const parts = lead.map((part) => part.text)
  const spokenFor = new Set<string>(lead.map((part) => part.key))
  for (const key of chosenKeys) {
    if (spokenFor.has(key)) continue
    const entry = entries.find((candidate) => candidate.key === key)
    if (entry === undefined) continue
    const text = speakReading(entry, primaryReadingKey)
    if (text === null || text === '') continue
    parts.push(text)
    spokenFor.add(key)
  }
  return parts.length === 0 ? ONLINE_LABEL : parts.join(' · ')
}

function speakReading(entry: CapabilityModelEntry, primaryReadingKey: string | null): string | null {
  if (entry.kind === CapabilityKind.Enum || entry.kind === CapabilityKind.OpenEnum) {
    if (entry.value?.kind !== entry.kind) return null
    return entry.kind === CapabilityKind.OpenEnum ? formatOpenEnumLabel(entry.value.text) : formatCanonicalToken(entry.value.text)
  }
  return speakNamed(entry, primaryReadingKey)
}

function sentenceCase(label: string): string {
  return label
    .split(' ')
    .map((word, position) => (position > 0 && /^[A-Z][a-z]+$/.test(word) ? word.toLowerCase() : word))
    .join(' ')
}

function speakNamed(entry: CapabilityModelEntry, primaryReadingKey: string | null): string | null {
  const text = getTreatment(entry).format(entry)
  if (text === null || text === '' || entry.kind !== CapabilityKind.Number || entry.key === primaryReadingKey) return text
  return `${sentenceCase(capabilityLabel(entry))} ${text}`
}

function describeState(
  entries: CapabilityModelEntry[],
  primary: CapabilityModelEntry | null,
  headline: TileHeadline,
  category: ReturnType<typeof normalizeDeviceCategory>,
  climate: ClimateActivity | null,
  lastPress: string | undefined,
): string {
  const parts: string[] = []
  const spokenFor = new Set<string>()

  const word = describeStateWord(entries, primary)
  const token = describeStateToken(entries, headline.stateTokenKeys)
  const cover = category === DeviceCategory.Cover ? describeCoverLine(entries, headline.positionKey) : []
  if (headline.chosenReadingKeys !== null) {
    const lead = word !== null ? [word] : token !== null ? [token] : cover
    return describeChosenState(entries, lead, headline.chosenReadingKeys, headline.primaryReadingKey)
  }

  if (climate !== null) return describeClimate(climate, entries, (entry) => getTreatment(entry).format(entry))
  if (category === DeviceCategory.Climate) {
    const byMode = describeClimateMode(entries, (entry) => getTreatment(entry).format(entry))
    if (byMode !== null) return byMode
  }
  if (category === DeviceCategory.SceneController && lastPress !== undefined) return lastPress
  const chimeEnabled = category === DeviceCategory.Chime ? entries.find((entry) => entry.key === 'chime.enabled') : undefined
  if (chimeEnabled !== undefined) {
    return chimeEnabled.value?.kind === CapabilityKind.Toggle && chimeEnabled.value.toggle === false ? 'Disabled' : 'Ready'
  }

  if (word !== null) {
    parts.push(word.text)
    spokenFor.add(word.key)
  }

  if (token !== null) {
    parts.push(token.text)
    spokenFor.add(token.key)
  }

  for (const part of cover) {
    if (parts.length >= 2) break
    parts.push(part.text)
    spokenFor.add(part.key)
  }

  if (parts.length < 2) {
    const reading = speakFirst(entries, headline.readingKeys, primary, spokenFor, headline.primaryReadingKey)
    if (reading !== null) parts.push(reading)
  }

  return parts.length === 0 ? ONLINE_LABEL : parts.join(' · ')
}

function describeCoverLine(
  entries: CapabilityModelEntry[],
  positionKey: string | null,
): { key: string; text: string }[] {
  const find = (key: string) => entries.find((entry) => entry.key === key)
  const enumText = (entry: CapabilityModelEntry | undefined) =>
    entry?.value?.kind === CapabilityKind.Enum ? entry.value.text : null
  const positionEntry = positionKey === null ? undefined : find(positionKey)
  const movingEntry = find('cover.moving')
  const position = positionEntry?.value?.kind === CapabilityKind.Number ? positionEntry.value.number : null
  const { motion, openness } = describeCoverStatus({
    position,
    positionUnit: formatCanonicalUnit(positionEntry?.unit) || '%',
    deviceClass: enumText(find('cover.deviceClass')),
    state: enumText(find('cover.state')),
    moving: movingEntry?.value?.kind === CapabilityKind.Toggle ? (movingEntry.value.toggle ?? null) : null,
  })
  const parts: { key: string; text: string }[] = []
  if (motion !== null) parts.push({ key: 'cover.state', text: motion })
  if (openness !== null) {
    parts.push({ key: position !== null && positionEntry !== undefined ? positionEntry.key : 'cover.state', text: openness })
  }
  return parts
}

function speakFirst(
  entries: CapabilityModelEntry[],
  keys: readonly string[],
  primary: CapabilityModelEntry | null,
  spokenFor: Set<string>,
  primaryReadingKey: string | null,
): string | null {
  for (const key of keys) {
    if (primary !== null && key === primary.key) continue
    if (spokenFor.has(key)) continue
    const entry = entries.find((candidate) => candidate.key === key)
    if (entry === undefined) continue
    const text = speakNamed(entry, primaryReadingKey)
    if (text !== null && text !== '') return text
  }
  return null
}

function resolveCommandDeviceType(deviceType: string | null | undefined): CanonicalDeviceType | null {
  const parsed = canonicalDeviceTypeSchema.safeParse(normalizeDeviceCategory(deviceType))
  return parsed.success ? parsed.data : null
}
