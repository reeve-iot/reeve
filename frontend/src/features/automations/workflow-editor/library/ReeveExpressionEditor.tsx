import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { indexDraftAnalysis } from '@reeve-iot/workflow-core'
import type { PortValueEditorContext } from '@reeve-iot/workflow-mui'
import { ExpressionEditor, type ExpressionAutocompleteNode } from '../components/ExpressionEditor'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { expressionFindings, upstreamNodes, type UpstreamNode } from './upstreamOutputs'
import { problemText } from '../utils/problemText'
import { rootCanvasNodes } from '../utils/findingCanvas'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'

function useUpstreamNodes(): readonly UpstreamNode[] | undefined {
  const selectedNodeId = useWorkflowEditorStore((s) => s.selectedNodeId)
  const nodes = useWorkflowEditorStore((s) => s.nodes)
  const edges = useWorkflowEditorStore((s) => s.edges)
  const blockTypes = useWorkflowEditorStore((s) => s.blockTypes)
  const canvasStack = useWorkflowEditorStore((s) => s.canvasStack)
  const workflowInputParams = useWorkflowEditorStore((s) => s.workflowInputParams)
  const analysis = useWorkflowEditorStore((s) => s.analysis)
  return useMemo(
    () => (selectedNodeId === null
      ? undefined
      : upstreamNodes({
        nodeId: selectedNodeId, nodes, edges, blockTypes, canvasStack, workflowInputParams,
        analysis: indexDraftAnalysis(analysis),
      })),
    [selectedNodeId, nodes, edges, blockTypes, canvasStack, workflowInputParams, analysis],
  )
}

function useCompileFindings(
  fieldName: string, schema: readonly ExpressionAutocompleteNode[] | undefined,
): readonly string[] | undefined {
  const selectedNodeId = useWorkflowEditorStore((s) => s.selectedNodeId)
  const canvasStack = useWorkflowEditorStore((s) => s.canvasStack)
  const analysis = useWorkflowEditorStore((s) => s.analysis)
  const revision = useWorkflowEditorStore((s) => s.revision)
  const nodes = useWorkflowEditorStore((s) => s.nodes)
  const edges = useWorkflowEditorStore((s) => s.edges)
  const blockTypes = useWorkflowEditorStore((s) => s.blockTypes)
  return useMemo(
    () => (selectedNodeId === null
      ? undefined
      : expressionFindings({
        analysis, revision, canvasStack, nodeId: selectedNodeId, fieldName,
        wordProblem: (problem) => problemText(problem, rootCanvasNodes(nodes, edges, canvasStack), blockTypes, schema),
      })),
    [selectedNodeId, canvasStack, analysis, revision, fieldName, nodes, edges, blockTypes, schema],
  )
}

function useScopeVariables(fieldName: string): readonly string[] | undefined {
  const selectedNodeId = useWorkflowEditorStore((s) => s.selectedNodeId)
  const nodes = useWorkflowEditorStore((s) => s.nodes)
  const blockTypes = useWorkflowEditorStore((s) => s.blockTypes)
  return useMemo(() => {
    const blockTypeId = nodes.find((n) => n.id === selectedNodeId)?.blockTypeId
    const input = blockTypes.find((bt) => bt.blockTypeId === blockTypeId)?.inputs.find((i) => i.name === fieldName)
    return input?.scopeVariables?.map((variable) => variable.name)
  }, [selectedNodeId, nodes, blockTypes, fieldName])
}

export function ReeveExpressionEditor({
  label, fieldName, expressionBody, onChange, contextScope,
}: PortValueEditorContext & { expressionBody: string; contextScope: string }) {
  const schemaQuery = useQuery({
    queryKey: queryKeys.expressionContextSchema(contextScope),
    queryFn: ({ signal }) => apiClient.expressions.getContextSchema(contextScope, signal),
    staleTime: 60_000,
  })
  const upstream = useUpstreamNodes()
  const schema = schemaQuery.data?.namespaces as ExpressionAutocompleteNode[] | undefined
  const compileFindings = useCompileFindings(fieldName, schema)
  const scopeVariables = useScopeVariables(fieldName)
  return (
    <ExpressionEditor
      value={expressionBody}
      onChange={(next) => { onChange(`expr:${next}`) }}
      schema={schema}
      contextScope={contextScope}
      ariaLabel={`${label} expression`}
      upstream={upstream}
      compileFindings={compileFindings}
      scopeVariables={scopeVariables}
    />
  )
}
