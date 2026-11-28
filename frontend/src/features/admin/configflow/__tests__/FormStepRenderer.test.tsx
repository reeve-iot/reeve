import { screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { FormStepRenderer } from '../FormStepRenderer'
import type { ConfigFlowStep } from '../../../../contracts/generated/configFlow'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../../test/userEvent'
import { server } from '../../../../test/server'
import { render as renderWithProviders } from '../../../../test/render'
import { useAuthStore } from '../../../auth/authStore'
import { buildUser } from '../../../../test/fixtures'
import { queryClient } from '../../../../lib/queryClient'

function buildStep(overrides: Partial<ConfigFlowStep> = {}): ConfigFlowStep {
  return {
    id: 'pick',
    title: 'Select the device',
    description: 'Node 7: the ledger answered and had nothing newer for this device.',
    mode: 'Form',
    allowBack: false,
    fields: [
      {
        name: 'nodeId',
        label: 'Node ID',
        type: 'Text',
        required: false,
        sensitive: false,
        defaultValue: null,
        description: null,
      },
    ],
    ...overrides,
  }
}

function renderStep(step: ConfigFlowStep) {
  renderWithProviders(
    <FormStepRenderer step={step} isPending={false} onSubmit={() => {}} onCancel={() => {}} />,
  )
}

describe('FormStepRenderer', () => {
  it('does not treat a create-flow password default as an existing secret', async () => {
    const user = setupUser()
    queryClient.clear()
    let submitted: Record<string, unknown> | undefined
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(http.get('/api/secrets/providers', () => HttpResponse.json({
      providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: false }],
      requireReferences: false,
    })))
    renderWithProviders(<FormStepRenderer
      step={buildStep({ fields: [{ name: 'token', label: 'Token', type: 'Password', required: false, sensitive: true, defaultValue: 'plugin-default', description: null }] })}
      isPending={false} onSubmit={(answers) => { submitted = answers }} onCancel={() => {}}
    />)
    await user.click((await screen.findAllByRole('combobox'))[0]!)
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    await user.click(screen.getByRole('button', { name: 'Next' }))

    expect(submitted?.token).toBe('')
  })

  it('keeps an existing password when a replacement reference is left incomplete', async () => {
    const user = setupUser()
    queryClient.clear()
    let submitted: Record<string, unknown> | undefined
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(http.get('/api/secrets/providers', () => HttpResponse.json({
      providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: false }],
      requireReferences: false,
    })))
    renderWithProviders(<FormStepRenderer
      step={buildStep({ fields: [{ name: 'token', label: 'Token', type: 'Password', required: false, sensitive: true, defaultValue: '***REDACTED***', description: null }] })}
      isPending={false} onSubmit={(answers) => { submitted = answers }} onCancel={() => {}} editingExisting
    />)
    await user.click((await screen.findAllByRole('combobox'))[0]!)
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    await user.click(screen.getAllByRole('combobox')[1]!)
    await user.click(screen.getByRole('option', { name: /home-vault/i }))
    await user.type(screen.getByLabelText('Path'), 'app/token')
    await user.type(screen.getByLabelText('Key'), 'replacement')
    await user.clear(screen.getByLabelText('Key'))
    await user.click(screen.getByRole('button', { name: 'Next' }))
    expect(submitted?.token).toBe('***')
  })

  it('submits a SecretField reference from a password flow field', async () => {
    const user = setupUser()
    queryClient.clear()
    let submitted: Record<string, unknown> | undefined
    useAuthStore.getState().setAuthenticated(buildUser(['secrets.bind']))
    server.use(http.get('/api/secrets/providers', () => HttpResponse.json({
      providers: [{ id: 'home-vault', type: 'vault', allowedPrefixes: ['app/'], supportsListing: false, supportsVersions: false }],
      requireReferences: false,
    })))
    renderWithProviders(<FormStepRenderer
      step={buildStep({ fields: [{ name: 'token', label: 'Token', type: 'Password', required: false, sensitive: true, defaultValue: null, description: null }] })}
      isPending={false} onSubmit={(answers) => { submitted = answers }} onCancel={() => {}}
    />)
    await user.click((await screen.findAllByRole('combobox'))[0]!)
    await user.click(screen.getByRole('option', { name: /From a provider/i }))
    await user.click(screen.getAllByRole('combobox')[1]!)
    await user.click(screen.getByRole('option', { name: /home-vault/i }))
    await user.type(screen.getByLabelText('Path'), 'app/token')
    await user.type(screen.getByLabelText('Key'), 'value')
    await user.click(screen.getByRole('button', { name: 'Next' }))
    expect(submitted?.token).toBe('ref:home-vault:app/token#value')
  })

  it("shows the step's own description alongside the fields", () => {
    renderStep(buildStep())

    expect(screen.getByText(/the ledger answered and had nothing newer/i)).toBeInTheDocument()
    expect(screen.getByLabelText(/Node ID/i)).toBeInTheDocument()
  })

  it('renders the fields when the step carries no description', () => {
    renderStep(buildStep({ description: null }))

    expect(screen.getByLabelText(/Node ID/i)).toBeInTheDocument()
  })

  it('offers a Select field\'s choices by label and submits the chosen value', async () => {
    const user = setupUser()
    let submitted: Record<string, unknown> | undefined
    renderWithProviders(
      <FormStepRenderer
        step={buildStep({
          fields: [{
            name: 'nodeId', label: 'Device', type: 'Select', required: true, sensitive: false, defaultValue: null, description: null,
            options: [{ value: '3127684977222047702', label: 'Termostat Eve (3127684977222047702)' }, { value: '7', label: 'Lamp (7)' }],
          }],
        })}
        isPending={false} onSubmit={(answers) => { submitted = answers }} onCancel={() => {}}
      />,
    )

    await user.click(screen.getByRole('combobox', { name: /Device/ }))
    expect(screen.getAllByRole('option').map((option) => option.textContent)).toEqual(['Termostat Eve (3127684977222047702)', 'Lamp (7)'])
    await user.click(screen.getByRole('option', { name: 'Termostat Eve (3127684977222047702)' }))
    await user.click(screen.getByRole('button', { name: 'Next' }))

    expect(submitted?.nodeId).toBe('3127684977222047702')
  })

  it('lets an optional Select be cleared back to none', async () => {
    const user = setupUser()
    let submitted: Record<string, unknown> | undefined
    renderWithProviders(
      <FormStepRenderer
        step={buildStep({
          fields: [{
            name: 'nodeId', label: 'Device', type: 'Select', required: false, sensitive: false, defaultValue: '7', description: null,
            options: [{ value: '7', label: 'Lamp (7)' }],
          }],
        })}
        isPending={false} onSubmit={(answers) => { submitted = answers }} onCancel={() => {}}
      />,
    )

    await user.click(screen.getByRole('combobox', { name: /Device/ }))
    await user.click(screen.getByRole('option', { name: 'None' }))
    await user.click(screen.getByRole('button', { name: 'Next' }))

    expect(submitted?.nodeId).toBe('')
  })
})

describe('FormStepRenderer config host fields', () => {
  const hostStep = buildStep({
    fields: [
      { name: 'OnvifHost', label: 'ONVIF address', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
      { name: 'nodeId', label: 'Node ID', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
    ],
  })

  function renderHostStep(onSubmit: (answers: Record<string, unknown>) => void) {
    renderWithProviders(
      <FormStepRenderer step={hostStep} isPending={false} onSubmit={onSubmit} onCancel={() => {}} hostTokens={['config:OnvifHost:host']} />,
    )
  }

  it('refuses an address that does not parse in the token’s mode', async () => {
    const user = setupUser()
    const onSubmit = vi.fn()
    renderHostStep(onSubmit)
    await user.type(screen.getByLabelText('ONVIF address'), 'http://192.168.1.20/onvif')
    await user.type(screen.getByLabelText('Node ID'), 'not a host either')
    await user.click(screen.getByRole('button', { name: 'Next' }))

    expect(onSubmit).not.toHaveBeenCalled()
    expect(screen.getByLabelText('ONVIF address')).toHaveAttribute('aria-invalid', 'true')
    expect(screen.getByLabelText('Node ID')).toHaveAttribute('aria-invalid', 'false')
  })

  it('submits an address that parses', async () => {
    const user = setupUser()
    const onSubmit = vi.fn()
    renderHostStep(onSubmit)
    await user.type(screen.getByLabelText('ONVIF address'), '192.168.1.20:8899')
    await user.click(screen.getByRole('button', { name: 'Next' }))

    expect(onSubmit).toHaveBeenCalledWith(expect.objectContaining({ OnvifHost: '192.168.1.20:8899' }))
  })
})
