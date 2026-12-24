import { useCallback, useMemo } from 'react'
import { FormControl, FormHelperText, InputLabel, MenuItem, Select, TextField } from '@mui/material'
import { useQuery } from '@tanstack/react-query'
import { isActiveMapping, readMapping } from '@reeve-iot/workflow-core'
import { TypeArgumentPicker } from '@reeve-iot/workflow-mui'
import type {
  ConfigFieldContext, NodeConfigCustomization, NodeSectionContext, TypeArgumentPickerContext, WireLiteralContext,
} from '@reeve-iot/workflow-mui'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import type { ScriptCompletionData } from '../components/csharpCompletions'
import { CodeField } from './CodeField'
import { useWorkflowScriptingMetadata } from '../hooks/useWorkflowScriptingMetadata'
import { RawDevicePropertyBlockConfig } from '../components/RawDevicePropertyBlockConfig'
import { isRawDevicePropertyBlock, isSubWorkflowBlock } from '../components/deviceCapabilityBlocks'
import { WaitBlockHints } from '../components/WaitBlockHints'
import { PropertyTargetSection } from '../components/PropertyTargetSection'
import { SubWorkflowPropertyArguments } from '../components/SubWorkflowPropertyArguments'
import { PropertyValueSection } from '../components/PropertyValueSection'
import { SET_PROPERTY_BLOCK_ID, isPropertyBlock } from '../../propertyTargets'
import { devicesOffered, isDeviceTerm } from '../../deviceSubtypes'
import { typedDevicesQueryOptions } from '../../../devices/typedDevicesQuery'

const PICKED_TYPE_ARGUMENT_BLOCKS = new Set(['SetHelperValue'])

const RAW_PICKER_FIELDS = new Set(['PropertyKey'])

type EditorStoreState = ReturnType<typeof useWorkflowEditorStore.getState>
type EditorNode = EditorStoreState['nodes'][number]
type TypedDevices = Awaited<ReturnType<typeof apiClient.devices.getTypedDevices>>
type WorkflowOptions = Awaited<ReturnType<typeof apiClient.workflows.list>>

function pickerStateOf(node: EditorNode | undefined, devices: TypedDevices | undefined, edges: EditorStoreState['edges']) {
  if (!node || !isRawDevicePropertyBlock(node.blockTypeId)) return null
  let deviceId: unknown = node.configuration['DeviceId'] ?? node.configuration['Device']
  let wireSourceName: string | undefined
  for (const e of edges) {
    if (e.targetNodeId !== node.id) continue
    const input = e.mappings['DeviceId'] ? 'DeviceId' : 'Device'
    const mapping = e.mappings[input]
    if (!mapping || !isActiveMapping(e, input)) continue
    const read = readMapping(mapping)
    if (!read.literal) { wireSourceName = read.source; break }
    deviceId = read.value
    break
  }
  const device = devices?.find((d) => d.id === deviceId)
  return { device, wireSourceName }
}

function renderDeviceField(
  context: ConfigFieldContext,
  label: string,
  devices: TypedDevices | undefined,
  pickerState: ReturnType<typeof pickerStateOf>,
) {
  const { field, value, portType, onChange } = context
  if (pickerState?.wireSourceName && (field.name === 'DeviceId' || field.name === 'Device')) {
    return (
      <TextField
        fullWidth size="small" label={label}
        value={`↳ ${pickerState.wireSourceName}`}
        data-testid="device-bound-input"
        slotProps={{ input: { readOnly: true } }}
        helperText={field.description ?? 'The device comes from the connected block or the workflow input.'}
      />
    )
  }
  return (
    <FormControl fullWidth size="small">
      <InputLabel>{label}</InputLabel>
      <Select
        label={label} data-testid="device-select"
        value={typeof value === 'string' ? value : ''}
        onChange={(e) => { onChange(e.target.value) }}
      >
        {devicesOffered(devices ?? [], portType, value).map((device) => <MenuItem key={device.id} value={device.id}>{device.friendlyName}</MenuItem>)}
      </Select>
      {field.description && <FormHelperText>{field.description}</FormHelperText>}
    </FormControl>
  )
}

function renderSubWorkflowField(context: ConfigFieldContext, label: string, options: WorkflowOptions) {
  const { field, value, onChange } = context
  const selectedId = typeof value === 'string' ? value : ''
  const isKnown = options.some((wf) => wf.id === selectedId)
  return (
    <FormControl fullWidth size="small">
      <InputLabel>{label}</InputLabel>
      <Select
        label={label} data-testid="subworkflow-select"
        value={isKnown ? selectedId : ''}
        onChange={(e) => { onChange(e.target.value) }}
      >
        {options.map((wf) => <MenuItem key={wf.id} value={wf.id}>{wf.name}</MenuItem>)}
      </Select>
      <FormHelperText>
        {selectedId && !isKnown
          ? 'The selected workflow no longer exists — pick another.'
          : (field.description ?? 'The workflow this block runs.')}
      </FormHelperText>
    </FormControl>
  )
}

export function useReeveNodeConfigCustomization(contextScope: string): NodeConfigCustomization {
  const selectedNodeId = useWorkflowEditorStore((s) => s.selectedNodeId)
  const nodes = useWorkflowEditorStore((s) => s.nodes)
  const edges = useWorkflowEditorStore((s) => s.edges)
  const blockTypes = useWorkflowEditorStore((s) => s.blockTypes)
  const updateNodeConfig = useWorkflowEditorStore((s) => s.updateNodeConfig)

  const node = selectedNodeId === null ? undefined : nodes.find((n) => n.id === selectedNodeId)

  const devicesQuery = useQuery(typedDevicesQueryOptions)
  const workflowsQuery = useQuery({
    queryKey: queryKeys.workflows,
    queryFn: ({ signal }) => apiClient.workflows.list(signal),
    enabled: !!node && isSubWorkflowBlock(node.blockTypeId),
  })

  const blockType = blockTypes.find((bt) => bt.blockTypeId === node?.blockTypeId)
  const hasCodeField = !!blockType?.configurationSchema?.some((f) => f.type === 'Code')
  const scriptingMetadata = useWorkflowScriptingMetadata({ enabled: hasCodeField })

  const scriptCompletion = useMemo<ScriptCompletionData>(
    () => ({
      globals: (scriptingMetadata.data?.globals ?? []).map((g) => ({ name: g.name, typeName: g.typeName, description: g.description })),
      hostMembers: (scriptingMetadata.data?.hostMembers ?? []).map((m) => ({ name: m.name, signature: m.signature, description: m.description })),
      variables: [],
    }),
    [scriptingMetadata.data],
  )

  const devices = devicesQuery.data

  const pickerState = useMemo(() => pickerStateOf(node, devices, edges), [node, devices, edges])

  const renderConfigField = useCallback(
    (context: ConfigFieldContext) => {
      const { field, node: target, portType } = context
      const label = `${field.label}${field.required ? ' *' : ''}`

      if (pickerState && RAW_PICKER_FIELDS.has(field.name)) return null

      if (isDeviceTerm(portType)) return renderDeviceField(context, label, devices, pickerState)

      if (isSubWorkflowBlock(target.blockTypeId) && field.name === 'WorkflowId') {
        return renderSubWorkflowField(context, label, workflowsQuery.data ?? [])
      }

      if (field.type === 'Code') {
        return <CodeField context={context} completion={scriptCompletion} />
      }

      return undefined
    },
    [pickerState, devices, workflowsQuery.data, scriptCompletion],
  )

  const renderNodeSections = useCallback(
    ({ node: target }: NodeSectionContext) => (
      <>
        {pickerState && (
          <RawDevicePropertyBlockConfig
            blockTypeId={target.blockTypeId}
            configuration={target.configuration}
            device={pickerState.device}
            onChange={(config) => { updateNodeConfig(target.id, config) }}
          />
        )}
        {isPropertyBlock(target.blockTypeId) && <PropertyTargetSection key={target.id} node={target} />}
        {target.blockTypeId === SET_PROPERTY_BLOCK_ID && <PropertyValueSection node={target} contextScope={contextScope} />}
        {isSubWorkflowBlock(target.blockTypeId) && <SubWorkflowPropertyArguments key={target.id} node={target} />}
        <WaitBlockHints blockTypeId={target.blockTypeId} />
      </>
    ),
    [pickerState, updateNodeConfig, contextScope],
  )

  return useMemo(
    () => ({ renderConfigField, renderNodeSections, renderTypeArgumentPicker, renderWireLiteral }),
    [renderConfigField, renderNodeSections],
  )
}

const PROPERTY_TARGET_INPUT = 'Target'

function renderWireLiteral({ node, input }: Pick<WireLiteralContext, 'node' | 'input'>) {
  return isPropertyBlock(node.blockTypeId) && input.name === PROPERTY_TARGET_INPUT ? null : undefined
}

function renderTypeArgumentPicker(context: TypeArgumentPickerContext) {
  return PICKED_TYPE_ARGUMENT_BLOCKS.has(context.blockType.blockTypeId) ? <TypeArgumentPicker context={context} /> : null
}
