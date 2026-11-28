import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Divider from '@mui/material/Divider'
import LinearProgress from '@mui/material/LinearProgress'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import { errorMessage } from './deploymentErrors'
import { parseQuantity } from './parseQuantity'
import { isResizeInFlight, volumesPollInterval } from './volumesPoll'
import type {
  WorkloadVolumeStatus,
  WorkloadVolumeResizeState,
} from '../../../contracts/generated/workloads'

export function WorkloadVolumesPanel({ id, canManage, reconciles }: { id: string; canManage: boolean; reconciles: boolean }) {
  const query = useQuery({
    queryKey: workloadQueryKeys.volumes(id),
    queryFn: ({ signal }) => apiClient.workloads.volumes(id, signal),
    refetchInterval: (q) => volumesPollInterval(q.state.data?.volumes ?? [], reconciles),
  })

  if (query.isLoading) {
    return (
      <Box data-testid={`workload-volumes-loading-${id}`}>
        <CircularProgress size={16} />
      </Box>
    )
  }

  if (query.isError || !query.data) {
    return (
      <Alert severity="error" data-testid={`workload-volumes-error-${id}`}>
        {query.error?.message ?? 'Could not load volume status.'}
      </Alert>
    )
  }

  const data = query.data

  if (!data.providerAvailable) {
    if (!data.message) return null
    return (
      <Box data-testid={`workload-volumes-unavailable-${id}`}>
        <Typography variant="subtitle2" color="textSecondary" gutterBottom>
          Volumes
        </Typography>
        <Typography variant="body2" color="textSecondary">
          {data.message}
        </Typography>
      </Box>
    )
  }

  if (data.volumes.length === 0) return null

  return (
    <Box data-testid={`workload-volumes-panel-${id}`}>
      <Typography variant="subtitle2" color="textSecondary" gutterBottom>
        Volumes
      </Typography>
      <Stack spacing={1.5}>
        {data.volumes.map((v, index) => (
          <Box key={v.volumeId}>
            {index > 0 ? <Divider sx={{ mb: 1.5 }} /> : null}
            <VolumeRow id={id} volume={v} canManage={canManage} />
          </Box>
        ))}
      </Stack>
    </Box>
  )
}

function VolumeRow({
  id,
  volume,
  canManage,
}: {
  id: string
  volume: WorkloadVolumeStatus
  canManage: boolean
}) {
  const queryClient = useQueryClient()
  const [size, setSize] = useState('')
  const [error, setError] = useState<string | null>(null)

  const mutation = useMutation({
    mutationFn: (nextSize: string) => apiClient.workloads.resizeVolume(id, volume.volumeId, { size: nextSize }),
    onSuccess: () => {
      setError(null)
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.volumes(id) })
    },
    onError: (err) => {
      setError(errorMessage(err, 'The resize request was rejected.'))
    },
  })

  const current = volume.requestedSize ?? volume.actualCapacity ?? null
  const className = volume.storageClassName

  function submit() {
    const trimmed = size.trim()
    const parsed = parseQuantity(trimmed)
    if (parsed === null) {
      setError('Enter a valid Kubernetes storage quantity, e.g. 10Gi.')
      return
    }
    const currentBytes = current ? parseQuantity(current) : null
    if (currentBytes !== null && parsed <= currentBytes) {
      setError(`New size must be larger than the current ${current} (resize is upward-only).`)
      return
    }
    setError(null)
    mutation.mutate(trimmed)
  }

  return (
    <Box data-testid={`workload-volume-${volume.volumeId}`}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }} useFlexGap>
        <Typography variant="body2" sx={{ fontWeight: 600 }}>
          {volume.volumeId}
        </Typography>
        <Typography variant="caption" color="textSecondary">
          {volume.mountPath}
        </Typography>
        <Chip
          size="small"
          variant="outlined"
          data-testid={`workload-volume-class-badge-${volume.volumeId}`}
          label={`Class: ${className ?? 'cluster default'}`}
        />
      </Stack>

      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.25 }}>
        Requested {volume.requestedSize ?? 'unknown'} · Capacity{' '}
        {volume.actualCapacity ?? 'unknown'}
      </Typography>

      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
        created with class {className ?? 'cluster default'}; new setting applies to future volumes
      </Typography>

      <ResizeStateIndicator volume={volume} />

      {canManage ? (
        <Box sx={{ mt: 1 }}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start', flexWrap: 'wrap' }} useFlexGap>
            <TextField
              size="small"
              label="New size"
              placeholder={current ?? '10Gi'}
              value={size}
              onChange={(e) => setSize(e.target.value)}
              disabled={mutation.isPending}
              slotProps={{ htmlInput: { 'data-testid': `workload-volume-resize-input-${volume.volumeId}` } }}
              sx={{ maxWidth: 160 }}
            />
            <Button
              size="small"
              variant="outlined"
              onClick={submit}
              disabled={mutation.isPending || size.trim().length === 0}
              data-testid={`workload-volume-resize-submit-${volume.volumeId}`}
              sx={{ mt: 0.5 }}
            >
              {mutation.isPending ? 'Requesting…' : 'Resize'}
            </Button>
          </Stack>
          {error ? (
            <Alert
              severity="error"
              sx={{ mt: 1 }}
              data-testid={`workload-volume-resize-error-${volume.volumeId}`}
            >
              {error}
            </Alert>
          ) : null}
        </Box>
      ) : null}
    </Box>
  )
}

const MISSING_CLAIM_MESSAGE =
  "This volume's claim does not exist on the cluster. Reeve creates a new, empty one on its next reconcile pass "
  + 'unless the workload is paused, observe-only or managed outside Reeve.'

function ResizeStateIndicator({ volume }: { volume: WorkloadVolumeStatus }) {
  const { resizeState, resizeMessage } = volume

  let text: string
  switch (resizeState) {
    case 'unknown':
      text = "Resize status unavailable — can't confirm (check RBAC / cluster access)."
      break
    case 'missing':
      text = MISSING_CLAIM_MESSAGE
      break
    case 'resizing':
      text = resizeMessage ? `Resizing… ${resizeMessage}` : 'Resizing… the controller is expanding the volume.'
      break
    case 'fileSystemResizePending':
      text = resizeMessage
        ? `Filesystem resize pending… ${resizeMessage}`
        : 'Filesystem resize pending… the node will expand the filesystem.'
      break
    case 'resizeRequested':
      text = resizeMessage
        ? `Resize requested… ${resizeMessage}`
        : 'Resize requested… the new size has not been applied yet (pending, or the StorageClass may not allow expansion).'
      break
    case 'stable':
    default:
      text = 'No resize in progress.'
      break
  }

  const inFlight = isResizeInFlight(resizeState)
  const requested = resizeState === 'resizeRequested'

  return (
    <Box sx={{ mt: 0.5 }} data-testid={`workload-volume-resize-state-${volume.volumeId}`}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }} useFlexGap>
        <Chip
          size="small"
          variant="outlined"
          color={resizeState === 'missing' ? 'error' : resizeState === 'unknown' || requested ? 'warning' : inFlight ? 'info' : 'default'}
          label={resizeStateLabel(resizeState)}
        />
        <Typography variant="caption" color="textSecondary">
          {text}
        </Typography>
      </Stack>
      {inFlight ? <LinearProgress sx={{ mt: 0.5 }} /> : null}
    </Box>
  )
}

function resizeStateLabel(state: WorkloadVolumeResizeState): string {
  switch (state) {
    case 'unknown':
      return 'Unknown'
    case 'resizing':
      return 'Resizing'
    case 'fileSystemResizePending':
      return 'FS resize pending'
    case 'resizeRequested':
      return 'Resize requested'
    case 'missing':
      return 'Claim missing'
    case 'stable':
    default:
      return 'Stable'
  }
}
