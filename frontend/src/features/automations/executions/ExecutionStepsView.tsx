import { useId, useMemo } from 'react'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import Stack from '@mui/material/Stack'
import type { WorkflowExecutionStepResponse } from '../../../contracts/automationContracts'
import { ExecutionStepItem } from './ExecutionStepItem'
import { buildAttemptSteps, keepErrors, type CalledSteps, type StepTreeNode } from './stepTree'
import { calledWorkflowLabel, useCalledWorkflowName } from './useCalledWorkflowName'
import { callFramesOf } from './callStack'

interface ExecutionStepsViewProps {
  steps: WorkflowExecutionStepResponse[]
  filter: 'all' | 'errors'
  severalAttempts: boolean
}

type WorkflowName = (workflowId: string) => string | null

export function ExecutionStepsView({ steps, filter, severalAttempts }: ExecutionStepsViewProps) {
  const attempts = useMemo(() => {
    const all = buildAttemptSteps(steps)
    if (filter === 'all') return all
    return all
      .map(({ attempt, nodes }) => ({ attempt, nodes: keepErrors(nodes) }))
      .filter(({ nodes }) => nodes.length > 0)
  }, [steps, filter])
  const workflowName = useCalledWorkflowName(steps.some((step) => callFramesOf(step.callStackJson).length > 0))

  if (steps.length === 0) {
    return <EmptySteps text="No step trace available. Steps are recorded based on the configured TraceMode." />
  }

  if (attempts.length === 0) {
    return <EmptySteps text="No steps with errors found in this execution." />
  }

  if (!severalAttempts) {
    return <StepList nodes={attempts.flatMap(({ nodes }) => nodes)} workflowName={workflowName} />
  }

  return (
    <Stack spacing={3}>
      {attempts.map(({ attempt, nodes }) => (
        <Box component="section" key={attempt} aria-label={`Attempt ${attempt}`}>
          <Typography variant="subtitle2" component="h3" sx={{ fontWeight: 700, mb: 1 }}>
            Attempt {attempt}
          </Typography>
          <StepList nodes={nodes} workflowName={workflowName} />
        </Box>
      ))}
    </Stack>
  )
}

function EmptySteps({ text }: { text: string }) {
  return (
    <Box sx={{ p: 4, textAlign: 'center', bgcolor: 'surface.inset', borderRadius: 1 }}>
      <Typography variant="body2" color="textSecondary">
        {text}
      </Typography>
    </Box>
  )
}

function StepList({ nodes, workflowName }: { nodes: StepTreeNode[]; workflowName: WorkflowName }) {
  return (
    <Stack spacing={1}>
      {nodes.map((node) =>
        node.kind === 'step' ? (
          <ExecutionStepItem key={node.step.id} step={node.step} />
        ) : (
          <CalledStepsItem key={node.key} call={node} workflowName={workflowName} />
        ),
      )}
    </Stack>
  )
}

function CalledStepsItem({ call, workflowName }: { call: CalledSteps; workflowName: WorkflowName }) {
  const headingId = useId()

  return (
    <Box>
      {call.step && <ExecutionStepItem step={call.step} />}
      <Box
        role="group"
        aria-labelledby={headingId}
        sx={{ ml: 2, mt: call.step ? 1 : 0, pl: 2, borderLeft: '2px solid', borderColor: 'divider' }}
      >
        <Typography id={headingId} variant="caption" component="h4" sx={{ fontWeight: 700, mb: 0.5 }}>
          {calledWorkflowLabel(workflowName(call.frame.workflowId))}
        </Typography>
        {!call.step && (
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 0.5 }}>
            No step is recorded for the call block: {call.frame.node}
          </Typography>
        )}
        <StepList nodes={call.children} workflowName={workflowName} />
      </Box>
    </Box>
  )
}
