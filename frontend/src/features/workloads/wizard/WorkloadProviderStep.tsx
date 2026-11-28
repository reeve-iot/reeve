import { useEffect, useMemo, useRef, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import {
  Alert,
  Box,
  Button,
  Card,
  CardContent,
  Chip,
  CircularProgress,
  Divider,
  Link,
  Stack,
  Typography,
} from '@mui/material'
import CheckCircleIcon from '@mui/icons-material/CheckCircle'
import ErrorIcon from '@mui/icons-material/Error'
import WifiTetheringIcon from '@mui/icons-material/WifiTethering'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import type { WorkloadProvider } from '../../../contracts/workloadProvider'
import type {
  WorkloadProviderInfo,
  WorkloadProviderProbeResult,
} from '../../../contracts/generated/workloads'
import type { WorkloadWizardStepProps } from './wizardTypes'
import { providerLabel } from '../providerLabels'
import { WORKLOAD_SETTINGS_PATH } from '../workloadSettingsPath'

const PROVIDER_BLURBS: Partial<Record<WorkloadProvider, string>> = {
  kubernetes: 'Deploy each workload as a managed Kubernetes pod that Reeve reconciles.',
  docker: 'Run workloads as local Docker containers.',
  manual: 'Reeve renders artifacts you run yourself; sidecars connect back over the gateway.',
}

const INTEGRATIONS_MANAGE = 'integrations.manage'

function ProbeFact({ label, value }: { label: string; value: boolean | null | undefined }) {
  if (value === null || value === undefined) return null
  return (
    <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
      {value ? (
        <CheckCircleIcon fontSize="small" color="success" />
      ) : (
        <ErrorIcon fontSize="small" color="error" />
      )}
      <Typography variant="body2">{label}</Typography>
    </Stack>
  )
}

function ProbeResultView({ result }: { result: WorkloadProviderProbeResult }) {
  if (!result.probeAvailable) {
    return (
      <Alert severity="info" sx={{ mt: 1 }}>
        {result.message ?? 'No live probe is available for this provider in this build.'}
      </Alert>
    )
  }

  return (
    <Box sx={{ mt: 1 }} data-testid={`probe-result-${result.provider}`}>
      <Stack spacing={0.5}>
        <ProbeFact label="API server reachable" value={result.apiServerReachable} />
        <ProbeFact label="Can list nodes" value={result.canListNodes} />
        <ProbeFact label="Gateway reachable" value={result.gatewayReachable} />
        <ProbeFact label="WebSocket upgrade supported" value={result.webSocketUpgradeSupported} />

        {result.storageClasses && result.storageClasses.length > 0 && (
          <Box>
            <Typography variant="body2" color="textSecondary">
              Storage classes:
            </Typography>
            <Stack direction="row" spacing={0.5} useFlexGap sx={{ flexWrap: 'wrap', mt: 0.5 }}>
              {result.storageClasses.map((sc) => (
                <Chip key={sc} size="small" label={sc} />
              ))}
            </Stack>
          </Box>
        )}

        {result.psaEnforcementLabels && Object.keys(result.psaEnforcementLabels).length > 0 && (
          <Box>
            <Typography variant="body2" color="textSecondary">
              Pod Security enforcement:
            </Typography>
            <Stack direction="row" spacing={0.5} useFlexGap sx={{ flexWrap: 'wrap', mt: 0.5 }}>
              {Object.entries(result.psaEnforcementLabels).map(([k, v]) => (
                <Chip key={k} size="small" label={`${k}=${v}`} />
              ))}
            </Stack>
          </Box>
        )}

        {result.dockerApiVersion && (
          <Typography variant="body2">Docker API: {result.dockerApiVersion}</Typography>
        )}
        {result.registryPullAuthResult && (
          <Typography variant="body2">Registry pull: {result.registryPullAuthResult}</Typography>
        )}

        {result.warnings && result.warnings.length > 0 && (
          <Alert severity="warning" sx={{ mt: 0.5 }}>
            <Stack spacing={0.25}>
              {result.warnings.map((w, i) => (
                <span key={i}>{w}</span>
              ))}
            </Stack>
          </Alert>
        )}

        {result.message && (
          <Typography variant="body2" color="textSecondary">
            {result.message}
          </Typography>
        )}
      </Stack>
    </Box>
  )
}

function ProviderCard({
  info,
  effective,
}: {
  info: WorkloadProviderInfo
  effective: boolean
}) {
  const [probe, setProbe] = useState<WorkloadProviderProbeResult | null>(null)

  const testMutation = useMutation({
    mutationFn: () => apiClient.workloads.orchestratorSettings.test({ provider: info.provider }),
    onSuccess: (result) => setProbe(result),
  })

  const unavailable = !info.compiledIn
  const notUsed = !effective && !unavailable

  return (
    <Card
      variant="outlined"
      data-testid={`provider-card-${info.provider}`}
      sx={{
        borderColor: effective ? 'primary.main' : undefined,
        borderWidth: effective ? 2 : 1,
        opacity: effective ? 1 : 0.65,
      }}
    >
      <CardContent>
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
          <Typography variant={effective ? 'h6' : 'subtitle1'}>
            {providerLabel(info.provider, [info])}
          </Typography>
          {effective && <Chip size="small" color="primary" label="In use" />}
          {notUsed && <Chip size="small" variant="outlined" label="Not used" />}
          {unavailable && <Chip size="small" label="Unavailable" />}
        </Stack>

        <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
          {PROVIDER_BLURBS[info.provider]}
        </Typography>

        {effective && (
          <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
            This plugin&apos;s workloads will be deployed here.
          </Typography>
        )}
        {notUsed && (
          <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
            Available in this build, but not the provider Reeve is configured to use.
          </Typography>
        )}

        {unavailable && info.unavailableReason && (
          <Alert severity="info" sx={{ mt: 1 }}>
            {info.unavailableReason}
          </Alert>
        )}

        {effective && !unavailable && (
          <Stack direction="row" spacing={1} sx={{ mt: 1.5 }}>
            <Button
              variant="text"
              size="small"
              startIcon={
                testMutation.isPending ? <CircularProgress size={14} /> : <WifiTetheringIcon />
              }
              disabled={testMutation.isPending}
              onClick={() => testMutation.mutate()}
            >
              Test connection
            </Button>
          </Stack>
        )}

        {testMutation.isError && (
          <Alert severity="error" sx={{ mt: 1 }}>
            Probe failed. The provider may be unreachable right now — check the settings page.
          </Alert>
        )}

        {probe && <ProbeResultView result={probe} />}
      </CardContent>
    </Card>
  )
}

export function WorkloadProviderStep({
  state,
  patch,
  onValidityChange,
  userPermissions,
}: WorkloadWizardStepProps) {
  const canReachSettings = userPermissions.includes(INTEGRATIONS_MANAGE)

  const settingsQuery = useQuery({
    queryKey: workloadQueryKeys.orchestratorSettings,
    queryFn: ({ signal }) => apiClient.workloads.orchestratorSettings.get(signal),
  })

  const providers = useMemo(
    () => settingsQuery.data?.providers ?? [],
    [settingsQuery.data],
  )

  const effectiveProvider = settingsQuery.data?.effectiveProvider ?? null

  const orderedProviders = useMemo(
    () => [
      ...providers.filter((p) => p.provider === effectiveProvider),
      ...providers.filter((p) => p.provider !== effectiveProvider),
    ],
    [providers, effectiveProvider],
  )

  const effectiveCompiledIn = useMemo(
    () => (effectiveProvider !== null ? providers.some((p) => p.provider === effectiveProvider && p.compiledIn) : false),
    [providers, effectiveProvider],
  )

  const boundRef = useRef(false)
  useEffect(() => {
    if (boundRef.current) return
    if (!settingsQuery.data) return
    if (effectiveProvider !== null && effectiveCompiledIn && state.provider !== effectiveProvider) {
      boundRef.current = true
      patch({ provider: effectiveProvider })
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [settingsQuery.data, effectiveCompiledIn])

  useEffect(() => {
    if (settingsQuery.isError) {
      onValidityChange({
        canAdvance: false,
        blockingReason: 'Could not load the provider catalog. Retry, or check the orchestrator settings.',
      })
    } else if (settingsQuery.isLoading) {
      onValidityChange({ canAdvance: false, blockingReason: 'Loading the configured provider…' })
    } else if (effectiveProvider === null || !effectiveCompiledIn) {
      onValidityChange({
        canAdvance: false,
        blockingReason: 'No usable orchestration provider is configured. Configure one on the Workloads settings page first.',
      })
    } else if (state.provider === effectiveProvider) {
      onValidityChange({ canAdvance: true })
    } else {
      onValidityChange({ canAdvance: false, blockingReason: 'Preparing the configured provider…' })
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [state.provider, effectiveProvider, effectiveCompiledIn, settingsQuery.isError, settingsQuery.isLoading])

  if (settingsQuery.isLoading) {
    return (
      <Stack sx={{ alignItems: 'center', py: 4 }}>
        <CircularProgress />
        <Typography variant="body2" sx={{ mt: 1 }}>
          Loading the configured provider…
        </Typography>
      </Stack>
    )
  }

  if (settingsQuery.isError) {
    return (
      <Alert severity="error">
        Could not load the orchestrator provider catalog. This step cannot proceed until the
        catalog is available.
      </Alert>
    )
  }

  return (
    <Box>
      <Alert severity="info" icon={false} sx={{ mb: 2 }} data-testid="provider-step-readonly-notice">
        <Typography variant="body2">
          <strong>This step is informational — there is nothing to choose here.</strong> Every workload on
          this Reeve runs on one global orchestration provider, not one picked per plugin. The provider in
          use is shown first below; you can test its connection here, and the next step checks its
          prerequisites.
        </Typography>
        <Typography variant="body2" sx={{ mt: 1 }}>
          {canReachSettings ? (
            <>
              To use a different one, change it under{' '}
              <Link href={WORKLOAD_SETTINGS_PATH} target="_blank" rel="noopener">
                Integrations → Workloads
              </Link>{' '}
              (opens in a new tab, so this install is not lost). Switching is refused while workloads still
              run on the current provider.
            </>
          ) : (
            <>
              To use a different one, ask an administrator to change it under Integrations → Workloads —
              changing the provider needs the <code>{INTEGRATIONS_MANAGE}</code> permission.
            </>
          )}
        </Typography>
      </Alert>

      {(effectiveProvider === null || !effectiveCompiledIn) && (
        <Alert severity="warning" sx={{ mb: 2 }} data-testid="provider-configure-hint">
          {effectiveProvider === null
            ? 'No orchestration provider is configured for this build.'
            : `The configured provider (${providerLabel(effectiveProvider, providers)}) is not available in this build.`}{' '}
          {canReachSettings ? (
            <>
              Configure a usable provider under{' '}
              <Link href={WORKLOAD_SETTINGS_PATH} target="_blank" rel="noopener">
                Integrations → Workloads
              </Link>
              , then return here.
            </>
          ) : (
            <>Ask an administrator to configure a usable provider under Integrations → Workloads.</>
          )}
        </Alert>
      )}

      <Stack spacing={2}>
        {orderedProviders.map((info) => (
          <ProviderCard
            key={info.provider}
            info={info}
            effective={info.provider === effectiveProvider}
          />
        ))}
      </Stack>

      {providers.length === 0 && (
        <>
          <Divider sx={{ my: 2 }} />
          <Alert severity="warning">
            No orchestration providers are compiled into this build.
          </Alert>
        </>
      )}
    </Box>
  )
}
