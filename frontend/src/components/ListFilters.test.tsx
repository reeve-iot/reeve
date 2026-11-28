import { useState } from 'react'
import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'

import { render } from '../test/render'
import { ListFilters } from './ListFilters'

function stubViewport(phone: boolean) {
  vi.stubGlobal('matchMedia', (query: string) => ({
    matches: phone,
    media: query,
    addEventListener: () => {},
    removeEventListener: () => {},
    addListener: () => {},
    removeListener: () => {},
  }))
}

function Harness() {
  const [search, setSearch] = useState('')
  const [room, setRoom] = useState('all')
  const [type, setType] = useState('all')
  return (
    <>
      <ListFilters
        search={{ value: search, onChange: setSearch, placeholder: 'Search devices', gridSize: 6 }}
        fields={[
          { id: 'room', label: 'Room', value: room, onChange: setRoom, allLabel: 'All rooms', gridSize: 3,
            options: [{ value: 'kitchen', label: 'Kitchen' }] },
          { id: 'type', label: 'Type', value: type, onChange: setType, allLabel: 'All types', gridSize: 3,
            options: [{ value: 'light', label: 'Light' }] },
        ]}
        clear={{ onClick: () => { setSearch(''); setRoom('all'); setType('all') } }}
      />
      <output data-testid="state">{`${search}|${room}|${type}`}</output>
    </>
  )
}

describe('ListFilters', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('shows every filter beside the search box on a wide screen', () => {
    stubViewport(false)
    render(<Harness />)

    expect(screen.getByLabelText('Room')).toBeInTheDocument()
    expect(screen.getByLabelText('Type')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Filters' })).not.toBeInTheDocument()
  })

  it('keeps the filters out of the page on a phone until the sheet is opened, and counts the ones in force', async () => {
    stubViewport(true)
    const user = setupUser()
    render(<Harness />)

    expect(screen.getByRole('textbox', { name: 'Search' })).toBeInTheDocument()
    expect(screen.queryByLabelText('Room')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Filters' }))
    const sheet = await screen.findByRole('dialog', { name: 'Filters' })
    await user.selectOptions(within(sheet).getByLabelText('Room'), 'kitchen')
    await user.click(within(sheet).getByRole('button', { name: 'Done' }))

    expect(screen.getByTestId('state')).toHaveTextContent('|kitchen|all')
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.getByRole('button', { name: 'Filters, 1 active' })).toBeInTheDocument()
  })

  it('clears the search box and every filter from the sheet', async () => {
    stubViewport(true)
    const user = setupUser()
    render(<Harness />)

    await user.type(screen.getByRole('textbox', { name: 'Search' }), 'lamp')
    await user.click(screen.getByRole('button', { name: 'Filters' }))
    const sheet = await screen.findByRole('dialog', { name: 'Filters' })
    await user.selectOptions(within(sheet).getByLabelText('Type'), 'light')
    await user.click(within(sheet).getByRole('button', { name: 'Clear filters' }))

    expect(screen.getByTestId('state')).toHaveTextContent('|all|all')
  })
})
