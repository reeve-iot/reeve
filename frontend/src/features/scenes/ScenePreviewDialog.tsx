import {
  Dialog,
  DialogTitle,
  DialogContent,
  DialogActions,
  Button,
  Typography,
  Table,
  TableBody,
  TableCell,
  TableContainer,
  TableHead,
  TableRow,
  Paper,
  CircularProgress,
  Alert,
  Stack,
  Chip,
} from '@mui/material'
import { useQueries, type UseQueryResult } from '@tanstack/react-query'
import { devicesById } from './devicesById'
import { useMemo } from 'react'
import type { SceneResponse } from '../../contracts/generated/automations'
import {
  CapabilityKind,
  deviceCommandValueSchema,
  type CanonicalCapabilityStateValue,
  type DeviceCommandValue,
} from '../../contracts/capabilityAvailability'
import { type CanonicalColorValue } from '../../contracts/generated/devices'
import { isRemovedTarget } from '../../lib/missingReferences'
import { deviceQueryOptions } from '../devices/joinedDeviceRead'
import type { Device } from '../devices/deviceStore'
import { areaTextFor, isAreaKey, offeredAreasOf } from '../devices/areaNames'
import { useDevicesAreaLabels } from '../devices/useDeviceAreaLabels'

interface ScenePreviewDialogProps {
  open: boolean
  scene: SceneResponse
  onClose: () => void
}

type PreviewValue = boolean | number | string | undefined

function colorToHex(color: CanonicalColorValue): string {
  const toHex = (n: number) => Math.max(0, Math.min(255, Math.round(n))).toString(16).padStart(2, '0')
  return `#${toHex(color.red)}${toHex(color.green)}${toHex(color.blue)}`
}

type TokenNamer = (token: string) => string
const asIs: TokenNamer = (token) => token

function unwrapCanonicalState(state: CanonicalCapabilityStateValue | null | undefined, nameOf: TokenNamer = asIs): PreviewValue {
  if (state == null) return undefined
  switch (state.kind) {
    case CapabilityKind.Toggle:
      return state.toggle ?? undefined
    case CapabilityKind.Number:
      return state.number ?? undefined
    case CapabilityKind.Enum:
    case CapabilityKind.OpenEnum:
    case CapabilityKind.Text:
      return state.text === undefined || state.text === null ? undefined : nameOf(state.text)
    case CapabilityKind.Color:
      return state.color ? colorToHex(state.color) : undefined
    case CapabilityKind.TokenSet:
      return state.tokens ? formatTokenSet(state.tokens, nameOf) : undefined
    default:
      return undefined
  }
}

function formatTokenSet(tokens: readonly string[], nameOf: TokenNamer = asIs): string {
  return tokens.length === 0 ? 'All' : tokens.map(nameOf).join(', ')
}

function tokenSetKey(tokens: readonly string[]): string {
  return `tokenset:${JSON.stringify([...tokens].sort())}`
}

function canonicalCompareKey(state: CanonicalCapabilityStateValue | null | undefined): PreviewValue {
  if (state?.kind === CapabilityKind.TokenSet) {
    return state.tokens ? tokenSetKey(state.tokens) : undefined
  }

  return unwrapCanonicalState(state)
}

function targetCompareKey(json: string): PreviewValue {
  if (!json) return undefined
  let raw: unknown
  try {
    raw = JSON.parse(json)
  } catch {
    return json
  }
  const envelope = deviceCommandValueSchema.safeParse(raw)
  if (envelope.success && envelope.data.kind === CapabilityKind.TokenSet) {
    return envelope.data.tokensValue ? tokenSetKey(envelope.data.tokensValue) : undefined
  }

  return envelope.success ? unwrapCommandValue(envelope.data) : toPreviewValue(raw)
}

function unwrapCommandValue(value: DeviceCommandValue, nameOf: TokenNamer = asIs): PreviewValue {
  switch (value.kind) {
    case CapabilityKind.Toggle:
      return value.boolValue
    case CapabilityKind.Number:
      return value.numberValue
    case CapabilityKind.Enum:
      return value.tokenValue
    case CapabilityKind.OpenEnum:
    case CapabilityKind.Text:
      return value.textValue === undefined ? undefined : nameOf(value.textValue)
    case CapabilityKind.Color:
      return value.colorValue ? colorToHex(value.colorValue) : undefined
    case CapabilityKind.TokenSet:
      return value.tokensValue ? formatTokenSet(value.tokensValue, nameOf) : undefined
    default:
      return undefined
  }
}

function parseTargetValue(json: string, nameOf: TokenNamer = asIs): PreviewValue {
  if (!json) return undefined
  let raw: unknown
  try {
    raw = JSON.parse(json)
  } catch {
    return json
  }
  const envelope = deviceCommandValueSchema.safeParse(raw)
  return envelope.success ? unwrapCommandValue(envelope.data, nameOf) : toPreviewValue(raw)
}

function toPreviewValue(raw: unknown): PreviewValue {
  if (raw == null) return undefined
  if (typeof raw === 'boolean' || typeof raw === 'number' || typeof raw === 'string') return raw
  return JSON.stringify(raw)
}

function previewedDevices(results: readonly UseQueryResult<Device>[]) {
  return {
    byId: devicesById(results),
    isLoading: results.some((result) => result.isFetching && !result.data?.details),
    failed: results.some((result) => result.error !== null && !isRemovedTarget(result.error)),
  }
}

export function ScenePreviewDialog({ open, scene, onClose }: ScenePreviewDialogProps) {
  const deviceIds = useMemo(
    () => Array.from(new Set(scene.actions.filter(a => !a.deviceMissing).map(a => a.deviceId))),
    [scene.actions]
  )

  const areaDeviceIds = useMemo(
    () => Array.from(new Set(scene.actions.filter(a => !a.deviceMissing && isAreaKey(a.capabilityKey)).map(a => a.deviceId))),
    [scene.actions]
  )
  const areaLabels = useDevicesAreaLabels(open ? areaDeviceIds : [])

  const devices = useQueries({
    queries: deviceIds.map((id) => ({ ...deviceQueryOptions(id), enabled: open })),
    combine: previewedDevices,
  })

  const actionPreviews = useMemo(() => {
    if (devices.isLoading) return []

    return scene.actions.map(action => {
      const device = devices.byId[action.deviceId]

      const pool = offeredAreasOf(device?.availabilityDescriptor?.capabilities)
      const nameOf: TokenNamer = (token) => areaTextFor(action.capabilityKey, token, pool, areaLabels[action.deviceId])
      const canonical = device?.canonicalState?.[action.capabilityKey]
      const stateValue: PreviewValue = canonical !== undefined
        ? unwrapCanonicalState(canonical, nameOf)
        : toPreviewValue(device?.details?.state?.[action.capabilityKey])

      const parsedTarget = parseTargetValue(action.targetValueJson, nameOf)

      const stateKey = canonical !== undefined ? canonicalCompareKey(canonical) : stateValue
      const targetKey = targetCompareKey(action.targetValueJson)

      const isNoOp = stateKey !== undefined && targetKey !== undefined && stateKey === targetKey

      return {
        actionId: action.id,
        deviceName: action.deviceMissing ? 'Removed device' : action.deviceFriendlyName,
        capabilityKey: action.capabilityKey,
        currentValue: stateValue,
        targetValue: parsedTarget,
        isNoOp,
        skipped: action.deviceMissing,
      }
    })
  }, [scene.actions, devices, areaLabels])

  const formatValue = (value: unknown): string => {
    if (value === null || value === undefined) return 'Not set'
    if (typeof value === 'boolean') return value ? 'On' : 'Off'
    if (typeof value === 'object') return JSON.stringify(value)
    if (typeof value === 'number' || typeof value === 'string' || typeof value === 'bigint') return String(value)
    return 'Not set'
  }

  if (devices.isLoading) {
    return (
      <Dialog open={open} onClose={onClose} maxWidth="md" fullWidth>
        <DialogTitle>Scene preview - {scene.name}</DialogTitle>
        <DialogContent sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', minHeight: 300 }}>
          <CircularProgress />
        </DialogContent>
      </Dialog>
    )
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="md" fullWidth>
      <DialogTitle>Scene preview - {scene.name}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ pt: 2 }}>
          {devices.failed && (
            <Alert severity="error">Failed to load device details</Alert>
          )}

          <TableContainer component={Paper}>
            <Table size="small">
              <TableHead>
                <TableRow sx={{ backgroundColor: 'surface.inset' }}>
                  <TableCell>Device</TableCell>
                  <TableCell>Capability</TableCell>
                  <TableCell>Current</TableCell>
                  <TableCell>Target</TableCell>
                  <TableCell width="80">Status</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {actionPreviews.map(preview => {
                  const muted = preview.isNoOp || preview.skipped
                  return (
                  <TableRow
                    key={preview.actionId}
                    sx={{
                      backgroundColor: muted ? 'surface.inset' : 'inherit',
                      opacity: muted ? 0.6 : 1,
                    }}
                  >
                    <TableCell>
                      <Typography variant="body2" sx={{ color: preview.isNoOp ? 'text.secondary' : 'inherit' }}>
                        {preview.deviceName || 'Unknown device'}
                      </Typography>
                    </TableCell>
                    <TableCell>
                      <Typography variant="body2" sx={{ color: preview.isNoOp ? 'text.secondary' : 'inherit' }}>
                        {preview.capabilityKey}
                      </Typography>
                    </TableCell>
                    <TableCell>
                      <Typography
                        variant="body2"
                        sx={{
                          color: preview.isNoOp ? 'text.secondary' : 'inherit',
                          fontStyle: preview.isNoOp ? 'italic' : 'normal',
                        }}
                      >
                        {preview.skipped ? '—' : formatValue(preview.currentValue)}
                      </Typography>
                    </TableCell>
                    <TableCell>
                      <Typography
                        variant="body2"
                        sx={{
                          fontWeight: muted ? 'normal' : 500,
                          backgroundColor: muted ? 'transparent' : 'success.50',
                          padding: muted ? 0 : '4px 8px',
                          borderRadius: 1,
                          color: muted ? 'text.secondary' : 'inherit',
                        }}
                      >
                        {formatValue(preview.targetValue)}
                      </Typography>
                    </TableCell>
                    <TableCell>
                      {preview.skipped
                        ? <Chip label="Skipped: device removed" size="small" variant="outlined" color="warning" />
                        : preview.isNoOp
                          ? <Chip label="no-op" size="small" variant="outlined" color="default" />
                          : <Chip label="change" size="small" variant="filled" color="success" />
                      }
                    </TableCell>
                  </TableRow>
                  )
                })}
              </TableBody>
            </Table>
          </TableContainer>

          {actionPreviews.some(a => a.isNoOp) && (
            <Alert severity="info" sx={{ mt: 1 }}>
              Faded rows (no-op) won't change device state when applied.
            </Alert>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} variant="outlined">
          Close
        </Button>
      </DialogActions>
    </Dialog>
  )
}
