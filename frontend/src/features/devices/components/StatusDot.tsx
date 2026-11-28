import Box from '@mui/material/Box'
import { toneToChipColor, type StatusTone } from '../../ui/statusTone'

const dotColour = (tone: StatusTone) => (tone === 'neutral' ? 'text.disabled' : `${toneToChipColor(tone)}.main`)

export function StatusDot({ tone }: { tone: StatusTone }) {
  return (
    <Box
      component="span"
      aria-hidden
      data-tone={tone}
      sx={(theme) => ({
        width: theme.reeve.size.statusDot,
        height: theme.reeve.size.statusDot,
        flexShrink: 0,
        borderRadius: '50%',
        bgcolor: dotColour(tone),
      })}
    />
  )
}
