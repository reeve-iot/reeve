import { act, screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { CanonicalDeviceType, canonicalToggle, CapabilityKind } from '../../../contracts/capabilityAvailability'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { settleQueries } from '../../../test/settle'
import { setupUser } from '../../../test/userEvent'
import { queryClient } from '../../../lib/queryClient'
import type { DeviceWidget as DeviceWidgetType } from '../../dashboard/types'
import { DeviceWidget } from '../../dashboard/widgets/DeviceWidget'
import type { DeviceCommandTarget } from '../../devices/commandTarget'
import { useCriticalConfirmationStore } from '../../devices/critical/criticalConfirmation'
import { CriticalCommandDeclinedError } from '../../devices/critical/criticalCommandDeclined'
import { DevicePanel } from './DevicePanel'
import { useWatch } from './useWatch'

const handed = vi.hoisted(() => ({ target: null as unknown }))

vi.mock('../../devices/DeviceControlPanel', async (importActual) => {
  const actual = await importActual<typeof import('../../devices/DeviceControlPanel')>()
  return {
    DeviceControlPanel: (props: Parameters<typeof actual.DeviceControlPanel>[0]) => {
      handed.target = props.commandTarget
      return <actual.DeviceControlPanel {...props} />
    },
  }
})

const id = '00000000-0000-4000-8000-000000000042'

const backend = {
  type: 'Light',
  key: 'light.isOn',
  critical: true,
  unmapped: [] as unknown[],
  dimmable: false,
  controllable: true,
  commands: [] as { path: string; body: unknown }[],
  reads: 0,
  failing: false,
}

let dialogs = 0
let stopCounting = () => {}

function detail() {
  const lock = backend.type === 'Lock'
  return {
    id,
    sourceId: 'source',
    deviceType: backend.type,
    friendlyName: 'Hall device',
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: { deviceId: id, canView: true, canControl: backend.controllable, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: {
      deviceType: backend.type,
      capabilities: [
        {
          key: backend.key,
          kind: lock ? CapabilityKind.Enum : CapabilityKind.Toggle,
          controllable: true,
          label: 'Power',
          isCritical: backend.critical,
          ...(lock ? { allowedTokens: ['locked', 'unlocked'] } : {}),
        },
        ...(backend.dimmable
          ? [{ key: 'light.brightness', kind: CapabilityKind.Number, controllable: true, label: 'Brightness', min: 0, max: 254 }]
          : []),
      ],
    },
    canonicalState: {
      [backend.key]: lock
        ? { kind: CapabilityKind.Enum, text: 'locked' }
        : { kind: CapabilityKind.Toggle, toggle: false },
    },
    isControllable: true,
    state: null,
    capabilities: [],
    recentCommands: [],
    unmappedProperties: backend.unmapped,
  }
}

beforeEach(() => {
  Object.assign(backend, { type: 'Light', key: 'light.isOn', critical: true, unmapped: [], dimmable: false, controllable: true, commands: [], reads: 0, failing: false })
  handed.target = null
  dialogs = 0
  const seen = new Set<unknown>()
  stopCounting = useCriticalConfirmationStore.subscribe((state) => {
    for (const entry of state.queue) {
      if (seen.has(entry)) continue
      seen.add(entry)
      dialogs += 1
    }
  })
  const command = async (request: Request, path: string) => {
    backend.commands.push({ path, body: await request.json() })
    if (backend.failing) return new HttpResponse(null, { status: 500 })
    return HttpResponse.json({
      commandLogId: '00000000-0000-4000-8000-000000000500',
      deviceId: id,
      commandName: 'canonical',
      status: 'Pending',
      failureReason: null,
      createdAtUtc: '2026-05-21T10:00:00Z',
      completedAtUtc: null,
    })
  }
  server.use(
    http.get('/api/devices/bulk', () => {
      backend.reads += 1
      return HttpResponse.json([detail()])
    }),
    http.post('/api/devices/:id/canonical-commands', ({ request }) => command(request, 'typed')),
    http.post('/api/devices/:id/canonical-commands/by-value', ({ request }) => command(request, 'byValue')),
    http.post('/api/devices/:id/raw-properties', ({ request }) => command(request, 'raw')),
  )
})

afterEach(() => {
  stopCounting()
})

const widget = (hiddenCapabilities: string[] = []): DeviceWidgetType => ({
  id: 'w',
  type: 'device',
  deviceId: id,
  label: 'Hall',
  hiddenCapabilities,
})

const toggle = () => screen.findByTestId('device-toggle-input')

async function answer(button: 'Send' | 'Cancel') {
  await setupUser().click(await screen.findByRole('button', { name: button }))
  await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
}

describe('the device widget sends through the host', () => {
  it('asks once for a critical command and sends one request after yes', async () => {
    render(<DeviceWidget widget={widget()} />)

    await setupUser().click(await toggle())
    await answer('Send')
    await settleQueries(queryClient)

    expect(dialogs).toBe(1)
    expect(backend.commands).toEqual([
      {
        path: 'typed',
        body: { deviceType: CanonicalDeviceType.Light, values: [canonicalToggle('light.isOn', true)] },
      },
    ])
  })

  it('sends nothing after a decline and shows the reported state again', async () => {
    render(<DeviceWidget widget={widget()} />)

    await setupUser().click(await toggle())
    await answer('Cancel')
    await settleQueries(queryClient)

    expect(dialogs).toBe(1)
    expect(backend.commands).toEqual([])
    expect(await toggle()).not.toBeChecked()
  })

  it('asks nothing for a command that is not critical and reads the device again', async () => {
    backend.critical = false
    render(<DeviceWidget widget={widget()} />)
    await toggle()
    const readsBefore = backend.reads

    await setupUser().click(await toggle())
    await waitFor(() => expect(backend.reads).toBeGreaterThan(readsBefore))
    await settleQueries(queryClient)

    expect(dialogs).toBe(0)
    expect(backend.commands).toHaveLength(1)
  })

  it('shows the reported state again after a failed command', async () => {
    backend.critical = false
    backend.failing = true
    render(<DeviceWidget widget={widget()} />)

    await setupUser().click(await toggle())
    await waitFor(() => expect(backend.commands).toHaveLength(1))
    await settleQueries(queryClient)

    expect(await toggle()).not.toBeChecked()
    expect(dialogs).toBe(0)
  })

  it('asks once for a critical capability that the widget hides', async () => {
    backend.type = 'Lock'
    backend.key = 'lock.lockState'
    render(<DeviceWidget widget={widget(['lockState'])} />)

    await setupUser().click(await screen.findByRole('button', { name: 'Unlock' }))
    await answer('Send')
    await settleQueries(queryClient)

    expect(dialogs).toBe(1)
    expect(backend.commands.map((command) => command.path)).toEqual(['typed'])
  })

  it.each([
    { hidden: [], shown: 1 },
    { hidden: ['brightness'], shown: 0 },
    { hidden: ['light.brightness'], shown: 0 },
  ])('shows $shown brightness sliders with $hidden hidden', async ({ hidden, shown }) => {
    backend.dimmable = true
    render(<DeviceWidget widget={widget(hidden)} />)

    await toggle()

    expect(screen.queryAllByTestId('brightness-slider')).toHaveLength(shown)
  })
})

describe('what the device widget shows', () => {
  it('spins until the device is read', async () => {
    render(<DeviceWidget widget={widget()} />)

    expect(screen.getByRole('progressbar')).toBeInTheDocument()
    await toggle()
    expect(screen.queryByRole('progressbar')).not.toBeInTheDocument()
  })

  it('names the device it could not read', async () => {
    server.use(http.get('/api/devices/bulk', () => new HttpResponse(null, { status: 403 })))

    render(<DeviceWidget widget={widget()} />)

    expect(await screen.findByText('Error loading device', undefined, { timeout: 5000 })).toBeInTheDocument()
    expect(screen.getByText(`ID: ${id}`)).toBeInTheDocument()
  })

  it('offers no control to a viewer who may not control the device', async () => {
    backend.controllable = false

    render(<DeviceWidget widget={widget()} />)

    expect(await toggle()).toBeDisabled()
  })
})

function Panel() {
  const device = useWatch({ kind: 'device', id })
  return device.status === 'ready' ? <DevicePanel view={device.value} showExtraInfo /> : null
}

function target(): DeviceCommandTarget {
  return handed.target as DeviceCommandTarget
}

describe('the other command forms of the panel', () => {
  it('sends a raw property of the unmapped panel without a dialog', async () => {
    backend.unmapped = [
      {
        key: 'child_lock',
        displayName: 'Child lock',
        valueType: 'Boolean',
        currentValue: false,
        allowedValues: null,
        minValue: null,
        maxValue: null,
        isReadOnly: false,
        unit: null,
        description: null,
      },
    ]
    render(<Panel />)
    const user = setupUser()

    await user.click(await screen.findByText('Advanced / Unmapped properties (1)'))
    await user.click(await screen.findByLabelText('OFF'))
    await waitFor(() => expect(backend.commands).toHaveLength(1))
    await settleQueries(queryClient)

    expect(dialogs).toBe(0)
    expect(backend.commands).toEqual([{ path: 'raw', body: { properties: { child_lock: true } } }])
  })

  it.each(['Send', 'Cancel'] as const)('confirms a command by value once, answered with %s', async (button) => {
    render(<Panel />)
    await toggle()

    let outcome: Promise<unknown> = Promise.resolve()
    act(() => {
      outcome = target()
        .sendCanonicalCommandByValue(id, { values: { 'light.isOn': true } })
        .catch((error: unknown) => error)
    })
    await answer(button)
    const result = await outcome
    await settleQueries(queryClient)

    expect(dialogs).toBe(1)
    expect(backend.commands.map((command) => command.path)).toEqual(button === 'Send' ? ['byValue'] : [])
    expect(result instanceof CriticalCommandDeclinedError).toBe(button === 'Cancel')
  })
})

