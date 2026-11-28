import { useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import type { WidgetGalleryInstalled } from '../../../contracts/generated/dashboards'

interface WidgetUninstallDialogProps {
  installation: WidgetGalleryInstalled
  onClose: () => void
  onUninstalled: () => void
}

export function WidgetUninstallDialog({ installation, onClose, onUninstalled }: WidgetUninstallDialogProps) {
  const uninstallMutation = useMutation({
    mutationFn: () => apiClient.widgets.uninstallGalleryWidget(installation.installationId),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.widgetGallery() })
      void queryClient.invalidateQueries({ queryKey: queryKeys.widgetInstalled })
      onUninstalled()
    },
  })

  return (
    <Dialog open onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Uninstall widget</DialogTitle>
      <DialogContent dividers>
        <Stack spacing={2}>
          <Typography variant="body1">
            Are you sure you want to uninstall{' '}
            <strong>{installation.widgetId}</strong> v{installation.installedVersion}?
          </Typography>

          <Typography variant="body2" color="textSecondary">
            From repository: {installation.repositoryName}
          </Typography>

          {installation.dashboardReferenceCount > 0 && (
            <Alert severity="warning">
              This widget is used in {installation.dashboardReferenceCount}{' '}
              {installation.dashboardReferenceCount === 1 ? 'dashboard' : 'dashboards'}.
              Uninstalling will remove it from those dashboards.
            </Alert>
          )}

          {uninstallMutation.isError && (
            <Alert severity="error">
              {(uninstallMutation.error as Error).message ?? 'Uninstall failed. Please try again.'}
            </Alert>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={uninstallMutation.isPending}>
          Cancel
        </Button>
        <Button
          variant="contained"
          color="error"
          disabled={uninstallMutation.isPending}
          onClick={() => uninstallMutation.mutate()}
        >
          {uninstallMutation.isPending ? 'Uninstalling...' : 'Uninstall'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}
