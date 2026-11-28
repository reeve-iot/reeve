import Alert from '@mui/material/Alert'
import type { SceneActivationNotice } from './sceneActivationNotice'

export function SceneActivationStatus({ notice }: { notice: SceneActivationNotice }) {
  return (
    <Alert severity={notice.severity} role="status" data-testid="scene-activation-status" sx={{ mt: 1.5, py: 0 }}>
      {notice.message}
    </Alert>
  )
}
