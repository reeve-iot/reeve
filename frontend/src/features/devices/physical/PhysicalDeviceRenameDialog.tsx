import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { PhysicalDeviceDetailResponse } from '../../../contracts/physicalDevices'

const MAX_FRIENDLY_NAME_LENGTH = 200

export function PhysicalDeviceRenameDialog({
  device,
  onClose,
}: {
  device: PhysicalDeviceDetailResponse
  onClose: () => void
}) {
  const queryClient = useQueryClient()
  const [name, setName] = useState(device.friendlyName ?? '')
  const [errorMessage, setErrorMessage] = useState<string | null>(null)

  const renameMutation = useMutation({
    mutationFn: (friendlyName: string | null) =>
      apiClient.physicalDevices.rename(device.deviceSourceId, friendlyName),
    onSuccess: (response) => {
      queryClient.setQueryData(queryKeys.physicalDevice(device.deviceSourceId), response)
      void queryClient.invalidateQueries({ queryKey: queryKeys.physicalDevices, exact: true })
      void queryClient.invalidateQueries({
        queryKey: queryKeys.logicalDevices.detail(device.logicalDeviceId),
        exact: true,
      })
      onClose()
    },
    onError: (error) => setErrorMessage(error.message),
  })

  const providerFallbackName = device.reportedName?.trim() || device.externalId

  function submit(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    setErrorMessage(null)
    const trimmed = name.trim()
    renameMutation.mutate(trimmed === '' ? null : trimmed)
  }

  return (
    <Dialog
      open
      onClose={renameMutation.isPending ? undefined : onClose}
      maxWidth="xs"
      fullWidth
    >
      <Stack component="form" onSubmit={submit}>
        <DialogTitle>Rename</DialogTitle>
        <DialogContent>
          <TextField
            label="Name"
            value={name}
            onChange={(event) => setName(event.target.value)}
            slotProps={{ htmlInput: { maxLength: MAX_FRIENDLY_NAME_LENGTH } }}
            helperText={`Clear the field to fall back to the name the provider reports (${providerFallbackName}).`}
            disabled={renameMutation.isPending}
            autoFocus
            fullWidth
            size="small"
          />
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
          <Button type="submit" variant="contained" disabled={renameMutation.isPending}>
            {renameMutation.isPending ? 'Saving…' : 'Save'}
          </Button>
        </DialogActions>
      </Stack>
    </Dialog>
  )
}
