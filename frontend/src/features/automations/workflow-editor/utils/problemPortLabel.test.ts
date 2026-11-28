import { describe, expect, it } from 'vitest'
import type { WorkflowNode } from '@reeve-iot/workflow-core'
import type { WorkflowBlockTypeResponse } from '../../../../contracts/generated/automations'
import { describeNodePort, describeWorkflowParameter } from './problemPortLabel'

const type: WorkflowBlockTypeResponse = {
  blockTypeId: 'Probe',
  displayName: 'Probe',
  description: '',
  category: 'Test',
  inputs: [{ name: 'In', displayName: 'Reading', type: 'Number', isRequired: true }],
  outputs: [{ name: 'Out', displayName: 'Result', type: 'Number', isRequired: false }],
  configurationSchema: [{ name: 'Mode', label: 'Mode of reading', type: 'String', required: false, defaultValue: null, description: null }],
  subCanvasNames: [],
  subCanvasInputs: {},
  subCanvasOutputs: {},
  hasDynamicPorts: false,
  supportsDeclaredOutputs: true,
  typeParameters: [{ name: 'T', constraints: [] }],
}
const node: WorkflowNode = {
  id: 'probe',
  blockTypeId: 'Probe',
  position: { x: 0, y: 0 },
  configuration: {},
  outputPorts: [{ name: 'Extra', type: 'String' }, { name: 'In', type: 'String' }],
}

describe('describeNodePort', () => {
  it.each([
    ['In', 'port', "port 'In'"],
    ['Mode', 'input', "input 'Mode of reading'"],
    ['Out', 'output', "output 'Result'"],
    ['Extra', 'output', "output 'Extra'"],
    ['T', 'type argument', "type argument 'T'"],
    ['Gone', 'port', "port 'Gone'"],
  ])('names %s of the node as a %s', (portName, _kind, label) => {
    expect(describeNodePort('some-rule', portName, node, type)).toBe(label)
  })

  it('names a port the rule says the node lacks neutrally', () => {
    expect(describeNodePort('wire-port-unknown', 'Mode', node, type)).toBe("port 'Mode'")
  })
})

describe('describeWorkflowParameter', () => {
  const parameter = (name: string) => ({ name, displayName: name, type: 'Number', isRequired: false })

  it('names an input or an output parameter by the list it is in, and one in both or neither neutrally', () => {
    expect(describeWorkflowParameter('a', [parameter('a')], [])).toBe("Workflow input 'a'")
    expect(describeWorkflowParameter('b', [], [parameter('b')])).toBe("Workflow output 'b'")
    expect(describeWorkflowParameter('c', [parameter('c')], [parameter('c')])).toBe("General, port 'c'")
    expect(describeWorkflowParameter('d', [], [])).toBe("General, port 'd'")
  })
})
