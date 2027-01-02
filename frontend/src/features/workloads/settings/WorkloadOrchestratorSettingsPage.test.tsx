import { act, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { beforeEach, describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { queryClient } from '../../../lib/queryClient'
import { workloadQueryKeys } from '../queryKeys'
import WorkloadOrchestratorSettingsPage from './WorkloadOrchestratorSettingsPage'
import type {
  WorkloadOrchestratorConfig,
  WorkloadSettingsRefusalResponse,
  WorkloadSettingsResponse,
} from '../../../contracts/generated/workloads'
import { flushPending } from '../../../test/settle'
import { changesFrom } from '../../../test/changes'

const MASK = '••••••••'
const ROUTE = '/api/integrations/workload-orchestrator'

const KUBERNETES_URL = 'ws://reeve-workloads.svc.cluster.local:80'
const DOCKER_URL = 'ws://127.0.0.1:8080'
const MANUAL_URL = 'wss://reeve.example/ws'

type Providers = NonNullable<WorkloadSettingsResponse['workloadProviders']>['providers']

function defaultProviders(): Providers {
  return {
    kubernetes: { namespace: 'reeve-workloads', allowUnsupportedOverrides: false, gatewayUrl: KUBERNETES_URL },
    docker: {
      socketUri: 'unix:///var/run/docker.sock',
      gatewayUrl: DOCKER_URL,
      registryCredentials: [{ hostPattern: 'ghcr.io', username: 'bot', token: MASK }],
    },
    manual: { externalGatewayUrl: MANUAL_URL },
  }
}

function settingsResponse(options?: {
  providers?: Providers
  orchestrator?: WorkloadOrchestratorConfig
  paused?: boolean
  effectiveProvider?: 'kubernetes' | 'docker' | 'manual'
}): WorkloadSettingsResponse {
  const providers = options?.providers ?? defaultProviders()
  const orchestrator = options?.orchestrator ?? { provider: 'kubernetes', mirrors: [] }
  return {
    effectiveProvider: options?.effectiveProvider ?? 'kubernetes',
    autoDetected: true,
    providers: [
      { provider: 'kubernetes', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
      {
        provider: 'docker',
        displayName: null,
        compiledIn: false,
        unavailableReason: 'Docker provider not compiled into this build.',
        features: {},
      },
      { provider: 'manual', displayName: null, compiledIn: true, unavailableReason: null, features: {} },
    ],
    workloadProviders: { providers },
    workloadOrchestrator: orchestrator,
    reconciliationPaused: options?.paused ?? false,
  }
}

function respondSettings(body: WorkloadSettingsResponse) {
  server.use(http.get(ROUTE, () => HttpResponse.json<WorkloadSettingsResponse>(body)))
}

function respondSettingsError() {
  server.use(http.get(ROUTE, () => HttpResponse.json({ detail: 'orchestrator settings backend is down' }, { status: 500 })))
}

interface Write {
  route: string
  body: unknown
}

function captureWrites(reply?: (route: string) => Response | undefined) {
  const writes: Write[] = []
  const gets = { settings: 0 }
  const handle = (route: string) => async ({ request }: { request: Request }) => {
    writes.push({ route, body: await request.json() })
    return reply?.(route) ?? HttpResponse.json(settingsResponse())
  }
  server.use(
    http.get(ROUTE, () => {
      gets.settings += 1
      return HttpResponse.json(settingsResponse())
    }),
    http.put(`${ROUTE}/providers/:provider`, ({ request, params }) =>
      handle(`providers/${String(params.provider)}`)({ request }),
    ),
    http.put(`${ROUTE}/selection`, handle('selection')),
    http.put(`${ROUTE}/reconciliation-paused`, handle('reconciliation-paused')),
  )
  return { writes, gets }
}

function refusal(body: Partial<WorkloadSettingsRefusalResponse> & Pick<WorkloadSettingsRefusalResponse, 'code'>) {
  return HttpResponse.json({ message: 'refused', currentProvider: null, requestedProvider: null, blockingInstances: [], entries: [], ...body }, { status: 409 })
}

function respondSiblingPanels() {
  server.use(
    http.get('/api/workloads/retained-volumes', () => HttpResponse.json({ items: [] })),
    http.get(`${ROUTE}/gateway-status`, () =>
      HttpResponse.json({
        liveSessions: [],
        liveSessionCount: 0,
        recentHandshakeFailures: [],
        lastSeenConnectedFromDiagnostics: 0,
        totalInstancesWithDiagnostics: 0,
      }),
    ),
  )
}

async function openSection(user: ReturnType<typeof setupUser>, title: string) {
  await user.click(await screen.findByText(title))
}

beforeEach(() => {
  useAuthStore.setState({
    user: buildUser(['integrations.manage', 'workloads.approve']),
    status: 'authenticated',
  })
  respondSiblingPanels()
  respondSettings(settingsResponse())
})

describe('WorkloadOrchestratorSettingsPage', () => {
  it('shows only the active provider expanded and collapses the non-active providers', async () => {
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByTestId('active-provider-section')).toBeInTheDocument()
    expect(screen.getByLabelText('Namespace')).toBeInTheDocument()

    expect(screen.getByText('Docker settings')).toBeInTheDocument()
    expect(screen.getByText('Manual (external gateway) settings')).toBeInTheDocument()
  })

  it('binds each Gateway URL field to its own provider entry', async () => {
    render(<WorkloadOrchestratorSettingsPage />)

    const kubernetesGateway = (await screen.findByDisplayValue(KUBERNETES_URL)) as HTMLInputElement
    expect(screen.getAllByLabelText('Gateway URL')).toContain(kubernetesGateway)
    const dockerGateway = (await screen.findByDisplayValue(DOCKER_URL)) as HTMLInputElement
    expect(dockerGateway).not.toBe(kubernetesGateway)
    expect(await screen.findByDisplayValue(MANUAL_URL)).toBeInTheDocument()
  })

  it('fail-closed: renders an error state (not a blank editable form) when settings fail to load', async () => {
    respondSettingsError()
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByRole('alert')).toHaveTextContent(/unavailable|couldn.?t load|down/i)
    expect(screen.queryByRole('button', { name: /save/i })).not.toBeInTheDocument()
    expect(screen.queryByDisplayValue(KUBERNETES_URL)).not.toBeInTheDocument()
  })

  it('shows the loading state until the settings have loaded, with no form to save from', async () => {
    let release: (() => void) | undefined
    server.use(
      http.get(ROUTE, async () => {
        await new Promise<void>((resolve) => {
          release = resolve
        })
        return HttpResponse.json<WorkloadSettingsResponse>(settingsResponse())
      }),
    )
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByText(/loading orchestrator settings/i)).toBeInTheDocument()
    expect(screen.queryByTestId('save-selection')).not.toBeInTheDocument()
    expect(screen.queryByDisplayValue(KUBERNETES_URL)).not.toBeInTheDocument()

    await waitFor(() => expect(release).not.toBeUndefined())
    await act(async () => release?.())
    await waitFor(() =>
      expect(queryClient.getQueryState(workloadQueryKeys.orchestratorSettings)?.status).toBe('success'),
    )
    await flushPending()

    expect(await screen.findByTestId('active-provider-section')).toBeInTheDocument()
    expect(screen.getByTestId('save-selection')).toBeInTheDocument()
    expect(screen.queryByText(/loading orchestrator settings/i)).not.toBeInTheDocument()
  })

  it('does not render the stranded-workload card, or ask for orphans, on a provider without the check', async () => {
    let orphanRequests = 0
    server.use(
      http.get('/api/workloads/orphans', () => {
        orphanRequests += 1
        return HttpResponse.json([])
      }),
    )

    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByTestId('active-provider-section')).toBeInTheDocument()
    expect(screen.queryByTestId('workload-orphans-card')).not.toBeInTheDocument()
    expect(screen.queryByText(/stranded workload/i)).not.toBeInTheDocument()
    expect(orphanRequests).toBe(0)
  })

  it('renders the stranded-workload card on the Docker provider', async () => {
    respondSettings(settingsResponse({ effectiveProvider: 'docker' }))
    server.use(http.get('/api/workloads/orphans', () => HttpResponse.json({ detail: 'down' }, { status: 503 })))

    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByTestId('workload-orphans-card')).toBeInTheDocument()
  })

  it('shows the effective provider and an auto-detected badge from the GET response', async () => {
    render(<WorkloadOrchestratorSettingsPage />)

    const badge = await screen.findByTestId('effective-provider')
    expect(badge).toHaveTextContent(/kubernetes/i)
    expect(screen.getByText(/auto-detected/i)).toBeInTheDocument()
  })

  it('disables every save, and the pause, for an operator WITHOUT workloads.approve', async () => {
    useAuthStore.setState({ user: buildUser(['integrations.manage']), status: 'authenticated' })
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByTestId('save-selection')).toBeDisabled()
    expect(screen.getByTestId('save-kubernetes')).toBeDisabled()
    expect(screen.getByTestId('save-docker')).toBeDisabled()
    expect(screen.getByTestId('save-manual')).toBeDisabled()
    expect(screen.getByRole('checkbox', { name: /pause reconciliation/i })).toBeDisabled()
    expect(screen.getAllByText(/workloads\.approve/i).length).toBeGreaterThanOrEqual(1)
  })

  it('keeps the settings visible and disables only the pause, with the notice, while workload operations is switched off', async () => {
    useAuthStore.setState({
      user: buildUser(['integrations.manage', 'workloads.approve'], ['Administrator'], { matterBridge: true, managedFeatures: [], workloadOperations: false }),
      status: 'authenticated',
    })
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByRole('checkbox', { name: /pause reconciliation/i })).toBeDisabled()
    expect(screen.getAllByText('Switched off by the deployment', { selector: 'p' }).length).toBeGreaterThanOrEqual(1)
    expect(screen.getByTestId('save-selection')).toBeEnabled()
  })
})

describe('WorkloadOrchestratorSettingsPage — each section saves through its own route', () => {
  it('saves the selection alone: the body is the selection record and no provider entry rides along', async () => {
    const captured = captureWrites()
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await user.click(await screen.findByText('Registry mirrors'))
    await user.click(screen.getByRole('button', { name: 'Add mirror' }))
    await user.type(screen.getByLabelText('Match registry'), 'ghcr.io')
    await user.type(screen.getByLabelText('Mirror registry'), 'mirror.test')
    await user.click(screen.getByTestId('save-selection'))

    await waitFor(() => expect(captured.writes).toHaveLength(1))
    expect(captured.writes[0]).toEqual({
      route: 'selection',
      body: { provider: 'kubernetes', mirrors: [{ matchRegistry: 'ghcr.io', mirrorRegistry: 'mirror.test' }] },
    })
  })

  it('saves the kubernetes entry alone, with its gateway URL inside it', async () => {
    const captured = captureWrites()
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const namespaceField = await screen.findByLabelText('Namespace')
    await user.clear(namespaceField)
    await user.paste('reeve-other')
    await user.click(screen.getByTestId('save-kubernetes'))

    await waitFor(() => expect(captured.writes).toHaveLength(1))
    expect(captured.writes[0].route).toBe('providers/kubernetes')
    expect(captured.writes[0].body).toMatchObject({
      namespace: 'reeve-other',
      connectionMode: 'inCluster',
      gatewayUrl: KUBERNETES_URL,
    })
    expect(captured.writes[0].body).not.toHaveProperty('provider')
    expect(captured.writes[0].body).not.toHaveProperty('providers')
  })

  it('saves the docker entry alone once its section is opened', async () => {
    const captured = captureWrites()
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await openSection(user, 'Docker settings')
    await user.click(screen.getByTestId('save-docker'))

    await waitFor(() => expect(captured.writes).toHaveLength(1))
    expect(captured.writes[0].route).toBe('providers/docker')
    expect(captured.writes[0].body).toMatchObject({ socketUri: 'unix:///var/run/docker.sock', gatewayUrl: DOCKER_URL })
  })

  it('saves the manual entry alone, and a cleared URL is sent as an explicit null', async () => {
    const captured = captureWrites()
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await openSection(user, 'Manual (external gateway) settings')
    await user.clear(await screen.findByDisplayValue(MANUAL_URL))
    await user.click(screen.getByTestId('save-manual'))

    await waitFor(() => expect(captured.writes).toHaveLength(1))
    expect(captured.writes[0]).toEqual({ route: 'providers/manual', body: { externalGatewayUrl: null } })
  })

  it('pausing asks for confirmation, then saves through its own route without the other sections', async () => {
    let paused = false
    const captured = captureWrites((route) => {
      if (route !== 'reconciliation-paused') {
        return undefined
      }
      paused = true
      return HttpResponse.json(settingsResponse({ paused }))
    })
    server.use(http.get(ROUTE, () => HttpResponse.json(settingsResponse({ paused }))))
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const pause = await screen.findByRole('checkbox', { name: /pause reconciliation/i })
    expect(pause).not.toBeChecked()
    await user.click(pause)

    const dialog = await screen.findByRole('dialog', { name: 'Pause reconciliation?' })
    expect(captured.writes).toEqual([])
    await user.click(within(dialog).getByRole('button', { name: 'Pause reconciliation' }))

    await waitFor(() => expect(captured.writes).toHaveLength(1))
    expect(captured.writes[0]).toEqual({ route: 'reconciliation-paused', body: { paused: true } })
    await waitFor(() => expect(screen.getByRole('checkbox', { name: /pause reconciliation/i })).toBeChecked())
  })

  it('cancelling the pause confirmation leaves reconciliation running and saves nothing', async () => {
    const captured = captureWrites()
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await user.click(await screen.findByRole('checkbox', { name: /pause reconciliation/i }))
    const dialog = await screen.findByRole('dialog', { name: 'Pause reconciliation?' })
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.getByRole('checkbox', { name: /pause reconciliation/i })).not.toBeChecked()
    expect(captured.writes).toEqual([])
  })

  it('resuming saves at once without a confirmation', async () => {
    let paused = true
    const captured = captureWrites((route) => {
      if (route !== 'reconciliation-paused') {
        return undefined
      }
      paused = false
      return HttpResponse.json(settingsResponse({ paused }))
    })
    server.use(http.get(ROUTE, () => HttpResponse.json(settingsResponse({ paused }))))
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const pause = await screen.findByRole('checkbox', { name: /pause reconciliation/i })
    await waitFor(() => expect(pause).toBeChecked())
    await user.click(pause)

    await waitFor(() => expect(captured.writes).toEqual([{ route: 'reconciliation-paused', body: { paused: false } }]))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('checkbox', { name: /pause reconciliation/i })).not.toBeChecked())
  })

  it('shows the pause as it was stored', async () => {
    respondSettings(settingsResponse({ paused: true }))
    render(<WorkloadOrchestratorSettingsPage />)

    expect(await screen.findByRole('checkbox', { name: /pause reconciliation/i })).toBeChecked()
  })

  it('pausing works whatever the other sections do: a refused selection leaves the pause saveable', async () => {
    const captured = captureWrites((route) =>
      route === 'selection' ? refusal({ code: 'provider_switch_blocked' }) : undefined,
    )
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await user.click(await screen.findByTestId('save-selection'))
    expect(await screen.findByTestId('provider-switch-blocked')).toBeInTheDocument()

    await user.click(screen.getByRole('checkbox', { name: /pause reconciliation/i }))
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Pause reconciliation' }))

    await waitFor(() => expect(captured.writes.map((w) => w.route)).toEqual(['selection', 'reconciliation-paused']))
  })

  it('saving one section leaves the unsaved edits of another section untouched', async () => {
    captureWrites()
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const namespaceField = await screen.findByLabelText('Namespace')
    await user.click(screen.getByText('Registry mirrors'))
    await user.click(screen.getByRole('button', { name: 'Add mirror' }))
    await user.clear(namespaceField)
    await user.paste('reeve-draft')
    await user.click(screen.getByTestId('save-selection'))

    await waitFor(() => expect(queryClient.isMutating()).toBe(0))
    await flushPending()
    expect((screen.getByLabelText('Namespace') as HTMLInputElement).value).toBe('reeve-draft')
  })

  it('refreshes the settings after each save', async () => {
    const captured = captureWrites()
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await screen.findByTestId('active-provider-section')
    await waitFor(() => expect(captured.gets.settings).toBe(1))

    await user.click(screen.getByTestId('save-selection'))
    await changesFrom()('Setting')
    await waitFor(() => expect(captured.gets.settings).toBe(2))

    await user.click(screen.getByTestId('save-kubernetes'))
    await changesFrom()('Setting')
    await waitFor(() => expect(captured.gets.settings).toBe(3))
  })

  it('shows a save failure that is not a refusal as an error, and keeps the typed values', async () => {
    captureWrites((route) =>
      route === 'providers/kubernetes' ? HttpResponse.json({ detail: 'settings store is locked' }, { status: 500 }) : undefined,
    )
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const namespaceField = await screen.findByLabelText('Namespace')
    await user.clear(namespaceField)
    await user.paste('reeve-other')
    await user.click(screen.getByTestId('save-kubernetes'))

    expect(await screen.findByRole('alert')).toHaveTextContent(/settings store is locked/i)
    expect((screen.getByLabelText('Namespace') as HTMLInputElement).value).toBe('reeve-other')
    expect(screen.queryByTestId('provider-in-use')).not.toBeInTheDocument()
  })

  it('a later successful save clears the error of the earlier failed one', async () => {
    let fail = true
    captureWrites((route) =>
      route === 'providers/kubernetes' && fail
        ? HttpResponse.json({ detail: 'settings store is locked' }, { status: 500 })
        : undefined,
    )
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await user.click(await screen.findByTestId('save-kubernetes'))
    expect(await screen.findByRole('alert')).toHaveTextContent(/locked/i)

    fail = false
    await user.click(screen.getByTestId('save-kubernetes'))
    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
  })
})

describe('WorkloadOrchestratorSettingsPage — refusals', () => {
  it('renders the provider-switch blocker list and migration guidance on a 409 provider_switch_blocked', async () => {
    captureWrites((route) =>
      route === 'selection'
        ? refusal({
            code: 'provider_switch_blocked',
            currentProvider: 'kubernetes',
            requestedProvider: 'manual',
            message: 'Terminate or migrate the live instances before switching provider.',
            blockingInstances: [
              { id: '33333333-3333-3333-3333-333333333333', pluginTypeId: 'acme/zwave', workloadId: 'zwave-adapter' },
              { id: '44444444-4444-4444-4444-444444444444', pluginTypeId: 'acme/mqtt', workloadId: 'mqtt-broker' },
            ],
          })
        : undefined,
    )
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await user.click(await screen.findByTestId('save-selection'))

    const blockPanel = await screen.findByTestId('provider-switch-blocked')
    expect(within(blockPanel).getByText(/zwave-adapter/)).toBeInTheDocument()
    expect(within(blockPanel).getByText(/mqtt-broker/)).toBeInTheDocument()
    expect(blockPanel).toHaveTextContent(/no in-place provider migration/i)
    expect(blockPanel).toHaveTextContent(/with data retention/i)
    expect(blockPanel).toHaveTextContent(/reinstall/i)
  })

  it('renders the in-use refusal of a namespace relocation with its instances and retained volumes', async () => {
    captureWrites((route) =>
      route === 'providers/kubernetes'
        ? refusal({
            code: 'provider_in_use',
            message: 'The kubernetes entry cannot be relocated while it is in use.',
            entries: [
              {
                provider: 'kubernetes',
                reason: 'one instance and one retained volume are bound to it',
                instances: [
                  { id: '33333333-3333-3333-3333-333333333333', pluginTypeId: 'acme/zwave', workloadId: 'zwave-adapter' },
                ],
                volumes: [
                  {
                    id: '55555555-5555-5555-5555-555555555555',
                    pluginTypeId: 'acme/mqtt',
                    workloadId: 'mqtt-broker',
                    volumeId: 'broker-data',
                  },
                ],
              },
            ],
          })
        : undefined,
    )
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const namespaceField = await screen.findByLabelText('Namespace')
    await user.clear(namespaceField)
    await user.paste('reeve-moved')
    await user.click(screen.getByTestId('save-kubernetes'))

    const panel = await screen.findByTestId('provider-in-use')
    expect(panel).toHaveTextContent(/cannot be relocated while it is in use/i)
    const entry = within(panel).getByTestId('in-use-kubernetes')
    expect(entry).toHaveTextContent(/one instance and one retained volume/i)
    expect(entry).toHaveTextContent(/zwave-adapter/)
    expect(entry).toHaveTextContent(/broker-data/)
    expect(panel).toHaveTextContent(/with data retention/i)
    expect(screen.queryByTestId('provider-switch-blocked')).not.toBeInTheDocument()
    expect((screen.getByLabelText('Namespace') as HTMLInputElement).value).toBe('reeve-moved')
  })

  it('shows the refusal under the section that was refused, not under the others', async () => {
    captureWrites((route) =>
      route === 'providers/kubernetes'
        ? refusal({
            code: 'provider_in_use',
            entries: [{ provider: 'kubernetes', reason: 'in use', instances: [], volumes: [] }],
          })
        : undefined,
    )
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await user.click(await screen.findByTestId('save-kubernetes'))
    await screen.findByTestId('provider-in-use')

    expect(screen.getAllByTestId('provider-in-use')).toHaveLength(1)
    await user.click(screen.getByTestId('save-selection'))
    await waitFor(() => expect(screen.queryByTestId('provider-in-use')).not.toBeInTheDocument())
  })

  it('surfaces a 400 kubeconfig validation error AT the field (not only in a generic alert)', async () => {
    respondSettings(
      settingsResponse({
        providers: {
          ...defaultProviders(),
          kubernetes: { namespace: 'reeve-workloads', connectionMode: 'remoteKubeconfig', kubeconfig: MASK },
        },
      }),
    )
    captureWrites((route) =>
      route === 'providers/kubernetes'
        ? HttpResponse.json({ detail: 'The kubeconfig names an unknown context "staging".', status: 400 }, { status: 400 })
        : undefined,
    )
    respondSettings(
      settingsResponse({
        providers: {
          ...defaultProviders(),
          kubernetes: { namespace: 'reeve-workloads', connectionMode: 'remoteKubeconfig', kubeconfig: MASK },
        },
      }),
    )
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await screen.findByTestId('k8s-kubeconfig')
    await user.click(screen.getByTestId('save-kubernetes'))

    const field = await screen.findByTestId('k8s-kubeconfig')
    await waitFor(() => expect(field).toHaveTextContent(/unknown context "staging"/i))
  })
})

describe('WorkloadOrchestratorSettingsPage — secrets and probe keys', () => {
  it('renders a key-rotation-blanked stored secret un-masked (empty), not as the sentinel', async () => {
    respondSettings(
      settingsResponse({
        providers: {
          ...defaultProviders(),
          docker: {
            socketUri: 'unix:///var/run/docker.sock',
            registryCredentials: [{ hostPattern: 'ghcr.io', username: 'bot', token: '' }],
          },
        },
      }),
    )
    render(<WorkloadOrchestratorSettingsPage />)

    const tokenField = (await screen.findByLabelText(/registry token/i)) as HTMLInputElement
    expect(tokenField.value).toBe('')
  })

  it('masks a stored registry-credential token and echoes the mask back verbatim on save (preserve-on-save)', async () => {
    const captured = captureWrites()
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const tokenField = (await screen.findByLabelText(/registry token/i)) as HTMLInputElement
    expect(tokenField.value).not.toContain('bot')
    expect(tokenField.value).toBe(MASK)

    await openSection(user, 'Docker settings')
    await user.click(screen.getByTestId('save-docker'))

    await waitFor(() => expect(captured.writes).toHaveLength(1))
    const body = captured.writes[0].body as { registryCredentials: { token: string }[] }
    expect(body.registryCredentials[0].token).toBe(MASK)
  })

  it('sends a freshly-typed registry-credential token as typed (not the mask)', async () => {
    const captured = captureWrites()
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const tokenField = await screen.findByLabelText(/registry token/i)
    await openSection(user, 'Docker settings')
    await user.clear(tokenField)
    await user.paste('brand-new-pat')
    await user.click(screen.getByTestId('save-docker'))

    await waitFor(() => expect(captured.writes).toHaveLength(1))
    const body = captured.writes[0].body as { registryCredentials: { token: string }[] }
    expect(body.registryCredentials[0].token).toBe('brand-new-pat')
  })

  it('masked-cred hostPattern: editing a masked credential host CLEARS the mask and blocks the docker save until re-typed', async () => {
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const hostField = await screen.findByLabelText(/host pattern/i)
    await openSection(user, 'Docker settings')
    await user.clear(hostField)
    await user.paste('registry.internal')

    const tokenField = (await screen.findByLabelText(/registry token/i)) as HTMLInputElement
    expect(tokenField.value).toBe('')

    expect(screen.getByTestId('save-docker')).toBeDisabled()
    expect(screen.getByTestId('credentials-invalid-hint')).toBeInTheDocument()
    expect(screen.getByTestId('save-kubernetes')).toBeEnabled()
    expect(screen.getByTestId('save-selection')).toBeEnabled()
  })

  it('a blanked (key-rotation-emptied) stored credential blocks the docker save with pointed copy', async () => {
    respondSettings(
      settingsResponse({
        providers: {
          ...defaultProviders(),
          docker: { registryCredentials: [{ hostPattern: 'ghcr.io', username: 'bot', token: '' }] },
        },
      }),
    )
    render(<WorkloadOrchestratorSettingsPage />)

    await screen.findByLabelText(/host pattern/i)
    expect(screen.getByTestId('save-docker')).toBeDisabled()
    expect(screen.getByTestId('credentials-invalid-hint')).toBeInTheDocument()
    expect(screen.getByTestId('registry-token-0')).toHaveTextContent(/enter a token or remove/i)
  })

  it('hides the kubeconfig fields in the default in-cluster mode and reveals them when remote is selected', async () => {
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await screen.findByTestId('active-provider-section')
    expect(screen.queryByTestId('k8s-kubeconfig')).not.toBeInTheDocument()

    await user.click(screen.getByRole('combobox', { name: /connection/i }))
    await user.click(await screen.findByRole('option', { name: /remote cluster/i }))

    expect(await screen.findByTestId('k8s-kubeconfig')).toBeInTheDocument()
    expect(screen.getByLabelText('Context')).toBeInTheDocument()
  })

  const remoteKubernetes = (): Providers => ({
    ...defaultProviders(),
    kubernetes: {
      namespace: 'reeve-workloads',
      connectionMode: 'remoteKubeconfig',
      kubeconfig: MASK,
      kubeconfigContext: 'prod-cluster',
    },
  })

  it('masks a stored kubeconfig and echoes the mask back verbatim on save (preserve-on-save)', async () => {
    respondSettings(settingsResponse({ providers: remoteKubernetes() }))
    const captured = captureWrites()
    respondSettings(settingsResponse({ providers: remoteKubernetes() }))
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const kubeconfigField = (await screen.findByTestId('k8s-kubeconfig')).querySelector('textarea') as HTMLTextAreaElement
    expect(kubeconfigField.value).not.toMatch(/apiVersion|kind: Config/)
    expect(kubeconfigField.value).toBe(MASK)

    await user.click(screen.getByTestId('save-kubernetes'))

    await waitFor(() => expect(captured.writes).toHaveLength(1))
    expect(captured.writes[0].body).toMatchObject({
      connectionMode: 'remoteKubeconfig',
      kubeconfig: MASK,
      kubeconfigContext: 'prod-cluster',
    })
  })

  it('sends a freshly-typed kubeconfig verbatim (not the mask)', async () => {
    const captured = captureWrites()
    respondSettings(settingsResponse({ providers: remoteKubernetes() }))
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    const kubeconfigField = (await screen.findByTestId('k8s-kubeconfig')).querySelector('textarea') as HTMLTextAreaElement
    await user.clear(kubeconfigField)
    await user.paste('apiVersion: v1')
    await user.click(screen.getByTestId('save-kubernetes'))

    await waitFor(() => expect(captured.writes).toHaveLength(1))
    expect(captured.writes[0].body).toMatchObject({ kubeconfig: 'apiVersion: v1' })
  })

  it('renders no probe-image or probe-freshness field and saves without probeResultMaxAgeMinutes', async () => {
    respondSettings(settingsResponse({ providers: defaultProviders() }))
    const captured = captureWrites()
    respondSettings(settingsResponse({ providers: defaultProviders() }))
    const user = setupUser()
    render(<WorkloadOrchestratorSettingsPage />)

    await screen.findByTestId('save-selection')
    expect(screen.queryByTestId('probe-result-max-age')).toBeNull()
    expect(screen.queryByTestId('k8s-probe-image')).toBeNull()
    expect(screen.queryByTestId('docker-probe-image')).toBeNull()

    await user.click(screen.getByTestId('save-selection'))

    await waitFor(() => expect(captured.writes).toHaveLength(1))
    expect(captured.writes[0].body).not.toHaveProperty('probeResultMaxAgeMinutes')
  })
})
