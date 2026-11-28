import { screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { renderWithTheme } from '../../../test/render'
import { stubBrowserLocale } from '../../../test/browserLocale'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import type { CapabilityModelEntry } from './capabilityRendering'
import { NumberSliderControl } from './ConfigCapabilityControls'

stubBrowserLocale('de-DE')

const offset: CapabilityModelEntry = {
  key: 'climate.offset',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Offset',
  value: { kind: CapabilityKind.Number, number: 1.125 },
  min: 0,
  max: null,
}

describe('NumberSliderControl without both bounds in a browser that groups with "."', () => {
  it('shows the stored 1.125 with its comma, refuses a typed "1.500", and commits the comma reading', async () => {
    const user = setupUser()
    const onCommit = vi.fn()
    renderWithTheme(<NumberSliderControl entry={offset} canControl onCommit={onCommit} fallbackLabel="Offset" />)
    const input = screen.getByRole('textbox', { name: 'Offset' })
    expect(input).toHaveValue('1,125')

    await user.clear(input)
    await user.type(input, '1.500{Enter}')
    await user.tab()

    expect(screen.getByText(/"1\.500" is ambiguous/)).toBeInTheDocument()
    expect(onCommit).not.toHaveBeenCalled()

    await user.clear(input)
    await user.type(input, '1,5{Enter}')

    expect(onCommit).toHaveBeenCalledWith(1.5)
  })
})
