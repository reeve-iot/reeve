import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Link as RouterLink } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Link from '@mui/material/Link'
import List from '@mui/material/List'
import ListItem from '@mui/material/ListItem'
import ListItemText from '@mui/material/ListItemText'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryKeys } from '../../lib/queryKeys'
import type { PluginUninstallResponse } from '../../contracts/generated/plugins'
import { executionPath, pluginRunsPath } from './workflows/executions/pluginRuns'

export interface PluginUninstallDialogProps {
  open: boolean
  pluginTypeId: string
  displayName: string
  canViewRuns: boolean
  onClose: () => void
}

function blockingInstances(error: unknown): string[] | null {
  if (!(error instanceof ApiError) || error.status !== 409) return null
  if (error.data === null || typeof error.data !== 'object') return null
  const body = error.data as Record<string, unknown>
  if (body.reason !== 'instances_exist' || !Array.isArray(body.instances)) return null
  return body.instances.filter((name): name is string => typeof name === 'string')
}

export function PluginUninstallDialog({ open, pluginTypeId, displayName, canViewRuns, onClose }: PluginUninstallDialogProps) {
  const queryClient = useQueryClient()

  const uninstallMutation = useMutation({
    mutationFn: () => apiClient.plugins.uninstallType(pluginTypeId),
    onSuccess: (answer) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginTypes })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginReplicaOutcomes(pluginTypeId) })
      if (answer === undefined) onClose()
    },
  })

  const answer = uninstallMutation.data

  const blocking = blockingInstances(uninstallMutation.error)
  const forbidden = uninstallMutation.error instanceof ApiError && uninstallMutation.error.status === 403
  const errorMessage = forbidden
    ? 'Uninstalling requires the integrations.manage permission.'
    : blocking === null && uninstallMutation.error instanceof Error
      ? uninstallMutation.error.message
      : null

  function handleClose() {
    uninstallMutation.reset()
    onClose()
  }

  if (answer !== undefined) {
    return (
      <Dialog open={open} onClose={handleClose} fullWidth maxWidth="sm">
        <DialogTitle>{displayName} is uninstalled</DialogTitle>
        <DialogContent>
          <Box sx={{ pt: 1 }}>
            <UninstallAnswer answer={answer} pluginTypeId={pluginTypeId} canViewRuns={canViewRuns} />
          </Box>
        </DialogContent>
        <DialogActions>
          <Button data-testid="uninstall-done" variant="contained" onClick={handleClose}>
            Close
          </Button>
        </DialogActions>
      </Dialog>
    )
  }

  return (
    <Dialog open={open} onClose={handleClose} fullWidth maxWidth="sm">
      <DialogTitle>Uninstall {displayName}?</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ pt: 1 }}>
          <Typography variant="body2">
            The plugin&apos;s files are deleted from every replica in this deployment, and the access you granted
            it is dropped along with the consent you recorded. Installing it again asks for that consent afresh.
          </Typography>
          {blocking !== null && (
            <Alert severity="warning" data-testid="uninstall-blocked-by-instances">
              <AlertTitle>Delete these instances first</AlertTitle>
              <Typography variant="body2">
                {displayName} is still in use. Deleting an instance also deletes the devices it created, with
                their history, so each one has to be removed deliberately.
              </Typography>
              <List dense disablePadding>
                {blocking.map((name) => (
                  <ListItem key={name} disableGutters sx={{ py: 0 }}>
                    <ListItemText primary={name} />
                  </ListItem>
                ))}
              </List>
              <Link component={RouterLink} to="/app/admin/plugins">
                Delete them in Integrations
              </Link>
            </Alert>
          )}
          {errorMessage && (
            <Alert severity="error" data-testid="uninstall-error">
              {errorMessage}
            </Alert>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={handleClose}>Cancel</Button>
        <Button
          data-testid="uninstall-confirm"
          color="error"
          variant="contained"
          disabled={uninstallMutation.isPending}
          onClick={() => uninstallMutation.mutate()}
        >
          {uninstallMutation.isPending ? 'Uninstalling…' : 'Uninstall'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}

function UninstallAnswer({ answer, pluginTypeId, canViewRuns }: {
  answer: PluginUninstallResponse
  pluginTypeId: string
  canViewRuns: boolean
}) {
  switch (answer.blocks) {
    case 'none':
      return (
        <Alert severity="success" data-testid="uninstall-answer">
          This replica had no native workflow blocks of the plugin loaded, so it had none to retire.
        </Alert>
      )
    case 'removed':
      return (
        <Alert severity="success" data-testid="uninstall-answer">
          Its workflow blocks were removed: no live run used them. Workflows that still hold them no longer start.
        </Alert>
      )
    case 'kept':
      return (
        <Alert severity="warning" data-testid="uninstall-answer">
          <AlertTitle>Its workflow blocks stay until the restart</AlertTitle>
          <Typography variant="body2">
            {answer.reason
              ? `Whether a live run still uses them is unknown: ${answer.reason}.`
              : `${answer.runs.length === 1 ? 'One live run still uses' : answer.runs.length + ' live runs still use'} them and keeps running.`}{' '}
            New starts of workflows that use them are refused until the restart.
          </Typography>
          {answer.runs.length > 0 && (
            <List dense disablePadding>
              {answer.runs.map((run) => (
                <ListItem key={run.executionId} disableGutters sx={{ py: 0 }}>
                  <ListItemText
                    primary={
                      canViewRuns ? (
                        <Link component={RouterLink} to={executionPath(run.executionId)}>
                          {run.workflowName ?? run.workflowId}
                        </Link>
                      ) : (
                        run.workflowName ?? run.workflowId
                      )
                    }
                    secondary={run.status}
                  />
                </ListItem>
              ))}
            </List>
          )}
          {canViewRuns && (
            <Link component={RouterLink} to={pluginRunsPath(pluginTypeId)}>
              See every live run that uses this plugin
            </Link>
          )}
        </Alert>
      )
    case 'ended':
      return (
        <Alert severity="info" data-testid="uninstall-answer">
          The wait for its live runs ended before it settled{answer.reason ? `: ${answer.reason}` : ''}.
        </Alert>
      )
    default:
      return (
        <Alert severity="info" data-testid="uninstall-answer">
          The plugin is uninstalled.
        </Alert>
      )
  }
}
