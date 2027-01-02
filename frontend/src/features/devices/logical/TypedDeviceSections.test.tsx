import { screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { render } from '../../../test/render'
import { testIds, typedDeviceDetailsFixture } from '../../../test/fixtures'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'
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

  it.each([
    { silent: false, says: 'Dry' },
    { silent: true, says: 'Unknown' },
  ])('says $says when the device has silent: $silent', async ({ silent, says }) => {
    render(<TypedDeviceControls typed={{ ...leakSensor, silent }} glance={null} />)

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

  it.each([
    { silent: false, says: 'Safe' },
    { silent: true, says: 'Unknown' },
  ])('says $says when the device has silent: $silent', async ({ silent, says }) => {
    render(<TypedDeviceControls typed={{ ...detector, silent }} glance={null} />)

    expect(await screen.findByText(says)).toBeInTheDocument()
  })
})
