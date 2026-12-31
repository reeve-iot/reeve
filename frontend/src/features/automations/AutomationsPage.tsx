import { useState, useId } from 'react'
import { useNavigate, useParams, useSearchParams } from 'react-router-dom'
import { useMutation, useQuery } from '@tanstack/react-query'
import type { UseMutationResult, UseQueryResult } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import Skeleton from '@mui/material/Skeleton'
import IconButton from '@mui/material/IconButton'
import ListItemText from '@mui/material/ListItemText'
import Menu from '@mui/material/Menu'
import MenuItem from '@mui/material/MenuItem'
import Snackbar from '@mui/material/Snackbar'
import DeleteIcon from '@mui/icons-material/Delete'
import EditIcon from '@mui/icons-material/Edit'
import PlayArrowIcon from '@mui/icons-material/PlayArrow'
import HistoryIcon from '@mui/icons-material/History'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import FolderIcon from '@mui/icons-material/Folder'
import BugReportIcon from '@mui/icons-material/BugReport'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { usePermissions } from '../auth/authStore'
import { StatusPill } from '../ui/StatusPill'
import { AutomationHoldList } from './AutomationHoldList'
import { useRefreshAutomationsOnAlerts } from './useRefreshAutomationsOnAlerts'
import { OPEN_EDITOR_PARAM } from '../alerts/findingLinks'
import { ModelFindingBadge } from '../alerts/ModelFindingBadge'
import { useInvalidateOnModelFindings } from '../alerts/useInvalidateOnModelFindings'
import { AutomationForm } from './AutomationForm'
import { FolderList } from './FolderList'
import { ExecutionHistoryTable } from './executions/ExecutionHistoryTable'
import { ExecutionDetails } from './executions/ExecutionDetails'
import { SimpleAutomationWizard } from './SimpleAutomationWizard'
import type { AutomationResponse, AutomationSummaryResponse } from '../../contracts/automationContracts'
import type { AutomationFolderResponse, CreateAutomationRequest, UpdateAutomationRequest } from '../../contracts/generated/automations'
import { contentWidthSx } from '../../components/contentWidth'
import { PageHeader } from '../../components/PageHeader'
import { PageTabs } from '../layout/PageTabs'
import { AUTOMATION_TABS } from '../layout/pageTabsConfig'
import { Timestamp } from '../../lib/Timestamp'
import { pluralize } from '../../lib/plural'

type FormMode =
  | { kind: 'create' }
  | { kind: 'create-wizard' }
  | { kind: 'edit'; automation: AutomationSummaryResponse }
  | { kind: 'history'; automation: AutomationSummaryResponse }
  | null

export function AutomationsPage() {
  const permissions = usePermissions()
  const canManage = permissions.includes('automations.manage')

  const automationsQuery = useQuery({
    queryKey: queryKeys.automations,
    queryFn: ({ signal }) => apiClient.automations.list(signal),
  })

  const foldersQuery = useQuery({
    queryKey: queryKeys.automationFolders,
    queryFn: ({ signal }) => apiClient.automationFolders.list(signal),
  })

  const routeId = useParams().id
  const [searchParams, setSearchParams] = useSearchParams()
  const navigate = useNavigate()
  const requestedId = routeId ?? searchParams.get(OPEN_EDITOR_PARAM)
  const requested = requestedId ? automationsQuery.data?.find((automation) => automation.id === requestedId) : undefined
  const [chosenMode, setChosenMode] = useState<FormMode>(null)
  const formMode: FormMode = chosenMode ?? (requested ? { kind: 'edit', automation: requested } : null)
  const setFormMode = (mode: FormMode) => {
    setChosenMode(mode)
    if (mode === null && requestedId) {
      if (routeId) void navigate('/app/automations', { replace: true })
      else setSearchParams({}, { replace: true })
    }
  }
  const [selectedExecutionId, setSelectedExecutionId] = useState<string | null>(null)
  const [deleteConfirm, setDeleteConfirm] = useState<string | null>(null)
  const [filterFolderId, setFilterFolderId] = useState<string | null>(null)
  const [menuAnchor, setMenuAnchor] = useState<null | HTMLElement>(null)
  const [savedNotice, setSavedNotice] = useState<string | null>(null)

  const createMutation = useMutation({
    mutationFn: apiClient.automations.create,
    onSuccess: (created) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.automations })
      setFormMode(null)
      setSavedNotice(`Automation "${created.name}" created.`)
    },
  })

  const updateMutation = useMutation({
    mutationFn: ({ id, payload }: { id: string; payload: UpdateAutomationRequest }) =>
      apiClient.automations.update(id, payload),
    onSuccess: (updated) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.automations })
      setFormMode(null)
      setSavedNotice(`Automation "${updated.name}" saved.`)
    },
  })

  const toggleEnabledMutation = useMutation({
    mutationFn: ({ id, isEnabled }: { id: string; isEnabled: boolean }) =>
      apiClient.automations.setEnabled(id, { isEnabled }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.automations })
    },
  })

  const toggleDebugMutation = useMutation({
    mutationFn: ({ id, isDebugMode }: { id: string; isDebugMode: boolean }) =>
      apiClient.automations.setDebugMode(id, { isDebugMode }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.automations })
    },
  })

  const deleteMutation = useMutation({
    mutationFn: apiClient.automations.delete,
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.automations })
      setDeleteConfirm(null)
    },
  })

  const editQuery = useQuery({
    queryKey: queryKeys.automation(formMode?.kind === 'edit' ? formMode.automation.id : ''),
    queryFn: () => apiClient.automations.get(formMode?.kind === 'edit' ? formMode.automation.id : ''),
    enabled: formMode?.kind === 'edit',
  })

  useRefreshAutomationsOnAlerts()

  useInvalidateOnModelFindings(
    [queryKeys.automations, queryKeys.automation(formMode?.kind === 'edit' ? formMode.automation.id : '')],
    ['automation', 'workflow'],
    { enabled: canManage },
  )

  if (!canManage) {
    return (
      <Box sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })}>
        <PageTabs tabs={AUTOMATION_TABS} ariaLabel="Automations sections" />
        <Alert severity="warning">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Automation management is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not include automations.manage permission.
          </Typography>
        </Alert>
      </Box>
    )
  }

  const automations = automationsQuery.data ?? []
  const folders = foldersQuery.data ?? []

  const filteredFolders = filterFolderId
    ? folders.filter(f => f.id === filterFolderId)
    : folders

  const groupedAutomations = filteredFolders.map(folder => ({
    folder,
    automations: automations.filter(a => a.folderId === folder.id)
  })).filter(g => g.automations.length > 0)

  const ungroupedAutomations = filterFolderId ? [] : automations.filter(a => !a.folderId)

  return (
    <Stack spacing={3} sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })}>
      <PageTabs tabs={AUTOMATION_TABS} ariaLabel="Automations sections" />
      <PageHeader
        title="Automations"
        subtitle="Respond to device changes and schedules by running workflows."
        primaryAction={formMode ? undefined : (
          <>
            <Button
              variant="contained"
              startIcon={<PlayArrowIcon />}
              onClick={(e) => setMenuAnchor(e.currentTarget)}
              endIcon={<ExpandMoreIcon />}
              data-testid="new-automation-button"
            >
              New automation
            </Button>
            <Menu
              anchorEl={menuAnchor}
              open={Boolean(menuAnchor)}
              onClose={() => setMenuAnchor(null)}
            >
              <MenuItem onClick={() => { setMenuAnchor(null); setFormMode({ kind: 'create-wizard' }) }}>
                <ListItemText
                  primary="Simple (wizard)"
                  secondary="One trigger and one device action, step by step."
                />
              </MenuItem>
              <MenuItem onClick={() => { setMenuAnchor(null); setFormMode({ kind: 'create' }) }}>
                <ListItemText
                  primary="Advanced (form)"
                  secondary="Any number of triggers that run a workflow. Workflows are built on the canvas under Workflows."
                />
              </MenuItem>
            </Menu>
          </>
        )}
      />

      <FolderList
        selectedFolderId={filterFolderId}
        onFilterChange={setFilterFolderId}
      />

      {formMode ? (
        <Paper variant="outlined" sx={{ p: 3, borderRadius: 2 }}>
          {renderFormPanel(formMode, {
            selectedExecutionId,
            setSelectedExecutionId,
            setFormMode,
            setSavedNotice,
            editQuery,
            createMutation,
            updateMutation,
            toggleEnabledMutation,
            toggleDebugMutation,
          })}
        </Paper>
      ) : (
        renderAutomationList({
          automationsQuery,
          automations,
          groupedAutomations,
          ungroupedAutomations,
          toggleEnabledMutation,
          setFormMode,
          setSelectedExecutionId,
          setDeleteConfirm,
          deleteConfirm,
          deleteMutation,
        })
      )}

      <Snackbar
        open={savedNotice !== null}
        autoHideDuration={4000}
        onClose={() => setSavedNotice(null)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert onClose={() => setSavedNotice(null)} severity="success" variant="filled">
          {savedNotice}
        </Alert>
      </Snackbar>
    </Stack>
  )
}

interface FormPanelContext {
  selectedExecutionId: string | null
  setSelectedExecutionId: (id: string | null) => void
  setFormMode: (mode: FormMode) => void
  setSavedNotice: (notice: string | null) => void
  editQuery: UseQueryResult<AutomationResponse, Error>
  createMutation: UseMutationResult<AutomationResponse, Error, CreateAutomationRequest>
  updateMutation: UseMutationResult<AutomationResponse, Error, { id: string; payload: UpdateAutomationRequest }>
  toggleEnabledMutation: UseMutationResult<AutomationResponse, Error, { id: string; isEnabled: boolean }>
  toggleDebugMutation: UseMutationResult<AutomationResponse, Error, { id: string; isDebugMode: boolean }>
}

function renderFormPanel(formMode: NonNullable<FormMode>, context: FormPanelContext) {
  const {
    selectedExecutionId,
    setSelectedExecutionId,
    setFormMode,
    setSavedNotice,
    editQuery,
    createMutation,
    updateMutation,
    toggleEnabledMutation,
    toggleDebugMutation,
  } = context
  if (formMode.kind === 'create-wizard') {
    return (
      <SimpleAutomationWizard
        onCancel={() => setFormMode(null)}
        onSuccess={(created) => {
          setFormMode(null)
          void queryClient.invalidateQueries({ queryKey: queryKeys.automations })
          setSavedNotice(`Automation "${created.name}" created.`)
        }}
      />
    )
  }
  if (formMode.kind === 'history') {
    return (
      <Box>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 2, mb: 3 }}>
          <IconButton
            onClick={() => selectedExecutionId ? setSelectedExecutionId(null) : setFormMode(null)}
            size="small"
          >
            <ArrowBackIcon />
          </IconButton>
          <Box>
            <Typography variant="h6" sx={{ fontWeight: 700 }}>
              {selectedExecutionId ? 'Execution details' : `History: ${formMode.automation.name}`}
            </Typography>
            {!selectedExecutionId && (
              <Typography variant="caption" color="textSecondary">
                Showing recent executions for this automation.
              </Typography>
            )}
          </Box>
        </Box>

        {selectedExecutionId ? (
          <ExecutionDetails
            automationId={formMode.automation.id}
            executionId={selectedExecutionId}
          />
        ) : (
          <ExecutionHistoryTable
            automationId={formMode.automation.id}
            onSelectExecution={setSelectedExecutionId}
          />
        )}
      </Box>
    )
  }
  return (
  <>
    <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', mb: 2 }}>
      <Typography variant="h6" sx={{ fontWeight: 700 }}>
        {formMode.kind === 'create' ? 'New automation' : `Edit ${formMode.automation.name}`}
      </Typography>
    </Box>
    <AutomationForm
      key={editQuery.data?.id ?? 'new'}
      existingAutomation={editQuery.data}
      isPending={createMutation.isPending || updateMutation.isPending || editQuery.isLoading}
      onCancel={() => setFormMode(null)}
      onEnabledToggle={(isEnabled) => toggleEnabledMutation.mutate({ id: editQuery.data!.id, isEnabled })}
      isEnabledPending={toggleEnabledMutation.isPending}
      onDebugToggle={(isDebugMode) => toggleDebugMutation.mutate({ id: editQuery.data!.id, isDebugMode })}
      isDebugPending={toggleDebugMutation.isPending}
      onSubmit={({ triggers, ...automation }) => {
        if (formMode.kind === 'create') {
          createMutation.mutate({
            ...automation,
            triggers: triggers.map(({ triggerTypeId, configurationJson }) => ({ triggerTypeId, configurationJson })),
          })
        } else {
          updateMutation.mutate({ id: formMode.automation.id, payload: { ...automation, triggers } })
        }
      }}
    />
    {(createMutation.error || updateMutation.error || editQuery.error) && (
      <Alert severity="error" sx={{ mt: 2 }}>
        {createMutation.error?.message || updateMutation.error?.message || editQuery.error?.message}
      </Alert>
    )}
  </>
  )
}

interface AutomationListContext {
  automationsQuery: UseQueryResult<AutomationSummaryResponse[], Error>
  automations: AutomationSummaryResponse[]
  groupedAutomations: Array<{ folder: AutomationFolderResponse; automations: AutomationSummaryResponse[] }>
  ungroupedAutomations: AutomationSummaryResponse[]
  toggleEnabledMutation: UseMutationResult<AutomationResponse, Error, { id: string; isEnabled: boolean }>
  setFormMode: (mode: FormMode) => void
  setSelectedExecutionId: (id: string | null) => void
  setDeleteConfirm: (id: string | null) => void
  deleteConfirm: string | null
  deleteMutation: UseMutationResult<void, Error, string>
}

function renderAutomationList(context: AutomationListContext) {
  const {
    automationsQuery,
    automations,
    groupedAutomations,
    ungroupedAutomations,
    toggleEnabledMutation,
    setFormMode,
    setSelectedExecutionId,
    setDeleteConfirm,
    deleteConfirm,
    deleteMutation,
  } = context
  return (
    <>
    {automationsQuery.error ? (
      <Alert severity="error">{automationsQuery.error.message}</Alert>
    ) : null}

    {automationsQuery.isLoading ? (
      <Stack spacing={1}>
        {[1, 2].map(i => (
          <Skeleton key={i} variant="rectangular" height={120} sx={{ borderRadius: 2, mb: 1 }} />
        ))}
      </Stack>
    ) : automations.length === 0 && !automationsQuery.error ? (
      <Paper variant="outlined" sx={{ py: 6, textAlign: 'center', borderRadius: 2 }}>
        <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }}>
          No automations found
        </Typography>
        <Typography variant="body2" color="textSecondary">
          Click "New automation" to create your first one.
        </Typography>
      </Paper>
    ) : (
      <Stack spacing={4}>
        {groupedAutomations.map(({ folder, automations }) => (
          <Box key={folder.id}>
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 2 }}>
              <FolderIcon style={{ color: folder.color || undefined }} />
              <Typography variant="h6" sx={{ fontWeight: 600 }}>{folder.name}</Typography>
              <Typography variant="caption" color="textSecondary">({automations.length})</Typography>
            </Box>
            <Stack spacing={2}>
              {automations.map((automation) => (
                <AutomationCard
                  key={automation.id}
                  automation={automation}
                  toggleEnabledMutation={toggleEnabledMutation}
                  setFormMode={setFormMode}
                  setSelectedExecutionId={setSelectedExecutionId}
                  setDeleteConfirm={setDeleteConfirm}
                  deleteConfirm={deleteConfirm}
                  deleteMutation={deleteMutation}
                />
              ))}
            </Stack>
          </Box>
        ))}

        {ungroupedAutomations.length > 0 && (
          <Box>
            {groupedAutomations.length > 0 && (
              <Typography variant="h6" sx={{ fontWeight: 600, mb: 2 }}>Ungrouped</Typography>
            )}
            <Stack spacing={2}>
              {ungroupedAutomations.map((automation) => (
                <AutomationCard
                  key={automation.id}
                  automation={automation}
                  toggleEnabledMutation={toggleEnabledMutation}
                  setFormMode={setFormMode}
                  setSelectedExecutionId={setSelectedExecutionId}
                  setDeleteConfirm={setDeleteConfirm}
                  deleteConfirm={deleteConfirm}
                  deleteMutation={deleteMutation}
                />
              ))}
            </Stack>
          </Box>
        )}
      </Stack>
    )}
    </>
  )
}

function describeRunFailurePlaces(inputs: number, blocks: number): string | null {
  const places = [inputs > 0 ? pluralize(inputs, 'input') : null, blocks > 0 ? pluralize(blocks, 'workflow block') : null]
    .filter((place): place is string => place !== null)
  if (places.length === 0) return null
  const single = inputs + blocks === 1
  return `${places.join(' and ')} ${single ? 'names' : 'name'} something that was removed; runs that need ${single ? 'it' : 'them'} fail`
}

const SWITCH_STATE_PILLS = {
  off: { tone: 'neutral', label: 'Disabled' },
  held: { tone: 'warning', label: 'On hold' },
  running: { tone: 'success', label: 'Enabled' },
} as const

function switchState({ isSwitchedOn, holds }: AutomationSummaryResponse): keyof typeof SWITCH_STATE_PILLS {
  if (!isSwitchedOn) return 'off'
  return holds.length > 0 ? 'held' : 'running'
}

function AutomationCard({
  automation,
  toggleEnabledMutation,
  setFormMode,
  setSelectedExecutionId,
  setDeleteConfirm,
  deleteConfirm,
  deleteMutation
}: {
  automation: AutomationSummaryResponse,
  toggleEnabledMutation: UseMutationResult<AutomationResponse, Error, { id: string; isEnabled: boolean }>,
  setFormMode: (mode: FormMode) => void,
  setSelectedExecutionId: (id: string | null) => void,
  setDeleteConfirm: (id: string | null) => void,
  deleteConfirm: string | null,
  deleteMutation: UseMutationResult<void, Error, string>
}) {
  const holdsId = useId()
  const state = switchState(automation)
  const missingCount = Math.max(automation.missingReferenceCount, automation.brokenTriggerCount)
  const runFailures = describeRunFailurePlaces(automation.missingInputCount, automation.missingBlockCount)
  return (
    <Card elevation={1} sx={{ borderRadius: 2 }} data-testid="automation-card">
      <CardContent sx={{ p: 2, '&:last-child': { pb: 2 } }}>
        <Box sx={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', flexWrap: 'wrap', gap: 2 }}>
          <Box sx={{ flex: '1 1 16rem' }}>
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 0.5 }}>
              <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>
                {automation.name}
              </Typography>
              <StatusPill tone={SWITCH_STATE_PILLS[state].tone}>{SWITCH_STATE_PILLS[state].label}</StatusPill>
              {automation.isDebugMode && (
                <BugReportIcon
                  fontSize="small"
                  color="warning"
                  titleAccess="Debug mode on"
                />
              )}
              {missingCount > 0 && <StatusPill tone="warning">Refers to something that was removed</StatusPill>}
              <ModelFindingBadge errors={automation.modelFindingCount} warnings={automation.modelWarningCount} />
            </Box>
            {automation.description && (
              <Typography variant="body2" color="textSecondary" gutterBottom>
                {automation.description}
              </Typography>
            )}
            {automation.holds.length > 0 && (
              <Box sx={{ mb: 1 }}>
                <AutomationHoldList id={holdsId} holds={automation.holds} />
              </Box>
            )}
            {missingCount > 0 && (
              <Alert severity="warning" sx={{ mb: 1 }} data-testid="automation-broken-trigger-warning">
                {automation.brokenTriggerCount > 0 && (automation.brokenTriggerCount === automation.triggerCount
                  ? `This automation cannot run: ${automation.triggerCount === 1 ? 'its trigger references' : 'its triggers reference'} something that was removed. `
                  : `${automation.brokenTriggerCount} of ${automation.triggerCount} triggers ${automation.brokenTriggerCount === 1 ? 'references' : 'reference'} something that was removed and will never fire. `)}
                {runFailures !== null && `${runFailures}. `}
                Edit the automation to see what is missing and point it at something that exists.
              </Alert>
            )}
            <Typography
              variant="caption"
              color="textSecondary"
              component="div"
              sx={{ mt: 1, display: 'flex', flexWrap: 'wrap', columnGap: 1, '& > span:not(:last-child)::after': { content: '"·"', ml: 1 } }}
            >
              {automation.workflowName !== automation.name && <span>Workflow {automation.workflowName}</span>}
              <span>
                {automation.triggerMatchMode === 'All' && automation.triggerCount > 1
                  ? `${automation.triggerCount} triggers — all must hold`
                  : `${automation.triggerCount} ${automation.triggerCount === 1 ? 'trigger' : 'triggers'}`}
              </span>
              <span>Updated <Timestamp value={automation.updatedAtUtc} fallback="never" /></span>
            </Typography>
          </Box>

          <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
            <Switch
              size="small"
              checked={automation.isSwitchedOn}
              onChange={(e) => toggleEnabledMutation.mutate({ id: automation.id, isEnabled: e.target.checked })}
              disabled={toggleEnabledMutation.isPending}
              data-testid="automation-enable-toggle"
              slotProps={{ input: {
                'aria-label': `Enabled: ${automation.name}`,
                'aria-describedby': automation.holds.length > 0 ? holdsId : undefined,
              } }}
            />
            <IconButton
              size="small"
              title="Execution history"
              data-testid="automation-history-button"
              onClick={() => {
                setFormMode({ kind: 'history', automation })
                setSelectedExecutionId(null)
              }}
            >
              <HistoryIcon fontSize="small" />
            </IconButton>
            <IconButton size="small" title="Edit automation" data-testid="automation-edit-button" onClick={() => setFormMode({ kind: 'edit', automation })}>
              <EditIcon fontSize="small" />
            </IconButton>
            <IconButton
              size="small"
              color="error"
              title="Delete automation"
              data-testid="automation-delete-button"
              onClick={() => setDeleteConfirm(automation.id)}
            >
              <DeleteIcon fontSize="small" />
            </IconButton>
          </Stack>
        </Box>

        {deleteConfirm === automation.id && (
          <Box sx={{ mt: 2, p: 2, bgcolor: 'error.50', borderRadius: 1, border: '1px solid', borderColor: 'error.main' }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }} gutterBottom>
              Permanently delete this automation?
            </Typography>
            <Typography variant="caption" sx={{ display: 'block', mb: 2 }}>
              Triggers and execution history for this automation will be removed.
            </Typography>
            <Stack direction="row" spacing={1}>
              <Button
                size="small"
                variant="contained"
                color="error"
                onClick={() => deleteMutation.mutate(automation.id)}
                disabled={deleteMutation.isPending}
              >
                Confirm delete
              </Button>
              <Button
                size="small"
                variant="outlined"
                onClick={() => setDeleteConfirm(null)}
                disabled={deleteMutation.isPending}
              >
                Cancel
              </Button>
            </Stack>
          </Box>
        )}
      </CardContent>
    </Card>
  )
}
