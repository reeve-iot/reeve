import { act, screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { setupUser } from '../../../test/userEvent'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { useAuthStore } from '../../auth/authStore'
import { queryClient } from '../../../lib/queryClient'
import { workloadQueryKeys } from '../../workloads/queryKeys'
import type {
  Application,
  ApplicationPreviewResponse,
  ApplicationType,
  ApplicationUpdatePreviewResponse,
} from '../../../contracts/generated/applications'
import type { MatterBridgeStatusResponse } from '../../../contracts/generated/plugins'
import type {
  RetainedVolumeSummary,
  WorkloadInstanceDetailResponse,
  WorkloadUpdateIntentDetailResponse,
} from '../../../contracts/generated/workloads'
import { MatterBridgeOverviewPage } from './MatterBridgeOverviewPage'
import { MatterBridgeDevicesPage } from './MatterBridgeDevicesPage'

const hub = vi.hoisted(() => ({ onEvent: [] as Array<(payload: unknown) => void> }))

vi.mock('../../../lib/adminHub', () => ({
  subscribeToAdminHub: (_methods: readonly string[], onEvent: (payload: unknown) => void) => {
    hub.onEvent.push(onEvent)
    return () => undefined
  },
}))

const DEPLOYMENT_JSON = JSON.stringify({
  schemaVersion: 1,
  workloads: [
    {
      id: 'matter-bridge',
      parameters: [
        { name: 'security.runAsUser', displayName: 'Run as user', type: 'integer', required: true, default: 2000 },
        { name: 'deviceName', displayName: 'Device name', type: 'text', default: 'Reeve Bridge' },
      ],
      volumes: [{ id: 'fabric', mountPath: '/data/matter-bridge', size: '256Mi', criticality: 'critical' }],
    },
  ],
})

const KEPT_FABRIC: RetainedVolumeSummary = {
  id: '66666666-6666-6666-6666-666666666666',
  volumeId: 'fabric',
  pluginTypeId: 'matter-bridge',
  workloadId: 'matter-bridge',
  resourceName: 'kept-fabric',
  criticality: 'Critical',
  criticalityDescription: null,
  size: '256Mi',
  provider: 'Docker',
  sourceWorkloadInstanceId: '77777777-7777-7777-7777-777777777777',
  retainedAtUtc: '2026-12-01T00:00:00Z',
}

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
  availableVersion: null,
  updateIntentId: null,
  workloads: [{ workloadInstanceId: ROW_ID, workloadId: 'matter-bridge', state: 'Running' }],
}

const NEXT_DEPLOYMENT_JSON = JSON.stringify({
  schemaVersion: 1,
  workloads: [
    {
      id: 'matter-bridge',
      parameters: [
        { name: 'security.runAsUser', displayName: 'Run as user', type: 'integer', required: true, default: 2000 },
        { name: 'deviceName', displayName: 'Device name', type: 'text', default: 'Reeve Bridge' },
        { name: 'healthPort', displayName: 'Health port', type: 'integer', default: 8090 },
      ],
    },
  ],
})

const NEXT_TYPE: ApplicationType = { ...TYPE, version: '1.5.0', deploymentJson: NEXT_DEPLOYMENT_JSON }

const BEHIND: Application = { ...DEPLOYED, availableVersion: '1.5.0' }

const UPDATING: Application = { ...BEHIND, updateIntentId: '55555555-5555-5555-5555-555555555555' }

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

const UPDATE_PREVIEW: ApplicationUpdatePreviewResponse = {
  fromVersion: '1.4.0',
  toVersion: '1.5.0',
  deploymentJson: NEXT_DEPLOYMENT_JSON,
  consent: { ...PREVIEW.consent, version: '1.5.0' },
  requirementsFingerprint: 'fingerprint-2',
  requiresPrivilegedInstall: false,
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
    degradations: [],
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

function signIn(permissions: string[], switchedOff?: 'pluginInstall' | 'workloadOperations') {
  useAuthStore.setState({
    user: {
      id: '00000000-0000-0000-0000-0000000000aa',
      userName: 'admin',
      displayName: 'Admin',
      email: 'admin@example.com',
      mustChangePassword: false,
      roles: ['Administrator'],
      permissions,
      features: { matterBridge: true, managedFeatures: [], ...(switchedOff ? { [switchedOff]: false } : {}) },
    },
    status: 'authenticated',
  })
}

interface Recorded {
  previews: unknown[]
  deploys: unknown[]
  enabled: unknown[]
  removals: string[]
  parameters: unknown[]
  updatePreviews: unknown[]
  updates: unknown[]
  listReads: number
  typeReads: number
}

let recorded: Recorded
let applications: Application[]
let types: ApplicationType[]
let kept: RetainedVolumeSummary[]

function serve(
  deployResponse: () => Response = () => {
    applications = [DEPLOYED]
    return HttpResponse.json(DEPLOYED, { status: 201 })
  },
  updateResponse: () => Response = () => {
    applications = [UPDATING]
    return HttpResponse.json(UPDATING)
  },
) {
  server.use(
    http.get('/api/integrations/matter-bridge', () => HttpResponse.json(STATUS)),
    http.get('/api/integrations/matter-bridge/scenes', () => HttpResponse.json({ scenes: [] })),
    http.get('/api/integrations/matter-bridge/devices', () =>
      HttpResponse.json({ exposeAllCoordinators: false, devices: [] }),
    ),
    http.get('/api/applications/types', () => {
      recorded.typeReads += 1
      return HttpResponse.json(types)
    }),
    http.get('/api/applications', () => {
      recorded.listReads += 1
      return HttpResponse.json(applications)
    }),
    http.get('/api/workloads/retained-volumes', ({ request }) =>
      HttpResponse.json({
        items: new URL(request.url).searchParams.get('pluginTypeId') === 'matter-bridge' ? kept : [],
      }),
    ),
    http.post('/api/applications/types/matter-bridge/preview', async ({ request }) => {
      recorded.previews.push(await request.json())
      return HttpResponse.json(PREVIEW)
    }),
    http.post('/api/applications/types/matter-bridge/deploy', async ({ request }) => {
      recorded.deploys.push(await request.json())
      return deployResponse()
    }),
    http.put(`/api/applications/${DEPLOYED.id}/enabled`, async ({ request }) => {
      recorded.enabled.push(await request.json())
      return HttpResponse.json({ ...DEPLOYED, enabled: false })
    }),
    http.delete(`/api/applications/${DEPLOYED.id}`, ({ request }) => {
      recorded.removals.push(new URL(request.url).searchParams.get('purgeData') ?? '')
      return new HttpResponse(null, { status: 204 })
    }),
    http.post(`/api/applications/${DEPLOYED.id}/update/preview`, async ({ request }) => {
      recorded.updatePreviews.push(await request.json())
      return HttpResponse.json(UPDATE_PREVIEW)
    }),
    http.post(`/api/applications/${DEPLOYED.id}/update`, async ({ request }) => {
      recorded.updates.push(await request.json())
      return updateResponse()
    }),
    http.get(`/api/workloads/${ROW_ID}`, () => HttpResponse.json(DETAIL)),
    http.put(`/api/workloads/${ROW_ID}/parameters`, async ({ request }) => {
      recorded.parameters.push(await request.json())
      return new HttpResponse(null, { status: 204 })
    }),
  )
}

beforeEach(() => {
  hub.onEvent.length = 0
  recorded = {
    previews: [],
    deploys: [],
    enabled: [],
    removals: [],
    parameters: [],
    updatePreviews: [],
    updates: [],
    listReads: 0,
    typeReads: 0,
  }
  applications = []
  types = [TYPE]
  kept = []
  signIn(['integrations.manage', 'workloads.approve'])
  serve()
})

describe('Deploying the Matter bridge', () => {
  it('offers the bridge settings with the manifest defaults while it is not deployed', async () => {
    render(<MatterBridgeOverviewPage />)

    const card = await screen.findByTestId('matter-bridge-deployment')
    await waitFor(() => expect(within(card).getByLabelText(/Run as user/)).toHaveValue(2000))
    expect(within(card).getByLabelText(/Device name/)).toHaveValue('Reeve Bridge')
    expect(screen.queryByTestId('matter-bridge-not-deployed')).not.toBeInTheDocument()
  })

  it('reviews the chosen settings, then deploys them with the fingerprint the review returned', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)

    const runAs = await screen.findByLabelText(/Run as user/)
    await user.clear(runAs)
    await user.type(runAs, '1500')
    await user.click(screen.getByRole('button', { name: 'Review deployment' }))

    await screen.findByTestId('matter-bridge-deploy-review')
    expect(recorded.previews.at(-1)).toEqual({ parameters: { 'security.runAsUser': '1500', deviceName: 'Reeve Bridge' } })
    await user.click(screen.getByTestId('matter-bridge-deploy'))

    expect(await screen.findByTestId('matter-bridge-toggle')).toHaveTextContent('Stop the bridge')
    expect(recorded.deploys).toEqual([
      {
        parameters: { 'security.runAsUser': '1500', deviceName: 'Reeve Bridge' },
        requirementsFingerprint: 'fingerprint-1',
      },
    ])
  })

  it('keeps the settings when the operator goes back from the review', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)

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
    render(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByRole('button', { name: 'Review deployment' }))

    expect(await screen.findByTestId('matter-bridge-deploy')).toBeDisabled()
  })

  it('shows why the server refused the deployment', async () => {
    const user = setupUser()
    serve(() =>
      HttpResponse.json(
        {
          title: 'Conflict',
          status: 409,
          detail: 'What the application requires changed since it was reviewed. Review it again.',
          errorCode: 'requirements_changed',
        },
        { status: 409 },
      ),
    )
    render(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByRole('button', { name: 'Review deployment' }))
    await user.click(await screen.findByTestId('matter-bridge-deploy'))

    expect(await screen.findByTestId('matter-bridge-deploy-error')).toHaveTextContent(/Review it again/)
  })

  it('offers no settings while what the bridge needs cannot be read', async () => {
    server.use(
      http.post('/api/applications/types/matter-bridge/preview', () =>
        HttpResponse.json({ title: 'Gateway Timeout', status: 504, detail: 'The preview timed out.' }, { status: 504 }),
      ),
    )
    render(<MatterBridgeOverviewPage />)

    expect(await screen.findByTestId('matter-bridge-baseline-error')).toHaveTextContent('The preview timed out.')
    expect(screen.queryByRole('button', { name: 'Review deployment' })).not.toBeInTheDocument()
  })

  it('offers the settings once a retry reads what the bridge needs', async () => {
    const user = setupUser()
    server.use(
      http.post(
        '/api/applications/types/matter-bridge/preview',
        () => HttpResponse.json({ title: 'Gateway Timeout', status: 504, detail: 'The preview timed out.' }, { status: 504 }),
        { once: true },
      ),
    )
    render(<MatterBridgeOverviewPage />)

    await user.click(within(await screen.findByTestId('matter-bridge-baseline-error')).getByRole('button', { name: 'Retry' }))

    expect(await screen.findByRole('button', { name: 'Review deployment' })).toBeInTheDocument()
    expect(screen.queryByTestId('matter-bridge-baseline-error')).not.toBeInTheDocument()
  })

  it('shows why the settings could not be reviewed and keeps them open', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)
    const review = await screen.findByRole('button', { name: 'Review deployment' })
    server.use(
      http.post('/api/applications/types/matter-bridge/preview', () =>
        HttpResponse.json({ title: 'Bad Request', status: 400, detail: 'The user ID is not allowed.' }, { status: 400 }),
      ),
    )

    await user.click(review)

    expect(await screen.findByText('The user ID is not allowed.')).toBeInTheDocument()
    expect(screen.queryByTestId('matter-bridge-deploy-review')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Review deployment' })).toBeEnabled()
  })

  it('says it is deploying and lets nobody deploy twice or go back meanwhile', async () => {
    const user = setupUser()
    let release: () => void = () => {}
    const held = new Promise<void>((resolve) => { release = resolve })
    server.use(
      http.post('/api/applications/types/matter-bridge/deploy', async () => {
        await held
        return HttpResponse.json(DEPLOYED, { status: 201 })
      }),
    )
    render(<MatterBridgeOverviewPage />)
    await user.click(await screen.findByRole('button', { name: 'Review deployment' }))

    await user.click(await screen.findByTestId('matter-bridge-deploy'))

    await waitFor(() => expect(screen.getByTestId('matter-bridge-deploy')).toHaveTextContent('Deploying…'))
    expect(screen.getByTestId('matter-bridge-deploy')).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Back' })).toBeDisabled()
    release()
  })
})

function failNextRetainedRead() {
  server.use(
    http.get(
      '/api/workloads/retained-volumes',
      () => HttpResponse.json({ title: 'Unavailable', status: 503, detail: 'The database is away.' }, { status: 503 }),
      { once: true },
    ),
  )
}

describe('Restoring the data of a removed Matter bridge', () => {
  beforeEach(() => {
    kept = [KEPT_FABRIC]
  })

  it('reviews and deploys the bridge on the kept volume the operator restores', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByRole('radio', { name: 'Restore previous data' }))
    await user.click(screen.getByRole('button', { name: 'Review deployment' }))
    expect(await screen.findByTestId('matter-bridge-restore-review')).toHaveTextContent('kept-fabric')
    const parameters = {
      'security.runAsUser': '2000',
      deviceName: 'Reeve Bridge',
      'existingClaim.fabric': 'kept-fabric',
    }
    expect(recorded.previews.at(-1)).toEqual({ parameters })
    await user.click(screen.getByTestId('matter-bridge-deploy'))

    await screen.findByTestId('matter-bridge-toggle')
    expect(recorded.deploys).toEqual([{ parameters, requirementsFingerprint: 'fingerprint-1' }])
  })

  it('deploys on new storage when the operator starts fresh', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByRole('radio', { name: 'Start fresh' }))
    await user.click(screen.getByRole('button', { name: 'Review deployment' }))
    expect(await screen.findByTestId('matter-bridge-restore-review')).toHaveTextContent(/new, empty storage/)
    await user.click(screen.getByTestId('matter-bridge-deploy'))

    await screen.findByTestId('matter-bridge-toggle')
    expect(recorded.deploys).toEqual([
      {
        parameters: { 'security.runAsUser': '2000', deviceName: 'Reeve Bridge' },
        requirementsFingerprint: 'fingerprint-1',
      },
    ])
  })

  it('tells two kept volumes apart and names the restored one in the review', async () => {
    const user = setupUser()
    kept = [
      { ...KEPT_FABRIC, resourceName: 'fabric-unpaired', retainedAtUtc: '2026-12-20T12:00:00Z' },
      {
        ...KEPT_FABRIC,
        id: '88888888-8888-8888-8888-888888888888',
        resourceName: 'fabric-paired',
        retainedAtUtc: '2026-06-10T12:00:00Z',
      },
    ]
    render(<MatterBridgeOverviewPage />)

    expect(await screen.findByRole('radiogroup', { name: /fabric-unpaired, kept since Dec 20, 2026/ })).toBeInTheDocument()
    const paired = screen.getByRole('radiogroup', { name: /fabric-paired, kept since Jun 10, 2026/ })
    await user.click(within(paired).getByRole('radio', { name: 'Restore previous data' }))
    await user.click(screen.getByRole('button', { name: 'Review deployment' }))

    const review = await screen.findByTestId('matter-bridge-restore-review')
    expect(review).toHaveTextContent(/fabric-paired, kept since Jun 10, 2026/)
    expect(review).not.toHaveTextContent('fabric-unpaired')
    expect(recorded.previews.at(-1)).toMatchObject({ parameters: { 'existingClaim.fabric': 'fabric-paired' } })
  })

  it('reviews nothing after a failed read of an empty list, until a retry shows what is kept', async () => {
    const user = setupUser()
    kept = []
    render(<MatterBridgeOverviewPage />)
    await screen.findByRole('button', { name: 'Review deployment' })
    const previewsBefore = recorded.previews.length

    kept = [KEPT_FABRIC]
    failNextRetainedRead()
    act(() => hub.onEvent.forEach((onEvent) => onEvent({})))
    const failure = await screen.findByTestId('matter-bridge-retained-error')
    await user.click(screen.getByRole('button', { name: 'Review deployment' }))
    expect(screen.queryByTestId('matter-bridge-deploy-review')).not.toBeInTheDocument()
    expect(recorded.previews).toHaveLength(previewsBefore)

    await user.click(within(failure).getByRole('button', { name: 'Retry' }))
    expect(await screen.findByRole('radio', { name: 'Restore previous data' })).toBeInTheDocument()
    expect(screen.queryByTestId('matter-bridge-retained-error')).not.toBeInTheDocument()
  })

  it('does not deploy a review after a failed read of the kept data, until a retry succeeds', async () => {
    const user = setupUser()
    kept = []
    render(<MatterBridgeOverviewPage />)
    await user.click(await screen.findByRole('button', { name: 'Review deployment' }))
    expect(await screen.findByTestId('matter-bridge-deploy')).toBeEnabled()

    failNextRetainedRead()
    act(() => hub.onEvent.forEach((onEvent) => onEvent({})))
    const failure = await screen.findByTestId('matter-bridge-retained-error')
    expect(screen.getByTestId('matter-bridge-deploy')).toBeDisabled()

    await user.click(within(failure).getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(screen.getByTestId('matter-bridge-deploy')).toBeEnabled())
  })

  it('reviews nothing until the operator chose what happens to the kept data', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)
    await screen.findByRole('radio', { name: 'Restore previous data' })
    const previewsBefore = recorded.previews.length

    await user.click(screen.getByRole('button', { name: 'Review deployment' }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/Choose whether to restore it or to start fresh/)
    expect(screen.queryByTestId('matter-bridge-deploy-review')).not.toBeInTheDocument()
    expect(recorded.previews).toHaveLength(previewsBefore)
  })

  it('does not deploy a review the kept data appeared after, until the operator chose', async () => {
    const user = setupUser()
    kept = []
    render(<MatterBridgeOverviewPage />)
    await user.click(await screen.findByRole('button', { name: 'Review deployment' }))
    expect(await screen.findByTestId('matter-bridge-deploy')).toBeEnabled()

    kept = [KEPT_FABRIC]
    act(() => hub.onEvent.forEach((onEvent) => onEvent({})))

    expect(await screen.findByTestId('matter-bridge-restore-undecided')).toBeInTheDocument()
    expect(screen.getByTestId('matter-bridge-deploy')).toBeDisabled()
    await user.click(screen.getByRole('button', { name: 'Back' }))
    expect(await screen.findByRole('radio', { name: 'Restore previous data' })).toBeInTheDocument()
  })

  it('forgets a restore whose volume is no longer kept once the server refused it', async () => {
    const user = setupUser()
    serve(() => {
      kept = []
      return HttpResponse.json(
        { title: 'Bad Request', status: 400, detail: 'The volume may have been purged.' },
        { status: 400 },
      )
    })
    render(<MatterBridgeOverviewPage />)
    await user.click(await screen.findByRole('radio', { name: 'Restore previous data' }))
    await user.click(screen.getByRole('button', { name: 'Review deployment' }))
    await user.click(await screen.findByTestId('matter-bridge-deploy'))
    expect(await screen.findByTestId('matter-bridge-deploy-error')).toHaveTextContent('may have been purged')

    await user.click(screen.getByRole('button', { name: 'Back' }))
    await waitFor(() => expect(screen.queryByRole('radio', { name: 'Restore previous data' })).not.toBeInTheDocument())
    await user.click(screen.getByRole('button', { name: 'Review deployment' }))

    await screen.findByTestId('matter-bridge-deploy-review')
    expect(recorded.previews.at(-1)).toEqual({
      parameters: { 'security.runAsUser': '2000', deviceName: 'Reeve Bridge' },
    })
  })

  it('keeps what was typed and the choice when a later read of the kept data fails', async () => {
    const user = setupUser()
    let reads = 0
    render(<MatterBridgeOverviewPage />)
    const name = await screen.findByLabelText(/Device name/)
    await user.clear(name)
    await user.type(name, 'Attic')
    await user.click(screen.getByRole('radio', { name: 'Restore previous data' }))

    server.use(
      http.get('/api/workloads/retained-volumes', () => {
        reads += 1
        return HttpResponse.json({ title: 'Unavailable', status: 503 }, { status: 503 })
      }),
    )
    act(() => hub.onEvent.forEach((onEvent) => onEvent({})))
    await waitFor(() => expect(reads).toBeGreaterThan(0))
    await waitFor(() =>
      expect(queryClient.isFetching({ queryKey: workloadQueryKeys.retainedVolumes('matter-bridge') })).toBe(0),
    )

    expect(screen.getByLabelText(/Device name/)).toHaveValue('Attic')
    expect(screen.getByRole('radio', { name: 'Restore previous data' })).toBeChecked()
  })

  it('offers no settings while the kept data cannot be read, and offers them after a retry', async () => {
    const user = setupUser()
    failNextRetainedRead()
    render(<MatterBridgeOverviewPage />)

    const failure = await screen.findByTestId('matter-bridge-retained-error')
    expect(failure).toHaveTextContent('The database is away.')
    expect(screen.queryByRole('button', { name: 'Review deployment' })).not.toBeInTheDocument()
    await user.click(within(failure).getByRole('button', { name: 'Retry' }))

    expect(await screen.findByRole('radio', { name: 'Restore previous data' })).toBeInTheDocument()
  })
})

describe('A deployed Matter bridge', () => {
  beforeEach(() => {
    applications = [DEPLOYED]
  })

  it('stops the bridge', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByTestId('matter-bridge-toggle'))

    await waitFor(() => expect(recorded.enabled).toEqual([{ enabled: false }]))
  })

  it('shows the state its workload reaches after the operator acted', async () => {
    applications = [{ ...DEPLOYED, workloads: [{ ...DEPLOYED.workloads[0], state: 'Deploying' }] }]
    render(<MatterBridgeOverviewPage />)
    await screen.findByText('Deploying', { selector: '.MuiChip-label' })

    applications = [{ ...DEPLOYED, workloads: [{ ...DEPLOYED.workloads[0], state: 'Healthy' }] }]
    act(() => hub.onEvent.forEach((onEvent) => onEvent({})))

    expect(await screen.findByText('Healthy', { selector: '.MuiChip-label' })).toBeInTheDocument()
  })

  it('removes the bridge and deletes its data only when the operator asks for it', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByTestId('matter-bridge-remove'))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('checkbox'))
    await user.click(within(dialog).getByRole('button', { name: 'Remove' }))

    await waitFor(() => expect(recorded.removals).toEqual(['true']))
  })

  it('asks again whether to delete the data after the operator cancelled a removal', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)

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
    render(<MatterBridgeOverviewPage />)

    const name = await screen.findByLabelText(/Device name/)
    expect(name).toHaveValue('Hall bridge')
    expect(screen.getByLabelText(/Run as user/)).toHaveValue(3000)
    await user.clear(name)
    await user.type(name, 'Garage bridge')
    await user.click(screen.getByRole('button', { name: 'Save parameters' }))

    await waitFor(() =>
      expect(recorded.parameters).toEqual([{ parameters: { 'security.runAsUser': '3000', deviceName: 'Garage bridge' } }]),
    )
  })
})

describe('Updating the Matter bridge', () => {
  beforeEach(() => {
    applications = [BEHIND]
    types = [NEXT_TYPE]
  })

  it('offers nothing while the bridge runs the version this build has', async () => {
    applications = [DEPLOYED]
    types = [TYPE]
    render(<MatterBridgeOverviewPage />)

    await screen.findByTestId('matter-bridge-toggle')
    expect(screen.queryByTestId('matter-bridge-update-available')).not.toBeInTheDocument()
  })

  it('reviews the settings of the new version from the values the bridge runs with, then updates with the fingerprint', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)

    expect(await screen.findByTestId('matter-bridge-update-available')).toHaveTextContent('version 1.5.0')
    await user.click(screen.getByTestId('matter-bridge-review-update'))
    const settings = await screen.findByTestId('matter-bridge-update-settings')
    expect(within(settings).getByLabelText(/Device name/)).toHaveValue('Hall bridge')
    const health = within(settings).getByLabelText(/Health port/)
    expect(health).toHaveValue(8090)
    await user.clear(health)
    await user.type(health, '8091')
    await user.click(within(settings).getByRole('button', { name: 'Review the update' }))

    await screen.findByTestId('matter-bridge-update-review')
    expect(recorded.updatePreviews).toEqual([
      { parameters: { 'security.runAsUser': '3000', deviceName: 'Hall bridge', healthPort: '8091' } },
    ])
    await user.click(screen.getByTestId('matter-bridge-update'))

    expect(await screen.findByTestId('matter-bridge-updating')).toHaveTextContent('version 1.5.0')
    expect(recorded.updates).toEqual([
      {
        parameters: { 'security.runAsUser': '3000', deviceName: 'Hall bridge', healthPort: '8091' },
        requirementsFingerprint: 'fingerprint-2',
      },
    ])
  })

  it('keeps what was typed into the update settings when a later read of the workload fails', async () => {
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)
    await user.click(await screen.findByTestId('matter-bridge-review-update'))
    const name = within(await screen.findByTestId('matter-bridge-update-settings')).getByLabelText(/Device name/)
    await user.clear(name)
    await user.type(name, 'Attic bridge')
    server.use(http.get('/api/workloads/:id', () => new HttpResponse(null, { status: 503 })))

    await act(async () => {
      await queryClient.refetchQueries({ queryKey: workloadQueryKeys.all })
      await new Promise((resolve) => setTimeout(resolve, 0))
    })

    expect(queryClient.getQueryCache().findAll({ queryKey: workloadQueryKeys.all }).map((query) => query.state.status)).toContain('error')
    expect(within(screen.getByTestId('matter-bridge-update-settings')).getByLabelText(/Device name/)).toHaveValue('Attic bridge')
  })

  it('shows why the server refused the update', async () => {
    const user = setupUser()
    serve(undefined, () =>
      HttpResponse.json(
        {
          title: 'Conflict',
          status: 409,
          detail: 'An update of the application is running. Wait for it to finish, or abandon it, before starting another.',
          errorCode: 'busy',
        },
        { status: 409 },
      ),
    )
    render(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByTestId('matter-bridge-review-update'))
    const settings = await screen.findByTestId('matter-bridge-update-settings')
    await user.click(within(settings).getByRole('button', { name: 'Review the update' }))
    await user.click(await screen.findByTestId('matter-bridge-update'))

    expect(await screen.findByTestId('matter-bridge-update-error')).toHaveTextContent(/Wait for it to finish/)
  })

  it('does not offer the update without the workloads.approve permission', async () => {
    signIn(['integrations.manage'])
    render(<MatterBridgeOverviewPage />)

    await screen.findByTestId('matter-bridge-update-available')
    expect(screen.queryByTestId('matter-bridge-review-update')).not.toBeInTheDocument()
  })

  it('asks to start a stopped bridge before it is updated', async () => {
    applications = [{ ...BEHIND, enabled: false }]
    render(<MatterBridgeOverviewPage />)

    expect(await screen.findByTestId('matter-bridge-update-available')).toHaveTextContent('Start the bridge to update it.')
    expect(screen.getByTestId('matter-bridge-review-update')).toBeDisabled()
  })

  it('says the bridge is being updated, and neither stops nor removes it, while its update runs', async () => {
    applications = [UPDATING]
    render(<MatterBridgeOverviewPage />)

    expect(await screen.findByTestId('matter-bridge-updating')).toHaveTextContent('version 1.5.0')
    expect(screen.queryByTestId('matter-bridge-review-update')).not.toBeInTheDocument()
    expect(screen.getByTestId('matter-bridge-toggle')).toBeDisabled()
    expect(screen.getByTestId('matter-bridge-remove')).toBeDisabled()
  })

  it('keeps the update open for the operator after it ends, until they close it', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/workloads/updates', () =>
        HttpResponse.json({ pluginInstanceId: DEPLOYED.id, activeIntentId: null, intents: [] }),
      ),
      http.get(`/api/workloads/updates/${UPDATING.updateIntentId}`, () => new HttpResponse(null, { status: 404 })),
    )
    applications = [UPDATING]
    render(<MatterBridgeOverviewPage />)
    await user.click(await screen.findByTestId('matter-bridge-watch-update'))
    expect(await screen.findByTestId('update-flow-dialog')).toBeInTheDocument()

    applications = [{ ...DEPLOYED, version: '1.5.0' }]
    act(() => hub.onEvent.forEach((onEvent) => onEvent({})))
    await waitFor(() => expect(screen.queryByTestId('matter-bridge-updating')).not.toBeInTheDocument())

    expect(screen.getByTestId('update-flow-dialog')).toBeInTheDocument()
    await user.click(screen.getByTestId('update-flow-close'))
    await waitFor(() => expect(screen.queryByTestId('update-flow-dialog')).not.toBeInTheDocument())
  })

  it('shows the outcome of an update that rolled back while the operator was reviewing one', async () => {
    const user = setupUser()
    const rolledBack: WorkloadUpdateIntentDetailResponse = {
      id: UPDATING.updateIntentId!,
      pluginInstanceId: DEPLOYED.id,
      fromVersion: '1.4.0',
      toVersion: '1.5.0',
      phase: 'RolledBack',
      currentStage: null,
      direction: 'RollingBack',
      outcome: 'RolledBack',
      isTerminal: true,
      error: 'the bridge did not report healthy',
      walkFault: null,
      walkFaultSinceUtc: null,
      createdAtUtc: '2026-12-15T10:00:00Z',
      phaseEnteredAtUtc: '2026-12-15T10:05:00Z',
      completedAtUtc: '2026-12-15T10:05:00Z',
      pointOfNoReturn: null,
      fromDigests: {},
      toDigests: {},
      steps: [],
      evidence: null,
      currentStageStatus: null,
      cohortSize: 1,
    }
    server.use(
      http.get('/api/workloads/updates', () =>
        HttpResponse.json({ pluginInstanceId: DEPLOYED.id, activeIntentId: null, intents: [] }),
      ),
      http.get(`/api/workloads/updates/${UPDATING.updateIntentId}`, () => HttpResponse.json(rolledBack)),
    )
    render(<MatterBridgeOverviewPage />)
    await user.click(await screen.findByTestId('matter-bridge-review-update'))

    applications = [UPDATING]
    act(() => hub.onEvent.forEach((onEvent) => onEvent({})))
    await user.click(await screen.findByTestId('matter-bridge-watch-update'))
    await screen.findByTestId('update-flow-dialog')

    applications = [BEHIND]
    act(() => hub.onEvent.forEach((onEvent) => onEvent({})))
    await waitFor(() => expect(screen.queryByTestId('matter-bridge-updating')).not.toBeInTheDocument())

    expect(screen.getByTestId('update-flow-dialog')).toBeInTheDocument()
    expect(await screen.findByTestId('update-rolled-back')).toBeInTheDocument()
  })

  it('reads the types again before it offers an update the types it holds do not describe', async () => {
    types = [TYPE]
    server.use(
      http.get('/api/applications/types', () => {
        recorded.typeReads += 1
        return HttpResponse.json(recorded.typeReads === 1 ? [TYPE] : [NEXT_TYPE])
      }),
    )
    render(<MatterBridgeOverviewPage />)

    expect(await screen.findByTestId('matter-bridge-review-update')).toBeEnabled()
    expect(recorded.typeReads).toBe(2)
  })
})

describe('The not-deployed notice on the other tabs', () => {
  it('points at the overview while the bridge is not deployed', async () => {
    render(<MatterBridgeDevicesPage />)

    const notice = await screen.findByTestId('matter-bridge-not-deployed')
    expect(within(notice).getByRole('link', { name: 'Overview' })).toHaveAttribute('href', '/app/admin/matter-bridge')
  })

  it('does not read the applications for a user who cannot manage integrations', async () => {
    signIn([])
    render(<MatterBridgeDevicesPage />)

    await screen.findByText('Matter bridge settings are restricted')
    expect(recorded.listReads).toBe(0)
    expect(recorded.typeReads).toBe(0)
  })

  it('says nothing once the bridge is deployed', async () => {
    applications = [DEPLOYED]
    render(<MatterBridgeDevicesPage />)

    await screen.findByText('No eligible devices')
    await waitFor(() => expect(recorded.listReads).toBeGreaterThan(0))
    expect(screen.queryByTestId('matter-bridge-not-deployed')).not.toBeInTheDocument()
  })
})

describe('The Matter bridge deployment under the capability switches', () => {
  const notice = () => screen.getByText('Switched off by the deployment', { selector: 'p' })

  it('does not deploy while workloadOperations is off', async () => {
    signIn(['integrations.manage', 'workloads.approve'], 'workloadOperations')
    serve()
    applications = []
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByRole('button', { name: 'Review deployment' }))

    expect(await screen.findByTestId('matter-bridge-deploy')).toBeDisabled()
    expect(notice()).toBeInTheDocument()
  })

  it('neither stops, removes nor edits the bridge while workloadOperations is off', async () => {
    applications = [DEPLOYED]
    signIn(['integrations.manage', 'workloads.approve'], 'workloadOperations')
    render(<MatterBridgeOverviewPage />)

    expect(await screen.findByRole('button', { name: 'Save parameters' })).toBeDisabled()
    for (const testId of ['matter-bridge-toggle', 'matter-bridge-remove']) {
      expect(screen.getByTestId(testId)).toBeDisabled()
      expect(screen.getByTestId(testId)).toHaveAttribute('title', 'Switched off by the deployment')
    }
    expect(notice()).toBeInTheDocument()
  })

  it('does not update the bridge while workloadOperations is off', async () => {
    applications = [BEHIND]
    types = [NEXT_TYPE]
    signIn(['integrations.manage', 'workloads.approve'], 'workloadOperations')
    const user = setupUser()
    render(<MatterBridgeOverviewPage />)

    await user.click(await screen.findByTestId('matter-bridge-review-update'))
    await user.click(within(await screen.findByTestId('matter-bridge-update-settings')).getByRole('button', { name: 'Review the update' }))

    expect(await screen.findByTestId('matter-bridge-update')).toBeDisabled()
    expect(notice()).toBeInTheDocument()
  })

  it('leaves stop, remove and the settings enabled while only pluginInstall is off', async () => {
    applications = [DEPLOYED]
    signIn(['integrations.manage', 'workloads.approve'], 'pluginInstall')
    render(<MatterBridgeOverviewPage />)

    expect(await screen.findByRole('button', { name: 'Save parameters' })).toBeEnabled()
    expect(screen.getByTestId('matter-bridge-toggle')).toBeEnabled()
    expect(screen.getByTestId('matter-bridge-remove')).toBeEnabled()
    expect(screen.queryByText('Switched off by the deployment', { selector: 'p' })).not.toBeInTheDocument()
  })
})
