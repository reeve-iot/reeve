import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import Radio from '@mui/material/Radio'
import RadioGroup from '@mui/material/RadioGroup'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import type { RetainedVolumeSummary } from '../../../contracts/generated/workloads'
import type { WorkloadWizardState } from './wizardTypes'

export interface WorkloadRetainedRestoreProps {
  moduleId: string
  state: WorkloadWizardState
  patch: (partial: Partial<WorkloadWizardState>) => void
  disabled?: boolean
}

const RESTORE = 'restore'
const FRESH = 'fresh'

export function WorkloadRetainedRestore({ moduleId, state, patch, disabled = false }: WorkloadRetainedRestoreProps) {
  const query = useQuery({
    queryKey: workloadQueryKeys.retainedVolumes(moduleId),
    queryFn: ({ signal }) => apiClient.workloads.retainedVolumes(moduleId, signal),
    enabled: moduleId.length > 0,
  })

  const volumes: RetainedVolumeSummary[] = query.data?.items ?? []

  if (query.isPending || query.isError || volumes.length === 0) {
    const message = query.isPending
      ? 'Checking for retained data…'
      : query.isError
        ? 'Couldn’t check for retained data — you can still start fresh.'
        : 'No previous data found for this plugin.'
    return (
      <Box data-testid="retained-restore-empty">
        <Typography variant="caption" color={query.isError ? 'warningText' : 'textSecondary'}>
          {message}
        </Typography>
      </Box>
    )
  }

  function handleChoice(volume: RetainedVolumeSummary, value: string) {
    const choice: { volumeId: string; resourceName: string } | 'fresh' =
      value === RESTORE ? { volumeId: volume.volumeId, resourceName: volume.resourceName } : 'fresh'
    const nextRestore = { ...state.retainedRestore, [volume.id]: choice }
    if (value === RESTORE) {
      for (const other of volumes) {
        if (other.id === volume.id) continue
        if (other.volumeId !== volume.volumeId) continue
        const otherChoice = nextRestore[other.id]
        if (otherChoice && typeof otherChoice === 'object') {
          nextRestore[other.id] = 'fresh'
        }
      }
    }
    patch({ retainedRestore: nextRestore })
  }

  function currentValue(volume: RetainedVolumeSummary): string {
    const existing = state.retainedRestore[volume.id]
    if (existing === 'fresh') return FRESH
    if (existing && typeof existing === 'object') return RESTORE
    return ''
  }

  return (
    <Stack spacing={2} data-testid="retained-restore">
      <Box>
        <Typography variant="subtitle2" color="textSecondary" gutterBottom>
          Retained data from a previous install
        </Typography>
        <Typography variant="caption" color="textSecondary">
          A volume from a previous instance of this plugin is still kept. Choose whether to reattach it.
        </Typography>
      </Box>
      {volumes.map((volume) => (
        <Box
          key={volume.id}
          data-testid={`retained-restore-${volume.id}`}
          data-workload-id={volume.workloadId}
          sx={{ border: 1, borderColor: 'divider', borderRadius: 1, p: 2 }}
        >
          <Stack direction="row" spacing={1} useFlexGap sx={{ mb: 1, flexWrap: 'wrap', alignItems: 'center' }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }}>
              {volume.workloadId}
            </Typography>
            <Chip size="small" variant="outlined" label={volume.volumeId} />
            <Chip size="small" label={volume.criticality} />
            {volume.size ? <Chip size="small" variant="outlined" label={volume.size} /> : null}
          </Stack>

          {volume.criticalityDescription ? (
            <Typography
              variant="body2"
              color="textSecondary"
              sx={{ fontStyle: 'italic', borderLeft: 2, borderColor: 'divider', pl: 1, mb: 1 }}
            >
              &ldquo;{volume.criticalityDescription}&rdquo;
            </Typography>
          ) : null}

          <Typography variant="caption" color="warningText" sx={{ display: 'block', mb: 1 }}>
            Restoring this may contain state from different hardware.
          </Typography>

          <FormControl disabled={disabled}>
            <RadioGroup
              aria-label={`retained data for ${volume.workloadId} / ${volume.volumeId}`}
              value={currentValue(volume)}
              onChange={(event) => handleChoice(volume, event.target.value)}
            >
              <FormControlLabel value={RESTORE} control={<Radio size="small" />} label="Restore previous data" />
              <FormControlLabel value={FRESH} control={<Radio size="small" />} label="Start fresh" />
            </RadioGroup>
          </FormControl>
        </Box>
      ))}
    </Stack>
  )
}
