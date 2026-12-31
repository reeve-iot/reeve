import { useQuery } from '@tanstack/react-query'
import FormControl from '@mui/material/FormControl'
import FormHelperText from '@mui/material/FormHelperText'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import ToggleButton from '@mui/material/ToggleButton'
import ToggleButtonGroup from '@mui/material/ToggleButtonGroup'
import Typography from '@mui/material/Typography'
import { useEffect, useMemo, useState } from 'react'
import {
  CapabilityKind,
  type CapabilityAvailability,
} from '../../contracts/capabilityAvailability'
import { expandChannelCapabilities, formatCanonicalToken } from '../devices/controls/capabilityRendering'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { typedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { useStableEmit } from './useStableEmit'
import { DecimalField } from '../../components/DecimalField'
import { canonicalDecimalText } from '../../lib/decimal'
import { stateChangeValueError, stateChangeValueLabel } from './stateChangeTriggerConfig'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import {
  epochSecondsToLocalInputValue,
  formatHelperValueForDisplay,
  formatInstantForDisplay,
  localInputValueToEpochSeconds,
  parseHelperConfig,
  type DateTimeHelperConfig,
  type Helper,
  type NumberHelperConfig,
} from '../../contracts/helperContracts'
import { helperQueryOptions } from '../helpers/helperRealtime'

const CAMERA_MOTION_CAPABILITY_KEY = 'camera.motion'

type StateChangeSource = 'device' | 'helper'

interface StateChangeTriggerConfig {
  source: StateChangeSource
  deviceId: string
  helperId: string
  canonicalCapabilityKey?: string
  capabilityKey?: string
  fromValue: string | null
  toValue: string
  toNumber: number | null
  operator: StateChangeOperator
}

interface StateChangeTriggerFormProps {
  configurationJson: string
  onChange: (json: string) => void
  disabled?: boolean
  submitCount?: number
}

const ANY_FROM = 'any'

const OPERATORS = ['eq', 'ne', 'gt', 'gte', 'lt', 'lte'] as const
type StateChangeOperator = (typeof OPERATORS)[number]

const OPERATOR_LABELS: Record<StateChangeOperator, string> = {
  eq: 'is (=)',
  ne: 'is not (≠)',
  gt: 'is above (>)',
  gte: 'is at least (≥)',
  lt: 'is below (<)',
  lte: 'is at most (≤)',
}

const NUMERIC_OPERATORS: ReadonlySet<StateChangeOperator> = new Set(['gt', 'gte', 'lt', 'lte'])

const EQUALITY_OPERATORS: readonly StateChangeOperator[] = OPERATORS.filter((o) => !NUMERIC_OPERATORS.has(o))

function parseOperator(raw: unknown): StateChangeOperator {
  return OPERATORS.includes(raw as StateChangeOperator) ? (raw as StateChangeOperator) : 'eq'
}

function isComparableKind(kind: CapabilityKind): boolean {
  return (
    kind === CapabilityKind.Toggle ||
    kind === CapabilityKind.Enum ||
    kind === CapabilityKind.Number ||
    kind === CapabilityKind.Text ||
    kind === CapabilityKind.OpenEnum
  )
}

type HelperValueKind = 'toggle' | 'number' | 'instant' | 'string' | 'text'

function helperValueKind(helper: Helper | undefined): HelperValueKind | undefined {
  if (helper == null) return undefined
  if (helper.type === 'Boolean') return 'toggle'
  if (helper.type === 'Number' || helper.type === 'Counter') return 'number'
  if (helper.type === 'DateTime') return 'instant'
  const scalar = helper.resultType?.replace(/\?$/, '')
  if (scalar === 'Boolean') return 'toggle'
  if (scalar === 'Int' || scalar === 'Number') return 'number'
  if (scalar === 'String') return 'string'
  return 'text'
}

function holdsWholeNumbers(helper: Helper | undefined): boolean {
  if (helper?.type === 'Counter') return true
  return helper?.type === 'ExpressionDerived' && helper.resultType?.replace(/\?$/, '') === 'Int'
}

function decodeJsonString(valueJson: string): string {
  try {
    const parsed: unknown = JSON.parse(valueJson)
    return typeof parsed === 'string' ? parsed : valueJson
  } catch {
    return valueJson
  }
}

function encodeJsonString(text: string): string {
  return text.trim() === '' ? text : JSON.stringify(text)
}

const EMPTY_SUBJECT = {
  deviceId: '',
  helperId: '',
  canonicalCapabilityKey: undefined,
  capabilityKey: undefined,
  fromValue: null,
  toValue: '',
  toNumber: null,
  operator: 'eq',
} as const satisfies Omit<StateChangeTriggerConfig, 'source'>

const WRITE_ONLY_CAPABILITY_KEYS: ReadonlySet<string> = new Set(['chime.command', 'appliance.command', 'airpurifier.command'])

function canonicalComparableCapabilities(
  device: TypedDeviceSummary | undefined,
): CapabilityAvailability[] | null {
  const descriptor = device?.availabilityDescriptor
  if (descriptor == null) return null
  return expandChannelCapabilities(descriptor.capabilities).filter(
    (c) => isComparableKind(c.kind) && !WRITE_ONLY_CAPABILITY_KEYS.has(c.key),
  )
}

export function StateChangeTriggerForm({
  configurationJson,
  onChange,
  disabled,
  submitCount = 0,
}: StateChangeTriggerFormProps) {
  const emit = useStableEmit(onChange)
  const devicesQuery = useQuery(typedDevicesQueryOptions)

  const [config, setConfig] = useState<StateChangeTriggerConfig>(() => {
    try {
      const parsed = JSON.parse(configurationJson)
      return {
        source: parsed.helperId ? 'helper' : 'device',
        deviceId: parsed.deviceId ?? '',
        helperId: parsed.helperId ?? '',
        canonicalCapabilityKey: parsed.canonicalCapabilityKey ?? undefined,
        capabilityKey: parsed.helperId ? (parsed.capabilityKey ?? undefined) : undefined,
        fromValue: parsed.fromValue ?? null,
        toValue: parsed.toValue ?? '',
        toNumber: typeof parsed.toValue === 'string' && parsed.toValue.trim() !== '' ? Number(parsed.toValue) : null,
        operator: parseOperator(parsed.operator),
      }
    } catch {
      return { source: 'device', ...EMPTY_SUBJECT }
    }
  })

  const [valueTouched, setValueTouched] = useState(false)
  const [submitCountAtMount] = useState(submitCount)
  const savedSinceMount = submitCount > submitCountAtMount
  const markValueTouched = () => setValueTouched(true)

  useEffect(() => {
    const emitted: Record<string, string> = {}
    const onHelper = config.source === 'helper'
    if (!onHelper && config.deviceId) emitted.deviceId = config.deviceId
    if (onHelper && config.helperId) emitted.helperId = config.helperId
    if (onHelper && config.capabilityKey) emitted.capabilityKey = config.capabilityKey
    if (config.fromValue) emitted.fromValue = config.fromValue
    if (config.toValue) emitted.toValue = config.toValue
    if (config.operator !== 'eq') emitted.operator = config.operator
    if (!onHelper && config.canonicalCapabilityKey) emitted.canonicalCapabilityKey = config.canonicalCapabilityKey
    emit(JSON.stringify(emitted))
  }, [config, emit])

  const onHelper = config.source === 'helper'
  const helpersQuery = useQuery({
    queryKey: queryKeys.helpers(null),
    ...helperQueryOptions,
    queryFn: ({ signal }) => apiClient.helpers.list(null, signal),
    enabled: onHelper,
  })
  const helpers = helpersQuery.data ?? []
  const selectedHelper = onHelper ? helpers.find((h) => h.id === config.helperId) : undefined
  const helperKind = helperValueKind(selectedHelper)

  const devices = devicesQuery.data ?? []
  const selectedDevice = onHelper ? undefined : devices.find((d) => d.id === config.deviceId)

  const canonicalCapabilities = useMemo(
    () => canonicalComparableCapabilities(selectedDevice),
    [selectedDevice],
  )
  const hasDescriptor = selectedDevice != null && canonicalCapabilities !== null

  const selectedCanonicalCapability = canonicalCapabilities?.find((c) => c.key === config.canonicalCapabilityKey)
  const subjectNamed = onHelper ? config.helperId !== '' : Boolean(config.canonicalCapabilityKey)
  const subjectChosen = onHelper ? selectedHelper != null : subjectNamed
  const comparesNumbers = onHelper
    ? helperKind === 'number' || helperKind === 'instant'
    : selectedCanonicalCapability?.kind === CapabilityKind.Number
  const valueChoices = onHelper ? helperValueChoices(helperKind) : canonicalValueChoices(selectedCanonicalCapability)
  const operatorChoices = withStoredOperator(comparesNumbers ? OPERATORS : EQUALITY_OPERATORS, config.operator)
  const storedChoiceLabel = (stored: string): string => {
    const toggle = TOGGLE_CHOICES.find((choice) => choice.value === stored)
    if (toggle) return toggle.label
    if (!onHelper) return formatCanonicalToken(stored)
    if (helperKind === 'instant') {
      return formatInstantForDisplay(stored, (parseHelperConfig(selectedHelper?.configJson) as DateTimeHelperConfig).precision)
    }
    return formatHelperValueForDisplay(stored)
  }

  const handleCapabilityChange = (key: string) => {
    setValueTouched(false)
    setConfig((prev) => ({ ...prev, canonicalCapabilityKey: key, capabilityKey: undefined, fromValue: null, toValue: '', toNumber: null, operator: 'eq' }))
  }

  const handleDeviceChange = (deviceId: string) => {
    setValueTouched(false)
    setConfig({ source: 'device', ...EMPTY_SUBJECT, deviceId })
  }

  const handleHelperChange = (helperId: string) => {
    setValueTouched(false)
    setConfig({ source: 'helper', ...EMPTY_SUBJECT, helperId })
  }

  const handleSourceChange = (source: StateChangeSource | null) => {
    if (source == null || source === config.source) return
    setValueTouched(false)
    setConfig({ source, ...EMPTY_SUBJECT })
  }

  return (
    <Stack spacing={2}>
      <Stack direction="row" spacing={2} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
        <Typography variant="caption" sx={{ fontWeight: 600 }} color="textSecondary">
          {onHelper ? 'Observe a helper value change' : 'Observe a device state change'}
        </Typography>
        <ToggleButtonGroup
          size="small"
          exclusive
          value={config.source}
          onChange={(_, next: StateChangeSource | null) => handleSourceChange(next)}
          disabled={disabled}
          aria-label="Observe"
        >
          <ToggleButton value="device">Device</ToggleButton>
          <ToggleButton value="helper">Helper</ToggleButton>
        </ToggleButtonGroup>
      </Stack>

      {onHelper ? renderHelperPicker() : renderDeviceAndCapabilityPickers()}

      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2}>
        {config.operator === 'eq' && (
          <FormControl fullWidth size="small" disabled={disabled || !subjectChosen} sx={{ flex: 1 }}>
            <InputLabel id="state-change-from-label">From state</InputLabel>
            <Select
              labelId="state-change-from-label"
              id="state-change-from-select"
              value={config.fromValue ?? ANY_FROM}
              label="From state"
              onChange={(e) =>
                setConfig((prev) => ({ ...prev, fromValue: e.target.value === ANY_FROM ? null : e.target.value }))
              }
            >
              <MenuItem value={ANY_FROM}>Any state</MenuItem>
              {renderChoices(withStoredChoice(valueChoices, config.fromValue, storedChoiceLabel))}
            </Select>
          </FormControl>
        )}

        <FormControl fullWidth size="small" disabled={disabled || !subjectChosen} sx={{ flex: 1 }}>
          <InputLabel id="state-change-operator-label">Comparison</InputLabel>
          <Select
            labelId="state-change-operator-label"
            id="state-change-operator-select"
            value={config.operator}
            label="Comparison"
            onChange={(e) =>
              setConfig((prev) => ({
                ...prev,
                operator: parseOperator(e.target.value),
                fromValue: e.target.value === 'eq' ? prev.fromValue : null,
              }))
            }
          >
            {operatorChoices.map((o) => (
              <MenuItem key={o} value={o}>
                {OPERATOR_LABELS[o]}
              </MenuItem>
            ))}
          </Select>
        </FormControl>

        {renderToStateInput()}
      </Stack>

      {!onHelper && config.canonicalCapabilityKey === CAMERA_MOTION_CAPABILITY_KEY && (
        <Typography variant="caption" color="textSecondary">
          This watches the camera&apos;s own motion sensor and nothing else, and is not held back while the
          camera moves. To react to motion from every source, use the &quot;Camera — motion&quot; trigger
          instead: motion turning on is its &quot;Motion started&quot; and turning off is &quot;Motion stopped&quot;.
        </Typography>
      )}
    </Stack>
  )

  function renderHelperPicker() {
    return (
      <FormControl
        fullWidth
        size="small"
        disabled={disabled || helpersQuery.isLoading}
        error={helpersQuery.isError}
      >
        <InputLabel id="state-change-helper-label">Helper</InputLabel>
        <Select
          labelId="state-change-helper-label"
          id="state-change-helper-select"
          value={helpersQuery.isLoading ? '' : config.helperId}
          label="Helper"
          onChange={(e) => handleHelperChange(e.target.value)}
        >
          {config.helperId !== '' && !helpersQuery.isLoading && selectedHelper == null && (
            <MenuItem value={config.helperId}>
              {helpersQuery.isError ? `Helper ${config.helperId}` : `Unknown helper ${config.helperId}`}
            </MenuItem>
          )}
          {helpers.map((helper) => (
            <MenuItem key={helper.id} value={helper.id}>
              {helper.displayName}{' '}
              <Typography component="span" variant="caption" sx={{ ml: 0.5 }} color="textSecondary">
                ({helper.name})
              </Typography>
            </MenuItem>
          ))}
        </Select>
        {helpersQuery.isError && (
          <FormHelperText>Helpers could not be loaded, so this trigger cannot be changed here.</FormHelperText>
        )}
        {helpersQuery.isSuccess && helpers.length === 0 && (
          <FormHelperText>No helpers yet. Create one from the Helpers page first.</FormHelperText>
        )}
      </FormControl>
    )
  }

  function renderDeviceAndCapabilityPickers() {
    return (
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2}>
        <FormControl fullWidth size="small" disabled={disabled || devicesQuery.isLoading}>
          <InputLabel id="state-change-device-label">Device</InputLabel>
          <Select
            labelId="state-change-device-label"
            id="state-change-device-select"
            value={config.deviceId}
            label="Device"
            onChange={(e) => handleDeviceChange(e.target.value)}
          >
            {devices.map((d) => (
              <MenuItem key={d.id} value={d.id}>
                {d.friendlyName}
              </MenuItem>
            ))}
          </Select>
        </FormControl>

        {config.deviceId && !hasDescriptor
          ? (
            <Typography variant="body2" color="textSecondary" sx={{ display: 'flex', alignItems: 'center' }}>
              This device does not support state-change triggers yet.
            </Typography>
          )
          : config.deviceId && hasDescriptor && canonicalCapabilities?.length === 0
          ? (
            <Typography variant="body2" color="textSecondary" sx={{ display: 'flex', alignItems: 'center' }}>
              This device has no state-change capable properties.
            </Typography>
          )
          : (
            <FormControl fullWidth size="small" disabled={disabled || !config.deviceId || !hasDescriptor}>
              <InputLabel id="state-change-capability-label">Capability</InputLabel>
              <Select
                labelId="state-change-capability-label"
                id="state-change-capability-select"
                value={config.canonicalCapabilityKey ?? ''}
                label="Capability"
                onChange={(e) => handleCapabilityChange(e.target.value)}
              >
                {(canonicalCapabilities ?? []).map((c) => (
                  <MenuItem key={c.key} value={c.key}>
                    {c.label}
                  </MenuItem>
                ))}
              </Select>
            </FormControl>
          )
        }
      </Stack>
    )
  }

  function renderToStateInput() {
    const cap = selectedCanonicalCapability
    const valueLabel = stateChangeValueLabel(config.operator)
    const valueError = subjectNamed && (savedSinceMount || valueTouched) ? stateChangeValueError(config) : null
    if (onHelper) return renderHelperToStateInput(valueLabel, valueError)
    if (cap?.kind === CapabilityKind.Number) {
      return (
        <DecimalField
          fullWidth
          size="small"
          label={valueLabel}
          value={config.toNumber}
          onChange={(next) => setConfig((prev) => ({ ...prev, toNumber: next, toValue: canonicalDecimalText(next) }))}
          onBlur={markValueTouched}
          min={cap.min}
          max={cap.max}
          step={cap.step}
          slotProps={{ inputLabel: { required: true }, htmlInput: { 'aria-required': true } }}
          error={valueError !== null}
          helperText={valueError ?? undefined}
          disabled={disabled || !subjectChosen}
          sx={{ flex: 1 }}
        />
      )
    }
    if (cap?.kind === CapabilityKind.Toggle || cap?.kind === CapabilityKind.Enum) {
      return renderValueSelect(valueLabel, valueError, valueChoices)
    }
    return renderTextInput(valueLabel, valueError, config.toValue, (text) => text)
  }

  function renderHelperToStateInput(valueLabel: string, valueError: string | null) {
    if (helperKind === 'toggle') return renderValueSelect(valueLabel, valueError, valueChoices)
    if (helperKind === 'number') {
      const bounds = parseHelperConfig(selectedHelper?.configJson) as NumberHelperConfig
      const step = holdsWholeNumbers(selectedHelper) ? 1 : bounds.step
      return (
        <DecimalField
          key={config.helperId}
          fullWidth
          size="small"
          label={valueLabel}
          value={config.toNumber}
          onChange={(next) => setConfig((prev) => ({ ...prev, toNumber: next, toValue: canonicalDecimalText(next) }))}
          onBlur={markValueTouched}
          min={bounds.min}
          max={bounds.max}
          step={step}
          slotProps={{ inputLabel: { required: true }, htmlInput: { 'aria-required': true } }}
          error={valueError !== null}
          helperText={valueError ?? undefined}
          disabled={disabled}
          sx={{ flex: 1 }}
        />
      )
    }
    if (helperKind === 'instant') {
      const precision = (parseHelperConfig(selectedHelper?.configJson) as DateTimeHelperConfig).precision ?? 'minute'
      return (
        <TextField
          fullWidth
          size="small"
          type={precision === 'date' ? 'date' : 'datetime-local'}
          label={valueLabel}
          value={epochSecondsToLocalInputValue(config.toValue, precision)}
          onChange={(e) => {
            const seconds = localInputValueToEpochSeconds(e.target.value)
            setConfig((prev) => ({ ...prev, toValue: seconds === null ? '' : String(seconds) }))
          }}
          onBlur={markValueTouched}
          required
          error={valueError !== null}
          helperText={valueError}
          disabled={disabled}
          slotProps={{ inputLabel: { shrink: true }, htmlInput: { step: precision === 'second' ? 1 : undefined } }}
          sx={{ flex: 1 }}
        />
      )
    }
    if (helperKind === 'string') {
      return renderTextInput(valueLabel, valueError, decodeJsonString(config.toValue), encodeJsonString)
    }
    return renderTextInput(valueLabel, valueError, config.toValue, (text) => text)
  }

  function renderValueSelect(valueLabel: string, valueError: string | null, choices: readonly ValueChoice[]) {
    return (
      <FormControl
        fullWidth
        size="small"
        required
        error={valueError !== null}
        disabled={disabled || !subjectChosen}
        sx={{ flex: 1 }}
      >
        <InputLabel id="state-change-to-label">{valueLabel}</InputLabel>
        <Select
          labelId="state-change-to-label"
          id="state-change-to-select"
          value={config.toValue}
          label={valueLabel}
          onChange={(e) => setConfig((prev) => ({ ...prev, toValue: e.target.value }))}
          onClose={markValueTouched}
          onBlur={markValueTouched}
        >
          {renderChoices(withStoredChoice(choices, config.toValue, storedChoiceLabel))}
        </Select>
        {valueError && <FormHelperText>{valueError}</FormHelperText>}
      </FormControl>
    )
  }

  function renderTextInput(
    valueLabel: string,
    valueError: string | null,
    shown: string,
    toStored: (text: string) => string,
  ) {
    return (
      <TextField
        fullWidth
        size="small"
        label={valueLabel}
        value={shown}
        onChange={(e) => setConfig((prev) => ({ ...prev, toValue: toStored(e.target.value) }))}
        onBlur={markValueTouched}
        required
        error={valueError !== null}
        helperText={valueError}
        disabled={disabled || !subjectChosen}
        sx={{ flex: 1 }}
      />
    )
  }
}

interface ValueChoice {
  value: string
  label: string
}

const TOGGLE_CHOICES: readonly ValueChoice[] = [
  { value: 'true', label: 'True' },
  { value: 'false', label: 'False' },
]

function helperValueChoices(kind: HelperValueKind | undefined): readonly ValueChoice[] {
  return kind === 'toggle' ? TOGGLE_CHOICES : []
}

function canonicalValueChoices(cap: CapabilityAvailability | undefined): readonly ValueChoice[] {
  if (cap?.kind === CapabilityKind.Toggle) return TOGGLE_CHOICES
  if (cap?.kind === CapabilityKind.Enum) {
    return (cap.allowedTokens ?? []).map((token) => ({ value: token, label: formatCanonicalToken(token) }))
  }
  return []
}

function withStoredChoice(
  choices: readonly ValueChoice[],
  stored: string | null,
  labelOf: (stored: string) => string,
): readonly ValueChoice[] {
  if (stored == null || stored === '' || choices.some((choice) => choice.value === stored)) return choices
  return [...choices, { value: stored, label: labelOf(stored) }]
}

function withStoredOperator(
  operators: readonly StateChangeOperator[],
  stored: StateChangeOperator,
): readonly StateChangeOperator[] {
  return operators.includes(stored) ? operators : [...operators, stored]
}

function renderChoices(choices: readonly ValueChoice[]) {
  return choices.map((choice) => (
    <MenuItem key={choice.value} value={choice.value}>
      {choice.label}
    </MenuItem>
  ))
}
