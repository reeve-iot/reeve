import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, it, expect, vi } from 'vitest'
import { render } from '../../../test/render'
import { DiagnosticsSection } from '../components/DiagnosticsSection'
import { DiagnosticCapabilitiesBlock } from './DiagnosticCapabilitiesBlock'
import { CapabilityKind, type CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import type { CanonicalCapabilitySource } from './capabilityRendering'

vi.mock('../components/useDiagnosticsVisible', () => ({ useDiagnosticsVisible: () => true }))

const camera: CanonicalCapabilitySource = {
  availabilityDescriptor: {
    deviceType: 'Camera',
    capabilities: [
      { key: 'camera.pan', kind: CapabilityKind.Number, controllable: true, label: 'Pan', unit: 'degree', min: -170, max: 170 },
      { key: 'camera.frameRate', kind: CapabilityKind.Number, controllable: false, label: 'Frame rate', unit: 'fps' },
      { key: 'camera.twoWayTalk', kind: CapabilityKind.Enum, controllable: false, label: 'Two way talk', allowedTokens: ['none', 'half_duplex'] },
      { key: 'camera.ptzMoving', kind: CapabilityKind.Toggle, controllable: false, label: 'Ptz moving' },
    ] as CapabilityAvailability[],
  },
  canonicalState: {
    'camera.pan': { kind: CapabilityKind.Number, number: 10 },
    'camera.frameRate': { kind: CapabilityKind.Number, number: 15 },
    'camera.twoWayTalk': { kind: CapabilityKind.Enum, text: 'half_duplex' },
    'camera.ptzMoving': null,
  },
}

describe('DiagnosticCapabilitiesBlock', () => {
  it('lists every Diagnostic-role capability with its formatted value, and nothing the panel already shows', async () => {
    render(
      <DiagnosticsSection>
        <DiagnosticCapabilitiesBlock device={camera} />
      </DiagnosticsSection>,
    )

    await userEvent.click(screen.getByRole('button', { name: /Diagnostic readings · 3/ }))
    const list = screen.getByTestId('diagnostic-capabilities')
    expect(within(list).getByTestId('diagnostic-camera.frameRate')).toHaveTextContent('15 fps')
    expect(within(list).getByTestId('diagnostic-camera.twoWayTalk')).toHaveTextContent('Half duplex')
    expect(within(list).getByTestId('diagnostic-camera.ptzMoving')).toHaveTextContent('—')
    expect(within(list).queryByText('Pan')).toBeNull()
  })

  it('draws no block for a device that declares no Diagnostic capability', () => {
    const plain: CanonicalCapabilitySource = {
      availabilityDescriptor: { deviceType: 'Camera', capabilities: [camera.availabilityDescriptor!.capabilities[0]!] },
      canonicalState: { 'camera.pan': { kind: CapabilityKind.Number, number: 10 } },
    }
    render(
      <DiagnosticsSection>
        <DiagnosticCapabilitiesBlock device={plain} />
      </DiagnosticsSection>,
    )

    expect(screen.queryByRole('button', { name: /Diagnostic readings/ })).toBeNull()
  })
})
