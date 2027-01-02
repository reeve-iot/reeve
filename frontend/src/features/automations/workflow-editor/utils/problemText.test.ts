import { describe, expect, it } from 'vitest'
import type { BlockTypeDescriptor, WorkflowNode } from '@reeve-iot/workflow-core'
import { problemText } from './problemText'

const FIRST = '0f6e1c52-7a1b-4c0e-9d53-111111111111'
const SECOND = '0f6e1c52-7a1b-4c0e-9d53-222222222222'
const WAIT = '0f6e1c52-7a1b-4c0e-9d53-333333333333'
const HELPER = '0f6e1c52-7a1b-4c0e-9d53-444444444444'

const type = (blockTypeId: string, displayName: string, typeParameters: string[] = []) => ({
  blockTypeId, displayName, description: '', category: '', inputs: [], outputs: [], hasDynamicPorts: false,
  configurationSchema: [], subCanvasNames: [], subCanvasInputs: {}, subCanvasOutputs: {}, supportsDeclaredOutputs: false,
  typeParameters: typeParameters.map((name) => ({ name })),
}) as BlockTypeDescriptor
const blockTypes = [
  type('Compare', 'Compare'), type('WaitForProperty', 'Wait For Property', ['T']), type('SetHelperValue', 'Set Helper Value', ['T']),
]
const node = (id: string, blockTypeId: string, typeArguments?: Record<string, string>) =>
  ({ id, blockTypeId, position: { x: 0, y: 0 }, configuration: {}, ...(typeArguments ? { typeArguments } : {}) }) as WorkflowNode
const nodes = [node(FIRST, 'Compare'), node(SECOND, 'Compare'), node(WAIT, 'WaitForProperty')]

const text = (problem: Partial<Parameters<typeof problemText>[0]>, root = nodes) =>
  problemText({ ruleId: 'some-rule', message: '', nodeId: null, ...problem }, root, blockTypes)

describe('problemText', () => {
  it('counts blocks of one name instead of showing their ids', () => {
    expect(text({ message: `Node 'Compare (${SECOND})' has no incoming connection` }))
      .toBe("Node 'Compare (2 of 2)' has no incoming connection")
  })

  it('names the block where a message quotes only its id', () => {
    expect(text({ message: `node '${WAIT}' publishes no output 'Level'` })).toBe("node 'Wait For Property' publishes no output 'Level'")
  })

  it('names the blocks a structure problem lists', () => {
    expect(text({ ruleId: 'extra-root', message: `These nodes have no incoming connection: ${FIRST}, ${WAIT}.` }))
      .toBe('These nodes have no incoming connection: Compare (1 of 2), Wait For Property.')
  })

  it('leaves a port alone that has the name of a block id', () => {
    expect(text({ message: "input 'in' is missing" }, [node('in', 'Compare')])).toBe("input 'in' is missing")
  })

  it('asks for the property of the block whose type is still open', () => {
    expect(text({ ruleId: 'type-parameter-unbound', nodeId: WAIT, message: "the type of 'value' names the type parameter 'T', which nothing binds" }))
      .toBe('Choose a property in this block first: the type of its value depends on it.')
  })

  it('names the block to set up when another block reads its value', () => {
    expect(text(
      { ruleId: 'type-parameter-unbound', nodeId: FIRST, message: "names the type parameter 'T', which nothing binds" },
      [node(FIRST, 'Compare'), node(HELPER, 'SetHelperValue')],
    )).toBe("Choose a helper in 'Set Helper Value' first: the type of its value depends on it.")
  })

  it('keeps the original message when no block has its type open', () => {
    const message = "names the type parameter 'T', which nothing binds"
    expect(text({ ruleId: 'type-parameter-unbound', nodeId: WAIT, message }, [node(WAIT, 'WaitForProperty', { T: 'Number' })])).toBe(message)
  })
})

describe('problemText with named blocks', () => {
  const named = (id: string, displayName: string, blockTypeId = 'Compare') => ({ ...node(id, blockTypeId), displayName }) as WorkflowNode
  const loop = (body: WorkflowNode[]) => ({ ...node('loop', 'Compare'), subCanvases: { Body: { nodes: body, edges: [] } } }) as WorkflowNode

  it('counts only blocks of the same visible name, a named block leaving the count of its type', () => {
    const root = [named(FIRST, 'Gate'), node(SECOND, 'Compare'), node(HELPER, 'Compare')]

    expect(text({ message: `Node 'Gate' and node 'Compare (${SECOND})' disagree (${FIRST})` }, root))
      .toBe(`Node 'Gate' and node 'Compare (1 of 2)' disagree (${FIRST})`)
    expect(text({ message: `node '${FIRST}' and node '${SECOND}'` }, root)).toBe("node 'Gate' and node 'Compare (1 of 2)'")
  })

  it('counts two blocks that carry one name', () => {
    expect(text({ message: `Node 'Gate (${SECOND})' has no incoming connection` }, [named(FIRST, 'Gate'), named(SECOND, 'Gate')]))
      .toBe("Node 'Gate (2 of 2)' has no incoming connection")
  })

  it('names a block of a sub-canvas and the named container it sits in', () => {
    const root = [{ ...loop([named(SECOND, 'Gate (inner)')]), displayName: 'Every room' } as WorkflowNode]

    expect(text({ message: `Node 'Gate (inner) (${SECOND} in loop→Body)' has no incoming connection` }, root))
      .toBe("Node 'Gate (inner) in Body of Every room' has no incoming connection")
  })
})

describe('problemText with helpers', () => {
  const ID = '0123456789abcdef0123456789abcdef'
  const schema = [{
    name: 'helper', type: 'namespace',
    children: [{ name: ID, type: 'Number', reference: ID, label: 'Lamp → armed' }],
  }]

  it('shows the name of a helper where the message holds its id', () => {
    expect(problemText({ message: `'helper.${ID}' is not published here`, nodeId: null }, nodes, blockTypes, schema))
      .toBe("'Lamp → armed' is not published here")
  })

  it('keeps the message while the names are not read', () => {
    const message = `'helper.${ID}' is not published here`

    expect(text({ message })).toBe(message)
  })
})
