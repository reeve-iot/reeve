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
import { isUnreachable, UNAVAILABLE_LABEL, useBasicUnavailable } from '../devices/basic/basicAvailability'
import { COMMAND_FAILURE_COPY } from '../devices/basic/commandFailureCopy'
import { OFF_LABEL, ON_LABEL } from '../devices/basic/deviceStateWords'
import { isAbnormalAlarmState, isAlarmStateKey } from '../devices/detection'
import { DeviceCategory, getCategoryIcon, normalizeDeviceCategory, presentedCategory } from '../devices/deviceCategory'
import { devicePushEpoch } from '../devices/devicePushEpoch'
import {
  formatCanonicalToken,
  formatCanonicalUnit,
  formatCapabilityValue,
  type CapabilityModelEntry,
} from '../devices/controls/capabilityRendering'
import { describeCoverStatus } from '../devices/controls/coverPresentation'
import { resolveTileTone } from './tileTone'
import { toneInkOnTile, toneKnob, toneTint, type Tone } from '../ui/tone'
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
import { useLastDoorbellRing } from '../devices/controls/useLastDoorbellRing'
import { channelLabelOfMember } from '../devices/controls/channelMembers'
import { EvChargerCapabilityKeys, evChargerStateOf, evChargerStateWord, isEvChargerActive } from '../devices/controls/evChargerState'
import { formatTimestamp } from '../../lib/formatDate'
import { criticalItemsOfCommand } from '../devices/critical/criticalCommand'
import { requestCriticalConfirmation } from '../devices/critical/criticalConfirmation'

const ONLINE_LABEL = 'Online'

export interface DeviceTileProps {
  device: TypedDeviceSummary
  onOpen: (device: TypedDeviceSummary) => void
}

type PendingValue = number | boolean | null

interface TileCommand {
  commandId: number
  values: DeviceCommandValue[]
}

let commandSequence = 0

function nextCommandId(): number {
  commandSequence += 1
  return commandSequence
}

interface ControlSlotContext {
  device: TypedDeviceSummary
  primary: ReturnType<typeof asQuickAction> | null
  entries: CapabilityModelEntry[]
  grouped: ReturnType<typeof groupedPowerGangs>
  groupedOn: boolean
  groupedUnreported: boolean
  pending: PendingValue
  setPending: (value: PendingValue) => void
  actionDisabled: boolean
  switchSx: object | undefined
  handleToggle: (next: boolean) => void
  handleGroupToggle: (next: boolean) => void
  handleLevel: (next: number) => void
}

function renderControlSlot(context: ControlSlotContext) {
  const {
    device,
    primary,
    entries,
    grouped,
    groupedOn,
    groupedUnreported,
    pending,
    setPending,
    actionDisabled,
    switchSx,
    handleToggle,
    handleGroupToggle,
    handleLevel,
  } = context
  return (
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
  )
}

function rollbackFailedCommand(
  queryClient: QueryClient,
  deviceId: string,
  error: Error | null,
  superseded: boolean,
  previousEntry: TypedDeviceSummary | undefined,
) {
  if (error !== null && !superseded && previousEntry !== undefined) {
    queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
      current?.map((entry) => (entry.id === deviceId ? previousEntry : entry)),
    )
  }
}

function unavailablePictureReason(availability: string): string {
  return availability.toLowerCase() === 'offline' ? 'Offline' : UNAVAILABLE_LABEL
}

function settleTileCommand(
  queryClient: QueryClient,
  deviceId: string,
  outcome: {
    error: Error | null
    superseded: boolean
    previousEntry: TypedDeviceSummary | undefined
    isLatest: boolean
    setPending: (value: PendingValue) => void
  },
) {
  rollbackFailedCommand(queryClient, deviceId, outcome.error, outcome.superseded, outcome.previousEntry)
  if (outcome.isLatest) outcome.setPending(null)
  void queryClient.invalidateQueries({
    queryKey: queryKeys.typedDevices,
    refetchType: 'none',
  })
  if (!outcome.superseded) void refreshCommandedDevice(queryClient, deviceId)
}

function tileSwitchSx(tone: Tone | null) {
  return tone === null
    ? undefined
    : {
        '& .MuiSwitch-switchBase.Mui-checked': { color: toneKnob(tone) },
        '& .MuiSwitch-switchBase.Mui-checked + .MuiSwitch-track': { bgcolor: `${tone}.main`, opacity: 1 },
      }
}

function tileStateSx(tone: Tone | null, isCamera: boolean) {
  return (theme: Theme) => ({
    ...(tone === null || isCamera ? {} : { color: toneInkOnTile(theme, tone) }),
    pr: isCamera ? 0 : 3.5,
  })
}

function tileIconChipSx(tone: Tone | null) {
  return (theme: Theme) => ({
    width: theme.reeve.size.iconChip,
    height: theme.reeve.size.iconChip,
    borderRadius: '50%',
    flexShrink: 0,
    display: 'flex',
    alignItems: 'center',
    justifyContent: 'center',
    bgcolor: tone === null ? 'action.hover' : `${tone}.main`,
    color: tone === null ? 'text.secondary' : `${tone}.contrastText`,
  })
}

function tileStarSlotSx(isCamera: boolean) {
  return {
    position: 'absolute',
    zIndex: 1,
    ...(isCamera ? { top: 4, right: 4 } : { bottom: 6, right: 6 }),
  } as const
}

function tileActionAreaSx(isCamera: boolean) {
  return {
    flex: 1,
    p: 2,
    pr: isCamera ? 5 : 2,
    display: 'flex',
    flexDirection: isCamera ? 'row' : 'column',
    alignItems: isCamera ? 'flex-end' : 'stretch',
    justifyContent: 'flex-start',
    gap: isCamera ? 0 : 1.25,
    textAlign: 'left',
  } as const
}

function tileCardSx(tone: Tone | null, isCamera: boolean, unavailable: boolean) {
  return {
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
  } as const
}

function tileDescriptor(device: TypedDeviceSummary) {
  return device.canonicalState == null && isUnreachable(device.availability) ? null : device.availabilityDescriptor
}

function resolveTileModel(
  category: ReturnType<typeof normalizeDeviceCategory>,
  availabilityDescriptor: TypedDeviceSummary['availabilityDescriptor'],
  canonicalState: TypedDeviceSummary['canonicalState'],
  basicTilePreferences: TypedDeviceSummary['basicTilePreferences'],
) {
  const modelEntries = tileCapabilityEntries({ availabilityDescriptor, canonicalState })
  const chosen = resolveTileHeadline(category, modelEntries, basicTilePreferences)
  const actionEntry = modelEntries.find((entry) => entry.key === chosen.quickActionKey)
  return {
    entries: modelEntries,
    headline: chosen,
    primary: actionEntry === undefined ? null : asQuickAction(actionEntry),
  }
}

function sendTileCommand(
  device: TypedDeviceSummary,
  commandDeviceType: CanonicalDeviceType | null,
  values: DeviceCommandValue[],
) {
  if (commandDeviceType === null) {
    return Promise.reject(new Error(`Unsupported canonical device type: ${device.deviceType}`))
  }
  return apiClient.devices.sendCanonicalCommand(device.id, {
    deviceType: commandDeviceType,
    values,
  })
}

async function applyOptimisticCommand(queryClient: QueryClient, deviceId: string, values: DeviceCommandValue[]) {
  await queryClient.cancelQueries({ queryKey: queryKeys.typedDevices })
  const previousEntry = queryClient
    .getQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices)
    ?.find((entry) => entry.id === deviceId)
  queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
    current?.map((entry) => (entry.id === deviceId ? applyOptimisticValues(entry, values) : entry)),
  )
  return { previousEntry }
}

function groupedGangsFor(
  primary: ReturnType<typeof asQuickAction> | null,
  entries: CapabilityModelEntry[],
  basicTilePreferences: TypedDeviceSummary['basicTilePreferences'],
): CapabilityModelEntry[] {
  return primary === null && (basicTilePreferences == null || basicTilePreferences.quickAction === 'auto')
    ? groupedPowerGangs(entries)
    : []
}

function settleConfirmation(
  confirmed: boolean,
  fire: () => void,
  unchangedSinceAsked: boolean,
  setPending: (value: PendingValue) => void,
) {
  if (confirmed) fire()
  else if (unchangedSinceAsked) setPending(null)
}

export const DeviceTile = memo(function DeviceTile({ device, onOpen }: DeviceTileProps) {
  const queryClient = useQueryClient()

  const category = normalizeDeviceCategory(device.deviceType)
  const presented = presentedCategory(device)
  const { canonicalState, basicTilePreferences } = device
  const availabilityDescriptor = tileDescriptor(device)
  const { entries, headline, primary } = useMemo(() => {
    return resolveTileModel(category, availabilityDescriptor, canonicalState, basicTilePreferences)
  }, [category, availabilityDescriptor, canonicalState, basicTilePreferences])

  const unavailable = useBasicUnavailable(device)
  const canControl = device.effectiveAccess.canControl
  const commandDeviceType = resolveCommandDeviceType(device.deviceType)

  const [pending, setPending] = useState<PendingValue>(null)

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
    mutationFn: ({ values }: TileCommand) => sendTileCommand(device, commandDeviceType, values),
    onMutate: ({ values }: TileCommand) => applyOptimisticCommand(queryClient, device.id, values),
    onSettled: (_data, error, { commandId }: TileCommand, context) => {
      const superseded = commandId !== latestCommandRef.current || hasLaterCommandInFlight(commandId)

      settleTileCommand(queryClient, device.id, {
        error,
        superseded,
        previousEntry: context?.previousEntry,
        isLatest: commandId === latestCommandRef.current,
        setPending,
      })
    },
  })

  const grouped = useMemo(
    () => groupedGangsFor(primary, entries, basicTilePreferences),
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
    void requestCriticalConfirmation(critical).then((confirmed) =>
      settleConfirmation(confirmed, fire, latestCommandRef.current === latestWhenAsked, setPending),
    )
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
  const doorbell = useLastDoorbellRing(device.id, category === DeviceCategory.Camera)
  const lastRing =
    doorbell.lastRingUtc === null ? undefined : `Last ring · ${formatTimestamp(doorbell.lastRingUtc, { now: doorbell.now })}`
  const tone = unavailable ? null : resolveTileTone(presented, { on: showsOn, climate })
  const isCamera = category === DeviceCategory.Camera
  const pictureReason = unavailable ? unavailablePictureReason(device.availability) : null

  const hasControl = primary !== null || grouped.length > 0
  const switchSx = tileSwitchSx(tone)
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
      sx={tileStateSx(tone, isCamera)}
    >
      {unavailable ? UNAVAILABLE_LABEL : describeState(entries, primary?.entry ?? null, headline, category, climate, category === DeviceCategory.Camera ? lastRing : lastPress)}
    </Typography>
  )

  return (
    <Card
      elevation={1}
      data-testid="basic-device-tile"
      data-unavailable={unavailable ? 'true' : 'false'}
      data-on={showsOn ? 'true' : 'false'}
      data-reveals-star=""
      sx={tileCardSx(tone, isCamera, unavailable)}
    >
      {isCamera && <CameraTileBackdrop hiddenReason={pictureReason} />}
      <Box
        sx={tileStarSlotSx(isCamera)}
      >
        <FavouriteStar deviceId={device.id} deviceName={device.friendlyName} onImage={isCamera} revealOnHover />
      </Box>

      <CardActionArea
        onClick={() => onOpen(device)}
        aria-label={device.friendlyName}
        sx={tileActionAreaSx(isCamera)}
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
              sx={tileIconChipSx(tone)}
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

      {hasControl && !isCamera &&
        renderControlSlot({
          device,
          primary,
          entries,
          grouped,
          groupedOn,
          groupedUnreported,
          pending,
          setPending,
          actionDisabled,
          switchSx,
          handleToggle,
          handleGroupToggle,
          handleLevel,
        })}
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
  if (category === DeviceCategory.EvCharger) {
    return isEvChargerActive(evChargerStateOf(entries.find((entry) => entry.key === EvChargerCapabilityKeys.state)))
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

const APPLIANCE_REMAINING_KEY = 'appliance.remainingTime'

function hasTimeLeft(entries: CapabilityModelEntry[]): boolean {
  const remaining = entries.find((entry) => entry.key === APPLIANCE_REMAINING_KEY)?.value
  return remaining?.kind === CapabilityKind.Number && typeof remaining.number === 'number' && remaining.number > 0
}

const WATER_HEATER_BOOST_KEY = 'waterheater.boost'

function isBoosting(entries: CapabilityModelEntry[]): boolean {
  const boost = entries.find((entry) => entry.key === WATER_HEATER_BOOST_KEY)?.value
  return boost?.kind === CapabilityKind.Toggle && boost.toggle === true
}

const APPLIANCE_CHANNEL_TEMPERATURE = /\.channels\[\d+\]\.currentTemperature$/

function describeApplianceChannels(entries: CapabilityModelEntry[]): string[] {
  const temperatures = entries
    .filter((entry) => APPLIANCE_CHANNEL_TEMPERATURE.test(entry.key) && entry.value?.kind === CapabilityKind.Number && entry.value.number != null)
    .map((entry) => `${channelLabelOfMember(entry.label)} ${formatCapabilityValue(entry)}`)
  if (temperatures.length > 0) return temperatures
  const fold = foldGangs(entries)
  return fold === null ? [] : [fold]
}

function leadingStateWord(
  entries: CapabilityModelEntry[],
  primary: CapabilityModelEntry | null,
  category: ReturnType<typeof normalizeDeviceCategory>,
  token: { key: string; text: string } | null,
): { key: string; text: string } | null {
  if ((category === DeviceCategory.Appliance || category === DeviceCategory.EvCharger) && token !== null) return null
  if (category === DeviceCategory.WaterHeater && isBoosting(entries)) return { key: WATER_HEATER_BOOST_KEY, text: 'Boost' }
  return describeStateWord(entries, primary)
}

function withoutSpentTimeLeft(entries: CapabilityModelEntry[]): CapabilityModelEntry[] {
  return hasTimeLeft(entries) ? entries : entries.filter((entry) => entry.key !== APPLIANCE_REMAINING_KEY)
}

interface StatePart {
  key: string
  text: string
}

function stateToggleParts(entries: CapabilityModelEntry[]): (StatePart & { on: boolean })[] {
  return entries.flatMap((entry) => {
    if (entry.kind !== CapabilityKind.Toggle || isChannelGang(entry.key)) return []
    if (!isStateToggleName(capabilityName(entry.key))) return []
    const text = stateToggleText(entry)
    return text === null || text === '' ? [] : [{ key: entry.key, text, on: currentToggle(entry) === true }]
  })
}

function describeToggleStateWord(entries: CapabilityModelEntry[]): StatePart | null {
  const parts = stateToggleParts(entries)
  return parts.find((part) => part.on) ?? parts[0] ?? null
}

const HAZARD_ORDER = ['smokeDetected', 'coDetected', 'gasDetected']
const HAZARDS: ReadonlySet<string> = new Set([...HAZARD_ORDER, 'leakDetected'])

function hazardRank(key: string): number {
  const rank = HAZARD_ORDER.indexOf(capabilityName(key))
  return rank < 0 ? HAZARD_ORDER.length : rank
}

function alarmStateParts(entries: CapabilityModelEntry[]): (StatePart & { abnormal: boolean })[] {
  return entries.flatMap((entry) => {
    if (!isAlarmStateKey(entry.key) || entry.value?.kind !== CapabilityKind.Enum) return []
    const token = entry.value.text
    return token == null || token === ''
      ? []
      : [{ key: entry.key, text: formatCanonicalToken(token), abnormal: isAbnormalAlarmState(token) }]
  })
}

function describeAlarm(
  entries: CapabilityModelEntry[],
  category: ReturnType<typeof normalizeDeviceCategory>,
): StatePart[] {
  if (
    category !== DeviceCategory.SmokeCoDetector &&
    category !== DeviceCategory.GasDetector &&
    category !== DeviceCategory.Sensor
  ) {
    return []
  }
  const detected = stateToggleParts(entries)
    .filter((part) => part.on && !['isOn', 'isOpen'].includes(capabilityName(part.key)))
    .sort((a, b) => hazardRank(a.key) - hazardRank(b.key))
  const states = alarmStateParts(entries)
  if (detected.length === 0) return states.filter((state) => state.abnormal)
  return [...detected, ...states.map((state) => (state.abnormal ? state : { key: state.key, text: '' }))]
}

function withoutFalseToggles(entries: CapabilityModelEntry[]): CapabilityModelEntry[] {
  return entries.filter((entry) => entry.kind !== CapabilityKind.Toggle || currentToggle(entry) !== false)
}

function describePrimaryToggleWord(
  primary: CapabilityModelEntry | null,
  oneOfMany: boolean,
): { key: string; text: string } | null {
  if (primary !== null && primary.kind === CapabilityKind.Toggle && !oneOfMany) {
    const toggle = primary.value?.kind === CapabilityKind.Toggle ? primary.value.toggle : null
    if (toggle !== null && toggle !== undefined) {
      return { key: primary.key, text: toggle ? ON_LABEL : OFF_LABEL }
    }
  }
  return null
}

function describeStateWord(
  entries: CapabilityModelEntry[],
  primary: CapabilityModelEntry | null,
): { key: string; text: string } | null {
  const toggleWord = describeToggleStateWord(entries)
  if (toggleWord !== null) return toggleWord

  const oneOfMany = primary !== null && isOneOfManyGangs(primary, entries)
  const primaryWord = describePrimaryToggleWord(primary, oneOfMany)
  if (primaryWord !== null) return primaryWord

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
    const text =
      key === EvChargerCapabilityKeys.state
        ? (evChargerStateWord(entry.value.text) ?? formatCanonicalToken(entry.value.text))
        : formatCanonicalToken(entry.value.text)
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
  const parts = lead.map((part) => part.text).filter((text) => text !== '')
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

function leadStateParts(
  alarm: StatePart[],
  word: { key: string; text: string } | null,
  token: { key: string; text: string } | null,
  cover: { key: string; text: string }[],
): { key: string; text: string }[] {
  if (alarm.length > 0) return alarm
  if (word !== null) return [word]
  if (token !== null) return [token]
  return cover
}

function describeSpecialState(
  entries: CapabilityModelEntry[],
  category: ReturnType<typeof normalizeDeviceCategory>,
  climate: ClimateActivity | null,
  lastPress: string | undefined,
): string | null {
  if (climate !== null) return describeClimate(climate, entries, (entry) => getTreatment(entry).format(entry))
  if (category === DeviceCategory.Climate) {
    const byMode = describeClimateMode(entries, (entry) => getTreatment(entry).format(entry))
    if (byMode !== null) return byMode
  }
  if ((category === DeviceCategory.SceneController || category === DeviceCategory.Camera) && lastPress !== undefined) return lastPress
  const chimeEnabled = category === DeviceCategory.Chime ? entries.find((entry) => entry.key === 'chime.enabled') : undefined
  if (chimeEnabled !== undefined) {
    return chimeEnabled.value?.kind === CapabilityKind.Toggle && chimeEnabled.value.toggle === false ? 'Disabled' : 'Ready'
  }
  return null
}

function describeState(
  allEntries: CapabilityModelEntry[],
  primary: CapabilityModelEntry | null,
  headline: TileHeadline,
  category: ReturnType<typeof normalizeDeviceCategory>,
  climate: ClimateActivity | null,
  lastPress: string | undefined,
): string {
  const entries = category === DeviceCategory.Appliance ? withoutSpentTimeLeft(allEntries) : allEntries
  const token = describeStateToken(entries, headline.stateTokenKeys)
  const word = leadingStateWord(entries, primary, category, token)
  const cover = category === DeviceCategory.Cover ? describeCoverLine(entries, headline.positionKey) : []
  const alarm = describeAlarm(entries, category)
  if (headline.chosenReadingKeys !== null) {
    const lead = leadStateParts(alarm, word, token, cover)
    const hazard = alarm.some((part) => HAZARDS.has(capabilityName(part.key)))
    const choosable = hazard ? withoutFalseToggles(entries) : entries
    return describeChosenState(choosable, lead, headline.chosenReadingKeys, headline.primaryReadingKey)
  }

  const special = alarm.length > 0 ? null : describeSpecialState(entries, category, climate, lastPress)
  if (special !== null) return special

  const spoken = alarm.length > 0 ? alarm : [word, token].filter((phrase) => phrase !== null)
  const phrases = [...spoken, ...cover.slice(0, 2 - spoken.length)]
  const parts = phrases.map((phrase) => phrase.text).filter((text) => text !== '')
  const spokenFor = new Set(phrases.map((phrase) => phrase.key))

  if (category === DeviceCategory.Appliance) {
    parts.push(...describeApplianceChannels(entries).slice(0, 2 - parts.length))
  }

  if (parts.length < 2) {
    const readable = alarm.length > 0 ? withoutFalseToggles(entries) : entries
    const reading = speakFirst(readable, headline.readingKeys, primary, spokenFor, headline.primaryReadingKey)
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
