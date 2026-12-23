import type { WorkflowExecutionStepResponse } from '../../../contracts/automationContracts'
import { attemptOf } from './attempts'
import { callFramesOf, type CallFrame } from './callStack'

export interface StepLeaf {
  kind: 'step'
  step: WorkflowExecutionStepResponse
}

export interface CalledSteps {
  kind: 'call'
  key: string
  frame: CallFrame
  step: WorkflowExecutionStepResponse | null
  children: StepTreeNode[]
}

export type StepTreeNode = StepLeaf | CalledSteps

export interface AttemptSteps {
  attempt: number
  nodes: StepTreeNode[]
}

function isSameCall(left: CallFrame, right: CallFrame): boolean {
  return left.node === right.node && left.workflowId === right.workflowId
}

function isCallBlock(frame: CallFrame, nodeId: string): boolean {
  const segment = frame.node.slice(frame.node.lastIndexOf('/') + 1)
  return segment === nodeId || segment.startsWith(`${nodeId}@`)
}

function buildTree(steps: WorkflowExecutionStepResponse[]): StepTreeNode[] {
  const root: StepTreeNode[] = []
  const open: CalledSteps[] = []

  for (const step of steps) {
    const frames = callFramesOf(step.callStackJson)
    let depth = 0
    while (depth < frames.length && depth < open.length && isSameCall(open[depth].frame, frames[depth])) depth++

    const call = depth === frames.length ? open[depth] : undefined
    if (call && isCallBlock(call.frame, step.nodeId)) {
      call.step = step
      open.length = depth
      continue
    }

    open.length = depth
    for (const frame of frames.slice(depth)) {
      const entered: CalledSteps = { kind: 'call', key: `call-${step.id}-${open.length}`, frame, step: null, children: [] }
      const siblings = open.at(-1)?.children ?? root
      siblings.push(entered)
      open.push(entered)
    }
    const siblings = open.at(-1)?.children ?? root
    siblings.push({ kind: 'step', step })
  }

  return root
}

export function buildAttemptSteps(steps: WorkflowExecutionStepResponse[]): AttemptSteps[] {
  const ordered = [...steps].sort((left, right) => left.sortOrder - right.sortOrder)
  const attempts = [...new Set(ordered.map(attemptOf))].sort((left, right) => left - right)
  return attempts.map((attempt) => ({
    attempt,
    nodes: buildTree(ordered.filter((step) => attemptOf(step) === attempt)),
  }))
}

export function keepErrors(nodes: StepTreeNode[]): StepTreeNode[] {
  return nodes.flatMap((node): StepTreeNode[] => {
    if (node.kind === 'step') return node.step.errorJson ? [node] : []
    const children = keepErrors(node.children)
    return children.length > 0 || node.step?.errorJson ? [{ ...node, children }] : []
  })
}
