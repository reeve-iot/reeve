import { Alert, Box, Button, Typography } from '@mui/material'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link as RouterLink } from 'react-router-dom'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { useAuthStore } from '../../auth/authStore'
import { buildRoomsDashboard, ROOMS_DASHBOARD_NAME } from '../roomsDashboard'

interface EmptyDashboardActionsProps {
  readOnly: boolean
  onCreated: (dashboardId: string) => void
}

export function EmptyDashboardActions({ readOnly, onCreated }: EmptyDashboardActionsProps) {
  const queryClient = useQueryClient()
  const canEdit = useAuthStore((s) => s.user?.permissions.includes('dashboards.edit') ?? false)
  const canBuild = !readOnly && canEdit
  const { data: rooms } = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: ({ signal }) => apiClient.rooms.list(signal),
    enabled: canBuild,
  })

  const create = useMutation({
    mutationFn: () =>
      apiClient.dashboards.createPersonal({
        name: ROOMS_DASHBOARD_NAME,
        definitionJson: JSON.stringify(buildRoomsDashboard(rooms ?? [])),
      }),
    onSuccess: (created) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.tabs })
      void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.personal })
      onCreated(created.id)
    },
  })

  if (readOnly) {
    return (
      <Box sx={{ mt: 2 }}>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
          Start shows every room and device in your home.
        </Typography>
        <Button component={RouterLink} to="/app" variant="contained">
          Open Start
        </Button>
      </Box>
    )
  }

  if (!canBuild || !rooms || rooms.length === 0) return null

  return (
    <Box sx={{ mt: 2 }}>
      <Button variant="contained" onClick={() => create.mutate()} disabled={create.isPending || create.isSuccess}>
        Create a dashboard from my rooms
      </Button>
      <Typography variant="body2" color="textSecondary" sx={{ mt: 1 }}>
        Adds a panel for each of your {rooms.length} {rooms.length === 1 ? 'room' : 'rooms'}. You can rearrange them later.
      </Typography>
      {create.error && (
        <Alert severity="error" sx={{ mt: 1 }}>
          Could not create the dashboard: {create.error.message}
        </Alert>
      )}
    </Box>
  )
}
