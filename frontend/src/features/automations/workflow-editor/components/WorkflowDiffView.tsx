import React, { useState, useMemo, useEffect } from 'react'
import {
  Dialog,
  DialogTitle,
  DialogContent,
  Box,
  Typography,
  IconButton,
  Grid,
  List,
  ListItem,
  ListItemText,
  ListItemIcon,
  CircularProgress,
  Chip
} from '@mui/material'
import CloseIcon from '@mui/icons-material/Close'
import AddCircleIcon from '@mui/icons-material/AddCircle'
import RemoveCircleIcon from '@mui/icons-material/RemoveCircle'
import EditIcon from '@mui/icons-material/Edit'
import { useQuery } from '@tanstack/react-query'
import { useStore } from 'zustand'
import { api } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import { readStoredDefinitionText, visibleNodeName } from '@reeve-iot/workflow-core'
import { WorkflowCanvas } from './WorkflowCanvas'
import { LoadedDocumentFaultNotice } from './LoadedDocumentFaultNotice'
import { createWorkflowEditorStore, useEditorPortTypes, WorkflowEditorStoreContext } from '../store/workflowEditorStore'
import { readStoredParameters } from '../library/storedParameters'
import { readStoredBlocks, storedBlockAt, type StoredBlock } from '../utils/storedBlocks'
import { summariseNodeChanges, summariseCanvasChanges } from './workflowDiffSummary'
import {
  canvasPathKey,
  canvasStackToPath,
  computeCanvasDiffHighlights,
  describeCanvasPath,
  diffItemKey,
} from './workflowDiffKeys'
import type {
  WorkflowBlockTypeResponse,
  WorkflowDiffCanvasStep,
  WorkflowDiffModifiedNode,
  WorkflowDiffNode,
  WorkflowDiffResponse,
  WorkflowVersionResponse,
} from '../../../../contracts/generated/automations'
import { pluralize } from '../../../../lib/plural'

interface WorkflowDiffViewProps {
  workflowId: string
  versionA: number
  versionB: number
  blockTypes: WorkflowBlockTypeResponse[]
  isOpen: boolean
  onClose: () => void
}

function visibleStoredName(
  versions: readonly StoredBlock[][],
  canvasPath: readonly WorkflowDiffCanvasStep[],
  id: string,
  blockTypes: WorkflowBlockTypeResponse[],
): string | undefined {
  const path = canvasPath.map((step) => ({ nodeId: step.nodeId, branchName: step.subCanvas }))
  const block = versions.map((blocks) => storedBlockAt(blocks, path, id)).find((found) => found !== undefined)
  return block === undefined ? undefined : visibleNodeName(block, blockTypes)
}

const DiffCanvas: React.FC<{
  version: WorkflowVersionResponse
  blockTypes: WorkflowBlockTypeResponse[]
  diff?: WorkflowDiffResponse
  side: 'A' | 'B'
}> = ({ version, blockTypes, diff, side }) => {
  const portTypes = useEditorPortTypes()
  const [store] = useState(() => createWorkflowEditorStore(portTypes))
  const canvasStack = useStore(store, (s) => s.canvasStack)

  useEffect(() => {
    store.getState().setBlockTypes(blockTypes)
    try {
      store.getState().loadStoredWorkflow(readStoredDefinitionText(version.definitionJson))
      store.getState().setWorkflowParams(
        readStoredParameters(version.inputParametersJson),
        readStoredParameters(version.outputParametersJson)
      )
    } catch (e) {
      console.error('Failed to load version in diff view', e)
    }
  }, [version, blockTypes, store])

  const diffHighlights = useMemo(
    () => computeCanvasDiffHighlights(diff, canvasStackToPath(canvasStack), side),
    [diff, canvasStack, side],
  )

  return (
    <WorkflowEditorStoreContext.Provider value={store}>
      <LoadedDocumentFaultNotice overlay />
      <WorkflowCanvas
        onCanvasClick={() => {}}
        readOnly
        diffHighlights={diffHighlights}
      />
    </WorkflowEditorStoreContext.Provider>
  )
}

export const WorkflowDiffView: React.FC<WorkflowDiffViewProps> = ({
  workflowId,
  versionA,
  versionB,
  blockTypes,
  isOpen,
  onClose
}) => {
  const { data: diff, isLoading: isDiffLoading } = useQuery({
    queryKey: queryKeys.workflowDiff(workflowId, versionA, versionB),
    queryFn: () => api.workflows.diffVersions(workflowId, versionA, versionB),
    enabled: isOpen
  })

  const { data: vA, isLoading: isALoading } = useQuery({
    queryKey: queryKeys.workflowVersion(workflowId, versionA),
    queryFn: () => api.workflows.getVersion(workflowId, versionA),
    enabled: isOpen
  })

  const { data: vB, isLoading: isBLoading } = useQuery({
    queryKey: queryKeys.workflowVersion(workflowId, versionB),
    queryFn: () => api.workflows.getVersion(workflowId, versionB),
    enabled: isOpen
  })

  const isLoading = isDiffLoading || isALoading || isBLoading

  const blocksA = useMemo(() => readStoredBlocks(vA?.definitionJson), [vA?.definitionJson])
  const blocksB = useMemo(() => readStoredBlocks(vB?.definitionJson), [vB?.definitionJson])

  const nameOfType = (blockTypeId: string) =>
    blockTypes.find((type) => type.blockTypeId === blockTypeId)?.displayName ?? blockTypeId
  const describePath = (versions: StoredBlock[][], canvasPath: readonly WorkflowDiffCanvasStep[]) =>
    describeCanvasPath(canvasPath, (ancestors, nodeId) => visibleStoredName(versions, ancestors, nodeId, blockTypes))
  const modifiedName = (n: WorkflowDiffModifiedNode) =>
    visibleStoredName([blocksB, blocksA], n.canvasPath, n.id, blockTypes) ?? n.id

  const hasNoChanges = !!diff &&
    diff.addedNodes.length === 0 && diff.removedNodes.length === 0 && diff.modifiedNodes.length === 0 &&
    diff.addedEdges.length === 0 && diff.removedEdges.length === 0 &&
    diff.modifiedCanvases.length === 0 &&
    diff.parameterChanges.added.length === 0 && diff.parameterChanges.removed.length === 0 && diff.parameterChanges.modified.length === 0 &&
    diff.outputParameterChanges.added.length === 0 && diff.outputParameterChanges.removed.length === 0 && diff.outputParameterChanges.modified.length === 0

  return (
    <Dialog
      fullScreen
      open={isOpen}
      onClose={onClose}
    >
      <DialogTitle sx={{ p: 2, display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
        <Typography variant="h6">Comparing version {versionA} and version {versionB}</Typography>
        <IconButton onClick={onClose}>
          <CloseIcon />
        </IconButton>
      </DialogTitle>

      <DialogContent sx={{ p: 0, overflow: 'hidden', display: 'flex', flexDirection: 'column' }}>
        {isLoading ? (
          <Box sx={{ display: 'flex', flex: 1, alignItems: 'center', justifyContent: 'center' }}>
            <CircularProgress />
          </Box>
        ) : diff && vA && vB ? (
          <Box sx={{ flex: 1, display: 'flex', overflow: 'hidden' }}>
            <Grid container sx={{ height: '100%' }}>
              <Grid size={{ xs: 4.5 }} sx={{ height: '100%', borderRight: 1, borderColor: 'divider', position: 'relative' }}>
                <Box sx={{ position: 'absolute', top: 8, left: 12, zIndex: 10 }}>
                  <Chip label={`Version ${versionA}`} size="small" color="primary" />
                </Box>
                <DiffCanvas version={vA} blockTypes={blockTypes} diff={diff} side="A" />
              </Grid>

              <Grid size={{ xs: 4.5 }} sx={{ height: '100%', borderRight: 1, borderColor: 'divider', position: 'relative' }}>
                <Box sx={{ position: 'absolute', top: 8, left: 12, zIndex: 10 }}>
                  <Chip label={`Version ${versionB}`} size="small" color="secondary" />
                </Box>
                <DiffCanvas version={vB} blockTypes={blockTypes} diff={diff} side="B" />
              </Grid>

              <Grid size={{ xs: 3 }} sx={{ height: '100%', display: 'flex', flexDirection: 'column', bgcolor: 'surface.inset' }}>
                <Box sx={{ p: 2, borderBottom: 1, borderColor: 'divider' }}>
                  <Typography variant="subtitle1" sx={{ fontWeight: 'bold' }}>Summary of changes</Typography>
                </Box>
                <Box sx={{ flex: 1, overflowY: 'auto', p: 1 }}>
                  <List>
                    {diff.addedNodes.map((n: WorkflowDiffNode) => (
                      <ListItem key={diffItemKey(n.canvasPath, n.id)}>
                        <ListItemIcon><AddCircleIcon color="success" /></ListItemIcon>
                        <ListItemText
                          primary={`Added: ${n.name || nameOfType(n.blockTypeId)}`}
                          secondary={n.canvasPath.length > 0 ? `${n.blockTypeId} — ${describePath([blocksB], n.canvasPath)}` : n.blockTypeId}
                        />
                      </ListItem>
                    ))}
                    {diff.removedNodes.map((n: WorkflowDiffNode) => (
                      <ListItem key={diffItemKey(n.canvasPath, n.id)}>
                        <ListItemIcon><RemoveCircleIcon color="error" /></ListItemIcon>
                        <ListItemText
                          primary={`Removed: ${n.name || nameOfType(n.blockTypeId)}`}
                          secondary={n.canvasPath.length > 0 ? `${n.blockTypeId} — ${describePath([blocksA], n.canvasPath)}` : n.blockTypeId}
                        />
                      </ListItem>
                    ))}
                    {diff.modifiedNodes.map((n: WorkflowDiffModifiedNode) => (
                      <ListItem key={diffItemKey(n.canvasPath, n.id)}>
                        <ListItemIcon><EditIcon color="warning" /></ListItemIcon>
                        <ListItemText
                          primary={`Modified: ${modifiedName(n)}`}
                          secondary={n.canvasPath.length > 0 ? `${summariseNodeChanges(n)} — ${describePath([blocksB, blocksA], n.canvasPath)}` : summariseNodeChanges(n)}
                        />
                      </ListItem>
                    ))}
                    {diff.addedEdges.length > 0 && (
                       <ListItem>
                         <ListItemText primary={`${pluralize(diff.addedEdges.length, 'connection')} added`} />
                       </ListItem>
                    )}
                    {diff.removedEdges.length > 0 && (
                       <ListItem>
                         <ListItemText primary={`${pluralize(diff.removedEdges.length, 'connection')} removed`} />
                       </ListItem>
                    )}
                    {diff.modifiedCanvases.map((c) => (
                      <ListItem key={`canvas:${canvasPathKey(c.canvasPath)}`}>
                        <ListItemIcon><EditIcon color="warning" /></ListItemIcon>
                        <ListItemText
                          primary={`Canvas changed: ${describePath([blocksB, blocksA], c.canvasPath)}`}
                          secondary={summariseCanvasChanges(c)}
                        />
                      </ListItem>
                    ))}
                    {(diff.parameterChanges.added.length > 0 || diff.parameterChanges.removed.length > 0 || diff.parameterChanges.modified.length > 0) && (
                      <ListItem>
                        <ListItemText
                          primary="Parameters changed"
                          secondary={`Added: ${diff.parameterChanges.added.length}, Removed: ${diff.parameterChanges.removed.length}, Modified: ${diff.parameterChanges.modified.length}`}
                        />
                      </ListItem>
                    )}
                    {(diff.outputParameterChanges.added.length > 0 || diff.outputParameterChanges.removed.length > 0 || diff.outputParameterChanges.modified.length > 0) && (
                      <ListItem>
                        <ListItemText
                          primary="Output parameters changed"
                          secondary={`Added: ${diff.outputParameterChanges.added.length}, Removed: ${diff.outputParameterChanges.removed.length}, Modified: ${diff.outputParameterChanges.modified.length}`}
                        />
                      </ListItem>
                    )}
                  </List>

                  {hasNoChanges && (
                    <Typography variant="body2" sx={{ p: 2, textAlign: 'center', color: 'text.secondary' }}>
                      No structural changes detected.
                    </Typography>
                  )}
                </Box>
              </Grid>
            </Grid>
          </Box>
        ) : null}
      </DialogContent>
    </Dialog>
  )
}
