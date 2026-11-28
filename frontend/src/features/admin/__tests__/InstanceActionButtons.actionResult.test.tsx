import { cleanup, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { render } from '../../../test/render'
import { buildPluginInstance } from '../../../test/fixtures'
import { InstanceActionButtons } from '../InstanceActionButtons'
import type { PluginInstanceResponse } from '../../../contracts/generated/plugins'

function makeInstance(): PluginInstanceResponse {
  return buildPluginInstance({
    id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
    pluginTypeId: 'matter',
    pluginDisplayName: 'matter',
    displayName: 'Matter',
    isEnabled: true,
    healthStatus: 'Healthy',
    lastSuccessfulCheckAtUtc: null,
    healthMessage: null,
    createdAtUtc: '2026-02-01T00:00:00Z',
    config: {},
    signatureStatus: 0,
    instanceActions: [
      { kind: 'Flow', label: 'Share device (multi-admin)', actionId: 'share-device', supportedDeviceTypes: [] },
    ],
  })
}

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

describe('InstanceActionButtons — an action flow that finishes with a payload', () => {
  it('keeps the dialog mounted so the one-time pairing code stays readable', async () => {
    vi.spyOn(apiClient.actionFlow, 'start').mockResolvedValue({
      flowId: 'share-flow-1',
      step: {
        id: 'share-device-form',
        title: 'Select the device to share',
        mode: 'Form',
        fields: [
          {
            name: 'NodeId',
            label: 'Node ID to share',
            type: 'Text',
            required: true,
            sensitive: false,
            defaultValue: null,
            description: null,
          },
        ],
        allowBack: false,
      },
    })

    vi.spyOn(apiClient.configFlow, 'submit').mockResolvedValue({
      done: true,
      pluginInstanceId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
      actionResult: {
        Success: true,
        NodeId: '12345678901234567890',
        Discriminator: '1234',
        ManualCode: '11122233344',
        Description:
          'Commissioning window is open (discriminator 1234).\nManual pairing code: 11122233344\nCopy these codes now — they are shown only once.',
      },
    } as never)

    render(<InstanceActionButtons instance={makeInstance()} />)

    await userEvent.click(screen.getByRole('button', { name: /share device/i }))
    const input = await screen.findByLabelText(/Node ID/i)
    await userEvent.type(input, '12345678901234567890')
    await userEvent.click(screen.getByRole('button', { name: /^next$/i }))

    await waitFor(() => {
      expect(screen.getByText(/Manual pairing code: 11122233344/)).toBeInTheDocument()
    })
  })
})
