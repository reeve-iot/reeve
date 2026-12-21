import { useState } from 'react'
import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { useAuthStore } from '../auth/authStore'
import { automationFoldersFixture, buildUser, workflowsFixture } from '../../test/fixtures'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { setupUser } from '../../test/userEvent'
import type { AutomationResponse } from '../../contracts/automationContracts'
import type { TriggerTypeResponse } from '../../contracts/generated/automations'
import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'
import { AutomationForm } from './AutomationForm'
import { SchemaTriggerForm } from './SchemaTriggerForm'

const PLUGIN_TRIGGER_TYPE_ID = 'acme.doorbell'
const TRIGGER_ID = '77777777-7777-4777-8777-777777777777'

const fields: PluginConfigFieldResponse[] = [
  { name: 'host', label: 'Host', type: 'Text', required: true, sensitive: false, defaultValue: 'localhost', description: 'Where it listens' },
  { name: 'token', label: 'Token', type: 'Password', required: true, sensitive: true, defaultValue: null, description: null },
  {
    name: 'mode', label: 'Mode', type: 'Select', required: false, sensitive: false, defaultValue: 'a', description: null,
    options: [{ value: 'a', label: 'Alpha' }, { value: 'b', label: 'Beta' }],
  },
  { name: 'loud', label: 'Loud', type: 'Boolean', required: false, sensitive: false, defaultValue: null, description: null },
]

const triggerTypes: TriggerTypeResponse[] = [
  { triggerTypeId: PLUGIN_TRIGGER_TYPE_ID, displayName: 'Doorbell press', description: '', configurationSchema: fields },
  { triggerTypeId: 'acme.silent', displayName: 'Silent', description: '', configurationSchema: [] },
]

function existingAutomation(configurationJson: string): AutomationResponse {
  return {
    id: '88888888-8888-4888-8888-888888888888',
    name: 'Doorbell',
    description: null,
    folderId: null,
    workflowId: workflowsFixture[0].id,
    workflowName: workflowsFixture[0].name,
    isEnabled: true,
    isDebugMode: false,
    createdByUserId: buildUser().id,
    createdAtUtc: '2026-12-01T00:00:00Z',
    updatedAtUtc: '2026-12-01T00:00:00Z',
    inputParametersJson: null,
    triggers: [
      {
        id: TRIGGER_ID,
        triggerTypeId: PLUGIN_TRIGGER_TYPE_ID,
        triggerDisplayName: 'Doorbell press',
        configurationJson,
        isEnabled: true,
        createdAtUtc: '2026-12-01T00:00:00Z',
      },
    ],
  } as unknown as AutomationResponse
}

function mockApi() {
  vi.spyOn(apiClient.workflows, 'list').mockResolvedValue(workflowsFixture)
  vi.spyOn(apiClient.automationFolders, 'list').mockResolvedValue(automationFoldersFixture)
  vi.spyOn(apiClient.triggerTypes, 'list').mockResolvedValue(triggerTypes)
  useAuthStore.setState({ status: 'authenticated', user: buildUser() })
}

function submittedConfiguration(onSubmit: ReturnType<typeof vi.fn>): Record<string, unknown> {
  const [request] = onSubmit.mock.calls.at(-1) as [{ triggers: { configurationJson: string }[] }]
  return JSON.parse(request.triggers[0]!.configurationJson) as Record<string, unknown>
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('AutomationForm plugin trigger configuration', () => {
  it('renders the trigger type schema and saves the entered values with the defaults', async () => {
    mockApi()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={onSubmit} />)

    await user.type(await screen.findByRole('textbox', { name: /^name/i }), 'Doorbell')
    await user.click(screen.getAllByRole('combobox')[1]!)
    await user.click(await screen.findByRole('option', { name: 'Test Workflow' }))
    await user.click(screen.getByRole('button', { name: /add trigger/i }))
    await user.click(screen.getAllByRole('combobox')[2]!)
    await user.click(await screen.findByRole('option', { name: 'Doorbell press' }))

    expect(screen.getByRole('textbox', { name: /^Host/ })).toHaveValue('localhost')
    expect(screen.queryByText('This trigger type has no settings to configure.')).not.toBeInTheDocument()

    await user.type(screen.getByLabelText(/^Token/), 's3cret')
    await user.click(screen.getAllByRole('combobox')[3]!)
    await user.click(await screen.findByRole('option', { name: 'Beta' }))
    await user.click(screen.getByRole('checkbox', { name: /Loud/ }))
    await user.click(screen.getByRole('button', { name: /create automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalled())
    expect(submittedConfiguration(onSubmit)).toEqual({ host: 'localhost', token: 's3cret', mode: 'b', loud: 'true' })
  })

  it('keeps a stored secret hidden and sends the mask back so the server keeps it', async () => {
    mockApi()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(
      <AutomationForm
        existingAutomation={existingAutomation(JSON.stringify({ host: 'bell.lan', token: '***', mode: 'a', extra: 7 }))}
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    const token = await screen.findByLabelText(/^Token/)
    expect(token).toHaveValue('')
    expect(token).toHaveAttribute('placeholder', '(unchanged)')
    expect(token).not.toBeRequired()

    await user.clear(screen.getByRole('textbox', { name: /^Host/ }))
    await user.type(screen.getByRole('textbox', { name: /^Host/ }), 'door.lan')
    await user.click(screen.getByRole('button', { name: /update automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalled())
    expect(submittedConfiguration(onSubmit)).toEqual({ host: 'door.lan', token: '***', mode: 'a', extra: 7 })
  })

  it('drops a cleared stored secret from the configuration', async () => {
    mockApi()
    const onSubmit = vi.fn()
    const user = setupUser()

    render(
      <AutomationForm
        existingAutomation={existingAutomation(JSON.stringify({ host: 'bell.lan', token: '***' }))}
        isPending={false}
        onCancel={() => {}}
        onSubmit={onSubmit}
      />,
    )

    await user.click(await screen.findByRole('button', { name: 'Clear stored secret' }))
    await user.click(screen.getByRole('button', { name: /update automation/i }))

    await waitFor(() => expect(onSubmit).toHaveBeenCalled())
    expect(submittedConfiguration(onSubmit)).toEqual({ host: 'bell.lan' })
  })

  it('says a trigger type without a schema has no settings', async () => {
    mockApi()
    const user = setupUser()

    render(<AutomationForm isPending={false} onCancel={() => {}} onSubmit={vi.fn()} />)

    await user.click(await screen.findByRole('button', { name: /add trigger/i }))
    await user.click(screen.getAllByRole('combobox')[2]!)
    await user.click(await screen.findByRole('option', { name: 'Silent' }))

    expect(screen.getByText('This trigger type has no settings to configure.')).toBeInTheDocument()
    expect(screen.queryByTestId('schema-trigger-form')).not.toBeInTheDocument()
  })
})

describe('SchemaTriggerForm', () => {
  function Host({ initial, onJson }: { initial: string; onJson: (json: string) => void }) {
    const [json, setJson] = useState(initial)
    return (
      <SchemaTriggerForm
        fields={fields}
        configurationJson={json}
        onChange={(next) => {
          setJson(next)
          onJson(next)
        }}
      />
    )
  }

  it('shows stored numbers and booleans as the field values', () => {
    const numeric: PluginConfigFieldResponse = {
      name: 'port', label: 'Port', type: 'Integer', required: false, sensitive: false, defaultValue: null, description: null,
    }
    render(
      <SchemaTriggerForm
        fields={[numeric, fields[3]!]}
        configurationJson={JSON.stringify({ port: 8080, loud: true })}
        onChange={() => {}}
      />,
    )

    expect(screen.getByRole('spinbutton', { name: 'Port' })).toHaveValue(8080)
    expect(screen.getByRole('checkbox', { name: /Loud/ })).toBeChecked()
  })

  it('requires a secret of a new trigger', () => {
    render(<Host initial="{}" onJson={() => {}} />)

    expect(screen.getByLabelText(/^Token/)).toBeRequired()
  })

  it('takes a secret as a value only, never as a provider reference', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    let providersAsked = false
    server.use(
      http.get('/api/secrets/providers', () => {
        providersAsked = true
        return HttpResponse.json({
          providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: false }],
          requireReferences: true,
        })
      }),
    )
    const onJson = vi.fn()
    const user = setupUser()

    render(<Host initial="{}" onJson={onJson} />)
    await user.type(screen.getByLabelText(/^Token/), 'abc')

    expect(screen.queryByRole('combobox', { name: /Token source/ })).not.toBeInTheDocument()
    expect(screen.queryByLabelText('Path')).not.toBeInTheDocument()
    expect(providersAsked).toBe(false)
    expect(JSON.parse(onJson.mock.calls.at(-1)![0] as string)).toEqual({ token: 'abc' })
  })
})
