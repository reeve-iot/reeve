import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import Link from '@mui/material/Link'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { useQuery } from '@tanstack/react-query'
import { Link as RouterLink, useParams } from 'react-router-dom'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import { PluginDiagnosticsRenderer } from '../diagnostics/PluginDiagnosticsView'
import { InstanceActionButtons } from '../../InstanceActionButtons'
import { PageHeader } from '../../../../components/PageHeader'
import { usePermissions } from '../../../auth/authStore'

export function PluginViewPage() {
  const { instanceId, viewId } = useParams<{ instanceId: string; viewId: string }>()
  const canManage = usePermissions().includes('integrations.manage')

  const viewQuery = useQuery({
    queryKey: instanceId && viewId ? queryKeys.pluginView(instanceId, viewId) : ['plugin-view', 'missing'],
    queryFn: ({ signal }) => apiClient.plugins.getView(instanceId!, viewId!, signal),
    enabled: !!instanceId && !!viewId,
  })

  const instancesQuery = useQuery({
    queryKey: queryKeys.pluginInstances,
    queryFn: ({ signal }) => apiClient.plugins.getInstances(signal),
  })
  const allowlistQuery = useQuery({
    queryKey: queryKeys.pluginDiagnosticsIframeAllowlist,
    queryFn: () => apiClient.pluginDiagnostics.getIframeAllowlist(),
    staleTime: 5 * 60 * 1000,
  })

  if (!instanceId || !viewId) {
    return (
      <Box sx={{ p: 3 }}>
        <Typography variant="body1">Missing plugin instance id or view id.</Typography>
      </Box>
    )
  }

  const instance = (instancesQuery.data ?? []).find((i) => i.id === instanceId)
  const allowlist = allowlistQuery.data?.instanceIds ?? []

  const label = viewQuery.data?.label ?? 'Plugin view'

  return (
    <Box sx={{ p: 3 }}>
      <Stack spacing={2}>
        <Link
          component={RouterLink}
          to="/app/admin/plugins"
          variant="body2"
          aria-label="Back to plugins"
        >
          ← Back to plugins
        </Link>
        <PageHeader title={label} subtitle={instance?.displayName} />

        {viewQuery.isPending ? (
          <Box sx={{ display: 'flex', justifyContent: 'center', py: 3 }}>
            <CircularProgress size={24} />
          </Box>
        ) : viewQuery.isError ? (
          <Alert severity="error">{viewQuery.error.message}</Alert>
        ) : viewQuery.data.content ? (
          <PluginDiagnosticsRenderer
            instanceId={instanceId}
            descriptor={viewQuery.data.content}
            iframeAllowlist={allowlist}
          />
        ) : (
          <Typography variant="body2" color="textSecondary">
            This view has no content to display.
          </Typography>
        )}

        {instance && canManage ? <InstanceActionButtons instance={instance} /> : null}
      </Stack>
    </Box>
  )
}
