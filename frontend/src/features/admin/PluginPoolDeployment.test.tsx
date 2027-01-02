import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { setupUser } from '../../test/userEvent'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import type {
  Application,
  ApplicationPreviewResponse,
  ApplicationType,
  PluginPoolsUpdatePreviewResponse,
  PluginPoolUpdatePreview,
} from '../../contracts/generated/applications'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'
import type { WorkloadInstanceDetailResponse } from '../../contracts/generated/workloads'
import { PluginPoolsPage } from './PluginPoolsPage'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { changesFrom } from '../../test/changes'

const POOL_DEPLOYMENT_JSON = JSON.stringify({
  schemaVersion: 1,
  workloads: [
    {
      id: 'plugin-pool',
      displayName: 'Plugin pool',
      description: 'Runs the native plugin types placed in the pool, in a process of its own that talks to the backend over a private session.',
      image: { component: 'plugin-pool' },
      kind: 'service',
      resources: { requests: { cpu: '100m', memory: '256Mi' }, limits: { cpu: '2000m', memory: '1024Mi' } },
      health: { mode: 'http', http: { port: 8081, readinessPath: '/healthz' } },
      scratch: [
        { mountPath: '/var/lib/reeve', size: '2Gi', medium: 'disk' },
        { mountPath: '/tmp', size: '1Gi' },
      ],
      parameters: [
        {
          name: 'security.runAsUser',
          type: 'integer',
          required: true,
          default: 1654,
          displayName: 'User ID',
          description: 'The numeric user the pool runs as on this host.',
        },
        {
          name: 'security.fsGroup',
          type: 'integer',
          required: true,
          default: 1654,
          displayName: 'File group ID',
          description: "The numeric group that owns the pool's writable directories.",
        },
        {
          name: 'security.readOnlyRootFilesystem',
          type: 'boolean',
          default: 'true',
          displayName: 'Read-only root filesystem',
        },
      ],
      env: [
        { name: 'REEVE_POOL_URL', from: 'bootstrap:backendBaseUrl' },
        { name: 'REEVE_POOL_FILES_DIR', from: 'literal:/var/lib/reeve' },
        { name: 'XDG_CACHE_HOME', from: 'literal:/tmp/.cache' },
      ],
      extensions: { reeve: { protocol: { version: '1', minSupported: '1' } } },
    },
  ],
})

const POOL_TYPE: ApplicationType = {
  typeId: 'plugin-pool',
  displayName: 'Plugin pool',
  version: '1.0.0',
  singleton: false,
  deploymentJson: POOL_DEPLOYMENT_JSON,
}

const GARAGE_APP_ID = 'aaaaaaaa-0000-4000-8000-000000000001'
const SHED_APP_ID = 'aaaaaaaa-0000-4000-8000-000000000002'
const GARAGE_ROW_ID = 'bbbbbbbb-0000-4000-8000-000000000001'
const SHED_ROW_ID = 'bbbbbbbb-0000-4000-8000-000000000002'

const GARAGE_APP: Application = {
  id: GARAGE_APP_ID,
  typeId: 'plugin-pool',
  displayName: 'Garage pool',
  enabled: true,
  createdAtUtc: '2026-12-15T10:00:00+00:00',
  version: '1.0.0',
  deploymentJson: POOL_DEPLOYMENT_JSON,
  availableVersion: null,
  updateIntentId: null,
  workloads: [{ workloadInstanceId: GARAGE_ROW_ID, workloadId: 'plugin-pool', state: 'Healthy' }],
}

const SHED_APP: Application = {
  ...GARAGE_APP,
  id: SHED_APP_ID,
  displayName: 'Shed pool',
  workloads: [{ workloadInstanceId: SHED_ROW_ID, workloadId: 'plugin-pool', state: 'Deploying' }],
}

const OTHER_APP: Application = {
  ...GARAGE_APP,
  id: 'aaaaaaaa-0000-4000-8000-000000000003',
  typeId: 'matter-bridge',
  displayName: 'Matter bridge',
  workloads: [{ workloadInstanceId: 'bbbbbbbb-0000-4000-8000-000000000003', workloadId: 'matter-bridge', state: 'Healthy' }],
}

const GARAGE_POOL: PluginPoolResponse = {
  isDefault: true,
  id: 'garage',
  name: 'Garage pool',
  connected: true,
  since: '2026-12-15T10:01:00Z',
  build: '1.0.0',
  types: [],
  requiredProcesses: 1,
  replicas: 1,
  activeReplicas: null,
  applicationId: GARAGE_APP_ID,
}

const SHED_POOL: PluginPoolResponse = {
  ...GARAGE_POOL,
  isDefault: false,
  id: 'shed',
  name: 'Shed pool',
  connected: false,
  since: null,
  build: null,
  applicationId: SHED_APP_ID,
}

const LEGACY_POOL: PluginPoolResponse = {
  ...GARAGE_POOL,
  isDefault: false,
  id: 'attic',
  name: 'Attic pool',
  connected: false,
  since: null,
  build: null,
  applicationId: null,
}

const PREVIEW: ApplicationPreviewResponse = {
  consent: {
    ok: true,
    error: null,
    repositoryId: '00000000-0000-0000-0000-000000000000',
    version: '1.0.0',
    pluginTypeId: 'plugin-pool',
    provider: 'docker',
    requiresApprove: true,
    workloads: [],
  },
  requirementsFingerprint: 'fingerprint-1',
  requiresPrivilegedInstall: false,
}

const GARAGE_DETAIL: WorkloadInstanceDetailResponse = {
  instance: {
    id: GARAGE_ROW_ID,
    pluginInstanceId: GARAGE_APP_ID,
    pluginTypeId: 'plugin-pool',
    workloadId: 'plugin-pool',
    kind: null,
    provider: 'docker',
    state: 'Healthy',
    stateReason: 'None',
    stateMessage: null,
    provisioningPercent: null,
    desiredSpecHash: 'spec-1',
    appliedSpecHash: 'spec-1',
    degradations: [],
    observeOnly: false,
    restartCount: 0,
    lastHealthyAtUtc: null,
    resolvedParameters: {
      'security.runAsUser': '2100',
      'security.fsGroup': '2100',
      'security.readOnlyRootFilesystem': 'true',
    },
  },
  status: null,
  recentEvents: [],
  reservedParameters: [],
}

function poolUpdate(applicationId: string, poolId: string, poolName: string): PluginPoolUpdatePreview {
  return {
    applicationId,
    poolId,
    poolName,
    enabled: true,
    lastUpdateFailed: false,
    consent: { ...PREVIEW.consent, version: '1.1.0' },
    requirementsFingerprint: `fingerprint-${poolId}`,
    widensConsent: false,
    requiresPrivilegedInstall: false,
  }
}

const POOLS_UPDATE: PluginPoolsUpdatePreviewResponse = {
  fromVersion: '1.0.0',
  toVersion: '1.1.0',
  deploymentJson: POOL_DEPLOYMENT_JSON,
  automatic: false,
  pools: [
    { ...poolUpdate(GARAGE_APP_ID, 'garage', 'Garage pool'), widensConsent: true },
    poolUpdate(SHED_APP_ID, 'shed', 'Shed pool'),
  ],
}

interface Recorded {
  previews: unknown[]
  deploys: unknown[]
  enabled: Array<{ id: string; body: unknown }>
  parameters: unknown[]
  poolUpdates: unknown[]
}

let recorded: Recorded
let pools: PluginPoolResponse[]
let applications: Application[]
let types: ApplicationType[]
let poolsUpdate: PluginPoolsUpdatePreviewResponse | null

function refusal(status: number, errorCode: string, detail: string) {
  return HttpResponse.json({ title: 'Refused', detail, status, errorCode }, { status })
}

function serve(
  deployResponse: () => Response = () => {
    pools = [...pools, SHED_POOL]
    applications = [...applications, SHED_APP]
    return HttpResponse.json(SHED_POOL, { status: 201 })
  },
) {
  server.use(
    http.get('/api/plugins/pools/unplaced', () => HttpResponse.json([])),
    http.get('/api/plugins/pools/update', () =>
      poolsUpdate ? HttpResponse.json(poolsUpdate) : new HttpResponse(null, { status: 204 })),
    http.post('/api/plugins/pools/update', async ({ request }) => {
      recorded.poolUpdates.push(await request.json())
      applications = applications.map((candidate) =>
        candidate.typeId === 'plugin-pool'
          ? { ...candidate, availableVersion: '1.1.0', updateIntentId: 'cccccccc-0000-4000-8000-000000000009' }
          : candidate)
      poolsUpdate = null
      return HttpResponse.json({ cohortId: 'dddddddd-0000-4000-8000-000000000001' }, { status: 202 })
    }),
    http.get('/api/plugins/pools', () => HttpResponse.json(pools)),
    http.post('/api/plugins/pools', async ({ request }) => {
      recorded.deploys.push(await request.json())
      return deployResponse()
    }),
    http.get('/api/applications/types', () => HttpResponse.json(types)),
    http.get('/api/applications', () => HttpResponse.json(applications)),
    http.post('/api/applications/types/plugin-pool/preview', async ({ request }) => {
      recorded.previews.push(await request.json())
      return HttpResponse.json(PREVIEW)
    }),
    http.put('/api/applications/:id/enabled', async ({ params, request }) => {
      const body = (await request.json()) as { enabled: boolean }
      recorded.enabled.push({ id: String(params.id), body })
      applications = applications.map((candidate) =>
        candidate.id === params.id ? { ...candidate, enabled: body.enabled } : candidate)
      return HttpResponse.json(applications.find((candidate) => candidate.id === params.id))
    }),
    http.get(`/api/workloads/${GARAGE_ROW_ID}`, () => HttpResponse.json(GARAGE_DETAIL)),
    http.put(`/api/workloads/${GARAGE_ROW_ID}/parameters`, async ({ request }) => {
      recorded.parameters.push(await request.json())
      return new HttpResponse(null, { status: 204 })
    }),
  )
}

function signIn(permissions = [...buildUser().permissions, 'workloads.approve']) {
  useAuthStore.setState({ user: buildUser(permissions), status: 'authenticated' })
}

async function openDeployDialog(user: ReturnType<typeof setupUser>) {
  await user.click(await screen.findByRole('button', { name: /^deploy pool$/i }))
  return screen.findByRole('dialog', { name: /deploy a pool/i })
}

async function fillIdentity(user: ReturnType<typeof setupUser>, dialog: HTMLElement, id: string, name: string) {
  await user.type(within(dialog).getByLabelText(/pool id/i), id)
  await user.type(within(dialog).getByLabelText(/pool name/i), name)
}

beforeEach(() => {
  recorded = { previews: [], deploys: [], enabled: [], parameters: [], poolUpdates: [] }
  pools = [GARAGE_POOL]
  applications = [GARAGE_APP, OTHER_APP]
  types = [POOL_TYPE]
  poolsUpdate = null
  signIn()
  serve()
})

describe('Deploying a plugin pool', () => {
  it('offers the settings of the pool type with their defaults, read from its baseline preview', async () => {
    const user = setupUser()
    render(<PluginPoolsPage />)

    const dialog = await openDeployDialog(user)

    expect(await within(dialog).findByLabelText(/^User ID/)).toHaveValue(1654)
    expect(within(dialog).getByLabelText(/^File group ID/)).toHaveValue(1654)
    await waitFor(() => expect(recorded.previews).toEqual([{}]))
  })

  it('asks for an id and a name before it reviews anything', async () => {
    const user = setupUser()
    render(<PluginPoolsPage />)

    const dialog = await openDeployDialog(user)
    await user.click(await within(dialog).findByRole('button', { name: 'Review deployment' }))

    expect(await within(dialog).findByText('The pool needs an id and a name.')).toBeInTheDocument()
    expect(recorded.previews).toEqual([{}])
    expect(within(dialog).queryByTestId('pool-deploy-review')).not.toBeInTheDocument()
  })

  it('deploys the pool with the replica count the admin chose', async () => {
    const user = setupUser()
    render(<PluginPoolsPage />)

    const dialog = await openDeployDialog(user)
    await fillIdentity(user, dialog, 'shed', 'Shed pool')
    const replicas = within(dialog).getByLabelText('Replicas')
    expect(replicas).toHaveValue(1)
    await user.clear(replicas)
    await user.type(replicas, '3')
    await user.click(await within(dialog).findByRole('button', { name: 'Review deployment' }))
    await user.click(await within(dialog).findByTestId('pool-deploy'))

    await waitFor(() => expect(recorded.deploys).toHaveLength(1))
    expect(recorded.deploys[0]).toMatchObject({ id: 'shed', replicas: 3 })
  })

  it.each(['0', '21', '', '2.5'])('refuses to review a deployment whose replica count is "%s"', async (text) => {
    const user = setupUser()
    render(<PluginPoolsPage />)

    const dialog = await openDeployDialog(user)
    await fillIdentity(user, dialog, 'shed', 'Shed pool')
    const replicas = within(dialog).getByLabelText('Replicas')
    await user.clear(replicas)
    if (text !== '') await user.type(replicas, text)
    await user.click(await within(dialog).findByRole('button', { name: 'Review deployment' }))

    expect(within(dialog).getByText('The replica count is a whole number from 1 to 20.')).toBeInTheDocument()
    expect(recorded.previews).toEqual([{}])
    expect(within(dialog).queryByTestId('pool-deploy-review')).not.toBeInTheDocument()
  })

  it('reviews the chosen settings, deploys the pool with the fingerprint the review returned and lists it', async () => {
    const user = setupUser()
    render(<PluginPoolsPage />)

    const dialog = await openDeployDialog(user)
    await fillIdentity(user, dialog, ' shed ', 'Shed pool')
    const runAs = await within(dialog).findByLabelText(/^User ID/)
    await user.clear(runAs)
    await user.type(runAs, '2000')
    await user.click(within(dialog).getByRole('button', { name: 'Review deployment' }))

    const review = await within(dialog).findByTestId('pool-deploy-review')
    expect(within(review).getByText('Review what the pool shed needs')).toBeInTheDocument()
    const parameters = {
      'security.runAsUser': '2000',
      'security.fsGroup': '1654',
      'security.readOnlyRootFilesystem': 'true',
    }
    expect(recorded.previews.at(-1)).toEqual({ parameters })
    await user.click(within(dialog).getByTestId('pool-deploy'))

    const card = await screen.findByTestId('pool-shed')
    expect(recorded.deploys).toEqual([
      { id: 'shed', name: 'Shed pool', replicas: 1, parameters, requirementsFingerprint: 'fingerprint-1' },
    ])
    await changesFrom()('PluginPool')
    await waitFor(() => expect(screen.queryByRole('dialog', { name: /deploy a pool/i })).not.toBeInTheDocument())
    expect(await within(card).findByText('Deploying', { selector: '.MuiChip-label' })).toBeInTheDocument()
  })

  it('keeps the id, the name and the settings when the operator goes back from the review', async () => {
    const user = setupUser()
    render(<PluginPoolsPage />)

    const dialog = await openDeployDialog(user)
    await fillIdentity(user, dialog, 'shed', 'Shed pool')
    const group = await within(dialog).findByLabelText(/^File group ID/)
    await user.clear(group)
    await user.type(group, '3000')
    await user.click(within(dialog).getByRole('button', { name: 'Review deployment' }))
    await within(dialog).findByTestId('pool-deploy-review')
    await user.click(within(dialog).getByRole('button', { name: 'Back' }))

    expect(await within(dialog).findByLabelText(/^File group ID/)).toHaveValue(3000)
    expect(within(dialog).getByLabelText(/pool id/i)).toHaveValue('shed')
    expect(within(dialog).getByLabelText(/pool name/i)).toHaveValue('Shed pool')
  })

  it('shows why the backend refused the pool and keeps the dialog open', async () => {
    const user = setupUser()
    serve(() => refusal(409, 'pool_exists', "The pool 'garage' already exists."))
    render(<PluginPoolsPage />)

    const dialog = await openDeployDialog(user)
    await fillIdentity(user, dialog, 'garage', 'Garage again')
    await user.click(await within(dialog).findByRole('button', { name: 'Review deployment' }))
    await user.click(await within(dialog).findByTestId('pool-deploy'))

    expect(await within(dialog).findByTestId('pool-deploy-error')).toHaveTextContent("The pool 'garage' already exists.")
    expect(screen.getByRole('dialog', { name: /deploy a pool/i })).toBeInTheDocument()
    expect(within(dialog).getByTestId('pool-deploy')).toBeEnabled()
  })

  it('offers the settings once a retry reads what a pool needs', async () => {
    const user = setupUser()
    server.use(
      http.post(
        '/api/applications/types/plugin-pool/preview',
        () => refusal(504, 'timeout', 'The preview timed out.'),
        { once: true },
      ),
    )
    render(<PluginPoolsPage />)
    const dialog = await openDeployDialog(user)
    expect(await within(dialog).findByText('The preview timed out.')).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Review deployment' })).toBeDisabled()

    await user.click(within(dialog).getByRole('button', { name: 'Retry' }))

    expect(await within(dialog).findByLabelText(/^User ID/)).toHaveValue(1654)
    expect(within(dialog).queryByText('The preview timed out.')).not.toBeInTheDocument()
  })

  it('shows why the settings could not be reviewed and keeps them open', async () => {
    const user = setupUser()
    render(<PluginPoolsPage />)
    const dialog = await openDeployDialog(user)
    await within(dialog).findByLabelText(/^User ID/)
    await fillIdentity(user, dialog, 'shed', 'Shed pool')
    server.use(
      http.post('/api/applications/types/plugin-pool/preview', () =>
        refusal(400, 'invalid_parameters', 'The user ID is not allowed.')),
    )

    await user.click(within(dialog).getByRole('button', { name: 'Review deployment' }))

    expect(await within(dialog).findByText('The user ID is not allowed.')).toBeInTheDocument()
    expect(within(dialog).queryByTestId('pool-deploy-review')).not.toBeInTheDocument()
  })

  it('says it is deploying and lets nobody deploy twice or go back meanwhile', async () => {
    const user = setupUser()
    let release: () => void = () => {}
    const held = new Promise<void>((resolve) => { release = resolve })
    server.use(
      http.post('/api/plugins/pools', async () => {
        await held
        return HttpResponse.json(SHED_POOL, { status: 201 })
      }),
    )
    render(<PluginPoolsPage />)
    const dialog = await openDeployDialog(user)
    await within(dialog).findByLabelText(/^User ID/)
    await fillIdentity(user, dialog, 'shed', 'Shed pool')
    await user.click(within(dialog).getByRole('button', { name: 'Review deployment' }))

    await user.click(await within(dialog).findByTestId('pool-deploy'))

    await waitFor(() => expect(within(dialog).getByTestId('pool-deploy')).toHaveTextContent('Deploying…'))
    expect(within(dialog).getByTestId('pool-deploy')).toBeDisabled()
    expect(within(dialog).getByRole('button', { name: 'Back' })).toBeDisabled()
    release()
  })

  it('does not deploy without the workloads.approve permission', async () => {
    const user = setupUser()
    signIn(['integrations.manage'])
    render(<PluginPoolsPage />)

    const dialog = await openDeployDialog(user)
    await fillIdentity(user, dialog, 'shed', 'Shed pool')
    await user.click(await within(dialog).findByRole('button', { name: 'Review deployment' }))

    expect(await within(dialog).findByTestId('pool-deploy')).toBeDisabled()
  })

  it('says so when this build has no pool type to deploy', async () => {
    const user = setupUser()
    types = []
    render(<PluginPoolsPage />)

    const dialog = await openDeployDialog(user)

    expect(within(dialog).getByText('This build of Reeve cannot deploy a plugin pool.')).toBeInTheDocument()
    expect(within(dialog).queryByRole('button', { name: 'Review deployment' })).not.toBeInTheDocument()
  })
})

describe('The deployment of a pool', () => {
  it('shows that it runs, the state of its workload and its version', async () => {
    render(<PluginPoolsPage />)

    const section = await screen.findByTestId('pool-garage-application')
    expect(within(section).getByText('Running', { selector: '.MuiChip-label' })).toBeInTheDocument()
    expect(within(section).getByText('Healthy', { selector: '.MuiChip-label' })).toBeInTheDocument()
    expect(within(section).getByText('Version 1.0.0')).toBeInTheDocument()
  })

  it('stops a running pool and starts a stopped one', async () => {
    const user = setupUser()
    render(<PluginPoolsPage />)

    await user.click(await screen.findByRole('button', { name: 'Stop Garage pool' }))
    await changesFrom()('PluginPool')
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Stop' }))

    const start = await screen.findByRole('button', { name: 'Start Garage pool' })
    expect(within(screen.getByTestId('pool-garage-application')).getByText('Stopped', { selector: '.MuiChip-label' }))
      .toBeInTheDocument()
    await user.click(start)

    await changesFrom()('PluginPool')
    await screen.findByRole('button', { name: 'Stop Garage pool' })
    expect(recorded.enabled).toEqual([
      { id: GARAGE_APP_ID, body: { enabled: false } },
      { id: GARAGE_APP_ID, body: { enabled: true } },
    ])
  })

  it('names the plugins that a stop takes down and stops nothing when it is cancelled', async () => {
    pools = [{
      ...GARAGE_POOL,
      types: [
        { pluginTypeId: 'sonoff', displayName: 'Sonoff', instances: [] },
        { pluginTypeId: 'matter', displayName: null, instances: [] },
      ],
    }]
    const user = setupUser()
    render(<PluginPoolsPage />)

    await user.click(await screen.findByRole('button', { name: 'Stop Garage pool' }))

    const dialog = await screen.findByRole('dialog')
    expect(dialog).toHaveTextContent('their devices do not answer until you start the pool again: Sonoff, matter.')
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(recorded.enabled).toEqual([])
  })

  it('opens its settings with the values it runs with and saves them', async () => {
    const user = setupUser()
    render(<PluginPoolsPage />)

    const toggle = await screen.findByRole('button', { name: 'Settings of Garage pool' })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByLabelText(/^User ID/)).not.toBeInTheDocument()
    await user.click(toggle)

    expect(toggle).toHaveAttribute('aria-expanded', 'true')
    expect(toggle).toHaveTextContent('Hide settings')
    const runAs = await screen.findByLabelText(/^User ID/)
    await waitFor(() => expect(runAs).toHaveValue(2100))
    await user.clear(runAs)
    await user.type(runAs, '2200')
    await user.click(screen.getByRole('button', { name: 'Save parameters' }))

    await waitFor(() =>
      expect(recorded.parameters).toEqual([
        {
          parameters: {
            'security.runAsUser': '2200',
            'security.fsGroup': '2100',
            'security.readOnlyRootFilesystem': 'true',
          },
        },
      ]))

    await user.click(toggle)
    await waitFor(() => expect(screen.queryByLabelText(/^User ID/)).not.toBeInTheDocument())
  })

  it('explains the Python of the pool and its download address, and saves both', async () => {
    const user = setupUser()
    const deployment = JSON.parse(POOL_DEPLOYMENT_JSON) as { workloads: Array<{ parameters: unknown[] }> }
    deployment.workloads[0].parameters.push(
      {
        name: 'python', type: 'enum', required: true, default: 'none', enumValues: ['none', '3.15'],
        enumLabels: { none: 'No Python', '3.15': 'Python 3.15' }, displayName: 'Python', description: 'The Python of the pool.',
      },
      { name: 'pythonSource', type: 'text', displayName: 'Python download address', description: 'Empty means github.com.' },
    )
    applications = [{ ...GARAGE_APP, deploymentJson: JSON.stringify(deployment) }]
    render(<PluginPoolsPage />)

    await user.click(await screen.findByRole('button', { name: 'Settings of Garage pool' }))
    const python = await screen.findByRole('combobox', { name: /^Python/ })
    expect(python).toHaveAccessibleDescription('The Python of the pool.')
    expect(screen.getByLabelText('Python download address')).toHaveAccessibleDescription('Empty means github.com.')
    await user.click(python)
    await user.click(await screen.findByRole('option', { name: 'Python 3.15' }))
    await user.type(screen.getByLabelText('Python download address'), 'https://mirror.example/python')
    await user.click(screen.getByRole('button', { name: 'Save parameters' }))

    await waitFor(() => expect(recorded.parameters).toHaveLength(1))
    expect(recorded.parameters[0]).toMatchObject({ parameters: { python: '3.15', pythonSource: 'https://mirror.example/python' } })
  })

  it('warns that a pool Reeve did not deploy cannot connect and offers it no new token', async () => {
    pools = [GARAGE_POOL, LEGACY_POOL]
    render(<PluginPoolsPage />)

    const card = await screen.findByTestId('pool-attic')
    expect(within(card).getByTestId('pool-attic-not-deployed'))
      .toHaveTextContent('Reeve did not deploy this pool, so it cannot connect.')
    expect(within(card).getByRole('button', { name: /new token for attic pool/i })).toBeDisabled()
    expect(within(card).queryByRole('button', { name: /start attic pool|stop attic pool/i })).not.toBeInTheDocument()
    expect(within(screen.getByTestId('pool-garage')).getByRole('button', { name: /new token for garage pool/i }))
      .toBeEnabled()
  })

  it('warns that a pool whose deployment is gone cannot connect', async () => {
    pools = [GARAGE_POOL, SHED_POOL]
    applications = [SHED_APP, OTHER_APP]
    render(<PluginPoolsPage />)

    expect(await screen.findByTestId('pool-garage-application-missing'))
      .toHaveTextContent('The deployment of this pool is gone, so it cannot connect.')
    expect(screen.getByTestId('pool-shed-application')).toBeInTheDocument()
  })

  it('says when the deployments of the pools cannot be read', async () => {
    server.use(http.get('/api/applications', () =>
      HttpResponse.json({ title: 'Unavailable', status: 503, detail: 'The workload store is unavailable.' }, { status: 503 })))
    render(<PluginPoolsPage />)

    expect(await screen.findByText(/the pools' deployments could not be read/i)).toHaveTextContent(
      'The workload store is unavailable.',
    )
    expect(screen.getByTestId('pool-garage')).toBeInTheDocument()
  })
})

describe("The pools' update", () => {
  beforeEach(() => {
    pools = [GARAGE_POOL, SHED_POOL]
    applications = [GARAGE_APP, SHED_APP, OTHER_APP]
  })

  it('offers no update while the pools run the manifest of this build', async () => {
    render(<PluginPoolsPage />)

    await screen.findByTestId('pool-garage-application')
    await waitFor(() => expect(screen.queryByTestId('pools-update-available')).not.toBeInTheDocument())
    expect(screen.queryByTestId('pools-update-automatic')).not.toBeInTheDocument()
    expect(screen.queryByTestId('pool-garage-update-available')).not.toBeInTheDocument()
  })

  it('says Reeve updates the pools on its own when the update needs nothing more', async () => {
    poolsUpdate = { ...POOLS_UPDATE, automatic: true }
    render(<PluginPoolsPage />)

    expect(await screen.findByTestId('pools-update-automatic'))
      .toHaveTextContent('Reeve updates the pools to version 1.1.0 on its own.')
    expect(screen.queryByTestId('pools-review-update')).not.toBeInTheDocument()
  })

  it.each([
    [
      'a widened consent',
      POOLS_UPDATE,
      'The update needs more than the pools were allowed. They keep running 1.0.0 until it is reviewed.',
    ],
    [
      'an update that did not complete',
      {
        ...POOLS_UPDATE,
        pools: [
          { ...poolUpdate(GARAGE_APP_ID, 'garage', 'Garage pool'), lastUpdateFailed: true },
          poolUpdate(SHED_APP_ID, 'shed', 'Shed pool'),
        ],
      },
      'Their last update to it did not complete, so Reeve does not start it again on its own.',
    ],
    [
      'a stopped pool',
      {
        ...POOLS_UPDATE,
        pools: [
          { ...poolUpdate(GARAGE_APP_ID, 'garage', 'Garage pool'), enabled: false },
          poolUpdate(SHED_APP_ID, 'shed', 'Shed pool'),
        ],
      },
      'A pool is stopped, so Reeve does not update them on its own.',
    ],
  ])('says the update waits for a review because of %s', async (_reason, update, text) => {
    poolsUpdate = update
    render(<PluginPoolsPage />)

    expect(await screen.findByTestId('pools-update-available')).toHaveTextContent(text)
  })

  it('says the pools are being updated and does not stop a pool meanwhile', async () => {
    applications = applications.map((candidate) =>
      candidate.typeId === 'plugin-pool'
        ? { ...candidate, availableVersion: '1.1.0', updateIntentId: 'cccccccc-0000-4000-8000-000000000001' }
        : candidate)
    render(<PluginPoolsPage />)

    expect(await screen.findByTestId('pools-updating')).toHaveTextContent('The pools are being updated to version 1.1.0.')
    expect(screen.getByRole('button', { name: 'Stop Garage pool' })).toBeDisabled()
  })

  it('closes the review when the update stops waiting for one and does not reopen it later', async () => {
    poolsUpdate = POOLS_UPDATE
    const user = setupUser()
    render(<PluginPoolsPage />)

    await user.click(await screen.findByTestId('pools-review-update'))
    await screen.findByRole('dialog', { name: /review the pools' update/i })
    poolsUpdate = { ...POOLS_UPDATE, automatic: true }
    await queryClient.refetchQueries({ queryKey: queryKeys.pluginPoolsUpdate })
    await screen.findByTestId('pools-update-automatic')
    poolsUpdate = POOLS_UPDATE
    await queryClient.refetchQueries({ queryKey: queryKeys.pluginPoolsUpdate })

    await screen.findByTestId('pools-update-available')
    expect(screen.queryByRole('dialog', { name: /review the pools' update/i })).toBeNull()
  })

  it('sends the fingerprints it reviewed even when the preview changes while the review is open', async () => {
    poolsUpdate = POOLS_UPDATE
    const user = setupUser()
    render(<PluginPoolsPage />)

    await user.click(await screen.findByTestId('pools-review-update'))
    const dialog = await screen.findByRole('dialog', { name: /review the pools' update/i })
    poolsUpdate = {
      ...POOLS_UPDATE,
      pools: POOLS_UPDATE.pools.map((pool) => ({ ...pool, requirementsFingerprint: 'changed' })),
    }
    await queryClient.refetchQueries({ queryKey: queryKeys.pluginPoolsUpdate })
    await user.click(within(dialog).getByTestId('pools-update'))

    await waitFor(() => expect(recorded.poolUpdates).toEqual([
      {
        pools: [
          { applicationId: GARAGE_APP_ID, requirementsFingerprint: 'fingerprint-garage' },
          { applicationId: SHED_APP_ID, requirementsFingerprint: 'fingerprint-shed' },
        ],
      },
    ]))
  })

  it('reviews what every pool needs and updates them together with the fingerprints it reviewed', async () => {
    poolsUpdate = POOLS_UPDATE
    const user = setupUser()
    render(<PluginPoolsPage />)

    await user.click(await screen.findByTestId('pools-review-update'))
    const dialog = await screen.findByRole('dialog', { name: /review the pools' update/i })
    expect(within(within(dialog).getByTestId('pools-update-pool-garage')).getByTestId('consent-deployment-panel'))
      .toBeInTheDocument()
    expect(within(within(dialog).getByTestId('pools-update-pool-shed')).getByTestId('consent-deployment-panel'))
      .toBeInTheDocument()
    await user.click(within(dialog).getByTestId('pools-update'))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(recorded.poolUpdates).toEqual([
      {
        pools: [
          { applicationId: GARAGE_APP_ID, requirementsFingerprint: 'fingerprint-garage' },
          { applicationId: SHED_APP_ID, requirementsFingerprint: 'fingerprint-shed' },
        ],
      },
    ])
    await changesFrom()('PluginPool')
    expect(await screen.findByTestId('pools-updating')).toHaveTextContent('version 1.1.0')
  })

  it('shows why the backend refused the update and keeps the dialog open', async () => {
    poolsUpdate = POOLS_UPDATE
    server.use(http.post('/api/plugins/pools/update', () =>
      refusal(409, 'requirements_changed', 'A pool was deployed or removed since the review.')))
    const user = setupUser()
    render(<PluginPoolsPage />)

    await user.click(await screen.findByTestId('pools-review-update'))
    await user.click(await screen.findByTestId('pools-update'))

    expect(await screen.findByTestId('pools-update-error')).toHaveTextContent('A pool was deployed or removed since the review.')
    expect(screen.getByRole('dialog', { name: /review the pools' update/i })).toBeInTheDocument()
  })

  it('does not update the pools without the workloads.approve permission', async () => {
    poolsUpdate = POOLS_UPDATE
    signIn(buildUser().permissions.filter((code) => code !== 'workloads.approve'))
    const user = setupUser()
    render(<PluginPoolsPage />)

    await user.click(await screen.findByTestId('pools-review-update'))

    expect(await screen.findByTestId('pools-update')).toBeDisabled()
  })

  it('does not update the pools while one needs a privileged install and the switch is off', async () => {
    poolsUpdate = {
      ...POOLS_UPDATE,
      pools: [{ ...POOLS_UPDATE.pools[0], requiresPrivilegedInstall: true }, POOLS_UPDATE.pools[1]],
    }
    useAuthStore.setState({
      user: buildUser([...buildUser().permissions, 'workloads.approve'], ['Administrator'], {
        matterBridge: true,
        managedFeatures: [],
        privilegedInstall: false,
      }),
      status: 'authenticated',
    })
    const user = setupUser()
    render(<PluginPoolsPage />)

    await user.click(await screen.findByTestId('pools-review-update'))

    expect(await screen.findByTestId('pools-update-privileged')).toBeInTheDocument()
    expect(screen.getByTestId('pools-update')).toBeDisabled()
  })

  it('does not update the pools while one of them is stopped', async () => {
    poolsUpdate = { ...POOLS_UPDATE, pools: [POOLS_UPDATE.pools[0], { ...POOLS_UPDATE.pools[1], enabled: false }] }
    const user = setupUser()
    render(<PluginPoolsPage />)

    await user.click(await screen.findByTestId('pools-review-update'))

    expect(await screen.findByText('Start the pool Shed pool to update the pools.')).toBeInTheDocument()
    expect(screen.getByTestId('pools-update')).toBeDisabled()
  })
})

describe('Replicas of a plugin pool', () => {
  const patches: unknown[] = []

  beforeEach(() => {
    patches.length = 0
  })

  function servePools(list: PluginPoolResponse[]) {
    pools = list
  }

  function servePatch(respond: () => Response) {
    server.use(
      http.patch('/api/plugins/pools/garage', async ({ request }) => {
        patches.push(await request.json())
        return respond()
      }),
    )
  }

  it('shows the configured count with the active count beside it', async () => {
    servePools([{ ...GARAGE_POOL, replicas: 3, activeReplicas: 2 }])
    render(<PluginPoolsPage />)

    expect(await screen.findByTestId('pool-garage-replicas')).toHaveTextContent('3 replicas, 2 of 3 active')
  })

  it('shows only the configured count when the active count cannot be read', async () => {
    servePools([{ ...GARAGE_POOL, replicas: 3, activeReplicas: null }])
    render(<PluginPoolsPage />)

    const line = await screen.findByTestId('pool-garage-replicas')
    expect(line).toHaveTextContent(/^3 replicas$/)
  })

  it('does not offer a replica change without the workloads.approve permission', async () => {
    servePools([{ ...GARAGE_POOL, replicas: 2, activeReplicas: 2 }])
    signIn(['integrations.manage'])
    render(<PluginPoolsPage />)

    expect(await screen.findByRole('button', { name: 'Change replicas of Garage pool' })).toBeDisabled()
  })

  it('sends the new count in a PATCH and closes the dialog', async () => {
    const user = setupUser()
    servePools([{ ...GARAGE_POOL, replicas: 2, activeReplicas: 2 }])
    servePatch(() => new HttpResponse(null, { status: 204 }))
    render(<PluginPoolsPage />)

    await user.click(await screen.findByRole('button', { name: 'Change replicas of Garage pool' }))
    const dialog = await screen.findByRole('dialog', { name: /replicas of garage pool/i })
    const field = within(dialog).getByLabelText('Replicas')
    expect(field).toHaveValue(2)
    await user.clear(field)
    await user.type(field, '5')
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(patches).toEqual([{ replicas: 5 }]))
    await waitFor(() => expect(screen.queryByRole('dialog', { name: /replicas of garage pool/i })).not.toBeInTheDocument())
  })

  it.each(['0', '21', '', '1.5'])('does not send a count of "%s"', async (text) => {
    const user = setupUser()
    servePools([GARAGE_POOL])
    servePatch(() => new HttpResponse(null, { status: 204 }))
    render(<PluginPoolsPage />)

    await user.click(await screen.findByRole('button', { name: 'Change replicas of Garage pool' }))
    const dialog = await screen.findByRole('dialog', { name: /replicas of garage pool/i })
    const field = within(dialog).getByLabelText('Replicas')
    await user.clear(field)
    if (text !== '') await user.type(field, text)

    expect(within(dialog).getByRole('button', { name: 'Save' })).toBeDisabled()
    expect(within(dialog).getByText('The replica count is a whole number from 1 to 20.')).toBeInTheDocument()
    expect(patches).toEqual([])
  })

  it('accepts the bounds 1 and 20', async () => {
    const user = setupUser()
    servePools([GARAGE_POOL])
    render(<PluginPoolsPage />)

    await user.click(await screen.findByRole('button', { name: 'Change replicas of Garage pool' }))
    const dialog = await screen.findByRole('dialog', { name: /replicas of garage pool/i })
    const field = within(dialog).getByLabelText('Replicas')
    await user.clear(field)
    await user.type(field, '20')
    expect(within(dialog).getByRole('button', { name: 'Save' })).toBeEnabled()
    await user.clear(field)
    await user.type(field, '1')
    expect(within(dialog).getByRole('button', { name: 'Save' })).toBeEnabled()
  })

  it('shows the text of the refusal and keeps the dialog open', async () => {
    const user = setupUser()
    servePools([GARAGE_POOL])
    servePatch(() =>
      HttpResponse.json(
        { title: 'Refused', detail: 'The Docker provider does not run more than one replica.', status: 409, errorCode: 'pool_replicas_unsupported' },
        { status: 409 },
      ))
    render(<PluginPoolsPage />)

    await user.click(await screen.findByRole('button', { name: 'Change replicas of Garage pool' }))
    const dialog = await screen.findByRole('dialog', { name: /replicas of garage pool/i })
    const field = within(dialog).getByLabelText('Replicas')
    await user.clear(field)
    await user.type(field, '2')
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))

    expect(await within(dialog).findByRole('alert')).toHaveTextContent('The Docker provider does not run more than one replica.')
    expect(screen.getByRole('dialog', { name: /replicas of garage pool/i })).toBeInTheDocument()
  })
})

describe('The pool deployments under the capability switches', () => {
  beforeEach(() => {
    pools = [GARAGE_POOL, SHED_POOL]
    applications = [GARAGE_APP, SHED_APP, OTHER_APP]
    poolsUpdate = POOLS_UPDATE
  })

  function signInWithout(capability: 'pluginInstall' | 'workloadOperations') {
    useAuthStore.setState({
      user: buildUser([...buildUser().permissions, 'workloads.approve'], ['Administrator'], {
        matterBridge: true,
        managedFeatures: [],
        [capability]: false,
      }),
      status: 'authenticated',
    })
  }

  it('neither stops a pool nor updates the pools while pluginInstall is off', async () => {
    signInWithout('pluginInstall')
    const user = setupUser()
    render(<PluginPoolsPage />)

    const stop = await screen.findByRole('button', { name: 'Stop Garage pool' })
    expect(stop).toBeDisabled()
    expect(stop).toHaveAttribute('title', 'Switched off by the deployment')
    await user.click(await screen.findByTestId('pools-review-update'))
    const dialog = await screen.findByRole('dialog', { name: /review the pools' update/i })
    expect(within(dialog).getByTestId('pools-update')).toBeDisabled()
    expect(within(dialog).getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
  })

  it('still stops a pool and updates the pools while only workloadOperations is off, and holds its settings', async () => {
    signInWithout('workloadOperations')
    const user = setupUser()
    render(<PluginPoolsPage />)

    expect(await screen.findByRole('button', { name: 'Stop Garage pool' })).toBeEnabled()
    await user.click(screen.getByRole('button', { name: 'Settings of Garage pool' }))
    expect(await screen.findByRole('button', { name: 'Save parameters' })).toBeDisabled()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    await user.click(screen.getByTestId('pools-review-update'))
    const dialog = await screen.findByRole('dialog', { name: /review the pools' update/i })
    expect(within(dialog).getByTestId('pools-update')).toBeEnabled()
  })
})
