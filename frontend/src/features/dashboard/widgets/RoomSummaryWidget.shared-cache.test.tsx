import { screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { testIds } from '../../../test/fixtures'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { DevicePicker } from '../components/DevicePicker'
import type { RoomSummaryWidget as RoomSummaryWidgetType } from '../types'
import { RoomSummaryWidget } from './RoomSummaryWidget'

const roomWidget = (id: string, roomId: string): RoomSummaryWidgetType => ({ id, type: 'room', label: null, roomId })

describe('device list shared by every dashboard reader', () => {
  let listRequests = 0
  const countListRequests = ({ request }: { request: Request }) => {
    if (request.method === 'GET' && new URL(request.url).pathname === '/api/devices') listRequests += 1
  }

  beforeEach(() => {
    listRequests = 0
    server.events.on('request:start', countListRequests)
  })

  afterEach(() => {
    server.events.removeListener('request:start', countListRequests)
  })

  it('fetches the list once for several room widgets and a device picker', async () => {
    render(
      <>
        <RoomSummaryWidget widget={roomWidget('kitchen', testIds.kitchenRoom)} />
        <RoomSummaryWidget widget={roomWidget('hall', testIds.hallRoom)} />
        <RoomSummaryWidget widget={roomWidget('empty', 'no-such-room')} />
        <DevicePicker label="Device" value="" onChange={() => {}} />
      </>,
    )

    expect(await screen.findByText(/Kitchen Light/i)).toBeInTheDocument()
    await waitFor(() => expect(screen.queryAllByRole('progressbar')).toHaveLength(0))
    expect(screen.getByText(/This room was deleted/)).toBeInTheDocument()
    expect(listRequests).toBe(1)
  })

  it('shows a realtime patch of the shared list without refetching', async () => {
    render(<RoomSummaryWidget widget={roomWidget('kitchen', testIds.kitchenRoom)} />)
    expect(await screen.findByText(/Kitchen Light/i)).toBeInTheDocument()

    queryClient.setQueryData<TypedDeviceSummary[]>(queryKeys.typedDevices, (current) =>
      current?.map((device) =>
        device.id === testIds.kitchenLight ? { ...device, friendlyName: 'Pantry Pendant' } : device,
      ),
    )

    expect(await screen.findByText(/Pantry Pendant/i)).toBeInTheDocument()
    expect(listRequests).toBe(1)
  })
})
