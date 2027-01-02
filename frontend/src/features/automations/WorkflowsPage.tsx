import { useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useMutation, useQuery } from '@tanstack/react-query'
import {
  Box,
  Typography,
  Button,
  Stack,
  Card,
  CardContent,
  IconButton,
  Dialog,
  TextField,
  DialogTitle,
  DialogContent,
  DialogActions,
  FormControl,
  InputLabel,
  Select,
  MenuItem,
  Skeleton,
  Chip,
  Tooltip,
  Checkbox,
  Alert,
  Switch,
  CircularProgress,
} from '@mui/material'
import AddIcon from '@mui/icons-material/Add'
import EditIcon from '@mui/icons-material/Edit'
import DeleteIcon from '@mui/icons-material/Delete'
import FolderIcon from '@mui/icons-material/Folder'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import FileDownloadIcon from '@mui/icons-material/FileDownload'
import FileUploadIcon from '@mui/icons-material/FileUpload'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryKeys } from '../../lib/queryKeys'
import { readWorkflowSaveRefusal } from './workflowSaveAnswer'
import { WorkflowEditor } from './workflow-editor/WorkflowEditor'
import { FolderList } from './FolderList'
import { ExecutionHistoryTableByWorkflow } from './executions/ExecutionHistoryTable'
import { ExecutionDetailsByWorkflow } from './executions/ExecutionDetails'
import { ActiveRunsPanel } from './executions/ActiveRunsPanel'
import { ImportWorkflowDialog } from './ImportWorkflowDialog'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { Dependents } from '../../components/Dependents'
import { folderIdOfMetadata, folderMetadataOf, type WorkflowSummaryResponse } from '../../contracts/automationContracts'
import type { CascadeValidationResult } from '../../contracts/generated/automations'
import { PageHeader } from '../../components/PageHeader'
import { PageTabs } from '../layout/PageTabs'
import { WORKFLOW_TABS } from '../layout/pageTabsConfig'
import { useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { SCRIPTING_OFF_BADGE, scriptHolderNotice } from './scriptingSwitch'
import { OPEN_EDITOR_PARAM } from '../alerts/findingLinks'
import type { WorkflowSaveBody } from './workflowRequest'
import { Timestamp } from '../../lib/Timestamp'
import { queryClient } from '../../lib/queryClient'
import { useSeedQuery, markForSeeding } from '../../lib/useSeedQuery'
import { RetryButton } from '../../components/RetryButton'

type ViewMode =
  | { kind: 'list' }
  | { kind: 'history'; workflow: WorkflowSummaryResponse }

function isGone(error: Error | null): boolean {
  return error instanceof ApiError && error.status === 404
}

function disablingCascadeOf(cascade: CascadeValidationResult | null | undefined): CascadeValidationResult | null {
  return cascade && cascade.disabledAutomations.length > 0 ? cascade : null
}

function toggledSelection(selected: Set<string>, workflowId: string): Set<string> {
  const next = new Set(selected)
  if (next.has(workflowId)) {
    next.delete(workflowId)
  } else {
    next.add(workflowId)
  }
  return next
}

function scriptHolderNoticeFor(
  workflow: WorkflowSummaryResponse,
  scriptHolders: { publishedHolderIds: string[]; draftHolderIds: string[] } | undefined,
): string | null {
  return scriptHolders
    ? scriptHolderNotice({
        published: scriptHolders.publishedHolderIds.includes(workflow.id),
        draft: scriptHolders.draftHolderIds.includes(workflow.id),
        hasPublishedVersion: workflow.currentVersionNumber != null,
      })
    : null
}

function groupedWorkflowsOf<TFolder extends { id: string }>(
  workflows: WorkflowSummaryResponse[],
  folders: TFolder[],
  filterFolderId: string | null,
): Array<{ folder: TFolder; workflows: WorkflowSummaryResponse[] }> {
  const filteredFolders = filterFolderId
    ? folders.filter(f => f.id === filterFolderId)
    : folders
  return filteredFolders.map(folder => ({
    folder,
    workflows: workflows.filter(w => folderIdOfMetadata(w.hostMetadata) === folder.id),
  })).filter(g => g.workflows.length > 0)
}

function ungroupedWorkflowsOf(
  workflows: WorkflowSummaryResponse[],
  folders: Array<{ id: string }>,
  filterFolderId: string | null,
  foldersLoaded: () => boolean,
): WorkflowSummaryResponse[] {
  if (filterFolderId) return []
  const knownFolderIds = new Set(folders.map(f => f.id))
  return workflows.filter((w) => {
    const folderId = folderIdOfMetadata(w.hostMetadata)
    return !folderId || (foldersLoaded() && !knownFolderIds.has(folderId))
  })
}

function renderWorkflowHistory(
  workflow: WorkflowSummaryResponse,
  selectedExecutionId: string | null,
  setSelectedExecutionId: (id: string | null) => void,
  onBack: () => void,
) {
  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 2 }}>
        <IconButton
          onClick={() => selectedExecutionId ? setSelectedExecutionId(null) : onBack()}
          size="small"
        >
          <ArrowBackIcon />
        </IconButton>
        <Box>
          <Typography variant="h6" sx={{ fontWeight: 700 }}>
            {selectedExecutionId ? 'Execution details' : `History: ${workflow.name}`}
          </Typography>
          {!selectedExecutionId && (
            <Typography variant="caption" color="textSecondary">
              Showing recent executions for this workflow.
            </Typography>
          )}
        </Box>
      </Box>

      {selectedExecutionId ? (
        <ExecutionDetailsByWorkflow
          workflowId={workflow.id}
          executionId={selectedExecutionId}
        />
      ) : (
        <>
          <ActiveRunsPanel workflowId={workflow.id} />
          <ExecutionHistoryTableByWorkflow
            workflowId={workflow.id}
            onSelectExecution={setSelectedExecutionId}
          />
        </>
      )}
    </Stack>
  )
}

export function WorkflowsPage() {
  const permissions = usePermissions()
  const canManage = permissions.includes('automations.manage')

  const [searchParams, setSearchParams] = useSearchParams()
  const editingWorkflowId = searchParams.get(OPEN_EDITOR_PARAM) || null
  const openEditor = (workflowId: string) => setSearchParams({ [OPEN_EDITOR_PARAM]: workflowId })
  const leaveEditor = () => setSearchParams({}, { replace: true })
  const [viewMode, setViewMode] = useState<ViewMode>({ kind: 'list' })
  const [selectedExecutionId, setSelectedExecutionId] = useState<string | null>(null)
  const [isCreateDialogOpen, setIsCreateDialogOpen] = useState(false)
  const [newWorkflowName, setNewWorkflowName] = useState('')
  const [selectedFolderId, setSelectedFolderId] = useState<string>('')
  const [filterFolderId, setFilterFolderId] = useState<string | null>(null)
  const [isImportDialogOpen, setIsImportDialogOpen] = useState(false)
  const [selectedWorkflowIds, setSelectedWorkflowIds] = useState<Set<string>>(new Set())
  const [deleteConfirmWorkflow, setDeleteConfirmWorkflow] = useState<WorkflowSummaryResponse | null>(null)

  const workflowsQuery = useQuery({
    queryKey: queryKeys.workflows,
    queryFn: ({ signal }) => apiClient.workflows.list(signal),
  })

  const scriptingSwitchedOn = useIsCapabilityOn('cSharpScripting')
  const scriptHoldersQuery = useQuery({
    queryKey: queryKeys.workflowScriptHolders,
    queryFn: ({ signal }) => apiClient.workflows.scriptHolders(signal),
    enabled: !scriptingSwitchedOn,
  })
  const scriptHolders = scriptingSwitchedOn || scriptHoldersQuery.isError ? undefined : scriptHoldersQuery.data
  const scriptHolderNoticeOf = (workflow: WorkflowSummaryResponse) => scriptHolderNoticeFor(workflow, scriptHolders)

  const foldersQuery = useQuery({
    queryKey: queryKeys.automationFolders,
    queryFn: ({ signal }) => apiClient.automationFolders.list(signal),
  })

  const blockTypesQuery = useQuery({
    queryKey: queryKeys.workflowBlocks,
    queryFn: ({ signal }) => apiClient.workflowBlocks.list(signal),
  })

  const workflowQuery = useSeedQuery({
    queryKey: queryKeys.workflow(editingWorkflowId ?? ''),
    queryFn: () => apiClient.workflows.get(editingWorkflowId!),
    enabled: !!editingWorkflowId,
  })

  const createMutation = useMutation({
    mutationFn: ({ name, folderId }: { name: string, folderId?: string | null }) => apiClient.workflows.create({
      name,
      hostMetadata: folderMetadataOf(folderId),
      definitionJson: JSON.stringify({ nodes: [], edges: [] }),
      inputParametersJson: '[]',
      outputParametersJson: '[]'
    }),
    onSuccess: (data) => openCreatedWorkflow(data.workflow.id),
    onError: (error) => {
      const refusal = readWorkflowSaveRefusal(error)
      if (refusal.kind === 'publishOwed') openCreatedWorkflow(refusal.stored.workflow.id)
    },
  })

  const enabledMutation = useMutation({
    mutationFn: ({ id, isEnabled }: { id: string; isEnabled: boolean }) =>
      apiClient.workflows.setEnabled(id, { isEnabled }),
    onSuccess: (_result, { id }) => {
      markForSeeding(queryClient, queryKeys.workflow(id))
    },
  })

  function openCreatedWorkflow(workflowId: string) {
    openEditor(workflowId)
    setIsCreateDialogOpen(false)
    setNewWorkflowName('')
    setSelectedFolderId('')
    createMutation.reset()
  }

  const updateMutation = useMutation({
    mutationFn: ({ id, definition, inputs, outputs, name, description, folderId, concurrency, executionTimeoutSeconds, retryPolicyJson, changeMessage, autoPublish }: WorkflowSaveBody & { id: string }) =>
      apiClient.workflows.update(id, {
        name,
        description,
        definitionJson: definition,
        inputParametersJson: inputs,
        outputParametersJson: outputs,
        hostMetadata: folderMetadataOf(folderId),
        executionTimeoutSeconds,
        retryPolicyJson,
        changeMessage,
        autoPublish,
        mode: concurrency.mode,
        maxConcurrentRuns: concurrency.maxConcurrentRuns,
        maxQueuedRuns: concurrency.maxQueuedRuns,
        overflowBehavior: concurrency.overflowBehavior,
      }),
    onSuccess: (data, variables) => {
      queryClient.setQueryData(queryKeys.workflow(variables.id), data.workflow)
      setCascadeResult(disablingCascadeOf(data.cascade))
    },
    onSettled: (_data, error, { id }) => {
      if (error) markForSeeding(queryClient, queryKeys.workflow(id))
    }
  })

  const [cascadeResult, setCascadeResult] = useState<CascadeValidationResult | null>(null)

  const [cascadeEditWorkflowId, setCascadeEditWorkflowId] = useState<string | null>(editingWorkflowId)
  if (editingWorkflowId !== cascadeEditWorkflowId) {
    setCascadeEditWorkflowId(editingWorkflowId)
    setCascadeResult(null)
  }

  const deleteMutation = useMutation({
    mutationFn: apiClient.workflows.delete,
  })

  const bulkExportMutation = useMutation({
    mutationFn: (workflowIds: string[]) => apiClient.workflows.exportBundle(workflowIds),
    onSuccess: (blob) => {
      const url = URL.createObjectURL(blob)
      const a = document.createElement('a')
      a.href = url
      a.download = `workflows-bundle-${new Date().toISOString().split('T')[0]}.zip`
      a.click()
      URL.revokeObjectURL(url)
      setSelectedWorkflowIds(new Set())
    }
  })

  const exportMutation = useMutation({
    mutationFn: async ({ workflowId, workflowName }: { workflowId: string; workflowName: string }) => {
      const dto = await apiClient.workflows.export(workflowId)
      const blob = new Blob([JSON.stringify(dto, null, 2)], { type: 'application/json' })
      const url = URL.createObjectURL(blob)
      const a = document.createElement('a')
      a.href = url
      a.download = `${workflowName.replace(/[^a-z0-9]/gi, '_').toLowerCase()}.json`
      a.click()
      URL.revokeObjectURL(url)
    },
  })

  function handleBulkExport() {
    if (selectedWorkflowIds.size > 0) {
      bulkExportMutation.mutate(Array.from(selectedWorkflowIds))
    }
  }

  function toggleWorkflowSelection(workflowId: string) {
    setSelectedWorkflowIds(toggledSelection(selectedWorkflowIds, workflowId))
  }

  if (!canManage) {
    return (
      <Stack spacing={3} sx={{ p: 3 }}>
        <PageTabs tabs={WORKFLOW_TABS} ariaLabel="Workflows sections" />
        <Alert severity="warning" data-testid="workflows-restricted">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Workflow management is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not include automations.manage permission.
          </Typography>
        </Alert>
      </Stack>
    )
  }

  const openError = editingWorkflowId ? workflowQuery.error ?? blockTypesQuery.error : null

  if (editingWorkflowId && workflowQuery.data && blockTypesQuery.data && !isGone(workflowQuery.error)) {
    return (
      <Box sx={{ height: { xs: 'calc(100vh - 64px)', lg: '100vh' }, display: 'flex', flexDirection: 'column' }}>
        {cascadeResult && cascadeResult.disabledAutomations.length > 0 && (
          <Alert
            severity="warning"
            onClose={() => setCascadeResult(null)}
            sx={{ flexShrink: 0, borderRadius: 0 }}
            data-testid="cascade-validation-alert"
          >
            <Typography variant="body2" sx={{ fontWeight: 600 }}>
              Published, but {cascadeResult.disabledAutomations.length} automation(s) are on hold
            </Typography>
            <Typography variant="body2" color="textSecondary" component="div">
              {cascadeResult.disabledAutomations.map((a) => (
                <div key={a.automationId}>• {a.automationName}: {a.reason}</div>
              ))}
            </Typography>
          </Alert>
        )}
        <Box sx={{ flex: 1, minHeight: 0 }}>
          <WorkflowEditor
            key={editingWorkflowId}
            workflow={workflowQuery.data}
            blockTypes={blockTypesQuery.data}
            onSave={(body) => updateMutation.mutateAsync({ id: editingWorkflowId, ...body })}
            onClose={leaveEditor}
          />
        </Box>
      </Box>
    )
  }

  if (editingWorkflowId && openError === null) {
    return (
      <Box data-testid="workflow-opening" sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', gap: 1.5, p: 6 }}>
        <CircularProgress size={20} />
        <Typography variant="body2" color="textSecondary">Opening the workflow…</Typography>
      </Box>
    )
  }

  if (viewMode.kind === 'history') {
    return renderWorkflowHistory(viewMode.workflow, selectedExecutionId, setSelectedExecutionId, () => setViewMode({ kind: 'list' }))
  }

  const workflows = workflowsQuery.data ?? []
  const folders = foldersQuery.data ?? []

  const groupedWorkflows = groupedWorkflowsOf(workflows, folders, filterFolderId)
  const ungroupedWorkflows = ungroupedWorkflowsOf(workflows, folders, filterFolderId, () => foldersQuery.isSuccess)

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <PageTabs tabs={WORKFLOW_TABS} ariaLabel="Workflows sections" />
      {openError && (
        <Alert severity="error" onClose={leaveEditor} data-testid="workflow-open-error">
          {openError instanceof ApiError && openError.status === 404
            ? 'This workflow does not exist. It may have been deleted. Pick another one below.'
            : `The workflow could not be opened: ${openError.message}`}
          {openError instanceof ApiError && openError.status === 404 ? null : (
            <RetryButton onRetry={() => Promise.all([workflowQuery.refetch(), blockTypesQuery.refetch()])} />
          )}
        </Alert>
      )}
      {enabledMutation.error && (
        <Alert severity="error" onClose={() => enabledMutation.reset()} data-testid="workflow-enabled-error">
          The workflow could not be switched: {enabledMutation.error.message}
        </Alert>
      )}
      {deleteMutation.error && (
        <Alert severity="error" onClose={() => deleteMutation.reset()} data-testid="workflow-delete-error">
          The workflow could not be deleted: {deleteMutation.error.message}
        </Alert>
      )}
      {exportMutation.error && (
        <Alert severity="error" onClose={() => exportMutation.reset()} data-testid="workflow-export-error">
          The export failed: {exportMutation.error.message}
        </Alert>
      )}
      {bulkExportMutation.error && (
        <Alert severity="error" onClose={() => bulkExportMutation.reset()} data-testid="workflow-bundle-export-error">
          The bundle export failed: {bulkExportMutation.error.message}
        </Alert>
      )}
      {!scriptingSwitchedOn && scriptHoldersQuery.isError && (
        <Alert severity="warning" data-testid="workflow-script-holders-error">
          The deployment turned C# scripting off, and the check for workflows that hold a C# script block failed, so
          no workflow below is marked. Reload the page to check again.
        </Alert>
      )}
      <PageHeader
        title="Workflows"
        subtitle={
          selectedWorkflowIds.size > 0
            ? `${selectedWorkflowIds.size} selected`
            : 'Node-graph automations that run on triggers.'
        }
        primaryAction={
          <Box sx={{ display: 'flex', gap: 1, flexWrap: 'wrap', justifyContent: 'flex-end' }}>
            {selectedWorkflowIds.size > 0 && (
              <Button
                variant="outlined"
                startIcon={<FileDownloadIcon />}
                onClick={handleBulkExport}
                disabled={bulkExportMutation.isPending}
              >
                {bulkExportMutation.isPending ? 'Exporting...' : 'Export as bundle'}
              </Button>
            )}
            <Button
              variant="outlined"
              startIcon={<FileUploadIcon />}
              onClick={() => setIsImportDialogOpen(true)}
            >
              Import
            </Button>
            <Button
              variant="contained"
              startIcon={<AddIcon />}
              aria-label="Create workflow"
              data-testid="create-workflow-button"
              onClick={() => setIsCreateDialogOpen(true)}
            >
              New workflow
            </Button>
          </Box>
        }
      />

      <FolderList
        selectedFolderId={filterFolderId}
        onFilterChange={setFilterFolderId}
      />

      {workflowsQuery.isLoading ? (
        <Stack spacing={1}>
          {[1, 2, 3].map(i => (
            <Skeleton key={i} variant="rectangular" height={72} sx={{ borderRadius: 2, mb: 1 }} />
          ))}
        </Stack>
      ) : (
        <Stack spacing={4}>
          {groupedWorkflows.map(({ folder, workflows }) => (
            <Box key={folder.id}>
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 2 }}>
                <FolderIcon style={{ color: folder.color || undefined }} />
                <Typography variant="h6" sx={{ fontWeight: 600 }}>{folder.name}</Typography>
                <Typography variant="caption" color="textSecondary">({workflows.length})</Typography>
              </Box>
              <Stack spacing={2}>
                {workflows.map((workflow) => (
                  <WorkflowCard
                    key={workflow.id}
                    workflow={workflow}
                    isSelected={selectedWorkflowIds.has(workflow.id)}
                    onSelect={() => toggleWorkflowSelection(workflow.id)}
                    onEdit={() => openEditor(workflow.id)}
                    onHistory={() => setViewMode({ kind: 'history', workflow })}
                    onDelete={() => setDeleteConfirmWorkflow(workflow)}
                    onExport={() => exportMutation.mutate({ workflowId: workflow.id, workflowName: workflow.name })}
                    onEnabledChange={(isEnabled) => enabledMutation.mutate({ id: workflow.id, isEnabled })}
                    scriptingNotice={scriptHolderNoticeOf(workflow)}
                  />
                ))}
              </Stack>
            </Box>
          ))}

          {ungroupedWorkflows.length > 0 && (
            <Box>
              {groupedWorkflows.length > 0 && (
                <Typography variant="h6" sx={{ fontWeight: 600, mb: 2 }}>Ungrouped</Typography>
              )}
              <Stack spacing={2}>
                {ungroupedWorkflows.map((workflow) => (
                  <WorkflowCard
                    key={workflow.id}
                    workflow={workflow}
                    isSelected={selectedWorkflowIds.has(workflow.id)}
                    onSelect={() => toggleWorkflowSelection(workflow.id)}
                    onEdit={() => openEditor(workflow.id)}
                    onHistory={() => setViewMode({ kind: 'history', workflow })}
                    onDelete={() => setDeleteConfirmWorkflow(workflow)}
                    onExport={() => exportMutation.mutate({ workflowId: workflow.id, workflowName: workflow.name })}
                    onEnabledChange={(isEnabled) => enabledMutation.mutate({ id: workflow.id, isEnabled })}
                    scriptingNotice={scriptHolderNoticeOf(workflow)}
                  />
                ))}
              </Stack>
            </Box>
          )}

          {workflows.length === 0 && (
            <Typography variant="body2" color="textSecondary" sx={{ textAlign: 'center', py: 4 }}>
              No workflows found.
            </Typography>
          )}
        </Stack>
      )}

      <ImportWorkflowDialog
        open={isImportDialogOpen}
        onClose={() => setIsImportDialogOpen(false)}
        onImported={(id) => {
          setIsImportDialogOpen(false)
          openEditor(id)
        }}
        folders={folders}
      />

      <Dialog open={isCreateDialogOpen} onClose={() => { setIsCreateDialogOpen(false); createMutation.reset() }}>
        <DialogTitle>Create new workflow</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            {createMutation.error && (
              <Alert severity="error" data-testid="create-workflow-error">
                {createMutation.error.message}
              </Alert>
            )}
            <TextField
              autoFocus
              label="Workflow name"
              fullWidth
              value={newWorkflowName}
              onChange={(e) => setNewWorkflowName(e.target.value)}
            />
            <FormControl fullWidth>
              <InputLabel>Folder</InputLabel>
              <Select
                value={selectedFolderId}
                label="Folder"
                onChange={(e) => setSelectedFolderId(e.target.value)}
              >
                <MenuItem value="">
                  <em>None</em>
                </MenuItem>
                {folders.map((f) => (
                  <MenuItem key={f.id} value={f.id}>
                    {f.name}
                  </MenuItem>
                ))}
              </Select>
            </FormControl>
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => { setIsCreateDialogOpen(false); createMutation.reset() }}>Cancel</Button>
          <Button
            onClick={() => createMutation.mutate({ name: newWorkflowName, folderId: selectedFolderId || null })}
            disabled={!newWorkflowName || createMutation.isPending}
            variant="contained"
            aria-label="Create workflow"
          >
            Create
          </Button>
        </DialogActions>
      </Dialog>

      <ConfirmDialog
        open={!!deleteConfirmWorkflow}
        title="Delete workflow"
        message={`Are you sure you want to delete "${deleteConfirmWorkflow?.name ?? ''}"? This cannot be undone.`}
        confirmLabel="Delete"
        onConfirm={() => {
          if (deleteConfirmWorkflow) {
            deleteMutation.mutate(deleteConfirmWorkflow.id)
          }
          setDeleteConfirmWorkflow(null)
        }}
        onCancel={() => setDeleteConfirmWorkflow(null)}
      >
        {deleteConfirmWorkflow ? <Dependents object="workflow" id={deleteConfirmWorkflow.id} /> : null}
      </ConfirmDialog>
    </Stack>
  )
}

interface WorkflowCardProps {
  workflow: WorkflowSummaryResponse
  isSelected?: boolean
  onSelect?: () => void
  onEdit: () => void
  onHistory: () => void
  onDelete: () => void
  onExport: () => void
  onEnabledChange: (isEnabled: boolean) => void
  scriptingNotice: string | null
}

function parseImportWarnings(json: string | null | undefined): { unmappedDeviceIds: string[]; unmappedRoomIds: string[] } | null {
  if (!json) return null
  try {
    return JSON.parse(json)
  } catch {
    return null
  }
}

function WorkflowCard({ workflow, isSelected, onSelect, onEdit, onHistory, onDelete, onExport, onEnabledChange, scriptingNotice }: WorkflowCardProps) {
  const importWarnings = workflow.hasImportWarnings ? parseImportWarnings(workflow.importWarningsJson) : null

  const importWarningTooltip = importWarnings ? (
    <Box>
      <Typography variant="caption" sx={{ fontWeight: 700, display: 'block', mb: 0.5 }}>
        Cannot execute — unmapped references:
      </Typography>
      {importWarnings.unmappedDeviceIds.length > 0 && (
        <>
          <Typography variant="caption" sx={{ display: 'block' }}>Devices:</Typography>
          {importWarnings.unmappedDeviceIds.map((id) => (
            <Typography key={id} variant="caption" sx={{ display: 'block', pl: 1 }}>
              • {id.slice(0, 8)}…
            </Typography>
          ))}
        </>
      )}
      {importWarnings.unmappedRoomIds.length > 0 && (
        <>
          <Typography variant="caption" sx={{ display: 'block' }}>Rooms:</Typography>
          {importWarnings.unmappedRoomIds.map((id) => (
            <Typography key={id} variant="caption" sx={{ display: 'block', pl: 1 }}>
              • {id.slice(0, 8)}…
            </Typography>
          ))}
        </>
      )}
    </Box>
  ) : 'This workflow has unmapped import references and cannot be executed until fixed.'

  return (
    <Card variant="outlined" sx={{ borderRadius: 2, backgroundColor: isSelected ? 'action.selected' : undefined }}>
      <CardContent sx={{ py: '12px !important' }}>
        <Box sx={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', gap: 2 }}>
          {onSelect && (
            <Checkbox
              checked={isSelected ?? false}
              onChange={onSelect}
              sx={{ mt: 0.5 }}
            />
          )}
          <Box sx={{ flex: 1 }}>
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
              <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>{workflow.name}</Typography>
              {workflow.hasImportWarnings && (
                <Tooltip title={importWarningTooltip} arrow>
                  <WarningAmberIcon fontSize="small" color="warning" />
                </Tooltip>
              )}
              {scriptingNotice && (
                <Tooltip title={scriptingNotice} arrow>
                  <Chip size="small" color="warning" variant="outlined" label={SCRIPTING_OFF_BADGE} sx={{ height: 20, fontSize: '0.65rem' }} />
                </Tooltip>
              )}
              <Switch
                size="small"
                checked={workflow.isEnabled}
                onChange={(event) => onEnabledChange(event.target.checked)}
                slotProps={{ input: { 'aria-label': `Enable ${workflow.name}` } }}
              />
            </Box>
            <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
              {workflow.description || 'No description'}
            </Typography>

            <Box
              role="button"
              tabIndex={0}
              aria-label={`History ${workflow.name}`}
              sx={{
                display: 'flex',
                alignItems: 'center',
                gap: 2,
                mt: 1,
                cursor: 'pointer',
                '&:hover': { opacity: 0.8 }
              }}
              onClick={onHistory}
              onKeyDown={(e) => {
                if (e.key === 'Enter' || e.key === ' ') {
                  e.preventDefault()
                  onHistory()
                }
              }}
            >
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                {workflow.lastExecutedAtUtc ? (
                  <>
                    <Typography variant="caption" color="textSecondary">
                      Last run: <Timestamp value={workflow.lastExecutedAtUtc} fallback="never" />
                    </Typography>
                    <Chip
                      size="small"
                      label={workflow.lastExecutionStatus}
                      color={workflow.lastExecutionStatus === 'Succeeded' ? 'success' : workflow.lastExecutionStatus === 'Failed' ? 'error' : 'default'}
                      sx={{ height: 20, fontSize: '0.65rem' }}
                    />
                  </>
                ) : (
                  <Typography variant="caption" color="textSecondary">Never executed</Typography>
                )}
              </Box>
              {workflow.executionCount > 0 && (
                <Typography variant="caption" color="textSecondary">
                  {workflow.executionCount} {workflow.executionCount === 1 ? 'run' : 'runs'}
                </Typography>
              )}
            </Box>
          </Box>
          <Box sx={{ display: 'flex', gap: 0.5 }}>
            <Tooltip title="Export">
              <IconButton onClick={onExport} size="small">
                <FileDownloadIcon fontSize="small" />
              </IconButton>
            </Tooltip>
            <IconButton onClick={onEdit} size="small" aria-label={`Edit ${workflow.name}`}>
              <EditIcon fontSize="small" />
            </IconButton>
            <IconButton color="error" onClick={onDelete} size="small" aria-label={`Delete ${workflow.name}`}>
              <DeleteIcon fontSize="small" />
            </IconButton>
          </Box>
        </Box>
      </CardContent>
    </Card>
  )
}
