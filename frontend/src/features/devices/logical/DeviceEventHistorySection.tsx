import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { useEffect } from 'react'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { DeviceEventLogResponse, DeviceEventOccurredEvent } from '../../../contracts/generated/devices'
import { DIAL_ROTATED, declaredChannelLabel, signedSteps, type ChannelLabelSource } from '../dial'
import { Timestamp } from '../../../lib/Timestamp'
import { formatTimestamp } from '../../../lib/formatDate'
import { formatNumber } from '../../../lib/formatNumber'

const RECENT_EVENT_COUNT = 30
const SETTLE_AFTER_ROTATION_MS = 2000

let liveRowCount = 0

interface Props {
  deviceId: string
  device?: ChannelLabelSource
}

function channelName(event: DeviceEventLogResponse, index: number, device: ChannelLabelSource | undefined): string {
  return declaredChannelLabel(device, index) ?? `${event.eventType === DIAL_ROTATED ? 'dial' : 'button'} ${index + 1}`
}

function detailChips(
  event: DeviceEventLogResponse,
  device: ChannelLabelSource | undefined,
): { key: string; label: string; title?: string }[] {
  const chips: { key: string; label: string; title?: string }[] = []
  if (event.objectClass) chips.push({ key: 'objectClass', label: event.objectClass })
  if (event.soundClass) chips.push({ key: 'soundClass', label: event.soundClass })
  if (event.plate) chips.push({ key: 'plate', label: event.plate })
  if (event.zone) chips.push({ key: 'zone', label: `zone: ${event.zone}` })
  if (event.buttonIndex != null) chips.push({ key: 'buttonIndex', label: channelName(event, event.buttonIndex, device) })
  if (event.steps != null) {
    chips.push({ key: 'steps', label: signedSteps(event.steps), title: 'Steps turned, positive is clockwise' })
  }
  if (event.clickCount != null) chips.push({ key: 'clickCount', label: `${event.clickCount}×` })
  if (event.chimeSound) chips.push({ key: 'chimeSound', label: event.chimeSound })

  const score = event.confidence ?? event.plateScore
  if (score != null) {
    chips.push({
      key: 'score',
      label: formatNumber(score * 100, 'percent'),
      title: event.confidence != null ? 'Detector confidence' : 'Plate reader score',
    })
  }
  return chips
}

export function DeviceEventHistorySection({ deviceId, device }: Props) {
  const queryClient = useQueryClient()
  const eventsQuery = useQuery({
    queryKey: queryKeys.deviceEvents(deviceId, RECENT_EVENT_COUNT),
    queryFn: ({ signal }) => apiClient.events.list({ deviceId, limit: RECENT_EVENT_COUNT }, signal),
  })

  useEffect(() => {
    const queryKey = queryKeys.deviceEvents(deviceId, RECENT_EVENT_COUNT)
    let settle: ReturnType<typeof setTimeout> | undefined
    const reload = () => void queryClient.invalidateQueries({ queryKey, exact: true })
    const handler = (raised: Event) => {
      const { detail } = raised as CustomEvent<DeviceEventOccurredEvent>
      if (detail.eventType !== DIAL_ROTATED) {
        reload()
        return
      }
      liveRowCount += 1
      const row: DeviceEventLogResponse = {
        ...detail.payload,
        id: `live-${liveRowCount}`,
        deviceId: detail.deviceId,
        eventType: detail.eventType,
        occurredAtUtc: detail.occurredAtUtc,
      }
      queryClient.setQueryData<DeviceEventLogResponse[]>(queryKey, (current) =>
        current && [row, ...current].slice(0, RECENT_EVENT_COUNT),
      )
      clearTimeout(settle)
      settle = setTimeout(reload, SETTLE_AFTER_ROTATION_MS)
    }
    const eventName = `reeve:deviceEvent:${deviceId}`
    window.addEventListener(eventName, handler)
    return () => {
      window.removeEventListener(eventName, handler)
      clearTimeout(settle)
    }
  }, [deviceId, queryClient])

  const events = eventsQuery.data ?? []
  if (!eventsQuery.error && events.length === 0) return null

  return (
    <Paper elevation={1} sx={{ p: 3 }}>
      <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', mb: 2 }}>
        <Typography variant="h6">Recent events ({events.length})</Typography>
      </Box>

      {eventsQuery.error ? (
        <Alert severity="error" sx={{ mb: 2 }}>{eventsQuery.error.message}</Alert>
      ) : null}

      {events.length > 0 ? (
        <Stack divider={<Box sx={{ borderBottom: 1, borderColor: 'divider' }} />}>
          {events.map((event) => (
            <Box
              key={event.id}
              sx={{ py: 1, display: 'flex', gap: 2, alignItems: 'baseline', flexWrap: 'wrap' }}
            >
              <Typography variant="body2" sx={{ fontFamily: 'monospace', minWidth: 200 }}>
                {event.eventType}
              </Typography>
              <Stack direction="row" spacing={0.5} sx={{ flexWrap: 'wrap', gap: 0.5, flexGrow: 1 }}>
                {detailChips(event, device).map((chip) => (
                  <Tooltip key={chip.key} title={chip.title ?? ''} disableHoverListener={!chip.title}>
                    <Chip size="small" variant="outlined" label={chip.label} />
                  </Tooltip>
                ))}
              </Stack>
              <Tooltip title={formatTimestamp(event.occurredAtUtc, { variant: 'precise', fallback: 'Not reported' })}>
                <Typography variant="caption" color="textSecondary" sx={{ whiteSpace: 'nowrap' }}>
                  <Timestamp value={event.occurredAtUtc} fallback="never" />
                </Typography>
              </Tooltip>
            </Box>
          ))}
        </Stack>
      ) : null}
    </Paper>
  )
}
