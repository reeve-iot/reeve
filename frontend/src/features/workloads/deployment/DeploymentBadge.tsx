import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import Inventory2OutlinedIcon from '@mui/icons-material/Inventory2Outlined'
import ReportProblemOutlinedIcon from '@mui/icons-material/ReportProblemOutlined'
import type { WorkloadDeploymentSummary } from '../../../contracts/generated/plugins'
import { deploymentFlags, flagTestId, humanizePrivilege } from './deploymentSummary'

export function DeploymentBadge({ deployment }: { deployment?: WorkloadDeploymentSummary | null }) {
  if (!deployment?.hasDeployment) return null

  const flags = deploymentFlags(deployment)

  return (
    <Tooltip
      title={<DeploymentTooltipBody deployment={deployment} />}
      placement="top"
      data-testid="deployment-badge-tooltip"
    >
      <Chip
        icon={<Inventory2OutlinedIcon />}
        label="Deployment"
        size="small"
        color={flags.length > 0 ? 'warning' : 'info'}
        variant="outlined"
        data-testid="deployment-badge"
      />
    </Tooltip>
  )
}

export function DeploymentTooltipBody({ deployment }: { deployment: WorkloadDeploymentSummary }) {
  const flags = deploymentFlags(deployment)
  return (
    <Box sx={{ maxWidth: 280 }} data-testid="deployment-summary-body">
      <Typography variant="caption" sx={{ fontWeight: 600, display: 'block' }}>
        Runs managed container workloads
      </Typography>

      <Typography variant="caption" sx={{ display: 'block', mt: 0.5 }}>
        Kinds: {deployment.workloadKinds.length > 0 ? deployment.workloadKinds.join(', ') : '—'}
      </Typography>

      <Typography variant="caption" sx={{ display: 'block' }}>
        Privileges:{' '}
        {deployment.privileges.length > 0
          ? deployment.privileges.map(humanizePrivilege).join(', ')
          : 'none requested'}
      </Typography>

      {flags.map((flag) => (
        <Stack
          key={flag}
          direction="row"
          spacing={0.5}
          sx={{ alignItems: 'center', mt: 0.5, color: 'warning.main' }}
          data-testid={`deployment-flag-${flagTestId(flag)}`}
        >
          <ReportProblemOutlinedIcon fontSize="inherit" />
          <Typography variant="caption">{flag}</Typography>
        </Stack>
      ))}
    </Box>
  )
}

export function DeploymentSection({ deployment }: { deployment?: WorkloadDeploymentSummary | null }) {
  if (!deployment?.hasDeployment) return null
  return (
    <Box
      sx={{ mb: 2, p: 1.5, border: 1, borderColor: 'divider', borderRadius: 1 }}
      data-testid="deployment-section"
    >
      <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', mb: 0.5 }}>
        <Inventory2OutlinedIcon fontSize="small" color="info" />
        <Typography variant="subtitle2">Deployment</Typography>
      </Stack>
      <DeploymentTooltipBody deployment={deployment} />
    </Box>
  )
}
