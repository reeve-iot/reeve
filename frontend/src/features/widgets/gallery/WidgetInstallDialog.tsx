import { useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Box from '@mui/material/Box'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import type { WidgetGalleryDetail } from '../../../contracts/generated/dashboards'
import { repositoryTrustLabel } from '../../../components/repositoryTrust'
import { useYankedConfirm } from '../../ui/useYankedConfirm'
import { widgetSdkRefusal } from '../widgetSdk'
import { WidgetSdkAlert } from '../WidgetSdkAlert'

interface WidgetInstallDialogProps {
  widget: WidgetGalleryDetail
  onClose: () => void
  onInstalled: () => void
}

export function WidgetInstallDialog({ widget, onClose, onInstalled }: WidgetInstallDialogProps) {
  const installMutation = useMutation({
    mutationFn: () => apiClient.widgets.installGalleryWidget(widget.repositoryId, widget.widgetId),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.widgetGallery() })
      void queryClient.invalidateQueries({ queryKey: queryKeys.widgetInstalled })
      onInstalled()
    },
  })

  const { confirmIfYanked, yankedConfirm } = useYankedConfirm()
  const refusal = widgetSdkRefusal(widget.sdkCompatibility)
  const sdkFloor = widget.sdkCompatibility?.requiredSdkVersion

  return (
    <Dialog open onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Install widget</DialogTitle>
      <DialogContent dividers>
        <Stack spacing={2}>
          <Box>
            <Typography variant="subtitle2" gutterBottom>
              {widget.name}
            </Typography>
            <Typography variant="body2" color="textSecondary">
              v{widget.version}
            </Typography>
          </Box>

          {widget.description && (
            <Typography variant="body2" color="textSecondary">
              {widget.description}
            </Typography>
          )}

          <Box>
            <Typography variant="subtitle2" gutterBottom>
              Compatibility
            </Typography>
            <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap' }}>
              {sdkFloor && <Chip label={`Minimum Reeve SDK: ${sdkFloor}`} size="small" variant="outlined" />}
              {widget.minBackendVersion && (
                <Chip
                  label={`Requires backend v${widget.minBackendVersion}+`}
                  size="small"
                  variant="outlined"
                />
              )}
              {!sdkFloor && !widget.minBackendVersion && (
                <Chip label="No minimum backend version declared" size="small" variant="outlined" />
              )}
              <Chip
                label={`Repository: ${widget.repositoryName}`}
                size="small"
                variant="outlined"
              />
              <Chip
                label={`Trust: ${repositoryTrustLabel(widget.trustLevel)}`}
                size="small"
                variant="outlined"
              />
            </Stack>
          </Box>

          {refusal && <WidgetSdkAlert refusal={refusal} />}

          {widget.isTampered && (
            <Alert severity="error">
              This widget has failed checksum verification. Installation is blocked.
            </Alert>
          )}

          {widget.trustLevel === 'Community' && (
            <Alert severity="warning">
              Community widgets run in a sandboxed iframe. They can access your devices via the
              declared data bindings. Review the source before installing.
            </Alert>
          )}

          {installMutation.isError && (
            <Alert severity="error">
              {(installMutation.error as Error).message ?? 'Install failed. Please try again.'}
            </Alert>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={installMutation.isPending}>
          Cancel
        </Button>
        <Button
          variant="contained"
          disabled={widget.isTampered || refusal !== null || installMutation.isPending}
          onClick={() => confirmIfYanked(widget, () => installMutation.mutate())}
        >
          {installMutation.isPending ? 'Installing...' : 'Install'}
        </Button>
      </DialogActions>
      {yankedConfirm}
    </Dialog>
  )
}
