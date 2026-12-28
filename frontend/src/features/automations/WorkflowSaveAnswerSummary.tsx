import { Alert, AlertTitle, Box, Typography } from '@mui/material'
import type { CompilationDiagnosticResponse, WorkflowSaveOutcome } from '../../contracts/generated/automations'
import { readWorkflowSaveOutcome } from './workflowSaveAnswer'
import { useStoredBlocks } from './useStoredBlocks'
import { ownBlockName, storedBlockAt, type StoredBlock } from './workflow-editor/utils/storedBlocks'

const NO_BLOCKS: readonly StoredBlock[] = []

function describeDiagnosticSite(diagnostic: CompilationDiagnosticResponse, blocks: readonly StoredBlock[]): string {
  const { nodeId, portName, canvasPath } = diagnostic
  const nameAt = (path: typeof canvasPath, id: string) => {
    const block = storedBlockAt(blocks, path, id)
    return (block && ownBlockName(block)) ?? id
  }
  const node = nodeId === null ? 'the workflow' : `block '${nameAt(canvasPath, nodeId)}'`
  const port = portName === null ? '' : `, port '${portName}'`
  const branches = canvasPath
    .map((step, i) => ` in ${step.branchName} of '${nameAt(canvasPath.slice(0, i), step.nodeId)}'`)
    .join('')
  return `${node}${port}${branches}`
}

export function CompilationDiagnosticList({ diagnostics, blocks = NO_BLOCKS, describe }: {
  diagnostics: readonly CompilationDiagnosticResponse[]
  blocks?: readonly StoredBlock[]
  describe?: (diagnostic: CompilationDiagnosticResponse) => string
}) {
  if (diagnostics.length === 0) return null
  return (
    <Box component="ul" sx={{ m: 0, mt: 0.5, pl: 2.5 }} data-testid="compilation-diagnostics">
      {diagnostics.map((diagnostic, i) => (
        <Typography key={`${diagnostic.ruleId}:${i}`} component="li" variant="body2">
          {describe === undefined
            ? `${diagnostic.message} (${diagnostic.ruleId}, ${describeDiagnosticSite(diagnostic, blocks)})`
            : describe(diagnostic)}
        </Typography>
      ))}
    </Box>
  )
}

export function WorkflowSaveAnswerSummary({
  title,
  outcome,
  versionNumber,
  diagnostics,
  workflowId,
}: {
  title?: string
  workflowId?: string
  outcome: WorkflowSaveOutcome
  versionNumber: number | null
  diagnostics: readonly CompilationDiagnosticResponse[]
}) {
  const reading = readWorkflowSaveOutcome(outcome, versionNumber)
  const blocksOf = useStoredBlocks(workflowId !== undefined && diagnostics.length > 0 ? [workflowId] : [])
  return (
    <Alert
      severity={outcome === 'DraftDoesNotCompile' ? 'error' : reading.published ? 'success' : 'warning'}
      data-testid="workflow-save-answer"
      data-outcome={outcome}
    >
      {title && <AlertTitle>{title}</AlertTitle>}
      {reading.summary}
      <CompilationDiagnosticList diagnostics={diagnostics} blocks={blocksOf(workflowId ?? '')} />
    </Alert>
  )
}
