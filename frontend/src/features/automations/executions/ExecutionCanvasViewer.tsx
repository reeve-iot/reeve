import { useEffect, useState, useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import CircularProgress from '@mui/material/CircularProgress'
import Alert from '@mui/material/Alert'
import Switch from '@mui/material/Switch'
import FormControlLabel from '@mui/material/FormControlLabel'
import Button from '@mui/material/Button'
import PlayArrowIcon from '@mui/icons-material/PlayArrow'
import PauseIcon from '@mui/icons-material/Pause'
import SkipNextIcon from '@mui/icons-material/SkipNext'
import SkipPreviousIcon from '@mui/icons-material/SkipPrevious'
import Slider from '@mui/material/Slider'
import { readStoredDefinitionText } from '@reeve-iot/workflow-core'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { WorkflowCanvas } from '../workflow-editor/components/WorkflowCanvas'
import { useWorkflowEditorStore } from '../workflow-editor/store/workflowEditorStore'
import { WorkflowEditorStoreProvider } from '../workflow-editor/library/PortTypeVocabularyGate'
import { LoadedDocumentFaultNotice } from '../workflow-editor/components/LoadedDocumentFaultNotice'
import { readStoredParameters } from '../workflow-editor/library/storedParameters'
import { agreedBlockName, readStoredBlocks } from '../workflow-editor/utils/storedBlocks'
import { useExecutionStream } from './useExecutionStream'
import type { RuntimeHighlight } from './useExecutionStream'
import type { WorkflowExecutionDetailResponse } from '../../../contracts/automationContracts'

export function ExecutionCanvasViewer(props: { execution: WorkflowExecutionDetailResponse }) {
  return (
    <WorkflowEditorStoreProvider>
      <ExecutionCanvasViewerInner {...props} />
    </WorkflowEditorStoreProvider>
  )
}

function ExecutionCanvasViewerInner({ execution }: { execution: WorkflowExecutionDetailResponse }) {
  const workflowId = execution.workflowId

  const workflowQuery = useQuery({
    queryKey: queryKeys.workflow(workflowId),
    queryFn: () => apiClient.workflows.get(workflowId),
  })

  const blockTypesQuery = useQuery({
    queryKey: queryKeys.workflowBlocks,
    queryFn: () => apiClient.workflowBlocks.list(),
  })

  const { loadStoredWorkflow, setBlockTypes, setWorkflowParams } = useWorkflowEditorStore()

  useEffect(() => {
    if (blockTypesQuery.data) {
      setBlockTypes(blockTypesQuery.data)
    }
  }, [blockTypesQuery.data, setBlockTypes])

  useEffect(() => {
    if (workflowQuery.data) {
      loadStoredWorkflow(readStoredDefinitionText(workflowQuery.data.definitionJson))
      setWorkflowParams(
        readStoredParameters(workflowQuery.data.inputParametersJson),
        readStoredParameters(workflowQuery.data.outputParametersJson),
      )
    }
  }, [workflowQuery.data, loadStoredWorkflow, setWorkflowParams])

  const isExecutionRunning = execution.status === 'Running'
  const [isLive, setIsLive] = useState(isExecutionRunning)

  const replayQuery = useQuery({
    queryKey: queryKeys.workflowExecutionReplay(workflowId, execution.id),
    queryFn: () => apiClient.workflows.getExecutionReplay(workflowId, execution.id),
    enabled: !isLive,
  })
  const [replayIndex, setReplayIndex] = useState(-1)
  const [isPlaying, setIsPlaying] = useState(false)

  const storedBlocks = useMemo(() => readStoredBlocks(workflowQuery.data?.definitionJson), [workflowQuery.data])
  const describeReplayed = (nodeId: string, nodeType: string) => {
    const name = agreedBlockName(storedBlocks, nodeId, nodeType)
    return name === undefined ? nodeType : `${name} · ${nodeType}`
  }

  const stream = useExecutionStream(workflowId, execution.id, isLive)

  const steps = useMemo(
    () => (replayQuery.data ?? []).filter((step) => !step.callStackJson),
    [replayQuery.data],
  )

  useEffect(() => {
    let timer: ReturnType<typeof setInterval> | undefined
    if (isPlaying && !isLive && steps.length > 0) {
      timer = setInterval(() => {
        setReplayIndex(prev => {
          if (prev >= steps.length - 1) {
            setIsPlaying(false)
            return prev
          }
          return prev + 1
        })
      }, 1000)
    }
    return () => {
      if (timer) clearInterval(timer)
    }
  }, [isPlaying, isLive, steps.length])

  const currentHighlights = useMemo<RuntimeHighlight[]>(() => {
    if (isLive) {
      return stream.highlights
    }

    if (replayIndex >= 0 && replayIndex < steps.length) {
      const step = steps[replayIndex]
      return [{
        nodeId: step.nodeId,
        status: step.status === 'Succeeded' ? 'success' : step.status === 'Failed' ? 'error' : 'running',
        inputsJson: step.inputsJson,
        outputsJson: step.outputsJson
      }]
    }

    return []
  }, [isLive, stream.highlights, replayIndex, steps])

  if (workflowQuery.isLoading || blockTypesQuery.isLoading) {
    return <CircularProgress sx={{ m: 4 }} />
  }
  if (workflowQuery.isError || blockTypesQuery.isError) {
    return <Alert severity="error">Failed to load workflow definition.</Alert>
  }

  return (
    <Box sx={{ width: '100%', height: 600, display: 'flex', flexDirection: 'column', border: '1px solid', borderColor: 'divider', borderRadius: 1, overflow: 'hidden' }}>
      <Box sx={{ p: 1, borderBottom: '1px solid', borderColor: 'divider', display: 'flex', alignItems: 'center', gap: 2, bgcolor: 'background.paper' }}>
        <FormControlLabel
          control={<Switch size="small" checked={isLive} onChange={e => setIsLive(e.target.checked)} />}
          label={<Typography variant="body2" sx={{ fontWeight: 600 }}>Live tracking</Typography>}
        />
        
        {!isLive && (
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flex: 1 }}>
            <Button 
              size="small" 
              variant="contained" 
              color={isPlaying ? 'warning' : 'primary'}
              onClick={() => setIsPlaying(!isPlaying)}
              startIcon={isPlaying ? <PauseIcon /> : <PlayArrowIcon />}
              disabled={steps.length === 0}
            >
              {isPlaying ? 'Pause' : 'Play'}
            </Button>
            
            <Button
              size="small"
              onClick={() => setReplayIndex(prev => Math.max(-1, prev - 1))}
              disabled={replayIndex <= -1 || isPlaying}
            >
              <SkipPreviousIcon fontSize="small" />
            </Button>
            
            <Box sx={{ width: 200, px: 2 }}>
              <Slider
                size="small"
                value={replayIndex}
                min={-1}
                max={steps.length - 1}
                onChange={(_, v) => setReplayIndex(v as number)}
                disabled={isPlaying || steps.length === 0}
                marks
              />
            </Box>
            
            <Button
              size="small"
              onClick={() => setReplayIndex(prev => Math.min(steps.length - 1, prev + 1))}
              disabled={replayIndex >= steps.length - 1 || isPlaying}
            >
              <SkipNextIcon fontSize="small" />
            </Button>

            <Typography variant="caption" sx={{ ml: 2, fontFamily: 'monospace' }}>
              Step: {replayIndex + 1} / {steps.length}
              {replayIndex >= 0 && steps[replayIndex] && ` (${describeReplayed(steps[replayIndex].nodeId, steps[replayIndex].nodeType)})`}
            </Typography>
          </Box>
        )}
      </Box>
      <Box sx={{ flex: 1, position: 'relative' }}>
        <LoadedDocumentFaultNotice overlay />
        <WorkflowCanvas 
          onCanvasClick={() => {}} 
          runtimeHighlights={currentHighlights}
          readOnly={true}
        />
      </Box>
    </Box>
  )
}
