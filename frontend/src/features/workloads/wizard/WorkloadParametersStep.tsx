import { useEffect, useMemo, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Checkbox from '@mui/material/Checkbox'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'
import MenuItem from '@mui/material/MenuItem'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { DevicePathField } from '../deployment/DevicePathField'
import { EnumParameterField } from '../deployment/EnumParameterField'
import type {
  WorkloadNodeDevice,
  WorkloadReservedParameterDescriptor,
} from '../../../contracts/generated/workloads'
import {
  OPERATOR_NETWORK_MODE,
  type DeviceSlot,
  type ParsedParameter,
  deviceSlotDeclaredName,
  deviceSlotKeys,
  expandDeviceSlots,
  groupParametersBySection,
  mergeReservedParameters,
  parseDeploymentParameters,
  parameterRenderLayout,
  parseDeviceSlots,
} from '../deployment/workloadParameters'
import { ParameterSectionGroup } from '../deployment/ParameterSectionGroup'
import { workloadQueryKeys } from '../queryKeys'
import { NetworkAttachmentPicker } from './NetworkAttachmentPicker'
import { NetworkModeField } from './NetworkModeField'
import { SecretField } from '../../secrets/SecretField'
import { WorkloadRetainedRestore } from './WorkloadRetainedRestore'
import type { WorkloadProviderName, WorkloadWizardStepProps } from './wizardTypes'

function seedFromDefaults(parameters: ParsedParameter[]): Record<string, string> {
  const seed: Record<string, string> = {}
  for (const p of parameters) {
    if (p.widget === 'boolean') {
      seed[p.name] = p.default === 'true' ? 'true' : 'false'
    } else {
      seed[p.name] = p.default ?? ''
    }
  }
  return seed
}

function isRequiredSatisfied(p: ParsedParameter, value: string | null | undefined): boolean {
  if (p.widget === 'storageClass') return true
  if (value === undefined || value === null || value.trim().length === 0) return false
  if (p.widget === 'enum' && p.enumValues.length > 0) return p.enumValues.includes(value)
  return true
}

function isSlotSatisfied(
  param: ParsedParameter,
  slots: ReadonlyMap<string, DeviceSlot>,
  values: Record<string, string | null>,
): boolean {
  const slot = slots.get(deviceSlotDeclaredName(param.name))
  if (!slot || slot.maxCount <= 1) return isRequiredSatisfied(param, values[param.name])
  return deviceSlotKeys(slot).some((key) => isRequiredSatisfied(param, values[key]))
}

function widgetHint(p: ParsedParameter): string | undefined {
  const parts: string[] = []
  switch (p.widget) {
    case 'devicePath':
      parts.push('A stable device path under /dev/serial/by-id/ — pick a discovered device above, or enter one.')
      break
    case 'nodeSelector':
      parts.push(
        'Node labels as key=value, separated by commas (e.g. intel.feature.node.kubernetes.io/gpu=true).',
      )
      break
    case 'networkInterface':
      parts.push('A host network interface name (e.g. eth0).')
      break
    case 'storageSize':
      parts.push('A size with units (e.g. 256Mi, 2Gi).')
      break
    case 'storageClass':
      parts.push('A Kubernetes StorageClass name (blank = the cluster default).')
      break
    case 'networkAttachment':
      parts.push('Pick one or more networks. The order matters — the first is the one routing prefers.')
      break
    default:
      break
  }
  if (p.hint) parts.push(p.hint)
  if (p.description) parts.push(p.description)
  return parts.length > 0 ? parts.join(' ') : undefined
}

export function WorkloadParametersStep({
  target,
  state,
  patch,
  onValidityChange,
}: WorkloadWizardStepProps) {
  const parameters = useMemo(() => parseDeploymentParameters(target.manifestJson), [target.manifestJson])
  const [storedParametersAtMount] = useState(() => state.parameters)
  const deviceSlots = useMemo(() => parseDeviceSlots(target.manifestJson), [target.manifestJson])

  const provider = state.provider
  const consentBody = useMemo(
    () => ({
      repositoryId: target.repositoryId,
      version: target.version,
      ...(provider !== null ? { provider } : {}),
    }),
    [target.repositoryId, target.version, provider],
  )
  const reservedQuery = useQuery({
    queryKey: [
      ...workloadQueryKeys.installPreview,
      'reserved-parameters',
      target.repositoryId,
      target.version,
      provider ?? 'no-provider',
    ],
    queryFn: ({ signal }) => apiClient.workloads.installPreview.consent(consentBody, signal),
    retry: false,
    staleTime: 60_000,
  })

  const reservedDescriptors = useMemo<WorkloadReservedParameterDescriptor[]>(() => {
    const workloads = reservedQuery.data?.workloads
    if (!Array.isArray(workloads)) return []
    return workloads.flatMap((w) => (Array.isArray(w.reservedParameters) ? w.reservedParameters : []))
  }, [reservedQuery.data])

  const merged = useMemo(
    () => mergeReservedParameters(parameters, reservedDescriptors),
    [parameters, reservedDescriptors],
  )

  const modeParam = useMemo(() => merged.reserved.find((p) => p.widget === 'enum') ?? null, [merged.reserved])
  const selectedMode = modeParam
    ? (state.parameters[modeParam.name] ?? modeParam.default ?? '')
    : null
  const attachmentsVisible = modeParam === null || selectedMode === OPERATOR_NETWORK_MODE

  const visibleParameters = useMemo(
    () =>
      expandDeviceSlots(merged.rendered, deviceSlots).filter(
        (p) => p.widget !== 'networkAttachment' || attachmentsVisible,
      ),
    [merged.rendered, attachmentsVisible, deviceSlots],
  )

  const sections = useMemo(
    () => parameterRenderLayout(groupParametersBySection(visibleParameters), state.parameters),
    [visibleParameters, state.parameters],
  )

  const hasStorageClassParam = useMemo(
    () => parameters.some((p) => p.widget === 'storageClass'),
    [parameters],
  )
  const probeProvider = state.provider
  const storageClassProbe = useQuery({
    queryKey: ['workloads', 'orchestrator-probe', probeProvider ?? 'effective'],
    queryFn: () =>
      apiClient.workloads.orchestratorSettings.test(
        probeProvider === 'kubernetes' ? { provider: probeProvider } : undefined,
      ),
    enabled: hasStorageClassParam && (probeProvider === null || probeProvider === 'kubernetes'),
    staleTime: 60_000,
    retry: false,
  })
  const storageClasses = useMemo(() => {
    const list = storageClassProbe.data?.storageClasses
    return Array.isArray(list) ? list.filter((s): s is string => typeof s === 'string' && s.length > 0) : []
  }, [storageClassProbe.data])

  const hasDevicePathParam = useMemo(
    () => parameters.some((p) => p.widget === 'devicePath'),
    [parameters],
  )
  const nodeInventoryQuery = useQuery({
    queryKey: workloadQueryKeys.nodeInventory(),
    queryFn: ({ signal }) => apiClient.workloads.nodeInventory(undefined, signal),
    enabled: hasDevicePathParam && probeProvider === 'kubernetes',
    staleTime: 60_000,
    retry: false,
  })
  const nodeDevices = useMemo<WorkloadNodeDevice[]>(() => {
    const list = nodeInventoryQuery.data?.devices
    return Array.isArray(list) ? list : []
  }, [nodeInventoryQuery.data])

  const seededKeyRef = useRef<string | null>(null)
  useEffect(() => {
    const key = target.seedKey ?? target.manifestJson ?? ''
    if (seededKeyRef.current === key) return
    seededKeyRef.current = key
    const declared = expandDeviceSlots(parameters, deviceSlots)
    if (declared.length === 0) return
    const seed = seedFromDefaults(declared)
    const merged: Record<string, string | null> = { ...seed }
    for (const [k, v] of Object.entries(state.parameters)) {
      if (k in merged) merged[k] = v
    }
    patch({ parameters: merged })
    // eslint-disable-next-line react-hooks/exhaustive-deps -- seed once per target; state/patch are stable refs from the shell.
  }, [target.seedKey, target.manifestJson, parameters])

  const seededReservedRef = useRef<string | null>(null)
  useEffect(() => {
    if (merged.reserved.length === 0) return
    const key = target.seedKey ?? target.manifestJson ?? ''
    if (seededReservedRef.current === key) return
    seededReservedRef.current = key
    const next: Record<string, string | null> = { ...state.parameters }
    let changed = false
    for (const p of merged.reserved) {
      const current = next[p.name]
      if (current !== undefined && current !== null) continue
      next[p.name] = p.default ?? ''
      changed = true
    }
    if (changed) patch({ parameters: next })
    // eslint-disable-next-line react-hooks/exhaustive-deps -- seed once per target; state/patch are stable refs from the shell.
  }, [merged.reserved, target.seedKey, target.manifestJson])

  const requiredUnmet = useMemo(() => {
    return sections
      .flatMap((section) => section.parameters)
      .filter((p) => p.required && p.widget !== 'boolean')
      .filter((p) => !isSlotSatisfied(p, deviceSlots, state.parameters))
      .map((p) => p.displayName)
  }, [sections, state.parameters, deviceSlots])

  useEffect(() => {
    onValidityChange({
      canAdvance: requiredUnmet.length === 0,
      blockingReason:
        requiredUnmet.length > 0 ? `Fill in the required parameters: ${requiredUnmet.join(', ')}.` : undefined,
    })
    // eslint-disable-next-line react-hooks/exhaustive-deps -- onValidityChange is a stable ref from the shell.
  }, [requiredUnmet])

  function setValue(name: string, value: string) {
    patch({ parameters: { ...state.parameters, [name]: value } })
  }

  function setterFor(name: string) {
    return (value: string) => setValue(name, value)
  }

  function valueOf(p: ParsedParameter): string {
    const v = state.parameters[p.name]
    if (v !== undefined && v !== null) return v
    if (p.widget === 'boolean') return p.default === 'true' ? 'true' : 'false'
    return p.default ?? ''
  }

  return (
    <Stack spacing={3}>
      {visibleParameters.length > 0 ? (
        <Stack spacing={2} data-testid="workload-parameters-form">
          <Typography variant="subtitle2" color="textSecondary">
            Parameters
          </Typography>
          {sections.map((section, index) => {
            const fields = section.parameters.map((p) => (
              <Stack key={p.name} spacing={1}>
                <ParameterField
                  param={p}
                  value={valueOf(p)}
                  editing={Boolean(storedParametersAtMount?.[p.name])}
                  onChange={(v) => setValue(p.name, v)}
                  storageClasses={storageClasses}
                  provider={state.provider}
                  nodeDevices={nodeDevices}
                  slot={deviceSlots.get(deviceSlotDeclaredName(p.name)) ?? null}
                  segmented={p === modeParam}
                />
                {section.revealedAfter.get(p.name)?.map((nested) => (
                  <Box key={nested.title} sx={{ ml: 2, pl: 2, borderLeft: 1, borderColor: 'divider' }}>
                    <ParameterSectionGroup title={nested.title!} divider={false}>
                      {nested.parameters.map((child) => (
                        <ParameterField
                          key={child.name}
                          param={child}
                          value={valueOf(child)}
                          editing={Boolean(storedParametersAtMount?.[child.name])}
                          onChange={setterFor(child.name)}
                          storageClasses={storageClasses}
                          provider={state.provider}
                          nodeDevices={nodeDevices}
                          slot={deviceSlots.get(deviceSlotDeclaredName(child.name)) ?? null}
                          segmented={child === modeParam}
                        />
                      ))}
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
          })}
        </Stack>
      ) : (
        <Typography variant="body2" color="textSecondary" data-testid="workload-parameters-none">
          This deployment declares no install-time parameters.
        </Typography>
      )}

      <Divider />

      <WorkloadRetainedRestore moduleId={target.moduleId} state={state} patch={patch} />
    </Stack>
  )
}

interface ParameterFieldProps {
  param: ParsedParameter
  value: string
  editing: boolean
  onChange: (value: string) => void
  storageClasses: string[]
  provider: WorkloadProviderName | null
  nodeDevices: WorkloadNodeDevice[]
  slot: DeviceSlot | null
  segmented?: boolean
}

function booleanField(
  param: ParsedParameter,
  value: string,
  onChange: (value: string) => void,
  testId: string,
  helperText: ReturnType<typeof widgetHint>,
) {
  return (
    <FormControlLabel
      data-testid={testId}
      control={
        <Checkbox
          checked={value === 'true'}
          onChange={(event) => onChange(event.target.checked ? 'true' : 'false')}
        />
      }
      label={
        <Box>
          <Typography variant="body2">{param.displayName}</Typography>
          {helperText ? (
            <Typography variant="caption" color="textSecondary">
              {helperText}
            </Typography>
          ) : null}
        </Box>
      }
    />
  )
}

function storageClassField(
  param: ParsedParameter,
  value: string,
  onChange: (value: string) => void,
  storageClasses: string[],
  testId: string,
  label: string,
  helperText: ReturnType<typeof widgetHint>,
) {
  const options =
    value.length > 0 && !storageClasses.includes(value) ? [value, ...storageClasses] : storageClasses
  return (
    <TextField
      data-testid={testId}
      select
      label={label}
      size="small"
      value={value}
      onChange={(event) => onChange(event.target.value)}
      required={param.required}
      helperText={helperText}
      slotProps={{ inputLabel: { shrink: true } }}
      fullWidth
    >
      <MenuItem value="">
        <em>Cluster default</em>
      </MenuItem>
      {options.map((option) => (
        <MenuItem key={option} value={option}>
          {option}
        </MenuItem>
      ))}
    </TextField>
  )
}

function ParameterField({
  param,
  value,
  editing,
  onChange,
  storageClasses,
  provider,
  nodeDevices,
  slot,
  segmented,
}: ParameterFieldProps) {
  const testId = `param-field-${param.name}`
  const label = param.displayName + (param.required ? ' *' : '')
  const helperText = widgetHint(param)

  if (param.widget === 'networkAttachment') {
    return (
      <NetworkAttachmentPicker
        name={param.name}
        label={label}
        helperText={helperText}
        value={value}
        onChange={onChange}
        provider={provider}
        required={param.required}
      />
    )
  }

  if (segmented && param.widget === 'enum' && param.enumValues.length > 0) {
    return (
      <NetworkModeField
        name={param.name}
        label={label}
        options={param.enumValues}
        value={value}
        onChange={onChange}
        helperText={helperText}
        required={param.required}
      />
    )
  }

  if (param.widget === 'devicePath') {
    return (
      <DevicePathField
        param={param}
        value={value}
        onChange={onChange}
        provider={provider}
        nodeDevices={nodeDevices}
        slot={slot}
        helperText={helperText}
      />
    )
  }

  if (param.widget === 'boolean') return booleanField(param, value, onChange, testId, helperText)

  if (param.widget === 'enum' && param.enumValues.length > 0) {
    return <EnumParameterField param={param} label={label} value={value} onChange={onChange} helperText={helperText} />
  }

  if (param.widget === 'storageClass' && storageClasses.length > 0) {
    return storageClassField(param, value, onChange, storageClasses, testId, label, helperText)
  }

  const isNumber = param.widget === 'integer'
  const isPassword = param.widget === 'password'

  if (isPassword) {
    return <SecretField label={label} value={value} onChange={onChange} required={param.required}
      editing={editing} maskSentinel="***" pinVersion defaultPinned helperText={helperText}
      pinHint={param.name.toLowerCase().includes('network') ? 'Pinning a network key prevents provider rotation from orphaning secure Z-Wave nodes.' : undefined} testId={testId} />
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
