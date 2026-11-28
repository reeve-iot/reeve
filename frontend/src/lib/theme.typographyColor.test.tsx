import { describe, it, expect } from 'vitest'
import Typography from '@mui/material/Typography'
import { screen } from '@testing-library/react'
import { render } from '../test/render'

const colourOf = (text: string) => getComputedStyle(screen.getByText(text)).color

function tokenColour(token: string) {
  const probe = document.createElement('span')
  probe.style.color = `var(${token})`
  document.body.appendChild(probe)
  const colour = getComputedStyle(probe).color
  probe.remove()
  expect(colour).not.toBe('')
  return colour
}

describe('Typography colour on MUI 9', () => {
  it('textSecondary, textDisabled, errorText and successText style the text with the theme tokens, apart from the default', () => {
    render(
      <>
        <Typography>plain</Typography>
        <Typography color="textSecondary">secondary</Typography>
        <Typography color="textDisabled">disabled</Typography>
        <Typography color="errorText">error</Typography>
        <Typography color="successText">success</Typography>
      </>,
    )

    expect(colourOf('secondary')).toBe(tokenColour('--mui-palette-text-secondary'))
    expect(colourOf('disabled')).toBe(tokenColour('--mui-palette-text-disabled'))
    expect(colourOf('error')).toBe(tokenColour('--mui-palette-errorText-main'))
    expect(colourOf('success')).toBe(tokenColour('--mui-palette-successText-main'))
    expect(colourOf('plain')).not.toBe(colourOf('secondary'))
  })

  it('sx resolves a palette path to the theme token', () => {
    render(<Typography sx={{ color: 'warning.dark' }}>sx</Typography>)

    expect(colourOf('sx')).toBe(tokenColour('--mui-palette-warning-dark'))
  })
})
