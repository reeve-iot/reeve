import { visibleNodeName, type BlockTypeDescriptor, type WorkflowNode } from '@reeve-iot/workflow-core'
import { referenceNames } from '../../../helpers/helperReferences'
import type { ExpressionAutocompleteNode } from '../components/ExpressionEditor'
import { labelOfBlockId } from './blockLabels'
import { allNodes } from './findingCanvas'

export interface ProblemToWord {
  ruleId?: string
  message: string
  nodeId: string | null
}

const OPEN_TYPE_RULE = 'type-parameter-unbound'
const RULES_LISTING_IDS = new Set(['extra-root', 'unreachable'])
const CHOICE_BY_BLOCK_TYPE: Record<string, string> = {
  GetProperty: 'a property',
  SetProperty: 'a property',
  WaitForProperty: 'a property',
  SetHelperValue: 'a helper',
}

const escaped = (text: string) => text.replace(/[.*+?^${}()|[\]\\]/g, String.raw`\$&`)

export function problemText(
  problem: ProblemToWord,
  rootNodes: readonly WorkflowNode[],
  blockTypes: readonly BlockTypeDescriptor[],
  schema?: readonly ExpressionAutocompleteNode[],
): string {
  const nodes = allNodes(rootNodes)
  const labelOf = (nodeId: string) => labelOfBlockId(nodeId, rootNodes, blockTypes) ?? nodeId
  if (problem.ruleId === OPEN_TYPE_RULE) {
    const choice = missingChoice(problem.nodeId, nodes, blockTypes, labelOf)
    if (choice !== null) return choice
  }
  return nodes.filter((node) => problem.message.includes(node.id)).reduce((message, node) => {
    const label = () => labelOf(node.id)
    const id = escaped(node.id)
    const named = message
      .replace(new RegExp(String.raw`${escaped(visibleNodeName(node, blockTypes))} \(${id}(?: in [^)]*)?\)`, 'g'), label)
      .replace(new RegExp(`(node )'${id}'`, 'gi'), (_, noun: string) => `${noun}'${label()}'`)
    return problem.ruleId !== undefined && RULES_LISTING_IDS.has(problem.ruleId)
      ? named.replace(new RegExp(`(?<=[:,] )${id}(?=[,.])`, 'g'), label)
      : named
  }, referenceNames(schema).text(problem.message))
}

function missingChoice(
  nodeId: string | null,
  nodes: readonly WorkflowNode[],
  blockTypes: readonly BlockTypeDescriptor[],
  labelOf: (nodeId: string) => string,
): string | null {
  const open = nodes.filter((node) => node.blockTypeId in CHOICE_BY_BLOCK_TYPE
    && blockTypes.find((type) => type.blockTypeId === node.blockTypeId)?.typeParameters
      ?.some((parameter) => node.typeArguments?.[parameter.name] === undefined))
  const own = open.find((node) => node.id === nodeId)
  const target = own ?? open[0]
  if (target === undefined) return null
  const place = own ? 'this block' : `'${labelOf(target.id)}'`
  return `Choose ${CHOICE_BY_BLOCK_TYPE[target.blockTypeId]} in ${place} first: the type of its value depends on it.`
}
