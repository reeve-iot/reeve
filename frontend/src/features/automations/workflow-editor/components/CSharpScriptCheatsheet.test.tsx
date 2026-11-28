import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, waitFor, fireEvent } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { render as rtlRender } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { theme } from '../../../../lib/theme'
import { CSharpScriptCheatsheet } from './CSharpScriptCheatsheet'

const metadataFixture = {
  globals: [
    {
      name: 'Host',
      typeName: 'IScriptHostServices',
      description: 'Provides access to home-automation services.',
      example: 'var d = await Host.GetDeviceAsync(id);',
    },
    {
      name: 'Input',
      typeName: 'dynamic',
      description: 'The block input ports object.',
      example: null,
    },
    {
      name: 'Logger',
      typeName: 'ILogger',
      description: 'Structured logging sink.',
      example: 'Logger.LogInformation("Hello {Name}", "World");',
    },
  ],
  imports: ['System', 'System.Linq', 'System.Collections.Generic'],
  referencedAssemblies: ['Reeve.PluginAbstractions'],
  hostMembers: [
    {
      name: 'ControlDeviceAsync',
      signature:
        'Task<DeviceCommandResponse> ControlDeviceAsync(Guid deviceId, CanonicalDeviceCommandRequest command)',
      description: 'Sends a canonical command to a device.',
    },
    {
      name: 'GetDeviceAsync',
      signature: 'Task<TypedDeviceDetailResponse?> GetDeviceAsync(Guid deviceId)',
      description: 'Retrieves full device details.',
    },
  ],
}

function setupHandler() {
  server.use(
    http.get('/api/workflow-scripting-metadata', () => HttpResponse.json(metadataFixture)),
  )
}

function renderWithFreshClient(ui: React.ReactElement) {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false } },
  })
  return rtlRender(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>{ui}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>,
  )
}

describe('CSharpScriptCheatsheet', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  it('renders loading skeletons while data is in flight', () => {
    server.use(
      http.get('/api/workflow-scripting-metadata', () =>
        new Promise<never>(() => {
        }),
      ),
    )
    render(<CSharpScriptCheatsheet enabled />)
    expect(screen.queryByText('Host')).not.toBeInTheDocument()
  })

  it('renders a global with its example, and a host member signature', async () => {
    setupHandler()
    render(<CSharpScriptCheatsheet enabled />)
    await waitFor(() => {
      expect(screen.getByText('Host')).toBeInTheDocument()
    })
    expect(screen.getByText('IScriptHostServices')).toBeInTheDocument()
    expect(screen.getByText('Provides access to home-automation services.')).toBeInTheDocument()
    expect(screen.getByText('var d = await Host.GetDeviceAsync(id);')).toBeInTheDocument()
    expect(
      screen.getByText(
        'Task<DeviceCommandResponse> ControlDeviceAsync(Guid deviceId, CanonicalDeviceCommandRequest command)',
      ),
    ).toBeInTheDocument()
  })

  it('renders auto-imported namespaces as chips and the referenced assemblies section', async () => {
    setupHandler()
    render(<CSharpScriptCheatsheet enabled />)
    await waitFor(() => {
      expect(screen.getByText('System.Linq')).toBeInTheDocument()
    })
    expect(screen.getByText('System')).toBeInTheDocument()
    expect(screen.getByText('Referenced assemblies')).toBeInTheDocument()
    expect(screen.getByText('Reeve.PluginAbstractions')).toBeInTheDocument()
  })

  it('filters globals by search term', async () => {
    setupHandler()
    render(<CSharpScriptCheatsheet enabled />)
    await waitFor(() => {
      expect(screen.getByText('Host')).toBeInTheDocument()
    })

    const user = setupUser()
    const searchBox = screen.getByRole('textbox', { name: /search cheatsheet/i })
    await user.clear(searchBox)
    await user.type(searchBox, 'Logger')

    expect(screen.getByText('Logger')).toBeInTheDocument()
    expect(screen.queryByText('Provides access to home-automation services.')).not.toBeInTheDocument()
    expect(screen.queryByText('The block input ports object.')).not.toBeInTheDocument()
  })

  it('filters host members by search term', async () => {
    setupHandler()
    render(<CSharpScriptCheatsheet enabled />)
    await waitFor(() => {
      expect(
        screen.getByText(
          'Task<DeviceCommandResponse> ControlDeviceAsync(Guid deviceId, CanonicalDeviceCommandRequest command)',
        ),
      ).toBeInTheDocument()
    })

    const user = setupUser()
    const searchBox = screen.getByRole('textbox', { name: /search cheatsheet/i })
    await user.clear(searchBox)
    await user.type(searchBox, 'GetDevice')

    expect(
      screen.getByText('Task<TypedDeviceDetailResponse?> GetDeviceAsync(Guid deviceId)'),
    ).toBeInTheDocument()
    expect(
      screen.queryByText(
        'Task<DeviceCommandResponse> ControlDeviceAsync(Guid deviceId, CanonicalDeviceCommandRequest command)',
      ),
    ).not.toBeInTheDocument()
  })

  it('renders an error alert when the request fails', async () => {
    server.use(
      http.get('/api/workflow-scripting-metadata', () =>
        HttpResponse.json({ title: 'Server error', status: 500 }, { status: 500 }),
      ),
    )
    renderWithFreshClient(<CSharpScriptCheatsheet enabled />)
    await waitFor(() => {
      expect(
        screen.getByText(/failed to load scripting reference/i),
      ).toBeInTheDocument()
    })
  })

  it('does not fire the query when enabled=false', () => {
    render(<CSharpScriptCheatsheet enabled={false} />)
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
  })

  it('copies global example to clipboard when copy button is clicked', async () => {
    setupHandler()
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
      writable: true,
    })

    render(<CSharpScriptCheatsheet enabled />)
    await waitFor(() => {
      expect(screen.getByText('var d = await Host.GetDeviceAsync(id);')).toBeInTheDocument()
    })

    const copyButtons = screen.getAllByRole('button', { name: /copy example/i })
    fireEvent.click(copyButtons[0])

    expect(writeText).toHaveBeenCalledWith('var d = await Host.GetDeviceAsync(id);')
  })
})
