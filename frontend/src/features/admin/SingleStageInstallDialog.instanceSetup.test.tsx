import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../lib/theme-provider'
import { apiClient } from '../../lib/api'
import { server } from '../../test/server'
import { useAuthStore } from '../auth/authStore'
import { buildPluginInstance, buildUser } from '../../test/fixtures'
import { PluginInstallDialog } from './PluginInstallDialog'
import type { PluginInstallDialogProps } from './pluginInstallShared'
import type { InstallPluginFromRepositoryRequest, PluginInstanceResponse } from '../../contracts/generated/plugins'

const REPO_ID = '22222222-2222-2222-2222-222222222222'
const INSTANCE_ID = '33333333-3333-3333-3333-333333333333'

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})
beforeEach(() => {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
    repositoryId: REPO_ID,
    pluginTypeId: 'acme.foo',
    permissions: [],
    deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: false, missingRequiredCodes: [],
    hostsRequested: [], hostsGranted: [], allHostsGranted: false,
  })
})

const NO_PARAMS_MANIFEST = JSON.stringify({
  pluginTypeId: 'midea-ac',
  version: '1.0.1',
  displayName: 'Midea Air Conditioner',
  permissions: [{ code: 'storage', required: true }],
})

const WITH_PARAMS_MANIFEST = JSON.stringify({
  pluginTypeId: 'midea-ac',
  version: '1.0.1',
  displayName: 'Midea Air Conditioner',
  permissions: [{ code: 'storage', required: true }],
  configSchema: [{ name: 'DeviceIp', label: 'Device IP', type: 'text', required: true }],
})

function captureInstall() {
  const bodies: InstallPluginFromRepositoryRequest[] = []
  server.use(
    http.post(`/api/plugins/repositories/${REPO_ID}/install`, async ({ request }) => {
      bodies.push((await request.json()) as InstallPluginFromRepositoryRequest)
      return HttpResponse.json({
        pluginTypeId: 'midea-ac',
        version: '1.0.1',
        assemblyPath: 'x',
      })
    }),
  )
  return bodies
}

function renderDialog(manifestJson: string, extra: Partial<PluginInstallDialogProps> = {}) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        <PluginInstallDialog
          open
          seedKey="midea-1.0.1"
          repositoryId={REPO_ID}
          version="1.0.1"
          manifestJson={manifestJson}
          target={{ kind: 'install' }}
          onClose={() => {}}
          {...extra}
        />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

function spyCreateInstance() {
  return vi.spyOn(apiClient.plugins, 'createInstance')
    .mockResolvedValue(buildPluginInstance({ id: INSTANCE_ID }))
}

describe('install dialog instance setup', () => {
  it('replaces the instance controls with a notice when the manifest declares no parameters', async () => {
    renderDialog(NO_PARAMS_MANIFEST)

    expect(await screen.findByTestId('install-no-instance-setup-notice')).toBeInTheDocument()
    expect(screen.queryByLabelText('plugin instance display name')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('enable plugin after install')).not.toBeInTheDocument()
  })

  it('tells the operator the install creates NO instance, so they must add one', async () => {
    renderDialog(NO_PARAMS_MANIFEST)

    const notice = await screen.findByTestId('install-no-instance-setup-notice')
    expect(notice).toHaveTextContent(/add an instance/i)
    expect(notice).not.toHaveTextContent(/creates a disabled instance/i)
    expect(notice).not.toHaveTextContent(/Midea Air Conditioner/)
  })

  it('still installs, naming the instance from the manifest and leaving it disabled', async () => {
    const bodies = captureInstall()
    renderDialog(NO_PARAMS_MANIFEST)

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    expect(bodies[0].displayName).toBe('Midea Air Conditioner')
    expect(bodies[0].isEnabled).toBe(false)
    expect(bodies[0].config).toBeUndefined()
  })

  it('points the operator at Integrations to ADD the instance after such an install', async () => {
    captureInstall()
    renderDialog(NO_PARAMS_MANIFEST)

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    const snackbar = await screen.findByTestId('install-configure-instance-snackbar')
    expect(snackbar).toHaveTextContent(/no instance was created/i)
    expect(snackbar).not.toHaveTextContent(/stays disabled/i)
    const cta = within(snackbar).getByText('Open Integrations').closest('a')
    expect(cta).toHaveAttribute('href', '/app/admin/plugins')
  })

  it('keeps the instance controls when the manifest DOES declare parameters', async () => {
    renderDialog(WITH_PARAMS_MANIFEST)

    expect(await screen.findByLabelText('plugin instance display name')).toBeInTheDocument()
    expect(screen.getByLabelText('enable plugin after install')).toBeInTheDocument()
    expect(screen.queryByTestId('install-no-instance-setup-notice')).not.toBeInTheDocument()
  })
})

describe('install dialog instance creation', () => {
  it('creates the instance with the config the operator typed', async () => {
    captureInstall()
    const createInstance = spyCreateInstance()
    renderDialog(WITH_PARAMS_MANIFEST)

    await userEvent.type(screen.getByLabelText('plugin instance display name'), 'Bedroom AC')
    await userEvent.click(screen.getByLabelText('enable plugin after install'))
    await userEvent.type(screen.getByRole('textbox', { name: /Device IP/ }), '10.0.0.5')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(createInstance).toHaveBeenCalledTimes(1))
    expect(createInstance).toHaveBeenCalledWith({
      pluginTypeId: 'midea-ac',
      displayName: 'Bedroom AC',
      isEnabled: true,
      config: { DeviceIp: '10.0.0.5' },
    })
  })

  it('creates no instance when the manifest declares no parameters', async () => {
    const bodies = captureInstall()
    const createInstance = spyCreateInstance()
    renderDialog(NO_PARAMS_MANIFEST)

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    expect(await screen.findByTestId('install-configure-instance-snackbar')).toBeInTheDocument()
    expect(createInstance).not.toHaveBeenCalled()
  })

  it('creates no instance on an update, which targets the existing one', async () => {
    const bodies = captureInstall()
    const createInstance = spyCreateInstance()
    renderDialog(WITH_PARAMS_MANIFEST, {
      target: {
        kind: 'changeVersion',
        instance: { pluginInstanceId: INSTANCE_ID, displayName: 'Living room AC', isEnabled: true, currentVersion: '1.0.0' },
      },
      currentVersion: '1.0.0',
    })

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    expect(await screen.findByTestId('single-update-done')).toBeInTheDocument()
    expect(createInstance).not.toHaveBeenCalled()
  })

  it('says the plugin is installed and the instance is not when creation fails', async () => {
    captureInstall()
    vi.spyOn(apiClient.plugins, 'createInstance')
      .mockRejectedValue(new Error('DeviceIp is required.'))
    renderDialog(WITH_PARAMS_MANIFEST)

    await userEvent.type(screen.getByRole('textbox', { name: /Device IP/ }), '10.0.0.5')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    const snackbar = await screen.findByTestId('install-instance-not-created-snackbar')
    expect(snackbar).toHaveTextContent(/Installed/i)
    expect(snackbar).toHaveTextContent(/instance was not created/i)
    expect(snackbar).toHaveTextContent(/DeviceIp is required\./)
    expect(screen.queryByText('Install failed')).not.toBeInTheDocument()
    const cta = within(snackbar).getByText('Open Integrations').closest('a')
    expect(cta).toHaveAttribute('href', '/app/admin/plugins')
  })
})

describe('install dialog late create-instance result', () => {
  function renderWithProps(props: Partial<PluginInstallDialogProps>) {
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    const tree = (p: Partial<PluginInstallDialogProps>) => (
      <AppThemeProvider>
        <QueryClientProvider client={qc}>
          <PluginInstallDialog
            open
            seedKey="midea-1.0.1"
            repositoryId={REPO_ID}
            version="1.0.1"
            manifestJson={WITH_PARAMS_MANIFEST}
            target={{ kind: 'install' }}
            onClose={() => {}}
            {...p}
          />
        </QueryClientProvider>
      </AppThemeProvider>
    )
    const view = render(tree(props))
    return { ...view, setProps: (next: Partial<PluginInstallDialogProps>) => view.rerender(tree(next)) }
  }

  function pendingCreate() {
    let reject: (e: unknown) => void = () => {}
    vi.spyOn(apiClient.plugins, 'createInstance')
      .mockImplementation(() => new Promise((_res, rej) => { reject = rej }) as Promise<PluginInstanceResponse>)
    return { reject: (e: unknown) => reject(e) }
  }

  it('does not report the failure against the release the dialog was retargeted at', async () => {
    captureInstall()
    const create = pendingCreate()
    const { setProps } = renderWithProps({})

    await userEvent.type(screen.getByRole('textbox', { name: /Device IP/ }), '10.0.0.5')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))
    await waitFor(() => expect(apiClient.plugins.createInstance).toHaveBeenCalledTimes(1))

    setProps({ seedKey: 'midea-2.0.0' })
    create.reject(new Error('DeviceIp is required.'))

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    expect(screen.queryByTestId('install-instance-not-created-snackbar')).not.toBeInTheDocument()
  })

  it('still reports the failure after the dialog closed itself on the install (the warning must survive)', async () => {
    captureInstall()
    const create = pendingCreate()
    const { setProps } = renderWithProps({})

    await userEvent.type(screen.getByRole('textbox', { name: /Device IP/ }), '10.0.0.5')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))
    await waitFor(() => expect(apiClient.plugins.createInstance).toHaveBeenCalledTimes(1))

    setProps({ open: false, seedKey: null })
    create.reject(new Error('DeviceIp is required.'))

    const snackbar = await screen.findByTestId('install-instance-not-created-snackbar')
    expect(snackbar).toHaveTextContent(/DeviceIp is required\./)
  })
})

describe('SingleStageInstallDialog config host refusal', () => {
  const TOKEN_MANIFEST = JSON.stringify({
    pluginTypeId: 'midea-ac',
    version: '1.0.1',
    displayName: 'Midea Air Conditioner',
    permissions: ['http.outbound'],
    hosts: ['config:DeviceIp:host'],
    configSchema: [{ name: 'DeviceIp', label: 'Device IP', type: 'text', required: true }],
  })

  it('marks the field the host refuses and drops the mark once the value changes', async () => {
    const bodies: unknown[] = []
    server.use(
      http.post(`/api/plugins/repositories/${REPO_ID}/install`, async ({ request }) => {
        bodies.push(await request.json())
        return HttpResponse.json(
          {
            type: 'about:blank',
            title: 'Config field(s) have an invalid value: DeviceIp',
            status: 400,
            errorCode: 'plugin_config_field_invalid',
            invalidFields: ['DeviceIp'],
          },
          { status: 400 },
        )
      }),
      http.get('/api/plugins/types', () => HttpResponse.json([])),
    )
    renderDialog(TOKEN_MANIFEST)
    const field = screen.getByRole('textbox', { name: /Device IP/ })
    await userEvent.type(field, '10.0.0.5')
    expect(field).toHaveAttribute('aria-invalid', 'false')

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    await waitFor(() => expect(screen.getByRole('textbox', { name: /Device IP/ })).toHaveAttribute('aria-invalid', 'true'))

    await userEvent.type(screen.getByRole('textbox', { name: /Device IP/ }), '1')

    expect(screen.getByRole('textbox', { name: /Device IP/ })).toHaveAttribute('aria-invalid', 'false')
  })
})
