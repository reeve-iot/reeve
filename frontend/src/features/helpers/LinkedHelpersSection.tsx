import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import AddIcon from '@mui/icons-material/Add'
import DeleteOutlineIcon from '@mui/icons-material/Delete'
import EditOutlinedIcon from '@mui/icons-material/Edit'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryKeys } from '../../lib/queryKeys'
import {
  type CreateHelperRequest,
  formatHelperValueForDisplay,
  type Helper,
  type UpdateHelperRequest,
} from '../../contracts/helperContracts'
import { HelperFormDialog } from './HelperFormDialog'
import { helperQueryOptions, useHelperRealtime } from './helperRealtime'

interface Props {
  deviceId: string
  deviceName: string
}

export function LinkedHelpersSection({ deviceId, deviceName }: Props) {
  const queryClient = useQueryClient()
  useHelperRealtime()

  const helpersQuery = useQuery({
    queryKey: queryKeys.helpers(deviceId),
    ...helperQueryOptions,
    queryFn: ({ signal }) => apiClient.helpers.list(deviceId, signal),
  })

  const [createOpen, setCreateOpen] = useState(false)
  const [editTarget, setEditTarget] = useState<Helper | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<Helper | null>(null)
  const [mutationError, setMutationError] = useState<string | null>(null)

  const handleMutationError = (error: Error) => setMutationError(error.message)

  const createMutation = useMutation({
    mutationFn: (payload: CreateHelperRequest) => apiClient.helpers.create(payload),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.helpersAll })
      setCreateOpen(false)
      setMutationError(null)
    },
    onError: handleMutationError,
  })

  const updateMutation = useMutation({
    mutationFn: ({ id, payload }: { id: string; payload: UpdateHelperRequest }) =>
      apiClient.helpers.update(id, payload),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.helpersAll })
      setEditTarget(null)
      setMutationError(null)
    },
    onError: handleMutationError,
  })

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.helpers.delete(id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.helpersAll })
      setDeleteTarget(null)
      setMutationError(null)
    },
    onError: handleMutationError,
  })

  const helpers = helpersQuery.data ?? []

  const isForbidden = helpersQuery.error instanceof ApiError && helpersQuery.error.status === 403
  if (isForbidden) {
    return null
  }

  return (
    <Paper elevation={1} sx={{ p: 3 }}>
      <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', mb: 2 }}>
        <Typography variant="h6">Linked helpers ({helpers.length})</Typography>
        <Button variant="outlined" size="small" startIcon={<AddIcon />} onClick={() => setCreateOpen(true)}>
          Add helper
        </Button>
      </Box>

      {helpersQuery.error ? <Alert severity="error" sx={{ mb: 2 }}>{helpersQuery.error.message}</Alert> : null}

      {helpers.length === 0 && !helpersQuery.isLoading ? (
        <Typography variant="body2" color="textSecondary">
          No helpers attached. Add a Boolean / Number / Counter helper to track state alongside this device.
        </Typography>
      ) : null}

      <Stack spacing={1}>
        {helpers.map((helper) => (
          <Box
            key={helper.id}
            sx={{
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              border: 1,
              borderColor: 'divider',
              borderRadius: 1,
              p: 1.5,
              gap: 1,
            }}
            data-testid={`linked-helper-row-${helper.name}`}
          >
            <Box sx={{ minWidth: 0 }}>
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>{helper.displayName}</Typography>
                <Chip label={helper.type} size="small" color="primary" variant="outlined" />
              </Stack>
              <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                <code>{helper.name}</code> · value <strong>{formatHelperValueForDisplay(helper.valueJson)}</strong>
              </Typography>
            </Box>
            <Box sx={{ display: 'flex', gap: 0.5 }}>
              <Button size="small" startIcon={<EditOutlinedIcon />} onClick={() => setEditTarget(helper)}>
                Edit
              </Button>
              <IconButton color="error" aria-label={`Delete ${helper.name}`} onClick={() => setDeleteTarget(helper)}>
                <DeleteOutlineIcon />
              </IconButton>
            </Box>
          </Box>
        ))}
      </Stack>

      <HelperFormDialog
        open={createOpen}
        mode="create"
        scopedDeviceId={deviceId}
        scopedDeviceName={deviceName}
        isPending={createMutation.isPending}
        errorMessage={mutationError}
        onClose={() => { setCreateOpen(false); setMutationError(null) }}
        onSubmitCreate={(payload) => createMutation.mutate(payload)}
        onSubmitUpdate={() => undefined}
      />

      <HelperFormDialog
        open={editTarget !== null}
        mode="edit"
        initial={editTarget}
        scopedDeviceId={deviceId}
        scopedDeviceName={deviceName}
        isPending={updateMutation.isPending}
        errorMessage={mutationError}
        onClose={() => { setEditTarget(null); setMutationError(null) }}
        onSubmitCreate={() => undefined}
        onSubmitUpdate={(payload) => editTarget && updateMutation.mutate({ id: editTarget.id, payload })}
      />

      <Dialog open={deleteTarget !== null} onClose={() => setDeleteTarget(null)}>
        <DialogTitle>Delete helper</DialogTitle>
        <DialogContent>
          <Typography variant="body2" color="textSecondary">
            Remove helper <strong>{deleteTarget?.displayName}</strong>?
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDeleteTarget(null)} disabled={deleteMutation.isPending}>Cancel</Button>
          <Button color="error" variant="contained" onClick={() => deleteTarget && deleteMutation.mutate(deleteTarget.id)} disabled={deleteMutation.isPending}>
            Delete
          </Button>
        </DialogActions>
      </Dialog>
    </Paper>
  )
}
