import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import FormControlLabel from '@mui/material/FormControlLabel'
import Grid from '@mui/material/Grid'
import Paper from '@mui/material/Paper'
import Snackbar from '@mui/material/Snackbar'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { featureKeys } from '../../../contracts/featureKeys'
import { ManagedFeatureNotice } from '../../../components/ManagedFeatureNotice'
import { ManagedCheckbox, ManagedSection, ManagedTextField } from '../../../components/ManagedSection'
import { useAuthStore, useIsFeatureManaged } from '../../auth/authStore'
import { authorizationEndpointPinsPrompt, normalizeKind, useIntegrationsQuery } from './helpers'
import { IntegrationHealthCard, IntegrationsPageShell } from './shared'

interface EditableOidcSettings {
  enabled: boolean
  disableLocalLogin: boolean
  providers: EditableOidcProvider[]
}

interface EditableOidcProvider {
  id?: string
  name: string
  issuer: string
  authorizationEndpoint: string
  tokenEndpoint: string
  clientId: string
  clientSecret: string
  clientSecretManagedByDeployment: boolean
  scope: string
  callbackPath: string
  autoProvisionUsers: boolean
  useIdpRoles: boolean
  rolesClaimName: string
  trustEmailForLinking: boolean
  skipTwoFactor: boolean
}

export function OidcIntegrationPage() {
  const canManageIntegrations = useAuthStore((state) => state.user?.permissions.includes('integrations.manage') ?? false)
  const managed = useIsFeatureManaged(featureKeys.oidc)
  const integrationsQuery = useIntegrationsQuery()
  const [oidcDraft, setOidcDraft] = useState<EditableOidcSettings | null>(null)
  const [savedNotice, setSavedNotice] = useState(false)

  const savedSettings: EditableOidcSettings = integrationsQuery.data
    ? {
        enabled: integrationsQuery.data.oidc.enabled,
        disableLocalLogin: integrationsQuery.data.oidc.disableLocalLogin,
        providers: integrationsQuery.data.oidc.providers.map((provider) => ({
          id: provider.id,
          name: provider.name,
          issuer: provider.issuer,
          authorizationEndpoint: provider.authorizationEndpoint,
          tokenEndpoint: provider.tokenEndpoint,
          clientId: provider.clientId,
          clientSecret: '',
          clientSecretManagedByDeployment: provider.clientSecretManagedByDeployment,
          scope: provider.scope,
          callbackPath: provider.callbackPath,
          autoProvisionUsers: provider.autoProvisionUsers,
          useIdpRoles: provider.useIdpRoles,
          rolesClaimName: provider.rolesClaimName ?? 'roles',
          trustEmailForLinking: provider.trustEmailForLinking,
          skipTwoFactor: provider.skipTwoFactor,
        })),
      }
    : { enabled: false, disableLocalLogin: false, providers: [] }
  const oidcSettings = managed ? savedSettings : (oidcDraft ?? savedSettings)
  const isDirty = !managed && oidcDraft !== null && JSON.stringify(oidcDraft) !== JSON.stringify(savedSettings)
  const administratorHasLinkedIdentity = integrationsQuery.data?.oidc.administratorHasLinkedIdentity ?? true

  const oidcStatuses = (integrationsQuery.data?.statuses ?? []).filter((s) => normalizeKind(s.kind) === 'oidc')
  const oidcEnabled = oidcSettings.enabled
  const oidcDisableLocalLogin = oidcSettings.disableLocalLogin
  const oidcProviders = oidcSettings.providers
  const oidcProviderCount = oidcProviders.length

  function updateOidcProvider(index: number, updater: (provider: EditableOidcProvider) => EditableOidcProvider) {
    setOidcDraft((current) => ({
      ...(current ?? oidcSettings),
      providers: (current?.providers ?? oidcProviders).map((provider, providerIndex) =>
        providerIndex === index ? updater(provider) : provider,
      ),
    }))
  }

  const updateOidcMutation = useMutation({
    mutationFn: apiClient.integrations.updateOidc,
    onSuccess: async () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.auth.oidcProviders })
      await queryClient.invalidateQueries({ queryKey: queryKeys.integrations })
      setOidcDraft(null)
      setSavedNotice(true)
    },
  })

  return (
    <IntegrationsPageShell
      title="OpenID Connect single sign-on"
      subtitle="Federate sign-in to Authentik, Authelia, and other standards-compliant issuers."
      error={integrationsQuery.error}
      canManage={canManageIntegrations}
    >
      <IntegrationHealthCard statuses={oidcStatuses} />

      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            OIDC federation
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            Provider list for Authentik, Authelia, and other standards-compliant issuers.
          </Typography>

          {managed ? <ManagedFeatureNotice sx={{ my: 2 }} /> : null}

          <ManagedSection managed={managed}>
          <Box
            component="form"
            onSubmit={(event) => {
              event.preventDefault()
              if (managed) return
              updateOidcMutation.mutate({
                enabled: oidcEnabled,
                disableLocalLogin: oidcDisableLocalLogin,
                providers: oidcProviders.map((provider) => ({
                  id: provider.id,
                  name: provider.name,
                  issuer: provider.issuer,
                  authorizationEndpoint: provider.authorizationEndpoint,
                  tokenEndpoint: provider.tokenEndpoint,
                  clientId: provider.clientId,
                  clientSecret: provider.clientSecret || null,
                  scope: provider.scope,
                  callbackPath: provider.callbackPath || null,
                  autoProvisionUsers: provider.autoProvisionUsers,
                  useIdpRoles: provider.useIdpRoles,
                  rolesClaimName: provider.useIdpRoles ? provider.rolesClaimName : null,
                  trustEmailForLinking: provider.trustEmailForLinking,
                  skipTwoFactor: provider.skipTwoFactor,
                })),
              })
            }}
          >
            <Stack spacing={2}>
              <Stack direction="row" spacing={3} sx={{ alignItems: 'center' }}>
                <FormControlLabel
                  control={
                    <ManagedCheckbox
                      checked={oidcEnabled}
                      onChange={(event) =>
                        setOidcDraft((current) => ({ ...(current ?? oidcSettings), enabled: event.target.checked }))
                      }
                    />
                  }
                  label="Enable OIDC sign-in"
                />

                <FormControlLabel
                  control={
                    <ManagedCheckbox
                      checked={oidcDisableLocalLogin}
                      disabled={!oidcEnabled}
                      onChange={(event) =>
                        setOidcDraft((current) => ({
                          ...(current ?? oidcSettings),
                          disableLocalLogin: event.target.checked,
                        }))
                      }
                    />
                  }
                  label={
                    <Box>
                      <Typography variant="body2">Disable standard login</Typography>
                      {!oidcEnabled && (
                        <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                          OIDC must be enabled first
                        </Typography>
                      )}
                    </Box>
                  }
                />
              </Stack>

              {oidcDisableLocalLogin && !administratorHasLinkedIdentity && (
                <Alert severity="warning" sx={{ mb: 2 }}>
                  Standard login can only be disabled when at least one administrator has a linked OIDC identity.
                </Alert>
              )}

              {managed ? null : <Stack direction="row" spacing={1}>
                <Button
                  type="button"
                  variant="outlined"
                  onClick={() =>
                    setOidcDraft((current) => ({
                      ...(current ?? oidcSettings),
                      providers: [
                        ...(current?.providers ?? oidcProviders),
                        {
                          name: '',
                          issuer: '',
                          authorizationEndpoint: '',
                          tokenEndpoint: '',
                          clientId: '',
                          clientSecret: '',
                          clientSecretManagedByDeployment: false,
                          scope: 'openid profile email',
                          callbackPath: '/oidc/callback',
                          autoProvisionUsers: true,
                          useIdpRoles: false,
                          rolesClaimName: 'roles',
                          trustEmailForLinking: false,
                          skipTwoFactor: false,
                        },
                      ],
                    }))
                  }
                >
                  Add provider
                </Button>
                <Button type="submit" variant="contained" disabled={!isDirty || updateOidcMutation.isPending}>
                  {updateOidcMutation.isPending
                    ? 'Saving…'
                    : oidcProviderCount > 0
                      ? `Save OIDC settings (${oidcProviderCount} provider${oidcProviderCount === 1 ? '' : 's'})`
                      : 'Save OIDC settings'}
                </Button>
              </Stack>}
            </Stack>
          </Box>

          {oidcProviders.length === 0 ? (
            integrationsQuery.data === undefined ? null : <Box sx={{ py: 3, textAlign: 'center', mt: 2 }}>
              <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }}>No providers configured</Typography>
              <Typography variant="body2" color="textSecondary">
                {managed
                  ? 'The deployment configuration declares no sign-in providers.'
                  : 'Add a provider to let people sign in with an external account.'}
              </Typography>
            </Box>
          ) : (
            <Stack spacing={2} sx={{ mt: 2 }}>
              {oidcProviders.map((provider, index) => (
                <Paper key={`${provider.id ?? 'new'}-${index}`} variant="outlined" sx={{ p: 2, borderRadius: 1.5 }}>
                  <Stack spacing={1.5}>
                    <Grid container spacing={1.5}>
                      <Grid size={{ xs: 12, sm: 6 }}>
                        <ManagedTextField
                          label="Name"
                          size="small"
                          value={provider.name}
                          onChange={(event) => updateOidcProvider(index, (item) => ({ ...item, name: event.target.value }))}
                          fullWidth
                        />
                      </Grid>
                      <Grid size={{ xs: 12, sm: 6 }}>
                        <ManagedTextField
                          label="Issuer"
                          size="small"
                          value={provider.issuer}
                          onChange={(event) => updateOidcProvider(index, (item) => ({ ...item, issuer: event.target.value }))}
                          fullWidth
                        />
                      </Grid>
                      <Grid size={{ xs: 12, sm: 6 }}>
                        <ManagedTextField
                          label="Authorization endpoint"
                          size="small"
                          value={provider.authorizationEndpoint}
                          onChange={(event) =>
                            updateOidcProvider(index, (item) => ({ ...item, authorizationEndpoint: event.target.value }))
                          }
                          fullWidth
                          helperText={
                            authorizationEndpointPinsPrompt(provider.authorizationEndpoint)
                              ? 'This endpoint sets its own "prompt", so Reeve cannot add "prompt=login" to '
                                + 'sign-in — a repeated parameter is an invalid_request at the IdP. Sign-ins '
                                + 'from the mobile app can then complete silently off an existing session at '
                                + 'your IdP, which is the check that stops a hostile app starting one. '
                                + '"prompt=none" gives that up entirely. Re-authentication inside Reeve is '
                                + 'unaffected — it overrides "prompt" and "max_age" for its own URL.'
                              : undefined
                          }
                        />
                      </Grid>
                      <Grid size={{ xs: 12, sm: 6 }}>
                        <ManagedTextField
                          label="Token endpoint"
                          size="small"
                          value={provider.tokenEndpoint}
                          onChange={(event) =>
                            updateOidcProvider(index, (item) => ({ ...item, tokenEndpoint: event.target.value }))
                          }
                          fullWidth
                        />
                      </Grid>
                      <Grid size={{ xs: 12, sm: 6 }}>
                        <ManagedTextField
                          label="Client ID"
                          size="small"
                          value={provider.clientId}
                          onChange={(event) => updateOidcProvider(index, (item) => ({ ...item, clientId: event.target.value }))}
                          fullWidth
                        />
                      </Grid>
                      <Grid size={{ xs: 12, sm: 6 }}>
                        <ManagedTextField
                          label="Client secret"
                          type="password"
                          size="small"
                          value={provider.clientSecret}
                          disabled={provider.clientSecretManagedByDeployment}
                          helperText={provider.clientSecretManagedByDeployment ? 'Managed by deployment' : undefined}
                          onChange={(event) =>
                            updateOidcProvider(index, (item) => ({ ...item, clientSecret: event.target.value }))
                          }
                          fullWidth
                        />
                      </Grid>
                      <Grid size={{ xs: 12, sm: 6 }}>
                        <ManagedTextField
                          label="Scope"
                          size="small"
                          value={provider.scope}
                          onChange={(event) => updateOidcProvider(index, (item) => ({ ...item, scope: event.target.value }))}
                          fullWidth
                        />
                      </Grid>
                      <Grid size={{ xs: 12, sm: 6 }}>
                        <ManagedTextField
                          label="Callback path"
                          size="small"
                          value={provider.callbackPath}
                          onChange={(event) =>
                            updateOidcProvider(index, (item) => ({ ...item, callbackPath: event.target.value }))
                          }
                          fullWidth
                        />
                      </Grid>
                    </Grid>
                    <Stack direction="row" spacing={3} sx={{ alignItems: 'center' }}>
                      <FormControlLabel
                        control={
                          <ManagedCheckbox
                            checked={provider.autoProvisionUsers}
                            onChange={(event) =>
                              updateOidcProvider(index, (item) => ({ ...item, autoProvisionUsers: event.target.checked }))
                            }
                          />
                        }
                        label="Auto-provision users"
                      />

                      <FormControlLabel
                        control={
                          <ManagedCheckbox
                            checked={provider.trustEmailForLinking}
                            onChange={(event) =>
                              updateOidcProvider(index, (item) => ({
                                ...item,
                                trustEmailForLinking: event.target.checked,
                              }))
                            }
                          />
                        }
                        label={
                          <Box>
                            <Typography variant="body2">Trust this provider&apos;s email claim</Typography>
                            <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                              Attaches a sign-in to the existing account with the same address, even one that
                              has a password. Only enable it when this issuer owns its users&apos; addresses —
                              anyone who can set an address there could otherwise take over that account.
                            </Typography>
                          </Box>
                        }
                      />

                      <FormControlLabel
                        control={
                          <ManagedCheckbox
                            checked={provider.skipTwoFactor}
                            onChange={(event) =>
                              updateOidcProvider(index, (item) => ({
                                ...item,
                                skipTwoFactor: event.target.checked,
                              }))
                            }
                          />
                        }
                        label={
                          <Box>
                            <Typography variant="body2">Skip Reeve&apos;s own two-factor prompt</Typography>
                            <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                              Sign-ins through this provider go straight to a session. It skips every second
                              factor Reeve knows about — authenticator codes and security keys alike. Only
                              enable it when this issuer already enforces multi-factor authentication itself.
                            </Typography>
                          </Box>
                        }
                      />

                      <FormControlLabel
                        control={
                          <ManagedCheckbox
                            checked={provider.useIdpRoles}
                            onChange={(event) =>
                              updateOidcProvider(index, (item) => ({ ...item, useIdpRoles: event.target.checked }))
                            }
                          />
                        }
                        label="Use roles from IdP"
                      />

                      {provider.useIdpRoles && (
                        <ManagedTextField
                          label="Roles claim name"
                          size="small"
                          value={provider.rolesClaimName}
                          onChange={(event) =>
                            updateOidcProvider(index, (item) => ({ ...item, rolesClaimName: event.target.value }))
                          }
                          sx={{ width: 200 }}
                        />
                      )}
                    </Stack>
                  </Stack>
                </Paper>
              ))}
            </Stack>
          )}
          </ManagedSection>
        </CardContent>
      </Card>
      <Snackbar
        open={savedNotice}
        autoHideDuration={4000}
        onClose={() => setSavedNotice(false)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert severity="success" onClose={() => setSavedNotice(false)} sx={{ width: '100%' }}>
          OIDC settings saved.
        </Alert>
      </Snackbar>
    </IntegrationsPageShell>
  )
}
