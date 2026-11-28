import { screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { setupUser } from '../../../test/userEvent'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { HouseholdAdminPage } from '../HouseholdAdminPage'

beforeEach(() => {
  useAuthStore.setState({ status: 'authenticated', user: buildUser(['rooms.view', 'rooms.manage']) })
})

afterEach(() => {
  useAuthStore.setState({ status: 'unknown', user: null })
  queryClient.clear()
})

describe('HouseholdAdminPage room delete', () => {
  it('deletes a room only after the confirmation that names its devices', async () => {
    const user = setupUser()
    render(<HouseholdAdminPage />)

    await user.click(await screen.findByRole('button', { name: 'Delete Kitchen' }))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText(/1 device in this room will become unassigned/)).toBeInTheDocument()

    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.getByText('Kitchen')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Delete Kitchen' }))
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Delete room' }))

    await waitFor(() => expect(screen.queryByText('Kitchen')).not.toBeInTheDocument())
    expect(screen.getByText('Hall')).toBeInTheDocument()
  })

  it('names the utility meters located in the room next to its devices', async () => {
    const user = setupUser()
    render(<HouseholdAdminPage />)

    await user.click(await screen.findByRole('button', { name: 'Delete Hall' }))
    const dialog = await screen.findByRole('dialog')

    expect(within(dialog).getByText(/1 device and 1 utility meter in this room will become unassigned/)).toBeInTheDocument()
  })
})
