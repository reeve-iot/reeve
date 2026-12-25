import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { AppThemeProvider } from '../../lib/theme-provider'
import { server } from '../../test/server'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { PluginInstallDialog } from './PluginInstallDialog'
import { createdInstanceResponse } from './__testutils__/wizard'
import {
  consentPreviewWire,
  consentProjectionWire,
  orchestratorResponseWire,
} from '../../test/workloadWire'
import type {
  InstallPluginFromRepositoryRequest,
  PluginPoolResponse,
  PluginReleasePython,
} from '../../contracts/generated/plugins'

const REPO_ID = '11111111-1111-1111-1111-111111111111'
const PLUGIN_TYPE = 'acme/zwave'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

beforeEach(() => {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return { qc, ...render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  ) }
}

function captureInstall(response: Record<string, unknown> = { pluginTypeId: PLUGIN_TYPE, version: '1.0.0' }) {
  const bodies: InstallPluginFromRepositoryRequest[] = []
  server.use(
    http.post(`/api/plugins/repositories/${REPO_ID}/install`, async ({ request }) => {
      bodies.push((await request.json()) as InstallPluginFromRepositoryRequest)
      return HttpResponse.json(response)
    }),
  )
  return bodies
}

const NON_DEPLOYMENT_MANIFEST = JSON.stringify({
  pluginTypeId: 'acme/thermostat',
  version: '1.0.0',
  displayName: 'Acme Thermostat',
  permissions: ['devices.read'],
})

function deploymentManifest(): string {
  return JSON.stringify({
    pluginTypeId: PLUGIN_TYPE,
    version: '1.0.0',
    displayName: 'Acme Z-Wave',
    permissions: ['devices.read'],
    deployment: {
      schemaVersion: 1,
      workloads: [
        {
          id: 'zwave-adapter',
          displayName: 'Z-Wave Adapter',
          parameters: [
            { name: 'serialPort', type: 'devicePath', displayName: 'Serial port', required: true, default: '/dev/ttyUSB0' },
          ],
        },
      ],
    },
  })
}

const CREATED_INSTANCE_ID = '66666666-6666-4666-8666-666666666666'

function stubWizardEndpoints() {
  server.use(
    http.post('/api/plugins/instances', () =>
      HttpResponse.json(
        createdInstanceResponse({
          id: CREATED_INSTANCE_ID,
          pluginTypeId: PLUGIN_TYPE,
          pluginDisplayName: 'Acme Z-Wave',
          displayName: 'Acme Z-Wave',
        }),
      ),
    ),
    http.get('/api/workloads', () => HttpResponse.json({ instances: [], pluginHealth: [] })),
    http.post('/api/workloads/install-preview/consent', () =>
      HttpResponse.json(
        consentPreviewWire({
          repositoryId: REPO_ID,
          pluginTypeId: PLUGIN_TYPE,
          workloads: [
            consentProjectionWire({ workloadId: 'zwave-adapter', imageRef: 'ghcr.io/acme/zwave:1.0.0' }),
          ],
        }),
      ),
    ),
    http.get('/api/integrations/workload-orchestrator', () =>
      HttpResponse.json(orchestratorResponseWire()),
    ),
    http.post('/api/workloads/install-preview/preflight', () =>
      HttpResponse.json({
        ok: true,
        error: null,
        provider: 'kubernetes',
        workloads: [],
        allPassed: true,
        hasBlockingError: false,
      }),
    ),
  )
}

function stubRetainedVolumes(items: unknown[]) {
  server.use(http.get('/api/workloads/retained-volumes', () => HttpResponse.json({ items })))
}

const baseProps = {
  open: true,
  seedKey: 'seed-1',
  repositoryId: REPO_ID,
  version: '1.0.0',
  sha256: null,
  target: { kind: 'install' } as const,
  onClose: vi.fn(),
}


function poolFixture(id: string, isDefault: boolean): PluginPoolResponse {
  return {
    id,
    name: `${id} pool`,
    connected: true,
    since: '2026-05-20T10:00:00Z',
    build: '1.0.0',
    types: [],
    requiredProcesses: 1,
    isDefault,
  }
}

function listPools(pools: PluginPoolResponse[]) {
  server.use(http.get('/api/plugins/pools', () => HttpResponse.json(pools)))
}

async function openPoolChoices() {
  const picker = await screen.findByTestId('pool-picker')
  fireEvent.mouseDown(within(picker).getByRole('combobox'))
  return screen.findAllByRole('option')
}

describe('PluginInstallDialog — non-deployment plugin keeps the single-stage form', () => {
  it('renders the single-stage form (no stepper) and installs with NO workload fields', async () => {
    const bodies = captureInstall()

    wrap(<PluginInstallDialog {...baseProps} manifestJson={NON_DEPLOYMENT_MANIFEST} />)

    expect(await screen.findByTestId('install-submit')).toBeInTheDocument()
    expect(screen.getByTestId('install-no-instance-setup-notice')).toBeInTheDocument()
    expect(screen.queryByTestId('wizard-next')).not.toBeInTheDocument()
    expect(screen.queryByText('Prerequisites')).not.toBeInTheDocument()

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    const req = bodies[0]
    expect(req.workloadConsentAcknowledged).toBeUndefined()
    expect(req.deploymentParameters).toBeUndefined()
    expect(req.version).toBe('1.0.0')
    expect(req.grantedPermissions).toEqual(['devices.read'])
  })

  it('treats a malformed deployment ARRAY as a non-deployment plugin (single-stage form)', async () => {
    const arrayDeploymentManifest = JSON.stringify({
      pluginTypeId: 'acme/thermostat',
      version: '1.0.0',
      displayName: 'Acme Thermostat',
      permissions: ['devices.read'],
      deployment: [],
    })

    wrap(<PluginInstallDialog {...baseProps} manifestJson={arrayDeploymentManifest} />)

    expect(await screen.findByTestId('install-submit')).toBeInTheDocument()
    expect(screen.queryByTestId('wizard-next')).not.toBeInTheDocument()
    expect(screen.queryByText('Prerequisites')).not.toBeInTheDocument()
  })
})

describe('PluginInstallDialog — deployment plugin renders the wizard', () => {
  it('renders the stepper and gates Next until the current step reports canAdvance', async () => {
    stubWizardEndpoints()
    stubRetainedVolumes([])
    captureInstall()

    wrap(<PluginInstallDialog {...baseProps} manifestJson={deploymentManifest()} />)

    expect(await screen.findByText('Consent')).toBeInTheDocument()
    expect(screen.getByText('Provider')).toBeInTheDocument()
    expect(screen.getByText('Prerequisites')).toBeInTheDocument()
    expect(screen.getByText('Parameters')).toBeInTheDocument()
    expect(screen.getByText('Deploy')).toBeInTheDocument()
    expect(screen.queryByTestId('install-submit')).not.toBeInTheDocument()

    const next = screen.getByTestId('wizard-next')
    expect(next).toBeDisabled()

    await userEvent.click(await screen.findByTestId('consent-ack'))
    await waitFor(() => expect(next).toBeEnabled())
  })
})

describe('PluginInstallDialog — the pool a native plugin runs in', () => {
  it('aNativeInstallPreselectsTheDefaultPool', async () => {
    listPools([poolFixture('attic', false), poolFixture('main', true)])
    const bodies = captureInstall()

    wrap(<PluginInstallDialog {...baseProps} manifestJson={NON_DEPLOYMENT_MANIFEST} />)

    const picker = await screen.findByTestId('pool-picker')
    await waitFor(() => expect(within(picker).getByRole('combobox')).toHaveTextContent('main pool (main) - default'))
    const submit = screen.getByTestId('install-submit')
    await waitFor(() => expect(submit).toBeEnabled())
    await userEvent.click(submit)

    await waitFor(() => expect(bodies).toHaveLength(1))
    expect(bodies[0].poolId).toBe('main')
  })

  const PYTHON_MANIFEST = JSON.stringify({
    pluginTypeId: 'acme/thermostat',
    version: '1.0.0',
    displayName: 'Acme Thermostat',
    executable: 'python-plugin',
    python: { versions: ['3.15'] },
  })

  function serveRelease(python: PluginReleasePython) {
    server.use(http.get(`/api/plugins/repositories/${REPO_ID}/releases`, () => HttpResponse.json([{
      id: '22222222-2222-4222-8222-222222222222',
      repositoryId: REPO_ID,
      version: '1.0.0',
      releasedAtUtc: '2026-05-20T10:00:00Z',
      manifestJson: PYTHON_MANIFEST,
      assetDownloadUrl: 'registry.example/acme:1.0.0',
      sha256: 'a'.repeat(64),
      isYanked: false,
      createdAtUtc: '2026-05-20T10:00:00Z',
      platformRefusal: null,
      python,
    }])))
  }

  const mainUnfit = { poolId: 'main', reason: "The pool 'main' has Python 3.14. Choose Python 3.15 in the settings of the pool." }

  it('does not preselect a default pool without a fitting Python, says why, and installs into one that fits', async () => {
    listPools([{ ...poolFixture('main', true), python: 'Python 3.14' }, { ...poolFixture('attic', false), python: 'Python 3.15' }])
    serveRelease({ needed: 'Python 3.15', unfitPools: [mainUnfit], refusal: null })
    const bodies = captureInstall()

    wrap(<PluginInstallDialog {...baseProps} manifestJson={PYTHON_MANIFEST} />)

    const picker = await screen.findByTestId('pool-picker')
    expect(await within(picker).findByText('Choose the pool this plugin type runs in.')).toBeInTheDocument()
    expect(picker).toHaveTextContent('This version runs on Python 3.15.')
    expect(screen.getByTestId('install-submit')).toBeDisabled()

    const options = await openPoolChoices()
    const [main, attic] = ['main', 'attic'].map((id) => options.find((option) => option.textContent?.includes(`(${id})`)) as HTMLElement)
    expect(main).toHaveAttribute('aria-disabled', 'true')
    expect(main).toHaveTextContent('Python 3.14')
    expect(main).toHaveTextContent(mainUnfit.reason)
    expect(attic).not.toHaveAttribute('aria-disabled', 'true')
    expect(attic).toHaveTextContent('Python 3.15')
    await userEvent.click(attic)

    expect(within(picker).getByRole('combobox')).toHaveTextContent(/^attic pool \(attic\)$/)
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))
    await waitFor(() => expect(bodies).toHaveLength(1))
    expect(bodies[0].poolId).toBe('attic')
  })

  it('preselects the default pool when its Python fits', async () => {
    listPools([{ ...poolFixture('main', true), python: 'Python 3.15' }])
    serveRelease({ needed: 'Python 3.15', unfitPools: [], refusal: null })

    wrap(<PluginInstallDialog {...baseProps} manifestJson={PYTHON_MANIFEST} />)

    const picker = await screen.findByTestId('pool-picker')
    await waitFor(() => expect(within(picker).getByRole('combobox')).toHaveTextContent('main pool (main) - default'))
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
  })

  it('says what to change and leads to the pools when no pool has a fitting Python', async () => {
    const refusal = 'No pool has a Python this version runs on. Choose Python 3.15 in the settings of a pool.'
    listPools([{ ...poolFixture('main', true), python: 'Python 3.14' }])
    serveRelease({ needed: 'Python 3.15', unfitPools: [mainUnfit], refusal })

    wrap(<MemoryRouter><PluginInstallDialog {...baseProps} manifestJson={PYTHON_MANIFEST} /></MemoryRouter>)

    const notice = await screen.findByTestId('python-refusal')
    expect(notice).toHaveTextContent(refusal)
    expect(within(notice).getByRole('link', { name: 'Open the Pools tab' })).toHaveAttribute('href', '/app/admin/plugin-pools')
    expect(screen.getByTestId('install-submit')).toBeDisabled()
    expect(screen.getByTestId('install-submit')).toHaveAttribute('title', refusal)
  })

  it('sends the pool the operator picks instead of the default', async () => {
    listPools([poolFixture('attic', false), poolFixture('main', true)])
    const bodies = captureInstall()

    wrap(<PluginInstallDialog {...baseProps} manifestJson={NON_DEPLOYMENT_MANIFEST} />)

    const options = await openPoolChoices()
    await userEvent.click(options.find((option) => option.textContent?.includes('attic')) as HTMLElement)
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    expect(bodies[0].poolId).toBe('attic')
  })

  it('withoutADefaultTheInstallButtonWaitsForAChoice', async () => {
    listPools([poolFixture('attic', false), poolFixture('cellar', false)])
    const bodies = captureInstall()

    wrap(<PluginInstallDialog {...baseProps} manifestJson={NON_DEPLOYMENT_MANIFEST} />)

    const picker = await screen.findByTestId('pool-picker')
    expect(await within(picker).findByText('Choose the pool this plugin type runs in.')).toBeInTheDocument()
    const submit = screen.getByTestId('install-submit')
    expect(submit).toBeDisabled()
    expect(submit).toHaveAttribute('title', 'Choose the pool this plugin type runs in.')
    expect(within(picker).getByRole('combobox')).not.toHaveTextContent(/attic|cellar/)
    expect(bodies).toHaveLength(0)

    const options = await openPoolChoices()
    expect(options).toHaveLength(2)
    await userEvent.click(options.find((option) => option.textContent?.includes('cellar')) as HTMLElement)
    await waitFor(() => expect(submit).toBeEnabled())
    await userEvent.click(submit)

    await waitFor(() => expect(bodies).toHaveLength(1))
    expect(bodies[0].poolId).toBe('cellar')
  })

  it('whileThePoolsLoadTheInstallButtonSaysSoAndThenAllowsTheChoice', async () => {
    let release: () => void = () => {}
    const gate = new Promise<void>((resolve) => { release = resolve })
    server.use(http.get('/api/plugins/pools', async () => {
      await gate
      return HttpResponse.json([poolFixture('main', true)])
    }))

    wrap(<PluginInstallDialog {...baseProps} manifestJson={NON_DEPLOYMENT_MANIFEST} />)

    const submit = await screen.findByTestId('install-submit')
    expect(submit).toBeDisabled()
    expect(submit).toHaveAttribute('title', 'Reading the plugin pools.')
    release()
    await waitFor(() => expect(submit).toBeEnabled())
    expect(submit).not.toHaveAttribute('title')
  })

  it('aFailedPoolListBlocksTheInstallWithTheReasonThatPoolsCouldNotBeRead', async () => {
    server.use(http.get('/api/plugins/pools', () => HttpResponse.json({ error: 'internal_error' }, { status: 500 })))

    wrap(<PluginInstallDialog {...baseProps} manifestJson={NON_DEPLOYMENT_MANIFEST} />)

    const picker = await screen.findByTestId('pool-picker')
    expect(await within(picker).findByText(/plugin pools could not be read/)).toBeInTheDocument()
    const submit = screen.getByTestId('install-submit')
    expect(submit).toBeDisabled()
    expect(submit).toHaveAttribute('title', expect.stringContaining('plugin pools could not be read'))
    expect(within(picker).queryByText('Choose the pool this plugin type runs in.')).not.toBeInTheDocument()
  })

  it('aDeploymentInstallAsksForThePoolAndSendsIt', async () => {
    listPools([poolFixture('attic', false), poolFixture('main', true)])
    stubWizardEndpoints()
    stubRetainedVolumes([])
    const bodies = captureInstall()

    wrap(<PluginInstallDialog {...baseProps} manifestJson={deploymentManifest()} />)

    const picker = await screen.findByTestId('pool-picker')
    await waitFor(() => expect(within(picker).getByRole('combobox')).toHaveTextContent('main pool (main) - default'))
    await userEvent.click(await screen.findByTestId('consent-ack'))
    for (let step = 0; step < 4; step += 1) {
      const next = screen.getByTestId('wizard-next')
      await waitFor(() => expect(next).toBeEnabled())
      await userEvent.click(next)
    }
    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    expect(bodies[0].poolId).toBe('main')
  })

  it('aDeploymentInstallWithoutADefaultCannotAdvanceUntilAPoolIsChosen', async () => {
    listPools([poolFixture('attic', false)])
    stubWizardEndpoints()
    stubRetainedVolumes([])
    captureInstall()

    wrap(<PluginInstallDialog {...baseProps} manifestJson={deploymentManifest()} />)

    const picker = await screen.findByTestId('pool-picker')
    expect(await within(picker).findByText('Choose the pool this plugin type runs in.')).toBeInTheDocument()
    await userEvent.click(await screen.findByTestId('consent-ack'))
    const next = screen.getByTestId('wizard-next')
    expect(next).toBeDisabled()
    expect(within(picker).getByRole('combobox')).not.toHaveTextContent(/attic|cellar/)

    const options = await openPoolChoices()
    await userEvent.click(options[0])
    await waitFor(() => expect(next).toBeEnabled())
  })
})

describe('PluginInstallDialog — deployment install-request assembly', () => {
  async function driveToDeployAndInstall(retained: unknown[]) {
    stubWizardEndpoints()
    stubRetainedVolumes(retained)
    const bodies = captureInstall()

    const { qc } = wrap(<PluginInstallDialog {...baseProps} manifestJson={deploymentManifest()} />)

    await userEvent.click(await screen.findByTestId('consent-ack'))
    let next = screen.getByTestId('wizard-next')
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)

    next = screen.getByTestId('wizard-next')
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)

    await screen.findByTestId('param-field-serialPort')
    next = screen.getByTestId('wizard-next')
    await waitFor(() => expect(next).toBeEnabled())

    async function proceedToDeploy() {
      let step = screen.getByTestId('wizard-next')
      await waitFor(() => expect(step).toBeEnabled())
      await userEvent.click(step)
      step = screen.getByTestId('wizard-next')
      await waitFor(() => expect(step).toBeEnabled())
      await userEvent.click(step)
      await screen.findByTestId('workload-deploy-button')
    }

    return { next, bodies, qc, proceedToDeploy }
  }

  it('adds existingClaim.{volumeId}=resourceName for a RESTORED volume and nothing for FRESH', async () => {
    const retained = [
      {
        id: '44444444-4444-4444-4444-444444444444',
        volumeId: 'state',
        pluginTypeId: PLUGIN_TYPE,
        workloadId: 'zwave-adapter',
        resourceName: 'reeve-wl-zwave-zwave-adapter-state-abcd1234',
        criticality: 'Critical',
        criticalityDescription: 'the network mesh',
        size: '256Mi',
        provider: 'Kubernetes',
        sourceWorkloadInstanceId: '55555555-5555-5555-5555-555555555555',
        retainedAtUtc: '2026-01-01T00:00:00Z',
      },
    ]
    const { bodies, proceedToDeploy } = await driveToDeployAndInstall(retained)

    const restore = await screen.findByTestId(`retained-restore-${retained[0].id}`)
    await userEvent.click(within(restore).getByRole('radio', { name: /restore previous data/i }))

    await proceedToDeploy()

    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    const req = bodies[0]
    expect(req.workloadConsentAcknowledged).toBe(true)
    expect(req.deploymentParameters).toMatchObject({
      serialPort: '/dev/ttyUSB0',
      'existingClaim.state': 'reeve-wl-zwave-zwave-adapter-state-abcd1234',
    })
  })

  it('binds the SNAPSHOTTED resourceName even after the retained-volumes cache is evicted', async () => {
    const retained = [
      {
        id: '44444444-4444-4444-4444-444444444444',
        volumeId: 'state',
        pluginTypeId: PLUGIN_TYPE,
        workloadId: 'zwave-adapter',
        resourceName: 'reeve-wl-zwave-zwave-adapter-state-abcd1234',
        criticality: 'Critical',
        criticalityDescription: 'the network mesh',
        size: '256Mi',
        provider: 'Kubernetes',
        sourceWorkloadInstanceId: '55555555-5555-5555-5555-555555555555',
        retainedAtUtc: '2026-01-01T00:00:00Z',
      },
    ]
    const { bodies, qc, proceedToDeploy } = await driveToDeployAndInstall(retained)

    const restore = await screen.findByTestId(`retained-restore-${retained[0].id}`)
    await userEvent.click(within(restore).getByRole('radio', { name: /restore previous data/i }))

    await proceedToDeploy()

    qc.clear()

    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    const req = bodies[0]
    expect(req.deploymentParameters).toMatchObject({
      'existingClaim.state': 'reeve-wl-zwave-zwave-adapter-state-abcd1234',
    })
    expect(req.deploymentParameters!['existingClaim.state']).not.toBe('state')
  })

  it('emits TWO existingClaim bindings when restoring two volumes of the SAME workload', async () => {
    const retained = [
      {
        id: '44444444-4444-4444-4444-444444444444',
        volumeId: 'state',
        pluginTypeId: PLUGIN_TYPE,
        workloadId: 'zwave-adapter',
        resourceName: 'reeve-wl-zwave-zwave-adapter-state-abcd1234',
        criticality: 'Critical',
        criticalityDescription: 'the network mesh',
        size: '256Mi',
        provider: 'Kubernetes',
        sourceWorkloadInstanceId: '55555555-5555-5555-5555-555555555555',
        retainedAtUtc: '2026-01-01T00:00:00Z',
      },
      {
        id: '66666666-6666-6666-6666-666666666666',
        volumeId: 'cache',
        pluginTypeId: PLUGIN_TYPE,
        workloadId: 'zwave-adapter',
        resourceName: 'reeve-wl-zwave-zwave-adapter-cache-abcd1234',
        criticality: 'Important',
        criticalityDescription: 'a warm cache',
        size: '128Mi',
        provider: 'Kubernetes',
        sourceWorkloadInstanceId: '55555555-5555-5555-5555-555555555555',
        retainedAtUtc: '2026-01-01T00:00:00Z',
      },
    ]
    const { bodies, proceedToDeploy } = await driveToDeployAndInstall(retained)

    const stateCard = await screen.findByTestId(`retained-restore-${retained[0].id}`)
    const cacheCard = await screen.findByTestId(`retained-restore-${retained[1].id}`)
    await userEvent.click(within(stateCard).getByRole('radio', { name: /restore previous data/i }))
    await userEvent.click(within(cacheCard).getByRole('radio', { name: /restore previous data/i }))

    await proceedToDeploy()
    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    const req = bodies[0]
    expect(req.deploymentParameters).toMatchObject({
      serialPort: '/dev/ttyUSB0',
      'existingClaim.state': 'reeve-wl-zwave-zwave-adapter-state-abcd1234',
      'existingClaim.cache': 'reeve-wl-zwave-zwave-adapter-cache-abcd1234',
    })
  })

  it('recovers from a transient install error via Retry without redoing the wizard', async () => {
    stubWizardEndpoints()
    stubRetainedVolumes([])
    let installCalls = 0
    const bodies: InstallPluginFromRepositoryRequest[] = []
    server.use(
      http.post(`/api/plugins/repositories/${REPO_ID}/install`, async ({ request }) => {
        installCalls += 1
        bodies.push((await request.json()) as InstallPluginFromRepositoryRequest)
        if (installCalls === 1) {
          return HttpResponse.json({ title: 'boom' }, { status: 500 })
        }
        return HttpResponse.json({ pluginTypeId: PLUGIN_TYPE, version: '1.0.0' })
      }),
    )

    wrap(<PluginInstallDialog {...baseProps} manifestJson={deploymentManifest()} />)

    await userEvent.click(await screen.findByTestId('consent-ack'))
    let next = screen.getByTestId('wizard-next')
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)
    next = screen.getByTestId('wizard-next')
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)
    await screen.findByTestId('param-field-serialPort')
    next = screen.getByTestId('wizard-next')
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)
    next = screen.getByTestId('wizard-next')
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)

    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))
    await waitFor(() => expect(installCalls).toBe(1))
    await screen.findByTestId('workload-deploy-error')

    await userEvent.click(await screen.findByTestId('workload-deploy-retry'))
    await waitFor(() => expect(installCalls).toBe(2))
    await screen.findByTestId('workload-deploy-status')
    expect(bodies[1]).toMatchObject({ deploymentParameters: { serialPort: '/dev/ttyUSB0' } })
  })

  it('adds NO existingClaim key when the operator chooses to start FRESH', async () => {
    const retained = [
      {
        id: '44444444-4444-4444-4444-444444444444',
        volumeId: 'state',
        pluginTypeId: PLUGIN_TYPE,
        workloadId: 'zwave-adapter',
        resourceName: 'reeve-wl-zwave-zwave-adapter-state-abcd1234',
        criticality: 'Critical',
        criticalityDescription: 'the network mesh',
        size: '256Mi',
        provider: 'Kubernetes',
        sourceWorkloadInstanceId: '55555555-5555-5555-5555-555555555555',
        retainedAtUtc: '2026-01-01T00:00:00Z',
      },
    ]
    const { bodies, proceedToDeploy } = await driveToDeployAndInstall(retained)

    const restore = await screen.findByTestId(`retained-restore-${retained[0].id}`)
    await userEvent.click(within(restore).getByRole('radio', { name: /start fresh/i }))

    await proceedToDeploy()
    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(bodies).toHaveLength(1))
    const req = bodies[0]
    expect(req.workloadConsentAcknowledged).toBe(true)
    expect(req.deploymentParameters).toMatchObject({ serialPort: '/dev/ttyUSB0' })
    expect(Object.keys(req.deploymentParameters ?? {})).not.toContain('existingClaim.state')
  })
})
