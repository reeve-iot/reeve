import { useEffect, useRef, useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import { UPDATE_IN_PROGRESS_MESSAGE, asCommandConflict, errorMessage } from './deploymentErrors'
import type { WorkloadResourceValues } from '../../../contracts/generated/workloads'
import { RESOURCE_AXES, RESOURCE_AXIS_LABELS, validateResourceAxis } from './resourceQuantity'
import type { ResourceAxis } from './resourceQuantity'
import { useSeedQuery } from '../../../lib/useSeedQuery'
import { RetryButton } from '../../../components/RetryButton'

type Draft = Record<ResourceAxis, string>

function draftFrom(overrides: WorkloadResourceValues): Draft {
  return {
    requestsCpu: overrides.requestsCpu ?? '',
    requestsMemory: overrides.requestsMemory ?? '',
    limitsCpu: overrides.limitsCpu ?? '',
    limitsMemory: overrides.limitsMemory ?? '',
  }
}

export function WorkloadResourceLimitsPanel({ id, canManage }: { id: string; canManage: boolean }) {
  const queryClient = useQueryClient()
  const query = useSeedQuery({
    queryKey: workloadQueryKeys.resources(id),
    queryFn: ({ signal }) => apiClient.workloads.resources(id, signal),
  })

  const [draft, setDraft] = useState<Draft | null>(null)
  const [error, setError] = useState<string | null>(null)

  const seededFrom = useRef<string | null>(null)
  const overrides = query.data?.overrides
  useEffect(() => {
    if (!overrides) return
    if (seededFrom.current === id) return
    seededFrom.current = id
    setDraft(draftFrom(overrides))
  }, [id, overrides])

  const mutation = useMutation({
    mutationFn: (body: Record<ResourceAxis, string | null>) => apiClient.workloads.setResources(id, body),
    onSuccess: (saved) => {
      setError(null)
      seededFrom.current = null
      queryClient.setQueryData(workloadQueryKeys.resources(id), saved)
    },
    onError: (err) => setError(
      asCommandConflict(err) ? UPDATE_IN_PROGRESS_MESSAGE : errorMessage(err, 'Could not save the resource limits.')),
  })

  if (query.isLoading) {
    return (
      <Box data-testid={`workload-resources-loading-${id}`}>
        <CircularProgress size={16} />
      </Box>
    )
  }

  if (query.isError || !query.data) {
    return (
      <Alert severity="error" data-testid={`workload-resources-error-load-${id}`} action={<RetryButton onRetry={query.refetch} />}>
        {query.error?.message ?? 'Could not load the resource limits.'}
      </Alert>
    )
  }

  const data = query.data
  const current = draft ?? draftFrom(data.overrides)
  const visibleAxes = RESOURCE_AXES.filter(
    (axis) => axis !== 'requestsCpu' || data.requestsCpuApplicable || Boolean(current.requestsCpu))

  const submit = () => {
    const firstError = visibleAxes
      .map((axis) => validateResourceAxis(axis, current[axis]))
      .find((message) => message !== null)
    if (firstError) {
      setError(firstError)
      return
    }

    setError(null)
    mutation.mutate({
      requestsCpu: nullIfBlank(current.requestsCpu),
      requestsMemory: nullIfBlank(current.requestsMemory),
      limitsCpu: nullIfBlank(current.limitsCpu),
      limitsMemory: nullIfBlank(current.limitsMemory),
    })
  }

  return (
    <Box data-testid={`workload-resources-panel-${id}`}>
      <Typography variant="subtitle2" color="textSecondary" gutterBottom>
        CPU and memory
      </Typography>

      <Stack spacing={1.5}>
        {visibleAxes.map((axis) => (
          <AxisRow
            key={axis}
            id={id}
            axis={axis}
            value={current[axis]}
            declared={data.declared[axis]}
            overridden={data.overrides[axis] !== null}
            canManage={canManage}
            onChange={(next) => setDraft({ ...current, [axis]: next })}
            onClear={() => setDraft({ ...current, [axis]: '' })}
          />
        ))}
      </Stack>

      {error ? (
        <Alert severity="error" sx={{ mt: 1.5 }} data-testid={`workload-resources-error-${id}`}>
          {error}
        </Alert>
      ) : null}

      {canManage ? (
        <Box sx={{ mt: 1.5 }}>
          <Typography
            variant="caption"
            color="textSecondary"
            sx={{ display: 'block' }}
            data-testid={`workload-resources-recreate-note-${id}`}
          >
            Saving recreates the workload — it will be briefly unavailable.
          </Typography>
          <Button
            size="small"
            variant="outlined"
            sx={{ mt: 0.5 }}
            disabled={mutation.isPending}
            onClick={submit}
            data-testid={`workload-resources-save-${id}`}
          >
            Save
          </Button>
        </Box>
      ) : null}
    </Box>
  )
}

function nullIfBlank(value: string): string | null {
  const trimmed = value.trim()
  return trimmed === '' ? null : trimmed
}

function AxisRow({
  id,
  axis,
  value,
  declared,
  overridden,
  canManage,
  onChange,
  onClear,
}: {
  id: string
  axis: ResourceAxis
  value: string
  declared: string | null
  overridden: boolean
  canManage: boolean
  onChange: (next: string) => void
  onClear: () => void
}) {
  const fieldError = validateResourceAxis(axis, value)

  return (
    <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start' }}>
      <TextField
        size="small"
        label={RESOURCE_AXIS_LABELS[axis]}
        value={value}
        placeholder={declared ?? 'unset'}
        disabled={!canManage}
        error={fieldError !== null}
        helperText={fieldError ?? undefined}
        onChange={(e) => onChange(e.target.value)}
        slotProps={{ htmlInput: { 'data-testid': `workload-resources-field-${axis}-${id}` } }}
        sx={{ width: 180 }}
      />
      <Chip
        size="small"
        variant="outlined"
        label={sourceLabel(declared, overridden)}
        data-testid={`workload-resources-source-${axis}-${id}`}
        sx={{ mt: 0.75 }}
      />
      {canManage ? (
        <Button
          size="small"
          disabled={value.trim() === ''}
          onClick={onClear}
          data-testid={`workload-resources-clear-${axis}-${id}`}
          sx={{ mt: 0.5 }}
        >
          Restore manifest value
        </Button>
      ) : null}
    </Stack>
  )
}

function sourceLabel(declared: string | null, overridden: boolean): string {
  if (declared === null) {
    return overridden ? 'overridden' : 'not set'
  }
  return overridden ? `overridden (manifest: ${declared})` : `from manifest (${declared})`
}
