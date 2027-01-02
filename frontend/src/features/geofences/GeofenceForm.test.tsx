import { act, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { theme } from '../../lib/theme'
import { GeofenceForm } from './GeofenceForm'

function renderForm(ui: React.ReactElement) {
  return render(<ThemeProvider theme={theme}>{ui}</ThemeProvider>)
}

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('GeofenceForm address search', () => {
  it('fills the center coordinates from a chosen address', async () => {
    vi.useFakeTimers()
    vi.stubGlobal(
      'fetch',
      vi.fn().mockResolvedValue({
        ok: true,
        json: async () => [{ lat: '50.0614', lon: '19.9366', display_name: 'Kraków, Poland' }],
      } as unknown as Response),
    )
    const onDraftChange = vi.fn()
    renderForm(
      <GeofenceForm
        isPending={false}
        onCancel={vi.fn()}
        onSubmit={vi.fn()}
        onDraftChange={onDraftChange}
      />,
    )

    const search = screen.getByRole('combobox') as HTMLInputElement
    act(() => {
      fireEvent.focus(search)
      fireEvent.change(search, { target: { value: 'Kra' } })
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(600)
    })
    act(() => {
      fireEvent.click(screen.getByText('Kraków, Poland'))
    })

    expect(screen.getByRole('textbox', { name: /latitude/i })).toHaveValue('50.061400')
    expect(screen.getByRole('textbox', { name: /longitude/i })).toHaveValue('19.936600')

    expect(onDraftChange).toHaveBeenLastCalledWith(
      expect.objectContaining({ latitude: 50.0614, longitude: 19.9366 }),
    )
  })
})

describe('GeofenceForm while its geofence is read again', () => {
  it('keeps what was typed', () => {
    const geofence = { id: 'g1', name: 'Garage', latitude: 52, longitude: 21, radiusMeters: 100 }
    const form = (shown: typeof geofence) => (
      <ThemeProvider theme={theme}>
        <GeofenceForm geofence={shown as never} isPending={false} onCancel={vi.fn()} onSubmit={vi.fn()} onDraftChange={vi.fn()} />
      </ThemeProvider>
    )
    const view = render(form(geofence))
    const name = screen.getByRole('textbox', { name: /name/i })
    fireEvent.change(name, { target: { value: 'Garden' } })

    view.rerender(form({ ...geofence, name: 'Renamed elsewhere' }))

    expect(name).toHaveValue('Garden')
  })
})
