import { act, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { theme } from '../../lib/theme'
import { leafletMockState, resetLeafletMockState } from '../../test/leafletMockState'
import { LocationPicker } from './LocationPicker'

function renderPicker(ui: React.ReactElement) {
  return render(<ThemeProvider theme={theme}>{ui}</ThemeProvider>)
}

function simulateMapClick(lat: number, lng: number) {
  if (!leafletMockState.lastClick) throw new Error('map click handler was not registered')
  act(() => leafletMockState.lastClick!({ latlng: { lat, lng } }))
}

function simulateMarkerDrag(lat: number, lng: number) {
  const handlers = leafletMockState.lastMarkerEventHandlers
  if (!handlers?.dragend) throw new Error('marker dragend handler was not registered')
  act(() => handlers.dragend({ target: { getLatLng: () => ({ lat, lng }) } } as never))
}

beforeEach(() => {
  resetLeafletMockState()
})

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('LocationPicker', () => {
  it('renders the map and no marker when the value has no coordinates', () => {
    renderPicker(<LocationPicker value={{ latitude: null, longitude: null }} onChange={vi.fn()} />)

    expect(screen.getByTestId('location-picker-map')).toBeInTheDocument()
    expect(screen.getByTestId('map-container')).toBeInTheDocument()
    expect(screen.queryByTestId('map-marker')).not.toBeInTheDocument()
  })

  it('renders a draggable marker at the provided coordinates', () => {
    renderPicker(
      <LocationPicker value={{ latitude: 50.0614, longitude: 19.9366 }} onChange={vi.fn()} />,
    )

    const marker = screen.getByTestId('map-marker')
    expect(marker.getAttribute('data-lat')).toBe('50.0614')
    expect(marker.getAttribute('data-lng')).toBe('19.9366')
    expect(marker.getAttribute('data-draggable')).toBe('true')
  })

  it('offers no way to move the marker or place a new one when read only', () => {
    const onChange = vi.fn()
    renderPicker(
      <LocationPicker value={{ latitude: 50.0614, longitude: 19.9366 }} onChange={onChange} readOnly />,
    )

    expect(screen.getByTestId('map-marker').getAttribute('data-draggable')).toBe('false')
    expect(leafletMockState.lastClick).toBeFalsy()
    expect(onChange).not.toHaveBeenCalled()
  })

  it('emits rounded coordinates when the map is clicked', () => {
    const onChange = vi.fn()
    renderPicker(<LocationPicker value={{ latitude: null, longitude: null }} onChange={onChange} />)

    simulateMapClick(51.123456789, 17.987654321)

    expect(onChange).toHaveBeenCalledWith({ latitude: 51.123457, longitude: 17.987654 })
  })

  it('emits the new position when the marker is dragged', () => {
    const onChange = vi.fn()
    renderPicker(<LocationPicker value={{ latitude: 50, longitude: 19 }} onChange={onChange} />)

    simulateMarkerDrag(52.52, 13.405)

    expect(onChange).toHaveBeenCalledWith({ latitude: 52.52, longitude: 13.405 })
  })

  it('draws a radius circle only when showRadius and a positive radius are given', () => {
    const { rerender } = renderPicker(
      <LocationPicker
        value={{ latitude: 50, longitude: 19 }}
        onChange={vi.fn()}
        showRadius
        radiusMeters={150}
      />,
    )

    const circle = screen.getByTestId('map-circle')
    expect(circle.getAttribute('data-radius')).toBe('150')
    expect(circle.getAttribute('data-lat')).toBe('50')

    rerender(
      <ThemeProvider theme={theme}>
        <LocationPicker value={{ latitude: 50, longitude: 19 }} onChange={vi.fn()} radiusMeters={150} />
      </ThemeProvider>,
    )
    expect(screen.queryByTestId('map-circle')).not.toBeInTheDocument()

    rerender(
      <ThemeProvider theme={theme}>
        <LocationPicker value={{ latitude: 50, longitude: 19 }} onChange={vi.fn()} showRadius radiusMeters={0} />
      </ThemeProvider>,
    )
    expect(screen.queryByTestId('map-circle')).not.toBeInTheDocument()
  })

  it('hides the search box when disableSearch is set', () => {
    renderPicker(
      <LocationPicker value={{ latitude: null, longitude: null }} onChange={vi.fn()} disableSearch />,
    )
    expect(screen.queryByRole('combobox')).not.toBeInTheDocument()
  })

  it('selecting a search result emits its coordinates', async () => {
    vi.useFakeTimers()
    vi.stubGlobal(
      'fetch',
      vi.fn().mockResolvedValue({
        ok: true,
        json: async () => [{ lat: '50.0614', lon: '19.9366', display_name: 'Kraków, Poland' }],
      } as unknown as Response),
    )
    const onChange = vi.fn()
    renderPicker(<LocationPicker value={{ latitude: null, longitude: null }} onChange={onChange} />)

    const input = screen.getByRole('combobox') as HTMLInputElement
    act(() => {
      fireEvent.focus(input)
      fireEvent.change(input, { target: { value: 'Kra' } })
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(600)
    })

    act(() => {
      fireEvent.click(screen.getByText('Kraków, Poland'))
    })

    expect(onChange).toHaveBeenCalledWith({ latitude: 50.0614, longitude: 19.9366 })
  })

  it('surfaces an unavailable-search hint when the geocoder errors', async () => {
    vi.useFakeTimers()
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: false, status: 429 } as unknown as Response))
    renderPicker(<LocationPicker value={{ latitude: null, longitude: null }} onChange={vi.fn()} />)

    const input = screen.getByRole('combobox') as HTMLInputElement
    act(() => {
      fireEvent.focus(input)
      fireEvent.change(input, { target: { value: 'Kra' } })
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(600)
    })

    expect(screen.getByText(/Address search is unavailable/i)).toBeInTheDocument()
  })
})
