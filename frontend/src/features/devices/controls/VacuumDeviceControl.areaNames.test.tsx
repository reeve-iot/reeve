import { useState } from 'react'
import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import { VacuumDeviceControl } from './VacuumDeviceControl'
import type { TypedVacuumDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CanonicalCapabilityStateValue,
  type CapabilityAvailability,
} from '../../../contracts/capabilityAvailability'
import { resetAuthStore, useAuthStore } from '../../auth/authStore'
import { render } from '../../../test/render'
import { buildUser } from '../../../test/fixtures'
import { server } from '../../../test/server'
import { DeviceCommandTargetProvider } from '../DeviceCommandTargetProvider'

const Areas = ['Area 11001', 'Area 11002', 'Kitchen']

const selectedAreasCap: CapabilityAvailability = {
  key: 'vacuum.selectedAreas',
  kind: CapabilityKind.TokenSet,
  controllable: true,
  label: 'Selected areas',
  allowedTokens: Areas,
}

interface AreaLabelRequest {
  areaId: string
  label: string | null
}

function serveAreaLabels(deviceId: string, stored: Record<string, string> = {}) {
  const reads: number[] = []
  const writes: AreaLabelRequest[] = []
  server.use(
    http.get(`/api/devices/${deviceId}/area-labels`, () => {
      reads.push(reads.length)
      return HttpResponse.json({ labels: { ...stored } })
    }),
    http.put(`/api/devices/${deviceId}/area-labels`, async ({ request }) => {
      const body = (await request.json()) as AreaLabelRequest
      writes.push(body)
      if (body.label === null) delete stored[body.areaId]
      else stored[body.areaId] = body.label
      return HttpResponse.json({ labels: { ...stored } })
    }),
  )
  return { reads, writes }
}

function serveCommands() {
  const sent: { values: Record<string, unknown>[] }[] = []
  server.use(
    http.post('/api/devices/:id/canonical-commands', async ({ request, params }) => {
      sent.push((await request.json()) as { values: Record<string, unknown>[] })
      return HttpResponse.json({
        commandLogId: '11111111-1111-4111-8111-111111111111',
        deviceId: String(params.id),
        commandName: 'canonical.command',
        status: 'Accepted',
        failureReason: null,
        createdAtUtc: '2026-09-03T21:00:00Z',
        completedAtUtc: null,
      })
    }),
  )
  return sent
}

function signIn(permissions?: string[]) {
  useAuthStore.setState({ status: 'authenticated', user: buildUser(permissions) })
}

afterEach(() => resetAuthStore())

describe('VacuumDeviceControl: naming an area in place', () => {
  it('offers an administrator a pencil beside every area, named by what it shows now', async () => {
    signIn()
    serveAreaLabels('test-vacuum')
    render(<VacuumDeviceControl device={vacuum()} canControl />)

    expect(await screen.findAllByTestId('area-rename-button')).toHaveLength(3)
    expect(screen.getByRole('button', { name: 'Rename Unnamed area 1' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Rename Kitchen' })).toBeInTheDocument()
  })

  it('shows the name with no way to rename it to someone who may not manage devices', async () => {
    signIn(['devices.view', 'devices.control'])
    serveAreaLabels('test-vacuum', { 'Area 11001': 'Nursery' })
    render(<VacuumDeviceControl device={vacuum()} canControl />)

    expect(await screen.findByText('Nursery')).toBeInTheDocument()
    expect(screen.queryByTestId('area-rename-button')).toBeNull()
  })

  it('names an unnamed area, shows the name at once, and still sends the device token', async () => {
    signIn()
    const { writes } = serveAreaLabels('test-vacuum')
    const sent = serveCommands()
    const user = setupUser()
    render(<VacuumDeviceControl device={vacuum()} canControl />)

    await user.click(await screen.findByRole('button', { name: 'Rename Unnamed area 1' }))
    expect(screen.getByLabelText('Area name')).toHaveValue('')
    await user.type(screen.getByLabelText('Area name'), 'Nursery')
    await user.click(screen.getByRole('button', { name: 'Save name' }))

    await waitFor(() => expect(screen.getByText('Nursery')).toBeInTheDocument())
    expect(writes).toEqual([{ areaId: 'Area 11001', label: 'Nursery' }])
    expect(screen.getByText('Unnamed area 2')).toBeInTheDocument()

    await user.click(screen.getByText('Nursery'))
    await waitFor(() => expect(sent).toHaveLength(1))
    expect(sent[0].values[0]).toMatchObject({ tokensValue: ['Area 11001'] })
  })

  it('opens a given name seeded, and clearing it goes back to what the device reports', async () => {
    signIn()
    const { writes } = serveAreaLabels('test-vacuum', { 'Area 11001': 'Nursery' })
    const user = setupUser()
    render(<VacuumDeviceControl device={vacuum()} canControl />)

    await user.click(await screen.findByRole('button', { name: 'Rename Nursery' }))
    expect(screen.getByLabelText('Area name')).toHaveValue('Nursery')
    await user.clear(screen.getByLabelText('Area name'))
    await user.click(screen.getByRole('button', { name: 'Save name' }))

    await waitFor(() => expect(writes).toEqual([{ areaId: 'Area 11001', label: null }]))
    expect(await screen.findByText('Unnamed area 1')).toBeInTheDocument()
  })

  it('on the physical page names the area on the logical device it belongs to', async () => {
    signIn()
    const { reads, writes } = serveAreaLabels('logical-1')
    const user = setupUser()
    render(
      <DeviceCommandTargetProvider layer="physical" logicalDeviceId="logical-1" critical={null}>
        <VacuumDeviceControl device={vacuum()} canControl />
      </DeviceCommandTargetProvider>,
    )

    await user.click(await screen.findByRole('button', { name: 'Rename Kitchen' }))
    await user.type(screen.getByLabelText('Area name'), 'Galley')
    await user.click(screen.getByRole('button', { name: 'Save name' }))

    expect(await screen.findByText('Galley')).toBeInTheDocument()
    expect(writes).toEqual([{ areaId: 'Kitchen', label: 'Galley' }])
    expect(reads.length).toBeGreaterThan(0)
  })

  it('keeps the name the device reports when the names cannot be read', async () => {
    signIn()
    server.use(http.get('/api/devices/test-vacuum/area-labels', () => new HttpResponse(null, { status: 500 })))
    render(<VacuumDeviceControl device={vacuum()} canControl />)

    expect(await screen.findByText('Kitchen')).toBeInTheDocument()
    expect(screen.getByText('Unnamed area 1')).toBeInTheDocument()
  })

  it('refuses to save an unchanged name', async () => {
    signIn()
    serveAreaLabels('test-vacuum')
    const user = setupUser()
    render(<VacuumDeviceControl device={vacuum()} canControl />)

    await user.click(await screen.findByRole('button', { name: 'Rename Unnamed area 1' }))

    expect(screen.getByRole('button', { name: 'Save name' })).toBeDisabled()
  })

  it('reads no names for a vacuum that lists no areas', async () => {
    signIn()
    const { reads } = serveAreaLabels('test-vacuum')
    render(<VacuumDeviceControl device={vacuum({ areas: false })} canControl />)

    expect(await screen.findByTestId('vacuum-cmd-start')).toBeInTheDocument()
    expect(reads).toHaveLength(0)
  })
})

const withGone = () => vacuum({ reported: ['Gone', 'Gone 2'] })

describe('VacuumDeviceControl: an area the device no longer offers', () => {
  it('offers a pencil that only clears the name, and none to an area with no name', async () => {
    signIn()
    const { writes } = serveAreaLabels('test-vacuum', { Gone: 'Old den' })
    const user = setupUser()
    render(<VacuumDeviceControl device={withGone()} canControl />)

    await screen.findByRole('button', { name: 'Clear the name of Old den' })
    expect(screen.getAllByTestId('area-rename-button')).toHaveLength(4)
    await user.click(screen.getByRole('button', { name: 'Clear the name of Old den' }))
    expect(screen.getByLabelText('Area name')).toBeDisabled()
    await user.click(screen.getByRole('button', { name: 'Clear name' }))

    await waitFor(() => expect(writes).toEqual([{ areaId: 'Gone', label: null }]))
  })

  it('under "Edit names" clears the name it has and leaves an unnamed one alone', async () => {
    signIn()
    const { writes } = serveAreaLabels('test-vacuum', { Gone: 'Old den' })
    const user = setupUser()
    render(<VacuumDeviceControl device={withGone()} canControl areaNameEditing="edit-mode" />)

    await user.click(await screen.findByRole('button', { name: 'Edit names' }))
    expect(screen.getByText('Gone 2').closest('button')).toBeDisabled()
    await user.click(screen.getByRole('button', { name: 'Clear the name of Old den' }))
    await user.click(screen.getByRole('button', { name: 'Clear name' }))

    await waitFor(() => expect(writes).toEqual([{ areaId: 'Gone', label: null }]))
  })

  it('closes the rename dialog when the area leaves the list under it', async () => {
    signIn()
    serveAreaLabels('test-vacuum')
    function Harness() {
      const [dropped, setDropped] = useState(false)
      return (
        <>
          <button type="button" onClick={() => setDropped(true)}>
            Drop Kitchen
          </button>
          <VacuumDeviceControl device={vacuum({ offered: dropped ? Areas.slice(0, 2) : Areas })} canControl />
        </>
      )
    }
    const user = setupUser()
    render(<Harness />)

    await user.click(await screen.findByRole('button', { name: 'Rename Kitchen' }))
    expect(screen.getByLabelText('Area name')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Drop Kitchen', hidden: true }))

    await waitFor(() => expect(screen.queryByLabelText('Area name')).toBeNull())
  })
})

describe('VacuumDeviceControl: naming areas through "Edit names"', () => {
  it('shows no pencil, and one "Edit names" action that makes a press on an area rename it', async () => {
    signIn()
    const { writes } = serveAreaLabels('test-vacuum')
    const sent = serveCommands()
    const user = setupUser()
    render(<VacuumDeviceControl device={vacuum()} canControl areaNameEditing="edit-mode" />)

    await user.click(await screen.findByRole('button', { name: 'Edit names' }))
    expect(screen.queryByTestId('area-rename-button')).toBeNull()
    await user.click(screen.getByRole('button', { name: 'Rename Kitchen' }))
    await user.type(screen.getByLabelText('Area name'), 'Galley')
    await user.click(screen.getByRole('button', { name: 'Save name' }))

    expect(await screen.findByText('Galley')).toBeInTheDocument()
    expect(writes).toEqual([{ areaId: 'Kitchen', label: 'Galley' }])
    expect(sent).toHaveLength(0)
  })

  it('goes back to choosing areas once the names are done', async () => {
    signIn()
    serveAreaLabels('test-vacuum')
    const sent = serveCommands()
    const user = setupUser()
    render(<VacuumDeviceControl device={vacuum()} canControl areaNameEditing="edit-mode" />)

    await user.click(await screen.findByRole('button', { name: 'Edit names' }))
    await user.click(screen.getByRole('button', { name: 'Done' }))
    await user.click(screen.getByText('Kitchen'))

    await waitFor(() => expect(sent).toHaveLength(1))
    expect(sent[0].values[0]).toMatchObject({ tokensValue: ['Kitchen'] })
  })

  it('offers no way to edit names to someone who may not manage devices', async () => {
    signIn(['devices.view', 'devices.control'])
    serveAreaLabels('test-vacuum')
    render(<VacuumDeviceControl device={vacuum()} canControl areaNameEditing="edit-mode" />)

    expect(await screen.findByText('Kitchen')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Edit names' })).toBeNull()
  })
})

function vacuum({
  areas = true,
  offered = Areas,
  reported = [],
}: { areas?: boolean; offered?: string[]; reported?: string[] } = {}): TypedVacuumDevice {
  const canonicalState: Record<string, CanonicalCapabilityStateValue> = {
    'vacuum.activity': { kind: CapabilityKind.Enum, text: 'docked' },
    ...(areas ? { 'vacuum.selectedAreas': { kind: CapabilityKind.TokenSet, tokens: reported } } : {}),
  }
  return {
    id: 'test-vacuum',
    deviceType: 'Vacuum',
    sourceId: 'src-1',
    friendlyName: 'Dreame X50',
    availability: 'Online',
    roomId: null,
    roomName: null,
    capturedAtUtc: '2026-09-03T21:00:00Z',
    lastSeenAtUtc: '2026-09-03T21:00:00Z',
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: { deviceId: 'test-vacuum', canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    unmappedProperties: [],
    availabilityDescriptor: {
      deviceType: 'Vacuum',
      capabilities: [
        { key: 'vacuum.activity', kind: CapabilityKind.Enum, controllable: false, label: 'Activity', allowedTokens: ['docked', 'cleaning'] },
        ...(areas ? [{ ...selectedAreasCap, allowedTokens: offered }] : []),
      ],
    },
    canonicalState,
  }
}
