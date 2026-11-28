import type { BlockTypeDescriptor } from '@reeve-iot/workflow-core'
import { SUBWORKFLOW_BLOCK_ID } from '../components/deviceCapabilityBlocks'

const TRY_CATCH_BRANCH_SETS: string[][] = [['Finally'], ['Try', 'Catch']]

export function adaptReeveBlockType(blockType: BlockTypeDescriptor): BlockTypeDescriptor {
  if (blockType.blockTypeId === 'TryCatch') {
    return { ...blockType, outputSatisfyingBranchSets: TRY_CATCH_BRANCH_SETS }
  }
  if (blockType.blockTypeId === SUBWORKFLOW_BLOCK_ID) {
    return { ...blockType, runsWorkflowFrom: 'WorkflowId' }
  }
  return blockType
}
