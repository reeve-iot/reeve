import { useState, useRef, useEffect, useCallback } from 'react'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import { styled, useColorScheme } from '@mui/material/styles'
import { tokens } from '../../../lib/brandTokens'
import { formatNumber } from '../../../lib/formatNumber'

interface CircularSliderProps {
  value: number
  min: number
  max: number
  step?: number
  onChange: (value: number) => void
  onChangeCommitted: (value: number) => void
  size?: number
  strokeWidth?: number
  color?: string
  disabled?: boolean
  label?: string
  subLabel?: string
  hasValue?: boolean
}

const SliderContainer = styled(Box)(() => ({
  position: 'relative',
  display: 'inline-flex',
  alignItems: 'center',
  justifyContent: 'center',
  userSelect: 'none',
  touchAction: 'none',
}))

export function CircularSlider({
  value,
  min,
  max,
  step = 0.5,
  onChange,
  onChangeCommitted,
  size = 200,
  strokeWidth = 12,
  color: colorProp,
  disabled = false,
  label,
  subLabel,
  hasValue = true,
}: CircularSliderProps) {
  const { colorScheme } = useColorScheme()
  const t = colorScheme === 'dark' ? tokens.dark : tokens.light
  const color = colorProp ?? t.primary
  const trackColor = t.border
  const handleFill = t.surface
  const svgRef = useRef<SVGSVGElement>(null)
  const [isDragging, setIsDragging] = useState(false)

  const center = size / 2
  const radius = (size - strokeWidth) / 2

  const startAngle = 135
  const endAngle = 405
  const angleRange = endAngle - startAngle

  const valueToAngle = (val: number) => {
    const percentage = (val - min) / (max - min)
    return startAngle + percentage * angleRange
  }

  const angleToValue = useCallback((angle: number) => {
    let normalizedAngle = angle
    if (normalizedAngle < 135) normalizedAngle += 360

    const percentage = Math.min(Math.max((normalizedAngle - startAngle) / angleRange, 0), 1)
    const rawValue = min + percentage * (max - min)
    return Math.round(rawValue / step) * step
  }, [startAngle, angleRange, min, max, step])

  const handleUpdate = useCallback((clientX: number, clientY: number) => {
    if (!svgRef.current || disabled) return

    const rect = svgRef.current.getBoundingClientRect()
    const x = clientX - rect.left - center
    const y = clientY - rect.top - center

    let angle = (Math.atan2(y, x) * 180) / Math.PI
    if (angle < 0) angle += 360

    const newValue = angleToValue(angle)
    if (newValue !== value) {
      onChange(newValue)
    }
  }, [disabled, center, angleToValue, value, onChange])

  const onMouseDown = (e: React.MouseEvent) => {
    if (disabled) return
    setIsDragging(true)
    handleUpdate(e.clientX, e.clientY)
  }

  const onTouchStart = (e: React.TouchEvent) => {
    if (disabled) return
    setIsDragging(true)
    handleUpdate(e.touches[0].clientX, e.touches[0].clientY)
  }

  useEffect(() => {
    const onMouseMove = (e: MouseEvent) => {
      if (isDragging) handleUpdate(e.clientX, e.clientY)
    }
    const onMouseUp = () => {
      if (isDragging) {
        setIsDragging(false)
        onChangeCommitted(value)
      }
    }
    const onTouchMove = (e: TouchEvent) => {
      if (isDragging) {
        e.preventDefault()
        handleUpdate(e.touches[0].clientX, e.touches[0].clientY)
      }
    }
    const onTouchEnd = () => {
      if (isDragging) {
        setIsDragging(false)
        onChangeCommitted(value)
      }
    }

    if (isDragging) {
      window.addEventListener('mousemove', onMouseMove)
      window.addEventListener('mouseup', onMouseUp)
      window.addEventListener('touchmove', onTouchMove, { passive: false })
      window.addEventListener('touchend', onTouchEnd)
    }

    return () => {
      window.removeEventListener('mousemove', onMouseMove)
      window.removeEventListener('mouseup', onMouseUp)
      window.removeEventListener('touchmove', onTouchMove)
      window.removeEventListener('touchend', onTouchEnd)
    }
  }, [isDragging, value, handleUpdate, onChangeCommitted])

  const currentAngle = valueToAngle(value)
  const arcEndAngle = currentAngle * (Math.PI / 180)
  const startAngleRad = startAngle * (Math.PI / 180)

  const startX = center + radius * Math.cos(startAngleRad)
  const startY = center + radius * Math.sin(startAngleRad)
  const endX = center + radius * Math.cos(arcEndAngle)
  const endY = center + radius * Math.sin(arcEndAngle)

  const largeArcFlag = currentAngle - startAngle <= 180 ? '0' : '1'

  const handleX = center + radius * Math.cos(currentAngle * (Math.PI / 180))
  const handleY = center + radius * Math.sin(currentAngle * (Math.PI / 180))

  const onKeyDown = (e: React.KeyboardEvent) => {
    if (disabled) return
    if (e.key !== 'ArrowUp' && e.key !== 'ArrowRight' && e.key !== 'ArrowDown' && e.key !== 'ArrowLeft') {
      return
    }
    const newValue = (e.key === 'ArrowUp' || e.key === 'ArrowRight')
      ? Math.min(max, value + step)
      : Math.max(min, value - step)

    e.preventDefault()
    if (newValue !== value) {
      onChange(newValue)
      onChangeCommitted(newValue)
    }
  }

  return (
    <SliderContainer
      sx={{ width: size, height: size }}
      role="slider"
      aria-valuemin={min}
      aria-valuemax={max}
      aria-valuenow={value}
      aria-label={label}
      tabIndex={disabled ? -1 : 0}
      onKeyDown={onKeyDown}
    >
      <svg
        ref={svgRef}
        width={size}
        height={size}
        onMouseDown={onMouseDown}
        onTouchStart={onTouchStart}
        style={{ cursor: disabled ? 'default' : 'pointer', overflow: 'visible' }}
      >
        <path
          d={`M ${startX} ${startY} A ${radius} ${radius} 0 1 1 ${center + radius * Math.cos(405 * (Math.PI / 180))} ${center + radius * Math.sin(405 * (Math.PI / 180))}`}
          fill="none"
          stroke={trackColor}
          strokeWidth={strokeWidth}
          strokeLinecap="round"
          style={{ transition: 'stroke 0.3s' }}
        />

        <path
          d={`M ${startX} ${startY} A ${radius} ${radius} 0 ${largeArcFlag} 1 ${endX} ${endY}`}
          fill="none"
          stroke={color}
          strokeWidth={strokeWidth}
          strokeLinecap="round"
          style={{ transition: 'stroke 0.3s' }}
        />

        {!disabled && (
          <circle
            cx={handleX}
            cy={handleY}
            r={strokeWidth * 1.5}
            fill={handleFill}
            stroke={color}
            strokeWidth={3}
            style={{
              filter: 'drop-shadow(0px 3px 5px rgba(0,0,0,0.2))',
              transition: 'stroke 0.3s',
              cursor: 'grab'
            }}
          />
        )}
      </svg>

      <Box sx={{ position: 'absolute', display: 'flex', flexDirection: 'column', alignItems: 'center', textAlign: 'center' }}>
        <Typography variant="h3" sx={{ fontWeight: 800, color }}>
          {hasValue ? formatNumber(value, 'celsius') : '—'}
        </Typography>
        {label && (
          <Typography variant="caption" color="textSecondary" sx={{ textTransform: 'uppercase', fontWeight: 700, letterSpacing: 1 }}>
            {label}
          </Typography>
        )}
        {subLabel && (
          <Typography variant="body2" sx={{ mt: 0.5, fontWeight: 600 }} color="textSecondary">
            {subLabel}
          </Typography>
        )}
      </Box>
    </SliderContainer>
  )
}
