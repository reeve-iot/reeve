import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { act } from 'react'
import { beforeEach, describe, expect, it } from 'vitest'

import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { physicalDeviceDetailsFixture, physicalDevicesFixture, testIds } from '../../../test/fixtures'
import type { PhysicalDeviceSummaryResponse } from '../../../contracts/physicalDevices'
import type { DeviceEventOccurredEvent } from '../../../contracts/generated/devices'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { DeviceControlPanel } from '../DeviceControlPanel'
import { toControlPanelDevice } from './physicalDeviceAdapter'

const cameraSource = physicalDeviceDetailsFixture[testIds.sourceGarageCamera]

let streamInfoRequests: string[] = []

beforeEach(() => {
  streamInfoRequests = []
  server.use(
    http.get('/api/devices/:deviceId/camera/stream-info', ({ params }) => {
      const deviceId = String(params.deviceId)
      streamInfoRequests.push(deviceId)
      return HttpResponse.json({
        snapshot: `/api/devices/${deviceId}/camera/snapshot`,
        mse: `/api/devices/${deviceId}/camera/mse`,
        maxViewers: 3,
      })
    }),
  )
})

describe('the camera stream-info request names the LOGICAL device', () => {
  it('a physical panel asks about the logical device, NOT the device source', async () => {
    render(
      <DeviceControlPanel
        device={toControlPanelDevice(cameraSource)}
        commandLayer="physical"
        logicalDeviceId={testIds.logicalGarageCamera}
      />,
    )

    await waitFor(() => expect(streamInfoRequests).toHaveLength(1))
    expect(streamInfoRequests[0]).toBe(testIds.logicalGarageCamera)
    expect(streamInfoRequests).not.toContain(testIds.sourceGarageCamera)
  })

  it('a logical panel is byte-identical to before: it asks about `device.id`', async () => {
    render(<DeviceControlPanel device={toControlPanelDevice(cameraSource)} />)

    await waitFor(() => expect(streamInfoRequests).toHaveLength(1))
    expect(streamInfoRequests[0]).toBe(testIds.sourceGarageCamera)
  })
})

function sceneControllerSource(): PhysicalDeviceSummaryResponse {
  return {
    ...physicalDevicesFixture[0],
    deviceSourceId: testIds.sourceKitchenZ2m,
    logicalDeviceId: testIds.logicalKitchenLight,
    deviceType: 'SceneController',
    availabilityDescriptor: {
      deviceType: 'SceneController',
      capabilities: [
        {
          key: 'scenecontroller.batteryLow',
          kind: CapabilityKind.Toggle,
          controllable: false,
          label: 'Battery low',
          isCritical: false,
        },
      ],
    },
    canonicalState: { 'scenecontroller.batteryLow': { kind: CapabilityKind.Toggle, toggle: false } },
  }
}

function dispatchDeviceEvent(deviceId: string) {
  const detail: DeviceEventOccurredEvent = {
    deviceId,
    eventType: 'button.singleClick',
    payload: { buttonIndex: null, clickCount: 1, sceneId: null, raw: null },
    occurredAtUtc: new Date().toISOString(),
  }
  act(() => {
    window.dispatchEvent(new CustomEvent<DeviceEventOccurredEvent>(`reeve:deviceEvent:${deviceId}`, { detail }))
  })
}

describe('the scene-controller event channel is the LOGICAL device', () => {
  it('a physical panel receives an event dispatched on the logical id', async () => {
    render(
      <DeviceControlPanel
        device={toControlPanelDevice(sceneControllerSource())}
        commandLayer="physical"
        logicalDeviceId={testIds.logicalKitchenLight}
      />,
    )
    expect(screen.getByText('Waiting for events…')).toBeInTheDocument()

    dispatchDeviceEvent(testIds.logicalKitchenLight)

    expect(await screen.findByText('Single click')).toBeInTheDocument()
  })

  it('a physical panel does NOT listen on the device-source id', async () => {
    render(
      <DeviceControlPanel
        device={toControlPanelDevice(sceneControllerSource())}
        commandLayer="physical"
        logicalDeviceId={testIds.logicalKitchenLight}
      />,
    )

    dispatchDeviceEvent(testIds.sourceKitchenZ2m)

    expect(screen.getByText('Waiting for events…')).toBeInTheDocument()
    expect(screen.queryByText('Single click')).not.toBeInTheDocument()
  })

  it('a logical panel is byte-identical to before: it listens on `device.id`', async () => {
    render(<DeviceControlPanel device={toControlPanelDevice(sceneControllerSource())} />)

    dispatchDeviceEvent(testIds.sourceKitchenZ2m)

    expect(await screen.findByText('Single click')).toBeInTheDocument()
  })
})
