import Alert, { type AlertProps } from '@mui/material/Alert'
import Typography from '@mui/material/Typography'
import type { AutomationNotification } from '../devices/useDeviceRealtimeSync'
import { CameraEventMedia } from '../devices/camera/CameraEventMedia'
import { Timestamp } from '../../lib/Timestamp'

function alertSeverity(level: AutomationNotification['level']): 'success' | 'warning' | 'error' | 'info' {
  if (level === 'success') return 'success'
  if (level === 'warning') return 'warning'
  if (level === 'error') return 'error'
  return 'info'
}

interface NotificationAlertProps extends Omit<AlertProps, 'severity' | 'children'> {
  notification: Omit<AutomationNotification, 'timestamp'>
  sentAt?: string
}

export function NotificationAlert({ notification, sentAt, ...alertProps }: NotificationAlertProps) {
  return (
    <Alert severity={alertSeverity(notification.level)} {...alertProps}>
      {notification.title ? (
        <strong>{notification.title}: </strong>
      ) : null}
      {notification.message}
      {sentAt ? (
        <Typography variant="caption" component="div">
          <Timestamp value={sentAt} variant="absolute" />
        </Typography>
      ) : null}
      {notification.cameraMedia ? (
        <CameraEventMedia media={notification.cameraMedia} />
      ) : null}
    </Alert>
  )
}
