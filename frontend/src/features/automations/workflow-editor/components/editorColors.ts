import { useColorScheme } from '@mui/material/styles'
import { tokens } from '../../../../lib/brandTokens'

export function useEditorColors() {
  const { colorScheme } = useColorScheme()
  const t = colorScheme === 'dark' ? tokens.dark : tokens.light
  return {
    canvasBg: t.bg,
    grid: t.border,
    nodeFill: t.surface,
    nodeHeader: t.surface2,
    nodeStroke: t.border,
    text: t.text,
    textDim: t.textDim,
    selected: t.primary,
    edge: t.textDim,
    ok: t.ok, warn: t.warn, danger: t.danger, info: t.infoMain,
    infoBg: t.info50,
    infoBorder: t.info200,
    headerInput: t.ok,
    headerOutput: t.danger,
  }
}
