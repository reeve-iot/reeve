import type { BlockTypeDescriptor } from '@reeve-iot/workflow-core'
import { SUBWORKFLOW_BLOCK_ID } from '../components/deviceCapabilityBlocks'

const EXPRESSION_PREFIX = 'expr:'

const TRY_CATCH_BRANCH_SETS: string[][] = [['Finally'], ['Try', 'Catch']]

function openExpressionInputsAsExpressions(blockType: BlockTypeDescriptor): BlockTypeDescriptor {
  const expressionInputs = new Set(blockType.inputs.filter((input) => input.type.startsWith('Expression<')).map((input) => input.name))
  if (expressionInputs.size === 0) return blockType
  return {
    ...blockType,
    configurationSchema: blockType.configurationSchema?.map((field) =>
      expressionInputs.has(field.name) && !field.defaultValue ? { ...field, defaultValue: EXPRESSION_PREFIX } : field),
  }
}

export function adaptReeveBlockType(served: BlockTypeDescriptor): BlockTypeDescriptor {
  const blockType = openExpressionInputsAsExpressions(served)
  if (blockType.blockTypeId === 'TryCatch') {
    return { ...blockType, outputSatisfyingBranchSets: TRY_CATCH_BRANCH_SETS }
  }
  if (blockType.blockTypeId === SUBWORKFLOW_BLOCK_ID) {
    return { ...blockType, runsWorkflowFrom: 'WorkflowId' }
  }
  return blockType
}
