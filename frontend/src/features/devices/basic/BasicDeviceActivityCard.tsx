import HistoryToggleOffOutlinedIcon from '@mui/icons-material/HistoryToggleOffOutlined'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { useQuery } from '@tanstack/react-query'
import { useMemo } from 'react'

import type { DeviceStateEventResponse } from '../../../contracts/generated/devices'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { CapabilityKind, type CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import type { AreaLabels } from '../../../lib/fallbackNames'
import { queryKeys } from '../../../lib/queryKeys'
import {
  expandChannelCapabilities,
  formatCanonicalNumber,
  formatCanonicalToken,
} from '../controls/capabilityRendering'
import { areaTextFor, isAreaKey, offeredAreasOf } from '../areaNames'
import { useDeviceAreaLabels } from '../useDeviceAreaLabels'
import { OFF_LABEL, ON_LABEL } from './deviceStateWords'
import { Timestamp } from '../../../lib/Timestamp'

const CARD_TITLE = 'Recent activity'
const ERROR_COPY = 'Recent changes could not be loaded.'

const MAX_ROWS = 10
const TURNED_ON = 'Turned on'
const TURNED_OFF = 'Turned off'
const TRUNCATED_COPY = `Showing the ${MAX_ROWS} most recent changes.`

const unnamedCopy = (count: number) =>
  count === 1
    ? '1 more change was reported that this device does not name.'
    : `${count} more changes were reported that this device does not name.`

export interface BasicDeviceActivityCardProps {
  device: TypedDeviceSummary
}

export function BasicDeviceActivityCard({ device }: BasicDeviceActivityCardProps) {
  const historyQuery = useQuery({
    queryKey: queryKeys.deviceHistory(device.id),
    queryFn: ({ signal }) => apiClient.devices.getHistory(device.id, undefined, undefined, signal),
  })

  const declaredCapabilities = useMemo(() => {
    const capabilities = expandChannelCapabilities(
      device.availabilityDescriptor?.capabilities ?? [],
    )
    return new Map(capabilities.map((capability) => [capability.key, capability]))
  }, [device.availabilityDescriptor])

  const offeredAreas = offeredAreasOf(device.availabilityDescriptor?.capabilities)
  const areaLabels = useDeviceAreaLabels(hasDeclaredTokens(offeredAreas) ? device.id : null)
  const areas = useMemo(() => ({ pool: offeredAreas ?? [], labels: areaLabels }), [offeredAreas, areaLabels])

  const soleSwitch = useMemo(
    () => [...declaredCapabilities.values()].filter(isPowerToggle).length === 1,
    [declaredCapabilities],
  )

  const { events, unnamedCount } = useMemo(() => {
    const all = historyQuery.data?.stateEvents ?? []
    const named: { event: DeviceStateEventResponse; capability: CapabilityAvailability }[] = []
    let unnamed = 0
    for (const stateEvent of all) {
      const capability = declaredCapabilities.get(stateEvent.stateProperty)
      if (capability === undefined) unnamed += 1
      else named.push({ event: stateEvent, capability })
    }
    named.sort((left, right) => occurredAtMs(right.event) - occurredAtMs(left.event))
    return { events: named, unnamedCount: unnamed }
  }, [historyQuery.data, declaredCapabilities])

  const visible = events.slice(0, MAX_ROWS)
  const truncated = events.length > MAX_ROWS

  if (!historyQuery.isError && visible.length === 0) return null

  return (
    <Card variant="outlined" data-testid="basic-activity-card">
      <CardContent>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 1 }}>
          <HistoryToggleOffOutlinedIcon
            fontSize="small"
            color="action"
            data-testid="basic-activity-icon"
          />
          <Typography variant="subtitle2" component="h3" sx={{ fontWeight: 600 }}>
            {CARD_TITLE}
          </Typography>
        </Box>

        {historyQuery.isError && (
          <Typography variant="body2" color="textSecondary">
            {ERROR_COPY}
          </Typography>
        )}

        {visible.length > 0 && (
          <Stack divider={<Divider />} data-testid="basic-activity-list">
            {visible.map(({ event, capability }) => (
              <Box
                key={event.id}
                data-testid="basic-activity-row"
                sx={{ display: 'flex', alignItems: 'baseline', gap: 1, py: 0.75 }}
              >
                <Typography variant="body2" sx={{ flex: 1, minWidth: 0 }}>
                  {describeEvent(event, capability, soleSwitch, areas)}
                </Typography>
                <Typography variant="caption" color="textSecondary" sx={{ whiteSpace: 'nowrap' }}>
                  <Timestamp value={event.occurredAtUtc} fallback="never" bare />
                </Typography>
              </Box>
            ))}
          </Stack>
        )}

        {truncated && (
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
            {TRUNCATED_COPY}
          </Typography>
        )}

        {unnamedCount > 0 && (
          <Typography
            variant="caption"
            color="textSecondary"
            sx={{ display: 'block', mt: 1 }}
            data-testid="basic-activity-unnamed"
          >
            {unnamedCopy(unnamedCount)}
          </Typography>
        )}
      </CardContent>
    </Card>
  )
}

function occurredAtMs(event: DeviceStateEventResponse): number {
  if (event.occurredAtUtc === null) return Number.NEGATIVE_INFINITY
  const parsed = Date.parse(event.occurredAtUtc)
  return Number.isNaN(parsed) ? Number.NEGATIVE_INFINITY : parsed
}

function describeEvent(
  event: DeviceStateEventResponse,
  capability: CapabilityAvailability,
  soleSwitch: boolean,
  areas: AreaNames,
): string {
  const value = formatEventValue(event.newValue, capability, areas)
  if (value === null) return capability.label
  if (isPowerToggle(capability) && (value === ON_LABEL || value === OFF_LABEL)) {
    const turned = value === ON_LABEL ? TURNED_ON : TURNED_OFF
    return soleSwitch ? turned : `${capability.label} · ${turned}`
  }
  return `${capability.label} · ${value}`
}

function isPowerToggle(capability: CapabilityAvailability): boolean {
  return capability.kind === CapabilityKind.Toggle && capability.key.endsWith('.isOn')
}

const TRUTHY_TOKENS = new Set(['true', 'on'])
const FALSY_TOKENS = new Set(['false', 'off'])

const TRUTHY_DIGITS = new Set(['1'])
const FALSY_DIGITS = new Set(['0'])

const RESERVED_VOCABULARY = ['offline', 'online', 'stale', 'fresh', 'unknown', 'orphaned'] as const

function isReserved(formatted: string): boolean {
  const lowered = formatted.toLowerCase()
  return RESERVED_VOCABULARY.some((word) => lowered.includes(word))
}

const NUMERIC_VALUE = /^-?\d+(\.\d+)?$/

const CANONICAL_TOKEN = /^[A-Za-z][A-Za-z0-9]*(?:[_-][A-Za-z0-9]+)*$/
const MAX_TOKEN_LENGTH = 24

function formatEventValue(
  newValue: string | null,
  capability: CapabilityAvailability,
  areas: AreaNames,
): string | null {
  const areaName = areaEventValue(newValue, capability, areas)
  if (areaName !== undefined) return areaName
  const formatted = resolveEventValue(newValue, capability)

  return formatted !== null && isReserved(formatted) ? null : formatted
}

interface AreaNames {
  pool: readonly string[]
  labels: AreaLabels
}

function areaEventValue(newValue: string | null, capability: CapabilityAvailability, areas: AreaNames): string | null | undefined {
  if (!isAreaKey(capability.key) || newValue === null) return undefined
  const token = newValue.trim()
  if (token === '' || isReserved(token)) return undefined
  return areaTextFor(capability.key, token, areas.pool, areas.labels)
}

function resolveToggleEventValue(trimmed: string): string | undefined {
  const lowered = trimmed.toLowerCase()
  if (TRUTHY_TOKENS.has(lowered) || TRUTHY_DIGITS.has(trimmed)) return ON_LABEL
  if (FALSY_TOKENS.has(lowered) || FALSY_DIGITS.has(trimmed)) return OFF_LABEL
  return undefined
}

function resolveNumberEventValue(trimmed: string, capability: Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Number }>): string | null {
  const parsed = Number(trimmed)
  if (!Number.isFinite(parsed)) return null
  return formatCanonicalNumber(parsed, capability.unit) || null
}

function resolveEnumEventValue(trimmed: string, capability: Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Enum }>): string | null | undefined {
  if (!hasDeclaredTokens(capability.allowedTokens)) return undefined
  return capability.allowedTokens.includes(trimmed) ? formatCanonicalToken(trimmed) || null : null
}

function resolveOpenEnumEventValue(trimmed: string, capability: Extract<CapabilityAvailability, { kind: typeof CapabilityKind.OpenEnum }>): string | null | undefined {
  if (!hasDeclaredTokens(capability.allowedTokens)) return undefined
  return capability.allowedTokens.includes(trimmed) ? trimmed : null
}

function resolveKindEventValue(trimmed: string, capability: CapabilityAvailability): string | null | undefined {
  switch (capability.kind) {
    case CapabilityKind.Toggle:
      return resolveToggleEventValue(trimmed)
    case CapabilityKind.Number:
      return resolveNumberEventValue(trimmed, capability)
    case CapabilityKind.Enum:
      return resolveEnumEventValue(trimmed, capability)
    case CapabilityKind.OpenEnum:
      return resolveOpenEnumEventValue(trimmed, capability)
    default:
      return undefined
  }
}

function resolveEventValue(
  newValue: string | null,
  capability: CapabilityAvailability,
): string | null {
  if (newValue === null) return null
  const trimmed = newValue.trim()
  if (trimmed === '') return null

  if (isReserved(trimmed)) return null

  const byKind = resolveKindEventValue(trimmed, capability)
  if (byKind !== undefined) return byKind

  return formatByShape(trimmed)
}

function hasDeclaredTokens(
  allowedTokens: readonly string[] | null | undefined,
): allowedTokens is readonly string[] {
  return Array.isArray(allowedTokens) && allowedTokens.length > 0
}

function formatByShape(trimmed: string): string | null {
  const lowered = trimmed.toLowerCase()
  if (TRUTHY_TOKENS.has(lowered)) return ON_LABEL
  if (FALSY_TOKENS.has(lowered)) return OFF_LABEL
  if (NUMERIC_VALUE.test(trimmed)) return trimmed
  if (trimmed.length > MAX_TOKEN_LENGTH || !CANONICAL_TOKEN.test(trimmed)) return null

  return formatCanonicalToken(lowered) || null
}
