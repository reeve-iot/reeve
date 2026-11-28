import { createTheme } from '@mui/material/styles'
import { describe, expect, it } from 'vitest'

import { reeveTokens } from '../../lib/designTokens'
import { theme } from '../../lib/theme'
import { toneInk, toneInkOnTile, toneTint } from './tone'

describe('toneTint', () => {
  it('reads the tone through its theme channel, so one value serves both colour schemes', () => {
    const tint = toneTint(theme, 'warning', 'tile')
    expect(tint).toContain(theme.vars.palette.warning.mainChannel)
    expect(tint).not.toContain('#')
  })

  it('stays transparent under a theme without CSS variables rather than naming a colour', () => {
    const bare = createTheme({ reeve: reeveTokens })
    expect(toneTint(bare, 'success', 'chip')).toBe('transparent')
  })

  it('leans a tone ink toward the body text on a tile, through theme variables so both schemes follow', () => {
    const ink = toneInkOnTile(theme, 'error')
    expect(ink).toContain(theme.vars.palette.errorText.main)
    expect(ink).toContain(theme.vars.palette.text.primary)
  })

  it('keeps the plain ink under a theme without CSS variables', () => {
    const bare = createTheme({ reeve: reeveTokens })
    expect(toneInkOnTile(bare, 'warning')).toBe(toneInk('warning'))
  })
})
