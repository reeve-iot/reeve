import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import IconButton from '@mui/material/IconButton'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import EditIcon from '@mui/icons-material/Edit'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { useCanRenameAreas } from '../useCanRenameAreas'

const MAX_NAME_LENGTH = 200

export function AreaRenameButton({
  logicalDeviceId,
  areaId,
  currentName,
  hasLabel,
  stale = false,
}: {
  logicalDeviceId: string
  areaId: string
  currentName: string
  hasLabel: boolean
  stale?: boolean
}) {
  const canManage = useCanRenameAreas()
  const [open, setOpen] = useState(false)
  if (!canManage || (stale && !hasLabel)) return null

  return (
    <>
      <Tooltip title={stale ? 'Clear this name' : 'Rename this area'}>
        <IconButton
          size="small"
          aria-label={stale ? `Clear the name of ${currentName}` : `Rename ${currentName}`}
          data-testid="area-rename-button"
          onClick={() => setOpen(true)}
          sx={{ p: 0.25, flexShrink: 0 }}
        >
          <EditIcon sx={{ fontSize: '1rem' }} />
        </IconButton>
      </Tooltip>
      {open ? (
        <AreaRenameDialog
          logicalDeviceId={logicalDeviceId}
          areaId={areaId}
          hasLabel={hasLabel}
          initialName={hasLabel ? currentName : ''}
          clearOnly={stale}
          onClose={() => setOpen(false)}
        />
      ) : null}
    </>
  )
}

export function AreaRenameDialog({
  logicalDeviceId,
  areaId,
  hasLabel,
  initialName,
  clearOnly = false,
  onClose,
}: {
  logicalDeviceId: string
  areaId: string
  hasLabel: boolean
  initialName: string
  clearOnly?: boolean
  onClose: () => void
}) {
  const queryClient = useQueryClient()
  const [name, setName] = useState(initialName)
  const [errorMessage, setErrorMessage] = useState<string | null>(null)
  const trimmed = name.trim()

  const renameMutation = useMutation({
    mutationFn: (label: string | null) => apiClient.devices.setAreaLabel(logicalDeviceId, areaId, label),
    onSuccess: (response) => {
      queryClient.setQueryData(queryKeys.deviceAreaLabels(logicalDeviceId), response)
      onClose()
    },
    onError: (error) => setErrorMessage(error.message),
  })

  function submit(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!clearOnly && trimmed === initialName) return
    setErrorMessage(null)
    renameMutation.mutate(clearOnly || trimmed === '' ? null : trimmed)
  }

  return (
    <Dialog open onClose={renameMutation.isPending ? undefined : onClose} maxWidth="xs" fullWidth>
      <Stack component="form" onSubmit={submit}>
        <DialogTitle>{clearOnly ? 'Clear this name' : 'Rename this area'}</DialogTitle>
        <DialogContent>
          <TextField
            label="Area name"
            value={name}
            onChange={(event) => setName(event.target.value)}
            slotProps={{ htmlInput: { maxLength: MAX_NAME_LENGTH } }}
            helperText={
              clearOnly
                ? 'The device no longer reports this area, so its name can only be cleared.'
                : hasLabel
                  ? 'Clear the field to go back to the name the device reports.'
                  : undefined
            }
            disabled={renameMutation.isPending || clearOnly}
            autoFocus
            fullWidth
            size="small"
            sx={{ mt: 1 }}
          />
          <Typography variant="caption" color="textSecondary" component="p" sx={{ mt: 1 }}>
            Shown wherever this device&apos;s areas are listed.
          </Typography>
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
          <Button type="submit" variant="contained" disabled={renameMutation.isPending || (!clearOnly && trimmed === initialName)}>
            {renameMutation.isPending ? 'Saving…' : clearOnly ? 'Clear name' : 'Save name'}
          </Button>
        </DialogActions>
      </Stack>
    </Dialog>
  )
}
