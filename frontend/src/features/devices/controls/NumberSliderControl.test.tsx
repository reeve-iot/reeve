import { screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { renderWithTheme } from '../../../test/render'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import type { CapabilityModelEntry } from './capabilityRendering'
import { NumberSliderControl } from './ConfigCapabilityControls'

const offset: CapabilityModelEntry = {
  key: 'climate.offset',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Offset',
  value: { kind: CapabilityKind.Number, number: 1.125 },
  min: 0,
  max: null,
}

function renderControl(onCommit: (value: number) => void) {
  renderWithTheme(<NumberSliderControl entry={offset} canControl onCommit={onCommit} fallbackLabel="Offset" />)
  return screen.getByRole('textbox', { name: 'Offset' })
}

describe('NumberSliderControl without both bounds', () => {
  it('commits a typed "2,5" as 2.5', async () => {
    const user = setupUser()
    const onCommit = vi.fn()
    const input = renderControl(onCommit)
    expect(input).toHaveValue('1.125')

    await user.clear(input)
    await user.type(input, '2,5{Enter}')

    expect(onCommit).toHaveBeenCalledWith(2.5)
  })

  it.each([
    ['1.2.3', 'Enter a number, e.g. 1.5 or 1,5'],
    ['-1', 'Must be at least 0'],
  ])('does not commit %j and says why', async (typed, message) => {
    const user = setupUser()
    const onCommit = vi.fn()
    const input = renderControl(onCommit)

    await user.clear(input)
    await user.type(input, `${typed}{Enter}`)
    await user.tab()

    expect(screen.getByText(message)).toBeInTheDocument()
    expect(onCommit).not.toHaveBeenCalled()
  })
})
