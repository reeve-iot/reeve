import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Stepper from '@mui/material/Stepper'
import Step from '@mui/material/Step'
import StepLabel from '@mui/material/StepLabel'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import Alert from '@mui/material/Alert'
import { WORKFLOW_INPUT_NODE_ID } from '@reeve-iot/workflow-core'
import type { WorkflowDefinition } from '@reeve-iot/workflow-core'
import { apiClient } from '../../lib/api'
import type { CompilationDiagnosticResponse } from '../../contracts/generated/automations'
import type { AutomationResponse } from '../../contracts/automationContracts'
import { readWorkflowSaveRefusal } from './workflowSaveAnswer'
import { requestToRepeat } from './workflowRequest'
import { CompilationDiagnosticList } from './WorkflowSaveAnswerSummary'
import { StateChangeTriggerForm } from './StateChangeTriggerForm'
import { DeviceEventTriggerForm } from './DeviceEventTriggerForm'
import { CronTriggerForm } from './CronTriggerForm'
import { SunTriggerForm } from './SunTriggerForm'
import { CameraObjectDetectedTriggerForm } from './CameraObjectDetectedTriggerForm'
import { CameraPlateRecognizedTriggerForm } from './CameraPlateRecognizedTriggerForm'
import { CameraMotionTriggerForm } from './CameraMotionTriggerForm'
import { CameraSoundDetectedTriggerForm } from './CameraSoundDetectedTriggerForm'
import {
  CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID,
  CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID,
  CAMERA_MOTION_TRIGGER_TYPE_ID,
  CAMERA_SOUND_DETECTED_TRIGGER_TYPE_ID,
  cameraObjectDetectedConfigSchema,
  cameraPlateRecognizedConfigSchema,
  cameraMotionConfigSchema,
  cameraSoundDetectedConfigSchema,
} from './cameraTriggerConfig'
import { TokenSetValueInput } from './TokenSetValueInput'
import { useDeviceAreaLabels } from '../devices/useDeviceAreaLabels'
import { areaTextFor, VACUUM_SELECTED_AREAS_KEY } from '../devices/areaNames'
import { CapabilityKind, type CapabilityAvailability } from '../../contracts/capabilityAvailability'
import {
  expandChannelCapabilities,
  isPairedCommandKey,
  formatCanonicalToken,
  formatCanonicalUnit,
} from '../devices/controls/capabilityRendering'
import { typedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { parseTokenSetValue } from '../devices/controls/tokenSetPolicy'
import {
  SET_PROPERTY_BLOCK_ID,
  propertyArgumentOfKind,
  resolvePropertyKey,
  type PropertyArgument,
  type PropertyRef,
} from './propertyTargets'
import { DecimalField } from '../../components/DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'

function literalValueOf(argument: PropertyArgument, value: string, numberValue: number | null): boolean | number | string | string[] {
  switch (argument) {
    case 'Boolean':
      return value === 'true'
    case 'Number':
      return numberValue ?? Number.NaN
    case 'Collection<String>': {
      const tokens = parseTokenSetValue(value)
      if (tokens === null) throw new Error(`The picked token set is not a list of tokens: ${value}`)
      return tokens
    }
    case 'String':
      return value
  }
}

interface ActionConfig {
  deviceId: string
  capabilityKey: string
  kind: CapabilityKind
  value: string
  numberValue: number | null
}

function ActionConfigForm({ config, onChange, disabled }: { config: ActionConfig; onChange: (c: ActionConfig) => void; disabled?: boolean }) {
  const devicesQuery = useQuery(typedDevicesQueryOptions)

  const devices = devicesQuery.data ?? []
  const selectedDevice = devices.find((d) => d.id === config.deviceId)
  const capabilities = expandChannelCapabilities(selectedDevice?.availabilityDescriptor?.capabilities ?? []).flatMap((c) => {
    const entry = resolvePropertyKey(c.key)
    return c.controllable && !isPairedCommandKey(c.key) && entry !== null ? [{ ...c, kind: entry.kind }] : []
  })
  const selectedCapability = capabilities.find((c) => c.key === config.capabilityKey)

  const handleCapabilityChange = (key: string) => {
    const cap = capabilities.find((c) => c.key === key)
    onChange({ ...config, capabilityKey: key, kind: cap?.kind ?? CapabilityKind.Toggle, value: '', numberValue: null })
  }

  return (
    <Stack spacing={2}>
      <Typography variant="caption" sx={{ fontWeight: 600 }} color="textSecondary">
        Configure the action to execute
      </Typography>

      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2}>
        <FormControl fullWidth size="small" disabled={disabled || devicesQuery.isLoading}>
          <InputLabel id="wizard-action-device-label">Device</InputLabel>
          <Select
            labelId="wizard-action-device-label"
            id="wizard-action-device-select"
            value={config.deviceId}
            label="Device"
            onChange={(e) => onChange({ ...config, deviceId: e.target.value, capabilityKey: '', kind: CapabilityKind.Toggle, value: '', numberValue: null })}
          >
            {devices.map((d) => (
              <MenuItem key={d.id} value={d.id}>
                {d.friendlyName}
              </MenuItem>
            ))}
          </Select>
        </FormControl>

        <FormControl fullWidth size="small" disabled={disabled || !config.deviceId}>
          <InputLabel id="wizard-action-capability-label">Capability</InputLabel>
          <Select
            labelId="wizard-action-capability-label"
            id="wizard-action-capability-select"
            value={config.capabilityKey}
            label="Capability"
            onChange={(e) => handleCapabilityChange(e.target.value)}
          >
            {capabilities.map((c) => (
              <MenuItem key={c.key} value={c.key}>
                {c.label}
              </MenuItem>
            ))}
          </Select>
        </FormControl>
      </Stack>

      {selectedCapability != null && <ActionValueInput capability={selectedCapability} config={config} onChange={onChange} disabled={disabled} />}
    </Stack>
  )
}

function ActionValueInput({
  capability,
  config,
  onChange,
  disabled,
}: {
  capability: CapabilityAvailability
  config: ActionConfig
  onChange: (c: ActionConfig) => void
  disabled?: boolean
}) {
  const areaLabels = useDeviceAreaLabels(
    capability.kind === CapabilityKind.TokenSet && capability.key === VACUUM_SELECTED_AREAS_KEY && config.deviceId
      ? config.deviceId
      : null,
  )
  if (capability.kind === CapabilityKind.TokenSet) {
    return (
      <TokenSetValueInput
        value={config.value}
        offered={capability.allowedTokens}
        onChange={(next) => onChange({ ...config, value: next })}
        disabled={disabled}
        testIdPrefix="wizard-tokenset"
        labelFor={
          capability.key === VACUUM_SELECTED_AREAS_KEY
            ? (token) => areaTextFor(capability.key, token, capability.allowedTokens, areaLabels)
            : undefined
        }
      />
    )
  }

  if (capability.kind === CapabilityKind.Toggle) {
    return (
      <FormControl fullWidth size="small" disabled={disabled}>
        <InputLabel id="wizard-action-toggle-value-label">Command value</InputLabel>
        <Select
          labelId="wizard-action-toggle-value-label"
          id="wizard-action-toggle-value-select"
          value={config.value}
          label="Command value"
          onChange={(e) => onChange({ ...config, value: e.target.value })}
        >
          <MenuItem value="true">On</MenuItem>
          <MenuItem value="false">Off</MenuItem>
        </Select>
      </FormControl>
    )
  }

  if (capability.kind === CapabilityKind.Enum) {
    return (
      <FormControl fullWidth size="small" disabled={disabled}>
        <InputLabel id="wizard-action-enum-value-label">Command value</InputLabel>
        <Select
          labelId="wizard-action-enum-value-label"
          id="wizard-action-enum-value-select"
          value={config.value}
          label="Command value"
          onChange={(e) => onChange({ ...config, value: e.target.value })}
        >
          {(capability.allowedTokens ?? []).map((token) => (
            <MenuItem key={token} value={token}>
              {formatCanonicalToken(token)}
            </MenuItem>
          ))}
        </Select>
      </FormControl>
    )
  }

  if (capability.kind === CapabilityKind.Number) {
    const unit = formatCanonicalUnit(capability.unit)
    return (
      <DecimalField
        fullWidth
        size="small"
        label={`Command Value${unit ? ' (' + unit + ')' : ''}`}
        value={config.numberValue}
        onChange={(next) => onChange({ ...config, numberValue: next })}
        min={capability.min}
        max={capability.max}
        step={capability.step}
        disabled={disabled}
      />
    )
  }

  return (
    <TextField
      fullWidth
      size="small"
      label="Command value"
      value={config.value}
      onChange={(e) => onChange({ ...config, value: e.target.value })}
      disabled={disabled}
    />
  )
}

type WizardTriggerTypeId =
  | 'StateChange'
  | 'DeviceEvent'
  | 'Cron'
  | 'Sun'
  | typeof CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID
  | typeof CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID
  | typeof CAMERA_SOUND_DETECTED_TRIGGER_TYPE_ID
  | typeof CAMERA_MOTION_TRIGGER_TYPE_ID

const SCHEMA_CHECKED_TRIGGERS = new Map<WizardTriggerTypeId, { safeParse: (value: unknown) => { success: boolean } }>([
  [CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID, cameraObjectDetectedConfigSchema],
  [CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID, cameraPlateRecognizedConfigSchema],
  [CAMERA_SOUND_DETECTED_TRIGGER_TYPE_ID, cameraSoundDetectedConfigSchema],
  [CAMERA_MOTION_TRIGGER_TYPE_ID, cameraMotionConfigSchema],
])

function isParsedTriggerIncomplete(triggerTypeId: WizardTriggerTypeId, parsed: Record<string, unknown>): boolean {
  if (triggerTypeId === 'StateChange') {
    const hasCapability = Boolean(parsed.canonicalCapabilityKey)
    return !parsed.deviceId || !hasCapability || !parsed.toValue
  }
  if (triggerTypeId === 'DeviceEvent') return !parsed.deviceId
  if (triggerTypeId === 'Cron') return !parsed.cronExpression
  if (triggerTypeId === 'Sun') return !parsed.event
  const schema = SCHEMA_CHECKED_TRIGGERS.get(triggerTypeId)
  return schema === undefined ? false : !schema.safeParse(parsed).success
}

function isTriggerStepIncomplete(triggerTypeId: WizardTriggerTypeId, triggerJson: string): boolean {
  try {
    return isParsedTriggerIncomplete(triggerTypeId, JSON.parse(triggerJson) as Record<string, unknown>)
  } catch {
    return true
  }
}

function isActionStepIncomplete(actionConfig: ActionConfig): boolean {
  const valueMissing =
    actionConfig.kind === CapabilityKind.Number
      ? actionConfig.numberValue === null || Number.isNaN(actionConfig.numberValue)
      : actionConfig.value === ''
  return !actionConfig.deviceId || !actionConfig.capabilityKey || valueMissing
}

const steps = ['General', 'When (trigger)', 'Then (action)']

export function SimpleAutomationWizard({ onCancel, onSuccess }: { onCancel: () => void; onSuccess: (created: AutomationResponse) => void }) {
  const [activeStep, setActiveStep] = useState(0)

  const [name, setName] = useState('')
  const [triggerTypeId, setTriggerTypeId] = useState<WizardTriggerTypeId>('StateChange')
  const [triggerJson, setTriggerJson] = useState('{}')
  const [actionConfig, setActionConfig] = useState<ActionConfig>({ deviceId: '', capabilityKey: '', kind: CapabilityKind.Toggle, value: '', numberValue: null })
  const [error, setError] = useState<string | null>(null)
  const [notPublished, setNotPublished] = useState<{ reason: string; diagnostics: CompilationDiagnosticResponse[] } | null>(null)

  const decimalGuard = useDecimalGuard()

  const isNextDisabled = () => {
    if (decimalGuard.blocked) return true
    if (activeStep === 0) return name.trim().length === 0
    if (activeStep === 1) return isTriggerStepIncomplete(triggerTypeId, triggerJson)
    if (activeStep === 2) return isActionStepIncomplete(actionConfig)
    return false
  }

  const createWorkflowMutation = useMutation({
    mutationFn: apiClient.workflows.create,
  })

  const deleteWorkflowMutation = useMutation({
    mutationFn: apiClient.workflows.delete,
  })

  const createAutomationMutation = useMutation({
    mutationFn: apiClient.automations.create,
    onSuccess: (created) => onSuccess(created),
  })

  const discardWorkflow = (workflowId: string) =>
    deleteWorkflowMutation.mutateAsync(workflowId).then(() => true, () => false)
  const nothingCreated = (removed: boolean) =>
    removed ? 'so nothing was created' : `and removing it failed: it stays as an unpublished draft named '${name}'`

  const [finishing, setFinishing] = useState(false)
  const cancelled = useRef(false)
  const endWait = useRef<(() => void) | null>(null)
  const cancel = () => {
    cancelled.current = true
    endWait.current?.()
    onCancel()
  }
  useEffect(() => {
    cancelled.current = false
    return () => {
      cancelled.current = true
      endWait.current?.()
    }
  }, [])

  const createPublishedWorkflow = async (definitionJson: string): Promise<string | null> => {
    try {
      const answer = await createWorkflowMutation.mutateAsync({ name, definitionJson })
      if (answer.outcome === 'Published') return answer.workflow.id
      const removed = await discardWorkflow(answer.workflow.id)
      setNotPublished({
        reason: answer.outcome === 'DraftDoesNotCompile'
          ? `The workflow does not compile, ${nothingCreated(removed)}.`
          : `The workflow was not published (${answer.outcome}), ${nothingCreated(removed)}.`,
        diagnostics: answer.diagnostics,
      })
      return null
    } catch (err: unknown) {
      const refusal = readWorkflowSaveRefusal(err)
      const owed = requestToRepeat({ door: 'create' }, refusal)
      if (refusal.kind !== 'publishOwed' || owed?.door !== 'publish') throw err
      await new Promise<void>((resolve) => {
        const timer = setTimeout(resolve, (refusal.retryAfterSeconds ?? 0) * 1000)
        endWait.current = () => {
          clearTimeout(timer)
          resolve()
        }
      })
      endWait.current = null
      if (cancelled.current) {
        await discardWorkflow(owed.workflowId)
        return null
      }
      try {
        await apiClient.workflows.publish(owed.workflowId)
        if (!cancelled.current) return owed.workflowId
        await discardWorkflow(owed.workflowId)
        return null
      } catch (publishErr: unknown) {
        const publishRefusal = readWorkflowSaveRefusal(publishErr)
        const removed = await discardWorkflow(owed.workflowId)
        setNotPublished({
          reason: `The workflow could not be published, ${nothingCreated(removed)}: ${publishRefusal.detail}`,
          diagnostics: publishRefusal.kind === 'doesNotCompile' ? publishRefusal.diagnostics : [],
        })
        return null
      }
    }
  }

  const handleFinish = async () => {
    setError(null)
    setNotPublished(null)
    setFinishing(true)
    try {
      const argument = propertyArgumentOfKind(actionConfig.kind)
      if (argument === null) throw new Error(`A ${actionConfig.kind} property cannot be set by a workflow.`)
      const target: PropertyRef = { deviceId: actionConfig.deviceId, key: actionConfig.capabilityKey }

      const definition: WorkflowDefinition = {
        nodes: [
          {
            id: WORKFLOW_INPUT_NODE_ID,
            blockTypeId: 'WorkflowInput',
            position: { x: 50, y: 150 },
            configuration: {}
          },
          {
            id: 'act',
            blockTypeId: SET_PROPERTY_BLOCK_ID,
            position: { x: 300, y: 150 },
            configuration: {},
            typeArguments: { T: argument },
          },
          {
            id: 'out',
            blockTypeId: 'WorkflowOutput',
            position: { x: 550, y: 150 },
            configuration: {}
          }
        ],
        edges: [
          {
            id: 'c-in-act',
            sourceNodeId: WORKFLOW_INPUT_NODE_ID,
            targetNodeId: 'act',
            mappings: {
              Target: { type: 'literal', literalValue: target },
              Value: { type: 'literal', literalValue: literalValueOf(argument, actionConfig.value, actionConfig.numberValue) },
            },
          },
          { id: 'c-act-out', sourceNodeId: 'act', targetNodeId: 'out', mappings: {} }
        ]
      }
      const definitionJson = JSON.stringify(definition)

      const workflowId = await createPublishedWorkflow(definitionJson)
      if (workflowId === null) return

      try {
        await createAutomationMutation.mutateAsync({
          name,
          workflowId,
          triggers: [
            {
              triggerTypeId,
              configurationJson: triggerJson,
            }
          ]
        })
      } catch (automationErr: unknown) {
        await deleteWorkflowMutation.mutateAsync(workflowId).catch(() => {})
        throw automationErr
      }
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : 'An error occurred during creation.')
    } finally {
      setFinishing(false)
    }
  }

  const isPending = createWorkflowMutation.isPending || createAutomationMutation.isPending || deleteWorkflowMutation.isPending

  return (
    <DecimalGuardContext value={decimalGuard.registry}>
      <Box>
        <Typography variant="h6" sx={{ fontWeight: 700, mb: 3 }}>
          Simple automation wizard
        </Typography>

        <Stepper activeStep={activeStep} sx={{ mb: 4 }}>
          {steps.map((label) => (
            <Step key={label}>
              <StepLabel>{label}</StepLabel>
            </Step>
          ))}
        </Stepper>

        <Box sx={{ mb: 4, minHeight: 200 }}>
          {activeStep === 0 && (
            <Stack spacing={3}>
              <TextField
                label="Automation name"
                value={name}
                onChange={(e) => setName(e.target.value)}
                fullWidth
                required
                autoFocus
              />
            </Stack>
          )}

          {activeStep === 1 && (
            <Stack spacing={3}>
              <FormControl fullWidth size="small">
                <InputLabel id="wizard-trigger-type-label">Trigger type</InputLabel>
                <Select
                  labelId="wizard-trigger-type-label"
                  id="wizard-trigger-type-select"
                  value={triggerTypeId}
                  label="Trigger type"
                  onChange={(e) => {
                    setTriggerTypeId(e.target.value as WizardTriggerTypeId)
                    setTriggerJson('{}')
                  }}
                >
                  <MenuItem value="StateChange">Device state change</MenuItem>
                  <MenuItem value="DeviceEvent">Device event (button press)</MenuItem>
                  <MenuItem value="Cron">Schedule (cron)</MenuItem>
                  <MenuItem value="Sun">Sunrise / Sunset</MenuItem>
                  <MenuItem value={CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID}>Camera — object detected</MenuItem>
                  <MenuItem value={CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID}>Camera — plate recognised</MenuItem>
                  <MenuItem value={CAMERA_SOUND_DETECTED_TRIGGER_TYPE_ID}>Camera — sound detected</MenuItem>
                  <MenuItem value={CAMERA_MOTION_TRIGGER_TYPE_ID}>Camera — motion</MenuItem>
                </Select>
              </FormControl>
              {triggerTypeId === 'StateChange' && (
                <StateChangeTriggerForm
                  configurationJson={triggerJson}
                  onChange={setTriggerJson}
                />
              )}
              {triggerTypeId === 'DeviceEvent' && (
                <DeviceEventTriggerForm
                  configurationJson={triggerJson}
                  onChange={setTriggerJson}
                />
              )}
              {triggerTypeId === 'Cron' && (
                <CronTriggerForm
                  configurationJson={triggerJson}
                  onChange={setTriggerJson}
                />
              )}
              {triggerTypeId === 'Sun' && (
                <SunTriggerForm
                  configurationJson={triggerJson}
                  onChange={setTriggerJson}
                />
              )}
              {triggerTypeId === CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID && (
                <CameraObjectDetectedTriggerForm
                  configurationJson={triggerJson}
                  onChange={setTriggerJson}
                />
              )}
              {triggerTypeId === CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID && (
                <CameraPlateRecognizedTriggerForm
                  configurationJson={triggerJson}
                  onChange={setTriggerJson}
                />
              )}
              {triggerTypeId === CAMERA_SOUND_DETECTED_TRIGGER_TYPE_ID && (
                <CameraSoundDetectedTriggerForm
                  configurationJson={triggerJson}
                  onChange={setTriggerJson}
                />
              )}
              {triggerTypeId === CAMERA_MOTION_TRIGGER_TYPE_ID && (
                <CameraMotionTriggerForm
                  configurationJson={triggerJson}
                  onChange={setTriggerJson}
                />
              )}
            </Stack>
          )}

          {activeStep === 2 && (
            <ActionConfigForm
              config={actionConfig}
              onChange={setActionConfig}
            />
          )}
        </Box>

        {error && (
          <Alert severity="error" sx={{ mb: 3 }}>
            {error}
          </Alert>
        )}

        {notPublished && (
          <Alert severity="error" sx={{ mb: 3 }} data-testid="wizard-workflow-not-published">
            {notPublished.reason}
            <CompilationDiagnosticList diagnostics={notPublished.diagnostics} />
          </Alert>
        )}

        <Box sx={{ display: 'flex', justifyContent: 'space-between' }}>
          <Button onClick={cancel} disabled={isPending}>
            Cancel
          </Button>
          <Box sx={{ display: 'flex', gap: 1 }}>
            <Button
              disabled={activeStep === 0 || isPending || finishing}
              onClick={() => setActiveStep((prev) => prev - 1)}
            >
              Back
            </Button>
            {activeStep === steps.length - 1 ? (
              <Button
                variant="contained"
                onClick={handleFinish}
                disabled={isNextDisabled() || isPending || finishing}
              >
                Finish
              </Button>
            ) : (
              <Button
                variant="contained"
                onClick={() => setActiveStep((prev) => prev + 1)}
                disabled={isNextDisabled()}
              >
                Next
              </Button>
            )}
          </Box>
        </Box>
      </Box>
    </DecimalGuardContext>
  )
}
