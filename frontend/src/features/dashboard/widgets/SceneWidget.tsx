import { useState } from 'react'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Typography from '@mui/material/Typography'
import Alert from '@mui/material/Alert'
import Snackbar from '@mui/material/Snackbar'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import type { SceneWidget as SceneWidgetType } from '../types'
import { useHasAnyPermission } from '../../auth/authStore'
import { describeSceneActivation } from '../../scenes/sceneActivationNotice'

interface SceneWidgetProps {
  widget: SceneWidgetType
}

export function SceneWidget({ widget }: SceneWidgetProps) {
  const [snackbar, setSnackbar] = useState<{ open: boolean; message: string; severity: 'success' | 'error' | 'warning' }>({
    open: false,
    message: '',
    severity: 'success',
  })

  const canUseScenes = useHasAnyPermission('scenes.control', 'scenes.manage')

  const { data: scenes, isLoading } = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: ({ signal }) => apiClient.scenes.list(signal),
    enabled: canUseScenes,
  })

  const queryClient = useQueryClient()

  const { mutate: applyScene, isPending } = useMutation({
    mutationFn: () => apiClient.scenes.activate(widget.sceneId),
    onSuccess: (result) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, exact: true, refetchType: 'none' })
      setSnackbar({ open: true, ...describeSceneActivation(result, 'operator') })
    },
    onError: (error: unknown) => {
      const message = error instanceof Error ? error.message : String(error)
      setSnackbar({ open: true, message: `Failed to activate scene: ${message}`, severity: 'error' })
    },
  })

  if (!canUseScenes) return null

  if (isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', minHeight: 80 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  const scene = scenes?.find((s) => s.id === widget.sceneId)

  if (!scene) {
    return (
      <Box sx={{ p: 2, textAlign: 'center' }}>
        <Alert severity="error">Scene not found</Alert>
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
          ID: {widget.sceneId}
        </Typography>
      </Box>
    )
  }

  return (
    <Box
      sx={{
        display: 'flex',
        flexDirection: 'column',
        justifyContent: 'center',
        alignItems: 'center',
        height: '100%',
        minHeight: 80,
        gap: 1,
      }}
    >
      <Button
        variant="contained"
        color="primary"
        size="large"
        onClick={() => applyScene()}
        disabled={isPending}
        sx={{
          textTransform: 'none',
          fontSize: '1rem',
          py: 1.5,
          px: 3,
        }}
      >
        {isPending ? <CircularProgress size={20} /> : scene.name}
      </Button>

      <Snackbar
        open={snackbar.open}
        autoHideDuration={4000}
        onClose={() => setSnackbar((s) => ({ ...s, open: false }))}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert
          onClose={() => setSnackbar((s) => ({ ...s, open: false }))}
          severity={snackbar.severity}
          variant="filled"
        >
          {snackbar.message}
        </Alert>
      </Snackbar>
    </Box>
  )
}
