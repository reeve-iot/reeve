import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeAll, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { setupUser } from '../../test/userEvent'
import type { PluginTypeResponse } from '../../contracts/generated/plugins'

const cameraType: PluginTypeResponse = {
  pluginTypeId: 'acme.cam',
  displayName: 'Acme Camera',
  description: 'Network camera',
  category: 'Input',
  instanceCount: 0,
  isLoaded: true,
  loadError: null,
  configurationSchema: [
    { name: 'OnvifHost', label: 'ONVIF address', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
  ],
  supportsConfigFlow: false,
  verified: false,
  requestedPermissions: [{ code: 'http.outbound', required: true }],
  requestedDeviceTypes: [],
  requestedHosts: ['config:OnvifHost:host'],
  requiresConsent: true,
}

function serveRefusingBackend() {
  const posted: unknown[] = []
  server.use(
    http.get('/api/plugins/types', () => HttpResponse.json([cameraType])),
    http.get('/api/plugins/instances', () => HttpResponse.json([])),
    http.post('/api/plugins/instances', async ({ request }) => {
      posted.push(await request.json())
      return HttpResponse.json(
        {
          type: 'about:blank',
          title: 'Config field(s) have an invalid value: OnvifHost',
          status: 400,
          errorCode: 'plugin_config_field_invalid',
          invalidFields: ['OnvifHost'],
        },
        { status: 400 },
      )
    }),
  )
  return posted
}

async function submitThroughConsent(user: ReturnType<typeof setupUser>) {
  await renderApp({ path: '/app/admin/plugins' })
  await user.click(await screen.findByRole('tab', { name: /available plugins/i }))
  await user.click(await screen.findByRole('button', { name: /add instance/i }))
  await user.type(await screen.findByLabelText(/display name/i), 'Porch camera')
  await user.type(screen.getByLabelText('ONVIF address'), '192.168.1.20')
  await user.click(screen.getByRole('button', { name: /^next$/i }))
  await user.click(await screen.findByRole('button', { name: /add & grant/i }))
}

beforeAll(async () => {
  serveRefusingBackend()
  const user = setupUser()
  await warmUpRoute({ path: '/app/admin/plugins' }, async (wait) => {
    await user.click(await screen.findByRole('tab', { name: /available plugins/i }, wait))
    await screen.findByRole('button', { name: /add instance/i }, wait)
  })
}, 300_000)

describe('PluginsPage refusal of a config host value', () => {
  it('returns from the permissions step to the field the backend refused', async () => {
    const posted = serveRefusingBackend()
    const user = setupUser()

    await submitThroughConsent(user)

    await waitFor(() => expect(screen.getByLabelText('ONVIF address')).toHaveAttribute('aria-invalid', 'true'))
    expect(posted).toHaveLength(1)
    expect(screen.getByText('This value is not valid.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /add & grant/i })).not.toBeInTheDocument()
  }, 30_000)

  it('opens the form again without the previous refusal', async () => {
    serveRefusingBackend()
    const user = setupUser()
    await submitThroughConsent(user)
    await waitFor(() => expect(screen.getByLabelText('ONVIF address')).toHaveAttribute('aria-invalid', 'true'))

    await user.click(screen.getByRole('button', { name: /^cancel$/i }))
    await user.click(screen.getByRole('tab', { name: /available plugins/i }))
    await user.click(await screen.findByRole('button', { name: /add instance/i }))

    expect(await screen.findByLabelText('ONVIF address')).toHaveAttribute('aria-invalid', 'false')
    expect(screen.queryByText('This value is not valid.')).not.toBeInTheDocument()
    expect(screen.queryByText(/invalid value: OnvifHost/)).not.toBeInTheDocument()
  }, 30_000)
})
