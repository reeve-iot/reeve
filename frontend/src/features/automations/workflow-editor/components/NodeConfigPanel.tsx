import { useMemo } from 'react'
import { Box } from '@mui/material'
import { NodeConfigCustomizationContext, NodeConfigPanel as LibraryNodeConfigPanel } from '@reeve-iot/workflow-mui'
import { EditorStoreBridge } from '../library/EditorStoreBridge'
import { useReeveNodeConfigCustomization } from '../library/nodeConfigCustomization'
import { portValueEditorSeams } from '../library/portValueEditorSeams'
import { renderConfigProjectionControl } from '../projection/projectionCustomization'
import { describeUnavailableScriptBlock } from '../../scriptingSwitch'

const PANEL_WIDTH = 360

export interface NodeConfigPanelProps {
  workflowId?: string
}

function Panel({ workflowId }: NodeConfigPanelProps) {
  const contextScope = workflowId ? `workflow:${workflowId}` : 'global'
  const reeveCustomization = useReeveNodeConfigCustomization(contextScope)
  const customization = useMemo(
    () => ({ ...reeveCustomization, renderProjectionControl: renderConfigProjectionControl }),
    [reeveCustomization],
  )
  const seams = useMemo(() => portValueEditorSeams(contextScope), [contextScope])
  return (
    <NodeConfigCustomizationContext.Provider value={customization}>
      <Box sx={{ display: 'contents', '& > [data-testid="node-config-panel"]': { width: PANEL_WIDTH } }}>
        <LibraryNodeConfigPanel portValueEditor={seams} showWireLiterals describeUnavailableBlock={describeUnavailableScriptBlock} />
      </Box>
    </NodeConfigCustomizationContext.Provider>
  )
}

export const NodeConfigPanel = ({ workflowId }: NodeConfigPanelProps) => (
  <EditorStoreBridge>
    <Panel workflowId={workflowId} />
  </EditorStoreBridge>
)
