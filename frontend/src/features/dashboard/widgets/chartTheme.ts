import { useColorScheme } from '@mui/material/styles'
import { tokens } from '../../../lib/brandTokens'

export function useChartTheme() {
  const { colorScheme } = useColorScheme()
  const t = colorScheme === 'dark' ? tokens.dark : tokens.light
  return {
    grid: t.border,
    axisTick: t.textDim,
    tooltip: { backgroundColor: t.surface, border: `1px solid ${t.border}`, color: t.text },
    series: [t.accent, t.infoMain, t.danger, t.primary, t.warn, t.ok] as string[],
    isDark: colorScheme === 'dark',
  }
}
