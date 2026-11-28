import { render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { NotSetSelect } from './NotSetSelect'

const options = [
  { value: 'a', label: 'Alpha' },
  { value: 'b', label: 'Beta' },
]

describe('NotSetSelect', () => {
  it('reads "Not set" rather than a blank box while no value is chosen', () => {
    render(<NotSetSelect value="" options={options} />)
    expect(screen.getByRole('combobox')).toHaveTextContent('Not set')
  })

  it('shows the label of the chosen option', () => {
    render(<NotSetSelect value="b" options={options} />)
    expect(screen.getByRole('combobox')).toHaveTextContent('Beta')
    expect(screen.getByRole('combobox')).not.toHaveTextContent('Not set')
  })

  it('offers only the given options and reports the chosen value', async () => {
    const user = setupUser()
    const onChange = vi.fn()
    render(<NotSetSelect value="" options={options} onChange={(e) => onChange(e.target.value)} />)

    await user.click(screen.getByRole('combobox'))
    expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual(['Alpha', 'Beta'])
    await user.click(screen.getByRole('option', { name: 'Beta' }))
    expect(onChange).toHaveBeenCalledWith('b')
  })

  it('takes a different placeholder when asked', () => {
    render(<NotSetSelect value="" options={options} placeholder="Choose one" />)
    expect(screen.getByRole('combobox')).toHaveTextContent('Choose one')
  })
})
