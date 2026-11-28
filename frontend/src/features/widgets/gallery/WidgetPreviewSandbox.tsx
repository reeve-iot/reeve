import { useEffect } from 'react'
import { useMutation } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Typography from '@mui/material/Typography'
import Alert from '@mui/material/Alert'
import { apiClient } from '../../../lib/api'

interface WidgetPreviewSandboxProps {
  repoId: string
  widgetId: string
  widgetName: string
}

export function WidgetPreviewSandbox({ repoId, widgetId, widgetName }: WidgetPreviewSandboxProps) {
  const createSession = useMutation({
    mutationFn: () => apiClient.widgets.createPreviewSession(repoId, widgetId),
  })

  useEffect(() => {
    createSession.mutate()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  useEffect(() => {
    const sessionId = createSession.data?.sessionId
    return () => {
      if (sessionId) {
        void apiClient.widgets.endPreviewSession(sessionId).catch(() => {})
      }
    }
  }, [createSession.data?.sessionId])

  if (createSession.isPending) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: 300 }}>
        <CircularProgress />
      </Box>
    )
  }

  if (createSession.isError || !createSession.data) {
    return (
      <Alert severity="error" sx={{ m: 2 }}>
        Failed to start preview session. Please try again.
      </Alert>
    )
  }

  const session = createSession.data
  const runtimeUrl = `/api/widgets/installed/${session.sessionId}/runtime.html?previewMode=true`

  return (
    <Box sx={{ position: 'relative', width: '100%', height: 400 }}>
      <Box
        sx={{
          position: 'absolute',
          top: 8,
          right: 8,
          zIndex: 10,
          pointerEvents: 'none',
        }}
      >
        <Chip
          label="Preview"
          size="small"
          color="info"
          sx={{ opacity: 0.9, fontWeight: 700, fontSize: '0.7rem' }}
        />
      </Box>

      <Box sx={{ px: 1, py: 0.5, bgcolor: 'background.paper', borderBottom: 1, borderColor: 'divider' }}>
        <Typography variant="caption" color="textSecondary">
          Previewing: {widgetName}
        </Typography>
      </Box>

      <iframe
        src={runtimeUrl}
        sandbox="allow-scripts"
        style={{
          width: '100%',
          height: 360,
          border: 'none',
          display: 'block',
        }}
        title={`Preview: ${widgetName}`}
        data-testid="widget-preview-iframe"
        data-preview-mode="true"
        data-session-id={session.sessionId}
      />
    </Box>
  )
}
