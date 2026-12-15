import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import type { WorkloadProvider } from '../../../contracts/workloadProvider'
import type {
  WorkloadProviderInfo,
  WorkloadProviderProbeResult,
} from '../../../contracts/generated/workloads'
import { providerLabel } from '../providerLabels'
import { ProviderFeatureSupport } from './ProviderFeatureSupport'

export function ProviderProbePanel({
  provider,
  providers,
  canApprove,
}: {
  provider: WorkloadProvider
  providers: ReadonlyArray<WorkloadProviderInfo>
  canApprove: boolean
}) {
  const [target, setTarget] = useState<WorkloadProvider>(provider)

  const probeMutation = useMutation({
    mutationFn: (probeProvider: WorkloadProvider) =>
      apiClient.workloads.orchestratorSettings.test({ provider: probeProvider }),
  })

  const result = probeMutation.data

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }}>
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Connectivity probe
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Test a provider
        </Typography>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          Runs a live capability probe — reachability, storage classes, Pod-Security-Admission / quota
          enforcement, and registry pull auth where applicable. Defaults to the effective provider; pick
          another to preflight it before switching.
        </Typography>

        <Stack direction="row" spacing={1} sx={{ mb: 2, alignItems: 'center', flexWrap: 'wrap', rowGap: 1 }}>
          <FormControl size="small" sx={{ minWidth: 220 }}>
            <InputLabel id="probe-provider-label">Provider to test</InputLabel>
            <Select
              labelId="probe-provider-label"
              label="Provider to test"
              value={target}
              onChange={(e) => setTarget(e.target.value as WorkloadProvider)}
              data-testid="probe-provider-select"
            >
              {providers.map(({ provider: p }) => (
                <MenuItem key={p} value={p}>
                  {providerLabel(p, providers)}
                  {p === provider ? ' (effective)' : ''}
                </MenuItem>
              ))}
            </Select>
          </FormControl>
          <Button
            variant="outlined"
            onClick={() => probeMutation.mutate(target)}
            disabled={probeMutation.isPending || !canApprove}
          >
            {probeMutation.isPending ? 'Testing…' : 'Test provider'}
          </Button>
          {!canApprove && (
            <Typography variant="caption" color="textSecondary">
              Requires the <code>workloads.approve</code> permission.
            </Typography>
          )}
        </Stack>

        <ProviderFeatureSupport info={providers.find((p) => p.provider === target)} />

        {probeMutation.isError && (
          <Alert severity="error" role="alert" sx={{ mb: 2 }}>
            {(probeMutation.error as Error).message}
          </Alert>
        )}

        {result && <ProbeResult result={result} />}
      </CardContent>
    </Card>
  )
}

function ProbeResult({ result }: { result: WorkloadProviderProbeResult }) {
  const connectionFailed = result.connectionFailed === true
  const capabilityLimited =
    !connectionFailed && result.apiServerReachable === true && result.canListNodes === false
  return (
    <Box data-testid="probe-result">
      <Stack direction="row" spacing={1} sx={{ mb: 1, alignItems: 'center', flexWrap: 'wrap', rowGap: 1 }}>
        <Chip
          size="small"
          label={result.probeAvailable ? 'Probe available' : 'Probe unavailable'}
          color={result.probeAvailable ? 'success' : 'default'}
        />
        <Chip size="small" label={result.provider} variant="outlined" />
      </Stack>

      {connectionFailed && result.message && (
        <Alert severity="error" role="alert" sx={{ mb: 1 }} data-testid="probe-connection-failure">
          {result.message}
        </Alert>
      )}

      {capabilityLimited && (
        <Alert severity="warning" role="alert" sx={{ mb: 1 }} data-testid="probe-capability-warning">
          Connected. Node/storage-class inspection is unavailable — apply the optional read-only ClusterRole on the
          remote cluster if you want the node picker and storage-class dropdown populated.
        </Alert>
      )}

      {result.message && !connectionFailed && (
        <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
          {result.message}
        </Typography>
      )}

      {result.probeAvailable && (
        <Stack spacing={0.75} divider={<Divider flexItem />}>
          <BoolFinding label="API server reachable" value={result.apiServerReachable} />
          <BoolFinding label="Can list nodes" value={result.canListNodes} />
          {result.canListNodes != null && !connectionFailed && (
            <StorageClassesFinding storageClasses={result.storageClasses} hintShownAbove={capabilityLimited} />
          )}
          {result.psaEnforcementLabels && Object.keys(result.psaEnforcementLabels).length > 0 && (
            <Finding label="Pod Security Admission">
              <Stack spacing={0.25}>
                {Object.entries(result.psaEnforcementLabels).map(([key, value]) => (
                  <Typography key={key} variant="caption" sx={{ fontFamily: 'monospace' }}>
                    {key}={value}
                  </Typography>
                ))}
              </Stack>
            </Finding>
          )}
          {result.dockerApiVersion && <Finding label="Docker API version">{result.dockerApiVersion}</Finding>}
          {result.registryPullAuthResult && (
            <Finding label="Registry pull auth">{result.registryPullAuthResult}</Finding>
          )}
          <BoolFinding label="Gateway reachable" value={result.gatewayReachable} />
          <BoolFinding label="WebSocket upgrade supported" value={result.webSocketUpgradeSupported} />
          {result.warnings && result.warnings.length > 0 && (
            <Finding label="Warnings">
              <Stack spacing={0.25}>
                {result.warnings.map((w, i) => (
                  <Typography key={i} variant="caption" color="warningText">
                    {w}
                  </Typography>
                ))}
              </Stack>
            </Finding>
          )}
        </Stack>
      )}
    </Box>
  )
}

function StorageClassesFinding({
  storageClasses,
  hintShownAbove,
}: {
  storageClasses: readonly string[] | null
  hintShownAbove: boolean
}) {
  return (
    <Finding label="Storage classes">
      {storageClasses === null ? (
        <Typography variant="body2" color="textSecondary" data-testid="probe-storage-classes-unreadable">
          {hintShownAbove ? (
            'Cannot be listed'
          ) : (
            <>
              Cannot be listed: Reeve may not read the cluster&apos;s storage classes. Enable the optional read-only
              ClusterRole (<code>workloads.kubernetes.clusterRole.enabled</code>), or apply it on a remote cluster.
            </>
          )}
        </Typography>
      ) : storageClasses.length === 0 ? (
        <Typography variant="body2" color="textSecondary">
          None on this cluster
        </Typography>
      ) : (
        <Stack direction="row" spacing={0.5} sx={{ flexWrap: 'wrap', rowGap: 0.5 }}>
          {storageClasses.map((sc) => (
            <Chip key={sc} size="small" label={sc} variant="outlined" />
          ))}
        </Stack>
      )}
    </Finding>
  )
}

function Finding({ label, children }: { label: string; children: React.ReactNode }) {
  return (
    <Box sx={{ py: 0.5, display: 'flex', gap: 2, alignItems: 'flex-start', justifyContent: 'space-between' }}>
      <Typography variant="body2" sx={{ fontWeight: 600, minWidth: 180 }}>
        {label}
      </Typography>
      <Box sx={{ textAlign: 'right' }}>{children}</Box>
    </Box>
  )
}

function BoolFinding({ label, value }: { label: string; value: boolean | null | undefined }) {
  if (value === null || value === undefined) {
    return null
  }
  return (
    <Finding label={label}>
      <Chip size="small" label={value ? 'Yes' : 'No'} color={value ? 'success' : 'error'} />
    </Finding>
  )
}
