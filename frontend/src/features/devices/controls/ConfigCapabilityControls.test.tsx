import { render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import type { CapabilityModelEntry } from './capabilityRendering'
import { EnumSelectControl } from './ConfigCapabilityControls'

function entry(overrides: Partial<CapabilityModelEntry>): CapabilityModelEntry {
  return {
    key: 'outlet.indicatorMode',
    kind: CapabilityKind.OpenEnum,
    controllable: true,
    label: 'Indicator mode',
    value: null,
    allowedTokens: ['off', 'off/on', 'on/off', 'on'],
    ...overrides,
  }
}

describe('EnumSelectControl', () => {
  it('reads "Not set" while the device reports no value', () => {
    render(<EnumSelectControl entry={entry({})} canControl onChange={vi.fn()} fallbackLabel="Mode" />)
    expect(screen.getByRole('combobox')).toHaveTextContent('Not set')
  })

  it('shows a combined token as plain words, without inventing a meaning for it', async () => {
    const user = setupUser()
    render(
      <EnumSelectControl
        entry={entry({ value: { kind: CapabilityKind.OpenEnum, text: 'off/on' } })}
        canControl
        onChange={vi.fn()}
        fallbackLabel="Mode"
      />,
    )
    expect(screen.getByRole('combobox')).toHaveTextContent('Off / On')

    await user.click(screen.getByRole('combobox'))
    expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual(['Off', 'Off / On', 'On / Off', 'On'])
  })

  it('commits the raw token, not its label', async () => {
    const user = setupUser()
    const onChange = vi.fn()
    render(<EnumSelectControl entry={entry({})} canControl onChange={onChange} fallbackLabel="Mode" />)
    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'On / Off' }))
    expect(onChange).toHaveBeenCalledWith('on/off')
  })
})
