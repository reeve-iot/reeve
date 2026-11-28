import { useEffect, useId, useState } from 'react'
import { Link as RouterLink } from 'react-router-dom'
import {
  Alert as MuiAlert, Badge, Box, Button, Chip, CircularProgress, Dialog, DialogActions, DialogContent, DialogContentText,
  DialogTitle, Divider, IconButton, Link, Popover, Stack, Typography,
} from '@mui/material'
import NotificationsNoneIcon from '@mui/icons-material/NotificationsNone'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import type { Alert } from '../../contracts/alertContracts'
import { apiClient } from '../../lib/api'
import { subscribeToAdminHub } from '../../lib/adminHub'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'
import { SEVERITY_TONE, worstSeverity } from './severity'

const SYSTEM_PATH = '/app/system'

function useBubble() {
  const user = useAuthStore((state) => state.user)
  const queryClient = useQueryClient()
  const enabled = !!user
  const query = useQuery({ queryKey: queryKeys.alertsBubble, queryFn: ({ signal }) => apiClient.alerts.bubble(signal), enabled, retry: false })
  useEffect(() => {
    if (!enabled) return undefined
    const refresh = () => { void queryClient.invalidateQueries({ queryKey: queryKeys.alertsBubble }) }
    return subscribeToAdminHub(['AlertsChanged'], refresh, refresh)
  }, [queryClient, enabled])
  return query
}

function BubbleItem({ alert, onClose }: { alert: Alert; onClose: () => void }) {
  const queryClient = useQueryClient()
  const [confirming, setConfirming] = useState(false)
  const settle = () => Promise.all([
    queryClient.invalidateQueries({ queryKey: queryKeys.alertsAll }),
    queryClient.invalidateQueries({ queryKey: queryKeys.systemStatus }),
  ])
  const dismiss = useMutation({ mutationFn: () => apiClient.alerts.dismissFromBubble(alert.id), onSettled: settle })
  const silence = useMutation({ mutationFn: () => apiClient.alerts.silence(alert.id), onSettled: () => { setConfirming(false); return settle() } })
  const busy = dismiss.isPending || silence.isPending
  const failure = dismiss.error ?? silence.error
  return (
    <Stack spacing={0.75} sx={{ px: 2, py: 1.5 }} data-testid={`bubble-item-${alert.id}`}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start' }}>
        <Chip size="small" color={SEVERITY_TONE[alert.severity]} variant={alert.severity === 'Critical' ? 'filled' : 'outlined'} label={alert.severity} />
        <Typography variant="body2" sx={{ overflowWrap: 'anywhere' }}>{alert.message}</Typography>
      </Stack>
      <Box sx={{ display: 'flex', flexWrap: 'wrap', columnGap: 0.5, rowGap: 0.5, mx: -1, '& .MuiButton-root': { px: 1 } }}>
        <Button size="small" disabled={busy} onClick={() => dismiss.mutate()}>Dismiss for now</Button>
        {alert.canAct ? <Button size="small" color="inherit" disabled={busy} onClick={() => setConfirming(true)}>Dismiss forever</Button> : null}
        <Button size="small" component={RouterLink} to={`${SYSTEM_PATH}/alerts`} onClick={onClose}>Open</Button>
      </Box>
      {failure ? <MuiAlert severity="error">{failure.message}</MuiAlert> : null}
      <Dialog open={confirming} onClose={() => setConfirming(false)}>
        <DialogTitle>Dismiss forever?</DialogTitle>
        <DialogContent>
          <DialogContentText>
            This silences the alert for everyone, until someone removes the silence on the Alerts tab. It needs attention again only if it comes back at a higher severity.
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setConfirming(false)}>Cancel</Button>
          <Button color="error" disabled={silence.isPending} onClick={() => silence.mutate()}>Silence for everyone</Button>
        </DialogActions>
      </Dialog>
    </Stack>
  )
}

export function AlertBubble({ popoverAlign = 'right' }: { popoverAlign?: 'left' | 'right' } = {}) {
  const query = useBubble()
  const [anchor, setAnchor] = useState<HTMLElement | null>(null)
  const popoverId = useId()
  const items = query.data?.items ?? []
  const count = query.data?.total ?? 0
  const worst = worstSeverity(items.map((item) => item.severity))
  const close = () => setAnchor(null)
  return (
    <>
      <IconButton
        aria-label={count > 0 ? `Notifications, ${count} new` : 'Notifications'}
        aria-haspopup="dialog"
        aria-expanded={anchor !== null}
        aria-controls={anchor ? popoverId : undefined}
        onClick={(event) => setAnchor(event.currentTarget)}
        sx={{ minWidth: 44, minHeight: 44, color: 'inherit' }}
        data-testid="alert-bubble"
      >
        <Badge badgeContent={count} max={99} color={worst ? SEVERITY_TONE[worst] : 'error'} data-testid="alert-bubble-count">
          <NotificationsNoneIcon />
        </Badge>
      </IconButton>
      <Popover
        id={popoverId}
        open={anchor !== null}
        anchorEl={anchor}
        onClose={close}
        anchorOrigin={{ vertical: 'bottom', horizontal: popoverAlign }}
        transformOrigin={{ vertical: 'top', horizontal: popoverAlign }}
        slotProps={{ paper: { sx: { width: 380, maxWidth: 'calc(100vw - 32px)', maxHeight: '70vh', bgcolor: 'background.paper', border: 1, borderColor: 'divider' } } }}
      >
        <Box role="dialog" aria-label="Notifications">
          <Typography variant="subtitle2" component="h2" sx={{ px: 2, py: 1.5, fontWeight: 700 }}>New since you last signed in</Typography>
          <Divider />
          {query.isLoading ? (
            <Box sx={{ display: 'flex', justifyContent: 'center', p: 3 }}><CircularProgress size={24} aria-label="Loading notifications" /></Box>
          ) : query.error ? (
            <Stack spacing={1} sx={{ p: 2, alignItems: 'flex-start' }}>
              <MuiAlert severity="error" sx={{ width: '100%' }}>Notifications could not be loaded.</MuiAlert>
              <Button size="small" onClick={() => void query.refetch()}>Retry</Button>
            </Stack>
          ) : items.length === 0 ? (
            <Typography variant="body2" color="textSecondary" sx={{ p: 2 }}>Nothing new.</Typography>
          ) : (
            <Stack divider={<Divider flexItem />}>
              {items.map((alert) => <BubbleItem key={alert.id} alert={alert} onClose={close} />)}
            </Stack>
          )}
          <Divider />
          <Box sx={{ px: 2, py: 1.25 }}>
            <Link component={RouterLink} to={SYSTEM_PATH} variant="body2" onClick={close}>Open System status</Link>
          </Box>
        </Box>
      </Popover>
    </>
  )
}
