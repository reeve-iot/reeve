import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import type { PluginConfigFieldResponse, PluginUpdateAnomaly } from '../../contracts/generated/plugins'
import { anomalyValueText } from './pluginAnomalyLabels'
import { addedHosts, hostEntryText } from './pluginConfigHosts'

export interface PluginAnomalyValueChangeProps {
  anomaly: Pick<PluginUpdateAnomaly, 'code' | 'previous' | 'candidate'>
  configFields?: readonly PluginConfigFieldResponse[]
}

export function PluginAnomalyValueChange({ anomaly, configFields }: PluginAnomalyValueChangeProps) {
  const added = anomaly.code === 'hosts_changed' ? addedHosts(anomaly.previous, anomaly.candidate) : []
  if (added.length > 0) {
    return (
      <Box component="ul" aria-label="Hosts this update adds" sx={{ listStyle: 'none', m: 0, p: 0, minWidth: 0 }}>
        {added.map((host) => (
          <Typography key={host} component="li" variant="body2" sx={{ overflowWrap: 'anywhere' }}>
            Will also be allowed: {hostEntryText(host, configFields)}
          </Typography>
        ))}
      </Box>
    )
  }
  if (anomaly.previous == null && anomaly.candidate == null) return null
  if (anomaly.code === 'pool_python_unfit' || anomaly.code === 'container_source_differs') return <Typography variant="body2">{anomaly.candidate}</Typography>
  return (
    <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace', overflowWrap: 'anywhere' }}>
      {anomalyValueText(anomaly.code, anomaly.previous, configFields)} → {anomalyValueText(anomaly.code, anomaly.candidate, configFields)}
    </Typography>
  )
}
