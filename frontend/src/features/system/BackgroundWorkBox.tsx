import { useQuery } from '@tanstack/react-query'
import { Box, Chip, Paper, Skeleton, Table, TableBody, TableCell, TableContainer, TableHead, TableRow, Typography } from '@mui/material'
import type { SystemBackgroundWorkStep } from '../../contracts/generated/ops'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { Timestamp } from '../../lib/Timestamp'
import { backgroundWorkName } from './backgroundWorkNames'
import { LoadFailure } from './LoadFailure'

const REFRESH_MS = 30_000

function StepState({ step }: { step: SystemBackgroundWorkStep }) {
  if (step.running) return <Chip size="small" color="info" variant="outlined" label="Running" />
  if (step.failingSinceUtc) return <Chip size="small" color="error" variant="outlined" label="Failing" />
  if (step.lastSuccessAtUtc) return <Chip size="small" color="success" variant="outlined" label="Fine" />
  return <Chip size="small" variant="outlined" label="Waiting" />
}

function StepRow({ step }: { step: SystemBackgroundWorkStep }) {
  return (
    <TableRow data-testid={`background-work-${step.name}`}>
      <TableCell component="th" scope="row">
        <Typography variant="body2" sx={{ fontWeight: 600 }}>{backgroundWorkName(step.name)}</Typography>
        {step.lastError ? (
          <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>
            {step.lastError}{step.failingSinceUtc ? <> (failing since <Timestamp value={step.failingSinceUtc} />)</> : null}
          </Typography>
        ) : null}
      </TableCell>
      <TableCell><StepState step={step} /></TableCell>
      <TableCell>{step.lastSuccessAtUtc ? <Timestamp value={step.lastSuccessAtUtc} /> : 'Not yet'}</TableCell>
      <TableCell>{step.nextDueAtUtc ? <Timestamp value={step.nextDueAtUtc} /> : '–'}</TableCell>
    </TableRow>
  )
}

export function BackgroundWorkBox() {
  const work = useQuery({
    queryKey: queryKeys.systemBackgroundWork,
    queryFn: ({ signal }) => apiClient.system.getBackgroundWork(signal),
    refetchInterval: REFRESH_MS,
  })
  return (
    <Paper variant="outlined" component="section" aria-labelledby="background-work-heading" sx={{ overflow: 'hidden' }}>
      <Box sx={{ px: { xs: 1.5, sm: 2 }, pt: 1.5, pb: 1 }}>
        <Typography id="background-work-heading" variant="subtitle1" component="h3" sx={{ fontWeight: 700 }}>Background work</Typography>
        <Typography variant="body2" color="textSecondary">One replica does this work for the whole home. The times start again when it moves to another replica.</Typography>
      </Box>
      {work.error ? <LoadFailure what="The background work" error={work.error} onRetry={() => void work.refetch()} /> : null}
      {work.isLoading ? <Skeleton variant="text" height={36} sx={{ mx: 2 }} aria-label="Loading the background work" /> : null}
      {work.data ? (
        <TableContainer>
          <Table size="small" aria-labelledby="background-work-heading">
            <TableHead>
              <TableRow>
                <TableCell>Work</TableCell>
                <TableCell>State</TableCell>
                <TableCell>Last success</TableCell>
                <TableCell>Next run</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {work.data.steps.map((step) => <StepRow key={step.name} step={step} />)}
            </TableBody>
          </Table>
        </TableContainer>
      ) : null}
    </Paper>
  )
}
