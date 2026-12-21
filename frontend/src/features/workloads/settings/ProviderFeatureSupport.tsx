import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type {
  WorkloadFeature,
  WorkloadFeatureSupport,
  WorkloadProviderInfo,
} from '../../../contracts/generated/workloads'

const featureLabels: Record<WorkloadFeature, string> = {
  'workload.perNode': 'One replica per node',
  'workload.scanPerNode': 'Scan on every node',
  'resources.cpuRequest': 'CPU request',
  'placement.nodeSelector': 'Node selector',
  'network.hostPort': 'Host ports',
  'network.operatorNetworks': 'Operator networks',
  'security.userNamespace': 'User namespace',
  'security.appArmor': 'AppArmor profile',
  'storage.sizedVolumes': 'Sized volumes',
  'storage.storageClass': 'Storage class',
  'config.configMapMounts': 'ConfigMap mounts',
  'health.http': 'HTTP health checks',
  'escape.podPatch': 'Pod patch',
  'workload.replicas': 'Several replicas',
  'network.externalService': 'Publishing ports outside',
  'privileges.deviceResources': 'Device plugin resources',
  'storage.diskScratch': 'Disk scratch size bound',
  'resources.unbounded': 'Running without resource requests',
}

const groups: ReadonlyArray<{ support: WorkloadFeatureSupport; title: string; color: 'success' | 'warning' | 'default' }> = [
  { support: 'supported', title: 'Supported', color: 'success' },
  { support: 'dependsOnInstallation', title: 'Depends on this installation', color: 'warning' },
  { support: 'unsupported', title: 'Falls back', color: 'default' },
]

export function ProviderFeatureSupport({ info }: { info: WorkloadProviderInfo | undefined }) {
  const features = Object.entries(info?.features ?? {})
  if (features.length === 0) return null
  return (
    <Box data-testid="provider-feature-support" sx={{ mb: 2 }}>
      <Typography variant="subtitle2" gutterBottom>
        Feature support
      </Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
        A workload that asks for a feature the provider lacks still deploys: it runs with a fallback, and the
        workload and its preflight say what was left out.
      </Typography>
      <Stack spacing={1}>
        {groups.map(({ support, title, color }) => {
          const names = features.filter(([, value]) => value === support).map(([name]) => name)
          if (names.length === 0) return null
          return (
            <Box key={support} data-testid={`provider-features-${support}`}>
              <Typography variant="caption" color="textSecondary">
                {title}
              </Typography>
              <Stack direction="row" spacing={0.5} useFlexGap sx={{ flexWrap: 'wrap', mt: 0.5 }}>
                {names.map((name) => (
                  <Chip key={name} size="small" color={color} variant="outlined" label={(featureLabels as Record<string, string>)[name] ?? name} />
                ))}
              </Stack>
            </Box>
          )
        })}
      </Stack>
    </Box>
  )
}
