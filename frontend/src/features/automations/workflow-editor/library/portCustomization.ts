import type { NodePortCustomization } from '@reeve-iot/workflow-mui'
import { isConfigOwnedInputPort } from '../components/deviceCapabilityBlocks'

export const REEVE_PORT_CUSTOMIZATION: NodePortCustomization = {
  isInputPortHidden: (node, portName) => isConfigOwnedInputPort(node.blockTypeId, portName),
}
