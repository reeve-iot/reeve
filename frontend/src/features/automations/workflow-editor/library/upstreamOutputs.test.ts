import { describe, expect, it } from 'vitest'
import { WORKFLOW_INPUT_NODE_ID, indexDraftAnalysis } from '@reeve-iot/workflow-core'
import type {
  BlockTypeDescriptor, CanvasFrame, DraftAnalysis, DraftAnalysisDiagnostic, WorkflowEdge, WorkflowNode,
} from '@reeve-iot/workflow-core'
import {
  createReferenceableId, describePreviousReads, expressionFindings, isReferenceableNodeId, previousReadProblem,
  upstreamNodes,
} from './upstreamOutputs'
import type { UpstreamNode } from './upstreamOutputs'

const block = (blockTypeId: string, displayName: string, outputs: BlockTypeDescriptor['outputs']): BlockTypeDescriptor => ({
  blockTypeId, displayName, description: '', category: 'Test', inputs: [], outputs, hasDynamicPorts: false,
  configurationSchema: [], subCanvasNames: [], subCanvasInputs: {}, subCanvasOutputs: {},
}) as BlockTypeDescriptor

const BLOCKS = [
  block('WorkflowInput', 'Workflow Input', []),
  block('GetProperty', 'Get Property', [{ name: 'Value', displayName: 'Value', type: '$T', isRequired: false }]),
  block('Delay', 'Delay', [{ name: 'Elapsed', displayName: 'Elapsed', type: 'Number', isRequired: false }]),
  block('IfElse', 'If / Else', []),
]

const node = (id: string, blockTypeId: string, extra: Partial<WorkflowNode> = {}): WorkflowNode =>
  ({ id, blockTypeId, position: { x: 0, y: 0 }, configuration: {}, ...extra })
const edge = (sourceNodeId: string, targetNodeId: string): WorkflowEdge =>
  ({ id: `${sourceNodeId}-${targetNodeId}`, sourceNodeId, targetNodeId, mappings: {} })

const upstreamOf = (
  nodeId: string, nodes: WorkflowNode[], edges: WorkflowEdge[], analysis?: DraftAnalysis, canvasStack: CanvasFrame[] = [],
) =>
  upstreamNodes({
    nodeId, nodes, edges, blockTypes: BLOCKS, canvasStack, workflowInputParams: [],
    analysis: analysis ? indexDraftAnalysis(analysis) : undefined,
  })

const valueAnalysis = (canvasPath: DraftAnalysis['nodes'][number]['canvasPath'], effective: string) => ({
  canvasPath, nodeId: 'read', typeArguments: { T: effective }, inputs: [],
  outputs: [{ name: 'Value', declared: '$T', effective, state: 'bound' as const, unbound: [] }],
})

describe('createReferenceableId', () => {
  it('gives ids an expression can name, and draws again while one is taken', () => {
    const drawn: string[] = []
    const id = createReferenceableId((candidate) => {
      drawn.push(candidate)
      return drawn.length < 3
    })

    expect(drawn).toHaveLength(3)
    expect(id).toBe(drawn[2])
    for (const candidate of drawn) expect(isReferenceableNodeId(candidate)).toBe(true)
  })

  it('refuses the ids the lexer cannot read inside ${…}', () => {
    expect(isReferenceableNodeId('2a49d56d-e4cd-4f3a-9b1c-0123456789ab')).toBe(false)
    expect(isReferenceableNodeId('Get Property')).toBe(false)
    expect(isReferenceableNodeId('a.b')).toBe(false)
    expect(isReferenceableNodeId('read')).toBe(true)
    expect(isReferenceableNodeId('t_set')).toBe(true)
  })
})

describe('upstreamNodes', () => {
  const nodes = [
    node(WORKFLOW_INPUT_NODE_ID, 'WorkflowInput'),
    node('read', 'GetProperty', { typeArguments: { T: 'Number' } }),
    node('wait', 'Delay'),
    node('branch', 'IfElse'),
    node('after', 'Delay'),
    node('aside', 'Delay'),
  ]
  const edges = [
    edge(WORKFLOW_INPUT_NODE_ID, 'read'), edge('read', 'wait'), edge('wait', 'branch'), edge('branch', 'after'),
    edge(WORKFLOW_INPUT_NODE_ID, 'aside'),
  ]

  it('lists the blocks wired before the node, nearest first, without the entry node or anything after it', () => {
    expect(upstreamOf('branch', nodes, edges).map((n) => n.id)).toEqual(['wait', 'read'])
  })

  it("types a type-parameter output by the node's argument, and the draft analysis wins over it", () => {
    expect(upstreamOf('branch', nodes, edges).find((n) => n.id === 'read')?.outputs).toEqual([{ name: 'Value', type: 'Number' }])

    const analysis: DraftAnalysis = {
      revision: 0,
      registryGeneration: 0,
      nodes: [{
        canvasPath: [], nodeId: 'read', typeArguments: { T: 'Int' }, inputs: [],
        outputs: [{ name: 'Value', declared: '$T', effective: 'Int', state: 'bound', unbound: [] }],
      }],
      diagnostics: [],
    }
    expect(upstreamOf('branch', nodes, edges, analysis).find((n) => n.id === 'read')?.outputs).toEqual([{ name: 'Value', type: 'Int' }])
  })

  it('lists and types the blocks of an open sub-canvas by that canvas, never the parent canvas', () => {
    const body = [node('read', 'GetProperty'), node('act', 'Delay')]
    const stack: CanvasFrame[] = [{ parentNodeId: 'loop', subCanvasName: 'Body', nodes: [node('read', 'GetProperty')], edges: [] }]
    const analysis: DraftAnalysis = {
      revision: 0,
      registryGeneration: 0,
      nodes: [valueAnalysis([], 'String'), valueAnalysis([{ nodeId: 'loop', branchName: 'Body' }], 'Int')],
      diagnostics: [],
    }

    expect(upstreamOf('act', body, [edge('read', 'act')], analysis, stack))
      .toEqual([expect.objectContaining({ id: 'read', outputs: [{ name: 'Value', type: 'Int' }] })])
  })

  it('marks a node whose id an expression cannot hold', () => {
    for (const id of ['2a49d56d-e4cd-4f3a-9b1c-0123456789ab', 'light-on']) {
      const listed = upstreamOf('branch', [node(id, 'GetProperty'), node('branch', 'IfElse')], [edge(id, 'branch')])

      expect(listed).toEqual([expect.objectContaining({ id, label: 'Get Property', referenceable: false })])
    }
  })
})

describe('previousReadProblem', () => {
  const upstream: UpstreamNode[] = [
    { id: 'n3f9a2b7c41d0', label: 'Get Property', referenceable: true, outputs: [{ name: 'Value', type: 'Number' }] },
  ]

  it('passes reads of wired blocks and names each as the canvas does', () => {
    const body = '${previous.n3f9a2b7c41d0.Value} > 1000 && ${parameter.Armed}'

    expect(previousReadProblem(body, upstream)).toBeNull()
    expect(describePreviousReads(body, upstream)).toEqual(['Get Property → Value'])
  })

  it('says why a read cannot compile', () => {
    expect(previousReadProblem('${previous.Get Property.Value} > 1', upstream)).toMatch(/block's name, not its id/)
    expect(previousReadProblem('${previous.elsewhere.Value}', upstream)).toMatch(/not a block wired before this one/)
    expect(previousReadProblem('${previous.n3f9a2b7c41d0.Status}', upstream)).toMatch(/Get Property has no output 'Status'/)
  })
})

describe('expressionFindings', () => {
  const finding = (extra: Partial<DraftAnalysisDiagnostic>): DraftAnalysisDiagnostic => ({
    ruleId: 'expression-out-of-scope', message: 'm', nodeId: 'branch', portName: null, canvasPath: [], ...extra,
  })
  const answer = (revision: number, diagnostics: DraftAnalysisDiagnostic[]): DraftAnalysis =>
    ({ revision, registryGeneration: 0, nodes: [], diagnostics })
  const findingsOf = (analysis: DraftAnalysis | null, revision = 3, canvasStack: CanvasFrame[] = []) =>
    expressionFindings({ analysis, revision, canvasStack, nodeId: 'branch', fieldName: 'Condition' })

  it("answers the compile's expression findings on this node and field", () => {
    const analysis = answer(3, [
      finding({ message: "references 'helper.Kitchen.Nope', which does not exist" }),
      finding({ ruleId: 'expression-result-type-mismatch', portName: 'Condition', message: 'yields Number' }),
      finding({ ruleId: 'expression-result-type-mismatch', portName: 'Other', message: 'another field' }),
      finding({ ruleId: 'required-input-missing', message: 'not an expression' }),
      finding({ nodeId: 'read', message: 'another node' }),
      finding({ canvasPath: [{ nodeId: 'loop', branchName: 'Body' }], message: 'another canvas' }),
    ])

    expect(findingsOf(analysis)).toEqual(["references 'helper.Kitchen.Nope', which does not exist", 'yields Number'])
    expect(findingsOf(answer(3, []))).toEqual([])
  })

  it('answers nothing while no answer describes the draft on screen', () => {
    expect(findingsOf(null)).toBeUndefined()
    expect(findingsOf(answer(2, [finding({})]))).toBeUndefined()
  })

  it('reads the open sub-canvas by its path', () => {
    const stack: CanvasFrame[] = [{ parentNodeId: 'loop', subCanvasName: 'Body', nodes: [], edges: [] }]
    const analysis = answer(3, [finding({ canvasPath: [{ nodeId: 'loop', branchName: 'Body' }], message: 'in the body' })])

    expect(findingsOf(analysis, 3, stack)).toEqual(['in the body'])
    expect(findingsOf(analysis)).toEqual([])
  })
})

describe('upstreamNodes with named blocks', () => {
  const nodes = [node('a', 'Delay', { displayName: 'Settle' }), node('b', 'Delay'), node('branch', 'IfElse')]
  const listed = () => upstreamOf('branch', nodes, [edge('a', 'branch'), edge('b', 'branch')])

  it('lists a named block by its name and an unnamed one by its type', () => {
    expect(listed().map((n) => [n.id, n.label])).toEqual([['a', 'Settle'], ['b', 'Delay']])
    expect(describePreviousReads('${previous.a.Elapsed} > ${previous.b.Elapsed}', listed()))
      .toEqual(['Settle → Elapsed', 'Delay → Elapsed'])
  })

  it('says that a read by the own name or by the type name is not a read by id', () => {
    const named = listed().filter((n) => n.id === 'a')

    expect(previousReadProblem('${previous.Settle.Elapsed} > 1', named)).toMatch(/block's name, not its id/)
    expect(previousReadProblem('${previous.Delay.Elapsed} > 1', named)).toMatch(/block's name, not its id/)
  })
})
