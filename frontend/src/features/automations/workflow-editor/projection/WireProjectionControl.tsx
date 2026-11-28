import { Alert, Box, Button, Typography } from '@mui/material'
import type { MappingProjection } from '@reeve-iot/workflow-core'
import type { WireProjectionControlContext } from '@reeve-iot/workflow-mui'
import { ProjectionFields } from './ProjectionFields'
import type { ProjectionFieldsValue } from './ProjectionFields'
import { projectionTypeMode } from './projectionTypes'
import { useProjectionAnalysis } from './useProjectionAnalysis'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'

const JSON_TERMS = new Set(['json', 'json?'])

const sameProjection = (a: MappingProjection | undefined, b: MappingProjection | undefined) =>
  a?.path === b?.path && a?.mode === b?.mode && a?.type === b?.type

export function WireProjectionControl({ context }: { context: WireProjectionControlContext }) {
  const { edgeId, projection, sourceType, sourceOutputName, targetType, targetNodeId, inputName, onChange } = context
  const analysis = useProjectionAnalysis(targetNodeId, inputName)
  const stored = useWorkflowEditorStore((s) => s.edges.find((edge) => edge.id === edgeId)?.mappings[inputName]?.projection)
  const unsaved = !sameProjection(stored, projection)
  const value: ProjectionFieldsValue = {
    path: projection?.path ?? '',
    jsonText: projection?.mode === 'jsonText',
    type: projection?.type,
  }
  const readsJson = sourceType !== undefined && JSON_TERMS.has(sourceType.toLowerCase())

  return (
    <Box data-testid={`projection-wire-${inputName}`} sx={{ mt: 1 }}>
      <Typography variant="caption" color="textSecondary">
        {readsJson ? `Reads ${sourceOutputName}, a Json output: say which part of it this input takes.` : ''}
      </Typography>
      {!readsJson && (
        <Alert severity="warning" sx={{ mb: 1 }}>
          {sourceOutputName} is not declared as a Json output; the server grades this wire when the mappings are saved.
        </Alert>
      )}
      <ProjectionFields
        value={value}
        typeMode={projectionTypeMode(targetType)}
        analysis={analysis}
        analysisNote={unsaved
          ? 'Any findings above are for the saved mapping; the server grades this edit once the mappings are saved.'
          : 'The server grades this wire once the mappings are saved.'}
        onChange={(next) => {
          onChange({
            path: next.path,
            ...(next.jsonText ? { mode: 'jsonText' as const } : {}),
            ...(next.type !== undefined ? { type: next.type } : {}),
          })
        }}
      />
      {projection !== undefined && (
        <Button size="small" color="warning" onClick={() => { onChange(null) }}>Clear projection</Button>
      )}
    </Box>
  )
}
