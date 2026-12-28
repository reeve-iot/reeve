import { useCallback } from 'react'
import { useStoredBlocks } from '../useStoredBlocks'
import { agreedBlockName, ownBlockName, storedBlockAt } from '../workflow-editor/utils/storedBlocks'
import { callBlockSite, callFramesOf } from './callStack'

export function useExecutionBlockNames(workflowId: string, records: readonly { callStackJson?: string | null }[]) {
  const blocksOf = useStoredBlocks([
    workflowId,
    ...records.flatMap((record) => callFramesOf(record.callStackJson).map((frame) => frame.workflowId)),
  ])

  const blockName = useCallback(
    (record: { nodeId: string; blockTypeId: string; callStackJson?: string | null }) =>
      agreedBlockName(
        blocksOf(callFramesOf(record.callStackJson).at(-1)?.workflowId ?? workflowId),
        record.nodeId,
        record.blockTypeId,
      ),
    [blocksOf, workflowId],
  )

  const callBlockName = useCallback(
    (callerWorkflowId: string, node: string) => {
      const site = callBlockSite(node)
      const block = storedBlockAt(blocksOf(callerWorkflowId), site.canvasPath, site.id)
      return block === undefined ? undefined : ownBlockName(block)
    },
    [blocksOf],
  )

  return { blockName, callBlockName }
}
