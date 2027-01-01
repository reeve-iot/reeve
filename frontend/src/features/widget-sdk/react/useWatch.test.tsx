import { StrictMode, type ReactNode } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClientProvider } from '@tanstack/react-query'
import { act, render as renderBare, screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { settleQueries } from '../../../test/settle'
import { buildUser } from '../../../test/fixtures'
import { observerCount, signInWith } from '../../../test/widgetWatch'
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

function Providers({ children }: { children: ReactNode }) {
  return <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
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

  it('has a cached device on screen the first time the browser could paint', async () => {
    queryClient.setQueryData(queryKeys.typedDevice(id), detail('Cached lamp'))
    const container = document.body.appendChild(document.createElement('div'))
    const painted: string[] = []
    const observer = new MutationObserver(() => painted.push(container.textContent ?? ''))
    observer.observe(container, { childList: true, subtree: true, characterData: true })
    vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', false)
    const root = createRoot(container)

    try {
      root.render(
        <Providers>
          <Name deviceId={id} />
        </Providers>,
      )
      await vi.waitFor(() => expect(container).toHaveTextContent('Cached lamp'))

      expect(painted).toEqual(['Cached lamp'])
    } finally {
      observer.disconnect()
      root.unmount()
      container.remove()
      vi.unstubAllGlobals()
    }
  })

  it.each([
    { next: '00000000-0000-4000-8000-000000000078', case: 'another device' },
    { next: null, case: 'no reference' },
  ])('never shows the previous device for $case', async ({ next }) => {
    queryClient.setQueryData(queryKeys.typedDevice(id), detail('Cached lamp'))
    server.use(http.get('/api/devices/bulk', () => new Promise<never>(() => {})))
    const shown: string[] = []
    function Recorded({ deviceId }: { deviceId: string | null }) {
      const device = useWatch(deviceId === null ? null : { kind: 'device', id: deviceId })
      const text = device.status === 'ready' ? device.value.name : device.status
      shown.push(`${deviceId} ${text}`)
      return <p>{text}</p>
    }
    const view = renderBare(<Recorded deviceId={id} />, { wrapper: Providers })
    expect(screen.getByText('Cached lamp')).toBeInTheDocument()
    shown.length = 0

    view.rerender(<Recorded deviceId={next} />)

    expect(screen.getByText('loading')).toBeInTheDocument()
    expect(new Set(shown)).toEqual(new Set([`${next} loading`]))
  })

  it('reads the device once under StrictMode and stops watching on unmount', async () => {
    let reads = 0
    server.use(
      http.get('/api/devices/bulk', () => {
        reads += 1
        return HttpResponse.json([detail('Lamp')])
      }),
    )

    const view = render(
      <StrictMode>
        <Name deviceId={id} />
      </StrictMode>,
    )
    expect(await screen.findByText('Lamp')).toBeInTheDocument()
    await settleQueries(queryClient)

    expect(reads).toBe(1)
    expect(observerCount(queryKeys.typedDevice(id))).toBe(1)
    view.unmount()
    expect(observerCount(queryKeys.typedDevice(id))).toBe(0)
  })
})
