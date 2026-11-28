import { Alert, Button } from '@mui/material'

export function LoadFailure({ what, error, onRetry }: { what: string; error: Error; onRetry: () => void }) {
  return (
    <Alert severity="error" action={<Button color="inherit" size="small" onClick={onRetry}>Retry</Button>}>
      {what} could not be loaded: {error.message}
    </Alert>
  )
}
