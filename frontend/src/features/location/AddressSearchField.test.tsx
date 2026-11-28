import { act, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { theme } from '../../lib/theme'
import { AddressSearchField } from './AddressSearchField'

function renderField(ui: React.ReactElement) {
  return render(<ThemeProvider theme={theme}>{ui}</ThemeProvider>)
}

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('AddressSearchField', () => {
  it('calls onSelect with the geocoded result when a suggestion is chosen', async () => {
    vi.useFakeTimers()
    vi.stubGlobal(
      'fetch',
      vi.fn().mockResolvedValue({
        ok: true,
        json: async () => [{ lat: '50.0614', lon: '19.9366', display_name: 'Kraków, Poland' }],
      } as unknown as Response),
    )
    const onSelect = vi.fn()
    renderField(<AddressSearchField onSelect={onSelect} />)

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

    expect(onSelect).toHaveBeenCalledWith({
      displayName: 'Kraków, Poland',
      latitude: 50.0614,
      longitude: 19.9366,
    })
  })

  it('surfaces an unavailable-search hint when the geocoder errors', async () => {
    vi.useFakeTimers()
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: false, status: 429 } as unknown as Response))
    renderField(<AddressSearchField onSelect={vi.fn()} />)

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

  it('does not geocode while disabled', async () => {
    vi.useFakeTimers()
    const fetchMock = vi.fn()
    vi.stubGlobal('fetch', fetchMock)
    renderField(<AddressSearchField onSelect={vi.fn()} disabled />)

    const input = screen.getByRole('combobox') as HTMLInputElement
    expect(input).toBeDisabled()

    await act(async () => {
      await vi.advanceTimersByTimeAsync(600)
    })
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('uses the provided label so it reads the same as the home-address search', () => {
    renderField(<AddressSearchField onSelect={vi.fn()} />)
    expect(screen.getByLabelText('Search for an address or place')).toBeInTheDocument()
  })
})
