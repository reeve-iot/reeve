import { useCallback, useMemo, useState } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControl from '@mui/material/FormControl'
import FormHelperText from '@mui/material/FormHelperText'
import FormControlLabel from '@mui/material/FormControlLabel'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { ExpressionEditor } from '../automations/workflow-editor/components/ExpressionEditor'
import { ExpressionLegend } from './ExpressionLegend'
import { editorSchema, helperValues, referenceNames } from './helperReferences'
import { useHelperSchema } from './useHelperSchema'
import { type HelperType, helperTypeSchema } from '../../contracts/generated/automations'
import {
  type CounterHelperConfig,
  type CreateHelperRequest,
  type DateTimeHelperConfig,
  describeHelperEvaluationStatus,
  epochSecondsToLocalInputValue,
  type Helper,
  HELPER_NAME_REGEX,
  HELPER_RESULT_TYPES,
  localInputValueToEpochSeconds,
  type NumberHelperConfig,
  parseHelperConfig,
  supportedHelperTypes,
  type UpdateHelperRequest,
} from '../../contracts/helperContracts'
import { DecimalField } from '../../components/DecimalField'
import { canonicalDecimalText } from '../../lib/decimal'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'

interface HelperFormDialogProps {
  open: boolean
  mode: 'create' | 'edit'
  initial?: Helper | null
  scopedDeviceId?: string | null
  scopedDeviceName?: string | null
  isPending: boolean
  errorMessage?: string | null
  onClose: () => void
  onSubmitCreate: (payload: CreateHelperRequest) => void
  onSubmitUpdate: (payload: UpdateHelperRequest) => void
}

type FormState = {
  type: HelperType
  name: string
  displayName: string
  initialBool: boolean
  initialNumber: number | null
  initialCounter: string
  initialInstant: string
  instantPrecision: 'date' | 'minute' | 'second'
  numberMin: number | null
  numberMax: number | null
  numberStep: number | null
  numberUnit: string
  counterMin: string
  counterMax: string
  counterWrap: boolean
  counterDefaultIncrement: string
  expressionBody: string
  evaluationDebounceMs: string
  resultType: string
}

function defaultFormState(): FormState {
  return {
    type: 'Boolean',
    name: '',
    displayName: '',
    initialBool: false,
    initialNumber: 0,
    initialCounter: '0',
    initialInstant: '',
    instantPrecision: 'minute',
    numberMin: null,
    numberMax: null,
    numberStep: null,
    numberUnit: '',
    counterMin: '',
    counterMax: '',
    counterWrap: false,
    counterDefaultIncrement: '1',
    expressionBody: '',
    evaluationDebounceMs: '100',
    resultType: '',
  }
}

function applyExistingBoolean(base: FormState, initial: Helper) {
  base.initialBool = initial.valueJson.trim() === 'true'
}

function applyExistingNumber(base: FormState, initial: Helper, config: unknown) {
  base.initialNumber = Number(initial.valueJson.trim())
  const cfg = config as NumberHelperConfig
  base.numberMin = typeof cfg.min === 'number' ? cfg.min : null
  base.numberMax = typeof cfg.max === 'number' ? cfg.max : null
  base.numberStep = typeof cfg.step === 'number' ? cfg.step : null
  base.numberUnit = cfg.unit ?? ''
}

function applyExistingCounter(base: FormState, initial: Helper, config: unknown) {
  base.initialCounter = initial.valueJson.trim()
  const cfg = config as CounterHelperConfig
  base.counterMin = typeof cfg.min === 'number' ? canonicalDecimalText(cfg.min) : ''
  base.counterMax = typeof cfg.max === 'number' ? canonicalDecimalText(cfg.max) : ''
  base.counterWrap = Boolean(cfg.wrapAround)
  base.counterDefaultIncrement = cfg.defaultIncrement !== undefined && cfg.defaultIncrement !== null
    ? String(cfg.defaultIncrement)
    : '1'
}

function applyExistingDateTime(base: FormState, initial: Helper, config: unknown) {
  const cfg = config as DateTimeHelperConfig
  base.instantPrecision = cfg.precision ?? 'minute'
  base.initialInstant = epochSecondsToLocalInputValue(initial.valueJson, base.instantPrecision)
}

function applyExistingExpression(base: FormState, initial: Helper) {
  base.expressionBody = initial.expressionBody ?? ''
  base.evaluationDebounceMs = String(initial.evaluationDebounceMs ?? 100)
  base.resultType = initial.resultType ?? ''
}

function fromExisting(initial: Helper): FormState {
  const config = parseHelperConfig(initial.configJson)
  const base = defaultFormState()
  base.type = initial.type
  base.name = initial.name
  base.displayName = initial.displayName

  switch (initial.type) {
    case 'Boolean':
      applyExistingBoolean(base, initial)
      break
    case 'Number':
      applyExistingNumber(base, initial, config)
      break
    case 'Counter':
      applyExistingCounter(base, initial, config)
      break
    case 'DateTime':
      applyExistingDateTime(base, initial, config)
      break
    case 'ExpressionDerived':
      applyExistingExpression(base, initial)
      break
  }
  return base
}

function buildNumberConfigJson(state: FormState): string {
  const out: NumberHelperConfig = {}
  if (state.numberMin !== null) out.min = state.numberMin
  if (state.numberMax !== null) out.max = state.numberMax
  if (state.numberStep !== null) out.step = state.numberStep
  if (state.numberUnit.trim() !== '') out.unit = state.numberUnit.trim()
  return JSON.stringify(out)
}

function buildCounterConfigJson(state: FormState): string {
  const out: CounterHelperConfig = { wrapAround: state.counterWrap }
  if (state.counterMin.trim() !== '') out.min = Number(state.counterMin)
  if (state.counterMax.trim() !== '') out.max = Number(state.counterMax)
  if (state.counterDefaultIncrement.trim() !== '') {
    out.defaultIncrement = Number(state.counterDefaultIncrement)
  }
  return JSON.stringify(out)
}

function buildConfigJson(state: FormState): string {
  if (state.type === 'Number') return buildNumberConfigJson(state)
  if (state.type === 'Counter') return buildCounterConfigJson(state)
  if (state.type === 'DateTime') {
    const out: DateTimeHelperConfig = { precision: state.instantPrecision }
    return JSON.stringify(out)
  }
  return '{}'
}

function buildInitialValue(state: FormState): string {
  if (state.type === 'Boolean') return state.initialBool ? 'true' : 'false'
  if (state.type === 'Number') return canonicalDecimalText(state.initialNumber ?? 0)
  if (state.type === 'Counter') return state.initialCounter.trim() === '' ? '0' : state.initialCounter.trim()
  if (state.type === 'DateTime') {
    const seconds = localInputValueToEpochSeconds(state.initialInstant)
    return seconds === null ? '' : String(seconds)
  }
  return ''
}

function formStateFor(open: boolean, initial: Helper | null | undefined): FormState {
  return open && initial ? fromExisting(initial) : defaultFormState()
}

function isValueValid(state: FormState, mode: 'create' | 'edit'): boolean {
  if (state.type === 'Boolean') return true
  if (state.type === 'Counter') {
    const value = Number(state.initialCounter)
    return Number.isInteger(value)
  }
  if (state.type === 'DateTime') {
    return mode === 'edit' || localInputValueToEpochSeconds(state.initialInstant) !== null
  }
  if (state.type === 'ExpressionDerived') {
    return state.expressionBody.trim().length > 0 && (mode === 'edit' || state.resultType !== '')
  }
  return true
}

function isSubmittable(inputs: {
  mode: 'create' | 'edit'
  nameValid: boolean
  displayNameValid: boolean
  numericValueValid: boolean
  guardBlocked: boolean
  isPending: boolean
}): boolean {
  return (
    (inputs.mode === 'edit' || (inputs.nameValid && inputs.displayNameValid)) &&
    inputs.displayNameValid &&
    inputs.numericValueValid &&
    !inputs.guardBlocked &&
    !inputs.isPending
  )
}

function buildCreatePayload(state: FormState, scopedDeviceId: string | null): CreateHelperRequest {
  return {
    type: state.type,
    name: state.name.trim(),
    displayName: state.displayName.trim(),
    valueJson: buildInitialValue(state),
    configJson: buildConfigJson(state),
    attachedToLogicalDeviceId: scopedDeviceId ?? null,
    ...(state.type === 'ExpressionDerived' && {
      expressionBody: state.expressionBody.trim(),
      evaluationDebounceMs: Number(state.evaluationDebounceMs) || 100,
      resultType: state.resultType,
    }),
  }
}

function buildUpdatePayload(state: FormState, declaresResultType: boolean): UpdateHelperRequest {
  return {
    displayName: state.displayName.trim(),
    configJson: buildConfigJson(state),
    ...(state.type === 'ExpressionDerived' && {
      expressionBody: state.expressionBody,
      evaluationDebounceMs: Number(state.evaluationDebounceMs) || 100,
      ...(declaresResultType && state.resultType !== '' && { resultType: state.resultType }),
    }),
  }
}

export function HelperFormDialog({
  open,
  mode,
  initial,
  scopedDeviceId = null,
  scopedDeviceName = null,
  isPending,
  errorMessage,
  onClose,
  onSubmitCreate,
  onSubmitUpdate,
}: HelperFormDialogProps) {
  const sentinelKey = open ? `${initial?.id ?? '__create__'}|${initial?.updatedAtUtc ?? ''}` : '__closed__'
  const [state, setState] = useState<FormState>(() => defaultFormState())
  const [lastSentinel, setLastSentinel] = useState<string>('__closed__')
  if (sentinelKey !== lastSentinel) {
    setLastSentinel(sentinelKey)
    setState(formStateFor(open, initial))
  }

  const nameValid = HELPER_NAME_REGEX.test(state.name)
  const displayNameValid = state.displayName.trim().length > 0

  const expressionSchema = useHelperSchema(open && state.type === 'ExpressionDerived')
  const writableSchema = useMemo(() => expressionSchema && editorSchema(expressionSchema), [expressionSchema])
  const insertables = useMemo(() => writableSchema && helperValues(writableSchema), [writableSchema])
  const named = useMemo(() => referenceNames(expressionSchema), [expressionSchema])

  const previewHelperExpression = useCallback(
    async (body: string) => {
      const result = await apiClient.helpers.previewExpression(body)
      return {
        ok: result.ok,
        value: result.value,
        type: result.type,
        error: result.error
          ? {
              message: named.text(result.error.message),
              position: result.error.position ?? 0,
              suggestion: result.error.suggestion,
            }
          : null,
      }
    },
    [named],
  )

  const evaluationWarning = initial ? describeHelperEvaluationStatus(initial) : null

  const decimalGuard = useDecimalGuard()
  const numericValueValid = useMemo(() => isValueValid(state, mode), [state, mode])

  const instantValid = localInputValueToEpochSeconds(state.initialInstant) !== null

  const declaresResultType = mode === 'edit' && !initial?.resultType

  const canSubmit = isSubmittable({
    mode,
    nameValid,
    displayNameValid,
    numericValueValid,
    guardBlocked: decimalGuard.blocked,
    isPending,
  })

  const handleSubmit = () => {
    if (!canSubmit) return
    if (mode === 'create') onSubmitCreate(buildCreatePayload(state, scopedDeviceId))
    else onSubmitUpdate(buildUpdatePayload(state, declaresResultType))
  }

  const handleTypeChange = (newType: HelperType) => {
    setState((prev) => ({ ...prev, type: newType }))
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>{mode === 'create' ? 'Create helper' : `Edit ${initial?.displayName ?? 'helper'}`}</DialogTitle>
      <DecimalGuardContext value={decimalGuard.registry}>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            {scopedDeviceName ? (
              <Alert severity="info" variant="outlined">
                Scoped to device <strong>{scopedDeviceName}</strong>
              </Alert>
            ) : null}

            <FormControl fullWidth size="small" disabled={mode === 'edit'}>
              <InputLabel id="helper-type-label">Type</InputLabel>
              <Select
                labelId="helper-type-label"
                label="Type"
                value={state.type}
                onChange={(event) => handleTypeChange(helperTypeSchema.parse(event.target.value))}
                data-testid="helper-type-select"
              >
                {supportedHelperTypes.map((option) => (
                  <MenuItem key={option} value={option}>
                    {option}
                  </MenuItem>
                ))}
              </Select>
            </FormControl>

            <TextField
              label="Name (slug)"
              value={state.name}
              onChange={(event) => setState((prev) => ({ ...prev, name: event.target.value.toLowerCase() }))}
              size="small"
              fullWidth
              disabled={mode === 'edit'}
              error={state.name.length > 0 && !nameValid}
              helperText="Lowercase letters, digits and underscore. Up to 64 chars. Immutable after create."
              slotProps={{ htmlInput: { pattern: '[a-z0-9_]{1,64}', maxLength: 64 } }}
            />

            <TextField
              label="Display name"
              value={state.displayName}
              onChange={(event) => setState((prev) => ({ ...prev, displayName: event.target.value }))}
              size="small"
              fullWidth
              error={state.displayName.length > 0 && !displayNameValid}
              helperText="Human-readable label shown in widgets."
            />

            {state.type === 'Boolean' && mode === 'create' && (
              <FormControlLabel
                control={(
                  <Switch
                    checked={state.initialBool}
                    onChange={(event) => setState((prev) => ({ ...prev, initialBool: event.target.checked }))}
                  />
                )}
                label="Initial value (true / false)"
              />
            )}

            {state.type === 'Number' && (
              <Box sx={{ display: 'grid', gap: 1.5, gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' } }}>
                {mode === 'create' && (
                  <DecimalField
                    label="Initial value"
                    value={state.initialNumber}
                    onChange={(next) => setState((prev) => ({ ...prev, initialNumber: next }))}
                    size="small"
                  />
                )}
                <DecimalField
                  label="Min"
                  value={state.numberMin}
                  onChange={(next) => setState((prev) => ({ ...prev, numberMin: next }))}
                  size="small"
                />
                <DecimalField
                  label="Max"
                  value={state.numberMax}
                  onChange={(next) => setState((prev) => ({ ...prev, numberMax: next }))}
                  size="small"
                />
                <DecimalField
                  label="Step"
                  value={state.numberStep}
                  onChange={(next) => setState((prev) => ({ ...prev, numberStep: next }))}
                  size="small"
                />
                <TextField
                  label="Unit"
                  value={state.numberUnit}
                  onChange={(event) => setState((prev) => ({ ...prev, numberUnit: event.target.value }))}
                  size="small"
                  helperText="e.g. °C, %, kWh"
                />
              </Box>
            )}

            {state.type === 'Counter' && (
              <Box sx={{ display: 'grid', gap: 1.5, gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' } }}>
                {mode === 'create' && (
                  <TextField
                    label="Initial value"
                    type="number"
                    value={state.initialCounter}
                    onChange={(event) => setState((prev) => ({ ...prev, initialCounter: event.target.value }))}
                    size="small"
                    helperText="Integer"
                  />
                )}
                <TextField
                  label="Min"
                  type="number"
                  value={state.counterMin}
                  onChange={(event) => setState((prev) => ({ ...prev, counterMin: event.target.value }))}
                  size="small"
                />
                <TextField
                  label="Max"
                  type="number"
                  value={state.counterMax}
                  onChange={(event) => setState((prev) => ({ ...prev, counterMax: event.target.value }))}
                  size="small"
                />
                <TextField
                  label="Default increment"
                  type="number"
                  value={state.counterDefaultIncrement}
                  onChange={(event) =>
                    setState((prev) => ({ ...prev, counterDefaultIncrement: event.target.value }))
                  }
                  size="small"
                />
                <FormControlLabel
                  control={(
                    <Switch
                      checked={state.counterWrap}
                      onChange={(event) =>
                        setState((prev) => ({ ...prev, counterWrap: event.target.checked }))
                      }
                    />
                  )}
                  label="Wrap around at min / max"
                />
              </Box>
            )}

            {state.type === 'DateTime' && (
              <Box sx={{ display: 'grid', gap: 1.5, gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' } }}>
                {mode === 'create' && (
                  <TextField
                    label="Initial value"
                    type={state.instantPrecision === 'date' ? 'date' : 'datetime-local'}
                    value={state.initialInstant}
                    onChange={(event) => setState((prev) => ({ ...prev, initialInstant: event.target.value }))}
                    size="small"
                    error={state.initialInstant.trim() !== '' && !instantValid}
                    helperText="Stored as Unix seconds, so ${helper.name} > ${now.epoch} compares directly."
                    slotProps={{
                      inputLabel: { shrink: true },
                      htmlInput: {
                        'aria-label': 'initial instant',
                        step: state.instantPrecision === 'second' ? 1 : undefined,
                      },
                    }}
                  />
                )}
                <FormControl size="small">
                  <InputLabel id="helper-instant-precision-label">Precision</InputLabel>
                  <Select
                    labelId="helper-instant-precision-label"
                    label="Precision"
                    value={state.instantPrecision}
                    onChange={(event) =>
                      setState((prev) => ({
                        ...prev,
                        instantPrecision: event.target.value as FormState['instantPrecision'],
                      }))
                    }
                  >
                    <MenuItem value="date">Date only</MenuItem>
                    <MenuItem value="minute">Date and time</MenuItem>
                    <MenuItem value="second">Date and time, to the second</MenuItem>
                  </Select>
                </FormControl>
              </Box>
            )}

            {state.type === 'ExpressionDerived' && (
              <Stack spacing={1.5}>
                {evaluationWarning && (
                  <Alert severity="warning" data-testid="helper-evaluation-warning">
                    {evaluationWarning}
                    {initial?.lastEvaluationDetail && (
                      <Typography variant="caption" component="div" sx={{ mt: 0.5 }}>
                        {named.text(initial.lastEvaluationDetail)}
                      </Typography>
                    )}
                  </Alert>
                )}
                <Box>
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 0.5 }}>
                    Expression body
                  </Typography>
                  <ExpressionEditor
                    value={state.expressionBody}
                    onChange={(next) => setState((prev) => ({ ...prev, expressionBody: next }))}
                    schema={writableSchema}
                    contextScope="helper"
                    ariaLabel="expression body"
                    previewFn={previewHelperExpression}
                    insertables={insertables}
                  />
                  <ExpressionLegend body={state.expressionBody} names={named} />
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
                    Use Insert value, or type <code>${'{'}</code> to browse your devices, other helpers and the clock. Functions:
                    min, max, round, abs, floor, ceil, len, contains, startsWith, endsWith, toNumber, toString.
                  </Typography>
                </Box>
                <FormControl size="small" sx={{ maxWidth: 260 }} disabled={mode === 'edit' && !declaresResultType} required={mode === 'create'}>
                  <InputLabel id="helper-result-type-label">Result type</InputLabel>
                  <Select
                    labelId="helper-result-type-label"
                    label="Result type"
                    value={state.resultType}
                    onChange={(event) => setState((prev) => ({ ...prev, resultType: event.target.value }))}
                    data-testid="helper-result-type-select"
                  >
                    {state.resultType !== '' && !HELPER_RESULT_TYPES.includes(state.resultType) && (
                      <MenuItem value={state.resultType}>{state.resultType}</MenuItem>
                    )}
                    {HELPER_RESULT_TYPES.map((term) => (
                      <MenuItem key={term} value={term}>{term}</MenuItem>
                    ))}
                  </Select>
                  <FormHelperText>
                    {mode === 'edit' && !declaresResultType
                      ? 'Not changed from this dialog; the API refuses a change while a workflow depends on the current type.'
                      : 'What the expression computes. A later change is refused while a workflow depends on the current type.'}
                  </FormHelperText>
                </FormControl>
                <TextField
                  label="Evaluation debounce (ms)"
                  type="number"
                  value={state.evaluationDebounceMs}
                  onChange={(event) => setState((prev) => ({ ...prev, evaluationDebounceMs: event.target.value }))}
                  size="small"
                  sx={{ maxWidth: 220 }}
                  helperText="Minimum ms between re-evaluations (default 100)."
                  slotProps={{ htmlInput: { min: 0, step: 50 } }}
                />
                {mode === 'edit' && initial?.dependencies && initial.dependencies.length > 0 && (
                  <Box>
                    <Typography variant="caption" color="textSecondary" gutterBottom sx={{ display: 'block' }}>
                      Resolved dependencies
                    </Typography>
                    <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.5 }}>
                      {initial.dependencies.map((dep) => (
                        <Chip
                          key={dep}
                          label={named.dependency(dep)}
                          size="small"
                          variant="outlined"
                          color={dep.startsWith('helper:') ? 'primary' : 'default'}
                        />
                      ))}
                    </Box>
                  </Box>
                )}
              </Stack>
            )}

            {errorMessage ? <Alert severity="error">{named.text(errorMessage)}</Alert> : null}

            {!nameValid && state.name.length > 0 && mode === 'create' && (
              <Typography variant="caption" color="errorText">
                Name must match a-z, 0-9 and underscore only.
              </Typography>
            )}
          </Stack>
        </DialogContent>
      </DecimalGuardContext>
      <DialogActions>
        <Button onClick={onClose} disabled={isPending}>
          Cancel
        </Button>
        <Button variant="contained" onClick={handleSubmit} disabled={!canSubmit}>
          {mode === 'create' ? 'Create' : 'Save'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}
