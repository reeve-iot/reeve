import { render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { describe, it, expect, vi } from 'vitest'
import { CapabilityControl } from './GenericCapabilityControls'
import { canonicalCommandForEntry } from './canonicalCommandForEntry'
import { formatCapabilityValue, type CapabilityModelEntry } from './capabilityRendering'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'

const Rooms = ['Kuchnia', 'Salon', 'Przedpokój']

function entry(overrides: Partial<CapabilityModelEntry> = {}): CapabilityModelEntry {
  return {
    key: 'vacuum.selectedAreas',
    kind: CapabilityKind.TokenSet,
    label: 'Selected areas',
    controllable: true,
    allowedTokens: Rooms,
    unit: null,
    min: null,
    max: null,
    step: null,
    isCritical: false,
    value: { kind: CapabilityKind.TokenSet, tokens: ['Kuchnia'] },
    ...overrides,
  } as CapabilityModelEntry
}

describe('TokenSet on the generic capability surface', () => {
  it('formats the chosen tokens instead of an em dash', () => {
    expect(formatCapabilityValue(entry())).toBe('Kuchnia')
    expect(formatCapabilityValue(entry({ value: { kind: CapabilityKind.TokenSet, tokens: Rooms } })))
      .toBe('Kuchnia, Salon, Przedpokój')
  })

  it('formats the empty set as what it means, not as nothing', () => {
    expect(formatCapabilityValue(entry({ value: { kind: CapabilityKind.TokenSet, tokens: [] } })))
      .toBe('All')
  })

  it('builds a command from a chosen set rather than returning null', () => {
    const command = canonicalCommandForEntry(entry(), ['Kuchnia', 'Salon'])

    expect(command).toEqual({
      key: 'vacuum.selectedAreas',
      kind: CapabilityKind.TokenSet,
      tokensValue: ['Kuchnia', 'Salon'],
    })
  })

  it('renders a controllable TokenSet as pressable chips and sends the whole set', async () => {
    const user = setupUser()
    const onSend = vi.fn()

    render(<CapabilityControl entry={entry()} canControl onSend={onSend} fallbackLabel="Selected areas" />)

    const salon = screen.getByRole('button', { name: 'Salon' })
    expect(screen.getByRole('button', { name: 'Kuchnia' })).toHaveAttribute('aria-pressed', 'true')
    expect(salon).toHaveAttribute('aria-pressed', 'false')

    await user.click(salon)

    expect(onSend).toHaveBeenCalledWith(
      [{ key: 'vacuum.selectedAreas', kind: CapabilityKind.TokenSet, tokensValue: ['Kuchnia', 'Salon'] }],
      expect.objectContaining({ onError: expect.any(Function) }),
    )
  })

  it('keeps the first press when a second lands before the device echoes', async () => {
    const user = setupUser()
    const onSend = vi.fn()

    render(
      <CapabilityControl
        entry={entry({ value: { kind: CapabilityKind.TokenSet, tokens: [] } })}
        canControl
        onSend={onSend}
        fallbackLabel="Selected areas"
      />,
    )

    await user.click(screen.getByRole('button', { name: 'Kuchnia' }))
    await user.click(screen.getByRole('button', { name: 'Salon' }))

    expect(onSend).toHaveBeenLastCalledWith(
      [{ key: 'vacuum.selectedAreas', kind: CapabilityKind.TokenSet, tokensValue: ['Kuchnia', 'Salon'] }],
      expect.objectContaining({ onError: expect.any(Function) }),
    )
  })

  it('leaves out a token the device no longer offers instead of having the whole set rejected', async () => {
    const user = setupUser()
    const onSend = vi.fn()

    render(
      <CapabilityControl
        entry={entry({ value: { kind: CapabilityKind.TokenSet, tokens: ['Strych', 'Kuchnia'] } })}
        canControl
        onSend={onSend}
        fallbackLabel="Selected areas"
      />,
    )

    await user.click(screen.getByRole('button', { name: 'Salon' }))

    expect(onSend).toHaveBeenCalledWith(
      [{ key: 'vacuum.selectedAreas', kind: CapabilityKind.TokenSet, tokensValue: ['Kuchnia', 'Salon'] }],
      expect.objectContaining({ onError: expect.any(Function) }),
    )
  })

  it('refuses a press that would leave nothing but tokens the device no longer offers', async () => {
    const user = setupUser()
    const onSend = vi.fn()

    render(
      <CapabilityControl
        entry={entry({ value: { kind: CapabilityKind.TokenSet, tokens: ['Strych', 'Kuchnia'] } })}
        canControl
        onSend={onSend}
        fallbackLabel="Selected areas"
      />,
    )

    await user.click(screen.getByRole('button', { name: 'Kuchnia' }))

    expect(onSend).not.toHaveBeenCalled()
  })

  it('takes the overlay back when the command fails', async () => {
    const user = setupUser()

    render(
      <CapabilityControl
        entry={entry({ value: { kind: CapabilityKind.TokenSet, tokens: [] } })}
        canControl
        onSend={(_values, options) => options?.onError?.()}
        fallbackLabel="Selected areas"
      />,
    )

    await user.click(screen.getByRole('button', { name: 'Salon' }))

    expect(screen.getByRole('button', { name: 'Salon' })).toHaveAttribute('aria-pressed', 'false')
  })

  it('renders the reported tokens for a device that advertises no option list', async () => {
    const user = setupUser()
    const onSend = vi.fn()

    render(
      <CapabilityControl
        entry={entry({ allowedTokens: null, value: { kind: CapabilityKind.TokenSet, tokens: ['Kuchnia'] } })}
        canControl
        onSend={onSend}
        fallbackLabel="Selected areas"
      />,
    )

    await user.click(screen.getByRole('button', { name: 'Kuchnia' }))

    expect(onSend).toHaveBeenCalledWith(
      [{ key: 'vacuum.selectedAreas', kind: CapabilityKind.TokenSet, tokensValue: [] }],
      expect.objectContaining({ onError: expect.any(Function) }),
    )
  })

  it('renders a non-controllable TokenSet as a value row, not a dead control', () => {
    render(
      <CapabilityControl
        entry={entry({ controllable: false })}
        canControl
        onSend={vi.fn()}
        fallbackLabel="Selected areas"
      />,
    )

    expect(screen.getByTestId('capability-vacuum.selectedAreas-value')).toHaveTextContent('Kuchnia')
    expect(screen.queryByRole('button', { name: 'Salon' })).not.toBeInTheDocument()
  })
})
