import React, { useEffect, useRef, useState, type ComponentProps, type Dispatch, type SetStateAction } from 'react'
import {
  Box,
  Paper,
  IconButton,
  Tooltip,
  Alert,
  Dialog,
  DialogTitle,
  DialogContent,
  DialogActions,
  Button,
  CircularProgress,
  Typography,
  Link,
} from '@mui/material'
import { readStoredDefinitionText } from '@reeve-iot/workflow-core'
import type { CanvasPathSegment, DraftAnalysis } from '@reeve-iot/workflow-core'
import SaveIcon from '@mui/icons-material/Save'
import SaveAsIcon from '@mui/icons-material/SaveAs'
import PublishIcon from '@mui/icons-material/Publish'
import CloseIcon from '@mui/icons-material/Close'
import SettingsIcon from '@mui/icons-material/Settings'
import { useUnsavedChanges } from '../../../lib/useUnsavedChanges.tsx'
import { ConfirmDialog as AppConfirmDialog } from '../../ui/ConfirmDialog'
import { useShallow } from 'zustand/react/shallow'
import {
  setAnalysedWorkflowId, useNodesIgnoringPositions, useWorkflowEditorFindings, useWorkflowEditorStore,
  WORKFLOW_INPUT_NODE_ID, WORKFLOW_OUTPUT_NODE_ID,
} from './store/workflowEditorStore'
import { WorkflowCanvas } from './components/WorkflowCanvas'
import { BlockPalette } from './components/BlockPalette'
import { NodeConfigPanel } from './components/NodeConfigPanel'
import { SubCanvasBreadcrumb } from './components/SubCanvasBreadcrumb'
import {
  folderIdOfMetadata,
  type UpdateWorkflowResponse,
  type WorkflowResponse,
} from '../../../contracts/automationContracts'
import type {
  CompilationDiagnosticResponse,
  WorkflowBlockTypeResponse,
  WorkflowSaveOutcome,
} from '../../../contracts/generated/automations'
import { MappingDialog } from './components/MappingDialog'
import { ParameterDeclarationDialog } from './components/ParameterDeclarationDialog'
import type { ConcurrencySectionValue } from './ConcurrencySection'
import type { WorkflowParameter } from './types/workflow'
import { buildValidationSummary, validationMessage } from './utils/validationSummary'
import { CompileProblemPanel } from './components/CompileProblemPanel'
import type { CompileProblem } from './components/CompileProblemPanel'
import { describeNodePort, describeWorkflowParameter } from './utils/problemPortLabel'
import { LoadedDocumentFaultNotice } from './components/LoadedDocumentFaultNotice'
import {
  canvasNodesAt,
  canvasOpening,
  allNodeIds,
  openCanvasPath,
  rootCanvasNodes,
  sameCanvasPath,
  storedBlockTypeId,
} from './utils/findingCanvas'
import { groupModelFindingsByBlock } from './utils/modelFindingGroups'
import { useModelFindings } from '../../alerts/useModelFindings'
import { readWorkflowSaveOutcome, readWorkflowSaveRefusal } from '../workflowSaveAnswer'
import { definitionHoldsScriptBlock, describeUnavailableScriptBlock, nodesHoldScriptBlock, SCRIPTING_ON_REMEDY, scriptHolderNotice } from '../scriptingSwitch'
import { useIsCapabilityOn } from '../../auth/authStore'
import type { WorkflowSaveOutcomeReading, WorkflowSaveRefusal } from '../workflowSaveAnswer'
import { requestToRepeat, sameDocument, sameSettings } from '../workflowRequest'
import type { WorkflowDocument, WorkflowRequest, WorkflowSaveBody, WorkflowSettings } from '../workflowRequest'

import HistoryIcon from '@mui/icons-material/History'
import { WorkflowVersionHistoryDrawer } from './components/WorkflowVersionHistoryDrawer'
import { WorkflowDiffView } from './components/WorkflowDiffView'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { queryKeys } from '../../../lib/queryKeys'

import { DebugToolbarButton } from './components/DebugToolbarButton'
import { DebugPanel } from './components/DebugPanel'
import { DebugStartDialog } from './components/DebugStartDialog'
import { declaresNoInputs, readDebugStartRefusal, type DebugStartRefusal } from './debugStartRefusal'
import { useWorkflowDebugSession, type DebugSessionStatus } from './hooks/useWorkflowDebugSession'
import { PortTypeVocabularyGate } from './library/PortTypeVocabularyGate'
import { fieldValueText } from './library/fieldValueText'

interface WorkflowEditorProps {
  workflow?: WorkflowResponse
  blockTypes: WorkflowBlockTypeResponse[]
  onSave: (body: WorkflowSaveBody) => Promise<UpdateWorkflowResponse>
  onClose: () => void
}

type SaveReport =
  | { kind: 'answered'; outcome: WorkflowSaveOutcome; reading: WorkflowSaveOutcomeReading; laterEdits: boolean }
  | { kind: 'refused'; refusal: WorkflowSaveRefusal; repeat: WorkflowRequest | null; base: WorkflowDocument | null; retryInSeconds: number | null }

interface SentAnswer {
  outcome: WorkflowSaveOutcome
  versionNumber: number | null
  diagnostics: CompilationDiagnosticResponse[]
  disabledAutomations: number
}

const ROOT_CANVAS: readonly CanvasPathSegment[] = []

const findingKey = (nodeId: string | null, canvasPath: readonly CanvasPathSegment[]) =>
  `${canvasPath.map((step) => step.nodeId + '/' + step.branchName).join('>')}#${nodeId ?? 'general'}`

const DEFAULT_CONCURRENCY: ConcurrencySectionValue = {
  mode: 'Single',
  maxConcurrentRuns: 1,
  maxQueuedRuns: 10,
  overflowBehavior: 'Drop',
}

function readParameters(json: string | null | undefined): WorkflowParameter[] {
  try {
    return JSON.parse(json || '[]')
  } catch {
    return []
  }
}

function settingsOf(document: WorkflowSettings): WorkflowSettings {
  return {
    inputs: document.inputs,
    outputs: document.outputs,
    name: document.name,
    description: document.description,
    folderId: document.folderId,
    concurrency: document.concurrency,
    executionTimeoutSeconds: document.executionTimeoutSeconds,
    retryPolicyJson: document.retryPolicyJson,
  }
}

function storedSettingsOf(workflow?: WorkflowResponse): Omit<WorkflowSettings, 'inputs' | 'outputs'> {
  return {
    name: workflow?.name ?? '',
    description: workflow?.description ?? null,
    folderId: folderIdOfMetadata(workflow?.hostMetadata),
    concurrency: readConcurrencyFromWorkflow(workflow),
    executionTimeoutSeconds: workflow?.executionTimeoutSeconds ?? null,
    retryPolicyJson: workflow?.retryPolicyJson ?? null,
  }
}

function readConcurrencyFromWorkflow(workflow?: WorkflowResponse): ConcurrencySectionValue {
  if (!workflow) return DEFAULT_CONCURRENCY
  return {
    mode: (workflow.mode ?? 'Single') as ConcurrencySectionValue['mode'],
    maxConcurrentRuns: workflow.maxConcurrentRuns ?? 1,
    maxQueuedRuns: workflow.maxQueuedRuns ?? 10,
    overflowBehavior: (workflow.overflowBehavior ?? 'Drop') as ConcurrencySectionValue['overflowBehavior'],
  }
}

export const WorkflowEditor: React.FC<WorkflowEditorProps> = (props) => (
  <PortTypeVocabularyGate onClose={props.onClose}>
    <WorkflowEditorBody {...props} />
  </PortTypeVocabularyGate>
)

interface EditorToolbarProps {
  workflow: WorkflowResponse | undefined
  graphIsThisWorkflows: boolean
  savable: boolean
  isSaving: boolean
  isDirty: boolean
  isInSubCanvas: boolean
  loadedDocumentFault: ReturnType<typeof useWorkflowEditorStore.getState>['loadedDocumentFault']
  handleSave: (autoPublish: boolean) => void
  setIsHistoryOpen: (value: boolean) => void
  setIsParamsDialogOpen: (value: boolean) => void
  setIsCloseConfirmOpen: (value: boolean) => void
  setIsDebugStartDialogOpen: (value: boolean) => void
  onClose: () => void
  isDebugPanelOpen: boolean
  isDebugLoading: boolean
  debugSession: ReturnType<typeof useWorkflowDebugSession>
  handleDebugStart: (inputParametersJson: string) => Promise<void>
  handleDebugStop: () => Promise<void>
}

function EditorToolbar(ctx: EditorToolbarProps) {
  const { workflow, graphIsThisWorkflows, savable, isSaving, isDirty, isInSubCanvas, loadedDocumentFault, handleSave, setIsHistoryOpen, setIsParamsDialogOpen, setIsCloseConfirmOpen, setIsDebugStartDialogOpen, onClose, isDebugPanelOpen, isDebugLoading, debugSession, handleDebugStart, handleDebugStop } = ctx
  return (
  <Paper
    elevation={3}
    sx={{
      position: 'absolute',
      top: 16,
      left: 16,
      p: 1,
      display: 'flex',
      gap: 1,
      zIndex: 10
    }}
  >
    <Tooltip title={loadedDocumentFault ? 'This workflow cannot be opened in the editor, so it cannot be saved from here' : !graphIsThisWorkflows ? 'The unpublished draft is still being read' : 'Save & publish (automations run this version)'}>
      <span>
        <IconButton
          color="primary"
          onClick={() => handleSave(true)}
          disabled={!savable || isSaving}
          aria-label="Save and publish workflow"
          data-testid="workflow-editor-save-button"
        >
          <SaveIcon />
        </IconButton>
      </span>
    </Tooltip>
    <Tooltip title="Save as draft (does not publish — automations keep running the published version)">
      <span>
        <IconButton
          onClick={() => handleSave(false)}
          disabled={!savable || isSaving}
          aria-label="Save as draft"
          data-testid="workflow-editor-save-draft-button"
        >
          <SaveAsIcon />
        </IconButton>
      </span>
    </Tooltip>
    {workflow && (
      <Tooltip title="Version history">
        <IconButton onClick={() => setIsHistoryOpen(true)} aria-label="Version history" data-testid="workflow-editor-history-button">
          {workflow.draftVersionId ? <HistoryIcon color="warning" /> : <HistoryIcon />}
        </IconButton>
      </Tooltip>
    )}
    <Tooltip
      title={
        isInSubCanvas
          ? "Workflow parameters belong to the main workflow — go back to it to edit them. A branch's outputs are declared on the block that owns it, under Declared Outputs."
          : 'Workflow parameters'
      }
    >
      <span>
        <IconButton
          onClick={() => setIsParamsDialogOpen(true)}
          disabled={isInSubCanvas || !graphIsThisWorkflows}
          aria-label="Workflow parameters"
          data-testid="workflow-editor-params-button"
        >
          <SettingsIcon />
        </IconButton>
      </span>
    </Tooltip>
    <Tooltip title="Close editor">
      <IconButton
        onClick={() => {
          if (isDirty) {
            setIsCloseConfirmOpen(true)
          } else {
            onClose()
          }
        }}
        aria-label="Close editor"
        data-testid="workflow-editor-close-button"
      >
        <CloseIcon />
      </IconButton>
    </Tooltip>
    {workflow && (
      <DebugToolbarButton
        isActive={isDebugPanelOpen && (debugSession.session?.status === 'Running' || debugSession.session?.status === 'Paused')}
        isLoading={isDebugLoading}
        onStart={() => (declaresNoInputs(workflow.inputParametersJson) ? void handleDebugStart('{}') : setIsDebugStartDialogOpen(true))}
        onStop={handleDebugStop}
      />
    )}
  </Paper>
  )
}

interface RenderFindingsOverlayContext {
  workflow: WorkflowResponse | undefined
  setProblemsOpen: Dispatch<SetStateAction<boolean>>
  validationSummary: ReturnType<typeof buildValidationSummary>
  problemCount: number
  checkFailure: string | null
  modelFindingGroups: ReturnType<typeof groupModelFindingsByBlock>
  compileProblems: ComponentProps<typeof CompileProblemPanel>['compile']
  savedProblems: ComponentProps<typeof CompileProblemPanel>['saved']
  checking: boolean
  problemsOpen: boolean
  labelProblemOnCanvas: ComponentProps<typeof CompileProblemPanel>['labelProblem']
  focusFinding: ComponentProps<typeof CompileProblemPanel>['onFocus']
  labelOnCanvas: (nodeId: string | null, canvasPath: readonly CanvasPathSegment[]) => string
  absentBlockLabel: (blockId: string) => string
}

function renderFindingsOverlay(ctx: RenderFindingsOverlayContext) {
  const { workflow, setProblemsOpen, validationSummary, problemCount, checkFailure, modelFindingGroups, compileProblems, savedProblems, checking, problemsOpen, labelProblemOnCanvas, focusFinding, labelOnCanvas, absentBlockLabel } = ctx
  return (
      <Box
        sx={{
          position: 'absolute',
          bottom: 16,
          right: 16,
          maxWidth: 'min(480px, calc(100% - 32px))',
          maxHeight: 'calc(100% - 32px)',
          overflowY: 'auto',
          zIndex: 10,
          display: 'flex',
          flexDirection: 'column',
          gap: 1
        }}
      >
        {(problemCount > 0 || checkFailure !== null) && (
          <CompileProblemPanel
            compile={compileProblems}
            saved={savedProblems}
            checking={checking}
            checkFailure={checkFailure}
            open={problemsOpen}
            onToggle={() => setProblemsOpen((open) => !open)}
            labelProblem={labelProblemOnCanvas}
            onFocus={focusFinding}
          />
        )}

        {modelFindingGroups.length > 0 && (
          <Box data-testid="workflow-model-findings" sx={{ display: 'flex', flexDirection: 'column', gap: 1 }}>
            {workflow?.draftVersionId && (
              <Alert severity="info" variant="outlined" data-testid="workflow-model-findings-draft-note" sx={{ boxShadow: 1 }}>
                These findings were raised on the published version. The canvas shows an unpublished draft, so a block
                a finding names may have moved or be gone.
              </Alert>
            )}
            {modelFindingGroups.map((group) => {
              const clickable = group.blockId !== null && group.canvasPath !== null
              return (
                <Alert
                  key={group.blockId ?? 'general'}
                  severity={group.findings.some((finding) => finding.severity === 'Error') ? 'error' : 'warning'}
                  variant="outlined"
                  onClick={clickable ? () => focusFinding(group.blockId, group.canvasPath ?? ROOT_CANVAS) : undefined}
                  sx={{ boxShadow: 1, cursor: clickable ? 'pointer' : 'default' }}
                >
                  {group.blockId === null || !clickable
                    ? <strong>{group.blockId === null ? 'Device model' : `${absentBlockLabel(group.blockId)} (not on the canvas)`}</strong>
                    : (
                      <Link
                        component="button"
                        type="button"
                        underline="always"
                        sx={{ fontWeight: 700 }}
                        onClick={(event: React.MouseEvent) => { event.stopPropagation(); focusFinding(group.blockId, group.canvasPath ?? ROOT_CANVAS) }}
                      >
                        {labelOnCanvas(group.blockId, group.canvasPath ?? ROOT_CANVAS)}
                      </Link>
                    )}
                  <Box component="ul" sx={{ m: 0, mt: 0.5, pl: 2.5 }}>
                    {group.findings.map((finding) => (
                      <Typography key={finding.id} component="li" variant="body2">{finding.message}</Typography>
                    ))}
                  </Box>
                </Alert>
              )
            })}
          </Box>
        )}

        {validationSummary.uniqueWarningCount > 0 && (
          <>
            <Alert severity="warning" variant="filled" sx={{ boxShadow: 2 }}>
              {validationSummary.uniqueWarningCount} output warning(s) — save is still allowed
            </Alert>

            {validationSummary.groupedWarningsByNode.slice(0, 5).map((group) => (
              <Alert
                key={findingKey(group.nodeId, group.canvasPath)}
                severity="warning"
                variant="outlined"
                onClick={() => focusFinding(group.nodeId, group.canvasPath)}
                sx={{ boxShadow: 1, cursor: group.nodeId ? 'pointer' : 'default' }}
              >
                <strong>{group.nodeLabel}</strong>
                <Box component="ul" sx={{ m: 0, mt: 0.5, pl: 2.5 }}>
                  {group.findings.map((finding, i) => (
                    <Typography key={i} component="li" variant="body2">
                      {validationMessage(finding)}
                    </Typography>
                  ))}
                </Box>
              </Alert>
            ))}

            {validationSummary.groupedWarningsByNode.length > 5 && (
              <Alert severity="warning" variant="outlined" sx={{ boxShadow: 1 }}>
                +{validationSummary.groupedWarningsByNode.length - 5} more group(s)
              </Alert>
            )}
          </>
        )}

        {validationSummary.uniqueErrorCount > 0 && (
          <>
            <Alert severity="error" variant="filled" sx={{ boxShadow: 2 }}>
              {validationSummary.totalErrorCount} validation issue(s), {validationSummary.uniqueErrorCount} unique
            </Alert>

            {validationSummary.groupedByNode.slice(0, 5).map((group) => (
              <Alert
                key={findingKey(group.nodeId, group.canvasPath)}
                severity="error"
                variant="outlined"
                onClick={() => focusFinding(group.nodeId, group.canvasPath)}
                sx={{ boxShadow: 1, cursor: group.nodeId ? 'pointer' : 'default' }}
              >
                <strong>{group.nodeLabel}</strong>
                <Box component="ul" sx={{ m: 0, mt: 0.5, pl: 2.5 }}>
                  {group.findings.map((finding, i) => (
                    <Typography key={i} component="li" variant="body2">
                      {validationMessage(finding)}
                    </Typography>
                  ))}
                </Box>
              </Alert>
            ))}

            {validationSummary.groupedByNode.length > 5 && (
              <Alert severity="error" variant="outlined" sx={{ boxShadow: 1 }}>
                +{validationSummary.groupedByNode.length - 5} more group(s)
              </Alert>
            )}
          </>
        )}
      </Box>
  )
}

interface CloseConfirmDialogProps {
  setIsCloseConfirmOpen: (value: boolean) => void
  discardEditsAndClose: () => void
  isCloseConfirmOpen: boolean
}

function CloseConfirmDialog(ctx: CloseConfirmDialogProps) {
  const { setIsCloseConfirmOpen, discardEditsAndClose, isCloseConfirmOpen } = ctx
  return (
  <Dialog
    open={isCloseConfirmOpen}
    onClose={() => setIsCloseConfirmOpen(false)}
    maxWidth="xs"
    fullWidth
    data-testid="close-unsaved-changes-dialog"
  >
    <DialogTitle>Unsaved changes</DialogTitle>
    <DialogContent>
      <Typography variant="body2" color="textSecondary">
        You have unsaved changes in the workflow. If you close now, your changes will be lost.
      </Typography>
    </DialogContent>
    <DialogActions>
      <Button onClick={() => setIsCloseConfirmOpen(false)} variant="contained" autoFocus>
        Stay
      </Button>
      <Button
        color="warning"
        onClick={() => {
          setIsCloseConfirmOpen(false)
          discardEditsAndClose()
        }}
        data-testid="close-unsaved-changes-confirm"
      >
        Leave anyway
      </Button>
    </DialogActions>
  </Dialog>
  )
}

interface SaveWarningDialogProps {
  setIsSaveWarningOpen: (value: boolean) => void
  validationSummary: ReturnType<typeof buildValidationSummary>
  pendingAutoPublish: boolean
  performSave: (autoPublish: boolean) => void
  isSaveWarningOpen: boolean
}

function SaveWarningDialog(ctx: SaveWarningDialogProps) {
  const { setIsSaveWarningOpen, validationSummary, pendingAutoPublish, performSave, isSaveWarningOpen } = ctx
  return (
  <Dialog open={isSaveWarningOpen} onClose={() => setIsSaveWarningOpen(false)} maxWidth="sm" fullWidth>
    <DialogTitle>Save workflow with validation issues?</DialogTitle>
    <DialogContent dividers>
      <Typography variant="body2" color="textSecondary">
        {validationSummary.totalErrorCount} issue(s) detected across {validationSummary.groupedByNode.length} group(s).
        Saving now may produce a workflow that cannot execute successfully.
      </Typography>
    </DialogContent>
    <DialogActions>
      <Button onClick={() => setIsSaveWarningOpen(false)}>Cancel</Button>
      <Button
        color="warning"
        variant="contained"
        onClick={() => {
          setIsSaveWarningOpen(false)
          performSave(pendingAutoPublish)
        }}
      >
        Save anyway
      </Button>
    </DialogActions>
  </Dialog>
  )
}

interface RenderStructuralBlockDialogContext {
  setIsStructuralBlockOpen: (value: boolean) => void
  focusFinding: ComponentProps<typeof CompileProblemPanel>['onFocus']
  structuralFindings: ReturnType<typeof useWorkflowEditorFindings>['structure']
  removeEdge: ReturnType<typeof useWorkflowEditorStore.getState>['removeEdge']
  isStructuralBlockOpen: boolean
}

function renderStructuralBlockDialog(ctx: RenderStructuralBlockDialogContext) {
  const { setIsStructuralBlockOpen, focusFinding, structuralFindings, removeEdge, isStructuralBlockOpen } = ctx
  return (
  <Dialog open={isStructuralBlockOpen} onClose={() => setIsStructuralBlockOpen(false)} maxWidth="sm" fullWidth>
    <DialogTitle>Cannot save — fix the workflow structure</DialogTitle>
    <DialogContent dividers>
      <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
        A workflow must have a single start point (the Workflow Input node) and every node must be reachable from it. Fix the following before saving:
      </Typography>
      <ul>
        {structuralFindings.map((finding, i) => (
          <li key={`${findingKey(finding.nodeId, finding.canvasPath ?? ROOT_CANVAS)}:${finding.edgeId ?? ''}:${i}`}>
            <Typography variant="body2">{finding.message}</Typography>
            {finding.nodeId !== null && (
              <Button
                size="small"
                onClick={() => {
                  setIsStructuralBlockOpen(false)
                  focusFinding(finding.nodeId, finding.canvasPath ?? ROOT_CANVAS)
                }}
              >
                Show
              </Button>
            )}
            {finding.edgeId !== undefined && (
              <Button
                size="small"
                color="warning"
                data-testid="structural-finding-remove-wire"
                onClick={() => removeEdge(finding.edgeId!, finding.canvasPath ?? ROOT_CANVAS)}
              >
                Remove wire
              </Button>
            )}
          </li>
        ))}
      </ul>
    </DialogContent>
    <DialogActions>
      <Button onClick={() => setIsStructuralBlockOpen(false)}>Close</Button>
    </DialogActions>
  </Dialog>
  )
}

type RootNodes = ReturnType<typeof rootCanvasNodes>
type BlockTypes = WorkflowBlockTypeResponse[]
type EditorStoreState = ReturnType<typeof useWorkflowEditorStore.getState>

interface SyncTargets {
  setWorkflowName: (value: string) => void
  setWorkflowDescription: (value: WorkflowSettings['description']) => void
  setWorkflowFolderId: (value: WorkflowSettings['folderId']) => void
  setConcurrency: (value: ConcurrencySectionValue) => void
  setExecutionTimeoutSeconds: (value: WorkflowSettings['executionTimeoutSeconds']) => void
  setRetryPolicyJson: (value: WorkflowSettings['retryPolicyJson']) => void
  setLoadedSettings: Dispatch<SetStateAction<WorkflowSettings>>
  loadParameters: (inputsJson: string | null | undefined, outputsJson: string | null | undefined) => void
  loadStoredWorkflow: EditorStoreState['loadStoredWorkflow']
  markSaved: () => void
  setLoadedWorkflowId: (id: string | null) => void
  setReloadAccepted: (value: boolean) => void
  setLastSyncedWorkflow: (workflow: WorkflowResponse | undefined) => void
  setLastSyncedDraftVersionId: (id: string | null | undefined) => void
}

function loadStoredWorkflowSettings(workflow: WorkflowResponse | undefined, targets: SyncTargets) {
  const stored = storedSettingsOf(workflow)
  targets.setWorkflowName(stored.name)
  targets.setWorkflowDescription(stored.description)
  targets.setWorkflowFolderId(stored.folderId)
  targets.setConcurrency(stored.concurrency)
  targets.setExecutionTimeoutSeconds(stored.executionTimeoutSeconds)
  targets.setRetryPolicyJson(stored.retryPolicyJson)
  targets.setLoadedSettings((current) => ({ ...current, ...stored }))

  if (!workflow?.draftVersionId) {
    targets.loadParameters(workflow?.inputParametersJson, workflow?.outputParametersJson)
    if (workflow) {
      targets.loadStoredWorkflow(readStoredDefinitionText(workflow.definitionJson))
      targets.setLoadedWorkflowId(workflow.id)
      targets.setReloadAccepted(false)
    }
  }
}

function loadDraftVersion(
  draftVersionData: NonNullable<Awaited<ReturnType<typeof api.workflows.getVersion>>>,
  workflow: WorkflowResponse | undefined,
  targets: SyncTargets,
) {
  targets.loadStoredWorkflow(readStoredDefinitionText(draftVersionData.definitionJson))
  targets.loadParameters(draftVersionData.inputParametersJson, draftVersionData.outputParametersJson)
  targets.markSaved()
  targets.setLoadedWorkflowId(workflow?.id ?? null)
  targets.setReloadAccepted(false)
}

function resolveValidationLabel(
  nodeId: string | null,
  canvasPath: readonly CanvasPathSegment[],
  rootNodes: RootNodes,
  blockTypes: BlockTypes,
): string {
  if (nodeId === null) return 'General'
  if (nodeId === WORKFLOW_OUTPUT_NODE_ID) return 'Workflow output'
  if (nodeId === WORKFLOW_INPUT_NODE_ID) return 'Workflow input'
  const canvasNodes = canvasNodesAt(rootNodes, canvasPath) ?? []
  const node = canvasNodes.find((n) => n.id === nodeId)
  if (!node) return 'Unknown block'
  const typeName = blockTypes.find((b) => b.blockTypeId === node.blockTypeId)?.displayName ?? node.blockTypeId
  const sameType = canvasNodes.filter((n) => n.blockTypeId === node.blockTypeId)
  if (sameType.length <= 1) return typeName
  const ordinal = sameType.findIndex((n) => n.id === nodeId) + 1
  return `${typeName} (${ordinal} of ${sameType.length})`
}

function describeCanvas(canvasPath: readonly CanvasPathSegment[], rootNodes: RootNodes, blockTypes: BlockTypes): string {
  return canvasPath.length === 0
    ? ''
    : ` in ${canvasPath.map((step, i) => step.branchName + ' of ' + resolveValidationLabel(step.nodeId, canvasPath.slice(0, i), rootNodes, blockTypes)).join(' → ')}`
}

function canvasLabel(
  nodeId: string | null,
  canvasPath: readonly CanvasPathSegment[],
  rootNodes: RootNodes,
  blockTypes: BlockTypes,
): string {
  return `${resolveValidationLabel(nodeId, canvasPath, rootNodes, blockTypes)}${describeCanvas(canvasPath, rootNodes, blockTypes)}`
}

function problemLabel(
  problem: CompileProblem,
  rootNodes: RootNodes,
  blockTypes: BlockTypes,
  inputParameters: WorkflowParameter[],
  outputParameters: WorkflowParameter[],
): string {
  const { ruleId, nodeId, canvasPath } = problem
  const portName = problem.portName ?? null
  if (portName === null) return canvasLabel(nodeId, canvasPath, rootNodes, blockTypes)
  if (nodeId === null) {
    return `${describeWorkflowParameter(portName, inputParameters, outputParameters)}${describeCanvas(canvasPath, rootNodes, blockTypes)}`
  }
  const node = (canvasNodesAt(rootNodes, canvasPath) ?? []).find((n) => n.id === nodeId)
  const type = node === undefined ? undefined : blockTypes.find((b) => b.blockTypeId === node.blockTypeId)
  return `${resolveValidationLabel(nodeId, canvasPath, rootNodes, blockTypes)}, ${describeNodePort(ruleId, portName, node, type)}${describeCanvas(canvasPath, rootNodes, blockTypes)}`
}

function absentBlockLabelOf(workflow: WorkflowResponse | undefined, blockId: string, blockTypes: BlockTypes): string {
  const typeId = storedBlockTypeId(workflow?.definitionJson, blockId)
  const typeName = typeId === null ? null : blockTypes.find((type) => type.blockTypeId === typeId)?.displayName ?? typeId
  return typeName === null ? `Block '${blockId}'` : `${typeName} block`
}

function checkFailureMessage(analysisError: unknown): string | null {
  if (analysisError === null) return null
  return analysisError instanceof Error ? analysisError.message : (fieldValueText(analysisError) ?? '')
}

interface ClientCheckedProblem {
  ruleId: string
  nodeId: string | null
  portName?: string | null
  canvasPath: readonly CanvasPathSegment[]
}

function isReportedByClientCheck(
  validationErrorFindings: ReturnType<typeof useWorkflowEditorFindings>['errors'],
  problem: ClientCheckedProblem,
): boolean {
  return validationErrorFindings.some((finding) =>
    finding.ruleId === problem.ruleId && (finding.portName ?? null) === (problem.portName ?? null)
    && findingKey(finding.nodeId, finding.canvasPath ?? ROOT_CANVAS) === findingKey(problem.nodeId, problem.canvasPath))
}

const CALLEE_RUN_POLICY_RULE = 'subworkflow-callee-run-policy'

interface LastSave {
  diagnostics: CompilationDiagnosticResponse[]
  validatorFindings: boolean
}

function lastSaveKeeping(previous: LastSave, answered: CompilationDiagnosticResponse[], liveKnown: boolean): LastSave {
  const answers = answered.length > 0
  const held = answers ? savedProblemsOf(previous, liveKnown) : previous.diagnostics
  const kept = held.filter((finding) => finding.ruleId !== CALLEE_RUN_POLICY_RULE
    && !answered.some((diagnostic) => isSameFinding(diagnostic, finding)))
  return { diagnostics: [...kept, ...answered], validatorFindings: answers || previous.validatorFindings }
}

function isSameFinding(left: CompilationDiagnosticResponse, right: CompilationDiagnosticResponse): boolean {
  return left.ruleId === right.ruleId && left.portName === right.portName
    && findingKey(left.nodeId, left.canvasPath) === findingKey(right.nodeId, right.canvasPath)
}

class RollbackStoredAsDraft extends Error {
  readonly refused: unknown
  readonly versionNumber: number

  constructor(refused: unknown, versionNumber: number) {
    super('The rollback was refused and left a draft behind.')
    this.refused = refused
    this.versionNumber = versionNumber
  }
}

function refusalOf(error: unknown): WorkflowSaveRefusal {
  if (!(error instanceof RollbackStoredAsDraft)) return readWorkflowSaveRefusal(error)
  const refusal = readWorkflowSaveRefusal(error.refused)
  return { ...refusal, detail: `${refusal.detail} A copy of version ${error.versionNumber} was stored as a draft and is not published.` }
}

interface SubmitEffects {
  setSavedProblems: (diagnostics: CompilationDiagnosticResponse[], compiledClean: boolean) => void
  keepSavedProblems: (diagnostics: CompilationDiagnosticResponse[]) => void
  setLastSave: (value: { diagnostics: CompilationDiagnosticResponse[]; validatorFindings: boolean }) => void
  unchangedSince: (base: WorkflowDocument | null) => boolean
  markSentSaved: (sent: WorkflowSettings) => void
  setChangeMessage: Dispatch<SetStateAction<string>>
  setSaveReport: (report: SaveReport) => void
  scheduleRetry: (repeat: WorkflowRequest, base: WorkflowDocument | null, seconds: number, remaining: number) => void
}

interface SentRequestFacts {
  saved: WorkflowSaveBody | null
  base: WorkflowDocument | null
  compiledCleanAtSend: boolean
}

function recordSaveAnswer(answer: SentAnswer, facts: SentRequestFacts, effects: SubmitEffects) {
  const { saved, base, compiledCleanAtSend } = facts
  const reading = readWorkflowSaveOutcome(answer.outcome, answer.versionNumber)
  if (reading.markers === 'set') effects.setSavedProblems(answer.diagnostics, compiledCleanAtSend)
  else if (reading.markers === 'keep') effects.keepSavedProblems(answer.diagnostics)
  else if (answer.diagnostics.length > 0) effects.setSavedProblems(answer.diagnostics, true)
  else effects.setLastSave({ diagnostics: [], validatorFindings: false })
  const settled = effects.unchangedSince(base)
  if (saved !== null && settled) effects.markSentSaved(saved)
  if (saved !== null) effects.setChangeMessage((current) => (current === (saved.changeMessage ?? '') ? '' : current))
  effects.setSaveReport({ kind: 'answered', outcome: answer.outcome, reading, laterEdits: !settled })
}

function recordSaveRefusal(
  error: unknown,
  request: WorkflowRequest,
  facts: SentRequestFacts,
  automaticRetries: number,
  effects: SubmitEffects,
) {
  const { saved, base, compiledCleanAtSend } = facts
  const refusal = refusalOf(error)
  if (refusal.kind === 'doesNotCompile') effects.setSavedProblems(refusal.diagnostics, compiledCleanAtSend)
  if (refusal.kind === 'publishOwed' && saved !== null && effects.unchangedSince(base)) effects.markSentSaved(saved)
  const repeat = requestToRepeat(request, refusal)
  const retryAfter = repeat !== null && automaticRetries > 0 && 'retryAfterSeconds' in refusal ? refusal.retryAfterSeconds : null
  effects.setSaveReport({ kind: 'refused', refusal, repeat, base, retryInSeconds: retryAfter })
  if (repeat !== null && retryAfter !== null) effects.scheduleRetry(repeat, base, retryAfter, automaticRetries - 1)
}

interface FocusTargets {
  canvasStack: EditorStoreState['canvasStack']
  rootNodes: RootNodes
  catalogue: EditorStoreState['blockTypes']
  setNavigationNotice: (notice: string | null) => void
  exitToLevel: EditorStoreState['exitToLevel']
  enterSubCanvas: EditorStoreState['enterSubCanvas']
  setSelectedNode: EditorStoreState['setSelectedNode']
  flashNode: EditorStoreState['flashNode']
}

function focusFindingOn(nodeId: string | null, canvasPath: readonly CanvasPathSegment[], targets: FocusTargets) {
  targets.setNavigationNotice(null)
  if (!sameCanvasPath(openCanvasPath(targets.canvasStack), canvasPath)) {
    const opening = canvasOpening(targets.rootNodes, canvasPath, targets.catalogue)
    if (!opening.opens) {
      targets.setNavigationNotice(`This finding is on a canvas the editor cannot open: ${opening.reason}.`)
      return
    }
    targets.exitToLevel(0)
    for (const step of canvasPath) targets.enterSubCanvas(step.nodeId, step.branchName)
  }
  if (nodeId === null) return
  targets.setSelectedNode(nodeId)
  targets.flashNode(nodeId)
}

interface DebugStartTargets {
  breakpoints: string[]
  debugSession: ReturnType<typeof useWorkflowDebugSession>
  setIsDebugStartDialogOpen: (value: boolean) => void
  setIsDebugLoading: (value: boolean) => void
  setDebugStartRefusal: (value: DebugStartRefusal | null) => void
  setDebugSessionId: (value: string | null) => void
  setIsDebugPanelOpen: (value: boolean) => void
}

async function runDebugStart(
  workflow: WorkflowResponse | undefined,
  inputParametersJson: string,
  targets: DebugStartTargets,
) {
  if (!workflow) return
  targets.setIsDebugStartDialogOpen(false)
  targets.setIsDebugLoading(true)
  targets.setDebugStartRefusal(null)
  let sessionId: string | null = null
  try {
    const session = await targets.debugSession.createSession(targets.breakpoints)
    sessionId = session.id
    targets.setDebugSessionId(session.id)
    targets.setIsDebugPanelOpen(true)
    await targets.debugSession.startExecution(session.id, inputParametersJson)
  } catch (err) {
    targets.setIsDebugPanelOpen(true)
    targets.setDebugStartRefusal(readDebugStartRefusal(err))
    if (sessionId && err instanceof ApiError && err.status === 400) {
      targets.setDebugSessionId(null)
      await api.workflowDebug.deleteSession(sessionId).catch(() => undefined)
    }
  } finally {
    targets.setIsDebugLoading(false)
  }
}

interface EditorBannersProps {
  workflow: WorkflowResponse | undefined
  graphIsThisWorkflows: boolean
  savable: boolean
  isSaving: boolean
  handleSave: (autoPublish: boolean) => void
  scriptHolderBanner: string | null
  saveReport: SaveReport | null
  reloadWorkflow: () => void
  setSaveReport: (report: SaveReport | null) => void
  submit: (request: WorkflowRequest, base: WorkflowDocument | null, automaticRetries: number) => Promise<void>
  navigationNotice: string | null
  setNavigationNotice: (notice: string | null) => void
}

function EditorBanners(ctx: EditorBannersProps) {
  const { workflow, graphIsThisWorkflows, savable, isSaving, handleSave, scriptHolderBanner, saveReport, reloadWorkflow, setSaveReport, submit, navigationNotice, setNavigationNotice } = ctx
  return (
    <>
    {graphIsThisWorkflows && <SubCanvasBreadcrumb />}

    {workflow?.draftVersionId && (
      <Alert
        severity="warning"
        data-testid="workflow-unpublished-banner"
        sx={{ borderRadius: 0, flexShrink: 0 }}
        action={
          <Button
            color="inherit"
            size="small"
            startIcon={<PublishIcon fontSize="small" />}
            onClick={() => handleSave(true)}
            disabled={!savable || isSaving}
            data-testid="workflow-unpublished-banner-publish"
          >
            Publish
          </Button>
        }
      >
        {workflow.currentVersionNumber == null
          ? 'This workflow has no published version, so nothing runs it yet. Publish it to make it runnable.'
          : `This workflow has unpublished changes. Automations currently run the published version (v${workflow.currentVersionNumber}) — publish to make these edits take effect.`}
      </Alert>
    )}

    {scriptHolderBanner && (
      <Alert
        severity="warning"
        data-testid="workflow-scripting-switched-off-banner"
        sx={{ borderRadius: 0, flexShrink: 0 }}
      >
        {scriptHolderBanner} {SCRIPTING_ON_REMEDY}
      </Alert>
    )}

    {graphIsThisWorkflows && <LoadedDocumentFaultNotice />}

    {saveReport && (
      <SaveReportAlert
        report={saveReport}
        onPublish={() => handleSave(true)}
        onReload={reloadWorkflow}
        onRetry={(repeat, base) => {
          setSaveReport(null)
          void submit(repeat, base, 0)
        }}
        onDismiss={() => setSaveReport(null)}
      />
    )}

    {navigationNotice && (
      <Alert
        severity="warning"
        data-testid="finding-navigation-notice"
        onClose={() => setNavigationNotice(null)}
        sx={{ borderRadius: 0, flexShrink: 0 }}
      >
        {navigationNotice}
      </Alert>
    )}
  </>
  )
}

interface VersionPanelsProps {
  workflow: WorkflowResponse | undefined
  savable: boolean
  isSaving: boolean
  submit: (request: WorkflowRequest, base: WorkflowDocument | null, automaticRetries: number) => Promise<void>
  isHistoryOpen: boolean
  setIsHistoryOpen: (value: boolean) => void
  setDiffTarget: (version: number | null) => void
  setRollbackConfirm: (version: number | null) => void
  readDocument: () => WorkflowDocument
  diffTarget: number | null
  blockTypes: BlockTypes
}

function VersionPanels(ctx: VersionPanelsProps) {
  const { workflow, savable, isSaving, submit, isHistoryOpen, setIsHistoryOpen, setDiffTarget, setRollbackConfirm, readDocument, diffTarget, blockTypes } = ctx
  return workflow && (
    <>
    <WorkflowVersionHistoryDrawer
      workflowId={workflow.id}
      currentVersionNumber={workflow.currentVersionNumber}
      isOpen={isHistoryOpen}
      onClose={() => setIsHistoryOpen(false)}
      onDiff={(v) => {
        setDiffTarget(v)
      }}
      onRollback={(v) => {
        setRollbackConfirm(v)
      }}
      onPublish={() => void submit({ door: 'publish', workflowId: workflow.id }, savable ? readDocument() : null, 1)}
      isPublishing={isSaving}
      hasUnpublishedChanges={!!workflow.draftVersionId}
    />

    {diffTarget && workflow.currentVersionNumber && (
      <WorkflowDiffView
        workflowId={workflow.id}
        versionA={diffTarget}
        versionB={workflow.currentVersionNumber}
        blockTypes={blockTypes}
        isOpen={!!diffTarget}
        onClose={() => setDiffTarget(null)}
      />
    )}
  </>
  )
}

interface RollbackConfirmProps {
  workflow: WorkflowResponse | undefined
  savable: boolean
  submit: (request: WorkflowRequest, base: WorkflowDocument | null, automaticRetries: number) => Promise<void>
  setRollbackConfirm: (version: number | null) => void
  readDocument: () => WorkflowDocument
  rollbackConfirm: number | null
}

function RollbackConfirm(ctx: RollbackConfirmProps) {
  const { workflow, savable, submit, setRollbackConfirm, readDocument, rollbackConfirm } = ctx
  return (
  <AppConfirmDialog
    open={rollbackConfirm !== null}
    title={`Rollback to version ${rollbackConfirm ?? ''}`}
    message={`Are you sure you want to rollback to version ${rollbackConfirm ?? ''}? This will create a new version based on version ${rollbackConfirm ?? ''}.`}
    confirmLabel="Rollback"
    onConfirm={() => {
      if (rollbackConfirm !== null && workflow) {
        void submit({ door: 'rollback', workflowId: workflow.id, versionNumber: rollbackConfirm }, savable ? readDocument() : null, 1)
      }
      setRollbackConfirm(null)
    }}
    onCancel={() => setRollbackConfirm(null)}
  />
    )
}

function editorGates(inputs: {
  workflow: WorkflowResponse | undefined
  loadedWorkflowId: string | null
  canvasDirty: boolean
  settingsDirty: boolean
  reloadAccepted: boolean
  loadedDocumentFault: EditorStoreState['loadedDocumentFault']
}) {
  const { workflow, loadedWorkflowId, canvasDirty, settingsDirty, reloadAccepted, loadedDocumentFault } = inputs
  const graphIsThisWorkflows = workflow === undefined || loadedWorkflowId === workflow.id
  const isDirty = graphIsThisWorkflows && (canvasDirty || settingsDirty)
  const keepsEdits = loadedWorkflowId === workflow?.id && isDirty && !reloadAccepted
  const savable = graphIsThisWorkflows && loadedDocumentFault === null
  return { graphIsThisWorkflows, isDirty, keepsEdits, savable }
}

function closeWhenClean(closeOnceClean: { current: boolean }, isDirty: boolean, onClose: () => void) {
  if (!closeOnceClean.current || isDirty) return
  closeOnceClean.current = false
  onClose()
}

function syncWorkflowChange(workflow: WorkflowResponse | undefined, keepsEdits: boolean, targets: SyncTargets) {
  targets.setLastSyncedWorkflow(workflow)
  targets.setLastSyncedDraftVersionId(undefined)
  if (!keepsEdits) loadStoredWorkflowSettings(workflow, targets)
}

function syncDraftVersionChange(
  draftVersionData: NonNullable<Awaited<ReturnType<typeof api.workflows.getVersion>>>,
  workflow: WorkflowResponse | undefined,
  keepsEdits: boolean,
  targets: SyncTargets,
) {
  targets.setLastSyncedDraftVersionId(draftVersionData.id)
  if (!keepsEdits) loadDraftVersion(draftVersionData, workflow, targets)
}

function scriptBannerOf(
  scriptingSwitchedOn: boolean,
  workflow: WorkflowResponse | undefined,
  graphIsThisWorkflows: boolean,
  rootNodes: RootNodes,
): string | null {
  return scriptingSwitchedOn
    ? null
    : scriptHolderNotice({
        published: !!workflow?.currentVersionId && definitionHoldsScriptBlock(workflow.definitionJson),
        draft: graphIsThisWorkflows && nodesHoldScriptBlock(rootNodes),
        hasPublishedVersion: !!workflow?.currentVersionId,
      })
}

function isNewLiveAnswer(analysis: EditorStoreState['analysis'], revision: number, liveAnswer: DraftAnalysis | null): analysis is DraftAnalysis {
  return analysis !== null && analysis.revision === revision && analysis !== liveAnswer
}

function liveAnswerStatus(liveAnswer: DraftAnalysis | null, analysisError: unknown, revision: number) {
  const liveKnown = liveAnswer !== null && analysisError === null
  const checking = liveKnown && liveAnswer.revision !== revision
  return { liveKnown, checking }
}

function isCleanAnalysis(state: EditorStoreState): boolean {
  return state.analysisError === null && state.analysis !== null && state.analysis.revision === state.revision
    && state.analysis.diagnostics.length === 0
}

function compileProblemsOf(
  liveAnswer: DraftAnalysis | null,
  liveKnown: boolean,
  reportedByClientCheck: (problem: DraftAnalysis['diagnostics'][number]) => boolean,
): DraftAnalysis['diagnostics'] {
  return liveKnown && liveAnswer !== null ? liveAnswer.diagnostics.filter((problem) => !reportedByClientCheck(problem)) : []
}

function savedProblemsOf(
  lastSave: { diagnostics: CompilationDiagnosticResponse[]; validatorFindings: boolean },
  liveKnown: boolean,
): CompilationDiagnosticResponse[] {
  return lastSave.validatorFindings || !liveKnown ? lastSave.diagnostics : []
}

function cancelRetry(retryTimer: { current: ReturnType<typeof setTimeout> | null }) {
  if (retryTimer.current !== null) clearTimeout(retryTimer.current)
  retryTimer.current = null
}

function isUnchangedSince(
  base: WorkflowDocument | null,
  loadedDocumentFault: EditorStoreState['loadedDocumentFault'],
  latestDocument: () => WorkflowDocument,
): boolean {
  return base === null || loadedDocumentFault !== null || sameDocument(latestDocument(), base)
}

function compiledCleanAtSendOf(request: WorkflowRequest, sentClean: boolean, dirtyNow: boolean): boolean {
  return request.door === 'publish' ? sentClean || dirtyNow : sentClean
}

function savedBodyOf(request: WorkflowRequest): WorkflowSaveBody | null {
  return request.door === 'update' ? request.body : null
}

type SaveRoute = 'ignore' | 'structural' | 'warn' | 'save'

function saveRouteOf(savable: boolean, structuralCount: number, errorCount: number): SaveRoute {
  if (!savable) return 'ignore'
  if (structuralCount > 0) return 'structural'
  if (errorCount > 0) return 'warn'
  return 'save'
}

function draftVersionNumberOf(workflow: WorkflowResponse | undefined): number | null {
  return workflow?.draftVersionId ? workflow.draftVersionNumber ?? null : null
}

function toggled(ids: string[], id: string): string[] {
  return ids.includes(id) ? ids.filter((other) => other !== id) : [...ids, id]
}

const ENDED_DEBUG_STATUSES: ReadonlySet<DebugSessionStatus> = new Set(['Completed', 'Cancelled', 'Failed'])

function hasOpenDebugSession({ session }: ReturnType<typeof useWorkflowDebugSession>): boolean {
  return session !== null && !ENDED_DEBUG_STATUSES.has(session.status)
}

async function stopDebugSession(
  debugSession: ReturnType<typeof useWorkflowDebugSession>,
  targets: Pick<DebugStartTargets, 'setDebugSessionId' | 'setDebugStartRefusal' | 'setIsDebugPanelOpen'>,
) {
  try {
    if (await debugSession.kill() === 'sessionLost') return
    await debugSession.deleteSession()
  } catch {
  }
  targets.setDebugSessionId(null)
  targets.setDebugStartRefusal(null)
  targets.setIsDebugPanelOpen(false)
}

const WorkflowEditorBody: React.FC<WorkflowEditorProps> = ({
  workflow,
  blockTypes,
  onSave,
  onClose
}) => {
  const {
    loadStoredWorkflow,
    setBlockTypes,
    setWorkflowParams,
    selectedEdgeId,
    setSelectedEdge,
    setSelectedNode,
    flashNode,
    getWorkflowDefinition,
    edges,
    isDirty: canvasDirty,
    markSaved,
    canvasStack,
    exitToLevel,
    enterSubCanvas,
    removeEdge,
    loadedDocumentFault,
    blockTypes: catalogue,
    analysis,
    analysisError,
    revision,
  } = useWorkflowEditorStore(useShallow((state) => ({
    loadStoredWorkflow: state.loadStoredWorkflow,
    setBlockTypes: state.setBlockTypes,
    setWorkflowParams: state.setWorkflowParams,
    selectedEdgeId: state.selectedEdgeId,
    setSelectedEdge: state.setSelectedEdge,
    setSelectedNode: state.setSelectedNode,
    flashNode: state.flashNode,
    getWorkflowDefinition: state.getWorkflowDefinition,
    edges: state.edges,
    isDirty: state.isDirty,
    markSaved: state.markSaved,
    canvasStack: state.canvasStack,
    exitToLevel: state.exitToLevel,
    enterSubCanvas: state.enterSubCanvas,
    removeEdge: state.removeEdge,
    loadedDocumentFault: state.loadedDocumentFault,
    blockTypes: state.blockTypes,
    analysis: state.analysis,
    analysisError: state.analysisError,
    revision: state.revision,
  })))
  const nodes = useNodesIgnoringPositions()
  const {
    structure: structuralFindings,
    errors: validationErrorFindings,
    warnings: validationWarningFindings,
  } = useWorkflowEditorFindings()

  const isInSubCanvas = canvasStack.length > 0

  const analysedWorkflowId = workflow?.id ?? null
  useEffect(() => {
    setAnalysedWorkflowId(analysedWorkflowId)
    return () => { setAnalysedWorkflowId(null) }
  }, [analysedWorkflowId])

  const [isCloseConfirmOpen, setIsCloseConfirmOpen] = useState(false)
  const [rollbackConfirm, setRollbackConfirm] = useState<number | null>(null)

  const [isParamsDialogOpen, setIsParamsDialogOpen] = useState(false)
  const [isSaveWarningOpen, setIsSaveWarningOpen] = useState(false)
  const [pendingAutoPublish, setPendingAutoPublish] = useState(false)
  const [isStructuralBlockOpen, setIsStructuralBlockOpen] = useState(false)
  const [isHistoryOpen, setIsHistoryOpen] = useState(false)
  const [diffTarget, setDiffTarget] = useState<number | null>(null)

  const [debugSessionId, setDebugSessionId] = useState<string | null>(null)
  const [isDebugPanelOpen, setIsDebugPanelOpen] = useState(false)
  const [isDebugLoading, setIsDebugLoading] = useState(false)
  const [isDebugStartDialogOpen, setIsDebugStartDialogOpen] = useState(false)
  const [debugStartRefusal, setDebugStartRefusal] = useState<DebugStartRefusal | null>(null)
  const [breakpoints, setBreakpoints] = useState<string[]>([])
  const [changeMessage, setChangeMessage] = useState('')

  const [initialSettings] = useState(() => storedSettingsOf(workflow))
  const [workflowName, setWorkflowName] = useState(initialSettings.name)
  const [workflowDescription, setWorkflowDescription] = useState(initialSettings.description)
  const [workflowFolderId, setWorkflowFolderId] = useState(initialSettings.folderId)
  const [concurrency, setConcurrency] = useState(initialSettings.concurrency)
  const [executionTimeoutSeconds, setExecutionTimeoutSeconds] = useState(initialSettings.executionTimeoutSeconds)
  const [retryPolicyJson, setRetryPolicyJson] = useState(initialSettings.retryPolicyJson)
  const [inputParameters, setInputParameters] = useState<WorkflowParameter[]>(() => readParameters(workflow?.inputParametersJson))
  const [outputParameters, setOutputParameters] = useState<WorkflowParameter[]>(() => readParameters(workflow?.outputParametersJson))

  const readSettings = (): WorkflowSettings => ({
    inputs: JSON.stringify(inputParameters),
    outputs: JSON.stringify(outputParameters),
    name: workflowName,
    description: workflowDescription,
    folderId: workflowFolderId,
    concurrency,
    executionTimeoutSeconds,
    retryPolicyJson,
  })
  const [loadedSettings, setLoadedSettings] = useState<WorkflowSettings>(readSettings)
  const settingsDirty = !sameSettings(readSettings(), loadedSettings)

  const loadParameters = (inputsJson: string | null | undefined, outputsJson: string | null | undefined) => {
    const inputs = readParameters(inputsJson)
    const outputs = readParameters(outputsJson)
    setInputParameters(inputs)
    setOutputParameters(outputs)
    setLoadedSettings((current) => ({ ...current, inputs: JSON.stringify(inputs), outputs: JSON.stringify(outputs) }))
  }

  const draftVersionNumber = draftVersionNumberOf(workflow)
  const draftVersionQuery = useQuery({
    queryKey: queryKeys.workflowVersion(workflow?.id ?? '', draftVersionNumber ?? 0),
    queryFn: ({ signal }) => api.workflows.getVersion(workflow!.id, draftVersionNumber!, signal),
    enabled: !!workflow?.id && draftVersionNumber !== null,
    staleTime: Infinity,
  })
  const draftVersionData = draftVersionQuery.data

  const [lastSyncedWorkflow, setLastSyncedWorkflow] = useState<WorkflowResponse | undefined>(undefined)
  const [lastSyncedDraftVersionId, setLastSyncedDraftVersionId] = useState<string | null | undefined>(undefined)

  const [loadedWorkflowId, setLoadedWorkflowId] = useState<string | null>(null)
  const [reloadAccepted, setReloadAccepted] = useState(false)
  const { graphIsThisWorkflows, isDirty, keepsEdits, savable } = editorGates({
    workflow,
    loadedWorkflowId,
    canvasDirty,
    settingsDirty,
    reloadAccepted,
    loadedDocumentFault,
  })

  const { ConfirmDialog } = useUnsavedChanges(isDirty, { context: 'workflow' })
  const closeOnceClean = useRef(false)
  useEffect(() => {
    closeWhenClean(closeOnceClean, isDirty, onClose)
  })

  const syncTargets: SyncTargets = {
    setWorkflowName,
    setWorkflowDescription,
    setWorkflowFolderId,
    setConcurrency,
    setExecutionTimeoutSeconds,
    setRetryPolicyJson,
    setLoadedSettings,
    loadParameters,
    loadStoredWorkflow,
    markSaved,
    setLoadedWorkflowId,
    setReloadAccepted,
    setLastSyncedWorkflow,
    setLastSyncedDraftVersionId,
  }

  if (workflow !== lastSyncedWorkflow) syncWorkflowChange(workflow, keepsEdits, syncTargets)

  if (draftVersionData && draftVersionData.id !== lastSyncedDraftVersionId) {
    syncDraftVersionChange(draftVersionData, workflow, keepsEdits, syncTargets)
  }

  const rootNodes = rootCanvasNodes(nodes, edges, canvasStack)
  const scriptingSwitchedOn = useIsCapabilityOn('cSharpScripting')
  const scriptHolderBanner = scriptBannerOf(scriptingSwitchedOn, workflow, graphIsThisWorkflows, rootNodes)
  const labelOnCanvas = (nodeId: string | null, canvasPath: readonly CanvasPathSegment[]) =>
    canvasLabel(nodeId, canvasPath, rootNodes, blockTypes)
  const labelProblemOnCanvas = (problem: CompileProblem) =>
    problemLabel(problem, rootNodes, blockTypes, inputParameters, outputParameters)

  const validationSummary = buildValidationSummary(
    validationErrorFindings,
    validationWarningFindings,
    labelOnCanvas,
  )

  const modelFindings = useModelFindings({ objectType: 'workflow', objectId: workflow?.id ?? '' })
  const modelFindingGroups = groupModelFindingsByBlock(modelFindings.data ?? [], rootNodes)
  const absentBlockLabel = (blockId: string) => absentBlockLabelOf(workflow, blockId, blockTypes)

  useEffect(() => {
    setBlockTypes(blockTypes)
  }, [blockTypes, setBlockTypes])

  useEffect(() => {
    setWorkflowParams(inputParameters, outputParameters)
  }, [inputParameters, outputParameters, setWorkflowParams])

  const queryClient = useQueryClient()
  const [saveReport, setSaveReport] = useState<SaveReport | null>(null)
  const [isSaving, setIsSaving] = useState(false)
  const [lastSave, setLastSave] = useState<{ diagnostics: CompilationDiagnosticResponse[]; validatorFindings: boolean }>({
    diagnostics: [],
    validatorFindings: false,
  })
  const [problemsOpen, setProblemsOpen] = useState(false)
  const [liveAnswer, setLiveAnswer] = useState<DraftAnalysis | null>(null)
  if (isNewLiveAnswer(analysis, revision, liveAnswer)) setLiveAnswer(analysis)
  const { liveKnown, checking } = liveAnswerStatus(liveAnswer, analysisError, revision)
  const liveAnswerIsClean = () => isCleanAnalysis(useWorkflowEditorStore.getState())
  const setSavedProblems = (diagnostics: CompilationDiagnosticResponse[], compiledClean: boolean) => {
    setLastSave({ diagnostics, validatorFindings: compiledClean })
    if (diagnostics.length > 0) setProblemsOpen(true)
  }
  const keepSavedProblems = (diagnostics: CompilationDiagnosticResponse[]) => {
    setLastSave((previous) => lastSaveKeeping(previous, diagnostics, liveKnown))
    if (diagnostics.length > 0) setProblemsOpen(true)
  }
  const reportedByClientCheck = (problem: ClientCheckedProblem) => isReportedByClientCheck(validationErrorFindings, problem)
  const compileProblems = compileProblemsOf(liveAnswer, liveKnown, reportedByClientCheck)
  const savedProblems = savedProblemsOf(lastSave, liveKnown)
  const problemCount = compileProblems.length + savedProblems.length
  const checkFailure = checkFailureMessage(analysisError)
  const [navigationNotice, setNavigationNotice] = useState<string | null>(null)
  const retryTimer = useRef<ReturnType<typeof setTimeout> | null>(null)
  useEffect(() => () => {
    if (retryTimer.current !== null) clearTimeout(retryTimer.current)
  }, [])

  const readDocument = (): WorkflowDocument => ({
    definition: JSON.stringify(getWorkflowDefinition()),
    ...readSettings(),
  })
  const latestDocument = useRef(readDocument)
  const dirtyNow = useRef(isDirty)
  useEffect(() => {
    latestDocument.current = readDocument
    dirtyNow.current = isDirty
  })

  const unchangedSince = (base: WorkflowDocument | null): boolean =>
    isUnchangedSince(base, useWorkflowEditorStore.getState().loadedDocumentFault, latestDocument.current)

  const refreshWorkflowList = () => {
    void queryClient.invalidateQueries({ queryKey: queryKeys.workflows, exact: true })
    void queryClient.invalidateQueries({ queryKey: queryKeys.workflowScriptHolders })
  }

  const rollbackTo = async (workflowId: string, versionNumber: number): Promise<WorkflowResponse> => {
    try {
      return await api.workflows.rollback(workflowId, versionNumber)
    } catch (error) {
      if (readWorkflowSaveRefusal(error).kind !== 'doesNotCompile') throw error
      const stored = await api.workflows.get(workflowId).catch(() => null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflow(workflowId) })
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflowVersions(workflowId) })
      refreshWorkflowList()
      if (!stored?.draftVersionId || stored.draftVersionId === workflow?.draftVersionId) throw error
      throw new RollbackStoredAsDraft(error, versionNumber)
    }
  }

  const sendRequest = async (request: WorkflowRequest, base: WorkflowDocument | null): Promise<SentAnswer> => {
    switch (request.door) {
      case 'update': {
        const body = request.body
        const answer = await onSave(body)
        return {
          outcome: answer.outcome,
          versionNumber: answer.versionNumber,
          diagnostics: answer.diagnostics,
          disabledAutomations: answer.cascade?.disabledAutomations.length ?? 0,
        }
      }
      case 'publish': {
        const published = await api.workflows.publish(request.workflowId)
        void queryClient.invalidateQueries({ queryKey: queryKeys.workflow(request.workflowId) })
        void queryClient.invalidateQueries({ queryKey: queryKeys.workflowVersions(request.workflowId) })
        refreshWorkflowList()
        setIsHistoryOpen(false)
        return { outcome: 'Published', versionNumber: published.currentVersionNumber ?? null, diagnostics: [], disabledAutomations: 0 }
      }
      case 'rollback': {
        const current = await rollbackTo(request.workflowId, request.versionNumber)
        setReloadAccepted(unchangedSince(base))
        queryClient.setQueryData(queryKeys.workflow(request.workflowId), current)
        void queryClient.invalidateQueries({ queryKey: queryKeys.workflowVersions(request.workflowId) })
        refreshWorkflowList()
        setIsHistoryOpen(false)
        return { outcome: 'Published', versionNumber: current.currentVersionNumber ?? null, diagnostics: [], disabledAutomations: 0 }
      }
    }
  }

  const discardEditsAndClose = () => {
    markSaved()
    setLoadedSettings(readSettings())
    closeOnceClean.current = true
  }

  const markSentSaved = (sent: WorkflowSettings) => {
    markSaved()
    setLoadedSettings(settingsOf(sent))
  }

  const submitEffects: SubmitEffects = {
    setSavedProblems,
    keepSavedProblems,
    setLastSave,
    unchangedSince,
    markSentSaved,
    setChangeMessage,
    setSaveReport,
    scheduleRetry: (repeat, base, seconds, remaining) => {
      retryTimer.current = setTimeout(() => void submit(repeat, base, remaining), seconds * 1000)
    },
  }

  const submit = async (request: WorkflowRequest, base: WorkflowDocument | null, automaticRetries: number): Promise<void> => {
    cancelRetry(retryTimer)
    setIsSaving(true)
    const sentClean = unchangedSince(base) && liveAnswerIsClean()
    const compiledCleanAtSend = compiledCleanAtSendOf(request, sentClean, dirtyNow.current)
    const saved = savedBodyOf(request)
    try {
      const answer = await sendRequest(request, base)
      recordSaveAnswer(answer, { saved, base, compiledCleanAtSend }, submitEffects)
    } catch (error) {
      recordSaveRefusal(error, request, { saved, base, compiledCleanAtSend }, automaticRetries, submitEffects)
    } finally {
      setIsSaving(false)
    }
  }

  const performSave = (autoPublish: boolean) => {
    if (!savable) return
    const base = readDocument()
    void submit({ door: 'update', body: { ...base, changeMessage: changeMessage || null, autoPublish } }, base, 1)
  }

  const handleSave = (autoPublish: boolean) => {
    const routes: Record<SaveRoute, () => void> = {
      ignore: () => {},
      structural: () => setIsStructuralBlockOpen(true),
      warn: () => {
        setPendingAutoPublish(autoPublish)
        setIsSaveWarningOpen(true)
      },
      save: () => performSave(autoPublish),
    }
    routes[saveRouteOf(savable, structuralFindings.length, validationErrorFindings.length)]()
  }

  const focusFinding = (nodeId: string | null, canvasPath: readonly CanvasPathSegment[] = ROOT_CANVAS) =>
    focusFindingOn(nodeId, canvasPath, {
      canvasStack,
      rootNodes,
      catalogue,
      setNavigationNotice,
      exitToLevel,
      enterSubCanvas,
      setSelectedNode,
      flashNode,
    })

  const handleCanvasClick = () => {
    setSelectedNode(null)
    setSelectedEdge(null)
  }

  const reloadWorkflow = () => {
    setSaveReport(null)
    setReloadAccepted(true)
    if (workflow) void queryClient.invalidateQueries({ queryKey: queryKeys.workflow(workflow.id) })
  }

  const debugSession = useWorkflowDebugSession({
    workflowId: workflow?.id ?? '',
    sessionId: debugSessionId,
    enabled: !!workflow,
  })

  const blockIds = new Set(allNodeIds(rootNodes))
  const existingBlocks = (ids: string[]) => ids.filter((id) => blockIds.has(id))
  const shownBreakpoints = existingBlocks(breakpoints)

  const toggleBreakpoint = async (nodeId: string) => {
    const next = toggled(breakpoints, nodeId)
    setBreakpoints(next)
    if (!hasOpenDebugSession(debugSession)) return
    try {
      await debugSession.setBreakpoints(existingBlocks(next))
    } catch {
      setBreakpoints((current) => toggled(current, nodeId))
      setIsDebugPanelOpen(true)
    }
  }

  const handleDebugStart = (inputParametersJson: string) =>
    runDebugStart(workflow, inputParametersJson, {
      breakpoints: shownBreakpoints,
      debugSession,
      setIsDebugStartDialogOpen,
      setIsDebugLoading,
      setDebugStartRefusal,
      setDebugSessionId,
      setIsDebugPanelOpen,
    })

  const handleDebugStop = () =>
    stopDebugSession(debugSession, { setDebugSessionId, setDebugStartRefusal, setIsDebugPanelOpen })

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', height: '100%', overflow: 'hidden' }}>
      <EditorBanners workflow={workflow} graphIsThisWorkflows={graphIsThisWorkflows} savable={savable} isSaving={isSaving} handleSave={handleSave} scriptHolderBanner={scriptHolderBanner} saveReport={saveReport} reloadWorkflow={reloadWorkflow} setSaveReport={setSaveReport} submit={submit} navigationNotice={navigationNotice} setNavigationNotice={setNavigationNotice} />

      <Box sx={{ display: 'flex', flexGrow: 1, overflow: 'hidden', position: 'relative' }}>
        {graphIsThisWorkflows && <BlockPalette />}

        <Box sx={{ flexGrow: 1, position: 'relative', bgcolor: 'background.default', overflow: 'hidden', minWidth: 0 }}>
          {graphIsThisWorkflows ? (
            <WorkflowCanvas
              onCanvasClick={handleCanvasClick}
              describeUnavailableBlock={describeUnavailableScriptBlock}
              debugBreakpoints={shownBreakpoints}
              onToggleBreakpoint={(nodeId) => void toggleBreakpoint(nodeId)}
              debugPausedNodeId={isDebugPanelOpen ? debugSession.currentPauseNodeId : undefined}
            />
          ) : (
            <DraftReadState failed={draftVersionQuery.isError && !draftVersionQuery.isFetching} onRetry={() => void draftVersionQuery.refetch()} />
          )}

          <EditorToolbar workflow={workflow} graphIsThisWorkflows={graphIsThisWorkflows} savable={savable} isSaving={isSaving} isDirty={isDirty} isInSubCanvas={isInSubCanvas} loadedDocumentFault={loadedDocumentFault} handleSave={handleSave} setIsHistoryOpen={setIsHistoryOpen} setIsParamsDialogOpen={setIsParamsDialogOpen} setIsCloseConfirmOpen={setIsCloseConfirmOpen} setIsDebugStartDialogOpen={setIsDebugStartDialogOpen} onClose={onClose} isDebugPanelOpen={isDebugPanelOpen} isDebugLoading={isDebugLoading} debugSession={debugSession} handleDebugStart={handleDebugStart} handleDebugStop={handleDebugStop} />

          {graphIsThisWorkflows && (validationSummary.uniqueErrorCount > 0 || validationSummary.uniqueWarningCount > 0 || problemCount > 0 || checkFailure !== null || modelFindingGroups.length > 0) && (
            renderFindingsOverlay({ workflow, setProblemsOpen, validationSummary, problemCount, checkFailure, modelFindingGroups, compileProblems, savedProblems, checking, problemsOpen, labelProblemOnCanvas, focusFinding, labelOnCanvas, absentBlockLabel })
          )}
        </Box>

        {graphIsThisWorkflows && <NodeConfigPanel workflowId={workflow?.id} />}
      </Box>

      {graphIsThisWorkflows && selectedEdgeId && (
        <MappingDialog
          edgeId={selectedEdgeId}
          onClose={() => setSelectedEdge(null)}
        />
      )}

      <ParameterDeclarationDialog
        isOpen={isParamsDialogOpen}
        onClose={() => setIsParamsDialogOpen(false)}
        inputParameters={inputParameters}
        setInputParameters={setInputParameters}
        outputParameters={outputParameters}
        setOutputParameters={setOutputParameters}
        name={workflowName}
        setName={setWorkflowName}
        description={workflowDescription}
        setDescription={setWorkflowDescription}
        folderId={workflowFolderId}
        setFolderId={setWorkflowFolderId}
        concurrency={concurrency}
        setConcurrency={setConcurrency}
        executionTimeoutSeconds={executionTimeoutSeconds}
        setExecutionTimeoutSeconds={setExecutionTimeoutSeconds}
        retryPolicyJson={retryPolicyJson}
        setRetryPolicyJson={setRetryPolicyJson}
      />

      <CloseConfirmDialog setIsCloseConfirmOpen={setIsCloseConfirmOpen} discardEditsAndClose={discardEditsAndClose} isCloseConfirmOpen={isCloseConfirmOpen} />

      <SaveWarningDialog setIsSaveWarningOpen={setIsSaveWarningOpen} validationSummary={validationSummary} pendingAutoPublish={pendingAutoPublish} performSave={performSave} isSaveWarningOpen={isSaveWarningOpen} />

      {renderStructuralBlockDialog({ setIsStructuralBlockOpen, focusFinding, structuralFindings, removeEdge, isStructuralBlockOpen })}

      <VersionPanels workflow={workflow} savable={savable} isSaving={isSaving} submit={submit} isHistoryOpen={isHistoryOpen} setIsHistoryOpen={setIsHistoryOpen} setDiffTarget={setDiffTarget} setRollbackConfirm={setRollbackConfirm} readDocument={readDocument} diffTarget={diffTarget} blockTypes={blockTypes} />

      <DebugPanel
        open={isDebugPanelOpen}
        onClose={() => setIsDebugPanelOpen(false)}
        session={debugSession.session}
        snapshots={debugSession.snapshots}
        latestSnapshot={debugSession.latestSnapshot}
        isPaused={debugSession.isPaused}
        currentPauseNodeId={debugSession.currentPauseNodeId}
        breakpoints={shownBreakpoints}
        draftDiffers={!!workflow?.draftVersionId || isDirty}
        isConnected={debugSession.isConnected}
        commandError={debugSession.commandError}
        sessionLost={debugSession.isSessionLost}
        commandPending={debugSession.isCommandPending}
        startRefusal={debugStartRefusal}
        onStep={debugSession.step}
        onStepInto={debugSession.stepInto}
        onStepOver={debugSession.stepOver}
        onResume={debugSession.resume}
        onKill={handleDebugStop}
        onFocusNode={(nodeId) => setSelectedNode(nodeId)}
      />

      {workflow && (
        <DebugStartDialog
          key={`${workflow.id}:${workflow.inputParametersJson}`}
          open={isDebugStartDialogOpen}
          workflowId={workflow.id}
          onStart={handleDebugStart}
          onCancel={() => setIsDebugStartDialogOpen(false)}
        />
      )}

      <ConfirmDialog />

      <RollbackConfirm workflow={workflow} savable={savable} submit={submit} setRollbackConfirm={setRollbackConfirm} readDocument={readDocument} rollbackConfirm={rollbackConfirm} />
    </Box>
  )
}

function DraftReadState({ failed, onRetry }: { failed: boolean; onRetry: () => void }) {
  return (
    <Box sx={{ height: '100%', display: 'flex', alignItems: 'center', justifyContent: 'center', p: 2 }}>
      {failed ? (
        <Alert
          severity="error"
          data-testid="workflow-draft-read-failed"
          action={
            <Button color="inherit" size="small" onClick={onRetry} data-testid="workflow-draft-read-retry">
              Retry
            </Button>
          }
        >
          The unpublished draft of this workflow could not be read, so the editor cannot show it or save over it.
        </Alert>
      ) : (
        <Box data-testid="workflow-draft-reading" sx={{ display: 'flex', alignItems: 'center', gap: 1.5 }}>
          <CircularProgress size={20} />
          <Typography variant="body2" color="textSecondary">Reading the unpublished draft…</Typography>
        </Box>
      )}
    </Box>
  )
}

function SaveReportAlert({
  report,
  onPublish,
  onReload,
  onRetry,
  onDismiss,
}: {
  report: SaveReport
  onPublish: () => void
  onReload: () => void
  onRetry: (repeat: WorkflowRequest, base: WorkflowDocument | null) => void
  onDismiss: () => void
}) {
  if (report.kind === 'answered') {
    const { reading, outcome, laterEdits } = report
    return (
      <Alert
        severity={outcome === 'DraftDoesNotCompile' ? 'error' : reading.published ? 'success' : 'info'}
        data-testid="workflow-save-outcome"
        data-outcome={outcome}
        onClose={onDismiss}
        sx={{ borderRadius: 0, flexShrink: 0 }}
        action={reading.offersPublish ? (
          <Button color="inherit" size="small" onClick={onPublish} data-testid="workflow-save-outcome-publish">
            Publish
          </Button>
        ) : undefined}
      >
        {reading.summary}
        {laterEdits ? ' Edits made after it was sent are not saved yet.' : ''}
      </Alert>
    )
  }
  const { refusal, repeat, base, retryInSeconds } = report
  switch (refusal.kind) {
    case 'changedByAnotherWrite':
      return (
        <Alert
          severity="warning"
          data-testid="workflow-save-refusal"
          data-refusal={refusal.kind}
          sx={{ borderRadius: 0, flexShrink: 0 }}
          action={
            <Button color="inherit" size="small" onClick={onReload} data-testid="workflow-save-reload">
              Reload
            </Button>
          }
        >
          {refusal.detail} Reloading replaces the canvas with what is stored.
        </Alert>
      )
    case 'publishOwed':
    case 'compileUnanswered':
      return (
        <Alert
          severity="warning"
          data-testid="workflow-save-refusal"
          data-refusal={refusal.kind}
          sx={{ borderRadius: 0, flexShrink: 0 }}
          action={repeat ? (
            <Button color="inherit" size="small" onClick={() => onRetry(repeat, base)} data-testid="workflow-save-retry">
              Retry now
            </Button>
          ) : undefined}
        >
          {refusal.detail}
          {retryInSeconds !== null ? ` Trying again in ${retryInSeconds} s.` : ''}
        </Alert>
      )
    case 'doesNotCompile':
    case 'refused':
      return (
        <Alert
          severity="error"
          data-testid="workflow-save-refusal"
          data-refusal={refusal.kind}
          onClose={onDismiss}
          sx={{ borderRadius: 0, flexShrink: 0 }}
        >
          {refusal.detail}
        </Alert>
      )
  }
}
