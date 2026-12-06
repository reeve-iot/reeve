import { useCallback, useMemo, useState } from 'react'
import Accordion from '@mui/material/Accordion'
import AccordionSummary from '@mui/material/AccordionSummary'
import AccordionDetails from '@mui/material/AccordionDetails'
import Box from '@mui/material/Box'
import IconButton from '@mui/material/IconButton'
import Slider from '@mui/material/Slider'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import RestartAltIcon from '@mui/icons-material/RestartAlt'
import type { ScheduleSlot } from './climateScheduleUtils'
import { formatNumber } from '../../../lib/formatNumber'

export interface ClimateScheduleEditorProps {
  label: string
  slots: ScheduleSlot[]
  onChange: (slots: ScheduleSlot[]) => void
  disabled?: boolean
  minTemp: number
  maxTemp: number
}

const DEFAULT_SLOT_TIMES = [
  { hour: 6, minute: 0 },
  { hour: 8, minute: 0 },
  { hour: 11, minute: 30 },
  { hour: 12, minute: 30 },
  { hour: 17, minute: 30 },
  { hour: 22, minute: 0 },
]

function buildDefaultSlots(minTemp: number, maxTemp: number): ScheduleSlot[] {
  const midTemp = Math.round((minTemp + maxTemp) / 2)
  return DEFAULT_SLOT_TIMES.map(({ hour, minute }) => ({ hour, minute, temperature: midTemp }))
}

function ensureSixSlots(slots: ScheduleSlot[], minTemp: number, maxTemp: number): ScheduleSlot[] {
  if (slots.length === 6) return slots
  const defaults = buildDefaultSlots(minTemp, maxTemp)
  if (slots.length === 0) return defaults
  const result = [...slots]
  while (result.length < 6) {
    result.push(defaults[result.length] ?? { hour: 22, minute: 0, temperature: defaults[0].temperature })
  }
  return result.slice(0, 6)
}

function timeToInputValue(hour: number, minute: number): string {
  return `${String(hour).padStart(2, '0')}:${String(minute).padStart(2, '0')}`
}

function inputValueToTime(value: string): { hour: number; minute: number } {
  const [h, m] = value.split(':').map(Number)
  return { hour: Number.isNaN(Number(h)) ? 0 : h, minute: Number.isNaN(Number(m)) ? 0 : m }
}

const SLOT_LABELS = ['Slot 1', 'Slot 2', 'Slot 3', 'Slot 4', 'Slot 5', 'Slot 6']

export function ClimateScheduleEditor({
  label,
  slots,
  onChange,
  disabled = false,
  minTemp,
  maxTemp,
}: ClimateScheduleEditorProps) {
  const normalizedSlots = useMemo(() => ensureSixSlots(slots, minTemp, maxTemp), [slots, minTemp, maxTemp])

  const [localSlots, setLocalSlots] = useState<ScheduleSlot[]>(normalizedSlots)

  const syncedSlots = useMemo(() => {
    if (slots.length === 0) return localSlots
    return normalizedSlots
  }, [slots, normalizedSlots, localSlots])

  const handleTimeChange = useCallback(
    (index: number, value: string) => {
      const { hour, minute } = inputValueToTime(value)
      const updated = syncedSlots.map((slot, i) => (i === index ? { ...slot, hour, minute } : slot))
      setLocalSlots(updated)
      onChange(updated)
    },
    [syncedSlots, onChange],
  )

  const handleTempChange = useCallback(
    (index: number, _: Event, value: number | number[]) => {
      const temperature = value as number
      const updated = syncedSlots.map((slot, i) => (i === index ? { ...slot, temperature } : slot))
      setLocalSlots(updated)
      onChange(updated)
    },
    [syncedSlots, onChange],
  )

  const handleReset = useCallback(() => {
    const defaults = buildDefaultSlots(minTemp, maxTemp)
    setLocalSlots(defaults)
    onChange(defaults)
  }, [minTemp, maxTemp, onChange])

  const displaySlots = slots.length > 0 ? syncedSlots : localSlots

  return (
    <Accordion
      disableGutters
      square={false}
      data-testid={`climate-schedule-accordion-${label.toLowerCase()}`}
      sx={{
        bgcolor: 'transparent',
        border: '1px solid',
        borderColor: 'divider',
        borderRadius: 1.5,
        '&:before': { display: 'none' },
      }}
    >
      <AccordionSummary
        expandIcon={<ExpandMoreIcon />}
        aria-controls={`climate-schedule-content-${label.toLowerCase()}`}
        id={`climate-schedule-header-${label.toLowerCase()}`}
        aria-label={`${label} schedule`}
        sx={{ '& .MuiAccordionSummary-content': { alignItems: 'center', justifyContent: 'space-between', mr: 1 } }}
      >
        <Typography variant="caption" color="textSecondary" sx={{ fontWeight: 700, textTransform: 'uppercase', letterSpacing: 0.5 }}>
          {label}
        </Typography>
        <Tooltip title="Reset to defaults">
          <span>
            <IconButton
              size="small"
              component="span"
              onClick={(e) => {
                e.stopPropagation()
                handleReset()
              }}
              onFocus={(e) => e.stopPropagation()}
              disabled={disabled}
              aria-label={`reset ${label} schedule`}
            >
              <RestartAltIcon fontSize="small" />
            </IconButton>
          </span>
        </Tooltip>
      </AccordionSummary>

      <AccordionDetails>
      <Stack spacing={1.5}>
        {displaySlots.map((slot, index) => (
          <Box
            key={index}
            sx={{
              display: 'grid',
              gridTemplateColumns: '90px 1fr',
              alignItems: 'center',
              gap: 2,
              px: 1.5,
              py: 1,
              borderRadius: 1.5,
              bgcolor: 'action.hover',
              border: '1px solid',
              borderColor: 'divider',
            }}
          >
            <TextField
              label={SLOT_LABELS[index]}
              type="time"
              size="small"
              value={timeToInputValue(slot.hour, slot.minute)}
              onChange={(e) => handleTimeChange(index, e.target.value)}
              disabled={disabled}
              slotProps={{ htmlInput: { step: 60, 'aria-label': `${label} slot ${index + 1} time` } }}
              sx={{ '& .MuiInputBase-input': { fontSize: '0.8rem', py: 0.75 } }}
            />

            <Box>
              <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', mb: -0.5 }}>
                <Typography variant="caption" color="textSecondary" sx={{ fontSize: '0.7rem' }}>
                  Temperature
                </Typography>
                <Typography variant="caption" color="warningText" sx={{ fontWeight: 700, fontSize: '0.8rem' }}>
                  {formatNumber(slot.temperature, 'celsius')}
                </Typography>
              </Box>
              <Slider
                value={slot.temperature}
                onChange={(e, v) => handleTempChange(index, e as Event, v)}
                disabled={disabled}
                min={minTemp}
                max={maxTemp}
                step={0.5}
                size="small"
                valueLabelDisplay="auto"
                valueLabelFormat={(v) => `${formatNumber(v, 'celsius')}`}
                aria-label={`${label} slot ${index + 1} temperature`}
                sx={{ color: 'warning.main', py: 1 }}
              />
            </Box>
          </Box>
        ))}
      </Stack>
      </AccordionDetails>
    </Accordion>
  )
}
