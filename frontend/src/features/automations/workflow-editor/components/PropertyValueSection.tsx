import { Box, MenuItem, TextField, Typography } from '@mui/material'
import {
  feedsInput, indexDraftAnalysis, isActiveMapping, literalFormOfType, literalWriteTerm, openTermLiteralType, readMapping, usePortTypes,
} from '@reeve-iot/workflow-core'
import type { WorkflowNode } from '@reeve-iot/workflow-core'
import { PortValueEditor } from '@reeve-iot/workflow-mui'
import type { PortValueEditorContext } from '@reeve-iot/workflow-mui'
import { portValueEditorSeams } from '../library/portValueEditorSeams'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'

const VALUE_INPUT = 'Value'
const TARGET_INPUT = 'Target'
const DECLARED_TERM = '$T'

function OnOffSelect({ label, rawValue, onChange }: PortValueEditorContext) {
  return (
    <TextField
      select fullWidth size="small" label={label}
      value={typeof rawValue === 'boolean' ? String(rawValue) : ''}
      onChange={(event) => { onChange(event.target.value === 'true') }}
    >
      <MenuItem value="true">On</MenuItem>
      <MenuItem value="false">Off</MenuItem>
    </TextField>
  )
}

export function PropertyValueSection({ node, contextScope }: { node: WorkflowNode; contextScope: string }) {
  const portTypes = usePortTypes()
  const nodes = useWorkflowEditorStore((s) => s.nodes)
  const edges = useWorkflowEditorStore((s) => s.edges)
  const analysis = useWorkflowEditorStore((s) => s.analysis)
  const canvasStack = useWorkflowEditorStore((s) => s.canvasStack)
  const patchNodeConfig = useWorkflowEditorStore((s) => s.patchNodeConfig)
  const updateNodeConfig = useWorkflowEditorStore((s) => s.updateNodeConfig)

  const nodeIds = new Set(nodes.map((n) => n.id))
  const incoming = edges.filter((e) => e.targetNodeId === node.id)
  const feeding = incoming.find((e) => feedsInput(e, VALUE_INPUT, nodeIds))
  if (feeding !== undefined && readMapping(feeding.mappings[VALUE_INPUT] ?? {}).literal) return null

  const canvasPath = canvasStack.map((frame) => ({ nodeId: frame.parentNodeId, branchName: frame.subCanvasName }))
  const analysed = indexDraftAnalysis(analysis)
  const term = literalWriteTerm(DECLARED_TERM, undefined, node.typeArguments ?? {})
    ?? literalWriteTerm(DECLARED_TERM, analysed.port(canvasPath, node.id, 'inputs', VALUE_INPUT), undefined)
  const value = node.configuration[VALUE_INPUT]
  const targetIsWired = incoming.some((e) => {
    const mapping = e.mappings[TARGET_INPUT]
    return mapping !== undefined && isActiveMapping(e, TARGET_INPUT) && !readMapping(mapping).literal
  })

  if (term === undefined && value === undefined && feeding === undefined && !targetIsWired) {
    return (
      <Typography variant="caption" color="textSecondary" data-testid="property-value-needs-target">
        Choose the property first. The value to set is entered here.
      </Typography>
    )
  }

  const fieldType = term === undefined || literalFormOfType(term, portTypes) !== undefined ? (term ?? 'String') : openTermLiteralType(term)
  const isExpression = typeof value === 'string' && value.startsWith('expr:')
  const seams = portValueEditorSeams(contextScope)
  const write = (next: typeof value) => { patchNodeConfig(node.id, { [VALUE_INPUT]: next }) }

  return (
    <Box>
      <PortValueEditor
        key={`${node.id}:${feeding === undefined ? 'own' : 'wired'}`}
        {...seams}
        renderTypeEditor={(context) => (context.fieldType === 'Boolean' ? <OnOffSelect {...context} /> : seams.renderTypeEditor?.(context) ?? null)}
        fieldName={VALUE_INPUT}
        label="Value"
        required
        rawValue={value ?? ''}
        fieldType={fieldType}
        literalForm={literalFormOfType(fieldType, portTypes)}
        valueTerm={term}
        hasConnection={feeding !== undefined}
        storedValueRefusal={value === undefined || term === undefined || isExpression || portTypes.isLiteralOf(value, term) ? undefined : term}
        onChange={write}
        onObjectChange={write}
        onClear={() => {
          updateNodeConfig(node.id, Object.fromEntries(Object.entries(node.configuration).filter(([name]) => name !== VALUE_INPUT)))
        }}
      />
    </Box>
  )
}
