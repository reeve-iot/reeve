import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import type { WidgetSdkRefusal } from './widgetSdk'

export function WidgetSdkAlert({ refusal }: { refusal: WidgetSdkRefusal }) {
  return (
    <Alert severity="error">
      <AlertTitle>{refusal.label}</AlertTitle>
      {refusal.message}
    </Alert>
  )
}
