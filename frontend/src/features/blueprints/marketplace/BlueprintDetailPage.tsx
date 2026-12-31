import { useState } from 'react'
import { useNavigate, useParams } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Divider from '@mui/material/Divider'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import DownloadIcon from '@mui/icons-material/Download'
import OpenInNewIcon from '@mui/icons-material/OpenInNew'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { BlueprintGraphPreview } from './BlueprintGraphPreview'
import { BlueprintInstallDialog } from './BlueprintInstallDialog'
import { PageHeader } from '../../../components/PageHeader'

export function BlueprintDetailPage() {
  const navigate = useNavigate()
  const { repositoryId, blueprintSlug } = useParams<{ repositoryId: string; blueprintSlug: string }>()
  const [installOpen, setInstallOpen] = useState(false)

  const detailQuery = useQuery({
    queryKey: queryKeys.blueprintMarketplaceDetail(repositoryId ?? '', blueprintSlug ?? ''),
    queryFn: ({ signal }) =>
      apiClient.blueprints.getMarketplaceDetail(repositoryId!, blueprintSlug!, signal),
    enabled: !!repositoryId && !!blueprintSlug,
  })

  const detail = detailQuery.data

  const workflowContent = detail?.contentJson
    ? (() => {
        try {
          return JSON.parse(detail.contentJson) as {
            definitionJson?: string
            inputParametersJson?: string | null
            outputParametersJson?: string | null
          }
        } catch {
          return null
        }
      })()
    : null

  return (
    <Box sx={{ p: 3, maxWidth: 900, mx: 'auto' }}>
      <Button
        size="small"
        startIcon={<ArrowBackIcon />}
        onClick={() => navigate('/app/blueprints/marketplace')}
        sx={{ mb: 1, ml: -2 }}
      >
        Back to marketplace
      </Button>

      <Box sx={{ mb: 2 }}>
        <PageHeader
          title={detail?.name ?? 'Blueprint'}
          subtitle={
            detail && (
              <>
                Version {detail.version}
                {detail.author ? ` · ${detail.author}` : ''}
                {' · '}{detail.installCount} install{detail.installCount !== 1 ? 's' : ''}
                {' · Repository: '}{detail.repositoryName}
              </>
            )
          }
          primaryAction={
            detail && (
              <Stack direction="row" spacing={1}>
                {detail.sourceDeepLinkUrl && (
                  <Button
                    variant="outlined"
                    size="small"
                    href={detail.sourceDeepLinkUrl}
                    target="_blank"
                    rel="noopener noreferrer"
                    endIcon={<OpenInNewIcon />}
                  >
                    Source
                  </Button>
                )}
                <Button
                  variant="contained"
                  startIcon={<DownloadIcon />}
                  onClick={() => setInstallOpen(true)}
                >
                  Install
                </Button>
              </Stack>
            )
          }
        />
      </Box>

      {detailQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
          <CircularProgress />
        </Box>
      )}

      {detailQuery.isError && (
        <Alert severity="error">Failed to load blueprint details.</Alert>
      )}

      {detail && (
        <Stack spacing={3}>
          <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap' }}>
            {detail.yanked && <Chip label="Yanked" size="small" color="warning" />}
            {detail.category && <Chip label={detail.category} size="small" color="primary" variant="outlined" />}
            {detail.tags.map((t) => <Chip key={t} label={t} size="small" variant="outlined" />)}
          </Stack>

          {detail.description && (
            <Paper variant="outlined" sx={{ p: 2 }}>
              <Typography variant="body1">{detail.description}</Typography>
            </Paper>
          )}

          {detail.changelog && (
            <>
              <Typography variant="subtitle1" sx={{ fontWeight: 'bold' }}>Changelog</Typography>
              <Paper variant="outlined" sx={{ p: 2 }}>
                <Typography variant="body2" sx={{ whiteSpace: 'pre-wrap' }}>{detail.changelog}</Typography>
              </Paper>
            </>
          )}

          <Divider />

          <Box>
            <Typography variant="subtitle1" sx={{ fontWeight: 'bold' }} gutterBottom>
              Workflow graph preview
            </Typography>
            <BlueprintGraphPreview
              definitionJson={workflowContent?.definitionJson ?? null}
              inputParametersJson={workflowContent?.inputParametersJson}
              outputParametersJson={workflowContent?.outputParametersJson}
              height={360}
            />
          </Box>
        </Stack>
      )}

      {detail && installOpen && (
        <BlueprintInstallDialog
          open={installOpen}
          detail={detail}
          onClose={() => setInstallOpen(false)}
          onInstalled={() => {
            setInstallOpen(false)
            void navigate('/app/blueprints/installed')
          }}
        />
      )}
    </Box>
  )
}
