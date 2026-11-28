import { screen } from '@testing-library/react'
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
})
