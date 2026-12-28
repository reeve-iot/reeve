import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'
import Grid from '@mui/material/Grid'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../../components/CapabilitySwitchedOffNotice'
import { useCanManageIntegrations, useIsCapabilityOn } from '../../auth/authStore'
import { getHealthTone } from '../../ui/statusTone'
import { formatIntegrationHealth } from '../integrations/helpers'
import type { MatterBridgeStatusResponse } from '../../../contracts/generated/plugins'
import { MatterBridgeShell } from './shared'
import { MatterBridgeDeploymentCard } from './MatterBridgeDeployment'
import { preflightTone, toneToChipColor } from './format'

interface ConfigDraft {
  enabled: boolean
  instanceId: string
  vendorId: string
  productId: string
  fabricLabel: string
  exposeCoordinators: boolean
  commandTimeoutMs: string
}

function draftFromStatus(status: MatterBridgeStatusResponse): ConfigDraft {
  const c = status.config
  return {
    enabled: c.enabled,
    instanceId: c.instanceId,
    vendorId: String(c.vendorId),
    productId: String(c.productId),
    fabricLabel: c.fabricLabel ?? '',
    exposeCoordinators: c.exposeCoordinators,
    commandTimeoutMs: String(c.commandTimeoutMs),
  }
}

function parseIntOrNull(value: string): number | null {
  const parsed = Number.parseInt(value, 10)
  return Number.isFinite(parsed) ? parsed : null
}

export function MatterBridgeOverviewPage() {
  const queryClient = useQueryClient()
  const pairingOn = useIsCapabilityOn('matterPairing')
  const canManage = useCanManageIntegrations()
  const writable = pairingOn && canManage
  const statusQuery = useQuery({
    queryKey: queryKeys.matterBridge.status,
    queryFn: ({ signal }) => apiClient.matterBridge.getStatus(signal),
  })

  const [draft, setDraft] = useState<ConfigDraft | null>(null)
  const config: ConfigDraft | null =
    draft ?? (statusQuery.data ? draftFromStatus(statusQuery.data) : null)
  const fieldsLocked = !writable || !config?.enabled

  function update(updater: (current: ConfigDraft) => ConfigDraft) {
    saveMutation.reset()
    setDraft((current) => updater(current ?? config!))
  }

  const saveMutation = useMutation({
    mutationFn: apiClient.matterBridge.updateConfig,
    onSuccess: () => {
      setDraft(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.status })
    },
  })

  if (statusQuery.error) {
    return (
      <MatterBridgeShell
        title="Bridge overview"
        subtitle="Expose your devices to Matter controllers over the local network."
        deploymentShown
      >
        <MatterBridgeDeploymentCard />
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Matter bridge status is unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{statusQuery.error.message}</Typography>
        </Alert>
      </MatterBridgeShell>
    )
  }

  const status = statusQuery.data
  const preflight = status?.preflight ?? []
  const preflightChecks = preflight.filter((item) => item.category === 'check')
  const deploymentChecklist = preflight.filter((item) => item.category === 'deployment')
  const failingChecks = preflightChecks.filter((item) => item.status.toLowerCase() === 'fail').length

  return (
    <MatterBridgeShell
      title="Bridge overview"
      subtitle="Expose your devices to Matter controllers over the local network."
      deploymentShown
    >
      <MatterBridgeDeploymentCard />
      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'flex-start', gap: 2 }}>
            <Box>
              <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
                Bridge health
              </Typography>
              <Typography variant="h6" sx={{ fontWeight: 600 }}>
                Current status of the Matter bridge sidecar link.
              </Typography>
              {status?.healthMessage && (
                <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
                  {status.healthMessage}
                </Typography>
              )}
            </Box>
            {status && (
              <Chip
                label={formatIntegrationHealth(status.healthStatus)}
                color={toneToChipColor(getHealthTone(status.healthStatus))}
                size="small"
              />
            )}
          </Stack>
        </CardContent>
      </Card>

      <Card elevation={1} sx={{ borderRadius: 2 }} data-testid="matter-preflight-panel">
        <CardContent sx={{ p: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Readiness checks
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            Conditions Reeve verifies before controllers can discover the bridge.
          </Typography>
          {failingChecks > 0 && (
            <Alert severity="error" sx={{ mb: 2 }}>
              {failingChecks} {failingChecks === 1 ? 'check is' : 'checks are'} failing. Controllers will not
              discover the bridge until {failingChecks === 1 ? 'it is' : 'these are'} resolved.
            </Alert>
          )}
          {preflightChecks.length === 0 ? (
            <Box sx={{ py: 3, textAlign: 'center' }}>
              <Typography variant="body2" color="textSecondary">No readiness checks reported.</Typography>
            </Box>
          ) : (
            <Stack spacing={0} divider={<Divider />}>
              {preflightChecks.map((item) => (
                <Box
                  key={item.key}
                  data-testid={`preflight-${item.key}`}
                  sx={{ py: 1.5, display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 2 }}
                >
                  <Box>
                    <Typography variant="body2" sx={{ fontWeight: 600 }}>{item.title}</Typography>
                    {item.detail && (
                      <Typography variant="caption" color="textSecondary">{item.detail}</Typography>
                    )}
                  </Box>
                  <Chip
                    label={item.status}
                    color={toneToChipColor(preflightTone(item.status))}
                    size="small"
                    sx={{ textTransform: 'capitalize' }}
                  />
                </Box>
              ))}
            </Stack>
          )}
        </CardContent>
      </Card>

      {deploymentChecklist.length > 0 && (
        <Card elevation={1} sx={{ borderRadius: 2 }} data-testid="matter-deployment-panel">
          <CardContent sx={{ p: 3 }}>
            <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
              Deployment checklist
            </Typography>
            <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
              Host &amp; network requirements you verify on the bridge host.
            </Typography>
            <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
              Reeve can&apos;t check these from the backend — they depend on how and where you run the sidecar.
              They&apos;re guidance, not failures, and don&apos;t block the bridge.
            </Typography>
            <Stack spacing={0} divider={<Divider />}>
              {deploymentChecklist.map((item) => (
                <Box
                  key={item.key}
                  data-testid={`preflight-${item.key}`}
                  sx={{ py: 1.5, display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 2 }}
                >
                  <Box>
                    <Typography variant="body2" sx={{ fontWeight: 600 }}>{item.title}</Typography>
                    {item.detail && (
                      <Typography variant="caption" color="textSecondary">{item.detail}</Typography>
                    )}
                  </Box>
                  <Chip
                    label={item.status}
                    color={item.status.toLowerCase() === 'pass' ? 'success' : 'default'}
                    size="small"
                    sx={{ textTransform: 'capitalize' }}
                  />
                </Box>
              ))}
            </Stack>
          </CardContent>
        </Card>
      )}

      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Bridge configuration
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            Enable the bridge and set its Matter identity. It connects to Reeve over the workload gateway automatically.
          </Typography>

          {pairingOn ? null : <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}
          {config === null ? (
            <Box sx={{ py: 3, textAlign: 'center' }}>
              <Typography variant="body2" color="textSecondary">Loading configuration…</Typography>
            </Box>
          ) : (
            <Box
              component="form"
              onSubmit={(event) => {
                event.preventDefault()
                saveMutation.mutate({
                  enabled: config.enabled,
                  instanceId: config.instanceId || null,
                  vendorId: parseIntOrNull(config.vendorId),
                  productId: parseIntOrNull(config.productId),
                  fabricLabel: config.fabricLabel || null,
                  exposeCoordinators: config.exposeCoordinators,
                  commandTimeoutMs: parseIntOrNull(config.commandTimeoutMs),
                })
              }}
            >
              <Stack spacing={2}>
                <FormControlLabel
                  control={
                    <Checkbox
                      checked={config.enabled}
                      disabled={!writable}
                      onChange={(event) => update((current) => ({ ...current, enabled: event.target.checked }))}
                    />
                  }
                  label="Enable Matter bridge"
                />

                <Grid container spacing={1.5}>
                  <Grid size={{ xs: 12, sm: 6 }}>
                    <TextField
                      label="Instance ID"
                      size="small"
                      value={config.instanceId}
                      disabled={fieldsLocked}
                      onChange={(event) => update((current) => ({ ...current, instanceId: event.target.value }))}
                      helperText="Run multiple bridge identities/sidecars by giving each a distinct instance ID."
                      fullWidth
                    />
                  </Grid>
                  <Grid size={{ xs: 12, sm: 6 }}>
                    <TextField
                      label="Fabric label"
                      size="small"
                      value={config.fabricLabel}
                      disabled={fieldsLocked}
                      onChange={(event) => update((current) => ({ ...current, fabricLabel: event.target.value }))}
                      fullWidth
                    />
                  </Grid>
                  <Grid size={{ xs: 12, sm: 4 }}>
                    <TextField
                      label="Vendor ID"
                      size="small"
                      value={config.vendorId}
                      disabled={fieldsLocked}
                      onChange={(event) => update((current) => ({ ...current, vendorId: event.target.value }))}
                      helperText="Test default — use Google's free-console test VID for Google Home."
                      fullWidth
                    />
                  </Grid>
                  <Grid size={{ xs: 12, sm: 4 }}>
                    <TextField
                      label="Product ID"
                      size="small"
                      value={config.productId}
                      disabled={fieldsLocked}
                      onChange={(event) => update((current) => ({ ...current, productId: event.target.value }))}
                      fullWidth
                    />
                  </Grid>
                  <Grid size={{ xs: 12, sm: 4 }}>
                    <TextField
                      label="Command timeout (ms)"
                      type="number"
                      size="small"
                      value={config.commandTimeoutMs}
                      disabled={fieldsLocked}
                      onChange={(event) => update((current) => ({ ...current, commandTimeoutMs: event.target.value }))}
                      fullWidth
                    />
                  </Grid>
                </Grid>

                <FormControlLabel
                  control={
                    <Checkbox
                      checked={config.exposeCoordinators}
                      disabled={fieldsLocked}
                      onChange={(event) => update((current) => ({ ...current, exposeCoordinators: event.target.checked }))}
                    />
                  }
                  label={
                    <Box>
                      <Typography variant="body2">Expose Coordinators by default</Typography>
                      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                        Individual Coordinators can also be opted in per-device on the Devices tab.
                      </Typography>
                    </Box>
                  }
                />

                {saveMutation.isError && (
                  <Alert severity="error">{(saveMutation.error as Error).message}</Alert>
                )}
                {saveMutation.isSuccess && <Alert severity="success">Bridge settings saved.</Alert>}

                {canManage ? (
                  <Stack direction="row" spacing={1}>
                    <Button
                      type="submit"
                      variant="contained"
                      disabled={!pairingOn || saveMutation.isPending}
                      title={pairingOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
                    >
                      {saveMutation.isPending ? 'Saving…' : 'Save bridge settings'}
                    </Button>
                  </Stack>
                ) : null}
              </Stack>
            </Box>
          )}
        </CardContent>
      </Card>
    </MatterBridgeShell>
  )
}
