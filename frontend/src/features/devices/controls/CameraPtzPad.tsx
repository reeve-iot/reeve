import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import IconButton from '@mui/material/IconButton'
import Slider from '@mui/material/Slider'
import Stack from '@mui/material/Stack'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import KeyboardArrowUpIcon from '@mui/icons-material/KeyboardArrowUp'
import KeyboardArrowDownIcon from '@mui/icons-material/KeyboardArrowDown'
import KeyboardArrowLeftIcon from '@mui/icons-material/KeyboardArrowLeft'
import KeyboardArrowRightIcon from '@mui/icons-material/KeyboardArrowRight'
import HomeOutlinedIcon from '@mui/icons-material/HomeOutlined'
import { canonicalNumber, type DeviceCommandValue } from '../../../contracts/capabilityAvailability'
import { formatCanonicalNumber, numberValue, type CapabilityModelEntry } from './capabilityRendering'

const PTZ_COMMIT_DEBOUNCE_MS = 250

const PTZ_SETTLE_MS = 2_000

const PTZ_SETTLE_CAP_MS = 300_000

const PTZ_FALLBACK_NUDGE_DEGREES = 5

const PTZ_NUDGES_PER_RANGE = 20

function axisDomain(entry: CapabilityModelEntry): { min: number | null; max: number | null } {
  const min = entry.min != null && Number.isFinite(entry.min) ? entry.min : null
  const max = entry.max != null && Number.isFinite(entry.max) ? entry.max : null
  if (min !== null && max !== null && max <= min) return { min: null, max: null }
  return { min, max }
}

function nudgeStep(entry: CapabilityModelEntry): number {
  if (entry.step != null && entry.step > 0) return entry.step
  const { min, max } = axisDomain(entry)
  if (min !== null && max !== null) return (max - min) / PTZ_NUDGES_PER_RANGE
  return PTZ_FALLBACK_NUDGE_DEGREES
}

function clampToAxis(value: number, entry: CapabilityModelEntry): number {
  const step = entry.step != null && entry.step > 0 ? entry.step : null
  const { min, max } = axisDomain(entry)
  const base = min ?? 0
  const snapped = step === null ? value : base + Math.round((value - base) / step) * step
  let next = Math.round(snapped * 1e6) / 1e6
  if (min !== null) next = Math.max(min, next)
  if (max !== null) next = Math.min(max, next)
  return next
}

type Axis = 'pan' | 'tilt'
type PtzTarget = Partial<Record<Axis, number>>
type PtzPending = Partial<Record<Axis, { key: string; value: number }>>

interface CameraPtzPadProps {
  pan: CapabilityModelEntry | undefined
  tilt: CapabilityModelEntry | undefined
  moving: boolean
  canControl: boolean
  onCommit: (values: DeviceCommandValue[]) => void
}

export function CameraPtzPad({ pan, tilt, moving, canControl, onCommit }: CameraPtzPadProps) {
  const [target, setTarget] = useState<PtzTarget | null>(null)
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null)
  const pending = useRef<PtzPending>({})
  const onCommitRef = useRef(onCommit)

  useEffect(() => {
    onCommitRef.current = onCommit
  }, [onCommit])

  const flush = useCallback(() => {
    timer.current = null
    const queued = pending.current
    pending.current = {}
    const values = [queued.pan, queued.tilt]
      .filter((entry) => entry !== undefined)
      .map((entry) => canonicalNumber(entry.key, entry.value))
    if (values.length === 0) return
    setTarget((previous) => (previous === null ? null : { ...previous }))
    onCommitRef.current(values)
  }, [])

  useEffect(
    () => () => {
      if (timer.current === null) return
      clearTimeout(timer.current)
      flush()
    },
    [flush],
  )

  useEffect(() => {
    if (target === null || moving) return
    const release = setTimeout(() => setTarget(null), PTZ_SETTLE_MS)
    return () => clearTimeout(release)
  }, [target, moving])

  useEffect(() => {
    if (target === null) return
    const cap = setTimeout(() => setTarget(null), PTZ_SETTLE_CAP_MS)
    return () => clearTimeout(cap)
  }, [target])

  if (pan === undefined && tilt === undefined) return null

  const canPan = canControl && pan !== undefined && (pan.controllable ?? true)
  const canTilt = canControl && tilt !== undefined && (tilt.controllable ?? true)

  const shown = (axis: Axis, entry: CapabilityModelEntry | undefined): number | null =>
    target?.[axis] ?? numberValue(entry)

  const panValue = shown('pan', pan)
  const tiltValue = shown('tilt', tilt)

  const arm = (axis: Axis, entry: CapabilityModelEntry, next: number) => {
    pending.current = { ...pending.current, [axis]: { key: entry.key, value: next } }
    setTarget((previous) => ({ ...previous, [axis]: next }))
    if (timer.current !== null) clearTimeout(timer.current)
    timer.current = setTimeout(flush, PTZ_COMMIT_DEBOUNCE_MS)
  }

  const nudge = (axis: Axis, entry: CapabilityModelEntry, direction: 1 | -1) => {
    const current = shown(axis, entry)
    if (current === null) return
    const next = clampToAxis(current + direction * nudgeStep(entry), entry)
    if (next === current) return
    arm(axis, entry, next)
  }

  const blockedReason = (
    axis: Axis,
    entry: CapabilityModelEntry | undefined,
    allowed: boolean,
    direction: 1 | -1,
  ): string | null => {
    if (entry === undefined) return null
    if (!allowed) return 'You cannot control this camera'
    const current = shown(axis, entry)
    if (current === null) return 'Waiting for the camera to report its position'
    if (clampToAxis(current + direction * nudgeStep(entry), entry) === current) return 'Already at the limit'
    return null
  }

  const panDomain = pan === undefined ? null : axisDomain(pan)
  const tiltDomain = tilt === undefined ? null : axisDomain(tilt)
  const bothBounded =
    panDomain?.min != null && panDomain.max != null && tiltDomain?.min != null && tiltDomain.max != null

  const goHome = () => {
    if (!bothBounded || pan === undefined || tilt === undefined) return
    const restPosition = (entry: CapabilityModelEntry) => {
      const { min, max } = axisDomain(entry)
      const neutral = (min ?? 0) <= 0 && (max ?? 0) >= 0 ? 0 : ((min ?? 0) + (max ?? 0)) / 2
      return clampToAxis(neutral, entry)
    }
    pending.current = {
      pan: { key: pan.key, value: restPosition(pan) },
      tilt: { key: tilt.key, value: restPosition(tilt) },
    }
    setTarget({ pan: restPosition(pan), tilt: restPosition(tilt) })
    if (timer.current !== null) clearTimeout(timer.current)
    timer.current = setTimeout(flush, PTZ_COMMIT_DEBOUNCE_MS)
  }

  const cell = (
    axis: Axis,
    entry: CapabilityModelEntry | undefined,
    allowed: boolean,
    direction: 1 | -1,
    label: string,
    icon: ReactNode,
    gridArea: string,
  ) => {
    if (entry === undefined) return null
    const reason = blockedReason(axis, entry, allowed, direction)
    return (
      <Box sx={{ gridArea, display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
        <Tooltip title={reason ?? label}>
          <span>
            <IconButton
              onClick={() => {
                if (reason !== null) return
                nudge(axis, entry, direction)
              }}
              aria-disabled={reason !== null}
              aria-label={label}
              data-testid={`ptz-${axis}-${direction > 0 ? 'increase' : 'decrease'}`}
              sx={{ width: 48, height: 48, opacity: reason === null ? 1 : 0.38 }}
            >
              {icon}
            </IconButton>
          </span>
        </Tooltip>
      </Box>
    )
  }

  const axisSlider = (axis: Axis, entry: CapabilityModelEntry | undefined, allowed: boolean, value: number | null) => {
    if (entry === undefined) return null
    const { min, max } = axisDomain(entry)
    if (min === null || max === null) return null
    return (
      <Box>
        <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'baseline' }}>
          <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1 }}>
            {entry.label}
          </Typography>
          <Typography
            variant="body2"
            color="textSecondary"
            aria-live={moving ? 'off' : 'polite'}
            data-testid={`ptz-${axis}-position`}
          >
            {value === null ? '—' : formatCanonicalNumber(value, entry.unit)}
          </Typography>
        </Stack>
        <Slider
          value={value ?? min}
          min={min}
          max={max}
          step={entry.step ?? nudgeStep(entry)}
          disabled={!allowed}
          onChangeCommitted={(_, v) => {
            if (!allowed) return
            arm(axis, entry, clampToAxis(Array.isArray(v) ? v[0] : v, entry))
          }}
          onChange={(_, v) => {
            if (!allowed) return
            if (timer.current !== null) clearTimeout(timer.current)
            timer.current = null
            const next = clampToAxis(Array.isArray(v) ? v[0] : v, entry)
            pending.current = { ...pending.current, [axis]: { key: entry.key, value: next } }
            setTarget((previous) => ({ ...previous, [axis]: next }))
          }}
          valueLabelDisplay="auto"
          aria-label={entry.label}
          data-testid={`ptz-${axis}-slider`}
        />
      </Box>
    )
  }

  const hasSlider = (entry: CapabilityModelEntry) => {
    const { min, max } = axisDomain(entry)
    return min !== null && max !== null
  }
  const readout = [
    pan !== undefined && !hasSlider(pan) ? `${pan.label} ${panValue === null ? '—' : formatCanonicalNumber(panValue, pan.unit)}` : null,
    tilt !== undefined && !hasSlider(tilt) ? `${tilt.label} ${tiltValue === null ? '—' : formatCanonicalNumber(tiltValue, tilt.unit)}` : null,
  ].filter((part) => part !== null).join(', ')

  return (
    <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ alignItems: 'center' }}>
      <Box
        role="group"
        aria-label="Pan and tilt"
        sx={{
          display: 'grid',
          gridTemplateAreas: '". up ." "left home right" ". down ."',
          gridTemplateColumns: 'repeat(3, 48px)',
          gridTemplateRows: 'repeat(3, 48px)',
          touchAction: 'none',
          flexShrink: 0,
        }}
      >
        {cell('tilt', tilt, canTilt, 1, `${tilt?.label ?? 'Tilt'} up`, <KeyboardArrowUpIcon />, 'up')}
        {cell('pan', pan, canPan, -1, `${pan?.label ?? 'Pan'} left`, <KeyboardArrowLeftIcon />, 'left')}
        {cell('pan', pan, canPan, 1, `${pan?.label ?? 'Pan'} right`, <KeyboardArrowRightIcon />, 'right')}
        {cell('tilt', tilt, canTilt, -1, `${tilt?.label ?? 'Tilt'} down`, <KeyboardArrowDownIcon />, 'down')}
        <Box sx={{ gridArea: 'home', display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
          {moving ? (
            <CircularProgress size={20} aria-label="Camera is moving" data-testid="ptz-moving" />
          ) : bothBounded ? (
            <Tooltip title="Centre">
              <span>
                <IconButton
                  onClick={() => {
                    if (!canPan || !canTilt) return
                    goHome()
                  }}
                  aria-disabled={!canPan || !canTilt}
                  aria-label="Centre"
                  data-testid="ptz-home"
                  size="small"
                  sx={{ opacity: canPan && canTilt ? 1 : 0.38 }}
                >
                  <HomeOutlinedIcon fontSize="small" />
                </IconButton>
              </span>
            </Tooltip>
          ) : null}
        </Box>
      </Box>

      <Stack spacing={1} sx={{ flex: 1, minWidth: 0, width: '100%' }}>
        {readout !== '' && (
          <Typography
            variant="body2"
            color="textSecondary"
            aria-live={moving ? 'off' : 'polite'}
            data-testid="ptz-position"
          >
            {readout}
          </Typography>
        )}
        {axisSlider('pan', pan, canPan, panValue)}
        {axisSlider('tilt', tilt, canTilt, tiltValue)}
      </Stack>
    </Stack>
  )
}
