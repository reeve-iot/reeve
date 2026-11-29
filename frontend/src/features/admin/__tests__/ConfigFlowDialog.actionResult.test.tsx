import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { QRCodeSVG } from 'qrcode.react'
import { ConfigFlowDialog } from '../ConfigFlowDialog'
import { theme } from '../../../lib/theme'
import { server } from '../../../test/server'

function makeQueryClient() {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: false },
      mutations: { retry: false },
    },
  })
}

function Wrapper({ children, queryClient: qc }: { children: React.ReactNode; queryClient: QueryClient }) {
  return (
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={qc}>
        <MemoryRouter>{children}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>
  )
}

function startResponseWithFormStep() {
  return {
    flowId: 'test-flow-id',
    step: {
      id: 'step1',
      title: 'Step 1',
      description: null,
      mode: 'Form' as const,
      fields: [
        { name: 'nodeId', label: 'Node ID', type: 'Text', required: true, sensitive: false, defaultValue: null, description: null },
      ],
      oAuthAuthorizationUrl: null,
      pollIntervalMs: null,
      allowBack: false,
    },
  }
}

async function driveSubmit() {
  const user = setupUser()
  const qc = makeQueryClient()
  render(
    <Wrapper queryClient={qc}>
      <ConfigFlowDialog
        open={true}
        pluginTypeId="stub-config-flow"
        pluginDisplayName="Test Plugin"
        onClose={vi.fn()}
        onComplete={vi.fn()}
      />
    </Wrapper>,
  )
  const input = await screen.findByLabelText(/Node ID/i)
  await user.type(input, '422621196119297')
  await user.click(screen.getByRole('button', { name: /^next$/i }))
}

afterEach(() => cleanup())

describe('ConfigFlowDialog — action-flow result payload', () => {
  beforeEach(() => {
    server.use(
      http.post('/api/plugins/config-flow/start', () => HttpResponse.json(startResponseWithFormStep())),
    )
  })

  it('renders the action result Description and remaining keys, and warns it is shown once', async () => {
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json({
          done: true,
          pluginInstanceId: '17aa03e6-018b-4af2-ac73-72cacd1c894d',
          actionResult: {
            Success: true,
            NodeId: '422621196119297',
            Discriminator: '818',
            ManualCode: '36246009701',
            QrCode: 'MT:Y.K9042C00KA0648G00',
            Description: 'Commissioning window is open (discriminator 818).\nManual pairing code: 36246009701',
          },
        }),
      ),
    )

    await driveSubmit()

    await waitFor(() => {
      expect(screen.getByText(/The action completed/i)).toBeInTheDocument()
    })

    expect(screen.getByText(/Manual pairing code: 36246009701/)).toBeInTheDocument()
    expect(screen.getByText(/Discriminator:/)).toBeInTheDocument()
    expect(screen.queryByText(/^Success:/)).not.toBeInTheDocument()
    expect(screen.getByText(/shown once and is not stored anywhere/i)).toBeInTheDocument()
    expect(screen.queryByText(/Plugin instance created successfully/i)).not.toBeInTheDocument()
  })

  it('shows no shown-once warning for a status result without a QR code', async () => {
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json({
          done: true,
          pluginInstanceId: '17aa03e6-018b-4af2-ac73-72cacd1c894d',
          actionResult: { Success: true, Result: 'forgotten' },
        }),
      ),
    )

    await driveSubmit()

    await waitFor(() => {
      expect(screen.getByText(/The action completed/i)).toBeInTheDocument()
    })
    expect(screen.getByText(/forgotten/)).toBeInTheDocument()
    expect(screen.queryByText(/shown once and is not stored anywhere/i)).not.toBeInTheDocument()
  })

  it('renders a scannable QR code for a QrCode value, keeping the payload text as well', async () => {
    const payload = 'MT:Y.K9042C00KA0648G00'
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json({
          done: true,
          pluginInstanceId: '17aa03e6-018b-4af2-ac73-72cacd1c894d',
          actionResult: {
            Success: true,
            NodeId: '422621196119297',
            Discriminator: '818',
            ManualCode: '36246009701',
            QrCode: payload,
            Description:
              'Commissioning window is open (discriminator 818).\nManual pairing code: 36246009701\n' +
              `QR payload: ${payload}\nCopy these codes now — they are shown only once.`,
          },
        }),
      ),
    )

    await driveSubmit()

    await waitFor(() => {
      expect(screen.getByText(/The action completed/i)).toBeInTheDocument()
    })

    const drawn = screen.getByRole('img', { name: /qr code/i })
    const { container: reference } = render(
      <QRCodeSVG value={payload} size={216} level="M" marginSize={4} />,
    )
    const expected = reference.querySelector('svg')!
    const pathsOf = (svg: Element) => Array.from(svg.querySelectorAll('path')).map((p) => p.getAttribute('d'))
    expect(pathsOf(drawn)).toEqual(pathsOf(expected))
    expect(drawn.getAttribute('viewBox')).toBe(expected.getAttribute('viewBox'))
    expect(screen.queryAllByText(new RegExp(payload.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'))).length).toBeGreaterThan(0)
  })

  it('does not turn an ordinary result value into a QR code', async () => {
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json({
          done: true,
          pluginInstanceId: '17aa03e6-018b-4af2-ac73-72cacd1c894d',
          actionResult: { Success: true, ManualCode: '36246009701', BackupQrCode: 'otpauth://totp/x' },
        }),
      ),
    )

    await driveSubmit()

    await waitFor(() => {
      expect(screen.getByText(/The action completed/i)).toBeInTheDocument()
    })

    expect(screen.queryByRole('img', { name: /qr code/i })).not.toBeInTheDocument()
    expect(screen.getByText(/otpauth:\/\/totp\/x/)).toBeInTheDocument()
  })

  it.each<[string, unknown]>([
    ['too long to encode', `MT:${'A'.repeat(5000)}`],
    ['blank', '   '],
    ['not well-formed UTF-16', 'MT:Y.K9042C00KA0648G00\udc00'],
    ['not a string', 12345],
  ])('keeps a QrCode that is %s as text rather than drawing it', async (_, value) => {
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json({
          done: true,
          pluginInstanceId: '17aa03e6-018b-4af2-ac73-72cacd1c894d',
          actionResult: { Success: true, ManualCode: '36246009701', QrCode: value },
        }),
      ),
    )

    await driveSubmit()

    await waitFor(() => {
      expect(screen.getByText(/The action completed/i)).toBeInTheDocument()
    })
    expect(screen.queryByRole('img', { name: /qr code/i })).not.toBeInTheDocument()
    expect(screen.getByText(/36246009701/)).toBeInTheDocument()
  })

  it('falls back to the plain success message when the flow returns no action payload', async () => {
    server.use(
      http.post('/api/plugins/config-flow/:flowId/submit', () =>
        HttpResponse.json({
          done: true,
          pluginInstanceId: '17aa03e6-018b-4af2-ac73-72cacd1c894d',
          actionResult: null,
        }),
      ),
    )

    await driveSubmit()

    await waitFor(() => {
      expect(screen.getByText(/Plugin instance created successfully/i)).toBeInTheDocument()
    })
    expect(screen.queryByText(/shown once and is not stored anywhere/i)).not.toBeInTheDocument()
  })
})
