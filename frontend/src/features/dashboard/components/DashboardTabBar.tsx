import React, { useState, useMemo } from 'react'
import {
  Box,
  IconButton,
  Tooltip,
  TextField,
  Typography,
  Dialog,
  DialogTitle,
  DialogContent,
  DialogContentText,
  DialogActions,
  Button,
  Alert,
} from '@mui/material'
import AddIcon from '@mui/icons-material/Add'
import SearchIcon from '@mui/icons-material/Search'
import CloseIcon from '@mui/icons-material/Close'
import PushPinOutlinedIcon from '@mui/icons-material/PushPinOutlined'
import {
  DndContext,
  closestCenter,
  KeyboardSensor,
  PointerSensor,
  useSensor,
  useSensors,
  type DragEndEvent,
} from '@dnd-kit/core'
import {
  arrayMove,
  SortableContext,
  sortableKeyboardCoordinates,
  horizontalListSortingStrategy,
  useSortable,
} from '@dnd-kit/sortable'
import { CSS } from '@dnd-kit/utilities'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useAuthStore } from '../../auth/authStore'
import { useCanViewSharedDashboards, useTabConfig } from '../hooks/useDashboardData'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { SharedDashboardBrowser } from './SharedDashboardBrowser'
import type {
  UserTabEntryResponse,
  UserDashboardResponse,
  SharedDashboardResponse,
} from '../../../contracts/generated/dashboards'

interface TabWithInfo extends UserTabEntryResponse {
  id: string
  name: string
}

interface SortableTabProps {
  tab: TabWithInfo
  active: boolean
  readOnly: boolean
  onClick: () => void
  onRename: (newName: string) => void
  onClose: () => void
}

const SortableTab: React.FC<SortableTabProps> = ({ tab, active, readOnly, onClick, onRename, onClose }) => {
  const { attributes, listeners, setNodeRef, transform, transition, isDragging } = useSortable({
    id: tab.id,
    disabled: readOnly,
  })

  const [isEditing, setIsEditing] = useState(false)
  const [nameDraft, setNameDraft] = useState(tab.name)

  const style = {
    transform: CSS.Translate.toString(transform),
    transition,
    opacity: isDragging ? 0.5 : 1,
    zIndex: isDragging ? 1000 : 'auto',
  }

  const handleDoubleClick = () => {
    if (readOnly) return
    if (tab.dashboardType === 'personal') {
      setIsEditing(true)
      setNameDraft(tab.name)
    }
  }

  const handleBlur = () => {
    setIsEditing(false)
    if (nameDraft !== tab.name) {
      onRename(nameDraft)
    }
  }

  const handleKeyDown = (e: React.KeyboardEvent) => {
    if (e.key === 'Enter') {
      handleBlur()
    } else if (e.key === 'Escape') {
      setIsEditing(false)
      setNameDraft(tab.name)
    }
  }

  const dragListeners = readOnly ? undefined : listeners
  const dragAttributes = readOnly ? undefined : attributes

  return (
    <Box
      ref={setNodeRef}
      style={style}
      {...dragAttributes}
      {...dragListeners}
      role="tab"
      aria-selected={active}
      data-testid="dashboard-tab"
      sx={{
        display: 'flex',
        alignItems: 'center',
        borderBottom: active ? 2 : 0,
        borderColor: 'primary.main',
        px: 2,
        height: 48,
        flexShrink: 0,
        cursor: isDragging ? 'grabbing' : 'pointer',
        bgcolor: active ? 'action.selected' : 'transparent',
        '&:hover': { bgcolor: 'action.hover' },
      }}
      onClick={onClick}
      onDoubleClick={handleDoubleClick}
    >
      {isEditing ? (
        <TextField
          value={nameDraft}
          onChange={(e) => setNameDraft(e.target.value)}
          onBlur={handleBlur}
          onKeyDown={handleKeyDown}
          autoFocus
          size="small"
          variant="standard"
          sx={{ width: 100 }}
          onClick={(e) => e.stopPropagation()}
        />
      ) : (
        <Tooltip title={tab.name}>
          <Typography
            variant="body2"
            sx={{
              fontWeight: active ? 'bold' : 'normal',
              userSelect: 'none',
              maxWidth: 120,
              overflow: 'hidden',
              textOverflow: 'ellipsis',
              whiteSpace: 'nowrap',
              display: 'block'
            }}
          >
            {tab.name}
          </Typography>
        </Tooltip>
      )}

      {tab.dashboardType === 'personal' ? (
        !readOnly && <IconButton
          size="small"
          aria-label={`Close ${tab.name}`}
          onClick={(e) => {
            e.stopPropagation()
            onClose()
          }}
          sx={{ ml: 1, p: 0.5 }}
        >
          <CloseIcon fontSize="inherit" />
        </IconButton>
      ) : (
        <Tooltip title="Shared dashboard">
          <IconButton
            size="small"
            aria-label={`Unpin ${tab.name}`}
            onClick={(e) => {
              e.stopPropagation()
              onClose()
            }}
            sx={{ ml: 1, p: 0.5 }}
          >
            <PushPinOutlinedIcon fontSize="inherit" />
          </IconButton>
        </Tooltip>
      )}
    </Box>
  )
}

interface DashboardTabBarProps {
  activeTabId: string | null
  onTabChange: (tabId: string) => void
  personalDashboards?: UserDashboardResponse[]
  sharedDashboards?: SharedDashboardResponse[]
  readOnly?: boolean
}

export const DASHBOARD_TAB_BAR_TESTID = 'dashboard-tab-bar'

export const DashboardTabBar: React.FC<DashboardTabBarProps> = ({
  activeTabId,
  onTabChange,
  personalDashboards,
  sharedDashboards,
  readOnly = false
}) => {
  const queryClient = useQueryClient()
  const user = useAuthStore((state) => state.user)
  const canEditDashboards = user?.permissions.includes('dashboards.edit') ?? false
  const canViewShared = useCanViewSharedDashboards()
  const { data: rawTabs } = useTabConfig()
  const [browserOpen, setBrowserOpen] = useState(false)
  const [createDialogOpen, setCreateDialogOpen] = useState(false)
  const [newDashboardName, setNewDashboardName] = useState('')

  const tabs = useMemo(() => {
    return rawTabs?.map(t => {
      const name = t.dashboardType === 'personal'
        ? personalDashboards?.find(d => d.id === t.dashboardId)?.name ?? 'Personal'
        : sharedDashboards?.find(d => d.id === t.dashboardId)?.name ?? 'Shared'
      return {
        ...t,
        id: t.dashboardId,
        name
      } as TabWithInfo
    })
  }, [rawTabs, personalDashboards, sharedDashboards])

  const sensors = useSensors(
    useSensor(PointerSensor, { activationConstraint: { distance: 5 } }),
    useSensor(KeyboardSensor, { coordinateGetter: sortableKeyboardCoordinates }),
  )

  const createPersonalMutation = useMutation({
    mutationFn: (name: string) =>
      apiClient.dashboards.createPersonal({
        name,
        definitionJson: JSON.stringify({
          version: 1,
          rootContainer: {
            id: crypto.randomUUID(),
            layout: 'leaf',
            sizes: [],
            children: [],
            widgets: [],
          },
        }),
      }),
    onSuccess: (newDashboard) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.tabs })
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.personal })
      onTabChange(newDashboard.id)
      setCreateDialogOpen(false)
      setNewDashboardName('')
    },
    onError: (error) => {
      console.error('Create personal dashboard failed:', error)
    },
  })

  const updateTabsMutation = useMutation({
    mutationFn: (newTabs: TabWithInfo[]) =>
      apiClient.dashboards.updateTabs({
        tabs: newTabs.map((t, index) => ({
          dashboardId: t.dashboardId,
          dashboardType: t.dashboardType,
          sortOrder: index,
        })),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.tabs })
    },
  })

  const deletePersonalMutation = useMutation({
    mutationFn: (id: string) => apiClient.dashboards.deletePersonal(id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.tabs })
    },
  })

  const unpinSharedMutation = useMutation({
    mutationFn: (sharedDashboardId: string) => apiClient.dashboards.unpinShared(sharedDashboardId),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.tabs })
    },
  })

  const handleDragEnd = (event: DragEndEvent) => {
    const { active, over } = event
    if (over && active.id !== over.id && tabs) {
      const oldIndex = tabs.findIndex((t) => t.id === active.id)
      const newIndex = tabs.findIndex((t) => t.id === over.id)
      const newTabs = arrayMove(tabs, oldIndex, newIndex)
      updateTabsMutation.mutate(newTabs)
    }
  }

  const updatePersonalMutation = useMutation({
    mutationFn: ({ id, name, definitionJson, sortOrder }: { id: string; name: string; definitionJson: string; sortOrder: number }) =>
      apiClient.dashboards.updatePersonal(id, { name, definitionJson, sortOrder }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.tabs })
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.personal })
    },
  })

  const handleRename = (tab: TabWithInfo, newName: string) => {
    if (tab.dashboardType === 'personal' && newName !== tab.name) {
      const dashboard = personalDashboards?.find(d => d.id === tab.dashboardId)
      if (dashboard) {
        updatePersonalMutation.mutate({
          id: tab.dashboardId,
          name: newName,
          definitionJson: dashboard.definitionJson,
          sortOrder: tab.sortOrder
        })
      }
    }
  }

  const [deleteConfirm, setDeleteConfirm] = useState<TabWithInfo | null>(null)

  const handleClose = (tab: TabWithInfo) => {
    if (tab.dashboardType === 'personal') {
      setDeleteConfirm(tab)
    } else {
      unpinSharedMutation.mutate(tab.dashboardId)
    }
  }

  const confirmDelete = () => {
    if (deleteConfirm) {
      deletePersonalMutation.mutate(deleteConfirm.id)
      setDeleteConfirm(null)
    }
  }

  return (
    <Box data-testid={DASHBOARD_TAB_BAR_TESTID} sx={{ borderBottom: 1, borderColor: 'divider', display: 'flex', alignItems: 'center', bgcolor: 'background.paper' }}>
      <DndContext
        sensors={sensors}
        collisionDetection={closestCenter}
        onDragEnd={handleDragEnd}
      >
        <SortableContext items={tabs?.map((t) => t.id) || []} strategy={horizontalListSortingStrategy}>
          <Box sx={{ display: 'flex', overflowX: 'auto', flex: 1 }}>
            {tabs?.map((tab) => (
              <SortableTab
                key={tab.id}
                tab={tab}
                active={tab.id === activeTabId}
                readOnly={readOnly}
                onClick={() => onTabChange(tab.id)}
                onRename={(newName) => handleRename(tab, newName)}
                onClose={() => handleClose(tab)}
              />
            ))}
          </Box>
        </SortableContext>
      </DndContext>

      <Box sx={{ display: 'flex', borderLeft: 1, borderColor: 'divider' }}>
        {!readOnly && canEditDashboards && (
          <Tooltip title="Create personal dashboard">
            <IconButton
              onClick={() => setCreateDialogOpen(true)}
              color="primary"
              disabled={createPersonalMutation.isPending}
              aria-label="Create personal dashboard"
            >
              <AddIcon />
            </IconButton>
          </Tooltip>
        )}
        {canViewShared && (
          <Tooltip title="Browse shared dashboards">
            <IconButton onClick={() => setBrowserOpen(true)} aria-label="Browse shared dashboards">
              <SearchIcon />
            </IconButton>
          </Tooltip>
        )}
      </Box>

      {canViewShared && <SharedDashboardBrowser open={browserOpen} onClose={() => setBrowserOpen(false)} />}

      <Dialog open={!!deleteConfirm} onClose={() => setDeleteConfirm(null)}>
        <DialogTitle>Delete dashboard?</DialogTitle>
        <DialogContent>
          <DialogContentText>
            Are you sure you want to delete "{deleteConfirm?.name}"? This action cannot be undone.
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDeleteConfirm(null)}>Cancel</Button>
          <Button onClick={confirmDelete} color="error" variant="contained">Delete</Button>
        </DialogActions>
      </Dialog>

      <Dialog open={createDialogOpen} onClose={() => { setCreateDialogOpen(false); createPersonalMutation.reset() }}>
        <DialogTitle>Create dashboard</DialogTitle>
        <DialogContent>
          <DialogContentText sx={{ mb: 2 }}>
            Enter a name for your new personal dashboard.
          </DialogContentText>
          {createPersonalMutation.error && (
            <Alert severity="error" sx={{ mb: 2 }} data-testid="create-dashboard-error">
              {createPersonalMutation.error.message}
            </Alert>
          )}
          <TextField
            autoFocus
            margin="dense"
            label="Dashboard name"
            fullWidth
            variant="outlined"
            value={newDashboardName}
            onChange={(e) => setNewDashboardName(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === 'Enter' && newDashboardName.trim()) {
                createPersonalMutation.mutate(newDashboardName.trim())
              }
            }}
          />
        </DialogContent>
        <DialogActions>
          <Button onClick={() => { setCreateDialogOpen(false); createPersonalMutation.reset() }}>Cancel</Button>
          <Button
            onClick={() => createPersonalMutation.mutate(newDashboardName.trim())}
            color="primary"
            variant="contained"
            disabled={!newDashboardName.trim() || createPersonalMutation.isPending}
          >
            Create
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  )
}
