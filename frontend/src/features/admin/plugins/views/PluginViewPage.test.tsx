import { cleanup, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../../lib/api'
import { renderApp, warmUpRoute } from '../../../../test/render'
import { buildPluginInstance } from '../../../../test/fixtures'
import type { PluginInstanceResponse, PluginTypeResponse } from '../../../../contracts/generated/plugins'

const instanceId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'

const pluginType: PluginTypeResponse = {
  pluginTypeId: 'matter',
  displayName: 'Matter',
  description: '',
  category: 'Input',
  instanceCount: 1,
  isLoaded: true,
  loadError: null,
  configurationSchema: [],
}

const instance: PluginInstanceResponse = buildPluginInstance({
  id: instanceId,
  pluginTypeId: 'matter',
  pluginDisplayName: 'Matter',
  displayName: 'My Matter Bridge',
  isEnabled: true,
  healthStatus: 'Healthy',
  lastSuccessfulCheckAtUtc: null,
  healthMessage: null,
  createdAtUtc: '2026-02-01T00:00:00Z',
  config: {},
  instanceActions: [{ kind: 'Flow', label: 'Pair device', actionId: 'commission', supportedDeviceTypes: [] }],
  views: [{ viewId: 'status', label: 'Status' }],
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

beforeAll(async () => {
  vi.spyOn(apiClient.plugins, 'getView').mockResolvedValue({
    instanceId,
    viewId: 'status',
    label: 'Status',
    content: { componentKind: 'Markdown', payload: '**Thread network online**' },
  })
  vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginType])
  vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([instance])
  await warmUpRoute(
    { path: `/app/admin/plugins/${instanceId}/view/status` },
    (wait) => screen.findByTestId('diagnostics-view-markdown', {}, wait),
  )
  vi.restoreAllMocks()
})

describe('PluginViewPage', () => {
  it('renders the view content via the shared renderer (Markdown)', async () => {
    vi.spyOn(apiClient.plugins, 'getView').mockResolvedValue({
      instanceId,
      viewId: 'status',
      label: 'Status',
      content: { componentKind: 'Markdown', payload: '**Thread network online**' },
    })
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([instance])

    await renderApp({ path: `/app/admin/plugins/${instanceId}/view/status` })

    expect(await screen.findByTestId('diagnostics-view-markdown')).toBeInTheDocument()
    expect(screen.getByText(/thread network online/i)).toBeInTheDocument()
  })

  it('passes the instance + viewId to plugins.getView', async () => {
    const getViewSpy = vi.spyOn(apiClient.plugins, 'getView').mockResolvedValue({
      instanceId,
      viewId: 'status',
      label: 'Status',
      content: { componentKind: 'KeyValue', payload: JSON.stringify({ state: 'commissioned' }) },
    })
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([instance])

    await renderApp({ path: `/app/admin/plugins/${instanceId}/view/status` })

    await waitFor(() => {
      expect(getViewSpy).toHaveBeenCalledWith(instanceId, 'status', expect.anything())
    })
  })

  it('renders the instance action-flow buttons alongside the view', async () => {
    vi.spyOn(apiClient.plugins, 'getView').mockResolvedValue({
      instanceId,
      viewId: 'status',
      label: 'Status',
      content: { componentKind: 'Markdown', payload: 'ok' },
    })
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([instance])

    await renderApp({ path: `/app/admin/plugins/${instanceId}/view/status` })

    expect(await screen.findByRole('button', { name: /pair device/i })).toBeInTheDocument()
  })

  it('does not list an action flow that needs a client capability', async () => {
    vi.spyOn(apiClient.plugins, 'getView').mockResolvedValue({
      instanceId,
      viewId: 'status',
      label: 'Status',
      content: { componentKind: 'Markdown', payload: 'ok' },
    })
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([{
      ...instance,
      instanceActions: [
        ...instance.instanceActions!,
        {
          kind: 'Flow', label: 'Use this phone', actionId: 'phone', supportedDeviceTypes: [],
          requiredClientCapability: 'test.capability',
        },
      ],
    }])

    await renderApp({ path: `/app/admin/plugins/${instanceId}/view/status` })

    expect(await screen.findByRole('button', { name: /pair device/i })).toBeInTheDocument()
    expect(screen.queryByText(/use this phone/i)).not.toBeInTheDocument()
  })

  it('clicking a Flow action button starts the action flow', async () => {
    vi.spyOn(apiClient.plugins, 'getView').mockResolvedValue({
      instanceId,
      viewId: 'status',
      label: 'Status',
      content: { componentKind: 'Markdown', payload: 'ok' },
    })
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([instance])
    const startSpy = vi.spyOn(apiClient.actionFlow, 'start').mockResolvedValue({
      flowId: 'flow-1',
      step: { id: 's1', title: 'Scan QR', mode: 'Form', fields: [], allowBack: false },
    })

    await renderApp({ path: `/app/admin/plugins/${instanceId}/view/status` })

    await userEvent.click(await screen.findByRole('button', { name: /pair device/i }))

    await waitFor(() => {
      expect(startSpy).toHaveBeenCalledWith(instanceId, 'commission')
    })
  })

  it('handles null content gracefully', async () => {
    vi.spyOn(apiClient.plugins, 'getView').mockResolvedValue({
      instanceId,
      viewId: 'status',
      label: 'Status',
      content: null,
    })
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([instance])

    await renderApp({ path: `/app/admin/plugins/${instanceId}/view/status` })

    expect(await screen.findByText(/no content/i)).toBeInTheDocument()
  })

  it('renders a back link to the plugins page', async () => {
    vi.spyOn(apiClient.plugins, 'getView').mockResolvedValue({
      instanceId,
      viewId: 'status',
      label: 'Status',
      content: { componentKind: 'Markdown', payload: 'ok' },
    })
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([instance])

    await renderApp({ path: `/app/admin/plugins/${instanceId}/view/status` })

    const back = await screen.findByRole('link', { name: /back to plugins/i })
    expect(back).toHaveAttribute('href', '/app/admin/plugins')
  })
})
