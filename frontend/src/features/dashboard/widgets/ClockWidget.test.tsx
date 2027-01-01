import { act, screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { ClockWidget } from './ClockWidget'
import type { ClockWidget as ClockWidgetType } from '../types'

function home(timeZoneId: string) {
  return {
    id: 'cccccccc-3333-4333-8333-cccccccccccc',
    name: 'Home',
    latitude: 0,
    longitude: 0,
    radiusMeters: 100,
    timeZoneId,
    createdAtUtc: '2026-01-01T00:00:00Z',
  }
}

function serveHome(timeZoneId: string) {
  const asked = { count: 0 }
  server.use(
    http.get('/api/home', () => {
      asked.count += 1
      return HttpResponse.json(home(timeZoneId))
    }),
  )
  return asked
}

describe('ClockWidget', () => {
  const widget: ClockWidgetType = { id: 'widget-1', type: 'clock', label: 'Clock', format: 'digital', timezone: null }

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-04-08T14:00:00Z'))
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('shows the home time zone and names it when the widget names none', async () => {
    serveHome('America/New_York')

    render(<ClockWidget widget={widget} />)

    await waitFor(() => expect(screen.getByText('10:00:00')).toBeVisible())
    expect(screen.getByText('Home time · America/New_York')).toBeInTheDocument()
  })

  it('shows the time zone chosen on the widget instead of the home one, without asking for the home', async () => {
    const asked = serveHome('America/New_York')

    render(<ClockWidget widget={{ ...widget, timezone: 'Asia/Tokyo' }} />)

    expect(await screen.findByText('23:00:00')).toBeVisible()
    expect(screen.getByText('Asia/Tokyo')).toBeInTheDocument()
    expect(asked.count).toBe(0)
  })

  it('shows midnight in the home time zone as 00', async () => {
    vi.setSystemTime(new Date('2026-04-08T04:00:00Z'))
    serveHome('America/New_York')

    render(<ClockWidget widget={widget} />)

    await waitFor(() => expect(screen.getByText('00:00:00')).toBeVisible())
  })

  it('shows no time until it knows the home time zone', async () => {
    let answer!: () => void
    const answered = new Promise<void>((resolve) => { answer = resolve })
    server.use(
      http.get('/api/home', async () => {
        await answered
        return HttpResponse.json(home('America/New_York'))
      }),
    )

    render(<ClockWidget widget={widget} />)

    expect(screen.getByText("This browser's time")).not.toBeVisible()
    answer()
    await waitFor(() => expect(screen.getByText('10:00:00')).toBeVisible())
  })

  it('uses the home time zone when the widget names one that does not exist', async () => {
    serveHome('Europe/Warsaw')

    render(<ClockWidget widget={{ ...widget, timezone: 'Mars/Olympus' }} />)

    await waitFor(() => expect(screen.getByText('16:00:00')).toBeVisible())
    expect(screen.getByText('Home time · Europe/Warsaw')).toBeInTheDocument()
  })

  it("says it shows this browser's time when the home cannot be read", async () => {
    server.use(http.get('/api/home', () => HttpResponse.json({ status: 500 }, { status: 500 })))

    render(<ClockWidget widget={widget} />)

    await waitFor(() => expect(screen.getByText("This browser's time")).toBeVisible())
  })

  it('sets the analog hands in the home time zone', async () => {
    serveHome('America/New_York')

    render(<ClockWidget widget={{ ...widget, format: 'analog' }} />)

    const face = await screen.findByRole('img', { name: '10:00:00, Home time · America/New_York' })
    expect(face).toBeVisible()
    expect(face.querySelector('line[stroke-width="3"]')).toHaveAttribute('transform', 'rotate(300 50 50)')
  })
})

describe('ClockWidget ticking', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-04-08T14:00:00Z'))
  })

  afterEach(() => vi.useRealTimers())

  it('moves on every second', () => {
    render(<ClockWidget widget={{ id: 'widget-1', type: 'clock', label: null, format: 'digital', timezone: 'Asia/Tokyo' }} />)
    expect(screen.getByText('23:00:00')).toBeInTheDocument()

    act(() => {
      vi.advanceTimersByTime(1000)
    })

    expect(screen.getByText('23:00:01')).toBeInTheDocument()
  })
})
