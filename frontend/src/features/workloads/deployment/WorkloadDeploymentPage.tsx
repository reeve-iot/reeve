import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { useNavigate, useParams } from 'react-router-dom'
import { WorkloadDeploymentView } from './WorkloadDeploymentView'
import { noopReviewUpdate, type OnReviewUpdate } from './updateReviewSeam'
import { PageHeader } from '../../../components/PageHeader'

const PLUGINS_PATH = '/app/admin/plugins'

export interface WorkloadDeploymentPageProps {
  moduleInstanceId?: string
  onReviewUpdate?: OnReviewUpdate
}

export function WorkloadDeploymentPage({
  moduleInstanceId,
  onReviewUpdate = noopReviewUpdate,
}: WorkloadDeploymentPageProps = {}) {
  const navigate = useNavigate()
  const params = useParams<{ instanceId: string }>()
  const instanceId = moduleInstanceId ?? params.instanceId

  if (!instanceId) {
    return (
      <Box sx={{ p: 3 }}>
        <Typography variant="body1">Missing plugin instance id.</Typography>
      </Box>
    )
  }

  return (
    <Box sx={{ p: 3 }}>
      <Stack spacing={2}>
        <PageHeader title="Deployment" subtitle="The workload behind this plugin instance." />
        <WorkloadDeploymentView moduleInstanceId={instanceId} onReviewUpdate={onReviewUpdate}
          onForgotten={() => void navigate(PLUGINS_PATH)}
        />
      </Stack>
    </Box>
  )
}

export default WorkloadDeploymentPage
