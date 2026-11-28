import { useState } from 'react'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Popover from '@mui/material/Popover'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { WorkloadObservationDiagnosticsResponse } from '../../../contracts/generated/devices'
import { dashboardItem, navigationGroups } from '../../layout/navConfig'
import { StatusPill } from '../../ui/StatusPill'
import { toneToChipColor } from '../../ui/statusTone'
import type { StatusTone } from '../../ui/statusTone'
import { useViewMode } from '../../viewMode/useViewMode'

const availability: Record<string, { label: string; tone: StatusTone; detail: string }> = {
  Local: { label: 'Local', tone: 'success', detail: 'This replica holds the live session.' },
  Replicated: { label: 'Replicated', tone: 'info', detail: 'Following the replica that holds the session.' },
  Unavailable: { label: 'Not replicated', tone: 'neutral', detail: 'This replica holds no view of it.' },
}

function formatLag(ms: number): string {
  return ms < 1000 ? `${Math.round(ms)} ms` : `${(ms / 1000).toFixed(1)} s`
}

type Summary = { rank: number; label: string; tone: StatusTone; lagMs: number | null }

function hasView(entry: WorkloadObservationDiagnosticsResponse): boolean {
  return entry.availability === 'Local' || entry.availability === 'Replicated'
}

function summarise(entry: WorkloadObservationDiagnosticsResponse): Summary {
  const lagMs = hasView(entry) ? entry.behindOwnerMs ?? null : null
  if (entry.ownerPaused) return { rank: 3, label: 'Owner paused', tone: 'warning', lagMs }
  if (hasView(entry) && !entry.complete) return { rank: 2, label: 'Incomplete', tone: 'warning', lagMs }
  if (!hasView(entry)) return { rank: 1, label: 'Not replicated', tone: 'neutral', lagMs }
  return { rank: 0, label: 'Complete', tone: 'success', lagMs }
}

function worstOf(observation: readonly WorkloadObservationDiagnosticsResponse[]): Summary {
  return observation.map(summarise).reduce((worst, next) =>
    next.rank > worst.rank || (next.rank === worst.rank && (next.lagMs ?? -1) > (worst.lagMs ?? -1)) ? next : worst)
}

export function WorkloadObservationBadge({
  observation,
}: {
  observation: readonly WorkloadObservationDiagnosticsResponse[] | null | undefined
}) {
  const { mode } = useViewMode({ navGroups: navigationGroups, dashboardItem })
  const [anchor, setAnchor] = useState<HTMLElement | null>(null)
  if (mode !== 'advanced' || !observation || observation.length === 0) return null

  const worst = worstOf(observation)
  const label = worst.lagMs !== null ? `${worst.label} · ${formatLag(worst.lagMs)} behind` : worst.label

  return (
    <>
      <Chip
        size="small"
        color={toneToChipColor(worst.tone)}
        label={`Replication: ${label}`}
        onClick={(event) => setAnchor(event.currentTarget)}
        aria-haspopup="dialog"
        data-testid="workload-observation-badge"
      />
      <Popover
        open={anchor !== null}
        anchorEl={anchor}
        onClose={() => setAnchor(null)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'left' }}
        slotProps={{ paper: { role: 'dialog', 'aria-label': "How fresh this replica's view is" } }}
      >
        <Stack spacing={1.5} sx={{ p: 2, maxWidth: 360 }}>
          <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
            How fresh this replica&apos;s view of each workload is
          </Typography>
          {observation.map((entry) => {
            const known = availability[entry.availability]
            return (
              <Box key={entry.workloadInstanceId} data-testid={`workload-observation-${entry.workloadId}`}>
                <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }} useFlexGap>
                  <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>
                    {entry.workloadId}
                  </Typography>
                  <StatusPill tone={known?.tone ?? 'neutral'}>{known?.label ?? entry.availability}</StatusPill>
                  {hasView(entry) ? (
                    <StatusPill tone={entry.complete ? 'success' : 'warning'}>
                      {entry.complete ? 'Complete' : 'Incomplete'}
                    </StatusPill>
                  ) : null}
                  {entry.ownerPaused ? <StatusPill tone="warning">Owner paused</StatusPill> : null}
                </Stack>
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
                  {known?.detail ?? ''}
                  {entry.behindOwnerMs != null ? ` ${formatLag(entry.behindOwnerMs)} behind the owner.` : ''}
                </Typography>
              </Box>
            )
          })}
        </Stack>
      </Popover>
    </>
  )
}
