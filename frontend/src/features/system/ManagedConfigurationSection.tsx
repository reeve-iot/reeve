import { Alert, Chip, Paper, Stack, Typography } from '@mui/material'
import { capabilitySwitches, type CapabilitySwitch } from '../../contracts/capabilitySwitches'
import { Timestamp } from '../../lib/Timestamp'
import { useSystemStatus } from './useSystemStatus'

export function ManagedConfigurationSection() {
  const { data } = useSystemStatus()
  const managed = data?.managedFeatures ?? []
  const failure = data?.configurationError
  const capabilities = data?.capabilities
  const afterRestart = data?.capabilitiesAfterRestart
  if (managed.length === 0 && !capabilities && !failure) return null
  return (
    <Stack spacing={1.5} data-testid="managed-configuration">
      {failure ? (
        <Alert severity="error">
          {failure.feature === 'oidc-local-login'
            ? `A rule of the OIDC configuration is not met: ${failure.reason.replace(/\.$/, '')}.`
            : failure.feature === 'files'
              ? `A file of the managed configuration could not be read: ${failure.reason.replace(/\.$/, '')}. No part of the change is applied; the last valid configuration stays in force.`
              : `The configuration of ${failure.feature} could not be applied: ${failure.reason.replace(/\.$/, '')}. No part of the change is applied; the last valid configuration stays in force.`}{' '}
          <Timestamp value={failure.atUtc} />
        </Alert>
      ) : null}
      {managed.length > 0 || capabilities ? (
        <Paper variant="outlined" sx={{ p: 2 }}>
          <Typography variant="subtitle2" component="h3" sx={{ fontWeight: 700, mb: 1 }}>Managed by the deployment configuration</Typography>
          {managed.length > 0 ? (
            <Stack direction="row" useFlexGap sx={{ flexWrap: 'wrap', gap: 1 }}>
              {managed.map((feature) => <Chip key={feature} size="small" variant="outlined" label={feature} />)}
            </Stack>
          ) : null}
          {capabilities ? (
            <Stack sx={{ mt: 1 }} data-testid="managed-capabilities">
              {(Object.keys(capabilitySwitches) as CapabilitySwitch[]).map((key) => {
                const on = capabilities[key] !== false
                const onAfterRestart = afterRestart ? afterRestart[key] !== false : on
                return (
                  <Typography key={key} variant="body2">
                    {capabilitySwitches[key].label}: {on ? 'available' : 'turned off by the deployment'}
                    {onAfterRestart === on ? null : ` · ${onAfterRestart ? 'on' : 'off'} after restart`}
                  </Typography>
                )
              })}
            </Stack>
          ) : null}
        </Paper>
      ) : null}
    </Stack>
  )
}
