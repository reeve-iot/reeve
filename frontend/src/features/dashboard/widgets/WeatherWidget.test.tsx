import { act, screen } from '@testing-library/react'
import { vi, describe, it, expect, beforeEach, afterEach } from 'vitest'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import type { WeatherWidget as WeatherWidgetType } from '../types'
import { WeatherWidget } from './WeatherWidget'

describe('WeatherWidget', () => {
  const widget: WeatherWidgetType = {
    id: 'test-weather',
    type: 'weather',
    label: null,
    latitude: 52.2297,
    longitude: 21.0122,
    units: 'metric',
  }

  beforeEach(() => {
    global.fetch = vi.fn().mockResolvedValueOnce({
      ok: true,
      json: async () => ({
        current: {
          temperature_2m: 20,
          weather_code: 1,
          wind_speed_10m: 5,
          relative_humidity_2m: 60,
        },
        daily: {
          weather_code: [1, 2, 3, 45, 51],
          temperature_2m_max: [25, 24, 22, 20, 18],
          temperature_2m_min: [15, 14, 13, 12, 11],
        },
      }),
    })
  })

  afterEach(() => {
    vi.useRealTimers()
    vi.clearAllMocks()
    queryClient.clear()
  })

  it('renders weather data', async () => {
    render(<WeatherWidget widget={widget} />)

    expect(await screen.findByText(/20°C/)).toBeInTheDocument()
    expect(screen.getByText(/5-day forecast/i)).toBeInTheDocument()
  })

  it('shows loading state initially', () => {
    render(<WeatherWidget widget={widget} />)

    expect(screen.getByRole('progressbar')).toBeInTheDocument()
  })

  it('shows error when fetch fails', async () => {
    global.fetch = vi.fn().mockResolvedValue({
      ok: false,
    })

    render(<WeatherWidget widget={widget} />)

    expect(await screen.findByText(/Failed to load weather data/i, {}, { timeout: 3000 })).toBeInTheDocument()
  })

  it('converts temperature to imperial units', async () => {
    const imperialWidget: WeatherWidgetType = {
      ...widget,
      units: 'imperial',
    }

    global.fetch = vi.fn().mockResolvedValueOnce({
      ok: true,
      json: async () => ({
        current: {
          temperature_2m: 20,
          weather_code: 1,
          wind_speed_10m: 5,
          relative_humidity_2m: 60,
        },
        daily: {
          weather_code: [1, 2, 3, 45, 51],
          temperature_2m_max: [25, 24, 22, 20, 18],
          temperature_2m_min: [15, 14, 13, 12, 11],
        },
      }),
    })

    render(<WeatherWidget widget={imperialWidget} />)

    expect(await screen.findByText(/68°F/)).toBeInTheDocument()
  })

  const forecast = (weatherCode: number) => ({
    ok: true,
    json: async () => ({
      current: {
        temperature_2m: 20,
        weather_code: weatherCode,
        wind_speed_10m: 5,
        relative_humidity_2m: 60,
      },
      daily: {
        weather_code: [1, 2, 3, 45, 51, 61],
        temperature_2m_max: [25, 24, 22, 20, 18, 16],
        temperature_2m_min: [15, 14, 13, 12, 11, 10],
      },
    }),
  })

  const advance = (milliseconds: number) => act(() => vi.advanceTimersByTimeAsync(milliseconds))

  it.each([
    [0, 'Clear'],
    [1, 'Mainly clear'],
    [2, 'Partly cloudy'],
    [3, 'Overcast'],
    [45, 'Foggy'],
    [51, 'Drizzle'],
    [61, 'Rainy'],
    [71, 'Snowy'],
    [95, 'Thunderstorm'],
    [42, 'Unknown'],
  ])('describes weather code %i as %s', async (code, description) => {
    global.fetch = vi.fn().mockResolvedValue(forecast(code))

    render(<WeatherWidget widget={widget} />)

    expect(await screen.findByText(description)).toBeInTheDocument()
  })

  it('shows the current conditions and five forecast days named from today', async () => {
    vi.useFakeTimers({ now: new Date('2027-01-01T12:00:00Z') })
    global.fetch = vi.fn().mockResolvedValue(forecast(1))

    render(<WeatherWidget widget={widget} />)
    await advance(0)

    expect(screen.getByText(/^Humidity: 60\s% \| Wind: 5 km\/h$/)).toBeInTheDocument()
    expect(screen.getAllByText(/^(Sun|Mon|Tue|Wed|Thu|Fri|Sat)$/).map((day) => day.textContent)).toEqual([
      'Fri',
      'Sat',
      'Sun',
      'Mon',
      'Tue',
    ])
    expect(screen.getByText('25° / 15°')).toBeInTheDocument()
    expect(screen.queryByText('16° / 10°')).not.toBeInTheDocument()
    expect(screen.getByText('Data by Open-Meteo (free, non-commercial)')).toBeInTheDocument()
  })

  it('shows wind and forecast in imperial units', async () => {
    global.fetch = vi.fn().mockResolvedValue(forecast(1))

    render(<WeatherWidget widget={{ ...widget, units: 'imperial' }} />)

    expect(await screen.findByText(/Wind: 3 mph$/)).toBeInTheDocument()
    expect(screen.getByText('77° / 59°')).toBeInTheDocument()
  })

  it('asks Open-Meteo for the configured place', async () => {
    const fetchMock = vi.fn().mockResolvedValue(forecast(1))
    global.fetch = fetchMock

    render(<WeatherWidget widget={widget} />)
    await screen.findByText('Mainly clear')

    const url = new URL(String(fetchMock.mock.calls[0][0]))
    expect(`${url.origin}${url.pathname}`).toBe('https://api.open-meteo.com/v1/forecast')
    expect(Object.fromEntries(url.searchParams)).toEqual({
      latitude: '52.2297',
      longitude: '21.0122',
      current: 'temperature_2m,weather_code,wind_speed_10m,relative_humidity_2m',
      daily: 'temperature_2m_max,temperature_2m_min,weather_code',
    })
  })

  it('reads again every ten minutes, once for two widgets of one place', async () => {
    vi.useFakeTimers()
    const fetchMock = vi.fn().mockResolvedValue(forecast(1))
    global.fetch = fetchMock

    render(
      <>
        <WeatherWidget widget={widget} />
        <WeatherWidget widget={{ ...widget, id: 'second' }} />
      </>,
    )
    await advance(0)
    expect(fetchMock).toHaveBeenCalledTimes(1)

    await advance(10 * 60 * 1000 - 1)
    expect(fetchMock).toHaveBeenCalledTimes(1)

    await advance(1)
    expect(fetchMock).toHaveBeenCalledTimes(2)
  })

  it('does not ask again for a widget added while the answer is fresh', async () => {
    vi.useFakeTimers()
    const fetchMock = vi.fn().mockResolvedValue(forecast(1))
    global.fetch = fetchMock

    render(<WeatherWidget widget={widget} />)
    await advance(9 * 60 * 1000)
    render(<WeatherWidget widget={{ ...widget, id: 'second' }} />)
    await advance(0)

    expect(screen.getAllByText('Mainly clear')).toHaveLength(2)
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })
})
