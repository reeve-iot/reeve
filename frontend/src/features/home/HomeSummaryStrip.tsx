import BoltOutlinedIcon from '@mui/icons-material/BoltOutlined'
import LightbulbOutlinedIcon from '@mui/icons-material/LightbulbOutlined'
import SensorDoorOutlinedIcon from '@mui/icons-material/SensorDoorOutlined'
import ThermostatOutlinedIcon from '@mui/icons-material/ThermostatOutlined'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import type { ReactNode } from 'react'

import { formatNumber } from '../../lib/formatNumber'
import type { HomeSummary } from './homeSummary'
import { toneInk, toneTint, type Tone } from '../ui/tone'

const MAX_NAMES_SHOWN = 2

function SummaryCard({ tone, icon, title, detail }: { tone: Tone; icon: ReactNode; title: string; detail: string }) {
  return (
    <Box
      data-testid="home-summary-card"
      sx={(theme) => ({
        display: 'flex',
        alignItems: 'center',
        gap: { xs: 1.25, sm: 1.75 },
        minWidth: 0,
        px: { xs: 1.5, sm: 2.25 },
        py: 2,
        borderRadius: theme.reeve.radius.card,
        bgcolor: 'background.paper',
        boxShadow: theme.reeve.elevation.resting,
      })}
    >
      <Box
        aria-hidden
        sx={(theme) => ({
          display: 'flex',
          flexShrink: 0,
          alignItems: 'center',
          justifyContent: 'center',
          width: theme.reeve.size.iconChip,
          height: theme.reeve.size.iconChip,
          borderRadius: theme.reeve.radius.round,
          color: toneInk(tone),
          bgcolor: toneTint(theme, tone, 'chip'),
        })}
      >
        {icon}
      </Box>
      <Box sx={{ minWidth: 0 }}>
        <Typography variant="subtitle1" noWrap sx={{ fontSize: '1.125rem', fontWeight: 700, lineHeight: 1.3 }}>
          {title}
        </Typography>
        <Typography
          variant="body2"
          color="textSecondary"
          sx={{ display: '-webkit-box', WebkitBoxOrient: 'vertical', WebkitLineClamp: 2, overflow: 'hidden' }}
        >
          {detail}
        </Typography>
      </Box>
    </Box>
  )
}

function joinNames(names: string[]): string {
  const shown = names.slice(0, MAX_NAMES_SHOWN).join(', ')
  return names.length > MAX_NAMES_SHOWN ? `${shown} +${String(names.length - MAX_NAMES_SHOWN)}` : shown
}

function openingsTitle(openNames: string[]): string {
  if (openNames.length === 0) return 'All closed'
  return openNames.length === 1 ? `${openNames[0]} open` : `${String(openNames.length)} open`
}

function openingsDetail(openings: NonNullable<HomeSummary['openings']>): string {
  const { openNames, openRooms } = openings
  if (openNames.length === 0) return 'Doors and windows'
  if (openNames.length === 1) return openRooms[0] ?? 'Door or window'
  return joinNames(openNames)
}

function lightsCard(lights: HomeSummary['lights']): ReactNode | null {
  if (lights === null) return null
  return (
    <SummaryCard
      key="lights"
      tone="warning"
      icon={<LightbulbOutlinedIcon />}
      title={lights.onCount === 0 ? 'No lights on' : `${String(lights.onCount)} ${lights.onCount === 1 ? 'light' : 'lights'} on`}
      detail={lights.onCount === 0 ? 'All off' : joinNames(lights.rooms) || 'Across the home'}
    />
  )
}

function temperatureCard(temperature: HomeSummary['temperature']): ReactNode | null {
  if (temperature === null) return null
  return (
    <SummaryCard
      key="temperature"
      tone="error"
      icon={<ThermostatOutlinedIcon />}
      title={formatNumber(temperature.celsius, 'celsius')}
      detail={temperature.fromThermostats ? 'Average inside' : 'Average temperature'}
    />
  )
}

const DRAW_DETAIL: Record<NonNullable<HomeSummary['power']>['basis'], string> = {
  MainMeters: 'Drawing now',
  SubMeters: 'Drawing now, incomplete',
  AllDevices: 'Drawing now, approximate',
}

function powerCard(power: HomeSummary['power']): ReactNode | null {
  if (power === null) return null
  return (
    <SummaryCard
      key="power"
      tone="success"
      icon={<BoltOutlinedIcon />}
      title={formatNumber(power.watts, 'watt')}
      detail={DRAW_DETAIL[power.basis]}
    />
  )
}

function openingsCard(openings: HomeSummary['openings']): ReactNode | null {
  if (openings === null) return null
  return (
    <SummaryCard
      key="openings"
      tone={openings.openNames.length === 0 ? 'info' : 'warning'}
      icon={<SensorDoorOutlinedIcon />}
      title={openingsTitle(openings.openNames)}
      detail={openingsDetail(openings)}
    />
  )
}

export function HomeSummaryStrip({ summary }: { summary: HomeSummary }) {
  const { lights, temperature, power, openings } = summary
  const cards = [
    lightsCard(lights),
    temperatureCard(temperature),
    powerCard(power),
    openingsCard(openings),
  ].filter((card): card is ReactNode => card !== null)
  if (cards.length === 0) return null

  return (
    <Box
      role="group"
      aria-label="Home summary"
      sx={(theme) => ({
        display: 'grid',
        gap: 1.5,
        gridTemplateColumns: 'repeat(auto-fit, minmax(min(100%, 10rem), 1fr))',
        maxWidth: theme.reeve.width.content,
        mb: 4,
      })}
    >
      {cards}
    </Box>
  )
}
