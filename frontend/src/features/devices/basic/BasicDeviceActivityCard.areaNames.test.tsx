import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { CapabilityKind, type CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { BasicDeviceActivityCard } from './BasicDeviceActivityCard'

const ID = '11111111-2222-3333-4444-555555555555'
const areas = ['Area 11001', 'Hall', 'Kitchen']

function vacuum(currentAreaDeclared: boolean, withAreaList = true): TypedDeviceSummary {
  const capabilities = [
    ...(withAreaList
      ? [{ key: 'vacuum.selectedAreas', kind: CapabilityKind.TokenSet, controllable: true, label: 'Selected areas', allowedTokens: areas }]
      : []),
    {
      key: 'vacuum.currentArea',
      kind: CapabilityKind.OpenEnum,
      controllable: false,
      label: 'Current area',
      ...(currentAreaDeclared ? { allowedTokens: areas } : {}),
    },
  ] as CapabilityAvailability[]
  return {
    id: ID,
    deviceType: 'Vacuum',
    sourceId: 's',
    friendlyName: 'Robot vacuum',
    roomId: null,
    roomName: null,
    availability: 'Online',
    capturedAtUtc: new Date().toISOString(),
    lastSeenAtUtc: new Date().toISOString(),
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: { deviceId: ID, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    availabilityDescriptor: { deviceType: 'Vacuum', capabilities },
    canonicalState: {},
    unmappedProperties: [],
  } as unknown as TypedDeviceSummary
}

function serve(newValue: string, labels: Record<string, string> = { Hall: 'Entrance', 'Area 11001': 'Nursery' }) {
  const labelReads: string[] = []
  server.use(
    http.get(`/api/devices/${ID}/area-labels`, () => {
      labelReads.push(ID)
      return HttpResponse.json({ labels })
    }),
    http.get(`/api/devices/${ID}/history`, () =>
      HttpResponse.json({
        deviceId: ID,
        fromUtc: new Date(Date.now() - 86_400_000).toISOString(),
        toUtc: new Date().toISOString(),
        telemetry: [],
        stateEvents: [
          {
            id: '99999999-8888-4777-8666-555555555555',
            occurredAtUtc: new Date(Date.now() - 60_000).toISOString(),
            stateProperty: 'vacuum.currentArea',
            previousValue: null,
            newValue,
            eventSource: 'x',
          },
        ],
      }),
    ),
  )
  return labelReads
}

async function rowsText(): Promise<string> {
  const list = await screen.findByTestId('basic-activity-list')
  return list.textContent ?? ''
}

describe('BasicDeviceActivityCard: area names', () => {
  it('reads a device-named area by the name the administrator gave it (undeclared domain)', async () => {
    serve('Hall')
    render(<BasicDeviceActivityCard device={vacuum(false)} />)

    await waitFor(async () => expect(await rowsText()).toContain('Entrance'))
  })

  it('reads an unnamed area by its name, never the numeric id (declared domain)', async () => {
    serve('Area 11001')
    render(<BasicDeviceActivityCard device={vacuum(true)} />)

    await waitFor(async () => expect(await rowsText()).toContain('Nursery'))
    expect(await rowsText()).not.toContain('11001')
  })

  it('falls back to the numbered stand-in for an unnamed area nobody named', async () => {
    serve('Area 11001', {})
    render(<BasicDeviceActivityCard device={vacuum(true)} />)

    expect(await rowsText()).toContain('Unnamed area')
    expect(await rowsText()).not.toContain('11001')
  })

  it('reads an area the device no longer offers as an unnamed area, never its raw id', async () => {
    serve('Area 11009')
    render(<BasicDeviceActivityCard device={vacuum(false)} />)

    await waitFor(async () => expect(await rowsText()).toContain('Unnamed area'))
    expect(await rowsText()).not.toContain('11009')
  })

  it('reads no names for a vacuum that lists no areas', async () => {
    const reads = serve('Hall')
    render(<BasicDeviceActivityCard device={vacuum(false, false)} />)

    await screen.findByTestId('basic-activity-list')
    expect(reads).toHaveLength(0)
  })
})
