import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'

interface RemovedTargetNoticeProps {
  message: string
  onRemove?: () => void
}

export function RemovedTargetNotice({ message, onRemove }: RemovedTargetNoticeProps) {
  return (
    <Alert
      severity="warning"
      data-testid="widget-target-removed"
      sx={{ borderRadius: 0, py: 0 }}
      action={onRemove ? <Button color="inherit" size="small" onClick={onRemove}>Remove widget</Button> : undefined}
    >
      {message}
    </Alert>
  )
}
