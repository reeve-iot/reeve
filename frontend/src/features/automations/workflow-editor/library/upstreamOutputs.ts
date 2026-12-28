import {
  WORKFLOW_INPUT_BLOCK_TYPE_ID,
  WORKFLOW_OUTPUT_BLOCK_TYPE_ID,
  buildPortTypeScopes,
  createDefaultId,
  createPortTypeResolver,
  draftAnalysisFreshness,
  parseDynamicPorts,
  visibleNodeName,
} from '@reeve-iot/workflow-core'
import type {
  BlockTypeDescriptor, CanvasFrame, CanvasPathSegment, DraftAnalysis, DraftAnalysisDiagnostic, DraftAnalysisIndex,
  WorkflowEdge, WorkflowNode, WorkflowParameter,
} from '@reeve-iot/workflow-core'

export interface UpstreamOutput {
  readonly name: string
  readonly type?: string
}

export interface UpstreamNode {
  readonly id: string
  readonly label: string
  readonly typeName?: string
  readonly referenceable: boolean
  readonly outputs: readonly UpstreamOutput[]
}

const REFERENCEABLE_ID = /^[\p{L}\p{Nd}_]+$/u

export const isReferenceableNodeId = (id: string): boolean => REFERENCEABLE_ID.test(id)

export function createReferenceableId(taken: (id: string) => boolean): string {
  for (;;) {
    const id = `n${createDefaultId().replaceAll('-', '').slice(0, 12)}`
    if (!taken(id)) return id
  }
}

export interface UpstreamNodesInput {
  readonly nodeId: string
  readonly nodes: readonly WorkflowNode[]
  readonly edges: readonly WorkflowEdge[]
  readonly blockTypes: readonly BlockTypeDescriptor[]
  readonly canvasStack: readonly CanvasFrame[]
  readonly workflowInputParams: readonly WorkflowParameter[]
  readonly analysis?: DraftAnalysisIndex
}

const isBoundary = (node: WorkflowNode) =>
  node.blockTypeId === WORKFLOW_INPUT_BLOCK_TYPE_ID || node.blockTypeId === WORKFLOW_OUTPUT_BLOCK_TYPE_ID

export function upstreamNodes(input: UpstreamNodesInput): UpstreamNode[] {
  const { nodeId, nodes, edges, blockTypes, canvasStack, workflowInputParams, analysis } = input
  const byId = new Map(nodes.map((n) => [n.id, n]))
  const seen = new Set([nodeId])
  const order: WorkflowNode[] = []
  for (let frontier = [nodeId]; frontier.length > 0;) {
    const next: string[] = []
    for (const target of frontier) {
      for (const edge of edges) {
        if (edge.targetNodeId !== target || seen.has(edge.sourceNodeId)) continue
        seen.add(edge.sourceNodeId)
        next.push(edge.sourceNodeId)
        const source = byId.get(edge.sourceNodeId)
        if (source && !isBoundary(source)) order.push(source)
      }
    }
    frontier = next
  }

  const resolver = createPortTypeResolver({
    scopes: buildPortTypeScopes({ nodes: [...nodes], edges: [...edges], canvasStack: [...canvasStack] }),
    blockTypes: [...blockTypes],
    workflowInputParams: [...workflowInputParams],
  })
  const canvasPath = canvasPathOf(canvasStack)

  return order.flatMap((node) => {
    const blockType = blockTypes.find((bt) => bt.blockTypeId === node.blockTypeId)
    if (!blockType) return []
    const declared = blockType.hasDynamicPorts
      ? parseDynamicPorts(node.configuration['OutputPorts'] as string | undefined)
      : blockType.outputs
    const authored = blockType.supportsDeclaredOutputs ? (node.outputPorts ?? []) : []
    const names = [...new Set([...declared, ...authored].map((p) => p.name))]
    const outputs = names.map((name): UpstreamOutput => {
      const type = analysis?.port(canvasPath, node.id, 'outputs', name)?.effective
        ?? resolver.resolveOutputType(0, node.id, name)
        ?? boundTypeArgument(node, declared.find((p) => p.name === name)?.type)
      return type ? { name, type } : { name }
    })
    return [{
      id: node.id, label: visibleNodeName(node, blockTypes), typeName: blockType.displayName,
      referenceable: isReferenceableNodeId(node.id), outputs,
    }]
  })
}

function boundTypeArgument(node: WorkflowNode, declared: string | undefined): string | undefined {
  const parameter = declared?.startsWith('$') ? declared.slice(1) : undefined
  return parameter ? node.typeArguments?.[parameter] : undefined
}

export const canvasPathOf = (canvasStack: readonly CanvasFrame[]): CanvasPathSegment[] =>
  canvasStack.map((f) => ({ nodeId: f.parentNodeId, branchName: f.subCanvasName }))

export interface ExpressionFindingsInput {
  readonly analysis: DraftAnalysis | null
  readonly revision: number
  readonly canvasStack: readonly CanvasFrame[]
  readonly nodeId: string
  readonly fieldName: string
  readonly wordProblem?: (problem: DraftAnalysisDiagnostic) => string
}

const isExpressionFinding = (d: DraftAnalysisDiagnostic, fieldName: string) =>
  (d.ruleId.startsWith('expression-') || (d.ruleId === 'type-parameter-unbound' && d.portName === null))
  && (d.portName === null || d.portName === fieldName)

export function expressionFindings(input: ExpressionFindingsInput): readonly string[] | undefined {
  const { analysis, revision, canvasStack, nodeId, fieldName, wordProblem = (problem) => problem.message } = input
  if (analysis === null || draftAnalysisFreshness(analysis, revision) !== 'current') return undefined
  const path = canvasPathOf(canvasStack)
  const samePath = (other: readonly CanvasPathSegment[]) => other.length === path.length
    && other.every((s, i) => s.nodeId === path[i]?.nodeId && s.branchName === path[i]?.branchName)
  return analysis.diagnostics
    .filter((d) => d.nodeId === nodeId && samePath(d.canvasPath) && isExpressionFinding(d, fieldName))
    .map(wordProblem)
}

const PREVIOUS_READ = /\$\{\s*previous\.([^.[\]}]+)\.([^.[\]}]+)/g

export function previousReadProblem(body: string, upstream: readonly UpstreamNode[]): string | null {
  for (const [, nodeRef = '', outputRef = ''] of body.matchAll(PREVIOUS_READ)) {
    const node = upstream.find((n) => n.id === nodeRef)
    if (!node) {
      const named = upstream.some((n) => n.label === nodeRef || n.typeName === nodeRef)
      return named
        ? `'${nodeRef}' is the block's name, not its id: pick its value from Insert value`
        : `'${nodeRef}' is not a block wired before this one: wire it before this block so it has run`
    }
    if (!node.outputs.some((o) => o.name === outputRef)) return `${node.label} has no output '${outputRef}'`
  }
  return null
}

export function describePreviousReads(body: string, upstream: readonly UpstreamNode[]): string[] {
  const reads = [...body.matchAll(PREVIOUS_READ)].map(([, nodeRef = '', outputRef = '']) =>
    `${upstream.find((n) => n.id === nodeRef)?.label ?? nodeRef} → ${outputRef}`)
  return [...new Set(reads)]
}
