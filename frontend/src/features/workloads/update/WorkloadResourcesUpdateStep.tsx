import { useEffect } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Checkbox from '@mui/material/Checkbox'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { RESOURCE_AXIS_LABELS } from '../../admin/resourceAdoption'
import type { AdoptableWorkload } from '../../admin/resourceAdoption'
import type { WizardStepValidity } from '../wizard/wizardTypes'

export function WorkloadResourcesUpdateStep({
  workloads,
  fromVersion,
  toVersion,
  adopted,
  onToggle,
  onValidityChange,
}: {
  workloads: readonly AdoptableWorkload[]
  fromVersion: string | null
  toVersion: string | null
  adopted: readonly string[]
  onToggle: (workloadId: string) => void
  onValidityChange?: (validity: WizardStepValidity) => void
}) {
  useEffect(() => {
    onValidityChange?.({ canAdvance: true })
  }, [onValidityChange])

  return (
    <Box data-testid="resources-update-step">
      <Typography variant="body2" color="textSecondary" gutterBottom>
        This release changes the author&apos;s CPU/memory sizing for workloads you have customised. Your values
        stay as they are unless you choose to take the new ones.
      </Typography>

      <Stack spacing={2} sx={{ mt: 2 }}>
        {workloads.map((w, index) => (
          <Box key={w.workloadId} data-testid={`resources-workload-${w.workloadId}`}>
            {index > 0 ? <Divider sx={{ mb: 2 }} /> : null}
            <Typography variant="subtitle2">{w.workloadId}</Typography>

            <Stack spacing={0.5} sx={{ mt: 1 }}>
              {w.axes.map((axis) => (
                <Typography
                  key={axis.axis}
                  variant="body2"
                  component="div"
                  data-testid={`resources-axis-${w.workloadId}-${axis.axis}`}
                >
                  <Box component="span" sx={{ display: 'inline-block', minWidth: 140, fontFamily: 'monospace' }}>
                    {RESOURCE_AXIS_LABELS[axis.axis]}
                  </Box>
                  {formatVersion(fromVersion)}: {axis.from ?? 'unset'} → {formatVersion(toVersion)}:{' '}
                  {axis.to ?? 'unset'}
                  <Box component="span" sx={{ ml: 2, color: 'text.secondary' }}>
                    your override: {axis.override ?? 'unset'}
                  </Box>
                </Typography>
              ))}
            </Stack>

            {w.axes.some((a) => a.overrideBelowNewDeclaration) ? (
              <Alert severity="warning" sx={{ mt: 1 }} data-testid={`resources-warning-${w.workloadId}`}>
                Your override is below the author&apos;s new declaration — the workload may be throttled or
                OOMKilled at your value.
              </Alert>
            ) : null}

            <FormControlLabel
              sx={{ mt: 1 }}
              control={
                <Checkbox
                  checked={adopted.includes(w.workloadId)}
                  onChange={() => onToggle(w.workloadId)}
                  slotProps={{
                    input: { 'data-testid': `resources-adopt-${w.workloadId}` } as Record<string, unknown>,
                  }}
                />
              }
              label="Use the new values from the manifest"
            />
          </Box>
        ))}
      </Stack>
    </Box>
  )
}

function formatVersion(version: string | null): string {
  return version ?? '—'
}
