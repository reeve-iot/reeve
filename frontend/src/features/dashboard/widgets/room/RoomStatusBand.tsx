import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import ThermostatOutlinedIcon from '@mui/icons-material/ThermostatOutlined'
import DirectionsWalkOutlinedIcon from '@mui/icons-material/DirectionsWalkOutlined'
import ShieldOutlinedIcon from '@mui/icons-material/ShieldOutlined'
import LightbulbOutlinedIcon from '@mui/icons-material/LightbulbOutlined'
import FavoriteBorderOutlinedIcon from '@mui/icons-material/FavoriteBorderOutlined'
import type { ReactNode } from 'react'
import type { RoomStatus } from './roomAggregates'
import { formatNumber, formatNumberValue } from '../../../../lib/formatNumber'

interface TileProps {
  icon: ReactNode
  label: string
  value: string
  sub?: string
  tone?: 'default' | 'success' | 'warning' | 'error'
}

function Tile({ icon, label, value, sub, tone = 'default' }: TileProps) {
  const color =
    tone === 'success' ? 'success.main' : tone === 'warning' ? 'warning.main' : tone === 'error' ? 'error.main' : 'text.primary'
  return (
    <Box sx={{ p: 1, borderRadius: 1, bgcolor: 'action.hover', display: 'flex', flexDirection: 'column', gap: 0.25 }}>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5, color: 'text.secondary' }}>
        <Box sx={{ display: 'flex', fontSize: 16 }}>{icon}</Box>
        <Typography variant="caption">{label}</Typography>
      </Box>
      <Typography variant="subtitle2" sx={{ fontWeight: 600, color }}>
        {value}
      </Typography>
      {sub && (
        <Typography variant="caption" color="textSecondary">
          {sub}
        </Typography>
      )}
    </Box>
  )
}

export function RoomStatusBand({ status }: { status: RoomStatus }) {
  const tiles: TileProps[] = []

  if (status.temperature.count > 0) {
    tiles.push({
      icon: <ThermostatOutlinedIcon fontSize="inherit" />,
      label: 'Climate',
      value: status.temperature.avg != null ? `${formatNumberValue(status.temperature.avg, 'celsius')}°` : '—',
      sub: status.humidity.avg != null ? `${formatNumber(status.humidity.avg, 'percent')} humidity` : undefined,
    })
  }
  if (status.presence.hasCapability) {
    tiles.push({
      icon: <DirectionsWalkOutlinedIcon fontSize="inherit" />,
      label: 'Presence',
      value: status.presence.occupied ? 'Occupied' : 'Empty',
      tone: status.presence.occupied ? 'success' : 'default',
    })
  }
  if (status.safety.hasCapability) {
    tiles.push({
      icon: <ShieldOutlinedIcon fontSize="inherit" />,
      label: 'Safety',
      value: status.safety.alarm ? 'Alarm' : 'All clear',
      tone: status.safety.alarm ? 'error' : 'success',
    })
  }
  if (status.lights.total > 0) {
    tiles.push({
      icon: <LightbulbOutlinedIcon fontSize="inherit" />,
      label: 'Lights',
      value: `${status.lights.on} / ${status.lights.total}`,
      sub: 'on',
    })
  }
  const healthBad = status.health.offline > 0 || status.health.batteryLow > 0 || status.health.stale > 0
  if (status.health.total > 0) {
    const parts: string[] = []
    if (status.health.offline > 0) parts.push(`${status.health.offline} offline`)
    if (status.health.stale > 0) parts.push(`${status.health.stale} stale`)
    if (status.health.batteryLow > 0) parts.push(`${status.health.batteryLow} low battery`)
    tiles.push({
      icon: <FavoriteBorderOutlinedIcon fontSize="inherit" />,
      label: 'Health',
      value: healthBad ? 'Attention' : 'All online',
      sub: parts.length ? parts.join(' · ') : undefined,
      tone: healthBad ? 'warning' : 'success',
    })
  }

  if (tiles.length === 0) return null

  return (
    <Box aria-label="Room status" sx={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(110px, 1fr))', gap: 1 }}>
      {tiles.map((t) => (
        <Tile key={t.label} {...t} />
      ))}
    </Box>
  )
}
