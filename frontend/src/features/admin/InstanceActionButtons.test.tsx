import { cleanup, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { render } from '../../test/render'
import { buildPluginInstance } from '../../test/fixtures'
import { InstanceActionButtons } from './InstanceActionButtons'
import type { PluginInstanceResponse } from '../../contracts/generated/plugins'

function makeInstance(overrides: Partial<PluginInstanceResponse> = {}): PluginInstanceResponse {
  return buildPluginInstance({
    id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
    pluginTypeId: 'smart-thermostat',
    pluginDisplayName: 'Smart Thermostat',
    displayName: 'Hallway Thermostat',
    isEnabled: true,
    healthStatus: 'Healthy',
    lastSuccessfulCheckAtUtc: null,
    healthMessage: null,
    createdAtUtc: '2026-02-01T00:00:00Z',
    config: {},
    instanceActions: [],
    ...overrides,
  })
}

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

describe('InstanceActionButtons', () => {
  it('renders a button for a Flow-kind instance action', () => {
    const instance = makeInstance({
      instanceActions: [{ kind: 'Flow', label: 'Pair device', actionId: 'commission', supportedDeviceTypes: [] }],
    })

    render(<InstanceActionButtons instance={instance} />)

    expect(screen.getByRole('button', { name: /pair device/i })).toBeInTheDocument()
  })

  it('renders a button for a TestNotification action', () => {
    const instance = makeInstance({
      instanceActions: [{ kind: 'TestNotification', label: 'Send test notification', supportedDeviceTypes: [] }],
    })

    render(<InstanceActionButtons instance={instance} />)

    expect(screen.getByRole('button', { name: /send test notification/i })).toBeInTheDocument()
  })

  it('clicking the Flow button starts the action flow via the actionId and opens the dialog', async () => {
    const startSpy = vi.spyOn(apiClient.actionFlow, 'start').mockResolvedValue({
      flowId: 'action-flow-xyz',
      step: { id: 'step-commission', title: 'Scan QR code', mode: 'Form', fields: [], allowBack: false },
    })

    const instance = makeInstance({
      instanceActions: [{ kind: 'Flow', label: 'Pair device', actionId: 'commission', supportedDeviceTypes: [] }],
    })

    render(<InstanceActionButtons instance={instance} />)

    await userEvent.click(screen.getByRole('button', { name: /pair device/i }))

    await waitFor(() => {
      expect(startSpy).toHaveBeenCalledWith(instance.id, 'commission')
    })

    expect(await screen.findByRole('dialog')).toBeInTheDocument()
  })

  it('opens the action dialog seeded from the instance — without needing the plugin-type catalog', async () => {
    const startSpy = vi.spyOn(apiClient.actionFlow, 'start').mockResolvedValue({
      flowId: 'action-flow-xyz',
      step: { id: 'step-commission', title: 'Scan QR code', mode: 'Form', fields: [], allowBack: false },
    })

    const instance = makeInstance({
      pluginTypeId: 'matter',
      pluginDisplayName: 'matter',
      instanceActions: [{ kind: 'Flow', label: 'Pair device', actionId: 'commission', supportedDeviceTypes: [] }],
    })

    render(<InstanceActionButtons instance={instance} />)

    await userEvent.click(screen.getByRole('button', { name: /pair device/i }))

    await waitFor(() => {
      expect(startSpy).toHaveBeenCalledWith(instance.id, 'commission')
    })

    expect(await screen.findByRole('dialog')).toBeInTheDocument()
  })

  it('renders nothing actionable when the instance has no actions', () => {
    const instance = makeInstance({ instanceActions: [] })

    render(<InstanceActionButtons instance={instance} />)

    expect(screen.queryByRole('button')).toBeNull()
  })

  it('renders no button for a Flow-kind action that is missing an actionId', () => {
    const instance = makeInstance({
      instanceActions: [{ kind: 'Flow', label: 'Pair device', actionId: null, supportedDeviceTypes: [] }],
    })

    render(<InstanceActionButtons instance={instance} />)

    expect(screen.queryByRole('button', { name: /pair device/i })).toBeNull()
    expect(screen.queryByRole('button')).toBeNull()
  })

  it('collapses two or more instance actions into an "Actions" dropdown instead of a row of buttons', async () => {
    const startSpy = vi.spyOn(apiClient.actionFlow, 'start').mockResolvedValue({
      flowId: 'action-flow-xyz',
      step: { id: 'step-commission', title: 'Scan QR code', mode: 'Form', fields: [], allowBack: false },
    })

    const instance = makeInstance({
      pluginTypeId: 'matter',
      pluginDisplayName: 'matter',
      instanceActions: [
        { kind: 'Flow', label: 'Pair device', actionId: 'commission', supportedDeviceTypes: [] },
        { kind: 'Flow', label: 'Reset fabric', actionId: 'fabric-reset', supportedDeviceTypes: [] },
        { kind: 'Flow', label: 'Share device', actionId: 'share-device', supportedDeviceTypes: [] },
      ],
    })

    render(<InstanceActionButtons instance={instance} />)

    expect(screen.queryByRole('button', { name: /pair device/i })).toBeNull()
    expect(screen.queryByRole('button', { name: /reset fabric/i })).toBeNull()

    const trigger = screen.getByRole('button', { name: /^actions$/i })
    expect(trigger).toHaveAttribute('aria-expanded', 'false')
    await userEvent.click(trigger)
    expect(trigger).toHaveAttribute('aria-expanded', 'true')

    await userEvent.click(await screen.findByRole('menuitem', { name: /pair device/i }))

    await waitFor(() => {
      expect(startSpy).toHaveBeenCalledWith(instance.id, 'commission')
    })
    expect(await screen.findByRole('dialog')).toBeInTheDocument()
  })

  it('surfaces an error Snackbar and opens no dialog when the action-flow start rejects', async () => {
    const startSpy = vi
      .spyOn(apiClient.actionFlow, 'start')
      .mockRejectedValue(new Error('Plugin refused the action flow request'))

    const instance = makeInstance({
      instanceActions: [{ kind: 'Flow', label: 'Pair device', actionId: 'commission', supportedDeviceTypes: [] }],
    })

    render(<InstanceActionButtons instance={instance} />)

    await userEvent.click(screen.getByRole('button', { name: /pair device/i }))

    await waitFor(() => {
      expect(startSpy).toHaveBeenCalledWith(instance.id, 'commission')
    })

    expect(await screen.findByText(/plugin refused the action flow request/i)).toBeInTheDocument()
    expect(screen.queryByRole('dialog')).toBeNull()
  })

  it('hides a flow that needs a client capability, which the web does not have', () => {
    const instance = makeInstance({
      instanceActions: [
        { kind: 'Flow', label: 'Pair device', actionId: 'commission', supportedDeviceTypes: [] },
        {
          kind: 'Flow', label: 'Use this phone', actionId: 'phone', supportedDeviceTypes: [],
          requiredClientCapability: 'test.capability',
        },
      ],
    })

    render(<InstanceActionButtons instance={instance} />)

    expect(screen.getByRole('button', { name: /pair device/i })).toBeInTheDocument()
    expect(screen.queryByText(/use this phone/i)).not.toBeInTheDocument()
  })

  it('renders nothing when every action needs a client capability', () => {
    const instance = makeInstance({
      instanceActions: [{
        kind: 'Flow', label: 'Use this phone', actionId: 'phone', supportedDeviceTypes: [],
        requiredClientCapability: 'test.capability',
      }],
    })

    render(<InstanceActionButtons instance={instance} />)

    expect(screen.queryByRole('button')).not.toBeInTheDocument()
  })

  it('says a ClientValue step needs the Reeve app and submits nothing', async () => {
    vi.spyOn(apiClient.actionFlow, 'start').mockResolvedValue({
      flowId: 'flow-cv',
      step: {
        id: 'cv', title: 'Phone network', mode: 'ClientValue', allowBack: false,
        clientValueKind: 'test.kind', clientValueHints: { network: 'Home' },
      },
    })
    const submitSpy = vi.spyOn(apiClient.configFlow, 'submit')
    const instance = makeInstance({
      instanceActions: [{ kind: 'Flow', label: 'Pair device', actionId: 'commission', supportedDeviceTypes: [] }],
    })

    render(<InstanceActionButtons instance={instance} />)
    await userEvent.click(screen.getByRole('button', { name: /pair device/i }))

    expect(await screen.findByText(/needs the reeve app/i)).toBeInTheDocument()
    expect(screen.queryByText(/unknown step mode/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^(submit|next|continue|done)$/i })).not.toBeInTheDocument()
    expect(submitSpy).not.toHaveBeenCalled()
  })
})
