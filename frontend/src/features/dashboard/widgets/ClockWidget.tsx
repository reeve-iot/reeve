import { useEffect, useMemo, useState } from 'react'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import type { ClockWidget as ClockWidgetType } from '../types'
import { usableTimeZone } from '../../home/startGreeting'
import { useWatch } from '../../widget-sdk/react/useWatch'

interface ClockWidgetProps {
  widget: ClockWidgetType
}

function clockFormat(timeZone: string | undefined) {
  return new Intl.DateTimeFormat('en-US', { hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23', timeZone })
}

function timeParts(time: Date, format: Intl.DateTimeFormat) {
  const parts = format.formatToParts(time)
  const part = (type: Intl.DateTimeFormatPartTypes) => parts.find((p) => p.type === type)?.value ?? '00'
  return { hours: Number(part('hour')), minutes: Number(part('minute')), seconds: Number(part('second')), text: `${part('hour')}:${part('minute')}:${part('second')}` }
}

function zoneCaption(chosen: string | undefined, fromHome: boolean): string {
  if (chosen === undefined) return "This browser's time"
  return fromHome ? `Home time · ${chosen}` : chosen
}

const HOUR_MARKS = Array.from({ length: 12 }, (_, hour) => hour)

export function ClockWidget({ widget }: ClockWidgetProps) {
  const [time, setTime] = useState(() => new Date())
  const ownZone = useMemo(() => usableTimeZone(widget.timezone), [widget.timezone])
  const home = useWatch(ownZone === undefined ? { kind: 'home' } : null)
  const homeZone = home.status === 'ready' ? (home.value.timeZone ?? undefined) : undefined

  useEffect(() => {
    const timer = setInterval(() => setTime(new Date()), 1000)
    return () => clearInterval(timer)
  }, [])

  const timeZone = ownZone ?? homeZone
  const format = useMemo(() => clockFormat(timeZone), [timeZone])
  const { hours, minutes, seconds, text: timeString } = timeParts(time, format)
  const caption = zoneCaption(timeZone, ownZone === undefined)
  const settling = ownZone === undefined && home.status === 'loading'

  if (widget.format === 'analog') {
    const secondAngle = seconds * 6
    const minuteAngle = minutes * 6 + seconds * 0.1
    const hourAngle = (hours % 12) * 30 + minutes * 0.5

    return (
      <Box sx={{ display: 'flex', flexDirection: 'column', justifyContent: 'center', alignItems: 'center', height: '100%', minHeight: 150, visibility: settling ? 'hidden' : 'visible' }}>
        <svg width="140" height="140" viewBox="0 0 100 100" role="img" aria-label={`${timeString}, ${caption}`}>
          <circle cx="50" cy="50" r="45" fill="none" stroke="currentColor" strokeWidth="2" />
          {HOUR_MARKS.map((i) => (
            <line
              key={i}
              x1="50"
              y1="10"
              x2="50"
              y2="15"
              transform={`rotate(${i * 30} 50 50)`}
              stroke="currentColor"
              strokeWidth="1.5"
            />
          ))}
          <line
            x1="50"
            y1="50"
            x2="50"
            y2="30"
            transform={`rotate(${hourAngle} 50 50)`}
            stroke="currentColor"
            strokeWidth="3"
            strokeLinecap="round"
          />
          <line
            x1="50"
            y1="50"
            x2="50"
            y2="15"
            transform={`rotate(${minuteAngle} 50 50)`}
            stroke="currentColor"
            strokeWidth="2"
            strokeLinecap="round"
          />
          <line
            x1="50"
            y1="50"
            x2="50"
            y2="10"
            transform={`rotate(${secondAngle} 50 50)`}
            stroke="red"
            strokeWidth="1"
            strokeLinecap="round"
          />
          <circle cx="50" cy="50" r="2" fill="currentColor" />
        </svg>
        <Typography variant="caption" color="textSecondary">
          {caption}
        </Typography>
      </Box>
    )
  }

  return (
    <Box
      sx={{
        display: 'flex',
        flexDirection: 'column',
        justifyContent: 'center',
        alignItems: 'center',
        height: '100%',
        minHeight: 100,
        visibility: settling ? 'hidden' : 'visible',
      }}
    >
      <Typography
        variant="h3"
        sx={{
          fontFamily: 'monospace',
          fontWeight: 'bold',
          letterSpacing: 2,
        }}
      >
        {timeString}
      </Typography>
      <Typography variant="caption" color="textSecondary">
        {caption}
      </Typography>
    </Box>
  )
}
