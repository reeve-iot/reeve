import {
  Card,
  CardContent,
  Typography,
  Box,
  IconButton,
  Button,
  Tooltip,
  Switch,
  Chip,
  CircularProgress,
  Alert,
  Dialog,
  DialogTitle,
  DialogContent,
  DialogActions,
} from '@mui/material'
import PlayArrowIcon from '@mui/icons-material/PlayArrow'
import EditIcon from '@mui/icons-material/Edit'
import DeleteIcon from '@mui/icons-material/Delete'
import PreviewIcon from '@mui/icons-material/Preview'
import MovieIcon from '@mui/icons-material/Movie'
import * as MuiIcons from '@mui/icons-material'
import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import type { SceneSummaryResponse } from '../../contracts/generated/automations'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { ModelFindingBadge } from '../alerts/ModelFindingBadge'
import { ScenePreviewDialog } from './ScenePreviewDialog'
import { Timestamp } from '../../lib/Timestamp'
import { pluralize } from '../../lib/plural'
import { StatusPill } from '../ui/StatusPill'
import { describeRemovedDeviceActions } from '../../lib/missingReferences'
import type { SceneActivationNotice } from './sceneActivationNotice'
import { SceneActivationStatus } from './SceneActivationStatus'

interface SceneCardProps {
  scene: SceneSummaryResponse
  canManage: boolean
  onActivate: (id: string) => void
  onEdit: (id: string) => void
  onDelete: (id: string) => void
  onToggleEnabled: (id: string, enabled: boolean) => void
  activationOutcome?: SceneActivationNotice | null
}

export function SceneCard({ scene, canManage, onActivate, onEdit, onDelete, onToggleEnabled, activationOutcome = null }: SceneCardProps) {
  const [previewOpen, setPreviewOpen] = useState(false)
  const IconComponent = (scene.icon && (MuiIcons as unknown as Record<string, React.ElementType>)[scene.icon]) || MovieIcon

  const sceneQuery = useQuery({
    queryKey: queryKeys.scene(scene.id),
    queryFn: () => apiClient.scenes.get(scene.id),
    enabled: previewOpen,
  })

  return (
    <Card variant="outlined" sx={{
      height: '100%',
      display: 'flex',
      flexDirection: 'column',
      position: 'relative',
      overflow: 'visible',
      '&::before': scene.color ? {
        content: '""',
        position: 'absolute',
        top: -1,
        left: -1,
        right: -1,
        height: 4,
        bgcolor: scene.color,
        borderRadius: '4px 4px 0 0',
      } : {}
    }}>
      <CardContent sx={{ flexGrow: 1, pt: scene.color ? 2.5 : 2 }}>
        <Box sx={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', mb: 1 }}>
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5 }}>
            <Box sx={{
              bgcolor: scene.color ? `${scene.color}15` : 'action.hover',
              p: 1,
              borderRadius: 2,
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'center'
            }}>
              <IconComponent sx={{ color: scene.color || 'action.active' }} />
            </Box>
            <Box>
              <Typography variant="subtitle1" sx={{ fontWeight: 700, lineHeight: 1.2 }}>
                {scene.name}
              </Typography>
              <Typography variant="caption" color="textSecondary">
                {pluralize(scene.actionCount, 'action')}
              </Typography>
              <ModelFindingBadge errors={scene.modelFindingCount} warnings={scene.modelWarningCount} />
              {scene.missingDeviceActionCount > 0 && (
                <Box sx={{ mt: 0.5 }}>
                  <StatusPill tone="warning">
                    {describeRemovedDeviceActions(scene.missingDeviceActionCount)}
                  </StatusPill>
                </Box>
              )}
            </Box>
          </Box>
          {canManage ? (
            <Tooltip title={scene.isEnabled ? 'Enabled' : 'Disabled'}>
              <Switch
                size="small"
                checked={scene.isEnabled}
                onChange={(e) => onToggleEnabled(scene.id, e.target.checked)}
                slotProps={{
                  input: {
                    'aria-label': scene.isEnabled ? `Disable scene ${scene.name}` : `Enable scene ${scene.name}`,
                  }
                }}
              />
            </Tooltip>
          ) : (
            !scene.isEnabled && <Chip size="small" label="Disabled" />
          )}
        </Box>

        {scene.description && (
          <Typography variant="body2" color="textSecondary" sx={{
            mt: 1.5,
            display: '-webkit-box',
            WebkitLineClamp: 2,
            WebkitBoxOrient: 'vertical',
            overflow: 'hidden',
            lineHeight: 1.5
          }}>
            {scene.description}
          </Typography>
        )}

        {scene.lastActivatedAtUtc && (
          <Typography variant="caption" color="textSecondary" sx={{ mt: 2, display: 'block', fontStyle: 'italic' }}>
            Last activated: <Timestamp value={scene.lastActivatedAtUtc} />
          </Typography>
        )}
        {activationOutcome && <SceneActivationStatus notice={activationOutcome} />}
      </CardContent>

      <Box sx={{ p: 2, pt: 0, display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <Button
          startIcon={<PlayArrowIcon />}
          variant="contained"
          size="small"
          fullWidth
          onClick={() => onActivate(scene.id)}
          disabled={!scene.isEnabled}
          aria-label={`Activate ${scene.name}`}
          sx={{ mr: 1, borderRadius: 2 }}
        >
          Activate
        </Button>
        <Box sx={{ display: 'flex' }}>
          <Tooltip title="Preview scene">
            <IconButton size="small" onClick={() => setPreviewOpen(true)} sx={{ mr: 0.5 }} aria-label={`Preview ${scene.name}`}>
              <PreviewIcon fontSize="small" />
            </IconButton>
          </Tooltip>
          {canManage && (
            <>
              <Tooltip title="Edit scene">
                <IconButton size="small" onClick={() => onEdit(scene.id)} sx={{ mr: 0.5 }} aria-label={`Edit ${scene.name}`}>
                  <EditIcon fontSize="small" />
                </IconButton>
              </Tooltip>
              <Tooltip title="Delete scene">
                <IconButton size="small" color="error" onClick={() => onDelete(scene.id)} aria-label={`Delete ${scene.name}`}>
                  <DeleteIcon fontSize="small" />
                </IconButton>
              </Tooltip>
            </>
          )}
        </Box>
      </Box>

      {previewOpen && sceneQuery.isLoading && (
        <Dialog open onClose={() => setPreviewOpen(false)} maxWidth="md" fullWidth>
          <DialogTitle>Scene preview - {scene.name}</DialogTitle>
          <DialogContent sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', minHeight: 200 }}>
            <CircularProgress />
          </DialogContent>
        </Dialog>
      )}

      {previewOpen && sceneQuery.isError && (
        <Dialog open onClose={() => setPreviewOpen(false)} maxWidth="sm" fullWidth>
          <DialogTitle>Scene preview - {scene.name}</DialogTitle>
          <DialogContent>
            <Alert severity="error">Failed to load scene details</Alert>
          </DialogContent>
          <DialogActions>
            <Button onClick={() => setPreviewOpen(false)} variant="outlined">Close</Button>
          </DialogActions>
        </Dialog>
      )}

      {sceneQuery.data && (
        <ScenePreviewDialog
          open={previewOpen}
          scene={sceneQuery.data}
          onClose={() => setPreviewOpen(false)}
        />
      )}
    </Card>
  )
}
