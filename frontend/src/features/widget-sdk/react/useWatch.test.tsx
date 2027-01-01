import { act, screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { buildUser } from '../../../test/fixtures'
import { signInWith } from '../../../test/widgetWatch'
import { useAuthStore } from '../../auth/authStore'
import type { ServedHost } from '../host/widgetHost'
import { RemovedTargetReportContext, type RemovedTarget } from './removedTargetReport'
import { useWatch } from './useWatch'
import { WidgetHostContext } from './WidgetHostContext'

const id = '00000000-0000-4000-8000-000000000077'

function detail(name: string) {
  return {
    id,
    sourceId: 'source',
    deviceType: 'Light',
    friendlyName: name,
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: null,
    canonicalState: {},
    isControllable: true,
    state: null,
    capabilities: [],
    recentCommands: [],
    unmappedProperties: [],
  }
}

const requests: string[] = []
const record = ({ request }: { request: Request }) => requests.push(request.url)

afterEach(() => {
  server.events.removeListener('request:start', record)
  requests.length = 0
})

function Name({ deviceId }: { deviceId: string | null }) {
  const device = useWatch(deviceId === null ? null : { kind: 'device', id: deviceId })
  return <p>{device.status === 'ready' ? device.value.name : device.status}</p>
}

describe('useWatch', () => {
  it('is loading for no reference and asks for nothing', () => {
    server.events.on('request:start', record)
    const watch = vi.fn()

    render(
      <WidgetHostContext.Provider value={{ watch, act: vi.fn() } as unknown as ServedHost}>
        <Name deviceId={null} />
      </WidgetHostContext.Provider>,
    )

    expect(screen.getByText('loading')).toBeInTheDocument()
    expect(watch).not.toHaveBeenCalled()
    expect(requests).toEqual([])
  })

  it('watches again for the user who signs in while the widget stays', async () => {
    let name = 'Lamp of the first user'
    server.use(http.get('/api/devices/bulk', () => HttpResponse.json([detail(name)])))
    signInWith()
    render(<Name deviceId={id} />)
    expect(await screen.findByText('Lamp of the first user')).toBeInTheDocument()

    name = 'Lamp of the second user'
    act(() => useAuthStore.getState().setAuthenticated({ ...buildUser(), id: 'second-user' }))

    expect(await screen.findByText('Lamp of the second user')).toBeInTheDocument()
  })

  it('reports a removed device to the slot and withdraws the report with the widget', async () => {
    server.use(http.get('/api/devices/bulk', () => HttpResponse.json([])))
    const withdraw = vi.fn()
    const report = vi.fn<(target: RemovedTarget) => () => void>(() => withdraw)
    const view = render(
      <RemovedTargetReportContext.Provider value={report}>
        <Name deviceId={id} />
      </RemovedTargetReportContext.Provider>,
    )

    await waitFor(() => expect(report).toHaveBeenCalledWith({ kind: 'device', targetId: id }))
    view.unmount()

    expect(withdraw).toHaveBeenCalledOnce()
  })
})
