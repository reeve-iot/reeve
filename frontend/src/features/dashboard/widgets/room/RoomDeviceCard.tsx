import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Paper from '@mui/material/Paper'
import Typography from '@mui/material/Typography'
import Chip from '@mui/material/Chip'
import IconButton from '@mui/material/IconButton'
import Collapse from '@mui/material/Collapse'
import ExpandMoreOutlinedIcon from '@mui/icons-material/ExpandMoreOutlined'
import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import { DeviceControlPanel } from '../../../devices/DeviceControlPanel'
import { DeviceCategory, getCategoryIcon, normalizeDeviceCategory, presentedCategory } from '../../../devices/deviceCategory'

export function RoomDeviceCard({ device }: { device: TypedDeviceSummary }) {
  const [expanded, setExpanded] = useState(false)
  const canControl = device.effectiveAccess.canControl
  const fresh = device.freshness.trim().toLowerCase()
  const showFreshness = fresh !== 'fresh'
  const detailQuery = useQuery({
    queryKey: queryKeys.typedDevice(device.id),
    queryFn: ({ signal }) => apiClient.devices.getTypedDevice(device.id, signal),
    enabled: expanded,
  })
  const cameraOpen = expanded && normalizeDeviceCategory(device.deviceType) === DeviceCategory.Camera
  const expandedDevice = detailQuery.data ? { ...device, unmappedProperties: detailQuery.data.unmappedProperties } : device

  const dim = { opacity: showFreshness ? 0.7 : 1 }

  return (
    <Paper variant="outlined" sx={{ p: 1, display: 'flex', flexDirection: 'column', gap: 0.5 }}>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <Box sx={{ display: 'flex', color: 'text.secondary', ...dim }}>{getCategoryIcon(presentedCategory(device) ?? device.deviceType, { fontSize: 'small' })}</Box>
        <Typography variant="body2" sx={{ fontWeight: 600, flex: 1, minWidth: 0, ...dim }} noWrap>
          {device.friendlyName}
        </Typography>
        {showFreshness && (
          <Chip
            label={fresh}
            size="small"
            color={fresh === 'stale' ? 'warning' : 'error'}
            variant="outlined"
            sx={{ color: fresh === 'stale' ? 'warningText.main' : 'errorText.main' }}
          />
        )}
        <IconButton
          size="small"
          aria-label={expanded ? 'Collapse details' : 'Expand details'}
          aria-expanded={expanded}
          onClick={() => setExpanded((v) => !v)}
          sx={{ transform: expanded ? 'rotate(180deg)' : 'none', transition: 'transform 150ms' }}
        >
          <ExpandMoreOutlinedIcon fontSize="small" />
        </IconButton>
      </Box>

      {!cameraOpen && (
        <Box sx={dim}>
          <DeviceControlPanel device={device} canControl={canControl} compact showExtraInfo={false} collapsiblePreview />
        </Box>
      )}

      <Collapse in={expanded} unmountOnExit>
        <Box sx={{ pt: 1, borderTop: 1, borderColor: 'divider', ...dim }}>
          <DeviceControlPanel device={expandedDevice} canControl={canControl} showExtraInfo liveOnDemand />
        </Box>
      </Collapse>
    </Paper>
  )
}
