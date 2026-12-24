import { useWorkflowEditorStore } from '../features/automations/workflow-editor/store/workflowEditorStore'
import type { DescribeUnavailableBlock } from '@reeve-iot/workflow-mui'
import type { DiffHighlightStatus } from '../features/automations/workflow-editor/components/workflowDiffKeys'

export function WorkflowCanvas({ diffHighlights, describeUnavailableBlock, debugBreakpoints, onToggleBreakpoint }: {
  debugBreakpoints?: string[]
  onToggleBreakpoint?: (nodeId: string) => void
  diffHighlights?: Record<string, DiffHighlightStatus>
  describeUnavailableBlock?: DescribeUnavailableBlock
}) {
  const nodes = useWorkflowEditorStore((state) => state.nodes)
  const enterSubCanvas = useWorkflowEditorStore((state) => state.enterSubCanvas)
  const branches = nodes.flatMap((node) => Object.keys(node.subCanvases ?? {}).map((branch) => ({ nodeId: node.id, branch })))
  return (
    <div data-testid="workflow-canvas">
      <span data-testid="workflow-canvas-highlights">{JSON.stringify(diffHighlights)}</span>
      <span data-testid="workflow-canvas-breakpoints">{JSON.stringify(debugBreakpoints ?? [])}</span>
      {onToggleBreakpoint && nodes.map((node) => (
        <button key={node.id} onContextMenu={(event) => { event.preventDefault(); onToggleBreakpoint(node.id) }}>
          block {node.id}
        </button>
      ))}
      {describeUnavailableBlock && nodes.map((node) => {
        const described = describeUnavailableBlock(node)
        return described?.title ? <span key={node.id} data-testid={`workflow-canvas-described-${node.id}`}>{described.title}</span> : null
      })}
      {branches.map(({ nodeId, branch }) => (
        <button key={`${nodeId}/${branch}`} onClick={() => enterSubCanvas(nodeId, branch)}>
          enter {nodeId}/{branch}
        </button>
      ))}
    </div>
  )
}
