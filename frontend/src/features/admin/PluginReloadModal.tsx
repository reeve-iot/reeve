import { useState, useEffect, useRef } from 'react'
import { useQuery, useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'
import List from '@mui/material/List'
import ListItem from '@mui/material/ListItem'
import ListItemText from '@mui/material/ListItemText'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import type { PluginInstanceResponse } from '../../contracts/generated/plugins'

interface PluginReloadModalProps {
  open: boolean
  instance: PluginInstanceResponse
  onClose: () => void
  onReloadSuccess: (message: string) => void
  onReloadFailure: (message: string) => void
  onReloadUnconfirmed: (message: string) => void
}

type PollingState = 'idle' | 'polling' | 'success' | 'failure' | 'unconfirmed'

const MAX_POLL_SECONDS = 30

interface ReloadVerdict {
  status: string
  message: string | null
}

function predatesReload(reportedAtUtc: string | null | undefined, reloadCompletedAtUtc: string | null): boolean {
  if (!reportedAtUtc || !reloadCompletedAtUtc) return false
  return Date.parse(reportedAtUtc) <= Date.parse(reloadCompletedAtUtc)
}

function verdictOf(
  updated: PluginInstanceResponse,
  reloadReplicaId: string | null,
  reloadCompletedAtUtc: string | null,
): ReloadVerdict | null {
  if (!reloadReplicaId) return null
  if (updated.replicaId === reloadReplicaId) {
    return {
      status: (updated.replicaHealthStatus ?? updated.healthStatus)?.toLowerCase() ?? '',
      message: (updated.replicaHealthStatus ? updated.replicaHealthMessage : updated.healthMessage) ?? null,
    }
  }
  if (updated.healthReplicaId === reloadReplicaId) {
    if (predatesReload(updated.reportedAtUtc, reloadCompletedAtUtc)) return null
    return { status: updated.healthStatus?.toLowerCase() ?? '', message: updated.healthMessage ?? null }
  }
  return null
}

function shortenSha(sha: string | null | undefined): string {
  if (!sha) return 'unknown'
  return sha.slice(0, 12)
}

export function PluginReloadModal({
  open,
  instance,
  onClose,
  onReloadSuccess,
  onReloadFailure,
  onReloadUnconfirmed,
}: PluginReloadModalProps) {
  const [acknowledged, setAcknowledged] = useState(false)
  const [pollingState, setPollingState] = useState<PollingState>('idle')
  const [pollingSeconds, setPollingSeconds] = useState(0)
  const pollingSecondsRef = useRef(0)
  const reloadReplicaIdRef = useRef<string | null>(null)
  const reloadCompletedAtUtcRef = useRef<string | null>(null)
  const pollingTerminalRef = useRef(false)
  const pollingIntervalRef = useRef<ReturnType<typeof setInterval> | null>(null)

  const previewQuery = useQuery({
    queryKey: queryKeys.admin.pluginReloadPreview(instance.id),
    queryFn: () => apiClient.plugins.getReloadPreview(instance.id),
    enabled: open,
    retry: false,
  })

  const reloadMutation = useMutation({
    mutationFn: () => apiClient.plugins.reloadInstance(instance.id),
    onSuccess: (result) => {
      reloadReplicaIdRef.current = result.replicaId
      reloadCompletedAtUtcRef.current = result.reloadCompletedAtUtc
      pollingTerminalRef.current = false
      setPollingState('polling')
      pollingSecondsRef.current = 0
      setPollingSeconds(0)
      startPolling()
    },
    onError: (error) => {
      onReloadFailure(error instanceof Error ? error.message : 'Reload failed.')
    },
  })

  function startPolling() {
    if (pollingIntervalRef.current) {
      clearInterval(pollingIntervalRef.current)
    }

    pollingIntervalRef.current = setInterval(() => {
      pollingSecondsRef.current += 1
      setPollingSeconds(pollingSecondsRef.current)

      void queryClient.query({
        queryKey: queryKeys.pluginInstance(instance.id),
        queryFn: () => apiClient.plugins.getInstance(instance.id),
        staleTime: 0,
      }).then((updated) => {
        if (pollingTerminalRef.current) return
        const verdict = verdictOf(updated, reloadReplicaIdRef.current, reloadCompletedAtUtcRef.current)
        if (!verdict) {
          if (pollingSecondsRef.current >= MAX_POLL_SECONDS) {
            stopPolling()
            setPollingState('unconfirmed')
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
            onReloadUnconfirmed(
              `Reload was performed on replica ${reloadReplicaIdRef.current ?? 'unknown'}, but its health could not be confirmed from that replica within ${MAX_POLL_SECONDS} seconds.`,
            )
            onClose()
          }
          return
        }
        const status = verdict.status

        if (status === 'healthy' || status === 'running') {
          stopPolling()
          setPollingState('success')
          void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
          void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstance(instance.id) })
          onReloadSuccess(`Reload completed in ${pollingSecondsRef.current}s.`)
          onClose()
        } else if (status === 'faulted' || status === 'error' || status === 'failed') {
          stopPolling()
          setPollingState('failure')
          void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
          onReloadFailure(verdict.message ?? 'Reload failed — check logs for details.')
          onClose()
        } else if (pollingSecondsRef.current >= MAX_POLL_SECONDS) {
          stopPolling()
          setPollingState('failure')
          void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
          onReloadFailure('Reload timed out after 30 seconds.')
          onClose()
        }
      }).catch(() => {
        if (pollingTerminalRef.current) return
        if (pollingSecondsRef.current >= MAX_POLL_SECONDS) {
          stopPolling()
          setPollingState('unconfirmed')
          onReloadUnconfirmed(
            `Reload was performed on replica ${reloadReplicaIdRef.current ?? 'unknown'}, but its health could not be confirmed from that replica within ${MAX_POLL_SECONDS} seconds.`,
          )
          onClose()
        }
      })
    }, 1000)
  }

  function stopPolling() {
    pollingTerminalRef.current = true
    if (pollingIntervalRef.current) {
      clearInterval(pollingIntervalRef.current)
      pollingIntervalRef.current = null
    }
  }

  useEffect(() => {
    if (!open) return
    return () => {
      stopPolling()
      setPollingState('idle')
      setAcknowledged(false)
      pollingSecondsRef.current = 0
      setPollingSeconds(0)
    }
  }, [open])

  const preview = previewQuery.data
  const isPolling = pollingState === 'polling'
  const isReloading = reloadMutation.isPending || isPolling

  return (
    <Dialog
      open={open}
      onClose={isReloading ? undefined : onClose}
      maxWidth="sm"
      fullWidth
      aria-labelledby="reload-dialog-title"
    >
      <DialogTitle id="reload-dialog-title">
        Reload plugin: {instance.displayName}
      </DialogTitle>

      <DialogContent>
        <Stack spacing={2}>
          {previewQuery.isLoading && (
            <Box sx={{ display: 'flex', justifyContent: 'center', py: 2 }}>
              <CircularProgress size={24} />
            </Box>
          )}

          {previewQuery.error && (
            <Alert severity="warning">
              Could not load reload preview: {(previewQuery.error as Error).message}
            </Alert>
          )}

          {preview && (
            <>
              <Box>
                <Typography variant="subtitle2" gutterBottom>Assembly versions</Typography>
                <Stack spacing={0.5}>
                  {preview.fromVersion ? (
                    <Typography variant="body2">
                      <strong>Current version:</strong> {preview.fromVersion}
                    </Typography>
                  ) : null}
                  {preview.toVersion ? (
                    <Typography variant="body2">
                      <strong>New version:</strong> {preview.toVersion}
                    </Typography>
                  ) : null}
                  {!preview.buildKnown ? (
                    <Typography variant="body2" color="textSecondary" sx={{ fontSize: '0.75rem' }}>
                      The loaded and pending builds could not be read from the replica that hosts this instance now.
                    </Typography>
                  ) : null}
                  {preview.buildKnown ? (
                    <Typography variant="body2" sx={{ fontFamily: 'monospace', fontSize: '0.75rem' }}>
                      <strong>Loaded SHA:</strong> {shortenSha(preview.loadedSha)}
                    </Typography>
                  ) : null}
                  {!preview.buildKnown ? null : preview.pendingSha && preview.pendingSha !== preview.loadedSha ? (
                    <Typography variant="body2" sx={{ fontFamily: 'monospace', fontSize: '0.75rem' }}>
                      <strong>Pending SHA:</strong> {shortenSha(preview.pendingSha)}
                    </Typography>
                  ) : (
                    <Typography variant="body2" color="textSecondary" sx={{ fontSize: '0.75rem' }}>
                      No pending SHA — DLL on disk matches loaded version.
                    </Typography>
                  )}
                </Stack>
              </Box>

              <Divider />

              <Box>
                <Typography variant="subtitle2" gutterBottom>
                  Devices that will be transiently offline ({preview.affectedDevices.length})
                </Typography>
                {preview.affectedDevices.length === 0 ? (
                  <Typography variant="body2" color="textSecondary">
                    No devices are currently associated with this plugin instance.
                  </Typography>
                ) : (
                  <List dense disablePadding>
                    {preview.affectedDevices.map((device) => (
                      <ListItem key={device.id} disableGutters>
                        <ListItemText
                          primary={device.displayName}
                          slotProps={{ primary: { variant: 'body2' } }}
                        />
                      </ListItem>
                    ))}
                  </List>
                )}
              </Box>
            </>
          )}

          <Alert severity="warning">
            During reload, all devices owned by this plugin will go transiently offline. Automations
            that depend on these devices may behave unexpectedly.
          </Alert>

          <FormControlLabel
            control={
              <Checkbox
                checked={acknowledged}
                onChange={(event) => setAcknowledged(event.target.checked)}
                disabled={isReloading}
                slotProps={{ input: { 'aria-label': 'acknowledge-devices-offline' } }}
              />
            }
            label="I understand that devices will be transiently offline during reload"
          />

          {isPolling && (
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
              <CircularProgress size={16} />
              <Typography variant="body2" color="textSecondary">
                Waiting for plugin to come back online... ({pollingSeconds}s / {MAX_POLL_SECONDS}s)
              </Typography>
            </Box>
          )}

          {reloadMutation.error && (
            <Alert severity="error">
              {(reloadMutation.error as Error).message}
            </Alert>
          )}
        </Stack>
      </DialogContent>

      <DialogActions>
        <Button onClick={onClose} disabled={isReloading}>
          Cancel
        </Button>
        <Button
          variant="contained"
          color="warning"
          onClick={() => reloadMutation.mutate()}
          disabled={!acknowledged || isReloading || previewQuery.isLoading}
          aria-label="confirm-reload"
        >
          {isReloading ? 'Reloading...' : 'Reload'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}
