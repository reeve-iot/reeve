import {
  Drawer,
  Box,
  Typography,
  TextField,
  Button,
  Stack,
  Divider,
  IconButton,
  FormControlLabel,
  Switch,
  Alert,
} from '@mui/material'
import { useQuery } from '@tanstack/react-query'
import CloseIcon from '@mui/icons-material/Close'
import AddIcon from '@mui/icons-material/Add'
import CameraAltIcon from '@mui/icons-material/CameraAlt'
import { useState, useMemo } from 'react'
import type {
  CreateSceneDeviceActionRequest,
  UpdateSceneRequest,
  SceneResponse,
} from '../../contracts/generated/automations'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { FindingList } from '../alerts/FindingList'
import { SceneDeviceActionEditor } from './SceneDeviceActionEditor'
import { CaptureCurrentStateDialog } from './CaptureCurrentStateDialog'
import * as MuiIcons from '@mui/icons-material'
import { DecimalGuardContext, useDecimalGuard } from '../../lib/decimalGuard'

interface SceneFormProps {
  open: boolean
  onClose: () => void
  onSave: (scene: UpdateSceneRequest) => void
  scene?: SceneResponse
  editing?: boolean
  loadFailed?: boolean
  devices: TypedDeviceSummary[]
  isSaving: boolean
  saveError?: Error | null
}

const AVAILABLE_COLORS = [
  '#42a5f5',
  '#66bb6a',
  '#ffa726',
  '#ef5350',
  '#ab47bc',
  '#26c6da',
  '#78909c',
]

const AVAILABLE_ICONS = [
  'Movie', 'Home', 'Lightbulb', 'NightsStay', 'WbSunny',
  'DinnerDining', 'Weekend', 'MeetingRoom', 'Lock', 'Fan'
]

function emptyForm(): UpdateSceneRequest {
  return {
    name: '',
    description: '',
    icon: 'Movie',
    color: '#42a5f5',
    isEnabled: true,
    actions: [],
    bypassExecutorPermissions: false,
  }
}

function formOf(scene: SceneResponse): UpdateSceneRequest {
  return {
    name: scene.name,
    description: scene.description || '',
    icon: scene.icon || 'Movie',
    color: scene.color || '#42a5f5',
    isEnabled: scene.isEnabled,
    actions: scene.actions.map(a => ({
      deviceId: a.deviceId,
      capabilityKey: a.capabilityKey,
      targetValueJson: a.targetValueJson
    })),
    bypassExecutorPermissions: scene.bypassExecutorPermissions,
  }
}

function useSceneFormData(open: boolean, scene: SceneResponse | undefined, editing: boolean) {
  const [formData, setFormData] = useState<UpdateSceneRequest>(emptyForm)
  const target = open ? (scene?.id ?? (editing ? null : 'new')) : null
  const [seeded, setSeeded] = useState<string | null>(null)
  if (target !== seeded) {
    setSeeded(target)
    if (target !== null) setFormData(scene ? formOf(scene) : emptyForm())
  }
  return [formData, setFormData] as const
}

export function SceneForm({ open, onClose, onSave, scene, editing = scene !== undefined, loadFailed = false, devices, isSaving, saveError }: SceneFormProps) {
  const [formData, setFormData] = useSceneFormData(open, scene, editing)
  const [captureDialogOpen, setCaptureDialogOpen] = useState(false)

  const removedDeviceIds = useMemo(
    () => new Set((scene?.actions ?? []).filter((action) => action.deviceMissing).map((action) => action.deviceId)),
    [scene],
  )

  const selectedDeviceIds = useMemo(
    () => Array.from(new Set(formData.actions.map((action) => action.deviceId).filter((id) => id && !removedDeviceIds.has(id)))).sort(),
    [formData.actions, removedDeviceIds],
  )

  const deviceDetailsQuery = useQuery({
    queryKey: queryKeys.typedDevicesBulk(selectedDeviceIds),
    queryFn: () => apiClient.devices.getTypedDevicesBulk(selectedDeviceIds),
    enabled: open && selectedDeviceIds.length > 0,
  })

  const deviceDetailsById = useMemo<Record<string, TypedDeviceDetail>>(
    () => Object.fromEntries((deviceDetailsQuery.data ?? []).map((device) => [device.id, device])),
    [deviceDetailsQuery.data],
  )

  const handleAddAction = () => {
    setFormData(prev => ({
      ...prev,
      actions: [...prev.actions, { deviceId: '', capabilityKey: '', targetValueJson: '' }]
    }))
  }

  const handleUpdateAction = (index: number, updates: Partial<CreateSceneDeviceActionRequest>) => {
    setFormData(prev => ({
      ...prev,
      actions: prev.actions.map((a, i) => i === index ? { ...a, ...updates } : a)
    }))
  }

  const handleRemoveAction = (index: number) => {
    setFormData(prev => ({
      ...prev,
      actions: prev.actions.filter((_, i) => i !== index)
    }))
  }

  const handleCaptureCurrentState = (capturedActions: CreateSceneDeviceActionRequest[]) => {
    setFormData(prev => {
      const existing = new Map(
        prev.actions.map(a => [`${a.deviceId}::${a.capabilityKey}`, a])
      )
      for (const captured of capturedActions) {
        existing.set(`${captured.deviceId}::${captured.capabilityKey}`, captured)
      }
      return { ...prev, actions: Array.from(existing.values()) }
    })
    setCaptureDialogOpen(false)
  }

  const decimalGuard = useDecimalGuard()
  const isValid = formData.name.trim().length > 0 && formData.actions.length > 0 &&
                  formData.actions.every(a => a.deviceId && a.capabilityKey && a.targetValueJson !== '')

  return (
    <Drawer
      anchor="right"
      open={open}
      onClose={onClose}
      slotProps={{ paper: { sx: { width: { xs: '100%', md: 600 } } } }}
    >
      <DecimalGuardContext value={decimalGuard.registry}>
        <Box sx={{ p: 3, height: '100%', display: 'flex', flexDirection: 'column' }}>
          <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', mb: 3 }}>
            <Typography variant="h5" sx={{ fontWeight: 700 }}>
              {editing ? 'Edit scene' : 'Create scene'}
            </Typography>
            <IconButton onClick={onClose} size="small">
              <CloseIcon />
            </IconButton>
          </Box>

          <Stack spacing={3} sx={{ flexGrow: 1, overflowY: 'auto', pr: 1, pb: 2 }}>
            {loadFailed ? <Alert severity="error">The scene could not be loaded.</Alert> : null}
            {scene && scene.modelFindingCount + scene.modelWarningCount > 0 && (
              <FindingList source={{ objectType: 'scene', objectId: scene.id }} headingLevel={4} />
            )}
            <TextField
              fullWidth
              label="Name"
              value={formData.name}
              onChange={(e) => setFormData({ ...formData, name: e.target.value })}
              placeholder="e.g., Movie night"
            />

            <TextField
              fullWidth
              label="Description"
              multiline
              rows={2}
              value={formData.description || ''}
              onChange={(e) => setFormData({ ...formData, description: e.target.value })}
            />

            <Box>
              <Typography variant="subtitle2" sx={{ mb: 1, fontWeight: 600 }}>Icon</Typography>
              <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }}>
                {AVAILABLE_ICONS.map(iconName => {
                  const IconComp = (MuiIcons as unknown as Record<string, React.ElementType>)[iconName] || MuiIcons.Help
                  const isSelected = formData.icon === iconName
                  return (
                    <IconButton
                      key={iconName}
                      onClick={() => setFormData({ ...formData, icon: iconName })}
                      sx={{
                        border: '2px solid',
                        borderColor: isSelected ? 'primary.main' : 'transparent',
                        bgcolor: isSelected ? 'primary.light' : 'action.hover',
                        color: isSelected ? 'primary.contrastText' : 'action.active'
                      }}
                    >
                      <IconComp />
                    </IconButton>
                  )
                })}
              </Box>
            </Box>

            <Box>
              <Typography variant="subtitle2" sx={{ mb: 1, fontWeight: 600 }}>Theme color</Typography>
              <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1.5 }}>
                {AVAILABLE_COLORS.map(color => (
                  <Box
                    key={color}
                    onClick={() => setFormData({ ...formData, color })}
                    sx={{
                      width: 32,
                      height: 32,
                      borderRadius: '50%',
                      bgcolor: color,
                      cursor: 'pointer',
                      border: '3px solid',
                      borderColor: formData.color === color ? 'white' : 'transparent',
                      boxShadow: formData.color === color ? '0 0 0 2px #C9A267' : 'none'
                    }}
                  />
                ))}
              </Box>
            </Box>

            <FormControlLabel
              control={
                <Switch
                  checked={formData.isEnabled}
                  onChange={(e) => setFormData({ ...formData, isEnabled: e.target.checked })}
                />
              }
              label="Enabled"
            />

            <Box>
              <FormControlLabel
                control={
                  <Switch
                    checked={formData.bypassExecutorPermissions}
                    onChange={(e) => setFormData({ ...formData, bypassExecutorPermissions: e.target.checked })}
                    slotProps={{ input: { 'aria-label': 'Bypass executor permissions' } }}
                  />
                }
                label="Bypass executor permissions"
              />
              <Typography variant="caption" color="textSecondary" sx={{ display: 'block', ml: 4, mt: -0.5 }}>
                {formData.bypassExecutorPermissions
                  ? 'On: anyone allowed to run this scene actuates its devices — even devices they cannot control directly. The scene is the authority.'
                  : 'Off: each device action runs with the runner’s own device permissions; actions on devices they cannot control are skipped.'}
              </Typography>
            </Box>

            <Divider />

            <Box>
              <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', mb: 2 }}>
                <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>Actions</Typography>
                <Box sx={{ display: 'flex', gap: 1 }}>
                  <Button
                    startIcon={<CameraAltIcon />}
                    variant="outlined"
                    size="small"
                    onClick={() => setCaptureDialogOpen(true)}
                  >
                    Capture
                  </Button>
                  <Button
                    startIcon={<AddIcon />}
                    variant="outlined"
                    size="small"
                    onClick={handleAddAction}
                  >
                    Add action
                  </Button>
                </Box>
              </Box>

              <Stack spacing={2}>
                {formData.actions.length === 0 ? (
                  <Typography variant="body2" color="textSecondary" sx={{ fontStyle: 'italic', textAlign: 'center', py: 3 }}>
                    No actions added. Add at least one action to create a scene.
                  </Typography>
                ) : (
                  formData.actions.map((action, index) => (
                    <SceneDeviceActionEditor
                      key={index}
                      action={action}
                      devices={devices}
                      deviceDetailsById={deviceDetailsById}
                      deviceRemoved={removedDeviceIds.has(action.deviceId)}
                      onChange={(updates) => handleUpdateAction(index, updates)}
                      onRemove={() => handleRemoveAction(index)}
                    />
                  ))
                )}
              </Stack>
            </Box>
          </Stack>

          {saveError && (
            <Alert severity="error" sx={{ mt: 2 }} role="alert" data-testid="scene-save-error">
              {saveError.message}
            </Alert>
          )}

          <Box sx={{ pt: 3, display: 'flex', gap: 2 }}>
            <Button fullWidth variant="outlined" onClick={onClose}>
              Cancel
            </Button>
            <Button
              fullWidth
              variant="contained"
              onClick={() => onSave(formData)}
              disabled={!isValid || decimalGuard.blocked || isSaving || (editing && scene === undefined)}
            >
              {isSaving ? 'Saving...' : (editing ? 'Update scene' : 'Create scene')}
            </Button>
          </Box>
        </Box>
      </DecimalGuardContext>

      <CaptureCurrentStateDialog
        open={captureDialogOpen}
        devices={devices}
        onConfirm={handleCaptureCurrentState}
        onCancel={() => setCaptureDialogOpen(false)}
      />
    </Drawer>
  )
}
