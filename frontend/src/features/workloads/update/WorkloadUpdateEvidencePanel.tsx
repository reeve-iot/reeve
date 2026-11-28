import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { WorkloadUpdateEvidenceResponse } from '../../../contracts/generated/workloads'

function LogBlock({ testId, lines }: { testId: string; lines: string[] }) {
  if (lines.length === 0) return null
  return (
    <Box
      component="pre"
      data-testid={testId}
      sx={(theme) => ({
        m: 0,
        p: 1.5,
        bgcolor: 'grey.900',
        color: 'grey.100',
        ...theme.applyStyles('dark', { bgcolor: theme.vars.palette.surface.inset, color: theme.vars.palette.text.primary }),
        borderRadius: 1,
        fontFamily: 'monospace',
        fontSize: '0.78rem',
        overflowX: 'auto',
        whiteSpace: 'pre-wrap',
      })}
    >
      {lines.join('\n')}
    </Box>
  )
}

export interface WorkloadUpdateEvidencePanelProps {
  evidence: WorkloadUpdateEvidenceResponse
}

export function WorkloadUpdateEvidencePanel({ evidence }: WorkloadUpdateEvidencePanelProps) {
  return (
    <Stack spacing={2} data-testid="update-evidence-panel">
      <Typography variant="subtitle2">
        Captured evidence (attempted {evidence.toVersion})
      </Typography>
      {evidence.workloads.map((w) => (
        <Box
          key={w.workloadId}
          data-testid={`update-evidence-${w.workloadId}`}
          sx={{ border: '1px solid', borderColor: 'divider', borderRadius: 2, p: 2 }}
        >
          <Stack spacing={1}>
            <Typography variant="body2" sx={{ fontWeight: 600, fontFamily: 'monospace' }}>
              {w.workloadId}
            </Typography>

            {w.note && (
              <Typography variant="caption" color="textSecondary" data-testid={`evidence-note-${w.workloadId}`}>
                {w.note}
              </Typography>
            )}

            {w.previousContainerLogTail.length > 0 && (
              <Box>
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 0.5 }}>
                  Previous container logs
                </Typography>
                <LogBlock testId={`evidence-logs-${w.workloadId}`} lines={w.previousContainerLogTail} />
              </Box>
            )}

            {w.recentEvents.length > 0 && (
              <Box>
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 0.5 }}>
                  Recent provider events
                </Typography>
                <Stack spacing={0.25} data-testid={`evidence-events-${w.workloadId}`}>
                  {w.recentEvents.map((ev, i) => (
                    <Typography key={i} variant="caption" sx={{ fontFamily: 'monospace' }}>
                      {ev}
                    </Typography>
                  ))}
                </Stack>
              </Box>
            )}
          </Stack>
        </Box>
      ))}
    </Stack>
  )
}
