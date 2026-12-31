import { cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { networkAttachmentWire } from '../../../test/workloadWire'
import type { WorkloadReservedParameterDescriptor } from '../../../contracts/generated/workloads'
import { WorkloadParameterEditForm } from './WorkloadParameterEditForm'
import { useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { render as renderWithProviders } from '../../../test/render'
import { queryClient } from '../../../lib/queryClient'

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

const WORKLOAD_ID = 'zwave'

const MANIFEST = JSON.stringify({
  deployment: {
    workloads: [
      {
        id: WORKLOAD_ID,
        parameters: [
          { name: 'LOG_LEVEL', type: 'text', displayName: 'Log level', required: true },
          { name: 'existingClaim.data', type: 'text', displayName: 'Existing claim (data)' },
          { name: 'SERIAL_PORT', type: 'devicePath', displayName: 'Serial device' },
          { name: 'API_TOKEN', type: 'password', displayName: 'API token' },
        ],
      },
      {
        id: 'other',
        parameters: [{ name: 'OTHER_ONLY', type: 'text', displayName: 'Other only' }],
      },
    ],
  },
})

const CURRENT = {
  LOG_LEVEL: 'info',
  'existingClaim.data': 'pvc-abc',
  SERIAL_PORT: '/dev/ttyUSB0',
  API_TOKEN: '***',
}

describe('WorkloadParameterEditForm — existingClaim.* excluded', () => {
  it('renders editable params but never an existingClaim.* field', () => {
    wrap(
      <WorkloadParameterEditForm
        manifestJson={MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={CURRENT}
        canApprove={true}
        onSubmit={vi.fn()}
      />,
    )

    expect(screen.getByTestId('param-field-LOG_LEVEL')).toBeInTheDocument()
    expect(screen.getByTestId('param-field-SERIAL_PORT')).toBeInTheDocument()
    expect(screen.queryByTestId('param-field-existingClaim.data')).toBeNull()
    expect(screen.queryByTestId('param-field-OTHER_ONLY')).toBeNull()
  })

  it('does not send any existingClaim.* key in the submitted parameter set', async () => {
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={CURRENT}
        canApprove={true}
        onSubmit={onSubmit}
      />,
    )

    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).toHaveBeenCalledTimes(1)
    const submitted = onSubmit.mock.calls[0][0] as Record<string, string | null>
    expect(Object.keys(submitted)).not.toContain('existingClaim.data')
    expect(Object.keys(submitted)).toContain('LOG_LEVEL')
  })
})

describe('WorkloadParameterEditForm — masked-secret round-trip', () => {
  const versionedProvider = () => {
    server.use(
      http.get('/api/secrets/providers', () => HttpResponse.json({
        providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: true }],
        requireReferences: false,
      })),
      http.get('/api/secrets/providers/home-vault/versions', ({ request }) => {
        const path = new URL(request.url).searchParams.get('path')
        return HttpResponse.json(path === 'app/changed' ? ['2', '1'] : ['7', '6'])
      }),
    )
  }

  it('leaves an existing unpinned reference unchanged while another parameter is edited', async () => {
    const user = setupUser()
    const onSubmit = vi.fn()
    queryClient.clear()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    let versionsResponse!: () => void
    const receivedVersions = new Promise<void>((resolve) => { versionsResponse = resolve })
    server.use(
      http.get('/api/secrets/providers', () => HttpResponse.json({
        providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: true }],
        requireReferences: false,
      })),
      http.get('/api/secrets/providers/home-vault/versions', () => {
        versionsResponse()
        return HttpResponse.json(['7', '6'])
      }),
    )
    const currentValues = { ...CURRENT, API_TOKEN: 'ref:home-vault:app/token#value' }
    renderWithProviders(<WorkloadParameterEditForm manifestJson={MANIFEST} workloadId={WORKLOAD_ID} currentValues={currentValues}
      canApprove onSubmit={onSubmit} />)

    await screen.findByText('home-vault (vault)')
    await receivedVersions
    const logLevel = screen.getByRole('textbox', { name: /Log level/i })
    await user.clear(logLevel)
    await user.type(logLevel, 'debug')
    await user.click(screen.getAllByRole('combobox').at(-1)!)
    await screen.findByRole('option', { name: '7' })
    await user.keyboard('{Escape}')
    await user.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ API_TOKEN: 'ref:home-vault:app/token#value', LOG_LEVEL: 'debug' }))
  })

  it('pins a newly built workload reference to the provider latest version', async () => {
    const user = setupUser()
    const onSubmit = vi.fn()
    queryClient.clear()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    versionedProvider()
    renderWithProviders(<WorkloadParameterEditForm manifestJson={MANIFEST} workloadId={WORKLOAD_ID} currentValues={CURRENT}
      canApprove onSubmit={onSubmit} />)

    await user.click((await screen.findAllByRole('combobox'))[0]!)
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    await user.click(screen.getAllByRole('combobox')[1]!)
    await user.click(screen.getByRole('option', { name: /home-vault/i }))
    await user.type(screen.getByLabelText('Path'), 'app/token')
    await user.type(screen.getByLabelText('Key'), 'value')
    await screen.findByText('7')
    await user.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ API_TOKEN: 'ref:home-vault:app/token#value@7' }))
  })

  it('repins to the new path after an operator changes path', async () => {
    const user = setupUser()
    const onSubmit = vi.fn()
    queryClient.clear()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    versionedProvider()
    renderWithProviders(<WorkloadParameterEditForm manifestJson={MANIFEST} workloadId={WORKLOAD_ID} currentValues={CURRENT}
      canApprove onSubmit={onSubmit} />)

    await user.click((await screen.findAllByRole('combobox'))[0]!)
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    await user.click(screen.getAllByRole('combobox')[1]!)
    await user.click(screen.getByRole('option', { name: /home-vault/i }))
    await user.type(screen.getByLabelText('Path'), 'app/token')
    await user.type(screen.getByLabelText('Key'), 'value')
    await screen.findByText('7')
    await user.clear(screen.getByLabelText('Path'))
    await user.type(screen.getByLabelText('Path'), 'app/changed')
    await user.type(screen.getByLabelText('Key'), 'value')
    await screen.findByText('2')
    await user.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ API_TOKEN: 'ref:home-vault:app/changed#value@2' }))
  })

  it('keeps an existing pinned reference as stored', async () => {
    const onSubmit = vi.fn()
    queryClient.clear()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    versionedProvider()
    renderWithProviders(<WorkloadParameterEditForm manifestJson={MANIFEST} workloadId={WORKLOAD_ID}
      currentValues={{ ...CURRENT, API_TOKEN: 'ref:home-vault:app/token#value@3' }} canApprove onSubmit={onSubmit} />)
    await screen.findByText('home-vault (vault)')
    await userEvent.click(screen.getByRole('button', { name: /save/i }))
    expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ API_TOKEN: 'ref:home-vault:app/token#value@3' }))
  })

  it('submits the mask sentinel verbatim for an untouched password to retain the stored secret', async () => {
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={CURRENT}
        canApprove={true}
        onSubmit={onSubmit}
      />,
    )

    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    const submitted = onSubmit.mock.calls[0][0] as Record<string, string | null>
    expect(submitted.API_TOKEN).toBe('***')
  })

  it('submits a provider reference for an edited password parameter', async () => {
    const user = setupUser()
    const onSubmit = vi.fn()
    queryClient.clear()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(http.get('/api/secrets/providers', () => HttpResponse.json({
      providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: false }],
      requireReferences: false,
    })))
    renderWithProviders(<WorkloadParameterEditForm manifestJson={MANIFEST} workloadId={WORKLOAD_ID} currentValues={CURRENT}
      canApprove onSubmit={onSubmit} />)
    await user.click((await screen.findAllByRole('combobox'))[0]!)
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    await user.click(screen.getAllByRole('combobox')[1]!)
    await user.click(screen.getByRole('option', { name: /home-vault/i }))
    await user.type(screen.getByLabelText('Path'), 'app/token')
    await user.type(screen.getByLabelText('Key'), 'value')
    await user.click(screen.getByRole('button', { name: /save/i }))
    expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ API_TOKEN: 'ref:home-vault:app/token#value' }))
  })

  it('keeps the stored password when a replacement reference is left incomplete', async () => {
    const user = setupUser()
    const onSubmit = vi.fn()
    queryClient.clear()
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(http.get('/api/secrets/providers', () => HttpResponse.json({
      providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: false }],
      requireReferences: false,
    })))
    renderWithProviders(<WorkloadParameterEditForm manifestJson={MANIFEST} workloadId={WORKLOAD_ID} currentValues={CURRENT}
      canApprove onSubmit={onSubmit} />)
    await user.click((await screen.findAllByRole('combobox'))[0]!)
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    await user.click(screen.getAllByRole('combobox')[1]!)
    await user.click(screen.getByRole('option', { name: /home-vault/i }))
    await user.type(screen.getByLabelText('Path'), 'app/token')
    await user.type(screen.getByLabelText('Key'), 'replacement')
    await user.clear(screen.getByLabelText('Key'))
    await user.click(screen.getByRole('button', { name: /save/i }))
    expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ API_TOKEN: '***' }))
  })
})

describe('WorkloadParameterEditForm — approve pre-check for path widening', () => {
  it('warns and blocks submit when a device path is widened without workloads.approve', async () => {
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={CURRENT}
        canApprove={false}
        onSubmit={onSubmit}
      />,
    )

    const serial = within(screen.getByTestId('param-field-SERIAL_PORT')).getByRole('textbox')
    await userEvent.clear(serial)
    await userEvent.type(serial, '/dev/ttyACM0')

    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByTestId('workload-param-approve-warning')).toHaveTextContent(/workloads\.approve/i)
  })

  it('flags the name-reserved dbusHostPath (a plain text widget) as a path-widening consent event', async () => {
    const onSubmit = vi.fn()
    const manifest = JSON.stringify({
      deployment: {
        workloads: [
          { id: 'dbus-wl', parameters: [{ name: 'dbusHostPath', type: 'text', displayName: 'D-Bus host path' }] },
        ],
      },
    })
    wrap(
      <WorkloadParameterEditForm
        manifestJson={manifest}
        workloadId="dbus-wl"
        currentValues={{ dbusHostPath: '/var/run/dbus' }}
        canApprove={false}
        onSubmit={onSubmit}
      />,
    )

    const field = within(screen.getByTestId('param-field-dbusHostPath')).getByRole('textbox')
    await userEvent.clear(field)
    await userEvent.type(field, '/run/dbus/system_bus_socket')
    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByTestId('workload-param-approve-warning')).toHaveTextContent(/workloads\.approve/i)
  })

  it('does NOT flag a widen when a path param has NO stored value (seed=default), so an unrelated edit still saves', async () => {
    const onSubmit = vi.fn()
    const manifest = JSON.stringify({
      deployment: {
        workloads: [
          {
            id: WORKLOAD_ID,
            parameters: [
              { name: 'LOG_LEVEL', type: 'text', displayName: 'Log level' },
              { name: 'SERIAL_PORT', type: 'devicePath', displayName: 'Serial device', default: '/dev/ttyUSB0' },
            ],
          },
        ],
      },
    })
    wrap(
      <WorkloadParameterEditForm
        manifestJson={manifest}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info' }}
        canApprove={false}
        onSubmit={onSubmit}
      />,
    )

    const logLevel = within(screen.getByTestId('param-field-LOG_LEVEL')).getByRole('textbox')
    await userEvent.clear(logLevel)
    await userEvent.type(logLevel, 'debug')

    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    expect(screen.queryByTestId('workload-param-approve-warning')).toBeNull()
    expect(onSubmit).toHaveBeenCalledTimes(1)
  })

  it('STILL flags a widen when a path param HAS a stored value and it is changed', async () => {
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={CURRENT}
        canApprove={false}
        onSubmit={onSubmit}
      />,
    )

    const serial = within(screen.getByTestId('param-field-SERIAL_PORT')).getByRole('textbox')
    await userEvent.clear(serial)
    await userEvent.type(serial, '/dev/ttyACM0')
    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByTestId('workload-param-approve-warning')).toBeInTheDocument()
  })

  it('allows the same path widening when the operator HAS workloads.approve', async () => {
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={CURRENT}
        canApprove={true}
        onSubmit={onSubmit}
      />,
    )

    const serial = within(screen.getByTestId('param-field-SERIAL_PORT')).getByRole('textbox')
    await userEvent.clear(serial)
    await userEvent.type(serial, '/dev/ttyACM0')

    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).toHaveBeenCalledTimes(1)
    const submitted = onSubmit.mock.calls[0][0] as Record<string, string | null>
    expect(submitted.SERIAL_PORT).toBe('/dev/ttyACM0')
    expect(screen.queryByTestId('workload-param-approve-warning')).toBeNull()
  })
})

describe('WorkloadParameterEditForm — nodeSelector deflected to Relocate', () => {
  const NODESELECTOR_MANIFEST = JSON.stringify({
    deployment: {
      workloads: [
        {
          id: WORKLOAD_ID,
          parameters: [
            { name: 'LOG_LEVEL', type: 'text', displayName: 'Log level' },
            { name: 'PLACEMENT', type: 'nodeSelector', displayName: 'Node placement' },
          ],
        },
      ],
    },
  })

  it('does NOT render an editable nodeSelector field — it points to the Relocate flow instead', () => {
    wrap(
      <WorkloadParameterEditForm
        manifestJson={NODESELECTOR_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info', PLACEMENT: 'zone=a' }}
        canApprove
        onSubmit={vi.fn()}
      />,
    )

    expect(screen.queryByTestId('param-field-PLACEMENT')).toBeNull()
    const deflect = screen.getByTestId('param-relocate-deflect-PLACEMENT')
    expect(deflect).toHaveTextContent(/relocate/i)
    expect(within(deflect).queryByRole('textbox')).toBeNull()
    expect(within(screen.getByTestId('param-field-LOG_LEVEL')).getByRole('textbox')).toBeInTheDocument()
  })

  it('never submits a nodeSelector param value (it is owned by the Relocate flow, not this PUT)', async () => {
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={NODESELECTOR_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info', PLACEMENT: 'zone=a' }}
        canApprove
        onSubmit={onSubmit}
      />,
    )

    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).toHaveBeenCalledTimes(1)
    const submitted = onSubmit.mock.calls[0][0] as Record<string, string | null>
    expect(Object.keys(submitted)).not.toContain('PLACEMENT')
    expect(Object.keys(submitted)).toContain('LOG_LEVEL')
  })
})

function modeDescriptor(overrides: Partial<WorkloadReservedParameterDescriptor> = {}) {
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
  } as WorkloadReservedParameterDescriptor
}

function attachmentsDescriptor(overrides: Partial<WorkloadReservedParameterDescriptor> = {}) {
  return {
    name: 'network.attachments',
    type: 'networkAttachment',
    default: null,
    hint: 'The network(s) to attach, in order.',
    providerApplicable: true,
    renderable: true,
    ...overrides,
  } as WorkloadReservedParameterDescriptor
}

function nonRenderableDescriptor(name: string, type: string) {
  return { name, type, default: null, providerApplicable: true, renderable: false } as WorkloadReservedParameterDescriptor
}

function wrapWithQuery(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

function stubAttachments(items: Record<string, unknown>[]) {
  server.use(
    http.get('/api/workloads/network-attachments', () =>
      HttpResponse.json({ provider: 'kubernetes', items }),
    ),
  )
}

const NETWORKLESS_MANIFEST = JSON.stringify({
  deployment: {
    workloads: [{ id: WORKLOAD_ID, parameters: [{ name: 'LOG_LEVEL', type: 'text', displayName: 'Log level' }] }],
  },
})

describe('WorkloadParameterEditForm — the reserved network controls at day-2', () => {
  it('renders the mode control from the DESCRIPTORS for a manifest that declares no network parameter', async () => {
    wrapWithQuery(
      <WorkloadParameterEditForm
        manifestJson={NETWORKLESS_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info' }}
        canApprove
        onSubmit={vi.fn()}
        reservedParameters={[modeDescriptor(), attachmentsDescriptor()]}
        provider="kubernetes"
      />,
    )

    expect(await screen.findByTestId('param-field-network.mode')).toBeInTheDocument()
    for (const mode of ['cluster', 'hostNetwork', 'operatorNetwork']) {
      expect(screen.getByTestId(`param-field-network.mode-option-${mode}`)).toBeInTheDocument()
    }
    expect(screen.getByTestId('param-field-LOG_LEVEL')).toBeInTheDocument()
  })

  it('renders NOTHING for a renderable:false descriptor from the SAME exhaustive projection', async () => {
    wrapWithQuery(
      <WorkloadParameterEditForm
        manifestJson={NETWORKLESS_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info' }}
        canApprove
        onSubmit={vi.fn()}
        reservedParameters={[
          modeDescriptor(),
          nonRenderableDescriptor('resources.limits.memory', 'text'),
          nonRenderableDescriptor('port.web.hostPort', 'integer'),
          nonRenderableDescriptor('volumeSize.data', 'storageSize'),
        ]}
        provider="kubernetes"
      />,
    )

    expect(await screen.findByTestId('param-field-network.mode')).toBeInTheDocument()
    for (const name of ['resources.limits.memory', 'port.web.hostPort', 'volumeSize.data']) {
      expect(screen.queryByTestId(`param-field-${name}`)).toBeNull()
    }
  })

  it('seeds the mode from the instance STORED value, not from the descriptor default', async () => {
    wrapWithQuery(
      <WorkloadParameterEditForm
        manifestJson={NETWORKLESS_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info', 'network.mode': 'cluster' }}
        canApprove
        onSubmit={vi.fn()}
        reservedParameters={[modeDescriptor()]}
        provider="kubernetes"
      />,
    )

    const cluster = within(await screen.findByTestId('param-field-network.mode-option-cluster')).getByRole('radio')
    expect(cluster).toBeChecked()
    const host = within(screen.getByTestId('param-field-network.mode-option-hostNetwork')).getByRole('radio')
    expect(host).not.toBeChecked()
    expect(screen.queryByTestId('workload-network-posture-notice')).toBeNull()
  })

  it('hides the attachment picker outside operatorNetwork and reveals it when the mode is switched', async () => {
    stubAttachments([networkAttachmentWire('iot-macvlan')])
    const user = setupUser()
    wrapWithQuery(
      <WorkloadParameterEditForm
        manifestJson={NETWORKLESS_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info', 'network.mode': 'cluster' }}
        canApprove
        onSubmit={vi.fn()}
        reservedParameters={[modeDescriptor(), attachmentsDescriptor()]}
        provider="kubernetes"
      />,
    )

    expect(await screen.findByTestId('param-field-network.mode')).toBeInTheDocument()
    expect(screen.queryByTestId('network-attachment-network.attachments')).toBeNull()

    await user.click(within(screen.getByTestId('param-field-network.mode-option-operatorNetwork')).getByRole('radio'))

    expect(await screen.findByTestId('network-attachment-network.attachments')).toBeInTheDocument()
  })

  it('carries the reserved keys in the submitted parameter map', async () => {
    stubAttachments([networkAttachmentWire('iot-macvlan')])
    const onSubmit = vi.fn()
    const user = setupUser()
    wrapWithQuery(
      <WorkloadParameterEditForm
        manifestJson={NETWORKLESS_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info', 'network.mode': 'cluster' }}
        canApprove
        onSubmit={onSubmit}
        reservedParameters={[modeDescriptor(), attachmentsDescriptor()]}
        provider="kubernetes"
      />,
    )

    await user.click(
      within(await screen.findByTestId('param-field-network.mode-option-operatorNetwork')).getByRole('radio'),
    )
    await user.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).toHaveBeenCalledTimes(1)
    const submitted = onSubmit.mock.calls[0][0] as Record<string, string | null>
    expect(submitted['network.mode']).toBe('operatorNetwork')
    expect(submitted).toHaveProperty('network.attachments')
    expect(submitted.LOG_LEVEL).toBe('info')
  })

  it('warns that a posture change needs workloads.approve when the operator lacks it', async () => {
    const user = setupUser()
    wrapWithQuery(
      <WorkloadParameterEditForm
        manifestJson={NETWORKLESS_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info', 'network.mode': 'cluster' }}
        canApprove={false}
        onSubmit={vi.fn()}
        reservedParameters={[modeDescriptor()]}
        provider="kubernetes"
      />,
    )

    await user.click(
      within(await screen.findByTestId('param-field-network.mode-option-hostNetwork')).getByRole('radio'),
    )

    expect(screen.getByTestId('workload-network-posture-notice')).toHaveTextContent(/workloads\.approve/i)
  })

  it('renders no network control at all when the descriptors are absent (an older server / a failed read)', () => {
    wrap(
      <WorkloadParameterEditForm
        manifestJson={NETWORKLESS_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info' }}
        canApprove
        onSubmit={vi.fn()}
      />,
    )

    expect(screen.getByTestId('param-field-LOG_LEVEL')).toBeInTheDocument()
    expect(screen.queryByTestId('param-field-network.mode')).toBeNull()
    expect(screen.queryByTestId('network-attachment-network.attachments')).toBeNull()
  })
})

describe('WorkloadParameterEditForm — parameter sections', () => {
  function renderWithSections(parameters: unknown[]) {
    const manifest = JSON.stringify({
      deployment: { workloads: [{ id: WORKLOAD_ID, parameters }] },
    })
    return wrap(
      <WorkloadParameterEditForm
        manifestJson={manifest}
        workloadId={WORKLOAD_ID}
        currentValues={{}}
        canApprove={true}
        onSubmit={vi.fn()}
      />,
    )
  }

  it('renders a heading per declared section, in first-appearance order', () => {
    renderWithSections([
      { name: 'radio', type: 'text', displayName: 'Radio', section: 'Thread radio' },
      { name: 'bt', type: 'text', displayName: 'BT adapter', section: 'Bluetooth' },
    ])

    const thread = screen.getByTestId('workload-parameter-section-thread-radio')
    const bluetooth = screen.getByTestId('workload-parameter-section-bluetooth')
    expect(thread.compareDocumentPosition(bluetooth) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(screen.getByTestId('param-field-radio')).toBeInTheDocument()
    expect(screen.getByTestId('param-field-bt')).toBeInTheDocument()
  })

  it('renders the ungrouped parameters above every heading', () => {
    renderWithSections([
      { name: 'radio', type: 'text', displayName: 'Radio', section: 'Thread radio' },
      { name: 'loose', type: 'text', displayName: 'Loose one' },
    ])

    const loose = screen.getByTestId('param-field-loose')
    const thread = screen.getByTestId('workload-parameter-section-thread-radio')
    expect(loose.compareDocumentPosition(thread) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })

  it('files the synthesized network control under the Reeve-owned Network heading, last', () => {
    const manifest = JSON.stringify({
      deployment: {
        workloads: [
          {
            id: WORKLOAD_ID,
            parameters: [{ name: 'radio', type: 'text', displayName: 'Radio', section: 'Thread radio' }],
          },
        ],
      },
    })
    wrap(
      <WorkloadParameterEditForm
        manifestJson={manifest}
        workloadId={WORKLOAD_ID}
        currentValues={{}}
        canApprove={true}
        onSubmit={vi.fn()}
        reservedParameters={[modeDescriptor()]}
      />,
    )

    const network = screen.getByRole('group', { name: 'Network' })
    expect(network).toContainElement(screen.getByTestId('param-field-network.mode'))
    const thread = screen.getByTestId('workload-parameter-section-thread-radio')
    expect(thread.compareDocumentPosition(network) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })

  it('lets an author who re-declares a reserved name choose its heading', () => {
    const manifest = JSON.stringify({
      deployment: {
        workloads: [
          {
            id: WORKLOAD_ID,
            parameters: [{ name: 'network.mode', type: 'enum', section: 'Connectivity' }],
          },
        ],
      },
    })
    wrap(
      <WorkloadParameterEditForm
        manifestJson={manifest}
        workloadId={WORKLOAD_ID}
        currentValues={{}}
        canApprove={true}
        onSubmit={vi.fn()}
        reservedParameters={[modeDescriptor()]}
      />,
    )

    expect(screen.getByRole('group', { name: 'Connectivity' })).toBeInTheDocument()
    expect(screen.queryByRole('group', { name: 'Network' })).toBeNull()
  })

  it('renders no heading when nothing declares a section', () => {
    renderWithSections([{ name: 'radio', type: 'text', displayName: 'Radio' }])

    expect(screen.queryByTestId(/^workload-parameter-section-/)).toBeNull()
    expect(screen.getByTestId('param-field-radio')).toBeInTheDocument()
  })

  it('grows exactly the Network heading when a section-less workload has synthesized controls', () => {
    const manifest = JSON.stringify({
      deployment: {
        workloads: [
          { id: WORKLOAD_ID, parameters: [{ name: 'radio', type: 'text', displayName: 'Radio' }] },
        ],
      },
    })
    wrap(
      <WorkloadParameterEditForm
        manifestJson={manifest}
        workloadId={WORKLOAD_ID}
        currentValues={{}}
        canApprove={true}
        onSubmit={vi.fn()}
        reservedParameters={[modeDescriptor()]}
      />,
    )

    expect(screen.getAllByTestId(/^workload-parameter-section-/)).toHaveLength(1)
    expect(screen.getByRole('group', { name: 'Network' })).toBeInTheDocument()
    expect(screen.getByRole('group', { name: 'Network' })).not.toContainElement(
      screen.getByTestId('param-field-radio'),
    )
  })

  it('keeps a relocate-owned parameter deflected inside its section', () => {
    renderWithSections([
      { name: 'placement', type: 'nodeSelector', displayName: 'Placement', section: 'Placement' },
    ])

    expect(screen.getByTestId('workload-parameter-section-placement')).toBeInTheDocument()
    expect(screen.getByTestId('param-relocate-deflect-placement')).toBeInTheDocument()
    expect(screen.queryByTestId('param-field-placement')).toBeNull()
  })
})

const DEVICE_SLOT_MANIFEST = JSON.stringify({
  deployment: {
    workloads: [
      {
        id: WORKLOAD_ID,
        privileges: { devices: [{ parameter: 'acc', maxCount: 3, deviceKind: 'gpu-render' }] },
        parameters: [
          { name: 'LOG_LEVEL', type: 'text', displayName: 'Log level' },
          { name: 'acc', type: 'devicePath', displayName: 'Accelerator' },
        ],
      },
    ],
  },
})

describe('WorkloadParameterEditForm — a multi-device slot at day-2', () => {
  it('edits the slot through its INDEXED keys, never the declared phantom', async () => {
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={DEVICE_SLOT_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info', 'acc[0]': '/dev/dri/renderD128' }}
        canApprove
        onSubmit={onSubmit}
      />,
    )

    expect(screen.getByTestId('param-field-acc[0]')).toBeInTheDocument()
    expect(screen.getByTestId('param-field-acc[2]')).toBeInTheDocument()
    expect(screen.queryByTestId('param-field-acc')).toBeNull()

    const second = within(screen.getByTestId('param-field-acc[1]')).getByRole('textbox')
    await userEvent.type(second, '/dev/dri/renderD129')
    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).toHaveBeenCalledTimes(1)
    const submitted = onSubmit.mock.calls[0][0] as Record<string, string | null>
    expect(submitted['acc[1]']).toBe('/dev/dri/renderD129')
    expect(submitted['acc[0]']).toBe('/dev/dri/renderD128')
    expect(Object.keys(submitted)).not.toContain('acc')
  })

  it('still gates an INDEXED device key behind workloads.approve', async () => {
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={DEVICE_SLOT_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{ LOG_LEVEL: 'info', 'acc[0]': '/dev/dri/renderD128' }}
        canApprove={false}
        onSubmit={onSubmit}
      />,
    )

    const first = within(screen.getByTestId('param-field-acc[0]')).getByRole('textbox')
    await userEvent.clear(first)
    await userEvent.type(first, '/dev/dri/renderD129')
    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByTestId('workload-param-approve-warning')).toHaveTextContent(/workloads\.approve/i)
  })
})

const SLOT_MANIFEST = JSON.stringify({
  deployment: {
    workloads: [
      {
        id: WORKLOAD_ID,
        parameters: [{ name: 'gpuDevice', type: 'devicePath', displayName: 'Graphics card' }],
        privileges: {
          devices: [{ parameter: 'gpuDevice', maxCount: 1, deviceKind: 'gpu-render', group: 'auto' }],
        },
      },
    ],
  },
})

function stubInventory(devices: Record<string, unknown>[]) {
  server.use(
    http.get('/api/workloads/node-inventory', () => HttpResponse.json({ ok: true, devices })),
  )
}

function renderSlotForm() {
  return wrap(
    <WorkloadParameterEditForm
      manifestJson={SLOT_MANIFEST}
      workloadId={WORKLOAD_ID}
      currentValues={{ gpuDevice: '' }}
      canApprove={true}
      onSubmit={vi.fn()}
      provider="kubernetes"
    />,
  )
}

describe('WorkloadParameterEditForm — the device picker survives installation', () => {
  it('offers the discovered devices of the slot kind, not a bare text box', async () => {
    stubInventory([
      { nodeName: 'worker02', devicePath: '/dev/dri/renderD128', deviceKind: 'gpu-render', label: 'Arc A310' },
      { nodeName: 'worker01', devicePath: '/dev/ttyUSB0', deviceKind: 'usb-serial', label: 'Z-Wave stick' },
    ])
    renderSlotForm()

    const picker = await screen.findByTestId('device-path-discovered-gpuDevice')
    expect(picker).toBeInTheDocument()
    expect(within(picker).getByRole('combobox')).toBeInTheDocument()
  })

  it('narrows the list to the slot kind, so a serial stick is not offered for a graphics card', async () => {
    stubInventory([
      { nodeName: 'worker02', devicePath: '/dev/dri/renderD128', deviceKind: 'gpu-render', label: 'Arc A310' },
      { nodeName: 'worker01', devicePath: '/dev/ttyUSB0', deviceKind: 'usb-serial', label: 'Z-Wave stick' },
    ])
    renderSlotForm()

    const picker = await screen.findByTestId('device-path-discovered-gpuDevice')
    await userEvent.click(within(picker).getByRole('combobox'))

    const options = await screen.findAllByRole('option')
    const texts = options.map((o) => o.textContent ?? '')
    expect(texts.some((t) => t.includes('/dev/dri/renderD128'))).toBe(true)
    expect(texts.some((t) => t.includes('/dev/ttyUSB0')).valueOf()).toBe(false)
  })

  it('says nothing was discovered when the inventory is empty, instead of showing no explanation', async () => {
    stubInventory([])
    renderSlotForm()

    expect(await screen.findByTestId('device-path-nothing-discovered-gpuDevice')).toHaveTextContent(
      /Run a scan on the discovery workload/i,
    )
    expect(screen.queryByTestId('device-path-discovered-gpuDevice')).not.toBeInTheDocument()
  })

  it('says the kind is missing when the inventory holds only other kinds', async () => {
    stubInventory([
      { nodeName: 'worker01', devicePath: '/dev/ttyUSB0', deviceKind: 'usb-serial', label: 'Z-Wave stick' },
    ])
    renderSlotForm()

    expect(await screen.findByTestId('device-path-none-of-kind-gpuDevice')).toHaveTextContent(
      /No gpu-render device has been discovered/i,
    )
    expect(screen.queryByTestId('device-path-nothing-discovered-gpuDevice')).not.toBeInTheDocument()
  })

  it('still offers manual entry, since an operator may know a path discovery has not seen', async () => {
    stubInventory([])
    renderSlotForm()

    const manual = await screen.findByTestId('param-field-gpuDevice')
    await userEvent.type(within(manual).getByRole('textbox'), '/dev/dri/renderD129')
    expect(within(manual).getByRole('textbox')).toHaveValue('/dev/dri/renderD129')
  })
})

describe('WorkloadParameterEditForm — parameter switches', () => {
  const switchedManifest = JSON.stringify({
    deployment: {
      workloads: [
        {
          id: WORKLOAD_ID,
          parameters: [
            {
              name: 'source',
              type: 'enum',
              section: 'Radio',
              enumValues: ['none', 'proxy', 'esp'],
              default: 'none',
              widget: 'radio',
              enumLabels: { proxy: 'Proxy', esp: 'ESP' },
              reveals: { proxy: ['Radio: proxy'], esp: ['Radio: ESP'] },
            },
            { name: 'proxyUrl', type: 'text', section: 'Radio: proxy' },
            { name: 'espHost', type: 'text', section: 'Radio: ESP' },
            { name: 'radioNext', type: 'text', section: 'Radio' },
            { name: 'later', type: 'text', section: 'Later' },
          ],
        },
      ],
    },
  })

  it('switches sections and submits values from a section that is now hidden', async () => {
    const user = setupUser()
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={switchedManifest}
        workloadId={WORKLOAD_ID}
        currentValues={{ source: 'none' }}
        canApprove
        onSubmit={onSubmit}
      />,
    )

    await user.click(await screen.findByRole('radio', { name: 'Proxy' }))
    const field = screen.getByTestId('param-field-proxyUrl')
    const radioGroup = screen.getByRole('group', { name: 'Radio' })
    expect(within(radioGroup).getByTestId('param-field-proxyUrl')).toBe(field)
    const radio = screen.getByRole('radiogroup')
    expect(radio.compareDocumentPosition(field) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(field.compareDocumentPosition(screen.getByTestId('param-field-radioNext')) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(screen.getByTestId('workload-parameter-section-radio-proxy').compareDocumentPosition(screen.getByTestId('param-field-later')) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    await user.type(field.querySelector('input') as HTMLInputElement, 'proxy.local')
    await user.click(screen.getByRole('radio', { name: 'ESP' }))

    expect(await screen.findByTestId('param-field-espHost')).toBeInTheDocument()
    expect(screen.queryByTestId('param-field-proxyUrl')).toBeNull()
    await user.click(screen.getByRole('button', { name: /save/i }))
    expect(onSubmit).toHaveBeenCalledWith(
      expect.objectContaining({ source: 'esp', proxyUrl: 'proxy.local', espHost: '' }),
    )
  })

  it('keeps same-named radio switches in separate form instances', async () => {
    const first = (
      <WorkloadParameterEditForm
        manifestJson={switchedManifest}
        workloadId={WORKLOAD_ID}
        currentValues={{}}
        canApprove
        onSubmit={vi.fn()}
      />
    )
    wrap(<>{first}{first}</>)

    const groups = screen.getAllByRole('radiogroup')
    const labelIds = groups.map((group) => group.getAttribute('aria-labelledby'))
    const radioNames = groups.map((group) => within(group).getAllByRole('radio')[0].getAttribute('name'))
    expect(radioNames[0]).not.toBe(radioNames[1])
    expect(labelIds[0]).not.toBe(labelIds[1])
    expect(document.getElementById(labelIds[0]!)).toHaveTextContent('source')
    expect(document.getElementById(labelIds[1]!)).toHaveTextContent('source')
  })
})

describe('WorkloadParameterEditForm — saving blocked', () => {
  it('shows the fields and disables saving while the save is blocked', () => {
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={CURRENT}
        canApprove={true}
        onSubmit={onSubmit}
        saveBlocked
      />,
    )

    expect(screen.getByTestId('param-field-LOG_LEVEL')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /save/i })).toBeDisabled()
    expect(onSubmit).not.toHaveBeenCalled()
  })
})

describe('WorkloadParameterEditForm — a manifest that arrives after the form opened', () => {
  it('says there is nothing to edit, then submits the current values, else the defaults, else empty', async () => {
    const onSubmit = vi.fn()
    const manifest = JSON.stringify({
      deployment: {
        workloads: [
          {
            id: WORKLOAD_ID,
            parameters: [
              { name: 'LOG_LEVEL', type: 'text', displayName: 'Log level', default: 'warn' },
              { name: 'REGION', type: 'text', displayName: 'Region', default: 'eu' },
              { name: 'NOTE', type: 'text', displayName: 'Note' },
            ],
          },
        ],
      },
    })
    const form = (manifestJson: string | null) => (
      <AppThemeProvider>
        <QueryClientProvider client={queryClient}>
          <WorkloadParameterEditForm
            manifestJson={manifestJson}
            workloadId={WORKLOAD_ID}
            currentValues={{ LOG_LEVEL: 'info' }}
            canApprove
            onSubmit={onSubmit}
          />
        </QueryClientProvider>
      </AppThemeProvider>
    )
    const view = render(form(null))
    expect(screen.getByTestId('workload-param-none')).toHaveTextContent('No editable deployment parameters')

    view.rerender(form(manifest))
    await userEvent.click(screen.getByRole('button', { name: /save/i }))

    expect(onSubmit).toHaveBeenCalledWith({ LOG_LEVEL: 'info', REGION: 'eu', NOTE: '' })
  })
})

describe('WorkloadParameterEditForm — submitted through its form', () => {
  it.each([
    [false, 1],
    [true, 0],
  ])('with saving blocked %s hands over the parameters %i times', (saveBlocked, times) => {
    const onSubmit = vi.fn()
    wrap(
      <WorkloadParameterEditForm
        manifestJson={MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={CURRENT}
        canApprove
        onSubmit={onSubmit}
        saveBlocked={saveBlocked}
        formId="settings"
        testIdSuffix="settings"
      />,
    )

    fireEvent.submit(screen.getByTestId('workload-parameter-edit-form-settings'))

    expect(onSubmit).toHaveBeenCalledTimes(times)
  })
})

describe('WorkloadParameterEditForm — a network mode nobody chose', () => {
  it('offers no attachment picker while the mode has neither a stored value nor a default', () => {
    wrapWithQuery(
      <WorkloadParameterEditForm
        manifestJson={NETWORKLESS_MANIFEST}
        workloadId={WORKLOAD_ID}
        currentValues={{}}
        canApprove
        onSubmit={vi.fn()}
        reservedParameters={[modeDescriptor({ default: null }), attachmentsDescriptor()]}
        provider="kubernetes"
      />,
    )

    expect(screen.getByTestId('param-field-network.mode')).toBeInTheDocument()
    expect(screen.queryByTestId('param-field-network.attachments')).toBeNull()
  })
})
