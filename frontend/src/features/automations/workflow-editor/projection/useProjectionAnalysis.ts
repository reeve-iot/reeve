import { useMemo } from 'react'
import { draftAnalysisFreshness, indexDraftAnalysis } from '@reeve-iot/workflow-core'
import { ApiError } from '../../../../lib/http'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'

export interface ProjectionAnalysis {
  findings: readonly string[]
  projection: string | undefined
  expression: string | undefined
  freshness: 'none' | 'current' | 'stale'
  failed: boolean
  refusal: string | undefined
}

export function useProjectionAnalysis(nodeId: string, portName: string): ProjectionAnalysis {
  const analysis = useWorkflowEditorStore((s) => s.analysis)
  const revision = useWorkflowEditorStore((s) => s.revision)
  const canvasStack = useWorkflowEditorStore((s) => s.canvasStack)
  const analysisError = useWorkflowEditorStore((s) => s.analysisError)
  const failed = analysisError != null
  const refusal = analysisError instanceof ApiError && analysisError.status === 403 ? analysisError.message : undefined
  return useMemo(() => {
    const index = indexDraftAnalysis(analysis)
    const canvasPath = canvasStack.map((frame) => ({ nodeId: frame.parentNodeId, branchName: frame.subCanvasName }))
    const port = index.port(canvasPath, nodeId, 'inputs', portName)
    return {
      findings: index.findings(canvasPath, nodeId, portName),
      projection: port?.projection,
      expression: port?.expression,
      freshness: draftAnalysisFreshness(analysis, revision),
      failed,
      refusal,
    }
  }, [analysis, revision, canvasStack, nodeId, portName, failed, refusal])
}
