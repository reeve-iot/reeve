import { useState, type ReactNode } from 'react'
import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { renderWithTheme } from '../test/render'
import { DecimalField } from './DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../lib/decimalGuard'

function Guarded({ children }: { children: ReactNode }) {
  const guard = useDecimalGuard()
  return (
    <DecimalGuardContext value={guard.registry}>
      {children}
      <button type="button" disabled={guard.blocked}>
        Save
      </button>
    </DecimalGuardContext>
  )
}

function Harness({ initial = null, required = false, locale, onValue }: {
  initial?: number | null
  required?: boolean
  locale?: string
  onValue: (value: number | null) => void
}) {
  const [value, setValue] = useState<number | null>(initial)
  return (
    <Guarded>
      <DecimalField
        label="Rate"
        required={required}
        locale={locale}
        value={value}
        onChange={(next) => {
          setValue(next)
          onValue(next)
        }}
      />
      <button type="button" onClick={() => setValue(2.5)}>
        Load 2.5
      </button>
    </Guarded>
  )
}

describe('DecimalField', () => {
  it.each(['1.1', '1,1'])('reads %j as 1.1', async (typed) => {
    const user = setupUser()
    const onValue = vi.fn()
    renderWithTheme(<Harness onValue={onValue} />)

    await user.type(screen.getByRole('textbox', { name: 'Rate' }), typed)

    expect(onValue).toHaveBeenLastCalledWith(1.1)
    expect(screen.getByRole('textbox', { name: 'Rate' })).toHaveValue(typed)
    expect(screen.queryByText(/enter a number/i)).not.toBeInTheDocument()
  })

  it('shows an error and reports NaN for text that is not a number, instead of rounding it', async () => {
    const user = setupUser()
    const onValue = vi.fn()
    renderWithTheme(<Harness onValue={onValue} />)

    await user.type(screen.getByRole('textbox', { name: 'Rate' }), '1.1.1')

    expect(onValue).toHaveBeenLastCalledWith(Number.NaN)
    expect(screen.getByText('Enter a number, e.g. 1.5 or 1,5')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Rate' })).toHaveValue('1.1.1')
  })

  it('reports an emptied optional field as no value', async () => {
    const user = setupUser()
    const onValue = vi.fn()
    renderWithTheme(<Harness initial={4} onValue={onValue} />)

    await user.clear(screen.getByRole('textbox', { name: 'Rate' }))

    expect(onValue).toHaveBeenLastCalledWith(null)
    expect(screen.queryByText(/enter a/i)).not.toBeInTheDocument()
  })

  it('refuses an emptied required field', async () => {
    const user = setupUser()
    const onValue = vi.fn()
    renderWithTheme(<Harness initial={4} required onValue={onValue} />)

    await user.clear(screen.getByRole('textbox', { name: /rate/i }))

    expect(onValue).toHaveBeenLastCalledWith(Number.NaN)
    expect(screen.getByText('Enter a value')).toBeInTheDocument()
  })

  it('shows a value set from outside, but keeps what the user is typing', async () => {
    const user = setupUser()
    renderWithTheme(<Harness initial={0.85} onValue={() => {}} />)
    const input = screen.getByRole('textbox', { name: 'Rate' })
    expect(input).toHaveValue('0.85')

    await user.clear(input)
    await user.type(input, '3,')
    expect(input).toHaveValue('3,')

    await user.click(screen.getByRole('button', { name: 'Load 2.5' }))
    expect(input).toHaveValue('2.5')
  })

  it('shows the error for a lone sign at once, as the form it blocks cannot be saved', async () => {
    const user = setupUser()
    renderWithTheme(<Harness onValue={() => {}} />)

    await user.type(screen.getByRole('textbox', { name: 'Rate' }), '-')

    expect(screen.getByText('Enter a number, e.g. 1.5 or 1,5')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled())
  })

  it('cannot be rendered outside a DecimalGuardContext', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {})
    expect(() => renderWithTheme(<DecimalField label="Rate" value={1} onChange={() => {}} />)).toThrow(
      /DecimalGuardContext/,
    )
  })

  it('stays unreadable when remounted on a NaN its host kept, e.g. after a kind switch', async () => {
    renderWithTheme(<Harness initial={Number.NaN} onValue={() => {}} />)

    expect(screen.getByRole('textbox', { name: 'Rate' })).toHaveValue('')
    expect(screen.getByText('Enter a number, e.g. 1.5 or 1,5')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled())
  })

  it.each([
    ['150', 'Must be between 0 and 100'],
    ['50,5', 'Enter a whole number'],
  ])('says why %j is outside the range it is given', async (typed, message) => {
    const user = setupUser()
    renderWithTheme(
      <Guarded>
        <DecimalField label="Brightness" value={null} min={0} max={100} step={1} onChange={() => {}} />
      </Guarded>,
    )

    await user.type(screen.getByRole('textbox', { name: 'Brightness' }), typed)

    expect(screen.getByText(message)).toBeInTheDocument()
  })

  it('blocks the form around it while its text is unreadable or out of range, and only then', async () => {
    const user = setupUser()
    function Form() {
      const guard = useDecimalGuard()
      const [value, setValue] = useState<number | null>(null)
      return (
        <DecimalGuardContext value={guard.registry}>
          <DecimalField label="Limit" value={value} min={0} onChange={(next) => setValue(next)} />
          <button type="button" disabled={guard.blocked}>
            Save
          </button>
        </DecimalGuardContext>
      )
    }
    renderWithTheme(<Form />)
    const input = screen.getByRole('textbox', { name: 'Limit' })
    const save = screen.getByRole('button', { name: 'Save' })

    await user.type(input, '12,5,0')
    await waitFor(() => expect(save).toBeDisabled())
    await user.clear(input)
    await user.type(input, '-3')
    await waitFor(() => expect(save).toBeDisabled())
    await user.clear(input)
    await user.type(input, '12,5')
    await waitFor(() => expect(save).toBeEnabled())
  })

  describe('in a locale that groups with "." (de-DE)', () => {
    it('shows a loaded 1.125 with its decimal comma, without an error, and keeps Save enabled', async () => {
      const onValue = vi.fn()
      renderWithTheme(<Harness initial={1.125} locale="de-DE" onValue={onValue} />)

      expect(screen.getByRole('textbox', { name: 'Rate' })).toHaveValue('1,125')
      expect(screen.queryByText(/ambiguous|enter a/i)).not.toBeInTheDocument()
      expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled()
      expect(onValue).not.toHaveBeenCalled()
    })

    it('refuses a typed "1.500" and names both readings', async () => {
      const user = setupUser()
      renderWithTheme(<Harness locale="de-DE" onValue={() => {}} />)

      await user.type(screen.getByRole('textbox', { name: 'Rate' }), '1.500')

      expect(screen.getByText('"1.500" is ambiguous: type 1500 for the whole number, or 1,5')).toBeInTheDocument()
      await waitFor(() => expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled())
    })
  })
})
