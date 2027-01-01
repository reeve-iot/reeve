import { QueryClientProvider } from '@tanstack/react-query'
import { act, render, screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../../../lib/queryClient'
import { AppThemeProvider } from '../../../../lib/theme-provider'
import { useAuthStore } from '../../../auth/authStore'
import { queryKeys } from '../../../../lib/queryKeys'
import { testIds } from '../../../../test/fixtures'
import { server } from '../../../../test/server'
import { sayHello as postHello } from '../../../../test/widgetFrame'
import { observerCount, signInWith } from '../../../../test/widgetWatch'
import { RemovedTargetReportContext, type RemovedTarget } from '../../../widget-sdk/react/removedTargetReport'
import type { CustomWidget } from '../../types'
import { CustomWidgetRunner } from './CustomWidgetRunner'

const INSTALLATION_ID = 'a3a3a3a3-3333-4333-8333-a3a3a3a3a3a3'

const lamp = testIds.kitchenLight
const outlet = testIds.patioOutlet

let manifest: Record<string, unknown>
let requests: string[]

function detail(id: string) {
  return {
    id,
    sourceId: 'source',
    deviceType: 'Switch',
    friendlyName: 'Lamp',
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: null,
    canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: true } },
    isControllable: true,
    state: null,
    capabilities: [],
    recentCommands: [],
    unmappedProperties: [],
  }
}

beforeEach(() => {
  requests = []
  manifest = {
    id: 'hello-world',
    version: '1.0.0',
    displayName: 'Hello World',
    entry: 'widget.js',
    dataBindings: [{ name: 'mainDevice', type: 'Device', required: true }],
    capabilities: ['realtime'],
    minPlatformVersion: '1.0.0',
  }
  signInWith('devices.view', 'devices.control')
  vi.spyOn(console, 'warn').mockImplementation(() => {})
  server.use(
    http.get(`/api/widgets/installed/${INSTALLATION_ID}/manifest`, () => HttpResponse.json(manifest)),
    http.get(`/api/widgets/installed/${INSTALLATION_ID}/compatibility`, () =>
      HttpResponse.json({ sdkCompatibility: null }),
    ),
    http.get('/api/devices/bulk', () => {
      requests.push('bulk')
      return HttpResponse.json([detail(lamp)])
    }),
    http.post('/api/devices/:id/canonical-commands/by-value', () => {
      requests.push('command')
      return HttpResponse.json({
        commandLogId: testIds.adminUser,
        deviceId: lamp,
        commandName: 'canonical',
        status: 'Pending',
        failureReason: null,
        createdAtUtc: '2026-05-21T10:00:00Z',
        completedAtUtc: null,
      })
    }),
  )
})

afterEach(() => {
  vi.restoreAllMocks()
  localStorage.clear()
})

const boundWidget = (mainDevice: string, config: Record<string, unknown> = { title: 'Kitchen' }): CustomWidget => ({
  id: 'widget-1',
  type: 'custom',
  label: 'Custom Widget',
  installationId: INSTALLATION_ID,
  repositoryId: 'b4b4b4b4-4444-4444-8444-b4b4b4b4b4b4',
  catalogWidgetId: 'hello-world',
  config,
  dataBindings: { mainDevice },
})

function renderRunner(widget: CustomWidget, options: { isDesignMode?: boolean } = {}) {
  const reported: RemovedTarget[] = []
  const report = (target: RemovedTarget) => {
    reported.push(target)
    return () => {
      reported.splice(reported.indexOf(target), 1)
    }
  }
  const tree = (current: CustomWidget) => (
    <RemovedTargetReportContext.Provider value={report}>
      <CustomWidgetRunner widget={current} isDesignMode={options.isDesignMode} />
    </RemovedTargetReportContext.Provider>
  )
  const view = render(tree(widget), {
    wrapper: ({ children }) => (
      <AppThemeProvider>
        <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
      </AppThemeProvider>
    ),
  })
  return { reported, unmount: view.unmount, rerender: (next: CustomWidget) => view.rerender(tree(next)) }
}

async function frameOf() {
  return (await screen.findByTitle('Hello World')) as HTMLIFrameElement
}

function sayHello(iframe: HTMLIFrameElement) {
  let channel!: ReturnType<typeof postHello>
  act(() => {
    channel = postHello(iframe.contentWindow)
  })
  return channel.frame
}

const watch = (n: number, id: string = lamp) => ({ type: 'watch', n, ref: { kind: 'device', id }, key: 'light.isOn' })
const command = (n: number, id: string = lamp) => ({
  type: 'act',
  n,
  action: { kind: 'deviceCommand', deviceId: id, form: 'byValue', values: { 'light.isOn': false } },
})

describe('CustomWidgetRunner on the widget frame', () => {
  it('authorizes a device bound through the bindings and hands it over with the configuration', async () => {
    renderRunner(boundWidget(lamp))

    const frame = sayHello(await frameOf())
    frame.send(watch(1))

    expect(await frame.welcome).toEqual({ type: 'reeve:welcome', sdk: 1, config: { title: 'Kitchen', mainDevice: lamp } })
    expect(await frame.answerTo(1)).toEqual([{ type: 'value', n: 1, value: true }])
  })

  it('denies a bound value that is not a device id, so it never becomes an API path', async () => {
    const steered = '../../plugins/repositories/sync?'
    renderRunner(boundWidget(steered))

    const frame = sayHello(await frameOf())
    frame.send(command(1, steered))

    expect(await frame.answerTo(1)).toMatchObject([{ message: 'Access denied: Device not bound to widget' }])
    expect(requests).toEqual([])
  })

  it.each([
    ['asks for an SDK and not action-execute', { minSdkVersion: '1.20.0', capabilities: ['realtime'] }, 'error', []],
    ['asks for an SDK and action-execute', { minSdkVersion: '1.20.0', capabilities: ['action-execute'] }, 'result', ['command']],
    ['asks for no SDK', { capabilities: [] }, 'result', ['command']],
  ])('lets a widget that %s command as its manifest says', async (_name, declared, answer, sent) => {
    manifest = { ...manifest, ...declared }
    renderRunner(boundWidget(lamp))

    const frame = sayHello(await frameOf())
    frame.send(command(1))

    expect(await frame.answerTo(1)).toMatchObject([{ type: answer }])
    expect(requests.filter((request) => request === 'command')).toEqual(sent)
  })

  it('starts the widget again with the new binding when the binding changes while it runs', async () => {
    const { rerender } = renderRunner(boundWidget(lamp))
    const before = await frameOf()

    rerender(boundWidget(outlet))

    const after = await frameOf()
    expect(after).not.toBe(before)
    expect((await sayHello(after).welcome).config).toEqual({ title: 'Kitchen', mainDevice: outlet })
  })

  it('keeps the running widget and its live updates when it renders again with the same configuration', async () => {
    const { rerender } = renderRunner(boundWidget(lamp))
    const iframe = await frameOf()
    const frame = sayHello(iframe)
    frame.send(watch(1))
    await frame.answerTo(1)

    rerender(boundWidget(lamp))
    queryClient.setQueryData(queryKeys.typedDevice(lamp), (current: ReturnType<typeof detail> | undefined) => ({
      ...current!,
      canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: false } },
    }))

    expect(screen.getByTitle('Hello World')).toBe(iframe)
    await vi.waitFor(() => expect(frame.received).toContainEqual({ type: 'value', n: 1, value: false }))
  })

  it('reads a bound device only once the widget watches it, and releases it on unmount', async () => {
    const { unmount } = renderRunner(boundWidget(lamp))
    const frame = sayHello(await frameOf())
    await frame.settled()
    expect(requests).toEqual([])

    frame.send(watch(1))
    await frame.answerTo(1)
    expect(observerCount(queryKeys.typedDevice(lamp))).toBe(1)
    unmount()

    expect(observerCount(queryKeys.typedDevice(lamp))).toBe(0)
  })

  it.each([
    ['removed', () => HttpResponse.json([]), [{ kind: 'device', targetId: lamp }]],
    ['forbidden', () => HttpResponse.json({}, { status: 403 }), []],
  ])('reports a %s bound device only when it was deleted', async (_name, answer, expected) => {
    server.use(http.get('/api/devices/bulk', answer))
    const { reported } = renderRunner(boundWidget(lamp))
    const frame = sayHello(await frameOf())
    frame.send(watch(1))

    await vi.waitFor(() => expect(queryClient.getQueryState(queryKeys.typedDevice(lamp))?.status).toBe('error'))
    await frame.settled()

    await vi.waitFor(() => expect(reported).toEqual(expected))
  })

  it('forgets what was deleted for one user once another signs in', async () => {
    server.use(http.get('/api/devices/bulk', () => HttpResponse.json([])))
    const { reported } = renderRunner(boundWidget(lamp))
    const frame = sayHello(await frameOf())
    frame.send(watch(1))
    await vi.waitFor(() => expect(reported).toHaveLength(1))

    const before = await frameOf()

    const user = useAuthStore.getState().user!
    act(() => useAuthStore.getState().setAuthenticated({ ...user, id: 'another' }))
    await vi.waitFor(() => expect(screen.getByTitle('Hello World')).not.toBe(before))

    expect(reported).toEqual([])
  })

  it('answers with placeholder data in design mode and reads and sends nothing', async () => {
    renderRunner(boundWidget(lamp), { isDesignMode: true })
    const frame = sayHello(await frameOf())

    frame.send(watch(1))
    frame.send(command(2))
    frame.send({ type: 'query', n: 3, question: { kind: 'history', deviceId: lamp, key: 'sensor.power' } })

    expect(await frame.answerTo(1)).toMatchObject([{ type: 'value', value: expect.any(Boolean) }])
    expect(await frame.answerTo(2)).toEqual([{ type: 'result', n: 2, result: { success: true } }])
    expect(await frame.answerTo(3)).toMatchObject([
      { type: 'result', result: { telemetry: expect.arrayContaining([expect.anything()]) } },
    ])
    expect(requests).toEqual([])
  })

  it.each([
    ['the dashboard', false],
    ['the settings dialog', true],
  ])('shows a version 2 widget in the theme of Reeve on %s', async (_name, isDesignMode) => {
    localStorage.setItem('mui-mode', 'dark')
    manifest = { ...manifest, minPlatformVersion: undefined, minSdkVersion: '1.20.0' }
    renderRunner(boundWidget(lamp), { isDesignMode })
    const iframe = await frameOf()

    const frame = sayHello(iframe)

    expect(await frame.welcome).toMatchObject({ sdk: 2, theme: 'dark' })
    expect(iframe.style.colorScheme).toBe('dark')
  })
})
