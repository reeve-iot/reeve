import { useState } from 'react'
import { Alert, Box, Button, TextField, Typography } from '@mui/material'
import { useQuery } from '@tanstack/react-query'
import { WORKFLOW_INPUT_NODE_ID, isActiveMapping, readMapping } from '@reeve-iot/workflow-core'
import type { WorkflowEdge, WorkflowNode } from '@reeve-iot/workflow-core'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { typedDevicesQueryOptions } from '../../../devices/typedDevicesQuery'
import { PropertyTargetPicker } from '../../PropertyTargetPicker'
import { argumentInWords, fixedPropertyArgumentOfBlock, readPropertyRef, writesProperty, type ChannelAtom, type PropertyArgument } from '../../propertyTargets'

const TARGET_INPUT = 'Target'
const TYPE_PARAMETER = 'T'

function literalTargetEdge(incoming: readonly WorkflowEdge[], input: string): WorkflowEdge | undefined {
  return incoming.find((e) => {
    const mapping = e.mappings[input]
    return mapping !== undefined && readMapping(mapping).literal
  })
}

export function PropertyTargetSection({ node }: { node: WorkflowNode }) {
  return (
    <PropertyLiteralInput
      node={node} input={TARGET_INPUT} label="Target" testIdPrefix="property-target" sectionTestId="property-target-section"
      controllableOnly={writesProperty(node.blockTypeId)}
      fixedArgument={fixedPropertyArgumentOfBlock(node.blockTypeId)}
    />
  )
}

export interface PropertyLiteralInputProps {
  node: WorkflowNode
  input: string
  label: string
  testIdPrefix: string
  sectionTestId: string
  controllableOnly?: boolean
  fixedArgument?: PropertyArgument
  channel?: ChannelAtom | null
}

export function PropertyLiteralInput({
  node, input, label, testIdPrefix, sectionTestId, controllableOnly = false, fixedArgument, channel = null,
}: PropertyLiteralInputProps) {
  const edges = useWorkflowEditorStore((s) => s.edges)
  const updateEdgeMappings = useWorkflowEditorStore((s) => s.updateEdgeMappings)
  const setNodeTypeArguments = useWorkflowEditorStore((s) => s.setNodeTypeArguments)
  const devicesQuery = useQuery(typedDevicesQueryOptions)
  const [pendingDevice, setPendingDevice] = useState<{ nodeId: string; deviceId: string } | null>(null)

  const incoming = edges.filter((e) => e.targetNodeId === node.id)
  const wiredRead = incoming.flatMap((e) => {
    const mapping = e.mappings[input]
    if (mapping === undefined || !isActiveMapping(e, input)) return []
    const read = readMapping(mapping)
    return read.literal ? [] : [read]
  })[0]
  const literalEdge = literalTargetEdge(incoming, input)
  const host = literalEdge ?? incoming.find((e) => e.sourceNodeId === WORKFLOW_INPUT_NODE_ID) ?? incoming[0]
  const literalRead = literalEdge === undefined ? undefined : readMapping(literalEdge.mappings[input]!)
  const storedValue = literalRead?.literal ? literalRead.value : undefined
  const stored = storedValue === undefined ? null : readPropertyRef(storedValue)
  const boundArgument = fixedArgument === undefined ? node.typeArguments?.[TYPE_PARAMETER] : undefined
  const otherTypeArguments = Object.fromEntries(Object.entries(node.typeArguments ?? {}).filter(([name]) => name !== TYPE_PARAMETER))
  const pending = pendingDevice?.nodeId === node.id ? pendingDevice : null

  const clear = () => {
    setPendingDevice(null)
    if (literalEdge !== undefined) {
      updateEdgeMappings(literalEdge.id, Object.fromEntries(Object.entries(literalEdge.mappings).filter(([name]) => name !== input)))
    }
    if (fixedArgument === undefined) {
      setNodeTypeArguments(node.id, Object.keys(otherTypeArguments).length === 0 ? null : otherTypeArguments)
    }
  }

  return (
    <Box data-testid={sectionTestId} sx={{ display: 'flex', flexDirection: 'column', gap: 1.5 }}>
      <Typography variant="subtitle2">{label}</Typography>
      {wiredRead !== undefined ? (
        <TextField
          fullWidth size="small" label={label}
          value={`↳ ${wiredRead.source}`}
          slotProps={{ input: { readOnly: true }, htmlInput: { 'data-testid': `${testIdPrefix}-bound` } }}
          helperText="The connected block decides the property, so choose it there."
        />
      ) : host === undefined ? (
        <Alert severity="info" data-testid={`${testIdPrefix}-needs-wire`}>
          Connect this block to the one before it first. Then choose the device here.
        </Alert>
      ) : (
        <>
          {storedValue !== undefined && stored === null && (
            <Alert severity="warning" data-testid={`${testIdPrefix}-unreadable`}>
              The saved target cannot be read. Choose a device and a property to replace it.
            </Alert>
          )}
          <PropertyTargetPicker
            devices={devicesQuery.data ?? []}
            devicesLoading={devicesQuery.isPending}
            deviceId={pending?.deviceId ?? stored?.deviceId ?? ''}
            propertyKey={pending === null ? (stored?.key ?? '') : ''}
            argument={fixedArgument ?? boundArgument ?? null}
            channel={channel}
            controllableOnly={controllableOnly}
            label={label}
            testIdPrefix={testIdPrefix}
            onDeviceChange={(deviceId) => { setPendingDevice({ nodeId: node.id, deviceId }) }}
            onPropertyChange={(choice) => {
              const deviceId = pending?.deviceId ?? stored?.deviceId ?? ''
              updateEdgeMappings(host.id, {
                ...host.mappings,
                [input]: { type: 'literal', literalValue: { deviceId, key: choice.key } },
              })
              if (fixedArgument === undefined) {
                setNodeTypeArguments(node.id, { ...otherTypeArguments, [TYPE_PARAMETER]: choice.argument })
              }
              setPendingDevice(null)
            }}
          />
          {boundArgument !== undefined && (
            <Typography variant="caption" color="textSecondary" data-testid={`${testIdPrefix}-type`}>
              {`Only properties that hold ${argumentInWords(boundArgument)} are listed. To pick another kind, clear the target first.`}
            </Typography>
          )}
        </>
      )}
      {wiredRead !== undefined && boundArgument !== undefined && (
        <Typography variant="caption" color="textSecondary" data-testid={`${testIdPrefix}-type`}>
          {`This block still expects ${argumentInWords(boundArgument)} from the property chosen here before. Forget that choice if the connected block gives something else.`}
        </Typography>
      )}
      {(literalEdge !== undefined || boundArgument !== undefined) && (
        <Box>
          <Button size="small" onClick={clear} data-testid={`${testIdPrefix}-clear`}>
            {wiredRead === undefined ? 'Clear target' : 'Forget the earlier choice'}
          </Button>
        </Box>
      )}
    </Box>
  )
}
