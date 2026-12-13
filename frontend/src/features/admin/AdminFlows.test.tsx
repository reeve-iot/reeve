import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { beforeAll, describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { buildUser, testIds } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'

describe('admin flows', () => {
    beforeAll(async () => {
      await warmUpRoute({ path: '/app/admin/household' }, (wait) => screen.findByText('Kitchen', {}, wait))
    })

  it('shows a restriction message when household management permissions are missing', async () => {
    await renderApp({
      path: '/app/admin/household',
      user: buildUser(['rooms.view', 'devices.view'], ['Observer']),
    })

    expect(await screen.findByText(/household administration is restricted/i)).toBeInTheDocument()
  })

  it('renders the household rooms with an add-room control and no per-room save form', async () => {
    await renderApp({ path: '/app/admin/household' })

    expect(await screen.findByRole('heading', { level: 1, name: 'Household' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /add room/i })).toBeInTheDocument()
    expect(await screen.findByText('Kitchen')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /save room/i })).not.toBeInTheDocument()
  })

  it('creates a room', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/admin/household' })

    await user.type(await screen.findByLabelText('Room name'), 'Office')
    await user.click(screen.getByRole('button', { name: /add room/i }))

    expect(await screen.findByText('Office')).toBeInTheDocument()
    expect(screen.getByLabelText('Room name')).toHaveValue('')
  })

  it('renames a room inline and saves with Enter', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/admin/household' })

    await user.click(await screen.findByRole('button', { name: 'Rename Kitchen' }))
    const field = screen.getByRole('textbox', { name: 'New name for Kitchen' })
    await user.clear(field)
    await user.type(field, 'Galley{Enter}')

    expect(await screen.findByText('Galley')).toBeInTheDocument()
    expect(screen.queryByText('Kitchen')).not.toBeInTheDocument()
    expect(screen.queryByRole('textbox', { name: /new name for/i })).not.toBeInTheDocument()
  })

  it('cancels an inline rename without saving', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/admin/household' })

    await user.click(await screen.findByRole('button', { name: 'Rename Hall' }))
    await user.type(screen.getByRole('textbox', { name: 'New name for Hall' }), ' two')
    await user.click(screen.getByRole('button', { name: 'Cancel renaming Hall' }))

    expect(screen.getByText('Hall')).toBeInTheDocument()
    expect(screen.queryByText('Hall two')).not.toBeInTheDocument()
  })

  it('shows a refused rename under its own room only', async () => {
    const user = setupUser()
    server.use(
      http.put('/api/rooms/:id', () =>
        HttpResponse.json({ title: 'Conflict', detail: 'A room with that name already exists', status: 409 }, { status: 409 }),
      ),
    )
    await renderApp({ path: '/app/admin/household' })

    await user.click(await screen.findByRole('button', { name: 'Rename Kitchen' }))
    const field = screen.getByRole('textbox', { name: 'New name for Kitchen' })
    await user.clear(field)
    await user.type(field, 'Hall{Enter}')

    const rows = screen.getAllByRole('listitem')
    const kitchenRow = rows.find((row) => within(row).queryByRole('textbox', { name: 'New name for Kitchen' }))!
    expect(await within(kitchenRow).findByRole('alert')).toHaveTextContent(/already exists/i)
    for (const row of rows.filter((candidate) => candidate !== kitchenRow)) {
      expect(within(row).queryByRole('alert')).not.toBeInTheDocument()
    }
  })

  it('moves a room up and keeps every room name', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/admin/household' })

    await screen.findByText('Kitchen')
    await user.click(screen.getByRole('button', { name: 'Move Hall up' }))

    await waitFor(() => {
      const names = screen.getAllByRole('listitem').map((item) => item.textContent ?? '')
      expect(names[0]).toContain('Hall')
      expect(names[1]).toContain('Kitchen')
    })
  })

  describe('reordering against server state', () => {
    const roomIds = {
      alpha: '11111111-1111-4111-8111-111111111111',
      bravo: '22222222-2222-4222-8222-222222222222',
      charlie: '33333333-3333-4333-8333-333333333333',
    }

    function serveRooms(initial: Array<[string, string, number]>) {
      const rooms = initial.map(([id, name, sortOrder]) => ({ id, name, sortOrder, icon: null, deviceCount: 0, utilityMeterCount: 0 }))
      const control = { writes: 0, holdReads: null as Promise<void> | null }
      server.use(
        http.get('/api/rooms', async () => {
          await control.holdReads
          return HttpResponse.json(rooms.map((room) => ({ ...room })))
        }),
        http.put('/api/rooms/:id', async ({ params, request }) => {
          const body = (await request.json()) as { name: string; sortOrder: number }
          const room = rooms.find((item) => item.id === params.id)!
          room.name = body.name
          room.sortOrder = body.sortOrder
          control.writes += 1
          return HttpResponse.json(room)
        }),
      )
      return Object.assign(rooms, { control })
    }

    const rowNames = () =>
      screen.getAllByRole('listitem').map((item) => item.querySelector('p')?.textContent ?? '')

    it('keeps the arrows disabled until the refetch lands, so two quick moves never write from stale data', async () => {
      const rooms = serveRooms([
        [roomIds.alpha, 'Alpha', 10],
        [roomIds.bravo, 'Bravo', 20],
        [roomIds.charlie, 'Charlie', 30],
      ])
      const user = setupUser()
      await renderApp({ path: '/app/admin/household' })
      await screen.findByText('Alpha')

      let releaseReads = () => {}
      rooms.control.holdReads = new Promise<void>((resolve) => {
        releaseReads = resolve
      })
      await user.click(screen.getByRole('button', { name: 'Move Alpha down' }))
      await waitFor(() => expect(rooms.control.writes).toBe(2))
      expect(screen.getByRole('button', { name: 'Move Bravo down' })).toBeDisabled()
      fireEvent.click(screen.getByRole('button', { name: 'Move Bravo down' }))
      expect(rooms.control.writes).toBe(2)
      expect(rowNames()).toEqual(['Alpha', 'Bravo', 'Charlie'])

      releaseReads()
      await waitFor(() => expect(rowNames()).toEqual(['Bravo', 'Alpha', 'Charlie']))
      await waitFor(() => expect(screen.getByRole('button', { name: 'Move Alpha down' })).toBeEnabled())
      expect(rooms.control.writes).toBe(2)
      expect(new Set(rooms.map((room) => room.sortOrder)).size).toBe(3)
    })

    it('moves rooms that share a sortOrder and leaves distinct sortOrders behind', async () => {
      const rooms = serveRooms([
        [roomIds.alpha, 'Alpha', 20],
        [roomIds.bravo, 'Bravo', 20],
        [roomIds.charlie, 'Charlie', 30],
      ])
      const user = setupUser()
      await renderApp({ path: '/app/admin/household' })

      await screen.findByText('Bravo')
      await user.click(screen.getByRole('button', { name: 'Move Bravo up' }))

      await waitFor(() => expect(rowNames()).toEqual(['Bravo', 'Alpha', 'Charlie']))
      expect(new Set(rooms.map((room) => room.sortOrder)).size).toBe(3)
      await waitFor(() => expect(screen.getByRole('button', { name: 'Move Charlie up' })).toBeEnabled())
      await user.click(screen.getByRole('button', { name: 'Move Charlie up' }))
      await waitFor(() => expect(rowNames()).toEqual(['Bravo', 'Charlie', 'Alpha']))
    })
  })

  it('lets only one room be renamed at a time and keeps the typed text', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/admin/household' })

    await user.click(await screen.findByRole('button', { name: 'Rename Kitchen' }))
    await user.type(screen.getByRole('textbox', { name: 'New name for Kitchen' }), ' two')

    expect(screen.getByRole('button', { name: 'Rename Hall' })).toBeDisabled()
    expect(screen.getByRole('textbox', { name: 'New name for Kitchen' })).toHaveValue('Kitchen two')
  })

  it('shows the device count in agreement with the number', async () => {
    server.use(
      http.get('/api/rooms', () =>
        HttpResponse.json([
          { id: '11111111-1111-4111-8111-111111111111', name: 'Alpha', sortOrder: 1, icon: null, deviceCount: 1, utilityMeterCount: 0 },
          { id: '22222222-2222-4222-8222-222222222222', name: 'Bravo', sortOrder: 2, icon: null, deviceCount: 3, utilityMeterCount: 0 },
        ]),
      ),
    )
    await renderApp({ path: '/app/admin/household' })

    expect(await screen.findByText('1 device')).toBeInTheDocument()
    expect(screen.getByText('3 devices')).toBeInTheDocument()
  })

  it('changes a room icon from the picker and keeps it selected afterwards', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/admin/household' })

    await user.click(await screen.findByRole('button', { name: 'Change icon of Kitchen' }))
    expect(screen.getByRole('button', { name: 'Garage' })).toHaveAttribute('aria-pressed', 'false')
    await user.click(screen.getByRole('button', { name: 'Garage' }))

    await waitFor(() => {
      expect(within(screen.getByRole('button', { name: 'Change icon of Kitchen' })).getByTestId('GarageIcon')).toBeInTheDocument()
    })
  })

  it('shows the icon of a stored room icon key and the default for an unknown key', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/rooms', () =>
        HttpResponse.json([
          { id: '11111111-1111-4111-8111-111111111111', name: 'Kitchen', sortOrder: 1, icon: 'kitchen', deviceCount: 0, utilityMeterCount: 0 },
          { id: '22222222-2222-4222-8222-222222222222', name: 'Bedroom', sortOrder: 2, icon: 'bedroom', deviceCount: 0, utilityMeterCount: 0 },
          { id: '33333333-3333-4333-8333-333333333333', name: 'Lounge', sortOrder: 3, icon: 'living-room', deviceCount: 0, utilityMeterCount: 0 },
          { id: '44444444-4444-4444-8444-444444444444', name: 'Cellar', sortOrder: 4, icon: 'cube', deviceCount: 0, utilityMeterCount: 0 },
        ]),
      ),
    )
    await renderApp({ path: '/app/admin/household' })

    const iconOf = async (room: string) => within(await screen.findByRole('button', { name: `Change icon of ${room}` }))
    expect((await iconOf('Kitchen')).getByTestId('KitchenIcon')).toBeInTheDocument()
    expect((await iconOf('Bedroom')).getByTestId('BedIcon')).toBeInTheDocument()
    expect((await iconOf('Lounge')).getByTestId('WeekendIcon')).toBeInTheDocument()
    expect((await iconOf('Cellar')).getByTestId('MeetingRoomIcon')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Change icon of Bedroom' }))
    expect(screen.getByRole('button', { name: 'Bedroom' })).toHaveAttribute('aria-pressed', 'true')
  })

  it('updates per-user device access overrides', async () => {
    const user = setupUser()
    await renderApp({ path: `/app/admin/users/${testIds.alexUser}` })

    const select = await screen.findByRole(
      'combobox',
      { name: /access override for .*hall.*sensor/i },
      { timeout: 10000 },
    )
    expect(select).toHaveValue('ViewOnly')

    await user.selectOptions(select, 'Hidden')

    await waitFor(() => {
      expect(select).toHaveValue('Hidden')
    })
  })

  it('redirects the integrations base to OIDC and adds an oidc provider', async () => {
    const user = setupUser()
    await renderApp({ path: '/app/admin/integrations' })

    expect(await screen.findByText(/oidc federation/i)).toBeInTheDocument()

    expect(await screen.findByText('Configured (not checked)')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /add provider/i }))

    const providerNameInput = screen.getAllByLabelText(/^name$/i).at(-1)
    const providerIssuerInput = screen.getAllByLabelText(/^issuer$/i).at(-1)
    const providerAuthorizationInput = screen.getAllByLabelText(/authorization endpoint/i).at(-1)
    const providerTokenInput = screen.getAllByLabelText(/token endpoint/i).at(-1)
    const providerClientIdInput = screen.getAllByLabelText(/^client id$/i).at(-1)
    const providerClientSecretInput = screen.getAllByLabelText(/client secret/i).at(-1)

    expect(providerNameInput).toBeDefined()
    expect(providerIssuerInput).toBeDefined()
    expect(providerAuthorizationInput).toBeDefined()
    expect(providerTokenInput).toBeDefined()
    expect(providerClientIdInput).toBeDefined()
    expect(providerClientSecretInput).toBeDefined()

    const fill = async (input: HTMLElement, value: string) => {
      await user.click(input)
      await user.paste(value)
    }
    await fill(providerNameInput!, 'Authelia')
    await fill(providerIssuerInput!, 'https://auth.example.com')
    await fill(providerAuthorizationInput!, 'https://auth.example.com/authorize')
    await fill(providerTokenInput!, 'https://auth.example.com/token')
    await fill(providerClientIdInput!, 'authelia-web')
    await fill(providerClientSecretInput!, 'super-secret')
    await user.click(screen.getByRole('button', { name: /save oidc settings \(2 providers\)/i }))

    await waitFor(() => {
      expect(screen.getByDisplayValue('Authelia')).toBeInTheDocument()
      expect(screen.getByDisplayValue('https://auth.example.com')).toBeInTheDocument()
    })
  })
})
