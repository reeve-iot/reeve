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
        <Alert severity="warning" variant="outlined">
          <AlertTitle>Helper-vs-poll rule</AlertTitle>
          <Typography variant="body2" sx={{ mb: 1 }}>
            <strong>If every reference in the expression is a helper</strong>,
            the engine subscribes to the helper-change channel and resumes
            within milliseconds — zero poll load.
          </Typography>
          <Typography variant="body2" sx={{ mb: 1 }}>
            <strong>If any reference is a raw device or non-helper</strong>,
            the engine falls back to polling at{' '}
            <code>PollIntervalSecondsOverride</code> (or the workflow-level{' '}
            <code>WaitPollIntervalSeconds</code>, default 5 s).
          </Typography>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
            To eliminate polling: wrap raw references in a helper.
          </Typography>
        </Alert>
        <Alert severity="info" variant="outlined" sx={{ mt: 1 }}>
          <Typography variant="caption">
            The <code>Expression</code> field is the only block input the
            engine does <strong>not</strong> pre-evaluate. The raw{' '}
            <code>expr:</code> string is stored on the suspension row so the
            evaluator can re-run it on every helper-change or poll tick.
          </Typography>
        </Alert>
      </Box>
    )
  }

  return null
}
