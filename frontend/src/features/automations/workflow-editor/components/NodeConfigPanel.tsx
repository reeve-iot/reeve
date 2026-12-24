import { useMemo } from 'react'
import { NodeConfigCustomizationContext, NodeConfigPanel as LibraryNodeConfigPanel } from '@reeve-iot/workflow-mui'
import { EditorStoreBridge } from '../library/EditorStoreBridge'
import { useReeveNodeConfigCustomization } from '../library/nodeConfigCustomization'
import { portValueEditorSeams } from '../library/portValueEditorSeams'
import { renderConfigProjectionControl } from '../projection/projectionCustomization'
import { describeUnavailableScriptBlock } from '../../scriptingSwitch'

export { NODE_CONFIG_PANEL_WIDTH } from '@reeve-iot/workflow-mui'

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
      <LibraryNodeConfigPanel portValueEditor={seams} showWireLiterals describeUnavailableBlock={describeUnavailableScriptBlock} />
    </NodeConfigCustomizationContext.Provider>
  )
}

export const NodeConfigPanel = ({ workflowId }: NodeConfigPanelProps) => (
  <EditorStoreBridge>
    <Panel workflowId={workflowId} />
  </EditorStoreBridge>
)
