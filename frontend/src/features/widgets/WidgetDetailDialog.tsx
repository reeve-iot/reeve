import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { useYankedConfirm } from '../ui/useYankedConfirm'
import { YankedChips } from '../ui/YankedChips'
import { widgetSdkRefusal } from './widgetSdk'
import { WidgetSdkAlert } from './WidgetSdkAlert'

interface WidgetDetailDialogProps {
  repoId: string
  widgetId: string
  onClose: () => void
}

export function WidgetDetailDialog({ repoId, widgetId, onClose }: WidgetDetailDialogProps) {
  const detailQuery = useQuery({
    queryKey: queryKeys.widgetDetails(repoId, widgetId),
    queryFn: ({ signal }) => apiClient.widgets.getWidgetDetails(repoId, widgetId, signal),
  })

  const installMutation = useMutation({
    mutationFn: () => apiClient.widgets.installWidget(repoId, widgetId),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.widgets() })
      onClose()
    },
  })

  const widget = detailQuery.data
  const refusal = widgetSdkRefusal(widget?.sdkCompatibility)
  const { confirmIfYanked, yankedConfirm } = useYankedConfirm()

  return (
    <Dialog open onClose={onClose} maxWidth="md" fullWidth>
      <DialogTitle>
        {widget?.name ?? 'Widget details'}
        {widget && (
          <Typography variant="caption" sx={{ ml: 1, color: 'text.secondary' }}>
            v{widget.version}
          </Typography>
        )}
      </DialogTitle>
      <DialogContent dividers>
        {detailQuery.isLoading && (
          <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
            <CircularProgress />
          </Box>
        )}

        {detailQuery.isError && (
          <Alert severity="error">
            {(detailQuery.error as Error).message ?? 'Failed to load widget details'}
          </Alert>
        )}

        {widget && (
          <Stack spacing={3}>
            {(widget.yanked || widget.installedYanked) && (
              <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap' }}>
                <YankedChips {...widget} />
              </Box>
            )}

            {refusal && <WidgetSdkAlert refusal={refusal} />}

            {widget.isTampered && (
              <Alert severity="error" icon={<WarningAmberIcon />}>
                This widget content has been tampered with or verification failed. Installation is disabled.
              </Alert>
            )}

            {widget.trustLevel === 'Community' && !widget.installedVersion && (
              <Alert severity="warning">
                Community widgets run in a sandboxed iframe but can access your devices via the SDK. Trust the author before installing.
              </Alert>
            )}

            <Box>
              <Typography variant="subtitle2" gutterBottom>
                Description
              </Typography>
              <Typography variant="body2" color="textSecondary">
                {widget.description ?? 'No description provided.'}
              </Typography>
            </Box>

            <Box sx={{ display: 'flex', gap: 2 }}>
              <Box sx={{ flex: 1 }}>
                <Typography variant="subtitle2" gutterBottom>
                  Author
                </Typography>
                <Typography variant="body2">{widget.author ?? 'Unknown'}</Typography>
              </Box>
              <Box sx={{ flex: 1 }}>
                <Typography variant="subtitle2" gutterBottom>
                  Repository
                </Typography>
                <Typography variant="body2">{widget.repositoryName}</Typography>
              </Box>
            </Box>

            {widget.tags.length > 0 && (
              <Box>
                <Typography variant="subtitle2" gutterBottom>
                  Tags
                </Typography>
                <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap' }}>
                  {widget.tags.map((tag) => (
                    <Chip key={tag} label={tag} size="small" variant="outlined" />
                  ))}
                </Box>
              </Box>
            )}

            {widget.installedVersion && (
              <Alert severity="info">
                You have version <strong>{widget.installedVersion}</strong> installed.
                {widget.updateAvailable && (
                  <span> A newer version (<strong>{widget.version}</strong>) is available.</span>
                )}
              </Alert>
            )}
          </Stack>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Close</Button>
        {widget && (
          <Button
            variant="contained"
            disabled={widget.isTampered || refusal !== null || installMutation.isPending || (widget.installedVersion === widget.version)}
            onClick={() => confirmIfYanked(widget, () => installMutation.mutate())}
          >
            {installMutation.isPending ? 'Installing…' : widget.installedVersion ? 'Update' : 'Install'}
          </Button>
        )}
      </DialogActions>
      {yankedConfirm}
    </Dialog>
  )
}
