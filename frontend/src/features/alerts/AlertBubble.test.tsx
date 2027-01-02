import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, wireAlert } from '../../test/systemFixtures'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'
import { changesFrom } from '../../test/changes'

beforeAll(async () => {
  seedViewMode('advanced')
  serveBubble([wireAlert({ severity: 'Error' }), wireAlert({ severity: 'Warning' }), wireAlert({ severity: 'Warning' })])
  await warmUpRoute(
    { path: '/app/dashboard', user: buildUser(OPERATOR, ['Operator']) },
    (wait) => screen.findByRole('button', { name: 'Notifications, 3 new' }, wait),
  )
})

function seedViewMode(mode: 'basic' | 'advanced') {
  useViewModeStore.setState({ mode })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: mode } })),
  )
}

beforeEach(() => {
  seedViewMode('advanced')
})

afterEach(() => {
  resetViewModeStore()
})

function serveBubble(items: Record<string, unknown>[]) {
  server.use(http.get('/api/alerts/bubble', () => HttpResponse.json(alertPage(items))))
}

const OPERATOR = ['integrations.manage']

async function openBell(user: ReturnType<typeof setupUser>) {
  const bell = await screen.findByTestId('alert-bubble')
  await user.click(bell)
  return screen.findByRole('dialog', { name: 'Notifications' })
}

describe('notification bubble', () => {
  it('shows the count of what is new to the user on the bell', async () => {
    serveBubble([wireAlert({ severity: 'Error' }), wireAlert({ severity: 'Warning' }), wireAlert({ severity: 'Warning' })])

    await renderApp({ path: '/app/dashboard', user: buildUser(OPERATOR, ['Operator']) })

    await waitFor(() => expect(screen.getByTestId('alert-bubble-count')).toHaveTextContent('3'))
    expect(screen.getByRole('button', { name: 'Notifications, 3 new' })).toBeInTheDocument()
  })

  it('shows no count when nothing is new, and says so when opened', async () => {
    const user = setupUser()
    serveBubble([])

    await renderApp({ path: '/app/dashboard', user: buildUser(OPERATOR, ['Operator']) })

    const dialog = await openBell(user)
    expect(within(dialog).getByText('Nothing new.')).toBeInTheDocument()
    expect(screen.getByTestId('alert-bubble')).toHaveAccessibleName('Notifications')
  })

  it('lists the new alerts and links to System status', async () => {
    const user = setupUser()
    const alert = wireAlert({ severity: 'Critical', message: 'Provider vault-a is unhealthy.' })
    serveBubble([alert])

    await renderApp({ path: '/app/dashboard', user: buildUser(OPERATOR, ['Operator']) })

    const dialog = await openBell(user)
    expect(await within(dialog).findByTestId(`bubble-item-${alert.id}`)).toHaveTextContent('Provider vault-a is unhealthy.')
    expect(within(dialog).getByRole('link', { name: 'Open System status' })).toHaveAttribute('href', '/app/system')
  })

  it('dismisses an alert for this user only, through the bubble route, and refetches', async () => {
    const user = setupUser()
    const alert = wireAlert({ message: 'Dismiss me.' })
    let dismissed: string | null = null
    server.use(
      http.get('/api/alerts/bubble', () => HttpResponse.json(alertPage(dismissed === null ? [alert] : []))),
      http.post('/api/alerts/:id/bubble-dismiss', ({ params }) => { dismissed = String(params.id); return new HttpResponse(null, { status: 204 }) }),
    )

    await renderApp({ path: '/app/dashboard', user: buildUser(OPERATOR, ['Operator']) })
    const dialog = await openBell(user)
    await user.click(await within(dialog).findByRole('button', { name: 'Dismiss for now' }))

    await waitFor(() => expect(dismissed).toBe(alert.id))
    await changesFrom()('Alert')
    await waitFor(() => expect(screen.queryByTestId(`bubble-item-${alert.id}`)).not.toBeInTheDocument())
  })

  it('asks before silencing for everyone, and silences only when confirmed', async () => {
    const user = setupUser()
    const alert = wireAlert({ message: 'Silence me.' })
    const silenced: string[] = []
    serveBubble([alert])
    server.use(http.post('/api/alerts/:id/silence', ({ params }) => { silenced.push(String(params.id)); return new HttpResponse(null, { status: 204 }) }))

    await renderApp({ path: '/app/dashboard', user: buildUser(OPERATOR, ['Operator']) })
    const dialog = await openBell(user)
    await user.click(await within(dialog).findByRole('button', { name: 'Dismiss forever' }))

    const confirm = await screen.findByRole('dialog', { name: 'Dismiss forever?' })
    expect(confirm).toHaveTextContent('for everyone')
    expect(silenced).toEqual([])
    await user.click(within(confirm).getByRole('button', { name: 'Cancel' }))
    expect(silenced).toEqual([])

    await user.click(await within(await screen.findByRole('dialog', { name: 'Notifications' })).findByRole('button', { name: 'Dismiss forever' }))
    await user.click(within(await screen.findByRole('dialog', { name: 'Dismiss forever?' })).getByRole('button', { name: 'Silence for everyone' }))
    await waitFor(() => expect(silenced).toEqual([alert.id]))
  })

  it('offers Dismiss forever only to a user who may act on the alert', async () => {
    const user = setupUser()
    const alert = wireAlert({ canAct: false })
    serveBubble([alert])

    await renderApp({ path: '/app/dashboard', user: buildUser(OPERATOR, ['Operator']) })

    const dialog = await openBell(user)
    await within(dialog).findByRole('button', { name: 'Dismiss for now' })
    expect(within(dialog).queryByRole('button', { name: 'Dismiss forever' })).not.toBeInTheDocument()
  })

  it('says the notifications could not be loaded instead of saying nothing is new', async () => {
    const user = setupUser()
    server.use(http.get('/api/alerts/bubble', () => HttpResponse.json({ title: 'Boom' }, { status: 500 })))

    await renderApp({ path: '/app/dashboard', user: buildUser(OPERATOR, ['Operator']) })

    const dialog = await openBell(user)
    expect(await within(dialog).findByText('Notifications could not be loaded.')).toBeInTheDocument()
    expect(within(dialog).queryByText('Nothing new.')).not.toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Retry' })).toBeInTheDocument()
  })

  it('is absent in Basic mode', async () => {
    seedViewMode('basic')
    serveBubble([wireAlert()])

    await renderApp({ path: '/app/dashboard', user: buildUser(OPERATOR, ['Operator']) })

    await screen.findByRole('navigation', { name: /primary navigation/i })
    expect(screen.queryByTestId('alert-bubble')).not.toBeInTheDocument()
  })

  it('is absent for a user who may see no box of System status', async () => {
    serveBubble([wireAlert()])

    await renderApp({ path: '/app/dashboard', user: buildUser(['devices.view'], ['Resident']) })

    await screen.findByRole('navigation', { name: /primary navigation/i })
    expect(screen.queryByTestId('alert-bubble')).not.toBeInTheDocument()
  })
})
