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
import { pluralize } from '../../../../lib/plural'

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

function climateTile(status: RoomStatus): TileProps | null {
  if (status.temperature.count <= 0) return null
  return {
    icon: <ThermostatOutlinedIcon fontSize="inherit" />,
    label: 'Climate',
    value: status.temperature.avg != null ? `${formatNumberValue(status.temperature.avg, 'celsius')}°` : '—',
    sub: status.humidity.avg != null ? `${formatNumber(status.humidity.avg, 'percent')} humidity` : undefined,
  }
}

const sensorsUnavailable = (count: number) => `${pluralize(count, 'sensor')} unavailable`

function presenceVerdict({ occupied, unavailable }: RoomStatus['presence']): Pick<TileProps, 'value' | 'tone'> {
  if (occupied) return { value: 'Occupied', tone: 'success' }
  return { value: unavailable > 0 ? sensorsUnavailable(unavailable) : 'Empty' }
}

function safetyVerdict({ alarm, unavailable }: RoomStatus['safety']): Pick<TileProps, 'value' | 'tone'> {
  if (alarm) return { value: 'Alarm', tone: 'error' }
  if (unavailable > 0) return { value: sensorsUnavailable(unavailable), tone: 'warning' }
  return { value: 'All clear', tone: 'success' }
}

function presenceTile(status: RoomStatus): TileProps | null {
  if (!status.presence.hasCapability) return null
  return {
    icon: <DirectionsWalkOutlinedIcon fontSize="inherit" />,
    label: 'Presence',
    ...presenceVerdict(status.presence),
  }
}

function safetyTile(status: RoomStatus): TileProps | null {
  if (!status.safety.hasCapability) return null
  return {
    icon: <ShieldOutlinedIcon fontSize="inherit" />,
    label: 'Safety',
    ...safetyVerdict(status.safety),
  }
}

function lightsTile(status: RoomStatus): TileProps | null {
  if (status.lights.total <= 0) return null
  return {
    icon: <LightbulbOutlinedIcon fontSize="inherit" />,
    label: 'Lights',
    value: `${status.lights.on} / ${status.lights.total}`,
    sub: 'on',
  }
}

function healthTile(status: RoomStatus): TileProps | null {
  if (status.health.total <= 0) return null
  const healthBad = status.health.unavailable > 0 || status.health.batteryLow > 0
  const parts: string[] = []
  if (status.health.unavailable > 0) parts.push(`${status.health.unavailable} unavailable`)
  if (status.health.batteryLow > 0) parts.push(`${status.health.batteryLow} low battery`)
  return {
    icon: <FavoriteBorderOutlinedIcon fontSize="inherit" />,
    label: 'Health',
    value: healthBad ? 'Attention' : 'All online',
    sub: parts.length ? parts.join(' · ') : undefined,
    tone: healthBad ? 'warning' : 'success',
  }
}

export function RoomStatusBand({ status }: { status: RoomStatus }) {
  const tiles = [climateTile, presenceTile, safetyTile, lightsTile, healthTile]
    .map((build) => build(status))
    .filter((tile): tile is TileProps => tile !== null)

  if (tiles.length === 0) return null

  return (
    <Box aria-label="Room status" sx={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(110px, 1fr))', gap: 1 }}>
      {tiles.map((t) => (
        <Tile key={t.label} {...t} />
      ))}
    </Box>
  )
}
