import type { PortTypeName, PortTypeRegistry } from '@reeve-iot/workflow-core'

export { parseDynamicPorts } from '@reeve-iot/workflow-core'
export type { PortInfo } from '@reeve-iot/workflow-core'

export function readStoredPortType(portTypes: PortTypeRegistry, type: unknown): PortTypeName {
  return typeof type === 'string' ? portTypes.normalize(type) : ''
}
