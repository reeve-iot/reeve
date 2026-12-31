import { screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { testIds, typedDeviceDetailsFixture } from '../../../test/fixtures'
import { apiClient } from '../../../lib/api'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { TypedDeviceControls } from './TypedDeviceSections'

describe('TypedDeviceControls of a leak sensor', () => {
  const leakSensor: TypedDeviceDetail = {
    ...typedDeviceDetailsFixture[testIds.hallSensor],
    availability: 'Online',
    availabilityDescriptor: {
      deviceType: 'Sensor',
      capabilities: [{ key: 'sensor.leakDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Leak', isCritical: false }],
    },
    canonicalState: { 'sensor.leakDetected': { kind: CapabilityKind.Toggle, toggle: false } },
  }

  afterEach(() => vi.restoreAllMocks())

  it.each([
    { silent: false, says: 'Dry' },
    { silent: true, says: 'Unknown' },
  ])('says $says when the device list has silent: $silent', async ({ silent, says }) => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([{ ...leakSensor, silent } as TypedDeviceSummary])
    render(<TypedDeviceControls typed={leakSensor} glance={null} />)

    expect(await screen.findByText(says)).toBeInTheDocument()
  })
})

describe('TypedDeviceControls of a smoke detector', () => {
  const detector: TypedDeviceDetail = {
    ...typedDeviceDetailsFixture[testIds.hallSensor],
    deviceType: 'SmokeCoDetector',
    availability: 'Online',
    availabilityDescriptor: {
      deviceType: 'SmokeCoDetector',
      capabilities: [{ key: 'smokecodetector.smokeDetected', kind: CapabilityKind.Toggle, controllable: false, label: 'Smoke', isCritical: false }],
    },
    canonicalState: { 'smokecodetector.smokeDetected': { kind: CapabilityKind.Toggle, toggle: false } },
  }

  afterEach(() => vi.restoreAllMocks())

  it.each([
    { silent: false, says: 'Safe' },
    { silent: true, says: 'Unknown' },
  ])('says $says when the device list has silent: $silent', async ({ silent, says }) => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([{ ...detector, silent } as TypedDeviceSummary])
    render(<TypedDeviceControls typed={detector} glance={null} />)

    expect(await screen.findByText(says)).toBeInTheDocument()
  })

  it('stays Safe while the device list is not loaded', () => {
    vi.spyOn(apiClient.devices, 'getTypedDevices').mockReturnValue(new Promise(() => {}))
    render(<TypedDeviceControls typed={detector} glance={null} />)

    expect(screen.getByText('Safe')).toBeInTheDocument()
  })
})
