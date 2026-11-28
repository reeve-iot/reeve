import { render, screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, it, expect, vi } from 'vitest'
import { TokenSetValueInput } from './TokenSetValueInput'
import { parseTokenSetValue } from '../devices/controls/tokenSetPolicy'

const Rooms = ['Kuchnia', 'Salon', 'Sypialnia']

function renderInput(value: string | null | undefined, offered: readonly string[] | null = Rooms) {
  const onChange = vi.fn()
  render(<TokenSetValueInput value={value} offered={offered} onChange={onChange} testIdPrefix="tokenset" />)
  return onChange
}

describe('TokenSetValueInput', () => {
  it('reads a token by its display name but writes the token the device offered', async () => {
    const user = setupUser()
    const onChange = vi.fn()
    render(
      <TokenSetValueInput
        value="[]"
        offered={['Area 11001']}
        onChange={onChange}
        testIdPrefix="tokenset"
        labelFor={() => 'Nursery'}
      />,
    )

    await user.click(screen.getByText('Nursery'))

    expect(onChange).toHaveBeenCalledWith('["Area 11001"]')
  })

  it('does not read an unset value as "the whole home"', () => {
    renderInput('')

    expect(screen.getByTestId('tokenset-summary')).toHaveTextContent('Not chosen yet')
  })

  it('offers an explicit way to say "the whole home", and writes it as an empty array', async () => {
    const user = setupUser()
    const onChange = renderInput('')

    await user.click(screen.getByTestId('tokenset-all'))

    expect(onChange).toHaveBeenCalledWith('[]')
  })

  it('reads a stored empty array as the whole home, and stops offering it again', () => {
    renderInput('[]')

    expect(screen.getByTestId('tokenset-summary')).toHaveTextContent('The whole home')
    expect(screen.getByTestId('tokenset-all')).toBeDisabled()
  })

  it('shows a stored room the device no longer advertises, and leaves it out of the next write', async () => {
    const user = setupUser()
    const onChange = renderInput('["Strych"]')

    expect(screen.getByTestId('tokenset-token-strych')).toBeInTheDocument()
    expect(screen.getByTestId('tokenset-stale')).toHaveTextContent('Strych')

    await user.click(screen.getByTestId('tokenset-token-salon'))

    expect(onChange).toHaveBeenCalledWith(JSON.stringify(['Salon']))
  })

  it('refuses a click that would leave nothing but rooms the device no longer offers', async () => {
    const user = setupUser()
    const onChange = renderInput('["Strych","Kuchnia"]')

    await user.click(screen.getByTestId('tokenset-token-kuchnia'))

    expect(onChange).not.toHaveBeenCalled()
  })

  it('is authorable for a device whose rooms are only known at run time', async () => {
    const user = setupUser()
    const onChange = renderInput('', null)

    await user.click(screen.getByTestId('tokenset-all'))

    expect(onChange).toHaveBeenCalledWith('[]')
  })

  it('shows a stored selection for a device that advertises no rooms at all', async () => {
    const user = setupUser()
    const onChange = renderInput('["Kuchnia","Salon"]', null)

    expect(screen.getByTestId('tokenset-token-kuchnia')).toBeInTheDocument()
    expect(screen.queryByTestId('tokenset-stale')).not.toBeInTheDocument()

    await user.click(screen.getByTestId('tokenset-token-kuchnia'))

    expect(onChange).toHaveBeenCalledWith(JSON.stringify(['Salon']))
  })

  it('still writes the whole home when the LAST offered room is deselected', async () => {
    const user = setupUser()
    const onChange = renderInput('["Kuchnia"]')

    await user.click(screen.getByTestId('tokenset-token-kuchnia'))

    expect(onChange).toHaveBeenCalledWith('[]')
  })
})

describe('parseTokenSetValue', () => {
  it('tells an unset value apart from an empty set', () => {
    expect(parseTokenSetValue('')).toBeNull()
    expect(parseTokenSetValue(undefined)).toBeNull()
    expect(parseTokenSetValue('[]')).toEqual([])
    expect(parseTokenSetValue('["Kuchnia"]')).toEqual(['Kuchnia'])
  })

  it('treats a bare word as unset rather than as the whole home', () => {
    expect(parseTokenSetValue('Kuchnia')).toBeNull()
  })
})
