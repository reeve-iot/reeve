import React from 'react'
import { Alert, AlertTitle, Box, Typography } from '@mui/material'

export const WaitBlockHints: React.FC<{ blockTypeId: string }> = ({ blockTypeId }) => {
  if (blockTypeId === 'WaitForTrigger') {
    return (
      <Box data-testid="wait-block-hints-trigger" sx={{ mt: 1 }}>
        <Alert severity="info" variant="outlined">
          <AlertTitle>Wait For Trigger</AlertTitle>
          <Typography variant="body2" sx={{ mb: 0.5 }}>
            The workflow pauses here until one of <strong>TriggerIds</strong>{' '}
            fires or <strong>TimeoutSeconds</strong> elapses. The block has
            two outputs:
          </Typography>
          <Typography component="ul" variant="caption" sx={{ pl: 2, m: 0 }}>
            <li>
              <code>Outcome</code> — <code>"satisfied"</code> when a trigger
              fired, <code>"timed_out"</code> when the timeout elapsed first.
            </li>
            <li>
              <code>TriggerData</code> — the trigger envelope JSON (only
              populated on the satisfied branch).
            </li>
          </Typography>
          <Typography variant="caption" color="textSecondary" sx={{ mt: 1, display: 'block' }}>
            Cancellation: cancelling the run (via the debugger or trigger
            supersession) tears down this suspension cleanly.
          </Typography>
        </Alert>
      </Box>
    )
  }

  if (blockTypeId === 'WaitTemplate') {
    return (
      <Box data-testid="wait-block-hints-template" sx={{ mt: 1 }}>
        <Alert severity="info" variant="outlined">
          <AlertTitle>Checked on an interval</AlertTitle>
          <Typography variant="body2" sx={{ mb: 1 }}>
            The expression is checked every <code>Workflow:WaitPollIntervalSeconds</code> (default 5 s), whatever it
            reads, helpers included. Nothing resumes the run sooner, and{' '}
            <code>PollIntervalSecondsOverride</code> is not read.
          </Typography>
          <Typography variant="body2" sx={{ mb: 1 }}>
            The raw <code>expr:</code> string is stored and evaluated at each check.
          </Typography>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
            Wait For Trigger costs nothing while idle: prefer it when a trigger fits.
          </Typography>
        </Alert>
      </Box>
    )
  }

  return null
}
