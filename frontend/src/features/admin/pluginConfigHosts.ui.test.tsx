import { cleanup, screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { setupUser } from '../../test/userEvent'
import { buildPluginInstance } from '../../test/fixtures'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import type {
  PluginConfigFieldResponse,
  PluginInstanceResponse,
  PluginPermissionsResponse,
  PluginTypeResponse,
} from '../../contracts/generated/plugins'
import { PluginPermissionConsent } from './PluginPermissionConsent'
import { PluginUpdateConsentDiff } from './PluginUpdateConsentDiff'
import { PluginAccessPanel } from './PluginAccessPanel'
import { PluginInstallAnomalyModal } from './PluginInstallAnomalyModal'
import { PluginInstanceCard } from './PluginInstanceCard'

afterEach(() => cleanup())

const TOKEN = 'config:OnvifHost:host'
const PHRASE = 'Addresses entered in field “ONVIF address” (host)'
const FIELDS: PluginConfigFieldResponse[] = [
  { name: 'OnvifHost', label: 'ONVIF address', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
]

function expectNoRawToken() {
  expect(document.body.textContent).not.toContain('config:')
}

describe('config host tokens shown to the owner', () => {
  it('install consent names the field and mode, not the raw token', () => {
    render(
      <PluginPermissionConsent
        requestedPermissions={[]}
        requestedDeviceTypes={[]}
        requestedHosts={['api.example.com', TOKEN]}
        checkedCodes={[]}
        checkedDeviceTypes={[]}
        checkedHosts={[TOKEN]}
        onChangeCodes={vi.fn()}
        onChangeDeviceTypes={vi.fn()}
        onChangeHosts={vi.fn()}
        configFields={FIELDS}
      />,
    )
    expect(screen.getByText(PHRASE)).toBeInTheDocument()
    expect(screen.getByRole('checkbox', { name: `network host ${PHRASE}` })).toBeChecked()
    expect(screen.getByText('Connects to api.example.com')).toBeInTheDocument()
    expectNoRawToken()
  })

  it('update diff lists a newly asked token as a host entry with the same phrase', async () => {
    const onAsksChange = vi.fn()
    const user = setupUser()
    render(
      <PluginUpdateConsentDiff
        preview={null}
        asks={{ permissions: [], deviceTypes: [], hosts: [TOKEN] }}
        checkedAsks={{ grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] }}
        onAsksChange={onAsksChange}
        configFields={FIELDS}
      />,
    )
    const asks = screen.getByTestId('update-consent-asks')
    expect(within(asks).getByText(PHRASE)).toBeInTheDocument()
    await user.click(within(asks).getByRole('checkbox', { name: `network host ${PHRASE}` }))
    expect(onAsksChange).toHaveBeenCalledWith(expect.objectContaining({ grantedHosts: [TOKEN] }))
    expectNoRawToken()
  })

  it('access panel shows the token phrase with its grant state', async () => {
    const permissions: PluginPermissionsResponse = {
      repositoryId: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd', pluginTypeId: 'acme.cam',
      permissions: [], deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: true, missingRequiredCodes: [],
      hostsRequested: [TOKEN], hostsGranted: [TOKEN], allHostsGranted: false,
    }
    server.use(http.get('/api/plugins/types/acme.cam/permissions', () => HttpResponse.json(permissions)))
    render(<PluginAccessPanel pluginTypeId="acme.cam" canManage={false} configFields={FIELDS} />)
    expect(await screen.findByText(`${PHRASE}: Granted`)).toBeInTheDocument()
    expectNoRawToken()
  })

  it('an auto-update hold for new hosts names the field instead of the token', () => {
    render(
      <PluginInstallAnomalyModal
        open
        anomalies={[{ code: 'hosts_changed', severity: 'warning', previous: '*', candidate: TOKEN }]}
        onConfirm={vi.fn()}
        onClose={vi.fn()}
        configFields={FIELDS}
      />,
    )
    const added = within(screen.getByTestId('anomaly-hosts_changed')).getByRole('list', { name: 'Hosts this update adds' })
    expect(within(added).getAllByRole('listitem').map((item) => item.textContent)).toEqual([`Will also be allowed: ${PHRASE}`])
    expectNoRawToken()
  })
})

describe('instance reachable addresses', () => {
  const instance: PluginInstanceResponse = buildPluginInstance({
    id: '88888888-8888-8888-8888-888888888888',
    pluginTypeId: 'acme.cam',
    pluginDisplayName: 'Acme Camera',
    displayName: 'Porch camera',
  })
  const handlers = {
    onToggleEnabled: vi.fn(), onEdit: vi.fn(), onEditConfiguration: vi.fn(), onResync: vi.fn(),
    onReload: vi.fn(), onDiagnostics: vi.fn(), onDownloadDiagnostics: vi.fn(), onDeployment: vi.fn(), onDelete: vi.fn(),
  }
  const pluginType = {
    pluginTypeId: 'acme.cam', displayName: 'Acme Camera', supportsConfigFlow: false,
    configurationSchema: [
      ...FIELDS,
      { name: 'MqttUrl', label: 'Broker URL', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
    ],
    requestedHosts: [TOKEN, 'config:MqttUrl:url'],
  } as unknown as PluginTypeResponse

  function serveInstance(configHosts: unknown[]) {
    server.use(
      http.get('/api/plugins/types/acme.cam/permissions', () => HttpResponse.json({
        repositoryId: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd', pluginTypeId: 'acme.cam', permissions: [], deviceTypesRequested: [], deviceTypesGranted: [],
        allDeviceTypesGranted: true, missingRequiredCodes: [], hostsRequested: [], hostsGranted: [], allHostsGranted: false,
      })),
      http.get(`/api/plugins/instances/${instance.id}`, () => HttpResponse.json({ ...instance, configHosts })),
      http.get('/api/plugins/types/acme.cam/auto-update', () => HttpResponse.json(null)),
    )
  }

  it('lists each resolved host under its field label', async () => {
    serveInstance([
      { field: 'OnvifHost', host: '192.168.1.20', port: null },
      { field: 'MqttUrl', host: 'fd00::20', port: 8883 },
    ])
    const user = setupUser()
    render(<PluginInstanceCard instance={instance} pluginType={pluginType} canManage {...handlers} />)
    await user.click(screen.getByRole('button', { name: /what this plugin can access/i }))

    const list = await screen.findByTestId('instance-reachable-hosts')
    const rows = within(list).getAllByRole('listitem')
    expect(rows[0]).toHaveTextContent('ONVIF address192.168.1.20any port')
    expect(rows[1]).toHaveTextContent('Broker URL[fd00::20]:8883')
  })

  it('shows nothing when the instance resolves no host', async () => {
    serveInstance([])
    const user = setupUser()
    render(<PluginInstanceCard instance={instance} pluginType={pluginType} canManage {...handlers} />)
    await user.click(screen.getByRole('button', { name: /what this plugin can access/i }))

    await waitFor(() => expect(queryClient.getQueryState(queryKeys.pluginInstance(instance.id))?.status).toBe('success'))
    expect(screen.queryByTestId('instance-reachable-hosts')).not.toBeInTheDocument()
  })
})
