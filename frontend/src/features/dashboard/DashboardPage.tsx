import { useState, useMemo, useEffect } from 'react'
import {
  Box,
  Typography,
  CircularProgress,
  Alert,
  Button,
  Dialog,
  DialogActions,
  DialogContent,
  DialogContentText,
  DialogTitle,
} from '@mui/material'
import { useHasAnyPermission } from '../auth/authStore'
import { useCanViewSharedDashboards, usePersonalDashboards, useSharedDashboards, useTabConfig } from './hooks/useDashboardData'
import { useDashboardStore } from './store/dashboardStore'
import { useEditMode } from './hooks/useEditMode'
import { ReadAgainError } from '../../components/ReadAgainError'
import { DashboardTabBar } from './components/DashboardTabBar'
import { DashboardCanvas } from './components/DashboardCanvas'
import { EditToolbar } from './components/EditToolbar'
import { NextStepsChecklistCard } from './components/NextStepsChecklistCard'
import { EmptyDashboardActions } from './components/EmptyDashboardActions'
import { WidgetPicker } from './components/WidgetPicker'
import { WidgetConfigDialog } from './configuration/WidgetConfigDialog'
import type { Widget, DashboardDefinition } from './types'
import { dashboardDefinitionSchema } from '../../contracts/dashboardApi'
import { dashboardItem, navigationGroups } from '../layout/navConfig'
import { useViewMode } from '../viewMode/useViewMode'
import { registerModeSwitchGuard } from '../viewMode/modeSwitchGuard'
import { useSaveDashboard } from './hooks/useSaveDashboard'
import { describeRemovedTargets } from '../../lib/missingReferences'
import { deriveDashboardReadOnly } from './dashboardReadOnly'
import { removedTargetsByWidget, type RemovedTarget } from './removedTargets'

type DefinitionState =
  | { status: 'ready'; definition: DashboardDefinition }
  | { status: 'error' }
  | { status: 'unavailable' }
  | { status: 'pending' }

function removedDeviceIdsOf(targets: readonly RemovedTarget[] | undefined): ReadonlySet<string> | undefined {
  return targets ? new Set(targets.filter((target) => target.kind === 'device').map((target) => target.targetId)) : undefined
}

interface DefinitionInputs {
  activeTab: ReturnType<typeof useTabConfig>['data'] extends (infer T)[] | undefined ? T | undefined : never
  personalQuery: ReturnType<typeof usePersonalDashboards>
  sharedQuery: ReturnType<typeof useSharedDashboards>
  isEditMode: boolean
  readOnly: boolean
  draftDefinition: DashboardDefinition | null
  editingDashboardId: string | null
}

function parseDefinitionJson(json: string): DefinitionState {
  try {
    const parsed = JSON.parse(json)
    const result = dashboardDefinitionSchema.safeParse(parsed)
    if (result.success) {
      return { status: 'ready', definition: result.data as DashboardDefinition }
    }
    console.error('Dashboard validation failed:', result.error)
    return { status: 'error' }
  } catch {
    return { status: 'error' }
  }
}

function resolveDefinitionState(inputs: DefinitionInputs): DefinitionState {
  const { activeTab, personalQuery, sharedQuery, isEditMode, readOnly, draftDefinition, editingDashboardId } = inputs
  if (isEditMode && !readOnly && draftDefinition && editingDashboardId === activeTab?.dashboardId) {
    return { status: 'ready', definition: draftDefinition }
  }

  if (!activeTab) return { status: 'pending' }

  const owningList = activeTab.dashboardType === 'personal' ? personalQuery : sharedQuery
  if (owningList.isPending) return { status: 'pending' }

  const record = owningList.data?.find((d) => d.id === activeTab.dashboardId)
  if (!record) {
    if (owningList.isFetching) return { status: 'pending' }
    return { status: 'unavailable' }
  }

  const json = record.definitionJson
  if (!json) return { status: 'error' }
  return parseDefinitionJson(json)
}

interface DefinitionBodyProps {
  isEditMode: boolean
  readOnly: boolean
  onAddWidget: (containerId: string) => void
  onConfigureWidget: (containerId: string, widget: Widget) => void
  removedTargets: ReturnType<typeof removedTargetsByWidget> | undefined
}

function emptyStateMessage(readOnly: boolean, canViewShared: boolean): string {
  if (readOnly) return canViewShared ? 'Browse the shared dashboards to pin one.' : 'No dashboard is available to you yet.'
  return canViewShared
    ? 'Click the "+" button in the tab bar to create your first personal dashboard, or browse shared dashboards to pin one.'
    : 'Click the "+" button in the tab bar to create your first personal dashboard.'
}

function renderDefinitionBody(definitionState: DefinitionState, props: DefinitionBodyProps) {
  if (definitionState.status === 'ready') {
    return (
      <DashboardCanvas
        definition={definitionState.definition}
        isEditMode={props.isEditMode}
        readOnly={props.readOnly}
        onAddWidget={props.onAddWidget}
        onConfigureWidget={props.onConfigureWidget}
        removedTargets={props.removedTargets}
      />
    )
  }
  if (definitionState.status === 'error') {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', p: 4 }}>
        <Typography variant="body2" color="textSecondary">
          This dashboard could not be displayed.
        </Typography>
      </Box>
    )
  }
  if (definitionState.status === 'unavailable') {
    return (
      <Box
        role="status"
        data-testid="dashboard-unavailable"
        sx={{ display: 'flex', justifyContent: 'center', p: 4 }}
      >
        <Typography variant="body2" color="textSecondary">
          This dashboard could not be loaded.
        </Typography>
      </Box>
    )
  }
  return (
      <Box sx={{ display: 'flex', justifyContent: 'center', p: 4 }}>
        <CircularProgress aria-label="Loading dashboard" />
      </Box>
  )
}

export function DashboardPage() {
  const canManageShared = useHasAnyPermission('dashboards.manage')

  const { mode } = useViewMode({ navGroups: navigationGroups, dashboardItem })
  const readOnly = deriveDashboardReadOnly(mode)

  const { data: tabs, isLoading: tabsLoading, error: tabsError } = useTabConfig()
  const personalQuery = usePersonalDashboards()
  const sharedQuery = useSharedDashboards()
  const canViewShared = useCanViewSharedDashboards()
  const personalDashboards = personalQuery.data
  const sharedDashboards = sharedQuery.data

  const [activeTabId, setActiveTabId] = useState<string | null>(null)
  const currentTabId = activeTabId ?? tabs?.[0]?.dashboardId ?? null

  const [isWidgetPickerOpen, setIsWidgetPickerOpen] = useState(false)
  const [pickerContainerId, setPickerContainerId] = useState<string | null>(null)
  const [configWidget, setConfigWidget] = useState<{ containerId: string; widget: Widget } | null>(null)

  const { isEditMode, enterEditMode, exitEditMode, isDirty } = useEditMode()
  const draftDefinition = useDashboardStore((state) => state.draftDefinition)
  const editingDashboardId = useDashboardStore((state) => state.editingDashboardId)
  const updateWidget = useDashboardStore((state) => state.updateWidget)

  const activeTab = useMemo(() => tabs?.find((t) => t.dashboardId === currentTabId), [tabs, currentTabId])

  const definitionState = useMemo<DefinitionState>(() => {
    return resolveDefinitionState({
      activeTab,
      personalQuery,
      sharedQuery,
      isEditMode,
      readOnly,
      draftDefinition,
      editingDashboardId,
    })
  }, [activeTab, personalQuery, sharedQuery, isEditMode, readOnly, draftDefinition, editingDashboardId])

  const activeDefinition = definitionState.status === 'ready' ? definitionState.definition : null
  const canEditActive = !readOnly && !!activeTab && (activeTab.dashboardType === 'personal' || canManageShared)

  const missingReferences = useMemo(() => {
    if (!activeTab) return []
    const list = activeTab.dashboardType === 'personal' ? personalDashboards : sharedDashboards
    return list?.find((d) => d.id === activeTab.dashboardId)?.missingReferences ?? []
  }, [activeTab, personalDashboards, sharedDashboards])
  const removedTargets = useMemo(
    () => (activeDefinition ? removedTargetsByWidget(activeDefinition, missingReferences) : undefined),
    [activeDefinition, missingReferences],
  )
  const editing = isEditMode && !readOnly

  const owningQuery = activeTab?.dashboardType === 'shared' ? sharedQuery : personalQuery
  const layoutOutdated = owningQuery.isFetching || owningQuery.isError

  const handleEditClick = () => {
    if (activeTab && activeDefinition) {
      setActiveTabId(activeTab.dashboardId)
      enterEditMode(activeTab.dashboardId, activeDefinition)
    }
  }

  const { save: saveDashboard, isSaving } = useSaveDashboard(
    activeTab?.dashboardId ?? '',
    activeTab?.dashboardType ?? 'personal',
  )
  const [resolvePendingSwitch, setResolvePendingSwitch] = useState<((proceed: boolean) => void) | null>(null)

  useEffect(() => {
    if (readOnly || !isEditMode || !isDirty) return
    return registerModeSwitchGuard(async (next) => {
      if (next !== 'basic') return true
      return await new Promise<boolean>((resolve) => setResolvePendingSwitch(() => resolve))
    })
  }, [readOnly, isEditMode, isDirty])

  const settlePendingSwitch = (proceed: boolean) => {
    const resolve = resolvePendingSwitch
    setResolvePendingSwitch(null)
    resolve?.(proceed)
  }

  const handleSaveAndSwitch = async () => {
    const draft = useDashboardStore.getState().draftDefinition
    if (!draft) {
      exitEditMode()
      settlePendingSwitch(true)
      return
    }
    try {
      await saveDashboard(draft)
    } catch {
      settlePendingSwitch(false)
      return
    }
    exitEditMode()
    settlePendingSwitch(true)
  }

  const handleDiscardAndSwitch = () => {
    exitEditMode()
    settlePendingSwitch(true)
  }

  const handleAddWidget = (containerId: string) => {
    setPickerContainerId(containerId)
    setIsWidgetPickerOpen(true)
  }

  const handleConfigureWidget = (containerId: string, widget: Widget) => {
    setConfigWidget({ containerId, widget })
  }

  if (tabsLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100vh' }}>
        <CircularProgress />
      </Box>
    )
  }

  if (tabsError) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="error">Failed to load dashboard configuration: {tabsError.message}</Alert>
      </Box>
    )
  }

  if (!tabs || tabs.length === 0) {
    return (
      <Box sx={{ display: 'flex', flexDirection: 'column', height: '100%' }}>
        <DashboardTabBar
          activeTabId={activeTabId}
          onTabChange={setActiveTabId}
          personalDashboards={personalDashboards}
          sharedDashboards={sharedDashboards}
          readOnly={readOnly}
        />
        <Box sx={{ flex: 1, p: 2 }}>
          {!readOnly && <NextStepsChecklistCard />}
          <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', mt: 4 }}>
            <Box sx={{ textAlign: 'center' }}>
              <Typography variant="h6" color="textSecondary" gutterBottom>
                You don't have any dashboards yet.
              </Typography>
              <Typography variant="body2" color="textSecondary">
                {emptyStateMessage(readOnly, canViewShared)}
              </Typography>
              <EmptyDashboardActions readOnly={readOnly} onCreated={setActiveTabId} />
            </Box>
          </Box>
        </Box>
      </Box>
    )
  }

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', height: '100%', position: 'relative' }}>
      <DashboardTabBar
        activeTabId={activeTabId}
        onTabChange={setActiveTabId}
        personalDashboards={personalDashboards}
        sharedDashboards={sharedDashboards}
        readOnly={readOnly}
      />

      <Box data-testid="dashboard-actions" sx={{ p: 2, display: 'flex', justifyContent: 'flex-end' }}>
        {!readOnly && !isEditMode && activeTab && (
          <Box>
            {canEditActive && (
              <Box
                component="button"
                onClick={handleEditClick}
                disabled={layoutOutdated}
                sx={{
                  bgcolor: 'primary.main',
                  color: 'primary.contrastText',
                  border: 'none',
                  borderRadius: 1,
                  px: 2,
                  py: 0.5,
                  cursor: 'pointer',
                  '&:hover': { bgcolor: 'primary.dark' },
                  '&:disabled': { opacity: 0.5, cursor: 'default' },
                }}
              >
                Edit dashboard
              </Box>
            )}
          </Box>
        )}
      </Box>

      <Box sx={{ flex: 1, overflow: 'auto', p: 2 }}>
        {!readOnly && <NextStepsChecklistCard defaultCollapsed />}
        {definitionState.status === 'ready' && <ReadAgainError error={owningQuery.error} onRetry={owningQuery.refetch} />}
        {definitionState.status === 'ready' && missingReferences.length > 0 && (
          <Alert severity="warning" data-testid="dashboard-missing-references" sx={{ mb: 2 }}>
            This dashboard shows {describeRemovedTargets(missingReferences)}.
            {canEditActive && (editing
              ? ' The widgets that name them are marked; remove them or point them at a current device.'
              : ' Edit the dashboard to remove their widgets.')}
          </Alert>
        )}
        {renderDefinitionBody(definitionState, {
          isEditMode: isEditMode && !readOnly,
          readOnly,
          onAddWidget: handleAddWidget,
          onConfigureWidget: handleConfigureWidget,
          removedTargets,
        })}
      </Box>

      {!readOnly && activeTab && (
        <EditToolbar
          dashboardId={activeTab.dashboardId}
          type={activeTab.dashboardType}
        />
      )}

      {!readOnly && (
        <WidgetPicker
          open={isWidgetPickerOpen}
          onClose={() => setIsWidgetPickerOpen(false)}
          containerId={pickerContainerId}
        />
      )}

      {!readOnly && (
        <WidgetConfigDialog
          open={!!configWidget}
          widget={configWidget?.widget ?? null}
          removedDeviceIds={removedDeviceIdsOf(configWidget ? removedTargets?.get(configWidget.widget.id) : undefined)}
          onClose={() => setConfigWidget(null)}
          onSave={(updated) => {
            if (configWidget) {
              updateWidget(configWidget.containerId, updated)
            }
            setConfigWidget(null)
          }}
        />
      )}

      <Dialog
        open={resolvePendingSwitch !== null}
        onClose={() => {}}
        aria-labelledby="basic-switch-unsaved-title"
      >
        <DialogTitle id="basic-switch-unsaved-title">Save changes before switching?</DialogTitle>
        <DialogContent>
          <DialogContentText>
            Basic view cannot edit dashboards, so your unsaved changes will be closed. Save them
            first, discard them, or stay in Advanced view.
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => settlePendingSwitch(false)} disabled={isSaving}>
            Cancel
          </Button>
          <Button onClick={handleDiscardAndSwitch} color="error" disabled={isSaving}>
            Discard
          </Button>
          <Button onClick={() => void handleSaveAndSwitch()} variant="contained" disabled={isSaving}>
            {isSaving ? 'Saving…' : 'Save'}
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  )
}
