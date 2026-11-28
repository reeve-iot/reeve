import { ERROR_OUTPUT_NAME } from '@reeve-iot/workflow-core'
import type { WorkflowNode, WorkflowParameter } from '@reeve-iot/workflow-core'
import type { WorkflowBlockTypeResponse } from '../../../../contracts/generated/automations'

const PORT_THE_NODE_LACKS = 'wire-port-unknown'

export function describeNodePort(
  ruleId: string,
  portName: string,
  node: WorkflowNode | undefined,
  type: WorkflowBlockTypeResponse | undefined,
): string {
  if (ruleId === PORT_THE_NODE_LACKS) return `port '${portName}'`
  const kinds: string[] = []
  const input = type?.inputs.find((port) => port.name === portName)?.displayName
    ?? type?.configurationSchema.find((field) => field.name === portName)?.label
  if (input !== undefined) kinds.push(`input '${input}'`)
  const declared = node?.outputPorts?.find((port) => port.name === portName)
  const output = type?.outputs.find((port) => port.name === portName)?.displayName
    ?? (declared === undefined ? undefined : declared.displayName ?? declared.name)
    ?? (portName === ERROR_OUTPUT_NAME ? portName : undefined)
  if (output !== undefined) kinds.push(`output '${output}'`)
  if (type?.typeParameters?.some((parameter) => parameter.name === portName)) kinds.push(`type argument '${portName}'`)
  return kinds.length === 1 ? kinds[0] : `port '${portName}'`
}

export function describeWorkflowParameter(
  portName: string,
  inputs: readonly WorkflowParameter[],
  outputs: readonly WorkflowParameter[],
): string {
  const isInput = inputs.some((parameter) => parameter.name === portName)
  const isOutput = outputs.some((parameter) => parameter.name === portName)
  if (isInput === isOutput) return `General, port '${portName}'`
  return `Workflow ${isInput ? 'input' : 'output'} '${portName}'`
}
