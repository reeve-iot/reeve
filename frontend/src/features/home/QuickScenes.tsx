import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Snackbar from '@mui/material/Snackbar'
import { useMutation, useQuery } from '@tanstack/react-query'
import { useState } from 'react'

import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { useHasAnyPermission } from '../auth/authStore'
import { describeSceneActivation } from '../scenes/sceneActivationNotice'

const MAX_SCENES = 4

export function QuickScenes() {
  const canUseScenes = useHasAnyPermission('scenes.control', 'scenes.manage')
  const scenesQuery = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: ({ signal }) => apiClient.scenes.list(signal),
    retry: false,
    enabled: canUseScenes,
  })
  const [activatingId, setActivatingId] = useState<string | null>(null)
  const [notice, setNotice] = useState<{ message: string; severity: 'success' | 'warning' | 'error' } | null>(null)
  const activate = useMutation({
    mutationFn: (sceneId: string) => apiClient.scenes.activate(sceneId),
    onSuccess: (result) => setNotice(describeSceneActivation(result, 'resident')),
    onError: () => setNotice({ message: 'Scene could not be activated', severity: 'error' }),
    onSettled: () => {
      setActivatingId(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.scenes })
    },
  })

  const scenes = (scenesQuery.data ?? []).filter((scene) => scene.isEnabled).slice(0, MAX_SCENES)
  if (scenes.length === 0) return null

  return (
    <>
      <Box role="group" aria-label="Quick scenes" sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }}>
        {scenes.map((scene) => (
          <Button
            key={scene.id}
            variant="outlined"
            color="inherit"
            disabled={activatingId === scene.id}
            onClick={() => {
              setActivatingId(scene.id)
              activate.mutate(scene.id)
            }}
            sx={(theme) => ({
              minHeight: 44,
              px: 2,
              borderRadius: theme.reeve.radius.round,
              borderColor: 'divider',
              bgcolor: 'background.paper',
              fontWeight: 600,
              textTransform: 'none',
            })}
          >
            {scene.name}
          </Button>
        ))}
      </Box>
      <Snackbar
        open={notice !== null}
        autoHideDuration={4000}
        onClose={() => setNotice(null)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert onClose={() => setNotice(null)} severity={notice?.severity ?? 'success'} variant="filled">
          {notice?.message ?? ''}
        </Alert>
      </Snackbar>
    </>
  )
}
