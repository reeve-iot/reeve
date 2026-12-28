import { useState, useMemo } from 'react'
import Box from '@mui/material/Box'
import Link from '@mui/material/Link'
import Typography from '@mui/material/Typography'
import Alert from '@mui/material/Alert'
import Stack from '@mui/material/Stack'
import Chip from '@mui/material/Chip'
import CheckCircleIcon from '@mui/icons-material/CheckCircle'
import ErrorIcon from '@mui/icons-material/Error'
import RemoveCircleIcon from '@mui/icons-material/RemoveCircle'
import type { WorkflowExecutionStepResponse } from '../../../contracts/automationContracts'

export function ExecutionStepItem({ step, blockName }: { step: WorkflowExecutionStepResponse; blockName?: string }) {
  const [expanded, setExpanded] = useState(false)

  const statusIcon = useMemo(() => {
    switch (step.status) {
      case 'Succeeded': return <CheckCircleIcon fontSize="small" sx={{ color: 'success.main' }} />
      case 'Failed': return <ErrorIcon fontSize="small" sx={{ color: 'error.main' }} />
      default: return <RemoveCircleIcon fontSize="small" sx={{ color: 'text.disabled' }} />
    }
  }, [step.status])

  const borderColor = step.status === 'Succeeded' ? 'success.main' : step.status === 'Failed' ? 'error.main' : 'grey.400'

  const errorData = useMemo(() => {
    if (!step.errorJson) return null
    try {
      return JSON.parse(step.errorJson) as {
        type: string
        message: string
        caughtBy: 'TryCatch' | 'errorPolicy' | null
        policy: string
        timestampUtc: string
      }
    } catch {
      return null
    }
  }, [step.errorJson])

  const hasDetails = !!(step.inputsJson || step.outputsJson || step.errorStackTrace || errorData)

  return (
    <Box sx={{
      border: '1px solid',
      borderColor: 'divider',
      borderLeft: '4px solid',
      borderLeftColor: borderColor,
      borderRadius: 1,
      p: 1.5,
    }}>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        {statusIcon}
        <Typography variant="body2" sx={{ fontWeight: 600, flex: 1 }}>
          {blockName ?? step.nodeType}
          {blockName !== undefined && (
            <Typography component="span" variant="caption" color="textSecondary" sx={{ ml: 1 }}>
              {step.nodeType}
            </Typography>
          )}
        </Typography>
        {errorData && (
          <Chip
            label="Error"
            size="small"
            color="error"
            sx={{ height: 20, fontSize: '0.65rem', fontWeight: 700 }}
          />
        )}
        <Chip label={`#${step.sortOrder + 1}`} size="small" variant="outlined" sx={{ height: 20, fontSize: '0.65rem' }} />
        <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace' }}>
          {step.durationMs}ms
        </Typography>
      </Box>

      <Typography variant="caption" color="textDisabled" sx={{ ml: 4, fontFamily: 'monospace', display: 'block' }}>
        node: {step.nodeId}
      </Typography>

      {step.errorMessage && !errorData && (
        <Alert severity="error" sx={{ mt: 1, py: 0, fontSize: '0.8rem' }}>
          {step.errorMessage}
        </Alert>
      )}

      {errorData && (
        <Box sx={{ mt: 1, ml: 4 }}>
          <Stack direction="row" spacing={1} sx={{ mb: 0.5, flexWrap: 'wrap', gap: 0.5 }}>
            {errorData.caughtBy === 'TryCatch' && (
              <Chip label="Caught by TryCatch" size="small" color="info" variant="outlined" sx={{ height: 18, fontSize: '0.6rem' }} />
            )}
            {errorData.caughtBy === 'errorPolicy' && (
              <Chip label={`Caught by policy: ${errorData.policy}`} size="small" color="warning" variant="outlined" sx={{ height: 18, fontSize: '0.6rem' }} />
            )}
            {!errorData.caughtBy && (
              <Chip label="Failed workflow" size="small" color="error" variant="outlined" sx={{ height: 18, fontSize: '0.6rem' }} />
            )}
          </Stack>
          <Typography variant="caption" color="errorText" sx={{ fontWeight: 600, display: 'block' }}>
            [{errorData.type}] {errorData.message}
          </Typography>
        </Box>
      )}

      {hasDetails && (
        <Link
          component="button"
          type="button"
          variant="caption"
          underline="none"
          color="primary"
          aria-expanded={expanded}
          sx={{ cursor: 'pointer', mt: 0.5, display: 'inline-block', ml: 4 }}
          onClick={() => setExpanded(!expanded)}
        >
          {expanded ? 'Hide details' : 'Show details'}
        </Link>
      )}

      {expanded && (
        <Box sx={{ mt: 1, ml: 4, p: 1, bgcolor: 'surface.inset', borderRadius: 1, border: '1px solid', borderColor: 'divider' }}>
          {errorData && (
            <Box sx={{ mb: 1 }}>
              <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>Error details:</Typography>
              <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', whiteSpace: 'pre-wrap', color: 'errorText.main', wordBreak: 'break-all' }}>
                {JSON.stringify(errorData, null, 2)}
              </Box>
            </Box>
          )}
          {step.inputsJson && (
            <Box sx={{ mb: step.outputsJson || step.errorStackTrace ? 1 : 0 }}>
              <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>Inputs:</Typography>
              <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', whiteSpace: 'pre-wrap', color: 'text.secondary', wordBreak: 'break-all' }}>
                {step.inputsJson}
              </Box>
            </Box>
          )}
          {step.outputsJson && (
            <Box sx={{ mb: step.errorStackTrace ? 1 : 0 }}>
              <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>Outputs:</Typography>
              <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', whiteSpace: 'pre-wrap', color: 'text.secondary', wordBreak: 'break-all' }}>
                {step.outputsJson}
              </Box>
            </Box>
          )}
          {step.errorStackTrace && (
            <Box>
              <Typography variant="caption" sx={{ fontWeight: 700, display: 'block', color: 'errorText.main' }}>Stack trace:</Typography>
              <Box component="pre" sx={{ m: 0, fontSize: '0.7rem', whiteSpace: 'pre-wrap', color: 'errorText.main', wordBreak: 'break-all' }}>
                {step.errorStackTrace}
              </Box>
            </Box>
          )}
        </Box>
      )}
    </Box>
  )
}
