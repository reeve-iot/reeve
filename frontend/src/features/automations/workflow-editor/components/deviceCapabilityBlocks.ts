export const RAW_DEVICE_PROPERTY_BLOCK_IDS = {
  get: 'GetRawDeviceProperty',
  set: 'SetRawDeviceProperty',
} as const

const RAW_BLOCK_ID_SET = new Set<string>(Object.values(RAW_DEVICE_PROPERTY_BLOCK_IDS))

export function isRawDevicePropertyBlock(blockTypeId: string): boolean {
  return RAW_BLOCK_ID_SET.has(blockTypeId)
}

export const SUBWORKFLOW_BLOCK_ID = 'SubWorkflow'

export function isSubWorkflowBlock(blockTypeId: string): boolean {
  return blockTypeId === SUBWORKFLOW_BLOCK_ID
}

export function isConfigOwnedInputPort(blockTypeId: string, portName: string): boolean {
  return isSubWorkflowBlock(blockTypeId) && portName === 'WorkflowId'
}
