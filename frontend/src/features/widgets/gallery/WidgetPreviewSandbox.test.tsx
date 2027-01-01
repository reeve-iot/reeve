import { act, cleanup, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { sayHello } from '../../../test/widgetFrame'
import { WidgetPreviewSandbox } from './WidgetPreviewSandbox'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
  cleanup()
  localStorage.clear()
})

const SESSION_ID = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee'

const PLACEHOLDER = '00000000-0000-4000-8000-000000000001'

const MANIFEST = JSON.stringify({
  id: 'energy-flow',
  version: '1.0.0',
  displayName: 'Energy Flow',
  configSchema: { properties: { label: { type: 'string', default: 'Whole-home power' } } },
  dataBindings: [{ name: 'meter', type: 'Device', required: true }],
  capabilities: ['realtime', 'action-execute', 'history-query'],
})

function createdSession() {
  vi.spyOn(apiClient.widgets, 'endPreviewSession').mockResolvedValue(undefined)
  return vi.spyOn(apiClient.widgets, 'createPreviewSession').mockResolvedValue({
    sessionId: SESSION_ID,
    userId: 'user-id',
    repositoryId: 'repo-1',
    widgetId: 'energy-flow',
    createdUtc: new Date().toISOString(),
    expiresUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
  })
}

function preview(manifestJson = MANIFEST) {
  render(
    <WidgetPreviewSandbox
      repoId="repo-1"
      widgetId="energy-flow"
      widgetName="Energy Flow"
      manifestJson={manifestJson}
    />,
  )
}

describe('WidgetPreviewSandbox', () => {
  it('shows loading indicator while session is being created', async () => {
    vi.spyOn(apiClient.widgets, 'endPreviewSession').mockResolvedValue(undefined)
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockImplementation(
      () => new Promise(() => { }),
    )

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
        manifestJson={MANIFEST}
      />,
    )

    expect(await screen.findByRole('progressbar')).toBeInTheDocument()
  })

  it('renders iframe with correct sandbox attribute after session is created', async () => {
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockResolvedValue({
      sessionId: SESSION_ID,
      userId: 'user-id',
      repositoryId: 'repo-1',
      widgetId: 'energy-flow',
      createdUtc: new Date().toISOString(),
      expiresUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    })

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
        manifestJson={MANIFEST}
      />,
    )

    const iframe = await screen.findByTestId('widget-preview-iframe')
    expect(iframe).toBeInTheDocument()

    expect(iframe).toHaveAttribute('sandbox', 'allow-scripts')
  })

  it('renders preview badge overlay (visual only, not an iframe attribute)', async () => {
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockResolvedValue({
      sessionId: SESSION_ID,
      userId: 'user-id',
      repositoryId: 'repo-1',
      widgetId: 'energy-flow',
      createdUtc: new Date().toISOString(),
      expiresUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    })

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
        manifestJson={MANIFEST}
      />,
    )

    await screen.findByTestId('widget-preview-iframe')
    expect(screen.getByText('Preview')).toBeInTheDocument()
  })

  it('sets data-preview-mode attribute on iframe', async () => {
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockResolvedValue({
      sessionId: SESSION_ID,
      userId: 'user-id',
      repositoryId: 'repo-1',
      widgetId: 'energy-flow',
      createdUtc: new Date().toISOString(),
      expiresUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    })

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
        manifestJson={MANIFEST}
      />,
    )

    const iframe = await screen.findByTestId('widget-preview-iframe')
    expect(iframe).toHaveAttribute('data-preview-mode', 'true')
  })

  it('calls endPreviewSession on unmount', async () => {
    const endSpy = vi.spyOn(apiClient.widgets, 'endPreviewSession').mockResolvedValue(undefined)
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockResolvedValue({
      sessionId: SESSION_ID,
      userId: 'user-id',
      repositoryId: 'repo-1',
      widgetId: 'energy-flow',
      createdUtc: new Date().toISOString(),
      expiresUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    })

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
        manifestJson={MANIFEST}
      />,
    )

    await screen.findByTestId('widget-preview-iframe')

    cleanup()

    await waitFor(() => {
      expect(endSpy).toHaveBeenCalledWith(SESSION_ID)
    })
  })

  it('shows error message when session creation fails', async () => {
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockRejectedValue(
      new Error('Preview session failed'),
    )

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
        manifestJson={MANIFEST}
      />,
    )

    await screen.findByText(/failed to start preview session/i)
  })

  it('answers the previewed widget with its defaults and placeholder data, and sends nothing', async () => {
    createdSession()
    const command = vi.spyOn(apiClient.devices, 'sendCanonicalCommandByValue')
    const bulk = vi.spyOn(apiClient.devices, 'getTypedDevicesBulk')
    preview()

    const iframe = (await screen.findByTitle('Preview: Energy Flow')) as HTMLIFrameElement
    let channel!: ReturnType<typeof sayHello>
    act(() => {
      channel = sayHello(iframe.contentWindow)
    })
    const { frame } = channel
    frame.send({ type: 'watch', n: 1, ref: { kind: 'device', id: PLACEHOLDER }, key: 'sensor.power' })
    frame.send({
      type: 'act',
      n: 2,
      action: { kind: 'deviceCommand', deviceId: PLACEHOLDER, form: 'byValue', values: {} },
    })

    expect((await frame.welcome).config).toEqual({ label: 'Whole-home power', meter: PLACEHOLDER })
    expect(await frame.answerTo(1)).toMatchObject([{ type: 'value', value: expect.any(Number) }])
    expect(await frame.answerTo(2)).toEqual([{ type: 'result', n: 2, result: { success: true } }])
    expect(command).not.toHaveBeenCalled()
    expect(bulk).not.toHaveBeenCalled()
    frame.port.close()
  })

  async function previewedFrame(manifestJson: string) {
    createdSession()
    preview(manifestJson)
    const iframe = (await screen.findByTitle('Preview: Energy Flow')) as HTMLIFrameElement
    let channel!: ReturnType<typeof sayHello>
    act(() => {
      channel = sayHello(iframe.contentWindow)
    })
    return channel.frame
  }

  it('previews a version 2 widget in the theme of Reeve', async () => {
    localStorage.setItem('mui-mode', 'dark')
    const frame = await previewedFrame(JSON.stringify({ ...JSON.parse(MANIFEST), minSdkVersion: '1.20.0' }))

    expect(await frame.welcome).toMatchObject({ sdk: 2, theme: 'dark' })
    expect(screen.getByTestId('widget-preview-iframe').style.colorScheme).toBe('dark')
    frame.port.close()
  })

  it('gives a version 2 widget the values a version 1 widget reads, each inside what its capability allows', async () => {
    const keys = ['light.brightness', 'light.colorTemperature', 'sensor.temperature', 'switch.channels[1].isOn']
    const version1 = await previewedFrame(MANIFEST)
    const keyed: unknown[] = []
    for (const [index, key] of keys.entries()) {
      version1.send({ type: 'watch', n: index + 1, ref: { kind: 'device', id: PLACEHOLDER }, key })
      const [answer] = await version1.answerTo(index + 1)
      keyed.push(answer.type === 'value' ? answer.value : answer)
    }
    version1.port.close()
    cleanup()

    const version2 = await previewedFrame(JSON.stringify({ ...JSON.parse(MANIFEST), minSdkVersion: '1.20.0' }))
    version2.send({ type: 'watch', n: 1, ref: { kind: 'device', id: PLACEHOLDER } })
    const [answer] = await version2.answerTo(1)
    version2.port.close()

    if (answer.type !== 'snapshot' || answer.snapshot.status !== 'ready') throw new Error('No view')
    const { values, capabilities } = answer.snapshot.value
    expect(keys.map((key) => values[key])).toEqual(keyed)
    for (const key of ['light.brightness', 'light.colorTemperature']) {
      const { min, max } = capabilities.find((capability) => capability.key === key)!
      expect(values[key]).toBeGreaterThanOrEqual(min!)
      expect(values[key]).toBeLessThanOrEqual(max!)
    }
  })

  it.each([['no JSON', '{'], ['no manifest', '{"id":"energy-flow"}']])(
    'shows no frame for %s',
    async (_name, manifestJson) => {
      createdSession()

      preview(manifestJson)

      expect(await screen.findByText('Invalid widget manifest')).toBeInTheDocument()
      expect(screen.queryByTestId('widget-preview-iframe')).not.toBeInTheDocument()
    },
  )
})
