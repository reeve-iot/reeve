import { Alert, AlertTitle, Box, Typography } from '@mui/material'
import type { CompilationDiagnosticResponse, WorkflowSaveOutcome } from '../../contracts/generated/automations'
import { readWorkflowSaveOutcome } from './workflowSaveAnswer'

function describeDiagnosticSite(diagnostic: CompilationDiagnosticResponse): string {
  const node = diagnostic.nodeId === null ? 'the workflow' : `block '${diagnostic.nodeId}'`
  const port = diagnostic.portName === null ? '' : `, port '${diagnostic.portName}'`
  const branches = diagnostic.canvasPath.map((step) => ` in ${step.branchName} of '${step.nodeId}'`).join('')
  return `${node}${port}${branches}`
}

const describeDiagnostic = (diagnostic: CompilationDiagnosticResponse) =>
  `${diagnostic.message} (${diagnostic.ruleId}, ${describeDiagnosticSite(diagnostic)})`

export function CompilationDiagnosticList({ diagnostics, describe = describeDiagnostic }: {
  diagnostics: readonly CompilationDiagnosticResponse[]
  describe?: (diagnostic: CompilationDiagnosticResponse) => string
}) {
  if (diagnostics.length === 0) return null
  return (
    <Box component="ul" sx={{ m: 0, mt: 0.5, pl: 2.5 }} data-testid="compilation-diagnostics">
      {diagnostics.map((diagnostic, i) => (
        <Typography key={`${diagnostic.ruleId}:${i}`} component="li" variant="body2">
          {describe(diagnostic)}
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
}: {
  title?: string
  outcome: WorkflowSaveOutcome
  versionNumber: number | null
  diagnostics: readonly CompilationDiagnosticResponse[]
}) {
  const reading = readWorkflowSaveOutcome(outcome, versionNumber)
  return (
    <Alert
      severity={outcome === 'DraftDoesNotCompile' ? 'error' : reading.published ? 'success' : 'warning'}
      data-testid="workflow-save-answer"
      data-outcome={outcome}
    >
      {title && <AlertTitle>{title}</AlertTitle>}
      {reading.summary}
      <CompilationDiagnosticList diagnostics={diagnostics} />
    </Alert>
  )
}
