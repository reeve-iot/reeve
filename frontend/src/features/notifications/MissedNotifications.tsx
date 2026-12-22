import { useState } from 'react'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import List from '@mui/material/List'
import ListItem from '@mui/material/ListItem'
import Snackbar from '@mui/material/Snackbar'
import Typography from '@mui/material/Typography'
import type { UserNotificationResponse } from '../../contracts/generated/automations'
import { pluralize } from '../../lib/plural'
import { Timestamp } from '../../lib/Timestamp'
import { BELOW_OVERLAYS_TOAST_SX } from '../../lib/toastLayer'
import { CameraEventMedia } from '../devices/camera/CameraEventMedia'
import { NotificationAlert } from './NotificationAlert'
import { useMissedNotifications } from './useMissedNotifications'

export function MissedNotifications({ liveToastShown }: { liveToastShown: boolean }) {
  const { missed, dismiss } = useMissedNotifications()
  const [listed, setListed] = useState<UserNotificationResponse[]>([])
  const [listOpen, setListOpen] = useState(false)

  function showList() {
    setListed(missed.toReversed())
    setListOpen(true)
    dismiss()
  }

  function renderToast() {
    if (missed.length === 0) return undefined
    if (missed.length === 1) {
      return <NotificationAlert notification={missed[0]} sentAt={missed[0].createdAtUtc} onClose={dismiss} />
    }
    return (
      <Alert
        severity="info"
        action={
          <>
            <Button color="inherit" size="small" onClick={showList}>Show</Button>
            <Button color="inherit" size="small" onClick={dismiss}>Dismiss</Button>
          </>
        }
      >
        You missed {pluralize(missed.length, 'message')}
      </Alert>
    )
  }

  return (
    <>
      <Snackbar
        open={missed.length > 0 && !liveToastShown}
        onClose={(_, reason) => {
          if (reason === 'escapeKeyDown') dismiss()
        }}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'right' }}
        sx={BELOW_OVERLAYS_TOAST_SX}
      >
        {renderToast()}
      </Snackbar>
      <Dialog
        open={listOpen}
        onClose={() => setListOpen(false)}
        fullWidth
        maxWidth="sm"
        aria-labelledby="missed-messages-title"
      >
        <DialogTitle id="missed-messages-title">Messages you missed</DialogTitle>
        <DialogContent dividers>
          <List disablePadding>
            {listed.map((notification) => (
              <ListItem key={notification.id} disableGutters sx={{ display: 'block' }}>
                <Typography variant="caption" color="textSecondary" component="div">
                  <Timestamp value={notification.createdAtUtc} variant="absolute" />
                </Typography>
                <Typography variant="subtitle2" component="h3">{notification.title}</Typography>
                <Typography variant="body2">{notification.message}</Typography>
                {notification.cameraMedia ? <CameraEventMedia media={notification.cameraMedia} /> : null}
              </ListItem>
            ))}
          </List>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setListOpen(false)}>Close</Button>
        </DialogActions>
      </Dialog>
    </>
  )
}
