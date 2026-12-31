import { useEffect, useMemo, useRef, useState, type ReactNode, type SyntheticEvent } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import FormControlLabel from '@mui/material/FormControlLabel'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import type {
  WorkloadNodeDevice,
  WorkloadReservedParameterDescriptor,
} from '../../../contracts/generated/workloads'
import { NetworkAttachmentPicker } from '../wizard/NetworkAttachmentPicker'
import { NetworkModeField } from '../wizard/NetworkModeField'
import type { WorkloadProviderName } from '../wizard/wizardTypes'
import { workloadQueryKeys } from '../queryKeys'
import { DevicePathField } from './DevicePathField'
import { EnumParameterField } from './EnumParameterField'
import { ParameterSectionGroup } from './ParameterSectionGroup'
import { SecretField } from '../../secrets/SecretField'
import {
  MASK_SENTINEL,
  OPERATOR_NETWORK_MODE,
  deviceSlotDeclaredName,
  expandDeviceSlots,
  groupParametersBySection,
  isPathParameter,
  isRelocateOwnedParameter,
  mergeReservedParameters,
  parseDeviceSlotsForWorkload,
  parseEditableParametersForWorkload,
  parameterRenderLayout,
  type ParsedParameter,
} from './workloadParameters'

export interface WorkloadParameterEditFormProps {
  manifestJson: string | null
  workloadId: string
  currentValues: Record<string, string>
  canApprove: boolean
  onSubmit: (parameters: Record<string, string | null>) => void
  submitting?: boolean
  saveBlocked?: boolean
  testIdSuffix?: string
  reservedParameters?: readonly WorkloadReservedParameterDescriptor[]
  provider?: WorkloadProviderName | null
  feedback?: ReactNode
  submitLabel?: string
  showDescriptions?: boolean
  formId?: string
}

function seed(parameters: ParsedParameter[], current: Record<string, string>): Record<string, string> {
  const values: Record<string, string> = {}
  for (const p of parameters) {
    if (isRelocateOwnedParameter(p)) continue
    if (Object.hasOwn(current, p.name)) {
      values[p.name] = current[p.name]
    } else if (p.widget === 'boolean') {
      values[p.name] = p.default === 'true' ? 'true' : 'false'
    } else {
      values[p.name] = p.default ?? ''
    }
  }
  return values
}

function seedReserved(
  previous: Record<string, string>,
  reserved: ParsedParameter[],
  current: Record<string, string>,
): Record<string, string> {
  const missing = reserved.filter((p) => previous[p.name] === undefined)
  if (missing.length === 0) return previous
  const next = { ...previous }
  for (const p of missing) {
    next[p.name] = current[p.name] ?? p.default ?? ''
  }
  return next
}

function deviceListOf(devices: WorkloadNodeDevice[] | null | undefined): WorkloadNodeDevice[] {
  return Array.isArray(devices) ? devices : []
}

function submittedParameters(
  parameters: ParsedParameter[],
  values: Record<string, string>,
  current: Record<string, string>,
): Record<string, string | null> {
  const map: Record<string, string | null> = {}
  for (const p of parameters) {
    if (isRelocateOwnedParameter(p)) continue
    map[p.name] = values[p.name] ?? current[p.name] ?? p.default ?? ''
  }
  return map
}

interface ParameterContext {
  reserved: ParsedParameter[]
  values: Record<string, string>
  currentValues: Record<string, string>
  storedValuesAtMount: Record<string, string>
  setValue: (name: string, value: string) => void
  provider: WorkloadProviderName | null
  nodeDevices: WorkloadNodeDevice[]
  deviceSlots: ReturnType<typeof parseDeviceSlotsForWorkload>
  showDescriptions: boolean
}

function renderParameter(p: ParsedParameter, context: ParameterContext) {
  const { reserved, values, currentValues, storedValuesAtMount, setValue, provider, nodeDevices, deviceSlots, showDescriptions } = context
  if (isRelocateOwnedParameter(p)) return <RelocateDeflect key={p.name} param={p} />
  const isReserved = reserved.includes(p)
  const value = values[p.name] ?? currentValues[p.name] ?? p.default ?? ''
  const onChange = (v: string) => setValue(p.name, v)

  if (isReserved && p.widget === 'networkAttachment') {
    return (
      <NetworkAttachmentPicker
        key={p.name}
        name={p.name}
        label={p.displayName}
        helperText={p.hint ?? undefined}
        value={value}
        onChange={onChange}
        provider={provider}
        required={p.required}
      />
    )
  }
  if (isReserved && p.widget === 'enum' && p.enumValues.length > 0) {
    return (
      <NetworkModeField
        key={p.name}
        name={p.name}
        label={p.displayName}
        options={p.enumValues}
        value={value}
        onChange={onChange}
        helperText={p.hint ?? undefined}
        required={p.required}
      />
    )
  }
  if (p.widget === 'devicePath') {
    return (
      <DevicePathField
        key={p.name}
        param={p}
        value={value}
        onChange={onChange}
        provider={provider}
        nodeDevices={nodeDevices}
        slot={deviceSlots.get(deviceSlotDeclaredName(p.name)) ?? null}
        helperText={p.hint ?? undefined}
      />
    )
  }
  return <ParameterField key={p.name} param={p} value={value} onChange={onChange}
    editing={Boolean(storedValuesAtMount[p.name])}
    description={showDescriptions ? (p.description ?? undefined) : undefined} />
}

function renderSection(
  section: ReturnType<typeof parameterRenderLayout>[number],
  index: number,
  context: ParameterContext,
) {
  const fields = section.parameters.map((p) => (
    <Stack key={p.name} spacing={1}>
      {renderParameter(p, context)}
      {section.revealedAfter.get(p.name)?.map((nested) => (
        <Box key={nested.title} sx={{ ml: 2, pl: 2, borderLeft: 1, borderColor: 'divider' }}>
          <ParameterSectionGroup title={nested.title!} divider={false}>
            {nested.parameters.map((child) => renderParameter(child, context))}
          </ParameterSectionGroup>
        </Box>
      ))}
    </Stack>
  ))
  return section.title !== null ? (
    <ParameterSectionGroup key={section.title} title={section.title} divider={index > 0}>
      {fields}
    </ParameterSectionGroup>
  ) : (
    <Stack key="" spacing={2}>
      {fields}
    </Stack>
  )
}

function submitFormProps(formId: string | undefined, blocked: boolean, submit: () => void) {
  if (formId === undefined) return {}
  return {
    component: 'form' as const,
    id: formId,
    noValidate: true,
    onSubmit: (event: SyntheticEvent) => {
      event.preventDefault()
      if (!blocked) submit()
    },
  }
}

function NetworkPostureNotice({ canApprove, suffix }: { canApprove: boolean; suffix: string }) {
  return (
    <Alert
      severity={canApprove ? 'info' : 'warning'}
      data-testid={`workload-network-posture-notice${suffix}`}
    >
      {canApprove ? (
        <>
          You have changed where this workload attaches to the network. Reeve re-checks the network
          before applying it, and the workload restarts.
        </>
      ) : (
        <>
          You have changed where this workload attaches to the network. Saving it needs the{' '}
          <strong>workloads.approve</strong> permission, which you do not have.
        </>
      )}
    </Alert>
  )
}

function PathApprovalNotice({
  approveWarning,
  canApprove,
  widenedPaths,
  suffix,
}: {
  approveWarning: boolean
  canApprove: boolean
  widenedPaths: string[]
  suffix: string
}) {
  if (approveWarning) {
    return (
      <Alert severity="warning" data-testid={`workload-param-approve-warning${suffix}`}>
        Widening a host/device path ({widenedPaths.join(', ')}) requires the{' '}
        <strong>workloads.approve</strong> permission, which you do not have. Ask an approver to make this
        change, or revert the path to its current value.
      </Alert>
    )
  }
  if (!canApprove && widenedPaths.length > 0) {
    return (
      <Alert severity="info">
        You have changed a host/device path ({widenedPaths.join(', ')}). Saving it needs the{' '}
        <strong>workloads.approve</strong> permission.
      </Alert>
    )
  }
  return null
}

function SaveButton({
  submitting,
  saveBlocked,
  label,
  suffix,
  onSave,
}: {
  submitting: boolean
  saveBlocked: boolean
  label: string
  suffix: string
  onSave: () => void
}) {
  return (
    <Box>
      <Button
        variant="contained"
        onClick={onSave}
        disabled={submitting || saveBlocked}
        title={saveBlocked ? CAPABILITY_SWITCHED_OFF_TITLE : undefined}
        data-testid={`workload-param-save${suffix}`}
      >
        {submitting ? 'Saving…' : label}
      </Button>
    </Box>
  )
}

export function WorkloadParameterEditForm({
  manifestJson,
  workloadId,
  currentValues,
  canApprove,
  onSubmit,
  submitting = false,
  saveBlocked = false,
  testIdSuffix,
  feedback,
  reservedParameters,
  provider = null,
  submitLabel = 'Save parameters',
  showDescriptions = false,
  formId,
}: WorkloadParameterEditFormProps) {
  const deviceSlots = useMemo(
    () => parseDeviceSlotsForWorkload(manifestJson, workloadId),
    [manifestJson, workloadId],
  )
  const declared = useMemo(
    () => expandDeviceSlots(parseEditableParametersForWorkload(manifestJson, workloadId), deviceSlots),
    [manifestJson, workloadId, deviceSlots],
  )

  const merged = useMemo(
    () => mergeReservedParameters(declared, reservedParameters ?? []),
    [declared, reservedParameters],
  )
  const parameters = merged.rendered

  const hasDevicePathParam = useMemo(
    () => parameters.some((p) => p.widget === 'devicePath'),
    [parameters],
  )
  const nodeInventoryQuery = useQuery({
    queryKey: workloadQueryKeys.nodeInventory(),
    queryFn: ({ signal }) => apiClient.workloads.nodeInventory(undefined, signal),
    enabled: hasDevicePathParam && provider === 'kubernetes',
    staleTime: 60_000,
    retry: false,
  })
  const nodeDevices = useMemo(
    () => deviceListOf(nodeInventoryQuery.data?.devices),
    [nodeInventoryQuery.data],
  )

  const suffix = testIdSuffix ? `-${testIdSuffix}` : ''
  const [values, setValues] = useState<Record<string, string>>(() => seed(declared, currentValues))
  const [storedValuesAtMount] = useState(() => currentValues)
  const [approveWarning, setApproveWarning] = useState(false)

  const reservedSeedKey = merged.reserved.map((p) => p.name).join(',')
  const seededReservedRef = useRef<string | null>(null)
  useEffect(() => {
    if (merged.reserved.length === 0) return
    if (seededReservedRef.current === reservedSeedKey) return
    seededReservedRef.current = reservedSeedKey
    setValues((prev) => seedReserved(prev, merged.reserved, currentValues))
    // eslint-disable-next-line react-hooks/exhaustive-deps -- seed once per reserved name set; currentValues is the mount-time snapshot.
  }, [merged.reserved, reservedSeedKey])

  const modeParam = useMemo(() => merged.reserved.find((p) => p.widget === 'enum') ?? null, [merged.reserved])
  const selectedMode = modeParam
    ? (values[modeParam.name] ?? currentValues[modeParam.name] ?? modeParam.default ?? '')
    : null
  const attachmentsVisible = modeParam === null || selectedMode === OPERATOR_NETWORK_MODE

  const visibleParameters = useMemo(
    () => parameters.filter((p) => p.widget !== 'networkAttachment' || attachmentsVisible),
    [parameters, attachmentsVisible],
  )

  const sections = useMemo(
    () => parameterRenderLayout(groupParametersBySection(visibleParameters), values),
    [visibleParameters, values],
  )

  const widenedPaths = useMemo(() => {
    return parameters
      .filter((p) => isPathParameter(p))
      .filter((p) => p.name in currentValues)
      .filter((p) => (values[p.name] ?? '') !== (currentValues[p.name] ?? ''))
      .map((p) => p.displayName)
  }, [parameters, values, currentValues])

  const networkPostureChanged = useMemo(() => {
    return merged.reserved
      .filter((p) => p.name in currentValues)
      .some((p) => (values[p.name] ?? '') !== (currentValues[p.name] ?? ''))
  }, [merged.reserved, values, currentValues])

  function setValue(name: string, value: string) {
    setApproveWarning(false)
    setValues((prev) => ({ ...prev, [name]: value }))
  }

  function handleSubmit() {
    if (!canApprove && widenedPaths.length > 0) {
      setApproveWarning(true)
      return
    }
    onSubmit(submittedParameters(parameters, values, currentValues))
  }

  const parameterContext: ParameterContext = {
    reserved: merged.reserved,
    values,
    currentValues,
    storedValuesAtMount,
    setValue,
    provider,
    nodeDevices,
    deviceSlots,
    showDescriptions,
  }

  if (parameters.length === 0) {
    return (
      <Typography variant="body2" color="textSecondary" data-testid={`workload-param-none${suffix}`}>
        No editable deployment parameters are available for this workload.
      </Typography>
    )
  }

  return (
    <Stack
      spacing={2}
      data-testid={`workload-parameter-edit-form${suffix}`}
      {...submitFormProps(formId, submitting || saveBlocked, handleSubmit)}
    >
      {sections.map((section, index) => renderSection(section, index, parameterContext))}

      {networkPostureChanged ? <NetworkPostureNotice canApprove={canApprove} suffix={suffix} /> : null}

      <PathApprovalNotice
        approveWarning={approveWarning}
        canApprove={canApprove}
        widenedPaths={widenedPaths}
        suffix={suffix}
      />

      {feedback}

      {formId === undefined ? (
        <SaveButton
          submitting={submitting}
          saveBlocked={saveBlocked}
          label={submitLabel}
          suffix={suffix}
          onSave={handleSubmit}
        />
      ) : null}
    </Stack>
  )
}

function RelocateDeflect({ param }: { param: ParsedParameter }) {
  return (
    <Alert severity="info" data-testid={`param-relocate-deflect-${param.name}`}>
      <Typography variant="body2" sx={{ fontWeight: 600 }}>
        {param.displayName}
      </Typography>
      <Typography variant="body2">
        Moving this workload to a different node is a Relocate operation, not a parameter edit — it needs the
        Relocate flow, which plans the move and warns about data bound to the current node. Use the{' '}
        <strong>Relocate</strong> action for
        this workload instead of editing it here <em>(requires the <code>workloads.approve</code> permission;
        Relocate is also Kubernetes-only)</em>.
      </Typography>
    </Alert>
  )
}

interface ParameterFieldProps {
  param: ParsedParameter
  value: string
  onChange: (value: string) => void
  editing: boolean
  description?: string
}

function ParameterField({ param, value, onChange, editing, description }: ParameterFieldProps) {
  const testId = `param-field-${param.name}`
  const label = param.displayName

  if (param.widget === 'boolean') {
    return (
      <FormControlLabel
        data-testid={testId}
        control={
          <Checkbox
            checked={value === 'true'}
            onChange={(event) => onChange(event.target.checked ? 'true' : 'false')}
          />
        }
        label={param.displayName}
      />
    )
  }

  if (param.widget === 'enum' && param.enumValues.length > 0) {
    return <EnumParameterField param={param} label={label} value={value} onChange={onChange} helperText={description} />
  }

  const isNumber = param.widget === 'integer'
  const isPassword = param.widget === 'password'
  const helperText =
    isPassword && value === MASK_SENTINEL
      ? 'Stored secret retained. Type a new value to replace it.'
        : description

  if (isPassword) {
    return <SecretField label={label} value={value} onChange={onChange} required={param.required}
      maskSentinel={MASK_SENTINEL} editing={editing} helperText={helperText}
      pinHint={param.name.toLowerCase().includes('network') ? 'Pinning a network key prevents provider rotation from orphaning secure Z-Wave nodes.' : undefined}
      pinVersion defaultPinned testId={testId} />
  }

  return (
    <TextField
      data-testid={testId}
      label={label}
      size="small"
      type={isNumber ? 'number' : 'text'}
      value={value}
      onChange={(event) => onChange(event.target.value)}
      required={param.required}
      helperText={helperText}
      fullWidth
    />
  )
}
