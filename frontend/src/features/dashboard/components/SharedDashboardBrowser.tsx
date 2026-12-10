import React from 'react'
import {
  Dialog,
  DialogTitle,
  DialogContent,
  DialogActions,
  Button,
  List,
  ListItem,
  ListItemText,
  ListItemIcon,
  IconButton,
  Tooltip,
} from '@mui/material'
import DashboardIcon from '@mui/icons-material/Dashboard'
import PushPinIcon from '@mui/icons-material/PushPin'
import PushPinOutlinedIcon from '@mui/icons-material/PushPinOutlined'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useSharedDashboards, useTabConfig } from '../hooks/useDashboardData'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'

interface SharedDashboardBrowserProps {
  open: boolean
  onClose: () => void
}

export const SharedDashboardBrowser: React.FC<SharedDashboardBrowserProps> = ({ open, onClose }) => {
  const queryClient = useQueryClient()
  const { data: sharedDashboards } = useSharedDashboards()
  const { data: tabs } = useTabConfig()

  const pinMutation = useMutation({
    mutationFn: (sharedDashboardId: string) => apiClient.dashboards.pinShared({ sharedDashboardId }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.tabs })
    },
  })

  const unpinMutation = useMutation({
    mutationFn: (sharedDashboardId: string) => apiClient.dashboards.unpinShared(sharedDashboardId),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.tabs })
    },
  })

  const isPinned = (sharedDashboardId: string) => {
    return tabs?.some((tab) => tab.dashboardType === 'shared' && tab.dashboardId === sharedDashboardId)
  }

  const handleTogglePin = (sharedDashboardId: string) => {
    if (isPinned(sharedDashboardId)) {
      unpinMutation.mutate(sharedDashboardId)
    } else {
      pinMutation.mutate(sharedDashboardId)
    }
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Browse shared dashboards</DialogTitle>
      <DialogContent dividers>
        <List>
          {sharedDashboards?.map((dashboard) => {
            const pinned = isPinned(dashboard.id)
            return (
              <ListItem
                key={dashboard.id}
                secondaryAction={
                  <Tooltip title={pinned ? 'Unpin from my tabs' : 'Pin to my tabs'}>
                    <IconButton
                      edge="end"
                      onClick={() => handleTogglePin(dashboard.id)}
                      color={pinned ? 'primary' : 'default'}
                      aria-label={`${pinned ? 'Unpin' : 'Pin'} ${dashboard.name}`}
                    >
                      {pinned ? <PushPinIcon /> : <PushPinOutlinedIcon />}
                    </IconButton>
                  </Tooltip>
                }
              >
                <ListItemIcon>
                  <DashboardIcon />
                </ListItemIcon>
                <ListItemText
                  primary={dashboard.name}
                  secondary={dashboard.isDefault ? 'Default dashboard' : undefined}
                />
              </ListItem>
            )
          })}
        </List>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Close</Button>
      </DialogActions>
    </Dialog>
  )
}
