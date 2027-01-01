import { useState } from 'react'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Typography from '@mui/material/Typography'
import Alert from '@mui/material/Alert'
import Snackbar from '@mui/material/Snackbar'
import type { SceneWidget as SceneWidgetType } from '../types'
import { describeSceneActivation } from '../../scenes/sceneActivationNotice'
import { useAct } from '../../widget-sdk/react/useAct'
import { useWatch } from '../../widget-sdk/react/useWatch'

interface SceneWidgetProps {
  widget: SceneWidgetType
}

export function SceneWidget({ widget }: SceneWidgetProps) {
  const [snackbar, setSnackbar] = useState<{ open: boolean; message: string; severity: 'success' | 'error' | 'warning' }>({
    open: false,
    message: '',
    severity: 'success',
  })

  const scenes = useWatch({ kind: 'scenes' })
  const { act, isPending, error } = useAct({ onError: 'inline' })

  const [reportedError, setReportedError] = useState<Error | null>(null)
  if (error !== reportedError) {
    setReportedError(error)
    if (error) setSnackbar({ open: true, message: `Failed to activate scene: ${error.message}`, severity: 'error' })
  }

  const applyScene = () =>
    act(
      { kind: 'activateScene', sceneId: widget.sceneId },
      { onSuccess: (result) => setSnackbar({ open: true, ...describeSceneActivation(result, 'operator') }) },
    )

  if (scenes.status === 'missing') return null

  if (scenes.status === 'loading') {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', minHeight: 80 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  const scene = scenes.status === 'ready' ? scenes.value.find((s) => s.id === widget.sceneId) : undefined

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
        onClick={applyScene}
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
