import { WorkflowCanvas as LibraryWorkflowCanvas, NodePortCustomizationContext, type DescribeUnavailableBlock } from '@reeve-iot/workflow-mui'
import { EditorStoreBridge } from '../library/EditorStoreBridge'
import { REEVE_PORT_CUSTOMIZATION } from '../library/portCustomization'
import type { RuntimeHighlight } from '../../executions/useExecutionStream'

interface WorkflowCanvasProps {
  onCanvasClick: () => void
  runtimeHighlights?: RuntimeHighlight[]
  diffHighlights?: Record<string, 'added' | 'removed' | 'modified'>
  readOnly?: boolean
  debugBreakpoints?: string[]
  onToggleBreakpoint?: (nodeId: string) => void
  debugPausedNodeId?: string | null
  describeUnavailableBlock?: DescribeUnavailableBlock
}

export const WorkflowCanvas = ({
  onCanvasClick,
  runtimeHighlights,
  diffHighlights,
  readOnly,
  debugBreakpoints,
  onToggleBreakpoint,
  debugPausedNodeId,
  describeUnavailableBlock,
}: WorkflowCanvasProps) => (
  <EditorStoreBridge>
    <NodePortCustomizationContext.Provider value={REEVE_PORT_CUSTOMIZATION}>
      <LibraryWorkflowCanvas
        onCanvasClick={onCanvasClick}
        highlights={runtimeHighlights}
        diffHighlights={diffHighlights}
        readOnly={readOnly}
        breakpointNodeIds={debugBreakpoints}
        onToggleBreakpoint={onToggleBreakpoint}
        pausedNodeId={debugPausedNodeId}
        describeUnavailableBlock={describeUnavailableBlock}
      />
    </NodePortCustomizationContext.Provider>
  </EditorStoreBridge>
)
