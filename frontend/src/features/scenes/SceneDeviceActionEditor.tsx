import {
  Box,
  Button,
  FormControl,
  InputLabel,
  Select,
  MenuItem,
  TextField,
  IconButton,
  Tooltip,
  Typography,
  Autocomplete,
  InputAdornment,
  Chip,
  Stack,
} from '@mui/material'
import DeleteIcon from '@mui/icons-material/Delete'
import Slider from '@mui/material/Slider'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { useEffect, useId, useMemo } from 'react'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalColorSpace,
  type DeviceCommandValue,
  deviceCommandValueSchema,
  canonicalToggle,
  canonicalEnum,
  canonicalNumber,
  canonicalText,
  canonicalColor,
  canonicalOpenEnum,
  canonicalTokenSet,
} from '../../contracts/capabilityAvailability'
import { CanonicalColorModel } from '../../contracts/generated/devices'
import {
  expandChannelCapabilities,
  formatCanonicalToken,
  formatCanonicalUnit,
  LightCapabilityKeys,
} from '../devices/controls/capabilityRendering'
import { hexToRgb, rgbToHex, hsToRgb, rgbToHs } from '../devices/controls/colorSpaces'
import { sendableTokens, staleTokens, tokenChips } from '../devices/controls/tokenSetPolicy'
import { catalogueCapabilityLabel } from '../devices/capabilityRole'
import { useDeviceAreaLabels } from '../devices/useDeviceAreaLabels'
import { areaTextFor, VACUUM_SELECTED_AREAS_KEY } from '../devices/areaNames'
import { formatEnumLabel } from '../../lib/enumLabel'
import { formatNumber } from '../../lib/formatNumber'
import { DecimalField } from '../../components/DecimalField'

const HUE_SATURATION_TOKEN = 'hs'

interface SceneAction {
  deviceId: string
  capabilityKey: string
  targetValueJson: string
}

interface SceneDeviceActionEditorProps {
  action: SceneAction
  devices: TypedDeviceSummary[]
  deviceDetailsById: Record<string, TypedDeviceDetail>
  deviceRemoved?: boolean
  onChange: (updates: Partial<SceneAction>) => void
  onRemove: () => void
}

function toTargetValueJson(value: DeviceCommandValue): string {
  return JSON.stringify(value)
}

function parseTargetValue(json: string): DeviceCommandValue | null {
  if (!json) return null
  try {
    const parsed = deviceCommandValueSchema.safeParse(JSON.parse(json))
    return parsed.success ? parsed.data : null
  } catch {
    return null
  }
}

function storedColorOf(json: string) {
  const parsed = parseTargetValue(json)
  return parsed?.kind === CapabilityKind.Color ? parsed.colorValue : undefined
}

function tokenSlug(token: string): string {
  return token
    .normalize('NFD')
    .replace(/[̀-ͯ]/g, '')
    .replaceAll('ł', 'l')
    .replaceAll('Ł', 'L')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-|-$/g, '')
}

interface ValueInputContext {
  key: string
  parsed: DeviceCommandValue | null
  action: SceneAction
  valueLabelId: string
  onChange: (updates: Partial<SceneAction>) => void
  commitCanonical: (value: DeviceCommandValue) => void
  storedColor: ReturnType<typeof storedColorOf>
  showHueSaturation: boolean
  storedHs: { hue: number; saturation: number }
  commitHueSaturation: (key: string, hue: number, saturation: number) => void
  areaLabels: ReturnType<typeof useDeviceAreaLabels>
}

function renderEnumValueInput(ctx: ValueInputContext, selectedCanonicalCap: Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Enum }>) {
  const { key, parsed, valueLabelId, commitCanonical } = ctx
  const tokens = selectedCanonicalCap.allowedTokens ?? []
  const current = parsed?.kind === CapabilityKind.Enum ? (parsed.tokenValue ?? '') : ''
  return (
    <FormControl fullWidth size="small">
      <InputLabel id={valueLabelId}>Value</InputLabel>
      <Select
        labelId={valueLabelId}
        label="Value"
        value={current}
        onChange={(e) => commitCanonical(canonicalEnum(key, e.target.value as string))}
      >
        {tokens.map(token => (
          <MenuItem key={token} value={token}>{formatCanonicalToken(token)}</MenuItem>
        ))}
      </Select>
    </FormControl>
  )
}

function renderNumberValueInput(ctx: ValueInputContext, selectedCanonicalCap: Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Number }>) {
  const { key, parsed, onChange, commitCanonical } = ctx
  const unit = formatCanonicalUnit(selectedCanonicalCap.unit)
  const current = parsed?.kind === CapabilityKind.Number ? (parsed.numberValue ?? null) : null
  return (
    <DecimalField
      fullWidth
      size="small"
      label="Value"
      value={current}
      min={selectedCanonicalCap.min}
      max={selectedCanonicalCap.max}
      step={selectedCanonicalCap.step}
      slotProps={{
        input: unit
          ? { endAdornment: <InputAdornment position="end">{unit}</InputAdornment> }
          : undefined,
      }}
      onChange={(num) => {
        if (num === null) {
          onChange({ targetValueJson: '' })
          return
        }
        if (Number.isNaN(num)) return
        commitCanonical(canonicalNumber(key, num))
      }}
    />
  )
}

function renderToggleValueInput(ctx: ValueInputContext) {
  const { key, parsed, valueLabelId, commitCanonical } = ctx
  const current = parsed?.kind === CapabilityKind.Toggle && parsed.boolValue != null
    ? String(parsed.boolValue)
    : ''
  return (
    <FormControl fullWidth size="small">
      <InputLabel id={valueLabelId}>Value</InputLabel>
      <Select
        labelId={valueLabelId}
        label="Value"
        value={current}
        onChange={(e) => commitCanonical(canonicalToggle(key, e.target.value === 'true'))}
      >
        <MenuItem value="true">On</MenuItem>
        <MenuItem value="false">Off</MenuItem>
      </Select>
    </FormControl>
  )
}

function renderColorValueInput(ctx: ValueInputContext) {
  const { key, commitCanonical, storedColor, showHueSaturation, storedHs, commitHueSaturation } = ctx
  const hex = storedColor ? rgbToHex(storedColor) : '#ffffff'
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1 }}>
      <TextField
        fullWidth
        size="small"
        type="color"
        label="Value"
        value={hex}
        slotProps={{ inputLabel: { shrink: true } }}
        onChange={(e) => {
          const next = hexToRgb(e.target.value)
          if (next) commitCanonical(canonicalColor(key, next))
        }}
      />

      {showHueSaturation && (
        <Box>
          <Typography variant="caption" color="textSecondary">Hue {formatNumber(storedHs.hue, 'degree')}</Typography>
          <Slider
            value={storedHs.hue}
            min={0}
            max={360}
            step={1}
            valueLabelDisplay="auto"
            valueLabelFormat={(v) => formatNumber(v, 'degree')}
            data-testid="scene-color-hue-slider"
            onChange={(_, v) => commitHueSaturation(key, v as number, storedHs.saturation)}
          />
          <Typography variant="caption" color="textSecondary">Saturation {formatNumber(storedHs.saturation, 'percent')}</Typography>
          <Slider
            value={storedHs.saturation}
            min={0}
            max={100}
            step={1}
            valueLabelDisplay="auto"
            valueLabelFormat={(v) => formatNumber(v, 'percent')}
            data-testid="scene-color-saturation-slider"
            onChange={(_, v) => commitHueSaturation(key, storedHs.hue, v as number)}
          />
        </Box>
      )}
    </Box>
  )
}

function renderTextValueInput(ctx: ValueInputContext) {
  const { key, parsed, onChange, commitCanonical } = ctx
  const current = parsed?.kind === CapabilityKind.Text ? (parsed.textValue ?? '') : ''
  return (
    <TextField
      fullWidth
      size="small"
      label="Value"
      value={current}
      onChange={(e) => {
        const raw = e.target.value
        if (raw === '') {
          onChange({ targetValueJson: '' })
          return
        }
        commitCanonical(canonicalText(key, raw))
      }}
    />
  )
}

function renderOpenEnumValueInput(ctx: ValueInputContext) {
  const { key, parsed, onChange, commitCanonical } = ctx
  const current = parsed?.kind === CapabilityKind.OpenEnum ? (parsed.textValue ?? '') : ''
  return (
    <TextField
      fullWidth
      size="small"
      label="Value"
      value={current}
      onChange={(e) => {
        const raw = e.target.value
        if (raw === '') {
          onChange({ targetValueJson: '' })
          return
        }
        commitCanonical(canonicalOpenEnum(key, raw))
      }}
    />
  )
}

function renderTokenSetValueInput(ctx: ValueInputContext, selectedCanonicalCap: Extract<CapabilityAvailability, { kind: typeof CapabilityKind.TokenSet }>) {
  const { key, parsed, action, commitCanonical, areaLabels } = ctx
  const isChosenSet = parsed?.kind === CapabilityKind.TokenSet && parsed.tokensValue !== undefined
  const chosen = isChosenSet ? (parsed.tokensValue ?? []) : []
  const advertised = selectedCanonicalCap.kind === CapabilityKind.TokenSet
    ? (selectedCanonicalCap.allowedTokens ?? null)
    : null
  const stale = staleTokens(chosen, advertised)
  const options = tokenChips(chosen, advertised)
  const nameOf = (token: string) => areaTextFor(action.capabilityKey, token, options, areaLabels)
  const commitTokens = (next: string[]) => {
    const sendable = sendableTokens(next, advertised)
    if (sendable !== null) commitCanonical(canonicalTokenSet(key, sendable))
  }
  return (
    <Stack spacing={1}>
      <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
        <Typography variant="body2" color="textSecondary" data-testid="scene-tokenset-summary">
          {!isChosenSet
            ? 'Not chosen yet'
            : chosen.length === 0
              ? 'All'
              : `${chosen.length} selected`}
        </Typography>
        <Button
          size="small"
          onClick={() => commitCanonical(canonicalTokenSet(key, []))}
          data-testid="scene-tokenset-all"
        >
          All
        </Button>
      </Stack>
    <Stack direction="row" sx={{ flexWrap: 'wrap', gap: 1 }}>
      {options.map((token) => {
        const isChosen = chosen.includes(token)
        return (
          <Chip
            key={token}
            component="button"
            type="button"
            clickable
            label={nameOf(token)}
            color={isChosen ? 'primary' : 'default'}
            variant={isChosen ? 'filled' : 'outlined'}
            aria-pressed={isChosen}
            data-testid={`scene-token-${tokenSlug(token)}`}
            onClick={() =>
              commitTokens(
                isChosen ? chosen.filter((t) => t !== token) : options.filter((t) => t === token || chosen.includes(t)),
              )
            }
          />
        )
      })}
    </Stack>
    {stale.length > 0 && (
      <Typography variant="caption" color="warningText" data-testid="scene-tokenset-stale">
        {`The device no longer offers ${stale.map(nameOf).join(', ')} — it will be dropped when this selection changes.`}
      </Typography>
    )}
    </Stack>
  )
}

export function SceneDeviceActionEditor({ action, devices, deviceDetailsById, deviceRemoved = false, onChange, onRemove }: SceneDeviceActionEditorProps) {
  const idBase = useId()
  const capabilityLabelId = `${idBase}-capability`
  const valueLabelId = `${idBase}-value`

  const selectedDevice = useMemo(() =>
    devices.find(d => d.id === action.deviceId),
    [devices, action.deviceId]
  )

  const selectedDeviceDetail = action.deviceId ? deviceDetailsById[action.deviceId] : undefined

  const descriptorCapabilities = useMemo<CapabilityAvailability[] | null>(() => {
    const caps = selectedDeviceDetail?.availabilityDescriptor?.capabilities
      ?? selectedDevice?.availabilityDescriptor?.capabilities
    return caps ?? null
  }, [selectedDeviceDetail, selectedDevice])

  const controllableCanonicalCaps = useMemo<CapabilityAvailability[]>(() => {
    const caps = descriptorCapabilities ?? []
    return expandChannelCapabilities(caps).filter(c => c.controllable)
  }, [descriptorCapabilities])

  const selectedCanonicalCap = useMemo(
    () => controllableCanonicalCaps.find(c => c.key === action.capabilityKey),
    [controllableCanonicalCaps, action.capabilityKey]
  )

  const isVacuumAreas = action.capabilityKey === VACUUM_SELECTED_AREAS_KEY
  const areaLabels = useDeviceAreaLabels(isVacuumAreas && action.deviceId ? action.deviceId : null)

  const handleDeviceChange = (deviceId: string) => {
    onChange({ deviceId, capabilityKey: '', targetValueJson: '' })
  }

  useEffect(() => {
    if (!action.deviceId || action.capabilityKey) return
    if (controllableCanonicalCaps.length === 0) return
    onChange({ capabilityKey: controllableCanonicalCaps[0].key })
  }, [action.capabilityKey, action.deviceId, controllableCanonicalCaps, onChange])

  const commitCanonical = (value: DeviceCommandValue) => {
    onChange({ targetValueJson: toTargetValueJson(value) })
  }

  const storedColor = useMemo(() => storedColorOf(action.targetValueJson), [action.targetValueJson])

  const showHueSaturation = useMemo(() => {
    const colorModeCap = descriptorCapabilities?.find(c => c.key === LightCapabilityKeys.colorMode)
    const advertised =
      colorModeCap?.kind === CapabilityKind.OpenEnum || colorModeCap?.kind === CapabilityKind.Enum
        ? colorModeCap.allowedTokens ?? null
        : null
    return advertised?.includes(HUE_SATURATION_TOKEN) ?? false
  }, [descriptorCapabilities])

  const storedRgb = storedColor
    ? { red: storedColor.red, green: storedColor.green, blue: storedColor.blue }
    : { red: 255, green: 255, blue: 255 }
  const storedHs = storedColor?.hue != null && storedColor?.saturation != null
    ? { hue: storedColor.hue, saturation: storedColor.saturation }
    : storedColor ? rgbToHs(storedRgb) : { hue: 0, saturation: 100 }

  const commitHueSaturation = (key: string, hue: number, saturation: number) => {
    const space: CanonicalColorSpace = { model: CanonicalColorModel.HueSaturation, hue, saturation }
    commitCanonical(canonicalColor(key, hsToRgb(hue, saturation), space))
  }

  const renderCanonicalValueInput = () => {
    if (!selectedCanonicalCap) return null
    const key = selectedCanonicalCap.key
    const parsed = parseTargetValue(action.targetValueJson)

    const ctx: ValueInputContext = {
      key,
      parsed,
      action,
      valueLabelId,
      onChange,
      commitCanonical,
      storedColor,
      showHueSaturation,
      storedHs,
      commitHueSaturation,
      areaLabels,
    }

    switch (selectedCanonicalCap.kind) {
      case CapabilityKind.Enum:
        return renderEnumValueInput(ctx, selectedCanonicalCap)
      case CapabilityKind.Number:
        return renderNumberValueInput(ctx, selectedCanonicalCap)
      case CapabilityKind.Toggle:
        return renderToggleValueInput(ctx)
      case CapabilityKind.Color:
        return renderColorValueInput(ctx)
      case CapabilityKind.Text:
        return renderTextValueInput(ctx)
      case CapabilityKind.OpenEnum:
        return renderOpenEnumValueInput(ctx)
      case CapabilityKind.TokenSet:
        return renderTokenSetValueInput(ctx, selectedCanonicalCap)
      default:
        return null
    }
  }

  if (deviceRemoved) {
    return (
      <Box
        data-testid="scene-action-device-removed"
        sx={{ display: 'flex', gap: 2, alignItems: 'center', p: 2, border: '1px solid', borderColor: 'warning.main', borderRadius: 1, bgcolor: 'background.paper' }}
      >
        <Box sx={{ flex: 1, minWidth: 0 }}>
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Removed device</Typography>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
            {catalogueCapabilityLabel(action.capabilityKey) ?? action.capabilityKey} — skipped when the scene runs. Remove the action or add one for another device.
          </Typography>
        </Box>
        <Button size="small" color="error" variant="outlined" startIcon={<DeleteIcon fontSize="small" />} onClick={onRemove}>
          Remove action
        </Button>
      </Box>
    )
  }

  return (
    <Box sx={{
      display: 'flex',
      flexDirection: 'column',
      gap: 2,
      p: 2,
      border: '1px solid',
      borderColor: 'divider',
      borderRadius: 1,
      bgcolor: 'background.paper'
    }}>
      <Box sx={{ display: 'flex', gap: 1, alignItems: 'flex-start' }}>
        <Box sx={{ flex: 1, minWidth: 0 }}>
          <Autocomplete
            size="small"
            options={devices}
            getOptionLabel={(option) => option.friendlyName}
            getOptionKey={(option) => option.id}
            isOptionEqualToValue={(option, value) => option.id === value.id}
            value={selectedDevice || null}
            onChange={(_, newValue) => newValue && handleDeviceChange(newValue.id)}
            renderInput={(params) => <TextField {...params} label="Device" />}
            renderOption={(props, option) => {
              const { key, ...optionProps } = props as typeof props & { key: string }
              return (
                <li key={key} {...optionProps}>
                  <Box>
                    <Typography variant="body2">{option.friendlyName}</Typography>
                    <Typography variant="caption" color="textSecondary">
                      {formatEnumLabel(option.deviceType)} · {option.roomName || 'No room'}
                    </Typography>
                  </Box>
                </li>
              )
            }}
          />
        </Box>
        <Tooltip title="Remove action">
          <IconButton size="small" color="error" onClick={onRemove} sx={{ mt: 0.5 }}>
            <DeleteIcon fontSize="small" />
          </IconButton>
        </Tooltip>
      </Box>

      <Box sx={{ display: 'flex', gap: 2, flexDirection: { xs: 'column', sm: 'row' } }}>
        <Box sx={{ flex: 1, minWidth: 0 }}>
          <FormControl fullWidth size="small" disabled={!selectedDevice}>
            <InputLabel id={capabilityLabelId}>Capability</InputLabel>
            <Select
              labelId={capabilityLabelId}
              label="Capability"
              value={action.capabilityKey}
              onChange={(e) => onChange({ capabilityKey: e.target.value as string, targetValueJson: '' })}
            >
              {controllableCanonicalCaps.map(cap => (
                <MenuItem key={cap.key} value={cap.key}>{cap.label}</MenuItem>
              ))}
            </Select>
          </FormControl>
        </Box>
        <Box sx={{ flex: 1, minWidth: 0 }}>
          {renderCanonicalValueInput()}
        </Box>
      </Box>
    </Box>
  )
}
