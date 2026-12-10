import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import Paper from '@mui/material/Paper'
import Typography from '@mui/material/Typography'
import type { ReactNode } from 'react'

interface SurfaceMessageProps {
  title: string
  description?: string
  action?: ReactNode
}

interface FullPageMessageProps extends SurfaceMessageProps {
  showSpinner?: boolean
}

export function FullPageMessage({ title, description, action, showSpinner }: FullPageMessageProps) {
  return (
    <Box
      sx={{
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        minHeight: '100dvh',
        bgcolor: 'background.default',
        p: { xs: 2, sm: 3 },
      }}
    >
      <Paper elevation={2} sx={{ p: 4, maxWidth: 480, width: '100%', textAlign: 'center', borderRadius: 2 }}>
        {showSpinner && (
          <Box sx={{ display: 'flex', justifyContent: 'center', mb: 3 }}>
            <CircularProgress size={40} />
          </Box>
        )}
        <Typography component="h1" variant="h5" sx={{ fontWeight: 600 }} gutterBottom>
          {title}
        </Typography>
        {description ? (
          <Typography variant="body2" color="textSecondary">
            {description}
          </Typography>
        ) : null}
        {action ? <Box sx={{ mt: 3 }}>{action}</Box> : null}
      </Paper>
    </Box>
  )
}

export function ErrorState({ title, description, action }: SurfaceMessageProps) {
  return (
    <Alert
      severity="error"
      action={action ?? undefined}
      sx={{ borderRadius: 2 }}
    >
      <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>
        {title}
      </Typography>
      {description ? (
        <Typography variant="body2" sx={{ mt: 0.5 }}>
          {description}
        </Typography>
      ) : null}
    </Alert>
  )
}
