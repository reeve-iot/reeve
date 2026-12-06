import {
  Dialog,
  DialogTitle,
  DialogContent,
  DialogActions,
  Button,
  Box,
  Typography,
  TextField,
  CircularProgress,
  Alert,
  Autocomplete,
  Checkbox,
  FormControlLabel,
  Stack,
} from '@mui/material'
import { useState, useMemo } from 'react'
import type { CreateSceneDeviceActionRequest } from '../../contracts/generated/automations'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { apiClient } from '../../lib/api'

interface CaptureCurrentStateDialogProps {
  open: boolean
  devices: TypedDeviceSummary[]
  onConfirm: (actions: CreateSceneDeviceActionRequest[]) => void
  onCancel: () => void
}

export function CaptureCurrentStateDialog({
  open,
  devices,
  onConfirm,
  onCancel,
}: CaptureCurrentStateDialogProps) {
  const [selectedDeviceIds, setSelectedDeviceIds] = useState<string[]>([])
  const [roomFilter, setRoomFilter] = useState<string>('')
  const [isLoading, setIsLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const uniqueRooms = useMemo(() => {
    const rooms = new Set(devices.map(d => d.roomName).filter((name): name is string => Boolean(name)))
    return Array.from(rooms).sort((a, b) => a.localeCompare(b))
  }, [devices])

  const filteredDevices = useMemo(() => {
    return devices.filter(d => {
      if (roomFilter && d.roomName !== roomFilter) return false
      return true
    })
  }, [devices, roomFilter])

  const handleSelectAll = () => {
    if (selectedDeviceIds.length === filteredDevices.length) {
      setSelectedDeviceIds([])
    } else {
      setSelectedDeviceIds(filteredDevices.map(d => d.id))
    }
  }

  const handleToggleDevice = (deviceId: string) => {
    setSelectedDeviceIds(prev =>
      prev.includes(deviceId)
        ? prev.filter(id => id !== deviceId)
        : [...prev, deviceId]
    )
  }

  const handleConfirm = async () => {
    if (selectedDeviceIds.length === 0) {
      setError('Please select at least one device')
      return
    }

    setIsLoading(true)
    setError(null)

    try {
      const response = await apiClient.scenes.generateFromCurrentState({
        logicalDeviceIds: selectedDeviceIds,
      })

      onConfirm(Array.from(response.actions))
      setSelectedDeviceIds([])
      setRoomFilter('')
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to capture current state')
    } finally {
      setIsLoading(false)
    }
  }

  return (
    <Dialog open={open} onClose={onCancel} maxWidth="sm" fullWidth>
      <DialogTitle>Capture current state</DialogTitle>
      <DialogContent sx={{ minHeight: 300 }}>
        <Stack spacing={2} sx={{ pt: 2 }}>
          {error && <Alert severity="error">{error}</Alert>}

          <Autocomplete
            options={['', ...uniqueRooms]}
            value={roomFilter}
            onChange={(_, newValue) => setRoomFilter(newValue || '')}
            renderInput={params => (
              <TextField {...params} label="Filter by room (optional)" />
            )}
            getOptionLabel={option => option || 'All rooms'}
          />

          <Box>
            <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', mb: 1 }}>
              <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>
                Devices
              </Typography>
              {filteredDevices.length > 0 && (
                <Button
                  size="small"
                  onClick={handleSelectAll}
                  variant="text"
                >
                  {selectedDeviceIds.length === filteredDevices.length ? 'Deselect all' : 'Select all'}
                </Button>
              )}
            </Box>

            {filteredDevices.length === 0 ? (
              <Typography variant="body2" color="textSecondary" sx={{ py: 2, textAlign: 'center' }}>
                No devices found
              </Typography>
            ) : (
              <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1, maxHeight: 250, overflowY: 'auto' }}>
                {filteredDevices.map(device => (
                  <FormControlLabel
                    key={device.id}
                    control={
                      <Checkbox
                        checked={selectedDeviceIds.includes(device.id)}
                        onChange={() => handleToggleDevice(device.id)}
                      />
                    }
                    label={
                      <Box>
                        <Typography variant="body2">{device.friendlyName}</Typography>
                        <Typography variant="caption" color="textSecondary">
                          {device.roomName || 'No room'}
                        </Typography>
                      </Box>
                    }
                  />
                ))}
              </Box>
            )}
          </Box>

          {selectedDeviceIds.length > 0 && (
            <Typography variant="caption" color="textSecondary">
              {selectedDeviceIds.length} device(s) selected
            </Typography>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onCancel} disabled={isLoading}>
          Cancel
        </Button>
        <Button
          onClick={handleConfirm}
          variant="contained"
          disabled={selectedDeviceIds.length === 0 || isLoading}
        >
          {isLoading ? <CircularProgress size={24} /> : 'Capture state'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}
