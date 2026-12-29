import { useEffect, useMemo, useRef, useState, type ComponentProps, type ReactNode } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { Link as RouterLink, useLocation, useNavigate, useSearchParams } from 'react-router-dom'
import { PageHeader } from '../../components/PageHeader'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Link from '@mui/material/Link'
import Paper from '@mui/material/Paper'
import Snackbar from '@mui/material/Snackbar'
import Stack from '@mui/material/Stack'
import MuiTab from '@mui/material/Tab'
import Tabs from '@mui/material/Tabs'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { useCanViewIntegrations, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { toneToChipColor } from '../ui/statusTone'
import type { ConfigFlowStep as ConfigFlowStepDtoForOptions } from '../../contracts/generated/configFlow'
import type { PluginInstanceResponse, PluginOperation, PluginTypeResponse } from '../../contracts/generated/plugins'
import { PluginInstanceCard } from './PluginInstanceCard'
import { PluginInstanceForm } from './PluginInstanceForm'
import { PluginOperationLine } from './PluginOperationLine'
import { PluginReloadModal } from './PluginReloadModal'
import { PluginVerifiedBadge } from './PluginVerifiedBadge'
import { PluginListFilter } from './PluginListFilter'
import { startingRefetchDelay } from './startingInstancePoll'
import { usePluginOperations } from './usePluginOperations'
import {
  PLUGIN_LIST_FILTER_DEFAULT,
  pluginPassesFilter,
  type PluginListFilterValue,
} from './pluginListFilterUtils'
import { ConfigFlowDialog } from './ConfigFlowDialog'
import { PageTabs } from '../layout/PageTabs'
import { PLUGIN_TABS } from '../layout/pageTabsConfig'
import { workloadQueryKeys } from '../workloads/queryKeys'
import { useWorkloadRealtimeSync } from '../workloads/useWorkloadRealtimeSync'
import { unsettledWorkloadOf } from './pluginWorkloadHealth'
import { formatTimestamp } from '../../lib/formatDate'

function parseFilterFromQuery(params: URLSearchParams): PluginListFilterValue {
  if (params.get('verified') === 'true') return 'verified'
  return PLUGIN_LIST_FILTER_DEFAULT
}

type PluginHandoff =
  | { configurePluginTypeId?: string; prefillConfig?: Record<string, string> | null }
  | null

function isActionableHandoff(
  handoff: PluginHandoff,
  typeCount: number,
  pluginInstallOn: boolean,
): handoff is { configurePluginTypeId: string; prefillConfig?: Record<string, string> | null } {
  return Boolean(handoff?.configurePluginTypeId) && typeCount > 0 && pluginInstallOn
}

type TabValue = 'types' | 'instances'

type FormMode =
  | { kind: 'create'; pluginType: PluginTypeResponse; initialConfigOverrides?: Record<string, string> }
  | { kind: 'edit'; pluginType: PluginTypeResponse; instance: PluginInstanceResponse }
  | null

const RETAINED_DATA_HREF = '/app/admin/integrations/workload-orchestrator'

function DeleteRetentionNotice({ instanceId }: { instanceId: string }) {
  const { data } = useQuery({
    queryKey: workloadQueryKeys.list(instanceId),
    queryFn: ({ signal }) => apiClient.workloads.list(instanceId, signal),
    throwOnError: false,
  })

  if (!data || data.instances.length === 0) return null

  return (
    <Typography variant="body2" sx={{ mt: 1 }} data-testid="delete-retention-notice">
      This plugin&apos;s workload data volumes are <strong>retained</strong> (not deleted) when you delete it,
      so nothing is lost. Find and manage the kept volumes under{' '}
      <Link href={RETAINED_DATA_HREF} data-testid="delete-retained-data-link">
        Integrations → Workloads → Retained data
      </Link>
      .
    </Typography>
  )
}

function DeleteReleaseNotice({ instanceId }: { instanceId: string }) {
  const { data } = useQuery({
    queryKey: queryKeys.pluginInstanceRemovalNotice(instanceId),
    queryFn: ({ signal }) => apiClient.plugins.removalNotice(instanceId, signal),
    staleTime: 0,
    retry: false,
    throwOnError: false,
  })

  const text = data?.pluginNotRunning
    ? 'If this plugin set up something outside Reeve, such as a pairing, it cannot undo it now.'
    : data?.notice
  if (!text) return null

  return (
    <Typography variant="body2" sx={{ mt: 1 }} data-testid="delete-release-notice">{text}</Typography>
  )
}

function renderPluginTypeCard(
  pluginType: PluginTypeResponse,
  operation: PluginOperation | undefined,
  pluginInstallOn: boolean,
  onAddInstance: ((pluginType: PluginTypeResponse) => void) | null,
) {
  return (
    <Paper
      key={pluginType.pluginTypeId}
      variant="outlined"
      role="group"
      aria-label={`Plugin type ${pluginType.displayName}`}
      sx={{ p: 2, borderRadius: 1.5 }}
    >
      <Stack spacing={1.5}>
        <Box sx={{ display: 'flex', flexDirection: { xs: 'column', sm: 'row' }, alignItems: 'flex-start', justifyContent: 'space-between', gap: 1 }}>
          <Box sx={{ minWidth: 0 }}>
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
              <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>{pluginType.displayName}</Typography>
              {pluginType.verified ? <PluginVerifiedBadge /> : null}
            </Box>
            <Typography variant="caption" color="textSecondary">{pluginType.description}</Typography>
          </Box>
          <Stack direction="row" spacing={0.5} useFlexGap sx={{ flexWrap: 'wrap', maxWidth: '100%' }}>
            <Chip
              label={pluginType.isLoaded ? 'Loaded' : 'Error'}
              color={toneToChipColor(pluginType.isLoaded ? 'success' : 'danger')}
              size="small"
            />
            <Chip label={pluginType.category} size="small" variant="outlined" />
            {pluginType.poolId ? (
              <Chip
                component={RouterLink}
                to="/app/admin/plugin-pools"
                clickable
                label={`Pool: ${pluginType.poolId}`}
                size="small"
                variant="outlined"
              />
            ) : pluginType.runsInPool ? (
              <Chip
                component={RouterLink}
                to="/app/admin/plugin-pools"
                clickable
                label="Not assigned to a pool"
                size="small"
                color="warning"
                variant="outlined"
              />
            ) : null}
          </Stack>
        </Box>
        <Stack direction="row" spacing={3}>
          <Box>
            <Typography variant="caption" color="textSecondary">Plugin type ID</Typography>
            <Typography variant="body2">{pluginType.pluginTypeId}</Typography>
          </Box>
          <Box>
            <Typography variant="caption" color="textSecondary">Instances</Typography>
            <Typography variant="body2">{pluginType.instanceCount}</Typography>
          </Box>
        </Stack>
        {pluginType.loadError ? (
          <Alert severity="error">{pluginType.loadError}</Alert>
        ) : null}
        <PluginOperationLine operation={operation} instanceId={null} />
        {onAddInstance ? (
          <Button
            variant="contained"
            size="small"
            disabled={!pluginType.isLoaded || !pluginInstallOn}
            title={pluginInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            onClick={() => onAddInstance(pluginType)}
            sx={{ alignSelf: 'flex-start' }}
          >
            Add instance
          </Button>
        ) : null}
      </Stack>
    </Paper>
  )
}

interface TypesTabProps {
  filter: PluginListFilterValue
  onFilterChange: (next: PluginListFilterValue) => void
  types: PluginTypeResponse[]
  filteredTypes: PluginTypeResponse[]
  operationOf: (pluginTypeId: string) => PluginOperation | undefined
  pluginInstallOn: boolean
  onAddInstance: ((pluginType: PluginTypeResponse) => void) | null
}

function renderTypesTab({ filter, onFilterChange, types, filteredTypes, operationOf, pluginInstallOn, onAddInstance }: TypesTabProps) {
  return (
    <CardContent sx={{ p: 3 }}>
      <Box sx={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', gap: 2, flexWrap: 'wrap', mb: 1 }}>
        <Box>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Available plugins
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            Plugin types installed on this hub.
          </Typography>
        </Box>
        <PluginListFilter value={filter} onChange={onFilterChange} />
      </Box>
      {types.length === 0 ? (
        <Box sx={{ py: 3, textAlign: 'center' }}>
          <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }}>No plugins installed</Typography>
          <Typography variant="body2" color="textSecondary">
            Install one from the marketplace.
          </Typography>
        </Box>
      ) : filteredTypes.length === 0 ? (
        <Box sx={{ py: 3, textAlign: 'center' }} data-testid="plugin-list-empty-filter">
          <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }}>No plugins match this filter</Typography>
          <Typography variant="body2" color="textSecondary">
            Clear the &quot;Verified only&quot; filter to see more results.
          </Typography>
        </Box>
      ) : (
        <Stack spacing={2}>
          {filteredTypes.map((pluginType) => renderPluginTypeCard(pluginType, operationOf(pluginType.pluginTypeId), pluginInstallOn, onAddInstance))}
        </Stack>
      )}
    </CardContent>
  )
}

type InstanceFormMode = NonNullable<FormMode>

interface InstanceFormPanelProps {
  isPending: boolean
  createError: Error | null
  updateError: Error | null
  onCancel: () => void
  onSubmit: ComponentProps<typeof PluginInstanceForm>['onSubmit']
}

function renderInstanceFormPanel(
  formMode: InstanceFormMode,
  { isPending, createError, updateError, onCancel, onSubmit }: InstanceFormPanelProps,
) {
  return (
        <Paper variant="outlined" sx={{ p: 2, borderRadius: 1.5, mb: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            {formMode.kind === 'create' ? 'New instance' : 'Edit instance'}
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            {formMode.kind === 'create'
              ? `Configure a new ${formMode.pluginType.displayName} instance.`
              : `Update ${formMode.instance.displayName}.`}
          </Typography>
          <PluginInstanceForm
            key={formMode.kind === 'create' ? `create:${formMode.pluginType.pluginTypeId}` : `edit:${formMode.instance.id}`}
            pluginType={formMode.pluginType}
            existingInstance={formMode.kind === 'edit' ? formMode.instance : undefined}
            initialConfigOverrides={formMode.kind === 'create' ? formMode.initialConfigOverrides : undefined}
            isPending={isPending}
            submitError={formMode.kind === 'create' ? createError : updateError}
            onCancel={onCancel}
            onSubmit={onSubmit}
          />
          {createError ? (
            <Alert severity="error" sx={{ mt: 2 }}>{createError.message}</Alert>
          ) : null}
          {updateError ? (
            <Alert severity="error" sx={{ mt: 2 }}>{updateError.message}</Alert>
          ) : null}
        </Paper>
  )
}

interface InstanceNoticesProps {
  feedback: string | undefined
  diagnosticsFeedback: { kind: 'error'; message: string } | null | undefined
  isDisabling: boolean
  isDeleting: boolean
  toggleEnabledMutation: {
    error: Error | null
    variables: { instanceId: string; isEnabled: boolean } | undefined
    isPending: boolean
  }
  deleteMutation: { error: Error | null; isPending: boolean }
  onConfirmDisable: () => void
  onCancelDisable: () => void
  onConfirmDelete: () => void
  onCancelDelete: () => void
}

function renderInstanceNotices(instance: PluginInstanceResponse, props: InstanceNoticesProps) {
  const {
    feedback,
    diagnosticsFeedback,
    isDisabling,
    isDeleting,
    toggleEnabledMutation,
    deleteMutation,
    onConfirmDisable,
    onCancelDisable,
    onConfirmDelete,
    onCancelDelete,
  } = props
  return (
    <>
                {feedback ? <Alert severity="info">{feedback}</Alert> : null}
                {diagnosticsFeedback?.kind === 'error' ? (
                  <Alert severity="error">{diagnosticsFeedback.message}</Alert>
                ) : null}
                {isDisabling ? (
                  <Alert severity="warning" data-testid="plugin-disable-confirm">
                    <Typography variant="body2" sx={{ fontWeight: 600 }}>Disable {instance.displayName}?</Typography>
                    <Typography variant="body2">The plugin and its workloads stop until you enable it again. Devices that come only from this plugin stop updating and cannot be controlled, so scenes, automations and dashboards that use them stop working with them. Nothing is deleted: enabling the plugin again brings them back.</Typography>
                    {toggleEnabledMutation.error && toggleEnabledMutation.variables?.instanceId === instance.id ? (
                      <Typography variant="body2" sx={{ color: 'error.main', mt: 1 }}>{toggleEnabledMutation.error.message}</Typography>
                    ) : null}
                    <Stack direction="row" spacing={1} sx={{ mt: 1 }}>
                      <Button
                        variant="contained"
                        color="warning"
                        size="small"
                        onClick={onConfirmDisable}
                        disabled={toggleEnabledMutation.isPending}
                      >
                        {toggleEnabledMutation.isPending ? 'Disabling…' : 'Disable'}
                      </Button>
                      <Button
                        variant="outlined"
                        size="small"
                        onClick={onCancelDisable}
                        disabled={toggleEnabledMutation.isPending}
                      >
                        Cancel
                      </Button>
                    </Stack>
                  </Alert>
                ) : null}
                {deleteMutation.error && isDeleting ? (
                  <Alert severity="error">{deleteMutation.error.message}</Alert>
                ) : null}
                {isDeleting ? (
                  <Alert severity="error">
                    <Typography variant="body2" sx={{ fontWeight: 600 }}>Delete {instance.displayName}?</Typography>
                    <Typography variant="body2">Devices that come only from this plugin will be deleted; a device another plugin also feeds is kept. Scenes, automations and dashboards that use a deleted device are kept and show it as removed. A device that feeds a utility meter blocks the delete until the meter is pointed at another device or deleted. This action cannot be undone.</Typography>
                    <DeleteReleaseNotice instanceId={instance.id} />
                    <DeleteRetentionNotice instanceId={instance.id} />
                    <Stack direction="row" spacing={1} sx={{ mt: 1 }}>
                      <Button
                        variant="contained"
                        color="error"
                        size="small"
                        onClick={onConfirmDelete}
                        disabled={deleteMutation.isPending}
                      >
                        {deleteMutation.isPending ? 'Deleting…' : 'Confirm delete'}
                      </Button>
                      <Button
                        variant="outlined"
                        size="small"
                        onClick={onCancelDelete}
                        disabled={deleteMutation.isPending}
                      >
                        Cancel
                      </Button>
                    </Stack>
                  </Alert>
                ) : null}
    </>
  )
}

interface InstanceCardContext {
  operation: PluginOperation | undefined
  canManage: boolean
  pluginType: PluginTypeResponse | undefined
  workloads: Parameters<typeof unsettledWorkloadOf>[1]
  resyncFeedback: string | undefined
  diagnosticsFeedback: { kind: 'error'; message: string } | null | undefined
  isDeleting: boolean
  isDisabling: boolean
  toggleEnabledMutation: InstanceNoticesProps['toggleEnabledMutation']
  deleteMutation: InstanceNoticesProps['deleteMutation']
  onToggleEnabled: (isEnabled: boolean) => void
  onEdit: (pluginType: PluginTypeResponse) => void
  onEditConfiguration: () => void
  onResync: () => void
  onReload: () => void
  onDiagnostics: () => void
  onDownloadDiagnostics: () => void
  onDeployment: () => void
  onView: (viewId: string) => void
  onDelete: () => void
  onConfirmDisable: () => void
  onCancelDisable: () => void
  onConfirmDelete: () => void
  onCancelDelete: () => void
}

function renderInstanceCard(instance: PluginInstanceResponse, context: InstanceCardContext) {
  const { pluginType } = context
  return (
    <PluginInstanceCard
      key={instance.id}
      instance={instance}
      pluginType={pluginType}
      canManage={context.canManage}
      workloadHealth={unsettledWorkloadOf(instance.id, context.workloads)}
      onToggleEnabled={context.onToggleEnabled}
      onEdit={() => { if (pluginType) context.onEdit(pluginType) }}
      onEditConfiguration={context.onEditConfiguration}
      onResync={context.onResync}
      onReload={context.onReload}
      onDiagnostics={context.onDiagnostics}
      onDownloadDiagnostics={context.onDownloadDiagnostics}
      onDeployment={context.onDeployment}
      onView={context.onView}
      onDelete={context.onDelete}
    >
      <PluginOperationLine operation={context.operation} instanceId={instance.id} />
      {renderInstanceNotices(instance, {
        feedback: context.resyncFeedback,
        diagnosticsFeedback: context.diagnosticsFeedback,
        isDisabling: context.isDisabling,
        isDeleting: context.isDeleting,
        toggleEnabledMutation: context.toggleEnabledMutation,
        deleteMutation: context.deleteMutation,
        onConfirmDisable: context.onConfirmDisable,
        onCancelDisable: context.onCancelDisable,
        onConfirmDelete: context.onConfirmDelete,
        onCancelDelete: context.onCancelDelete,
      })}
    </PluginInstanceCard>
  )
}

interface InstancesTabProps {
  formPanel: ReactNode
  instances: PluginInstanceResponse[]
  loadError: Error | null
  addDisabled: boolean
  pluginInstallOn: boolean
  onAdd: (() => void) | null
  renderInstance: (instance: PluginInstanceResponse) => ReactNode
}

function renderInstancesTab(props: InstancesTabProps) {
  const { formPanel, instances, loadError, addDisabled, pluginInstallOn, onAdd, renderInstance } = props
  return (
    <CardContent sx={{ p: 3 }}>
      {formPanel}

      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', mb: 2 }}>
        <Box>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Plugin instances
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }}>
            Configured integrations and their current health.
          </Typography>
        </Box>
        {onAdd ? (
          <Button
            variant="contained"
            onClick={onAdd}
            disabled={addDisabled}
            title={pluginInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
          >
            Add instance
          </Button>
        ) : null}
      </Box>

      {loadError ? (
        <Alert severity="error" sx={{ mb: 2 }}>{loadError.message}</Alert>
      ) : null}

      {instances.length === 0 && !loadError ? (
        <Box sx={{ py: 3, textAlign: 'center' }}>
          <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }}>No plugin instances configured</Typography>
          <Typography variant="body2" color="textSecondary">
            Go to the Available plugins tab to add your first instance.
          </Typography>
        </Box>
      ) : (
        <Stack spacing={2}>
          {instances.map(renderInstance)}
        </Stack>
      )}
    </CardContent>
  )
}

export function PluginsPage() {
  const navigate = useNavigate()
  const permissions = usePermissions()
  const canManage = permissions.includes('integrations.manage')
  const canView = useCanViewIntegrations()
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')

  const typesQuery = useQuery({ queryKey: queryKeys.pluginTypes, queryFn: ({ signal }) => apiClient.plugins.getTypes(signal) })
  const startingSince = useRef(new Map<string, number>())
  const instancesQuery = useQuery({
    queryKey: queryKeys.pluginInstances,
    queryFn: ({ signal }) => apiClient.plugins.getInstances(signal),
    refetchInterval: (query) => startingRefetchDelay(query.state.data, startingSince.current, Date.now()),
  })

  const workloadsQuery = useQuery({
    queryKey: workloadQueryKeys.list(),
    queryFn: ({ signal }) => apiClient.workloads.list(undefined, signal),
    enabled: canView,
    throwOnError: false,
  })
  useWorkloadRealtimeSync()
  const operationOf = usePluginOperations(canView)

  const [activeTab, setActiveTab] = useState<TabValue>('instances')
  const [formMode, setFormMode] = useState<FormMode>(null)
  const [configFlowPlugin, setConfigFlowPlugin] = useState<PluginTypeResponse | null>(null)
  const [configFlowStartValues, setConfigFlowStartValues] = useState<Record<string, string> | null>(null)
  const [optionsFlowState, setOptionsFlowState] = useState<
    | { instance: PluginInstanceResponse; pluginType: PluginTypeResponse; flowId: string; step: ConfigFlowStepDtoForOptions }
    | null
  >(null)
  const [optionsFlowError, setOptionsFlowError] = useState<string | null>(null)
  const [deleteConfirm, setDeleteConfirm] = useState<string | null>(null)
  const [notReleased, setNotReleased] = useState<string | null>(null)
  const [disableConfirm, setDisableConfirm] = useState<string | null>(null)
  const [resyncFeedback, setResyncFeedback] = useState<Record<string, string>>({})
  const [diagnosticsFeedback, setDiagnosticsFeedback] = useState<Record<string, { kind: 'error'; message: string } | null>>({})
  const [reloadModalInstance, setReloadModalInstance] = useState<PluginInstanceResponse | null>(null)
  const [reloadSnackbar, setReloadSnackbar] = useState<{ open: boolean; severity: 'success' | 'error' | 'warning'; message: string }>({
    open: false, severity: 'success', message: '',
  })

  const createMutation = useMutation({
    mutationFn: apiClient.plugins.createInstance,
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginTypes })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginNavigation })
      setFormMode(null)
    },
  })

  const updateMutation = useMutation({
    mutationFn: ({ instanceId, payload }: { instanceId: string; payload: Parameters<typeof apiClient.plugins.updateInstance>[1] }) =>
      apiClient.plugins.updateInstance(instanceId, payload),
    onSuccess: () => {
      startingSince.current.clear()
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginNavigation })
      setFormMode(null)
    },
  })

  function handleAddInstance(pluginType: PluginTypeResponse) {
    if (pluginType.supportsConfigFlow) {
      setConfigFlowPlugin(pluginType)
    } else {
      openForm({ kind: 'create', pluginType })
      setActiveTab('instances')
    }
  }

  function openForm(next: FormMode) {
    createMutation.reset()
    updateMutation.reset()
    setFormMode(next)
  }

  function submitInstanceForm(mode: InstanceFormMode, data: Parameters<InstanceFormPanelProps['onSubmit']>[0]) {
    if (mode.kind === 'create') {
      createMutation.mutate({
        pluginTypeId: mode.pluginType.pluginTypeId,
        ...data,
      })
    } else {
      updateMutation.mutate({ instanceId: mode.instance.id, payload: data })
    }
  }

  const deleteMutation = useMutation({
    mutationFn: ({ id }: { id: string; displayName: string }) => apiClient.plugins.deleteInstance(id),
    onSuccess: (answer, { displayName }) => {
      setNotReleased(answer?.release === 'failed' || answer?.release === 'timed-out' ? displayName : null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginTypes })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginNavigation })
      setDeleteConfirm(null)
    },
  })

  const toggleEnabledMutation = useMutation({
    mutationFn: ({ instanceId, isEnabled }: { instanceId: string; isEnabled: boolean }) =>
      apiClient.plugins.setEnabled(instanceId, { isEnabled }),
    onSuccess: (updated) => {
      startingSince.current.clear()
      queryClient.setQueryData<PluginInstanceResponse[]>(queryKeys.pluginInstances, (current) =>
        current?.map((instance) => (instance.id === updated.id ? updated : instance)))
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginNavigation })
      setDisableConfirm((open) => (open === updated.id ? null : open))
    },
  })

  const startOptionsFlowMutation = useMutation({
    mutationFn: (instance: PluginInstanceResponse) =>
      apiClient.optionsFlow.start(instance.id).then((response) => ({ response, instance })),
    onSuccess: ({ response, instance }) => {
      const pluginType = (typesQuery.data ?? []).find((t) => t.pluginTypeId === instance.pluginTypeId)
      if (!pluginType) {
        setOptionsFlowError('Plugin type metadata not loaded; please refresh and try again.')
        return
      }
      setOptionsFlowError(null)
      setOptionsFlowState({ instance, pluginType, flowId: response.flowId, step: response.step })
    },
    onError: (error) => {
      setOptionsFlowError(error instanceof Error ? error.message : 'Failed to start options flow.')
    },
  })

  const resyncMutation = useMutation({
    mutationFn: (instanceId: string) => apiClient.plugins.triggerResync(instanceId),
    onSuccess: (response, instanceId) => {
      const dateStr = response.acceptedAtUtc ?? new Date().toISOString()
      setResyncFeedback((current) => ({
        ...current,
        [instanceId]: `Resync ${response.status.toLowerCase()} at ${formatTimestamp(dateStr, { variant: 'time' })}.`,
      }))
    },
  })

  const diagnosticsMutation = useMutation({
    mutationFn: async (instanceId: string) => {
      const { blob, filename } = await apiClient.plugins.downloadDiagnostics(instanceId)
      const url = URL.createObjectURL(blob)
      try {
        const anchor = document.createElement('a')
        anchor.href = url
        anchor.download = filename
        document.body.appendChild(anchor)
        anchor.click()
        anchor.remove()
      } finally {
        setTimeout(() => URL.revokeObjectURL(url), 0)
      }
      return { instanceId, filename }
    },
    onSuccess: (_, instanceId) => {
      setDiagnosticsFeedback((current) => ({ ...current, [instanceId]: null }))
    },
    onError: (error, instanceId) => {
      setDiagnosticsFeedback((current) => ({
        ...current,
        [instanceId]: { kind: 'error', message: error instanceof Error ? error.message : 'Diagnostics download failed.' },
      }))
    },
  })

  const types = useMemo(() => typesQuery.data ?? [], [typesQuery.data])
  const instances = instancesQuery.data ?? []

  const [searchParams, setSearchParams] = useSearchParams()
  const filter = parseFilterFromQuery(searchParams)

  function applyFilter(next: PluginListFilterValue) {
    const params = new URLSearchParams(searchParams)
    params.delete('verified')
    if (next === 'verified') {
      params.set('verified', 'true')
    }
    setSearchParams(params, { replace: true })
  }

  const filteredTypes = useMemo(() => types.filter((t) => pluginPassesFilter(t, filter)), [types, filter])

  function findPluginType(pluginTypeId: string): PluginTypeResponse | undefined {
    return types.find((t) => t.pluginTypeId === pluginTypeId)
  }

  const location = useLocation()
  useEffect(() => {
    const handoff = location.state as PluginHandoff
    if (!canManage || !isActionableHandoff(handoff, types.length, pluginInstallOn)) return
    const pluginType = findPluginType(handoff.configurePluginTypeId)
    if (pluginType) {
      if (pluginType.supportsConfigFlow) {
        // eslint-disable-next-line react-hooks/set-state-in-effect -- one-shot sync of a navigation hand-off once plugin types have loaded (cf. SceneForm)
        setConfigFlowPlugin(pluginType)
        setConfigFlowStartValues(handoff.prefillConfig ?? null)
      } else {
        openForm({ kind: 'create', pluginType, initialConfigOverrides: handoff.prefillConfig ?? undefined })
        setActiveTab('instances')
      }
    }
    void navigate(location.pathname + location.search, { replace: true })
    // eslint-disable-next-line react-hooks/exhaustive-deps -- findPluginType/navigate are stable; re-run when state or loaded types change
  }, [location.state, types, pluginInstallOn, canManage])

  if (!canView) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Plugin management is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role includes neither the integrations.view nor the integrations.manage permission.
          </Typography>
        </Alert>
      </Box>
    )
  }

  if (typesQuery.error) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Plugin types are unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{typesQuery.error.message}</Typography>
        </Alert>
      </Box>
    )
  }

  const adding = canManage
    ? { ofType: handleAddInstance, browseTypes: () => setActiveTab('types') }
    : { ofType: null, browseTypes: null }

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
      <PageHeader
        title="Plugins"
        subtitle="Input and output plugin instances for your device integrations."
        help="Each plugin type can have multiple configured instances — for example several Zigbee2MQTT bridges or MQTT brokers."
      />
      {pluginInstallOn ? null : <CapabilitySwitchedOffNotice />}
      {notReleased ? (
        <Alert severity="warning" onClose={() => setNotReleased(null)} data-testid="delete-not-released">
          {notReleased} was deleted, but the plugin could not undo what it set up outside Reeve, such as a pairing. Undo it there by hand.
        </Alert>
      ) : null}

      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <Tabs
          value={activeTab}
          onChange={(_, newValue: TabValue) => setActiveTab(newValue)}
          sx={{ borderBottom: 1, borderColor: 'divider', px: 2 }}
        >
          <MuiTab label="Instances" value="instances" />
          <MuiTab label="Available plugins" value="types" />
        </Tabs>

        {activeTab === 'types'
          ? renderTypesTab({
              filter,
              onFilterChange: applyFilter,
              types,
              filteredTypes,
              operationOf,
              pluginInstallOn,
              onAddInstance: adding.ofType,
            })
          : null}

        {activeTab === 'instances'
          ? renderInstancesTab({
              formPanel: formMode
                ? renderInstanceFormPanel(formMode, {
                    isPending: createMutation.isPending || updateMutation.isPending,
                    createError: createMutation.error,
                    updateError: updateMutation.error,
                    onCancel: () => openForm(null),
                    onSubmit: (data) => submitInstanceForm(formMode, data),
                  })
                : null,
              instances,
              loadError: instancesQuery.error,
              addDisabled: types.length === 0 || !pluginInstallOn,
              pluginInstallOn,
              onAdd: adding.browseTypes,
              renderInstance: (instance) =>
                renderInstanceCard(instance, {
                  operation: operationOf(instance.pluginTypeId),
                  canManage,
                  pluginType: findPluginType(instance.pluginTypeId),
                  workloads: workloadsQuery.data,
                  resyncFeedback: resyncFeedback[instance.id],
                  diagnosticsFeedback: diagnosticsFeedback[instance.id],
                  isDeleting: deleteConfirm === instance.id,
                  isDisabling: disableConfirm === instance.id,
                  toggleEnabledMutation,
                  deleteMutation,
                  onToggleEnabled: (isEnabled) => {
                    if (isEnabled) toggleEnabledMutation.mutate({ instanceId: instance.id, isEnabled })
                    else {
                      toggleEnabledMutation.reset()
                      setDisableConfirm(instance.id)
                    }
                  },
                  onEdit: (pluginType) => openForm({ kind: 'edit', pluginType, instance }),
                  onEditConfiguration: () => startOptionsFlowMutation.mutate(instance),
                  onResync: () => resyncMutation.mutate(instance.id),
                  onReload: () => setReloadModalInstance(instance),
                  onDiagnostics: () => navigate(`/app/admin/plugins/${instance.id}/diagnostics`),
                  onDownloadDiagnostics: () => diagnosticsMutation.mutate(instance.id),
                  onDeployment: () => navigate(`/app/admin/plugins/${instance.id}/deployment`),
                  onView: (viewId) => navigate(`/app/admin/plugins/${instance.id}/view/${viewId}`),
                  onDelete: () => setDeleteConfirm(instance.id),
                  onConfirmDisable: () => toggleEnabledMutation.mutate({ instanceId: instance.id, isEnabled: false }),
                  onCancelDisable: () => { toggleEnabledMutation.reset(); setDisableConfirm(null) },
                  onConfirmDelete: () => deleteMutation.mutate({ id: instance.id, displayName: instance.displayName }),
                  onCancelDelete: () => setDeleteConfirm(null),
                }),
            })
          : null}
      </Card>

      {configFlowPlugin ? (
        <ConfigFlowDialog
          open={configFlowPlugin !== null}
          pluginTypeId={configFlowPlugin.pluginTypeId}
          pluginDisplayName={configFlowPlugin.displayName}
          startValues={configFlowStartValues}
          onClose={() => {
            setConfigFlowPlugin(null)
            setConfigFlowStartValues(null)
          }}
          onComplete={() => {
            setActiveTab('instances')
          }}
          consent={
            configFlowPlugin.requiresConsent
              ? {
                  requestedPermissions: configFlowPlugin.requestedPermissions ?? [],
                  requestedDeviceTypes: configFlowPlugin.requestedDeviceTypes ?? [],
                  requestedHosts: configFlowPlugin.requestedHosts ?? [],
                  configFields: configFlowPlugin.configurationSchema,
                }
              : null
          }
          hostTokens={configFlowPlugin.requestedHosts ?? []}
        />
      ) : null}

      {optionsFlowState ? (
        <ConfigFlowDialog
          open={true}
          pluginTypeId={optionsFlowState.pluginType.pluginTypeId}
          pluginDisplayName={`${optionsFlowState.pluginType.displayName} (edit)`}
          initialFlow={{ flowId: optionsFlowState.flowId, step: optionsFlowState.step }}
          restartFlow={() => apiClient.optionsFlow.start(optionsFlowState.instance.id)}
          editingExisting
          startValues={optionsFlowState.instance.config}
          onClose={() => setOptionsFlowState(null)}
          onComplete={() => {
            setOptionsFlowState(null)
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
          }}
          consent={null}
          hostTokens={optionsFlowState.pluginType.requestedHosts ?? []}
        />
      ) : null}

      {optionsFlowError ? (
        <Snackbar
          open={!!optionsFlowError}
          autoHideDuration={6000}
          onClose={() => setOptionsFlowError(null)}
          message={optionsFlowError}
        />
      ) : null}

      {reloadModalInstance ? (
        <PluginReloadModal
          open={reloadModalInstance !== null}
          instance={reloadModalInstance}
          onClose={() => setReloadModalInstance(null)}
          onReloadSuccess={(message) => {
            setReloadSnackbar({ open: true, severity: 'success', message })
            setReloadModalInstance(null)
          }}
          onReloadFailure={(message) => {
            setReloadSnackbar({ open: true, severity: 'error', message })
            setReloadModalInstance(null)
          }}
          onReloadUnconfirmed={(message) => {
            setReloadSnackbar({ open: true, severity: 'warning', message })
            setReloadModalInstance(null)
          }}
        />
      ) : null}

      <Snackbar
        open={reloadSnackbar.open}
        autoHideDuration={6000}
        onClose={() => setReloadSnackbar((s) => ({ ...s, open: false }))}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert
          severity={reloadSnackbar.severity}
          onClose={() => setReloadSnackbar((s) => ({ ...s, open: false }))}
        >
          {reloadSnackbar.message}
        </Alert>
      </Snackbar>
    </Stack>
  )
}
