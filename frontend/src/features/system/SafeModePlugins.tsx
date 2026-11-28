import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Alert, Button, Paper, Skeleton, Stack, Switch, Typography } from '@mui/material'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../auth/authStore'

export function SafeModePlugins() {
  const queryClient = useQueryClient()
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const plugins = useQuery({
    queryKey: queryKeys.recovery.plugins,
    queryFn: ({ signal }) => apiClient.recovery.getPlugins(signal),
  })
  const toggle = useMutation({
    mutationFn: (id: string) => apiClient.recovery.togglePlugin(id),
    onSettled: () => { void queryClient.invalidateQueries({ queryKey: queryKeys.recovery.plugins }) },
  })

  return (
    <Paper variant="outlined" component="section" aria-labelledby="cluster-plugins-heading" sx={{ p: { xs: 1.5, sm: 2 } }}>
      <Typography id="cluster-plugins-heading" variant="subtitle1" component="h3" sx={{ fontWeight: 700 }}>Plugin instances</Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
        A replica is in safe mode. Switch an instance off to skip loading it at the next boot.
      </Typography>
      {pluginInstallOn ? null : <CapabilitySwitchedOffNotice sx={{ mb: 1 }} />}
      {toggle.isError ? <Alert severity="error" sx={{ mb: 1 }} data-testid="plugin-toggle-error">{toggle.error.message}</Alert> : null}
      {plugins.isError ? (
        <Alert severity="error" action={<Button color="inherit" size="small" onClick={() => void plugins.refetch()}>Retry</Button>}>
          The plugin instances could not be loaded: {plugins.error.message}
        </Alert>
      ) : plugins.isLoading ? (
        <Skeleton variant="text" height={36} aria-busy="true" data-testid="plugins-loading" />
      ) : (plugins.data ?? []).length === 0 ? (
        <Typography color="textSecondary">No plugin instances are configured.</Typography>
      ) : (
        <Stack component="ul" aria-label="Plugin instances" sx={{ listStyle: 'none', m: 0, p: 0 }}>
          {(plugins.data ?? []).map((row) => (
            <Stack key={row.id} component="li" direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between', gap: 1, py: 0.75, borderTop: 1, borderColor: 'divider' }}>
              <Stack sx={{ minWidth: 0 }}>
                <Typography variant="body2" sx={{ fontWeight: 600, overflowWrap: 'anywhere' }}>{row.displayName}</Typography>
                <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace', overflowWrap: 'anywhere' }}>{row.pluginTypeId}</Typography>
              </Stack>
              <Switch
                checked={row.isEnabled}
                disabled={!pluginInstallOn || (toggle.isPending && toggle.variables === row.id)}
                onChange={() => toggle.mutate(row.id)}
                slotProps={{ input: { 'aria-label': `Toggle ${row.displayName}` } }}
              />
            </Stack>
          ))}
        </Stack>
      )}
    </Paper>
  )
}
