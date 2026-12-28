import { useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { Link as RouterLink } from 'react-router-dom'
import { QRCodeSVG } from 'qrcode.react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import Link from '@mui/material/Link'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { queryKeys } from '../../../lib/queryKeys'
import { MatterBridgeErrorCodes } from '../../../contracts/matterBridgeContracts'
import type {
  MatterBridgeCommissioningStateResponse,
  MatterBridgeFabricResponse,
  MatterBridgeStatusResponse,
} from '../../../contracts/generated/plugins'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../../components/CapabilitySwitchedOffNotice'
import { useCanManageIntegrations, useIsCapabilityOn } from '../../auth/authStore'
import { MatterBridgeShell } from './shared'
import { formatHexId } from './format'

function isUnconfirmed(error: unknown): boolean {
  return error instanceof ApiError && error.errorCode === MatterBridgeErrorCodes.Unconfirmed
}

function invalidateOnUnconfirmed(queryClient: QueryClient, error: unknown) {
  if (isUnconfirmed(error)) {
    void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.status })
  }
}

function useCountdown(expiresAtUtc: string | null | undefined): number | null {
  const [now, setNow] = useState(() => Date.now())
  useEffect(() => {
    if (!expiresAtUtc) return
    const timer = setInterval(() => setNow(Date.now()), 1000)
    return () => clearInterval(timer)
  }, [expiresAtUtc])
  if (!expiresAtUtc) return null
  const remainingMs = new Date(expiresAtUtc).getTime() - now
  return Math.max(0, Math.floor(remainingMs / 1000))
}

function formatSeconds(total: number): string {
  const minutes = Math.floor(total / 60)
  const seconds = total % 60
  return `${minutes}:${seconds.toString().padStart(2, '0')}`
}

function CommissioningPanel({ commissioning }: { commissioning: MatterBridgeCommissioningStateResponse | null | undefined }) {
  const queryClient = useQueryClient()
  const pairingOn = useIsCapabilityOn('matterPairing')
  const countdown = useCountdown(commissioning?.windowExpiresAtUtc)
  const windowOpen = Boolean(commissioning?.windowOpen) && (countdown === null || countdown > 0)
  const [codeUnconfirmed, setCodeUnconfirmed] = useState(false)

  const openMutation = useMutation({
    mutationFn: apiClient.matterBridge.openCommissioning,
    onSuccess: (commissioningState) => {
      setCodeUnconfirmed(false)
      if (commissioningState) {
        queryClient.setQueryData<MatterBridgeStatusResponse>(queryKeys.matterBridge.status, (current) =>
          current ? { ...current, commissioning: commissioningState } : current,
        )
      }
    },
    onError: (error) => {
      if (isUnconfirmed(error)) setCodeUnconfirmed(true)
      invalidateOnUnconfirmed(queryClient, error)
    },
  })

  const rotateMutation = useMutation({
    mutationFn: apiClient.matterBridge.rotateCode,
    onSuccess: (commissioningState) => {
      setCodeUnconfirmed(false)
      if (commissioningState) {
        queryClient.setQueryData<MatterBridgeStatusResponse>(queryKeys.matterBridge.status, (current) =>
          current ? { ...current, commissioning: commissioningState } : current,
        )
      }
    },
    onError: (error) => {
      if (isUnconfirmed(error)) setCodeUnconfirmed(true)
      invalidateOnUnconfirmed(queryClient, error)
    },
  })

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }} data-testid="matter-commissioning-panel">
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Pair another ecosystem
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Open a commissioning window, then scan the QR in the ecosystem app.
        </Typography>

        <Stack direction="row" spacing={1} sx={{ mb: 2, flexWrap: 'wrap', rowGap: 1 }}>
          <Button
            variant="contained"
            disabled={!pairingOn || openMutation.isPending}
            title={pairingOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            onClick={() => openMutation.mutate()}
          >
            {openMutation.isPending ? 'Opening…' : windowOpen ? 'Re-open pairing window' : 'Add an ecosystem'}
          </Button>
          <Button
            variant="outlined"
            disabled={!pairingOn || !windowOpen || rotateMutation.isPending}
            title={pairingOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            onClick={() => rotateMutation.mutate()}
          >
            {rotateMutation.isPending ? 'Rotating…' : 'Rotate code'}
          </Button>
        </Stack>

        {openMutation.isError && (
          <Alert severity="error" sx={{ mb: 2 }}>{(openMutation.error as Error).message}</Alert>
        )}

        {rotateMutation.isError && (
          <Alert severity="error" sx={{ mb: 2 }}>{(rotateMutation.error as Error).message}</Alert>
        )}

        {windowOpen && commissioning?.qrCodePayload && !codeUnconfirmed ? (
          <Paper variant="outlined" sx={{ p: 3, borderRadius: 1.5 }} data-testid="matter-pairing-code">
            <Stack direction={{ xs: 'column', sm: 'row' }} spacing={3} sx={{ alignItems: 'center' }}>
              <Box
                sx={{
                  p: 2,
                  // eslint-disable-next-line no-restricted-syntax -- a QR quiet zone MUST stay white in both schemes: scanners need the dark-on-light contrast the spec mandates.
                  bgcolor: '#fff',
                  borderRadius: 1,
                  display: 'inline-flex',
                }}
                aria-label="Matter pairing QR code"
              >
                <QRCodeSVG value={commissioning.qrCodePayload} size={180} level="M" />
              </Box>
              <Stack spacing={1.5}>
                <Box>
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                    Manual pairing code
                  </Typography>
                  <Typography variant="h5" sx={{ fontFamily: 'monospace', letterSpacing: 1 }}>
                    {commissioning.manualPairingCode ?? '—'}
                  </Typography>
                </Box>
                <Box>
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                    QR payload
                  </Typography>
                  <Typography variant="body2" sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>
                    {commissioning.qrCodePayload}
                  </Typography>
                </Box>
                {countdown !== null && (
                  <Chip
                    label={`Window closes in ${formatSeconds(countdown)}`}
                    color={countdown < 30 ? 'warning' : 'info'}
                    size="small"
                  />
                )}
              </Stack>
            </Stack>
            <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 2 }}>
              Some ecosystems warn about an uncertified bridge or require a hub. See{' '}
              <Link component={RouterLink} to="/app/admin/matter-bridge/setup">Setup help</Link> for per-ecosystem steps.
            </Typography>
          </Paper>
        ) : codeUnconfirmed ? (
          <Box sx={{ py: 3, textAlign: 'center' }}>
            <Typography variant="body2" color="textSecondary" data-testid="matter-code-unconfirmed">
              The bridge did not confirm the last request, so no code is shown here. Press “Add an ecosystem”
              or “Rotate code” again and use only a code from an answer that succeeds.
            </Typography>
          </Box>
        ) : (
          <Box sx={{ py: 3, textAlign: 'center' }}>
            <Typography variant="body2" color="textSecondary">
              No pairing window is open. Click “Add an ecosystem” to generate a QR and manual code.
            </Typography>
          </Box>
        )}
      </CardContent>
    </Card>
  )
}

function FabricList({ fabrics, canManage }: { fabrics: MatterBridgeFabricResponse[]; canManage: boolean }) {
  const queryClient = useQueryClient()
  const pairingOn = useIsCapabilityOn('matterPairing')
  const removeMutation = useMutation({
    mutationFn: (index: number) => apiClient.matterBridge.removeFabric(index),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.status })
    },
    onError: (error) => invalidateOnUnconfirmed(queryClient, error),
  })

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }}>
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Paired ecosystems
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Each commissioned fabric can actuate every exposed device.
        </Typography>

        {removeMutation.isError && (
          <Alert severity="error" sx={{ mb: 2 }}>{(removeMutation.error as Error).message}</Alert>
        )}

        {fabrics.length === 0 ? (
          <Box sx={{ py: 3, textAlign: 'center' }}>
            <Typography variant="body2" color="textSecondary">No ecosystems are paired yet.</Typography>
          </Box>
        ) : (
          <Stack spacing={0} divider={<Divider />}>
            {fabrics.map((fabric) => (
              <Box
                key={fabric.fabricIndex}
                data-testid={`matter-fabric-${fabric.fabricIndex}`}
                sx={{ py: 1.5, display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 2 }}
              >
                <Box>
                  <Typography variant="body2" sx={{ fontWeight: 600 }}>
                    {fabric.label ?? fabric.ecosystemName ?? `Fabric ${fabric.fabricIndex}`}
                  </Typography>
                  <Typography variant="caption" color="textSecondary">
                    {fabric.ecosystemName ? `${fabric.ecosystemName} · ` : ''}
                    VID {formatHexId(fabric.rootVendorId)} · node {fabric.nodeId}
                  </Typography>
                </Box>
                {canManage ? (
                  <Button
                    variant="outlined"
                    color="error"
                    size="small"
                    disabled={!pairingOn || removeMutation.isPending}
                    title={pairingOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
                    onClick={() => removeMutation.mutate(fabric.fabricIndex)}
                  >
                    Unpair
                  </Button>
                ) : null}
              </Box>
            ))}
          </Stack>
        )}
      </CardContent>
    </Card>
  )
}

const WINDOW_POLL_INTERVAL_MS = 3000

function commissioningPollInterval(status: MatterBridgeStatusResponse | undefined): number | false {
  const commissioning = status?.commissioning
  if (!commissioning?.windowOpen) return false
  if (commissioning.windowExpiresAtUtc) {
    const remainingMs = new Date(commissioning.windowExpiresAtUtc).getTime() - Date.now()
    if (remainingMs <= 0) return false
  }
  return WINDOW_POLL_INTERVAL_MS
}

export function MatterBridgeEcosystemsPage() {
  const pairingOn = useIsCapabilityOn('matterPairing')
  const canManage = useCanManageIntegrations()
  const statusQuery = useQuery({
    queryKey: queryKeys.matterBridge.status,
    queryFn: ({ signal }) => apiClient.matterBridge.getStatus(signal),
    refetchInterval: (query) => commissioningPollInterval(query.state.data),
  })

  return (
    <MatterBridgeShell
      title="Ecosystems"
      subtitle="Pair a Matter controller and manage the fabrics already joined."
    >
      {pairingOn ? null : <CapabilitySwitchedOffNotice />}
      {statusQuery.error ? (
        <Alert severity="error" role="alert">{statusQuery.error.message}</Alert>
      ) : (
        <>
          {canManage ? <CommissioningPanel commissioning={statusQuery.data?.commissioning} /> : null}
          <FabricList fabrics={statusQuery.data?.fabrics ?? []} canManage={canManage} />
        </>
      )}
    </MatterBridgeShell>
  )
}
