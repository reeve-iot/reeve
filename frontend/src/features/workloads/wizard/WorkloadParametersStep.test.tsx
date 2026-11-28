import { useState } from 'react'
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { WorkloadParametersStep } from './WorkloadParametersStep'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { networkAttachmentWire, probeResultWire } from '../../../test/workloadWire'
import type {
  WizardStepValidity,
  WorkloadWizardState,
  WorkloadWizardTarget,
  WorkloadWizardStepProps,
} from './wizardTypes'

beforeEach(() => {
  server.use(
    http.post('/api/workloads/install-preview/consent', () =>
      HttpResponse.json({
        ok: true,
        error: null,
        repositoryId: '11111111-1111-1111-1111-111111111111',
        version: '1.0.0',
        pluginTypeId: null,
        provider: null,
        requiresApprove: false,
        workloads: [],
      }),
    ),
  )
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  useAuthStore.setState({ status: 'unknown', user: null })
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

function noRetained() {
  server.use(http.get('/api/workloads/retained-volumes', () => HttpResponse.json({ items: [] })))
}

const EMPTY_STATE: WorkloadWizardState = {
  deploymentConsentAcknowledged: false,
  provider: null,
  parameters: {},
  retainedRestore: {},
}

interface ManifestFixture {
  pluginTypeId?: string
  deployment: {
    schemaVersion?: number
    workloads: {
      id: string
      displayName?: string
      parameters: unknown[]
      privileges?: { devices?: unknown[] }
    }[]
  }
}

function makeManifest(parameters: unknown[], workloadId = 'zwave-adapter'): string {
  return JSON.stringify({
    pluginTypeId: 'acme/zwave',
    deployment: {
      schemaVersion: 1,
      workloads: [{ id: workloadId, displayName: 'Z-Wave Adapter', parameters }],
    },
  } satisfies ManifestFixture)
}

function manifestWithSlot(opts: {
  parameter: string
  maxCount: number
  deviceKind?: string
  required?: boolean
}): string {
  return JSON.stringify({
    deployment: {
      workloads: [
        {
          id: 'wl',
          parameters: [
            {
              name: opts.parameter,
              type: 'devicePath',
              displayName: 'Card',
              required: opts.required === true,
            },
          ],
          privileges: {
            devices: [
              {
                parameter: opts.parameter,
                maxCount: opts.maxCount,
                ...(opts.deviceKind ? { deviceKind: opts.deviceKind } : {}),
              },
            ],
          },
        },
      ],
    },
  } satisfies ManifestFixture)
}

function makeTarget(manifestJson: string | null): WorkloadWizardTarget {
  return {
    repositoryId: 'repo-1',
    version: '1.0.0',
    seedKey: 'repo-1@1.0.0',
    moduleId: 'acme/zwave',
    manifestJson,
  }
}

function Harness({
  target,
  patchSpy,
  validitySpy,
  initialState = EMPTY_STATE,
  switchProviderTo,
}: {
  target: WorkloadWizardTarget
  patchSpy: (partial: Partial<WorkloadWizardState>) => void
  validitySpy: (validity: WizardStepValidity) => void
  initialState?: WorkloadWizardState
  switchProviderTo?: WorkloadWizardState['provider']
}) {
  const [state, setState] = useState<WorkloadWizardState>(initialState)
  const patch = (partial: Partial<WorkloadWizardState>) => {
    patchSpy(partial)
    setState((current) => ({ ...current, ...partial }))
  }
  return (
    <>
      {switchProviderTo ? (
        <button
          type="button"
          data-testid="test-switch-provider"
          onClick={() => patch({ provider: switchProviderTo })}
        >
          switch provider
        </button>
      ) : null}
      <WorkloadParametersStep
        target={target}
        state={state}
        patch={patch}
        onValidityChange={validitySpy}
        userPermissions={[]}
      />
    </>
  )
}

function renderStep(overrides: {
  target: WorkloadWizardTarget
  initialState?: WorkloadWizardState
  switchProviderTo?: WorkloadWizardState['provider']
}) {
  const patch = vi.fn<(partial: Partial<WorkloadWizardState>) => void>()
  const onValidityChange = vi.fn<(validity: WizardStepValidity) => void>()
  const result = wrap(
    <Harness
      target={overrides.target}
      patchSpy={patch}
      validitySpy={onValidityChange}
      initialState={overrides.initialState}
      switchProviderTo={overrides.switchProviderTo}
    />,
  )
  const props: Pick<WorkloadWizardStepProps, 'patch' | 'onValidityChange'> = { patch, onValidityChange }
  return { ...result, props }
}

describe('WorkloadParametersStep — widget selection', () => {
  it('renders a devicePath widget WITHOUT a manual SSH/ls hint', async () => {
    noRetained()
    const manifest = makeManifest([
      { name: 'serialPort', type: 'devicePath', displayName: 'Serial port', required: true },
    ])
    renderStep({ target: makeTarget(manifest) })

    const field = await screen.findByTestId('param-field-serialPort')
    expect(field).toBeInTheDocument()
    expect(screen.queryByText(/ls -l \/dev\/serial\/by-id\//)).not.toBeInTheDocument()
    expect(screen.queryByText(/ssh/i)).not.toBeInTheDocument()
  })

  it('renders a boolean parameter as a checkbox and a text/number fallback for unknown types', async () => {
    noRetained()
    const manifest = makeManifest([
      { name: 'verbose', type: 'boolean', displayName: 'Verbose logging' },
      { name: 'mystery', type: 'someUnknownType', displayName: 'Mystery' },
      { name: 'threads', type: 'integer', displayName: 'Threads' },
    ])
    renderStep({ target: makeTarget(manifest) })

    await screen.findByTestId('param-field-verbose')
    expect(screen.getByRole('checkbox', { name: /verbose logging/i })).toBeInTheDocument()
    expect(screen.getByTestId('param-field-mystery')).toBeInTheDocument()
    expect(screen.getByTestId('param-field-threads')).toBeInTheDocument()
  })

  it('seeds a parameter value from its declared default', async () => {
    noRetained()
    const manifest = makeManifest([
      { name: 'storageSize', type: 'storageSize', displayName: 'Storage size', default: '256Mi' },
    ])
    renderStep({ target: makeTarget(manifest) })

    const field = await screen.findByTestId('param-field-storageSize')
    const input = field.querySelector('input') as HTMLInputElement
    expect(input.value).toBe('256Mi')
  })
})

describe('WorkloadParametersStep — value capture', () => {
  it('typing into a parameter writes it to state.parameters via patch', async () => {
    noRetained()
    const user = setupUser()
    const manifest = makeManifest([
      { name: 'serialPort', type: 'devicePath', displayName: 'Serial port', required: true },
    ])
    const { props } = renderStep({ target: makeTarget(manifest) })

    const field = await screen.findByTestId('param-field-serialPort')
    const input = field.querySelector('input') as HTMLInputElement
    await user.type(input, '/dev/ttyUSB0')

    await waitFor(() => expect(input.value).toBe('/dev/ttyUSB0'))
    const last = (props.patch as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
    expect(last.parameters?.serialPort).toBe('/dev/ttyUSB0')
  })
})

describe('WorkloadParametersStep — required-parameter gate', () => {
  it('reports canAdvance:false when a required parameter is empty', async () => {
    noRetained()
    const manifest = makeManifest([
      { name: 'serialPort', type: 'devicePath', displayName: 'Serial port', required: true },
    ])
    const { props } = renderStep({ target: makeTarget(manifest) })

    await screen.findByTestId('param-field-serialPort')
    await waitFor(() => expect(props.onValidityChange).toHaveBeenCalled())
    const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0]
    expect(last.canAdvance).toBe(false)
  })

  it('reports canAdvance:true once every required parameter is non-empty (from defaults)', async () => {
    noRetained()
    const manifest = makeManifest([
      { name: 'serialPort', type: 'devicePath', displayName: 'Serial port', required: true, default: '/dev/ttyUSB0' },
      { name: 'notes', type: 'text', displayName: 'Notes', required: false },
    ])
    const { props } = renderStep({ target: makeTarget(manifest) })

    await screen.findByTestId('param-field-serialPort')
    await waitFor(() => {
      const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)?.[0]
      expect(last?.canAdvance).toBe(true)
    })
  })

  it('blocks advance for a required enum whose default is not a member of enumValues', async () => {
    noRetained()
    const user = setupUser()
    const manifest = makeManifest([
      {
        name: 'logLevel',
        type: 'enum',
        displayName: 'Log level',
        required: true,
        enumValues: ['info', 'warn', 'error'],
        default: 'verbose',
      },
    ])
    const { props } = renderStep({ target: makeTarget(manifest) })

    const field = await screen.findByTestId('param-field-logLevel')
    const input = field.querySelector('input') as HTMLInputElement
    expect(input.value).toBe('')
    await waitFor(() => {
      const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)?.[0]
      expect(last?.canAdvance).toBe(false)
    })

    await user.click(within(field).getByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: 'warn' }))
    await waitFor(() => {
      const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)?.[0]
      expect(last?.canAdvance).toBe(true)
    })
  })

  it('does not drop a same-named REQUIRED parameter declared by a second workload', async () => {
    noRetained()
    const manifest = JSON.stringify({
      pluginTypeId: 'acme/zwave',
      deployment: {
        schemaVersion: 1,
        workloads: [
          {
            id: 'wl-a',
            displayName: 'A',
            parameters: [{ name: 'apiToken', type: 'password', displayName: 'API token', required: false }],
          },
          {
            id: 'wl-b',
            displayName: 'B',
            parameters: [{ name: 'apiToken', type: 'password', displayName: 'API token', required: true }],
          },
        ],
      },
    } satisfies ManifestFixture)
    const { props } = renderStep({ target: makeTarget(manifest) })

    await screen.findByTestId('param-field-apiToken')
    await waitFor(() => {
      const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)?.[0]
      expect(last?.canAdvance).toBe(false)
    })
  })

  it('reports canAdvance:true when there are no parameters at all', async () => {
    noRetained()
    const manifest = makeManifest([])
    const { props } = renderStep({ target: makeTarget(manifest) })

    await waitFor(() => {
      const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)?.[0]
      expect(last?.canAdvance).toBe(true)
    })
  })
})

describe('WorkloadParametersStep — storage-class dropdown (probe-fed)', () => {
  const storageClassManifest = () =>
    makeManifest([{ name: 'storageClass', type: 'storageClass', displayName: 'Storage class' }])

  it('offers exactly the probe-reported storage classes as options and selecting one sets the param', async () => {
    noRetained()
    server.use(
      http.post('/api/integrations/workload-orchestrator/test', () =>
        HttpResponse.json(probeResultWire({ storageClasses: ['standard', 'fast'] })),
      ),
    )
    const user = setupUser()
    const { props } = renderStep({
      target: makeTarget(storageClassManifest()),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    const combobox = await screen.findByRole('combobox')
    await user.click(combobox)
    expect(await screen.findByRole('option', { name: 'standard' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'fast' })).toBeInTheDocument()

    await user.click(screen.getByRole('option', { name: 'fast' }))
    await waitFor(() => {
      const last = (props.patch as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
      expect(last.parameters?.storageClass).toBe('fast')
    })
  })

  it('degrades to a free-text field (and never blocks) for a non-kubernetes provider (e.g. docker)', async () => {
    noRetained()
    const { props } = renderStep({
      target: makeTarget(storageClassManifest()),
      initialState: { ...EMPTY_STATE, provider: 'docker' },
    })

    const field = await screen.findByTestId('param-field-storageClass')
    expect(field.querySelector('input')).toBeInTheDocument()
    expect(within(field).queryByRole('combobox')).not.toBeInTheDocument()
    await waitFor(() => {
      const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)?.[0]
      expect(last?.canAdvance).toBe(true)
    })
  })

  it('allows advancing when a REQUIRED storageClass is left blank (Cluster default is valid)', async () => {
    noRetained()
    const manifest = makeManifest([
      { name: 'storageClass', type: 'storageClass', displayName: 'Storage class', required: true },
    ])
    const { props } = renderStep({
      target: makeTarget(manifest),
      initialState: { ...EMPTY_STATE, provider: 'docker' },
    })

    const field = await screen.findByTestId('param-field-storageClass')
    expect((field.querySelector('input') as HTMLInputElement).value).toBe('')
    await waitFor(() => {
      const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)?.[0]
      expect(last?.canAdvance).toBe(true)
    })
  })

  it('degrades to a free-text field when the kubernetes probe reports no storage classes', async () => {
    noRetained()
    let probed = false
    server.use(
      http.post('/api/integrations/workload-orchestrator/test', () => {
        probed = true
        return HttpResponse.json(probeResultWire({ storageClasses: [] }))
      }),
    )
    renderStep({
      target: makeTarget(storageClassManifest()),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    await screen.findByTestId('param-field-storageClass')
    await waitFor(() => expect(probed).toBe(true))
    expect(screen.queryByRole('combobox')).not.toBeInTheDocument()
    const field = screen.getByTestId('param-field-storageClass')
    expect(field.querySelector('input')).toBeInTheDocument()
  })
})

describe('WorkloadParametersStep — device-path picker (k8s node inventory)', () => {
  const devicePathManifest = () =>
    makeManifest([{ name: 'serialPort', type: 'devicePath', displayName: 'Serial port', required: true }])

  it('lists discovered node device paths and still allows manual entry', async () => {
    noRetained()
    server.use(
      http.get('/api/workloads/node-inventory', () =>
        HttpResponse.json({
          ok: true,
          devices: [
            { nodeName: 'node-a', devicePath: '/dev/serial/by-id/usb-Zwave', deviceKind: 'usb-serial', label: 'Z-Wave stick' },
            { nodeName: 'node-b', devicePath: '/dev/serial/by-id/usb-Matter', deviceKind: 'usb-serial', label: null },
          ],
        }),
      ),
    )
    const user = setupUser()
    const { props } = renderStep({
      target: makeTarget(devicePathManifest()),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    const combobox = await screen.findByRole('combobox')
    await user.click(combobox)
    expect(await screen.findByRole('option', { name: /usb-Zwave/ })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: /usb-Matter/ })).toBeInTheDocument()

    await user.click(screen.getByRole('option', { name: /usb-Zwave/ }))
    await waitFor(() => {
      const last = (props.patch as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
      expect(last.parameters?.serialPort).toBe('/dev/serial/by-id/usb-Zwave')
    })

    const manual = screen.getByTestId('param-field-serialPort')
    const input = manual.querySelector('input') as HTMLInputElement
    await user.clear(input)
    await user.type(input, '/dev/ttyUSB9')
    await waitFor(() => {
      const last = (props.patch as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
      expect(last.parameters?.serialPort).toBe('/dev/ttyUSB9')
    })
  })

  it('degrades to manual-only when the node inventory is empty', async () => {
    noRetained()
    server.use(http.get('/api/workloads/node-inventory', () => HttpResponse.json({ ok: true, devices: [] })))
    renderStep({
      target: makeTarget(devicePathManifest()),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    await screen.findByTestId('param-field-serialPort')
    await waitFor(() => expect(screen.queryByRole('combobox')).not.toBeInTheDocument())
    expect(screen.getByTestId('param-field-serialPort').querySelector('input')).toBeInTheDocument()
  })

  it('does NOT query the node inventory for a non-kubernetes provider (docker) — manual entry only', async () => {
    noRetained()
    renderStep({
      target: makeTarget(devicePathManifest()),
      initialState: { ...EMPTY_STATE, provider: 'docker' },
    })

    await screen.findByTestId('param-field-serialPort')
    expect(screen.queryByTestId('device-path-discovered-serialPort')).not.toBeInTheDocument()
    expect(screen.getByTestId('device-discovery-start-serialPort')).toBeInTheDocument()
  })
})

describe('WorkloadParametersStep — device slots', () => {
  function stubInventory(devices: Record<string, unknown>[]) {
    server.use(http.get('/api/workloads/node-inventory', () => HttpResponse.json({ ok: true, devices })))
  }

  const RENDER_NODE = {
    nodeName: 'node-a',
    devicePath: '/dev/dri/renderD128',
    deviceKind: 'gpu-render',
    label: 'renderD128',
  }
  const ZIGBEE_STICK = {
    nodeName: 'node-a',
    devicePath: '/dev/serial/by-id/zigbee',
    deviceKind: 'usb-serial',
    label: 'CC2652',
  }

  it('narrows the k8s picker to the slot deviceKind', async () => {
    noRetained()
    stubInventory([RENDER_NODE, ZIGBEE_STICK])
    const user = setupUser()
    renderStep({
      target: makeTarget(manifestWithSlot({ parameter: 'acc', maxCount: 1, deviceKind: 'gpu-render' })),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    const discovered = await screen.findByTestId('device-path-discovered-acc')
    await user.click(within(discovered).getByRole('combobox'))
    expect(await screen.findByRole('option', { name: /renderD128/ })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: /CC2652/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('option', { name: /zigbee/ })).not.toBeInTheDocument()
  })

  it('renders one picker per index for a multi-device slot and writes the INDEXED key', async () => {
    noRetained()
    const user = setupUser()
    const { props } = renderStep({
      target: makeTarget(manifestWithSlot({ parameter: 'acc', maxCount: 3 })),
    })

    expect(await screen.findByTestId('device-path-acc[0]')).toBeInTheDocument()
    expect(screen.getByTestId('device-path-acc[2]')).toBeInTheDocument()
    expect(screen.queryByTestId('device-path-acc')).not.toBeInTheDocument()

    const input = within(screen.getByTestId('device-path-acc[1]')).getByRole('textbox') as HTMLInputElement
    await user.type(input, '/dev/dri/renderD129')
    await waitFor(() => {
      const last = (props.patch as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
      expect(last.parameters?.['acc[1]']).toBe('/dev/dri/renderD129')
    })
  })

  it('advances a REQUIRED multi-device slot once ANY index is filled', async () => {
    noRetained()
    const { props } = renderStep({
      target: makeTarget(manifestWithSlot({ parameter: 'acc', maxCount: 3, required: true })),
      initialState: { ...EMPTY_STATE, parameters: { 'acc[2]': '/dev/dri/renderD128' } },
    })

    await screen.findByTestId('device-path-acc[0]')
    await waitFor(() => {
      const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)?.[0]
      expect(last?.canAdvance).toBe(true)
    })
  })

  it('blocks a REQUIRED multi-device slot whose indices are blank even when the DECLARED key is filled', async () => {
    noRetained()
    const { props } = renderStep({
      target: makeTarget(manifestWithSlot({ parameter: 'acc', maxCount: 3, required: true })),
      initialState: { ...EMPTY_STATE, parameters: { acc: '/dev/dri/renderD128' } },
    })

    await screen.findByTestId('device-path-acc[0]')
    await waitFor(() => {
      const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)?.[0]
      expect(last?.canAdvance).toBe(false)
    })
    const wroteDeclaredKey = (props.patch as ReturnType<typeof vi.fn>).mock.calls.some((call) =>
      Object.prototype.hasOwnProperty.call(
        (call[0] as Partial<WorkloadWizardState>).parameters ?? {},
        'acc',
      ),
    )
    expect(wroteDeclaredKey).toBe(false)
  })

  it('says the class filter found nothing rather than silently widening the picker', async () => {
    noRetained()
    stubInventory([RENDER_NODE])
    renderStep({
      target: makeTarget(manifestWithSlot({ parameter: 'acc', maxCount: 1, deviceKind: 'accelerator' })),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    const notice = await screen.findByTestId('device-path-none-of-kind-acc')
    expect(notice).toHaveTextContent(/accelerator/)
    expect(screen.queryByTestId('device-path-discovered-acc')).not.toBeInTheDocument()
  })
})

describe('WorkloadParametersStep — device discovery (docker consent-gated)', () => {
  const devicePathManifest = () =>
    makeManifest([{ name: 'serialPort', type: 'devicePath', displayName: 'Serial port', required: true }])

  function installDiscoveryHandler(sentAcks: boolean[]) {
    server.use(
      http.post('/api/workloads/device-discovery', async ({ request }) => {
        const body = (await request.json()) as { acknowledged?: boolean }
        const acknowledged = body?.acknowledged === true
        sentAcks.push(acknowledged)
        const disclosure = { code: 'host-dev-read', label: 'This reads the host /dev/serial/by-id directory.', severity: 'danger' }
        if (!acknowledged) {
          return HttpResponse.json({ ok: true, acknowledged: false, ran: false, disclosure, devices: [], message: null })
        }
        return HttpResponse.json({
          ok: true,
          acknowledged: true,
          ran: true,
          disclosure,
          devices: [{ path: '/dev/serial/by-id/usb-Docker-Radio' }],
          message: null,
        })
      }),
    )
  }

  it('is fail-closed: never runs the helper until the danger disclosure is acknowledged, then lists devices', async () => {
    noRetained()
    const sentAcks: boolean[] = []
    installDiscoveryHandler(sentAcks)
    const user = setupUser()
    const { props } = renderStep({
      target: makeTarget(devicePathManifest()),
      initialState: { ...EMPTY_STATE, provider: 'docker' },
    })

    await screen.findByTestId('device-discovery-start-serialPort')
    expect(sentAcks).toEqual([])

    await user.click(screen.getByTestId('device-discovery-start-serialPort'))
    const disclosure = await screen.findByTestId('device-discovery-disclosure-serialPort')
    expect(within(disclosure).getByText(/reads the host \/dev\/serial\/by-id/i)).toBeInTheDocument()
    expect(sentAcks).toEqual([false])

    const runButton = screen.getByTestId('device-discovery-run-serialPort') as HTMLButtonElement
    expect(runButton).toBeDisabled()
    expect(sentAcks).toEqual([false])

    const ackCheckbox = within(screen.getByTestId('device-discovery-ack-serialPort')).getByRole('checkbox')
    await user.click(ackCheckbox)
    await waitFor(() => expect(runButton).toBeEnabled())
    await user.click(runButton)

    await waitFor(() => expect(sentAcks).toEqual([false, true]))
    const combobox = await screen.findByRole('combobox')
    await user.click(combobox)
    await user.click(await screen.findByRole('option', { name: '/dev/serial/by-id/usb-Docker-Radio' }))
    await waitFor(() => {
      const last = (props.patch as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
      expect(last.parameters?.serialPort).toBe('/dev/serial/by-id/usb-Docker-Radio')
    })

    expect(screen.getByTestId('param-field-serialPort').querySelector('input')).toBeInTheDocument()
  })
})

describe('WorkloadParametersStep — defensive parse', () => {
  it('renders an empty form (no crash) when manifestJson is malformed', async () => {
    noRetained()
    const { props } = renderStep({ target: makeTarget('{ this is not json') })

    await waitFor(() => expect(props.onValidityChange).toHaveBeenCalled())
    expect(screen.queryByTestId(/^param-field-/)).not.toBeInTheDocument()
    const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0]
    expect(last.canAdvance).toBe(true)
  })

  it('renders an empty form (no crash) when manifestJson is null', async () => {
    noRetained()
    renderStep({ target: makeTarget(null) })
    await waitFor(() => expect(screen.queryByTestId(/^param-field-/)).not.toBeInTheDocument())
  })
})

const CONSENT_REPO_GUID = '11111111-1111-1111-1111-111111111111'

function modeDescriptor(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    name: 'network.mode',
    type: 'enum',
    enumValues: ['cluster', 'hostNetwork', 'operatorNetwork'],
    default: 'hostNetwork',
    hint: "Where this workload's network interface lives.",
    applicableModes: ['cluster', 'hostNetwork', 'operatorNetwork'],
    providerApplicable: true,
    renderable: true,
    ...overrides,
  }
}

function attachmentsDescriptor(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    name: 'network.attachments',
    type: 'networkAttachment',
    enumValues: null,
    default: null,
    applicableModes: null,
    hint: 'The network(s) to attach, in order.',
    providerApplicable: true,
    renderable: true,
    ...overrides,
  }
}

function nonRenderableDescriptor(name: string, type: string): Record<string, unknown> {
  return {
    name,
    type,
    enumValues: null,
    default: null,
    hint: null,
    applicableModes: null,
    providerApplicable: true,
    renderable: false,
  }
}

function consentWorkload(reservedParameters: unknown[]): Record<string, unknown> {
  return {
    workloadId: 'zwave-adapter',
    imageRef: 'ghcr.io/acme/zwave:1.0.0',
    imageDigest: null,
    registryHost: 'ghcr.io',
    crossRegistry: false,
    privileges: [],
    volumes: [],
    authorDisplayName: null,
    authorDescription: null,
    authorMdnsJustification: null,
    unsupportedPodPatch: null,
    dangerousPointers: [],
    requiresApprove: false,
    reservedParameters,
  }
}

function stubDescriptors(reservedParameters: unknown[]): { bodies: Record<string, unknown>[] } {
  const bodies: Record<string, unknown>[] = []
  server.use(
    http.post('/api/workloads/install-preview/consent', async ({ request }) => {
      const body = (await request.json()) as Record<string, unknown>
      bodies.push(body)
      return HttpResponse.json({
        ok: true,
        repositoryId: CONSENT_REPO_GUID,
        version: '1.0.0',
        error: null,
        pluginTypeId: null,
        provider: body.provider ?? null,
        requiresApprove: false,
        workloads: [consentWorkload(reservedParameters)],
      })
    }),
  )
  return { bodies }
}

function stubAttachments(items: Record<string, unknown>[], unavailableReason?: string) {
  server.use(
    http.get('/api/workloads/network-attachments', () =>
      HttpResponse.json({
        provider: 'kubernetes',
        items,
        unavailableReason: unavailableReason ?? null,
      }),
    ),
  )
}

describe('WorkloadParametersStep — only `renderable` descriptors get a control', () => {
  it('renders NO control for a renderable:false descriptor (resources.limits.memory, port.{name}.hostPort, existingClaim.{volumeId})', async () => {
    noRetained()
    stubDescriptors([
      modeDescriptor(),
      attachmentsDescriptor(),
      nonRenderableDescriptor('resources.requests.cpu', 'text'),
      nonRenderableDescriptor('resources.limits.memory', 'text'),
      nonRenderableDescriptor('port.web.hostPort', 'integer'),
      nonRenderableDescriptor('existingClaim.data', 'text'),
      nonRenderableDescriptor('volumeSize.data', 'storageSize'),
      nonRenderableDescriptor('dbusHostPath', 'text'),
    ])
    renderStep({
      target: makeTarget(makeManifest([])),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    expect(await screen.findByTestId('param-field-network.mode')).toBeInTheDocument()
    for (const name of [
      'resources.requests.cpu',
      'resources.limits.memory',
      'port.web.hostPort',
      'existingClaim.data',
      'volumeSize.data',
      'dbusHostPath',
    ]) {
      expect(screen.queryByTestId(`param-field-${name}`)).not.toBeInTheDocument()
    }
  })
})

describe('WorkloadParametersStep — zero declared parameters + hostNetwork:true', () => {
  it('renders BOTH the mode control and (on operatorNetwork) the picker for a manifest with NO declared parameters', async () => {
    noRetained()
    stubDescriptors([modeDescriptor(), attachmentsDescriptor()])
    stubAttachments([networkAttachmentWire('iot-macvlan')])
    const user = setupUser()
    const { props } = renderStep({
      target: makeTarget(makeManifest([])),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    const mode = await screen.findByTestId('param-field-network.mode')
    expect(mode).toBeInTheDocument()
    expect(screen.queryByTestId('workload-parameters-none')).not.toBeInTheDocument()

    expect(screen.getByRole('radio', { name: /Host network/ })).toBeChecked()
    expect(screen.queryByTestId('param-field-network.attachments')).not.toBeInTheDocument()

    await user.click(screen.getByRole('radio', { name: /Operator network/ }))
    await waitFor(() => {
      const last = (props.patch as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
      expect(last.parameters?.['network.mode']).toBe('operatorNetwork')
    })
    expect(await screen.findByTestId('param-field-network.attachments')).toBeInTheDocument()
    await user.click(screen.getByTestId('param-field-network.attachments').querySelector('[role="combobox"]')!)
    expect(await screen.findByRole('option', { name: /iot-macvlan/ })).toBeInTheDocument()
  })

  it('never blocks advance on an attachment control the mode gate has HIDDEN', async () => {
    noRetained()
    stubDescriptors([modeDescriptor(), attachmentsDescriptor()])
    const { props } = renderStep({
      target: makeTarget(
        makeManifest([
          { name: 'extraNet', type: 'networkAttachment', displayName: 'Extra network', required: true },
        ]),
      ),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    await screen.findByTestId('param-field-network.mode')
    expect(screen.queryByTestId('param-field-extraNet')).not.toBeInTheDocument()
    await waitFor(() => {
      const last = (props.onValidityChange as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0]
      expect(last.canAdvance).toBe(true)
    })
  })
})

describe('WorkloadParametersStep — the mode control reads the DESCRIPTOR', () => {
  it('takes its options from the descriptor applicableModes — not from enumValues, and not from manifestJson', async () => {
    noRetained()
    stubDescriptors([
      modeDescriptor({
        enumValues: ['cluster', 'hostNetwork', 'operatorNetwork'],
        applicableModes: ['cluster', 'operatorNetwork'],
        default: 'cluster',
      }),
      attachmentsDescriptor(),
    ])
    renderStep({
      target: makeTarget(
        makeManifest([
          { name: 'network.mode', type: 'enum', enumValues: ['banana', 'cluster'], default: 'cluster' },
        ]),
      ),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    expect(await screen.findByRole('radio', { name: /Cluster network/ })).toBeInTheDocument()
    expect(screen.getByRole('radio', { name: /Operator network/ })).toBeInTheDocument()
    expect(screen.queryByRole('radio', { name: /Host network/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('radio', { name: /banana/ })).not.toBeInTheDocument()
    expect(screen.queryByText(/banana/)).not.toBeInTheDocument()
  })

  it('lets an author re-declaration WIN for `default` and `hint` (Rule 16) while the options stay Reeve’s', async () => {
    noRetained()
    stubDescriptors([modeDescriptor({ default: 'hostNetwork', hint: 'Reeve hint' }), attachmentsDescriptor()])
    renderStep({
      target: makeTarget(
        makeManifest([
          {
            name: 'network.mode',
            type: 'enum',
            displayName: 'Attachment posture',
            default: 'cluster',
            hint: 'Our adapter prefers the cluster network.',
          },
        ]),
      ),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    expect(await screen.findByRole('radio', { name: /Cluster network/ })).toBeChecked()
    expect(screen.getByText(/Our adapter prefers the cluster network\./)).toBeInTheDocument()
    expect(screen.queryByText('Reeve hint')).not.toBeInTheDocument()
    expect(screen.getByText('Attachment posture')).toBeInTheDocument()
    expect(screen.getAllByTestId('param-field-network.mode')).toHaveLength(1)
    expect(screen.getByRole('radio', { name: /Operator network/ })).toBeInTheDocument()
    expect(screen.getByRole('radio', { name: /Host network/ })).toBeInTheDocument()
  })

  it('keys the descriptor query on the SELECTED PROVIDER and refetches it when the provider switches', async () => {
    noRetained()
    const { bodies } = stubDescriptors([modeDescriptor(), attachmentsDescriptor()])
    const user = setupUser()
    renderStep({
      target: makeTarget(makeManifest([])),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
      switchProviderTo: 'docker',
    })

    await screen.findByTestId('param-field-network.mode')
    await waitFor(() => expect(bodies).toHaveLength(1))
    expect(bodies[0].provider).toBe('kubernetes')

    await user.click(screen.getByTestId('test-switch-provider'))
    await waitFor(() => expect(bodies).toHaveLength(2))
    expect(bodies[1].provider).toBe('docker')
  })
})

describe('WorkloadParametersStep — Parameters does no daemon-OS reasoning', () => {
  it('still offers operatorNetwork, ENABLED, on a Docker provider', async () => {
    noRetained()
    stubDescriptors([modeDescriptor(), attachmentsDescriptor()])
    renderStep({
      target: makeTarget(makeManifest([])),
      initialState: { ...EMPTY_STATE, provider: 'docker' },
    })

    await screen.findByTestId('param-field-network.mode')
    const operatorNetwork = screen.getByRole('radio', { name: /Operator network/ })
    expect(operatorNetwork).toBeInTheDocument()
    expect(operatorNetwork).toBeEnabled()

    const step = screen.getByTestId('workload-parameters-form')
    expect(step.textContent ?? '').not.toMatch(/daemon|Docker Desktop|non-Linux|operating system|macOS|Windows/i)
  })
})

describe('parameter sections', () => {
  function renderWithSections(parameters: unknown[]) {
    noRetained()
    return renderStep({ target: makeTarget(makeManifest(parameters)) })
  }

  it('renders a heading per declared section, in first-appearance order', () => {
    renderWithSections([
      { name: 'bt', type: 'text', displayName: 'BT adapter', section: 'Bluetooth' },
      { name: 'loose', type: 'text', displayName: 'Loose one' },
      { name: 'radio', type: 'text', displayName: 'Radio', section: 'Thread radio' },
    ])

    const bluetooth = screen.getByTestId('workload-parameter-section-bluetooth')
    const thread = screen.getByTestId('workload-parameter-section-thread-radio')
    expect(bluetooth).toHaveTextContent('Bluetooth')
    expect(thread).toHaveTextContent('Thread radio')
    expect(bluetooth.compareDocumentPosition(thread) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })

  it('renders a provider-backed SecretField for a password parameter in the install wizard', async () => {
    const user = setupUser()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(http.get('/api/secrets/providers', () => HttpResponse.json({
      providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: false }],
      requireReferences: false,
    })))
    noRetained()
    renderStep({ target: makeTarget(makeManifest([{ name: 'API_TOKEN', type: 'password', displayName: 'API token' }])) })
    await user.click((await screen.findAllByRole('combobox'))[0]!)
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    expect(screen.getAllByRole('combobox')).toHaveLength(2)
  })

  it('keeps an existing password when the wizard reference is left incomplete', async () => {
    const user = setupUser()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(http.get('/api/secrets/providers', () => HttpResponse.json({
      providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: false }],
      requireReferences: false,
    })))
    noRetained()
    const { props } = renderStep({
      target: makeTarget(makeManifest([{ name: 'API_TOKEN', type: 'password', displayName: 'API token' }])),
      initialState: { ...EMPTY_STATE, parameters: { API_TOKEN: '***' } },
    })
    await user.click((await screen.findAllByRole('combobox'))[0]!)
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    await user.click(screen.getAllByRole('combobox')[1]!)
    await user.click(screen.getByRole('option', { name: /home-vault/i }))
    await user.type(screen.getByLabelText('Path'), 'app/token')
    await user.type(screen.getByLabelText('Key'), 'replacement')
    await user.clear(screen.getByLabelText('Key'))
    expect(props.patch).toHaveBeenLastCalledWith(expect.objectContaining({ parameters: expect.objectContaining({ API_TOKEN: '***' }) }))
  })

  it('renders the ungrouped parameter above every heading', () => {
    renderWithSections([
      { name: 'bt', type: 'text', displayName: 'BT adapter', section: 'Bluetooth' },
      { name: 'loose', type: 'text', displayName: 'Loose one' },
    ])

    const loose = screen.getByTestId('param-field-loose')
    const bluetooth = screen.getByTestId('workload-parameter-section-bluetooth')
    expect(loose.compareDocumentPosition(bluetooth) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })

  it('keeps every field addressable by its existing test id', () => {
    renderWithSections([{ name: 'radio', type: 'text', displayName: 'Radio', section: 'Thread radio' }])

    expect(screen.getByTestId('param-field-radio')).toBeInTheDocument()
  })

  it('renders no heading at all when nothing declares a section', () => {
    renderWithSections([{ name: 'radio', type: 'text', displayName: 'Radio' }])

    expect(screen.queryByTestId(/^workload-parameter-section-/)).toBeNull()
    expect(screen.getByTestId('param-field-radio')).toBeInTheDocument()
  })

  it('exposes each section as a named group, not just a visual heading', () => {
    renderWithSections([{ name: 'radio', type: 'text', displayName: 'Radio', section: 'Thread radio' }])

    expect(screen.getByRole('group', { name: 'Thread radio' })).toContainElement(
      screen.getByTestId('param-field-radio'),
    )
  })

  it('files the synthesized network control under the Reeve-owned Network heading, last', async () => {
    noRetained()
    stubDescriptors([modeDescriptor()])
    renderStep({
      target: makeTarget(
        makeManifest([{ name: 'radio', type: 'text', displayName: 'Radio', section: 'Thread radio' }]),
      ),
      initialState: { ...EMPTY_STATE, provider: 'kubernetes' },
    })

    const mode = await screen.findByTestId('param-field-network.mode')
    const network = screen.getByRole('group', { name: 'Network' })
    expect(network).toContainElement(mode)
    const thread = screen.getByTestId('workload-parameter-section-thread-radio')
    expect(thread.compareDocumentPosition(network) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })
})

describe('parameter switches', () => {
  const switched = [
    {
      name: 'source',
      type: 'enum',
      section: 'Radio',
      enumValues: ['none', 'proxy', 'esp'],
      default: 'none',
      widget: 'radio',
      enumLabels: { none: 'None', proxy: 'Proxy', esp: 'ESP' },
      reveals: { proxy: ['Radio: proxy'], esp: ['Radio: ESP'] },
    },
    { name: 'proxyUrl', type: 'text', section: 'Radio: proxy' },
    { name: 'espHost', type: 'text', section: 'Radio: ESP' },
    { name: 'radioNext', type: 'text', section: 'Radio' },
    { name: 'later', type: 'text', section: 'Later' },
  ]

  it('changes the visible section and retains values from a hidden section', async () => {
    noRetained()
    const user = setupUser()
    const { props } = renderStep({ target: makeTarget(makeManifest(switched)) })

    expect(await screen.findByRole('radio', { name: 'None' })).toBeChecked()
    await user.click(screen.getByRole('radio', { name: 'Proxy' }))
    const field = await screen.findByTestId('param-field-proxyUrl')
    const radioGroup = screen.getByRole('group', { name: 'Radio' })
    const nextField = screen.getByTestId('param-field-radioNext')
    const revealedSection = screen.getByTestId('workload-parameter-section-radio-proxy')
    expect(within(radioGroup).getByTestId('param-field-proxyUrl')).toBe(field)
    expect(screen.getByRole('radiogroup').compareDocumentPosition(field) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(field.compareDocumentPosition(nextField) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(revealedSection.compareDocumentPosition(screen.getByTestId('param-field-later')) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    await user.type(field.querySelector('input') as HTMLInputElement, 'proxy.local')
    await user.click(screen.getByRole('radio', { name: 'ESP' }))

    expect(await screen.findByTestId('param-field-espHost')).toBeInTheDocument()
    expect(screen.queryByTestId('param-field-proxyUrl')).toBeNull()
    const last = (props.patch as ReturnType<typeof vi.fn>).mock.calls.at(-1)![0] as Partial<WorkloadWizardState>
    expect(last.parameters?.source).toBe('esp')
    expect(last.parameters?.proxyUrl).toBe('proxy.local')
  })

  it('labels options on a select switch', async () => {
    noRetained()
    const user = setupUser()
    const selectParameters = switched.map((parameter) =>
      parameter.name === 'source'
        ? { ...parameter, widget: 'select', enumLabels: { proxy: 'Bluetooth proxy' } }
        : parameter,
    )
    renderStep({ target: makeTarget(makeManifest(selectParameters)) })

    const field = await screen.findByTestId('param-field-source')
    await user.click(within(field).getByRole('combobox'))
    expect(await screen.findByRole('option', { name: 'Bluetooth proxy' })).toBeInTheDocument()
  })
})
