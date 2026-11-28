import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { useParams } from 'react-router-dom'
import { PluginDiagnosticsView } from './PluginDiagnosticsView'
import { PageHeader } from '../../../../components/PageHeader'

export function PluginDiagnosticsPage() {
  const { instanceId } = useParams<{ instanceId: string }>()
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
        <PageHeader title="Plugin diagnostics" subtitle="Health and runtime details for this plugin instance." />
        <PluginDiagnosticsView instanceId={instanceId} />
      </Stack>
    </Box>
  )
}
