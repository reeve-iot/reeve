import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { MatterBridgeExposableScene } from '../../../contracts/generated/plugins'
import { useCanManageIntegrations } from '../../auth/authStore'

export function MatterBridgeScenesSection() {
  const queryClient = useQueryClient()
  const canManage = useCanManageIntegrations()
  const scenesQuery = useQuery({
    queryKey: queryKeys.matterBridge.scenes,
    queryFn: ({ signal }) => apiClient.matterBridge.getScenes(signal),
  })

  const exposureMutation = useMutation({
    mutationFn: ({ id, isExposed }: { id: string; isExposed: boolean }) =>
      apiClient.matterBridge.setSceneExposure(id, { isExposed }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.scenes })
    },
  })

  const scenes = scenesQuery.data?.scenes ?? []

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }}>
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Scenes
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }}>
          Scenes the bridge exports to the paired ecosystem.
        </Typography>
        <Typography variant="body2" color="textSecondary">
          A scene is bridged only while it is enabled and exported. Every scene starts out not exported.
        </Typography>

        {exposureMutation.isError && (
          <Alert severity="error" sx={{ mt: 2 }} role="alert">{exposureMutation.error.message}</Alert>
        )}

        {scenesQuery.error ? (
          <Alert severity="error" sx={{ mt: 2 }} role="alert">{scenesQuery.error.message}</Alert>
        ) : scenesQuery.isLoading ? (
          <Box sx={{ py: 3, textAlign: 'center' }}>
            <Typography variant="body2" color="textSecondary">Loading scenes…</Typography>
          </Box>
        ) : scenes.length === 0 ? (
          <Box sx={{ py: 3, textAlign: 'center' }}>
            <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }}>No scenes</Typography>
            <Typography variant="body2" color="textSecondary">Create a scene to be able to export it.</Typography>
          </Box>
        ) : (
          <Stack spacing={0} divider={<Divider />} sx={{ mt: 1 }}>
            {scenes.map((scene: MatterBridgeExposableScene) => (
              <Box
                key={scene.sceneId}
                data-testid={`matter-scene-${scene.sceneId}`}
                sx={{ py: 1.5, display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 2 }}
              >
                <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                  <Typography variant="body2" sx={{ fontWeight: 600 }}>{scene.name}</Typography>
                  {!scene.isEnabled && <Chip label="Disabled" size="small" variant="outlined" />}
                </Stack>
                <Switch
                  checked={scene.isExposed}
                  disabled={!canManage || exposureMutation.isPending}
                  slotProps={{ input: { 'aria-label': `Export scene ${scene.name}` } }}
                  onChange={(event) =>
                    exposureMutation.mutate({ id: scene.sceneId, isExposed: event.target.checked })
                  }
                />
              </Box>
            ))}
          </Stack>
        )}
      </CardContent>
    </Card>
  )
}
