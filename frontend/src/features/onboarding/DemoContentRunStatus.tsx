import { Link as RouterLink } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import CircularProgress from '@mui/material/CircularProgress'
import MuiLink from '@mui/material/Link'
import type { DemoContentSeedStatusResponse } from '../../contracts/generated/ops'
import { WORKLOAD_SETTINGS_PATH } from '../workloads/workloadSettingsPath'

interface DemoContentRunStatusProps {
  status: DemoContentSeedStatusResponse
  onClose?: () => void
  showRetryHint?: boolean
}

const WORKLOAD_SETTINGS_OUTCOMES = new Set(['preflightFailed', 'workloadNotHealthy'])

export function DemoContentRunStatus({ status, onClose, showRetryHint = true }: DemoContentRunStatusProps) {
  if (status.state === 'queued' || status.state === 'running') {
    return (
      <Alert severity="info" icon={<CircularProgress size={18} />} data-testid="demo-content-progress">
        {status.state === 'queued' ? 'Demo content is queued and starts shortly.' : 'Setting up demo content…'} Installing
        the device simulator can take a few minutes; you can keep using Reeve meanwhile.
      </Alert>
    )
  }

  if (status.state === 'succeeded') {
    return (
      <Alert severity="success" onClose={onClose} data-testid="demo-content-result">
        Demo content ready — explore your new devices, scenes and automations!
      </Alert>
    )
  }

  if (status.state === 'failed') {
    return (
      <Alert severity="error" onClose={onClose} data-testid="demo-content-result">
        Demo content could not be set up. {status.detail ?? ''}
        {WORKLOAD_SETTINGS_OUTCOMES.has(status.outcome ?? '') ? (
          <>
            {' '}
            <MuiLink component={RouterLink} to={WORKLOAD_SETTINGS_PATH}>
              Open the workload settings
            </MuiLink>{' '}
            to fix it.
          </>
        ) : null}
        {showRetryHint ? ' You can seed demo content again from System → Home settings.' : null}
      </Alert>
    )
  }

  return null
}
