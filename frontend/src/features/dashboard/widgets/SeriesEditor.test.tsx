import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { setupUser } from '../../../test/userEvent'
import { server } from '../../../test/server'
import { render } from '../../../test/render'
import { queryClient } from '../../../lib/queryClient'
import { SeriesEditor } from './SeriesEditor'
import type { ChartSeriesConfig } from '../types'

const FIRST = '11111111-1111-4111-8111-111111111111'
const SECOND = '22222222-2222-4222-8222-222222222222'

const properties = [
  { deviceId: FIRST, deviceFriendlyName: 'Thermostat', metricName: 'temperature', displayName: 'Temperature', unit: 'celsius', role: null },
  { deviceId: FIRST, deviceFriendlyName: 'Thermostat', metricName: 'humidity', displayName: 'Humidity', unit: 'percent', role: null },
  { deviceId: SECOND, deviceFriendlyName: 'Thermostat', metricName: 'temperature', displayName: 'Temperature', unit: 'celsius', role: null },
]

describe('SeriesEditor device picker', () => {
  it('lists two devices with the same name as two options and picks the one that was clicked', async () => {
    queryClient.clear()
    server.use(http.get('*/api/analytics/properties', () => HttpResponse.json(properties)))
    const onChange = vi.fn()
    const series: ChartSeriesConfig[] = [{ id: 's1', deviceId: '', metricName: '', color: null }]
    const user = setupUser()
    render(<SeriesEditor series={series} showColor={false} onChange={onChange} />)

    await user.click(screen.getByLabelText('Device'))
    const listbox = await screen.findByRole('listbox')
    await waitFor(() => expect(within(listbox).getAllByRole('option')).toHaveLength(2))
    await user.click(within(listbox).getAllByRole('option')[1]!)

    expect(onChange).toHaveBeenCalledWith([{ id: 's1', deviceId: SECOND, metricName: '', color: null }])
  })
})
