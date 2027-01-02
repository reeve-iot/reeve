import { screen } from '@testing-library/react'
import { seedDevice, seedDevices } from '../../../test/devices'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  CanonicalDeviceType,
  canonicalToggle,
  CapabilityKind,
} from '../../../contracts/capabilityAvailability'
import { beginNewSessionGeneration, queryClient, tearDownSessionState } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { setupUser } from '../../../test/userEvent'
import { useCommandFailureStore } from '../../devices/commandFailures'
import { resolveDeviceCommandTarget } from '../../devices/commandTarget'
import { CriticalCommandDeclinedError } from '../../devices/critical/criticalCommandDeclined'
import { answerCriticalConfirmation, useCriticalConfirmationStore } from '../../devices/critical/criticalConfirmation'
import { deviceQueryOptions } from '../../devices/joinedDeviceRead'
import { widgetHostFor } from './widgetHost'

function guid(index: number): string {
  return `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`
}

const plain = guid(1)
const critical = guid(2)
const otherCritical = guid(3)
const scene = guid(900)

function detail(id: string) {
  return {
    id,
    sourceId: 'source',
    deviceType: 'Switch',
    friendlyName: `Device ${id.slice(-1)}`,
    availability: 'Online',
    freshness: 'fresh',
    effectiveAccess: { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: {
      deviceType: 'Switch',
      capabilities: [
        {
          key: 'switch.isOn',
          kind: CapabilityKind.Toggle,
          controllable: true,
          label: 'Power',
          isCritical: id !== plain,
        },
      ],
    },
    isControllable: true,
    state: null,
    capabilities: [],
    recentCommands: [],
    unmappedProperties: [],
  }
}

function response(deviceId: string) {
  return {
    commandLogId: guid(500),
    deviceId,
    commandName: 'canonical',
    status: 'Pending',
    failureReason: null,
    createdAtUtc: '2026-05-21T10:00:00Z',
    completedAtUtc: null,
  }
}

const sceneResult = { dispatchedActionCount: 1, skippedActions: [] }

const backend = {
  commands: [] as { id: string; path: string; body: unknown }[],
  reads: [] as string[][],
  activations: 0,
  failing: new Set<string>(),
  unreadable: false,
  sceneFailing: false,
}

let dialogs = 0
let stopCounting = () => {}

beforeEach(() => {
  backend.commands = []
  backend.reads = []
  backend.activations = 0
  backend.failing = new Set()
  backend.unreadable = false
  backend.sceneFailing = false
  dialogs = 0
  const seen = new Set<unknown>()
  stopCounting = useCriticalConfirmationStore.subscribe((state) => {
    for (const entry of state.queue) {
      if (seen.has(entry)) continue
      seen.add(entry)
      dialogs += 1
    }
  })
  const command = async (request: Request, id: string, path: string) => {
    backend.commands.push({ id, path, body: await request.json() })
    return backend.failing.has(id) ? new HttpResponse(null, { status: 500 }) : HttpResponse.json(response(id))
  }
  server.use(
    http.get('/api/devices/bulk', ({ request }) => {
      const ids = new URL(request.url).searchParams.getAll('ids')
      backend.reads.push(ids)
      if (backend.unreadable) return new HttpResponse(null, { status: 500 })
      return HttpResponse.json(ids.map(detail))
    }),
    http.post('/api/devices/:id/canonical-commands', ({ request, params }) =>
      command(request, params.id as string, 'typed'),
    ),
    http.post('/api/devices/:id/canonical-commands/by-value', ({ request, params }) =>
      command(request, params.id as string, 'byValue'),
    ),
    http.post('/api/devices/:id/raw-properties', ({ request, params }) => command(request, params.id as string, 'raw')),
    http.post('/api/scenes/:id/activate', () => {
      backend.activations += 1
      return backend.sceneFailing ? new HttpResponse(null, { status: 500 }) : HttpResponse.json(sceneResult)
    }),
  )
  render(<></>)
})

afterEach(() => {
  stopCounting()
})

const host = () => widgetHostFor(queryClient)

const values = [canonicalToggle('switch.isOn', true)]

const typed = (deviceId: string) =>
  ({ kind: 'deviceCommand', deviceId, form: 'typed', deviceType: CanonicalDeviceType.Switch, values }) as const

const byValue = (deviceId: string) =>
  ({ kind: 'deviceCommand', deviceId, form: 'byValue', values: { 'switch.isOn': true } }) as const

const batch = (...ids: string[]) =>
  ({
    kind: 'deviceCommands',
    commands: ids.map((deviceId) => ({ deviceId, deviceType: CanonicalDeviceType.Switch, values })),
  }) as const

async function answer(button: 'Send' | 'Cancel') {
  await setupUser().click(await screen.findByRole('button', { name: button }))
}

function outcome<T>(promise: Promise<T>) {
  return promise.then(
    (value) => ({ value, error: null }),
    (error: unknown) => ({ value: null, error }),
  )
}

describe('a single device command', () => {
  it.each([
    ['typed', typed],
    ['byValue', byValue],
  ] as const)('asks once for a critical %s command and sends one request', async (path, action) => {
    const sent = host().act(action(critical))
    await answer('Send')

    await expect(sent).resolves.toEqual(response(critical))
    expect(dialogs).toBe(1)
    expect(backend.commands.map((command) => [command.id, command.path])).toEqual([[critical, path]])
  })

  it('sends nothing when the confirmation is declined and rejects with the decline itself', async () => {
    const sent = outcome(host().act(typed(critical)))
    await answer('Cancel')

    expect((await sent).error).toBeInstanceOf(CriticalCommandDeclinedError)
    expect(dialogs).toBe(1)
    expect(backend.commands).toEqual([])
  })

  it('asks nothing for a command that is not critical', async () => {
    await host().act(typed(plain))

    expect(dialogs).toBe(0)
    expect(backend.commands).toHaveLength(1)
  })

  it.each([
    ['typed', typed],
    ['byValue', byValue],
  ] as const)('treats everything as critical on an unreadable device (%s)', async (_path, action) => {
    backend.unreadable = true

    const sent = outcome(host().act(action(plain)))
    await answer('Cancel')

    expect((await sent).error).toBeInstanceOf(CriticalCommandDeclinedError)
    expect(dialogs).toBe(1)
    expect(backend.commands).toEqual([])
  })

  it('sends raw properties without a dialog and without reading the device', async () => {
    await host().act({ kind: 'deviceCommand', deviceId: critical, form: 'raw', properties: { state: 'ON' } })

    expect(dialogs).toBe(0)
    expect(backend.reads).toEqual([])
    expect(backend.commands).toEqual([{ id: critical, path: 'raw', body: { properties: { state: 'ON' } } }])
  })

  it('rejects with the error of the request and counts the failure', async () => {
    backend.failing.add(plain)
    const before = useCommandFailureStore.getState().failures

    const { error } = await outcome(host().act(typed(plain)))

    expect(error).toMatchObject({ name: 'ApiError', status: 500 })
    expect(useCommandFailureStore.getState().failures).toBe(before + 1)
  })
})

describe('where the criticality of a device comes from', () => {
  const cachedDetail = (id: string, isCritical: boolean) => {
    const device = detail(id)
    device.availabilityDescriptor.capabilities[0].isCritical = isCritical
    return device
  }

  it('uses a cached entry the list filled', async () => {
    seedDevices(queryClient, [cachedDetail(plain, true)])

    const sent = outcome(host().act(typed(plain)))
    await answer('Cancel')
    await sent

    expect(dialogs).toBe(1)
    expect(backend.reads).toEqual([])
  })

  it('lets a cached list entry with a descriptor answer that nothing is critical', async () => {
    seedDevices(queryClient, [cachedDetail(critical, false)])

    await host().act(typed(critical))

    expect(dialogs).toBe(0)
    expect(backend.reads).toEqual([])
  })

  it.each([
    ['a single command', typed(critical)],
    ['a batch', batch(critical)],
  ])('reads the detail for %s when the cached list entry carries no descriptor', async (_name, action) => {
    seedDevices(queryClient, [{ ...detail(critical), availabilityDescriptor: null }])

    const sent = outcome(host().act(action))
    await answer('Cancel')

    expect((await sent).error).toBeInstanceOf(CriticalCommandDeclinedError)
    expect(dialogs).toBe(1)
    expect(backend.reads).toEqual([[critical]])
    expect(backend.commands).toEqual([])
  })

  it.each([
    ['a single read', () => seedDevice(queryClient, { ...detail(critical), availabilityDescriptor: detail(plain).availabilityDescriptor })],
    ['the list', () => seedDevices(queryClient, [{ ...detail(critical), availabilityDescriptor: detail(plain).availabilityDescriptor }])],
  ])('reads an invalidated entry filled by %s again and asks when the capability became critical', async (_name, seed) => {
    seed()
    await queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, refetchType: 'none' })

    const sent = outcome(host().act(typed(critical)))
    await answer('Cancel')

    expect((await sent).error).toBeInstanceOf(CriticalCommandDeclinedError)
    expect(backend.reads).toEqual([[critical]])
    expect(backend.commands).toEqual([])
  })

  it('sends from an invalidated entry without waiting for the read already under way', async () => {
    seedDevice(queryClient, detail(plain))
    await queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, refetchType: 'none' })
    server.use(
      http.get('/api/devices/bulk', ({ request }) => {
        backend.reads.push(new URL(request.url).searchParams.getAll('ids'))
        return new Promise<never>(() => {})
      }),
    )
    void queryClient.query(deviceQueryOptions(plain)).catch(() => {})
    await vi.waitFor(() => expect(backend.reads).toEqual([[plain]]))

    await host().act(typed(plain))

    expect(backend.commands.map((command) => command.id)).toEqual([plain])
    expect(backend.reads).toEqual([[plain]])
    await queryClient.cancelQueries()
  })

  it('asks when no cached entry carries a descriptor and the device cannot be read', async () => {
    const undescribed = { ...detail(plain), availabilityDescriptor: null }
    seedDevice(queryClient, undescribed)
    await queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, refetchType: 'none' })
    backend.unreadable = true

    const sent = outcome(host().act(typed(plain)))
    await answer('Cancel')

    expect((await sent).error).toBeInstanceOf(CriticalCommandDeclinedError)
    expect(backend.commands).toEqual([])
  })
})

describe('a batch of commands', () => {
  it('asks once for two critical devices and then sends every command', async () => {
    const sent = host().act(batch(critical, plain, otherCritical))

    expect(await screen.findByText('Device 2')).toBeInTheDocument()
    expect(screen.getByText('Device 3')).toBeInTheDocument()
    expect(screen.queryByText('Device 1')).not.toBeInTheDocument()
    await answer('Send')
    await sent

    expect(dialogs).toBe(1)
    expect(backend.reads).toHaveLength(1)
    expect(backend.commands.map((command) => command.id).sort()).toEqual([plain, critical, otherCritical])
  })

  it('sends none of the commands when declined', async () => {
    const sent = outcome(host().act(batch(plain, critical)))
    await answer('Cancel')

    expect((await sent).error).toBeInstanceOf(CriticalCommandDeclinedError)
    expect(backend.commands).toEqual([])
  })

  it('sends all and then names how many failed', async () => {
    backend.failing.add(plain)
    const sent = outcome(host().act(batch(plain, critical, otherCritical)))
    await answer('Send')

    expect((await sent).error).toEqual(new Error('1 of 3 commands failed'))
    expect(backend.commands).toHaveLength(3)
  })
})

describe('a scene', () => {
  it('is activated without a dialog and answers with the response', async () => {
    await expect(host().act({ kind: 'activateScene', sceneId: scene })).resolves.toEqual(sceneResult)

    expect(dialogs).toBe(0)
    expect(backend.activations).toBe(1)
  })
})

describe('what is marked stale afterwards', () => {
  const seed = () => {
    queryClient.setQueryData(queryKeys.typedDevices, [detail(plain)])
    queryClient.setQueryData(queryKeys.typedDevice(plain), detail(plain))
    queryClient.setQueryData(queryKeys.scenes, [])
    queryClient.setQueryData(queryKeys.rooms, [])
  }

  const invalidated = () =>
    queryClient
      .getQueryCache()
      .getAll()
      .filter((query) => query.state.isInvalidated)
      .map((query) => query.queryKey)

  it.each([
    ['a command', typed(plain)],
    ['a batch', batch(plain)],
    ['a scene', { kind: 'activateScene', sceneId: scene } as const],
  ])('is only the device list after %s, and it is not read again', async (_name, action) => {
    seed()
    const listReads = vi.fn()
    server.use(
      http.get('/api/devices', () => {
        listReads()
        return HttpResponse.json([])
      }),
    )
    const stop = host().watch({ kind: 'roomDevices', roomId: guid(700) }, () => {})

    await host().act(action)

    expect(invalidated()).toEqual([queryKeys.typedDevices])
    expect(listReads).not.toHaveBeenCalled()
    stop()
  })

  it('is the device list also after a failed scene', async () => {
    seed()
    backend.sceneFailing = true

    await outcome(host().act({ kind: 'activateScene', sceneId: scene }))

    expect(invalidated()).toEqual([queryKeys.typedDevices])
  })

  it('is nothing in the next session', async () => {
    seed()
    const sent = outcome(host().act(typed(critical)))
    await screen.findByRole('button', { name: 'Send' })

    tearDownSessionState()
    seed()
    await answer('Send')
    await sent

    expect(invalidated()).toEqual([])
  })
})

describe('a command of a login that ends', () => {
  const waiting = () => useCriticalConfirmationStore.getState().queue

  it.each([
    ['a single command', typed(critical)],
    ['a command by value', byValue(critical)],
    ['a batch', batch(critical)],
  ])('declines %s that waits for its confirmation and sends nothing', async (_name, action) => {
    const sent = outcome(host().act(action))
    await screen.findByRole('dialog')

    tearDownSessionState()

    expect(waiting()).toEqual([])
    expect((await sent).error).toBeInstanceOf(CriticalCommandDeclinedError)
    expect(backend.commands).toEqual([])
  })

  it('declines a command that waits on a device page', async () => {
    const scope = { deviceName: 'Device 2', capabilities: 'unknown' } as const
    const target = resolveDeviceCommandTarget('logical', null, scope)
    const sent = outcome(target.sendCanonicalCommand(critical, { deviceType: CanonicalDeviceType.Switch, values }))
    await screen.findByRole('dialog')

    tearDownSessionState()

    expect(waiting()).toEqual([])
    expect((await sent).error).toBeInstanceOf(CriticalCommandDeclinedError)
    expect(backend.commands).toEqual([])
  })

  it.each([
    ['a single command', typed(critical)],
    ['a command that is not critical', typed(plain)],
    ['a batch', batch(critical)],
  ])('asks nothing and sends nothing for %s still reading the critical flags', async (_name, action) => {
    let release = () => {}
    const held = new Promise<void>((resolve) => {
      release = resolve
    })
    server.use(
      http.get('/api/devices/bulk', async ({ request }) => {
        const ids = new URL(request.url).searchParams.getAll('ids')
        backend.reads.push(ids)
        await held
        return HttpResponse.json(ids.map(detail))
      }),
    )
    const sent = outcome(host().act(action))
    await vi.waitFor(() => expect(backend.reads).toHaveLength(1))

    tearDownSessionState()
    release()

    expect((await sent).error).toBeInstanceOf(CriticalCommandDeclinedError)
    expect(dialogs).toBe(0)
    expect(backend.commands).toEqual([])
  })

  it.each([
    ['a single command', typed(critical)],
    ['a batch', batch(critical)],
  ])('sends nothing when %s is confirmed after the login ended', async (_name, action) => {
    const sent = outcome(host().act(action))
    await screen.findByRole('dialog')

    beginNewSessionGeneration()
    answerCriticalConfirmation(true)

    expect((await sent).error).toBeInstanceOf(CriticalCommandDeclinedError)
    expect(backend.commands).toEqual([])
  })
})
