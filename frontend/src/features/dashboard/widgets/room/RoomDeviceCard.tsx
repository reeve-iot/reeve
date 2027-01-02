import { useState } from 'react'
import Box from '@mui/material/Box'
import Paper from '@mui/material/Paper'
import Typography from '@mui/material/Typography'
import Chip from '@mui/material/Chip'
import IconButton from '@mui/material/IconButton'
import Collapse from '@mui/material/Collapse'
import ExpandMoreOutlinedIcon from '@mui/icons-material/ExpandMoreOutlined'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { DeviceCategory, getCategoryIcon, normalizeDeviceCategory, presentedCategory } from '../../../devices/deviceCategory'
import { DevicePanel } from '../../../widget-sdk/react/DevicePanel'
import { useWatch } from '../../../widget-sdk/react/useWatch'

export function RoomDeviceCard({ device }: { device: TypedDeviceSummary }) {
  const [expanded, setExpanded] = useState(false)
  const canControl = device.effectiveAccess.canControl
  const fresh = device.freshness.trim().toLowerCase()
  const showFreshness = fresh !== 'fresh'
  const detail = useWatch(expanded ? { kind: 'device', id: device.id } : null, { reportRemoved: false })
  const [lastRead, setLastRead] = useState<Pick<TypedDeviceDetail, 'id' | 'unmappedProperties'> | null>(null)
  if (detail.status === 'ready' && lastRead?.unmappedProperties !== detail.value.model.unmappedProperties) {
    setLastRead(detail.value.model)
  }
  const kept = lastRead?.id === device.id ? lastRead : null
  const read = detail.status === 'ready' ? detail.value.model : kept
  const cameraOpen = expanded && normalizeDeviceCategory(device.deviceType) === DeviceCategory.Camera
  const expandedDevice = read ? { ...device, unmappedProperties: read.unmappedProperties } : device

  const dim = { opacity: showFreshness ? 0.7 : 1 }
  const hasValues = device.canonicalState != null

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
          <DevicePanel view={{ model: device, canControl }} compact showExtraInfo={false} collapsiblePreview showOfflineBadge={hasValues} />
        </Box>
      )}

      <Collapse in={expanded} unmountOnExit>
        <Box sx={{ pt: 1, borderTop: 1, borderColor: 'divider', ...dim }}>
          <DevicePanel view={{ model: expandedDevice, canControl }} showExtraInfo liveOnDemand showOfflineBadge={hasValues} />
        </Box>
      </Collapse>
    </Paper>
  )
}
