import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Divider from '@mui/material/Divider'
import MenuItem from '@mui/material/MenuItem'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../../components/CapabilitySwitchedOffNotice'
import { useCanManageIntegrations, useIsCapabilityOn } from '../../auth/authStore'
import { MatterBridgeShell } from './shared'

interface EcosystemGuide {
  name: string
  hub: string
  steps: string[]
}

const ECOSYSTEM_GUIDES: EcosystemGuide[] = [
  {
    name: 'Home Assistant',
    hub: 'No hub required for local control.',
    steps: [
      'Settings → Devices & Services → Add Integration → Matter.',
      'Scan the QR or paste the manual code.',
      'Commissioning is silent — no uncertified warning.',
    ],
  },
  {
    name: 'Apple Home',
    hub: 'Requires a resident hub (Apple TV or HomePod) for remote access.',
    steps: [
      'Home app → Add Accessory → scan the QR.',
      'Apple flags an uncertified bridge — choose “Add Anyway”.',
      'Assign rooms; devices appear under the bridge.',
    ],
  },
  {
    name: 'Amazon Alexa',
    hub: 'Requires a Matter-capable Echo acting as the controller.',
    steps: [
      'Alexa app → Devices → + → Add Device → Other → Matter.',
      'Scan the QR or enter the manual code.',
      'Without a Matter-capable Echo, Alexa cannot commission the bridge.',
    ],
  },
  {
    name: 'Google Home',
    hub: 'Requires a Nest hub/speaker as the Matter controller.',
    steps: [
      'In a Google Home Developer Console project, register the Vendor ID and Product ID shown on Overview.',
      'For another test VID, change Vendor ID in the settings of the Deployment card on Overview and save. Changing it means pairing every ecosystem again, so do it before pairing the others.',
      'Google Home app → + → Set up device → Matter device → scan the QR.',
      'Test VIDs are limited to a few accounts — see the Google Home Developer console.',
    ],
  },
]

export function MatterBridgeSetupHelpPage() {
  const queryClient = useQueryClient()
  const pairingOn = useIsCapabilityOn('matterPairing')
  const canManage = useCanManageIntegrations()
  const identityQuery = useQuery({
    queryKey: queryKeys.matterBridge.identity,
    queryFn: ({ signal }) => apiClient.matterBridge.getIdentity(signal),
    enabled: canManage,
  })

  const [selected, setSelected] = useState<string | null>(null)
  const effectiveSelected =
    selected ??
    identityQuery.data?.selectedBridgeIdentityId ??
    identityQuery.data?.defaultBridgeIdentityId ??
    ''

  const updateIdentityMutation = useMutation({
    mutationFn: (bridgeIdentityId: string) => apiClient.matterBridge.updateIdentity({ bridgeIdentityId }),
    onSuccess: () => {
      setSelected(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.identity })
      void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.devices })
    },
  })

  const candidates = identityQuery.data?.candidates ?? []
  const dirty = selected !== null && selected !== (identityQuery.data?.selectedBridgeIdentityId ?? identityQuery.data?.defaultBridgeIdentityId)

  return (
    <MatterBridgeShell
      title="Setup help"
      subtitle="Pairing steps and hub requirements for each ecosystem."
    >
      {canManage ? (
        <Card elevation={1} sx={{ borderRadius: 2 }}>
          <CardContent sx={{ p: 3 }}>
            <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
              Bridge identity
            </Typography>
            <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
              Choose which household identity the bridge acts as.
            </Typography>

            {pairingOn ? null : <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}

            {identityQuery.error ? (
              <Alert severity="error" role="alert">{identityQuery.error.message}</Alert>
            ) : (
              <Stack spacing={2}>
                <TextField
                  select
                  label="Bridge identity"
                  size="small"
                  value={effectiveSelected}
                  disabled={!pairingOn}
                  onChange={(event) => setSelected(event.target.value)}
                  sx={{ maxWidth: 420 }}
                  helperText="The bridge projects devices visible to this identity and runs every inbound command as it."
                >
                  {candidates.map((candidate) => (
                    <MenuItem key={candidate.userId} value={candidate.userId}>
                      {candidate.displayName} ({candidate.userName})
                      {candidate.isBuiltInAdministrator ? ' — admin' : ''}
                    </MenuItem>
                  ))}
                </TextField>

                {identityQuery.data?.securityConsequence && (
                  <Alert severity="warning" data-testid="matter-security-consequence">
                    <Typography variant="body2" sx={{ fontWeight: 600 }}>Accepted security consequence</Typography>
                    <Typography variant="body2">{identityQuery.data.securityConsequence}</Typography>
                  </Alert>
                )}

                {updateIdentityMutation.isError && (
                  <Alert severity="error">{(updateIdentityMutation.error as Error).message}</Alert>
                )}

                <Box>
                  <Button
                    variant="contained"
                    disabled={!pairingOn || !dirty || !effectiveSelected || updateIdentityMutation.isPending}
                    title={pairingOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
                    onClick={() => effectiveSelected && updateIdentityMutation.mutate(effectiveSelected)}
                  >
                    {updateIdentityMutation.isPending ? 'Saving…' : 'Save bridge identity'}
                  </Button>
                </Box>
              </Stack>
            )}
          </CardContent>
        </Card>
      ) : null}

      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Per-ecosystem steps
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            How to commission each major ecosystem.
          </Typography>
          <Stack spacing={2.5} divider={<Divider />}>
            {ECOSYSTEM_GUIDES.map((guide) => (
              <Box key={guide.name}>
                <Typography variant="body2" sx={{ fontWeight: 700 }}>{guide.name}</Typography>
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 0.5 }}>
                  {guide.hub}
                </Typography>
                <Box component="ol" sx={{ m: 0, pl: 2.5 }}>
                  {guide.steps.map((step, index) => (
                    <Typography key={index} component="li" variant="body2" color="textSecondary">
                      {step}
                    </Typography>
                  ))}
                </Box>
              </Box>
            ))}
          </Stack>
        </CardContent>
      </Card>

      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
            Hub & network requirements
          </Typography>
          <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
            What the bridge needs on the network.
          </Typography>
          <Box component="ul" sx={{ m: 0, pl: 2.5 }}>
            <Typography component="li" variant="body2" color="textSecondary">
              IPv6 must be enabled on the bridge host LAN interface — the sidecar fail-fasts without it.
            </Typography>
            <Typography component="li" variant="body2" color="textSecondary">
              mDNS (UDP 5353) and Matter (UDP 5540) must be allowed inbound from the LAN.
            </Typography>
            <Typography component="li" variant="body2" color="textSecondary">
              The bridge host must share an L2 segment with every controller hub, or run an mDNS reflector across VLANs.
            </Typography>
            <Typography component="li" variant="body2" color="textSecondary">
              Remote/away access and voice require a resident ecosystem hub (Apple TV/HomePod, Nest hub, or Matter-capable Echo).
            </Typography>
            <Typography component="li" variant="body2" color="textSecondary">
              Fabric-state persistence must be backed up — losing it forces re-commissioning every ecosystem.
            </Typography>
          </Box>
        </CardContent>
      </Card>
    </MatterBridgeShell>
  )
}
