import { useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { useForm, useFieldArray, useFormState, useWatch } from 'react-hook-form'
import type { Control, UseFormRegister, UseFormSetValue } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import FormControl from '@mui/material/FormControl'
import FormHelperText from '@mui/material/FormHelperText'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import Paper from '@mui/material/Paper'
import Alert from '@mui/material/Alert'
import Divider from '@mui/material/Divider'
import IconButton from '@mui/material/IconButton'
import Accordion from '@mui/material/Accordion'
import AccordionSummary from '@mui/material/AccordionSummary'
import AccordionDetails from '@mui/material/AccordionDetails'
import Switch from '@mui/material/Switch'
import FormControlLabel from '@mui/material/FormControlLabel'
import Radio from '@mui/material/Radio'
import RadioGroup from '@mui/material/RadioGroup'
import DeleteIcon from '@mui/icons-material/Delete'
import AddIcon from '@mui/icons-material/Add'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { StateChangeTriggerForm } from './StateChangeTriggerForm'
import { DeviceEventTriggerForm } from './DeviceEventTriggerForm'
import { CronTriggerForm } from './CronTriggerForm'
import { GeofenceTriggerForm } from './GeofenceTriggerForm'
import { SunTriggerForm } from './SunTriggerForm'
import { WebhookTriggerForm } from './WebhookTriggerForm'
import { CameraObjectDetectedTriggerForm } from './CameraObjectDetectedTriggerForm'
import { CameraPlateRecognizedTriggerForm } from './CameraPlateRecognizedTriggerForm'
import { CameraMotionTriggerForm } from './CameraMotionTriggerForm'
import { CameraSoundDetectedTriggerForm } from './CameraSoundDetectedTriggerForm'
import {
  CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID,
  CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID,
  CAMERA_MOTION_TRIGGER_TYPE_ID,
  CAMERA_MESSAGES_WITHOUT_FIELD,
  CAMERA_SOUND_DETECTED_TRIGGER_TYPE_ID,
  cameraObjectDetectedConfigSchema,
  cameraPlateRecognizedConfigSchema,
  cameraMotionConfigSchema,
  cameraSoundDetectedConfigSchema,
} from './cameraTriggerConfig'
import { TRIGGER_TYPE_IDS_WITH_FORMS } from './triggerFormRegistry'
import { SchemaTriggerForm } from './SchemaTriggerForm'
import { initialSchemaTriggerConfigurationJson } from './schemaTriggerConfig'
import { STATE_CHANGE_FIELD_MESSAGES, stateChangeConfigError } from './stateChangeTriggerConfig'
import { type AutomationResponse, triggerMatchModeSchema } from '../../contracts/automationContracts'
import type {
  CreateAutomationRequest,
  TriggerTypeResponse,
  UpdateAutomationTriggerItem,
} from '../../contracts/generated/automations'
import { WorkflowInputParametersForm } from './WorkflowInputParametersForm'
import { sortTriggerTypes } from './triggerTypeOrder'
import { isCompletePropertyRef, propertyArgumentOfTerm } from './propertyTargets'
import { DisabledAutomationNotice } from '../alerts/DisabledAutomationNotice'
import { FindingList } from '../alerts/FindingList'
import { MissingReferenceList } from './MissingReferenceList'
import type { WorkflowParameter } from './workflow-editor/types/workflow'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'

const guidSchema = z.uuid()

const CAMERA_TRIGGER_TYPE_IDS: ReadonlySet<string> = new Set([
  CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID,
  CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID,
  CAMERA_SOUND_DETECTED_TRIGGER_TYPE_ID,
  CAMERA_MOTION_TRIGGER_TYPE_ID,
])

function isRequiredParameterMissing(param: WorkflowParameter, values: Record<string, unknown>): boolean {
  if (!param.isRequired) return false

  const value = values[param.name]
  if (propertyArgumentOfTerm(param.type) !== null) return !isCompletePropertyRef(value)

  switch (param.type.toLowerCase()) {
    case 'boolean':
      return typeof value !== 'boolean'
    case 'number':
    case 'int':
      return (
        value === undefined ||
        value === null ||
        value === '' ||
        (typeof value === 'number' && Number.isNaN(value))
      )
    default: {
      if (value === undefined || value === null) return true
      if (typeof value === 'string') {
        return value.trim() === ''
      }
      return false
    }
  }
}

function parseInputParameterValues(inputParametersJson: string | null): Record<string, unknown> {
  if (!inputParametersJson) return {}
  try {
    const parsed = JSON.parse(inputParametersJson) as unknown
    return typeof parsed === 'object' && parsed !== null ? (parsed as Record<string, unknown>) : {}
  } catch {
    return {}
  }
}

function parseConfigurationJson(configurationJson: string) {
  try {
    const parsed = JSON.parse(configurationJson) as Record<string, unknown>
    return typeof parsed === 'object' && parsed !== null ? parsed : null
  } catch {
    return null
  }
}

const geofenceTriggerConfigSchema = z.looseObject({
  geofenceId: z.string().trim().optional().refine((value) => !value || guidSchema.safeParse(value).success, {
    message: 'Geofence must be a valid ID',
  }),
  userId: z.string().trim().optional().refine((value) => !value || guidSchema.safeParse(value).success, {
    message: 'User ID must be a valid ID',
  }),
})

const triggerSchema = z.object({
  triggerId: z.string().nullable().optional(),
  triggerTypeId: z.string().min(1, 'Trigger type is required'),
  configurationJson: z.string(),
})

const CAMERA_CONFIG_SCHEMAS: Partial<Record<string, z.ZodType>> = {
  [CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID]: cameraObjectDetectedConfigSchema,
  [CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID]: cameraPlateRecognizedConfigSchema,
  [CAMERA_SOUND_DETECTED_TRIGGER_TYPE_ID]: cameraSoundDetectedConfigSchema,
  [CAMERA_MOTION_TRIGGER_TYPE_ID]: cameraMotionConfigSchema,
}

const automationSchema = z.object({
  name: z.string().min(1, 'Name is required'),
  description: z.string().nullable(),
  folderId: z.string().nullable().optional(),
  workflowId: z.string().min(1, 'Workflow is required'),
  inputParametersJson: z.string().nullable(),
  triggers: z.array(triggerSchema),
  triggerMatchMode: triggerMatchModeSchema,
}).superRefine((value, context) => {
  value.triggers.forEach((trigger, index) => {
    const isGeofence =
      trigger.triggerTypeId === 'GeofenceEnter' || trigger.triggerTypeId === 'GeofenceLeave'
    const isStateChange = trigger.triggerTypeId === 'StateChange'
    const cameraSchema = CAMERA_CONFIG_SCHEMAS[trigger.triggerTypeId]

    if (!isGeofence && !isStateChange && !cameraSchema) {
      return
    }

    const parsedConfig = parseConfigurationJson(trigger.configurationJson)
    if (!parsedConfig) {
      context.addIssue({
        code: 'custom',
        path: ['triggers', index, 'configurationJson'],
        message: 'Trigger configuration must be valid JSON',
      })
      return
    }

    if (isStateChange) {
      const configError = stateChangeConfigError(parsedConfig)
      if (configError) {
        context.addIssue({
          code: 'custom',
          path: ['triggers', index, 'configurationJson'],
          message: configError,
        })
      }
      return
    }

    const schema = cameraSchema ?? geofenceTriggerConfigSchema
    const fallbackMessage = isGeofence
      ? 'Invalid geofence trigger configuration'
      : 'Invalid camera trigger configuration'

    const validationResult = schema.safeParse(parsedConfig)
    if (!validationResult.success) {
      context.addIssue({
        code: 'custom',
        path: ['triggers', index, 'configurationJson'],
        message: validationResult.error.issues[0]?.message ?? fallbackMessage,
      })
    }
  })
})

type AutomationFormData = z.infer<typeof automationSchema>

export type AutomationFormSubmit = Omit<CreateAutomationRequest, 'triggers'> & {
  triggers: UpdateAutomationTriggerItem[]
}

interface AutomationFormProps {
  existingAutomation?: AutomationResponse
  isPending: boolean
  onCancel: () => void
  onSubmit: (data: AutomationFormSubmit) => void
  onDebugToggle?: (isDebugMode: boolean) => void
  isDebugPending?: boolean
}

function TriggerItem({
  index,
  control,
  register,
  setValue,
  remove,
  triggerTypes,
  isPending,
  errorMessage,
}: {
  index: number,
  control: Control<AutomationFormData>,
  register: UseFormRegister<AutomationFormData>,
  setValue: UseFormSetValue<AutomationFormData>,
  remove: (index: number) => void,
  triggerTypes: TriggerTypeResponse[],
  isPending: boolean
  errorMessage?: string
}) {
  const triggerTypeId = useWatch({
    control,
    name: `triggers.${index}.triggerTypeId`
  })

  const configurationJson = useWatch({
    control,
    name: `triggers.${index}.configurationJson`
  })

  const triggerId = useWatch({
    control,
    name: `triggers.${index}.triggerId`
  })

  const [loadedTriggerTypeId] = useState(triggerTypeId)
  const hasHandWrittenForm = TRIGGER_TYPE_IDS_WITH_FORMS.has(triggerTypeId ?? '')
  const schemaFields = triggerTypeId && !hasHandWrittenForm
    ? triggerTypes.find((t) => t.triggerTypeId === triggerTypeId)?.configurationSchema ?? []
    : []

  const initialConfigurationJsonFor = (nextTriggerTypeId: string) => {
    if (TRIGGER_TYPE_IDS_WITH_FORMS.has(nextTriggerTypeId)) return '{}'
    const fields = triggerTypes.find((t) => t.triggerTypeId === nextTriggerTypeId)?.configurationSchema ?? []
    return initialSchemaTriggerConfigurationJson(fields)
  }

  const { isSubmitted, submitCount } = useFormState({ control })
  const validateAfterSubmit = { shouldValidate: isSubmitted }

  const isCameraTrigger = CAMERA_TRIGGER_TYPE_IDS.has(triggerTypeId ?? '')
  const shownOnField = errorMessage !== undefined && (
    isCameraTrigger
      ? !CAMERA_MESSAGES_WITHOUT_FIELD.has(errorMessage)
      : triggerTypeId === 'StateChange' && STATE_CHANGE_FIELD_MESSAGES.has(errorMessage)
  )
  const bottomError = shownOnField ? undefined : errorMessage

  return (
    <Paper variant="outlined" sx={{ p: 2, borderRadius: 1.5 }}>
      <Stack spacing={2}>
        <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
          <FormControl sx={{ minWidth: 200 }} size="small" required disabled={isPending}>
            <InputLabel>Trigger type</InputLabel>
            <Select
              {...register(`triggers.${index}.triggerTypeId`)}
              label="Trigger type"
              value={triggerTypeId || ''}
              onChange={(e) => {
                setValue(`triggers.${index}.triggerTypeId`, e.target.value)
                setValue(`triggers.${index}.configurationJson`, initialConfigurationJsonFor(e.target.value))
              }}
            >
              {triggerTypes.map((t) => (
                <MenuItem key={t.triggerTypeId} value={t.triggerTypeId}>
                  {t.displayName}
                </MenuItem>
              ))}
            </Select>
          </FormControl>
          <IconButton size="small" color="error" onClick={() => remove(index)} disabled={isPending}>
            <DeleteIcon fontSize="small" />
          </IconButton>
        </Box>

        {triggerTypeId === 'StateChange' && (
          <StateChangeTriggerForm
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json, validateAfterSubmit)}
            disabled={isPending}
            submitCount={submitCount}
          />
        )}

        {triggerTypeId === 'DeviceEvent' && (
          <DeviceEventTriggerForm
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json)}
            disabled={isPending}
          />
        )}

        {triggerTypeId === 'Cron' && (
          <CronTriggerForm
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json)}
            disabled={isPending}
          />
        )}

        {(triggerTypeId === 'GeofenceEnter' || triggerTypeId === 'GeofenceLeave') && (
          <GeofenceTriggerForm
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json, { shouldValidate: true })}
            disabled={isPending}
          />
        )}

        {triggerTypeId === 'Sun' && (
          <SunTriggerForm
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json)}
            disabled={isPending}
          />
        )}

        {triggerTypeId === 'Webhook' && (
          <WebhookTriggerForm
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json)}
            disabled={isPending}
          />
        )}

        {triggerTypeId === CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID && (
          <CameraObjectDetectedTriggerForm
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json, validateAfterSubmit)}
            disabled={isPending}
          />
        )}

        {triggerTypeId === CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID && (
          <CameraPlateRecognizedTriggerForm
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json, validateAfterSubmit)}
            disabled={isPending}
          />
        )}

        {triggerTypeId === CAMERA_SOUND_DETECTED_TRIGGER_TYPE_ID && (
          <CameraSoundDetectedTriggerForm
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json, validateAfterSubmit)}
            disabled={isPending}
          />
        )}

        {triggerTypeId === CAMERA_MOTION_TRIGGER_TYPE_ID && (
          <CameraMotionTriggerForm
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json, validateAfterSubmit)}
            disabled={isPending}
          />
        )}

        {schemaFields.length > 0 && (
          <SchemaTriggerForm
            key={triggerTypeId}
            fields={schemaFields}
            configurationJson={configurationJson || '{}'}
            onChange={(json) => setValue(`triggers.${index}.configurationJson`, json)}
            disabled={isPending}
            isEditingExisting={Boolean(triggerId) && triggerTypeId === loadedTriggerTypeId}
          />
        )}

        {bottomError ? (
          <Typography variant="caption" color="errorText">
            {bottomError}
          </Typography>
        ) : null}

        {triggerTypeId && !hasHandWrittenForm && schemaFields.length === 0 && (
          <Typography variant="caption" color="textSecondary">
            This trigger type has no settings to configure.
          </Typography>
        )}
      </Stack>
    </Paper>
  )
}

export function AutomationForm({
  existingAutomation,
  isPending,
  onCancel,
  onSubmit,
  onDebugToggle,
  isDebugPending
}: AutomationFormProps) {
  const workflowsQuery = useQuery({
    queryKey: queryKeys.workflows,
    queryFn: ({ signal }) => apiClient.workflows.list(signal),
  })

  const foldersQuery = useQuery({
    queryKey: queryKeys.automationFolders,
    queryFn: ({ signal }) => apiClient.automationFolders.list(signal),
  })

  const triggerTypesQuery = useQuery({
    queryKey: queryKeys.triggerTypes,
    queryFn: ({ signal }) => apiClient.triggerTypes.list(signal),
  })

  const {
    register,
    control,
    handleSubmit,
    setValue,
    formState: { errors },
  } = useForm<AutomationFormData>({
    resolver: zodResolver(automationSchema),
    defaultValues: {
      name: existingAutomation?.name ?? '',
      description: existingAutomation?.description ?? '',
      folderId: existingAutomation?.folderId ?? null,
      workflowId: existingAutomation?.workflowId ?? '',
      inputParametersJson: existingAutomation?.inputParametersJson ?? null,
      triggers: existingAutomation?.triggers.map(t => ({
        triggerId: t.id,
        triggerTypeId: t.triggerTypeId,
        configurationJson: t.configurationJson,
      })) ?? [],
      triggerMatchMode: existingAutomation?.triggerMatchMode ?? 'Any',
    },
  })

  const workflowId = useWatch({ control, name: 'workflowId' })
  const triggerMatchMode = useWatch({ control, name: 'triggerMatchMode' })
  const inputParametersJson = useWatch({ control, name: 'inputParametersJson' })

  const [declaredParameters, setDeclaredParameters] = useState<WorkflowParameter[]>([])
  const [requiredParametersError, setRequiredParametersError] = useState<string | null>(null)

  const [lastWorkflowId, setLastWorkflowId] = useState(workflowId)
  if (workflowId !== lastWorkflowId) {
    setLastWorkflowId(workflowId)
    setDeclaredParameters([])
    setRequiredParametersError(null)
  }

  const { fields, append, remove } = useFieldArray({
    control,
    name: 'triggers',
  })

  const workflows = workflowsQuery.data ?? []
  const triggerTypes = useMemo(() => sortTriggerTypes(triggerTypesQuery.data ?? []), [triggerTypesQuery.data])
  const decimalGuard = useDecimalGuard()
  const folders = foldersQuery.data ?? []

  const selectedWorkflow = workflows.find((w) => w.id === workflowId)

  const onFormSubmit = (data: AutomationFormData) => {
    if (decimalGuard.blocked) return
    if (selectedWorkflow?.hasInputParameters) {
      if (declaredParameters.length === 0) {
        setRequiredParametersError('Workflow parameters are still loading. Please wait a moment and try again.')
        return
      }

      const values = parseInputParameterValues(data.inputParametersJson)
      const unreadable = declaredParameters.filter((param) => propertyArgumentOfTerm(param.type) !== null
        && values[param.name] !== undefined && !isCompletePropertyRef(values[param.name]))
      if (unreadable.length > 0) {
        const names = unreadable.map((param) => param.displayName || param.name).join(', ')
        setRequiredParametersError(`Pick a device and a property, or none, for the workflow ${unreadable.length === 1 ? 'parameter' : 'parameters'}: ${names}.`)
        return
      }
      const missing = declaredParameters.filter((param) => isRequiredParameterMissing(param, values))
      if (missing.length > 0) {
        const names = missing.map((param) => param.displayName || param.name).join(', ')
        setRequiredParametersError(`Please provide a value for the required workflow ${missing.length === 1 ? 'parameter' : 'parameters'}: ${names}.`)
        return
      }
    }

    setRequiredParametersError(null)

    onSubmit({
      name: data.name,
      description: data.description,
      folderId: data.folderId || null,
      workflowId: data.workflowId,
      inputParametersJson: data.inputParametersJson,
      triggers: data.triggers.map(({ triggerId, ...trigger }) =>
        triggerId ? { id: triggerId, ...trigger } : trigger,
      ),
      triggerMatchMode: data.triggerMatchMode,
    })
  }

  const disabledWithReason = !!existingAutomation && !existingAutomation.isEnabled && (existingAutomation.disabledReason !== null || existingAutomation.modelDisabled)
  const findingTotal = (existingAutomation?.modelFindingCount ?? 0) + (existingAutomation?.modelWarningCount ?? 0)
  const missingReferences = existingAutomation?.missingReferences ?? []
  const removedInputDeviceIds = new Set(missingReferences
    .filter((reference) => reference.kind === 'device' && reference.location.startsWith('input:'))
    .map((reference) => reference.targetId))

  return (
    <DecimalGuardContext value={decimalGuard.registry}>
      <Box component="form" onSubmit={handleSubmit(onFormSubmit)} noValidate data-testid="automation-form">
        <Stack spacing={3}>
          {existingAutomation && (disabledWithReason || findingTotal > 0 || missingReferences.length > 0) && (
            <Stack spacing={1} data-testid="automation-model-findings">
              {disabledWithReason && (
                <DisabledAutomationNotice
                  automationId={existingAutomation.id}
                  reason={existingAutomation.disabledReason}
                  detail={existingAutomation.disabledDetail}
                  modelBlocked={existingAutomation.modelDisabled}
                  repairable={existingAutomation.repairable}
                />
              )}
              {missingReferences.length > 0 && (
                <MissingReferenceList
                  references={missingReferences}
                  triggerIds={existingAutomation.triggers.map((trigger) => trigger.id)}
                  inputLabels={Object.fromEntries(declaredParameters.map((parameter) => [parameter.name, parameter.displayName]))}
                  workflowId={existingAutomation.workflowId}
                />
              )}
              {findingTotal > 0 && (
                <FindingList
                  source={{ objectType: 'automation', objectId: existingAutomation.id }}
                  headingLevel={4}
                />
              )}
            </Stack>
          )}
          <Stack direction="row" spacing={2}>
            <TextField
              {...register('name')}
              label="Name"
              fullWidth
              required
              error={!!errors.name}
              helperText={errors.name?.message}
              disabled={isPending}
            />

            <FormControl sx={{ minWidth: 200 }} disabled={isPending}>
              <InputLabel>Folder</InputLabel>
              <Select
                {...register('folderId')}
                label="Folder"
                defaultValue={existingAutomation?.folderId ?? ''}
              >
                <MenuItem value="">
                  <em>None</em>
                </MenuItem>
                {folders.map((f) => (
                  <MenuItem key={f.id} value={f.id}>
                    {f.name}
                  </MenuItem>
                ))}
              </Select>
            </FormControl>
          </Stack>

          <TextField
            {...register('description')}
            label="Description"
            fullWidth
            multiline
            rows={2}
            disabled={isPending}
          />

          <FormControl fullWidth required error={!!errors.workflowId} disabled={isPending}>
            <InputLabel>Workflow</InputLabel>
            <Select
              {...register('workflowId')}
              label="Workflow"
              defaultValue={existingAutomation?.workflowId ?? ''}
            >
              {workflows.map((w) => (
                <MenuItem key={w.id} value={w.id}>
                  {w.name}
                </MenuItem>
              ))}
            </Select>
            {errors.workflowId && <FormHelperText>{errors.workflowId.message}</FormHelperText>}
          </FormControl>

          {selectedWorkflow?.hasUnpublishedChanges && (
            <Alert severity="warning" data-testid="automation-workflow-unpublished-warning">
              This workflow has unpublished changes. This automation will run the published version, not the current draft.
            </Alert>
          )}

          {selectedWorkflow?.hasInputParameters && (
            <Box>
              <WorkflowInputParametersForm
                workflowId={workflowId}
                inputParametersJson={inputParametersJson}
                onChange={(json) => setValue('inputParametersJson', json)}
                onParametersChange={setDeclaredParameters}
                removedDeviceIds={removedInputDeviceIds}
                disabled={isPending}
              />
              {requiredParametersError && (
                <FormHelperText error data-testid="automation-required-parameters-error" sx={{ mt: 1 }}>
                  {requiredParametersError}
                </FormHelperText>
              )}
            </Box>
          )}

          <Divider />

          <Box>
            <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', mb: 2 }}>
              <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
                Triggers
              </Typography>
              <Button
                size="small"
                startIcon={<AddIcon />}
                onClick={() => append({ triggerTypeId: '', configurationJson: '{}' })}
                disabled={isPending}
                data-testid="add-trigger-button"
              >
                Add trigger
              </Button>
            </Box>

            {(fields.length >= 1 || triggerMatchMode === 'All') && (
              <Box sx={{ mb: 2 }}>
                <RadioGroup
                  value={triggerMatchMode ?? 'Any'}
                  onChange={(e) => setValue('triggerMatchMode', e.target.value === 'All' ? 'All' : 'Any')}
                  data-testid="trigger-match-mode"
                >
                  <FormControlLabel
                    value="Any"
                    disabled={isPending}
                    control={<Radio size="small" />}
                    label="Run when any trigger fires"
                  />
                  <FormControlLabel
                    value="All"
                    disabled={isPending}
                    control={<Radio size="small" />}
                    label="Run only when all of them hold at the same time"
                  />
                </RadioGroup>
                <FormHelperText>
                  {triggerMatchMode === 'All'
                    ? 'A change to any trigger re-checks the others, so "inside below 20 and outside below 10" fires whichever one crosses last. At most one trigger may be an event (a button press, a webhook, a schedule) — two events never happen at the same moment.'
                    : 'Whichever trigger fires, the automation runs.'}
                  {fields.length < 2 && ' With one trigger both choices behave the same — add a second trigger to combine them.'}
                </FormHelperText>
              </Box>
            )}

            <Stack spacing={2}>
              {fields.map((field, index) => (
                <TriggerItem
                  key={field.id}
                  index={index}
                  control={control}
                  register={register}
                  setValue={setValue}
                  remove={remove}
                  triggerTypes={triggerTypes}
                  isPending={isPending}
                  errorMessage={errors.triggers?.[index]?.configurationJson?.message}
                />
              ))}
            </Stack>
            {errors.triggers && <FormHelperText error>{errors.triggers.message}</FormHelperText>}
          </Box>

          {existingAutomation && onDebugToggle && (
            <Accordion variant="outlined" sx={{ borderRadius: 1, '&:before': { display: 'none' } }}>
              <AccordionSummary expandIcon={<ExpandMoreIcon />}>
                <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>Developer options</Typography>
              </AccordionSummary>
              <AccordionDetails>
                <FormControlLabel
                  control={
                    <Switch
                      checked={existingAutomation.isDebugMode}
                      onChange={(e) => onDebugToggle(e.target.checked)}
                      disabled={isDebugPending}
                      size="small"
                    />
                  }
                  label={
                    <Box>
                      <Typography variant="body2">Debug mode</Typography>
                      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                        Log all trigger evaluations to audit log
                      </Typography>
                    </Box>
                  }
                />
              </AccordionDetails>
            </Accordion>
          )}

          <Box sx={{ display: 'flex', gap: 2, justifyContent: 'flex-end', mt: 2 }}>
            <Button onClick={onCancel} disabled={isPending} data-testid="automation-form-cancel">
              Cancel
            </Button>
            <Button type="submit" variant="contained" disabled={isPending || decimalGuard.blocked} data-testid="automation-form-submit">
              {existingAutomation ? 'Update automation' : 'Create automation'}
            </Button>
          </Box>
        </Stack>
      </Box>
    </DecimalGuardContext>
  )
}
