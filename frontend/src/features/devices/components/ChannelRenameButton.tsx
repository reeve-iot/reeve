import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Link as RouterLink } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import IconButton from '@mui/material/IconButton'
import MuiLink from '@mui/material/Link'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import Tooltip from '@mui/material/Tooltip'
import EditIcon from '@mui/icons-material/Edit'
import { queryKeys } from '../../../lib/queryKeys'
import { useAuthStore } from '../../auth/authStore'
import { useDeviceCommandTarget } from '../commandTarget'

const MAX_NAME_LENGTH = 200

export function ChannelRenameButton({
  deviceId,
  channelKey,
  currentName,
  isFallback,
}: {
  deviceId: string
  channelKey: string
  currentName: string
  isFallback: boolean
}) {
  const canManage = useAuthStore((state) => state.user?.permissions.includes('devices.manage') ?? false)
  const [open, setOpen] = useState(false)
  if (!canManage) return null

  return (
    <>
      <Tooltip title="Rename this channel">
        <IconButton
          size="small"
          aria-label={`Rename ${currentName}`}
          data-testid="channel-rename-button"
          onClick={() => setOpen(true)}
          sx={{ p: 0.25, flexShrink: 0 }}
        >
          <EditIcon sx={{ fontSize: '1rem' }} />
        </IconButton>
      </Tooltip>
      {open ? (
        <ChannelRenameDialog
          deviceId={deviceId}
          channelKey={channelKey}
          initialName={isFallback ? '' : currentName}
          onClose={() => setOpen(false)}
        />
      ) : null}
    </>
  )
}

function ChannelRenameDialog({
  deviceId,
  channelKey,
  initialName,
  onClose,
}: {
  deviceId: string
  channelKey: string
  initialName: string
  onClose: () => void
}) {
  const queryClient = useQueryClient()
  const commands = useDeviceCommandTarget()
  const [name, setName] = useState(initialName)
  const [errorMessage, setErrorMessage] = useState<string | null>(null)
  const trimmed = name.trim()

  const renameMutation = useMutation({
    mutationFn: (label: string | null) => commands.renameChannel(deviceId, channelKey, label),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices })
      void queryClient.invalidateQueries({ queryKey: queryKeys.physicalDevices })
      void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
      onClose()
    },
    onError: (error) => setErrorMessage(error.message),
  })

  function submit(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    if (trimmed === initialName) return
    setErrorMessage(null)
    renameMutation.mutate(trimmed === '' ? null : trimmed)
  }

  return (
    <Dialog open onClose={renameMutation.isPending ? undefined : onClose} maxWidth="xs" fullWidth>
      <Stack component="form" onSubmit={submit}>
        <DialogTitle>Rename this channel</DialogTitle>
        <DialogContent>
          <TextField
            label="Channel name"
            value={name}
            onChange={(event) => setName(event.target.value)}
            slotProps={{ htmlInput: { maxLength: MAX_NAME_LENGTH } }}
            helperText={initialName === '' ? undefined : 'Clear the field to go back to the name the device reports.'}
            disabled={renameMutation.isPending}
            autoFocus
            fullWidth
            size="small"
            sx={{ mt: 1 }}
          />
          {commands.layer === 'physical' && commands.logicalDeviceId ? (
            <Typography variant="caption" color="textSecondary" component="p" sx={{ mt: 1 }}>
              Shown on this page only.{' '}
              <MuiLink component={RouterLink} to={`/app/logical-devices/${commands.logicalDeviceId}`} underline="always">
                Rename it on the logical device
              </MuiLink>{' '}
              to change it everywhere.
            </Typography>
          ) : null}
          {errorMessage ? (
            <Alert severity="error" role="alert" sx={{ mt: 2 }}>
              {errorMessage}
            </Alert>
          ) : null}
        </DialogContent>
        <DialogActions>
          <Button onClick={onClose} variant="outlined" disabled={renameMutation.isPending}>
            Cancel
          </Button>
          <Button type="submit" variant="contained" disabled={renameMutation.isPending || trimmed === initialName}>
            {renameMutation.isPending ? 'Saving…' : 'Save name'}
          </Button>
        </DialogActions>
      </Stack>
    </Dialog>
  )
}
