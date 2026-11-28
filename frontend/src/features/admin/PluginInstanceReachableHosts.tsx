import { useId } from 'react'
import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { configFieldLabel, formatResolvedHost } from './pluginConfigHosts'

export interface PluginInstanceReachableHostsProps {
  instanceId: string
  configFields?: readonly PluginConfigFieldResponse[]
}

export function PluginInstanceReachableHosts({ instanceId, configFields }: PluginInstanceReachableHostsProps) {
  const captionId = useId()
  const { data, isPending, isError } = useQuery({
    queryKey: queryKeys.pluginInstance(instanceId),
    queryFn: ({ signal }) => apiClient.plugins.getInstance(instanceId, signal),
  })

  if (isPending) {
    return (
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1.5 }} role="status">
        Loading reachable addresses…
      </Typography>
    )
  }
  if (isError) {
    return (
      <Typography variant="caption" color="errorText" sx={{ display: 'block', mt: 1.5 }} role="alert">
        Could not load the reachable addresses of this instance.
      </Typography>
    )
  }

  const hosts = data.configHosts ?? []
  if (hosts.length === 0) return null

  return (
    <Box data-testid="instance-reachable-hosts" sx={{ mt: 1.5 }}>
      <Typography id={captionId} variant="caption" color="textSecondary" sx={{ display: 'block' }}>
        Reachable addresses of this instance
      </Typography>
      <Stack component="ul" aria-labelledby={captionId} spacing={0.25} sx={{ listStyle: 'none', m: 0, p: 0 }}>
        {hosts.map((h) => (
          <Box
            component="li"
            key={`${h.field}|${h.host}|${h.port ?? ''}`}
            sx={{ display: 'flex', gap: 1, flexWrap: 'wrap', alignItems: 'baseline', minWidth: 0 }}
          >
            <Typography variant="body2" color="textSecondary">{configFieldLabel(h.field, configFields)}</Typography>
            <Typography variant="body2" sx={{ fontFamily: 'monospace', overflowWrap: 'anywhere' }}>
              {formatResolvedHost(h.host, h.port)}
            </Typography>
            {h.port == null && (
              <Typography variant="caption" color="textSecondary">any port</Typography>
            )}
          </Box>
        ))}
      </Stack>
    </Box>
  )
}
