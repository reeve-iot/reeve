import { act, screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { buildUser } from '../../test/fixtures'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { setupUser } from '../../test/userEvent'
import { useAuthStore } from '../auth/authStore'
import { MissedNotifications } from './MissedNotifications'
import { notificationCursorKey, readNotificationCursor } from './notificationCursor'

const DEVICE = '6f4d2b10-0000-4000-8000-000000000001'
const user = buildUser()

function message(id: number, extra: Record<string, unknown> = {}) {
  return { id, title: `Title ${id}`, message: `Message ${id}`, level: 'info', createdAtUtc: `2025-08-31T10:0${id}:00Z`, ...extra }
}

function serve(...stored: ReturnType<typeof message>[]) {
  const asked: (string | null)[] = []
  server.use(http.get('/api/notifications', ({ request }) => {
    const after = new URL(request.url).searchParams.get('after')
    asked.push(after)
    return HttpResponse.json({
      items: after === null ? [] : stored.filter((item) => item.id > Number(after)),
      latestId: stored.at(-1)?.id ?? 0,
    })
  }))
  return asked
}

function serveFailure(status: number) {
  let answered = 0
  server.use(http.get('/api/notifications', () => {
    answered += 1
    return new HttpResponse(null, { status })
  }))
  return () => answered
}

const startFrom = (latestId: number) =>
  window.localStorage.setItem(notificationCursorKey(user.id), JSON.stringify({ latestId, seenIds: [] }))
const cursorIs = (latestId: number) =>
  waitFor(() => expect(readNotificationCursor(user.id).latestId).toBe(latestId))
const reconnect = () => act(() => { window.dispatchEvent(new CustomEvent('reeve:realtime-reconnected')) })
const live = (id?: number) => act(() => {
  window.dispatchEvent(new CustomEvent('reeve:notification', {
    detail: { title: 'Live', message: 'Live', level: 'info', timestamp: '2025-08-31T10:00:00Z', id },
  }))
})
const mount = () => render(<MissedNotifications liveToastShown={false} />)

describe('MissedNotifications', () => {
  beforeEach(() => {
    useAuthStore.setState({ status: 'authenticated', user })
  })

  it('shows nothing on the first run and remembers where it starts', async () => {
    const asked = serve(message(1), message(2))
    mount()

    await cursorIs(2)
    expect(asked).toEqual([null])
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('shows a message missed while offline once, with the time it was sent', async () => {
    const interaction = setupUser()
    startFrom(1)
    serve(message(1))
    mount()
    await cursorIs(1)

    const asked = serve(message(1), message(2, { cameraMedia: { deviceId: DEVICE, eventId: 'e1', kind: 'Snapshot' } }))
    reconnect()

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Title 2: Message 2')
    expect(within(alert).getByText(/^Aug 31, 2025/)).toHaveAttribute('dateTime', '2025-08-31T10:02:00.000Z')
    expect(within(alert).getByTestId('camera-event-snapshot')).toBeInTheDocument()

    await interaction.click(within(alert).getByRole('button', { name: 'Close' }))
    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
    reconnect()
    await waitFor(() => expect(asked).toEqual(['1', '2']))
    await cursorIs(2)
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('does not repeat a message that was seen live', async () => {
    startFrom(1)
    serve(message(1))
    mount()
    await cursorIs(1)

    live(2)
    live()
    serve(message(1), message(2), message(3))
    reconnect()

    expect(await screen.findByRole('alert')).toHaveTextContent('Title 3: Message 3')
  })

  it.each([500, 404])('loses nothing and says nothing when the fetch answers %i', async (status) => {
    startFrom(1)
    const answered = serveFailure(status)
    mount()
    await waitFor(() => expect(answered()).toBe(1))

    serve(message(1), message(2))
    reconnect()

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Title 2: Message 2')
    expect(screen.getAllByRole('alert')).toHaveLength(1)
  })

  it('lists several missed messages newest first, across reconnects', async () => {
    const interaction = setupUser()
    startFrom(1)
    serve(message(1), message(2), message(3, { cameraMedia: { deviceId: DEVICE, eventId: 'e1', kind: 'Snapshot' } }))
    mount()
    expect(await screen.findByText('You missed 2 messages')).toBeInTheDocument()

    serve(message(4))
    reconnect()
    expect(await screen.findByText('You missed 3 messages')).toBeInTheDocument()
    await interaction.click(screen.getByRole('button', { name: 'Show' }))

    const dialog = await screen.findByRole('dialog', { name: 'Messages you missed' })
    const items = within(dialog).getAllByRole('listitem')
    expect(items.map((item) => within(item).getByRole('heading').textContent)).toEqual(['Title 4', 'Title 3', 'Title 2'])
    expect(items[1]).toHaveTextContent('Message 3')
    expect(within(items[1]).getByText(/^Aug 31, 2025/)).toBeInTheDocument()
    expect(within(items[1]).getByTestId('camera-event-snapshot')).toBeInTheDocument()

    await interaction.click(within(dialog).getByRole('button', { name: 'Close' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('keeps the place of each user apart', async () => {
    const other = { ...user, id: '12121212-1212-4212-8212-121212121212' }
    startFrom(5)
    const asked = serve(message(6))
    useAuthStore.setState({ user: other })
    mount()

    await waitFor(() => expect(readNotificationCursor(other.id).latestId).toBe(6))
    expect(asked).toEqual([null])
    expect(readNotificationCursor(user.id).latestId).toBe(5)
  })
})
