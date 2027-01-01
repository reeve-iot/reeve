import Box from '@mui/material/Box'
import TextField from '@mui/material/TextField'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import FormHelperText from '@mui/material/FormHelperText'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import Typography from '@mui/material/Typography'
import Divider from '@mui/material/Divider'
import IconButton from '@mui/material/IconButton'
import Button from '@mui/material/Button'
import AddIcon from '@mui/icons-material/Add'
import DeleteIcon from '@mui/icons-material/Delete'
import ArrowUpwardIcon from '@mui/icons-material/ArrowUpward'
import ArrowDownwardIcon from '@mui/icons-material/ArrowDownward'
import { useQuery } from '@tanstack/react-query'
import { typedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import type { CameraEntry, CameraWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function CameraSettingsForm({ draft: d, onChange }: SettingsFormProps<CameraWidget>) {
  const { data: devices } = useQuery(typedDevicesQueryOptions)
  const update = (updates: Partial<CameraWidget>) => onChange({ ...d, ...updates })
  const cameras: CameraEntry[] = d.cameras ?? []

  const updateCameras = (updated: CameraEntry[]) => {
    update({ cameras: updated })
  }

  const addCamera = () => {
    updateCameras([
      ...cameras,
      {
        id: crypto.randomUUID(),
        label: `Camera ${cameras.length + 1}`,
        url: '',
        streamType: 'snapshot',
        refreshIntervalSeconds: 30,
      },
    ])
  }

  const removeCamera = (index: number) => {
    updateCameras(cameras.filter((_, i) => i !== index))
  }

  const moveCamera = (index: number, direction: 'up' | 'down') => {
    const next = [...cameras]
    const swapIndex = direction === 'up' ? index - 1 : index + 1
    if (swapIndex < 0 || swapIndex >= next.length) return
    const moved = next[index]
    next[index] = next[swapIndex]
    next[swapIndex] = moved
    updateCameras(next)
  }

  const updateCamera = (index: number, updates: Partial<CameraEntry>) => {
    const next = cameras.map((c, i) => (i === index ? { ...c, ...updates } : c))
    updateCameras(next)
  }

  const cameraDevices = (devices ?? []).filter((dev) => dev.deviceType === 'Camera')

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <TextField
        label="Grid columns"
        type="number"
        value={d.gridColumns ?? Math.max(1, Math.ceil(Math.sqrt(Math.max(1, cameras.length))))}
        onChange={(e) => update({ gridColumns: Math.max(1, Number(e.target.value)) })}
        fullWidth
        slotProps={{ htmlInput: { min: 1, max: 9, step: 1 } }}
        helperText="Auto-calculated if not set"
      />
      <Divider />
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
        <Typography variant="subtitle2">Cameras ({cameras.length})</Typography>
        <Button size="small" startIcon={<AddIcon />} onClick={addCamera} variant="outlined">
          Add camera
        </Button>
      </Box>
      {cameras.map((camera, index) => (
        <Box
          key={camera.id}
          sx={{ border: 1, borderColor: 'divider', borderRadius: 1, p: 1.5, display: 'flex', flexDirection: 'column', gap: 1.5 }}
        >
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
            <Typography variant="caption" color="textSecondary" sx={{ flex: 1 }}>
              Camera {index + 1}
            </Typography>
            <IconButton
              size="small"
              onClick={() => moveCamera(index, 'up')}
              disabled={index === 0}
              aria-label="move camera up"
            >
              <ArrowUpwardIcon fontSize="small" />
            </IconButton>
            <IconButton
              size="small"
              onClick={() => moveCamera(index, 'down')}
              disabled={index === cameras.length - 1}
              aria-label="move camera down"
            >
              <ArrowDownwardIcon fontSize="small" />
            </IconButton>
            <IconButton
              size="small"
              onClick={() => removeCamera(index)}
              color="error"
              aria-label="remove camera"
            >
              <DeleteIcon fontSize="small" />
            </IconButton>
          </Box>
          <TextField
            label="Label"
            value={camera.label}
            onChange={(e) => updateCamera(index, { label: e.target.value })}
            size="small"
            fullWidth
          />
          <FormControl fullWidth size="small">
            <InputLabel id={`camera-source-label-${index}`}>Source</InputLabel>
            <Select
              labelId={`camera-source-label-${index}`}
              value={camera.source ?? 'url'}
              label="Source"
              onChange={(e) => updateCamera(index, { source: e.target.value as CameraEntry['source'] })}
            >
              <MenuItem value="device">Camera device</MenuItem>
              <MenuItem value="url">URL</MenuItem>
            </Select>
          </FormControl>
          {camera.source === 'device' ? (
            <FormControl fullWidth size="small">
              <InputLabel id={`camera-device-label-${index}`}>Camera device</InputLabel>
              <Select
                labelId={`camera-device-label-${index}`}
                value={cameraDevices.some((dev) => dev.id === camera.deviceId) ? camera.deviceId : ''}
                label="Camera device"
                onChange={(e) => updateCamera(index, { deviceId: e.target.value || undefined })}
              >
                {cameraDevices.map((dev) => (
                  <MenuItem key={dev.id} value={dev.id}>
                    {dev.friendlyName}
                  </MenuItem>
                ))}
              </Select>
              {cameraDevices.length === 0 && (
                <FormHelperText>No camera devices are paired yet.</FormHelperText>
              )}
            </FormControl>
          ) : (
            <>
              <FormControl fullWidth size="small">
                <InputLabel id={`camera-stream-type-label-${index}`}>Stream type</InputLabel>
                <Select
                  labelId={`camera-stream-type-label-${index}`}
                  value={camera.streamType}
                  label="Stream type"
                  onChange={(e) => updateCamera(index, { streamType: e.target.value as CameraEntry['streamType'] })}
                >
                  <MenuItem value="snapshot">Snapshot (auto-refresh)</MenuItem>
                  <MenuItem value="mjpeg">MJPEG</MenuItem>
                  <MenuItem value="hls">HLS</MenuItem>
                </Select>
              </FormControl>
              <TextField
                label="URL"
                value={camera.url}
                onChange={(e) => updateCamera(index, { url: e.target.value })}
                size="small"
                fullWidth
                placeholder={
                  camera.streamType === 'hls'
                    ? 'https://your-camera.local/stream.m3u8'
                    : 'https://your-camera.local/snapshot.jpg'
                }
              />
              {camera.streamType === 'snapshot' && (
                <TextField
                  label="Refresh interval (seconds)"
                  type="number"
                  value={camera.refreshIntervalSeconds}
                  onChange={(e) =>
                    updateCamera(index, { refreshIntervalSeconds: Math.max(1, Number(e.target.value)) })
                  }
                  size="small"
                  fullWidth
                  slotProps={{ htmlInput: { min: 1 } }}
                />
              )}
              <TextField
                label="Linked device ID (for motion badge)"
                value={camera.deviceId ?? ''}
                onChange={(e) => updateCamera(index, { deviceId: e.target.value || undefined })}
                size="small"
                fullWidth
                placeholder="Optional device ID for motion detection"
              />
            </>
          )}
        </Box>
      ))}
      {cameras.length === 0 && (
        <Typography variant="caption" color="textSecondary" sx={{ textAlign: 'center', py: 1 }}>
          No cameras added. Click "Add camera" to get started.
        </Typography>
      )}
    </Box>
  )
}
