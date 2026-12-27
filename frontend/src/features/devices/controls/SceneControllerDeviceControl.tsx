import { useState, useEffect, useReducer, useRef, useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Chip from '@mui/material/Chip'
import BatteryStdIcon from '@mui/icons-material/BatteryStd'
import type {
  DeviceEventLogResponse,
  DeviceEventOccurredEvent,
  DeviceEventPayload,
} from '../../../contracts/generated/devices'
import type { TypedSceneControllerDevice } from '../../../contracts/typedDeviceContracts'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { getCategoryIcon } from '../deviceCategory'
import { useDeviceCommandTarget } from '../commandTarget'
import { DIAL_ROTATED, declaredChannelLabel, signedSteps } from '../dial'
import {
  buildCapabilityModel,
  getCanonicalChannels,
  getCapability,
  numberValue,
  toggleValue,
} from './capabilityRendering'
import { Timestamp } from '../../../lib/Timestamp'
import { toneTint } from '../../ui/tone'
import { formatNumber } from '../../../lib/formatNumber'

const EventTypeTokens = {
  ButtonSingleClick: 'button.singleClick',
  ButtonDoubleClick: 'button.doubleClick',
  ButtonTripleClick: 'button.tripleClick',
  ButtonHold: 'button.hold',
  ButtonRelease: 'button.release',
  SceneControllerScene: 'sceneController.scene',
  Raw: 'raw',
} as const

const WHOLE_DEVICE_BUCKET = -1

const STORED_EVENT_COUNT = 100

type EventsByBucket = Record<number, DeviceEventOccurredEvent>

function storedRowToEvent(row: DeviceEventLogResponse): DeviceEventOccurredEvent {
  return {
    deviceId: row.deviceId,
    eventType: row.eventType,
    occurredAtUtc: row.occurredAtUtc,
    payload: { buttonIndex: row.buttonIndex, clickCount: row.clickCount, sceneId: row.sceneId, raw: row.raw, steps: row.steps },
  }
}

function lastPressSeed(device: TypedSceneControllerDevice): DeviceEventOccurredEvent[] {
  const last = device.lastEvent
  if (!last?.occurredAtUtc) return []
  return [{ deviceId: device.id, eventType: EventTypeTokens.Raw, occurredAtUtc: last.occurredAtUtc, payload: { buttonIndex: last.buttonIndex } }]
}

function lastRotationSeed(device: TypedSceneControllerDevice): DeviceEventOccurredEvent[] {
  const last = device.lastRotation
  if (!last?.occurredAtUtc) return []
  return [{
    deviceId: device.id,
    eventType: DIAL_ROTATED,
    occurredAtUtc: last.occurredAtUtc,
    payload: { buttonIndex: last.buttonIndex, steps: last.steps },
  }]
}

const occurredMs = (event: DeviceEventOccurredEvent) => new Date(event.occurredAtUtc).getTime()

function newestPerBucket(events: DeviceEventOccurredEvent[], into: EventsByBucket = {}): EventsByBucket {
  const result: EventsByBucket = { ...into }
  for (const event of events) {
    const bucket = event.payload.buttonIndex ?? WHOLE_DEVICE_BUCKET
    const current = result[bucket]
    if (!current || occurredMs(event) > occurredMs(current)) result[bucket] = event
  }
  return result
}

function neutralActivityLabel(payload: DeviceEventPayload, includeButton: boolean): string {
  if (payload.buttonIndex == null) return 'Activity reported'
  return includeButton ? `Button ${payload.buttonIndex + 1} pressed` : 'Button pressed'
}

function formatEventType(
  device: TypedSceneControllerDevice,
  event: DeviceEventOccurredEvent,
  includeButton = true,
  showExtraInfo = true,
): string {
  const { payload } = event
  const btn = includeButton && payload.buttonIndex != null ? ` (button ${payload.buttonIndex + 1})` : ''
  switch (event.eventType) {
    case DIAL_ROTATED: {
      const rotation = payload.steps != null ? `Rotated ${signedSteps(payload.steps)}` : 'Rotated'
      if (!includeButton || payload.buttonIndex == null) return payload.steps != null ? rotation : 'Dial rotated'
      return `${declaredChannelLabel(device, payload.buttonIndex) ?? `Dial ${payload.buttonIndex + 1}`} · ${rotation}`
    }
    case EventTypeTokens.ButtonSingleClick:
      return `Single click${btn}`
    case EventTypeTokens.ButtonDoubleClick:
      return `Double click${btn}`
    case EventTypeTokens.ButtonTripleClick:
      return `Triple click${btn}`
    case EventTypeTokens.ButtonHold:
      return `Hold${btn}`
    case EventTypeTokens.ButtonRelease:
      return `Release${btn}`
    case EventTypeTokens.SceneControllerScene:
      return payload.sceneId ? `Scene ${payload.sceneId}` : 'Scene'
    case EventTypeTokens.Raw:
      return showExtraInfo && payload.raw
        ? `Raw: ${payload.raw}`
        : neutralActivityLabel(payload, includeButton)
    default:
      return showExtraInfo ? event.eventType : neutralActivityLabel(payload, includeButton)
  }
}

interface SceneControllerDeviceControlProps {
  device: TypedSceneControllerDevice
  compact?: boolean
  showExtraInfo?: boolean
}

export function SceneControllerDeviceControl({
  device,
  compact = false,
  showExtraInfo = true,
}: SceneControllerDeviceControlProps) {
  const target = useDeviceCommandTarget()
  const eventDeviceId = target.logicalDeviceId ?? device.id
  const [liveEventByButton, setLiveEventByButton] = useState<EventsByBucket>({})
  const pressesQuery = useQuery({
    queryKey: queryKeys.deviceEvents(eventDeviceId, STORED_EVENT_COUNT, 'exclude'),
    queryFn: ({ signal }) =>
      apiClient.events.list({ deviceId: eventDeviceId, limit: STORED_EVENT_COUNT, rotations: 'exclude' }, signal),
    enabled: !compact,
  })
  const rotationsQuery = useQuery({
    queryKey: queryKeys.deviceEvents(eventDeviceId, STORED_EVENT_COUNT, 'latestPerButton'),
    queryFn: ({ signal }) =>
      apiClient.events.list({ deviceId: eventDeviceId, limit: STORED_EVENT_COUNT, rotations: 'latestPerButton' }, signal),
    enabled: !compact,
  })
  const storedEvents = useMemo(
    () =>
      compact
        ? [...lastPressSeed(device), ...lastRotationSeed(device)]
        : [...(pressesQuery.data ?? []), ...(rotationsQuery.data ?? [])].map(storedRowToEvent),
    [compact, device, pressesQuery.data, rotationsQuery.data],
  )
  const lastEventByButton = useMemo(
    () =>
      newestPerBucket(
        Object.values(liveEventByButton),
        newestPerBucket(storedEvents),
      ),
    [liveEventByButton, storedEvents],
  )
  const noEventLabel = !compact && (pressesQuery.isPending || rotationsQuery.isPending) ? '' : 'No recent events'
  const [, rerender] = useReducer((count: number) => count + 1, 0)
  const timerRef = useRef<ReturnType<typeof setInterval> | null>(null)

  useEffect(() => {
    const eventName = `reeve:deviceEvent:${eventDeviceId}`
    const handler = (e: Event) => {
      const custom = e as CustomEvent<DeviceEventOccurredEvent>
      const bucket = custom.detail.payload.buttonIndex ?? WHOLE_DEVICE_BUCKET
      setLiveEventByButton((prev) => ({ ...prev, [bucket]: custom.detail }))
    }
    window.addEventListener(eventName, handler)
    return () => window.removeEventListener(eventName, handler)
  }, [eventDeviceId])

  useEffect(() => {
    if (Object.keys(lastEventByButton).length === 0) return
    timerRef.current = setInterval(rerender, 10_000)
    return () => {
      if (timerRef.current) clearInterval(timerRef.current)
    }
  }, [lastEventByButton])

  const latestEvent = Object.values(lastEventByButton).reduce<DeviceEventOccurredEvent | null>(
    (latest, e) => (!latest || occurredMs(e) > occurredMs(latest) ? e : latest),
    null,
  )

  const model = buildCapabilityModel(device)

  const batteryLevelEntry = getCapability(model, 'scenecontroller.batteryLevel')
  const batteryLowEntry = getCapability(model, 'scenecontroller.batteryLow')
  const batteryLevel = numberValue(batteryLevelEntry)
  const batteryLow = toggleValue(batteryLowEntry) ?? false
  const showBattery = batteryLevelEntry !== undefined

  const lastUsedDial = numberValue(getCapability(model, 'scenecontroller.lastUsedDial'))
  const lastUsedDialChip = lastUsedDial != null && (
    <Chip label={`Last used dial: ${lastUsedDial}`} size="small" variant="outlined" />
  )

  const buttonsEntry = getCapability(model, 'scenecontroller.channels')
  const buttons = getCanonicalChannels(buttonsEntry, null)

  const showLevelChip = showBattery && batteryLevel != null
  const showLowOnlyChip = batteryLevel == null && batteryLowEntry !== undefined && batteryLow
  const hasBatteryChip = showLevelChip || showLowOnlyChip
  const batteryChips = (
    <>
      {showLevelChip && (
        <Chip
          icon={<BatteryStdIcon />}
          label={`Battery ${formatNumber(batteryLevel as number, 'percent')}`}
          size="small"
          color={batteryLow ? 'error' : 'default'}
          variant="outlined"
          aria-label={`Battery: ${formatNumber(batteryLevel as number, 'percent')}${batteryLow ? ' (low)' : ''}`}
        />
      )}
      {showLowOnlyChip && (
        <Chip
          icon={<BatteryStdIcon />}
          label="Battery low"
          size="small"
          color="error"
          variant="outlined"
          aria-label="Battery low"
        />
      )}
    </>
  )

  if (compact) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
        <Box sx={{ display: 'flex', alignItems: 'center', color: 'text.secondary' }}>
          {getCategoryIcon('SceneController', { fontSize: 'small' })}
        </Box>
        <Typography variant="caption" color="textSecondary">
          {latestEvent ? formatEventType(device, latestEvent, true, showExtraInfo) : noEventLabel}
        </Typography>
        {hasBatteryChip && batteryChips}
        {lastUsedDialChip}
      </Box>
    )
  }

  return (
    <Stack spacing={2}>
      {(hasBatteryChip || lastUsedDial != null) && (
        <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap' }}>
          {batteryChips}
          {lastUsedDialChip}
        </Stack>
      )}

      {buttons.length > 0 ? (
        <Box>
          <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
            {buttonsEntry?.label ?? 'Buttons'}
          </Typography>
          <Stack spacing={1} sx={{ mt: 0.5 }}>
            {buttons.map((button) => {
              const evt = lastEventByButton[button.index]
              return (
                <Box
                  key={button.index}
                  sx={{
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'space-between',
                    p: 1.5,
                    borderRadius: 2,
                    bgcolor: (theme) =>
                      evt ? `rgba(${theme.vars.palette.primary.mainChannel} / 0.08)` : theme.vars.palette.surface.inset,
                    border: '1px solid',
                    borderColor: (theme) =>
                      evt ? `rgba(${theme.vars.palette.primary.mainChannel} / 0.3)` : theme.vars.palette.divider,
                    transition: 'all 0.2s',
                  }}
                >
                  <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5 }}>
                    <Box
                      sx={{
                        width: 44,
                        height: 44,
                        borderRadius: 2,
                        bgcolor: evt ? 'primary.main' : 'divider',
                        display: 'flex',
                        alignItems: 'center',
                        justifyContent: 'center',
                        transition: 'background-color 0.2s',
                      }}
                    >
                      {getCategoryIcon('SceneController', {
                        sx: { fontSize: '1.2rem', color: evt ? 'primary.contrastText' : 'text.disabled' },
                      })}
                    </Box>
                    <Box>
                      <Typography variant="body2" sx={{ fontWeight: 600 }}>
                        {button.label || `Button ${button.index + 1}`}
                      </Typography>
                      <Typography variant="caption" color="textSecondary">
                        {evt ? formatEventType(device, evt, false, showExtraInfo) : noEventLabel}
                      </Typography>
                    </Box>
                  </Box>
                  {evt && (
                    <Typography variant="caption" color="textSecondary">
                      <Timestamp value={evt.occurredAtUtc} />
                    </Typography>
                  )}
                </Box>
              )
            })}
          </Stack>
        </Box>
      ) : (
        <>
          <Box
            sx={{
              p: 3,
              borderRadius: 2,
              bgcolor: (theme) =>
                latestEvent ? toneTint(theme, 'primary', 'panel') : theme.vars.palette.surface.inset,
              border: '1px solid',
              borderColor: (theme) =>
                latestEvent ? toneTint(theme, 'primary', 'panelBorder') : theme.vars.palette.divider,
              textAlign: 'center',
              display: 'flex',
              flexDirection: 'column',
              alignItems: 'center',
              gap: 1,
            }}
          >
            <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', color: latestEvent ? 'primary.main' : 'text.disabled' }}>
              {getCategoryIcon('SceneController', { sx: { fontSize: '3rem' } })}
            </Box>
            <Typography variant="h6" color="textSecondary">
              Scene controller
            </Typography>
            {latestEvent ? (
              <>
                <Chip
                  label={formatEventType(device, latestEvent, true, showExtraInfo)}
                  color="primary"
                  variant="filled"
                  sx={{ fontWeight: 700, mt: 0.5 }}
                />
                <Typography variant="caption" color="textSecondary">
                  <Timestamp value={latestEvent.occurredAtUtc} />
                </Typography>
              </>
            ) : (
              <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
                Waiting for events…
              </Typography>
            )}
          </Box>
          <Box sx={{ textAlign: 'center' }}>
            <Typography variant="caption" color="textSecondary">
              This device emits momentary events — it has no persistent state.
            </Typography>
          </Box>
        </>
      )}
    </Stack>
  )
}
