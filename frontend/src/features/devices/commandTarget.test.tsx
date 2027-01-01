import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import { render } from '../../test/render'
import type { TypedDeviceSummary, TypedSwitchDevice } from '../../contracts/typedDeviceContracts'
import {
  CanonicalDeviceType,
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../contracts/capabilityAvailability'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { resolveDeviceCommandTarget, useDeviceCommandTarget } from './commandTarget'
import { useCommandFailureStore } from './commandFailures'
import { DeviceCommandTargetProvider } from './DeviceCommandTargetProvider'
import { DeviceControlPanel } from './DeviceControlPanel'
import { SwitchDeviceControl } from './controls/SwitchDeviceControl'

const SOURCE_ID = 'source-aaaa-bbbb'

const channelsCap: CapabilityAvailability = {
  key: 'switch.channels',
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  isCritical: false,
  channels: [{ number: 0, sourceId: null, label: 'Left' , controllable: true }],
}

const channelState: Record<string, CanonicalCapabilityStateValue | null> = {
  'switch.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: false },
}

function switchDevice(id: string): TypedSwitchDevice {
  return {
    id,
    deviceType: 'Switch',
    sourceId: 'external-1',
    friendlyName: 'Wall Switch',
    availability: 'Online',
    roomId: null,
    roomName: null,
    capturedAtUtc: '2026-08-17T10:00:00Z',
    lastSeenAtUtc: '2026-08-17T10:00:00Z',
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: {
      deviceId: id,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
      isTimeRestricted: false,
      isWithinAllowedWindow: true,
    },
    unmappedProperties: [],
    availabilityDescriptor: { deviceType: 'Switch', capabilities: [channelsCap] },
    canonicalState: channelState,
  }
}

const expectedPayload = {
  deviceType: CanonicalDeviceType.Switch,
  values: [{ key: 'switch.channels[0].isOn', kind: CapabilityKind.Toggle, boolValue: true }],
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
  vi.spyOn(apiClient.physicalDevices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('DeviceCommandTargetProvider — which client a control commands', () => {
  it('layer="physical": the command goes to the SOURCE endpoint and NOT to the logical one', async () => {
    const user = setupUser()
    render(
      <DeviceCommandTargetProvider layer="physical" critical={null}>
        <SwitchDeviceControl device={switchDevice(SOURCE_ID)} canControl />
      </DeviceCommandTargetProvider>,
    )

    await user.click(screen.getByTestId('device-toggle-input'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.physicalDevices.sendCanonicalCommand)).toHaveBeenCalledWith(
        SOURCE_ID,
        expectedPayload,
      )
    })
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })

  it('no provider: the command goes to the LOGICAL endpoint and NOT to the source one', async () => {
    const user = setupUser()
    render(<SwitchDeviceControl device={switchDevice('logical-device-1')} canControl />)

    await user.click(screen.getByTestId('device-toggle-input'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith(
        'logical-device-1',
        expectedPayload,
      )
    })
    expect(vi.mocked(apiClient.physicalDevices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })

  it('layer="logical" is explicit but identical to no provider at all', async () => {
    const user = setupUser()
    render(
      <DeviceCommandTargetProvider layer="logical" critical={null}>
        <SwitchDeviceControl device={switchDevice('logical-device-1')} canControl />
      </DeviceCommandTargetProvider>,
    )

    await user.click(screen.getByTestId('device-toggle-input'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith(
        'logical-device-1',
        expectedPayload,
      )
    })
    expect(vi.mocked(apiClient.physicalDevices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })
})

function KeyProbe({ deviceId }: { deviceId: string }) {
  const commands = useDeviceCommandTarget()
  return <span data-testid="key">{JSON.stringify(commands.invalidateKeyFor(deviceId))}</span>
}

describe('DeviceCommandTargetProvider — which cache entry a success refreshes', () => {
  it('layer="physical" invalidates the PHYSICAL key', () => {
    render(
      <DeviceCommandTargetProvider layer="physical" critical={null}>
        <KeyProbe deviceId={SOURCE_ID} />
      </DeviceCommandTargetProvider>,
    )
    expect(screen.getByTestId('key').textContent).toBe(JSON.stringify(queryKeys.physicalDevice(SOURCE_ID)))
    expect(screen.getByTestId('key').textContent).toBe(JSON.stringify(['physical-devices', SOURCE_ID]))
  })

  it('no provider invalidates the TYPED (logical) key', () => {
    render(<KeyProbe deviceId="logical-device-1" />)
    expect(screen.getByTestId('key').textContent).toBe(
      JSON.stringify(queryKeys.typedDevice('logical-device-1')),
    )
    expect(screen.getByTestId('key').textContent).toBe(
      JSON.stringify(['typed-devices', 'logical-device-1']),
    )
  })
})

describe('DeviceControlPanel provides the layer', () => {
  it('commandLayer="physical" makes the panel\'s own control command the source', async () => {
    const user = setupUser()
    render(
      <DeviceControlPanel
        device={switchDevice(SOURCE_ID) as TypedDeviceSummary}
        commandLayer="physical"
      />,
    )

    await user.click(screen.getByTestId('device-toggle-input'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.physicalDevices.sendCanonicalCommand)).toHaveBeenCalledWith(
        SOURCE_ID,
        expectedPayload,
      )
    })
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })

  it('the panel defaults to logical, so every existing caller is unchanged', async () => {
    const user = setupUser()
    render(<DeviceControlPanel device={switchDevice('logical-device-1') as TypedDeviceSummary} />)

    await user.click(screen.getByTestId('device-toggle-input'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith(
        'logical-device-1',
        expectedPayload,
      )
    })
    expect(vi.mocked(apiClient.physicalDevices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })
})

describe('DeviceControlPanel given a command target', () => {
  it('commands through it and asks nothing itself, whatever is critical', async () => {
    const user = setupUser()
    const sendCanonicalCommand = vi.fn().mockResolvedValue(undefined)
    render(
      <DeviceControlPanel
        device={switchDevice('logical-device-1') as TypedSwitchDevice}
        criticalCapabilities="unknown"
        commandTarget={{ ...resolveDeviceCommandTarget('logical', null), sendCanonicalCommand }}
      />,
    )

    await user.click(screen.getByTestId('device-toggle-input'))

    await waitFor(() => expect(sendCanonicalCommand).toHaveBeenCalledWith('logical-device-1', expectedPayload))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })
})

describe('a failed command through either layer', () => {
  it.each(['logical', 'physical'] as const)('the %s layer counts the failure and still rejects with it', async (layer) => {
    const notDelivered = new Error('not delivered (outcome=NoSession)')
    vi.spyOn(layer === 'logical' ? apiClient.devices : apiClient.physicalDevices, 'sendCanonicalCommand').mockRejectedValue(notDelivered)
    const before = useCommandFailureStore.getState().failures

    await expect(
      resolveDeviceCommandTarget(layer, null).sendCanonicalCommand('id-1', { deviceType: CanonicalDeviceType.Switch, values: [] }),
    ).rejects.toBe(notDelivered)

    expect(useCommandFailureStore.getState().failures).toBe(before + 1)
  })
})
