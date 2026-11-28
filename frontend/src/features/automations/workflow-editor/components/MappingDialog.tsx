import { MappingCustomizationContext, MappingDialog as LibraryMappingDialog, NodePortCustomizationContext } from '@reeve-iot/workflow-mui'
import { EditorStoreBridge } from '../library/EditorStoreBridge'
import { REEVE_PORT_CUSTOMIZATION } from '../library/portCustomization'
import { REEVE_MAPPING_CUSTOMIZATION } from '../projection/projectionCustomization'

export const MappingDialog = ({ edgeId, onClose }: { edgeId: string; onClose: () => void }) => (
  <EditorStoreBridge>
    <NodePortCustomizationContext.Provider value={REEVE_PORT_CUSTOMIZATION}>
      <MappingCustomizationContext.Provider value={REEVE_MAPPING_CUSTOMIZATION}>
        <LibraryMappingDialog edgeId={edgeId} onClose={onClose} />
      </MappingCustomizationContext.Provider>
    </NodePortCustomizationContext.Provider>
  </EditorStoreBridge>
)
