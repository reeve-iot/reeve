import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { setupUser } from '../../test/userEvent'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'
import { WorkloadInstallWizard } from './WorkloadInstallWizard'
import {
  WIZARD_PLUGIN_INSTANCE_ID,
  WIZARD_PLUGIN_TYPE,
  WIZARD_REPO_ID,
  installResponse,
  stubWizardEndpoints,
} from './__testutils__/wizard'

const manifest: PluginManifest = {
  pluginTypeId: WIZARD_PLUGIN_TYPE,
  version: '1.1.0',
  displayName: 'Acme Coordinator',
  sha256: 'deadbeefcafe',
  permissions: ['devices.read'],
  hosts: ['config:OnvifHost:host'],
  configSchema: [{ name: 'OnvifHost', label: 'ONVIF address', type: 'text', defaultValue: 'http://192.168.1.20' }],
  deployment: {
    schemaVersion: 1,
    workloads: [{ id: 'coordinator', displayName: 'Coordinator', parameters: [] }],
  },
} as PluginManifest

function captureInstalls() {
  const installs: unknown[] = []
  server.use(
    http.post(`/api/plugins/repositories/${WIZARD_REPO_ID}/install`, async ({ request }) => {
      installs.push(await request.json())
      return HttpResponse.json(installResponse({ version: '1.1.0' }))
    }),
    http.get('/api/plugins/types', () => HttpResponse.json([])),
  )
  return installs
}

function refuseInstalls() {
  const installs: unknown[] = []
  server.use(
    http.post(`/api/plugins/repositories/${WIZARD_REPO_ID}/install`, async ({ request }) => {
      installs.push(await request.json())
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
    http.get('/api/plugins/types', () => HttpResponse.json([])),
  )
  return installs
}

function serveUpdateTarget() {
  server.use(
    http.get('/api/workloads', () => HttpResponse.json({ instances: [], pluginHealth: [] })),
    http.get('/api/workloads/updates/preview', () => HttpResponse.json({
      ok: true,
      error: null,
      pluginInstanceId: WIZARD_PLUGIN_INSTANCE_ID,
      fromVersion: '1.0.0',
      toVersion: '1.1.0',
      workloads: [],
      addedWorkloadIds: [],
      removedWorkloadIds: [],
      anySecurityEscalation: false,
      anyProtocolFloorRaised: false,
      anyProtocolUnparseable: false,
      anyNewRequiredParameters: false,
      anyAddedWorkloadRequiresApproval: false,
      anyApiSchemaChanged: false,
      anyApiSchemaUnparseable: false,
      requiresApprove: false,
      informationalNotes: [],
      instances: [],
    })),
    http.get(`/api/plugins/types/${encodeURIComponent(WIZARD_PLUGIN_TYPE)}/permissions`, () => HttpResponse.json({
      repositoryId: WIZARD_REPO_ID, pluginTypeId: WIZARD_PLUGIN_TYPE, permissions: [],
      deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: false, missingRequiredCodes: [],
      hostsRequested: ['config:OnvifHost:host'], hostsGranted: ['config:OnvifHost:host'], allHostsGranted: false,
    })),
  )
}

function renderWizard(update: boolean) {
  render(
    <WorkloadInstallWizard
      open
      seedKey={update ? 'update-acme-1.1.0' : 'install-acme-1.1.0'}
      repositoryId={WIZARD_REPO_ID}
      version="1.1.0"
      manifestJson={JSON.stringify(manifest)}
      manifest={manifest}
      target={
        update
          ? {
              kind: 'changeVersion',
              instance: { pluginInstanceId: WIZARD_PLUGIN_INSTANCE_ID, displayName: 'Coordinator', isEnabled: false, currentVersion: '1.0.0' },
            }
          : { kind: 'install' }
      }
      currentVersion={update ? '1.0.0' : undefined}
      onClose={() => {}}
    />,
  )
}

async function clickEnabledNext(user: ReturnType<typeof setupUser>) {
  const next = screen.getByTestId('wizard-next')
  await waitFor(() => expect(next).toBeEnabled())
  await user.click(next)
}

function onvifField(): HTMLElement {
  return within(screen.getByTestId('install-config-section')).getByRole('textbox', { name: /ONVIF address/ })
}

beforeEach(() => {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
  stubWizardEndpoints()
})

describe('WorkloadInstallWizard config host fields', () => {
  it('keeps the owner on the parameters step and says why when a sent address does not parse', async () => {
    captureInstalls()
    const user = setupUser()
    renderWizard(false)
    await user.click(await screen.findByTestId('consent-ack'))
    await clickEnabledNext(user)
    await clickEnabledNext(user)
    await screen.findByTestId('install-config-section')

    await clickEnabledNext(user)

    expect(onvifField()).toHaveAttribute('aria-invalid', 'true')
    expect(screen.getByText(/host name or IP address/i)).toBeInTheDocument()

    await user.clear(onvifField())
    await user.type(onvifField(), '192.168.1.20')
    await clickEnabledNext(user)

    await waitFor(() => expect(screen.queryByTestId('install-config-section')).not.toBeInTheDocument())
  })

  it('does not check a stored value an update leaves untouched', async () => {
    const installs = captureInstalls()
    serveUpdateTarget()
    const user = setupUser()
    renderWizard(true)
    await user.click(await screen.findByTestId('consent-ack'))
    for (let i = 0; i < 6 && !screen.queryByTestId('workload-deploy-button'); i++) await clickEnabledNext(user)

    await user.click(await screen.findByTestId('workload-deploy-button'))

    await waitFor(() => expect(installs).toHaveLength(1))
    expect(installs[0]).not.toHaveProperty('config')
  })

  it('refuses to deploy an update whose edited address does not parse', async () => {
    const installs = captureInstalls()
    serveUpdateTarget()
    const user = setupUser()
    renderWizard(true)
    await user.click(await screen.findByTestId('consent-ack'))
    for (let i = 0; i < 6 && !screen.queryByTestId('workload-deploy-button'); i++) await clickEnabledNext(user)
    await user.click(await screen.findByTestId('update-parameters-toggle'))
    await user.clear(onvifField())
    await user.type(onvifField(), 'camera local')

    await user.click(screen.getByTestId('workload-deploy-button'))

    expect(onvifField()).toHaveAttribute('aria-invalid', 'true')

    await user.clear(onvifField())
    await user.type(onvifField(), '192.168.1.21')
    await user.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(installs).toHaveLength(1))
    expect(installs[0]).toMatchObject({ config: { OnvifHost: '192.168.1.21' } })
  })

  it('marks the field the host refuses on deploy and drops the mark once the value changes', async () => {
    const installs = refuseInstalls()
    serveUpdateTarget()
    const user = setupUser()
    renderWizard(true)
    await user.click(await screen.findByTestId('consent-ack'))
    for (let i = 0; i < 6 && !screen.queryByTestId('workload-deploy-button'); i++) await clickEnabledNext(user)
    await user.click(await screen.findByTestId('update-parameters-toggle'))
    await user.clear(onvifField())
    await user.type(onvifField(), '192.168.1.21')
    expect(onvifField()).toHaveAttribute('aria-invalid', 'false')

    await user.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(installs).toHaveLength(1))
    await waitFor(() => expect(onvifField()).toHaveAttribute('aria-invalid', 'true'))

    await user.type(onvifField(), '0')

    expect(onvifField()).toHaveAttribute('aria-invalid', 'false')
  })
})
