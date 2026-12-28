import { useState } from 'react'
import { Alert, Box, Button, FormControl, InputLabel, MenuItem, Select, Typography } from '@mui/material'
import { usePortTypes } from '@reeve-iot/workflow-core'
import { ProjectionFields } from './ProjectionFields'
import type { ProjectionFieldsValue } from './ProjectionFields'
import { readProjectionCall, writeProjectionCall } from './projectionCall'
import { readProjectionType } from './projectionTypes'
import { useProjectionAnalysis } from './useProjectionAnalysis'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { ownBlockName } from '../utils/storedBlocks'

export interface ExpressionProjectionControlProps {
  nodeId: string
  portName: string
  jsonOutputs: readonly { sourceNodeId: string; name: string; type: string }[]
  expressionBody: string
  onExpressionChange: (body: string) => void
  targetType: string | undefined
}

const optionKey = (sourceNodeId: string, name: string) => `${sourceNodeId}\u0001${name}`

export function ExpressionProjectionControl(
  { nodeId, portName, jsonOutputs, expressionBody, onExpressionChange, targetType }: ExpressionProjectionControlProps,
) {
  const registry = usePortTypes()
  const nodes = useWorkflowEditorStore((s) => s.nodes)
  const sourceName = (sourceNodeId: string) => {
    const source = nodes.find((node) => node.id === sourceNodeId)
    return (source && ownBlockName(source)) ?? sourceNodeId
  }
  const analysis = useProjectionAnalysis(nodeId, portName)
  const existing = readProjectionCall(expressionBody)
  const [source, setSource] = useState(() => {
    const match = existing && jsonOutputs.find((o) => o.sourceNodeId === existing.sourceNodeId && o.name === existing.output)
    const chosen = match ?? jsonOutputs[0]
    return chosen ? optionKey(chosen.sourceNodeId, chosen.name) : ''
  })
  const [fields, setFields] = useState<ProjectionFieldsValue>(() => ({
    path: existing?.path ?? '',
    jsonText: existing?.jsonText ?? false,
    type: existing?.type ?? (targetType !== undefined && readProjectionType(targetType, registry) !== undefined ? targetType : undefined),
  }))
  const [refusal, setRefusal] = useState<string | null>(null)

  const chosen = jsonOutputs.find((o) => optionKey(o.sourceNodeId, o.name) === source)
  const canWrite = chosen !== undefined && fields.path !== '' && fields.type !== undefined

  const write = () => {
    if (!chosen || fields.type === undefined) return
    const written = writeProjectionCall({
      sourceNodeId: chosen.sourceNodeId, output: chosen.name, path: fields.path, type: fields.type, jsonText: fields.jsonText,
    })
    if (written.ok) {
      setRefusal(null)
      onExpressionChange(written.body)
    } else {
      setRefusal(written.message)
    }
  }

  return (
    <Box data-testid={`projection-expression-${portName}`} sx={{ mt: 1 }}>
      <Typography variant="caption" color="textSecondary">
        Read a part of a Json output with jsonPath: the expression calls it with the path and the type.
      </Typography>
      {jsonOutputs.length > 1 && (
        <FormControl size="small" fullWidth sx={{ mt: 1 }}>
          <InputLabel id={`projection-source-${portName}`}>Json output</InputLabel>
          <Select
            labelId={`projection-source-${portName}`} label="Json output" value={source}
            inputProps={{ 'aria-label': 'Json output' }}
            onChange={(event) => { setSource(event.target.value) }}
          >
            {jsonOutputs.map((o) => (
              <MenuItem key={optionKey(o.sourceNodeId, o.name)} value={optionKey(o.sourceNodeId, o.name)}>
                {sourceName(o.sourceNodeId)}.{o.name}
              </MenuItem>
            ))}
          </Select>
        </FormControl>
      )}
      <ProjectionFields value={fields} typeMode="required" analysis={analysis} onChange={setFields} />
      {expressionBody !== '' && existing === undefined && (
        <Typography variant="caption" color="textSecondary">Writing replaces the expression above.</Typography>
      )}
      {refusal && <Alert severity="error" sx={{ mt: 1 }} data-testid="projection-expression-refusal">{refusal}</Alert>}
      <Box sx={{ mt: 1 }}>
        <Button size="small" variant="outlined" disabled={!canWrite} onClick={write}>Write expression</Button>
      </Box>
    </Box>
  )
}
