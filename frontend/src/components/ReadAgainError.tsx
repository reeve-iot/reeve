import Alert from '@mui/material/Alert'
import { RetryButton } from './RetryButton'

export function ReadAgainError({ error, onRetry }: { error: Error | null; onRetry: () => unknown }) {
  if (!error) return null
  return (
    <Alert severity="error" sx={{ mb: 2 }} action={<RetryButton onRetry={onRetry} />}>
      {error.message}
    </Alert>
  )
}
