import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Grid from '@mui/material/Grid'
import Paper from '@mui/material/Paper'
import Skeleton from '@mui/material/Skeleton'
import Typography from '@mui/material/Typography'
import PlayArrowIcon from '@mui/icons-material/PlayArrow'
import MovieIcon from '@mui/icons-material/Movie'
import * as MuiIcons from '@mui/icons-material'

import { contentWidthSx } from '../../components/contentWidth'
import { PageHeader } from '../../components/PageHeader'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import type { SceneSummaryResponse } from '../../contracts/generated/automations'
import { describeSceneActivation, type SceneActivationNotice } from './sceneActivationNotice'
import { SceneActivationStatus } from './SceneActivationStatus'
import { Timestamp } from '../../lib/Timestamp'
import { describeRemovedDeviceActions } from '../../lib/missingReferences'
import { StatusPill } from '../ui/StatusPill'

const PAGE_TITLE = 'Scenes'
const PAGE_SUBTITLE = 'Set several devices at once.'
const EMPTY_TITLE = 'No scenes yet'
const EMPTY_BODY = 'Scenes set up for your home will appear here.'
const ERROR_LABEL = 'Scenes could not be loaded.'
const DISABLED_LABEL = 'Disabled'

export function BasicScenesPage() {
  const [outcome, setOutcome] = useState<{ sceneId: string; notice: SceneActivationNotice } | null>(null)

  const scenesQuery = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: ({ signal }) => apiClient.scenes.list(signal),
  })

  const [activatingId, setActivatingId] = useState<string | null>(null)
  const activateMutation = useMutation({
    mutationFn: apiClient.scenes.activate,
    onMutate: () => setOutcome(null),
    onSuccess: (result, sceneId) => {
      setOutcome({ sceneId, notice: describeSceneActivation(result, 'resident') })
      void queryClient.invalidateQueries({ queryKey: queryKeys.scenes })
    },
    onError: (_error, sceneId) => setOutcome({ sceneId, notice: { message: 'Scene could not be activated', severity: 'error' } }),
    onSettled: () => setActivatingId(null),
  })

  const scenes = scenesQuery.data ?? []

  return (
    <Box sx={(theme) => ({ p: { xs: 2, sm: 3 }, ...contentWidthSx(theme) })}>
      <Box sx={{ mb: 3 }}>
        <PageHeader title={PAGE_TITLE} subtitle={PAGE_SUBTITLE} />
      </Box>

      {scenesQuery.isPending && (
        <Grid container spacing={2}>
          {[1, 2, 3, 4].map((i) => (
            <Grid size={{ xs: 12, sm: 6, md: 4, lg: 3 }} key={i}>
              <Skeleton variant="rectangular" height={140} sx={{ borderRadius: 2 }} />
            </Grid>
          ))}
        </Grid>
      )}

      {scenesQuery.isError && <Alert severity="error">{ERROR_LABEL}</Alert>}

      {scenesQuery.isSuccess && scenes.length === 0 && (
        <Paper variant="outlined" sx={{ p: 6, textAlign: 'center', bgcolor: 'background.default' }}>
          <Typography variant="h6" color="textSecondary" gutterBottom>
            {EMPTY_TITLE}
          </Typography>
          <Typography variant="body2" color="textSecondary">
            {EMPTY_BODY}
          </Typography>
        </Paper>
      )}

      {scenesQuery.isSuccess && scenes.length > 0 && (
        <Grid container spacing={2}>
          {scenes.map((scene) => (
            <Grid size={{ xs: 12, sm: 6, md: 4, lg: 3 }} key={scene.id}>
              <BasicSceneCard
                scene={scene}
                isActivating={activatingId === scene.id}
                outcome={outcome?.sceneId === scene.id ? outcome.notice : null}
                onActivate={() => {
                  setActivatingId(scene.id)
                  activateMutation.mutate(scene.id)
                }}
              />
            </Grid>
          ))}
        </Grid>
      )}

    </Box>
  )
}

interface BasicSceneCardProps {
  scene: SceneSummaryResponse
  isActivating: boolean
  outcome: SceneActivationNotice | null
  onActivate: () => void
}

function BasicSceneCard({ scene, isActivating, outcome, onActivate }: BasicSceneCardProps) {
  const IconComponent =
    (scene.icon && (MuiIcons as unknown as Record<string, React.ElementType>)[scene.icon]) || MovieIcon

  return (
    <Card
      variant="outlined"
      data-testid="basic-scene-card"
      sx={{ height: '100%', display: 'flex', flexDirection: 'column' }}
    >
      <CardContent sx={{ flexGrow: 1 }}>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5 }}>
          <Box
            sx={{
              bgcolor: scene.color ? `${scene.color}15` : 'action.hover',
              p: 1,
              borderRadius: 2,
              display: 'flex',
            }}
          >
            <IconComponent sx={{ color: scene.color || 'action.active' }} />
          </Box>
          <Typography variant="subtitle1" sx={{ fontWeight: 700, lineHeight: 1.2 }}>
            {scene.name}
          </Typography>
        </Box>

        {scene.description && (
          <Typography variant="body2" color="textSecondary" sx={{ mt: 1.5 }}>
            {scene.description}
          </Typography>
        )}

        {!scene.isEnabled && <Chip size="small" label={DISABLED_LABEL} sx={{ mt: 1.5 }} />}
        {scene.missingDeviceActionCount > 0 && (
          <Box sx={{ mt: 1.5 }}>
            <StatusPill tone="warning">{describeRemovedDeviceActions(scene.missingDeviceActionCount)}</StatusPill>
          </Box>
        )}
        {scene.lastActivatedAtUtc && (
          <Typography variant="caption" color="textSecondary" sx={{ mt: 1.5, display: 'block' }}>
            Last activated: <Timestamp value={scene.lastActivatedAtUtc} />
          </Typography>
        )}
        {outcome && <SceneActivationStatus notice={outcome} />}
      </CardContent>

      <Box sx={{ p: 2, pt: 0 }}>
        <Button
          fullWidth
          variant="contained"
          size="small"
          startIcon={<PlayArrowIcon />}
          onClick={onActivate}
          disabled={!scene.isEnabled || isActivating}
          aria-label={`Activate ${scene.name}`}
          sx={{ borderRadius: 2 }}
        >
          Activate
        </Button>
      </Box>
    </Card>
  )
}
