import Button from '@mui/material/Button'

export function RetryButton({ onRetry }: { onRetry: () => unknown }) {
  return <Button color="inherit" size="small" onClick={() => void onRetry()}>Try again</Button>
}
