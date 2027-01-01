import { useState } from 'react'
import { useParams, useNavigate } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Collapse from '@mui/material/Collapse'
import Divider from '@mui/material/Divider'
import IconButton from '@mui/material/IconButton'
import Link from '@mui/material/Link'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import ExpandLessIcon from '@mui/icons-material/ExpandLess'
import OpenInNewIcon from '@mui/icons-material/OpenInNew'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { WidgetPreviewSandbox } from './WidgetPreviewSandbox'
import { WidgetInstallDialog } from './WidgetInstallDialog'
import { Timestamp } from '../../../lib/Timestamp'
import { PageHeader } from '../../../components/PageHeader'
import { repositoryTrustLabel } from '../../../components/repositoryTrust'
import { YankedChips } from '../../ui/YankedChips'
import { widgetSdkRefusal } from '../widgetSdk'
import { WidgetSdkAlert } from '../WidgetSdkAlert'

export function WidgetDetailPage() {
  const { repositoryId, widgetId } = useParams<{ repositoryId: string; widgetId: string }>()
  const navigate = useNavigate()

  const [showPreview, setShowPreview] = useState(false)
  const [showInstallDialog, setShowInstallDialog] = useState(false)
  const [manifestExpanded, setManifestExpanded] = useState(false)

  const detailQuery = useQuery({
    queryKey: queryKeys.widgetGalleryDetail(repositoryId!, widgetId!),
    queryFn: ({ signal }) =>
      apiClient.widgets.getGalleryDetail(repositoryId!, decodeURIComponent(widgetId!), signal),
    enabled: !!repositoryId && !!widgetId,
  })

  const widget = detailQuery.data
  const refusal = widgetSdkRefusal(widget?.sdkCompatibility)
  const blocked = Boolean(widget?.isTampered) || refusal !== null

  return (
    <Box sx={{ p: 3, maxWidth: 800 }}>
      <Button
        size="small"
        startIcon={<ArrowBackIcon />}
        onClick={() => navigate('/app/widgets/gallery')}
        sx={{ mb: 1, ml: -2 }}
      >
        Back to gallery
      </Button>
      <Box sx={{ mb: 2 }}>
        <PageHeader title={widget?.name ?? 'Widget detail'} subtitle="Widget details and compatibility." />
      </Box>

      {detailQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 6 }}>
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
          {widget.screenshotUrl && (
            <Box
              component="img"
              src={widget.screenshotUrl}
              alt={`${widget.name} screenshot`}
              sx={{ width: '100%', maxHeight: 300, objectFit: 'cover', borderRadius: 1, border: 1, borderColor: 'divider' }}
            />
          )}

          <Box sx={{ display: 'flex', gap: 1, flexWrap: 'wrap' }}>
            <Chip label={`v${widget.version}`} size="small" variant="outlined" />
            {widget.category && <Chip label={widget.category} size="small" color="primary" variant="outlined" />}
            <Chip label={repositoryTrustLabel(widget.trustLevel)} size="small" variant="outlined" />
            {widget.installedVersion && (
              <Chip label={`Installed v${widget.installedVersion}`} size="small" color="success" />
            )}
            {widget.updateAvailable && <Chip label="Update available" size="small" color="info" />}
            <YankedChips {...widget} />
            {widget.isTampered && <Chip label="Tampered" size="small" color="error" />}
          </Box>

          {widget.description && (
            <Box>
              <Typography variant="subtitle2" gutterBottom>Description</Typography>
              <Typography variant="body2" color="textSecondary">{widget.description}</Typography>
            </Box>
          )}

          <Divider />

          <Box>
            <Typography variant="subtitle2" gutterBottom>Compatibility</Typography>
            <Stack spacing={1}>
              {refusal && <WidgetSdkAlert refusal={refusal} />}
              {widget.sdkCompatibility?.requiredSdkVersion && (
                <Box sx={{ display: 'flex', gap: 1, alignItems: 'center' }}>
                  <Typography variant="body2" color="textSecondary" sx={{ minWidth: 180 }}>
                    Minimum Reeve SDK:
                  </Typography>
                  <Typography variant="body2">
                    {widget.sdkCompatibility.requiredSdkVersion} (this Reeve provides SDK{' '}
                    {widget.sdkCompatibility.providedSdkVersion})
                  </Typography>
                </Box>
              )}
              <Box sx={{ display: 'flex', gap: 1, alignItems: 'center' }}>
                <Typography variant="body2" color="textSecondary" sx={{ minWidth: 180 }}>
                  Min backend version:
                </Typography>
                <Typography variant="body2">
                  {widget.minBackendVersion ?? 'Not declared'}
                </Typography>
              </Box>
              <Box sx={{ display: 'flex', gap: 1, alignItems: 'center' }}>
                <Typography variant="body2" color="textSecondary" sx={{ minWidth: 180 }}>
                  Repository:
                </Typography>
                <Typography variant="body2">{widget.repositoryName}</Typography>
              </Box>
              <Box sx={{ display: 'flex', gap: 1, alignItems: 'center' }}>
                <Typography variant="body2" color="textSecondary" sx={{ minWidth: 180 }}>
                  Install count:
                </Typography>
                <Typography variant="body2">{widget.installCount}</Typography>
              </Box>
              <Box sx={{ display: 'flex', gap: 1, alignItems: 'center' }}>
                <Typography variant="body2" color="textSecondary" sx={{ minWidth: 180 }}>
                  Last updated:
                </Typography>
                <Typography variant="body2">
                  <Timestamp value={widget.fetchedUtc} />
                </Typography>
              </Box>
              {widget.author && (
                <Box sx={{ display: 'flex', gap: 1, alignItems: 'center' }}>
                  <Typography variant="body2" color="textSecondary" sx={{ minWidth: 180 }}>
                    Author:
                  </Typography>
                  <Typography variant="body2">{widget.author}</Typography>
                </Box>
              )}
            </Stack>
          </Box>

          {(widget.sourceUrl || widget.changelogUrl) && (
            <Box>
              <Typography variant="subtitle2" gutterBottom>Links</Typography>
              <Stack direction="row" spacing={2}>
                {widget.sourceUrl && (
                  <Link href={widget.sourceUrl} target="_blank" rel="noopener noreferrer" sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
                    Source <OpenInNewIcon fontSize="inherit" />
                  </Link>
                )}
                {widget.changelogUrl && (
                  <Link href={widget.changelogUrl} target="_blank" rel="noopener noreferrer" sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
                    Changelog <OpenInNewIcon fontSize="inherit" />
                  </Link>
                )}
              </Stack>
            </Box>
          )}

          {widget.tags.length > 0 && (
            <Box>
              <Typography variant="subtitle2" gutterBottom>Tags</Typography>
              <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap' }}>
                {widget.tags.map((tag) => (
                  <Chip key={tag} label={tag} size="small" variant="outlined" />
                ))}
              </Box>
            </Box>
          )}

          <Box>
            <Box
              sx={{ display: 'flex', alignItems: 'center', cursor: 'pointer' }}
              onClick={() => setManifestExpanded(!manifestExpanded)}
            >
              <Typography variant="subtitle2">Manifest JSON</Typography>
              <IconButton size="small">
                {manifestExpanded ? <ExpandLessIcon /> : <ExpandMoreIcon />}
              </IconButton>
            </Box>
            <Collapse in={manifestExpanded}>
              <Box
                component="pre"
                sx={{
                  bgcolor: 'action.hover',
                  p: 2,
                  borderRadius: 1,
                  overflow: 'auto',
                  fontSize: '0.75rem',
                  maxHeight: 300,
                }}
              >
                {(() => {
                  try {
                    return JSON.stringify(JSON.parse(widget.manifestJson), null, 2)
                  } catch {
                    return widget.manifestJson
                  }
                })()}
              </Box>
            </Collapse>
          </Box>

          <Divider />

          <Stack direction="row" spacing={2}>
            <Button
              variant="outlined"
              disabled={blocked}
              onClick={() => setShowPreview(!showPreview)}
            >
              {showPreview ? 'Close preview' : 'Preview'}
            </Button>
            <Button
              variant="contained"
              disabled={blocked}
              onClick={() => setShowInstallDialog(true)}
            >
              {widget.installedVersion ? 'Update' : 'Install'}
            </Button>
          </Stack>

          {showPreview && !blocked && (
            <WidgetPreviewSandbox
              repoId={widget.repositoryId}
              widgetId={widget.widgetId}
              widgetName={widget.name}
              manifestJson={widget.manifestJson}
            />
          )}
        </Stack>
      )}

      {showInstallDialog && widget && (
        <WidgetInstallDialog
          widget={widget}
          onClose={() => setShowInstallDialog(false)}
          onInstalled={() => {
            setShowInstallDialog(false)
            void detailQuery.refetch()
          }}
        />
      )}
    </Box>
  )
}
