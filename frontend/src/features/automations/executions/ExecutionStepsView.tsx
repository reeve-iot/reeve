import { useId, useMemo, type ElementType } from 'react'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import Stack from '@mui/material/Stack'
import type { WorkflowExecutionStepResponse } from '../../../contracts/automationContracts'
import { ExecutionStepItem } from './ExecutionStepItem'
import { buildAttemptSteps, keepErrors, type CalledSteps, type StepTreeNode } from './stepTree'
import { calledWorkflowLabel, useCalledWorkflowName } from './useCalledWorkflowName'
import { callBlockId, callFramesOf } from './callStack'
import { useExecutionBlockNames } from './useExecutionBlockNames'

interface ExecutionStepsViewProps {
  workflowId: string
  steps: WorkflowExecutionStepResponse[]
  filter: 'all' | 'errors'
  severalAttempts: boolean
}

type WorkflowName = (workflowId: string) => string | null

type BlockNames = ReturnType<typeof useExecutionBlockNames>

interface Nesting {
  level: number
  workflowName: WorkflowName
  names: BlockNames
  callerWorkflowId: string
}

export function ExecutionStepsView({ workflowId, steps, filter, severalAttempts }: ExecutionStepsViewProps) {
  const attempts = useMemo(() => {
    const all = buildAttemptSteps(steps)
    if (filter === 'all') return all
    return all
      .map(({ attempt, nodes }) => ({ attempt, nodes: keepErrors(nodes) }))
      .filter(({ nodes }) => nodes.length > 0)
  }, [steps, filter])
  const workflowName = useCalledWorkflowName(steps.some((step) => callFramesOf(step.callStackJson).length > 0))
  const names = useExecutionBlockNames(workflowId, steps)

  if (steps.length === 0) {
    return <EmptySteps text="No step trace available. Steps are recorded based on the configured TraceMode." />
  }

  if (attempts.length === 0) {
    return <EmptySteps text="No steps with errors found in this execution." />
  }

  if (!severalAttempts) {
    return (
      <StepList
        nodes={attempts.flatMap(({ nodes }) => nodes)}
        nesting={{ level: 3, workflowName, names, callerWorkflowId: workflowId }}
      />
    )
  }

  return (
    <Stack spacing={3}>
      {attempts.map(({ attempt, nodes }) => (
        <Box component="section" key={attempt} aria-label={`Attempt ${attempt}`}>
          <Typography variant="subtitle2" component="h3" sx={{ fontWeight: 700, mb: 1 }}>
            Attempt {attempt}
          </Typography>
          <StepList
            nodes={nodes}
            nesting={{ level: 4, workflowName, names, callerWorkflowId: workflowId }}
          />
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

function StepList({ nodes, nesting }: { nodes: StepTreeNode[]; nesting: Nesting }) {
  return (
    <Stack spacing={1}>
      {nodes.map((node) =>
        node.kind === 'step' ? (
          <StepEntry key={node.step.id} step={node.step} names={nesting.names} />
        ) : (
          <CalledStepsItem key={node.key} call={node} nesting={nesting} />
        ),
      )}
    </Stack>
  )
}

function StepEntry({ step, names }: { step: WorkflowExecutionStepResponse; names: BlockNames }) {
  return (
    <ExecutionStepItem
      step={step}
      blockName={names.blockName({ nodeId: step.nodeId, blockTypeId: step.nodeType, callStackJson: step.callStackJson })}
    />
  )
}

function CalledStepsItem({ call, nesting }: { call: CalledSteps; nesting: Nesting }) {
  const headingId = useId()
  const block = nesting.names.callBlockName(nesting.callerWorkflowId, call.frame.node) ?? callBlockId(call.frame.node)

  return (
    <Box>
      {call.step && <StepEntry step={call.step} names={nesting.names} />}
      <Box
        role="group"
        aria-labelledby={headingId}
        sx={{ ml: 2, mt: call.step ? 1 : 0, pl: 2, borderLeft: '2px solid', borderColor: 'divider' }}
      >
        <Typography id={headingId} variant="caption" component={`h${Math.min(nesting.level, 6)}` as ElementType} sx={{ fontWeight: 700, mb: 0.5 }}>
          {calledWorkflowLabel(nesting.workflowName(call.frame.workflowId))} (call block {block})
        </Typography>
        {!call.step && (
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 0.5 }}>
            No end of this call is recorded.
          </Typography>
        )}
        <StepList
          nodes={call.children}
          nesting={{ ...nesting, level: nesting.level + 1, callerWorkflowId: call.frame.workflowId }}
        />
      </Box>
    </Box>
  )
}
