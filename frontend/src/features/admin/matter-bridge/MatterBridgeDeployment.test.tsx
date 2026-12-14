import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { setupUser } from '../../../test/userEvent'
import { theme } from '../../../lib/theme'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { useAuthStore } from '../../auth/authStore'
import type { Application, ApplicationPreviewResponse, ApplicationType } from '../../../contracts/generated/applications'
import type { MatterBridgeStatusResponse } from '../../../contracts/generated/plugins'
import type { WorkloadInstanceDetailResponse } from '../../../contracts/generated/workloads'
import { MatterBridgeOverviewPage } from './MatterBridgeOverviewPage'
import { MatterBridgeDevicesPage } from './MatterBridgeDevicesPage'

const DEPLOYMENT_JSON = JSON.stringify({
  schemaVersion: 1,
  workloads: [
    {
      id: 'matter-bridge',
      parameters: [
        { name: 'security.runAsUser', displayName: 'Run as user', type: 'integer', required: true, default: 2000 },
        { name: 'deviceName', displayName: 'Device name', type: 'text', default: 'Reeve Bridge' },
      ],
    },
  ],
})

const TYPE: ApplicationType = {
  typeId: 'matter-bridge',
  displayName: 'Matter bridge',
  version: '1.4.0',
  singleton: true,
  deploymentJson: DEPLOYMENT_JSON,
}

const ROW_ID = '44444444-4444-4444-4444-444444444444'

const DEPLOYED: Application = {
  id: '33333333-3333-3333-3333-333333333333',
  typeId: 'matter-bridge',
  displayName: 'Matter bridge',
  enabled: true,
  createdAtUtc: '2026-12-14T12:00:00+00:00',
  version: '1.4.0',
  deploymentJson: DEPLOYMENT_JSON,
  workloads: [{ workloadInstanceId: ROW_ID, workloadId: 'matter-bridge', state: 'Running' }],
}

const PREVIEW: ApplicationPreviewResponse = {
  consent: {
    ok: true,
    error: null,
    repositoryId: '00000000-0000-0000-0000-000000000000',
    version: '1.4.0',
    pluginTypeId: 'matter-bridge',
    provider: 'docker',
    requiresApprove: true,
    workloads: [],
  },
  requirementsFingerprint: 'fingerprint-1',
  requiresPrivilegedInstall: true,
}

const DETAIL: WorkloadInstanceDetailResponse = {
  instance: {
    id: ROW_ID,
    pluginInstanceId: DEPLOYED.id,
    pluginTypeId: 'matter-bridge',
    workloadId: 'matter-bridge',
    kind: null,
    provider: 'docker',
    state: 'Running',
    stateReason: 'None',
    stateMessage: null,
    provisioningPercent: null,
    desiredSpecHash: 'spec-1',
    appliedSpecHash: 'spec-1',
    observeOnly: false,
    restartCount: 0,
    lastHealthyAtUtc: null,
    resolvedParameters: { 'security.runAsUser': '3000', deviceName: 'Hall bridge' },
  },
  status: null,
  recentEvents: [],
  reservedParameters: [],
}

const STATUS: MatterBridgeStatusResponse = {
  config: {
    enabled: true,
    instanceId: 'reeve-bridge',
    bridgeIdentityId: '00000000-0000-0000-0000-0000000000aa',
    vendorId: 0xfff1,
    productId: 0x8000,
    fabricLabel: 'Reeve',
    exposeCoordinators: false,
    commandTimeoutMs: 5000,
  },
  healthStatus: 'ConfiguredNotChecked',
  healthMessage: null,
  lastSuccessfulCheckAtUtc: null,
  commissioning: {
    commissioned: false,
    windowOpen: false,
    vendorId: 0xfff1,
    productId: 0x8000,
    windowKind: null,
    qrCodePayload: null,
    manualPairingCode: null,
    windowExpiresAtUtc: null,
  },
  fabrics: [],
  preflight: [],
}

function signIn(permissions: string[]) {
  useAuthStore.setState({
    user: {
      id: '00000000-0000-0000-0000-0000000000aa',
      userName: 'admin',
      displayName: 'Admin',
      email: 'admin@example.com',
      mustChangePassword: false,
      roles: ['Administrator'],
      permissions,
    },
    status: 'authenticated',
  })
}

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={qc}>
        <MemoryRouter>{ui}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>,
  )
}

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

beforeEach(() => {
  signIn(['integrations.manage', 'workloads.approve'])
  vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
  vi.spyOn(apiClient.matterBridge, 'getScenes').mockResolvedValue({ scenes: [] })
  vi.spyOn(apiClient.applications, 'types').mockResolvedValue([TYPE])
  vi.spyOn(apiClient.applications, 'preview').mockResolvedValue(PREVIEW)
})

describe('Deploying the Matter bridge', () => {
  it('offers the bridge settings with the manifest defaults while it is not deployed', async () => {
    vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    wrap(<MatterBridgeOverviewPage />)

    const card = await screen.findByTestId('matter-bridge-deployment')
    await waitFor(() => expect(within(card).getByLabelText(/Run as user/)).toHaveValue(2000))
    expect(within(card).getByLabelText(/Device name/)).toHaveValue('Reeve Bridge')
    expect(screen.queryByTestId('matter-bridge-not-deployed')).not.toBeInTheDocument()
  })

  it('reviews the chosen settings, then deploys them with the fingerprint the review returned', async () => {
    const user = setupUser()
    const list = vi.spyOn(apiClient.applications, 'list').mockResolvedValueOnce([]).mockResolvedValue([DEPLOYED])
    const deploy = vi.spyOn(apiClient.applications, 'deploy').mockResolvedValue(DEPLOYED)
    vi.spyOn(apiClient.workloads, 'detail').mockResolvedValue(DETAIL)
    wrap(<MatterBridgeOverviewPage />)

    const runAs = await screen.findByLabelText(/Run as user/)
    await user.clear(runAs)
    await user.type(runAs, '1500')
    await user.click(screen.getByRole('button', { name: 'Review deployment' }))

    await screen.findByTestId('matter-bridge-deploy-review')
    expect(apiClient.applications.preview).toHaveBeenLastCalledWith('matter-bridge', {
      parameters: { 'security.runAsUser': '1500', deviceName: 'Reeve Bridge' },
    })
    await user.click(screen.getByTestId('matter-bridge-deploy'))

    await waitFor(() =>
      expect(deploy).toHaveBeenCalledWith('matter-bridge', {
        parameters: { 'security.runAsUser': '1500', deviceName: 'Reeve Bridge' },
        requirementsFingerprint: 'fingerprint-1',
      }),
    )
    expect(await screen.findByTestId('matter-bridge-toggle')).toHaveTextContent('Stop the bridge')
    expect(list).toHaveBeenCalledTimes(2)
  })

  it('keeps the settings when the operator goes back from the review', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    wrap(<MatterBridgeOverviewPage />)

    const name = await screen.findByLabelText(/Device name/)
    await user.clear(name)
    await user.type(name, 'Attic')
    await user.click(screen.getByRole('button', { name: 'Review deployment' }))
    await screen.findByTestId('matter-bridge-deploy-review')
    await user.click(screen.getByRole('button', { name: 'Back' }))

    expect(await screen.findByLabelText(/Device name/)).toHaveValue('Attic')
  })

  it('does not deploy without the workloads.approve permission', async () => {
    const user = setupUser()
    signIn(['integrations.manage'])
    vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    wrap(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByRole('button', { name: 'Review deployment' }))

    expect(await screen.findByTestId('matter-bridge-deploy')).toBeDisabled()
  })

  it('shows why the server refused the deployment', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.applications, 'deploy').mockRejectedValue(
      new ApiError('What the application requires changed since it was reviewed. Review it again.', 409, 'requirements_changed'),
    )
    wrap(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByRole('button', { name: 'Review deployment' }))
    await user.click(await screen.findByTestId('matter-bridge-deploy'))

    expect(await screen.findByTestId('matter-bridge-deploy-error')).toHaveTextContent(/Review it again/)
  })

  it('offers no settings while what the bridge needs cannot be read', async () => {
    vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    vi.spyOn(apiClient.applications, 'preview').mockRejectedValue(new ApiError('The preview timed out.', 504))
    wrap(<MatterBridgeOverviewPage />)

    expect(await screen.findByTestId('matter-bridge-baseline-error')).toHaveTextContent('The preview timed out.')
    expect(screen.queryByRole('button', { name: 'Review deployment' })).not.toBeInTheDocument()
  })
})

describe('A deployed Matter bridge', () => {
  beforeEach(() => {
    vi.spyOn(apiClient.applications, 'list').mockResolvedValue([DEPLOYED])
    vi.spyOn(apiClient.workloads, 'detail').mockResolvedValue(DETAIL)
  })

  it('stops the bridge', async () => {
    const user = setupUser()
    const setEnabled = vi.spyOn(apiClient.applications, 'setEnabled').mockResolvedValue({ ...DEPLOYED, enabled: false })
    wrap(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByTestId('matter-bridge-toggle'))

    await waitFor(() => expect(setEnabled).toHaveBeenCalledWith(DEPLOYED.id, false))
  })

  it('removes the bridge and deletes its data only when the operator asks for it', async () => {
    const user = setupUser()
    const remove = vi.spyOn(apiClient.applications, 'remove').mockResolvedValue(undefined)
    wrap(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByTestId('matter-bridge-remove'))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('checkbox'))
    await user.click(within(dialog).getByRole('button', { name: 'Remove' }))

    await waitFor(() => expect(remove).toHaveBeenCalledWith(DEPLOYED.id, true))
  })

  it('asks again whether to delete the data after the operator cancelled a removal', async () => {
    const user = setupUser()
    wrap(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByTestId('matter-bridge-remove'))
    const first = await screen.findByRole('dialog')
    await user.click(within(first).getByRole('checkbox'))
    await user.click(within(first).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    await user.click(screen.getByTestId('matter-bridge-remove'))

    expect(within(await screen.findByRole('dialog')).getByRole('checkbox')).not.toBeChecked()
  })

  it('edits its settings from the values it runs with', async () => {
    const user = setupUser()
    const update = vi.spyOn(apiClient.workloads, 'updateParameters').mockResolvedValue(undefined)
    wrap(<MatterBridgeOverviewPage />)

    const name = await screen.findByLabelText(/Device name/)
    expect(name).toHaveValue('Hall bridge')
    expect(screen.getByLabelText(/Run as user/)).toHaveValue(3000)
    await user.clear(name)
    await user.type(name, 'Garage bridge')
    await user.click(screen.getByRole('button', { name: 'Save parameters' }))

    await waitFor(() =>
      expect(update).toHaveBeenCalledWith(ROW_ID, {
        parameters: { 'security.runAsUser': '3000', deviceName: 'Garage bridge' },
      }),
    )
  })
})

describe('The not-deployed notice on the other tabs', () => {
  beforeEach(() => {
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue({ exposeAllCoordinators: false, devices: [] })
  })

  it('points at the overview while the bridge is not deployed', async () => {
    vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    wrap(<MatterBridgeDevicesPage />)

    const notice = await screen.findByTestId('matter-bridge-not-deployed')
    expect(within(notice).getByRole('link', { name: 'Overview' })).toHaveAttribute('href', '/app/admin/matter-bridge')
  })

  it('does not read the applications for a user who cannot manage integrations', async () => {
    signIn([])
    const list = vi.spyOn(apiClient.applications, 'list').mockResolvedValue([])
    wrap(<MatterBridgeDevicesPage />)

    await screen.findByText('Matter bridge settings are restricted')
    expect(list).not.toHaveBeenCalled()
    expect(apiClient.applications.types).not.toHaveBeenCalled()
  })

  it('says nothing once the bridge is deployed', async () => {
    const list = vi.spyOn(apiClient.applications, 'list').mockResolvedValue([DEPLOYED])
    wrap(<MatterBridgeDevicesPage />)

    await screen.findByText('No eligible devices')
    await waitFor(() => expect(list).toHaveBeenCalled())
    expect(screen.queryByTestId('matter-bridge-not-deployed')).not.toBeInTheDocument()
  })
})
