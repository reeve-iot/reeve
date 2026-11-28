import React, { useEffect, useRef } from 'react'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import { useWorkflowEditorStore } from '../../automations/workflow-editor/store/workflowEditorStore'
import { WorkflowEditorStoreProvider } from '../../automations/workflow-editor/library/PortTypeVocabularyGate'
import { readStoredDefinitionText } from '@reeve-iot/workflow-core'
import { readStoredParameters } from '../../automations/workflow-editor/library/storedParameters'
import { WorkflowCanvas } from '../../automations/workflow-editor/components/WorkflowCanvas'
import { LoadedDocumentFaultNotice } from '../../automations/workflow-editor/components/LoadedDocumentFaultNotice'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'

interface BlueprintGraphPreviewProps {
  definitionJson: string | null | undefined
  inputParametersJson?: string | null
  outputParametersJson?: string | null
  height?: number | string
}

interface PreviewDocument {
  definitionJson: string
  inputParametersJson?: string | null
  outputParametersJson?: string | null
}

function BlueprintGraphPreviewInner({ definitionJson, inputParametersJson, outputParametersJson }: PreviewDocument) {
  const loadStoredWorkflow = useWorkflowEditorStore((s) => s.loadStoredWorkflow)
  const setWorkflowParams = useWorkflowEditorStore((s) => s.setWorkflowParams)
  const setBlockTypes = useWorkflowEditorStore((s) => s.setBlockTypes)
  const loaded = useRef(false)
  const blockTypesQuery = useQuery({
    queryKey: queryKeys.workflowBlocks,
    queryFn: () => apiClient.workflowBlocks.list(),
  })

  useEffect(() => {
    if (blockTypesQuery.data) setBlockTypes(blockTypesQuery.data)
  }, [blockTypesQuery.data, setBlockTypes])

  useEffect(() => {
    if (loaded.current) return
    loadStoredWorkflow(readStoredDefinitionText(definitionJson))
    setWorkflowParams(readStoredParameters(inputParametersJson), readStoredParameters(outputParametersJson))
    loaded.current = true
  }, [definitionJson, inputParametersJson, outputParametersJson, loadStoredWorkflow, setWorkflowParams])

  return (
    <>
      <LoadedDocumentFaultNotice overlay />
      <WorkflowCanvas onCanvasClick={() => {}} readOnly />
    </>
  )
}

export const BlueprintGraphPreview: React.FC<BlueprintGraphPreviewProps> = ({
  definitionJson,
  inputParametersJson,
  outputParametersJson,
  height = 320,
}) => {
  if (!definitionJson) {
    return (
      <Box
        sx={{
          height,
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'center',
          bgcolor: 'action.hover',
          borderRadius: 1,
        }}
        data-testid="blueprint-graph-preview"
      >
        <Typography variant="body2" color="textSecondary">
          No workflow graph available
        </Typography>
      </Box>
    )
  }

  return (
    <Box
      sx={{ height, position: 'relative', borderRadius: 1, overflow: 'hidden', bgcolor: 'background.paper' }}
      data-testid="blueprint-graph-preview"
    >
      <WorkflowEditorStoreProvider>
        <BlueprintGraphPreviewInner
          definitionJson={definitionJson}
          inputParametersJson={inputParametersJson}
          outputParametersJson={outputParametersJson}
        />
      </WorkflowEditorStoreProvider>
    </Box>
  )
}
